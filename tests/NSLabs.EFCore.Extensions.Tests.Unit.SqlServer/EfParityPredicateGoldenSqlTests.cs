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
}
