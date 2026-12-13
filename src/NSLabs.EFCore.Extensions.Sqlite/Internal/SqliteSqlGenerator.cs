using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace NSLabs.EFCore.Extensions.Internal;

internal static class SqliteSqlGenerator
{
    internal const int MaxParametersPerCommand = 999;

    // Large-IN mark (docs/DESIGN.md "Large IN lists"): lists above this many non-null
    // values use the single-param json_each path. Internal const in v1; no public option.
    internal const int LargeListThreshold = 50;

    public static IReadOnlyList<SqlChunkPlan> Generate(IReadOnlyList<BoundOperation> operations, int maxParametersPerCommand)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParametersPerCommand, 1);

        // SAFETY S8: clamp to SQLite limit; caller may pass 2000 default
        var effectiveLimit = Math.Min(maxParametersPerCommand, MaxParametersPerCommand);

        // SAFETY S2: presizing never changes order
        var chunks = new List<SqlChunkPlan>(Math.Max(operations.Count, 4));

        foreach (var operation in operations)
        {
            if (operation.Kind == BulkOperationKind.Upsert)
            {
                ExpandUpsert(operation, chunks, effectiveLimit);
                continue;
            }

            // Fast-aware cost: large IN lists collapse to 1 param before the budget check,
            // which is what makes the 999 clamp harmless for large lists.
            var opOverBudget = LargeListHelper.SlowOpTotal(operation) > effectiveLimit;
            var cost = CountDecidedTotal(operation, opOverBudget);
            if (cost > effectiveLimit)
            {
                throw new InvalidOperationException(
                    $"Operation #{operation.GlobalIndex} requires {cost} parameters which exceeds MaxParametersPerCommand={effectiveLimit} for SQLite (SQLITE_MAX_VARIABLE_NUMBER=999). Increase the limit if your SQLite build allows more, or split the operation.");
            }

            chunks.Add(BuildStatementChunk(operation, opOverBudget));
        }

        return chunks;
    }

    private static void ExpandUpsert(
        BoundOperation operation,
        List<SqlChunkPlan> chunks,
        int effectiveLimit)
    {
        if (operation.UpsertSpec is not { } spec)
            throw new InvalidOperationException($"Upsert operation #{operation.GlobalIndex} was not bound to an upsert spec.");

        if (spec.Rows.Count == 0)
        {
            // Zero-row upsert: emit a no-op chunk that still contributes 0 rowcount
            chunks.Add(BuildZeroRowUpsertChunk(operation));
            return;
        }

        var perRowCost = spec.InsertColumns.Count;

        // Fast-aware guard cost (§4.1): the guard's IN nodes decide against the
        // worst-case single-row unit total, so a large-IN guard collapses to 1 param here.
        var guardOverBudget =
            LargeListHelper.SlowGuardUnitTotal(spec.Guard, operation.Assignments, perRowCost) > effectiveLimit;

        // EF Core pattern: manual loop vs LINQ Sum
        var fixedCost = CountDecidedNode(spec.Guard, guardOverBudget);
        for (var i = 0; i < operation.Assignments.Count; i++)
        {
            var assignment = operation.Assignments[i];
            fixedCost += assignment.ValueExpression is not null ? CountDecidedNode(assignment.ValueExpression, guardOverBudget) : 1;
        }

        if (fixedCost + perRowCost > effectiveLimit)
        {
            throw new InvalidOperationException(
                $"Operation #{operation.GlobalIndex} requires {fixedCost + perRowCost} parameters for a single upsert row which exceeds MaxParametersPerCommand={effectiveLimit}. Increase the limit or split the operation.");
        }

        var startRow = 0;
        while (startRow < spec.Rows.Count)
        {
            var capacity = (effectiveLimit - fixedCost) / perRowCost;
            if (capacity <= 0) capacity = 1;
            var rowCount = Math.Min(spec.Rows.Count - startRow, capacity);
            chunks.Add(BuildUpsertChunk(operation, startRow, rowCount, guardOverBudget));
            startRow += rowCount;
        }
    }

    private static SqlChunkPlan BuildStatementChunk(BoundOperation operation, bool opOverBudget)
    {
        var emitter = new ParameterEmitter(CountDecidedTotal(operation, opOverBudget) + 2);
        emitter.BeginOperation(opOverBudget, guardOverBudget: false);
        var sb = StringBuilderCache.Acquire(180);
        try
        {
            EmitStatement(emitter, sb, operation);
            sb.Append(';');
            var plan = new SqlChunkPlan
            {
                CommandText = StringBuilderCache.GetStringAndRelease(sb),
                Parameters = emitter.Parameters,
                OperationIndices = [operation.GlobalIndex]
            };
            return plan;
        }
        catch
        {
            StringBuilderCache.Release(sb);
            throw;
        }
    }

    private static SqlChunkPlan BuildUpsertChunk(BoundOperation operation, int startRow, int rowCount, bool guardOverBudget)
    {
        var spec = operation.UpsertSpec!;
        // Estimate params: perRow*rowCount + fixed
        var estimated = spec.InsertColumns.Count * rowCount + 4;
        var emitter = new ParameterEmitter(estimated);
        emitter.BeginOperation(guardOverBudget, guardOverBudget);
        var sb = StringBuilderCache.Acquire(256 + rowCount * 32);
        try
        {
            EmitInsertOnConflict(emitter, sb, operation, startRow, rowCount);
            sb.Append(';');
            var plan = new SqlChunkPlan
            {
                CommandText = StringBuilderCache.GetStringAndRelease(sb),
                Parameters = emitter.Parameters,
                OperationIndices = [operation.GlobalIndex]
            };
            return plan;
        }
        catch
        {
            StringBuilderCache.Release(sb);
            throw;
        }
    }

    private static SqlChunkPlan BuildZeroRowUpsertChunk(BoundOperation operation)
    {
        // No SQL to execute; executor will treat as 0 affected.
        var plan = new SqlChunkPlan
        {
            CommandText = "-- zero-row upsert no-op",
            Parameters = [],
            OperationIndices = [operation.GlobalIndex]
        };
        return plan;
    }

    private static void EmitStatement(ParameterEmitter emitter, StringBuilder sql, BoundOperation operation)
    {
        var table = QuoteTable(operation.EntityType);

        // Plain UPDATE/DELETE correlate navigation subqueries to the (unaliased) target table.
        emitter.OuterTable = table;

        switch (operation.Kind)
        {
            case BulkOperationKind.Update:
                if (operation.Assignments.Count == 0)
                    throw new InvalidOperationException($"Update operation #{operation.GlobalIndex} has no assignments.");
                sql.Append("UPDATE ").Append(table).Append(" SET ");
                EmitAssignments(emitter, sql, operation.Assignments, operation.EntityType, alias: null);
                break;

            case BulkOperationKind.Delete:
                sql.Append("DELETE FROM ").Append(table);
                break;

            default:
                throw new NotSupportedException($"Operation kind '{operation.Kind}' cannot be emitted as a simple statement.");
        }

        sql.Append(" WHERE ");
        EmitPredicate(emitter, sql, operation);
    }

    private static void EmitInsertOnConflict(ParameterEmitter emitter, StringBuilder sql, BoundOperation operation, int startRow, int rowCount)
    {
        var spec = operation.UpsertSpec!;
        var entityType = operation.EntityType;
        var table = QuoteTable(entityType);

        sql.Append("INSERT INTO ").Append(table).Append(" (");
        for (var i = 0; i < spec.InsertColumns.Count; i++)
        {
            if (i > 0) sql.Append(", ");
            sql.Append(Quote(ModelBinder.GetColumnName(spec.InsertColumns[i], entityType)));
        }
        sql.Append(") VALUES ");

        for (var r = 0; r < rowCount; r++)
        {
            if (r > 0) sql.Append(", ");
            sql.Append('(');
            var row = spec.Rows[startRow + r];
            for (var c = 0; c < row.InsertValues.Count; c++)
            {
                if (c > 0) sql.Append(", ");
                emitter.EmitValue(sql, row.InsertValues[c].Value);
            }
            sql.Append(')');
        }

        sql.Append(" ON CONFLICT (");
        for (var i = 0; i < spec.ConflictProperties.Count; i++)
        {
            if (i > 0) sql.Append(", ");
            sql.Append(Quote(ModelBinder.GetColumnName(spec.ConflictProperties[i], entityType)));
        }
        sql.Append(") DO ");

        var hasMatchedUpdatePayload = operation.Assignments.Count > 0 || spec.UpdateColumns.Count > 0;
        if (!hasMatchedUpdatePayload)
        {
            sql.Append("NOTHING");
            return;
        }

        sql.Append("UPDATE SET ");

        // SQLite upsert has no target alias (its matched-update path is the bare-column
        // style pinned by SqliteUpsertGoldenSqlTests); the correlated outer qualifier for
        // navigation subqueries is the bare quoted target table name, like plain UPDATE.
        emitter.OuterTable = table;

        if (operation.Assignments.Count > 0)
        {
            EmitAssignments(emitter, sql, operation.Assignments, entityType, alias: null);
        }
        else
        {
            for (var i = 0; i < spec.UpdateColumns.Count; i++)
            {
                if (i > 0) sql.Append(", ");
                var col = Quote(ModelBinder.GetColumnName(spec.UpdateColumns[i], entityType));
                sql.Append(col).Append(" = excluded.").Append(col);
            }
        }

        if (spec.Guard is { } guard)
        {
            sql.Append(" WHERE ");
            emitter.EmitGuard(sql, guard, entityType);
        }
    }

    // Tier 3 JSON writes (Task 7 mirror): per-path assignments on one container fold into
    // a single nested json_set chain at the FIRST path-Set's position, in user call order
    // (inner = first Set): json_set(json_set("Contact", '$.City', @p0), '$.ZipCode', @p1).
    // Whole-container writes are ordinary column assignments whose value is the bind-time
    // serialized document string. Provider difference vs SQL Server's JSON_MODIFY tier
    // (Task 11 docs): a SQL NULL patch value makes json_set store a JSON null at the path
    // instead of removing the member. Emission consumes one parameter per path value -
    // the planners already count each path assignment as 1, so budgets and @pK agree.
    private static void EmitAssignments(
        ParameterEmitter emitter,
        StringBuilder sql,
        IReadOnlyList<BoundAssignment> assignments,
        IEntityType entityType,
        string? alias)
    {
        var emittedAny = false;
        HashSet<string>? foldedContainers = null;

        for (var i = 0; i < assignments.Count; i++)
        {
            var assignment = assignments[i];
            if (assignment.JsonPatchPath is not null)
            {
                foldedContainers ??= new HashSet<string>(StringComparer.Ordinal);
                if (!foldedContainers.Add(assignment.ContainerColumnName!))
                {
                    // This container was already folded at its first path-Set's position.
                    continue;
                }
            }

            if (emittedAny)
            {
                sql.Append(", ");
            }

            emittedAny = true;

            if (assignment.JsonPatchPath is not null)
            {
                // The folded patch chain is the NEW VALUE of the container column,
                // positioned here at the first path-Set's place in the SET list.
                sql.Append(Quote(assignment.ContainerColumnName!)).Append(" = ");
                EmitJsonPatchChain(emitter, sql, assignments, assignment.ContainerColumnName!, entityType, alias);
                continue;
            }

            // Whole-container writes address the container column by name; there is no IProperty.
            var column = assignment.ContainerColumnName is not null
                ? Quote(assignment.ContainerColumnName)
                : Quote(ModelBinder.GetColumnName(assignment.Property!, entityType));
            sql.Append(column).Append(" = ");

            if (assignment.ValueExpression is not null)
            {
                emitter.Emit(sql, assignment.ValueExpression, entityType, alias);
            }
            else
            {
                emitter.EmitValue(sql, assignment.Value);
            }
        }
    }

    private static void EmitJsonPatchChain(
        ParameterEmitter emitter,
        StringBuilder sql,
        IReadOnlyList<BoundAssignment> assignments,
        string containerColumnName,
        IEntityType entityType,
        string? alias)
    {
        var patchCount = 0;
        for (var i = 0; i < assignments.Count; i++)
        {
            if (assignments[i].JsonPatchPath is not null && assignments[i].ContainerColumnName == containerColumnName)
            {
                patchCount++;
            }
        }

        // One json_set wrapper per patch; the (alias-qualified) container column is the
        // innermost expression, so the FIRST Set lands innermost; mirroring the SQL
        // Server JSON_MODIFY tier's nesting semantics exactly.
        for (var i = 0; i < patchCount; i++)
        {
            sql.Append("json_set(");
        }

        ParameterEmitter.AppendAlias(sql, alias);
        sql.Append(Quote(containerColumnName));

        for (var i = 0; i < assignments.Count; i++)
        {
            var assignment = assignments[i];
            if (assignment.JsonPatchPath is null || assignment.ContainerColumnName != containerColumnName)
            {
                continue;
            }

            sql.Append(", '");
            ParameterEmitter.AppendJsonPathLiteral(sql, assignment.JsonPatchPath);
            sql.Append("', ");
            EmitJsonPatchValue(emitter, sql, assignment, entityType, alias);

            sql.Append(')');
        }
    }

    // Per-path patch values go through json_set, which stores a parameter's SQL value
    // as-is: the Microsoft.Data.Sqlite binder turns bool into INTEGER 1/0 (a JSON number
    // EF cannot materialize back as bool) and TimeOnly/TimeSpan into binder text that
    // differs from EF's JSON writer format (so the library's own Where would not match
    // the patched document). For those shapes - constant patches and computed patches
    // whose value is a single captured parameter - the value is replaced by its EF JSON
    // writer token wrapped in json(), storing exactly what a whole-document write stores.
    // ulong values above long.MaxValue cannot be represented exactly (the binder wraps
    // them to negative; SQLite JSON numbers are signed 64-bit or REAL), so they fail
    // loudly. SQL-sourced computed values (columns, json_extract) for the token shapes
    // also fail loudly instead of silently storing the wrong JSON type/format.
    private static void EmitJsonPatchValue(
        ParameterEmitter emitter,
        StringBuilder sql,
        BoundAssignment assignment,
        IEntityType entityType,
        string? alias)
    {
        var property = assignment.Property;
        if (assignment.ValueExpression is { } expression)
        {
            if (expression is SqlParameterNode parameter)
            {
                EmitJsonPatchParameter(emitter, sql, assignment, parameter.Value);
                return;
            }

            if (property is not null && PatchValueNeedsEfToken(property))
            {
                throw new NotSupportedException(
                    $"Computed JSON path patch for '{property.Name}' ({assignment.JsonPatchPath}) is not supported on SQLite: " +
                    "a SQL-sourced bool/TimeOnly/TimeSpan value carries SQLite's storage format (1/0 or binder text), " +
                    "not EF's JSON format, and patching it would store the wrong JSON value. Use a constant value instead.");
            }

            emitter.Emit(sql, expression, entityType, alias);
            return;
        }

        EmitJsonPatchParameter(emitter, sql, assignment, assignment.Value);
    }

    private static void EmitJsonPatchParameter(
        ParameterEmitter emitter,
        StringBuilder sql,
        BoundAssignment assignment,
        object? value)
    {
        var property = assignment.Property;
        if (property is not null && value is not null)
        {
            if (value is ulong big && big > (ulong)long.MaxValue)
            {
                throw new NotSupportedException(
                    $"JSON path patch for '{property.Name}' ({assignment.JsonPatchPath}) on SQLite cannot store the ulong value {big}: " +
                    $"SQLite integers are signed 64-bit and JSON numbers above {long.MaxValue} cannot be represented exactly, " +
                    "so patching it would corrupt the document. Clamp the value or write the whole document instead.");
            }

            if (PatchValueNeedsEfToken(property) && TryGetEfJsonToken(property, value, out var token))
            {
                sql.Append("json(");
                emitter.EmitValue(sql, token);
                sql.Append(')');
                return;
            }
        }

        emitter.EmitValue(sql, value);
    }

    private static bool PatchValueNeedsEfToken(IProperty property)
    {
        var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        return clrType == typeof(bool) || clrType == typeof(TimeOnly) || clrType == typeof(TimeSpan);
    }

    // EF JSON writer token for a value, verbatim (quotes kept). Shared by the JSON
    // comparison formatter (which dequotes string tokens) and per-path patch emission
    // (which wraps the token in json()). Converter-mapped values keep the provider
    // value: their SQL storage already matches the JSON token the converter produces.
    private static bool TryGetEfJsonToken(IProperty property, object? value, out string token)
    {
        token = "";
        if (value is null)
        {
            return false;
        }

        var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        if (clrType != value.GetType()
            || property.GetValueConverter() is not null
            || property.GetRelationalTypeMapping()?.Converter is not null)
        {
            return false;
        }

        var readerWriter = property.GetRelationalTypeMapping()?.JsonValueReaderWriter;
        if (readerWriter is null)
        {
            return false;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            readerWriter.ToJson(writer, value);
            writer.Flush();
        }

        token = Encoding.UTF8.GetString(buffer.WrittenSpan);
        return true;
    }

    private static void EmitPredicate(ParameterEmitter emitter, StringBuilder sql, BoundOperation operation)
    {
        if (operation.PredicateParts.Count == 0)
            throw new InvalidOperationException($"Operation #{operation.GlobalIndex} on '{operation.EntityType.DisplayName()}' has no predicate; refusing to emit unbounded DML.");

        if (operation.PredicateParts.Count == 1)
        {
            emitter.Emit(sql, operation.PredicateParts[0], operation.EntityType);
            return;
        }

        for (var i = 0; i < operation.PredicateParts.Count; i++)
        {
            if (i > 0) sql.Append(" AND ");
            emitter.Emit(sql, operation.PredicateParts[i], operation.EntityType);
        }
    }

    // Fast-aware total: IN nodes cost 1 on the fast path, nonNullCount otherwise
    // (shared LargeListHelper rule; same pure rule the emitter uses, so plans and params agree).
    private static int CountDecidedTotal(BoundOperation operation, bool opOverBudget)
    {
        var count = 0;
        for (var i = 0; i < operation.Assignments.Count; i++)
        {
            var assignment = operation.Assignments[i];
            count += assignment.ValueExpression is not null ? CountDecidedNode(assignment.ValueExpression, opOverBudget) : 1;
        }
        foreach (var part in operation.PredicateParts)
            count += CountDecidedNode(part, opOverBudget);
        return count;
    }

    private static int CountDecidedNode(SqlNode? node, bool opOverBudget) => node switch
    {
        null => 0,
        SqlParameterNode => 1,
        SqlBinaryNode binary => CountDecidedNode(binary.Left, opOverBudget) + CountDecidedNode(binary.Right, opOverBudget),
        SqlNotNode not => not.Inner is SqlInNode inNot ? CountInDecided(inNot, negated: true, opOverBudget) : CountDecidedNode(not.Inner, opOverBudget),
        SqlUnaryNode unary => CountDecidedNode(unary.Inner, opOverBudget),
        SqlConditionalNode cond => CountDecidedNode(cond.Test, opOverBudget) + CountDecidedNode(cond.IfTrue, opOverBudget) + CountDecidedNode(cond.IfFalse, opOverBudget),
        SqlCoalesceNode co => CountDecidedNode(co.Left, opOverBudget) + CountDecidedNode(co.Right, opOverBudget),
        SqlBoolValueNode boolValue => CountDecidedNode(boolValue.Inner, opOverBudget),
        SqlDatePartNode datePart => CountDecidedNode(datePart.Inner, opOverBudget),
        SqlCastNode cast => CountDecidedNode(cast.Inner, opOverBudget),
        SqlMethodCallNode method => CountDecidedMethodArgs(method, opOverBudget),
        SqlColumnNode => 0,
        SqlBooleanNode => 0,
        SqlNullCheckNode nullCheck => nullCheck.Operand is not null ? CountDecidedNode(nullCheck.Operand, opOverBudget) : 0,
        SqlLikeNode like => CountDecidedNode(like.Operand, opOverBudget) + 1,
        SqlInNode inNode => CountInDecided(inNode, negated: false, opOverBudget),
        SqlIsEmptyNode => 0,
        // Same recursion semantics as the other providers' counting walks: navigation
        // subqueries contribute whatever their inner expression costs (0 today).
        SqlNavigationNode navigation => CountDecidedNode(navigation.Inner, opOverBudget),
        SqlJsonValueNode => 0,
        // Contract (fix round 1): every node type reachable from SET-RHS translation must
        // be enumerated above with the same recursion semantics as LargeListHelper.SlowCountNode,
        // so planning and emission can never silently disagree. (SQL emission for navigation
        // nodes lands with the Tier 7 mirror; counting already agrees across providers.)
        _ => throw new NotSupportedException($"Node '{node.GetType().Name}' is not handled by CountDecidedNode.")
    };

    private static int CountInDecided(SqlInNode node, bool negated, bool opOverBudget)
    {
        var operandCost = CountDecidedNode(node.Operand, opOverBudget);
        return LargeListHelper.DecidedInCost(node, LargeListThreshold, opOverBudget)
            + operandCost * (LargeListHelper.InExpansionFires(node, negated) ? 2 : 1);
    }

    private static int CountDecidedMethodArgs(SqlMethodCallNode method, bool opOverBudget)
    {
        var sum = 0;
        for (var i = 0; i < method.Args.Count; i++) sum += CountDecidedNode(method.Args[i], opOverBudget);
        return sum;
    }

    internal static string Quote(string identifier)
    {
        // SAFETY S6: sqlite quoting with ""
        if (identifier.IndexOf('"') < 0)
            return "\"" + identifier + "\"";
        return "\"" + identifier.Replace("\"", "\"\"") + "\"";
    }

    internal static string QuoteTable(IEntityType entityType)
    {
        var raw = ModelBinder.GetTableName(entityType);
        // Split on '.' for schema.table if present
        var parts = raw.Split('.');
        if (parts.Length == 1) return Quote(raw);
        var sb = new StringBuilder(raw.Length + 4);
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append('.');
            sb.Append(Quote(parts[i]));
        }
        return sb.ToString();
    }

    private sealed class ParameterEmitter
    {
        private readonly List<SqlParam> _parameters;
        public IReadOnlyList<SqlParam> Parameters => _parameters;
        private int Counter { get; set; }

        // Per-operation IN decision flags (set by BeginOperation per emitted op).
        // _inGuard selects the guard-unit flag while an upsert guard is emitting.
        private bool _opOverBudget;

        private bool _guardOverBudget;

        private bool _inGuard;

        public ParameterEmitter(int capacity = 8) => _parameters = new List<SqlParam>(capacity);

        // Quoted outer qualifier ("Items") for the outermost reference-navigation
        // subquery of the statement currently being emitted. Set per statement
        // (EmitStatement / EmitInsertOnConflict); SQLite has no target alias, so both
        // statement shapes correlate to the bare quoted target table name.
        public string OuterTable
        {
            get => _outerTable;
            set => _outerTable = value;
        }

        private string _outerTable = "";

        // Reference-navigation subquery counter: reset per statement so the n{k} aliases
        // are deterministic (n0, n1, ... in emission order, depth-first).
        private int _navCounter;

        public void BeginOperation(bool opOverBudget, bool guardOverBudget)
        {
            _opOverBudget = opOverBudget;
            _guardOverBudget = guardOverBudget;
            _inGuard = false;
            _navCounter = 0;
        }

        public void EmitGuard(StringBuilder sql, SqlNode node, IEntityType entityType)
        {
            _inGuard = true;
            try
            {
                Emit(sql, node, entityType);
            }
            finally
            {
                _inGuard = false;
            }
        }

        // P4: direct emission; every branch appends into the chunk's StringBuilder instead of
        // building an intermediate expression string. Emission order is unchanged, so parameter
        // numbering (@p0, @p1, ...) and generated SQL stay byte-identical.
        public void Emit(StringBuilder sql, SqlNode node, IEntityType entityType, string? alias = null)
        {
            switch (node)
            {
                case SqlColumnNode column:
                    AppendAlias(sql, alias);
                    sql.Append(Quote(ModelBinder.GetColumnName(column.Property, entityType)));
                    break;

                case SqlBooleanNode boolean:
                    AppendAlias(sql, alias);
                    sql.Append(Quote(ModelBinder.GetColumnName(boolean.Property, entityType))).Append(" = 1");
                    break;

                case SqlParameterNode parameter:
                    EmitValue(sql, parameter.Value);
                    break;

                case SqlNullCheckNode { JsonValue: { } jsonNull } nullCheck:
                    // IS [NOT] NULL over a JSON read: the null test applies to the read
                    // expression, not to a column (SQLite JSON paths and NULL containers
                    // both read NULL through json_extract).
                    EmitJsonScalar(sql, jsonNull, alias);
                    sql.Append(nullCheck.IsNotNull ? " IS NOT NULL" : " IS NULL");
                    break;
                case SqlNullCheckNode { Navigation: { } navNull } nullCheck:
                    // IS [NOT] NULL over the navigation subquery: the null test applies
                    // to the subquery result (NULL when no related row matches).
                    EmitNavigation(sql, navNull, entityType, alias);
                    sql.Append(nullCheck.IsNotNull ? " IS NOT NULL" : " IS NULL");
                    break;

                case SqlNullCheckNode { Operand: { } operandNull } operandNullCheck:
                    Emit(sql, operandNull, entityType, alias);
                    sql.Append(operandNullCheck.IsNotNull ? " IS NOT NULL" : " IS NULL");
                    break;

                case SqlNullCheckNode nullCheck:
                    AppendAlias(sql, alias);
                    sql.Append(Quote(ModelBinder.GetColumnName(nullCheck.Property, entityType)))
                        .Append(nullCheck.IsNotNull ? " IS NOT NULL" : " IS NULL");
                    break;

                case SqlNotNode not:
                    EmitNot(sql, not, entityType, alias);
                    break;

                case SqlUnaryNode unary:
                    EmitUnary(sql, unary, entityType, alias);
                    break;

                case SqlConditionalNode cond:
                    sql.Append("CASE WHEN ");
                    Emit(sql, cond.Test, entityType, alias);
                    sql.Append(" THEN ");
                    Emit(sql, cond.IfTrue, entityType, alias);
                    sql.Append(" ELSE ");
                    Emit(sql, cond.IfFalse, entityType, alias);
                    sql.Append(" END");
                    break;

                case SqlCoalesceNode co:
                    sql.Append("COALESCE(");
                    Emit(sql, co.Left, entityType, alias);
                    sql.Append(", ");
                    Emit(sql, co.Right, entityType, alias);
                    sql.Append(')');
                    break;

                case SqlBoolValueNode boolValue:
                    Emit(sql, boolValue.Inner, entityType, alias);
                    break;

                case SqlDatePartNode datePart:
                    EmitDatePart(sql, datePart, entityType, alias);
                    break;

                case SqlCastNode cast:
                    EmitCast(sql, cast, entityType, alias);
                    break;

                case SqlMethodCallNode method:
                    EmitMethod(sql, method, entityType, alias);
                    break;

                case SqlLikeNode like:
                    EmitLike(sql, like, entityType, alias);
                    break;

                case SqlInNode inNode:
                    EmitIn(sql, inNode, entityType, alias);
                    break;

                case SqlIsEmptyNode empty:
                    EmitIsEmpty(sql, empty, entityType, alias);
                    break;

                case SqlNavigationNode navigation:
                    EmitNavigation(sql, navigation, entityType, alias);
                    break;

                case SqlJsonValueNode json:
                    EmitJsonScalar(sql, json, alias);
                    break;

                case SqlBinaryNode { Operator: SqlBinaryOperator.And or SqlBinaryOperator.Or } logical:
                    sql.Append('(');
                    Emit(sql, logical.Left, entityType, alias);
                    sql.Append(logical.Operator == SqlBinaryOperator.And ? " AND " : " OR ");
                    Emit(sql, logical.Right, entityType, alias);
                    sql.Append(')');
                    break;

                case SqlBinaryNode arithmetic when IsArithmetic(arithmetic.Operator):
                    EmitArithmetic(sql, arithmetic, entityType, alias);
                    break;

                case SqlBinaryNode comparison:
                    EmitComparisonOperand(sql, comparison.Left, comparison.Right, entityType, alias);
                    sql.Append(' ').Append(RenderComparison(comparison.Operator)).Append(' ');
                    EmitComparisonOperand(sql, comparison.Right, comparison.Left, entityType, alias);
                    break;

                default:
                    throw new NotSupportedException($"Cannot emit node '{node.GetType().Name}'.");
            }
        }

        // (SELECT "n{k}"."inner" FROM "related" AS "n{k}" WHERE "inner join col" = "outer join col" ...)
        // ANSI correlated scalar subquery, mirroring the SQL Server tier with SQLite quoting.
        // The inner expression is emitted against the related entity with the subquery alias,
        // so terminal scalars come out alias-qualified ("n0"."Amount") and a nested navigation
        // (multi-hop) recurses with the enclosing subquery alias as its outer qualifier.
        // The outermost qualifier is the statement's OuterTable (the bare quoted target table
        // for plain UPDATE and upsert matched-update alike). Multi-column joins are AND-joined
        // in FK property order.
        private void EmitNavigation(StringBuilder sql, SqlNavigationNode node, IEntityType entityType, string? alias)
        {
            var navigationAlias = "n" + _navCounter++;
            var related = node.RelatedEntityType;
            var foreignKey = node.Navigation.ForeignKey;

            // Join sides: when the FK is declared on the departure (outer) side, the inner
            // columns are the principal key properties; otherwise the inner columns are the
            // FK properties (declared on the related table).
            IReadOnlyList<IProperty> innerProperties;
            IReadOnlyList<IProperty> outerProperties;
            if (node.ForeignKeyOnOuter)
            {
                innerProperties = foreignKey.PrincipalKey.Properties;
                outerProperties = foreignKey.Properties;
            }
            else
            {
                innerProperties = foreignKey.Properties;
                outerProperties = foreignKey.PrincipalKey.Properties;
            }

            sql.Append("(SELECT ");
            Emit(sql, node.Inner, related, navigationAlias);
            sql.Append(" FROM ")
                .Append(QuoteTable(related))
                .Append(" AS ")
                .Append(Quote(navigationAlias))
                .Append(" WHERE ");

            var outerQualifier = alias is not null ? Quote(alias) : _outerTable;
            for (var i = 0; i < innerProperties.Count; i++)
            {
                if (i > 0)
                {
                    sql.Append(" AND ");
                }

                sql.Append(Quote(navigationAlias)).Append('.')
                    .Append(Quote(ModelBinder.GetColumnName(innerProperties[i], related)))
                    .Append(" = ")
                    .Append(outerQualifier)
                    .Append('.')
                    .Append(Quote(ModelBinder.GetColumnName(outerProperties[i], entityType)));
            }

            sql.Append(')');
        }

        // json_extract path literal read for a JSON-mapped member, e.g.
        // json_extract("Contact", '$.City'). SQLite verdict (pinned by the Task 7 goldens):
        // NO CAST for typed (non-string) terminals; unlike SQL Server's typed JSON_VALUE
        // (fixed nvarchar(4000) return, so EF casts), json_extract returns the JSON value's
        // natural type (INTEGER for numbers, TEXT for strings) and comparisons coerce under
        // SQLite's flexible typing, so a cast would be a no-op. The container column is never
        // wrapped: json_extract over a NULL container is NULL, so no COALESCE is injected
        // (the user composes one via ?? if they want it).
        private static void EmitJsonScalar(StringBuilder sql, SqlJsonValueNode node, string? alias)
        {
            sql.Append("json_extract(");
            AppendAlias(sql, alias);
            sql.Append(Quote(node.ContainerColumnName)).Append(", '");
            AppendJsonPathLiteral(sql, node.JsonPath);
            sql.Append("')");
        }

        // TimeOnly/TimeSpan JSON comparisons: EF's SQLite JSON writer formats these
        // differently from the Microsoft.Data.Sqlite binder (TimeOnly "10:30:00.0000000"
        // vs binder "10:30:00"; TimeSpan "1:30:30" vs binder "01:30:30"), so a raw CLR
        // parameter can never equal the stored text. Format the parameter with EF's own
        // JSON writer for the scalar (the same writer whole-document writes use) instead.
        // DateTime/DateTimeOffset/decimal are deliberately untouched: EF's writer and the
        // binder already produce identical provider strings for them (space-separated
        // DateTime, decimal-as-text), so their parameters stay raw CLR values.
        private void EmitComparisonOperand(StringBuilder sql, SqlNode operand, SqlNode other, IEntityType entityType, string? alias)
        {
            if (operand is SqlParameterNode parameter
                && other is SqlJsonValueNode json
                && TryFormatJsonComparisonParameter(json.ScalarProperty, parameter.Value, out var formatted))
            {
                EmitValue(sql, formatted);
                return;
            }

            Emit(sql, operand, entityType, alias);
        }

        private static bool TryFormatJsonComparisonParameter(IProperty property, object? value, out string formatted)
        {
            formatted = "";
            if (value is not (TimeOnly or TimeSpan))
            {
                return false;
            }

            if (!TryGetEfJsonToken(property, value, out var token))
            {
                return false;
            }

            formatted = token.Length >= 2 && token[0] == '"'
                ? JsonSerializer.Deserialize<string>(token) ?? ""
                : token;
            return true;
        }

        // EF names are identifiers, so quotes cannot normally occur; the scan keeps the
        // literal safe if a renamed JSON property ever contains one.
        // Accessed by the enclosing class's JSON patch emitters (same declaration space).
        internal static void AppendJsonPathLiteral(StringBuilder sql, string path)
        {
            for (var i = 0; i < path.Length; i++)
            {
                var c = path[i];
                if (c == '\'')
                {
                    sql.Append("''");
                }
                else
                {
                    sql.Append(c);
                }
            }
        }

        // Accessed by the enclosing class's JSON patch emitters (same declaration space).
        internal static void AppendAlias(StringBuilder sql, string? alias)
        {
            if (alias is not null)
            {
                sql.Append('"').Append(alias).Append('"').Append('.');
            }
        }

        public void EmitValue(StringBuilder sql, object? value)
        {
            // The name string is still required by the returned SqlParam; only the surrounding
            // intermediate expression strings are gone.
            var name = $"@p{Counter++}";
            _parameters.Add(new SqlParam(name, value));
            sql.Append(name);
        }

        private static bool IsArithmetic(SqlBinaryOperator op) => op is SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo;

        private static string RenderComparison(SqlBinaryOperator op) => op switch
        {
            SqlBinaryOperator.Equal => "=",
            SqlBinaryOperator.NotEqual => "<>",
            SqlBinaryOperator.LessThan => "<",
            SqlBinaryOperator.LessThanOrEqual => "<=",
            SqlBinaryOperator.GreaterThan => ">",
            SqlBinaryOperator.GreaterThanOrEqual => ">=",
            _ => throw new NotSupportedException($"Operator '{op}' is not a comparison.")
        };

        private static string RenderArithmetic(SqlBinaryOperator op) => op switch
        {
            SqlBinaryOperator.Add => "+",
            SqlBinaryOperator.Subtract => "-",
            SqlBinaryOperator.Multiply => "*",
            SqlBinaryOperator.Divide => "/",
            SqlBinaryOperator.Modulo => "%",
            _ => throw new NotSupportedException($"Operator '{op}' is not an arithmetic operator.")
        };

        private void EmitCast(StringBuilder sql, SqlCastNode node, IEntityType entityType, string? alias)
        {
            sql.Append("CAST(");
            Emit(sql, node.Inner, entityType, alias);
            sql.Append(" AS ").Append(CastStoreType(node.TargetType)).Append(')');
        }

        private static string CastStoreType(Type targetType)
        {
            var t = targetType.IsEnum ? Enum.GetUnderlyingType(targetType) : targetType;
            return t switch
            {
                var x when x == typeof(byte) || x == typeof(sbyte) || x == typeof(short) || x == typeof(ushort)
                    || x == typeof(int) || x == typeof(uint) || x == typeof(long) || x == typeof(ulong) || x == typeof(bool) => "INTEGER",
                var x when x == typeof(float) || x == typeof(double) => "REAL",
                var x when x == typeof(decimal) => "NUMERIC",
                var x when x == typeof(string) || x == typeof(DateTime) || x == typeof(DateTimeOffset)
                    || x == typeof(DateOnly) || x == typeof(TimeOnly) || x == typeof(Guid) => "TEXT",
                _ => throw new NotSupportedException($"Cast target type '{targetType.Name}' is not supported for SQLite generation.")
            };
        }

        private void EmitDatePart(StringBuilder sql, SqlDatePartNode node, IEntityType entityType, string? alias)
        {
            var terminalType = SqlOperand.TerminalProperty(node.Inner)?.ClrType;
            var clr = terminalType is null ? null : (Nullable.GetUnderlyingType(terminalType) ?? terminalType);
            if (clr == typeof(DateTimeOffset)
                || node.Part is SqlDatePart.TotalDays or SqlDatePart.TotalHours or SqlDatePart.TotalMinutes
                    or SqlDatePart.TotalSeconds or SqlDatePart.Days or SqlDatePart.Hours)
            {
                throw new NotSupportedException(
                    $"Date part '{node.Part}' is not supported for SQLite generation with this operand; EF Core SQLite does not translate DateTimeOffset or TimeSpan parts.");
            }

            switch (node.Part)
            {
                case SqlDatePart.Date:
                    sql.Append("rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', ");
                    Emit(sql, node.Inner, entityType, alias);
                    sql.Append(", 'start of day'), '0'), '.')");
                    break;
                case SqlDatePart.TimeOfDay:
                    sql.Append("rtrim(rtrim(strftime('%H:%M:%f', ");
                    Emit(sql, node.Inner, entityType, alias);
                    sql.Append("), '0'), '.')");
                    break;
                default:
                    sql.Append("CAST(strftime('").Append(StrftimeFormat(node.Part)).Append("', ");
                    Emit(sql, node.Inner, entityType, alias);
                    sql.Append(") AS INTEGER)");
                    break;
            }
        }

        private static string StrftimeFormat(SqlDatePart part) => part switch
        {
            SqlDatePart.Year => "%Y",
            SqlDatePart.Month => "%m",
            SqlDatePart.Day => "%d",
            SqlDatePart.Hour or SqlDatePart.Hours => "%H",
            SqlDatePart.Minute => "%M",
            SqlDatePart.Second => "%S",
            _ => throw new NotSupportedException($"Date part '{part}' has no strftime format.")
        };

        private void EmitArithmetic(StringBuilder sql, SqlBinaryNode node, IEntityType entityType, string? alias)
        {
            var stringConcat = node.Operator == SqlBinaryOperator.Add && IsStringConcat(node);

            sql.Append('(');
            EmitConcatOperand(sql, node.Left, entityType, alias, stringConcat);
            if (stringConcat)
            {
                sql.Append(" || ");
            }
            else
            {
                sql.Append(' ').Append(RenderArithmetic(node.Operator)).Append(' ');
            }

            EmitConcatOperand(sql, node.Right, entityType, alias, stringConcat);
            sql.Append(')');
        }

        // EF wraps a direct JSON string operand of string concat in
        // COALESCE(read, '') (probe matrix); other operands keep NULL
        // propagation through ||, matching EF.
        private void EmitConcatOperand(StringBuilder sql, SqlNode operand, IEntityType entityType, string? alias, bool stringConcat)
        {
            if (stringConcat && operand is SqlJsonValueNode)
            {
                sql.Append("COALESCE(");
                Emit(sql, operand, entityType, alias);
                sql.Append(", '')");
                return;
            }

            Emit(sql, operand, entityType, alias);
        }

        private static bool IsStringConcat(SqlBinaryNode node)
            => node.Operator == SqlBinaryOperator.Add && (IsStringTyped(node.Left) || IsStringTyped(node.Right));

        // Recursive string-typed recognition: columns, JSON string reads,
        // string parameters, string-returning methods, nested concats, and
        // coalesces over string left operands. (The previous direct-child
        // heuristic mis-emitted arithmetic '+' for JSON/method/nested concat.)
        private static bool IsStringTyped(SqlNode node) => node switch
        {
            SqlColumnNode column => (Nullable.GetUnderlyingType(column.Property.ClrType) ?? column.Property.ClrType) == typeof(string),
            SqlJsonValueNode json => (Nullable.GetUnderlyingType(json.ScalarProperty.ClrType) ?? json.ScalarProperty.ClrType) == typeof(string),
            SqlParameterNode parameter => parameter.Value is string,
            SqlMethodCallNode method => method.Method is "UPPER" or "LOWER" or "TRIM" or "LTRIM" or "RTRIM" or "SUBSTRING" or "REPLACE" or "CONCAT",
            SqlBinaryNode binary when binary.Operator == SqlBinaryOperator.Add => IsStringTyped(binary.Left) || IsStringTyped(binary.Right),
            SqlCoalesceNode coalesce => IsStringTyped(coalesce.Left),
            SqlNavigationNode navigation => IsStringTyped(navigation.Inner),
            _ => false
        };

        private void EmitUnary(StringBuilder sql, SqlUnaryNode unary, IEntityType entityType, string? alias)
        {
            switch (unary.Operator)
            {
                case SqlUnaryOperator.Negate:
                    sql.Append('-');
                    Emit(sql, unary.Inner, entityType, alias);
                    break;

                default:
                    throw new NotSupportedException($"Unary operator '{unary.Operator}' is not supported.");
            }
        }

        // Emits the argument at a fixed position (extra arguments are ignored, a missing one
        // throws the same index exception the string-returning emitter threw); matches the
        // pre-P4 fixed-arity emission exactly.
        private void EmitArg(StringBuilder sql, SqlMethodCallNode method, int index, IEntityType entityType, string? alias)
            => Emit(sql, method.Args[index], entityType, alias);

        // Emits every argument joined with ", "; for arities already pinned by a `when` guard.
        private void EmitArgs(StringBuilder sql, SqlMethodCallNode method, IEntityType entityType, string? alias)
        {
            for (var i = 0; i < method.Args.Count; i++)
            {
                if (i > 0) sql.Append(", ");
                Emit(sql, method.Args[i], entityType, alias);
            }
        }

        private void EmitMethod(StringBuilder sql, SqlMethodCallNode method, IEntityType entityType, string? alias)
        {
            switch (method.Method)
            {
                case "UPPER":
                    sql.Append("UPPER(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(')');
                    break;

                case "LOWER":
                    sql.Append("LOWER(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(')');
                    break;

                case "TRIM":
                    sql.Append("TRIM(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(')');
                    break;

                case "LTRIM":
                    sql.Append("LTRIM(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(')');
                    break;

                case "RTRIM":
                    sql.Append("RTRIM(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(')');
                    break;

                case "LEN":
                    sql.Append("LENGTH(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(')');
                    break;

                case "SUBSTRING":
                    // SUBSTR(col, start, len); SQLite. Two arguments when the count is not 3,
                    // exactly like the pre-P4 emitter (including its index-out-of-range failure).
                    sql.Append("SUBSTR(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(", ");
                    EmitArg(sql, method, 1, entityType, alias);
                    if (method.Args.Count == 3)
                    {
                        sql.Append(", ");
                        EmitArg(sql, method, 2, entityType, alias);
                    }

                    sql.Append(')');
                    break;

                case "REPLACE":
                    sql.Append("REPLACE(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(", ");
                    EmitArg(sql, method, 1, entityType, alias);
                    sql.Append(", ");
                    EmitArg(sql, method, 2, entityType, alias);
                    sql.Append(')');
                    break;

                case "CONCAT":
                {
                    if (method.Args.Count == 0)
                    {
                        sql.Append("''");
                        break;
                    }

                    if (method.Args.Count == 1)
                    {
                        Emit(sql, method.Args[0], entityType, alias);
                        break;
                    }

                    sql.Append('(');
                    for (var i = 0; i < method.Args.Count; i++)
                    {
                        if (i > 0) sql.Append(" || ");
                        Emit(sql, method.Args[i], entityType, alias);
                    }

                    sql.Append(')');
                    break;
                }

                case "ABS":
                    sql.Append("ABS(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(')');
                    break;

                case "CEILING":
                    sql.Append("CEIL(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(')');
                    break;

                case "FLOOR":
                    sql.Append("FLOOR(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(')');
                    break;

                case "ROUND" when method.Args.Count == 1:
                case "ROUND" when method.Args.Count == 2:
                    sql.Append("ROUND(");
                    EmitArgs(sql, method, entityType, alias);
                    sql.Append(')');
                    break;

                case "ROUND" when method.Args.Count == 3:
                    // SQLite has no 3-arg ROUND for truncate; emulate via CAST truncation
                    // ROUND(x,0,1) in SQL Server means truncate; we emit CAST(x AS INTEGER)
                    sql.Append("CAST(");
                    Emit(sql, method.Args[0], entityType, alias);
                    sql.Append(" AS INTEGER)");
                    break;

                case "LEAST" when method.Args.Count == 2:
                    sql.Append("MIN(");
                    EmitArgs(sql, method, entityType, alias);
                    sql.Append(')');
                    break;

                case "GREATEST" when method.Args.Count == 2:
                    sql.Append("MAX(");
                    EmitArgs(sql, method, entityType, alias);
                    sql.Append(')');
                    break;

                default:
                    throw new NotSupportedException($"Method '{method.Method}' is not supported for SQLite generation.");
            }
        }

        private void EmitLike(StringBuilder sql, SqlLikeNode like, IEntityType entityType, string? alias)
        {
            Emit(sql, like.Operand, entityType, alias);

            var raw = like.PatternValue as string ?? throw new NotSupportedException("LIKE pattern must be a string.");
            var finalPattern = BuildLikePattern(raw, like.Kind);
            sql.Append(like.Negated ? " NOT LIKE " : " LIKE ");
            EmitValue(sql, finalPattern);
            sql.Append(" ESCAPE '\\'");
        }

        private static string BuildLikePattern(string raw, SqlLikeKind kind) => kind switch
        {
            SqlLikeKind.Contains => $"%{EscapeLikeSqlite(raw)}%",
            SqlLikeKind.StartsWith => $"{EscapeLikeSqlite(raw)}%",
            SqlLikeKind.EndsWith => $"%{EscapeLikeSqlite(raw)}",
            SqlLikeKind.Like => raw,
            _ => throw new NotSupportedException($"SqlLikeKind '{kind}' is not supported.")
        };

        private static string EscapeLikeSqlite(string pattern)
        {
            if (pattern.IndexOf('\\') < 0 && pattern.IndexOf('%') < 0 && pattern.IndexOf('_') < 0)
                return pattern;
            var sb = StringBuilderCache.Acquire(pattern.Length + 8);
            for (var i = 0; i < pattern.Length; i++)
            {
                var c = pattern[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '%') sb.Append("\\%");
                else if (c == '_') sb.Append("\\_");
                else sb.Append(c);
            }
            return StringBuilderCache.GetStringAndRelease(sb);
        }

        // Negation of a bare Contains distributes per EF10 (§4.1) instead of wrapping
        // in NOT (...): the wrapper is wrong for nullable columns in both directions.
        // Only a NOT whose direct inner is an IN distributes; deeper NOTs keep the wrapper.
        private void EmitNot(StringBuilder sql, SqlNotNode not, IEntityType entityType, string? alias)
        {
            if (not.Inner is SqlInNode inNode)
            {
                EmitInNegated(sql, inNode, entityType, alias);
                return;
            }

            sql.Append("NOT (");
            Emit(sql, not.Inner, entityType, alias);
            sql.Append(')');
        }

        private bool UseFastIn(SqlInNode inNode, int nonNullCount)
        {
            var flippable = LargeListHelper.IsFastInEligible(inNode) && !LargeListHelper.IsByteArrayElementList(inNode.Values);
            var opOverBudget = _inGuard ? _guardOverBudget : _opOverBudget;
            return LargeListHelper.UseFastInPath(nonNullCount, flippable, LargeListThreshold, opOverBudget);
        }

        private void EmitInValue(StringBuilder sql, SqlInNode inNode, object? value)
        {
            if (inNode.Operand is SqlJsonValueNode json
                && TryFormatJsonComparisonParameter(json.ScalarProperty, value, out var formatted))
            {
                EmitValue(sql, formatted);
                return;
            }

            EmitValue(sql, value);
        }

        private static List<object?> FormatJsonInValues(SqlInNode inNode, List<object?> nonNulls)
        {
            if (inNode.Operand is not SqlJsonValueNode json)
            {
                return nonNulls;
            }

            var formatted = new List<object?>(nonNulls.Count);
            for (var i = 0; i < nonNulls.Count; i++)
            {
                formatted.Add(TryFormatJsonComparisonParameter(json.ScalarProperty, nonNulls[i], out var f) ? f : nonNulls[i]);
            }

            return formatted;
        }

        private void EmitIn(StringBuilder sql, SqlInNode inNode, IEntityType entityType, string? alias)
        {
            // The translator never sets SqlInNode.Negated (negation arrives as SqlNotNode);
            // honor it anyway so both spellings agree.
            if (inNode.Negated)
            {
                EmitInNegated(sql, inNode, entityType, alias);
                return;
            }

            var (nonNulls, hasNull) = LargeListHelper.PartitionNulls(inNode.Values);
            var scalarProperty = inNode.ScalarProperty;
            void EmitOperand() => Emit(sql, inNode.Operand, entityType, alias);

            if (nonNulls.Count == 0)
            {
                if (hasNull)
                {
                    EmitOperand(); sql.Append(" IS NULL");
                }
                else
                {
                    sql.Append("1=0");
                }

                return;
            }

            // OR-expansions are parenthesized: predicate parts are AND-joined bare,
            // so a bare "... OR ... IS NULL" would misbind to its neighbors. The opening
            // paren is written before the core because the destination is the final buffer.
            var parenthesize = hasNull && (scalarProperty?.IsNullable ?? true);
            if (parenthesize)
            {
                sql.Append('(');
            }

            if (!UseFastIn(inNode, nonNulls.Count))
            {
                EmitOperand(); sql.Append(" IN (");
                for (var i = 0; i < nonNulls.Count; i++)
                {
                    if (i > 0) sql.Append(", ");
                    EmitInValue(sql, inNode, nonNulls[i]);
                }

                sql.Append(')');
            }
            else
            {
                var json = LargeListHelper.BuildJsonArray(FormatJsonInValues(inNode, nonNulls));
                EmitOperand(); sql.Append(" IN (SELECT \"i\".\"value\" FROM json_each(");
                EmitValue(sql, json);
                sql.Append(") AS \"i\")");
            }

            if (parenthesize)
            {
                sql.Append(" OR "); EmitOperand(); sql.Append(" IS NULL)");
            }
        }

        private void EmitInNegated(StringBuilder sql, SqlInNode inNode, IEntityType entityType, string? alias)
        {
            var (nonNulls, hasNull) = LargeListHelper.PartitionNulls(inNode.Values);
            var scalarProperty = inNode.ScalarProperty;
            void EmitOperand() => Emit(sql, inNode.Operand, entityType, alias);

            if (nonNulls.Count == 0)
            {
                if (hasNull)
                {
                    EmitOperand(); sql.Append(" IS NOT NULL");
                }
                else
                {
                    sql.Append("1=1");
                }

                return;
            }

            // Same leading-paren trick as EmitIn: the OR-expansion wraps the core,
            // so its '(' has to land in the buffer before the core is emitted.
            var andNullExpansion = hasNull && (scalarProperty?.IsNullable ?? true);
            var orExpansion = !hasNull && (scalarProperty?.IsNullable ?? true);
            if (orExpansion)
            {
                sql.Append('(');
            }

            if (!UseFastIn(inNode, nonNulls.Count))
            {
                EmitOperand(); sql.Append(" NOT IN (");
                for (var i = 0; i < nonNulls.Count; i++)
                {
                    if (i > 0) sql.Append(", ");
                    EmitInValue(sql, inNode, nonNulls[i]);
                }

                sql.Append(')');
            }
            else
            {
                var json = LargeListHelper.BuildJsonArray(FormatJsonInValues(inNode, nonNulls));
                EmitOperand(); sql.Append(" NOT IN (SELECT \"i\".\"value\" FROM json_each(");
                EmitValue(sql, json);
                sql.Append(") AS \"i\")");
            }

            if (andNullExpansion)
            {
                sql.Append(" AND "); EmitOperand(); sql.Append(" IS NOT NULL");
            }
            else if (orExpansion)
            {
                sql.Append(" OR "); EmitOperand(); sql.Append(" IS NULL)");
            }
        }

        private void EmitIsEmpty(StringBuilder sql, SqlIsEmptyNode empty, IEntityType entityType, string? alias)
        {
            var col = Quote(ModelBinder.GetColumnName(empty.Property, entityType));

            if (empty.Negated)
            {
                sql.Append("NOT ");
            }

            sql.Append('(').Append(col).Append(" IS NULL OR ").Append(col).Append(" = '')");
        }
    }
}
