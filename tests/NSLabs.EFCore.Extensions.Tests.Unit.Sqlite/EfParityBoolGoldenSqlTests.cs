using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Unit.Sqlite;

// Phase 3 (EF-parity gaps): boolean string predicates as SET values and
// any-bool-root wrapping, per provider forms probed via EF ExecuteUpdate.
public class EfParityBoolGoldenSqlTests
{
    [Fact]
    public void BareContains_bool_target_renders_provider_bool_form()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Key1.Contains("A"))));
        Assert.Contains("\"Active\" = \"Key1\" LIKE @p0", sql);
    }

    [Fact]
    public void TernaryContains_int_target_renders_case_when_like()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key3, x => x.Key1.Contains("A") ? 1 : 0)));
        Assert.Contains("CASE WHEN", sql);
        Assert.Contains("LIKE @p0", sql);
    }

    [Fact]
    public void BareEquals_bool_target_renders_provider_bool_form()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Key1.Equals("A"))));
        Assert.Contains("\"Active\" = \"Key1\" = @p0", sql);
    }

    [Fact]
    public void BareComparison_bool_target_renders_provider_bool_form()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Key2 > 3)));
        Assert.Contains("\"Active\" = \"Key2\" > @p0", sql);
    }

    [Fact]
    public void BareNot_bool_target_renders_provider_bool_form()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => !x.Active)));
        Assert.Contains("\"Active\" = NOT (\"Active\" = 1)", sql);
    }

    [Fact]
    public void BareAnd_bool_target_renders_provider_bool_form()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Active && x.Key2 > 3)));
        Assert.Contains("\"Active\" = (\"Active\" = 1 AND \"Key2\" > @p0)", sql);
    }

    [Fact]
    public void JsonBoolTernary_renders_case_when_json_bool()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<JsonEnumCustomer>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Name, x => x.Contact.Vip ? "y" : "n")));
        Assert.Contains("CASE WHEN json_extract(\"Contact\", '$.Vip') = @p", sql);
    }

    [Fact]
    public void JsonBoolPatch_computed_comparison_is_not_bool_wrapped()
    {
        // Pre-existing SQLite guard (unchanged by bool-root wrapping, which
        // does not apply to JSON patch values): a SQL-sourced bool carries
        // SQLite storage format (1/0), not EF's JSON format.
        var ex = Assert.Throws<NotSupportedException>(() => SqliteHarness.GenerateSingle(b => b.Update<JsonEnumCustomer>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Contact.Vip, x => x.Id > 1))));
        Assert.Contains("SQL-sourced bool", ex.Message);
    }

    [Fact]
    public void BareNullCheck_bool_target_renders_bare_is_null()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Key1 == null)));
        Assert.Contains("\"Active\" = \"Key1\" IS NULL", sql);
    }
}
