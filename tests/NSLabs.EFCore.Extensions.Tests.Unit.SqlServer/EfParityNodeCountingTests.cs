using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

public class EfParityNodeCountingTests
{
    [Fact]
    public void Like_cost_includes_operand_parameters() =>
        Assert.Equal(2, LargeListHelper.SlowCountNode(
            new SqlLikeNode(new SqlParameterNode("x"), null, "%a%", SqlLikeKind.Contains)));

    [Fact]
    public void In_slow_cost_includes_operand_parameters() =>
        Assert.Equal(4, LargeListHelper.SlowCountNode(
            new SqlInNode(new SqlParameterNode(1), null, typeof(int), new List<object?> { 1, 2, 3 })));

    [Fact]
    public void Like_cost_counts_method_operand_parameters() =>
        Assert.Equal(4, LargeListHelper.SlowCountNode(
            new SqlLikeNode(
                new SqlMethodCallNode("REPLACE", [new SqlParameterNode("a"), new SqlParameterNode("b"), new SqlParameterNode("c")]),
                null, "%x%", SqlLikeKind.Contains)));

    [Fact]
    public void In_slow_cost_counts_method_operand_parameters() =>
        Assert.Equal(3, LargeListHelper.SlowCountNode(
            new SqlInNode(
                new SqlMethodCallNode("UPPER", [new SqlParameterNode("a")]),
                null, typeof(string), new List<object?> { "A", "B" })));

    [Fact]
    public void NullCheck_operand_cost_is_counted() =>
        Assert.Equal(1, LargeListHelper.SlowCountNode(
            SqlNullCheckNode.ForOperand(new SqlParameterNode(1), isNotNull: false)));

    [Fact]
    public void SlowCount_NotIn_with_null_counts_operand_twice() =>
        Assert.Equal(3, LargeListHelper.SlowCountNode(
            new SqlNotNode(new SqlInNode(new SqlParameterNode(10), null, typeof(int), new List<object?> { 1, null }))));

    [Fact]
    public void SlowCount_PositiveIn_without_null_counts_operand_once() =>
        Assert.Equal(3, LargeListHelper.SlowCountNode(
            new SqlInNode(new SqlParameterNode(10), null, typeof(int), new List<object?> { 1, 2 })));
}
