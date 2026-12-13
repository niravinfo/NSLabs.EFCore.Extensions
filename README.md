# NSLabs.EFCore.Extensions

[![Build](https://github.com/niravinfo/NSLabs.EFCore.Extensions/actions/workflows/build.yml/badge.svg)](https://github.com/niravinfo/NSLabs.EFCore.Extensions/actions/workflows/build.yml)
[![Release](https://github.com/niravinfo/NSLabs.EFCore.Extensions/actions/workflows/release.yml/badge.svg)](https://github.com/niravinfo/NSLabs.EFCore.Extensions/actions/workflows/release.yml)
[![NuGet](https://img.shields.io/nuget/v/NSLabs.EFCore.Extensions.svg)](https://www.nuget.org/packages/NSLabs.EFCore.Extensions/)
[![NuGet Downloads](https://img.shields.io/nuget/dt/NSLabs.EFCore.Extensions.svg)](https://www.nuget.org/packages/NSLabs.EFCore.Extensions/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://github.com/niravinfo/NSLabs.EFCore.Extensions/blob/main/LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4.svg)](https://dotnet.microsoft.com/download/dotnet/11.0)

Batched conditional bulk update / upsert for Entity Framework Core. It runs *N different* `WHERE` + `SET` operations in one round-trip with sequential semantics (later operations see earlier writes). Transactions are caller-controlled; there is no implicit transaction by default (see [Transactions](#transactions)).

Supported providers are SQL Server (batched parameterized script plus `MERGE` for upserts), SQLite (`INSERT ... ON CONFLICT` upserts with a file-based database) and PostgreSQL (`INSERT ... ON CONFLICT` upserts via Npgsql). MySQL is planned.

## How it compares

With plain EF Core, `ExecuteUpdateAsync` takes one filter and one payload per call, so N operations mean N round-trips. `BulkExtensions` and `FlexLabs.Upsert` are limited to primary-key matching or one operation per call.

This library runs `N` heterogeneous `UPDATE`, `UPSERT` and `DELETE` operations across multiple tables in one `DbCommand`. It chunks large batches to stay under the parameter budget (about 2100 parameters on SQL Server) and reports `RowsAffected` per operation.

## Installation

Install the provider package for your database.

```bash
dotnet add package NSLabs.EFCore.Extensions.SqlServer   # SQL Server provider
dotnet add package NSLabs.EFCore.Extensions.Sqlite      # SQLite provider
dotnet add package NSLabs.EFCore.Extensions.Npgsql      # PostgreSQL provider
```

Targets both `.NET 10` (with `Microsoft.EntityFrameworkCore` `10.x.x`) and `.NET 11` (with `Microsoft.EntityFrameworkCore` `11.x.x`). NuGet selects the matching build automatically.

> **SQL Server compatibility:** EF Core 11 defaults `UseSqlServer` to compatibility level 160 (SQL Server 2022), so `Math.Min`/`Math.Max` inside `Set(...)` translate to `LEAST`/`GREATEST`. EF Core 10 defaults to 150 and throws an actionable exception instead. If your database is older than SQL Server 2022, set `UseCompatibilityLevel(150)` explicitly.

## Quick start

### Bulk batch (multi-table, single round-trip)

```csharp
var today = DateTime.UtcNow.Date;
var result = await db.BulkExecuteAsync(b =>
{
    b.Update<Item>(op => op.Where(x => x.Id == 6)
                           .Set(x => x.Key1, "Value1")
                           .Set(x => x.Key2, 5));

    b.Update<Order>(op => op.Where(x => x.Status == OrderStatus.Pending)
                            .Set(x => x.Status, OrderStatus.Shipped));

    // Page-view counter: increment existing rows, insert missing ones with Views = 1.
    b.Upsert<DailyArticleViews>(u => u.MatchOn(v => new { v.ArticleId, v.Date })
                                      .Update(v => v.Views, v => v.Views + 1)
                                      .Insert(new DailyArticleViews { ArticleId = 42, Date = today, Views = 1 }));
});

// per-op counts (SQL Server)
result.Operations[0].RowsAffected;
```

### Single-table helper

When every operation targets the same table, use this shorter form:

```csharp
await db.Items.BulkUpdateAsync(b =>
{
    b.Add(op => op.Where(x => x.Id == 6).Set(x => x.Key1, "Value1"));
    b.Add(op => op.Where(x => x.Key1 == "Old").Set(x => x.Key3, 0));
});
```

### Atomic (server-side computed) updates

Pass a value *expression* instead of a constant and it is evaluated inside the `UPDATE`. This avoids a separate read and is safe under concurrency:

```csharp
await db.BulkExecuteAsync(b =>
{
    // increment in place: SET "Key2" = ("Key2" + @p0)
    b.Update<Item>(op => op.Where(x => x.Id == 6)
                           .Set(x => x.Key2, x => x.Key2 + 1));

    // arithmetic on current value: SET "Amount" = ("Amount" * @p0)
    b.Update<Order>(op => op.Where(x => x.OrderNo == "O-1")
                            .Set(x => x.Amount, x => x.Amount * 1.1m));
});
```

Computed expressions support arithmetic (`+ - * / %`), string concatenation (`+`), conditionals (`? :`), coalesce (`??`), string methods (`ToUpper/ToLower/Trim/Substring/Replace/Concat`) and `Math` methods (`Abs/Ceiling/Floor/Round/Truncate/Min/Max`), the same set as EF Core `ExecuteUpdate`'s `SetProperty`.

- `Math.Min` and `Math.Max` translate to `LEAST`/`GREATEST` where supported (SQLite uses `MIN`/`MAX`). On SQL Server they require compatibility level 160 or higher.
- `Where(...)` predicates support the same value shapes (arithmetic, Math, string transforms, `.Length`, negation, coalesce) on direct, flattened, and JSON operands, with helper predicates (`IN`, `LIKE` family) accepting composed operands too (for example `zips.Contains(x.Key2 + 1)`, `x.Name.ToUpper().Contains("A")`).
- One documented divergence from EF: on SQLite, decimal `Math` methods (`Abs`/`Round`/`Ceiling`/`Floor`/`Truncate`) are supported here although EF Sqlite rejects them in queries, consistent with computed SET behavior.
- Boolean string predicates (`Contains`/`StartsWith`/`EndsWith`/`Equals`) can be used as computed SET values, in ternaries and as bare bool targets; bare bool roots (comparisons, `!`, `&&`/`||`) render EF's per-provider value form (SQL Server `CASE WHEN ... THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END`, bare predicate on SQLite/PostgreSQL).
- Date/time parts (`Year`/`Month`/`Day`/`Hour`/`Minute`/`Second`/`Date`/`TimeOfDay` on `DateTime`/`DateTimeOffset`, `Year`/`Month`/`Day` on `DateOnly`, `Hour`/`Minute`/`Second` on `TimeOnly`, plus the `TimeSpan` parts EF translates per provider) work in `Where(...)` and computed SET values on direct, flattened, and JSON operands; parts EF does not translate for a provider throw there.
- `Convert` casts are honored everywhere (direct, flattened, JSON, and navigation operands) using EF's per-provider forms (`CAST(x AS float)` on SQL Server, `CAST(x AS REAL)` on SQLite, `x::double precision` on PostgreSQL); no-op casts (`int` to `int`, enum to underlying, and casts to `object`) emit no `CAST`, matching EF. Captured-variable casts fold to cast-typed parameters.

### Nested computed SET: navigations, flattened objects, JSON columns

Computed `Set(...)` expressions and `Where(...)` reads honor the same nested model shapes EF Core queries do, on all three providers. Three tiers are supported. Note: nested-tier and JSON behaviors are executed against live servers in the integration suite on all three providers (PostgreSQL via Testcontainers on the CI runners); golden-SQL unit tests additionally pin the generated SQL shape on every provider.

Mixed tiers compose in one batch like any other operations:

```csharp
IBulkBatch batch = db.CreateBulkBatch();

// flattened (complex type): read and write ordinary columns of the same row
batch.Update<Item>(op => op.Where(x => x.Details.City == "Portland")
                           .Set(x => x.Details.Zone, 3));

// FK navigation: computed value from a correlated subquery
batch.Update<Item>(op => op.Where(x => x.Id == 6)
                           .Set(x => x.Key3, x => (int)x.Order.Amount));

// JSON container: per-path patch on matched rows, plain insert otherwise
batch.Upsert<Customer>(u => u.MatchOn(x => x.Id)
                             .Update(x => x.Contact.City, "Austin")
                             .Insert(new Customer { Id = 7, Code = "C7", Name = "N" }));

var result = await batch.ExecuteAsync(ct);
```

**Tier 1: FK reference navigations in computed SET values.** The navigation renders as a correlated scalar subquery; multi-hop nests chain subqueries and composite FKs are AND-joined. Upsert matched-updates qualify the outer reference with the target alias (`[t]` on SQL Server, the quoted table name on PostgreSQL, bare table columns on SQLite):

```csharp
// SQL Server: SET [Key3] = CAST((SELECT [n0].[Amount] FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [Items].[OrderNo]) AS int)
b.Update<Item>(op => op.Where(x => x.Id == 6)
                       .Set(x => x.Key3, x => (int)x.Order.Amount));
```

Not supported (throws): navigation reads inside `Where(...)` (filtered joins are not generated), a `Set` whose **target** goes through a navigation (bulk targets are root-table only), and collection navigations anywhere (the exception names "collection navigation").

**Tier 2: flattened nested members (complex types and owned/table-split entities).** `Where(...)` reads, SET right-hand values and SET targets all map to ordinary columns of the same row:

```csharp
b.Update<Item>(op => op.Where(x => x.Details.City == "Portland")
                       .Set(x => x.Details.Street, "1 Main St")     // SET [Details_Street] = @p0
                       .Set(x => x.Key1, x => x.Details.Zone));    // SET [Key1] = [Details_Zone]
```

Upsert `Insert` payloads carry the flattened value columns read from the instance (a null container instance binds a NULL parameter; the database enforces NOT NULL).

**Tier 3: JSON-mapped nested objects (`ToJson()`).**

- **Reads** in SET right-hand values and `Where(...)` (including `== null` / `!= null` -> `IS [NOT] NULL`) go through the provider's JSON functions: SQL Server `JSON_VALUE([Contact], '$.City')`, SQLite `json_extract("Contact", '$.City')`, PostgreSQL `"Contact"->>'City'`. Predicate helpers also work on JSON members: collection `IN` (incl. negated), string `Contains`/`StartsWith`/`EndsWith`/`Equals`, `string.IsNullOrEmpty`/`IsNullOrWhiteSpace`, and `EF.Functions.Like`. String `+` concat over a JSON string wraps the read in `COALESCE(read, '')` on all providers (matching EF; SQL Server then applies `+`, SQLite/PostgreSQL `||`).
- **Whole-document writes**: `Set(x => x.Contact, capturedPoco)` replaces the container column with one JSON document serialized at bind time by EF Core's own JSON value writers — the same document EF writes for a `ToJson()` container. Converters (`HasConversion(...)`, e.g. enum-as-string), provider value formats, fluent `HasJsonPropertyName(...)` and `[JsonPropertyName]` names, EF member ordering, and explicit `null` members all match EF. Supported: owned `ToJson()` and complex-type `ToJson()` root containers; nested owned/complex objects (including self-referencing complex types — EF metadata supplies only the first nested level of a self-reference, so deeper levels follow EF's own document shape); owned and complex collections nested inside the container; complex collections as the root JSON array document (`Set(x => x.Stops, list)` — a root owned *collection navigation* is not a valid whole-document target and throws); primitive collections (`null` vs `[]` stay distinct); field-backed members. Not supported (each throws with the reason in the message): computed (lambda) SET values for a whole-document write (the document is serialized at bind time, so pass a container instance or null); hierarchy/polymorphic containers (the member set depends on the runtime type plus a discriminator); a mapped property with no EF JSON writer (EF itself cannot persist it inside a JSON document); a value that is not an instance of the mapped container type. System.Text.Json shaping attributes other than `[JsonPropertyName]` (`[JsonIgnore]`, `[JsonConverter]`, naming policies) are **not** consulted — EF metadata is the source of truth, so a member EF maps is always written (this replaces the older plain-System.Text.Json serializer). Whole-document writes of a *nested* sub-document (`Set(x => x.Contact.Address, poco)`) remain unsupported — set its scalar members per path instead. Per-path writes remain the recommended way to patch a single member.
- **Per-path patches**: `Set(x => x.Contact.City, "Austin")` patches one member. Distinct paths into the same container merge into **one nested patch chain** in user call order (innermost call first): `SET [Contact] = JSON_MODIFY(JSON_MODIFY([Contact], '$.City', @p0), '$.ZipCode', @p1)`. Computed SET values compose as the patch's new-value argument. The same path twice throws, and a whole-document Set plus a path Set on the same container in one operation throws in both orderings. Patching a member of a NULL container leaves the container NULL on every provider (the provider patch functions propagate NULL) and the matched row still counts as affected.
- **Upsert**: matched updates carry JSON patches fine; the upsert **INSERT** payload cannot carry JSON containers yet (there is no container property in EF's metadata); freshly inserted rows simply get no JSON document and any NOT NULL constraint surfaces from the database.

All three tiers at work on a JSON-mapped `Customer.Contact`:

```csharp
// reads: JSON functions plug into Where(...) and computed SET values
b.Update<Customer>(op => op.Where(x => x.Contact.City == "Portland")
                           .Set(x => x.Name, x => x.Contact.Email.ToUpper()));
// SQL Server: WHERE JSON_VALUE([Contact], '$.City') = @p0
//             SET [Name] = UPPER(JSON_VALUE([Contact], '$.Email'))

// whole-document write: the POCO is serialized at bind time into one JSON parameter
ContactInfo captured = new() { Email = "n@a.pt", City = "Austin", ZipCode = 78701 };
b.Update<Customer>(op => op.Where(x => x.Id == 5).Set(x => x.Contact, captured));

// per-path patches into the same container merge into one nested chain
b.Update<Customer>(op => op.Where(x => x.Id == 5)
                           .Set(x => x.Contact.City, "Austin")
                           .Set(x => x.Contact.ZipCode, 78701));
// SQL Server: SET [Contact] = JSON_MODIFY(JSON_MODIFY([Contact], '$.City', @p0), '$.ZipCode', @p1)

// null reads translate to IS [NOT] NULL
b.Update<Customer>(op => op.Where(x => x.Contact.City == null)
                           .Set(x => x.Name, "no city"));
// SQL Server: WHERE JSON_VALUE([Contact], '$.City') IS NULL

// upsert: JSON patch on the matched row; the insert carries no JSON document
b.Upsert<Customer>(u => u.MatchOn(x => x.Id)
                          .Update(x => x.Contact.City, "Austin")
                          .Insert(new Customer { Id = 5, Code = "C5", Name = "New" }));
```

**Null path-patch values differ per provider:**

| Provider | Patch function | `Set(path, null)` result |
|---|---|---|
| SQL Server | `JSON_MODIFY` (lax) | **Removes the member** from the document (matches EF Core's own patch behavior) |
| SQLite | `json_set` | Stores a **JSON null** at the path |
| PostgreSQL | `jsonb_set` | Stores a **JSON null** at the path |

Code written against SQL Server removes the member, while SQLite and PostgreSQL leave a JSON null in its place; the member reads back as `null` either way, but the key remains present in the stored document on those two providers.

**Null semantics generally.** An unmatched optional navigation yields SQL `NULL` (the subquery returns no row); a JSON path over a missing key follows the provider function's semantics; constraint violations (e.g. writing NULL into a NOT NULL column) are surfaced by the database, never normalized client-side.

**Long-running applications.** All caches whose keys or values hold EF model metadata are stored as runtime annotations on the model objects themselves, so cache lifetime equals model lifetime; transient models are never retained by this library (verified by a GC-longevity test in CI). Note a separate EF Core behavior: EF itself pins one internal service provider per distinct `DbContextOptions` forever unless you call `.EnableServiceProviderCaching(false)`; that retention is EF's, not this library's. CLR-metadata-keyed caches (compiled expression evaluation) use ordinary static dictionaries whose keys live for the assembly lifetime.

**Known edges.** TPH (table-per-hierarchy) derived-type flattened members are under-enumerated in upsert insert payloads when binding resolves against a sibling/base type; flattened columns of derived types may not all be inserted. Nested whole sub-document targets (`Set(x => x.Contact.Nested, obj)` where `Nested` is a complex member inside the container) are rejected with a clear message (a raw JSON string without a `JSON_QUERY` wrapper would not round-trip); scalar members inside containers keep working per-path.

### Deferred builder

```csharp
IBulkBatch batch = db.CreateBulkBatch();
batch.Update<Item>(op => op.Where(x => x.Id == 6).Set(x => x.Key1, "Value1"));
var r = await batch.ExecuteAsync(ct);
```

## Documentation

See [Design & Architecture](docs/DESIGN.md) for semantics, the translation pipeline and provider strategies.

## Observability (OpenTelemetry)

Bulk execution emits traces through an inbox `ActivitySource`. No library package references `OpenTelemetry.*`, so no extra dependencies are needed.

- Each non-empty batch produces one `BulkExecute` client span and one `BulkExecute.Chunk` child span per database round-trip. Spans nest under the ambient `Activity.Current`.
- Spans contain counts, provider and operation names, and row counts. SQL text is attached only if you opt in; parameter values are never attached.
- Instrumentation options are process-wide and set once at startup. They are separate from `BulkExecuteOptions` and `DbContext` setup:

```csharp
builder.Services.AddNSLabsBulkInstrumentation(o =>
{
    o.EnableChunkSpans = true;      // per-chunk child spans (default true)
    o.RecordException = true;       // "exception" span events (default true)
    o.CaptureCommandText = false;   // db.statement (default false, truncated)
    o.MaxCommandLength = 4000;      // db.statement truncation guard
});
```

Collect the spans with the standard SDK. Sampling is controlled by the SDK sampler:

```csharp
builder.Services.AddOpenTelemetry().WithTracing(t => t
    .AddSource(BulkExecuteTelemetryNames.SourceName)); // "NSLabs.EFCore.Extensions"
```

With no listener attached, no spans are created. To try it locally, run `NSLABS_OTEL_CONSOLE=true dotnet run --project samples/NSLabs.EFCore.Extensions.Samples.Sqlite`.

## Sample applications

The samples share a common project plus one host per provider:

- `samples/NSLabs.EFCore.Extensions.Samples.Shared/` holds the provider-agnostic domain and scenarios (`Basic`/`Advanced`/`Transaction`/`RealWorld`/`TableApiAndOptions`). Each run starts by clearing the database.
- `samples/NSLabs.EFCore.Extensions.Samples.SqlServer/` is a minimal host using `Host`, `Microsoft.Extensions.Logging.Console` and `UseSqlServer`.
- `samples/NSLabs.EFCore.Extensions.Samples.Sqlite/` is a minimal host using `UseSqlite` with `Data Source=nsamples.db`.
- `samples/NSLabs.EFCore.Extensions.Samples.Npgsql/` is a minimal host using `UseNpgsql` with `Host=localhost;Port=5432;...` and `postgres:17` via compose.

Run them like this:
```bash
# SQLite (file-based database)
dotnet run --project samples/NSLabs.EFCore.Extensions.Samples.Sqlite

# PostgreSQL via Docker (database created by EnsureCreatedAsync)
docker compose -f samples/NSLabs.EFCore.Extensions.Samples.Npgsql/docker-compose.yml up --build
# or against a local PostgreSQL instance:
dotnet run --project samples/NSLabs.EFCore.Extensions.Samples.Npgsql

# SQL Server on Windows (LocalDB) or Linux with an environment override; database created by EnsureCreatedAsync
dotnet run --project samples/NSLabs.EFCore.Extensions.Samples.SqlServer

# SQL Server via Docker on Linux, Windows or macOS; only sample logs are shown
docker compose -f samples/NSLabs.EFCore.Extensions.Samples.SqlServer/docker-compose.yml up --build --attach samples
```

## Transactions

Bulk operations do not create a transaction. Like `EFCore.BulkExtensions` and EF Core `ExecuteUpdate`, each statement relies on the database's implicit per-statement transaction. If you need all-or-nothing behaviour across operations, chunks or a mix of bulk work and `SaveChanges`, start a transaction yourself:

```csharp
// 1. No transaction (default): each statement commits individually
var reading = new EnergyReading
{
    MeterId = "MTR-1001",
    Date = DateTime.UtcNow.Date,
    ConsumptionKwh = 18.42,
    RecordedAt = DateTime.UtcNow
};

var r = await db.BulkExecuteAsync(b =>
{
    b.Update<Item>(op => op.Where(x => x.Id == 6).Set(x => x.Key1, "V1"));
    b.Upsert<EnergyReading>(u => u.MatchOn(m => new { m.MeterId, m.Date })
                                  .Update(m => m.ConsumptionKwh, reading.ConsumptionKwh)
                                  .Update(m => m.RecordedAt, reading.RecordedAt)
                                  .Insert(reading));
});

// 2. Caller-managed transaction: atomic
await using var tx = await db.Database.BeginTransactionAsync();
try
{
    await db.BulkExecuteAsync(b => { b.Update<Item>(...); b.Delete<AuditLog>(...); });
    await db.SaveChangesAsync(); // optional: participates in the same transaction
    await tx.CommitAsync();
}
catch { await tx.RollbackAsync(); throw; }

// Raw ADO.NET transaction must be flowed via EF:
await db.Database.UseTransactionAsync(connTx);
await db.BulkExecuteAsync(b => { ... });
```

The executor uses `Database.CurrentTransaction` (`command.Transaction = CurrentTransaction.GetDbTransaction()`) and never commits or rolls back. `ThrowIfZeroAffected` is checked after all chunks. Without a transaction, earlier chunks have already committed; with one, the caller can roll them back.

## Repository

[niravinfo/NSLabs.EFCore.Extensions](https://github.com/niravinfo/NSLabs.EFCore.Extensions)

## License

MIT. See [LICENSE](LICENSE).
