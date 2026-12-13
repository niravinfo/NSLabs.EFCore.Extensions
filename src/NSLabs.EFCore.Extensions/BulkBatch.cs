using System.Diagnostics;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using NSLabs.EFCore.Extensions.DependencyInjection;
using NSLabs.EFCore.Extensions.Diagnostics;
using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions;

public sealed class BulkBatch(DbContext context) : IBulkBatch
{
    private readonly DbContext _context = context ?? throw new ArgumentNullException(nameof(context));

    // SAFETY S2: presizing never changes order
    private readonly List<BoundOperation> _operations = new(8);

    internal IReadOnlyList<BoundOperation> Operations => _operations;

    public IBulkBatch Update<TEntity>(Action<UpdateOperationBuilder<TEntity>> configure) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new UpdateOperationBuilder<TEntity>();
        configure(builder);
        _operations.Add(BindUpdate(builder));
        return this;
    }

    public IBulkBatch Update<TEntity>(IEnumerable<TEntity> rows) where TEntity : class
        => BindEntityRows(rows, match: null, update: true);

    public IBulkBatch Update<TEntity>(IEnumerable<TEntity> rows, Expression<Func<TEntity, TEntity, bool>> match) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(match);
        return BindEntityRows(rows, match, update: true);
    }

    public IBulkBatch Upsert<TEntity>(Action<UpsertOperationBuilder<TEntity>> configure) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new UpsertOperationBuilder<TEntity>();
        configure(builder);
        _operations.Add(BindUpsert(builder));
        return this;
    }

    public IBulkBatch Delete<TEntity>(Action<DeleteOperationBuilder<TEntity>> configure) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new DeleteOperationBuilder<TEntity>();
        configure(builder);
        _operations.Add(BindDelete(builder));
        return this;
    }

    public Task<BulkExecuteResult> ExecuteAsync(CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(ResolveEffective(_context, explicitOptions: null), cancellationToken);

    public Task<BulkExecuteResult> ExecuteAsync(BulkExecuteOptions options, CancellationToken cancellationToken = default)
    {
        ValidateOptions(options);
        return ExecuteCoreAsync(options, cancellationToken);
    }

    /// <summary>
    /// The single definition of "these options are usable". Shared with
    /// <see cref="BulkBatchExtensions"/>, which must reject bad options <em>before</em>
    /// invoking the user's <c>build</c>/<c>configure</c> callback.
    /// </summary>
    internal static void ValidateOptions(BulkExecuteOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // No defensive copy: the caller's instance is used directly (validated, then read).
        // Contract: do not mutate it while the returned task is in flight; sharing a
        // read-only instance across calls and threads is safe.
        options.Validate();
    }

    internal static BulkExecuteOptions ResolveEffective(DbContext context, BulkExecuteOptions? explicitOptions)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Explicit object = full replacement (back-compat). Validated on entry, then used
        // directly with no defensive copy (see contract on ExecuteAsync): the common
        // high-throughput pattern of one shared read-only instance stays allocation-free.
        if (explicitOptions is not null)
        {
            explicitOptions.Validate();
            return explicitOptions;
        }

        // Default path: per-DbContext snapshot by direct read-only reference (no clone,
        // no validation: validated once in the extension constructor and immutable since),
        // else factory defaults (valid by construction). Resolved here, at execution
        // time, never at batch-construction time.
        return context.GetService<IDbContextOptions>()
            ?.FindExtension<BulkExecuteOptionsExtension>()
            ?.SnapshotRef
            ?? new BulkExecuteOptions();
    }

    internal static BulkInstrumentationOptions ResolveInstrumentationEffective()
    {
        // Process-wide policy set via services.AddNSLabsBulkInstrumentation(...)
        // or BulkInstrumentation.Configure(...); else factory defaults (valid by
        // construction). Independent of DbContext configuration and
        // of any explicit per-call BulkExecuteOptions.
        return BulkInstrumentation.SnapshotRef;
    }

    private async Task<BulkExecuteResult> ExecuteCoreAsync(BulkExecuteOptions options, CancellationToken cancellationToken)
    {

        if (_operations.Count == 0)
        {
            return BulkExecuteResult.Empty;
        }

        ValidateUniqueUpsertKeys(_operations);

        var providerName = _context.Database.ProviderName;
        var provider = BulkProviderRegistry.Resolve(providerName);
        if (provider is null)
        {
            throw new NotSupportedException(
                $"Provider '{providerName}' is not supported. Ensure the matching NSLabs.EFCore.Extensions.* provider package is referenced (e.g. NSLabs.EFCore.Extensions.SqlServer for SQL Server).");
        }

        var chunks = provider.Generate(_operations, options.MaxParametersPerCommand, _context);

        // Observability prelude: zero-cost when nobody listens.
        // Logger is resolved once from the context's ILoggerFactory (ambient, zero-config:
        // LogTo / AddDbContext factory apply automatically; no-op when unconfigured).
        // Instrumentation policy is resolved only when tracing (active ActivityListener).
        // The whole block is defensive so observability can never fail the batch.
        ILogger? logger = null;
        BulkInstrumentationOptions? instrumentation = null;
        var tracing = false;
        try
        {
            try
            {
                logger = _context.GetService<ILoggerFactory>()?.CreateLogger(BulkLoggerCategory.Name);
            }
            catch
            {
                logger = null;
            }

            tracing = BulkExecuteTelemetry.Source.HasListeners();
            if (tracing)
            {
                instrumentation = ResolveInstrumentationEffective();
            }
        }
        catch
        {
            logger = null;
            instrumentation = null;
            tracing = false;
        }

        // Hoisted IsEnabled checks: each is one virtual call, evaluated once per batch.
        // All argument building below is inside these guards: no counting, no
        // database-name lookup, no Stopwatch when disabled.
        var isDebugEnabled = logger?.IsEnabled(LogLevel.Debug) == true;
        var isInformationEnabled = logger?.IsEnabled(LogLevel.Information) == true;

        string? databaseName = null;
        int updateCount = 0;
        int upsertCount = 0;
        int deleteCount = 0;
        Stopwatch? stopwatch = null;

        if (isDebugEnabled || isInformationEnabled)
        {
            try
            {
                var name = _context.Database.GetDbConnection().Database;
                if (!string.IsNullOrEmpty(name))
                {
                    databaseName = name;
                }
            }
            catch
            {
                databaseName = null;
            }
        }

        if (isDebugEnabled)
        {
            // EF Core pattern: manual loop vs LINQ Count+Where; no allocations.
            for (var i = 0; i < _operations.Count; i++)
            {
                switch (_operations[i].Kind)
                {
                    case BulkOperationKind.Update: updateCount++; break;
                    case BulkOperationKind.Upsert: upsertCount++; break;
                    case BulkOperationKind.Delete: deleteCount++; break;
                }
            }

            BulkExecuteLoggingDefinitions.BulkExecuteStarting(
                logger!,
                _operations.Count,
                updateCount,
                upsertCount,
                deleteCount,
                chunks.Count,
                providerName,
                databaseName);
        }

        // Elapsed time is only needed for the Information completion event.
        // No Stopwatch allocation when completion logging is off.
        if (isInformationEnabled)
        {
            stopwatch = Stopwatch.StartNew();
        }

        using var batchScope = BulkExecuteTelemetry.StartBatchScope(
            _context, providerName, _operations, options, instrumentation, chunks);

        try
        {
            var counts = await provider.ExecuteAsync(_context, chunks, _operations, options, logger, cancellationToken).ConfigureAwait(false);

            // EF Core pattern: manual loop vs LINQ Select+Sum
            var operationResults = new OperationResult[_operations.Count];
            var total = 0;
            for (var i = 0; i < _operations.Count; i++)
            {
                var op = _operations[i];
                var affected = counts.GetValueOrDefault(op.GlobalIndex);
                total += affected;
                operationResults[i] = new OperationResult(op.EntityType.DisplayName(), affected);
            }

            batchScope?.SetTotalRows(total);

            if (isInformationEnabled)
            {
                BulkExecuteLoggingDefinitions.BulkExecuteExecuted(
                    logger!,
                    _operations.Count,
                    total,
                    stopwatch?.ElapsedMilliseconds ?? 0,
                    chunks.Count,
                    providerName,
                    databaseName);
            }

            return new BulkExecuteResult
            {
                TotalRowsAffected = total,
                Operations = operationResults
            };
        }
        catch (Exception ex)
        {
            batchScope?.SetError(ex);

            if (logger?.IsEnabled(LogLevel.Error) == true)
            {
                BulkExecuteLoggingDefinitions.BulkExecuteFailed(
                    logger!,
                    ex,
                    _operations.Count,
                    providerName);
            }

            throw;
        }
    }

    internal static void ValidateUniqueUpsertKeys(IReadOnlyList<BoundOperation> operations)
    {
        // SAFETY S9: presizing never changes duplicate detection logic
        var buckets = new Dictionary<(string Table, string Shape), Dictionary<UpsertKey, (int OpIndex, int RowIndex)>>(operations.Count);

        foreach (var operation in operations)
        {
            if (operation.Kind != BulkOperationKind.Upsert || operation.UpsertSpec is not { } spec)
            {
                continue;
            }

            var table = operation.EntityType.GetTableName() ?? operation.EntityType.DisplayName();

            // EF Core pattern: manual StringBuilder vs string.Join+LINQ
            string shape;
            {
                var sb = new System.Text.StringBuilder();
                for (var s = 0; s < spec.ConflictProperties.Count; s++)
                {
                    if (s > 0) sb.Append('|');
                    sb.Append(spec.ConflictProperties[s].Name);
                }
                shape = sb.ToString();
            }

            var bucket = buckets.TryGetValue((table, shape), out var existing)
                ? existing
                : buckets[(table, shape)] = new Dictionary<UpsertKey, (int OpIndex, int RowIndex)>(spec.Rows.Count);

            for (var rowIndex = 0; rowIndex < spec.Rows.Count; rowIndex++)
            {
                var key = new UpsertKey(spec.Rows[rowIndex].KeyValues); if (bucket.TryGetValue(key, out var collision))
                {
                    throw new InvalidOperationException(
                        $"Duplicate upsert match-key on '{table}' between operation #{collision.OpIndex} (row {collision.RowIndex}) " +
                        $"and operation #{operation.GlobalIndex} (row {rowIndex}). Bulk batch cannot affect the same row twice in one batch.");
                }

                bucket[key] = (operation.GlobalIndex, rowIndex);
            }
        }
    }

    private sealed class UpsertKey(IReadOnlyList<object?> values)
    {
        private readonly IReadOnlyList<object?> _values = values;

        // EF Core pattern: HashCode struct (avoids 17*31 overflow bias, handles null correctly)
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var value in _values)
            {
                hash.Add(value);
            }

            return hash.ToHashCode();
        }

        public override bool Equals(object? obj)
        {
            if (obj is not UpsertKey other || _values.Count != other._values.Count)
            {
                return false;
            }

            // Manual loop vs SequenceEqual; avoids enumerator allocation, EF Core hot-path pattern
            for (var i = 0; i < _values.Count; i++)
            {
                if (!EqualityComparer<object?>.Default.Equals(_values[i], other._values[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private BoundOperation BindUpdate<TEntity>(UpdateOperationBuilder<TEntity> builder) where TEntity : class
    {
        var entityType = ModelBinder.ResolveEntityType<TEntity>(_context.Model);
        var operation = CreateOperation(BulkOperationKind.Update, entityType);

        if (builder.Predicate is null)
        {
            throw new InvalidOperationException($"Update operation #{operation.GlobalIndex} on '{entityType.DisplayName()}' requires Where(...).");
        }

        operation.PredicateParts.Add(LinqPredicateTranslator.Translate(builder.Predicate, entityType, builder.Predicate.Parameters[0]));

        var tracker = new ModelBinder.SetTargetTracker(BulkOperationKind.Update, operation.GlobalIndex, entityType);
        foreach (var (selector, value, valueExpression) in builder.Sets)
        {
            var target = ModelBinder.ResolveSetTarget(selector, entityType);
            tracker.Add(target, verb: "Set");

            if (target.Property is null)
            {
                // Whole JSON container document: serialized at bind time; the container has
                // no IProperty, so the target travels as the container column name.
                if (valueExpression is not null)
                {
                    throw new NotSupportedException(
                        $"Computed SET expressions are not supported for the whole JSON container '{target.ContainerColumnName}'; pass a container instance (or null) instead.");
                }

                operation.Assignments.Add(new BoundAssignment
                {
                    ContainerColumnName = target.ContainerColumnName,
                    Value = ModelBinder.SerializeJsonDocument(target.ContainerType, value, target.ContainerIsCollection)
                });
                continue;
            }

            if (target.ContainerColumnName is not null)
            {
                // Per-path JSON_MODIFY patch: the terminal scalar drives writability +
                // value conversion, exactly like a plain column target.
                ModelBinder.EnsureWritable(target.Property);
                if (valueExpression is not null)
                {
                    var sqlNode = SetExpressionTranslator.TranslatePatchValue(valueExpression, entityType, valueExpression.Parameters[0]);
                    ValidateComputedAssignmentType(target.Property, valueExpression);
                    NormalizeComputedParameters(sqlNode);
                    operation.Assignments.Add(new BoundAssignment
                    {
                        Property = target.Property,
                        ContainerColumnName = target.ContainerColumnName,
                        JsonPatchPath = target.JsonPatchPath,
                        ValueExpression = sqlNode
                    });
                }
                else
                {
                    operation.Assignments.Add(new BoundAssignment
                    {
                        Property = target.Property,
                        ContainerColumnName = target.ContainerColumnName,
                        JsonPatchPath = target.JsonPatchPath,
                        Value = ModelBinder.ConvertToProvider(target.Property, value)
                    });
                }
                continue;
            }

            if (valueExpression is not null)
            {
                ModelBinder.EnsureWritable(target.Property);
                var sqlNode = SetExpressionTranslator.Translate(valueExpression, entityType, valueExpression.Parameters[0]);
                ValidateComputedAssignmentType(target.Property, valueExpression);
                NormalizeComputedParameters(sqlNode);
                operation.Assignments.Add(new BoundAssignment { Property = target.Property, ValueExpression = sqlNode });
            }
            else
            {
                operation.Assignments.Add(ModelBinder.CreateAssignment(target.Property, value));
            }
        }

        if (operation.Assignments.Count == 0)
        {
            throw new InvalidOperationException($"Update operation #{operation.GlobalIndex} on '{entityType.DisplayName()}' has no Set(...) assignments.");
        }

        ModelBinder.AddDiscriminatorPart(operation);
        return operation;
    }

    private BoundOperation BindDelete<TEntity>(DeleteOperationBuilder<TEntity> builder) where TEntity : class
    {
        var entityType = ModelBinder.ResolveEntityType<TEntity>(_context.Model);
        var operation = CreateOperation(BulkOperationKind.Delete, entityType);

        if (builder.Predicate is null)
        {
            throw new InvalidOperationException($"Delete operation #{operation.GlobalIndex} on '{entityType.DisplayName()}' requires Where(...).");
        }

        operation.PredicateParts.Add(LinqPredicateTranslator.Translate(builder.Predicate, entityType, builder.Predicate.Parameters[0]));
        ModelBinder.AddDiscriminatorPart(operation);
        return operation;
    }

    // F1: flattened (complex/owned) insert value. A null container instance binds NULL -
    // there is no client-side fallback; a NOT NULL column then fails in the database.
    private static object? ReadFlattened(
        Func<object, object?> containerGetter,
        ModelBinder.MemberAccessor accessor,
        object instance)
    {
        var container = containerGetter(instance);
        return container is null ? null : accessor.Convert(accessor.Read(container));
    }

    private BoundOperation BindUpsert<TEntity>(UpsertOperationBuilder<TEntity> builder) where TEntity : class
    {
        var entityType = ModelBinder.ResolveEntityType<TEntity>(_context.Model);
        var operation = CreateOperation(BulkOperationKind.Upsert, entityType);

        var conflictProperties = builder.ConflictTarget is not null
            ? ResolveConflictProperties(builder.ConflictTarget, entityType)
            : entityType.FindPrimaryKey()?.Properties.ToList()
              ?? throw new InvalidOperationException(
                  $"Upsert operation #{operation.GlobalIndex} on '{entityType.DisplayName()}' requires MatchOn(...) because the entity has no primary key.");

        var discriminator = entityType.FindDiscriminatorProperty();
        object? discriminatorValue = null;
        if (discriminator is not null)
        {
            discriminatorValue = entityType.GetDiscriminatorValue()
                ?? throw new InvalidOperationException(
                    $"Entity '{entityType.DisplayName()}' has a discriminator but no concrete discriminator value; upsert requires a leaf entity type.");
        }

        // EF Core pattern: HashSet for Contains check vs List.Contains O(n)
        var insertColumnsSet = new HashSet<IProperty>(conflictProperties);
        var insertColumns = new List<IProperty>(conflictProperties.Count + 8);
        for (var i = 0; i < conflictProperties.Count; i++)
        {
            insertColumns.Add(conflictProperties[i]);
        }

        foreach (var property in entityType.GetProperties())
        {
            // Insert columns allow non-store-generated primary keys (natural-key upserts);
            // store-generated columns (identity/computed) are always database-managed.
            if (!ModelBinder.IsInsertBindable(property) || !insertColumnsSet.Add(property))
            {
                continue;
            }

            insertColumns.Add(property);
        }

        // F1 fix: models with flattened members (complex properties like Item.Details,
        // table-splitting owned navigations like Customer.Profile) carry their value
        // columns in the INSERT payload too; otherwise NOT NULL flattened columns abort
        // even matching upserts (SQLite evaluates INSERT constraints before the conflict
        // action). JSON-mapped containers stay excluded by design (see GetFlattenedInsertColumns).
        var flattenedInsertColumns = ModelBinder.GetFlattenedInsertColumns(entityType);
        for (var i = 0; i < flattenedInsertColumns.Count; i++)
        {
            var column = flattenedInsertColumns[i];
            if (insertColumnsSet.Add(column.Property))
            {
                insertColumns.Add(column.Property);
            }
        }

        if (discriminator is not null && insertColumnsSet.Add(discriminator))
        {
            insertColumns.Add(discriminator);
        }

        var tracker = new ModelBinder.SetTargetTracker(BulkOperationKind.Upsert, operation.GlobalIndex, entityType);
        var conflictSetForCheck = new HashSet<IProperty>(conflictProperties);
        foreach (var (selector, value, valueExpression) in builder.Sets)
        {
            var target = ModelBinder.ResolveSetTarget(selector, entityType);

            // Conflict columns are always scalar columns; JSON targets can never be one.
            if (target.Property is not null && conflictSetForCheck.Contains(target.Property))
            {
                throw new InvalidOperationException(
                    $"Upsert operation #{operation.GlobalIndex} on '{entityType.DisplayName()}': Update(...) cannot target conflict column '{target.Property.Name}'.");
            }

            tracker.Add(target, verb: "Update");

            if (target.Property is null)
            {
                // Whole JSON container document (matched update): serialized at bind time.
                if (valueExpression is not null)
                {
                    throw new NotSupportedException(
                        $"Computed update expressions are not supported for the whole JSON container '{target.ContainerColumnName}'; pass a container instance (or null) instead.");
                }

                operation.Assignments.Add(new BoundAssignment
                {
                    ContainerColumnName = target.ContainerColumnName,
                    Value = ModelBinder.SerializeJsonDocument(target.ContainerType, value, target.ContainerIsCollection)
                });
                continue;
            }

            if (target.ContainerColumnName is not null)
            {
                ModelBinder.EnsureWritable(target.Property);
                if (valueExpression is not null)
                {
                    var sqlNode = SetExpressionTranslator.TranslatePatchValue(valueExpression, entityType, valueExpression.Parameters[0]);
                    ValidateComputedAssignmentType(target.Property, valueExpression);
                    NormalizeComputedParameters(sqlNode);
                    operation.Assignments.Add(new BoundAssignment
                    {
                        Property = target.Property,
                        ContainerColumnName = target.ContainerColumnName,
                        JsonPatchPath = target.JsonPatchPath,
                        ValueExpression = sqlNode
                    });
                }
                else
                {
                    operation.Assignments.Add(new BoundAssignment
                    {
                        Property = target.Property,
                        ContainerColumnName = target.ContainerColumnName,
                        JsonPatchPath = target.JsonPatchPath,
                        Value = ModelBinder.ConvertToProvider(target.Property, value)
                    });
                }
                continue;
            }

            if (valueExpression is not null)
            {
                ModelBinder.EnsureWritable(target.Property);
                var sqlNode = SetExpressionTranslator.Translate(valueExpression, entityType, valueExpression.Parameters[0]);
                ValidateComputedAssignmentType(target.Property, valueExpression);
                NormalizeComputedParameters(sqlNode);
                operation.Assignments.Add(new BoundAssignment { Property = target.Property, ValueExpression = sqlNode });
            }
            else
            {
                operation.Assignments.Add(ModelBinder.CreateAssignment(target.Property, value));
            }
        }

        // Explicit Update(...) values form the matched-update payload; otherwise the full row
        // (minus conflict and generated columns) is written back (EF Core pattern: manual loop + HashSet for Contains)
        List<IProperty> updateColumns;
        if (builder.Sets.Count > 0)
        {
            updateColumns = [];
        }
        else
        {
            var conflictSet = new HashSet<IProperty>(conflictProperties);
            updateColumns = new List<IProperty>(insertColumns.Count);
            for (var i = 0; i < insertColumns.Count; i++)
            {
                var col = insertColumns[i];
                if (ModelBinder.IsBindableScalar(col) && !conflictSet.Contains(col))
                {
                    updateColumns.Add(col);
                }
            }
        }

        var hasMatchedUpdatePayload = builder.Sets.Count > 0 || updateColumns.Count > 0;

        var spec = new BoundUpsertSpec
        {
            ConflictProperties = conflictProperties,
            InsertColumns = insertColumns,
            UpdateColumns = updateColumns
        };

        if (builder.Guard is not null)
        {
            if (!hasMatchedUpdatePayload)
            {
                throw new InvalidOperationException(
                    $"Upsert operation #{operation.GlobalIndex} on '{entityType.DisplayName()}': UpdateWhen(...) guards the matched update, but there is nothing to update; add Update(...) or non-key columns.");
            }

            spec.Guard = LinqPredicateTranslator.Translate(builder.Guard, entityType, builder.Guard.Parameters[0]);
        }

        // Resolution hoisted out of the row loop: accessors are resolved once per batch
        // (model-scoped, immutable) so the per-row path never touches metadata lookups.
        // The discriminator column (when present) is a shadow property: its value is the
        // fixed discriminator value, so it needs no getter.
        // Note: because accessors are now created eagerly per batch, an invalid insert
        // column (e.g. a shadow property other than the discriminator) fails at bind time
        // even for zero-row batches instead of on the first row. This is an intentional and
        // design-aligned error-timing change (resolution once per operation).
        // One per-column value reader per batch: root columns read straight from the row;
        // flattened columns resolve their container instance first (a null container,
        // e.g. an unset optional owned navigation, binds NULL, and any resulting NOT NULL
        // violation surfaces from the database by design); the discriminator column (a
        // shadow property, null accessor) writes the fixed already-converted value.
        var flattenedByProperty = new Dictionary<IProperty, ModelBinder.FlattenedInsertColumn>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < flattenedInsertColumns.Count; i++)
        {
            flattenedByProperty[flattenedInsertColumns[i].Property] = flattenedInsertColumns[i];
        }

        var insertReaders = new (IProperty Property, Func<object, object?>? ReadValue)[insertColumns.Count];
        object? discriminatorResolvedValue = discriminator is null ? null : ModelBinder.ConvertToProvider(discriminator, discriminatorValue);
        for (var i = 0; i < insertColumns.Count; i++)
        {
            var property = insertColumns[i];
            if (ReferenceEquals(property, discriminator))
            {
                insertReaders[i] = (property, null);
            }
            else if (flattenedByProperty.TryGetValue(property, out var flattened))
            {
                var containerGetter = flattened.ContainerGetter;
                var accessor = flattened.Accessor;
                insertReaders[i] = (property, instance => ReadFlattened(containerGetter, accessor, instance));
            }
            else
            {
                var accessor = ModelBinder.CreateMemberAccessor(property);
                insertReaders[i] = (property, instance => accessor.Convert(accessor.Read(instance)));
            }
        }

        foreach (var row in builder.Rows)
        {
            var insertValues = new List<BoundAssignment>(insertColumns.Count);
            var instance = row!;
            foreach (var (property, readValue) in insertReaders)
            {
                // A null reader marks the discriminator column (a shadow property):
                // its value is the fixed, already-converted discriminator value.
                insertValues.Add(new BoundAssignment
                {
                    Property = property,
                    Value = readValue is null ? discriminatorResolvedValue : readValue(instance)
                });
            }

            // EF Core pattern: conflict columns are prefix of insertColumns -> direct index, no LINQ First scan
            var keyValues = new object?[conflictProperties.Count];
            for (var i = 0; i < conflictProperties.Count; i++)
            {
                keyValues[i] = insertValues[i].Value;
            }

            spec.Rows.Add(new BoundUpsertRow { InsertValues = insertValues, KeyValues = keyValues });
        }

        operation.UpsertSpec = spec;
        return operation;
    }

    private IBulkBatch BindEntityRows<TEntity>(IEnumerable<TEntity>? rows, Expression<Func<TEntity, TEntity, bool>>? match, bool update) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(rows);

        var materialized = rows as ICollection<TEntity> ?? rows.ToList();
        if (materialized.Count == 0)
        {
            return this;
        }

        var entityType = ModelBinder.ResolveEntityType<TEntity>(_context.Model);
        var primaryKey = entityType.FindPrimaryKey()
            ?? throw new InvalidOperationException($"Entity '{entityType.DisplayName()}' has no primary key; entity-style updates require one or an explicit match expression.");

        // EF Core pattern: manual loop vs LINQ Where+ToArray
        var bindableList = new List<IProperty>();
        foreach (var p in entityType.GetProperties())
        {
            if (ModelBinder.IsBindableScalar(p))
            {
                bindableList.Add(p);
            }
        }

        var bindableProperties = bindableList.ToArray();

        // Resolution hoisted out of the row loop (see CreateMemberAccessor): the hot path
        // below only invokes immutable delegates per row. Accessors are resolved lazily so
        // paths that never use them (delete-only, explicit match) pay no resolution cost.
        var keyAccessors = match is null
            ? primaryKey.Properties.Select(static p => (Property: p, Accessor: ModelBinder.CreateMemberAccessor(p))).ToArray()
            : [];
        var bindableAccessors = update
            ? bindableProperties.Select(static p => (Property: p, Accessor: ModelBinder.CreateMemberAccessor(p))).ToArray()
            : [];

        // Flattened value columns (complex properties, table-sharing owned navigations)
        // are not root properties, so GetProperties() above never enumerates them and an
        // entity-row update would silently keep their old DB values. Reuse the upsert
        // payload enumeration/readers, filtered to bindable scalars exactly like the root
        // list (and upsert's full-row matched-update list). JSON-mapped (ToJson) containers
        // stay excluded by design: the helper skips them, the same boundary as the upsert
        // INSERT payload; write a JSON container via Set(x => x.Contact, ...) instead.
        // Resolved once per batch and only for updates, so models without flattened
        // members pay a one-time empty enumeration here, never per-row work.
        ModelBinder.FlattenedInsertColumn[] flattenedColumns = [];
        if (update)
        {
            var flattenedColumnsList = new List<ModelBinder.FlattenedInsertColumn>();
            foreach (var column in ModelBinder.GetFlattenedInsertColumns(entityType))
            {
                if (ModelBinder.IsBindableScalar(column.Property))
                {
                    flattenedColumnsList.Add(column);
                }
            }

            flattenedColumns = flattenedColumnsList.ToArray();
        }

        // Hoisted out of the per-row loop: resolves every mapped property through the EF
        // model and fixes the And/Or tree exactly once. Null when the match expression is
        // not a shape the plan models, in which case each row takes the rewrite below.
        var matchPlan = match is null
            ? null
            : EntityRowMatchPlan.TryCreate(match, entityType, match.Parameters[0], match.Parameters[1]);

        foreach (var row in materialized)
        {
            var operation = CreateOperation(update ? BulkOperationKind.Update : BulkOperationKind.Delete, entityType);

            if (match is null)
            {
                foreach (var (keyProperty, keyAccessor) in keyAccessors)
                {
                    operation.PredicateParts.Add(new SqlBinaryNode(
                        SqlBinaryOperator.Equal,
                        new SqlColumnNode(keyProperty),
                        new SqlParameterNode(keyAccessor.Convert(keyAccessor.Read(row!)))));
                }
            }
            else if (matchPlan is not null)
            {
                operation.PredicateParts.Add(matchPlan.Build(row!));
            }
            else
            {
                var rewrittenBody = ParameterReplacer.Replace(match.Body, match.Parameters[0], Expression.Constant(row, typeof(TEntity)));
                var rowPredicate = Expression.Lambda<Func<TEntity, bool>>(rewrittenBody, match.Parameters[1]);
                operation.PredicateParts.Add(LinqPredicateTranslator.Translate(rowPredicate, entityType, rowPredicate.Parameters[0]));
            }

            if (update)
            {
                foreach (var (property, accessor) in bindableAccessors)
                {
                    // Same as CreateAssignment minus the per-row re-resolution: values are
                    // still converted with the property's model-scoped converter. Writability
                    // is guaranteed by the IsBindableScalar filter that built this list
                    // (ValueGenerated.Never, non-shadow, has CLR member), so per-row
                    // EnsureWritable checks were redundant, not relied upon.
                    operation.Assignments.Add(new BoundAssignment
                    {
                        Property = property,
                        Value = accessor.Convert(accessor.Read(row!))
                    });
                }

                // Flattened columns after the root scalars (same order as the upsert
                // payload). ReadFlattened binds NULL for a null container; writability
                // is guaranteed by the IsBindableScalar filter above, as for root columns.
                foreach (var column in flattenedColumns)
                {
                    operation.Assignments.Add(new BoundAssignment
                    {
                        Property = column.Property,
                        Value = ReadFlattened(column.ContainerGetter, column.Accessor, row!)
                    });
                }
            }

            ModelBinder.AddDiscriminatorPart(operation);
            _operations.Add(operation);
        }

        return this;
    }

    private List<IProperty> ResolveConflictProperties(LambdaExpression conflictTarget, IEntityType entityType)
    {
        var body = conflictTarget.Body;

        if (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
        {
            body = convert.Operand;
        }

        if (body is MemberExpression member && member.Expression is ParameterExpression)
        {
            return [ResolveProperty(member, entityType)];
        }

        if (body is NewExpression { Members: not null } newExpression)
        {
            return newExpression.Members
                .Select(memberInfo => entityType.FindProperty(memberInfo)
                    ?? entityType.FindProperty(memberInfo.Name)
                    ?? throw new InvalidOperationException($"Conflict target property '{memberInfo.Name}' is not part of the model for '{entityType.DisplayName()}'."))
                .ToList();
        }

        throw new NotSupportedException("Conflict target must be x => x.Prop or x => new { x.A, x.B }.");
    }

    private static IProperty ResolveProperty(MemberExpression member, IEntityType entityType)
        => entityType.FindProperty(member.Member)
           ?? entityType.FindProperty(member.Member.Name)
           ?? throw new InvalidOperationException($"Property '{member.Member.Name}' is not part of the model for '{entityType.DisplayName()}'.");

    private BoundOperation CreateOperation(BulkOperationKind kind, IEntityType entityType)
        => new()
        {
            GlobalIndex = _operations.Count,
            Kind = kind,
            EntityType = entityType
        };

    private static void ValidateComputedAssignmentType(IProperty property, LambdaExpression valueExpression)
    {
        var targetType = property.ClrType;
        var exprType = valueExpression.ReturnType;

        // Allow exact match, nullable unwrapping, and numeric widening.
        if (targetType == exprType || targetType.IsAssignableFrom(exprType))
        {
            return;
        }

        var underlyingTarget = Nullable.GetUnderlyingType(targetType) ?? targetType;
        var underlyingExpr = Nullable.GetUnderlyingType(exprType) ?? exprType;

        if (underlyingTarget == underlyingExpr || underlyingTarget.IsAssignableFrom(underlyingExpr))
        {
            return;
        }

        // Allow implicit numeric conversions (int -> long, int -> decimal, etc.)
        if (IsNumericType(underlyingTarget) && IsNumericType(underlyingExpr))
        {
            return;
        }

        // Allow enum <-> underlying numeric
        if (underlyingTarget.IsEnum && IsNumericType(underlyingExpr))
        {
            return;
        }

        if (underlyingExpr.IsEnum && IsNumericType(underlyingTarget))
        {
            return;
        }

        if (underlyingTarget.IsEnum && underlyingExpr.IsEnum && underlyingTarget == underlyingExpr)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Computed SET expression type '{exprType.Name}' is not assignable to property '{property.Name}' of type '{targetType.Name}'.");
    }

    private static bool IsNumericType(Type type)
        => Type.GetTypeCode(type) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16
            or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64
            or TypeCode.Single or TypeCode.Double or TypeCode.Decimal;

    private static void NormalizeComputedParameters(SqlNode node)
    {
        switch (node)
        {
            case SqlParameterNode:
                break;
            case SqlBinaryNode binary:
                NormalizeComputedParameters(binary.Left);
                NormalizeComputedParameters(binary.Right);
                break;
            case SqlUnaryNode unary:
                NormalizeComputedParameters(unary.Inner);
                break;
            case SqlNotNode not:
                NormalizeComputedParameters(not.Inner);
                break;
            case SqlConditionalNode cond:
                NormalizeComputedParameters(cond.Test);
                NormalizeComputedParameters(cond.IfTrue);
                NormalizeComputedParameters(cond.IfFalse);
                break;
            case SqlCoalesceNode co:
                NormalizeComputedParameters(co.Left);
                NormalizeComputedParameters(co.Right);
                break;
            case SqlMethodCallNode method:
                foreach (var arg in method.Args)
                    NormalizeComputedParameters(arg);
                break;
            case SqlColumnNode:
            case SqlBooleanNode:
            case SqlNullCheckNode:
                break;
        }
    }
}
