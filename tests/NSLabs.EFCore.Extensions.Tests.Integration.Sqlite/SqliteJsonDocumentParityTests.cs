using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Integration.Sqlite;

// End-to-end EF parity for whole-document JSON writes on SQLite: the document our
// bulk whole-container Set writes must be byte-identical to the document EF Core
// itself persists for the same POCO (SQLite TEXT storage preserves it verbatim),
// and the bulk-written row must read back through EF. Covers the converter, fluent
// rename, [JsonPropertyName], explicit-null, nested-owned, owned-collection,
// primitive-collection, field-backed and recursive-complex shapes.
public enum SqliteParityStatus
{
    Draft,
    Shipped
}

public sealed class SqliteParityAddress
{
    public string? Street { get; set; }

    public string? Zip { get; set; }
}

public sealed class SqliteParityLine
{
    public int Qty { get; set; }
}

public sealed class SqliteParityContact
{
    public string? City { get; set; }

    public string? Email { get; set; }

    [JsonPropertyName("zip_code")]
    public int ZipCode { get; set; }

    public SqliteParityStatus Status { get; set; }

    public SqliteParityAddress? Address { get; set; }

    public List<string>? Tags { get; set; }

    public List<SqliteParityLine>? Lines { get; set; }
}

public sealed class SqliteParityCustomer
{
    public int Id { get; set; }

    public SqliteParityContact? Contact { get; set; }
}

public sealed class SqliteFieldContact
{
    private string? _note = "N";

    public string? Name { get; set; }

    public string? PeekNote() => _note;
}

public sealed class SqliteFieldOwner
{
    public int Id { get; set; }

    public SqliteFieldContact? Contact { get; set; }
}

public sealed class SqliteParityNode
{
    public string? Name { get; set; }

    public SqliteParityNode? Child { get; set; }
}

public sealed class SqliteNodeOwner
{
    public int Id { get; set; }

    public SqliteParityNode? Node { get; set; }
}

public sealed class SqliteRouteStop
{
    public int Qty { get; set; }
}

public sealed class SqliteRouteDetails
{
    public string? Name { get; set; }

    public List<SqliteRouteStop>? Stops { get; set; }
}

public sealed class SqliteRouteOwner
{
    public int Id { get; set; }

    public SqliteRouteDetails? Details { get; set; }
}

public sealed class SqliteRouteCollectionOwner
{
    public int Id { get; set; }

    public List<SqliteRouteStop>? Stops { get; set; }
}

public sealed class SqliteParityDbContext(DbContextOptions<SqliteParityDbContext> options) : DbContext(options)
{
    public DbSet<SqliteParityCustomer> Customers => Set<SqliteParityCustomer>();

    public DbSet<SqliteFieldOwner> FieldOwners => Set<SqliteFieldOwner>();

    public DbSet<SqliteNodeOwner> NodeOwners => Set<SqliteNodeOwner>();

    public DbSet<SqliteRouteOwner> RouteOwners => Set<SqliteRouteOwner>();

    public DbSet<SqliteRouteCollectionOwner> RouteCollectionOwners => Set<SqliteRouteCollectionOwner>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SqliteParityCustomer>(e => e.OwnsOne(x => x.Contact, b =>
        {
            b.ToJson();
            b.Property(x => x.Status).HasConversion<string>();
            b.Property(x => x.Email).HasJsonPropertyName("email_addr");
            b.OwnsOne(x => x.Address);
            b.OwnsMany(x => x.Lines);
        }));

        modelBuilder.Entity<SqliteFieldOwner>(e => e.OwnsOne(x => x.Contact, b =>
        {
            b.ToJson();
            b.Property<string>("_note");
        }));

        modelBuilder.Entity<SqliteNodeOwner>(e => e.ComplexProperty(x => x.Node, b => b.ToJson()));

        modelBuilder.Entity<SqliteRouteOwner>(e => e.ComplexProperty(x => x.Details, b =>
        {
            b.ToJson();
            b.ComplexCollection(y => y.Stops);
        }));

        modelBuilder.Entity<SqliteRouteCollectionOwner>(e => e.ComplexCollection(x => x.Stops, b => b.ToJson()));
    }
}

public class SqliteJsonDocumentParityTests
{
    private sealed record ParityRig(SqliteConnection Connection, DbContextOptions<SqliteParityDbContext> Options) : IAsyncDisposable
    {
        public static async Task<ParityRig> CreateAsync()
        {
            var connection = new SqliteConnection($"DataSource=file:parity{Guid.NewGuid():N}?mode=memory&cache=shared");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<SqliteParityDbContext>().UseSqlite(connection).Options;
            await using var context = new SqliteParityDbContext(options);
            await context.Database.EnsureCreatedAsync();
            return new ParityRig(connection, options);
        }

        public async Task<string> ReadRawColumnAsync(string table, string column, int id)
        {
            await using var command = Connection.CreateCommand();
            command.CommandText = $"SELECT \"{column}\" FROM \"{table}\" WHERE \"Id\" = $id";
            command.Parameters.AddWithValue("$id", id);
            return (string)(await command.ExecuteScalarAsync())!;
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private static SqliteParityContact SampleContact() => new()
    {
        City = null,
        Email = "a@b.c",
        Status = SqliteParityStatus.Shipped,
        Tags = ["x"],
        Lines = [new SqliteParityLine { Qty = 2 }]
    };

    [Fact]
    public async Task bulk_whole_document_matches_ef_document()
    {
        await using var rig = await ParityRig.CreateAsync();
        var poco = SampleContact();

        await using (var seed = new SqliteParityDbContext(rig.Options))
        {
            seed.Customers.Add(new SqliteParityCustomer { Id = 1, Contact = poco });
            seed.Customers.Add(new SqliteParityCustomer { Id = 2, Contact = null });
            await seed.SaveChangesAsync();
        }

        var efDocument = await rig.ReadRawColumnAsync("Customers", "Contact", 1);

        await using (var context = new SqliteParityDbContext(rig.Options))
        {
            await context.BulkExecuteAsync(b => b.Update<SqliteParityCustomer>(op =>
                op.Where(x => x.Id == 2).Set(x => x.Contact, poco)));
        }

        var bulkDocument = await rig.ReadRawColumnAsync("Customers", "Contact", 2);
        Assert.Equal(efDocument, bulkDocument);

        await using var verify = new SqliteParityDbContext(rig.Options);
        var loaded = await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 2);
        Assert.NotNull(loaded.Contact);
        Assert.Equal(SqliteParityStatus.Shipped, loaded.Contact!.Status);
        Assert.Equal("a@b.c", loaded.Contact.Email);
        Assert.Null(loaded.Contact.City);
        Assert.Null(loaded.Contact.Address);
        Assert.Equal(["x"], loaded.Contact.Tags);
        Assert.Single(loaded.Contact.Lines!);
        Assert.Equal(2, loaded.Contact.Lines![0].Qty);
    }

    [Fact]
    public async Task bulk_field_backed_document_matches_ef_document()
    {
        await using var rig = await ParityRig.CreateAsync();
        var poco = new SqliteFieldContact { Name = "nm" };

        await using (var seed = new SqliteParityDbContext(rig.Options))
        {
            seed.FieldOwners.Add(new SqliteFieldOwner { Id = 1, Contact = poco });
            seed.FieldOwners.Add(new SqliteFieldOwner { Id = 2, Contact = null });
            await seed.SaveChangesAsync();
        }

        var efDocument = await rig.ReadRawColumnAsync("FieldOwners", "Contact", 1);

        await using (var context = new SqliteParityDbContext(rig.Options))
        {
            await context.BulkExecuteAsync(b => b.Update<SqliteFieldOwner>(op =>
                op.Where(x => x.Id == 2).Set(x => x.Contact, poco)));
        }

        Assert.Equal(efDocument, await rig.ReadRawColumnAsync("FieldOwners", "Contact", 2));
        Assert.Contains("\"_note\":\"N\"", efDocument);
    }

    [Fact]
    public async Task bulk_recursive_complex_document_matches_ef_document()
    {
        await using var rig = await ParityRig.CreateAsync();
        var poco = new SqliteParityNode { Name = "a", Child = new SqliteParityNode { Name = "b" } };

        await using (var seed = new SqliteParityDbContext(rig.Options))
        {
            seed.NodeOwners.Add(new SqliteNodeOwner { Id = 1, Node = poco });
            seed.NodeOwners.Add(new SqliteNodeOwner { Id = 2, Node = null });
            await seed.SaveChangesAsync();
        }

        var efDocument = await rig.ReadRawColumnAsync("NodeOwners", "Node", 1);

        await using (var context = new SqliteParityDbContext(rig.Options))
        {
            await context.BulkExecuteAsync(b => b.Update<SqliteNodeOwner>(op =>
                op.Where(x => x.Id == 2).Set(x => x.Node, poco)));
        }

        Assert.Equal(efDocument, await rig.ReadRawColumnAsync("NodeOwners", "Node", 2));

        await using var verify = new SqliteParityDbContext(rig.Options);
        var loaded = await verify.NodeOwners.AsNoTracking().SingleAsync(x => x.Id == 2);
        Assert.NotNull(loaded.Node);
        Assert.Equal("a", loaded.Node!.Name);
        Assert.Equal("b", loaded.Node.Child?.Name);
    }
    [Fact]
    public async Task bulk_nested_complex_collection_matches_ef_document()
    {
        await using var rig = await ParityRig.CreateAsync();
        var poco = new SqliteRouteDetails
        {
            Name = "r",
            Stops = [new SqliteRouteStop { Qty = 1 }, new SqliteRouteStop { Qty = 2 }]
        };

        await using (var seed = new SqliteParityDbContext(rig.Options))
        {
            seed.RouteOwners.Add(new SqliteRouteOwner { Id = 1, Details = poco });
            seed.RouteOwners.Add(new SqliteRouteOwner { Id = 2, Details = null });
            await seed.SaveChangesAsync();
        }

        var efDocument = await rig.ReadRawColumnAsync("RouteOwners", "Details", 1);

        await using (var context = new SqliteParityDbContext(rig.Options))
        {
            await context.BulkExecuteAsync(b => b.Update<SqliteRouteOwner>(op =>
                op.Where(x => x.Id == 2).Set(x => x.Details, poco)));
        }

        Assert.Equal(efDocument, await rig.ReadRawColumnAsync("RouteOwners", "Details", 2));
        Assert.Contains("\"Stops\":[{\"Qty\":1},{\"Qty\":2}]", efDocument);
    }

    [Fact]
    public async Task bulk_root_complex_collection_matches_ef_document()
    {
        await using var rig = await ParityRig.CreateAsync();
        var poco = new List<SqliteRouteStop> { new() { Qty = 1 }, new() { Qty = 2 } };

        await using (var seed = new SqliteParityDbContext(rig.Options))
        {
            seed.RouteCollectionOwners.Add(new SqliteRouteCollectionOwner { Id = 1, Stops = poco });
            seed.RouteCollectionOwners.Add(new SqliteRouteCollectionOwner { Id = 2, Stops = null });
            await seed.SaveChangesAsync();
        }

        var efDocument = await rig.ReadRawColumnAsync("RouteCollectionOwners", "Stops", 1);

        await using (var context = new SqliteParityDbContext(rig.Options))
        {
            await context.BulkExecuteAsync(b => b.Update<SqliteRouteCollectionOwner>(op =>
                op.Where(x => x.Id == 2).Set(x => x.Stops, poco)));
        }

        Assert.Equal(efDocument, await rig.ReadRawColumnAsync("RouteCollectionOwners", "Stops", 2));
        Assert.Equal("[{\"Qty\":1},{\"Qty\":2}]", efDocument);

        await using var verify = new SqliteParityDbContext(rig.Options);
        var loaded = await verify.RouteCollectionOwners.AsNoTracking().SingleAsync(x => x.Id == 2);
        Assert.NotNull(loaded.Stops);
        Assert.Equal(2, loaded.Stops!.Count);
        Assert.Equal(2, loaded.Stops[1].Qty);
    }

}