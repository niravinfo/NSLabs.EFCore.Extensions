using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Common;

public enum OrderStatus
{
    Pending = 0,
    Shipped = 1,
    Delivered = 2
}

public class Item
{
    public int Id { get; set; }

    public string Key1 { get; set; } = "";

    public int Key2 { get; set; }

    public int Key3 { get; set; }

    public OrderStatus Status { get; set; }

    public bool Active { get; set; }

    public int? ParentId { get; set; }

    public DateTime CreatedAt { get; set; }

    public string NotMapped { get; set; } = "";

    public string? OrderNo { get; set; }

    public Order? Order { get; set; }

    public Order? ExplicitOrder { get; set; }

    public CustomerComp? CustomerPair { get; set; }

    public ItemDetails Details { get; set; } = new();
}

public class Order
{
    public string OrderNo { get; set; } = "";

    public decimal Amount { get; set; }

    public OrderStatus Status { get; set; }

    public int? ExplicitOrderItemId { get; set; }

    public Item? ExplicitOrderedItem { get; set; }

    public List<Customer> Customers { get; set; } = new();
}

public class Customer
{
    public int Id { get; set; }

    public string Code { get; set; } = "";

    public string Name { get; set; } = "";

    public bool Active { get; set; }

    public CustomerProfile Profile { get; set; } = new();

    public ContactInfo? Contact { get; set; }
}

public class ItemDetails
{
    public string Street { get; set; } = "";

    public string? City { get; set; }

    public int Zone { get; set; }
}

public class CustomerProfile
{
    public string DisplayName { get; set; } = "";

    public DateTime VerifiedAt { get; set; }
}

public class ContactInfo
{
    public string Email { get; set; } = "";

    public string? City { get; set; }

    public int ZipCode { get; set; }
}

public class JsonEnumContact
{
    public string? City { get; set; }

    public OrderStatus Status { get; set; }

    public bool Vip { get; set; }
}

public class JsonEnumCustomer
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public JsonEnumContact? Contact { get; set; }
}

// Typed (non-string/int/enum) JSON scalars, for provider JSON-read comparison tests:
// EF's SQLite JSON writer stores these in its own formats (see SQLite golden tests).
public class TypedJsonContact
{
    public DateTime Created { get; set; }

    public decimal Amount { get; set; }

    public TimeOnly At { get; set; }

    public TimeSpan Span { get; set; }

    public ulong Big { get; set; }
}

public class TypedJsonCustomer
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public TypedJsonContact? Contact { get; set; }
}

// JSON string member with a non-string provider converter: typed-read CAST must
// key on the provider type, not the domain string type.
public class ConvertedStringContact
{
    public string? Code { get; set; }
}

public class ConvertedStringCustomer
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public ConvertedStringContact? Contact { get; set; }
}

// JSON names that are not bare identifiers: PostgreSQL path-array segments must be
// quoted or " city " collapses to city and "null" becomes ARRAY[NULL].
public class WeirdNameContact
{
    [JsonPropertyName(" city ")]
    public string? City { get; set; }

    [JsonPropertyName("null")]
    public string? NullValue { get; set; }
}

public class WeirdNameCustomer
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public WeirdNameContact? Contact { get; set; }
}

public class CustomerComp
{
    public string Code1 { get; set; } = "";

    public string Code2 { get; set; } = "";

    public string Tier { get; set; } = "";
}

public class CalendarEntry
{
    public int Id { get; set; }

    public DateOnly Day { get; set; }

    public TimeOnly At { get; set; }

    public DateTimeOffset StampOffset { get; set; }

    public TimeSpan Span { get; set; }

    public string Name { get; set; } = "";
}

public class AuditLog
{
    public long Id { get; set; }

    public DateTime Created { get; set; }
}

public abstract class Pet
{
    public int PetId { get; set; }

    public string Name { get; set; } = "";
}

public class Cat : Pet
{
    public int LivesLeft { get; set; }
}

public class Dog : Pet
{
    public string Breed { get; set; } = "";
}

public class TestDbContext : DbContext
{
    public TestDbContext()
    {
    }

    public TestDbContext(DbContextOptions<TestDbContext> options)
        : base(options)
    {
    }

    public DbSet<Item> Items => Set<Item>();

    public DbSet<Order> Orders => Set<Order>();

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<CustomerComp> CustomerComps => Set<CustomerComp>();

    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public DbSet<CalendarEntry> CalendarEntries => Set<CalendarEntry>();

    public DbSet<JsonEnumCustomer> JsonEnumCustomers => Set<JsonEnumCustomer>();
    public DbSet<TypedJsonCustomer> TypedJsonCustomers => Set<TypedJsonCustomer>();

    public DbSet<ConvertedStringCustomer> ConvertedStringCustomers => Set<ConvertedStringCustomer>();

    public DbSet<WeirdNameCustomer> WeirdNameCustomers => Set<WeirdNameCustomer>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // Provider-agnostic: caller must configure UseSqlServer/UseSqlite via DbContextOptions
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Provider-neutral base: no store-generated SQL here.
        // SqlServer fixtures add HasComputedColumnSql("GETDATE()") for CreatedAt;
        // Sqlite fixtures leave CreatedAt as a regular property.
        // Shadow FK columns on CustomerComp for the Item.CustomerPair one-to-one;
        // declared before the relationship so the types match Item.Key1 (string) / Key2 (int).
        modelBuilder.Entity<CustomerComp>(e =>
        {
            e.Property<string?>("ItemKey1");
            e.Property<int?>("ItemKey2");
        });

        modelBuilder.Entity<Item>(entity =>
        {
            entity.ToTable("Items");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedOnAdd();
            entity.Property(x => x.Status).HasConversion<int>();
            entity.Ignore(x => x.NotMapped);
            entity.HasAlternateKey(x => new { x.Key1, x.Key2 });
            entity.ComplexProperty(x => x.Details);
            entity.HasOne(x => x.Order)
                .WithMany()
                .HasForeignKey(x => x.OrderNo);
            entity.HasOne(x => x.CustomerPair)
                .WithOne()
                .HasForeignKey<CustomerComp>("ItemKey1", "ItemKey2")
                .HasPrincipalKey<Item>(x => new { x.Key1, x.Key2 });
        });

        modelBuilder.Entity<Order>(entity =>
        {
            entity.ToTable("Orders");
            entity.HasKey(x => x.OrderNo);
            entity.Property(x => x.Status).HasConversion<int>();
            entity.HasOne(x => x.ExplicitOrderedItem)
                .WithOne(x => x.ExplicitOrder)
                .HasForeignKey<Order>(x => x.ExplicitOrderItemId);
            entity.HasMany(x => x.Customers)
                .WithOne()
                .HasForeignKey("OrderNo")
                .IsRequired(false);
        });

        modelBuilder.Entity<Customer>(entity =>
        {
            entity.ToTable("Customers");
            entity.HasKey(x => x.Id);
            entity.OwnsOne(x => x.Profile);
            entity.OwnsOne(x => x.Contact, b => b.ToJson());
        });

        modelBuilder.Entity<JsonEnumCustomer>(entity =>
        {
            entity.ToTable("JsonEnumCustomers");
            entity.HasKey(x => x.Id);
            entity.OwnsOne(x => x.Contact, b =>
            {
                b.ToJson();
                b.Property(x => x.Status).HasConversion<string>();
            });
        });

        modelBuilder.Entity<TypedJsonCustomer>(entity =>
        {
            entity.ToTable("TypedJsonCustomers");
            entity.HasKey(x => x.Id);
            entity.OwnsOne(x => x.Contact, b => b.ToJson());
        });

        modelBuilder.Entity<ConvertedStringCustomer>(entity =>
        {
            entity.ToTable("ConvertedStringCustomers");
            entity.HasKey(x => x.Id);
            entity.OwnsOne(x => x.Contact, b =>
            {
                b.ToJson();
                b.Property(x => x.Code).HasConversion<int>();
            });
        });

        modelBuilder.Entity<WeirdNameCustomer>(entity =>
        {
            entity.ToTable("WeirdNameCustomers");
            entity.HasKey(x => x.Id);
            entity.OwnsOne(x => x.Contact, b => b.ToJson());
        });

        modelBuilder.Entity<CustomerComp>(entity =>
        {
            entity.ToTable("CustomerComps");
            entity.HasKey(x => new { x.Code1, x.Code2 });
        });

        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.ToTable("AuditLogs");
            entity.HasKey(x => x.Id);
        });

        modelBuilder.Entity<CalendarEntry>(entity =>
        {
            entity.ToTable("CalendarEntries");
            entity.HasKey(x => x.Id);
        });

        modelBuilder.Entity<Pet>(entity =>
        {
            entity.ToTable("Pets");
            entity.HasKey(x => x.PetId);
            entity.HasDiscriminator<string>("PetType")
                .HasValue<Cat>("Cat")
                .HasValue<Dog>("Dog");
        });
    }
}
