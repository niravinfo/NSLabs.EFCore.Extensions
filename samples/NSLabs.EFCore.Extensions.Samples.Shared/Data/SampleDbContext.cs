using Microsoft.EntityFrameworkCore;
using NSLabs.EFCore.Extensions.Samples.Models;

namespace NSLabs.EFCore.Extensions.Samples.Data;

public class SampleDbContext : DbContext
{
    public SampleDbContext(DbContextOptions<SampleDbContext> options)
        : base(options)
    {
    }

    public DbSet<Product> Products => Set<Product>();
    
    public DbSet<Customer> Customers => Set<Customer>();
    
    public DbSet<Order> Orders => Set<Order>();
    
    public DbSet<OrderItem> OrderItems => Set<OrderItem>();
    
    public DbSet<InventoryLog> InventoryLogs => Set<InventoryLog>();

    public DbSet<DailyArticleViews> DailyArticleViews => Set<DailyArticleViews>();

    public DbSet<EnergyReading> EnergyReadings => Set<EnergyReading>();

    public DbSet<Manager> Managers => Set<Manager>();

    public DbSet<Warehouse> Warehouses => Set<Warehouse>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Product configuration
        modelBuilder.Entity<Product>(entity =>
        {
            entity.ToTable("Products");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Sku).HasMaxLength(50).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Price).HasPrecision(18, 2);
            entity.Property(e => e.Category).HasMaxLength(100);
            entity.HasIndex(e => e.Sku).IsUnique();
        });

        // Customer configuration
        modelBuilder.Entity<Customer>(entity =>
        {
            entity.ToTable("Customers");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Email).HasMaxLength(256).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(200).IsRequired();
            entity.HasIndex(e => e.Email).IsUnique();
        });

        // Order configuration
        modelBuilder.Entity<Order>(entity =>
        {
            entity.ToTable("Orders");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.OrderNumber).HasMaxLength(50).IsRequired();
            entity.Property(e => e.TotalAmount).HasPrecision(18, 2);
            entity.Property(e => e.Status).HasConversion<int>();
            entity.HasIndex(e => e.OrderNumber).IsUnique();
            
            entity.HasOne(e => e.Customer)
                .WithMany(e => e.Orders)
                .HasForeignKey(e => e.CustomerId);
        });

        // OrderItem configuration
        modelBuilder.Entity<OrderItem>(entity =>
        {
            entity.ToTable("OrderItems");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.UnitPrice).HasPrecision(18, 2);
            entity.Property(e => e.Subtotal).HasPrecision(18, 2);
            
            entity.HasOne(e => e.Order)
                .WithMany(e => e.Items)
                .HasForeignKey(e => e.OrderId);
                
            entity.HasOne(e => e.Product)
                .WithMany()
                .HasForeignKey(e => e.ProductId);
        });

        // InventoryLog configuration
        modelBuilder.Entity<InventoryLog>(entity =>
        {
            entity.ToTable("InventoryLogs");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Action).HasMaxLength(50).IsRequired();
            entity.Property(e => e.Notes).HasMaxLength(500);
            entity.HasIndex(e => e.ProductId);
        });

        // DailyArticleViews configuration: one counter row per (article, day).
        // The composite UNIQUE index is the upsert conflict target on PG/SQLite
        // (SQL Server MERGE needs no constraint, but the index documents intent).
        modelBuilder.Entity<DailyArticleViews>(entity =>
        {
            entity.ToTable("DailyArticleViews");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.ArticleId, e.Date }).IsUnique();
        });

        // EnergyReading configuration: one reading per (meter, day).
        modelBuilder.Entity<EnergyReading>(entity =>
        {
            entity.ToTable("EnergyReadings");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.MeterId).HasMaxLength(50).IsRequired();
            entity.HasIndex(e => new { e.MeterId, e.Date }).IsUnique();
        });

        // Manager configuration
        modelBuilder.Entity<Manager>(entity =>
        {
            entity.ToTable("Managers");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.FullName).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Email).HasMaxLength(256).IsRequired();
            entity.HasIndex(e => e.Email).IsUnique();
        });

        // Warehouse configuration: one entity carrying all three nested shapes.
        // - Manager: FK reference navigation (correlated subquery in computed Set)
        // - Details: complex type, flattened into Details_* columns
        // - Contact: owned entity mapped to a JSON document column
        modelBuilder.Entity<Warehouse>(entity =>
        {
            entity.ToTable("Warehouses");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Code).HasMaxLength(100).IsRequired();
            entity.HasIndex(e => e.Name).IsUnique();

            entity.HasOne(e => e.Manager)
                .WithMany()
                .HasForeignKey(e => e.ManagerId);

            entity.ComplexProperty(e => e.Details, details =>
            {
                details.Property(d => d.City).HasMaxLength(100);
                details.Property(d => d.Street).HasMaxLength(200);
            });

            entity.OwnsOne(e => e.Contact, contact =>
            {
                contact.ToJson();
                contact.Property(c => c.Email).HasMaxLength(256);
                contact.Property(c => c.City).HasMaxLength(100);
            });
        });
    }
}
