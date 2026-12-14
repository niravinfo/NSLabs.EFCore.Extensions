using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace NSLabs.EFCore.Extensions.Internal;

internal abstract class SqlNode;

internal sealed class SqlColumnNode(IProperty property) : SqlNode
{
    public IProperty Property { get; } = property;

    public bool ConvertedInTree { get; init; }
}

internal sealed class SqlBooleanNode(IProperty property) : SqlNode
{
    public IProperty Property { get; } = property;
}

internal sealed class SqlParameterNode(object? value) : SqlNode
{
    public object? Value { get; } = value;
}

internal enum SqlBinaryOperator
{
    Equal,
    NotEqual,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,
    And,
    Or,
    Add,
    Subtract,
    Multiply,
    Divide,
    Modulo
}

internal enum SqlUnaryOperator
{
    Negate
}

internal sealed class SqlBinaryNode(SqlBinaryOperator op, SqlNode left, SqlNode right) : SqlNode
{
    public SqlBinaryOperator Operator { get; } = op;

    public SqlNode Left { get; } = left;

    public SqlNode Right { get; } = right;
}

internal sealed class SqlNotNode(SqlNode inner) : SqlNode
{
    public SqlNode Inner { get; } = inner;
}

internal sealed class SqlNullCheckNode(IProperty property, bool isNotNull) : SqlNode
{
    public IProperty Property { get; } = property;

    public bool IsNotNull { get; } = isNotNull;

    /// <summary>
    /// When set, the IS [NOT] NULL applies to this JSON read expression (SQL JSON
    /// semantics: a NULL container or a path miss both read NULL) instead of a
    /// column; <see cref="Property"/> is then unused. Produced by the translators'
    /// == null / != null handling over <see cref="SqlJsonValueNode"/> operands,
    /// where EF's translation is IS [NOT] NULL, never a bare = NULL comparison.
    /// </summary>
    public SqlJsonValueNode? JsonValue { get; init; }

    public static SqlNullCheckNode Json(SqlJsonValueNode json, bool isNotNull)
        => new(null!, isNotNull) { JsonValue = json };

    /// <summary>
    /// When set, the IS [NOT] NULL applies to this navigation subquery (a scalar
    /// read through a reference navigation reads NULL when no related row matches)
    /// instead of a column; <see cref="Property"/> is then unused. Produced by the
    /// SET translator's == null / != null handling over
    /// <see cref="SqlNavigationNode"/> operands, where a bare = @null comparison
    /// over the subquery would be UNKNOWN for every row.
    /// </summary>
    public SqlNavigationNode? Navigation { get; init; }

    public static SqlNullCheckNode ForNavigation(SqlNavigationNode navigation, bool isNotNull)
        => new(null!, isNotNull) { Navigation = navigation };

    /// <summary>
    /// When set, the IS [NOT] NULL applies to this arbitrary operand expression
    /// (method call, arithmetic, date part, ...) instead of a column; Property
    /// is then unused. Produced for closure operands of IsNullOrEmpty-style
    /// helpers whose operand is not a bare member.
    /// </summary>
    public SqlNode? Operand { get; init; }

    public static SqlNullCheckNode ForOperand(SqlNode operand, bool isNotNull)
        => new(null!, isNotNull) { Operand = operand };
}

internal sealed class SqlUnaryNode(SqlUnaryOperator op, SqlNode inner) : SqlNode
{
    public SqlUnaryOperator Operator { get; } = op;

    public SqlNode Inner { get; } = inner;
}

internal sealed class SqlConditionalNode(SqlNode test, SqlNode ifTrue, SqlNode ifFalse) : SqlNode
{
    public SqlNode Test { get; } = test;

    public SqlNode IfTrue { get; } = ifTrue;

    public SqlNode IfFalse { get; } = ifFalse;
}

internal sealed class SqlCoalesceNode(SqlNode left, SqlNode right) : SqlNode
{
    public SqlNode Left { get; } = left;

    public SqlNode Right { get; } = right;
}

/// <summary>
/// A boolean used as a SET value (root of a computed SET right-hand side).
/// SQL Server cannot assign a bare predicate, so its generator renders
/// CASE WHEN &lt;inner&gt; THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END; SQLite
/// and PostgreSQL render the bare predicate (their probed EF forms).
/// Produced only at the SET root (column assignments); JSON patch values
/// bypass it (TranslatePatchValue).
/// </summary>
internal sealed class SqlBoolValueNode(SqlNode inner) : SqlNode
{
    public SqlNode Inner { get; } = inner;
}

/// <summary>
/// A Convert cast over an operand, emitted per provider as CAST (SqlServer/
/// Sqlite) or ::type postfix (Npgsql) using EF's probed store spellings.
/// No-op casts (int->int, enum->underlying) never reach this node.
/// </summary>
internal sealed class SqlCastNode(Type targetType, SqlNode inner) : SqlNode
{
    public Type TargetType { get; } = targetType;

    public SqlNode Inner { get; } = inner;
}

internal enum SqlDatePart
{
    Year,
    Month,
    Day,
    Hour,
    Minute,
    Second,
    Date,
    TimeOfDay,
    TotalDays,
    TotalHours,
    TotalMinutes,
    TotalSeconds,
    Days,
    Hours
}

/// <summary>
/// A date/time (or probed TimeSpan) part read over an operand, emitted per
/// provider in EF's probed form (DATEPART / strftime / date_part). Parts or
/// providers EF does not translate are rejected at emission.
/// </summary>
internal sealed class SqlDatePartNode(SqlDatePart part, SqlNode inner) : SqlNode
{
    public SqlDatePart Part { get; } = part;

    public SqlNode Inner { get; } = inner;
}

internal sealed class SqlMethodCallNode(string method, IReadOnlyList<SqlNode> args) : SqlNode
{
    public string Method { get; } = method;

    public IReadOnlyList<SqlNode> Args { get; } = args;
}

internal enum SqlLikeKind
{
    Contains,
    StartsWith,
    EndsWith,
    Like
}

internal sealed class SqlLikeNode(SqlNode operand, IProperty? scalarProperty, object? patternValue, SqlLikeKind kind, bool negated = false) : SqlNode
{
    public SqlNode Operand { get; } = operand;

    public IProperty? ScalarProperty { get; } = scalarProperty;

    public object? PatternValue { get; } = patternValue;

    public SqlLikeKind Kind { get; } = kind;

    public bool Negated { get; } = negated;
}

internal sealed class SqlInNode(SqlNode operand, IProperty? scalarProperty, Type resultType, IReadOnlyList<object?> values, bool negated = false) : SqlNode
{
    public SqlNode Operand { get; } = operand;

    public IProperty? ScalarProperty { get; } = scalarProperty;

    // CLR result type of the operand (unwrapped nullable), which may differ
    // from the terminal property type for computed operands (Year, casts,
    // arithmetic). Fast-path (OPENJSON) eligibility requires them to match.
    public Type ResultType { get; } = resultType;

    public IReadOnlyList<object?> Values { get; } = values;

    public bool Negated { get; } = negated;
}

internal sealed class SqlIsEmptyNode(IProperty property, bool negated = false) : SqlNode
{
    public IProperty Property { get; } = property;

    public bool Negated { get; } = negated;
}

/// <summary>
/// A reference navigation hop in a computed SET expression, emitted as a correlated
/// scalar subquery: (SELECT [n{k}].&lt;inner&gt; FROM &lt;related table&gt; AS [n{k}]
/// WHERE &lt;join pairs&gt;). <paramref name="inner"/> is the terminal scalar column on the
/// related entity (or another <see cref="SqlNavigationNode"/> for multi-hop chains),
/// so json/method wrappers compose around it as ordinary nodes.
/// </summary>
internal sealed class SqlNavigationNode(
    INavigation navigation,
    bool foreignKeyOnOuter,
    SqlNode inner) : SqlNode
{
    public INavigation Navigation { get; } = navigation;

    /// <summary>
    /// True when the declaring side of the navigation's foreign key is the outer side
    /// (the table the subquery correlates to). Inner join columns are then the principal
    /// key properties; outer are the foreign key properties, and vice versa.
    /// </summary>
    public bool ForeignKeyOnOuter { get; } = foreignKeyOnOuter;

    public SqlNode Inner { get; } = inner;

    public IEntityType RelatedEntityType => Navigation.TargetEntityType;
}

/// <summary>
/// A scalar read from a JSON-mapped container column, emitted per provider as its
/// path function, e.g. JSON_VALUE([Contact], '$.City') on SQL Server. Metadata
/// spike (EF 10.0.15 / 11.0.0): EF's owned-ToJson mapping puts the container column
/// on the owner table WITHOUT materializing an IProperty for it, so the node holds
/// the resolved container column NAME together with the terminal scalar property
/// (for store typing; a non-string scalar is CAST at emission, matching EF's own
/// translation). The path is container-relative. Costs 0 parameters: the node is
/// a pure metadata read, values never live inside it.
/// </summary>
internal sealed class SqlJsonValueNode(string containerColumnName, string jsonPath, IProperty scalarProperty) : SqlNode
{
    public string ContainerColumnName { get; } = containerColumnName;

    public string JsonPath { get; } = jsonPath;

    public IProperty ScalarProperty { get; } = scalarProperty;
}

/// <summary>
/// Terminal-property extraction for generalized operands: the scalar property
/// a node ultimately reads, when it has one (column, JSON scalar, navigation
/// inner, bool column). Computed operands (method calls, parameters,
/// arithmetic) have no terminal property and return null. Used for IN/LIKE
/// null-expansion typing and parameter conversion keying. Also hosts the
/// cast helpers shared by both translators, so cast semantics have
/// exactly one definition.
/// </summary>
internal static class SqlOperand
{
    public static IProperty? TerminalProperty(SqlNode node) => node switch
    {
        SqlColumnNode column => column.Property,
        SqlBooleanNode boolean => boolean.Property,
        SqlJsonValueNode json => json.ScalarProperty,
        SqlNavigationNode navigation => TerminalProperty(navigation.Inner),
        SqlDatePartNode datePart => TerminalProperty(datePart.Inner),
        SqlCastNode cast => TerminalProperty(cast.Inner),
        SqlNullCheckNode nullCheck when nullCheck.Operand is not null => TerminalProperty(nullCheck.Operand),
        SqlNullCheckNode nullCheck when nullCheck.JsonValue is not null => TerminalProperty(nullCheck.JsonValue),
        SqlNullCheckNode nullCheck when nullCheck.Navigation is not null => TerminalProperty(nullCheck.Navigation),
        SqlNullCheckNode nullCheck => nullCheck.Property,
        _ => null
    };

    // Wraps an operand in a cast node unless EF probed no cast for it:
    // int->int and enum->underlying are no-ops (the direct-column
    // ConvertedInTree marking is preserved for comparison conversion), and
    // parameter operands fold by evaluating the whole Convert expression.
    // SET passes normalizeEnumParameter because its parameters normalize
    // enum values to the underlying type; predicates pass the raw value.
    public static SqlNode AsCast(SqlNode inner, UnaryExpression convert, bool normalizeEnumParameter = false)
    {
        if (inner is SqlParameterNode)
        {
            var value = ExpressionEvaluatorCache.Evaluate(convert);
            return new SqlParameterNode(
                normalizeEnumParameter && value is Enum enumValue
                    ? Convert.ChangeType(enumValue, Enum.GetUnderlyingType(enumValue.GetType()))
                    : value);
        }

        if (convert.NodeType == ExpressionType.TypeAs)
        {
            return inner is SqlColumnNode typeAsColumn
                ? new SqlColumnNode(typeAsColumn.Property) { ConvertedInTree = true }
                : inner;
        }

        if (convert.Type == typeof(object))
        {
            // Boxing/reference casts to object are stripped: EF emits no CAST
            // for boxed IN items, and for explicit (object) casts on typed
            // columns the column type drives the comparison. (Pre-cast
            // behavior for these shapes.)
            return inner is SqlColumnNode objectColumn
                ? new SqlColumnNode(objectColumn.Property) { ConvertedInTree = true }
                : inner;
        }

        var targetType = Nullable.GetUnderlyingType(convert.Type) ?? convert.Type;
        if (targetType.IsEnum)
        {
            // Casts TO an enum type (compiler-generated for enum arithmetic
            // results) are no-ops: EF translates enum values as their
            // underlying store type throughout.
            return inner is SqlColumnNode enumColumn
                ? new SqlColumnNode(enumColumn.Property) { ConvertedInTree = true }
                : inner;
        }

        var operandType = Nullable.GetUnderlyingType(convert.Operand.Type) ?? convert.Operand.Type;
        if (operandType == targetType)
        {
            return inner is SqlColumnNode noopColumn
                ? new SqlColumnNode(noopColumn.Property) { ConvertedInTree = true }
                : inner;
        }

        var terminal = TerminalProperty(inner);
        if (terminal is not null)
        {
            var terminalClr = Nullable.GetUnderlyingType(terminal.ClrType) ?? terminal.ClrType;
            var noOp = terminalClr == targetType
                || (terminalClr.IsEnum && Enum.GetUnderlyingType(terminalClr) == targetType);
            if (noOp)
            {
                return inner is SqlColumnNode termColumn
                    ? new SqlColumnNode(termColumn.Property) { ConvertedInTree = true }
                    : inner;
            }
        }

        return new SqlCastNode(targetType, inner);
    }

    public static SqlNode UnwrapCast(SqlNode node)
        => node is SqlCastNode cast ? cast.Inner : node;

    // Comparison parameter under a cast: values already in the cast-target
    // domain pass through; values in the terminal domain convert through
    // the terminal property (JSON-aware for JSON terminals).
    public static object? ConvertCastParameter(SqlCastNode cast, IProperty terminal, object? value)
    {
        if (value is null)
        {
            return value;
        }

        var valueType = value.GetType();
        var valueClr = Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (valueClr == cast.TargetType)
        {
            return value;
        }

        var terminalClr = Nullable.GetUnderlyingType(terminal.ClrType) ?? terminal.ClrType;
        if (terminalClr.IsEnum)
        {
            terminalClr = Enum.GetUnderlyingType(terminalClr);
        }

        if (valueClr == terminalClr || terminal.ClrType.IsInstanceOfType(value))
        {
            return terminal.DeclaringType.GetContainerColumnName() is not null
                ? ModelBinder.ConvertJsonComparisonParameter(terminal, value)
                : ModelBinder.ConvertToProvider(terminal, value);
        }

        return value;
    }

    // Substring start adjustment (0-based to 1-based), folding int/long
    // parameters instead of emitting an addition node.
    public static SqlNode AddOne(SqlNode node)
        => node switch
        {
            SqlParameterNode p when p.Value is int i => new SqlParameterNode(i + 1),
            SqlParameterNode p when p.Value is long l => new SqlParameterNode(l + 1),
            _ => new SqlBinaryNode(SqlBinaryOperator.Add, node, new SqlParameterNode(1))
        };
}
