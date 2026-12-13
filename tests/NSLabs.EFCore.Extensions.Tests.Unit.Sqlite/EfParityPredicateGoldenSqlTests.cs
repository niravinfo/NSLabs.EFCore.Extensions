using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Unit.Sqlite;

// Phase 1 (EF-parity): JSON operands in Where predicate helpers via json_extract.
public class EfParityPredicateGoldenSqlTests
{
    [Fact]
    public void JsonInInt_renders_in_over_json_extract()
    {
        var zips = new[] { 1, 2 };
        var (sql, pars) = SqliteHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => zips.Contains(x.Contact.ZipCode))
            .Set(x => x.Name, "n")));
        Assert.Contains("json_extract(\"Contact\", '$.ZipCode') IN (", sql);
        var values = SqliteHarness.Params(pars).Values;
        Assert.Contains(1, values);
        Assert.Contains(2, values);
    }

    [Fact]
    public void JsonInNegated_renders_not_in_over_json_extract()
    {
        var zips = new[] { 1, 2 };
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => !zips.Contains(x.Contact.ZipCode))
            .Set(x => x.Name, "n")));
        Assert.Contains("json_extract(\"Contact\", '$.ZipCode') NOT IN (", sql);
    }

    [Fact]
    public void JsonContains_renders_like_over_json_extract()
    {
        var (sql, pars) = SqliteHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City.Contains("Aus"))
            .Set(x => x.Name, "n")));
        Assert.Contains("json_extract(\"Contact\", '$.City') LIKE @p", sql);
        Assert.Contains("%Aus%", pars.Select(p => p.Value?.ToString()).ToList());
    }

    [Fact]
    public void JsonStringEquals_renders_equal_over_json_extract()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City.Equals("Austin"))
            .Set(x => x.Name, "n")));
        Assert.Contains("json_extract(\"Contact\", '$.City') = @p", sql);
    }

    [Fact]
    public void JsonIsNullOrEmpty_renders_is_null_or_empty_over_json_extract()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => string.IsNullOrEmpty(x.Contact.City))
            .Set(x => x.Name, "n")));
        Assert.Contains("json_extract(\"Contact\", '$.City') IS NULL", sql);
        Assert.Contains("OR json_extract(\"Contact\", '$.City') = @p", sql);
    }

    [Fact]
    public void JsonIsNullOrWhiteSpace_renders_trim_over_json_extract()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => string.IsNullOrWhiteSpace(x.Contact.City))
            .Set(x => x.Name, "n")));
        Assert.Contains("json_extract(\"Contact\", '$.City') IS NULL", sql);
        Assert.Contains("TRIM(json_extract(\"Contact\", '$.City'))", sql);
    }

    [Fact]
    public void JsonEfLike_renders_like_over_json_extract()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => EF.Functions.Like(x.Contact.City, "A%"))
            .Set(x => x.Name, "n")));
        Assert.Contains("json_extract(\"Contact\", '$.City') LIKE @p", sql);
    }

    [Fact]
    public void JsonTimeOnlyIn_formats_values_with_ef_json_writer()
    {
        var times = new[] { new TimeOnly(10, 30) };
        var (sql, pars) = SqliteHarness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => times.Contains(x.Contact.At))
            .Set(x => x.Name, "n")));
        Assert.Contains("json_extract(\"Contact\", '$.At') IN (", sql);
        Assert.Contains("10:30:00.0000000", pars.Select(p => p.Value?.ToString()).ToList());
    }
}
