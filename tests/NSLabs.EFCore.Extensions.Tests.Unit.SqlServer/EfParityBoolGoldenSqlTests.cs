using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// Phase 3 (EF-parity gaps): boolean string predicates as SET values and
// any-bool-root wrapping, per provider forms probed via EF ExecuteUpdate.
public class EfParityBoolGoldenSqlTests
{
    [Fact]
    public void BareContains_bool_target_renders_provider_bool_form()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Key1.Contains("A"))));
        Assert.Contains("[Active] = CASE WHEN [Key1] LIKE @p0 THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END", sql);
    }

    [Fact]
    public void TernaryContains_int_target_renders_case_when_like()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key3, x => x.Key1.Contains("A") ? 1 : 0)));
        Assert.Contains("CASE WHEN", sql);
        Assert.Contains("LIKE @p0", sql);
    }

    [Fact]
    public void BareEquals_bool_target_renders_provider_bool_form()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Key1.Equals("A"))));
        Assert.Contains("[Active] = CASE WHEN [Key1] = @p0 THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END", sql);
    }

    [Fact]
    public void BareComparison_bool_target_renders_provider_bool_form()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Key2 > 3)));
        Assert.Contains("[Active] = CASE WHEN [Key2] > @p0 THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END", sql);
    }

    [Fact]
    public void BareNot_bool_target_renders_provider_bool_form()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => !x.Active)));
        Assert.Contains("[Active] = CASE WHEN NOT ([Active] = 1) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END", sql);
    }

    [Fact]
    public void BareAnd_bool_target_renders_provider_bool_form()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Active && x.Key2 > 3)));
        Assert.Contains("[Active] = CASE WHEN ([Active] = 1 AND [Key2] > @p0) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END", sql);
    }

    [Fact]
    public void JsonBoolTernary_renders_case_when_json_bool()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<JsonEnumCustomer>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Name, x => x.Contact.Vip ? "y" : "n")));
        Assert.Contains("CASE WHEN CAST(JSON_VALUE([Contact], '$.Vip') AS bit) = @p", sql);
    }

    [Fact]
    public void JsonBoolPatch_computed_comparison_is_not_bool_wrapped()
    {
        // A predicate is not a value expression in T-SQL, so a predicate-shaped
        // JSON patch value cannot be emitted inside JSON_MODIFY on SqlServer.
        // EF rejects ExecuteUpdate on JSON-mapped owned types outright, the spec
        // excluded patch targets from bool wrapping, and Sqlite already throws
        // its SQL-sourced-bool guard here: SqlServer throws loudly too instead
        // of generating invalid SQL. (Ternary/constant bool patches still work.)
        var ex = Assert.Throws<NotSupportedException>(() => Harness.GenerateSingle(b => b.Update<JsonEnumCustomer>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Contact.Vip, x => x.Id > 1))));
        Assert.Contains("JSON", ex.Message);
    }

    [Fact]
    public void JsonBoolPatch_like_root_throws()
    {
        var ex = Assert.Throws<NotSupportedException>(() => Harness.GenerateSingle(b => b.Update<JsonEnumCustomer>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Contact.Vip, x => x.Name.Contains("A")))));
        Assert.Contains("JSON", ex.Message);
    }

    [Fact]
    public void JsonBoolPatch_ternary_predicate_branch_throws()
    {
        // A predicate in a ternary branch is still not a value expression in
        // T-SQL: CASE WHEN ... THEN [Id] > @p inside JSON_MODIFY is invalid,
        // so predicate-shaped branches throw like predicate roots. Ternaries
        // with constant branches (CASE WHEN ... THEN @p ELSE @p) still work.
        var ex = Assert.Throws<NotSupportedException>(() => Harness.GenerateSingle(b => b.Update<JsonEnumCustomer>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Contact.Vip, x => x.Id > 1 ? x.Id > 2 : false))));
        Assert.Contains("JSON", ex.Message);
    }

    [Fact]
    public void BareNullCheck_bool_target_renders_case_when_is_null()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Key1 == null)));
        Assert.Contains("[Active] = CASE WHEN [Key1] IS NULL THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END", sql);
    }

    [Fact]
    public void BareEqualsNull_bool_target_renders_case_when_is_null()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Active, x => x.Key1.Equals(null))));
        Assert.Contains("[Active] = CASE WHEN [Key1] IS NULL THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END", sql);
    }
}
