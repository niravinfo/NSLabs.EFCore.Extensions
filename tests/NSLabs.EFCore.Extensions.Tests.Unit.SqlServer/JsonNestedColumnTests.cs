using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// Nested members inside a ToJson() container: EF reports the outer container column
// on nested types too, so ResolveChain must keep the container entry and path
// segments separate. Covers both complex-property and owned nested members.
public sealed class NestedJsonCustomer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public NestedJsonContact Contact { get; set; } = new();
}

public sealed class NestedJsonContact
{
    public string Email { get; set; } = "";
    public DateTime Created { get; set; }
    public NestedJsonAddress Nested { get; set; } = new();
}

// Navigation source into a target carrying the nested JSON container above.
public sealed class NavJsonSource
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Score { get; set; }
    public int CustomerId { get; set; }
    public NestedJsonCustomer? Customer { get; set; }
}

public sealed class NestedJsonAddress
{
    public string City { get; set; } = "";
    public int Zip { get; set; }
}

public sealed class OwnedNestedCustomer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public OwnedNestedContact? Contact { get; set; }
}

public sealed class OwnedNestedContact
{
    public string Email { get; set; } = "";
    public OwnedNestedAddress? Nested { get; set; }
}

public sealed class OwnedNestedAddress
{
    public string City { get; set; } = "";
    public int Zip { get; set; }
}

public sealed class NestedJsonDbContext(DbContextOptions<NestedJsonDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NestedJsonCustomer>(e =>
        {
            e.ToTable("NestedJsonCustomers");
            e.HasKey(x => x.Id);
            e.ComplexProperty(x => x.Contact, contact =>
            {
                contact.ToJson();
                contact.ComplexProperty(x => x.Nested);
            });
        });

        modelBuilder.Entity<NavJsonSource>(e =>
        {
            e.ToTable("NavJsonSources");
            e.HasKey(x => x.Id);
            e.HasOne(x => x.Customer).WithMany().HasForeignKey(x => x.CustomerId);
        });

        modelBuilder.Entity<OwnedNestedCustomer>(e =>
        {
            e.ToTable("OwnedNestedCustomers");
            e.HasKey(x => x.Id);
            e.OwnsOne(x => x.Contact, contact =>
            {
                contact.ToJson();
                contact.OwnsOne(x => x.Nested);
            });
        });
    }
}

public class JsonNestedColumnTests
{
    private static (string Sql, IReadOnlyList<SqlParam> Params) Generate(Action<IBulkBatch> build)
    {
        var options = new DbContextOptionsBuilder<NestedJsonDbContext>()
            .UseSqlServer("Server=tcp:localhost,1433;Database=Probe;User Id=test;Password=test;TrustServerCertificate=True;");
        using var context = new NestedJsonDbContext(options.Options);
        var batch = new BulkBatch(context);
        build(batch);
        var chunks = new SqlServerProvider().Generate(batch.Operations, 2000, context);
        Assert.Single(chunks);
        return (Regex.Replace(chunks[0].CommandText, @"\s+", " ").Trim(), chunks[0].Parameters);
    }

    [Fact]
    public void Nested_json_scalar_read_in_SET_uses_full_path()
    {
        var (sql, _) = Generate(b => b
            .Update<NestedJsonCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact.Nested.City)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [NestedJsonCustomers] SET [Name] = JSON_VALUE([Contact], '$.Nested.City') " +
            "WHERE [Id] = @p0; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
    }

    [Fact]
    public void Nested_json_scalar_read_in_Where_uses_full_path()
    {
        var (sql, _) = Generate(b => b
            .Update<NestedJsonCustomer>(op => op
                .Where(x => x.Contact.Nested.City == "Portland")
                .Set(x => x.Name, "renamed")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [NestedJsonCustomers] SET [Name] = @p0 " +
            "WHERE JSON_VALUE([Contact], '$.Nested.City') = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
    }

    [Fact]
    public void Owned_nested_json_scalar_read_uses_full_path()
    {
        var (sql, _) = Generate(b => b
            .Update<OwnedNestedCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Contact!.Nested!.City)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [OwnedNestedCustomers] SET [Name] = JSON_VALUE([Contact], '$.Nested.City') " +
            "WHERE [Id] = @p0; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
    }

    [Fact]
    public void Nested_json_scalar_read_through_navigation_uses_full_path()
    {
        var (sql, _) = Generate(b => b
            .Update<NavJsonSource>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Customer!.Contact!.Nested.City)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [NavJsonSources] SET [Name] = (SELECT JSON_VALUE([n0].[Contact], '$.Nested.City') " +
            "FROM [NestedJsonCustomers] AS [n0] WHERE [n0].[Id] = [NavJsonSources].[CustomerId]) " +
            "WHERE [Id] = @p0; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
    }

    [Fact]
    public void Json_scalar_member_through_navigation_renders_datepart()
    {
        // EF-parity Phase 4: a date part over a navigation-terminal JSON
        // scalar composes (navigation subquery read + DATEPART) instead of
        // throwing the mid-chain scalar diagnostic.
        var (sql, _) = Generate(b => b
            .Update<NavJsonSource>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Score, x => x.Customer!.Contact!.Created.Year)));

        Assert.Contains("DATEPART(year,", sql);
        Assert.Contains("JSON_VALUE(", sql);
    }

    [Fact]
    public void Nested_whole_subdocument_set_is_rejected()
    {
        var ex = Record.Exception(() => Generate(b => b
            .Update<NestedJsonCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.Nested, new NestedJsonAddress { City = "Austin", Zip = 1 }))));

        var invalid = Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("Nested JSON sub-document target 'Contact.Nested'", invalid.Message);
    }
}
