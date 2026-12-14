namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// Phase 5 (EF-parity gaps): Convert casts emit real CASTs (parity everywhere,
// including direct columns), matching EF's probed forms.
public class EfParityCastGoldenSqlTests
{
    [Fact]
    public void FlattenedDoubleDiv_renders_casts_on_both_operands()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (double)x.Details.Zone / x.Key2 > 1.5)
            .Set(x => x.Key3, 1)));
        Assert.Contains("CAST([Details_Zone] AS float) / CAST([Key2] AS float)) > @p", sql);
    }

    [Fact]
    public void DirectDoubleCmp_renders_cast_and_keeps_double_parameter()
    {
        var (sql, pars) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (double)x.Key2 == 1.5)
            .Set(x => x.Key3, 1)));
        Assert.Contains("CAST([Key2] AS float) = @p", sql);
        Assert.Contains(1.5d, Harness.Params(pars).Values);
    }

    [Fact]
    public void JsonDouble_renders_double_cast_over_json_cast()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => (double)x.Contact.ZipCode > 1.5)
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(CAST(JSON_VALUE([Contact], '$.ZipCode') AS int) AS float) > @p", sql);
    }

    [Fact]
    public void NavIntCastInSet_renders_cast_over_subquery()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key3, x => (int)x.Order.Amount)));
        Assert.Contains("CAST((SELECT", sql);
        Assert.Contains("AS int)", sql);
    }

    [Fact]
    public void SetDiv_renders_casts_in_set()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key3, x => (int)((double)x.Details.Zone / x.Key2))));
        Assert.Contains("CAST((CAST([Details_Zone] AS float) / CAST([Key2] AS float)) AS int)", sql);
    }

    [Fact]
    public void MathCeilingChain_renders_nested_casts()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key2, x => (int)Math.Ceiling((double)x.Key2))));
        Assert.Contains("CAST(CEILING(CAST([Key2] AS float)) AS int)", sql);
    }

    [Fact]
    public void IntAndEnumNoOpCasts_render_no_cast()
    {
        var (sql1, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (int)x.Key2 == 3)
            .Set(x => x.Key3, 1)));
        Assert.DoesNotContain("CAST(", sql1);
        Assert.Contains("[Key2] = @p", sql1);

        var (sql2, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (int)x.Status == 1)
            .Set(x => x.Key3, 1)));
        Assert.DoesNotContain("CAST([Status]", sql2);
        Assert.Contains("[Status] = @p", sql2);
    }

    [Fact]
    public void ObjectArrayContains_renders_plain_in_without_cast()
    {
        var objs = new object[] { 1, 2 };
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => objs.Contains(x.Key2))
            .Set(x => x.Key3, 1)));
        Assert.Contains("[Key2] IN (", sql);
        Assert.DoesNotContain("CAST(", sql);
    }

    [Fact]
    public void ObjectCastEquality_renders_plain_column()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (object)x.Key1 == "a")
            .Set(x => x.Key3, 1)));
        Assert.Contains("[Key1] = @p", sql);
        Assert.DoesNotContain("CAST(", sql);
    }

    [Fact]
    public void ObjectCastInSetTernary_renders_plain_column()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key3, x => (object)x.Key1 == "a" ? 1 : 0)));
        Assert.Contains("CASE WHEN [Key1] = @p", sql);
        Assert.DoesNotContain("CAST(", sql);
    }

    [Fact]
    public void ObjectCastJsonEquality_renders_plain_json_read()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => (object)x.Contact.ZipCode == (object)123)
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(JSON_VALUE([Contact], '$.ZipCode') AS int) = @p", sql);
        Assert.DoesNotContain("AS float", sql);
    }

    [Fact]
    public void ObjectCastFlattenedEquality_renders_plain_column()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (object)x.Details.Zone == (object)2)
            .Set(x => x.Key3, 1)));
        Assert.Contains("[Details_Zone] = @p", sql);
        Assert.DoesNotContain("CAST(", sql);
    }
}
