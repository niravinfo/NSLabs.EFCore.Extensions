using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace NSLabs.EFCore.Extensions.Internal;

internal static class NpgsqlSqlGenerator
{
    internal const int MaxParametersPerCommand = 65535;

    public static IReadOnlyList<SqlChunkPlan> Generate(IReadOnlyList<BoundOperation> operations, int maxParametersPerCommand)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParametersPerCommand, 1);

        // Clamp to PostgreSQL wire-protocol limit; caller may pass the 2000 default.
        // Callers with large batches should raise MaxParametersPerCommand (e.g. 20000-33000).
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

            var cost = CountParameters(operation);
            if (cost > effectiveLimit)
            {
                throw new InvalidOperationException(
                    $"Operation #{operation.GlobalIndex} requires {cost} parameters which exceeds MaxParametersPerCommand={effectiveLimit} for PostgreSQL (protocol limit 65535). Increase the limit or split the operation.");
            }

            chunks.Add(BuildStatementChunk(operation));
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

        // EF Core pattern: manual loop vs LINQ Sum
        var fixedCost = CountParameterNodes(spec.Guard);
        for (var i = 0; i < operation.Assignments.Count; i++)
        {
            var assignment = operation.Assignments[i];
            fixedCost += assignment.ValueExpression is not null ? CountParameterNodes(assignment.ValueExpression) : 1;
        }

        var perRowCost = spec.InsertColumns.Count;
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
            chunks.Add(BuildUpsertChunk(operation, startRow, rowCount));
            startRow += rowCount;
        }
    }

    private static SqlChunkPlan BuildStatementChunk(BoundOperation operation)
    {
        var emitter = new ParameterEmitter(CountParameters(operation) + 2);
        emitter.BeginOperation();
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

    private static SqlChunkPlan BuildUpsertChunk(BoundOperation operation, int startRow, int rowCount)
    {
        var spec = operation.UpsertSpec!;
        // Estimate params: perRow*rowCount + fixed
        var estimated = spec.InsertColumns.Count * rowCount + 4;
        var emitter = new ParameterEmitter(estimated);
        emitter.BeginOperation();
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

        // The target table is unaliased, so the matched-update path qualifies target
        // references (computed RHS, guards, JSON containers, nav subquery outer refs) with
        // the quoted (schema-stripped) table name; exactly what the pre-Task-8
        // EmitQualified branch produced ("Table"."Col"), so goldens stay byte-identical.
        var targetAlias = ShortTableName(entityType);
        emitter.OuterTable = table;

        if (operation.Assignments.Count > 0)
        {
            EmitAssignments(emitter, sql, operation.Assignments, entityType, alias: targetAlias);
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
            // PG DO UPDATE WHERE must qualify target columns as "Table"."Col" (never bare).
            sql.Append(" WHERE ");
            emitter.Emit(sql, guard, entityType, targetAlias);
        }
    }

    // Tier 3 JSON writes (Task 8): per-path assignments on one container fold into a single
    // nested jsonb_set chain at the FIRST path-Set's position, in user call order (inner =
    // first Set): jsonb_set(jsonb_set("Contact", '{City}', COALESCE(to_jsonb(@p0), 'null'::jsonb)), ...)
    // The nesting semantics match the SQL Server JSON_MODIFY and SQLite json_set tiers.
    // Patch values wrap in COALESCE(to_jsonb(...), 'null'::jsonb): jsonb_set's third
    // argument must be jsonb and the raw value is a bare CLR scalar; to_jsonb('Austin')
    // is "Austin", while 'Austin'::jsonb errors ('Austin' is not valid JSON). jsonb_set
    // is STRICT and to_jsonb(SQL NULL) is SQL NULL, so a null patch value stores a JSON
    // null at the path instead of NULLing the whole document: the COALESCE covers values
    // that are null at runtime, and a value already known null at emission emits the
    // 'null'::jsonb literal with no parameter (an untyped NULL parameter cannot drive
    // to_jsonb(anyelement)). That matches SQLite's json_set (SQL Server's JSON_MODIFY
    // removes the member). Whole-container writes carry the bind-time serialized
    // document string, cast ::jsonb because the column is jsonb. Emission consumes one
    // parameter per path value except a known-null patch (above); the planner counts
    // each path assignment as 1 regardless, a conservative over-count there.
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
            if (assignment.ContainerColumnName is not null)
            {
                sql.Append(Quote(assignment.ContainerColumnName)).Append(" = ");
                // The pre-serialized document parameter is text; the column is jsonb.
                emitter.EmitValue(sql, assignment.Value);
                sql.Append("::jsonb");
                continue;
            }

            sql.Append(Quote(ModelBinder.GetColumnName(assignment.Property!, entityType)))
               .Append(" = ");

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

        // One jsonb_set wrapper per patch; the (alias-qualified) container column is the
        // innermost expression, so the FIRST Set lands innermost; cross-provider contract.
        for (var i = 0; i < patchCount; i++)
        {
            sql.Append("jsonb_set(");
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
            AppendJsonPathArray(sql, assignment.JsonPatchPath);

            // A patch value already known to be SQL NULL at emission (a constant null, or
            // a computed expression that is a direct null parameter) emits the JSON-null
            // literal and no parameter: an untyped NULL parameter cannot drive
            // to_jsonb(anyelement) (PG 42804), and a typed SQL NULL would NULL the whole
            // document through the STRICT jsonb_set. Values only null at runtime keep the
            // COALESCE(to_jsonb(...), 'null'::jsonb) form below.
            var isKnownNullPatch = assignment.ValueExpression is null
                ? assignment.Value is null
                : assignment.ValueExpression is SqlParameterNode { Value: null };
            if (isKnownNullPatch)
            {
                sql.Append("', 'null'::jsonb)");
                continue;
            }

            sql.Append("', COALESCE(to_jsonb(");
            if (assignment.ValueExpression is not null)
            {
                emitter.Emit(sql, assignment.ValueExpression, entityType, alias);
            }
            else
            {
                emitter.EmitValue(sql, assignment.Value);
            }

            // Close to_jsonb(, COALESCE( and this nested jsonb_set( wrapper.
            sql.Append("), 'null'::jsonb))");
        }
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

    private static int CountParameters(BoundOperation operation)
    {
        var count = 0;
        for (var i = 0; i < operation.Assignments.Count; i++)
        {
            var assignment = operation.Assignments[i];
            count += assignment.ValueExpression is not null ? CountParameterNodes(assignment.ValueExpression) : 1;
        }
        foreach (var part in operation.PredicateParts)
            count += CountParameterNodes(part);
        return count;
    }

    private static int CountParameterNodes(SqlNode? node) => node switch
    {
        null => 0,
        SqlParameterNode => 1,
        SqlBinaryNode binary => CountParameterNodes(binary.Left) + CountParameterNodes(binary.Right),
        SqlNotNode not => not.Inner is SqlInNode inNot ? CountInDecided(inNot, negated: true) : CountParameterNodes(not.Inner),
        SqlUnaryNode unary => CountParameterNodes(unary.Inner),
        SqlConditionalNode cond => CountParameterNodes(cond.Test) + CountParameterNodes(cond.IfTrue) + CountParameterNodes(cond.IfFalse),
        SqlCoalesceNode co => CountParameterNodes(co.Left) + CountParameterNodes(co.Right),
        SqlBoolValueNode boolValue => CountParameterNodes(boolValue.Inner),
        SqlDatePartNode datePart => CountParameterNodes(datePart.Inner),
        SqlCastNode cast => CountParameterNodes(cast.Inner),
        SqlMethodCallNode method => CountMethodArgs(method),
        SqlColumnNode => 0,
        SqlBooleanNode => 0,
        SqlNullCheckNode nullCheck => nullCheck.Operand is not null ? CountParameterNodes(nullCheck.Operand) : 0,
        SqlLikeNode like => CountParameterNodes(like.Operand) + 1,
        // Always-ANY: one array param per IN (0 for empty/all-null shapes).
        // byte[]-element lists stay multi-param (v1) and cost per non-null value.
        SqlInNode inNode => CountInDecided(inNode, negated: false),
        SqlIsEmptyNode => 0,
        // Same recursion semantics as the other providers' counting walks: navigation
        // subqueries contribute whatever their inner expression costs (0 today).
        SqlNavigationNode navigation => CountParameterNodes(navigation.Inner),
        SqlJsonValueNode => 0,
        // Contract (fix round 1): every node type reachable from SET-RHS translation must
        // be enumerated above with the same recursion semantics as LargeListHelper.SlowCountNode,
        // so planning and emission can never silently agree to disagree.
        _ => throw new NotSupportedException($"Node '{node.GetType().Name}' is not handled by CountParameterNodes.")
    };

    private static int CountInDecided(SqlInNode node, bool negated)
    {
        var operandCost = CountParameterNodes(node.Operand);
        var baseCost = LargeListHelper.NonNullCount(node.Values) == 0
            ? 0
            : LargeListHelper.IsByteArrayElementList(node.Values)
                ? LargeListHelper.NonNullCount(node.Values)
                : 1;
        return baseCost + operandCost * (LargeListHelper.InExpansionFires(node, negated) ? 2 : 1);
    }

    private static int CountMethodArgs(SqlMethodCallNode method)
    {
        var sum = 0;
        for (var i = 0; i < method.Args.Count; i++) sum += CountParameterNodes(method.Args[i]);
        return sum;
    }

    internal static string Quote(string identifier)
    {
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

    // Short (schema-stripped) table name: the alias used by the upsert matched-update path
    // so target references qualify as "Table"."Col" (valid there: the INSERT target is
    // unaliased, so the table name refers to the matched row).
    internal static string ShortTableName(IEntityType entityType)
    {
        var raw = ModelBinder.GetTableName(entityType);
        var dot = raw.LastIndexOf('.');
        return dot >= 0 ? raw.Substring(dot + 1) : raw;
    }

    // the JSON path into the text[] array literal jsonb_set wants: "$.City" -> '{"City"}', "$.A.B" -> '{"A","B"}'.
    // Segments are quoted: bare, PG trims whitespace around unquoted elements (" city "
    // would silently patch key "city") and parses null as a NULL element ("null" would be
    // unaddressable). Anything that could break the array/SQL literal fails loudly instead.
    private static void AppendJsonPathArray(StringBuilder sql, string jsonPath)
    {
        if (jsonPath.Length == 0 || jsonPath[0] != '$')
        {
            throw new NotSupportedException($"JSON path '{jsonPath}' is not a rooted EF JSON path.");
        }

        var segments = jsonPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new NotSupportedException($"JSON path '{jsonPath}' has no segments.");
        }

        sql.Append('{');
        for (var i = 1; i < segments.Length; i++)
        {
            if (i > 1) sql.Append(',');
            var segment = segments[i];
            if (segment.Length == 0 || segment.IndexOf('\'') >= 0 || segment.IndexOf(',') >= 0 ||
                segment.IndexOf('"') >= 0 || segment.IndexOf('{') >= 0 || segment.IndexOf('}') >= 0)
            {
                throw new NotSupportedException(
                    $"JSON path segment '{segment}' contains characters that are not valid in a PostgreSQL jsonb_set path array literal.");
            }

            sql.Append('"').Append(segment).Append('"');
        }

        sql.Append('}');
    }

    private sealed class ParameterEmitter
    {
        private readonly List<SqlParam> _parameters;
        public IReadOnlyList<SqlParam> Parameters => _parameters;
        private int Counter { get; set; }

        // Quoted outer qualifier ("Items") for the outermost reference-navigation
        // subquery of the statement currently being emitted. Set per statement
        // (EmitStatement / EmitInsertOnConflict); an ambient alias (the upsert's
        // "Table") still wins because the matched-update columns must qualify as
        // "Table"."Col" per the DO UPDATE convention.
        public string OuterTable
        {
            get => _outerTable;
            set => _outerTable = value;
        }

        private string _outerTable = "";

        // Reference-navigation subquery counter: reset per statement so the n{k} aliases
        // are deterministic (n0, n1, ... in emission order, depth-first).
        private int _navCounter;

        public ParameterEmitter(int capacity = 8) => _parameters = new List<SqlParam>(capacity);

        public void BeginOperation() => _navCounter = 0;

        // P4: direct emission; every branch appends into the chunk's StringBuilder instead of
        // building an intermediate expression string. Emission order is unchanged, so parameter
        // numbering (@p0, @p1, ...) and generated SQL stay byte-identical.
        // `alias` (when set) is the quoted-table qualifier for target-row references in the
        // upsert matched-update path; "Table"."Col", byte-identical to the old
        // EmitQualified/QualifiedColumn emission, and the subquery alias ("n0") inside
        // navigation subqueries.
        public void Emit(StringBuilder sql, SqlNode node, IEntityType entityType, string? alias = null)
        {
            switch (node)
            {
                case SqlColumnNode column:
                    AppendAlias(sql, alias);
                    sql.Append(Quote(ModelBinder.GetColumnName(column.Property, entityType)));
                    break;

                // PG boolean: = TRUE (never = 1)
                case SqlBooleanNode boolean:
                    AppendAlias(sql, alias);
                    sql.Append(Quote(ModelBinder.GetColumnName(boolean.Property, entityType)));
                    sql.Append(" = TRUE");
                    break;

                case SqlParameterNode parameter:
                    EmitValue(sql, parameter.Value);
                    break;

                case SqlNullCheckNode { JsonValue: { } jsonNull } nullCheck:
                    // IS [NOT] NULL over a JSON read: the null test applies to the read
                    // expression, not to a column (->> over a NULL container is NULL).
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
                    sql.Append(Quote(ModelBinder.GetColumnName(nullCheck.Property, entityType)));
                    sql.Append(nullCheck.IsNotNull ? " IS NOT NULL" : " IS NULL");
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
                    Emit(sql, comparison.Left, entityType, alias);
                    sql.Append(' ').Append(RenderComparison(comparison.Operator)).Append(' ');
                    Emit(sql, comparison.Right, entityType, alias);
                    break;

                default:
                    throw new NotSupportedException($"Cannot emit node '{node.GetType().Name}'.");
            }
        }

        // (SELECT "n{k}"."inner" FROM "related" AS "n{k}" WHERE "inner join col" = "outer join col" AND ...)
        // ANSI correlated scalar subquery, mirroring the SQL Server/Sqlite tiers with
        // PostgreSQL quoting. The inner expression is emitted against the related entity
        // with the subquery alias, so terminal scalars come out alias-qualified
        // ("n0"."Amount") and a nested navigation (multi-hop) recurses with the enclosing
        // subquery alias as its outer qualifier. The outermost qualifier is the ambient
        // alias (the upsert's "Table") or the plain UPDATE's quoted target table.
        // Multi-column joins are AND-joined in FK property order.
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

        // Text-extraction read for a JSON-mapped member, e.g. "Contact"->>'City'
        // (multi-segment paths chain -> then a final ->> for the leaf). Typed (non-string)
        // terminals ARE cast: ->> returns text and PG has no implicit text/integer
        // comparison operator, so a typed read is CAST("Contact"->>'ZipCode' AS integer) -
        // mirroring npgsql/efcore.pg's own typed extraction (efcore.pg#3784) and the SQL
        // Server tier's CAST(JSON_VALUE(...) AS {type}) shape. The container column is
        // never wrapped: ->> over a NULL container is NULL, so no COALESCE is injected
        // (the user composes one via ?? if they want it).
        private static bool NeedsJsonCast(IProperty property)
        {
            // Null provider type means "same as the domain type" in EF metadata.
            var providerClrType = property.GetProviderClrType() is { } providerType
                ? Nullable.GetUnderlyingType(providerType) ?? providerType
                : property.ClrType;
            var domainClrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            return !(providerClrType == typeof(string) && domainClrType == typeof(string));
        }

        private static void EmitJsonScalar(StringBuilder sql, SqlJsonValueNode node, string? alias)
        {
            // Keyed on the provider type, not the domain ClrType: a string member with a
            // non-string converter (e.g. HasConversion<int>()) compares through its
            // provider value, so the text extraction must CAST to the provider type or
            // the comparison is a type error. Plain string->string stays bare.
            var castType = NeedsJsonCast(node.ScalarProperty)
                ? node.ScalarProperty.GetColumnType()
                : null;

            if (castType is not null)
            {
                sql.Append("CAST(");
            }

            AppendAlias(sql, alias);
            sql.Append(Quote(node.ContainerColumnName));
            AppendJsonKeyAccess(sql, node.JsonPath, lastIsTextExtraction: true);

            if (castType is not null)
            {
                sql.Append(" AS ").Append(castType).Append(')');
            }
        }

        // "$.A.B" -> ->'A'->>'B' (leaf via ->>); "$.City" -> ->>'City'. Keys are single-quoted
        // string literals with ' doubled. Accessed by the enclosing class (same declaration
        // space) for the JSON read/patch emitters.
        internal static void AppendJsonKeyAccess(StringBuilder sql, string jsonPath, bool lastIsTextExtraction)
        {
            var segments = jsonPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || segments[0] != "$")
            {
                throw new NotSupportedException($"JSON path '{jsonPath}' is not a rooted EF JSON path.");
            }

            for (var i = 1; i < segments.Length; i++)
            {
                sql.Append(i == segments.Length - 1 && lastIsTextExtraction ? "->>" : "->");
                AppendJsonKeyLiteral(sql, segments[i]);
            }

            if (segments.Length == 1)
            {
                throw new NotSupportedException($"JSON path '{jsonPath}' has no segments.");
            }
        }

        private static void AppendJsonKeyLiteral(StringBuilder sql, string segment)
        {
            sql.Append('\'');
            for (var i = 0; i < segment.Length; i++)
            {
                var c = segment[i];
                if (c == '\'')
                {
                    sql.Append("''");
                }
                else
                {
                    sql.Append(c);
                }
            }

            sql.Append('\'');
        }

        // Accessed by the enclosing class's JSON patch emitters (same declaration space).
        internal static void AppendAlias(StringBuilder sql, string? alias)
        {
            if (alias is not null)
            {
                sql.Append(Quote(alias)).Append('.');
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
            Emit(sql, node.Inner, entityType, alias);
            sql.Append("::").Append(CastStoreType(node.TargetType));
        }

        private static string CastStoreType(Type targetType)
        {
            var t = targetType.IsEnum ? Enum.GetUnderlyingType(targetType) : targetType;
            return t switch
            {
                var x when x == typeof(byte) || x == typeof(sbyte) || x == typeof(short) => "smallint",
                var x when x == typeof(ushort) || x == typeof(int) => "int",
                var x when x == typeof(uint) || x == typeof(long) => "bigint",
                var x when x == typeof(ulong) => "numeric",
                var x when x == typeof(float) => "real",
                var x when x == typeof(double) => "double precision",
                var x when x == typeof(decimal) => "numeric",
                var x when x == typeof(bool) => "boolean",
                var x when x == typeof(string) => "text",
                var x when x == typeof(DateTime) || x == typeof(DateTimeOffset) => "timestamp with time zone",
                var x when x == typeof(DateOnly) => "date",
                var x when x == typeof(TimeOnly) => "time",
                var x when x == typeof(Guid) => "uuid",
                _ => throw new NotSupportedException($"Cast target type '{targetType.Name}' is not supported for PostgreSQL generation.")
            };
        }

        private void EmitDatePart(StringBuilder sql, SqlDatePartNode node, IEntityType entityType, string? alias)
        {
            var terminalType = SqlOperand.TerminalProperty(node.Inner)?.ClrType;
            var clr = terminalType is null ? null : (Nullable.GetUnderlyingType(terminalType) ?? terminalType);

            switch (node.Part)
            {
                case SqlDatePart.Date:
                    if (clr == typeof(DateTimeOffset))
                    {
                        sql.Append("date_trunc('day', ");
                        Emit(sql, node.Inner, entityType, alias);
                        sql.Append(" AT TIME ZONE 'UTC')");
                    }
                    else
                    {
                        sql.Append("date_trunc('day', ");
                        Emit(sql, node.Inner, entityType, alias);
                        sql.Append(", 'UTC')");
                    }

                    break;
                case SqlDatePart.TimeOfDay:
                    sql.Append("CAST(");
                    Emit(sql, node.Inner, entityType, alias);
                    sql.Append(" AT TIME ZONE 'UTC' AS time)");
                    break;
                case SqlDatePart.TotalSeconds:
                    sql.Append("date_part('epoch', ");
                    Emit(sql, node.Inner, entityType, alias);
                    sql.Append(')');
                    break;
                case SqlDatePart.TotalMinutes:
                case SqlDatePart.TotalHours:
                case SqlDatePart.TotalDays:
                    sql.Append("date_part('epoch', ");
                    Emit(sql, node.Inner, entityType, alias);
                    sql.Append(") / ").Append(node.Part is SqlDatePart.TotalMinutes ? "60.0" : node.Part is SqlDatePart.TotalHours ? "3600.0" : "86400.0");
                    break;
                case SqlDatePart.Days:
                    sql.Append("floor(date_part('day', ");
                    Emit(sql, node.Inner, entityType, alias);
                    sql.Append("))::int");
                    break;
                case SqlDatePart.Hours:
                    sql.Append("floor(date_part('hour', ");
                    Emit(sql, node.Inner, entityType, alias);
                    sql.Append("))::int");
                    break;
                default:
                    sql.Append("date_part('").Append(DatePartName(node.Part)).Append("', ");
                    Emit(sql, node.Inner, entityType, alias);
                    if (clr is System.Type t && (t == typeof(DateTime) || t == typeof(DateTimeOffset)))
                    {
                        sql.Append(" AT TIME ZONE 'UTC'");
                    }

                    sql.Append(")::int");
                    break;
            }
        }

        private static string DatePartName(SqlDatePart part) => part switch
        {
            SqlDatePart.Year => "year",
            SqlDatePart.Month => "month",
            SqlDatePart.Day => "day",
            SqlDatePart.Hour => "hour",
            SqlDatePart.Minute => "minute",
            SqlDatePart.Second => "second",
            _ => throw new NotSupportedException($"Date part '{part}' has no date_part name.")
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
                    sql.Append("CHAR_LENGTH(");
                    EmitArg(sql, method, 0, entityType, alias);
                    sql.Append(')');
                    break;

                case "SUBSTRING" when method.Args.Count == 3:
                    // PostgreSQL: SUBSTRING(x FROM s FOR n)
                    sql.Append("SUBSTRING(");
                    Emit(sql, method.Args[0], entityType, alias);
                    sql.Append(" FROM ");
                    Emit(sql, method.Args[1], entityType, alias);
                    sql.Append(" FOR ");
                    Emit(sql, method.Args[2], entityType, alias);
                    sql.Append(')');
                    break;

                case "SUBSTRING":
                    // PostgreSQL: SUBSTRING(x FROM s)
                    sql.Append("SUBSTRING(");
                    Emit(sql, method.Args[0], entityType, alias);
                    sql.Append(" FROM ");
                    Emit(sql, method.Args[1], entityType, alias);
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
                    sql.Append("ROUND(");
                    EmitArgs(sql, method, entityType, alias);
                    sql.Append(')');
                    break;

                case "ROUND" when method.Args.Count == 2:
                    sql.Append("ROUND(");
                    EmitArgs(sql, method, entityType, alias);
                    sql.Append(')');
                    break;

                case "ROUND" when method.Args.Count == 3:
                    // SQL Server ROUND(x, digits, 1) means truncate; PG equivalent is TRUNC(x, digits).
                    // Third arg is the truncate-flag; ignore its value (never emitted).
                    sql.Append("TRUNC(");
                    Emit(sql, method.Args[0], entityType, alias);
                    sql.Append(", ");
                    Emit(sql, method.Args[1], entityType, alias);
                    sql.Append(')');
                    break;

                case "LEAST" when method.Args.Count == 2:
                    sql.Append("LEAST(");
                    EmitArgs(sql, method, entityType, alias);
                    sql.Append(')');
                    break;

                case "GREATEST" when method.Args.Count == 2:
                    sql.Append("GREATEST(");
                    EmitArgs(sql, method, entityType, alias);
                    sql.Append(')');
                    break;

                default:
                    throw new NotSupportedException($"Method '{method.Method}' is not supported for PostgreSQL generation.");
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
            SqlLikeKind.Contains => $"%{EscapeLike(raw)}%",
            SqlLikeKind.StartsWith => $"{EscapeLike(raw)}%",
            SqlLikeKind.EndsWith => $"%{EscapeLike(raw)}",
            SqlLikeKind.Like => raw,
            _ => throw new NotSupportedException($"SqlLikeKind '{kind}' is not supported.")
        };

        private static string EscapeLike(string pattern)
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
        // in NOT (...): the wrapper is wrong for nullable columns in both directions,
        // and a <> ALL rewrite would diverge from = ANY semantics. Only a NOT whose
        // direct inner is an IN distributes; deeper NOTs keep the wrapper.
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

            // v1 byte[]-element lists stay multi-param (base64 does not round-trip);
            // everything else is one typed array param (always-ANY, §4.3).
            if (LargeListHelper.IsByteArrayElementList(inNode.Values))
            {
                EmitOperand(); sql.Append(" IN (");
                for (var i = 0; i < nonNulls.Count; i++)
                {
                    if (i > 0) sql.Append(", ");
                    EmitValue(sql, nonNulls[i]);
                }

                sql.Append(')');
            }
            else
            {
                EmitOperand(); sql.Append(" = ANY (");
                EmitValue(sql, NpgsqlLargeList.BuildTypedArray(inNode.ScalarProperty!, nonNulls));
                sql.Append(')');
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

            if (LargeListHelper.IsByteArrayElementList(inNode.Values))
            {
                EmitOperand(); sql.Append(" NOT IN (");
                for (var i = 0; i < nonNulls.Count; i++)
                {
                    if (i > 0) sql.Append(", ");
                    EmitValue(sql, nonNulls[i]);
                }

                sql.Append(')');
            }
            else
            {
                sql.Append("NOT ("); EmitOperand(); sql.Append(" = ANY (");
                EmitValue(sql, NpgsqlLargeList.BuildTypedArray(inNode.ScalarProperty!, nonNulls));
                sql.Append("))");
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
            var col = alias is not null
                ? Quote(alias) + "." + Quote(ModelBinder.GetColumnName(empty.Property, entityType))
                : Quote(ModelBinder.GetColumnName(empty.Property, entityType));

            if (empty.Negated)
            {
                sql.Append("NOT ");
            }

            sql.Append('(').Append(col).Append(" IS NULL OR ").Append(col).Append(" = '')");
        }
    }
}