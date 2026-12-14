namespace NSLabs.EFCore.Extensions.Tests.Unit.Npgsql;

// Phase 5 (EF-parity gaps): Convert casts emit PostgreSQL ::type postfix
// casts (EF Npgsql spellings), matching the probe matrix.
public class EfParityCastGoldenSqlTests
{
    [Fact]
    public void DirectDoubleDiv_renders_postfix_casts()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (double)x.Key2 / x.Key3 > 1.5)
            .Set(x => x.Key3, 1)));
        Assert.Contains("\"Key2\"::double precision / \"Key3\"::double precision) > @p", sql);
    }

    [Fact]
    public void DirectDoubleCmp_renders_postfix_cast_and_keeps_double_parameter()
    {
        var (sql, pars) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (double)x.Key2 == 1.5)
            .Set(x => x.Key3, 1)));
        Assert.Contains("\"Key2\"::double precision = @p", sql);
        Assert.Contains(1.5d, NpgsqlHarness.Params(pars).Values);
    }

    [Fact]
    public void JsonDouble_renders_postfix_cast_over_json_cast()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => (double)x.Contact.ZipCode > 1.5)
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(\"Contact\"->>'ZipCode' AS integer)::double precision > @p", sql);
    }

    [Fact]
    public void NavIntCastInSet_renders_postfix_cast_over_subquery()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key3, x => (int)x.Order.Amount)));
        Assert.Contains("(SELECT", sql);
        Assert.Contains("::int", sql);
    }

    [Fact]
    public void DecimalCast_renders_postfix_numeric()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (decimal)x.Key2 > 3m)
            .Set(x => x.Key3, 1)));
        Assert.Contains("\"Key2\"::numeric > @p", sql);
    }

    [Fact]
    public void IntAndEnumNoOpCasts_render_no_cast()
    {
        var (sql1, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (int)x.Key2 == 3)
            .Set(x => x.Key3, 1)));
        Assert.DoesNotContain("::int", sql1);

        var (sql2, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (int)x.Status == 1)
            .Set(x => x.Key3, 1)));
        Assert.DoesNotContain("\"Status\"::", sql2);
    }

    [Fact]
    public void ObjectArrayContains_renders_plain_any_without_cast()
    {
        var objs = new object[] { 1, 2 };
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => objs.Contains(x.Key2))
            .Set(x => x.Key3, 1)));
        Assert.Contains("\"Key2\" = ANY (", sql);
        Assert.DoesNotContain("::", sql);
    }

    [Fact]
    public void ObjectCastEquality_renders_plain_column()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (object)x.Key1 == "a")
            .Set(x => x.Key3, 1)));
        Assert.Contains("\"Key1\" = @p", sql);
        Assert.DoesNotContain("::", sql);
    }
}
