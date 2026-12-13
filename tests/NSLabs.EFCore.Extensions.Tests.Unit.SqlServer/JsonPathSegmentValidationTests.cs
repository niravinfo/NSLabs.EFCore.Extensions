using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// JSON property names containing path-significant characters ('.', '\\', '[', ']') cannot
// be represented in the dot-joined JSON paths these bulk operations build: every
// provider would silently re-interpret them as nested/array navigation, so per-path
// reads and patches must fail loudly instead of emitting a re-pathed path. Whole-
// document writes are unaffected (they write the name verbatim, like EF).
public sealed class DottedPathCustomer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public DottedPathContact? Contact { get; set; }
}

public sealed class DottedPathContact
{
    [JsonPropertyName("unit.price")]
    public string? City { get; set; }

    [JsonPropertyName("a\\b")]
    public string? Backslash { get; set; }

    [JsonPropertyName("x[0]")]
    public string? Bracket { get; set; }

    public DottedPathAddress? Nested { get; set; }
}

public sealed class DottedPathAddress
{
    public string? City { get; set; }
}

public sealed class DottedPathDbContext(DbContextOptions<DottedPathDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DottedPathCustomer>(e =>
        {
            e.ToTable("DottedPathCustomers");
            e.HasKey(x => x.Id);
            e.ComplexProperty(x => x.Contact, contact =>
            {
                contact.ToJson();
                contact.ComplexProperty(x => x.Nested).HasJsonPropertyName("home.address");
            });
        });
    }
}

public class JsonPathSegmentValidationTests
{
    private static void Generate(Action<IBulkBatch> build)
    {
        var options = new DbContextOptionsBuilder<DottedPathDbContext>()
            .UseSqlServer("Server=tcp:localhost,1433;Database=Probe;User Id=test;Password=test;TrustServerCertificate=True;");
        using var context = new DottedPathDbContext(options.Options);
        var batch = new BulkBatch(context);
        build(batch);
        new SqlServerProvider().Generate(batch.Operations, 2000, context);
    }

    [Fact]
    public void Dotted_terminal_name_in_read_throws()
    {
        var ex = Assert.Throws<NotSupportedException>(() => Generate(b => b
            .Update<DottedPathCustomer>(op => op
                .Where(x => x.Contact!.City == "Portland")
                .Set(x => x.Name, "z"))));

        Assert.Contains("unit.price", ex.Message);
    }

    [Fact]
    public void Dotted_terminal_name_in_patch_throws()
    {
        var ex = Assert.Throws<NotSupportedException>(() => Generate(b => b
            .Update<DottedPathCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact!.City, "Portland"))));

        Assert.Contains("unit.price", ex.Message);
    }

    [Fact]
    public void Backslash_terminal_name_throws()
    {
        var ex = Assert.Throws<NotSupportedException>(() => Generate(b => b
            .Update<DottedPathCustomer>(op => op
                .Where(x => x.Contact!.Backslash == "Portland")
                .Set(x => x.Name, "z"))));

        Assert.Contains(@"a\b", ex.Message);
    }

    [Fact]
    public void Bracket_terminal_name_throws()
    {
        var ex = Assert.Throws<NotSupportedException>(() => Generate(b => b
            .Update<DottedPathCustomer>(op => op
                .Where(x => x.Contact!.Bracket == "Portland")
                .Set(x => x.Name, "z"))));

        Assert.Contains("x[0]", ex.Message);
    }

    [Fact]
    public void Dotted_intermediate_segment_name_throws()
    {
        var ex = Assert.Throws<NotSupportedException>(() => Generate(b => b
            .Update<DottedPathCustomer>(op => op
                .Where(x => x.Contact!.Nested!.City == "Portland")
                .Set(x => x.Name, "z"))));

        Assert.Contains("home.address", ex.Message);
    }
}
