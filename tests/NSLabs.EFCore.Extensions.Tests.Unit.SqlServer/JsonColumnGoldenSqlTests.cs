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
    // and Customer (the JSON-owning entity) has no writable non-key int column — the store-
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
        // CAST(JSON_VALUE(...) AS int) — the store type EF maps for the CLR type.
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
        Assert.Equal(1, sql.Split("COALESCE", StringSplitOptions.RemoveEmptyEntries).Length - 1);
    }
}
