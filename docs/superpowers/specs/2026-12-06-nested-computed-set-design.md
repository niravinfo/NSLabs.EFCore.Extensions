# Nested Data in Bulk Computed SET — Design

**Date:** 2026-12-06 · **Repo:** NSLabs.EFCore.Extensions · **Branch:** `feat/computed-set-navigations` · **Issue:** niravinfo/notes#32 (expanded scope)

## Intent and why

Bulk `Update`/`Upsert` operations support server-side computed `Set(...)` expressions, but the translator only understands direct scalar members (`x.Prop`, `x.Prop.Length`) and captured variables. Real EF Core models are nested in three distinct ways, and bulk operations should honor all of them the way EF Core queries do:

1. **FK reference navigations** — `x.Order.Amount`: nested in the CLR shape, lives in *another table* (a join is needed at execution).
2. **Flattened nested objects** — owned entities (table splitting) and complex types (`ComplexProperty`, EF 8+): nested in the CLR shape (`x.Details.Street`), stored as *columns of the same row* (`Details_Street`).
3. **JSON-backed nested objects** — owned/complex types mapped with `ToJson()`: nested in the CLR shape, stored as a *single JSON document column*; reads go through JSON path functions and writes patch the document.

Success = a user with a naturally nested model can write `Set(x => x.Details.Street, ...)`, `Set(x => x.Order.Amount * 2, ...)` style computed/constant bulk updates on all three providers.

## Goals

- Reference navigation reads in computed SET RHS (Update + upsert matched-update).
- Flattened nested member reads as SET targets and SET RHS values.
- JSON path reads as SET RHS values.
- JSON writes both ways, mirroring EF Core: whole-document replacement (`Set(x => x.Details, doc)`) and per-path patch (`Set(x => x.Details.Street, ...)`).
- All three providers: SQL Server, SQLite, Npgsql. Byte-stable existing goldens.
- Golden-SQL unit tests per provider + integration execution tests (SQL Server, SQLite).

## Non-goals (v1)

- Collection navigations (throw `NotSupportedException`, message names "collection navigation").
- Navigations in `Where(...)` predicates (follow-up; note: flattened/JSON *column reads* in Where are in scope, see below, because they need no join).
- JSON *document-level* LINQ translation (indexing, `Any` over JSON collections).
- Complex-type *collections* mapped to columns (rare; complex collections mapped ToJson are covered as ordinary JSON cases).
- The `modify()` method of SQL Server 2025 (EF itself still uses `JSON_MODIFY`; backlog dotnet/efcore#36434).

## Anti-goals

- Client-side evaluation fallbacks that silently change semantics. Unmatched optional navigation → SQL `NULL`; the DB surfaces constraint errors.
- A staging-table `UPDATE ... JOIN` pipeline ("Strategy B" in docs/DESIGN.md) — superseded here for this feature by correlated scalar subqueries.

## Constraints

- EF Core parity is the spec: reads mirror EF's JSON read translation, writes mirror EF's patch behavior (`JSON_MODIFY` / `jsonb_set` / `json_set`), as verified from EF 7–10 documentation and observed SQL (Jaliya's EF 10 ExecuteUpdate writeup; Chris Woodruff's nesting observation; dotnet/efcore#36434).
- No new public API: everything flows through existing `Set`/`SetProperty`/`Update`/`Where` expression overloads.
- Ships on the repo's current EF Core targets (net10/net11 TFM lines), so owned-`ToJson()` (EF 7+), complex types (EF 8+), and `ComplexProperty().ToJson()` (EF 10) are all available.
- Existing goldens remain byte-identical when no nested members are used.

## Caching & lifetime (added after performance review)

The library must behave correctly in applications that never restart: transient EF models (multi-tenant per-model isolation, design-time tools, dynamically assembled models) must never be retained by this library, and caches must never grow globally without bound.

Pinned policy, mirroring EF Core:

- Caches keyed by **CLR metadata only** (`MemberInfo`, `Type`, expression shapes) are permitted static dictionaries — their keys live for the loaded-assembly lifetime and do not entrap EF objects. This is why `ExpressionEvaluatorCache` is safe as-is.
- Caches that are keyed by, or hold values referencing, **EF model metadata** (`IEntityType`, `IProperty`, `IComplexType`, `INavigation`, ...) must be **model-scoped**: stored as runtime annotations on the metadata objects (EF Core `GetOrAddRuntimeAnnotationValue`, public since EF 6 / dotnet/efcore#22031) so the cache dies with the model, or — if those accessors are not usable off the referenced interfaces — a `ConditionalWeakTable` keyed by the model object (equivalent lifetime). No static `ConcurrentDictionary` may hold a strong reference to any EF model object.
- Cached values are pure, immutable data; no cache entry may capture a `DbContext`, service, or per-operation state.
- Every cache is bounded per model (a function of model size), never globally — adopting the principle behind EF Core's size-limited internal `IMemoryCache` (limit 10240) for its compilation caches.
- Non-functional property, CI-verified: a GC-longevity test builds throwaway models, warms every cache, drops all references, forces GC, and asserts `WeakReference` probes to each model are dead.

## Approaches considered

**A. Correlated scalar subquery for FK navs (chosen).** `SET [Key3] = (SELECT [n0].[Amount] FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [Items].[OrderNo])`. ANSI, fits existing UPDATE/MERGE emission unchanged, zero params of its own, deterministic goldens. Traded away: staging-table join strategy (bigger build, provider-specific), and windowing/aggregation over navs (not needed — null-referenced scalars only in v1).

**B. Model-wide "member resolver" refactor (chosen).** Today `SetExpressionTranslator`, `LinqPredicateTranslator`, and the SET-target binder each resolve members independently against the root `IEntityType`. Nested support requires the same walk everywhere (root → complex/owned/JSON/root-scalar), so we factor one internal resolver all three call. Traded away: patching each call site separately (three copies of subtle metadata logic).

**C. JSON writes via emit-time path merging (chosen).** Multiple `Set` calls targeting paths in the same JSON document merge into one nested patch chain against the container column, e.g. SQL Server `SET [Details] = JSON_MODIFY(JSON_MODIFY([Details], '$.Street', @p0), '$.Zip', @p1)` — diverging from EF's *literal* nested shape only where our duplicate-assignment guard must permit N path-sets per container column. Traded away: one `JSON_MODIFY` per path (invalid SQL: multiple assignments of the same column).

## The behavior (pinned examples)

Reads, one shape per tier (SET RHS and — without joins — Where):

- FK nav: `Set(x => x.Key3, x => (int)x.Order.Amount)` → `(SELECT [n0].[Amount] FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [Items].[OrderNo])`; upserts qualify the outer ref with `[t]`.
- Flattened: `Set(x => x.Key1, x => x.Details.Street)` → plain `[Details_Street]` column ref; `Where(x => x.Details.City == "Portland")` also works.
- JSON read: `Set(x => x.Key1, x => x.Address.City)` where `Address` is ToJson'd → SQL Server `JSON_VALUE([Address], '$.City')`, SQLite `json_extract("Address", '$.City')`, PG `"Address"->>'City'`.

Writes:

- Whole document: `Set(x => x.Address, capturedAddressObject)` → serialize to JSON string parameter, assign container column. (Serializer: System.Text.Json with the provider's default options, documented.)
- Path patch: `Set(x => x.Address.City, "Portland")` → `SET [Address] = JSON_MODIFY([Address], '$.City', @p0)`; two paths on one document nest.
- Whole-doc Set and path Sets of the same document in one operation throw (ambiguous).
- Flattened SET targets work like ordinary columns (`Set(x => x.Details.Street, "x")` → `SET [Details_Street] = @p0`).
- SET target through an FK navigation (`Set(x => x.Order.Amount, ...)`) is a non-goal: the target row of a bulk update is the root table only; this throws with a clear message.

Null semantics: FK nav unmatched → NULL subquery result; JSON path over missing key → provider function semantics (`JSON_VALUE` NULL); all documented in README.

## What's left to the plan/executor

- Exact EF metadata accessors for JSON mapping (container column, path segments) in the referenced EF version — public relational APIs where available, verified during Task implementation.
- Golden SQL strings per provider (quote styles pinned per project conventions).
- Serialization details for whole-document writes (naming policy, nulls) documented in the README at implementation time.