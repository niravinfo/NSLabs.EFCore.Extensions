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

internal sealed class SqlLikeNode(IProperty property, object? patternValue, SqlLikeKind kind, bool negated = false) : SqlNode
{
    public IProperty Property { get; } = property;

    public object? PatternValue { get; } = patternValue;

    public SqlLikeKind Kind { get; } = kind;

    public bool Negated { get; } = negated;
}

internal sealed class SqlInNode(IProperty property, IReadOnlyList<object?> values, bool negated = false) : SqlNode
{
    public IProperty Property { get; } = property;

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
