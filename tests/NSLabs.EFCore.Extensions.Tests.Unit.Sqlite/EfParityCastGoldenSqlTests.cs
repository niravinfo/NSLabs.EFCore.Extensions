namespace NSLabs.EFCore.Extensions.Tests.Unit.Sqlite;

// Phase 5 (EF-parity gaps): Convert casts emit CAST AS REAL/INTEGER/TEXT
// (EF Sqlite spellings), matching the probe matrix.
public class EfParityCastGoldenSqlTests
{
    [Fact]
    public void FlattenedDoubleDiv_renders_casts_on_both_operands()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (double)x.Details.Zone / x.Key2 > 1.5)
            .Set(x => x.Key3, 1)));
        Assert.Contains("CAST(\"Details_Zone\" AS REAL) / CAST(\"Key2\" AS REAL)) > @p", sql);
    }

    [Fact]
    public void DirectDoubleCmp_renders_cast_and_keeps_double_parameter()
    {
        var (sql, pars) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (double)x.Key2 == 1.5)
            .Set(x => x.Key3, 1)));
        Assert.Contains("CAST(\"Key2\" AS REAL) = @p", sql);
        Assert.Contains(1.5d, SqliteHarness.Params(pars).Values);
    }

    [Fact]
    public void JsonDouble_renders_single_cast_over_json_extract()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => (double)x.Contact.ZipCode > 1.5)
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(json_extract(\"Contact\", '$.ZipCode') AS REAL) > @p", sql);
    }

    [Fact]
    public void NavIntCastInSet_renders_cast_over_subquery()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key3, x => (int)x.Order.Amount)));
        Assert.Contains("CAST((SELECT", sql);
        Assert.Contains("AS INTEGER)", sql);
    }

    [Fact]
    public void DecimalCast_renders_cast_as_text()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (decimal)x.Key2 > 3m)
            .Set(x => x.Key3, 1)));
        Assert.Contains("CAST(\"Key2\" AS NUMERIC) > @p", sql);
    }

    [Fact]
    public void IntAndEnumNoOpCasts_render_no_cast()
    {
        var (sql1, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (int)x.Key2 == 3)
            .Set(x => x.Key3, 1)));
        Assert.DoesNotContain("CAST(", sql1);

        var (sql2, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (int)x.Status == 1)
            .Set(x => x.Key3, 1)));
        Assert.DoesNotContain("CAST(\"Status\"", sql2);
    }

    [Fact]
    public void ObjectCastEquality_renders_plain_column()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (object)x.Key1 == "a")
            .Set(x => x.Key3, 1)));
        Assert.Contains("\"Key1\" = @p", sql);
        Assert.DoesNotContain("CAST(", sql);
    }

    [Fact]
    public void ObjectArrayContains_renders_plain_in_without_cast()
    {
        var objs = new object[] { 1, 2 };
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => objs.Contains(x.Key2))
            .Set(x => x.Key3, 1)));
        Assert.Contains("\"Key2\" IN (", sql);
        Assert.DoesNotContain("CAST(", sql);
    }
}
