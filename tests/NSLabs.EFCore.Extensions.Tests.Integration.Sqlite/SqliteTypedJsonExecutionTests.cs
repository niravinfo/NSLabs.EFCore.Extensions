using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Integration.Sqlite;

/// <summary>
/// Typed JSON scalar reads in Where against EF-written documents on SQLite.
/// DateTime/decimal compare correctly with raw CLR parameters (EF's JSON writer
/// and the ADO binder produce identical provider strings); TimeOnly/TimeSpan
/// parameters are formatted with EF's JSON writer because those formats differ
/// from the binder's. The documents here are seeded through EF SaveChanges, so
/// they carry EF's JSON formats exactly as production rows written by EF do.
/// </summary>
public class SqliteTypedJsonExecutionTests : SqliteTestBase
{
    public SqliteTypedJsonExecutionTests(SqliteFixture fixture) : base(fixture) { }

    private static TypedJsonCustomer Row(int id, string name, TimeOnly at, TimeSpan span)
        => new()
        {
            Id = id,
            Name = name,
            Contact = new TypedJsonContact
            {
                Created = new DateTime(2026, 1, 15, 10, 30, 0, DateTimeKind.Utc).AddTicks(1200000),
                Amount = 100.00m,
                At = at,
                Span = span
            }
        };

    [Fact]
    public async Task TimeOnly_json_where_matches_ef_written_document()
    {
        await using (var seed = Fixture.CreateContext())
        {
            await seed.TypedJsonCustomers.ExecuteDeleteAsync();
            seed.TypedJsonCustomers.Add(Row(9801, "match", new TimeOnly(10, 30, 0), TimeSpan.FromMinutes(90.5)));
            seed.TypedJsonCustomers.Add(Row(9802, "other", new TimeOnly(11, 0, 0), TimeSpan.FromMinutes(90.5)));
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b
                .Update<TypedJsonCustomer>(op => op
                    .Where(x => x.Contact!.At == new TimeOnly(10, 30, 0))
                    .Set(x => x.Name, "matched")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("matched", (await verify.TypedJsonCustomers.AsNoTracking().SingleAsync(x => x.Id == 9801)).Name);
        Assert.Equal("other", (await verify.TypedJsonCustomers.AsNoTracking().SingleAsync(x => x.Id == 9802)).Name);
    }

    [Fact]
    public async Task TimeSpan_json_where_matches_ef_written_document()
    {
        await using (var seed = Fixture.CreateContext())
        {
            await seed.TypedJsonCustomers.ExecuteDeleteAsync();
            seed.TypedJsonCustomers.Add(Row(9803, "match", new TimeOnly(10, 30, 0), TimeSpan.FromMinutes(90.5)));
            seed.TypedJsonCustomers.Add(Row(9804, "other", new TimeOnly(10, 30, 0), TimeSpan.FromHours(2)));
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b
                .Update<TypedJsonCustomer>(op => op
                    .Where(x => x.Contact!.Span == TimeSpan.FromMinutes(90.5))
                    .Set(x => x.Name, "matched")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("matched", (await verify.TypedJsonCustomers.AsNoTracking().SingleAsync(x => x.Id == 9803)).Name);
        Assert.Equal("other", (await verify.TypedJsonCustomers.AsNoTracking().SingleAsync(x => x.Id == 9804)).Name);
    }

    [Fact]
    public async Task DateTime_and_decimal_json_where_match_ef_written_document()
    {
        var created = new DateTime(2026, 1, 15, 10, 30, 0, DateTimeKind.Utc).AddTicks(1200000);
        await using (var seed = Fixture.CreateContext())
        {
            await seed.TypedJsonCustomers.ExecuteDeleteAsync();
            seed.TypedJsonCustomers.Add(Row(9805, "match", new TimeOnly(10, 30, 0), TimeSpan.FromMinutes(90.5)));
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b
                .Update<TypedJsonCustomer>(op => op
                    .Where(x => x.Contact!.Created == created && x.Contact.Amount == 100.00m)
                    .Set(x => x.Name, "matched")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("matched", (await verify.TypedJsonCustomers.AsNoTracking().SingleAsync(x => x.Id == 9805)).Name);
    }

    [Fact]
    public async Task Bool_json_patch_stores_json_boolean_and_materializes()
    {
        // Regression: a raw bool parameter into json_set stored the JSON number 1,
        // and EF materialization then threw ("Cannot get the value of a token type
        // 'Number' as a boolean"). The patch must store a real JSON boolean.
        await using (var seed = Fixture.CreateContext())
        {
            await seed.JsonEnumCustomers.ExecuteDeleteAsync();
            seed.JsonEnumCustomers.Add(new JsonEnumCustomer
            {
                Id = 9901,
                Name = "seed",
                Contact = new JsonEnumContact { City = "Austin", Vip = false }
            });
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b
                .Update<JsonEnumCustomer>(op => op
                    .Where(x => x.Id == 9901)
                    .Set(x => x.Contact!.Vip, true)));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        var row = await verify.JsonEnumCustomers.AsNoTracking().SingleAsync(x => x.Id == 9901);
        Assert.True(row.Contact!.Vip);
    }

    [Fact]
    public async Task Computed_bool_json_patch_from_captured_variable_materializes()
    {
        await using (var seed = Fixture.CreateContext())
        {
            await seed.JsonEnumCustomers.ExecuteDeleteAsync();
            seed.JsonEnumCustomers.Add(new JsonEnumCustomer
            {
                Id = 9902,
                Name = "seed",
                Contact = new JsonEnumContact { City = "Austin", Vip = false }
            });
            await seed.SaveChangesAsync();
        }

        var vip = true;
        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b
                .Update<JsonEnumCustomer>(op => op
                    .Where(x => x.Id == 9902)
                    .Set(x => x.Contact!.Vip, x => vip)));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        var row = await verify.JsonEnumCustomers.AsNoTracking().SingleAsync(x => x.Id == 9902);
        Assert.True(row.Contact!.Vip);
    }

    [Fact]
    public async Task TimeOnly_json_patch_is_visible_to_library_where()
    {
        // Regression: patches stored the binder format ("12:00:00") while Where
        // compares in EF's JSON writer format ("12:00:00.0000000"), so the patched
        // row was invisible to the library's own filter.
        await using (var seed = Fixture.CreateContext())
        {
            await seed.TypedJsonCustomers.ExecuteDeleteAsync();
            seed.TypedJsonCustomers.Add(Row(9903, "seed", new TimeOnly(11, 0, 0), TimeSpan.FromMinutes(90)));
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            var patch = await ctx.BulkExecuteAsync(b => b
                .Update<TypedJsonCustomer>(op => op
                    .Where(x => x.Id == 9903)
                    .Set(x => x.Contact!.At, new TimeOnly(12, 0))));
            Assert.Equal(1, patch.TotalRowsAffected);

            var filtered = await ctx.BulkExecuteAsync(b => b
                .Update<TypedJsonCustomer>(op => op
                    .Where(x => x.Contact!.At == new TimeOnly(12, 0))
                    .Set(x => x.Name, "matched")));
            Assert.Equal(1, filtered.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        var row = await verify.TypedJsonCustomers.AsNoTracking().SingleAsync(x => x.Id == 9903);
        Assert.Equal(new TimeOnly(12, 0), row.Contact!.At);
        Assert.Equal("matched", row.Name);
    }

    [Fact]
    public async Task Ulong_json_patch_in_range_round_trips()
    {
        await using (var seed = Fixture.CreateContext())
        {
            await seed.TypedJsonCustomers.ExecuteDeleteAsync();
            seed.TypedJsonCustomers.Add(Row(9904, "seed", new TimeOnly(10, 30, 0), TimeSpan.FromMinutes(90)));
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b
                .Update<TypedJsonCustomer>(op => op
                    .Where(x => x.Id == 9904)
                    .Set(x => x.Contact!.Big, 42UL)));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        var row = await verify.TypedJsonCustomers.AsNoTracking().SingleAsync(x => x.Id == 9904);
        Assert.Equal(42UL, row.Contact!.Big);
    }
}
