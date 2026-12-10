# EF-parity whole-document JSON writes

Date: 2026-12-10
Branch: feat/computed-set-navigations

## Intent

`ModelBinder.SerializeJsonDocument` currently serializes a whole-`ToJson` container POCO with plain System.Text.Json. EF serializes the same document from its model metadata, applying per-property value converters, provider-specific value formats, its own JSON names and its own document layout. A user who configures `HasConversion<string>()`, `HasJsonPropertyName(...)`, etc. therefore gets a different document from our library than from EF, and EF can fail to read what we wrote. We want whole-document `Set(x => x.Container, poco)` to produce the same document EF would.

## Goals / non-goals

- Goal: byte-for-byte parity with EF's own `ToJson` document for supported shapes (scalars, converters, names, nulls, ordering, nested owned/complex objects, primitive collections, collections of owned objects).
- Goal: no extra DB round trips; serialize once at bind time as today.
- Goal: keep the change inside the JSON whole-document write path.
- Non-goal: changing per-path writes (they already use `ConvertToProvider` and EF's `GetJsonPropertyName()`), scalar columns, predicates, upsert INSERT payloads, chunking, telemetry.
- Non-goal: full support for every possible EF JSON shape beyond what EF itself maps (see Supported / not supported below for the exact boundary).
- Anti-goal: hand-rolling value formats (decimal-as-string, DateTime layout, enum conversion) in our own code.

## Verified facts (spikes, EF 10.0.15 and 11.0.0)

- `IProperty.GetRelationalTypeMapping().JsonValueReaderWriter` is public and is EF's own value writer; it already composes converters (`JsonConvertedValueReaderWriter<,>`) and provider formats.
- Assembling a document with `Utf8JsonWriter`, `GetJsonPropertyName() ?? name`, and those writers produced a byte-for-byte match with EF's saved document for: enum-as-string, decimal-as-string, DateTime format, `[JsonPropertyName]`, fluent `HasJsonPropertyName`, null scalars, primitive collections, nested owned objects, null nested objects, collections of owned objects.
- EF layout: scalar members sorted by JSON name first, then nested object/array members; shadow properties are skipped; null members are written explicitly (`"City":null`).
- `GetJsonPropertyName()` honors both `[JsonPropertyName]` and fluent `HasJsonPropertyName`. EF's validator rejects any distinct column name on a JSON-mapped property (verified on EF 10.0.15 and 11.0.0: "cannot have both a column name and a JSON property name ('City') configured"), so column-name configuration inside a JSON document is not a shape EF accepts at all; the container column already comes from `GetContainerColumnName()`.
- EF11 maps base/derived owned types as separate entity types (no hierarchy metadata, no discriminator) when both are owned; `OwnedNavigationBuilder` exposes no `HasDiscriminator`/`ComplexProperty` in EF11 (reflection-verified). Self-referencing complex types are EF-supported and serialize nested (spike: `{"Name":"a","Child":{"Name":"b"}}`).
- `MemberResolution.NextType` already carries the container `ITypeBase` for a whole-container terminal; `SetTarget` currently discards it.

## Supported / not supported (binding boundary)

Supported — EF parity through EF's own writers/metadata:
- Root whole-document containers: owned `ToJson()` and complex-type `ToJson()` containers.
- Scalars with EF value converters and provider formats wherever EF supplies a `JsonValueReaderWriter` (enum-as-string, decimal-as-string, per-provider `DateTime`, primitive collections).
- Names from fluent `HasJsonPropertyName` and `[JsonPropertyName]`; explicit JSON nulls, with null vs `[]` preserved as distinct states.
- Nested owned/complex objects and collections of owned and complex objects (nested, or a root complex-collection array document), recursively — including self-referencing complex types (lazy child-plan resolution).
- Field-backed scalar properties; field-backed navigation/complex members via `FieldInfo` fallback.
- EF layout: scalars + primitive collections sorted by JSON name first, then nested objects/arrays by JSON name; shadow properties skipped.

Not supported — each with its reason:
- Polymorphic/hierarchy containers (EF type has a base type or derived types): throw `NotSupportedException` at plan build. Why: the member set depends on the runtime type and EF emits a discriminator; a single declared-type plan would emit derived members for base instances (cast failure) or omit the discriminator. EF11 fluent cannot even construct owned TPH.
- A mapped property whose relational type mapping has no `JsonValueReaderWriter` (exotic converter): throw `InvalidOperationException` naming the property at plan build. Why: EF itself has no JSON writer for it, so EF cannot persist it in a JSON document either; hand-rolling a format would diverge. This replaces the old silent STJ shape.
- A value whose runtime type is not the container CLR type (or a subclass of it): throw `InvalidOperationException`. Why: EF serializes the declared shape; the old path silently wrote whatever runtime shape it was handed.
- STJ-only shaping (`[JsonIgnore]`, `[JsonConverter]`, naming policies): ignored by design. Why: EF metadata is the source of truth; honoring STJ attributes reintroduces the divergence this change removes. (`[JsonPropertyName]` still works because EF reads it.)
- Nested sub-document whole-`Set` (e.g. `x => x.Contact.Address`): unchanged, already throws in the resolver; use per-path scalar Sets. Why: a bare sub-document written to the container column would not round-trip without a `JSON_QUERY` wrapper.
- Upsert INSERT payloads carrying JSON containers, and computed (lambda) whole-document `Set`: unchanged existing gaps/exceptions, out of scope here.

## Approaches considered

1. **Use EF's `JsonValueReaderWriter` per property; assemble the document ourselves.** Exact values from EF metadata, provider-agnostic, contained change. *Chosen.*
2. STJ with per-property converters derived from EF metadata. Would reimplement EF's provider formats, ordering, nesting and collections; fragile and much larger. Rejected.
3. Serialize by saving through a scratch EF entity/context. Most literal but adds DB work and breaks the bulk/no-extra-query design. Rejected.

## Decided design

- `SetTarget` gains `ITypeBase? ContainerType`, populated in `ResolveSetTargetCore` from `resolution.NextType` on the whole-container branch.
- `BulkBatch.BindUpdate` and `BindUpsert` pass `target.ContainerType` to the serializer.
- Replace `SerializeJsonDocument(object?)` with an EF-driven writer. At bind time, build (and cache per container type, on the metadata object via `ModelScopedCache`) a plan: for each non-shadow `IProperty`, the member getter, JSON name, and `JsonValueReaderWriter`; for each nested owned/complex navigation or complex property, a recursive sub-plan; for each collection, its element plan. Per row, the plan writes into `Utf8JsonWriter` and returns the resulting string.
- Layout: scalars in JSON-name order first, then nested objects/arrays in JSON-name order; write `null` for null members (matching EF); skip shadow properties.
- Child plans are resolved lazily at write time (the node stores the child `ITypeBase` and looks up its cached plan when writing), never eagerly at plan-build time — eager recursion stack-overflows on self-referencing complex types, which EF supports. Navigation/complex members fall back to `FieldInfo` when `PropertyInfo` is null (field-backed members), matching scalar field-backed support.
- Guards at plan build / bind time: a container `IEntityType` that is part of a hierarchy (`BaseType` present or derived types exist) throws `NotSupportedException` (the member set depends on the runtime type and the discriminator, which a declared-type plan cannot emit); a value whose runtime type is not assignable to the container CLR type throws `InvalidOperationException` naming expected/actual (the old STJ path silently serialized any shape).
- Docs: rewrite the README whole-document bullet to state EF parity *with an explicit supported/unsupported list* (remove the limitations about fluent renames and converters, but keep the boundaries below visible to users); update the code comment above the writer; update DESIGN §9.3's whole-document bullet in place and add an appendix note recording the verified API and layout.

## Visible changes

- Null members are now written instead of omitted (existing goldens and README currently pin omission).
- Member order becomes EF's order.
- Previously ignored EF configuration (converters, fluent JSON renames, provider value formats) now takes effect.
- `JsonColumnWriteGoldenSqlTests` on all three providers need updated expectations; add parity tests (converter, fluent rename, `[JsonPropertyName]`, null, nested, collection, empty-vs-null collections, recursive complex) comparing our parameter against EF's own saved document in the Sqlite integration project, with the integration model mirroring the unit shapes so byte parity is checked against EF itself, not only a hand-written string.
- STJ-only shaping attributes other than `[JsonPropertyName]` (`[JsonIgnore]`, `[JsonConverter]`, naming policies, `DefaultIgnoreCondition`) are no longer consulted: EF metadata is the sole source of truth, so a member EF maps is always written even if STJ would have ignored/reshaped it. This is a visible break from the old STJ path and is called out in the README.

## Files

- `src/NSLabs.EFCore.Extensions/Internal/ModelBinder.cs`
- `src/NSLabs.EFCore.Extensions/Internal/EntityMemberResolver.cs` (small: surface container type)
- `src/NSLabs.EFCore.Extensions/BulkBatch.cs` (two call sites)
- `tests/NSLabs.EFCore.Extensions.Tests.Unit.{SqlServer,Sqlite,Npgsql}/JsonColumnWriteGoldenSqlTests.cs`
- `tests/NSLabs.EFCore.Extensions.Tests.Integration.Sqlite/` (parity test)
- `README.md`, `docs/DESIGN.md`

## Details left to the builder

- Exact tie-break/sort rule for nested members (pin with goldens against EF).
- Inheritance/discriminator: decided below (supported/not supported) — hierarchy containers throw; field-backed scalar properties are supported, field-backed navigation/complex members use the `FieldInfo` fallback.
- Preserve the existing model-scoped cache/lifetime policy; no static caches keyed by metadata.