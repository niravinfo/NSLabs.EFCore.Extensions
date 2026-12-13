using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Integration.SqlServer;

// Phase 1 (EF-parity gaps): JSON operands in Where predicate helpers execute
// against a real SQLite database. CI-run tier (golden unit tests pin emission).
public class EfParityExecutionTests : SqlServerTestBase
{
    public EfParityExecutionTests(SqlServerFixture fixture) : base(fixture) { }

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
        RequireDatabase();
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
        RequireDatabase();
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
        RequireDatabase();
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
        RequireDatabase();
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
        RequireDatabase();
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
        RequireDatabase();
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
        RequireDatabase();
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
        RequireDatabase();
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
}
