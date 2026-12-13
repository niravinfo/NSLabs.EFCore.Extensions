using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSLabs.EFCore.Extensions.Samples.Data;
using NSLabs.EFCore.Extensions.Samples.Models;

namespace NSLabs.EFCore.Extensions.Samples.Scenarios;

// Nested computed SET coverage: three nested model shapes that bulk operations
// understand on every provider.
//
// Tier 1: FK reference navigation in a computed Set value. The navigation
//         becomes a correlated scalar subquery, not a join. Navigation reads
//         inside Where(...) and collection navigations are not supported.
// Tier 2: flattened members (complex types, owned/table-split). Reads, Set
//         targets and Set values all map to plain columns of the same row.
// Tier 3: JSON-mapped owned members (OwnsOne + ToJson). Reads go through the
//         provider JSON functions, whole-document Set replaces the column,
//         per-path Sets merge into one patch chain.
//
// Warehouse carries all three tiers at once: Manager (FK navigation),
// Details (complex type) and Contact (JSON document).
public static class NestedShapesExamples
{
    public static async Task RunAllAsync(SampleDbContext db, ILogger logger)
    {
        logger.LogInformation("=== NESTED SHAPES EXAMPLES ===");
        await DatabaseHelper.ClearAllAsync(db, logger);
        await Example1_FkNavigationComputedSet(db, logger);
        await Example2_FlattenedMembers(db, logger);
        await Example3_JsonColumns(db, logger);
        await Example4_UpsertWithNestedValues(db, logger);
    }

    private static async Task<(Warehouse North, Warehouse South)> SeedAsync(SampleDbContext db, ILogger logger)
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];

        var manager = new Manager
        {
            FullName = "Dana Flow",
            Email = $"dana.{suffix}@example.com",
            MaxSites = 4
        };

        db.Managers.Add(manager);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var warehouses = new[]
        {
            new Warehouse
            {
                Name = $"WH-NORTH-{suffix}",
                Code = "todo",
                ManagerId = manager.Id,
                Details = new WarehouseDetails { City = "Seattle", Street = "1 Pine St", Zone = 2 },
                Contact = new WarehouseContact { Email = $"north.{suffix}@example.com", City = "Seattle", ZipCode = 98101 }
            },
            new Warehouse
            {
                Name = $"WH-SOUTH-{suffix}",
                Code = "todo",
                ManagerId = manager.Id,
                Details = new WarehouseDetails { City = "Portland", Street = "9 Oak Ave", Zone = 6 },
                Contact = new WarehouseContact { Email = $"south.{suffix}@example.com", City = "Portland", ZipCode = 97205 }
            }
        };

        db.Warehouses.AddRange(warehouses);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        logger.LogInformation(
            "Seeded manager Id={ManagerId} and {Count} warehouses",
            manager.Id,
            warehouses.Length);

        return (warehouses[0], warehouses[1]);
    }

    private static async Task Example1_FkNavigationComputedSet(SampleDbContext db, ILogger logger)
    {
        logger.LogInformation("Example 1: FK Navigation in a Computed Set Value");

        var (north, south) = await SeedAsync(db, logger);

        // The Manager navigation is read on the right-hand side of Set.
        // Emitted SQL is a correlated scalar subquery, conceptually:
        //   SET [Code] = (SELECT [m].[FullName] FROM [Managers] AS [m]
        //                 WHERE [m].[Id] = [Warehouses].[ManagerId])
        // No FROM/JOIN is added to the bulk UPDATE and the filter below stays
        // on the root table only, as with any other Where on Warehouse.
        var result = await db.BulkExecuteAsync(batch =>
        {
            batch.Update<Warehouse>(op => op
                .Where(w => w.Id == north.Id || w.Id == south.Id)
                .Set(w => w.Code, w => ("WH-" + w.Manager!.FullName)
                    .Replace(" ", string.Empty)
                    .ToUpper()));
        });

        logger.LogInformation("Derived Code from Manager. RowsAffected={Rows}", result.TotalRowsAffected);
        db.ChangeTracker.Clear();

        var updated = await db.Warehouses.AsNoTracking()
            .Where(w => w.Id == north.Id || w.Id == south.Id)
            .OrderBy(w => w.Id)
            .ToListAsync();

        foreach (var w in updated)
        {
            logger.LogInformation("{Name} Code={Code}", w.Name, w.Code);
        }

        // Not supported and intentionally not shown: collection navigations
        // anywhere, and navigation reads inside Where(...) - both throw.
        logger.LogInformation(
            "Read the navigation only in the Set value; Where stays on root columns");
    }

    private static async Task Example2_FlattenedMembers(SampleDbContext db, ILogger logger)
    {
        logger.LogInformation("Example 2: Flattened Complex Type Members");

        var (north, south) = await SeedAsync(db, logger);

        // Details is a complex type, so all three shapes below are plain
        // columns of the Warehouses row:
        //   Where:  [Details_City] = @match
        //   Set:    SET [Details_Street] = @newStreet
        //           SET [Code] = UPPER([Details_City]) (computed from a nested column)
        var result = await db.BulkExecuteAsync(batch =>
        {
            batch.Update<Warehouse>(op => op
                .Where(w => w.Details.City == "Portland" && (w.Id == north.Id || w.Id == south.Id))
                .Set(w => w.Details.Street, "1 Main St")
                .Set(w => w.Code, w => w.Details.City.ToUpper()));
        });

        logger.LogInformation("Updated flattened members. RowsAffected={Rows}", result.TotalRowsAffected);
        db.ChangeTracker.Clear();

        var updated = await db.Warehouses.AsNoTracking()
            .FirstAsync(w => w.Id == south.Id);

        logger.LogInformation(
            "Verified Street={Street} Code={Code} (read back from the flattened and computed columns)",
            updated.Details.Street,
            updated.Code);
    }

    private static async Task Example3_JsonColumns(SampleDbContext db, ILogger logger)
    {
        logger.LogInformation("Example 3: JSON-Mapped Contact Document");

        var (north, south) = await SeedAsync(db, logger);

        // Contact is mapped with OwnsOne(...).ToJson(), so the row holds one
        // JSON document column. Bulk operations speak the provider JSON
        // functions (JSON_VALUE / json_extract / ->> notation):
        // - Where reads: Contact.City = 'Seattle', and Contact == null maps to IS NULL
        // - Computed Set: SET [Code] = upper(JSON_VALUE([Contact], '$.Email'))
        var result1 = await db.BulkExecuteAsync(batch =>
        {
            batch.Update<Warehouse>(op => op
                .Where(w => w.Contact!.City == "Seattle" && (w.Id == north.Id || w.Id == south.Id))
                .Set(w => w.Code, w => "MAIL-" + w.Contact!.Email.ToUpper()));
        });

        logger.LogInformation(
            "Where + computed Set through JSON. RowsAffected={Rows}",
            result1.TotalRowsAffected);
        db.ChangeTracker.Clear();

        // Whole-document write: the captured POCO is serialized at bind time
        // into a single JSON string parameter that replaces the Contact column.
        var replacement = new WarehouseContact
        {
            Email = "relocated@example.com",
            City = "Austin",
            ZipCode = 78701
        };

        var result2 = await db.BulkExecuteAsync(batch =>
        {
            batch.Update<Warehouse>(op => op
                .Where(w => w.Id == north.Id)
                .Set(w => w.Contact, replacement));
        });

        logger.LogInformation("Replaced whole document. RowsAffected={Rows}", result2.TotalRowsAffected);

        // Per-path patches: distinct paths into the same container merge into
        // one nested patch chain in call order, e.g. on SQL Server:
        //   SET [Contact] = JSON_MODIFY(JSON_MODIFY([Contact], '$.City', @p0),
        //                                '$.ZipCode', @p1)
        var result3 = await db.BulkExecuteAsync(batch =>
        {
            batch.Update<Warehouse>(op => op
                .Where(w => w.Id == south.Id)
                .Set(w => w.Contact!.City, "Austin")
                .Set(w => w.Contact!.ZipCode, 78701));
        });

        logger.LogInformation("Merged per-path patches. RowsAffected={Rows}", result3.TotalRowsAffected);
        db.ChangeTracker.Clear();

        var after = await db.Warehouses.AsNoTracking()
            .Where(w => w.Id == north.Id || w.Id == south.Id)
            .OrderBy(w => w.Id)
            .ToListAsync();

        foreach (var w in after)
        {
            logger.LogInformation(
                "{Name} Contact.City={City} Zip={Zip}",
                w.Name,
                w.Contact?.City,
                w.Contact?.ZipCode);
        }

        logger.LogInformation("Where nulls: Contact == null translates to IS NULL on the JSON column");

        // Porting note: a null per-path patch value behaves differently per provider -
        // SQL Server removes the member, while SQLite and PostgreSQL store a JSON null
        // at the path (the document survives). This scenario never writes a null path
        // value.

        // Smoke-test guard: the CI sample step is exit-code only, so a wrong-but-
        // non-crashing result must throw here to fail the run.
        var southAfter = after.Single(w => w.Id == south.Id);
        if (southAfter.Contact?.City != "Austin" || southAfter.Contact.ZipCode != 78701)
        {
            throw new InvalidOperationException(
                $"Sample check failed: expected patched City=Austin ZipCode=78701 on warehouse {south.Id}, " +
                $"got City={southAfter.Contact?.City} ZipCode={southAfter.Contact?.ZipCode}.");
        }
    }

    private static async Task Example4_UpsertWithNestedValues(SampleDbContext db, ILogger logger)
    {
        logger.LogInformation("Example 4: Upsert with Nested Matched-Update Values");

        var (_, _) = await SeedAsync(db, logger);
        var existing = await db.Warehouses.AsNoTracking().FirstAsync(w => w.Details.City == "Portland");
        var seededManagerId = await db.Managers.AsNoTracking().Select(m => m.Id).FirstAsync();

        logger.LogInformation(
            "Existing row to match: {Name} Zone={Zone} Contact.City={City}",
            existing.Name,
            existing.Details.Zone,
            existing.Contact?.City);

        // First upsert: the row exists, so the nested values go through the
        // matched-update branch - a flattened column value (Details.Zone) and
        // a JSON path patch (Contact.City), just like in Example 2 and 3.
        var result1 = await db.BulkExecuteAsync(batch =>
        {
            batch.Upsert<Warehouse>(op => op
                .MatchOn(w => w.Name)
                .Update(w => w.Details.Zone, 7)
                .Update(w => w.Contact!.City, "Portland-East")
                .Insert(new Warehouse
                {
                    Name = existing.Name,
                    Code = "todo",
                    ManagerId = seededManagerId,
                    Details = new WarehouseDetails { City = "Portland", Street = "9 Oak Ave", Zone = 7 },
                    Contact = new WarehouseContact { Email = "portland@example.com", City = "Portland-East", ZipCode = 97205 }
                }));
        });

        logger.LogInformation("Matched update. TotalRowsAffected={Rows}", result1.TotalRowsAffected);
        db.ChangeTracker.Clear();

        // Second upsert with a brand-new name: no row matches, so the Insert
        // payload runs. Flattened member values are carried as ordinary
        // columns. The JSON container itself cannot ride along in the upsert
        // Insert payload yet, so the fresh row starts without a Contact
        // document.
        var newName = "WH-NEW-" + Guid.NewGuid().ToString("N")[..6];
        var managerId = await db.Managers.AsNoTracking().Select(m => m.Id).FirstAsync();

        var result2 = await db.BulkExecuteAsync(batch =>
        {
            batch.Upsert<Warehouse>(op => op
                .MatchOn(w => w.Name)
                .Update(w => w.Details.Zone, 3)
                .Update(w => w.Contact!.City, "Beaverton")
                .Insert(new Warehouse
                {
                    Name = newName,
                    Code = "todo",
                    ManagerId = managerId,
                    Details = new WarehouseDetails { City = "Beaverton", Street = "42 Cedar Rd", Zone = 3 },
                    Contact = new WarehouseContact { Email = "beaverton@example.com", City = "Beaverton", ZipCode = 97005 }
                }));
        });

        logger.LogInformation("Inserted fresh row. TotalRowsAffected={Rows}", result2.TotalRowsAffected);
        db.ChangeTracker.Clear();

        var matched = await db.Warehouses.AsNoTracking().SingleAsync(w => w.Name == existing.Name);
        var inserted = await db.Warehouses.AsNoTracking().SingleAsync(w => w.Name == newName);

        logger.LogInformation(
            "Matched row: Zone={Zone} Contact.City={City}",
            matched.Details.Zone,
            matched.Contact?.City);

        logger.LogInformation(
            "Inserted row: Zone={Zone} Contact={Contact} (JSON container not carried in upsert insert)",
            inserted.Details.Zone,
            inserted.Contact == null ? "none" : "unexpected document");
    }
}
