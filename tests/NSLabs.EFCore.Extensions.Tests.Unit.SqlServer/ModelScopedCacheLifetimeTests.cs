using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

/// <summary>
/// Guards the caching/lifetime policy: caches keyed by EF model metadata may not outlive
/// the model. Builds N throwaway models (distinct options + a per-iteration model annotation,
/// so EF's internal caches cannot collapse them), warms every model-scoped cache (table,
/// column, getter, converter, resolver hops, JSON document write plan) through the real
/// translation path, then requires every model and entity type to be garbage-collected
/// once all context/options references are dropped.
/// </summary>
public class ModelScopedCacheLifetimeTests
{
    private const int ModelCount = 15;

    private const string IterationAnnotation = "NSLabs.EFCore.Extensions:Test:GcIteration";

    [Fact]
    public void Throwaway_models_are_collected_after_cache_warming()
    {
        // Kept only as weak probes; nothing returned here roots a model.
        var probes = BuildAndWarmThrowawayModels();

        // Poll with forced collections until the probes are collected or a deadline
        // passes, instead of failing on the first check or after a fixed round count:
        // under parallel CI load the last-built graphs can still be draining through
        // the finalizer queue (or lingering in extended JIT lifetimes) long after a
        // handful of back-to-back collections - the Release net11.0 run kept the last
        // five iterations alive past five rounds while net10.0 and the identical code
        // in the PR/main builds passed. The delay between rounds lets that drain make
        // progress on saturated cores. A genuine static root is never collected away,
        // so permanent retention still fails below at the deadline; waiting only
        // absorbs transient lifetimes.
        var survivors = new List<int>();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            ForceFullGc();

            survivors.Clear();
            for (var i = 0; i < probes.Count; i++)
            {
                if (probes[i].Model.IsAlive || probes[i].EntityType.IsAlive)
                {
                    survivors.Add(i);
                }
            }

            if (survivors.Count == 0 || DateTime.UtcNow >= deadline)
            {
                break;
            }

            Thread.Sleep(100);
        }

        Assert.True(
            survivors.Count == 0,
            $"Expected all {ModelCount} model/entity-type probes to be collected, but iteration(s) " +
            $"{string.Join(", ", survivors)} survived GC. A cache keyed by EF model metadata " +
            "(IModel/IEntityType/IProperty) is retaining models beyond their lifetime.");
    }

    // NoInlining: the warm loop's locals (model/entityType/context) must die with this
    // frame; inlining into the test method would extend their JIT lifetimes into the
    // probe checks and produce false survivors.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<(WeakReference Model, WeakReference EntityType)> BuildAndWarmThrowawayModels()
    {
        var probes = new List<(WeakReference, WeakReference)>();

        for (var i = 0; i < ModelCount; i++)
        {
            var options = CreateOptions(i);
            using var context = new GcIterationDbContext(options, i);

            // Touching Model builds and finalizes (relational mapping included) a distinct model.
            var model = (IModel)context.Model;
            var entityType = ModelBinder.ResolveEntityType<Item>(model);

            // Warm the table and column caches.
            Assert.Equal("Items", ModelBinder.GetTableName(entityType));
            foreach (var property in entityType.GetProperties())
            {
                _ = ModelBinder.GetColumnName(property, entityType);
            }

            // Warm the converter and getter caches (value conversion + member read).
            var status = entityType.FindProperty(nameof(Item.Status))!;
            _ = ModelBinder.ConvertToProvider(status, OrderStatus.Shipped);
            var instance = new Item { Id = i, Status = OrderStatus.Shipped, Key1 = "K" };
            _ = ModelBinder.ReadMemberValue(status, instance);
            _ = ModelBinder.ReadMemberValue(entityType.FindProperty(nameof(Item.Id))!, instance);

            // Run real bulk translations against this throwaway model so every
            // model-scoped cache is also warmed through the production path: a
            // navigation hop (Item.Order -> Order.Amount) and a whole-document
            // JSON write (Customer.Contact, which builds the
            // JsonDocumentWritePlan cache) alongside the scalar operation, so no
            // cache is left to first-touch after the GC probe.
            var batch = new BulkBatch(context);
            batch.Update<Item>(op => op
                .Where(x => x.Id == i)
                .Set(x => x.Key1, "Warmed"));
            batch.Update<Item>(op => op
                .Where(x => x.Id == i)
                .Set(x => x.Key3, x => (int)x.Order.Amount));
            batch.Update<Customer>(op => op
                .Where(x => x.Id == i)
                .Set(x => x.Contact, new ContactInfo { Email = "warm@probe", City = "Warm", ZipCode = i }));
            _ = new SqlServerProvider().Generate(
                batch.Operations,
                Harness.BulkExecuteOptionsDefaults.MaxParametersPerCommand,
                context);

            probes.Add((new WeakReference(model), new WeakReference(entityType)));
        }

        return probes!;
    }

    private static DbContextOptions<TestDbContext> CreateOptions(int iteration)
        => new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlServer(
                "Server=tcp:localhost,1433;Database=BulkExtensionsTest;User Id=test;Password=test;TrustServerCertificate=True;"
                + $";Application Name=GcProbe{iteration}")
            // EF normally caches one internal service provider per options instance forever
            // (strongly, in a static cache), which would pin every model in this test with
            // or without our own caches. Disabling that cache keeps the test honest: the
            // only thing allowed to retain a model is NSLabs code under test.
            .EnableServiceProviderCaching(false)
            .Options
            .WithExtension(new GcIterationOptionsExtension(iteration)) as DbContextOptions<TestDbContext>;

    private static void ForceFullGc()
    {
        for (var round = 0; round < 3; round++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private sealed class GcIterationDbContext(DbContextOptions<TestDbContext> options, int iteration)
        : TestDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.HasAnnotation(IterationAnnotation, iteration);
        }
    }

    /// <summary>
    /// Non-database options extension whose unique per-iteration service-provider hash forces
    /// EF to build a distinct internal service provider (and hence a distinct model) per
    /// iteration, so the model cache cannot collapse them into one shared model.
    /// </summary>
    private sealed class GcIterationOptionsExtension(int iteration) : IDbContextOptionsExtension
    {
        public int Iteration => iteration;

        public DbContextOptionsExtensionInfo Info => new ExtensionInfo(this);

        public void ApplyServices(IServiceCollection services)
        {
        }

        public void Validate(IDbContextOptions options)
        {
        }

        private sealed class ExtensionInfo(GcIterationOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
        {
            private readonly GcIterationOptionsExtension _extension = extension;

            public override bool IsDatabaseProvider => false;

            public override string LogFragment => $"GcProbeIteration={_extension.Iteration} ";

            public override int GetServiceProviderHashCode() => _extension.Iteration;

            public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other)
                => other is ExtensionInfo otherInfo && otherInfo._extension.Iteration == _extension.Iteration;

            public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
                => debugInfo["GcProbeIteration"] = _extension.Iteration.ToString();
        }
    }
}

/// <summary>
/// Focused race coverage for <see cref="ModelScopedCache"/> fast/cold paths: many threads
/// read the same cache entries on one shared model while other threads may still be
/// creating them. Every read must return the same value EF itself computes, with no
/// exceptions and no torn results.
/// </summary>
public class ModelScopedCacheConcurrencyTests
{
    [Fact]
    public async Task Concurrent_readers_racing_creators_see_consistent_values()
    {
        var builder = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlServer("Server=tcp:localhost,1433;Database=BulkExtensionsTest;User Id=test;Password=test;TrustServerCertificate=True;");
        using var context = new TestDbContext(builder.Options);

        var model = (IModel)context.Model;
        var entityType = ModelBinder.ResolveEntityType<Item>(model);
        var properties = entityType.GetProperties().ToArray();

        // Expected values computed through EF directly, before any NSLabs cache is warmed,
        // so every assertion below checks cache-path equality rather than a pre-warmed value.
        var expectedTable = entityType.GetTableName()!;
        var table = StoreObjectIdentifier.Create(entityType, StoreObjectType.Table)!.Value;
        var expectedColumns = properties
            .Select(p => (Property: p, Column: p.GetColumnName(table)!))
            .ToArray();
        var idProperty = entityType.FindProperty(nameof(Item.Id))!;
        var instance = new Item { Id = 7, Status = OrderStatus.Shipped, Key1 = "K" };

        var threads = Enumerable.Range(0, Environment.ProcessorCount * 2).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 15_000; i++)
            {
                Assert.Equal(expectedTable, ModelBinder.GetTableName(entityType));
                foreach (var (property, column) in expectedColumns)
                {
                    Assert.Equal(column, ModelBinder.GetColumnName(property, entityType));
                }

                Assert.Equal((int)OrderStatus.Shipped, ModelBinder.ConvertToProvider(entityType.FindProperty(nameof(Item.Status))!, OrderStatus.Shipped));
                Assert.Equal(7, ModelBinder.ReadMemberValue(idProperty, instance));
            }
        })).ToArray();

        await Task.WhenAll(threads);
    }
}
