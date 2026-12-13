using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.Npgsql;

// Task 8 mirror of the SqlServer/Sqlite JsonColumnGoldenSqlTests: JSON column path reads in
// computed SET RHS and Where, via PostgreSQL's ->> text extraction over the owned-ToJson
// jsonb container column. Typed (non-string) reads ARE cast: unlike SQLite's flexible
// typing, "Contact"->>'ZipCode' yields text and a text = integer comparison errors in PG, so
// the read is CAST("Contact"->>'ZipCode' AS integer); mirroring both SQL Server's typed-
// read cast and npgsql/efcore.pg's own typed extraction behavior (efcore.pg#3784).
public class JsonColumnGoldenSqlTests
{
    [Fact]
    public void Json_string_read_in_SET()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.City)));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = \"Contact\"->>'City' " +
            "WHERE \"Id\" = @p0;",
            sql);

        // The JSON read contributes 0 parameters; the only param is the Where.
        var p0 = Assert.Single(parameters);
        Assert.Equal("@p0", p0.Name);
        Assert.Equal(1, p0.Value);
    }

    [Fact]
    public void Json_nonstring_read_is_cast()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.ZipCode == 5)
                .Set(x => x.Name, "z")));

        // PostgreSQL verdict: CAST is required. ->>'ZipCode' returns text and PG has no
        // implicit text/integer comparison operator, so a bare comparison would error at
        // execution. The cast mirrors npgsql/efcore.pg's own typed extraction and the
        // SQL Server tier's CAST(JSON_VALUE(...) AS int) shape.
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0 " +
            "WHERE CAST(\"Contact\"->>'ZipCode' AS integer) = @p1;",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("z", p["@p0"]);
        Assert.Equal(5, p["@p1"]);
    }

    [Fact]
    public void Json_read_in_Where()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City == "Portland")
                .Set(x => x.Name, "renamed")));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0 " +
            "WHERE \"Contact\"->>'City' = @p1;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("renamed", p["@p0"]);
        Assert.Equal("Portland", p["@p1"]);
    }

    [Fact]
    public void Json_methods_compose()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.Email.ToUpper())));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = UPPER(\"Contact\"->>'Email') " +
            "WHERE \"Id\" = @p0;",
            sql);
    }

    [Fact]
    public void Null_container_is_untouched()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.City ?? x.Name)));

        // The user's own ?? becomes the ONE COALESCE; the library never injects one
        // for a possibly-NULL container column (->> over NULL container is NULL).
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = COALESCE(\"Contact\"->>'City', \"Name\") " +
            "WHERE \"Id\" = @p0;",
            sql);
    }

    // SQL three-valued logic; a bare "Contact"->>'City' = @null comparison is UNKNOWN for
    // every row and matches nothing; == null over a JSON read translates to IS NULL.
    [Fact]
    public void Json_null_equality_in_Where_is_IS_NULL()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City == null)
                .Set(x => x.Name, "a")));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0 " +
            "WHERE \"Contact\"->>'City' IS NULL;",
            sql);
        Assert.Single(parameters);
    }

    [Fact]
    public void Json_notnull_equality_in_Where_is_IS_NOT_NULL()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City != null)
                .Set(x => x.Name, "a")));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0 " +
            "WHERE \"Contact\"->>'City' IS NOT NULL;",
            sql);
    }

    [Fact]
    public void Json_null_comparison_in_SET_rhs_is_IS_NULL_test()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.City == null ? "yes" : "no")));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = CASE WHEN \"Contact\"->>'City' IS NULL THEN @p0 ELSE @p1 END " +
            "WHERE \"Id\" = @p2;",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("yes", p["@p0"]);
        Assert.Equal("no", p["@p1"]);
        Assert.Equal(1, p["@p2"]);
    }

    // A JSON scalar is terminal; a member hanging off it must not silently truncate the chain.
    [Fact]
    public void Json_scalar_followed_by_member_throws()
    {
        var ex = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City.Length == 3)
                .Set(x => x.Name, "a"))));

        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("is not part of the EF model", ex.Message);
        Assert.Contains("Length", ex.Message);
    }

    // Enum-as-string JSON scalar: EF stores "Shipped" (text) in the JSON document, so the
    // comparison parameter must go through the property's value converter, exactly like a
    // column comparison; a raw enum parameter can never match (or errors against) the text.
    [Fact]
    public void Json_enum_as_string_equality_in_Where_converts_parameter()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Contact.Status == OrderStatus.Shipped)
                .Set(x => x.Name, "z")));

        Assert.Equal(
            "UPDATE \"JsonEnumCustomers\" SET \"Name\" = @p0 " +
            "WHERE CAST(\"Contact\"->>'Status' AS text) = @p1;",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("z", p["@p0"]);
        Assert.Equal("Shipped", p["@p1"]);
    }

    // Bare bool JSON read in a boolean context: wrapped as a comparison against one
    // typed TRUE parameter (a raw read is legal-in-PG but invalid on SQL Server; the
    // comparison shapes agree across all three providers).
    [Fact]
    public void Json_bool_read_in_Where_compares_to_true()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Contact.Vip)
                .Set(x => x.Name, "vip")));

        Assert.Equal(
            "UPDATE \"JsonEnumCustomers\" SET \"Name\" = @p0 " +
            "WHERE CAST(\"Contact\"->>'Vip' AS boolean) = @p1;",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("vip", p["@p0"]);
        Assert.Equal(true, p["@p1"]);
    }

    [Fact]
    public void Json_enum_as_string_equality_in_SET_rhs_converts_parameter()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.Status == OrderStatus.Shipped ? "yes" : "no")));

        Assert.Equal(
            "UPDATE \"JsonEnumCustomers\" SET \"Name\" = CASE WHEN CAST(\"Contact\"->>'Status' AS text) = @p0 THEN @p1 ELSE @p2 END " +
            "WHERE \"Id\" = @p3;",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("Shipped", p["@p0"]);
        Assert.Equal("yes", p["@p1"]);
        Assert.Equal("no", p["@p2"]);
        Assert.Equal(1, p["@p3"]);
    }

    [Fact]
    public void Json_string_member_with_int_converter_read_is_cast()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<ConvertedStringCustomer>(op => op
                .Where(x => x.Contact!.Code == "5")
                .Set(x => x.Name, "z")));

        // Domain type is string but the provider type is int: ->> yields text and PG
        // has no text = integer operator, so the read must CAST to the provider type.
        // Keying the cast on the domain ClrType emitted a bare comparison PG rejects.
        Assert.Equal(
            "UPDATE \"ConvertedStringCustomers\" SET \"Name\" = @p0 " +
            "WHERE CAST(\"Contact\"->>'Code' AS integer) = @p1;",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("z", p["@p0"]);
        Assert.Equal(5, p["@p1"]);
    }
}
