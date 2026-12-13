using BenchmarkDotNet.Attributes;
using NSLabs.EFCore.Extensions.Benchmarks.Infrastructure;

namespace NSLabs.EFCore.Extensions.Benchmarks.Bind;

/// <summary>
/// Nested computed SET translation cost during batch bind (feat/computed-set-navigations):
/// flattened complex members, FK reference-navigation subqueries, JSON path reads,
/// and whole-document JSON writes (the EF-parity writer serializes at bind time)
/// all resolve through EntityMemberResolver at translate time. Mirrors the flat
/// sentinels in SetExpressionBenchmarks so the A/B run isolates the resolution cost.
/// Offline; no database.
/// </summary>
public class NestedSetExpressionBenchmarks : BenchmarkBase
{
    private BenchmarkDbContext _context = null!;

    [Params(10, 1_000, 10_000)]
    public int Operations { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _context = SqlServerGenerationHarness.CreateContext();
        // Warm the EF model and the per-hop resolver caches outside the measurement.
        _ = new BulkBatch(_context).Update<BenchNestedItem>(op => op
            .Where(x => x.Id == 0)
            .Set(x => x.Key3, x => x.Details.Zone * 2));
        _ = new BulkBatch(_context).Update<BenchNestedItem>(op => op
            .Where(x => x.Id == 0)
            .Set(x => x.Key3, x => (int)x.Order!.Amount));
        _ = new BulkBatch(_context).Update<BenchNestedItem>(op => op
            .Where(x => x.Id == 0)
            .Set(x => x.Key1, x => x.Contact!.City ?? ""));
        _ = new BulkBatch(_context).Update<BenchNestedItem>(op => op
            .Where(x => x.Id == 0)
            .Set(x => x.Contact, new BenchContact { City = "Austin", ZipCode = 78701 }));
    }

    [GlobalCleanup]
    public void Cleanup() => _context.Dispose();

    // x.Details.Zone flattens to the [Details_Zone] column via the resolver.
    [Benchmark]
    public int BindFlattenedComplexMemberSet()
    {
        var batch = new BulkBatch(_context);
        for (var i = 0; i < Operations; i++)
        {
            batch.Update<BenchNestedItem>(op => op
                .Where(x => x.Id == i)
                .Set(x => x.Key3, x => x.Details.Zone * 2));
        }

        return batch.Operations.Count;
    }

    // SET target itself sits behind the flattened complex member.
    [Benchmark]
    public int BindFlattenedComplexMemberSetTarget()
    {
        var batch = new BulkBatch(_context);
        for (var i = 0; i < Operations; i++)
        {
            batch.Update<BenchNestedItem>(op => op
                .Where(x => x.Id == i)
                .Set(x => x.Details.Zone, i));
        }

        return batch.Operations.Count;
    }

    // x.Order.Amount binds to a correlated scalar subquery over [Orders].
    [Benchmark]
    public int BindNavigationSubquerySet()
    {
        var batch = new BulkBatch(_context);
        for (var i = 0; i < Operations; i++)
        {
            batch.Update<BenchNestedItem>(op => op
                .Where(x => x.Id == i)
                .Set(x => x.Key3, x => (int)x.Order!.Amount));
        }

        return batch.Operations.Count;
    }

    // x.Contact.City reads via JSON_VALUE over the [Contact] container column.
    [Benchmark]
    public int BindJsonReadSet()
    {
        var batch = new BulkBatch(_context);
        for (var i = 0; i < Operations; i++)
        {
            batch.Update<BenchNestedItem>(op => op
                .Where(x => x.Id == i)
                .Set(x => x.Key1, x => x.Contact!.City ?? ""));
        }

        return batch.Operations.Count;
    }

    // x.Contact as a whole: the EF-parity writer renders the JSON document at bind time.
    [Benchmark]
    public int BindWholeDocumentJsonWriteSet()
    {
        var contact = new BenchContact { City = "Austin", ZipCode = 78701 };
        var batch = new BulkBatch(_context);
        for (var i = 0; i < Operations; i++)
        {
            batch.Update<BenchNestedItem>(op => op
                .Where(x => x.Id == i)
                .Set(x => x.Contact, contact));
        }

        return batch.Operations.Count;
    }
}