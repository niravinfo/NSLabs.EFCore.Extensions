using BenchmarkDotNet.Attributes;
using NSLabs.EFCore.Extensions.Benchmarks.Infrastructure;
using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Benchmarks.Generation;

/// <summary>
/// SQL chunk-plan generation cost for the nested computed SET shapes
/// (feat/computed-set-navigations): flattened complex members, FK reference
/// navigation subqueries, and JSON path reads, end-to-end through the real
/// SqlServerProvider.Generate. Mirrors SqlGenerationBenchmarks (the flat sentinel).
/// Offline: fake connection string, no database, no execution.
/// </summary>
public class NestedSqlGenerationBenchmarks : BenchmarkBase
{
    private BenchmarkDbContext _context = null!;

    [Params(10, 1_000, 10_000)]
    public int Operations { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _context = SqlServerGenerationHarness.CreateContext();
        // Warm provider + model + resolver caches outside the measurement.
        SqlServerGenerationHarness.Generate(BuildFlattenedComplexMemberBatch(_context, 1), context: _context);
        SqlServerGenerationHarness.Generate(BuildNavigationSubqueryBatch(_context, 1), context: _context);
        SqlServerGenerationHarness.Generate(BuildJsonReadBatch(_context, 1), context: _context);
    }

    [GlobalCleanup]
    public void Cleanup() => _context.Dispose();

    [Benchmark]
    public int BindAndGenerateFlattenedComplexMemberSets()
    {
        var batch = BuildFlattenedComplexMemberBatch(_context, Operations);
        var chunks = SqlServerGenerationHarness.Generate(batch, context: _context);
        return chunks.Count;
    }

    [Benchmark]
    public int BindAndGenerateNavigationSubquerySets()
    {
        var batch = BuildNavigationSubqueryBatch(_context, Operations);
        var chunks = SqlServerGenerationHarness.Generate(batch, context: _context);
        return chunks.Count;
    }

    [Benchmark]
    public int BindAndGenerateJsonReadSets()
    {
        var batch = BuildJsonReadBatch(_context, Operations);
        var chunks = SqlServerGenerationHarness.Generate(batch, context: _context);
        return chunks.Count;
    }

    private static BulkBatch BuildFlattenedComplexMemberBatch(BenchmarkDbContext context, int operationCount)
    {
        var batch = new BulkBatch(context);
        for (var i = 0; i < operationCount; i++)
        {
            var id = i;
            batch.Update<BenchNestedItem>(op => op
                .Where(x => x.Id == id)
                .Set(x => x.Key3, x => x.Details.Zone + id)
                .Set(x => x.Details.Zone, id));
        }

        return batch;
    }

    private static BulkBatch BuildNavigationSubqueryBatch(BenchmarkDbContext context, int operationCount)
    {
        var batch = new BulkBatch(context);
        for (var i = 0; i < operationCount; i++)
        {
            var id = i;
            batch.Update<BenchNestedItem>(op => op
                .Where(x => x.Id == id)
                .Set(x => x.Key3, x => (int)x.Order!.Amount + id));
        }

        return batch;
    }

    private static BulkBatch BuildJsonReadBatch(BenchmarkDbContext context, int operationCount)
    {
        var batch = new BulkBatch(context);
        for (var i = 0; i < operationCount; i++)
        {
            var id = i;
            batch.Update<BenchNestedItem>(op => op
                .Where(x => x.Id == id)
                .Set(x => x.Key1, x => x.Contact!.City ?? "city-" + id));
        }

        return batch;
    }
}