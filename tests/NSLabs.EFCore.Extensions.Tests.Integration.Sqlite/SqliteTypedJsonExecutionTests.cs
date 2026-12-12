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
}
