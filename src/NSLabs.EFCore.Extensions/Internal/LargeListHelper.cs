using System.Text.Json;

namespace NSLabs.EFCore.Extensions.Internal;

// Shared, provider-neutral building blocks for large `IN`-list support
// (docs/DESIGN.md "Large IN lists"). This file must never contain provider
// dialect; no OPENJSON/ANY/json_each text, no WITH types, no per-provider
// thresholds. Each provider owns its dialect next to its generator and calls
// into these pure functions. Counting and emission use identical inputs, so
// chunk plans and emitted params agree by construction.
internal static class LargeListHelper
{
    // Number of list elements that occupy a parameter. Nulls are stripped before
    // counting (§4.1); they cost 0 params on either path.
    public static int NonNullCount(IReadOnlyList<object?> values)
    {
        var count = 0;
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is not null)
            {
                count++;
            }
        }

        return count;
    }

    public static (List<object?> NonNulls, bool HasNull) PartitionNulls(IReadOnlyList<object?> values)
    {
        var nonNulls = new List<object?>(values.Count);
        var hasNull = false;
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (value is null)
            {
                hasNull = true;
            }
            else
            {
                nonNulls.Add(value);
            }
        }

        return (nonNulls, hasNull);
    }

    // v1: byte[]-element lists (List<byte[]> vs varbinary) stay on the multi-param
    // route; System.Text.Json would base64 them, which does not round-trip through
    // a typed single-param shape. Element type follows the first-non-null rule.
    public static bool IsByteArrayElementList(IReadOnlyList<object?> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is not null)
            {
                return values[i] is byte[];
            }
        }

        return false;
    }

    // Pure per-IN decision (§4.1): threshold-first mirrors EF's per-collection switch;
    // opOverBudget fixes EF's combined-overflow bug (dotnet/efcore#37347) instead of copying it.
    public static bool UseFastInPath(int nonNullCount, bool flippable, int threshold, bool opOverBudget)
    {
        if (nonNullCount == 0 || !flippable)
        {
            return false;
        }

        return nonNullCount > threshold || opOverBudget;
    }

    // Fast single-param IN forms (OPENJSON / json_each) are only valid for
    // bare terminals whose CLR type equals the operand result type: the
    // typed payload must describe the values the operand produces. Computed
    // operands (arithmetic, methods, date parts, casts) stay on the slow
    // multi-param path on SqlServer/Sqlite; Npgsql's runtime-typed array
    // path does not consult this (its element type follows the values).
    public static bool IsFastInEligible(SqlInNode node)
    {
        if (node.ScalarProperty is null)
        {
            return false;
        }

        var terminalClr = Nullable.GetUnderlyingType(node.ScalarProperty.ClrType) ?? node.ScalarProperty.ClrType;
        if (terminalClr.IsEnum)
        {
            terminalClr = Enum.GetUnderlyingType(terminalClr);
        }

        var resultClr = Nullable.GetUnderlyingType(node.ResultType) ?? node.ResultType;
        if (resultClr.IsEnum)
        {
            resultClr = Enum.GetUnderlyingType(resultClr);
        }

        return terminalClr == resultClr;
    }

    // Whether emission re-emits the operand for the null expansion
    // (OR <operand> IS NULL / AND <operand> IS NOT NULL): on the positive
    // form only when the list contains null and the operand is nullable;
    // negated always when nullable (one of the two expansions always fires).
    public static bool InExpansionFires(SqlInNode node, bool negated)
    {
        var nullable = node.ScalarProperty?.IsNullable ?? true;
        if (!nullable)
        {
            return false;
        }

        return negated || node.Negated || NonNullCount(node.Values) != node.Values.Count;
    }

    public static int DecidedInCost(SqlInNode node, int threshold, bool opOverBudget)
    {
        var nonNullCount = NonNullCount(node.Values);
        var flippable = IsFastInEligible(node) && !IsByteArrayElementList(node.Values);
        return UseFastInPath(nonNullCount, flippable, threshold, opOverBudget) ? 1 : nonNullCount;
    }

    // How an IN node's own values cost parameters under a counting walk.
    // Slow: every non-null value (the planning upper bound). Decided: the
    // provider's threshold decision (fast single-param form vs expanded).
    // SingleParamArray: always one array parameter (byte[]-element lists
    // stay expanded), used by the provider whose IN form is ANY(array).
    internal enum CountInMode
    {
        Slow,
        Decided,
        SingleParamArray
    }

    // The one parameter-counting traversal. Every SqlNode subtype is
    // enumerated here with identical recursion semantics; only the IN
    // arm's cost differs by mode (plus threshold/opOverBudget for Decided,
    // supplied by the provider next to its generator). An unhandled node
    // type throws loudly instead of counting 0, so chunk planning can
    // never silently disagree with emission.
    public static int CountNode(SqlNode? node, CountInMode inMode, int threshold, bool opOverBudget) => node switch
    {
        null => 0,
        SqlParameterNode => 1,
        SqlBinaryNode binary => CountNode(binary.Left, inMode, threshold, opOverBudget) + CountNode(binary.Right, inMode, threshold, opOverBudget),
        SqlNotNode not => not.Inner is SqlInNode inNot ? CountIn(inNot, negated: true, inMode, threshold, opOverBudget) : CountNode(not.Inner, inMode, threshold, opOverBudget),
        SqlUnaryNode unary => CountNode(unary.Inner, inMode, threshold, opOverBudget),
        SqlConditionalNode cond => CountNode(cond.Test, inMode, threshold, opOverBudget) + CountNode(cond.IfTrue, inMode, threshold, opOverBudget) + CountNode(cond.IfFalse, inMode, threshold, opOverBudget),
        SqlCoalesceNode co => CountNode(co.Left, inMode, threshold, opOverBudget) + CountNode(co.Right, inMode, threshold, opOverBudget),
        SqlBoolValueNode boolValue => CountNode(boolValue.Inner, inMode, threshold, opOverBudget),
        SqlDatePartNode datePart => CountNode(datePart.Inner, inMode, threshold, opOverBudget),
        SqlCastNode cast => CountNode(cast.Inner, inMode, threshold, opOverBudget),
        SqlMethodCallNode method => CountMethodArgs(method, inMode, threshold, opOverBudget),
        SqlColumnNode => 0,
        SqlBooleanNode => 0,
        SqlNullCheckNode nullCheck => nullCheck.Operand is not null ? CountNode(nullCheck.Operand, inMode, threshold, opOverBudget) : 0,
        SqlLikeNode like => CountNode(like.Operand, inMode, threshold, opOverBudget) + 1,
        SqlInNode inNode => CountIn(inNode, negated: false, inMode, threshold, opOverBudget),
        SqlIsEmptyNode => 0,
        // Navigation subqueries contribute whatever their inner expression
        // costs (0 today: join columns come from EF metadata).
        SqlNavigationNode navigation => CountNode(navigation.Inner, inMode, threshold, opOverBudget),
        SqlJsonValueNode => 0,
        _ => throw new NotSupportedException($"Node '{node.GetType().Name}' is not handled by CountNode.")
    };

    // Slow-total walk: every IN at its slow (non-null) cost.
    public static int SlowCountNode(SqlNode? node)
        => CountNode(node, CountInMode.Slow, threshold: 0, opOverBudget: false);

    private static int CountIn(SqlInNode node, bool negated, CountInMode inMode, int threshold, bool opOverBudget)
    {
        var operandCost = CountNode(node.Operand, inMode, threshold, opOverBudget);
        var expandedOperandCost = operandCost * (InExpansionFires(node, negated) ? 2 : 1);
        return inMode switch
        {
            CountInMode.Slow => NonNullCount(node.Values) + expandedOperandCost,
            CountInMode.Decided => DecidedInCost(node, threshold, opOverBudget) + expandedOperandCost,
            // Always-ANY: one array param per IN (0 for empty/all-null shapes);
            // byte[]-element lists stay multi-param (v1), cost per non-null value.
            CountInMode.SingleParamArray => SingleParamArrayCost(node) + expandedOperandCost,
            _ => throw new ArgumentOutOfRangeException(nameof(inMode), inMode, "Unknown IN counting mode.")
        };
    }

    private static int SingleParamArrayCost(SqlInNode node)
    {
        var nonNullCount = NonNullCount(node.Values);
        return nonNullCount == 0 ? 0 : IsByteArrayElementList(node.Values) ? nonNullCount : 1;
    }

    private static int CountMethodArgs(SqlMethodCallNode method, CountInMode inMode, int threshold, bool opOverBudget)
    {
        var sum = 0;
        for (var i = 0; i < method.Args.Count; i++)
        {
            sum += CountNode(method.Args[i], inMode, threshold, opOverBudget);
        }

        return sum;
    }

    public static int SlowAssignmentCost(BoundAssignment assignment)
        => assignment.ValueExpression is not null ? SlowCountNode(assignment.ValueExpression) : 1;

    // Op total with every IN expanded slow. Counter and emitter both derive
    // opOverBudget from this; identical inputs give identical decisions.
    public static int SlowOpTotal(BoundOperation operation)
    {
        var total = 0;
        for (var i = 0; i < operation.Assignments.Count; i++)
        {
            total += SlowAssignmentCost(operation.Assignments[i]);
        }

        foreach (var part in operation.PredicateParts)
        {
            total += SlowCountNode(part);
        }

        return total;
    }

    // Upsert-guard unit total: guard slow cost + matched-update assignment costs +
    // a single row's insert cost (worst-case single-row unit per §4.1).
    public static int SlowGuardUnitTotal(SqlNode? guard, IReadOnlyList<BoundAssignment> assignments, int perRowCost)
    {
        var total = SlowCountNode(guard) + perRowCost;
        for (var i = 0; i < assignments.Count; i++)
        {
            total += SlowAssignmentCost(assignments[i]);
        }

        return total;
    }

    // JSON payload over provider-converted, non-null values. System.Text.Json -
    // never hand-rolled: culture-invariant numerics, correct string escaping,
    // ISO-8601 dates (§4.2). Null never reaches the serializer (stripped per §4.1).
    public static string BuildJsonArray(IReadOnlyList<object?> nonNulls)
        => JsonSerializer.Serialize(nonNulls, JsonSerializerOptions.Default);
}
