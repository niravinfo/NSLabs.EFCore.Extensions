using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// Tier 3: JSON column path reads in computed SET RHS and Where (SQL Server), via
// JSON_VALUE over the owned-JSON container column. Pinned against the EF surface
// verified by the Task 5 metadata spike (EF 10.0.15 and 11.0.0): the container
// column has no IProperty; EF's own typed read is CAST(JSON_VALUE([c].[Contact],
// '$.ZipCode') AS int) and the string read is bare JSON_VALUE(..., '$.City').
public class JsonColumnGoldenSqlTests
{
    [Fact]
    public void Json_string_read_in_SET()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.City)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Name] = JSON_VALUE([Contact], '$.City') " +
            "WHERE [Id] = @p0; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        // The JSON read contributes 0 parameters; the only param is the Where.
        var p0 = Assert.Single(parameters);
        Assert.Equal("@p0", p0.Name);
        Assert.Equal(1, p0.Value);
    }

    // Ruling: the brief wanted the cast read as a SET RHS, but Set<TValue> is type-checked
    // and Customer (the JSON-owning entity) has no writable non-key int column; the store-
    // generated Id is rejected by the binder. The cast decision lives in one emitter branch
    // shared by SET and Where, so the golden pins it from a Where (exactly EF's own shape).
    [Fact]
    public void Json_nonstring_read_is_cast()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.ZipCode == 5)
                .Set(x => x.Name, "z")));

        // EF parity (spike): a typed (non-string) JSON member reads via
        // CAST(JSON_VALUE(...) AS int); the store type EF maps for the CLR type.
        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Name] = @p0 " +
            "WHERE CAST(JSON_VALUE([Contact], '$.ZipCode') AS int) = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal("z", p["@p0"]);
        Assert.Equal(5, p["@p1"]);
    }

    [Fact]
    public void Json_read_in_Where()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City == "Portland")
                .Set(x => x.Name, "renamed")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Name] = @p0 " +
            "WHERE JSON_VALUE([Contact], '$.City') = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal("renamed", p["@p0"]);
        Assert.Equal("Portland", p["@p1"]);
    }

    [Fact]
    public void Json_methods_compose()
    {
        var (sql, _) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.Email.ToUpper())));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Name] = UPPER(JSON_VALUE([Contact], '$.Email')) " +
            "WHERE [Id] = @p0; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
    }

    [Fact]
    public void Null_container_is_untouched()
    {
        var (sql, _) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.City ?? x.Name)));

        // The user's own ?? becomes the ONE COALESCE; the library never injects one
        // for a possibly-NULL container column (JSON_VALUE over NULL container is NULL).
        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Name] = COALESCE(JSON_VALUE([Contact], '$.City'), [Name]) " +
            "WHERE [Id] = @p0; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        Assert.DoesNotContain("ISNULL", sql);
    }
    // Review fix round 1, Important 1: SQL three-valued logic -- a bare
    // JSON_VALUE(...) = @null comparison is UNKNOWN for every row and matches
    // nothing; EF translates == null over a JSON read to IS NULL.
    [Fact]
    public void Json_null_equality_in_Where_is_IS_NULL()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City == null)
                .Set(x => x.Name, "a")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Name] = @p0 " +
            "WHERE JSON_VALUE([Contact], '$.City') IS NULL; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        Assert.Single(parameters);
    }

    [Fact]
    public void Json_notnull_equality_in_Where_is_IS_NOT_NULL()
    {
        var (sql, _) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City != null)
                .Set(x => x.Name, "a")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Name] = @p0 " +
            "WHERE JSON_VALUE([Contact], '$.City') IS NOT NULL; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
    }

    [Fact]
    public void Json_null_comparison_in_SET_rhs_is_IS_NULL_test()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.City == null ? "yes" : "no")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Name] = CASE WHEN JSON_VALUE([Contact], '$.City') IS NULL THEN @p0 ELSE @p1 END " +
            "WHERE [Id] = @p2; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal("yes", p["@p0"]);
        Assert.Equal("no", p["@p1"]);
        Assert.Equal(1, p["@p2"]);
    }

    // Review fix round 1, Important 2: a JSON scalar is terminal; a member hanging
    // off it must not silently truncate the chain.
    [Fact]
    public void Json_scalar_followed_by_member_throws()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City.Length == 3)
                .Set(x => x.Name, "a"))));

        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("is not part of the EF model", ex.Message);
        Assert.Contains("Length", ex.Message);

        var longChain = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Contact.City.Length > 3 && x.Id == 1)
                .Set(x => x.Name, "a"))));

        Assert.IsType<InvalidOperationException>(longChain);
        Assert.Contains("is not part of the EF model", longChain.Message);
    }

    // Enum-as-string JSON scalar: EF stores "Shipped" (text) in the JSON document, so the
    // comparison parameter must go through the property's value converter, exactly like a
    // column comparison; a raw enum parameter can never match the stored text.
    [Fact]
    public void Json_enum_as_string_equality_in_Where_converts_parameter()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Contact.Status == OrderStatus.Shipped)
                .Set(x => x.Name, "z")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [JsonEnumCustomers] SET [Name] = @p0 " +
            "WHERE CAST(JSON_VALUE([Contact], '$.Status') AS nvarchar(max)) = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal("z", p["@p0"]);
        Assert.Equal("Shipped", p["@p1"]);
    }

    // Bare bool JSON terminals (a lone JSON bool in Where, a ! negation, or a ?:
    // test in a computed SET) must emit a comparison, never a raw read in a boolean
    // context: SQL Server rejects a non-predicate there (PG/SQLite tolerate the raw
    // shape; the comparison is valid on all three). The wrap is one typed TRUE
    // parameter, mirroring what a bool column gets through SqlBooleanNode ("[Col] = 1").
    [Fact]
    public void Json_bool_read_in_Where_compares_to_true()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Contact.Vip)
                .Set(x => x.Name, "vip")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [JsonEnumCustomers] SET [Name] = @p0 " +
            "WHERE CAST(JSON_VALUE([Contact], '$.Vip') AS bit) = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal("vip", p["@p0"]);
        Assert.Equal(true, p["@p1"]);
    }

    [Fact]
    public void Negated_json_bool_read_in_Where_compares_to_true()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => !x.Contact.Vip)
                .Set(x => x.Name, "std")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [JsonEnumCustomers] SET [Name] = @p0 " +
            "WHERE NOT (CAST(JSON_VALUE([Contact], '$.Vip') AS bit) = @p1); " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal("std", p["@p0"]);
        Assert.Equal(true, p["@p1"]);
    }

    [Fact]
    public void Json_bool_in_SET_conditional_compares_to_true()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.Vip ? "vip" : "std")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [JsonEnumCustomers] SET [Name] = CASE WHEN CAST(JSON_VALUE([Contact], '$.Vip') AS bit) = @p0 THEN @p1 ELSE @p2 END " +
            "WHERE [Id] = @p3; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal(true, p["@p0"]);
        Assert.Equal("vip", p["@p1"]);
        Assert.Equal("std", p["@p2"]);
        Assert.Equal(1, p["@p3"]);
    }

    [Fact]
    public void Json_enum_as_string_equality_in_SET_rhs_converts_parameter()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.Status == OrderStatus.Shipped ? "yes" : "no")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [JsonEnumCustomers] SET [Name] = CASE WHEN CAST(JSON_VALUE([Contact], '$.Status') AS nvarchar(max)) = @p0 THEN @p1 ELSE @p2 END " +
            "WHERE [Id] = @p3; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal("Shipped", p["@p0"]);
        Assert.Equal("yes", p["@p1"]);
        Assert.Equal("no", p["@p2"]);
        Assert.Equal(1, p["@p3"]);
    }

    // String JSON scalar with an int provider converter: the cast keys on the provider
    // type, so JSON_VALUE (nvarchar) is CAST to int - mirroring the PG fix. Before,
    // keying on the domain string ClrType emitted a bare JSON_VALUE comparison.
    [Fact]
    public void Json_string_member_with_int_converter_read_is_cast()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<ConvertedStringCustomer>(op => op
                .Where(x => x.Contact!.Code == "5")
                .Set(x => x.Name, "z")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [ConvertedStringCustomers] SET [Name] = @p0 " +
            "WHERE CAST(JSON_VALUE([Contact], '$.Code') AS int) = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal("z", p["@p0"]);
        Assert.Equal(5, p["@p1"]);
    }
}
