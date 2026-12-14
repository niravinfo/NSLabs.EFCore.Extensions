# EF-Parity Gaps Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use subagent-driven-development (recommended) or executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Close the EF-parity gaps for nested/JSON operands in five phases — JSON/closure predicate helpers, Where value expressions, SET boolean predicates, DateTime/TimeOnly parts, and Convert casts — matching EF Core's probed translation per provider on SQL Server, SQLite, and Npgsql (net10.0 / EF 10.0.15 and net11.0 / EF 11.0.0).

**Architecture:** Core translators (`LinqPredicateTranslator`, `SetExpressionTranslator`) produce provider-neutral nodes (`SqlNodes.cs`); three generator projects emit SQL. Phase 1 generalizes `SqlLikeNode`/`SqlInNode` (and adds an operand form to `SqlNullCheckNode`) from column-only to arbitrary operand nodes with recursive parameter counting. Later phases add small nodes (`SqlBoolValueNode`, `SqlDatePartNode`, `SqlCastNode`) following the same pattern: translator detection, counting-walk cases in all generators, per-provider emission transcribed from the Step 0 EF probe matrix.

**Tech Stack:** C# (.NET 10 / EF Core 10.0.15, .NET 11 / EF Core 11.0.0 per `Directory.Packages.props`), xUnit.net v3 on Microsoft.Testing.Platform, golden-SQL unit tests via `Harness.GenerateSingle`, per-provider integration projects (CI only).

**Spec:** `docs/superpowers/specs/2026-12-13-ef-parity-gaps-design.md`

## Global Constraints

- EF parity is the spec and is re-verified before building (Task 0): offline `ToQueryString()` query probes **and** EF `ExecuteUpdate` captures (via `DbCommandInterceptor`, dummy connections) for SET-side shapes, on all three providers, both EF lines. Where EF rejects a shape on a provider, we reject it loudly there too. Builder-reported EF forms in the spec are hypotheses until Task 0 confirms them.
- Documented divergence retained: `Math.Abs(decimal)` works in our SQLite Where (consistent with our SET `ABS()` emission) although EF Sqlite rejects it. Document in README.
- `TimeSpan` member parts stay unsupported (EF rejects them); accurate diagnostic, not "not part of the EF model".
- Navigation reads in `Where` stay unsupported (no joins). Collection navigations, whole-container predicate values, nested sub-document whole-writes, and primitive-collection JSON patches stay unsupported.
- No new public API; everything flows through existing `Where`/`Set`/`SetProperty` expressions.
- Cache-lifetime policy (nested-SET design) binds: no static cache holding EF metadata; new nodes are pure immutable data.
- Existing goldens stay byte-identical except deliberate phase churn: Task 3 string-concat fix, Task 4 bool-root wrapping, Task 6 casts including direct root columns. Each PR description calls out churn.
- **Integration tests run only on GitHub Actions** (PRs trigger `.github/workflows/build.yml`, both TFMs). Locally: build + unit (golden) tests only. Never run `*.Tests.Integration.*` projects locally.
- No references to any private planning tracker in code, docs, commit messages, or PR descriptions.
- JSON per-path bool patch targets are excluded from Task 4 bool-root wrapping.

## Review Focus

Five failure modes the spec implies but feature tests could miss; each is pinned by a test in its owning task:

1. Computed helper operand carrying parameters (e.g. `x.Name.Replace("a","b").Contains("c")`, `list.Contains(x.Key2 + 1)`) undercounts the parameter budget, risking overflow on large-list/chunking paths — Task 2 counting + chunking tests.
2. SQLite JSON `TimeOnly`/`TimeSpan` values inside `IN` lists are emitted with raw binder formatting that can never match EF-written stored text — Task 2 must format them like binary comparisons do, or reject loudly; test pins whichever Task 0 proves.
3. String concat misrecognition on SQLite/Npgsql (JSON operand, method result, nested concat) emits arithmetic `+`, silently changing semantics — Task 3 per-provider goldens for all three shapes in both SET and Where.
4. A bare bool SET root reaching SQL Server as a bare predicate is invalid SQL, and accidentally wrapping JSON patch values would change stored JSON types (number vs bool) — Task 4 goldens per provider + unchanged JSON patch guard tests.
5. Date-part/cast nodes over navigation terminals, whole containers, or non-date scalars silently resolving to a wrong column/path — Task 5 diagnostics tests + Task 6 navigation-cast goldens.

## File Structure

Core (`src/NSLabs.EFCore.Extensions/Internal/`):

- `SqlNodes.cs` — generalized `SqlLikeNode`/`SqlInNode`, `SqlNullCheckNode.Operand`, `SqlOperand.TerminalProperty`, new `SqlBoolValueNode` (Task 4), `SqlDatePartNode` + `SqlDatePart` enum (Task 5), `SqlCastNode` (Task 6).
- `LinqPredicateTranslator.cs` — helper-operand resolution via general `Translate` (Task 2); arithmetic/Negate/Coalesce/Math/string transforms/`.Length` (Task 3); date parts (Task 5); cast wrapping (Task 6).
- `SetExpressionTranslator.cs` — bool string predicates + bool-root wrapping (Task 4); date parts (Task 5); cast wrapping (Task 6).
- `EntityMemberResolver.cs` — accurate mid-chain scalar diagnostic (Task 5).
- `LargeListHelper.cs` — recursive counting for generalized/new nodes (Tasks 1–6).

Providers (`src/NSLabs.EFCore.Extensions.SqlServer/Internal/SqlServerSqlGenerator.cs`, `.Sqlite/.../SqliteSqlGenerator.cs`, `.Npgsql/.../NpgsqlSqlGenerator.cs`): operand emission in `EmitLike`/`EmitIn`/`EmitInNegated` (Task 2), concat recognition (Task 3), bool-value emission (Task 4), date-part emission (Task 5), cast emission (Task 6), counting cases in every walk (`CountDecidedNode` / `CountParameterNodes`).

Tests:

- Golden unit tests per provider: create `EfParityPredicateGoldenSqlTests.cs` in each of `tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/`, `.Unit.Sqlite/`, `.Unit.Npgsql/` (Tasks 2–3); bool/date/cast goldens added to per-provider `EfParityBoolGoldenSqlTests.cs`, `EfParityDatePartGoldenSqlTests.cs`, `EfParityCastGoldenSqlTests.cs` (Tasks 4–6). Existing patterns: `Harness.GenerateSingle`, `Harness.Params`.
- Execution tests (CI only): create `EfParityExecutionTests.cs` in each of `tests/NSLabs.EFCore.Extensions.Tests.Integration.Sqlite/`, `.Integration.SqlServer/`, `.Integration.Npgsql/` (Tasks 2–6 append cases; follow each project's existing fixture/`NestedComputedSetExecutionTests` pattern).
- `tests/NSLabs.EFCore.Extensions.Tests.Common/TestModel.cs` — additive `CalendarEntry` entity only if Task 5's fixture check requires it.
- Docs: `README.md` (nested-SET / Not-supported sections) and `docs/DESIGN.md` appendix entry per phase task.

---

### Task 0: EF Probe Matrix (Step 0)

**Files:**
- Create (temporary, deleted in Step 6): `probes/EfParityProbe/EfParityProbe.csproj`, `probes/EfParityProbe/Program.cs`
- Create: `docs/superpowers/probes/2026-12-13-ef-parity-matrix.md`

**Interfaces:**
- Produces: probe matrix with one row per shape × provider per EF line: translated SQL (verbatim) or exception type + first message line. Tasks 2–6 transcribe expected SQL from these rows verbatim; no phase codes against an unprobed cell. Columns: Shape | Provider | Query (ToQueryString) | ExecuteUpdate | TFMs differ?
- Probe model: reuse the `TestDbContext` model from Tests.Common (`Item`, `Customer` with JSON `Contact`, flattened `Details`/`Profile`, `TypedJsonCustomer` with JSON `Created`/`Amount`/`At`, `JsonEnumCustomer`), plus probe-local entities in `Program.cs`: `TemporalEntry { Id, DateTime Stamp, DateTimeOffset StampOffset, DateOnly Day, TimeOnly At, TimeSpan Span, string Name }` direct, flattened via `ComplexProperty` (probe-local complex type with the same scalar set), and JSON via `OwnsOne(...ToJson())` (same probe complex type). Simplest correct approach: one probe-local `ProbeDbContext` replicating the needed mappings (copy the `OnModelCreating` stanzas for the reused entities from `TestModel.cs`, plus temporal mappings) — do not modify Tests.Common in this task.

- [ ] **Step 1: Scaffold the probe project**

`EfParityProbe.csproj`: `OutputType=Exe`, `TargetFrameworks=net10.0;net11.0`, `PackageReference` for `Microsoft.EntityFrameworkCore.SqlServer`, `.Sqlite`, `Npgsql.EntityFrameworkCore.PostgreSQL` (versions from central management — no `Version` attributes), `ProjectReference` to Tests.Common and the three provider projects. Not added to the solution.

- [ ] **Step 2: Implement capture helpers in `Program.cs`**

```csharp
string CaptureQuery(Func<string> query)   // try ToQueryString, catch -> "THROWS <Type>: <message>"
sealed class CapturingInterceptor : DbCommandInterceptor {
    public override InterceptionResult<object> CommandCreating(CommandCreatingEventData e, DbCommand c) {
        Captured = c.CommandText; throw new ProbeCapturedException();
    }
}
```

Contexts: SqlServer `UseSqlServer("Server=(local);Database=Probe;Trusted_Connection=True;", b => b.UseCompatibilityLevel(160))` + interceptor options; Sqlite `UseSqlite("Data Source=:memory:")`; Npgsql `UseNpgsql("Host=localhost;Database=probe")`. All offline: query capture never opens a connection; ExecuteUpdate capture aborts in `CommandCreating` before execution. This is not an integration test run.

- [ ] **Step 3: Enumerate shapes (one row each, named exactly as listed)**

Phase 1 (JSON helpers): `json_in_int` (`zips.Contains(x.Contact.ZipCode)`), `json_in_int_static` (`Enumerable.Contains`), `json_in_not`, `json_in_string`, `json_contains`, `json_startswith`, `json_endswith`, `json_string_equals`, `json_isnullorempty`, `json_isnullorwhitespace`, `json_ef_like`, `flattened_in` (control, already works).
Phase 2 (Where values): `arith_json_add`, `arith_json_mul`, `arith_direct`, `math_abs_int`, `math_abs_decimal_sqlite_cell`, `math_min_max`, `math_round_ceiling_floor_truncate`, `str_toupper_direct`, `str_toupper_json`, `str_trim`, `str_substring`, `str_replace_direct`, `str_length_direct`, `str_length_flattened`, `str_length_json`, `negate_where`, `coalesce_where`, `concat_where_column`, `concat_where_json`, `concat_where_method`, `concat_where_nested`, `concat_set_json`/`concat_set_method` (ExecuteUpdate), plus NULL-propagation cell: concat with JSON path over missing key (translation only; note emitted form).
Closure compositions: `in_over_toupper` (string list over `x.Name.ToUpper()`), `toupper_contains` (`x.Name.ToUpper().Contains("A")`), `json_toupper_contains`, `in_over_arith`, `arith_over_datepart` (Phase 4 cell).
Phase 3 (SET bool): ExecuteUpdate captures: `set_bool_contains_bare` (bool column target), `set_bool_contains_ternary`, `set_bool_equals_bare`, `set_bool_comparison_bare`, `set_bool_not_bare`, `set_bool_and_bare`, `set_bool_json_contains_ternary`.
Phase 4 (date parts): for each part in `Year Month Day Hour Minute Second Date TimeOfDay` × operand in {direct DateTime, flattened DateTime, JSON DateTime, JSON TimeOnly (Hour/Minute/Second), direct TimeOnly, direct DateOnly (Year/Month/Day), direct DateTimeOffset (Year/Date)}: query + ExecuteUpdate captures; `timespan_totalminutes` (expect EF rejection — record), `datepart_in` (`list.Contains(x.CreatedAt.Year)`), `datepart_over_navigation_set` (ExecuteUpdate).
Phase 5 (casts): `(double)` over {direct int, flattened int, JSON int, navigation decimal `(int)`}, `(int)` over direct double/math result, enum-to-int, nullable `(double?)`, `(double)x.Key2 / x.Key3` (division form), `(int)Math.Ceiling((double)x.Key2)`, no-op cast `(int)x.Key2`, checked cast on a `long` column (ConvertChecked cell).

- [ ] **Step 4: Run both TFMs and write the matrix**

Run: `dotnet run --project probes/EfParityProbe -f net10.0` and `-f net11.0`. Emit/assemble `docs/superpowers/probes/2026-12-13-ef-parity-matrix.md` with verbatim SQL per cell; add a "TFM differences" section (expected: none; any difference is a matrix row of its own) and a "Decisions forced by probes" section resolving: concat forms + JSON coalesce (all providers, Where and SET), bool-root forms (ExecuteUpdate), date-part forms per cell, cast store types + no-op-cast rule + parameter binding for cast comparisons. Correct any spec example the probes contradict (note the correction in the matrix, not silently).

- [ ] **Step 5: Verify matrix completeness**

Check: every shape from Step 3 has 3 provider rows × query/ExecuteUpdate as applicable; every cell is SQL or a recorded exception. No "probably translates" cells.

- [ ] **Step 6: Delete the probe project and commit the matrix**

```bash
rm -rf probes
git add docs/superpowers/probes/2026-12-13-ef-parity-matrix.md
git commit -m "docs: record EF parity probe matrix for nested/JSON gaps"
```

---

### Task 1: Generalized Operand Nodes + Recursive Counting

**Files:**
- Modify: `src/NSLabs.EFCore.Extensions/Internal/SqlNodes.cs`
- Modify: `src/NSLabs.EFCore.Extensions/Internal/LinqPredicateTranslator.cs` (construction sites only, behavior unchanged)
- Modify: `src/NSLabs.EFCore.Extensions/Internal/LargeListHelper.cs`
- Modify: the three generator files (counting walks + `EmitLike`/`EmitIn`/`EmitInNegated` operand emission)
- Test: `tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/EfParityNodeCountingTests.cs` (create; `LargeListHelper` counting is shared, but generator walks are per-provider — mirror the file into Sqlite/Npgsql unit projects only if their walks differ in signature)

**Interfaces:**
- Produces:
  - `SqlLikeNode(SqlNode operand, IProperty? scalarProperty, object? patternValue, SqlLikeKind kind, bool negated = false)` with `Operand`, `ScalarProperty` properties. Replaces `SqlLikeNode(IProperty property, ...)`.
  - `SqlInNode(SqlNode operand, IProperty? scalarProperty, IReadOnlyList<object?> values, bool negated = false)` with `Operand`, `ScalarProperty`. Replaces `SqlInNode(IProperty property, ...)`.
  - `SqlNullCheckNode.Operand` (`SqlNode?`, init-only) + `SqlNullCheckNode.ForOperand(SqlNode operand, bool isNotNull)` factory. Existing `Property`/`JsonValue`/`Navigation` forms unchanged.
  - `SqlOperand.TerminalProperty(SqlNode node) -> IProperty?` in `SqlNodes.cs`: `SqlColumnNode`→`Property`; `SqlJsonValueNode`→`ScalarProperty`; `SqlNavigationNode`→recurse `Inner`; `SqlBooleanNode`→`Property`; `SqlNullCheckNode`→recurse `Operand`/`JsonValue`/`Navigation` if set else `Property`; default→`null`. (Date-part/cast cases added by Tasks 5/6.)
  - Counting contract: `LargeListHelper.DecidedInCost(SqlInNode, int, bool)` signature unchanged and still counts only the IN list decision; `SlowCountNode(SqlInNode)` = `DecidedInCost(...) + SlowCountNode(Operand)`; `SlowCountNode(SqlLikeNode)` = `SlowCountNode(Operand) + 1`; `SlowCountNode(SqlNullCheckNode)` adds operand cost when `Operand` set. Generator walks (`CountDecidedNode`, `CountParameterNodes`) mirror exactly. Verify `DecidedInCost` does not itself call `SlowCountNode(node)` (recursion loop) before wiring.
- Consumes: nothing from Task 0 (mechanical refactor; existing goldens are the regression pin).

- [ ] **Step 1: Write the failing counting test**

```csharp
[Fact] public void Like_cost_includes_operand_parameters() =>
    Assert.Equal(2, LargeListHelper.SlowCountNode(
        new SqlLikeNode(new SqlParameterNode("x"), null, "%a%", SqlLikeKind.Contains)));
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test tests/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer/NSLabs.EFCore.Extensions.Tests.Unit.SqlServer.csproj -c Release -f net10.0 --filter Like_cost_includes_operand_parameters`
Expected: FAIL (compile error against old node shape is acceptable red).

- [ ] **Step 3: Generalize the nodes and all construction/emission sites**

Update `SqlNodes.cs`, every `new SqlLikeNode(...)`/`new SqlInNode(...)` site (predicate translator today passes a bare `IProperty` — wrap as `new SqlColumnNode(prop)` with `ScalarProperty: prop` to keep behavior byte-identical), generator emission (emit `Operand` via the existing node emitter instead of `Quote(GetColumnName(...))`; null-expansion parenthesization uses `ScalarProperty?.IsNullable ?? true`; `OpenJsonWithType` keyed on `ScalarProperty`), and all counting walks. `EmitInNegated` likewise. SqlServer `EmitOpenJson`/`EmitOpenJsonNegated` take the scalar property from the node.

- [ ] **Step 4: Run unit tests (all provider unit projects, both TFMs)**

Run: `dotnet test` per `Unit.SqlServer`/`Unit.Sqlite`/`Unit.Npgsql` project, `-f net10.0` then `-f net11.0`.
Expected: PASS, zero golden diffs (any diff here is a refactor bug — stop and fix, do not update goldens in this task).

- [ ] **Step 5: Commit**

```bash
git commit -m "refactor: generalize LIKE/IN nodes to arbitrary operands"
```

---

### Task 2: Phase 1 — JSON + Closure Helper Operands in Where

**Files:**
- Modify: `src/NSLabs.EFCore.Extensions/Internal/LinqPredicateTranslator.cs`
- Test: create `EfParityPredicateGoldenSqlTests.cs` in each Unit.* project; create `EfParityExecutionTests.cs` in each Integration.* project; append counting cases to each provider's existing chunking tests (`ChunkingTests.cs` / `SqliteChunkingTests.cs` / `NpgsqlChunkingTests.cs` as applicable)

**Interfaces:**
- Consumes: Task 1 node shapes; Task 0 matrix rows `json_*`, `in_over_*`, `toupper_contains` (expected SQL transcribed verbatim).
- Produces (in `LinqPredicateTranslator`):
  - `ResolveHelperOperand(Expression expr, entityType, entityParameter) -> (SqlNode Operand, IProperty? Terminal)` implemented as: unwrap Convert (existing unwrap semantics — record whether a cast was present; Task 6 revisits), then general `Translate(expr, ...)` recursion (this is the closure), `Terminal = SqlOperand.TerminalProperty(operand)`. Navigation operands surface `Translate`'s existing navigation-in-Where diagnostic; whole-container operands surface its existing diagnostic. Callers no longer use `TryResolvePredicateProperty` (delete it; its JSON-throw branch is removed).
  - IN value conversion rule: convert each collection value with `ModelBinder.ConvertToProvider(terminal, v)` **only when** the collection element type (unwrapped nullable) equals the terminal property's CLR type (unwrapped); for `SqlJsonValueNode` operands use `ConvertJsonComparisonParameter` under the same type-match condition; otherwise pass values through unconverted (computed result already in result domain, e.g. `Year` ints). On SQLite, when the operand is a JSON node whose terminal CLR type is `TimeOnly`/`TimeSpan` and values are that type, format values with the same EF JSON-writer formatting as `EmitComparisonOperand` (`TryFormatJsonComparisonParameter`) — or, if Task 0 shows EF Sqlite rejects/forms differently, follow the matrix; if neither works, throw `NotSupportedException` naming the shape (Review Focus #2). Implement formatting in the SQLite generator's `EmitIn` value loop, mirroring `EmitComparisonOperand`.
  - `IsNullOrEmpty`/`IsNullOrWhiteSpace` over any operand: `SqlNullCheckNode.ForOperand(operand, isNotNull: false)` OR equality against `""` (for whitespace: `SqlMethodCallNode("TRIM", [operand])` equality, as today).
  - String `Equals`: `SqlBinaryNode(Equal, operand, param)` with param converted under the same type-match rule.
  - `EF.Functions.Like`: `SqlLikeNode(operand, terminal, pattern, Like)`.

- [ ] **Step 1: Write failing golden tests (per provider)**

Cases (from matrix rows, SQL transcribed): `JsonInInt`, `JsonInNegated`, `JsonContains`, `JsonStartsWith`, `JsonEndsWith`, `JsonStringEquals`, `JsonIsNullOrEmpty`, `JsonIsNullOrWhiteSpace`, `JsonEfLike`, `ClosureToUpperContains` (`x.Name.ToUpper().Contains("A")` — direct column control + JSON variant), `ClosureInOverArith` only if Task 3 has landed arithmetic — otherwise defer this case to Task 3. Patterns/params asserted via `Harness.Params`. Error cases: whole-container operand and navigation operand throw their existing named diagnostics.

- [ ] **Step 2: Run to verify failure**

Run unit project for one provider first (Sqlite, fastest local loop): expected FAIL with the current "not supported yet" `NotSupportedException`.

- [ ] **Step 3: Implement `ResolveHelperOperand` and rewire the string/Like/IN branches**

As specified under Interfaces. Preserve: null-pattern guards, custom-comparer rejection, MemoryExtensions unwrapping, `EscapeLike` behavior (pattern escaping stays in translators/generators as today). Negation continues to arrive as `SqlNotNode` and distribute via existing `EmitNot` → `EmitInNegated` over the operand.

- [ ] **Step 4: Add SQLite JSON TimeOnly/TimeSpan IN handling + counting cases**

Golden: `list.Contains(x.Contact.At)` on `TypedJsonCustomer` (SQLite) per matrix; counting: `SlowCountNode` for `Replace(...).Contains(...)` operand and a computed-operand IN exceeding chunk thresholds (assert single-param/OPENJSON or chunked form matches existing large-list rules, params counted including operand params).

- [ ] **Step 5: Add execution tests (CI only) and docs**

`EfParityExecutionTests` in each Integration.* project: seed `Customer` rows (JSON `Contact`) + `TypedJsonCustomer` rows; assert matched counts for JSON IN (incl. negated), JSON Contains/Like, IsNullOrEmpty over JSON (incl. NULL container + missing-key rows). Update `README.md` nested tier text (JSON predicate helpers now supported) and `docs/DESIGN.md` appendix (Phase 1 entry: operand generalization + counting change).

- [ ] **Step 6: Run unit tests both TFMs; commit**

Run all three Unit.* projects, net10.0 + net11.0. Expected PASS; existing goldens unchanged except intentional new files.
Commit: `feat(predicates): support JSON and computed operands in IN/LIKE helpers`

---

### Task 3: Phase 2 — Where Arithmetic, Math, String Transforms, Length, Negate/Coalesce, Concat Fix

**Files:**
- Modify: `LinqPredicateTranslator.cs`
- Modify: `SqliteSqlGenerator.cs`, `NpgsqlSqlGenerator.cs` (`IsStringConcat`/`EmitArithmetic`); `SqlServerSqlGenerator.cs` only if matrix shows a form beyond `+`
- Test: append to `EfParityPredicateGoldenSqlTests.cs` (each Unit.*); append concat SET goldens to existing per-provider computed-set golden files where the churn lands (list them from the test run diff — review each before updating)

**Interfaces:**
- Consumes: Task 2 `Translate` recursion; Task 0 rows `arith_*`, `math_*`, `str_*`, `negate_where`, `coalesce_where`, `concat_*`.
- Produces:
  - Predicate `TranslateBinary`: `Add/Subtract/Multiply/Divide/Modulo` (+Checked variants) → `SqlBinaryNode` arithmetic mirroring SET `TranslateBinary` operator mapping (no converter rewrites beyond existing comparison handling — arithmetic operands are already translated nodes; parameter conversion for arithmetic follows SET's `ConvertedInTree` rule only).
  - Predicate `Translate`: `Negate`/`NegateChecked` → `SqlUnaryNode(Negate, ...)`; `UnaryPlus` → operand; `Coalesce` → `SqlCoalesceNode` (handled in `TranslateBinary` before the references-entity guard, mirroring SET).
  - Predicate `TranslateMethodCall`: Math `Abs/Ceiling/Floor/Round(1|2 args)/Truncate/Min/Max` and string `ToUpper/ToLower/Trim/TrimStart/TrimEnd/Substring/Replace/Concat(static)` → same `SqlMethodCallNode` names/argument handling as `SetExpressionTranslator.TranslateMethodCall` (copy semantics, including Substring +1 and Truncate-as-ROUND(…,0,1)); arguments/objects via predicate `Translate` (closure).
  - Predicate `TranslateMember`: `Length` on `string` (checked before chain extraction, mirroring SET): if `ReferencesEntity(member.Expression)` → `SqlMethodCallNode("LEN", [Translate(member.Expression)])`. Works for direct/flattened/JSON/method operands via recursion.
  - String-concat recognition (SQLite/Npgsql generators): replace direct-child heuristic with recursive `IsStringTyped(node)`: true for string `SqlColumnNode`, string-terminal `SqlJsonValueNode`, string `SqlParameterNode`, string-returning `SqlMethodCallNode` (`UPPER/LOWER/TRIM/LTRIM/RTRIM/SUBSTRING/REPLACE/CONCAT`), nested `Add` binary with `IsStringTyped` either side, `SqlCoalesceNode` with string left. `EmitArithmetic` then emits `||`; JSON string operands wrapped in `COALESCE(<read>, '')` **iff** Task 0 matrix shows EF does so (specify per provider from matrix; SqlServer form likewise from matrix — if SqlServer needs recognition/coalesce too, apply the same helper there). Mechanism (helper vs node flag) is the implementer's call provided goldens pin EF forms.

- [ ] **Step 1: Write failing golden tests**

Where cases per provider: `ArithJsonAdd`, `ArithDirectMul`, `MathAbsDirect`, `MathAbsJsonDecimal` (SQLite: expected `ABS()` per retained divergence), `MathMinMax`, `StringToUpperWhere`, `StringTrimWhere`, `StringLengthDirect`, `StringLengthJson`, `NegateWhere`, `CoalesceWhere`, `ClosureInOverArith` (deferred from Task 2). (`ClosureInOverYear` is written in Task 5.)
Concat cases (Where + SET): `ConcatJsonParam`, `ConcatMethodParam` (`x.Name.Trim() + "a"`), `ConcatNested` (`x.Name + x.Key1 + "a"`), `ConcatColumnColumn` — in both contexts, per provider, SQL from matrix.

- [ ] **Step 2: Run to verify failure** (one Unit.* project; expect current not-supported throws and, for SET concat, wrong `+` in generated SQL)

- [ ] **Step 3: Implement predicate branches** per Interfaces (mirror SET semantics exactly; keep SET translator untouched except generator concat fix).

- [ ] **Step 4: Implement recursive concat recognition + probed coalesce**

Run full unit suites; for every pre-existing golden that changes, confirm from the matrix that EF's form is the new SQL (SET concat over JSON/method/nested on SQLite/Npgsql expect churn; anything else changing is a bug — stop).

- [ ] **Step 5: Execution tests + docs**

Integration (CI): Where arithmetic/Math/Length filtering counts per provider; SET concat over JSON string column value assertions (SQLite/Npgsql result strings, not numeric coercion). README: Where subset now supported (list), `Math.Abs(decimal)` SQLite divergence note, concat fix note. DESIGN appendix Phase 2 entry.

- [ ] **Step 6: Run unit tests both TFMs; commit**

Commit: `feat(predicates): arithmetic, Math, string transforms, Length, concat in Where (+ SET concat fix)`

---

### Task 4: Phase 3 — SET Boolean String Predicates + Any-Bool-Root Wrapping

**Files:**
- Modify: `SqlNodes.cs` (`SqlBoolValueNode`)
- Modify: `SetExpressionTranslator.cs`
- Modify: three generators (`SqlBoolValueNode` emission + counting cases)
- Modify: `LargeListHelper.cs` (`SlowCountNode` case)
- Test: create `EfParityBoolGoldenSqlTests.cs` in each Unit.*; append integration cases to `EfParityExecutionTests.cs` files

**Interfaces:**
- Consumes: Task 0 ExecuteUpdate rows `set_bool_*` (forms transcribed verbatim).
- Produces:
  - `SqlBoolValueNode(SqlNode inner)` — "boolean used as a value". Counting: recurse `inner` in all walks.
  - Emission per generator **exactly as matrix ExecuteUpdate rows** (expected: SqlServer `CASE WHEN <inner> THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END`; SQLite/Npgsql bare `<inner>` — transcribe, do not assume).
  - `SetExpressionTranslator`: string `Contains/StartsWith/EndsWith` → `SqlLikeNode(Translate(Object), terminal, pattern, kind)` (pattern evaluation/escaping identical to predicate translator); `Equals` → `SqlBinaryNode(Equal, Translate(Object), convertedParam)` under Task 2's type-match conversion rule. `IsNullOrEmpty` in SET is **out of scope** (existing throw).
  - Wrapping rule (root only): in the public `Translate` entry, after `TranslateNode`, wrap the result in `SqlBoolValueNode` when the root node type is one of `SqlLikeNode`, `SqlBinaryNode` with comparison/logical operator, `SqlNotNode`, `SqlBooleanNode`, or bool-terminal `SqlJsonValueNode`. Nested occurrences (ternary tests, `&&` operands) are **not** wrapped. JSON per-path patch assignments must not be wrapped: find the `SetExpressionTranslator.Translate` call sites from `ModelBinder` (Step 3 inspection), and if the JSON patch path goes through the same entry, add an internal entry variant used only by column assignments for wrapping (mechanism is implementer's call; golden must pin an unchanged JSON bool patch).

- [ ] **Step 1: Failing goldens** — ternary Contains (int target), bare bool Contains, bare bool comparison root, bare `!` root, bare `&&` root, JSON-bool SET ternary; per provider, SQL from matrix. Plus regression golden: JSON bool per-path patch (`Set(x => x.Contact.Vip, true)`-style on `JsonEnumCustomer`) byte-identical to today.

- [ ] **Step 2: Run to verify failure** (expect current "Method 'String.Contains' is not supported in computed SET expressions").

- [ ] **Step 3: Implement node, translator cases, root wrapping, JSON-patch bypass** (call-site inspection first: search `SetExpressionTranslator.Translate` in `ModelBinder.cs`).

- [ ] **Step 4: Execution + docs** — CI: bool column updates via bare Contains/comparison roots per provider; ternary int target. README SET bool predicates; DESIGN appendix Phase 3 entry (incl. ExecuteUpdate probe method).

- [ ] **Step 5: Unit suites both TFMs; commit** — `feat(computed-set): boolean string predicates and bool-root value wrapping`

---

### Task 5: Phase 4 — DateTime/TimeOnly Member Parts

**Files:**
- Modify: `SqlNodes.cs` (`SqlDatePartNode`, `SqlDatePart`)
- Modify: `LinqPredicateTranslator.cs`, `SetExpressionTranslator.cs` (part interception)
- Modify: `EntityMemberResolver.cs` (mid-chain diagnostic)
- Modify: three generators (emission + counting), `LargeListHelper.cs`
- Modify (only if Step 1 check requires): `tests/NSLabs.EFCore.Extensions.Tests.Common/TestModel.cs` (additive `CalendarEntry { Id, DateOnly Day, TimeOnly At, DateTimeOffset Stamp }` + `DbSet` + mapping), provider fixtures' schema creation if hardcoded
- Test: create `EfParityDatePartGoldenSqlTests.cs` in each Unit.*; update `FlattenedNestedMidChainScalarTests.cs` expectations; append integration cases

**Interfaces:**
- Consumes: Task 0 `datepart_*`/`timespan_*` rows — only (part × provider) cells EF translates are implemented; all other cells throw.
- Produces:
  - `enum SqlDatePart { Year, Month, Day, Hour, Minute, Second, Date, TimeOfDay }`; `SqlDatePartNode(SqlDatePart part, SqlNode inner)`. Counting recurses `Inner`.
  - Detection (both translators, in `TranslateMember`, before chain extraction, after the existing string-`Length` check in SET): member is a property whose declaring type is `DateTime`/`DateTimeOffset`/`DateOnly`/`TimeOnly` and whose name maps to a `SqlDatePart`, **and** the member's expression references the entity → `inner = Translate(member.Expression)` (recursion yields column/flattened/JSON/navigation(SET) operand) → wrap. This automatically supports compositions (`IN` over `Year`, arithmetic over parts) via closure. Predicate navigation operands keep the existing navigation-in-Where diagnostic (surfaced by the recursive `Translate`).
  - `TimeSpan` part members (declaring type `TimeSpan`, e.g. `TotalMinutes`, `Days`): throw `NotSupportedException` naming the member and that EF does not translate `TimeSpan` parts — in both translators, before chain extraction.
  - Diagnostic fix in `EntityMemberResolver.ResolveChain`: mid-chain `ScalarColumn`/`JsonScalar` throws now name the scalar and offending member, e.g. `Property 'Item.CreatedAt' is a scalar; member 'Year' cannot be used here…` — final wording implementer's choice within tests they update; must not contain "not part of the EF model" for mapped scalars. Genuinely unmapped members keep the existing message.
  - Emission per generator transcribed from matrix cells (part × provider): whatever forms EF uses (`DATEPART`/`EXTRACT`/`strftime`/`date()`/`time()`/cast forms). A cell EF rejects → generator throws `NotSupportedException` naming part+provider (translator may still build the node; generator rejection is the enforcement point, mirroring LEAST compat-level precedent). `DateTime.Date`/`TimeOfDay` parameter binding follows matrix rows.

- [ ] **Step 1: Model/fixture check** — confirm whether `CalendarEntry` (additive, Interfaces) is needed for direct `DateOnly`/`TimeOnly`/`DateTimeOffset` golden cells and whether fixtures create schema from the model (`EnsureCreated`/migrations-style helper) or hardcoded DDL. Record outcome in the commit/PR. If hardcoded DDL exists in a fixture, add the equivalent table there.

- [ ] **Step 2: Failing goldens + diagnostics tests** — per translated matrix cell: direct `CreatedAt.Year/Month/Day/Date/TimeOfDay` (Item), flattened `Profile.VerifiedAt.Hour`, JSON `Contact.Created.Year` (TypedJsonCustomer), JSON `Contact.At.Hour` (TimeOnly), `IN` over `CreatedAt.Year`, SET ternary over a part, SET navigation-terminal part (cover via existing navigation test model if a navigation date column exists; otherwise JSON/flattened and note it). Diagnostics: `TimeSpan.TotalMinutes`, invalid part on a mapped scalar (e.g. a string scalar with a non-translated member → accurate message, never "not part of the EF model" for a mapped scalar).

- [ ] **Step 3: Run to verify failure** (expect "not part of the EF model" today).

- [ ] **Step 4: Implement node, interception, diagnostic, emissions** per Interfaces; update mid-chain test expectations deliberately (review each changed message).

- [ ] **Step 5: Execution + docs** — CI: Where `Year ==` filtering, `Date` equality vs midnight parameter, JSON TimeOnly `Hour` filtering. README date/time parts supported (per provider as probed); DESIGN appendix Phase 4 entry with the implemented matrix summary.

- [ ] **Step 6: Unit suites both TFMs; commit** — `feat: DateTime/TimeOnly member parts in Where and computed SET`

---

### Task 6: Phase 5 — Convert Cast Node (Parity Everywhere)

**Files:**
- Modify: `SqlNodes.cs` (`SqlCastNode`, `SqlOperand.TerminalProperty` cast case)
- Modify: `LinqPredicateTranslator.cs` (`TranslateConverted`), `SetExpressionTranslator.cs` (`TranslateUnary` Convert)
- Modify: three generators (cast emission + counting; static CLR→store-type maps), `LargeListHelper.cs`
- Test: create `EfParityCastGoldenSqlTests.cs` in each Unit.*; update existing goldens that churn (direct-column casts) — review diff-by-diff against matrix

**Interfaces:**
- Consumes: Task 0 `cast_*` rows: per-provider store-type spellings, no-op-cast rule, cast-comparison parameter binding, ConvertChecked behavior.
- Produces:
  - `SqlCastNode(Type targetType, SqlNode inner)`; `targetType` = unwrapped non-nullable CLR target from the `Convert`/`ConvertChecked` node (`TypeAs` unchanged/pass-through as today).
  - Translator rule: for an entity-referencing operand, `inner = Translate(operand)`; wrap in `SqlCastNode` **unless** the matrix no-op rule applies (e.g. target equals inner terminal CLR type and EF probed no cast). Non-entity operands keep today's evaluate-as-parameter path. The direct-root `ConvertedInTree` special case is removed as the emission mechanism (parameter-direction semantics preserved via the rule below).
  - Comparison conversion under cast: existing converter branches pattern-match bare `SqlColumnNode`/`SqlJsonValueNode`. New rule: unwrap `SqlCastNode` (and navigation, as today) to the terminal for `ConvertToProvider`/`ConvertJsonComparisonParameter` decisions, keyed on whether the comparison parameter's CLR type (unwrapped) matches the **cast target** type — the exact rule finalized from matrix cast-comparison rows in Step 1. Emission keeps the cast node.
  - Generator maps (static dictionaries, probed pairs only): SqlServer (`CAST(x AS float)`-family spellings), Npgsql (`CAST(x AS double precision)`-family), SQLite (`CAST(x AS REAL)`-family affinity spellings). Unprobed target type on a provider → `NotSupportedException` naming type+provider. `String`/`bool` targets only if probed.

- [ ] **Step 1: Finalize cast rules from matrix** — target-type table per provider, no-op rule, comparison-parameter rule, checked-conversion form. Write them into the PR/task notes before coding (checkable: table exists in commit message or DESIGN appendix draft).

- [ ] **Step 2: Failing goldens** — motivating case `(double)x.Details.Zone / x.Key2` per provider; direct `(double)x.Key2` in comparison and in division; JSON `(double)x.Contact.ZipCode`; navigation `(int)x.Order.Amount` (existing README example — expect churn); `Math.Min/Max` over cast operand if probed; no-op cast cell golden (unchanged SQL).

- [ ] **Step 3: Run to verify failure** (expect generated SQL missing CAST today).

- [ ] **Step 4: Implement node, translator wrapping, converter unwrapping, generator maps.** Run unit suites; review **every** golden diff against Step 1's table (direct-column cast churn expected and called out; any other churn is a bug).

- [ ] **Step 5: Execution + docs** — CI: division-result assertions that fail under integer truncation (e.g. Zone/Key2 fractional result), JSON cast filtering. README: casts honored (remove any contrary note); DESIGN appendix Phase 5 entry incl. user-visible semantics change.

- [ ] **Step 6: Unit suites both TFMs; commit** — `feat: emit Convert casts for all operand kinds (EF parity)`

---

### Task 7: Cross-phase Verification + PRs (per phase, repeat Steps 2–3)

**Files:** none new (verification + GitHub only)

- [ ] **Step 1: Local verification (unit only)** — `dotnet build NSLabs.EFCore.Extensions.slnx -c Release`, then `dotnet test` for the three `Unit.*` projects on net10.0 and net11.0. Expected: all pass. **Do not run Integration.* projects locally.**

- [ ] **Step 2: Push + open PR per phase** — branch `feat/ef-parity-gaps`, one PR per phase task (Tasks 2–6), description calling out: EF probe rows implemented, golden churn (if any), divergences. No private-tracker references. PR triggers `build.yml` (both TFMs, unit + integration via Testcontainers on the runner).

- [ ] **Step 3: CI gate** — all checks green on the PR (build/test net10.0 + net11.0, pack job). Integration failures are investigated from CI logs only; fix, push, re-run via CI. Merge per phase before starting the next phase's PR (Tasks are ordered; Task 2's node shapes are consumed by all later phases).

---