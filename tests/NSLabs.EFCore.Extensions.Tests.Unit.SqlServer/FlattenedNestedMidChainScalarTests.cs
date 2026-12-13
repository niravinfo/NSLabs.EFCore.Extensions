using NSLabs.EFCore.Extensions.Tests.Common;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

public class FlattenedNestedMidChainScalarTests
{
    [Fact]
    public void Where_through_member_on_scalar_column_renders_length()
    {
        // x.Key1.Length: 'Length' on a scalar string column renders LEN over
        // the column (EF-parity Phase 2), for direct members too.
        var (sql, _) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Key1.Length > 3)
                .Set(x => x.Key2, 1)));

        Assert.Contains("LEN([Key1]) > @p", sql);
    }

    [Fact]
    public void Set_rhs_through_member_on_scalar_column_throws_not_part_of_model()
    {
        // x.CreatedAt.Date.Day: 'CreatedAt' is a scalar column; a chain through it must throw
        // rather than emit SQL against [CreatedAt].
        var ex = Assert.Throws<InvalidOperationException>(() => Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key2, x => x.CreatedAt.Date.Day))));

        Assert.Equal(
            "Property 'Item.Date' is not part of the EF model and cannot be used in bulk operations.",
            ex.Message);
    }
}
