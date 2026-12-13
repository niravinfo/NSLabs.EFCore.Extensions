# NSLabs.EFCore.Extensions Design Document

Batched conditional bulk update / upsert for Entity Framework Core.

Status: implemented. SQL Server, SQLite and PostgreSQL (Npgsql) providers are shipped, with batched updates and deletes, MERGE / ON CONFLICT upserts, golden-SQL and live integration suites, and samples for all providers.
Target: SQL Server, SQLite and PostgreSQL supported; MySQL to follow.

---

## 1. Problem Definition

Standard EF Core tooling does not cover this scenario:

- Not "update 10,000 rows with the same values". That is what `ExecuteUpdateAsync`
  or staging-table bulk tools do.
- This library: "execute *N different statements*, each with its own `WHERE` filter and its own
  `SET` payload, in one database round trip".

```sql
Op 1: UPDATE Items SET Key1 = 'V1', Key2 = 5        WHERE Id = 6
Op 2: UPDATE Items SET Key1 = 'V1', Key2 = 5, K3 = 0 WHERE Key1 = 'Old' AND Key2 = -1
```

The same idea applies to upserts: N operations, each with a payload, a conflict or match key
and an optional guard condition.

### Execution semantics

Operations apply sequentially in submission order. Later operations see writes made by
earlier ones, matching the behavior of sending them one by one without the extra round trips.

> Unlike one large `UPDATE ... CASE WHEN ...` statement, where every filter sees pre-state,
> this library provides sequential semantics.

### Comparison

| Tool | Gap vs requirement |
|---|---|
| `ExecuteUpdateAsync` | 1 filter + 1 payload per call -> N round trips |
| FlexLabs.Upsert | 1 op per call; no arbitrary-filter updates |
| EFCore.BulkExtensions | PK-only matching for updates; loads data first in some modes |
| linq2db `MergeInto` | Good upsert, but one source-set per call |

The uncovered case is a batch of heterogeneous conditional DML in a single round trip using EF metadata.

---

## 2. Public API Design

### Primary API: context-level multi-table batching

Operations can span multiple tables and kinds (update, upsert, delete) in one round trip.
There is no implicit transaction; callers use `Database.BeginTransactionAsync()` when they
need atomicity (see `README.md#transactions`). Statements execute in submission order,
so callers control FK-safe sequencing just as they would with raw SQL.

```csharp
var today = DateTime.UtcNow.Date;
var r = await db.BulkExecuteAsync(b =>
{
    b.Update<Item>(op => op.Where(x => x.Id == 6)
                           .Set(x => x.Key1, "Value1")
                           .Set(x => x.Key2, 5));      // expression style

    b.Update<Item>(new[] { e1, e2 });                  // entity style, same table

    b.Update<Order>(op => op.Where(x => x.Status == OrderStatus.Pending)
                            .Set(x => x.Status, OrderStatus.Shipped));

    // Page-view counter: increment existing rows, insert missing ones with Views = 1.
    b.Upsert<DailyArticleViews>(u => u.MatchOn(v => new { v.ArticleId, v.Date })
                                      .Update(v => v.Views, v => v.Views + 1)
                                      .Insert(new DailyArticleViews { ArticleId = 42, Date = today, Views = 1 }));

    b.Delete<AuditLog>(op => op.Where(x => x.Created < cutoff));
});
```

Single-table DbSet extensions delegate to the same engine:

```csharp
await db.Items.BulkUpdateAsync(b => { ... });
await db.Items.BulkUpsertAsync(b => { ... });
```

### Deferred batch building

For complex business logic, operations can be accumulated across methods and executed at
the end in one round trip. Submission order is preserved: the order of Add calls is the
execution order, which allows FK-safe sequences. Transactions are caller-controlled
(see `README.md#transactions`):

```csharp
IBulkBatch batch = db.CreateBulkBatch();

batch.Update<Item>(op => op.Where(x => x.Id == 6).Set(x => x.Key1, "Value1"));
// ... add more operations here (any table) ...
if (auditEnabled)
    batch.Delete<AuditLog>(op => op.Where(x => x.Created < cutoff));

var r = await batch.ExecuteAsync(ct);
```

The inline form (`db.BulkExecuteAsync(b => ...)`) does the same thing: create a batch,
run the action, then execute.

Deferred-builder design rules:

| Concern | Decision |
|---|---|
| Validation timing | Metadata validated on every Add call (throws at the offending line); SQL generation/chunking deferred to `ExecuteAsync` |
| Reusability | `ExecuteAsync` does not clear the builder; re-execution allowed and naturally idempotent (absolute-value writes) |
| Thread safety | Not thread-safe; single logical unit of work (matches DbContext conventions) |
| Context affinity | Bound to creating `DbContext`; follows its lifetime; never shared across contexts |
| Empty batch | No-op result without a round trip |
| Per-op counts | Global index = insertion order across all Add calls |
| Dup-key detection | At `ExecuteAsync` (O(n²) check avoided on Add); error names type + both op indices |

Two value styles are available.

### Style A: expression based

```csharp
var result = await db.Items.BulkUpdateAsync(b =>
{
    b.Add(op => op
        .Where(x => x.Id == 6)                       // any LINQ predicate
        .Set(x => x.Key1, "Value1")
        .Set(x => x.Key2, 5));

    b.Add(op => op
        .Where(x => x.Key1 == "OldValue" && x.Key2 == -1)
        .Set(x => x.Key3, 0));
}, ct);
```

### Semantic contract

| Aspect | Expression style | Entity style |
|---|---|---|
| Columns written | Only columns named in `.Set()` | Every mapped scalar column except keys/store-generated |
| NULL handling | You choose what you set | NULLs written as NULL (same rule as EF `UpdateRange`) |
| Match key | Any `.Where()` predicate | PK values from instance; custom matcher optional |

### Upsert API

Conflict target defaults to PK; per-op guard optional.

```csharp
await db.Items.BulkUpsertAsync(b =>
{
    // Nightly smart-meter sync: match refreshes only the two feed columns;
    // a missing (meter, day) row inserts the whole reading instead.
    // Optional `.UpdateWhen(...)` gates the matched update only (never the insert).
    b.Add(op => op
        .MatchOn(r => new { r.MeterId, r.Date }) // conflict target (omit → PK); key value comes from the Insert row
        .Update(r => r.ConsumptionKwh, reading.ConsumptionKwh) // matched-write payload, one call per column
        .Update(r => r.RecordedAt, reading.RecordedAt)
        .Insert(reading)); // row for NOT-MATCHED case
});
```

### Result object

Per-operation affected-row counts are returned in the same round trip.
See `BulkExecuteResult` / `OperationResult` in `src/NSLabs.EFCore.Extensions/BulkExecuteResult.cs`.

Multi-table calls share the parameter budget (~2100 on SQL Server) across all operations;
chunk boundaries may fall anywhere in the sequence. When wrapped in an ambient `Database.CurrentTransaction`, all chunks run inside that single transaction with order preserved; otherwise each statement uses its implicit per-statement transaction (see `README.md#transactions`).

Use case: `result.Operations[0].RowsAffected == 0` means that filter matched nothing,
so callers can confirm changes before replying to users. A planned `throwIfZeroAffected`
option builds on this.

### Options

- Chunk size (parameter budget)
- Transaction: caller-managed via `Database.BeginTransactionAsync()` for all-or-nothing; there is no implicit transaction (see `README.md#transactions`)
- `throwIfZeroAffected` per-operation verification (rolls back only inside an ambient transaction)
- Command timeout
- Per-`DbContext` defaults via `UseBulkExecute(...)` (`IDbContextOptionsExtension`); explicit per-call `BulkExecuteOptions` object fully replaces them. Unconfigured -> factory defaults (`MaxParametersPerCommand=2000`, `ThrowIfZeroAffected=false`, `CommandTimeout=null`).

---

## 3. Translation pipeline

```
Fluent model → Metadata binding → Grouping/Chunking → Provider strategy → DbCommand(s) → Result
```

1. Metadata binding: resolve predicate and `.Set()` lambdas against `IModel` for each
   operation's entity type (operations may span tables):
   - Column names with provider quoting
   - Table mapping
   - Value converters applied to constants (enums to ints, for example)
   - Store-generated columns rejected or excluded automatically
2. Validation:
   - Unknown property produces a clear exception; SQL is never built by string interpolation
   - Duplicate upsert match-keys inside one batch are detected before execution
     (SQL Server MERGE and PostgreSQL `ON CONFLICT` both fail on affecting the same row twice)
   - Empty operations are a no-op
3. Inheritance: TPH gets a discriminator filter injected into `WHERE`; TPT is blocked with an explicit error in v1.
4. Change tracking: untouched by default, as with `ExecuteUpdateAsync`; an opt-in flag may be added later.

Execution goes over the context's connection + current transaction (`Database.CurrentTransaction`),
so logging, interceptors, and retry strategies keep working.

> Observability note: execution bypasses EF command interceptors (it uses
> `GetDbConnection()` and a raw `DbCommand`), so EF's own command diagnostics do not
> fire for these round-trips. The library emits its own spans: one `BulkExecute` client
> span per batch (opened in `BulkBatch.ExecuteCoreAsync`) and one `BulkExecute.Chunk`
> child span per executed chunk. The three provider executors share one helper.
> Instrumentation is configured process-wide through
> `services.AddNSLabsBulkInstrumentation(...)` or `BulkInstrumentation.Configure`,
> separately from `DbContext` setup and `BulkExecuteOptions`.

---

## 4. Execution strategies per provider

### Strategy A: batched parameterized script (v1 default, works everywhere)

```sql
UPDATE [Items] SET [Key1] = @p0, [Key2] = @p1 WHERE [Id] = @p2;
UPDATE [Items] SET [Key1] = @p3 WHERE [Key1] = @p4 AND [Key2] = @p5;
```

- One `DbCommand`, one round trip; all values are parameters (never interpolated).
- Chunking by parameter budget: SQL Server about 2100 parameters per request, MySQL and Npgsql about 65k placeholders. An operation with 4 parameters allows roughly 500 operations per batch on SQL Server. All chunks run inside a single transaction only when the caller uses an ambient `Database.CurrentTransaction`; otherwise each statement commits on its own (see `README.md#transactions`).
- Sequential semantics follow from the statement order.
- Per-operation counts are returned through appended captures in the same round trip:

```sql
UPDATE [Items] SET [Key1] = @p0 WHERE [Id] = @p1;
SELECT @rc_0 = @@ROWCOUNT;
UPDATE [Items] SET [Key1] = @p2 WHERE [Key1] = @p3 AND [Key2] = @p4;
SELECT @rc_1 = @@ROWCOUNT;
SELECT @rc_0 AS Op0, @rc_1 AS Op1;   -- final single result set read back
```

- SQLite caveat: Microsoft.Data.Sqlite batching support is unreliable, so operations run
  sequentially in-process (there is no network cost) inside one transaction.

### Strategy B: staging table plus set-based UPDATE JOIN (phase 2)

For thousands of operations, group them by predicate shape (same properties and operators),
stage match-columns + set-columns into temp table/TVP, emit:

```sql
UPDATE i SET i.Key1 = o.S_Key1
FROM Items i JOIN #ops o ON i.Key1 = o.M_Key1 AND i.Key2 = o.M_Key2;
```

Constant parameter count regardless of op count. Requires temp-table DDL permissions.
Opt-in mode only.

### Large `IN` lists (all providers)

Large `Contains` filters collapse to one parameter instead of one-per-value
(5000 ids = 1 param, never throws): SQL Server `OPENJSON` above 100 non-null
values, PostgreSQL always `= ANY` (typed array), SQLite `json_each` above 50.
Thresholds are heuristics for shared 2000-parameter chunks versus single queries;
correctness never depends on them. An overflow backstop converts every convertible
`IN` when the operation would exceed the budget.

Nulls (EF10-exact): strip from every payload; branch iff `hasNull && columnNullable`
(`(FAST OR col IS NULL)`; negated `NOT FAST AND col IS NOT NULL`, or
`NOT FAST OR col IS NULL` when null-free); drop silently vs non-null columns;
all-null -> `IS NULL`/`IS NOT NULL` (0 params); empty -> `1=0`/`1=1`.
Negation distributes (`SqlNotNode(SqlInNode)` only, never a `NOT (...)` wrapper);
`OR`-expansions are parenthesized (parts AND-join bare).

Counting contract: fast = 1, slow = non-null count, empty/all-null = 0.
Counter and emitter recompute the same pure rule, so plans and params agree by
construction. Core carries no provider dialect: neutral plumbing
in core `LargeListHelper`, dialect beside each generator (`SqlServerLargeList`,
`NpgsqlLargeList`; SQLite needs none beyond SQL text).

Deliberate EF10 deviations (all produce the same results): parameterized `IN (@p...)`
for small lists (never inline constants, so queries stay injection-proof and budgets
remain countable); `WITH` whenever the converted type is known exactly and untyped
`OPENJSON` otherwise (`WITH` describes the converted domain); no padding;
our own `@pN` parameter names; `byte[]` element lists stay multi-parameter in v1.

### Upsert generation

Grouped by (conflict-target shape, guard shape):

- SQL Server:

```sql
MERGE INTO Items WITH (HOLDLOCK) AS t
USING (VALUES (@pk0, @v0, @g0)) AS s(Id, Key1, Guard)
ON t.Id = s.Id
WHEN MATCHED AND t.Status <> s.Guard THEN UPDATE SET Key1 = s.Key1
WHEN NOT MATCHED THEN INSERT (...) VALUES (...);
```

Multiple MERGEs allowed in one batch. HOLDLOCK documented as required for race safety;
MERGE's known bugs noted.

- PostgreSQL:

```sql
INSERT INTO items (...) VALUES (...), (...)
ON CONFLICT (code) DO UPDATE SET key1 = EXCLUDED.key1
WHERE items.status <> s.guard;
```

Source becomes subselect when guards present.

- MySQL/Pomelo: `INSERT ... ON DUPLICATE KEY UPDATE col = VALUES(col)`; guards only via
  `col = IF(<cond>, VALUES(col), col)`, or deferred (decide in M4).
- SQLite: native `ON CONFLICT DO UPDATE` (3.24+) with `WHERE`.
- Fallback pair for odd cases: `UPDATE ...; INSERT ... SELECT ... WHERE NOT EXISTS(...)`
  in one transaction when wrapped (race-safety caveats documented).

Guard-false semantics: row exists -> leave untouched (correct).

---

## 5. Edge-case matrix (test targets)

- NULL comparisons, unicode, decimals
- Guid / composite / string keys
- Enums + value converters
- Zero-match ops
- Overlapping-filter ordering semantics
- Duplicate upsert keys
- >chunk-size splitting
- Ambient transaction reuse
- Execution-strategy retry wrapping
- Discriminator filtering (TPH)
- Rowversion checks (explicit non-goal for v1)

---

## 6. Repository layout

```
src/
  NSLabs.EFCore.Extensions/          # API, fluent builders, translation, orchestration (provider-neutral)
                               # provider strategy classes embedded (single package decision)
tests/
  NSLabs.EFCore.Extensions.Tests.Unit/         # golden-SQL snapshots per provider
  NSLabs.EFCore.Extensions.Tests.Integration/  # Testcontainers (sqlserver, postgres, mysql) + SQLite in-memory
samples/
```

---

## 7. Milestones

| Milestone | Scope |
|---|---|
| M0 | Solution skeleton: fluent builders (`BulkUpdateBuilder`, `UpsertBuilder`), op model, metadata binder, `IBulkOperationExecutor` abstraction, SqlServer strategy stub, unit test project with golden-SQL snapshot harness |
| M1 | Batched UPDATE execution on SQL Server (chunking by param budget, ambient transaction reuse, per-op rowcounts) |
| M2 | Grouped MERGE upsert and duplicate-key pre-validation |
| M3 | PostgreSQL provider (shipped: `NSLabs.EFCore.Extensions.Npgsql`, `ON CONFLICT` upserts, `65535` param cap, `TRUE` booleans, qualified `"Table"."Col"` guards/computed) |
| M4 | SQLite provider (shipped); MySQL to follow |
| M5 | Staging-table fast path, benchmarks, docs polish |

---

## 8. Locked decisions

| Decision | Choice |
|---|---|
| First provider | SQL Server |
| API styles | Both (expression + entity) |
| Per-op affected counts | Yes for SQL Server v1 (same round trip); capability flag per provider |
| Packaging | One package (`NSLabs.EFCore.Extensions`), all providers embedded |
| NuGet id / namespace | `NSLabs.EFCore.Extensions` |
| Entry points | `db.BulkExecuteAsync(...)` inline; `db.CreateBulkBatch()` deferred builder (accumulate anywhere, execute once); `db.Items.BulkUpdateAsync/BulkUpsertAsync` as single-table sugar |
| Multi-table batching | Yes. One round trip across all operations; submission order defines execution and FK-safe sequencing. The transaction is caller-controlled: there is no implicit transaction, and `Database.CurrentTransaction` is respected (see `README.md#transactions`). |
| Per-provider capability (hard rule) | Ship native support per provider; never hold back all providers because one lacks support. Core builds provider-neutral nodes; each generator emits natively or throws a provider-specific `NotSupportedException` naming the required version or level and how to enable it. No silent cross-dialect rewrites with diverging semantics: for example, `CASE WHEN` is not used as a substitute for `LEAST`, because `LEAST` ignores NULLs while `CASE WHEN` takes the `ELSE` branch. Fail fast instead, as EF Core does. |

---

## 9. Appendix: nested computed SET (navigations, flattened, JSON) - implemented

Branch `feat/computed-set-navigations` (2026-12-06). User-facing
behavior and limitations are documented in `README.md` ("Nested computed SET"); this
appendix records the verified internals: EF metadata accessors, the cache-lifetime
policy, per-provider JSON patch shapes, and the upsert flattened-columns fix.

### 9.1 Verified EF Core metadata APIs (EF 10.0.15 on net10.0, EF 11.0.0 on net11.0)

All verified by compile/run spike against the exact referenced package versions; behavior
is additionally pinned by golden-SQL tests. Identical on both versions:

- `GetOrAddRuntimeAnnotationValue<TValue, TArg>(string, Func<TArg?, TValue>, TArg?)` is an
  **interface method on `IAnnotatable`** (not an extension), callable on `IEntityType`,
  `IComplexType` and `IProperty`. `FindRuntimeAnnotationValue(string)` and
  `AddRuntimeAnnotation(string, object?)` also verified. No `ConditionalWeakTable`
  fallback was needed on either TFM.
- JSON container metadata: `RelationalTypeBaseExtensions.GetContainerColumnName()` on
  `IReadOnlyTypeBase` (returns the container column, e.g. `Contact`; null on
  non-container types) and `Property.GetJsonPropertyName()` (Relational extension;
  null when unset, so the resolver falls back to the member name). Both usable from the
  core project via the Relational reference.
- **No container `IProperty` exists** for a `ToJson()` mapping: the owner's property list
  contains only scalar/flattened columns; the container is never a property. Consequently
  an `IsJsonColumn` property check does not exist as such in these versions (compile-probed);
  the binding model carries `(string containerColumnName, IProperty? scalarProperty)`
  instead of two properties.

### 9.2 Cache-lifetime policy (implemented)

Binding constraint (the design spec's "Caching & lifetime" section): caches keyed by, or
holding values referencing, EF model metadata must never outlive the model.

- **Storage**: every metadata-keyed cache is a **runtime annotation on the metadata
  object** (namespaced prefix `NSLabs.EFCore.Extensions:`), so cache lifetime equals model
  lifetime and GC collects both together. This replaced the four static
  `ConcurrentDictionary`s in `ModelBinder` (table name, column name, converter, compiled
  getter).
- **Thread-safety (verified, not assumed)**: EF's shared `AnnotatableBase` stores runtime
  annotations in a `ConcurrentDictionary<string, Annotation>` on **both** referenced
  versions (verified by reflection against the shipped assemblies). The implementation
  uses a lock-free `FindRuntimeAnnotationValue` fast path plus a locked, double-checked
  `AddRuntimeAnnotation` cold path; `ModelScopedCacheConcurrencyTests` races reader/writer
  threads from a cold cache and asserts every concurrent read equals EF's own metadata
  answers.
- **Enforcement in CI**: `ModelScopedCacheLifetimeTests` builds throwaway models, warms
  the model-scoped cache infrastructure through real production translations (scalar
  Where + Set plus a navigation-hop SET and a whole-document JSON write: table, column,
  converter, getter, member-hop, navigation-tail and JSON document write-plan caches),
  drops all references, forces GC, and asserts every `WeakReference` probe is dead.
  It does not exercise every cache *consumer* (e.g. per-path patch plans are outside
  its warm loop), so it pins the model-lifetime policy, not full-feature
  coverage. The test was proven sensitive by failing against the pre-retrofit
  implementation (stash control experiment).
- **Honest boundary: EF's own retention**: EF Core 10/11 pins one internal service
  provider per **distinct `DbContextOptions`** in a static `ServiceProviderCache`, forever
  (reproduced with a plain EF scratch app, zero NSLabs code). That retention is EF's, not
  this library's; the GC test therefore uses `.EnableServiceProviderCaching(false)` so only
  code under test can retain a model. Users running truly transient models should know
  about the EF option.
- CLR-metadata-keyed caches (compiled expression evaluation, `ExpressionEvaluatorCache`)
  keep ordinary static dictionaries: their keys (`MemberInfo`, `Type`, expression shapes)
  live for the assembly lifetime and never entrap EF objects.

### 9.3 JSON patch shapes per provider

All providers emit **one merged nested patch chain per container column** at the first
path-Set's position, in user call order, innermost = first `Set`:

```sql
-- SQL Server                     -- SQLite                                  -- PostgreSQL
SET [Contact] =                   SET "Contact" =                           SET "Contact" =
  JSON_MODIFY(                      json_set(                                  jsonb_set(
    JSON_MODIFY([Contact],            json_set("Contact",                         jsonb_set("Contact",
      '$.City', @p0),                   '$.City', @p0),                             '{"City"}', to_jsonb(@p0)),
    '$.ZipCode', @p1)                  '$.ZipCode', @p1)                           '{"ZipCode"}', to_jsonb(@p1))
```

- **PostgreSQL patch values** use `COALESCE(to_jsonb(@p), 'null'::jsonb)` with quoted
  path-array segments (`'{"City"}'`), so whitespace-padded or `null` JSON names stay
  addressable, not
  `@p::jsonb`; a scalar string `'Austin'::jsonb` errors (not valid JSON), while
  `to_jsonb` produces the correct JSON scalar. The `COALESCE` matters because
  `to_jsonb` is STRICT: `to_jsonb(SQL NULL)` is SQL NULL, and `jsonb_set` with a SQL
  NULL new value would NULL the whole document (see the null bullet below). EF's own
  provider has no per-path patch translation to mirror (it always writes whole jsonb
  columns), so `to_jsonb` is the semantic requirement.
- **Whole-document writes** are one pre-serialized JSON string parameter everywhere:
  `SET [Contact] = @pN` (SQL Server, SQLite) and `SET "Contact" = @pN::jsonb` (PostgreSQL,
  explicit cast because the column is jsonb). Null POCO means SQL NULL. Serialization is
  EF-parity (see 9.7): at bind time `JsonDocumentWritePlan` renders the document with EF's
  own per-property `JsonValueReaderWriter`s and `GetJsonPropertyName()` names in EF layout
  (scalars + primitive collections sorted by JSON name, then nested objects/arrays; null
  members explicit; shadow properties skipped) — the same document EF writes on insert.
- **Null patch values:** SQL Server `JSON_MODIFY` lax mode **removes the member** (EF
  parity, dotnet/efcore#33392); SQLite `json_set` and PostgreSQL store a **JSON null**
  at the path. PostgreSQL needs the handling above to get there: `jsonb_set` is
  STRICT (NULL ON NULL INPUT) and `to_jsonb(SQL NULL)` is SQL NULL, so a bare
  `to_jsonb(@p)` NULL patch would NULL the entire document column (PG bug #13961;
  same defect acknowledged in efcore.pg#3850). The COALESCE also covers patch values
  that are only NULL at runtime (computed SET expressions), which a client-side
  constant check could not catch. A patch value already known to be NULL at emission
  emits the `'null'::jsonb` literal with no parameter instead, because an untyped NULL
  parameter cannot drive `to_jsonb(anyelement)` (PG 42804). Patching a member of a
  NULL container leaves the container NULL on all providers (the patch functions
  propagate NULL) and the matched row still counts as affected.
- **Typed (non-string) reads**: SQL Server wraps with `CAST(JSON_VALUE(...) AS {store
  type})` whenever the CLR type is not string (`JSON_VALUE` returns fixed nvarchar(4000));
  SQLite emits **no CAST** (`json_extract` returns the JSON value's natural type and
  comparisons coerce under SQLite's flexible typing); PostgreSQL **CASTs** (`->>` returns
  text and PG has no implicit text/integer comparison operator; efcore.pg#3784
  corroborates). Paths convert `$`-form to PG's `{A,B}` array literal.
- **Verification modality**: nested-tier and JSON SQL is executed against live servers by
  the integration suite on all three providers (PostgreSQL via Testcontainers);
  golden-SQL unit tests additionally pin the generated shapes (path reads, `to_jsonb`
  patching, null-patch semantics) on every provider.

### 9.4 Upsert INSERT flattened-columns fix

`ModelBinder.GetFlattenedInsertColumns` (added when SQLite integration proved the gap)
enumerates root complex properties (recursively, nested complex properties included) and
table-sharing owned navigations (recursively, with a visited-entity set preventing
inverse-ownership loops); each leaf becomes an insert column with a hoisted, precompiled
per-row reader. Columns land after the root scalars, before the discriminator; full-row
matched updates also write flattened columns back (EF-parity full-row semantics).
Entity-row `Update(rows)` / `Update(rows, match)` follow the same rule: `BindEntityRows`
reuses the same enumeration and readers for its assignments, after the root scalars.

Boundaries:

- **JSON containers are excluded from INSERT payloads**; a fresh insert whose
  JSON-mapped members are NOT NULL surfaces the constraint from the database, while
  matched updates carry patches fine. This is structural: EF exposes no container
  `IProperty` to enumerate (see 9.1). The same exclusion applies to entity-row
  `Update(rows)`: flattened scalar columns are written back, JSON containers are not;
  write a whole JSON container through the selector API (`Set(x => x.Contact, ...)`).
- **TPH edge (known limitation)**: flattened members declared on TPH *derived* types are
  under-enumerated when binding resolves against a sibling/base type; derived-type
  flattened columns may not all be inserted. Documented limitation; a unit-test pin is a
  candidate follow-up.
- A null container instance on the POCO binds a NULL parameter; no client-side default;
  the database enforces NOT NULL.

### 9.5 Strategy B superseded for this feature

Section 4's "Strategy B: staging table plus set-based UPDATE JOIN (phase 2)" remains
future work for *scaling* bulk operations, but for nested navigation reads it is
**superseded by correlated scalar subqueries** (Approach A of the design spec): they fit
the existing UPDATE/MERGE/on-conflict emission unchanged on all three providers, cost
zero parameters of their own, and need no temp-table permissions.

### 9.6 Performance gate (same-runner A/B vs `main`)

Gate runs used `benchmarks.yml`: baseline `main` vs candidate branch, sequential on one ubuntu runner, `job=Short`, net11.0. Three runs over two fix rounds (commits `40103d0`, `de288c6`).

**Scope:** this gate covers candidate code up to `de288c6` only. Later work, including the EF-parity whole-document JSON writer in 9.7 (`49bf9a2`), is not covered by this verdict: no benchmark in these runs exercised whole-document writes. A bind benchmark case for that writer now exists; a post-scope run covering it is recorded below.

**Same-code noise floor, measured from two independent baseline runs (same `main` code):** median |delta| 4.8%, p90 8.7%, max 12.3%. The Short job cannot resolve a naive "+5%" gate at microsecond scales; all gate decisions were made against this floor.

**Allocations (the load-bearing constraint for never-restarting apps):** the consistent +703 B/op seen in run 1 was eliminated by the two fix rounds. Final run: candidate allocates at parity or less than `main` on most categories (several at -3% to -5%); the remaining per-op floor is structural (BoundAssignment growth, about +40 B on 3-Set shapes).

**Mean times (final run; caveat - environment drift dominates):** most deltas sit inside the noise floor; six microsecond-scale bind benchmarks read +12% to +22% on that run. However, candidate-vs-candidate comparisons across runs 2 to 3 (near-identical code) drifted -39% purely from runner environment, and the baseline itself moved -45% between runs - inter-run variance exceeds the residual. If the residual is real, it is roughly +0.7 to 3 microseconds per single-op bind on the quietest run profile, three orders of magnitude below conducting DB work, and allocations are at parity.

**Verdict:** ruled pass with disclosure - the memory/allocations constraint is met (model-scoped caches, GC-longevity test, per-op allocation parity-or-better); residual mean-time deltas cannot be distinguished from runner noise at this job tier. A job=Default (thorough) run or repeated dispatches remain available for a stricter confirmation. New-feature benchmarks for the three nested tiers (nav subquery, flattened, JSON read) run at roughly 24-30 microseconds bind and 16-24 microseconds bind+generate per op - no pathological costs.

**Post-scope addendum (2026-12-11, run 48711363534 at `c5272f3`):** a later same-runner A/B run (`benchmarks.yml`, `job=Short`, net11.0, vs `main`) exercised the whole-document case added in `b5901fd`. Over the 54 benchmark cases present on both sides, median |mean delta| was 6.6% (p90 13.3%, max 16.9% on a case measuring about 0.04 microseconds/op); allocation deltas had median -3.2% (range -5.8% to +4.5%, worst +114 B/op). The whole-document bind case (`BindWholeDocumentJsonWriteSet`, candidate-only, no `main` equivalent) measured 1.24 microseconds/op and about 2.7 KB/op at Operations 10 and 1000 (2.72 microseconds/op at 10000). **Verdict for code up to `c5272f3`:** pass with disclosure, on the same criteria as above (allocations at parity or better on most cases; residual mean deltas at microsecond scale are within the established noise floor). This addendum does not extend the verdict to commits after `c5272f3`; no A/B run for those commits had been recorded when this was written.

**Enforcement in CI:** `ModelScopedCacheLifetimeTests` (GC: N transient models fully collected) and `ModelScopedCacheConcurrencyTests` (cold-start race across `Environment.ProcessorCount * 2` concurrent tasks) run with the unit suites on every build.

### 9.7 EF-parity whole-document JSON writes (2026-12-10)

Whole-document `Set(x => x.Container, poco)` no longer uses plain System.Text.Json. At bind
time, `JsonDocumentWritePlan` (cached per container type on the metadata object via
`ModelScopedCache`, cache lifetime == model lifetime) renders the document with EF's own
per-property `JsonValueReaderWriter`s and `GetJsonPropertyName()` names, assembled by
`Utf8JsonWriter` in EF's layout. Verified against EF 10.0.15 and 11.0.0 (spikes plus the
Sqlite integration parity tests, which compare our parameter byte-for-byte with EF's own
`SaveChanges` document and read the bulk-written row back through EF):

- Layout: scalars and primitive collections sorted by JSON name (`OrdinalIgnoreCase`) first,
  then nested objects/arrays by JSON name, interleaved across owned navigations and complex
  properties (complex collections render as arrays, nested or as a root array document);
  null members written explicitly; `null` vs `[]` collections stay distinct;
  shadow properties (owned FKs) skipped.
- Converters and provider formats come from EF's writers (enum/decimal-as-string, per-provider
  `DateTime`); nothing is hand-rolled. `HandlesNullWrites` is EF11-only on
  `JsonValueReaderWriter` — the EF10 build writes JSON null directly instead.
- Child plans resolve lazily at write time (a node stores the child `ITypeBase`), so
  self-referencing complex types terminate; EF's nested complex-type metadata does not expand
  the self-reference further, and the writer mirrors that metadata exactly.
- Scalar and complex members are read through EF's access-mode-aware member
  (`GetMemberInfo`: the backing field under the default `PreferField` mode), so a
  transforming getter serializes exactly like `SaveChanges` reads it. Navigation
  nested members fall back to `FieldInfo` when `PropertyInfo` is null.
- EF's validator rejects distinct column names on JSON-mapped properties on both versions
  ("cannot have both a column name and a JSON property name"), so column-name configuration
  inside a JSON document is not an EF-supported shape and needs no handling.

Guards (deliberate limitations, each with its reason):

- Hierarchy/polymorphic containers (EF type with a base type or derived types) throw
  `NotSupportedException` at plan build: the member set depends on the runtime type and EF
  emits a discriminator, which a single declared-type plan cannot reproduce. (EF11 fluent
  cannot construct owned TPH at all — `OwnedNavigationBuilder` has no `HasDiscriminator`.)
- A mapped property with no `JsonValueReaderWriter` throws `InvalidOperationException` naming
  the property: EF itself supplies no JSON writer for that mapping, so EF cannot persist it in
  a JSON document either.
- A value not assignable to the container CLR type throws `InvalidOperationException` naming
  the expected type: EF serializes the declared shape (the old STJ path silently serialized
  any runtime shape).
- System.Text.Json shaping attributes other than `[JsonPropertyName]` (`[JsonIgnore]`,
  `[JsonConverter]`, naming policies) are not consulted: EF metadata is the source of truth.

Unchanged by this work: per-path writes, scalar columns, predicates, computed SET, upsert
INSERT payloads (JSON containers still excluded there), chunking and telemetry.

### 9.3 EF-parity gaps — Phase 1: JSON/closure predicate helpers (2026-12-13)

Probe matrix: `docs/superpowers/probes/2026-12-13-ef-parity-matrix.md` (EF 10.0.15 + 11.0.0,
all providers, offline query + ExecuteUpdate captures).
`SqlLikeNode`/`SqlInNode` now host an arbitrary operand node (generalized
`Translate()` result) plus the terminal scalar property; `SqlNullCheckNode`
gained an operand form for `IsNullOrEmpty`-style helpers over computed/JSON
operands. Parameter counting is recursive (`operand cost + pattern/IN cost`
in `LargeListHelper.SlowCountNode` and every generator walk) — the previous
flat `SqlLikeNode => 1` assumed param-free member operands. IN parameter
conversion keys on result-vs-terminal type match (`ConvertHelperParameter`):
computed operands carry result-domain values, JSON terminals convert through
`ConvertJsonComparisonParameter`. SQLite formats JSON TimeOnly/TimeSpan IN
values through EF's JSON writer (`FormatJsonInValues`), mirroring binary
comparisons. Composition closure (computed operands such as `ToUpper()`
receivers) lands with Phase 2, when the predicate translator gains those
value shapes.


### 9.4 EF-parity gaps — Phase 2: Where value expressions + concat fix (2026-12-13)

Probe matrix: `docs/superpowers/probes/2026-12-13-ef-parity-matrix.md`.
The predicate translator mirrors the SET translator's value shapes: arithmetic
(`+`, `-`, `*`, `/`, `%`), Math (`Abs/Ceiling/Floor/Round/Truncate/Min/Max`),
string transforms, `.Length`, negation, and coalesce — on direct, flattened,
JSON, and composed operands (closure: helper operands go through general
`Translate()`).
String-concat recognition on Sqlite/Npgsql is now recursive
(`IsStringTyped`: string columns, JSON string reads, string parameters,
string-returning methods, nested concats, coalesces). The previous
direct-child heuristic emitted arithmetic `+` for JSON/method/nested concat
in SET contexts (wrong SQL on Sqlite/Npgsql); affected shapes now emit `||`
with a `COALESCE(read, '')` wrap around direct JSON string operands on all
three providers, matching EF's probed form. No pre-existing goldens churned
(the mis-emitted shapes were untested). Decimal Math on Sqlite remains a
documented divergence from EF (EF Sqlite rejects it in queries; SET already
emitted it and Where now mirrors SET).


### 9.5 EF-parity gaps — Phase 3: SET boolean predicates + bool roots (2026-12-13)

Probe: EF `ExecuteUpdate` captures (wrapper-connection capture, matrix doc).
`SqlBoolValueNode` wraps bool-valued SET roots (LIKE predicates, comparisons,
AND/OR/NOT roots, bare bool column/JSON/navigation reads) at the SET entry
point only; ternary tests and logical operands stay predicate-shaped via the
existing `AsBooleanPredicate`. SqlServer renders `CASE WHEN ... THEN CAST(1 AS bit)
ELSE CAST(0 AS bit) END` (EF form; EF's `~col` NOT form is deliberately not
mirrored — the CASE form is bool-correct on bit columns); Sqlite/Npgsql render
the bare predicate (EF Sqlite `instr(...) > 0` Contains form vs library LIKE is a
pre-existing retained divergence). JSON per-path patch values bypass wrapping
(`TranslatePatchValue`); Sqlite's pre-existing SQL-sourced-bool patch guard is
unchanged. String `Equals` as a SET value converts its parameter through the
operand terminal (JSON comparison conversion for JSON terminals).


### 9.6 EF-parity gaps — Phase 4: date/time member parts (2026-12-13)

Probe matrix dated above. `SqlDatePartNode` + translators intercept
date/time part members before chain extraction and recurse on the inner
operand, so parts compose (IN over `Year`, `Date.Day` chains, navigation
terminals in SET) and JSON/flattened operands share one path. Emission is
transcribed from probes: SqlServer `DATEPART`/`CONVERT(date|time, ...)`;
Sqlite `CAST(strftime(...) AS INTEGER)` with EF's `rtrim(rtrim(strftime(...)))`
Date/TimeOfDay forms (TimeOnly parts use EF11's form on both TFMs — EF10
Sqlite rejects them; DateTimeOffset parts throw on Sqlite); Npgsql
`date_part(... AT TIME ZONE 'UTC')::int` for DateTime/DateTimeOffset,
plain `date_part` for DateOnly/TimeOnly, `date_trunc('day', ..., 'UTC')` for
DateTime.Date. TimeSpan parts are supported exactly where probed (SqlServer
`Hours` only; Npgsql all probed totals/components via `date_part('epoch'...)`;
Sqlite none) — this supersedes the spec's blanket TimeSpan non-goal.
Mid-chain scalar diagnostics now name the mapped scalar and the unsupported
member instead of claiming the member is missing from the model.


### 9.7 EF-parity gaps — Phase 5: Convert cast node (2026-12-13)

Probe matrix dated above. `SqlCastNode` wraps Convert operands in both
translators (parity everywhere, including direct root columns — the resolved
human decision). No-ops emit no CAST: int->int, enum->underlying, casts TO an
enum type, and parameter operands fold by evaluating the whole Convert
(captured casts become cast-typed parameters, e.g. (long)capturedInt,
(decimal)(int)2.9 -> 2m). Comparison conversion keys on the cast target:
values already in the cast domain pass through, terminal-domain values
convert through the terminal property (JSON-aware). Emission: SqlServer
`CAST(x AS float|int|bigint|decimal(18,2)|...)`, Sqlite `CAST(x AS REAL|INTEGER|NUMERIC)`
(decimal cast is NUMERIC: EF's probed TEXT spelling only compares
correctly with its registered ef_compare function, which this library does
not register, and raw TEXT comparison is lexical and wrong, for example
'10' > '3' is false; library decimal comparisons remain plain), Npgsql postfix
`x::double precision|int|bigint|numeric|...` (EF's CAST-wrapped double-cast
over JSON reads is emitted as inner CAST + postfix — same semantics).
User-visible fix: `(double)x.Details.Zone / x.Key2` no longer truncates via
integer division. Golden churn is confined to cast shapes (navigation
`(int)x.Order.Amount`, Math chains, captured-cast parameter types).
