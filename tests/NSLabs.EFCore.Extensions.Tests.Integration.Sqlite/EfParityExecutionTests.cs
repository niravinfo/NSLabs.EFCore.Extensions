using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Integration.Sqlite;

// Phase 1 (EF-parity gaps): JSON operands in Where predicate helpers execute
// against a real SQLite database. CI-run tier (golden unit tests pin emission).
public class EfParityExecutionTests : SqliteTestBase
{
    public EfParityExecutionTests(SqliteFixture fixture) : base(fixture) { }

    private async Task SeedAsync()
    {
        await using var seed = Fixture.CreateContext();
        await seed.Customers.ExecuteDeleteAsync();
        seed.Customers.Add(new Customer
        {
            Id = 8801, Code = "C1", Name = "one",
            Contact = new ContactInfo { Email = "a@x.io", City = "Austin", ZipCode = 78701 }
        });
        seed.Customers.Add(new Customer
        {
            Id = 8802, Code = "C2", Name = "two",
            Contact = new ContactInfo { Email = "b@x.io", City = "Boston", ZipCode = 21201 }
        });
        seed.Customers.Add(new Customer
        {
            Id = 8803, Code = "C3", Name = "three",
            Contact = new ContactInfo { Email = "c@x.io", City = null, ZipCode = 0 }
        });
        seed.Customers.Add(new Customer { Id = 8804, Code = "C4", Name = "four", Contact = null });
        await seed.SaveChangesAsync();
    }

    [Fact]
    public async Task JsonIn_predicate_updates_matched_rows()
    {
        await SeedAsync();
        var zips = new[] { 78701, 99999 };

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => zips.Contains(x.Contact.ZipCode))
                .Set(x => x.Name, "in-matched")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("in-matched", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8801)).Name);
        Assert.Equal("two", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8802)).Name);
    }

    [Fact]
    public async Task JsonContains_predicate_updates_matched_rows()
    {
        await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Contact.City.Contains("Aus"))
                .Set(x => x.Code, "like")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("like", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8801)).Code);
    }

    [Fact]
    public async Task JsonIsNullOrEmpty_predicate_updates_null_and_missing()
    {
        await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => string.IsNullOrEmpty(x.Contact.City))
                .Set(x => x.Name, "empty")));
            Assert.Equal(2, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("empty", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8803)).Name);
        Assert.Equal("empty", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8804)).Name);
    }

    [Fact]
    public async Task WhereJsonLength_updates_matched_rows()
    {
        await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Contact.City.Length > 5)
                .Set(x => x.Name, "len")));
            Assert.Equal(2, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("len", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8801)).Name);
        Assert.Equal("len", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8802)).Name);
    }

    [Fact]
    public async Task WhereStringToUpper_updates_matched_rows()
    {
        await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Contact.City.ToUpper() == "AUSTIN")
                .Set(x => x.Code, "upper")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("upper", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8801)).Code);
    }

    [Fact]
    public async Task ConcatSet_over_json_and_method_values()
    {
        await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Id == 8801)
                .Set(x => x.Name, x => x.Contact.City + "!")
                .Set(x => x.Code, x => x.Code.Trim() + "-x")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        var row = await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8801);
        Assert.Equal("Austin!", row.Name);
        Assert.Equal("C1-x", row.Code);
    }

    [Fact]
    public async Task BareBoolContains_updates_bool_column()
    {
        await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Id == 8801)
                .Set(x => x.Active, x => x.Contact.City.Contains("Aus"))));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.True((await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8801)).Active);
    }

    [Fact]
    public async Task TernaryContains_updates_int_and_string_targets()
    {
        await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Id == 8802)
                .Set(x => x.Name, x => x.Contact.City.Contains("Aus") ? "yes" : "no")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("no", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == 8802)).Name);
    }

    [Fact]
    public async Task WhereYear_updates_matched_rows()
    {
        await using (var seed = Fixture.CreateContext())
        {
            await seed.Items.ExecuteDeleteAsync();
            seed.Items.Add(new Item { Id = 8810, Key1 = "ef5a", CreatedAt = new DateTime(2026, 3, 4, 5, 6, 7) });
            seed.Items.Add(new Item { Id = 8811, Key1 = "ef5b", CreatedAt = new DateTime(2025, 3, 4, 5, 6, 7) });
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Item>(op => op
                .Where(x => x.CreatedAt.Year == 2026)
                .Set(x => x.Key2, 7)));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal(7, (await verify.Items.AsNoTracking().SingleAsync(x => x.Id == 8810)).Key2);
        Assert.Equal(0, (await verify.Items.AsNoTracking().SingleAsync(x => x.Id == 8811)).Key2);
    }

    [Fact]
    public async Task WhereJsonTimeOnlyHour_updates_matched_rows()
    {
        await using (var seed = Fixture.CreateContext())
        {
            await seed.TypedJsonCustomers.ExecuteDeleteAsync();
            var entry = new TypedJsonCustomer
            {
                Name = "ef5-json",
                Contact = new TypedJsonContact { Created = new DateTime(2026, 1, 1), Amount = 1m, At = new TimeOnly(10, 30), Span = TimeSpan.FromMinutes(90) }
            };
            seed.TypedJsonCustomers.Add(entry);
            await seed.SaveChangesAsync();
            Assert.True(entry.Id != 0);
            _seedId = entry.Id;
        }

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<TypedJsonCustomer>(op => op
                .Where(x => x.Contact.At.Hour == 10)
                .Set(x => x.Name, "hour-matched")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("hour-matched", (await verify.TypedJsonCustomers.AsNoTracking().SingleAsync(x => x.Id == _seedId)).Name);
    }

    private int _seedId;

    [Fact]
    public async Task CastDivision_in_where_distinguishes_fractional_result()
    {
        await using (var seed = Fixture.CreateContext())
        {
            await seed.Items.ExecuteDeleteAsync();
            seed.Items.Add(new Item
            {
                Id = 8820, Key1 = "before", Key2 = 2,
                Details = new ItemDetails { Street = "s", City = "c", Zone = 3 }
            });
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            // Without the cast this is integer division (3/2 = 1, not > 1.4);
            // with EF's cast it is 1.5 > 1.4 and matches.
            var result = await ctx.BulkExecuteAsync(b => b.Update<Item>(op => op
                .Where(x => (double)x.Details.Zone / x.Key2 > 1.4)
                .Set(x => x.Key1, "hit")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("hit", (await verify.Items.AsNoTracking().SingleAsync(x => x.Id == 8820)).Key1);
    }

    [Fact]
    public async Task DecimalCastComparison_matches_numerically()
    {
        await using (var seed = Fixture.CreateContext())
        {
            await seed.Items.ExecuteDeleteAsync();
            seed.Items.Add(new Item { Id = 8830, Key1 = "before", Key2 = 10 });
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            // CAST(10 AS TEXT) > '3' would be lexically false; numeric cast must match.
            var result = await ctx.BulkExecuteAsync(b => b.Update<Item>(op => op
                .Where(x => (decimal)x.Key2 > 3.0m)
                .Set(x => x.Key1, "hit")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("hit", (await verify.Items.AsNoTracking().SingleAsync(x => x.Id == 8830)).Key1);
    }
}
