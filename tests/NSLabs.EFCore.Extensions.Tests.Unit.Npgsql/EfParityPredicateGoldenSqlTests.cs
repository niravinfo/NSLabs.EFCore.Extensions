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

    [Fact]
    public void WhereArithJson_renders_arithmetic_over_cast_json_extract()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.ZipCode + 1 > 5)
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(\"Contact\"->>'ZipCode' AS integer) + @p", sql);
    }

    [Fact]
    public void WhereMathAbsDirect_renders_abs()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => Math.Abs(x.Key2) > 3)
            .Set(x => x.Key3, 1)));
        Assert.Contains("ABS(\"Key2\") > @p", sql);
    }

    [Fact]
    public void WhereMathAbsJsonDecimal_renders_abs_over_cast_json_extract()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => Math.Abs(x.Contact.Amount) > 3m)
            .Set(x => x.Name, "n")));
        Assert.Contains("ABS(CAST(\"Contact\"->>'Amount' AS numeric)) > @p", sql);
    }

    [Fact]
    public void WhereStringToUpperDirect_renders_upper()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Key1.ToUpper() == "X")
            .Set(x => x.Key3, 1)));
        Assert.Contains("UPPER(\"Key1\") = @p", sql);
    }

    [Fact]
    public void WhereStringLengthDirectAndJson_renders_char_length()
    {
        var (sql1, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Key1.Length > 3)
            .Set(x => x.Key3, 1)));
        Assert.Contains("CHAR_LENGTH(\"Key1\") > @p", sql1);

        var (sql2, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City.Length > 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("CHAR_LENGTH(\"Contact\"->>'City') > @p", sql2);
    }

    [Fact]
    public void WhereNegate_renders_unary_minus()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => -x.Key2 < 3)
            .Set(x => x.Key3, 1)));
        Assert.Contains("-\"Key2\" < @p", sql);
    }

    [Fact]
    public void WhereCoalesce_renders_coalesce()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (x.Details.City ?? "x") == "y")
            .Set(x => x.Key3, 1)));
        Assert.Contains("COALESCE(\"Details_City\", @p", sql);
    }

    [Fact]
    public void ClosureToUpperContains_renders_like_over_upper()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Key1.ToUpper().Contains("A"))
            .Set(x => x.Key3, 1)));
        Assert.Contains("UPPER(\"Key1\") LIKE @p", sql);
    }

    [Fact]
    public void ClosureInOverArith_renders_any_over_arithmetic()
    {
        var sixes = new[] { 6 };
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => sixes.Contains(x.Key2 + 1))
            .Set(x => x.Key3, 1)));
        Assert.Contains("(\"Key2\" + @p", sql);
        Assert.Contains("= ANY (", sql);
    }

    [Fact]
    public void ConcatWhereJson_renders_coalesce_wrapped_concat()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City + "a" == "x")
            .Set(x => x.Name, "n")));
        Assert.Contains("COALESCE(\"Contact\"->>'City',", sql);
        Assert.Contains("|| @p", sql);
    }

    [Fact]
    public void ConcatWhereMethod_renders_trim_concat()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Key1.Trim() + "a" == "x")
            .Set(x => x.Key3, 1)));
        Assert.Contains("TRIM(\"Key1\") || @p", sql);
    }

    [Fact]
    public void ConcatSetJson_renders_coalesce_wrapped_concat()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Name, x => x.Contact.City + "a")));
        Assert.Contains("COALESCE(\"Contact\"->>'City',", sql);
        Assert.Contains("|| @p", sql);
    }

    [Fact]
    public void ConcatSetMethodAndNested_render_concat_chain()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key1, x => x.Key1.Trim() + "a")));
        Assert.Contains("TRIM(\"Key1\") || @p", sql);

        var (sql2, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key1, x => x.Key1 + x.Details.Street + "a")));
        Assert.Equal(2, sql2.Split("||").Length - 1);
    }
}
