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
    public void Set_rhs_through_member_on_scalar_column_renders_datepart_chain()
    {
        // x.CreatedAt.Date.Day: date parts compose through the scalar chain
        // (EF-parity Phase 4): DATEPART over CONVERT(date, ...).
        var (sql, _) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key2, x => x.CreatedAt.Date.Day)));

        Assert.Contains("DATEPART(day, CONVERT(date, [CreatedAt]))", sql);
    }

    [Fact]
    public void Set_rhs_through_unsupported_member_on_scalar_column_throws_naming_scalar()
    {
        // x.CreatedAt.Kind: 'Kind' is not a supported part; the diagnostic must
        // name the mapped scalar instead of claiming it is missing from the model.
        var ex = Assert.Throws<InvalidOperationException>(() => Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key2, x => (int)x.CreatedAt.Kind))));

        Assert.Contains("Item.CreatedAt", ex.Message);
        Assert.Contains("scalar", ex.Message);
        Assert.DoesNotContain("is not part of the EF model", ex.Message);
    }
}
