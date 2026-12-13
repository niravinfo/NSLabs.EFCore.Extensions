using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Unit.Npgsql;

// Phase 1 (EF-parity): JSON operands in Where predicate helpers via ->> extraction.
public class EfParityPredicateGoldenSqlTests
{
    [Fact]
    public void JsonInInt_renders_any_over_cast_json_extract()
    {
        var zips = new[] { 1, 2 };
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => zips.Contains(x.Contact.ZipCode))
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(\"Contact\"->>'ZipCode' AS integer) = ANY (", sql);
    }

    [Fact]
    public void JsonInNegated_renders_not_any_over_cast_json_extract()
    {
        var zips = new[] { 1, 2 };
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => !zips.Contains(x.Contact.ZipCode))
            .Set(x => x.Name, "n")));
        Assert.Contains("NOT (CAST(\"Contact\"->>'ZipCode' AS integer) = ANY (", sql);
    }

    [Fact]
    public void JsonContains_renders_like_over_json_extract()
    {
        var (sql, pars) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City.Contains("Aus"))
            .Set(x => x.Name, "n")));
        Assert.Contains("\"Contact\"->>'City' LIKE @p", sql);
        Assert.Contains("%Aus%", pars.Select(p => p.Value?.ToString()).ToList());
    }

    [Fact]
    public void JsonStringEquals_renders_equal_over_json_extract()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City.Equals("Austin"))
            .Set(x => x.Name, "n")));
        Assert.Contains("\"Contact\"->>'City' = @p", sql);
    }

    [Fact]
    public void JsonIsNullOrEmpty_renders_is_null_or_empty_over_json_extract()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => string.IsNullOrEmpty(x.Contact.City))
            .Set(x => x.Name, "n")));
        Assert.Contains("\"Contact\"->>'City' IS NULL", sql);
        Assert.Contains("OR \"Contact\"->>'City' = @p", sql);
    }

    [Fact]
    public void JsonEfLike_renders_like_over_json_extract()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => EF.Functions.Like(x.Contact.City, "A%"))
            .Set(x => x.Name, "n")));
        Assert.Contains("\"Contact\"->>'City' LIKE @p", sql);
    }

    [Fact]
    public void JsonTimeOnlyIn_renders_any_over_cast_json_extract()
    {
        var times = new[] { new TimeOnly(10, 30) };
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => times.Contains(x.Contact.At))
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(\"Contact\"->>'At' AS time without time zone) = ANY (", sql);
    }
}
