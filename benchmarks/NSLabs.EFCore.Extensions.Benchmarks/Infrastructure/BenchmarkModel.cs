using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Benchmarks.Infrastructure;

// Perf A/B comparability (gate-fix round): BenchItem keeps the exact baseline (main)
// shape so every pre-existing benchmark category binds/generates against an identical
// model across the A/B. The nested-computed-SET shapes (FK reference navigation,
// flattened complex member, JSON-mapped owned member) live on their own entity so only
// the NEW benchmark categories pay for the richer model.
public sealed class BenchItem
{
    public int Id { get; set; }

    public string Key1 { get; set; } = "";

    public int Key2 { get; set; }

    public int Key3 { get; set; }

    public bool Active { get; set; }
}

public sealed class BenchNestedItem
{
    public int Id { get; set; }

    public string Key1 { get; set; } = "";

    public int Key2 { get; set; }

    public int Key3 { get; set; }

    public bool Active { get; set; }

    // Nested-computed-SET benchmark shapes (feat/computed-set-navigations):
    // FK reference navigation, flattened complex member, JSON-mapped owned member.
    public string? OrderNo { get; set; }

    public BenchOrder? Order { get; set; }

    public BenchItemDetails Details { get; set; } = new();

    public BenchContact? Contact { get; set; }

    // EfParity date-part shapes: direct DateTime column for Year/Month/... reads.
    public DateTime CreatedAt { get; set; }
}

public sealed class BenchItemDetails
{
    public int Zone { get; set; }
}

public sealed class BenchContact
{
    public string? City { get; set; }

    public int ZipCode { get; set; }
}

public sealed class BenchOrder
{
    public string OrderNo { get; set; } = "";

    public decimal Amount { get; set; }
}

public sealed class BenchmarkDbContext(DbContextOptions<BenchmarkDbContext> options) : DbContext(options)
{
    public DbSet<BenchItem> Items => Set<BenchItem>();

    public DbSet<BenchOrder> Orders => Set<BenchOrder>();

    public DbSet<BenchNestedItem> NestedItems => Set<BenchNestedItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BenchItem>(entity =>
        {
            entity.ToTable("Items");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedOnAdd();
        });

        modelBuilder.Entity<BenchNestedItem>(entity =>
        {
            entity.ToTable("NestedItems");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedOnAdd();
            entity.ComplexProperty(x => x.Details);
            entity.HasOne(x => x.Order)
                .WithMany()
                .HasForeignKey(x => x.OrderNo);
            entity.OwnsOne(x => x.Contact, owned => owned.ToJson());
        });

        modelBuilder.Entity<BenchOrder>(entity =>
        {
            entity.ToTable("Orders");
            entity.HasKey(x => x.OrderNo);
        });
    }
}
