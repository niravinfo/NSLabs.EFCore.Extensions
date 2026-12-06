# Nested Computed SET (Navigations, Flattened Nested, JSON Columns) — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Bulk `Set(...)`/`Update(...)`/`Where(...)` expressions honor nested model shapes the way EF Core queries do: FK reference navigations (cross-table), owned-entity/complex-type members flattened into same-table columns, and JSON-mapped nested members — reads via path functions, writes via EF-parity patching — on SQL Server, SQLite, and Npgsql, with model-scoped caching that is safe for never-restarting applications and no measurable performance regression.

**Architecture:** Three tiers share one new internal `EntityMemberResolver` that walks a member chain against EF metadata, one hop at a time, returning a tagged resolution (scalar column on the same table, JSON scalar with container + path, reference navigation with FK join columns, or throw cases). `SetExpressionTranslator` and `LinqPredicateTranslator` both delegate member resolution to it; the SET-target binder resolves through it too. Tier 1 emits a new `SqlNavigationNode` rendered as an ANSI correlated scalar subquery; Tier 2 renders as an ordinary column (no generator change); Tier 3 reads emit a new `SqlJsonValueNode` via per-provider JSON functions and writes extend `BoundAssignment` with a `JsonPatchPath` merged into one nested patch chain per container column at emission. **All caches whose keys or values reference EF model metadata are model-scoped** — stored as runtime annotations on the metadata object (dying with the model) or a `ConditionalWeakTable` fallback — replacing the static metadata-keyed dictionaries that exist on `main` today.

**Tech Stack:** .NET 10/11, EF Core relational metadata (`IEntityType`, `IComplexProperty`, `INavigation`, `IForeignKey`, runtime annotations, JSON mapping), System.Text.Json (whole-document serialization), xUnit, BenchmarkDotNet + repo's `benchmarks.yml` same-runner A/B workflow.

**Spec:** `docs/superpowers/specs/2026-12-06-nested-computed-set-design.md` (approved — read it first; the "Caching & lifetime" section is binding).
**Issue:** niravinfo/notes#32 (report back when done).
**Branch:** `feat/computed-set-navigations` (exists, from `main`).

## Global Constraints

- Zero new public API; nested shapes flow through existing `Set`/`SetProperty`/`Update`/`Where` overloads.
- Tier scope: FK **reference** navigations (single + multi-hop) in SET RHS; **flattened** owned-entity and complex-type members as SET targets, SET RHS, and `Where` reads; **JSON** path reads in SET RHS and `Where`; JSON writes as whole-document replace **and** per-path patch. `Set` target through an FK navigation throws (root-table-only). Collection navigations throw (`NotSupportedException`, message contains "collection navigation"). Navigations in `Where` throw (existing message kept).
- Null semantics per design doc: unmatched optional nav → SQL `NULL`; JSON path miss → provider function semantics; no client-side fallbacks.
- **Byte-identical goldens** whenever no nested member is used — existing fast paths stay first in every switch.
- **Caching & lifetime (binding — from the design doc):** static dictionaries keyed by EF model objects (`IEntityType`, `IProperty`, ...) are **forbidden**, including retrofit of the four that exist in `ModelBinder` today. Model-metadata-keyed caches live as **runtime annotations on the metadata object** (EF pattern, dotnet/efcore#22031) so cache lifetime == model lifetime; use `ConditionalWeakTable` keyed by the metadata object only if annotation accessors aren't usable on the referenced EF version. Caches keyed purely by CLR metadata (`MemberInfo`, `Type`, expression shapes — e.g. `ExpressionEvaluatorCache`) are allowed and untouched. Cached values are pure immutable data; no `DbContext`/service/per-operation capture.
- **Performance:** all nested resolution happens at translate time, once per operation (never per row); annotation lookups are O(1). Acceptance gate in Task 9: same-runner A/B vs `main` on the parameterized `Short` benchmark job — existing-category `Mean` within ~5 % and Allocated within noise. A GC-longevity test (Task 2) makes "no model retention" a CI-verified property.
- Subquery alias scheme: `n{k}` quoted per provider; `k` from an emitter counter reset per `BeginOperation`, incremented per subquery (deterministic goldens).
- All columns inside subqueries/JSON functions are alias- or column-qualified; never bare inner names.
- Parameter counting recurses through `SqlNavigationNode.Inner` and counts `SqlJsonValueNode` as 0 params; JSON patch writes cost 1 param per path value.
- Provider details that depend on the referenced EF version (JSON metadata accessors, exact cast store types) are **verified by spike** (Task 5 Step 1) and recorded in `docs/DESIGN.md`; behavior is pinned by goldens, not by guessed accessor names.

## Review Focus

1. **Collection navigation** → throws naming "collection navigation". Task 4.
2. **Unmatched optional navigation** → NULL subquery; coalesce golden (Task 4) + NOT NULL violation execution test (Task 10).
3. **FK on the principal side** (`Item.ExplicitOrder`, FK on Order) → join flips. Task 4.
4. **Composite FK** (`Item.CustomerPair`) → AND-join of all pairs. Task 4.
5. **Two path-sets on the same JSON document in one operation** → merged into ONE nested patch, not two assignments of the same column; whole-doc Set + path Set of the same container in one op throws. Task 6.
6. **JSON path read typed as non-string** (e.g. `x.Contact.ZipCode` int) → provider read cast to store type, matching EF. Task 5.
7. **`Where` on flattened/JSON members** works while `Where` through FK navs still throws — both pinned. Tasks 3 and 5.
8. **Transient models** — N short-lived models warm every cache, are dropped, forced GC runs, and all `WeakReference` probes report dead: no retention, no unbounded growth. Task 2 (GC test), Task 9 (benchmark A/B proves no cost was added in exchange).

---

### Task 1: Extend the shared test model with all three nested shapes

**Files:**
- Modify: `tests/NSLabs.EFCore.Extensions.Tests.Common/TestModel.cs`

**Interfaces:**
- Produces (consumed by Tasks 3–11): `Item.OrderNo`/`Item.Order` (FK on Item; many-to-one), `Item.ExplicitOrder` (one-to-one, FK on Order), `Item.CustomerPair` (composite shadow FK on CustomerComp), `Order.Customers` (collection nav, throw tests only), `Item.Details` (complex type, flattened columns), `Customer.Profile` (owned entity, table-split flattened columns), `Customer.Contact` (owned, `ToJson()`).

- [ ] **Step 1: Add CLR types and properties**

```csharp
public class ItemDetails            // complex type, flattened
{
    public string Street { get; set; } = "";
    public string? City { get; set; }
    public int Zone { get; set; }
}

public class CustomerProfile         // owned entity, table-split flattened
{
    public string DisplayName { get; set; } = "";
    public DateTime VerifiedAt { get; set; }
}

public class ContactInfo             // JSON document
{
    public string Email { get; set; } = "";
    public string? City { get; set; }
    public int ZipCode { get; set; }
}

public class CustomerComp { public string Code1 {get;set;}=""; public string Code2 {get;set;}=""; public string Tier {get;set;}=""; }

// Item additions:
public string? OrderNo { get; set; }
public Order? Order { get; set; }
public Order? ExplicitOrder { get; set; }
public ItemDetails Details { get; set; } = new();

// Customer additions:
public CustomerProfile Profile { get; set; } = new();
public ContactInfo? Contact { get; set; }

// Order additions:
public int? ExplicitOrderItemId { get; set; }
public List<Customer> Customers { get; set; } = new();
```

- [ ] **Step 2: Configure in `TestDbContext.OnModelCreating`**

```csharp
// Item
entity.HasOne(x => x.Order).WithMany().HasForeignKey(x => x.OrderNo);
entity.ComplexProperty(x => x.Details);
entity.HasAlternateKey(x => new { x.Key1, x.Key2 });
// Customer
modelBuilder.Entity<Customer>(entity =>
{
    entity.OwnsOne(x => x.Profile);
    entity.OwnsOne(x => x.Contact, b => b.ToJson());
});
// Order
entity.HasOne(x => x.ExplicitOrderedItem).WithOne(x => x.ExplicitOrder)
      .HasForeignKey<Order>(x => x.ExplicitOrderItemId);
// Composite one-to-one
modelBuilder.Entity<CustomerComp>(e =>
{
    e.ToTable("CustomerComps");
    e.HasKey(x => new { x.Code1, x.Code2 });
});
modelBuilder.Entity<Item>()
    .HasOne(x => x.CustomerPair)
    .WithOne()
    .HasForeignKey<CustomerComp>("ItemKey1", "ItemKey2");
```

Wire `Order.Customers` as a collection nav via config. Skip the EF 10 `ComplexProperty(...).ToJson()` shape if it forces TFM conditionals — the owned-ToJson path exercises the same machinery.

- [ ] **Step 3: Regression run — all four unit projects** (`dotnet test tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer` etc.). Expected: PASS (new columns unused by goldens). Extend hand-written SQLite/integration fixture schemas with the new columns/tables where fixtures declare them.

- [ ] **Step 4: Commit** — `git commit -m "test: add nested model shapes (navs, flattened, JSON) to the shared test model"`.

### Task 2: Model-scoped cache infrastructure + retrofit of existing caches

**Files:**
- Create: `src/NSLabs.EFCore.Extensions/Internal/ModelScopedCache.cs`
- Modify: `src/NSLabs.EFCore.Extensions/Internal/ModelBinder.cs` (move `_getterCache`, `_converterCache`, `_tableNameCache`, `_columnNameCache` to model-scoped storage)
- Test: `tests/NSLabs.EFCore.Extensions.Tests.Unit/` (the provider-neutral unit project — verify which folder hosts translator-agnostic tests and follow its pattern) — new `ModelScopedCacheLifetimeTests.cs`

**Interfaces (produced; consumed by Tasks 3–6):**

```csharp
// Internal/ModelScopedCache.cs
internal static class ModelScopedCache
{
    // Returns the entity-type-scoped store, creating it at most once per (model, key).
    // Implementation: entityType.GetOrAddRuntimeAnnotationValue(key, state, factory)
    // — cache lives on the metadata object and dies with the IModel.
    public static TStore GetOrAdd<TArg, TStore>(IEntityType entityType, string key, TArg arg, Func<TArg, TStore> factory);

    // Same for IComplexType and, if needed, IProperty:
    public static TStore GetOrAdd<TArg, TStore>(IComplexType complexType, string key, TArg arg, Func<TArg, TStore> factory);
    public static TStore GetOrAdd<TArg, TStore>(IProperty property, string key, TArg arg, Func<TArg, TStore> factory);
}
```

Annotation key strings are namespaced constants (`"NSLabs.EFCore.Extensions:NestedMemberStore:"` etc.). **Spike first:** confirm `GetOrAddRuntimeAnnotationValue` is callable on the `IEntityType`/`IProperty`/`IComplexType` interfaces of the referenced EF version; if any is not, implement that overload with `ConditionalWeakTable<TKey, TStore>` (same lifetime semantics) and record the decision in `docs/DESIGN.md`.

- [ ] **Step 1: Write the failing GC-longevity test.** Build N (e.g. 15) throwaway models — one per iteration, each with a distinct `DbContextOptions` (distinct connection-string suffix and a model annotation unique to the iteration, so EF's internal service-provider cache cannot collapse them into one model). For each: run a bulk update that touches `GetTableName`/`GetColumnName`/`ConvertToProvider`/`ReadMemberValue` (warming all four retrofit caches). Keep `WeakReference`s to each `IModel` and each `IEntityType`. Drop every context/options reference. `GC.Collect()` × 3 with `GC.WaitForPendingFinalizers()` between rounds. Assert **all probes are dead**. Expected initially: FAIL — current static dictionaries keep them alive (this is the proof that the pre-existing leak is real).
- [ ] **Step 2: Implement `ModelScopedCache`** per Interfaces; per-entity-type stores are small `ConcurrentDictionary` instances created once per model, holding immutable values only.
- [ ] **Step 3: Retrofit `ModelBinder`'s four caches**: `_tableNameCache` → per-entity-type store; `_columnNameCache` → per-entity-type store keyed by `IProperty`; `_getterCache` and `_converterCache` → per-property stores (property-scoped annotation). Keep the public method signatures unchanged; only the lookup discipline changes. Do **not** touch `ExpressionEvaluatorCache` (CLR-metadata keys, assembly-bounded — safe by design; note this rationale in its header comment).
- [ ] **Step 4: Run**: the GC test now PASSes; **all** unit projects PASS with byte-identical goldens (the retrofit must be invisible in SQL output).
- [ ] **Step 5: Perf A/B checkpoint**: run the repo's benchmark Short job candidate-vs-`main` (workflow defaults, `framework=net11.0`) or a local `--job Short` run if the runner is unavailable; existing benchmarks within ~5 % mean, allocations within noise. Record numbers in the PR description.
- [ ] **Step 6: Commit** — `git commit -m "perf/fix: model-scoped caches — annotations replace static metadata-keyed dictionaries"`.

### Task 3: Shared member resolver + flattened tier everywhere

**Files:**
- Create: `src/NSLabs.EFCore.Extensions/Internal/EntityMemberResolver.cs`
- Modify: `src/NSLabs.EFCore.Extensions/Internal/SetExpressionTranslator.cs`
- Modify: `src/NSLabs.EFCore.Extensions/Internal/LinqPredicateTranslator.cs`
- Modify: `src/NSLabs.EFCore.Extensions/Internal/ModelBinder.cs` (SET-target property binding)
- Test: `tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/FlattenedNestedGoldenSqlTests.cs` (new)

**Interfaces (produced; consumed by Tasks 4–6):**

```csharp
internal enum MemberResolutionKind { ScalarColumn, JsonScalar, ReferenceNavigation, CollectionNavigation, ComplexMember }

internal sealed record MemberResolution(
    MemberResolutionKind Kind,
    IProperty? ScalarProperty = null,     // ScalarColumn terminal; terminal logical scalar for JsonScalar
    IProperty? ContainerProperty = null, // JsonScalar container
    string? JsonPath = null,             // e.g. "$.Contact.City", precomputed
    INavigation? Navigation = null,
    ITypeBase? NextType = null);          // ComplexMember: continue the walk here

internal static class EntityMemberResolver
{
    // ONE hop, cached per metadata object via ModelScopedCache (Task 2):
    // ConcurrentDictionary<MemberInfo, MemberResolution> stored on the ITypeBase.
    public static MemberResolution Resolve(IEntityType entityType, MemberInfo member);
    public static MemberResolution Resolve(IComplexType complexType, MemberInfo member);
}
```

Hop algorithm (both overloads, identical): cache lookup → `FindProperty(member)` → `ScalarColumn`; else complex/owned member mapped **flattened** → `ComplexMember` with `NextType`; else complex/owned member mapped **to JSON** → accumulate path from here down to the terminal scalar → `JsonScalar` (container property + full precomputed path string, built once and cached); else `FindNavigation(member)`: `IsCollection` → `CollectionNavigation`, else `ReferenceNavigation`; else unsupported. JsonScalar precomputation lives in the resolver so translators never build path strings per operation.

SET-target binding: walks the same record; terminal `ScalarColumn` → identical `BoundAssignment` as a root property. Terminal navigation as SET target → `NotSupportedException` naming "SET target". Whole flattened-container target (`Set(x => x.Profile, obj)`) → throw (v1 restriction); whole targets are only legal for JSON containers (Task 6).

- [ ] **Step 1: Failing goldens (SQL Server)**:
  1. `Flattened_complex_column_in_SET`: `Set(x => x.Key2, x => x.Details.Zone + 1)` → `SET [Key2] = ([Details_Zone] + @p0)` (column names = EF's convention mapping; check the model and pin exactly).
  2. `Flattened_owned_column_in_SET`: `Set(x => x.Name, x => x.Profile.DisplayName + "!")` → `([Profile_DisplayName] + @p0)`.
  3. `Flattened_column_in_Where`: `Where(x => x.Details.City == "Portland")` → `WHERE [Details_City] = @p0`.
  4. `SET_target_through_flattened_member_binds_real_column`: `Set(x => x.Details.Street, "Main")` → `SET [Details_Street] = @p0`.
  5. `SET_target_through_FK_navigation_throws` → message contains "SET target".
  6. `Whole_flattened_container_as_SET_target_throws`.
- [ ] **Step 2: Verify failure** (`--filter FlattenedNested`) on the existing `Member access ... not supported` / `not part of the EF model` throws.
- [ ] **Step 3: Implement resolver + rewire the three call sites**; keep root-member fast path first so flat models resolve exactly as before (one annotation/dictionary lookup, then FindProperty). Where-site throws for `ReferenceNavigation`/`CollectionNavigation` keep existing messages.
- [ ] **Step 4: Full run**: SQL Server unit suite PASS (new + old goldens byte-identical); Sqlite + Npgsql unit suites PASS (no generator change — flat columns are plain `SqlColumnNode`s).
- [ ] **Step 5: Commit** — `git commit -m "feat: shared member resolver; flattened nested members in SET and Where"`.

### Task 4: FK reference navigation tier (SQL Server generator first)

**Files:**
- Modify: `src/NSLabs.EFCore.Extensions/Internal/SqlNodes.cs` (`SqlNavigationNode`)
- Modify: `src/NSLabs.EFCore.Extensions/Internal/SetExpressionTranslator.cs`
- Modify: `src/NSLabs.EFCore.Extensions.SqlServer/Internal/SqlServerSqlGenerator.cs`
- Test: `tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/ComputedSetNavigationGoldenSqlTests.cs` (new)

**Interfaces:**

```csharp
internal sealed class SqlNavigationNode(
    INavigation navigation,
    bool foreignKeyOnOuter,
    SqlNode inner) : SqlNode   // inner: scalar SqlColumnNode on the related entity, or another SqlNavigationNode (multi-hop)
{
    public INavigation Navigation { get; }
    public bool ForeignKeyOnOuter { get; }
    public SqlNode Inner { get; }
    public IEntityType RelatedEntityType => Navigation.TargetEntityType;
}
```

Join pairs per hop with `fk = Navigation.ForeignKey`: inner cols = `ForeignKeyOnOuter ? fk.PrincipalKey.Properties : fk.Properties`; outer cols = complement; `ForeignKeyOnOuter = fk.DeclaringEntityType.IsAssignableFrom(departure type)`.

- [ ] **Step 1: Failing golden tests** — ten cases: single hop (`(SELECT [n0].[Amount] FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [Items].[OrderNo])`, zero params); param-counter sharing with a constant Set; FK-on-related-side flip (`[n0].[ExplicitOrderItemId] = [Items].[Id]`); upsert alias (only the subquery's outer refs use `[t]`); coalesce-over-nav (`COALESCE((SELECT ...), @p0)`); composite FK (`[CustomerComps]`, both `ItemKey1`/`ItemKey2` terms AND-joined); multi-hop nesting (via `Order.ExplicitOrderedItem` reads; golden of nested subqueries if a reachable second hop exists, otherwise single-hop + documented limitation of the doc chain); collection nav throws (`Order.Customers` read; message contains "collection navigation"); chunk budget (nav SET = 0 params, split assertion); method-wrapping (`x.CustomerPair.Tier.Trim()` → `LTRIM(RTRIM((SELECT ...)))`).
- [ ] **Step 2: Verify failure** on the translator throw.
- [ ] **Step 3–5: Add node; translator folds `ReferenceNavigation` hops (inner may be any `SqlNode`, so nav + JSON reads compose for free); SQL Server generator** — `CountDecidedNode` case (`nav => CountDecidedNode(nav.Inner, …)`); `_navCounter` reset in `BeginOperation`; `case SqlNavigationNode` → `EmitNavigation`; `_outerTable` field set by `EmitStatement` (quoted target table) and `EmitMerge` (`t`), read **only** by `EmitNavigation`; exact emission text `(SELECT [n{k}].{inner col} FROM {Quote(related table)} AS [n{k}] WHERE [n{k}].{innerCol} = {outerQual}.{outerCol})`, `AND`-joined multi-pair joins; ambient alias (`[t]`) beats `_outerTable`.**
- [ ] **Step 6: Full SQL Server unit suite** PASS, goldens byte-identical.
- [ ] **Step 7: Commit** — `git commit -m "feat: computed SET through reference navigations (SQL Server)"`.

### Task 5: JSON column reads (SQL Server) + metadata spike

**Files:**
- Modify: `src/NSLabs.EFCore.Extensions/Internal/SqlNodes.cs` (`SqlJsonValueNode`)
- Modify: `src/NSLabs.EFCore.Extensions/Internal/SetExpressionTranslator.cs`, `LinqPredicateTranslator.cs` (emit via resolver's `JsonScalar`)
- Modify: `src/NSLabs.EFCore.Extensions.SqlServer/Internal/SqlServerSqlGenerator.cs`
- Test: `tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/JsonColumnGoldenSqlTests.cs` (new)

**Interfaces:**

```csharp
internal sealed class SqlJsonValueNode(IProperty containerProperty, string jsonPath, IProperty scalarProperty) : SqlNode { /* container column, '$.City', terminal scalar for typing */ }
```

- [ ] **Step 1: Metadata spike (verify EF version's JSON accessors)** — against the referenced EF version, find the public call chain for: JSON-mapped navigation/complex target, container column name, per-property JSON name, `IsJsonColumn()` (or equivalent) on the container property; and the exact store-type naming EF uses for JSON column typing (e.g. `nvarchar(max)`). Record in `docs/DESIGN.md` (appendix) and add them to the resolver's `JsonScalar` derivation from Task 3.
- [ ] **Step 2: Failing goldens**:
  1. `Json_string_read_in_SET`: `Set(x => x.Name, x => x.Contact.City)` → `SET [Name] = JSON_VALUE([Contact], '$.City')`.
  2. `Json_nonstring_read_is_cast`: `Set(x => x.Key2, x => x.Contact.ZipCode)` → `CAST(JSON_VALUE([Contact], '$.ZipCode') AS int)` — cast target = the store type EF maps for the CLR type (pin from the spike; record in the golden).
  3. `Json_read_in_Where`: `Where(x => x.Contact.City == "Portland")` → `WHERE JSON_VALUE([Contact], '$.City') = @p0`.
  4. `Json_methods_compose`: `Set(x => x.Name, x => x.Contact.Email.ToUpper())` → `UPPER(JSON_VALUE([Contact], '$.Email'))`.
  5. `Null_container_is_untouched`: JSON_VALUE over a NULL container emits identically with no injected COALESCE.
- [ ] **Step 3: Verify failure → implement** (node; 0-param `CountDecidedNode` case; `Emit` case `JSON_VALUE({container col}, '{path}')` with cast only when the scalar's store type isn't string-compatible).
- [ ] **Step 4: Full SQL Server unit suite** PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat: JSON column path reads in SET and Where (SQL Server)"`.

### Task 6: JSON column writes (SQL Server)

**Files:**
- Modify: `src/NSLabs.EFCore.Extensions/Internal/BoundOperation.cs` (`BoundAssignment.JsonPatchPath`)
- Modify: `src/NSLabs.EFCore.Extensions/Internal/ModelBinder.cs` (target path binding, whole-doc serialization, duplicate-set rule change)
- Modify: `src/NSLabs.EFCore.Extensions/BulkOperationBuilders.cs` (assignment merge)
- Modify: `src/NSLabs.EFCore.Extensions.SqlServer/Internal/SqlServerSqlGenerator.cs`
- Test: `tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/JsonColumnWriteGoldenSqlTests.cs` (new)

**Interfaces:**

```csharp
// BoundAssignment additions:
public string? JsonPatchPath { get; init; }  // non-null when this Set targets a path inside a JSON container
// Whole-doc writes: Value = serialized JSON string (System.Text.Json, static JsonSerializerOptions),
// JsonPatchPath = null, Property = container property.  Serializer options documented in README.
```

Binding rules (pinned): whole-container Set binds container property, serializes at bind time; path-Set walks via resolver to `JsonScalar` as a **target** and binds container + path; duplicate-guard still rejects the same scalar column twice, rejects the same path twice, rejects whole+path on one container in one op, accepts distinct paths on one container; path-Sets merge into ONE assignment at emission in user call order; patched scalar/`null` values serialize per EF parity (pin what EF emits for a null patch — removes vs nulls the member — in the spike/golden and record in DESIGN.md).

- [ ] **Step 1: Failing goldens** (9): whole-doc → `SET [Contact] = @p0` + parameter-string assertion; single path → `SET [Contact] = JSON_MODIFY([Contact], '$.City', @p0)`; two paths merge → `SET [Contact] = JSON_MODIFY(JSON_MODIFY([Contact], '$.City', @p0), '$.ZipCode', @p1)` (inner = first set); null path value (EF-parity pinned); param-counter sharing with a plain column in one statement; `Whole_and_path_same_container_throws`; `Same_path_twice_throws`; upsert matched update patches with `[t].[Contact]`; chunk split counting 1 param per path value.
- [ ] **Step 2: Verify failure → implement** (binder exactly as pinned; generator folds path-assignments per container, emits at the first path-Set's position).
- [ ] **Step 3: Full SQL Server unit suite** PASS.
- [ ] **Step 4: Commit** — `git commit -m "feat: JSON column writes — whole-doc and per-path JSON_MODIFY patches (SQL Server)"`.

### Task 7: Mirror generator support — SQLite

**Files:**
- Modify: `src/NSLabs.EFCore.Extensions.Sqlite/Internal/SqliteSqlGenerator.cs`
- Test: `tests/NSLabs.EFCore.Extensions.Tests.Unit.Sqlite/` — new `ComputedSetNavigationGoldenSqlTests.cs`, `JsonColumnGoldenSqlTests.cs`, `JsonColumnWriteGoldenSqlTests.cs` + flattened mirrors

- [ ] **Step 1: Failing goldens** — mirror Tasks 3–6 cases in SQLite quoting. Expected shapes (pin exactly against the project's `Quote`): `(SELECT "n0"."Amount" FROM "Orders" AS "n0" WHERE "n0"."OrderNo" = "Items"."OrderNo")`; reads `json_extract("Contact", '$.City')` (cast only if EF's SQLite provider does; pin); writes `json_set("Contact", '$.City', @p0)`, nested for multi-path; upsert target qualifier per its existing matched-update emission.
- [ ] **Step 2–3: Verify failure → mirror the same three generator touch points (`CountDecidedNode`, emitter switch + `_navCounter`/`_outerTable`, JSON write grouping) → full Sqlite unit suite PASS.**
- [ ] **Step 4: Commit** — `git commit -m "feat: nested computed SET mirrors for SQLite (navs, JSON reads/writes)"`.

### Task 8: Mirror generator support — Npgsql

**Files:**
- Modify: `src/NSLabs.EFCore.Extensions.Npgsql/Internal/NpgsqlSqlGenerator.cs`
- Test: `tests/NSLabs.EFCore.Extensions.Tests.Unit.Npgsql/` — same three mirrored test files

- [ ] **Step 1: Failing goldens** — PG forms: nav subquery with aliasing consistent with the file's conventions; JSON reads on `jsonb`: `"Contact"->>'City'` (typed reads cast `::int` if the provider requires — pin); writes `jsonb_set("Contact", '{City}', @p0::jsonb)` chained right-to-left for multi-path matching EF's pattern; upsert target qualifier per the file's own DO UPDATE SET comment.
- [ ] **Step 2–3: Verify failure → implement → full Npgsql unit suite PASS.**
- [ ] **Step 4: Commit** — `git commit -m "feat: nested computed SET mirrors for Npgsql (navs, JSON reads/writes)"`.

### Task 9: Performance gate

**Files:**
- Modify: `benchmarks/NSLabs.EFCore.Extensions.Benchmarks/SetExpressionBenchmarks.cs` (+ `BenchmarkModel.cs` if it needs the nested shapes)

**Interfaces:** verifies the Global Constraints performance + caching lines; no product code.

- [ ] **Step 1: Add benchmark cases** to `SetExpressionBenchmarks`: flat computed Set (sentinel), flattened complex-member Set, nav-subquery Set, JSON read Set — following the file's existing measurement style.
- [ ] **Step 2: Local smoke** — `--filter *SetExpression* --job Dry`; verify no exceptions and sane magnitudes.
- [ ] **Step 3: Same-runner A/B** — dispatch `.github/workflows/benchmarks.yml`: `baseline_ref=main`, default framework, `job=Short`. Acceptance: **all existing-category benchmarks Mean within ~5%, Allocated within noise** — this validates both the resolver and the Task 2 cache retrofit together. New-category numbers recorded in the PR description. Regression >5% on translate-time benchmarks → profile before merging (likely culprits: resolver cache misses, per-op path-string concatenation, annotation lookup contention) and re-run.
- [ ] **Step 4: Record results in the PR description; commit** — `git commit -m "bench: nested-computed-SET cases + cache-retrofit A/B"`.

### Task 10: Integration execution tests (SQL Server + SQLite)

**Files:**
- Test: `tests/NSLabs.EFCore.Extensions.Tests.Integration.SqlServer/NestedComputedSetExecutionTests.cs` (new; follow `ComputedSetV2ExecutionTests.cs`)
- Test: `tests/NSLabs.EFCore.Extensions.Tests.Integration.Sqlite/NestedComputedSetExecutionTests.cs` (new)

- [ ] **Step 1: SQL Server scenarios** (7): nav copy (42.5 → 42); unmatched optional nav NULL (assert the NOT NULL violation surfaces as the project's expected exception — pins NULL semantics); upsert with nav read; flattened complex + owned roundtrip (same row/table); JSON path write + `Where` read + reload assertion; whole-doc Set replaces document; two path-sets patch one document (both visible on reload).
- [ ] **Step 2: Run the SQL Server integration suite** per repo docs/Testcontainers. PASS.
- [ ] **Step 3: Mirror in SQLite** (SQLite enforces NOT NULL on UPDATE — keep the same expectations).
- [ ] **Step 4: Run the SQLite integration suite.** PASS.
- [ ] **Step 5: Commit** — `git commit -m "test: integration coverage for nested computed SET (SqlServer, Sqlite)"`. (Npgsql integration optional this pass; note in docs.)

### Task 11: Documentation + issue report-back

**Files:**
- Modify: `README.md` (three tiers with examples, null semantics, JSON serializer defaults, non-goals)
- Modify: `docs/DESIGN.md` (appendix: verified EF JSON metadata accessors, JSON patch merge shape per provider, cache-lifetime policy with the annotation/CWT decision, note that Strategy B is superseded for this feature)
- Draft comment for niravinfo/notes#32 — **present to the human for approval; do not post**

- [ ] **Step 1: Update docs** per the design doc's behavior section; include the benchmark table from Task 9 and the cache-lifetime policy.
- [ ] **Step 2: Full sweep** — all four unit projects + integration per Task 10. PASS.
- [ ] **Step 3: Commit** — `git commit -m "docs: nested computed SET support (navigations, flattened, JSON)"`; hand the issue-comment draft to the human.

---

## Self-Review (done)

- **Spec coverage:** design doc tiers → Tasks 3–6 (+ 7–8 mirrors); the binding "Caching & lifetime" section → Task 2 (infrastructure + retrofit + GC test) and Task 9 (A/B proof); EF-parity JSON writes → Task 6 rules from research (`JSON_MODIFY`/`jsonb_set`/`json_set`); JSON metadata accessors as verified spikes (Task 5 Step 1), not guesses; issue report-back → Task 11.
- **Step scan:** EF-version-dependent details are pinned as verification steps (Task 2 annotation spike, Task 5 metadata + cast-store-type spike, Task 6 null-patch parity) with goldens holding behavior; everything else determined.
- **Type consistency:** `MemberResolution`, `ModelScopedCache`, `SqlNavigationNode`, `SqlJsonValueNode`, `BoundAssignment.JsonPatchPath` — identical names in every consuming task.
- **Review Focus:** eight lines, each mapped to a named test (Tasks 2, 3–6, 10).
- **Proportion:** eleven tasks; the two riskiest unknowns (EF API availability, cache perf) front-loaded as spikes and gates rather than spread through the tasks.