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

    // Slow-total walk: every IN at its slow (non-null) cost. Must stay arm-for-arm in
    // sync with each generator's decided-walk; only the SqlInNode arm differs.
    public static int SlowCountNode(SqlNode? node) => node switch
    {
        null => 0,
        SqlParameterNode => 1,
        SqlBinaryNode binary => SlowCountNode(binary.Left) + SlowCountNode(binary.Right),
        SqlNotNode not => not.Inner is SqlInNode inNot ? SlowInCost(inNot, negated: true) : SlowCountNode(not.Inner),
        SqlUnaryNode unary => SlowCountNode(unary.Inner),
        SqlConditionalNode cond => SlowCountNode(cond.Test) + SlowCountNode(cond.IfTrue) + SlowCountNode(cond.IfFalse),
        SqlCoalesceNode co => SlowCountNode(co.Left) + SlowCountNode(co.Right),
        SqlBoolValueNode boolValue => SlowCountNode(boolValue.Inner),
        SqlDatePartNode datePart => SlowCountNode(datePart.Inner),
        SqlCastNode cast => SlowCountNode(cast.Inner),
        SqlMethodCallNode method => SlowCountMethodArgs(method),
        SqlColumnNode => 0,
        SqlBooleanNode => 0,
        SqlNullCheckNode nullCheck => nullCheck.Operand is not null ? SlowCountNode(nullCheck.Operand) : 0,
        SqlLikeNode like => SlowCountNode(like.Operand) + 1,
        SqlInNode inNode => SlowInCost(inNode, negated: false),
        SqlIsEmptyNode => 0,
        // Same recursion semantics as the provider CountDecidedNode walks: a navigation
        // subquery's params (if a later tier ever puts one inside nav.Inner) are counted,
        // never silently dropped as 0.
        SqlNavigationNode navigation => SlowCountNode(navigation.Inner),
        SqlJsonValueNode => 0,
        // Contract (fix round 1): this walk is the slow-path twin of the providers'
        // CountDecidedNode walks and must enumerate every SqlNode subtype they do;
        // an unhandled type means chunk-boundary planning could disagree with
        // emission, so it throws loudly instead of counting 0.
        _ => throw new NotSupportedException($"Node '{node.GetType().Name}' is not handled by SlowCountNode.")
    };

    private static int SlowInCost(SqlInNode node, bool negated)
    {
        var operandCost = SlowCountNode(node.Operand);
        return NonNullCount(node.Values) + operandCost * (InExpansionFires(node, negated) ? 2 : 1);
    }

    public static int SlowCountMethodArgs(SqlMethodCallNode method)
    {
        var sum = 0;
        for (var i = 0; i < method.Args.Count; i++)
        {
            sum += SlowCountNode(method.Args[i]);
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
