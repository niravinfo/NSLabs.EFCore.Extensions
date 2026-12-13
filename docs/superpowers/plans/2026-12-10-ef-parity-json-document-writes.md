# EF-parity JSON Document Writes Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make whole-document `ToJson` container writes in `Set(x => x.Container, poco)` produce the same JSON document EF Core itself writes, by using EF's own per-property `JsonValueReaderWriter` and metadata instead of plain System.Text.Json.

**Architecture:** Thread the container `ITypeBase` from the existing `MemberResolution` into `SetTarget`, then build a model-scoped write plan (getters + JSON names + EF value writers, recursive for nested owned/complex types and collections) and render with `Utf8JsonWriter`. The plan is built once per container type and reused across rows; no DB round trips are added. Nothing outside the whole-document JSON write path changes.

**Tech Stack:** C# 10/11 target frameworks (`net10.0`, `net11.0`), EF Core 10.0.15 / 11.0.0, `Microsoft.EntityFrameworkCore.Storage.Json.JsonValueReaderWriter`, `System.Text.Json.Utf8JsonWriter`, xUnit.net v3.

**Spec:** `docs/superpowers/specs/2026-12-10-ef-parity-json-document-writes-design.md`

## Global Constraints

- Do **not** commit, push, or open a PR. The user explicitly asked for uncommitted changes. End each task with a `git diff` check, not a commit.
- Both TFMs must build: `net10.0` (EF 10.0.15) and `net11.0` (EF 11.0.0). Verify both where the step says so.
- Model-scoped caching policy is binding: caches keyed by or holding EF metadata live as runtime annotations on that metadata via `ModelScopedCache`, never in process-lifetime statics.
- Serialize once at bind time, never per row. No extra database queries.
- Only the whole-document JSON write path changes: per-path `Set`, scalar columns, predicates, computed SET, upsert INSERT payloads, chunking and telemetry keep their current behavior.
- EF JSON layout is the contract: scalars sorted by JSON name (case-insensitive) first, then nested object/array members; null members written as JSON `null`; shadow properties skipped.

## Review Focus

- **Field-backed JSON member** (`FieldInfo` but no `PropertyInfo`) must still get EF's JSON name and value — Task 3 test `field_backed_member_is_written`.
- **Owned collection inside the document** must render as a JSON array of objects, not an object with index keys — Task 4 test `owned_collection_writes_array_of_objects`.
- **Null nested owned object** must render as `"Address":null`, not be omitted — Task 4 test `null_nested_object_writes_json_null`.
- **Shadow FK property on the owned type** must not appear in the document — Task 3 test `shadow_property_is_skipped`.
- **Fluent `HasJsonPropertyName`**: JSON rename must be honored — Task 3 test `fluent_json_rename_honored`. (No `HasColumnName` case: EF's validator rejects distinct column names in JSON types on EF 10.0.15 and 11.0.0.)
- **Recursive complex container**: self-referencing complex type must serialize nested, not stack-overflow at plan build — Task 4 test `recursive_complex_writes_nested_child`.
- **Hierarchy container**: an EF container type with a base/derived type throws `NotSupportedException` at plan build (Task 3 guard; EF11 fluent cannot construct owned TPH, so no unit test — guard is metadata-defensive, limitation documented in README/DESIGN).
- **Wrong runtime type**: a value not assignable to the container CLR type throws `InvalidOperationException` naming the expected type — Task 3 test `wrong_runtime_type_throws`.

---

### Task 1: Failing parity test and test model

**Files:**
- Create: `tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/JsonDocumentParityTests.cs`

**Interfaces:**
- Consumes: nothing new.
- Produces: `JsonParityHarness.Serialize<TOwner>(string memberName, object? value) -> string?`, which obtains the named container `ITypeBase` from a purpose-built context via `FindNavigation(memberName)?.TargetEntityType ?? FindComplexProperty(memberName)?.ComplexType` on the owner entity type (complex-type containers have no navigation) and calls `ModelBinder.SerializeJsonDocument(containerType, value)`. Later tasks make this pass.

- [ ] **Step 1: Write the new test file with a dedicated EF model**

Define in the test file: `enum ParityStatus { Draft, Shipped }`; `ParityContact` with `string? City`, `string? Email` (configured fluent `HasJsonPropertyName("email_addr")`), `int ZipCode` decorated `[JsonPropertyName("zip_code")]`, `ParityStatus Status` configured `HasConversion<string>()`, `ParityAddress? Address`, `List<string> Tags`, `List<ParityLine> Lines`, and a separate minimal pair `FieldOwner { int Id; FieldContact? Contact; }` / `FieldContact` with `private string? _note = "N";` plus `string? Name` (configured `b.Property<string>("_note")` so EF maps `_note` through `FieldInfo` with no `PropertyInfo`); `ParityAddress` with `Street`, `Zip`; `ParityLine` with `Qty`; `ParityCustomer` with `int Id` and `ParityContact? Contact`; and a recursive pair `NodeOwner { int Id; Node? Node; }` / `Node { string? Name; Node? Child; }` configured `e.ComplexProperty(x => x.Node, b => b.ToJson())` (self-referencing complex type — EF-supported). In `ParityContext.OnModelCreating`: `OwnsOne(x => x.Contact, b => { b.ToJson(); b.Property(x => x.Status).HasConversion<string>(); b.Property(x => x.Email).HasJsonPropertyName("email_addr"); b.OwnsOne(x => x.Address); b.OwnsMany(x => x.Lines); })`. Do NOT add any `HasColumnName(...)` inside the JSON container: EF's validator rejects distinct column names on JSON-mapped properties on both EF 10.0.15 and 11.0.0 ("cannot have both a column name and a JSON property name"), so that shape is not testable — it is not an EF-supported configuration. Build options with `UseSqlServer("Server=none;")` — no connection is opened.

- [ ] **Step 2: Write failing facts with exact expected documents**

`[Fact] serialized_document_matches_ef_shape`: `JsonParityHarness.Serialize<ParityCustomer>("Contact", new ParityContact { City = null, Email = "a@b.c", Status = ParityStatus.Shipped, Tags = ["x"], Lines = [new ParityLine { Qty = 2 }] })` must equal:
`{"City":null,"email_addr":"a@b.c","Status":"Shipped","Tags":["x"],"zip_code":0,"Address":null,"Lines":[{"Qty":2}]}`

`[Fact] null_value_is_sql_null`: `Serialize<ParityCustomer>("Contact", null)` returns `null`.

`[Fact] field_backed_member_is_written`: `Serialize<FieldOwner>("Contact", new FieldContact())` contains `"_note":"N"`. `[Fact] shadow_property_is_skipped`: the exact-document assertion above has no `CustomerId` member (assert `DoesNotContain("ParityCustomerId")`). `[Fact] fluent_json_rename_honored`: the exact-document assertion contains `"email_addr":"a@b.c"` and `"zip_code":0`. (No column-name fact: EF's validator forbids distinct column names in JSON types on both versions — see Step 1.) `[Fact] empty_collections_write_empty_arrays`: a contact with `Tags = []`, `Lines = []` serializes containing `"Tags":[]` and `"Lines":[]` (distinct from the null case). `[Fact] recursive_complex_writes_nested_child`: `Serialize<NodeOwner>("Node", new Node { Name = "a", Child = new Node { Name = "b" } })` equals `{"Name":"a","Child":{"Name":"b","Child":null}}`. `[Fact] wrong_runtime_type_throws`: `Serialize<ParityCustomer>("Contact", "not-a-contact")` throws `InvalidOperationException` whose message names `ParityContact`.

`[Fact] owned_collection_writes_array_of_objects`, `[Fact] null_nested_object_writes_json_null`: assert the `"Lines":[{"Qty":2}]` and `"Address":null` fragments of the exact-document assertion above.

- [ ] **Step 3: Run the tests and confirm RED**

Run: `dotnet test tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer.csproj --framework net11.0 --configuration Release --filter JsonDocumentParityTests`
Expected: all new facts FAIL because `SerializeJsonDocument` currently takes only `object?` and uses plain STJ (nulls omitted, enum numeric, fluent rename ignored).

- [ ] **Step 4: Leave changes uncommitted**

Run: `git status --short`. Confirm only the new test file is added so far. Do not run `git commit`.

---

### Task 2: Thread the container metadata to the serializer

**Files:**
- Modify: `src/NSLabs.EFCore.Extensions/Internal/ModelBinder.cs` (`SetTarget` struct, `ResolveSetTargetCore`, `SerializeJsonDocument` signature)
- Modify: `src/NSLabs.EFCore.Extensions/BulkBatch.cs` (two call sites around lines 394 and 566)

**Interfaces:**
- Consumes: `MemberResolution.NextType` from `EntityMemberResolver` (already populated for whole-container terminals).
- Produces: `ModelBinder.SerializeJsonDocument(ITypeBase? containerType, object? value) -> object?`; `SetTarget.ContainerType -> ITypeBase?`. Task 3 implements the new body.

- [ ] **Step 1: Add `ContainerType` to `SetTarget` and populate it**

Add `public ITypeBase? ContainerType { get; init; }` to `ModelBinder.SetTarget` (documentation: the mapped owned/complex container type for whole-document writes). In `ResolveSetTargetCore`, the `ComplexMember` whole-container branch returns `new SetTarget { ContainerColumnName = resolution.ContainerColumnName, ContainerType = resolution.NextType }`.

- [ ] **Step 2: Change the serializer signature and both callers**

Change `SerializeJsonDocument(object? value)` to `SerializeJsonDocument(ITypeBase? containerType, object? value)`. For now keep the current STJ body and ignore `containerType`, so this task is behavior-neutral. Update `BulkBatch.BindUpdate` and `BindUpsert` whole-container branches to pass `target.ContainerType`.

- [ ] **Step 3: Verify no regression and RED is unchanged**

Run: `dotnet test tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer.csproj --framework net11.0 --configuration Release --filter JsonDocumentParityTests`
Expected: the new facts still FAIL for the same reasons; existing golden tests still PASS.

- [ ] **Step 4: Leave changes uncommitted** — `git status --short`, no commit.

---

### Task 3: Scalar parity — EF names, converters, formats, nulls

**Files:**
- Create: `src/NSLabs.EFCore.Extensions/Internal/JsonDocumentWritePlan.cs`
- Modify: `src/NSLabs.EFCore.Extensions/Internal/ModelScopedCache.cs` (add `ITypeBase` overload)
- Modify: `src/NSLabs.EFCore.Extensions/Internal/ModelBinder.cs` (expose member getters, delegate serializer)

**Interfaces:**
- Consumes: `ModelBinder.SerializeJsonDocument(ITypeBase?, object?)` from Task 2; `ModelScopedCache.GetOrAddCore`.
- Produces: `JsonDocumentWritePlan.GetOrCreate(ITypeBase containerType) -> JsonDocumentWritePlan`; `JsonDocumentWritePlan.Write(object instance) -> string`. Task 4 extends the same plan with nested nodes.

- [ ] **Step 1: Add the `ITypeBase` cache overload**

In `ModelScopedCache`, add `public static TStore GetOrAdd<TArg, TStore>(ITypeBase typeBase, string key, TArg arg, Func<TArg, TStore> factory) where TStore : class => GetOrAddCore(typeBase, key, arg, factory);`. `ITypeBase` derives from `IAnnotatable`, so it fits the existing core.

- [ ] **Step 2: Expose the existing getters from `ModelBinder`**

Change `private static Func<object, object?> GetOrCreateGetter(IProperty)` and `private static Func<object, object?> GetMemberGetter(MemberInfo)` to `internal static`. `GetOrCreateGetter` keeps its body unchanged. `GetMemberGetter` additionally handles `FieldInfo` (expression field access, same cache) so field-backed navigation/complex members work — Task 4 selects `PropertyInfo ?? FieldInfo` for those members. Both getters are CLR-metadata-keyed and already safe to share inside the assembly.

- [ ] **Step 3: Implement the scalar part of `JsonDocumentWritePlan`**

`GetOrCreate` caches a plan per container type under key `ModelScopedCache.KeyPrefix + "JsonDocumentWritePlan"` using the new overload. Hierarchy guard first: if `containerType is IEntityType entity && (entity.BaseType is not null || entity.GetDerivedTypes().Any())`, throw `NotSupportedException` naming the type (member set depends on runtime type + discriminator; a declared-type plan cannot emit EF's document). At plan creation, enumerate `containerType.GetProperties()`; skip shadow properties (`PropertyInfo is null && FieldInfo is null`, or `property.IsShadowProperty()`); for each remaining property capture: JSON name `GetJsonPropertyName() ?? Name`, getter `ModelBinder.GetOrCreateGetter(property)`, and `property.GetRelationalTypeMapping().JsonValueReaderWriter` (throw a clear `InvalidOperationException` naming the property if EF supplies none). Order scalars by JSON name with `StringComparer.OrdinalIgnoreCase`.

In `SerializeJsonDocument` (Step 4), before delegating: if `value` is not assignable to `containerType.ClrType` (`!containerType.ClrType.IsInstanceOfType(value)`), throw `InvalidOperationException` naming expected `containerType.ClrType.Name` and the actual runtime type — EF serializes the declared shape; the old STJ path silently serialized any runtime shape.

`Write` uses `ArrayBufferWriter<byte>` + `Utf8JsonWriter`: `WriteStartObject`; for each scalar `WritePropertyName(name)` then either `writer.WriteNullValue()` when the value is null and `!readerWriter.HandlesNullWrites`, or `readerWriter.ToJson(writer, value)`; `WriteEndObject`; flush; return UTF-8 string.

- [ ] **Step 4: Delegate `ModelBinder.SerializeJsonDocument`**

`=> containerType is null || value is null ? null : JsonDocumentWritePlan.GetOrCreate(containerType).Write(value).` Remove the old `JsonSerializerOptions`/STJ-serialize code and the obsolete EF-parity comment block; replace with a short comment recording that EF's own value writers and JSON names are used.

- [ ] **Step 5: Run scalar tests**

Run: `dotnet test tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer.csproj --framework net11.0 --configuration Release --filter JsonDocumentParityTests`
Expected: `serialized_document_matches_ef_shape` still fails only on the `Address`/`Lines` fragments; scalar facts (`field_backed_member_is_written`, `shadow_property_is_skipped`, `fluent_json_rename_honored_column_name_ignored`, `null_value_is_sql_null`) PASS.

- [ ] **Step 6: Leave changes uncommitted** — `git status --short`, no commit.

---

### Task 4: Nested objects and collections

**Files:**
- Modify: `src/NSLabs.EFCore.Extensions/Internal/JsonDocumentWritePlan.cs`

**Interfaces:**
- Consumes: `JsonDocumentWritePlan.Write`, scalar nodes from Task 3; `ModelBinder.GetMemberGetter(MemberInfo)`.
- Produces: recursive object/array nodes; completion of the Task 1 facts.

- [ ] **Step 1: Add nested nodes at plan creation**

After the scalar list, enumerate nested members: for `IEntityType` container, `GetNavigations()` (reference ownership -> object node on `TargetEntityType`; collection -> array node on `TargetEntityType`); for both entity and complex containers, `GetComplexProperties()` (object node on `ComplexType`). Get each member's JSON name from `TargetEntityType.GetJsonPropertyName() ?? navigation.Name` / `complexProperty.GetJsonPropertyName() ?? Name`, and its getter from `ModelBinder.GetMemberGetter((MemberInfo?)navigation.PropertyInfo ?? navigation.FieldInfo!)` or `ModelBinder.GetMemberGetter((MemberInfo?)complexProperty.PropertyInfo ?? complexProperty.FieldInfo!)` (field-backed fallback). **Do not build child plans eagerly**: each nested node stores only the child `ITypeBase`; at write time it resolves `GetOrCreate(childType)` from the model-scoped cache and writes into the current writer. Eager recursion at plan-build time stack-overflows on self-referencing complex types (EF-supported; Task 1 test `recursive_complex_writes_nested_child`), while lazy resolution recurses only over the finite instance. Order nested nodes by name with `StringComparer.OrdinalIgnoreCase`, after all scalars (navigate-owned and complex-property nodes interleaved in one sorted list).

- [ ] **Step 2: Render nested nodes**

In `Write`, for each nested node: `WritePropertyName(name)`, then write JSON `null` for a null value; object nodes resolve the child plan lazily (`GetOrCreate(childType)`) and recurse into `childPlan.WriteObjectBody(writer, instance)` using the same scalar-then-nested layout inside the current writer (do not create a new buffer); array nodes call `WriteStartArray()`, write each element as an object (or `null`), then `WriteEndArray()`. Refactor Task 3's `Write` so the object-body routine is shared between root and nested writes: `Write` creates the buffer/writer and calls `WriteObjectBody`; nested rendering calls `WriteObjectBody` on the lazily resolved child plan. `WriteObjectBody` is `internal` (same assembly) so sibling plan instances can call it.

- [ ] **Step 3: Run all parity tests to GREEN**

Run: `dotnet test tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer.csproj --framework net11.0 --configuration Release --filter JsonDocumentParityTests`
Expected: all Task 1 facts PASS, including the exact expected document.

- [ ] **Step 4: Run the full SqlServer unit suite** to confirm no unrelated regressions.
Expected: 0 failures (goldens are updated in Task 5).

- [ ] **Step 5: Leave changes uncommitted** — `git status --short`, no commit.

---

### Task 5: Update provider goldens

**Files:**
- Modify: `tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/JsonColumnWriteGoldenSqlTests.cs`
- Modify: `tests/NSLabs.EFCore.Extensions.Tests.Unit.Sqlite/JsonColumnWriteGoldenSqlTests.cs`
- Modify: `tests/NSLabs.EFCore.Extensions.Tests.Unit.Npgsql/JsonColumnWriteGoldenSqlTests.cs`

**Interfaces:**
- Consumes: EF layout rule from Global Constraints and the new writer from Tasks 3-4.
- Produces: updated expectations only; no production code.

- [ ] **Step 1: Update the whole-document expectations in all three files**

`ContactInfo { Email = "a@b.c", City = "Austin", ZipCode = 78701 }` now serializes in JSON-name order as:
`{"City":"Austin","Email":"a@b.c","ZipCode":78701}`.
The null-member case now serializes as:
`{"City":null,"Email":"a@b.c","ZipCode":78701}`.
Replace the old omitted-null assertions and update the stale "null members are omitted (EF parity)" comments to say EF writes null members explicitly. SQL text and the SQL-NULL whole-container case are unchanged.

- [ ] **Step 2: Run all three golden files on both TFMs**

Run: `dotnet test tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/... --framework net11.0 --configuration Release --filter JsonColumnWriteGoldenSqlTests` and the equivalent for Sqlite and Npgsql; repeat once with `--framework net10.0`.
Expected: 0 failures each.

- [ ] **Step 3: Leave changes uncommitted** — `git status --short`, no commit.

---

### Task 6: Integration parity test against EF's own document

**Files:**
- Create: `tests/NSLabs.EFCore.Extensions.Tests.Integration.Sqlite/SqliteJsonDocumentParityTests.cs`

**Interfaces:**
- Consumes: the bulk API on `DbContext` used by existing integration tests (`ctx.BulkExecuteAsync`).
- Produces: an end-to-end assertion that our parameter text equals EF's persisted text for the same POCO.

- [ ] **Step 1: Write the test with a dedicated in-memory context**

Define a small context mirroring the Task 1 unit model shapes — `UseSqlite("DataSource=file:<unique>?mode=memory&cache=shared")`, `OwnsOne(x => x.Contact, b => { b.ToJson(); b.Property(x => x.Status).HasConversion<string>(); b.Property(x => x.Email).HasJsonPropertyName("email_addr"); b.Property(x => x.ZipCode) with [JsonPropertyName("zip_code")]; b.OwnsOne(x => x.Address); b.OwnsMany(x => x.Lines); })` with `Tags` primitive collection, plus a field-backed member — so byte parity is checked against EF's own document for nested-null, owned-collection, primitive-collection and ordering shapes, not only converter+rename. `EnsureCreated()`; keep the connection alive for the test's lifetime. (Byte equality is asserted on Sqlite, whose TEXT storage preserves the document verbatim; PostgreSQL `jsonb` canonicalizes storage order, so PG parity is asserted via parameter text in the unit goldens and EF read-back, not stored-text equality.)

- [ ] **Step 2: Assert EF document equals bulk-written document**

Seed one row with EF `SaveChanges` using a POCO; read the raw column with `Database.SqlQueryRaw<string>("SELECT \"Contact\" AS \"Value\" FROM \"...\"")`. On a second row, run `BulkExecuteAsync(b => b.Update<T>(op => op.Where(x => x.Id == 2).Set(x => x.Contact, samePoco)))` and read the raw column again. Assert the two strings are equal and that reading the bulk-written row through EF succeeds with the converted status. Clean up the connection at test end.

- [ ] **Step 3: Run the integration test on both TFMs**

Run: `dotnet test tests/NSLabs.EFCore.Extensions.Tests.Integration.Sqlite/... --framework net11.0 --configuration Release --filter SqliteJsonDocumentParityTests`, then repeat with `--framework net10.0`.
Expected: PASS both; no Docker required.

- [ ] **Step 4: Leave changes uncommitted** — `git status --short`, no commit.

---

### Task 7: Documentation

**Files:**
- Modify: `src/NSLabs.EFCore.Extensions/Internal/ModelBinder.cs` (comment above the writer)
- Modify: `README.md` (whole-document writes bullet)
- Modify: `docs/DESIGN.md` (appendix 9)

**Interfaces:**
- Consumes: implemented behavior from Tasks 3-6.
- Produces: docs that describe EF parity rather than the old limitations.

- [ ] **Step 1: Rewrite the README bullet**

Replace the current "value converters / fluent renames are not honored" sentences with: whole-document writes are serialized by EF's own JSON value writers, so converters, fluent/`[JsonPropertyName]` names, provider value formats and nulls match EF's `ToJson` documents; per-path writes remain the recommended way to patch a single member. Keep an explicit supported/unsupported list visible (not only a parity claim): supported = owned/complex `ToJson` root containers, nested owned/complex, collections of owned, primitive collections, field-backed members, recursive complex types, explicit nulls (null vs `[]`); unsupported with reasons = hierarchy/polymorphic containers (throw), properties with no EF JSON writer (throw naming the property), wrong-runtime-type values (throw), STJ-only shaping attributes `[JsonIgnore]`/`[JsonConverter]` (ignored — EF metadata is the source of truth; this is a visible break from the old STJ serializer), nested sub-document whole-Set (use per-path). Keep the existing upsert-INSERT gap and null-read notes intact.

- [ ] **Step 2: Update internal comments**

Replace the ModelBinder EF-parity comment block with a short note naming `JsonValueReaderWriter` and the layout rule. Update DESIGN §9.3's whole-document bullet in place (it still says "System.Text.Json at bind time, null members omitted" — that text is now wrong) and add a short DESIGN appendix entry recording the verified public API, the sort/null rules, that the old STJ path was removed, the guards (hierarchy containers throw `NotSupportedException`; no-JSON-writer properties and wrong-runtime-type values throw `InvalidOperationException`), lazy child-plan resolution for recursive types, and that inherited/discriminator-owned JSON shapes remain out of scope (no task implements them).

- [ ] **Step 3: Verify no stale limitation text remains**

Run: `rg -n "not honored|not applied either|null members are omitted|null members omitted|Value converters are NOT applied|JsonConverter.*match the EF shape" README.md docs src` — expected: no matches (other unrelated files' wording can be judged in place).

- [ ] **Step 4: Leave changes uncommitted** — `git status --short`, no commit.

---

### Task 8: Final verification

**Files:** none (verification only).

**Interfaces:**
- Consumes: all previous tasks.

- [ ] **Step 1: Build both TFMs**

Run: `dotnet build NSLabs.EFCore.Extensions.slnx --configuration Release -p:TargetFramework=net10.0` and `... -p:TargetFramework=net11.0`.
Expected: 0 errors.

- [ ] **Step 2: Run all unit tests on both TFMs**

Run: `dotnet test --solution NSLabs.EFCore.Extensions.slnx --no-build --configuration Release --framework net11.0` and repeat for `net10.0`.
Expected: 0 failures; integration tests that need Docker self-skip per the existing workflow.

- [ ] **Step 3: Report the final diff**

Run: `git status --short` and `git diff --stat`. Expected: only the files listed in Tasks 1-7 are modified/created; nothing committed.