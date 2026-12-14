# EF-Parity Gaps for Nested/JSON Operands: Design

**Date:** 2026-12-13 · **Repo:** NSLabs.EFCore.Extensions · **Branch:** `feat/ef-parity-gaps`

## Intent and why

After nested computed SET landed (reference navigations, flattened
complex/owned members, JSON path reads/writes), a follow-up audit found
expression shapes that EF Core translates for nested/JSON operands but this
library currently rejects loudly, or silently mishandles. The gaps are
asymmetries: the SET right-hand side already handles arithmetic, Math,
string transforms, and `.Length` on the same operands, while `Where(...)`
does not; JSON scalars work in comparisons but not in `IN`/`LIKE`
predicates; date/time member parts work in EF queries but not here at all;
and `Convert` casts are dropped for nested/JSON/navigation operands.

Success: a user can write the shapes listed under Goals below in `Where(...)`
and computed `Set(...)` values, on all three providers (SQL Server, SQLite,
Npgsql), with generated SQL matching EF Core's own translation for the same
expression wherever EF translates it.

## Goals (phased, in this order)

### Phase 1 — JSON operands in `Where` predicates

- Collection `IN` over a JSON scalar: `zips.Contains(x.Contact.ZipCode)`,
  `Enumerable.Contains(zips, x.Contact.ZipCode)`, and negated
  `!zips.Contains(...)`.
- String predicates over a JSON string: `Contains`, `StartsWith`,
  `EndsWith`, `Equals`.
- `string.IsNullOrEmpty` / `string.IsNullOrWhiteSpace` over a JSON string.
- `EF.Functions.Like` over a JSON string.

### Phase 2 — `Where` expression subset (all operand kinds)

The predicate translator gains the value-expression shapes the SET side
already supports, for direct, flattened, and JSON operands alike:

- Arithmetic: `+`, `-`, `*`, `/`, `%` (numeric; string `+` concat is
  in probe scope, see below) in comparisons, e.g.
  `x.Contact.ZipCode + 1 > 5`.
- Math methods: `Abs`, `Min`, `Max`, `Round`, `Ceiling`, `Floor`,
  `Truncate`.
- String transforms: `ToUpper`, `ToLower`, `Trim`, `TrimStart`,
  `TrimEnd`, `Substring`, `Replace` (and `Concat` if EF-probed in scope).
- `.Length` on string operands: direct, flattened, and JSON.
- Unary negation and coalesce (`-x`, `x ?? y`), mirroring SET (builder's call confirmed by the closure decision below).
- String `+` concat, **including fixing the pre-existing SET-side bug**: SQLite/Npgsql `IsStringConcat` today recognises only direct string columns/parameters, so JSON operands, string-method results, and nested concats emit arithmetic `+` (wrong SQL) in SET contexts. Phase 2 recognises string-typed operands recursively and replicates EF's probed concat form (incl. any `COALESCE(read, '')` wrapping of JSON operands on any provider). Affected SET goldens churn in this phase; that is a deliberate, called-out fix.

### Phase 3 — Boolean string predicates as computed SET values

- `string.Contains` / `StartsWith` / `EndsWith` / `Equals` as SET values,
  e.g. `Set(x => x.Key3, x => x.Contact.City.Contains("A") ? 1 : 0)` and a
  bare bool target `Set(x => x.Active, x => x.Name.Contains("A"))` if EF's
  `SetProperty` translation supports that shape (probe decides).
- **Any bool-valued SET root** gets the per-provider EF-probed form (builder-
  reported: SQL Server `CASE WHEN … THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END`,
  bare predicate on SQLite/Npgsql; probe-confirmed before coding). This covers
  comparisons, `!`, and `&&`/`||` roots, because `Equals` produces the same
  node shape as a comparison. JSON per-path bool patch targets are excluded
  from Phase 3 (existing guards/behavior unchanged) unless separately probed.

### Phase 4 — DateTime/TimeOnly member parts

- `Year`, `Month`, `Day`, `Hour`, `Minute`, `Second`, `Date`,
  `TimeOfDay` on `DateTime` operands (direct, flattened, JSON), and the
  analogous `TimeOnly` parts (`Hour`, `Minute`, `Second`, …), in both
  `Where(...)` and computed SET values — for exactly the (part × provider)
  combinations EF translates (probe matrix decides; see Verification).
- Compositions per the closure decision below (e.g. a date part inside
  `IN`, arithmetic, or a SET ternary; a date part over a navigation terminal
  in SET via the existing navigation-tail recursion). Navigation date parts
  in `Where` remain unsupported (no joins — non-goal above).
- Fix the misleading mid-chain diagnostic: today a scalar mid-chain member
  (e.g. `CreatedAt.Year`, `Contact.City.Length` where unsupported) reports
  "not part of the EF model". Unsupported cases remaining after this phase
  must name the actual shape (scalar member + unsupported part).

### Phase 5 — `Convert` cast node (own design, last phase)

- `(double)x.Details.Zone / x.Key2` and equivalents on flattened, JSON, and
  navigation operands emit a real cast instead of silently dropping it
  (today: integer truncation with no warning).
- Cast emission in all three generators, keyed on the target type from the
  `Convert` expression node, mapped to each provider's store type the way
  EF maps it (probe decides the exact form per provider/target pair).

## Non-goals

- Navigation reads in `Where(...)` (no joins are generated) — documented
  limitation, unchanged.
- Collection navigations anywhere; whole-navigation and whole-container
  values in predicates.
- Whole-document writes of a nested sub-document; per-path patches of
  primitive-collection JSON members.
- `TimeSpan` member parts (`TotalMinutes`, `Days`, …): EF itself rejects
  these in queries (probed), so they stay unsupported — with an accurate
  diagnostic, not a parity claim.
- New public API. Everything flows through existing `Where` / `Set` /
  `SetProperty` expression overloads.

## Anti-goals

- Claiming support EF does not have, or inventing SQL shapes EF would not
  produce for the same expression (with the single documented exception
  under Constraints).
- Silent semantic drift: no dropping casts, no `CASE WHEN` substitutes
  where EF/provider semantics differ (existing hard rule in `docs/DESIGN.md`).

## Constraints

- **EF parity is the spec, re-verified before building.** The audit behind
  this work probed EF Sqlite and SqlServer offline; Npgsql was not probed.
  Step 0 of the plan re-probes every claimed shape against all three
  providers (SqlServer, Sqlite, Npgsql) with offline `ToQueryString()`
  translation, on both shipped EF lines (10.0.15 on net10.0, 11.0.0 on
  net11.0). A shape is in scope for a provider only where EF translates it;
  where EF rejects it, we reject it too (loud `NotSupportedException` naming
  the shape), except:
- **Documented pre-existing divergence (keep):** `Math.Abs(decimal)` in a
  Where predicate on SQLite. EF Sqlite rejects `Math.Abs(decimal)`; our SET
  side already emits `ABS()` for it and works. Phase 2 keeps Where
  consistent with our own SET side rather than downgrading to EF's SQLite
  rejection. This divergence is documented in README/DESIGN, not hidden.
- All three providers, both TFMs. Per-provider capability is decided per
  shape by the probe matrix, mirroring the existing hard rule: ship native
  support per provider; never hold back all providers because one lacks it.
- Cache-lifetime policy from the nested-SET design still binds: no static
  cache may hold EF model metadata; new nodes/caches are pure data or
  model-scoped. New node types hold no per-operation state.
- Existing goldens stay byte-identical for shapes not touched by a phase.
  Deliberate, isolated exceptions: Phase 2's string-concat recognition fix
  (corrects wrong SQLite/Npgsql SET SQL for JSON/method/nested concat),
  Phase 3's any-bool-root wrapping (probe-confirmed EF forms), and Phase 5's
  cast emission for `Convert` operands **including direct root columns**
  (parity everywhere). Each phase's PR description calls out its churn.
- **Integration tests run only on GitHub Actions.** Locally: build + unit
  (golden-SQL) tests only. Execution tests live in the shared integration
  projects and run in CI (the PR triggers `build.yml` on both TFMs).

## Current state (as of `main` at design time)

- `LinqPredicateTranslator.TryResolvePredicateProperty` throws
  `NotSupportedException` ("JSON member … cannot be used with this predicate
  helper; string, collection-IN and EF.Functions.Like predicates on JSON
  members are not supported yet") for JSON scalars, because `SqlLikeNode` /
  `SqlInNode` (`Internal/SqlNodes.cs`) host a plain `IProperty` column only
  and every generator's `EmitLike` / `EmitIn` / `EmitInNegated` quotes that
  column. Generators already emit `SqlJsonValueNode` reads
  (`JSON_VALUE` + typed `CAST` on SQL Server/Npgsql, `json_extract` on
  SQLite) in comparison contexts, including converted-member parameter
  handling (`ConvertJsonComparisonParameter`).
- Predicate `TranslateBinary` supports comparisons / null checks / logic
  only; arithmetic throws ("Binary operator … is not supported in
  predicates"). `TranslateMethodCall` has no Math/string-transform cases.
  `TranslateMember` has no `.Length` case and no date/time-part case, so
  those fall into `EntityMemberResolver.ResolveChain`, whose mid-chain scalar
  guard throws the "not part of the EF model" `InvalidOperationException`.
- `SetExpressionTranslator.TranslateMethodCall` supports string transforms
  and Math but has no boolean-predicate cases; its `.Length` handling
  (member named `Length` on `string`) is the pattern Phase 2 copies.
- `TranslateConverted` (predicate) and `TranslateUnary` `Convert` handling
  (SET) special-case only a direct root member (`ConvertedInTree` flag,
  which affects parameter conversion direction, not cast emission); every
  other operand shape drops the cast by falling through to the operand.
- Test model shapes available for probes/tests: `Item` (direct `CreatedAt`,
  `Key2`, `Key1`; flattened `Details` complex), `Customer` (flattened
  owned `Profile` with `DisplayName`; JSON `Contact` with `City`/`ZipCode`),
  `TypedJsonCustomer` (JSON `DateTime Created`, `decimal Amount`,
  `TimeOnly At`, `TimeSpan Span`), `JsonEnumCustomer` (enum-as-string JSON).

## Approaches considered

**Scope/phasing**

- **A. One PR, all five phases.** Full parity in one shot. Rejected:
  cast-node golden churn mixed with predicate work makes review and bisection
  poor, and a late EF-probe surprise in one phase blocks all others.
- **B. Phased commits/PRs on `feat/ef-parity-gaps` in audit priority order
  (chosen).** Each phase is independently EF-probed, golden-tested, and
  CI-verified; stopping early still lands value; Phase 5's blast radius is
  isolated. Cost: more PR overhead, and shared node changes (Phase 1) must
  land before later phases build on them — which is the natural order anyway.
- **C. Phase 1 only.** Fastest; leaves the Where/SET asymmetry in place.

**Phase 1 node design**

- **Generalize `SqlLikeNode` / `SqlInNode` to host a `SqlNode` operand**
  (chosen direction, extended by the closure decision below: the operand is
  the general `Translate()` result — column, JSON read, method call, date
  part, cast, arithmetic — not only a bare member). The scalar `IProperty`
  is still carried (or derivable from the operand's terminal property) for
  operand) for null-expansion (`IS NULL` or-branch when the list contains
  null and the member is nullable), large-list decisions (fast `IN` vs
  `OPENJSON` on SQL Server; chunking helpers), and parameter conversion.
  Each generator emits the operand through its existing node emitter inside
  `LIKE` / `IN`, so the JSON typed CAST comes out exactly as in comparisons.
  Traded away: touching `EmitIn` large-list paths (the column string becomes
  an emitted operand string; `OPENJSON` with-type logic must key on the
  scalar property, not a quoted column).
- Per-generator JSON special cases in `EmitLike`/`EmitIn`: rejected —
  three copies of JSON-emission logic that will drift from comparison reads.

**Phase 2/3 translator design**

- **Mirror the SET translator's branches in the predicate translator**
  (chosen direction). Arithmetic in predicate `TranslateBinary`, Math/  string-transform cases in predicate `TranslateMethodCall`, `.Length` in
  predicate `TranslateMember`. Duplication matches the existing pattern
  (the two translators already duplicate `ReferencesEntity`, converters,
  null-check handling). A shared value-expression helper was considered and
  deferred: the translators differ in boolean-context wrapping and in
  predicate-helper handling, and extracting a shared core mid-feature risks
  regressing shipped SET goldens. Revisit only if Phase 2 duplication proves
  unmaintainable.
- Phase 3 reuses `SqlLikeNode` in SET: in a ternary it lands in
  `CASE WHEN <like-predicate> THEN …`, which is valid on all providers.
  A bare bool SET target needs the probe result: if EF `SetProperty` renders
  it as `CASE WHEN …`, we emit `SqlConditionalNode` over the predicate;
  SQL Server must never receive a bare predicate as an assigned value.

**Phase 4 node design**

- **New `SqlDatePartNode`-style node** (part + inner operand), emitted per
  provider (chosen direction). The exact SQL per (part × provider) comes
  from the EF probe matrix — e.g. DATEPART vs EXTRACT vs strftime forms —
  not from memory. Reusing `SqlMethodCallNode` with magic method names was
  considered; a dedicated node documents intent and keeps the method-name
  switches in generators readable, at the cost of one more node type in
  every generator switch plus parameter-counting switches.
- Detection point: translators intercept the member chain *before*
  `ResolveChain` — final member is a known date/time part and the prefix
  chain resolves to a scalar-column, flattened, or JSON date/time operand.
  The same pre-check fixes the diagnostic for parts EF rejects: name the
  scalar and the unsupported part instead of "not part of the EF model".

**Phase 5 cast design**

- **New cast node** emitted by all three generators (chosen direction).
  Carries the target CLR type from the `Convert` node; each generator maps
  it to its store type exactly as EF does for the probed pairs (probe
  decides: e.g. `double` → `float` on SQL Server, `double precision` on
  Npgsql, `REAL` on SQLite; enum/int/nullable/checked variants per probe).
  `ConvertChecked` overflow semantics follow EF's translation (probed), not
  C# checked semantics, unless EF says otherwise.
- Direct root columns: **resolved — parity everywhere** (see Decisions).
  `(double)x.Key2` gains a cast exactly as EF emits it. This changes shipped
  direct-column goldens and division semantics (a user-visible fix), isolated
  to Phase 5 and called out in its PR description. The `ConvertedInTree`
  redesign around the cast node is a builder decision in the Phase 5 plan.

## Behavior (pinned examples)

Examples below show the emission *shape*; exact SQL text is pinned by the
Step 0 probe capture and then by golden tests. Where the probe contradicts
an example, the probe wins and the example is corrected in the phase PR.

Phase 1:

- `Where(x => x.Contact.City.Contains("Aus"))` →
  SQL Server: `JSON_VALUE([Contact], '$.City') LIKE @p0` (pattern `%Aus%` as today);
  SQLite: `json_extract("Contact", '$.City') LIKE @p0 ESCAPE '\'`;
  Npgsql: `("Contact"->>'City') LIKE @p0` following existing LIKE emission.
- `Where(x => zips.Contains(x.Contact.ZipCode))` →
  SQL Server: `CAST(JSON_VALUE([Contact], '$.ZipCode') AS int) IN (@p0, …)`
  (typed CAST as in comparisons; large lists follow the existing OPENJSON
  path keyed on the scalar property);
  SQLite: `json_extract(...) IN (...)` with values converted like comparison
  parameters (see Risks: TimeOnly/TimeSpan JSON formatting);
  Npgsql: `CAST("Contact"->>'ZipCode' AS integer) IN (...)` / `ANY` per
  existing Npgsql IN emission.
- Negated IN distributes exactly as today (`EmitNot` → `EmitInNegated`),
  now over the JSON operand.
- `IsNullOrEmpty(x.Contact.City)` → `<json-read> IS NULL OR <json-read> = ''`
  (parenthesization as in existing column form);
  `IsNullOrWhiteSpace` → `IS NULL OR TRIM(<json-read>) = ''` per provider TRIM.
- `EF.Functions.Like(x.Contact.City, "A%")` → Like node over the JSON operand.

Phase 2:

- `Where(x => x.Contact.ZipCode + 1 > 5)` → `(<json-read> + @p0) > @p1`
  (arithmetic node emission unchanged from SET contexts).
- `Where(x => Math.Abs(x.Key2) > 3)` / `x.Name.ToUpper() == "X"` /
  `x.Name.Length > 3` → method/LEN nodes as in SET contexts, over direct,
  flattened, or JSON operands.
- String `+ "suffix"` in Where: probe decides (EF may emit `CONCAT` on SQL
  Server). If EF does not translate string concat in queries on a provider,
  that provider throws for it in Where even if SET supports it.

Phase 3:

- `Set(x => x.Key3, x => x.Contact.City.Contains("A") ? 1 : 0)` →
  `CASE WHEN <json-read> LIKE @p0 THEN 1 ELSE 0 END` (per-provider LIKE).
- Bare bool target shape, if probed in scope: `CASE WHEN <predicate> THEN 1
  ELSE 0 END` assigned to the bool column (SQL Server predicate form;
  SQLite/Npgsql per probe).

Phase 4: per (part × provider) matrix from probes, e.g. the *kind* of form
EF uses (`DATEPART` / `EXTRACT` / `strftime` / `DATE_TRUNC`-family /
cast-to-date forms) becomes our emission. `DateTime.Date` yields a date
value comparable to a `DateTime` at midnight parameter exactly as EF binds
it (probe-pinned). `TimeOfDay` yields a time value per EF's translation.

Phase 5: `(double)<operand>` emits the provider cast around the operand in
all contexts (arithmetic, comparison, SET value), for direct, flattened,
JSON, and navigation operands (parity everywhere — decided, see Decisions).

## Verification (Step 0, before Phase 1 code)

- Throwaway offline probe harness (removed after capturing results, per the
  audit's methodology): for every shape × provider, EF Core
  `ToQueryString()` on a dummy connection (no server needed for Sqlite/
  SqlServer/Npgsql translation), both EF lines. Record per cell: translated
  SQL or the exact exception type/message.
- The probe matrix is committed as a table in `docs/DESIGN.md` (appendix)
  or in the plan doc, and is the input that pins golden SQL. Any cell where
  EF throws is out of scope for that provider (loud rejection), except the
  documented `Math.Abs(decimal)`-on-SQLite divergence.
- PostgreSQL/Npgsql cells are probed fresh — do not assume Sqlite/SqlServer
  results transfer (known risk areas: DateTime parts, Math function
  availability, string concat, `TimeOnly` handling).
- **SET-side shapes are probed via EF `ExecuteUpdate`** (`SetProperty`
  translation captured offline, e.g. with a `DbCommandInterceptor` on a dummy
  connection), not only via query `ToQueryString()`: bare-bool SET roots,
  boolean string predicates as SET values, casts in SET values, and concat
  forms in SET contexts all need ExecuteUpdate captures per provider.

## Testing per phase

- **Golden-SQL unit tests** per provider project, following existing
  patterns (`JsonColumnGoldenSqlTests`, `PredicateLikeTests`,
  `ComputedSetNavigationGoldenSqlTests`, flattened/mid-chain tests):
  every newly supported shape, including negated IN, null-containing IN
  lists, and converted JSON members (enum-as-string).
- **Execution tests** in the shared integration projects (compiled per
  provider like `NestedComputedSetExecutionTests`): seeded rows exercising
  each shape, asserting matched-row counts / resulting values. Run only on
  GitHub Actions (both TFMs); locally only build + unit tests.
- **Diagnostics tests**: unsupported shapes (EF-rejected cells, TimeSpan
  parts, whole-container misuse) throw with messages naming the shape;
  update pinned-message tests where Phase 4 changes wording.
- **Regression**: full unit suite + existing goldens byte-identical outside
  the phase's intended changes (Phase 5 excepted, isolated).
- README "Not supported" / nested-SET sections updated in the phase that
  changes each behavior; `docs/DESIGN.md` appendix entry per phase.

## Risks and open items for the plan to settle

- **Large-list IN over JSON**: SQL Server OPENJSON with-type logic and
  SQLite/Npgsql chunking currently key on a quoted column + `IProperty`.
  Generalizing to an emitted operand must preserve thresholds, byte-array
  unflippability, and null-expansion parenthesization. Probe EF's large-IN
  form over JSON members to confirm parameters/types.
- **SQLite JSON parameter formatting inside IN/LIKE**: binary comparisons
  special-case TimeOnly/TimeSpan parameters via EF's JSON writer
  (`EmitComparisonOperand`); IN-list values are emitted raw. If a JSON
  TimeOnly/TimeSpan member is used with IN, raw binder formatting can never
  match stored text (same issue the comparison path fixes). The plan must
  either apply the same formatting to IN values or reject TimeOnly/TimeSpan
  JSON IN operands loudly with a named reason. LIKE is string-only, so this
  risk is IN-specific.
- **Bool JSON operand in new contexts**: `AsBooleanPredicate` already wraps
  bare bool JSON reads for SQL Server; Phase 3 SET values must reuse that
  wrapping discipline so a bare predicate never reaches SQL Server as a value.
- **Phase 4 matrix surprises**: some (part × provider) cells EF translates
  may use forms our generators cannot emit from a single node (e.g. date
  truncation vs part extraction). The plan lists each translated cell's EF
  form and the node/emission mapping before coding that phase.
- **Phase 5 target-type mapping table** comes from probes (scope itself is
  resolved: parity everywhere, including direct root columns).
- **Parameter counting under closure**: `SqlLikeNode => 1` and IN costs in
  all three generators assume param-free member operands. Computed operands
  (method calls with parameters, date parts over computed values, casts)
  must be counted recursively (`operand cost + pattern/IN cost`) in every
  counting walk (`CountDecidedNode`/`CountParameterNodes`/`LargeListHelper`),
  preserving the planning/emission agreement contract. IN value conversion
  must key on the operand's terminal/result type, not assume a bare member
  property (e.g. `list.Contains(x.CreatedAt.Year)`: values are ints, the
  terminal property is a `DateTime`).

## Decisions (builder check, resolved 2026-12-13)

From the builder-check review; EF-side forms quoted there are hypotheses the
Step 0 probes must confirm before the relevant phase is coded.

1. **Full composition closure.** Helper operands (IN item, string receiver,
   `EF.Functions.Like` match) accept any translated value expression, and
   `Where` gains Negate/Coalesce. EF compositions such as
   `list.Contains(x.CreatedAt.Year)` and `x.Name.ToUpper().Contains("A")`
   are in scope where EF translates them. Consequences: Phase 1 resolver is
   `Translate()`-based with terminal-property/result-type extraction for IN
   conversion, and parameter counting becomes recursive (see Risks).
2. **String `+` concat fixed properly in Phase 2** (see Phase 2 goals):
   recursive string-operand recognition on SQLite/Npgsql plus probed EF
   coalesce replication; affected SET goldens churn deliberately.
3. **Any bool-valued SET root wrapped** in the per-provider EF form (see
   Phase 3 goals); JSON per-path bool patch targets excluded from Phase 3.
4. **Phase 5 parity everywhere**, including direct root columns (see Phase 5
   approach); golden churn and division-semantics change called out in the
   Phase 5 PR.

Builder-settled calls (recorded here so they can be corrected at approval):
Negate/Coalesce/UnaryPlus inclusion in Phase 2; internal mechanisms for
string-concat recognition and for restructuring `ConvertedInTree` around a
cast node; whether Phase 1 keeps `IProperty` beside the operand node or
derives it (listed under "What's left" below); one PR per phase as the
default split.

## What's left to the plan/executor

- Exact probe matrix and its recorded results; per-cell scope decisions.
- Exact golden SQL strings (pinned from probe captures at implementation).
- Whether Phase 1's operand generalization keeps `IProperty` as a separate
  node field or derives it from the operand node (builder's call, must
  preserve null-expansion and large-list behavior).
- Commit/PR split within phases (one PR per phase is the default proposal;
  Phase 5 may itself split probe/design from implementation).
