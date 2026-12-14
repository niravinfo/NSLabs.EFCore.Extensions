using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// Phase 1 (EF-parity): JSON operands in Where predicate helpers (IN, LIKE family,
// IsNullOrEmpty/WhiteSpace, EF.Functions.Like), matching EF's JSON_VALUE translation.
public class EfParityPredicateGoldenSqlTests
{
    private static readonly string[] Zips = { "78701" };

    [Fact]
    public void JsonInInt_renders_in_over_json_value()
    {
        var zips = new[] { 1, 2 };
        var (sql, pars) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => zips.Contains(x.Contact.ZipCode))
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(JSON_VALUE([Contact], '$.ZipCode') AS int) IN (", sql);
        var values = Harness.Params(pars).Values;
        Assert.Contains(1, values);
        Assert.Contains(2, values);
    }

    [Fact]
    public void JsonInIntStatic_renders_in_over_json_value()
    {
        var zips = new[] { 7 };
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => Enumerable.Contains(zips, x.Contact.ZipCode))
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(JSON_VALUE([Contact], '$.ZipCode') AS int) IN (", sql);
    }

    [Fact]
    public void JsonInNegated_renders_not_in_over_json_value()
    {
        var zips = new[] { 1, 2 };
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => !zips.Contains(x.Contact.ZipCode))
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(JSON_VALUE([Contact], '$.ZipCode') AS int) NOT IN (", sql);
    }

    [Fact]
    public void JsonInString_renders_in_over_json_value()
    {
        var cities = new[] { "Austin" };
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => cities.Contains(x.Contact.City))
            .Set(x => x.Name, "n")));
        Assert.Contains("JSON_VALUE([Contact], '$.City') IN (", sql);
    }

    [Fact]
    public void JsonContains_renders_like_over_json_value()
    {
        var (sql, pars) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City.Contains("Aus"))
            .Set(x => x.Name, "n")));
        Assert.Contains("JSON_VALUE([Contact], '$.City') LIKE @p", sql);
        Assert.Contains("%Aus%", pars.Select(p => p.Value?.ToString()).ToList());
    }

    [Fact]
    public void JsonStartsWithEndsWith_render_like_over_json_value()
    {
        var (sql1, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City.StartsWith("Aus"))
            .Set(x => x.Name, "n")));
        Assert.Contains("JSON_VALUE([Contact], '$.City') LIKE @p", sql1);

        var (sql2, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City.EndsWith("tin"))
            .Set(x => x.Name, "n")));
        Assert.Contains("JSON_VALUE([Contact], '$.City') LIKE @p", sql2);
    }

    [Fact]
    public void JsonStringEquals_renders_equal_over_json_value()
    {
        var (sql, pars) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City.Equals("Austin"))
            .Set(x => x.Name, "n")));
        Assert.Contains("JSON_VALUE([Contact], '$.City') = @p", sql);
        Assert.Contains("Austin", Harness.Params(pars).Values.Select(v => v?.ToString()).ToList());
    }

    [Fact]
    public void JsonIsNullOrEmpty_renders_is_null_or_empty_over_json_value()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => string.IsNullOrEmpty(x.Contact.City))
            .Set(x => x.Name, "n")));
        Assert.Contains("JSON_VALUE([Contact], '$.City') IS NULL", sql);
        Assert.Contains("OR JSON_VALUE([Contact], '$.City') = @p", sql);
    }

    [Fact]
    public void JsonIsNullOrWhiteSpace_renders_trim_over_json_value()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => string.IsNullOrWhiteSpace(x.Contact.City))
            .Set(x => x.Name, "n")));
        Assert.Contains("JSON_VALUE([Contact], '$.City') IS NULL", sql);
        Assert.Contains("LTRIM(RTRIM(JSON_VALUE([Contact], '$.City')))", sql);
    }

    [Fact]
    public void JsonEfLike_renders_like_over_json_value()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => EF.Functions.Like(x.Contact.City, "A%"))
            .Set(x => x.Name, "n")));
        Assert.Contains("JSON_VALUE([Contact], '$.City') LIKE @p", sql);
    }

    [Fact]
    public void JsonTimeOnlyIn_renders_in_over_json_value()
    {
        var times = new[] { new TimeOnly(10, 30) };
        var (sql, _) = Harness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => times.Contains(x.Contact.At))
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(JSON_VALUE([Contact], '$.At') AS time) IN (", sql);
    }

    [Fact]
    public void WholeContainerInOperand_throws_naming_container()
    {
        var contacts = new List<ContactInfo>();
        var ex = Assert.Throws<NotSupportedException>(() => Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => contacts.Contains(x.Contact))
            .Set(x => x.Name, "n"))));
        Assert.Contains("whole", ex.Message);
        Assert.Contains("container", ex.Message);
    }

    [Fact]
    public void NavigationStringHelper_throws_navigation_diagnostic()
    {
        var ex = Assert.Throws<NotSupportedException>(() => Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Order.OrderNo.Contains("a"))
            .Set(x => x.Key3, 1))));
        Assert.Contains("navigation", ex.Message);
    }

    [Fact]
    public void WhereArithJson_renders_arithmetic_over_json_value()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.ZipCode + 1 > 5)
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(JSON_VALUE([Contact], '$.ZipCode') AS int) + @p", sql);
    }

    [Fact]
    public void WhereMathAbsDirect_renders_abs()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => Math.Abs(x.Key2) > 3)
            .Set(x => x.Key3, 1)));
        Assert.Contains("ABS([Key2]) > @p", sql);
    }

    [Fact]
    public void WhereMathAbsJsonDecimal_renders_abs_over_json_value()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => Math.Abs(x.Contact.Amount) > 3m)
            .Set(x => x.Name, "n")));
        Assert.Contains("ABS(CAST(JSON_VALUE([Contact], '$.Amount') AS decimal(18,2))) > @p", sql);
    }

    [Fact]
    public void WhereStringToUpperDirect_renders_upper()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Key1.ToUpper() == "X")
            .Set(x => x.Key3, 1)));
        Assert.Contains("UPPER([Key1]) = @p", sql);
    }

    [Fact]
    public void WhereStringLengthDirectAndJson_renders_len()
    {
        var (sql1, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Key1.Length > 3)
            .Set(x => x.Key3, 1)));
        Assert.Contains("LEN([Key1]) > @p", sql1);

        var (sql2, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City.Length > 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("LEN(JSON_VALUE([Contact], '$.City')) > @p", sql2);
    }

    [Fact]
    public void WhereNegate_renders_unary_minus()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => -x.Key2 < 3)
            .Set(x => x.Key3, 1)));
        Assert.Contains("-[Key2] < @p", sql);
    }

    [Fact]
    public void WhereCoalesce_renders_coalesce()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => (x.Details.City ?? "x") == "y")
            .Set(x => x.Key3, 1)));
        Assert.Contains("COALESCE([Details_City], @p", sql);
    }

    [Fact]
    public void ClosureToUpperContains_renders_like_over_upper()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Key1.ToUpper().Contains("A"))
            .Set(x => x.Key3, 1)));
        Assert.Contains("UPPER([Key1]) LIKE @p", sql);
    }

    [Fact]
    public void ClosureInOverArith_renders_in_over_arithmetic()
    {
        var sixes = new[] { 6 };
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => sixes.Contains(x.Key2 + 1))
            .Set(x => x.Key3, 1)));
        Assert.Contains("([Key2] + @p1) IN (@p2)", sql);
    }

    [Fact]
    public void ConcatWhereJson_renders_coalesce_wrapped_plus()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Contact.City + "a" == "x")
            .Set(x => x.Name, "n")));
        Assert.Contains("COALESCE(JSON_VALUE([Contact], '$.City'),", sql);
        Assert.Contains(" + @p", sql);
    }

    [Fact]
    public void ConcatWhereMethod_renders_trim_plus()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Key1.Trim() + "a" == "x")
            .Set(x => x.Key3, 1)));
        Assert.Contains("LTRIM(RTRIM([Key1])) + @p", sql);
    }

    [Fact]
    public void ConcatSetJson_renders_coalesce_wrapped_plus()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Name, x => x.Contact.City + "a")));
        Assert.Contains("COALESCE(JSON_VALUE([Contact], '$.City'),", sql);
    }

    [Fact]
    public void ConcatSetMethodAndNested_render_plus_chain()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key1, x => x.Key1.Trim() + "a")));
        Assert.Contains("LTRIM(RTRIM([Key1])) + @p", sql);

        var (sql2, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key1, x => x.Key1 + x.Details.Street + "a")));
        Assert.Contains("([Key1] + [Details_Street]) + @p", sql2);
    }

    [Fact]
    public void LargeComputedIn_renders_slow_path_not_openjson()
    {
        var zips = Enumerable.Range(1, 101).ToArray();
        var (sql, pars) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => zips.Contains(x.Key2 + 1))
            .Set(x => x.Key3, 1)));
        Assert.DoesNotContain("OPENJSON", sql);
        Assert.Contains("([Key2] + @p1) IN (", sql);
        Assert.Equal(103, pars.Count);
    }

    [Fact]
    public void LargeYearIn_renders_slow_path_not_openjson()
    {
        var years = Enumerable.Range(2000, 101).ToArray();
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => years.Contains(x.CreatedAt.Year))
            .Set(x => x.Key3, 1)));
        Assert.DoesNotContain("OPENJSON", sql);
        Assert.Contains("DATEPART(year, [CreatedAt]) IN (", sql);
    }

    [Fact]
    public void NullContainingComputedIn_emits_operand_twice()
    {
        var offset = 5;
        var values = new List<int?> { 1, null };
        var (sql, pars) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => values.Contains(x.ParentId + offset))
            .Set(x => x.Key3, 1)));
        Assert.Contains("OR", sql);
        Assert.Equal(4, pars.Count);
    }

    [Fact]
    public void JsonConcatCoalesce_emits_no_parameter_for_literal()
    {
        var (sql, pars) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Name, x => x.Contact.City + "a")));
        Assert.Contains("COALESCE(JSON_VALUE([Contact], '$.City'), '')", sql);
        Assert.Equal(2, pars.Count);
    }

    [Fact]
    public void WhereEqualsNull_renders_is_null()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Key1.Equals(null))
            .Set(x => x.Key3, 1)));
        Assert.Contains("[Key1] IS NULL", sql);
    }
}
