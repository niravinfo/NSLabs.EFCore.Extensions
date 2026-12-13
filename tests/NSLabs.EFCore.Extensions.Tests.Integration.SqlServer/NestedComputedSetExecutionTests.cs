using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Integration.SqlServer;

/// <summary>
/// Execution tier for nested computed SET (Task 10): FK reference navigations in SET RHS,
/// flattened complex/owned members, and JSON container writes; 7 scenarios against a real
/// SQL Server via Testcontainers. Golden-SQL unit tests pin emission; these prove execution.
/// Provider semantics are asserted, not worked around: decimal->int implicit truncation,
/// unmatched optional navigation surfacing as SQL NULL (NOT NULL violation on write),
/// JSON_MODIFY patch results.
/// </summary>
public class NestedComputedSetExecutionTests : SqlServerTestBase
{
    public NestedComputedSetExecutionTests(SqlServerFixture fixture) : base(fixture) { }

    [Fact]
    public async Task Update_copies_related_value_through_navigation()
    {
        RequireDatabase();
        const int id = 20301;
        const string orderNo = "NEST-NAV-1";
        await using (var seed = Fixture.CreateContext())
        {
            seed.Orders.Add(new Order { OrderNo = orderNo, Amount = 42.5m });
            seed.Items.Add(new Item { Id = id, Key1 = "seed", Key2 = id, OrderNo = orderNo });
            await seed.SaveChangesAsync();
        }

        await using (var context = Fixture.CreateContext())
        {
            var result = await context.BulkExecuteAsync(b => b
                .Update<Item>(op => op.Where(x => x.Id == id).Set(x => x.Key3, x => (int)x.Order.Amount)));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        // The correlated subquery returns 42.5 (decimal); assigning it to the int column
        // uses SQL Server's implicit decimal->int conversion, which truncates to 42.
        Assert.Equal(42, (await verify.Items.AsNoTracking().SingleAsync(x => x.Id == id)).Key3);
    }

    [Fact]
    public async Task Update_unmatched_optional_navigation_writes_null()
    {
        RequireDatabase();
        const int id = 20302;
        await using (var seed = Fixture.CreateContext())
        {
            // NULL optional FK: the navigation finds no Order row, so the subquery yields SQL NULL.
            seed.Items.Add(new Item { Id = id, Key1 = "seed", Key2 = id, Key3 = 1, OrderNo = null });
            await seed.SaveChangesAsync();
        }

        await using var context = Fixture.CreateContext();
        // The NULL flows straight into the NOT NULL Key3 column; the database surfaces
        // the constraint violation (the library never substitutes a client-side default).
        var exception = await Assert.ThrowsAnyAsync<DbException>(() => context.BulkExecuteAsync(b => b
            .Update<Item>(op => op.Where(x => x.Id == id).Set(x => x.Key3, x => (int)x.Order.Amount))));
        Assert.IsType<SqlException>(exception);
        Assert.Contains("Key3", exception.Message);

        await using var verify = Fixture.CreateContext();
        Assert.Equal(1, (await verify.Items.AsNoTracking().SingleAsync(x => x.Id == id)).Key3);
    }

    [Fact]
    public async Task Upsert_matched_update_reads_through_navigation()
    {
        RequireDatabase();
        const int id = 20303;
        const string orderNo = "NEST-NAV-UPS-1";
        await using (var seed = Fixture.CreateContext())
        {
            seed.Orders.Add(new Order { OrderNo = orderNo, Amount = 12.9m });
            seed.Items.Add(new Item { Id = id, Key1 = "seed", Key2 = id, Key3 = 0, OrderNo = orderNo });
            await seed.SaveChangesAsync();
        }

        await using (var context = Fixture.CreateContext())
        {
            var result = await context.Items.BulkUpsertAsync(b => b
                .Add(u => u.MatchOn(x => x.Id)
                    .Update(x => x.Key3, x => (int)x.Order.Amount)
                    .Insert(new Item { Id = id, Key1 = "ignored", Key3 = 999 })));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        // Matched path ran the nav-read update (12.9 truncated to 12), not the insert values.
        Assert.Equal(12, (await verify.Items.AsNoTracking().SingleAsync(x => x.Id == id)).Key3);
        Assert.Equal("seed", (await verify.Items.AsNoTracking().SingleAsync(x => x.Id == id)).Key1);
    }

    [Fact]
    public async Task Update_through_flattened_complex_and_owned()
    {
        RequireDatabase();
        const int itemId = 20304;
        const string code = "NEST-FLAT-C1";
        await using (var seed = Fixture.CreateContext())
        {
            seed.Items.Add(new Item { Id = itemId, Key1 = "seed", Key2 = itemId });
            seed.Customers.Add(new Customer
            {
                Code = code,
                Name = "Original",
                Profile = new CustomerProfile { DisplayName = "Original" }
            });
            await seed.SaveChangesAsync();
        }

        int customerId;
        await using (var seedVerify = Fixture.CreateContext())
        {
            customerId = (await seedVerify.Customers.AsNoTracking().SingleAsync(x => x.Code == code)).Id;
        }

        await using (var context = Fixture.CreateContext())
        {
            var result = await context.BulkExecuteAsync(b =>
            {
                // Complex type members are flattened columns of the SAME Items row.
                b.Update<Item>(op => op.Where(x => x.Id == itemId)
                    .Set(x => x.Details.Street, "Main St")
                    .Set(x => x.Details.City, "Portland")
                    .Set(x => x.Details.Zone, 5)
                    .Set(x => x.Key2, x => x.Details.Zone + 1)); // flattened read as SET RHS
                // Owned-entity members are table-split columns of the same Customers row.
                b.Update<Customer>(op => op.Where(x => x.Code == code)
                    .Set(x => x.Profile.DisplayName, "Display!")
                    .Set(x => x.Name, x => x.Profile.DisplayName.ToUpper()));
            });
            Assert.Equal(2, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        var item = await verify.Items.AsNoTracking().SingleAsync(x => x.Id == itemId);
        // All flattened columns landed on the one row; the RHS read saw the pre-update Zone (0).
        Assert.Equal("Main St", item.Details.Street);
        Assert.Equal("Portland", item.Details.City);
        Assert.Equal(5, item.Details.Zone);
        Assert.Equal(1, item.Key2);
        var customer = await verify.Customers.AsNoTracking().SingleAsync(x => x.Code == code);
        Assert.Equal("Display!", customer.Profile.DisplayName);
        // SQL UPDATE reads RHS values from the pre-update row: Name saw the old DisplayName.
        Assert.Equal("ORIGINAL", customer.Name);
    }

    [Fact]
    public async Task Json_read_and_path_write_roundtrip()
    {
        RequireDatabase();
        const string code = "NEST-JSON-1";
        const int zip = 54321;
        await using (var seed = Fixture.CreateContext())
        {
            seed.Customers.Add(new Customer
            {
                Code = code,
                Name = "Original",
                Contact = new ContactInfo { Email = "a@b.c", City = "Portland", ZipCode = zip }
            });
            await seed.SaveChangesAsync();
        }

        int customerId;
        await using (var seedVerify = Fixture.CreateContext())
        {
            customerId = (await seedVerify.Customers.AsNoTracking().SingleAsync(x => x.Code == code)).Id;
        }

        await using (var context = Fixture.CreateContext())
        {
            var result = await context.BulkExecuteAsync(b =>
            {
                // Path-write patches the persisted document.
                b.Update<Customer>(op => op.Where(x => x.Id == customerId).Set(x => x.Contact.City, "Austin"));
                // JSON path read inside Where: the Where matches only the (unpatched-yet?) doc via ZipCode.
                b.Update<Customer>(op => op.Where(x => x.Contact.ZipCode == zip).Set(x => x.Name, "renamed"));
            });
            Assert.Equal(2, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        var customer = await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == customerId);
        Assert.Equal("Austin", customer.Contact.City);
        Assert.Equal("renamed", customer.Name);
        // The patch replaced only the City path; the rest of the document survived.
        Assert.Equal("a@b.c", customer.Contact.Email);
        Assert.Equal(zip, customer.Contact.ZipCode);
    }

    [Fact]
    public async Task Whole_document_set_replaces_document()
    {
        RequireDatabase();
        const string code = "NEST-JSON-2";
        await using (var seed = Fixture.CreateContext())
        {
            seed.Customers.Add(new Customer
            {
                Code = code,
                Contact = new ContactInfo { Email = "old@x.y", City = "Portland", ZipCode = 11111 }
            });
            await seed.SaveChangesAsync();
        }

        int customerId;
        await using (var seedVerify = Fixture.CreateContext())
        {
            customerId = (await seedVerify.Customers.AsNoTracking().SingleAsync(x => x.Code == code)).Id;
        }

        await using (var context = Fixture.CreateContext())
        {
            var result = await context.BulkExecuteAsync(b => b
                .Update<Customer>(op => op.Where(x => x.Id == customerId).Set(x => x.Contact, new ContactInfo
                {
                    Email = "new@b.c",
                    City = "Austin",
                    ZipCode = 78701
                })));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        var customer = await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == customerId);
        // The whole serialized document replaced the old one.
        Assert.Equal("new@b.c", customer.Contact.Email);
        Assert.Equal("Austin", customer.Contact.City);
        Assert.Equal(78701, customer.Contact.ZipCode);
    }

    [Fact]
    public async Task Two_path_sets_patch_one_document()
    {
        RequireDatabase();
        const string code = "NEST-JSON-3";
        await using (var seed = Fixture.CreateContext())
        {
            seed.Customers.Add(new Customer
            {
                Code = code,
                Contact = new ContactInfo { Email = "keep@b.c", City = "Portland", ZipCode = 11111 }
            });
            await seed.SaveChangesAsync();
        }

        int customerId;
        await using (var seedVerify = Fixture.CreateContext())
        {
            customerId = (await seedVerify.Customers.AsNoTracking().SingleAsync(x => x.Code == code)).Id;
        }

        await using (var context = Fixture.CreateContext())
        {
            var result = await context.BulkExecuteAsync(b => b
                .Update<Customer>(op => op.Where(x => x.Id == customerId)
                    .Set(x => x.Contact.City, "Austin")
                    .Set(x => x.Contact.ZipCode, 78701)));
            Assert.Equal(1, result.TotalRowsAffected);
        }

        await using var verify = Fixture.CreateContext();
        var customer = await verify.Customers.AsNoTracking().SingleAsync(x => x.Id == customerId);
        // Both paths visible in the single reloaded document.
        Assert.Equal("Austin", customer.Contact.City);
        Assert.Equal(78701, customer.Contact.ZipCode);
        Assert.Equal("keep@b.c", customer.Contact.Email);
    }
}
