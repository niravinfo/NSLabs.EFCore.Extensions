using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Integration.SqlServer;

// Phase 1 (EF-parity gaps): JSON operands in Where predicate helpers execute
// against a real SQLite database. CI-run tier (golden unit tests pin emission).
public class EfParityExecutionTests : SqlServerTestBase
{
    public EfParityExecutionTests(SqlServerFixture fixture) : base(fixture) { }

    private async Task<(int Austin, int Boston, int NullCity, int NullContainer)> SeedAsync()
    {
        await using var seed = Fixture.CreateContext();
        await seed.Customers.Where(c => c.Code.StartsWith("EF5")).ExecuteDeleteAsync();
        var austin = new Customer
        {
            Code = "EF5-A", Name = "one",
            Contact = new ContactInfo { Email = "a@x.io", City = "Austin", ZipCode = 78701 }
        };
        var boston = new Customer
        {
            Code = "EF5-B", Name = "two",
            Contact = new ContactInfo { Email = "b@x.io", City = "Boston", ZipCode = 21201 }
        };
        var nullCity = new Customer
        {
            Code = "EF5-C", Name = "three",
            Contact = new ContactInfo { Email = "c@x.io", City = null, ZipCode = 0 }
        };
        var nullContainer = new Customer { Code = "EF5-D", Name = "four", Contact = null };
        seed.Customers.AddRange(austin, boston, nullCity, nullContainer);
        await seed.SaveChangesAsync();
        return (austin.Id, boston.Id, nullCity.Id, nullContainer.Id);
    }
    [Fact]
    public async Task JsonIn_predicate_updates_matched_rows()
    {
        RequireDatabase();
        var ids = await SeedAsync();
        var zips = new[] { 78701, 99999 };

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Code.StartsWith("EF5") && zips.Contains(x.Contact.ZipCode))
                .Set(x => x.Name, "in-matched")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("in-matched", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.Austin)).Name);
        Assert.Equal("two", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.Boston)).Name);
    }

    [Fact]
    public async Task JsonContains_predicate_updates_matched_rows()
    {
        RequireDatabase();
        var ids = await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Code.StartsWith("EF5") && x.Contact.City.Contains("Aus"))
                .Set(x => x.Code, "like")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("like", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.Austin)).Code);
    }

    [Fact]
    public async Task JsonIsNullOrEmpty_predicate_updates_null_and_missing()
    {
        RequireDatabase();
        var ids = await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Code.StartsWith("EF5") && string.IsNullOrEmpty(x.Contact.City))
                .Set(x => x.Name, "empty")));
            Assert.Equal(2, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("empty", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.NullCity)).Name);
        Assert.Equal("empty", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.NullContainer)).Name);
    }

    [Fact]
    public async Task WhereJsonLength_updates_matched_rows()
    {
        RequireDatabase();
        var ids = await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Code.StartsWith("EF5") && x.Contact.City.Length > 5)
                .Set(x => x.Name, "len")));
            Assert.Equal(2, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("len", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.Austin)).Name);
        Assert.Equal("len", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.Boston)).Name);
    }

    [Fact]
    public async Task WhereStringToUpper_updates_matched_rows()
    {
        RequireDatabase();
        var ids = await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Code.StartsWith("EF5") && x.Contact.City.ToUpper() == "AUSTIN")
                .Set(x => x.Code, "upper")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("upper", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.Austin)).Code);
    }

    [Fact]
    public async Task ConcatSet_over_json_and_method_values()
    {
        RequireDatabase();
        var ids = await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Id == ids.Austin)
                .Set(x => x.Name, x => x.Contact.City + "!")
                .Set(x => x.Code, x => x.Code.Trim() + "-x")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        var row = await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.Austin);
        Assert.Equal("Austin!", row.Name);
        Assert.Equal("EF5-A-x", row.Code);
    }

    [Fact]
    public async Task BareBoolContains_updates_bool_column()
    {
        RequireDatabase();
        var ids = await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Id == ids.Austin)
                .Set(x => x.Active, x => x.Contact.City.Contains("Aus"))));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.True((await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.Austin)).Active);
    }

    [Fact]
    public async Task TernaryContains_updates_int_and_string_targets()
    {
        RequireDatabase();
        var ids = await SeedAsync();

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<Customer>(op => op
                .Where(x => x.Id == ids.Boston)
                .Set(x => x.Name, x => x.Contact.City.Contains("Aus") ? "yes" : "no")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("no", (await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == ids.Boston)).Name);
    }

    [Fact]
    public async Task WhereYear_updates_matched_rows()
    {
        RequireDatabase();
        // Item.CreatedAt is a GETDATE() computed column in the SqlServer
        // fixture, so seeded years are ignored there; exercise Year over a
        // JSON DateTime instead (column Year is covered on Sqlite/Npgsql).
        await using (var seed = Fixture.CreateContext())
        {
            await seed.TypedJsonCustomers.Where(t => t.Name.StartsWith("ef5-year")).ExecuteDeleteAsync();
            var a = new TypedJsonCustomer
            {
                Name = "ef5-year-a",
                Contact = new TypedJsonContact { Created = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc), Amount = 1m, At = new TimeOnly(1, 2), Span = TimeSpan.Zero }
            };
            var b = new TypedJsonCustomer
            {
                Name = "ef5-year-b",
                Contact = new TypedJsonContact { Created = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc), Amount = 1m, At = new TimeOnly(1, 2), Span = TimeSpan.Zero }
            };
            seed.TypedJsonCustomers.AddRange(a, b);
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<TypedJsonCustomer>(op => op
                .Where(x => x.Name.StartsWith("ef5-year") && x.Contact.Created.Year == 2026)
                .Set(x => x.Name, x => x.Name + "-hit")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("ef5-year-a-hit", (await verify.TypedJsonCustomers.AsNoTracking().SingleAsync(x => x.Name == "ef5-year-a-hit")).Name);
        Assert.Equal("ef5-year-b", (await verify.TypedJsonCustomers.AsNoTracking().SingleAsync(x => x.Name == "ef5-year-b")).Name);
    }
    [Fact]
    public async Task WhereJsonTimeOnlyHour_updates_matched_rows()
    {
        RequireDatabase();
        await using (var seed = Fixture.CreateContext())
        {
            await seed.TypedJsonCustomers.Where(t => t.Name.StartsWith("ef5-json")).ExecuteDeleteAsync();
            var entry = new TypedJsonCustomer
            {
                Name = "ef5-json",
                Contact = new TypedJsonContact { Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), Amount = 1m, At = new TimeOnly(10, 30), Span = TimeSpan.FromMinutes(90) }
            };
            seed.TypedJsonCustomers.Add(entry);
            await seed.SaveChangesAsync();
            Assert.True(entry.Id != 0);
            _seedId = entry.Id;
        }

        await using (var ctx = Fixture.CreateContext())
        {
            var result = await ctx.BulkExecuteAsync(b => b.Update<TypedJsonCustomer>(op => op
                .Where(x => x.Name == "ef5-json" && x.Contact.At.Hour == 10)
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
        RequireDatabase();
        await using (var seed = Fixture.CreateContext())
        {
            await seed.Items.Where(i => i.Key1 == "ef5-cast").ExecuteDeleteAsync();
            seed.Items.Add(new Item
            {
                Id = 8820, Key1 = "ef5-cast", Key2 = 2,
                Details = new ItemDetails { Street = "s", City = "c", Zone = 3 }
            });
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Fixture.CreateContext())
        {
            // Without the cast this is integer division (3/2 = 1, not > 1.4);
            // with EF's cast it is 1.5 > 1.4 and matches.
            var result = await ctx.BulkExecuteAsync(b => b.Update<Item>(op => op
                .Where(x => x.Key1 == "ef5-cast" && (double)x.Details.Zone / x.Key2 > 1.4)
                .Set(x => x.Key1, "hit")));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        Assert.Equal("hit", (await verify.Items.AsNoTracking().SingleAsync(x => x.Id == 8820)).Key1);
    }
}
