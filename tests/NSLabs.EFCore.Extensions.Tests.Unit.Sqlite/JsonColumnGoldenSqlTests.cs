using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.Sqlite;

// Task 7 mirror of the SqlServer JsonColumnGoldenSqlTests: JSON column path reads in
// computed SET RHS and Where, via SQLite's json_extract over the owned-ToJson container
// column. Typed (non-string) reads are NOT cast: SQLite's flexible storage typing means
// json_extract already returns the JSON value's natural type (numbers read as INTEGER,
// strings as TEXT), so EF-style CAST wrappers would be a no-op; this is the pinned
// provider divergence from SQL Server's CAST(JSON_VALUE(...) AS {type}).
public class JsonColumnGoldenSqlTests
{
    [Fact]
    public void Json_string_read_in_SET()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.City)));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = json_extract(\"Contact\", '$.City') " +
            "WHERE \"Id\" = @p0;",
            sql);

        // The JSON read contributes 0 parameters; the only param is the Where.
        var p0 = Assert.Single(parameters);
        Assert.Equal("@p0", p0.Name);
        Assert.Equal(1, p0.Value);
    }

    [Fact]
    public void Json_nonstring_read_is_not_cast()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.ZipCode == 5)
                .Set(x => x.Name, "z")));

        // SQLite verdict: no CAST. json_extract returns INTEGER for JSON numbers, and
        // comparisons coerce per SQLite's column affinity rules, so a cast would be a no-op
        // (and unlike SQL Server there is no fixed-typed JSON_VALUE nvarchar to escape).
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.ZipCode') = @p1;",
            sql);
        var p = SqliteHarness.Params(parameters);
        Assert.Equal("z", p["@p0"]);
        Assert.Equal(5, p["@p1"]);
    }

    [Fact]
    public void Json_read_in_Where()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City == "Portland")
                .Set(x => x.Name, "renamed")));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.City') = @p1;",
            sql);

        var p = SqliteHarness.Params(parameters);
        Assert.Equal("renamed", p["@p0"]);
        Assert.Equal("Portland", p["@p1"]);
    }

    [Fact]
    public void Json_methods_compose()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.Email.ToUpper())));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = UPPER(json_extract(\"Contact\", '$.Email')) " +
            "WHERE \"Id\" = @p0;",
            sql);
    }

    [Fact]
    public void Null_container_is_untouched()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.City ?? x.Name)));

        // The user's own ?? becomes the ONE COALESCE; the library never injects one
        // for a possibly-NULL container column (json_extract over NULL container is NULL).
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = COALESCE(json_extract(\"Contact\", '$.City'), \"Name\") " +
            "WHERE \"Id\" = @p0;",
            sql);
    }

    // SQL three-valued logic; a bare json_extract(...) = @null comparison is UNKNOWN for
    // every row and matches nothing; == null over a JSON read translates to IS NULL.
    [Fact]
    public void Json_null_equality_in_Where_is_IS_NULL()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City == null)
                .Set(x => x.Name, "a")));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.City') IS NULL;",
            sql);
        Assert.Single(parameters);
    }

    [Fact]
    public void Json_notnull_equality_in_Where_is_IS_NOT_NULL()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City != null)
                .Set(x => x.Name, "a")));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.City') IS NOT NULL;",
            sql);
    }

    [Fact]
    public void Json_null_comparison_in_SET_rhs_is_IS_NULL_test()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.City == null ? "yes" : "no")));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = CASE WHEN json_extract(\"Contact\", '$.City') IS NULL THEN @p0 ELSE @p1 END " +
            "WHERE \"Id\" = @p2;",
            sql);
        var p = SqliteHarness.Params(parameters);
        Assert.Equal("yes", p["@p0"]);
        Assert.Equal("no", p["@p1"]);
        Assert.Equal(1, p["@p2"]);
    }

    // A JSON scalar is terminal; a member hanging off it must not silently truncate the chain.
    [Fact]
    public void Json_scalar_followed_by_member_throws()
    {
        var ex = Record.Exception(() => SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City.Length == 3)
                .Set(x => x.Name, "a"))));

        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("is not part of the EF model", ex.Message);
        Assert.Contains("Length", ex.Message);
    }

    // Enum-as-string JSON scalar: EF stores "Shipped" (TEXT) in the JSON document, so the
    // comparison parameter must go through the property's value converter, exactly like a
    // column comparison; a raw enum parameter can never match the stored text.
    [Fact]
    public void Json_enum_as_string_equality_in_Where_converts_parameter()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Contact.Status == OrderStatus.Shipped)
                .Set(x => x.Name, "z")));

        Assert.Equal(
            "UPDATE \"JsonEnumCustomers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.Status') = @p1;",
            sql);
        var p = SqliteHarness.Params(parameters);
        Assert.Equal("z", p["@p0"]);
        Assert.Equal("Shipped", p["@p1"]);
    }

    // Bare bool JSON read in a boolean context: wrapped as a comparison against one
    // typed TRUE parameter (a raw read is legal-in-SQLite but invalid on SQL Server; the
    // comparison shapes agree across all three providers).
    [Fact]
    public void Json_bool_read_in_Where_compares_to_true()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Contact.Vip)
                .Set(x => x.Name, "vip")));

        Assert.Equal(
            "UPDATE \"JsonEnumCustomers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.Vip') = @p1;",
            sql);
        var p = SqliteHarness.Params(parameters);
        Assert.Equal("vip", p["@p0"]);
        Assert.Equal(true, p["@p1"]);
    }

    [Fact]
    public void Json_enum_as_string_equality_in_SET_rhs_converts_parameter()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.Status == OrderStatus.Shipped ? "yes" : "no")));

        Assert.Equal(
            "UPDATE \"JsonEnumCustomers\" SET \"Name\" = CASE WHEN json_extract(\"Contact\", '$.Status') = @p0 THEN @p1 ELSE @p2 END " +
            "WHERE \"Id\" = @p3;",
            sql);
        var p = SqliteHarness.Params(parameters);
        Assert.Equal("Shipped", p["@p0"]);
        Assert.Equal("yes", p["@p1"]);
        Assert.Equal("no", p["@p2"]);
        Assert.Equal(1, p["@p3"]);
    }

    [Fact]
    public void Json_enum_as_string_relational_in_Where_converts_parameter()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Contact.Status < OrderStatus.Delivered)
                .Set(x => x.Name, "z")));

        Assert.Equal(
            "UPDATE \"JsonEnumCustomers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.Status') < @p1;",
            sql);
        var p = SqliteHarness.Params(parameters);
        Assert.Equal("Delivered", p["@p1"]);
    }

    [Fact]
    public void Json_enum_as_string_relational_in_SET_rhs_converts_parameter()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.Status < OrderStatus.Delivered ? "yes" : "no")));

        Assert.Equal(
            "UPDATE \"JsonEnumCustomers\" SET \"Name\" = CASE WHEN json_extract(\"Contact\", '$.Status') < @p0 THEN @p1 ELSE @p2 END " +
            "WHERE \"Id\" = @p3;",
            sql);
        var p = SqliteHarness.Params(parameters);
        Assert.Equal("Delivered", p["@p0"]);
    }

    // Typed JSON scalars whose EF SQLite JSON-writer format differs from the
    // Microsoft.Data.Sqlite ADO binder format (TimeOnly always writes fixed
    // .fffffff; TimeSpan writes unpadded hours). The comparison parameter must be
    // formatted exactly as EF writes the JSON scalar, or equality can never match:
    // stored "10:30:00.0000000" vs binder "10:30:00", stored "1:30:30" vs binder
    // "01:30:30". DateTime/decimal need no formatting (both formats coincide).
    [Fact]
    public void Json_timeonly_equality_formats_parameter_like_ef_json_writer()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<TypedJsonCustomer>(op => op
                .Where(x => x.Contact!.At == new TimeOnly(10, 30, 0))
                .Set(x => x.Name, "z")));

        Assert.Equal(
            "UPDATE \"TypedJsonCustomers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.At') = @p1;",
            sql);
        Assert.Equal("10:30:00.0000000", SqliteHarness.Params(parameters)["@p1"]);
    }

    [Fact]
    public void Json_timespan_equality_formats_parameter_like_ef_json_writer()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<TypedJsonCustomer>(op => op
                .Where(x => x.Contact!.Span == TimeSpan.FromMinutes(90.5))
                .Set(x => x.Name, "z")));

        Assert.Equal(
            "UPDATE \"TypedJsonCustomers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.Span') = @p1;",
            sql);
        Assert.Equal("1:30:30", SqliteHarness.Params(parameters)["@p1"]);
    }

    [Fact]
    public void Json_timeonly_relational_reversed_in_SET_rhs_formats_parameter()
    {
        var at = new TimeOnly(11, 0, 0);
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<TypedJsonCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => at > x.Contact!.At ? "yes" : "no")));

        Assert.Equal(
            "UPDATE \"TypedJsonCustomers\" SET \"Name\" = CASE WHEN @p0 > json_extract(\"Contact\", '$.At') THEN @p1 ELSE @p2 END " +
            "WHERE \"Id\" = @p3;",
            sql);
        Assert.Equal("11:00:00.0000000", SqliteHarness.Params(parameters)["@p0"]);
    }

    // Pins for the types that already compare correctly on SQLite: EF's JSON
    // writer stores DateTime/decimal provider strings in exactly the format the
    // ADO binder produces, so the parameter stays the raw CLR value and no CAST
    // or reformatting is applied (verified against EF 10/11 owned+complex docs).
    [Fact]
    public void Json_datetime_equality_keeps_clr_parameter()
    {
        var created = new DateTime(2026, 1, 15, 10, 30, 0, DateTimeKind.Utc).AddTicks(1200000);
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<TypedJsonCustomer>(op => op
                .Where(x => x.Contact!.Created == created)
                .Set(x => x.Name, "z")));

        Assert.Equal(
            "UPDATE \"TypedJsonCustomers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.Created') = @p1;",
            sql);
        Assert.Equal(created, SqliteHarness.Params(parameters)["@p1"]);
    }

    [Fact]
    public void Json_decimal_equality_keeps_clr_parameter()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<TypedJsonCustomer>(op => op
                .Where(x => x.Contact!.Amount == 100.00m)
                .Set(x => x.Name, "z")));

        Assert.Equal(
            "UPDATE \"TypedJsonCustomers\" SET \"Name\" = @p0 " +
            "WHERE json_extract(\"Contact\", '$.Amount') = @p1;",
            sql);
        Assert.Equal(100.00m, SqliteHarness.Params(parameters)["@p1"]);
    }
}
