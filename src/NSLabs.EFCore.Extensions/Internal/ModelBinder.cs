using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace NSLabs.EFCore.Extensions.Internal;

internal static class ModelBinder
{
    // Model-scoped caches (design doc "Caching & lifetime"): every cache whose key or value
    // references EF model metadata lives as a runtime annotation on the metadata object, so
    // cache lifetime == model lifetime and transient models are never pinned by statics.
    // Readonly after creation, never affect semantics (SAFETY S4,S5,S6).
    private const string TableNameKey = ModelScopedCache.KeyPrefix + "ModelBinder:TableName";

    private const string ColumnNameKey = ModelScopedCache.KeyPrefix + "ModelBinder:ColumnName";

    private const string GetterKey = ModelScopedCache.KeyPrefix + "ModelBinder:Getter";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<MemberInfo, Func<object, object?>> _memberGetterCache = new();

    private const string ConverterKey = ModelScopedCache.KeyPrefix + "ModelBinder:Converter";

    /// <summary>
    /// Wraps a possibly-null cached value: runtime annotation values must be non-null.
    /// </summary>
    private sealed record ConverterHolder(ValueConverter? Converter);

    /// <summary>
    /// A per-property, model-scoped pair of the compiled member getter and the provider
    /// converter. Resolved once per batch/plan and then applied per row, so the hot
    /// per-row path never touches metadata or annotation lookups (design doc: resolution
    /// happens at translate time, once per operation; never per row).
    /// Values are pure immutable delegates; no context or per-operation state.
    /// </summary>
    internal sealed record MemberAccessor(Func<object, object?> Getter, ValueConverter? Converter)
    {
        public object? Read(object instance) => Getter(instance);

        public object? Convert(object? value)
            => ModelBinder.ApplyConverter(Converter, value);
    }

    private sealed class ColumnNameStore
    {
        private readonly ConcurrentDictionary<IEntityType, string> _columns = new();

        public string GetOrAdd(IEntityType entityType, IProperty property)
            => _columns.GetOrAdd(entityType, static (et, p) =>
            {
                var table = StoreObjectIdentifier.Create(et, StoreObjectType.Table)
                    ?? throw new InvalidOperationException($"Cannot resolve table identifier for '{et.DisplayName()}'.");
                return p.GetColumnName(table)
                    ?? throw new InvalidOperationException($"Property '{p.Name}' has no column mapping on table '{table.DisplayName()}'.");
            }, property);
    }

    public static IEntityType ResolveEntityType<TEntity>(IModel model) where TEntity : class
        => model.FindEntityType(typeof(TEntity))
           ?? throw new InvalidOperationException(
               $"Entity '{typeof(TEntity).Name}' is not part of the DbContext model. Register it via DbSet<TEntity> or modelBuilder.Entity<{typeof(TEntity).Name}>().");

    public static string GetTableName(IEntityType entityType)
        => ModelScopedCache.GetOrAdd(entityType, TableNameKey, entityType, static et => et.GetTableName()
           ?? throw new InvalidOperationException($"Entity '{et.DisplayName()}' is not mapped to a relational table."));

    public static string GetColumnName(IProperty property, IEntityType entityType)
        => ModelScopedCache.GetOrAdd(property, ColumnNameKey, property, static _ => new ColumnNameStore())
            .GetOrAdd(entityType, property);

    /// <summary>
    /// The bound form of a Set/Update target: a scalar column, a whole JSON container
    /// document, or a path inside a JSON container. Pure immutable data resolved once
    /// per operation through <see cref="EntityMemberResolver"/>.
    /// </summary>
    internal readonly record struct SetTarget
    {
        /// <summary>
        /// Terminal scalar column property (ScalarColumn and Json-path targets); null for
        /// whole-container targets; the container column has no <see cref="IProperty"/>
        /// (Task 5 spike, EF 10.0.15/11.0.0), so it travels as <see cref="ContainerColumnName"/>.
        /// </summary>
        public IProperty? Property { get; init; }

        /// <summary>Container column name for JSON writes (whole-document and per-path); null otherwise.</summary>
        public string? ContainerColumnName { get; init; }

        /// <summary>
        /// The mapped owned/complex container type for whole-document writes (the
        /// <see cref="MemberResolution.NextType"/> of the whole-container terminal);
        /// null for scalar and per-path targets. Drives EF-parity serialization.
        /// </summary>
        public ITypeBase? ContainerType { get; init; }

        /// <summary>
        /// True when the whole-document target is a complex collection: the document is a
        /// JSON array of <see cref="ContainerType"/> elements, not a single object.
        /// </summary>
        public bool ContainerIsCollection { get; init; }

        /// <summary>Container-relative patch path ("$.City") for per-path writes; null for whole-document writes.</summary>
        public string? JsonPatchPath { get; init; }
    }

    public static SetTarget ResolveSetTarget(LambdaExpression selector, IEntityType entityType)
    {
        var body = UnwrapConvert(selector.Body);

        // Anonymous-type check first: its selector shape is also a chain-less member expression,
        // but x => new { ... } must keep the dedicated diagnostic.
        if (body is NewExpression newExpression && newExpression.Members is not null)
        {
            throw new NotSupportedException("Anonymous-type selectors are not valid here; use a single property selector like x => x.Prop.");
        }

        // Perf (gate-fix round): single root member (x => x.Prop) is the overwhelmingly
        // common SET target; resolve it with one cached hop and no chain list/walk.
        if (body is MemberExpression { Expression: ParameterExpression } root
            && ReferenceEquals(root.Expression, selector.Parameters[0]))
        {
            return ResolveSetTargetCore(selector, entityType, EntityMemberResolver.Resolve(entityType, root.Member), wholeHop: true);
        }

        var chain = new List<System.Reflection.MemberInfo>(2);
        if (body is MemberExpression member
            && EntityMemberResolver.TryExtractMemberChain(body, selector.Parameters[0], chain))
        {
            return ResolveSetTarget(selector, entityType, chain);
        }

        throw new NotSupportedException(
            $"Selector '{selector}' is not supported. Only direct member selectors like x => x.Prop are supported.");
    }

    private static SetTarget ResolveSetTarget(LambdaExpression selector, IEntityType entityType, List<System.Reflection.MemberInfo> chain)
    {
        return ResolveSetTargetCore(selector, entityType, EntityMemberResolver.ResolveChain(entityType, chain), wholeHop: false);
    }

    private static SetTarget ResolveSetTargetCore(LambdaExpression selector, IEntityType entityType, MemberResolution resolution, bool wholeHop)
    {
        // Single-hop normalization mirroring ResolveChain's whole-container terminal handling:
        // the container's own JsonPath segment is cleared so the switch below takes the
        // whole-container branch, exactly as a one-element chain resolves.
        if (wholeHop && resolution.Kind == MemberResolutionKind.ComplexMember && resolution.ContainerColumnName is not null)
        {
            resolution = resolution with { JsonPath = null };
        }

        switch (resolution.Kind)
        {
            case MemberResolutionKind.ScalarColumn:
                // Root property or flattened nested member: identical BoundAssignment as a root property.
                return new SetTarget { Property = resolution.ScalarProperty! };

            case MemberResolutionKind.JsonScalar:
            {
                // Per-path JSON write: the terminal scalar drives identity, writability and
                // value conversion; the container column carries the write target.
                var scalar = resolution.ScalarProperty!;

                // A primitive collection inside a JSON container is a JSON array, not a
                // scalar: the patch emits the value through the scalar converter channel
                // (the collection-to-JSON-text converter), which would store a JSON
                // string instead of an array. Reject at bind time; a whole-document
                // Set serializes the collection correctly.
                if (scalar.IsPrimitiveCollection)
                {
                    throw new NotSupportedException(
                        $"'{resolution.JsonPath}' inside JSON container '{resolution.ContainerColumnName}' is a primitive collection; " +
                        "per-path patches only support scalar members. Set the whole JSON container instead, e.g. Set(x => x.Contact, contact).");
                }

                return new SetTarget
                {
                    Property = scalar,
                    ContainerColumnName = resolution.ContainerColumnName!,
                    JsonPatchPath = resolution.JsonPath!
                };
            }

            case MemberResolutionKind.ComplexMember when resolution.ContainerColumnName is not null && resolution.JsonPath is not null:
                // A complex member nested inside a JSON container is the terminal: a whole
                // sub-document patch. Raw string insertion would not round-trip as JSON
                // (JSON_MODIFY needs a JSON_QUERY wrapper), so reject until that lands.
                throw new NotSupportedException(
                    $"'{resolution.JsonPath}' inside JSON container '{resolution.ContainerColumnName}' is a nested sub-document; " +
                    "set its scalar members per path instead, e.g. Set(x => x.Container.Member.Value, value).");

            case MemberResolutionKind.ComplexMember when resolution.ContainerColumnName is not null:
                // Whole JSON container document: SET [Contact] = <serialized POCO | NULL>.
                return new SetTarget { ContainerColumnName = resolution.ContainerColumnName, ContainerType = resolution.NextType, ContainerIsCollection = resolution.ContainerIsCollection };

            default:
                throw new NotSupportedException(
                    $"Selector '{selector}' is not supported as a SET target: {DescribeSetTargetFailure(resolution)}. " +
                    SetTargetHint);
        }
    }

    private static string DescribeSetTargetFailure(MemberResolution resolution)
        => resolution.Kind switch
        {
            MemberResolutionKind.ReferenceNavigation =>
                $"navigation '{resolution.Navigation!.Name}' targets another table",
            MemberResolutionKind.CollectionNavigation =>
                $"'{resolution.Navigation!.Name}' is a collection navigation",
            MemberResolutionKind.ComplexMember =>
                "it names a whole flattened container; set the terminal member instead, e.g. Set(x => x.Details.Street, value)",
            _ => throw new InvalidOperationException($"Unexpected SET-target resolution kind {resolution.Kind}.")
        };

    private const string SetTargetHint = "SET targets must resolve to a column of the entity's own table.";

    // Whole-document JSON writes serialize the instance at bind time, once per operation
    // (never per row), through JsonDocumentWritePlan: EF's own per-property
    // JsonValueReaderWriters (converters and provider formats included), EF JSON names and
    // EF's document layout — the same document EF writes for a ToJson() container. Null
    // members are written explicitly (EF fresh-document shape); shadow properties are
    // skipped. See JsonDocumentWritePlan and the DESIGN appendix.

    /// <summary>Serializes a whole-document JSON container write value (null stays null = SQL NULL).</summary>
    internal static object? SerializeJsonDocument(ITypeBase? containerType, object? value, bool isCollection = false)
    {
        if (value is null)
        {
            return null;
        }

        if (containerType is null)
        {
            throw new InvalidOperationException(
                "A whole-document JSON write has no container type metadata; this is an internal consistency error.");
        }

        if (isCollection)
        {
            if (value is string || value is not System.Collections.IEnumerable enumerable)
            {
                throw new InvalidOperationException(
                    $"Cannot serialize a value of type '{value.GetType().Name}' as JSON collection container '{containerType.ClrType.Name}'; " +
                    "whole-document writes of a complex collection require a collection of the mapped container type (EF serializes the declared shape).");
            }

            return JsonDocumentWritePlan.GetOrCreate(containerType).WriteArray(enumerable);
        }

        if (!containerType.ClrType.IsInstanceOfType(value))
        {
            throw new InvalidOperationException(
                $"Cannot serialize a value of type '{value.GetType().Name}' as JSON container '{containerType.ClrType.Name}'; " +
                "whole-document writes require an instance of the mapped container type (EF serializes the declared shape).");
        }

        return JsonDocumentWritePlan.GetOrCreate(containerType).Write(value);
    }

    /// <summary>
    /// Per-operation SET-target duplicate guard (pinned rules): the same scalar column twice
    /// throws; the same container path twice throws; whole-container + path on one container
    /// in one operation throws (either order); distinct paths on one container merge into one
    /// nested JSON_MODIFY chain at emission.
    /// </summary>
    internal struct SetTargetTracker
    {
        // Perf (gate-fix round 2): the common bind (1-3 scalar Sets, no JSON) must allocate
        // NOTHING here. Each of the four rule stores keeps its FIRST distinct item in an
        // inline field; a HashSet is constructed only when a SECOND distinct item of that
        // kind appears (falling back to the original set semantics for duplicates among
        // those). Membership semantics are unchanged: reference equality for columns
        // (HashSet<IProperty> default comparer), ordinal string equality for names/paths.
        // The diagnostic prefix string is built only when a rule is violated.
        private IProperty? _column0;
        private IProperty? _column1;
        private IProperty? _column2;
        private HashSet<IProperty>? _columns;
        private (string Container, string Path)? _path0;
        private HashSet<(string Container, string Path)>? _paths;
        private string? _containerWithPath0;
        private HashSet<string>? _containersWithPath;
        private string? _wholeDocument0;
        private HashSet<string>? _wholeDocuments;
        private readonly BulkOperationKind _kind;
        private readonly int _operationIndex;
        private readonly IEntityType _entityType;

        public SetTargetTracker(BulkOperationKind kind, int operationIndex, IEntityType entityType)
        {
            _kind = kind;
            _operationIndex = operationIndex;
            _entityType = entityType;
        }

        private string Prefix => $"{_kind} operation #{_operationIndex} on '{_entityType.DisplayName()}'";

        public void Add(in SetTarget target, string verb)
        {
            if (target.ContainerColumnName is null)
            {
                var property = target.Property!;
                if (!AddColumn(property))
                {
                    throw new InvalidOperationException(
                        $"{Prefix} assigns '{property.Name}' more than once; combine the calls into a single {verb}(...) per column.");
                }

                return;
            }

            if (target.JsonPatchPath is null)
            {
                if (ContainerHasPath(target.ContainerColumnName))
                {
                    ThrowMixed(target.ContainerColumnName);
                }

                if (!AddWholeDocument(target.ContainerColumnName))
                {
                    throw new InvalidOperationException(
                        $"{Prefix} assigns the whole JSON container '{target.ContainerColumnName}' more than once; " +
                        "combine the calls into a single Set(...) per container.");
                }

                return;
            }

            if (WholeDocumentSeen(target.ContainerColumnName))
            {
                ThrowMixed(target.ContainerColumnName);
            }

            AddContainerWithPath(target.ContainerColumnName);
            if (!AddPath((target.ContainerColumnName, target.JsonPatchPath)))
            {
                throw new InvalidOperationException(
                    $"{Prefix} assigns JSON path '{target.JsonPatchPath}' on container '{target.ContainerColumnName}' more than once; " +
                    "combine the calls into a single Set(...) per path.");
            }
        }

        private bool WholeDocumentSeen(string container)
            => _wholeDocument0 == container || _wholeDocuments?.Contains(container) == true;

        private bool ContainerHasPath(string container)
            => _containerWithPath0 == container || _containersWithPath?.Contains(container) == true;

        private bool AddColumn(IProperty property)
        {
            if (ReferenceEquals(_column0, property) || ReferenceEquals(_column1, property)
                || ReferenceEquals(_column2, property) || _columns?.Contains(property) == true)
            {
                return false;
            }

            if (_column0 is null)
            {
                _column0 = property;
                return true;
            }

            if (_column1 is null)
            {
                _column1 = property;
                return true;
            }

            if (_column2 is null)
            {
                _column2 = property;
                return true;
            }

            (_columns ??= new HashSet<IProperty>()).Add(property);
            return true;
        }

        private bool AddWholeDocument(string container)
        {
            if (WholeDocumentSeen(container))
            {
                return false;
            }

            if (_wholeDocument0 is null)
            {
                _wholeDocument0 = container;
                return true;
            }

            (_wholeDocuments ??= new HashSet<string>(StringComparer.Ordinal)).Add(container);
            return true;
        }

        private void AddContainerWithPath(string container)
        {
            if (_containerWithPath0 is null)
            {
                _containerWithPath0 = container;
                return;
            }

            if (_containerWithPath0 != container)
            {
                (_containersWithPath ??= new HashSet<string>(StringComparer.Ordinal)).Add(container);
            }
        }

        private bool AddPath((string Container, string Path) path)
        {
            if (_path0 == path || _paths?.Contains(path) == true)
            {
                return false;
            }

            if (_path0 is null)
            {
                _path0 = path;
                return true;
            }

            (_paths ??= new HashSet<(string Container, string Path)>()).Add(path);
            return true;
        }

        private void ThrowMixed(string container)
            => throw new InvalidOperationException(
                $"{Prefix} cannot set both the whole JSON container '{container}' and a path inside it in the same operation.");
    }

    public static object? ConvertToProvider(IProperty property, object? value)
    {
        if (value is null)
        {
            return null;
        }

        // SAFETY S4: cached converter is identical to direct lookup; preserves enum/value-converter correctness
        return ApplyConverter(GetConverter(property), value);
    }

    /// <summary>
    /// Converts a comparison parameter against a JSON-mapped scalar the same way a
    /// column comparison would: the stored JSON representation is the converter's
    /// provider value (enum-as-string stores "Shipped"), so a raw CLR parameter can
    /// never match it. Parameters produced by the SET translator arrive with enums
    /// already normalized to their underlying type, so an enum-typed property first
    /// reconstructs the enum value. A parameter whose type does not match the
    /// property's CLR type at all (a numeric promotion or cast in the tree) is left
    /// untouched, mirroring the column branches' ConvertedInTree handling.
    /// </summary>
    public static object? ConvertJsonComparisonParameter(IProperty property, object? value)
    {
        if (value is null)
        {
            return null;
        }

        var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        if (clrType.IsEnum && !clrType.IsInstanceOfType(value))
        {
            var underlyingType = Enum.GetUnderlyingType(clrType);
            if (!underlyingType.IsInstanceOfType(value))
            {
                return value;
            }

            value = Enum.ToObject(clrType, value);
        }
        else if (!property.ClrType.IsInstanceOfType(value))
        {
            return value;
        }

        return ConvertToProvider(property, value);
    }

    /// <summary>
    /// Resolved accessor (getter + converter) for a property. Model-scoped and immutable;
    /// create once per batch/member-plan and reuse it across rows.
    /// </summary>
    internal static MemberAccessor CreateMemberAccessor(IProperty property)
        => new(GetOrCreateGetter(property), GetConverter(property));

    private static ValueConverter? GetConverter(IProperty property)
        => ModelScopedCache.GetOrAdd(property, ConverterKey, property, static p => new ConverterHolder(p.GetValueConverter() ?? p.GetRelationalTypeMapping().Converter)).Converter;

    private static object? ApplyConverter(ValueConverter? converter, object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (converter is not null)
        {
            return converter.ConvertToProvider(value);
        }

        if (value.GetType().IsEnum)
        {
            var underlying = Enum.GetUnderlyingType(value.GetType());
            return Convert.ChangeType(value, underlying);
        }

        return value;
    }

    public static BoundAssignment CreateAssignment(IProperty property, object? value)
    {
        EnsureWritable(property);
        return new BoundAssignment { Property = property, Value = ConvertToProvider(property, value) };
    }

    public static void EnsureWritable(IProperty property)
    {
        if (property.ValueGenerated != ValueGenerated.Never)
        {
            // A flattened complex-type scalar declares on an IComplexType, not an entity:
            // fall back to the property name so the diagnostic is never message-less.
            var columnName = property.DeclaringType as IEntityType is { } entity
                ? GetColumnName(property, entity)
                : property.Name;
            throw new InvalidOperationException(
                $"Column '{columnName}' for property '{property.Name}' is store-generated and cannot be assigned by bulk operations.");
        }
    }

    public static void AddDiscriminatorPart(BoundOperation operation)
    {
        var entityType = operation.EntityType;
        var discriminator = entityType.FindDiscriminatorProperty();

        if (discriminator is null || entityType.GetDiscriminatorValue() is not { } discriminatorValue)
        {
            return;
        }

        operation.PredicateParts.Add(new SqlBinaryNode(
            SqlBinaryOperator.Equal,
            new SqlColumnNode(discriminator),
            new SqlParameterNode(ConvertToProvider(discriminator, discriminatorValue))));
    }

    public static object? ReadMemberValue(IProperty property, object instance)
    {
        if (property.PropertyInfo is null && property.FieldInfo is null)
        {
            throw new InvalidOperationException($"Property '{property.Name}' has no CLR member and cannot be read from an entity instance.");
        }

        // SAFETY S2: cached getter returns identical value to reflection; preserves sequential semantics
        return GetOrCreateGetter(property)(instance);
    }

    internal static Func<object, object?> GetOrCreateGetter(IProperty property)
    {
        // Shadow properties have no CLR member to read; preserve the diagnostic for all
        // entry points (including eager MemberAccessor creation).
        if (property.PropertyInfo is null && property.FieldInfo is null)
        {
            throw new InvalidOperationException($"Property '{property.Name}' has no CLR member and cannot be read from an entity instance.");
        }

        return ModelScopedCache.GetOrAdd(property, GetterKey, property, static p =>
        {
            if (p.PropertyInfo is { } propertyInfo)
            {
                var instanceParam = Expression.Parameter(typeof(object), "instance");
                var typedInstance = Expression.Convert(instanceParam, propertyInfo.DeclaringType!);
                var propertyAccess = Expression.Property(typedInstance, propertyInfo);
                var boxed = Expression.Convert(propertyAccess, typeof(object));
                return Expression.Lambda<Func<object, object?>>(boxed, instanceParam).Compile();
            }

            // FieldInfo is guaranteed non-null here because of the early throw above
            var fieldInfo = p.FieldInfo!;
            var fieldParam = Expression.Parameter(typeof(object), "instance");
            var typedFieldInstance = Expression.Convert(fieldParam, fieldInfo.DeclaringType!);
            var fieldAccess = Expression.Field(typedFieldInstance, fieldInfo);
            var fieldBoxed = Expression.Convert(fieldAccess, typeof(object));
            return Expression.Lambda<Func<object, object?>>(fieldBoxed, fieldParam).Compile();
        });
    }

    /// <summary>
    /// One flattened upsert INSERT-payload column: an <see cref="IProperty"/> mapped to the
    /// INSERT target table via a complex property or a table-sharing owned navigation, plus
    /// the resolved container-instance getter chain from the root entity instance to the
    /// property's declaring container. Immutable pure data; getters are compiled once per
    /// bind and the per-row path never touches metadata.
    /// </summary>
    internal sealed record FlattenedInsertColumn(
        IProperty Property,
        Func<object, object?> ContainerGetter,
        MemberAccessor Accessor);

    /// <summary>
    /// Enumerates the flattened value columns an upsert INSERT payload must carry for models
    /// with nested members: complex-type columns (e.g. Item.Details -> Details_Street) and
    /// table-splitting owned-entity columns (e.g. Customer.Profile -> Profile_DisplayName),
    /// in metadata declaration order. JSON-mapped containers (ToJson) are excluded
    /// from insert payloads by design; inserting a serialized JSON document alongside the
    /// plain row values is a documented structural gap; a fresh insert whose JSON-mapped
    /// members are NOT NULL therefore surfaces the constraint error from the database
    /// (design doc: the DB surfaces constraint errors, no client-side fallbacks).
    /// </summary>
    public static List<FlattenedInsertColumn> GetFlattenedInsertColumns(IEntityType entityType)
    {
        List<FlattenedInsertColumn>? result = null;
        var visitedEntities = new HashSet<IEntityType>(ReferenceEqualityComparer.Instance) { entityType };
        CollectFlattenedValueColumns(entityType, entityType, static instance => instance, visitedEntities, ref result);
        return result ?? [];
    }

    private static void CollectFlattenedValueColumns(
        IEntityType rootEntity,
        ITypeBase containerType,
        Func<object, object?> containerGetter,
        HashSet<IEntityType> visitedEntities,
        ref List<FlattenedInsertColumn>? result)
    {
        foreach (var complexProperty in containerType.GetComplexProperties())
        {
            // JSON-mapped container: excluded from INSERT payloads by design (see doc above).
            if (EntityMemberResolver.GetContainerName(complexProperty.ComplexType) is not null)
            {
                continue;
            }

            // Field-backed complex containers must read through the backing field, the
            // same resolution JsonDocumentWritePlan uses for JSON members; a null member
            // would silently degrade to the identity getter and fail with a cast at bind.
            var complexGetter = ChainGetter(containerGetter, (MemberInfo?)complexProperty.PropertyInfo ?? complexProperty.FieldInfo);
            CollectFlattenedValueColumns(rootEntity, complexProperty.ComplexType, complexGetter, visitedEntities, ref result);

            foreach (var property in complexProperty.ComplexType.GetProperties())
            {
                if (IsInsertBindable(property))
                {
                    (result ??= []).Add(new FlattenedInsertColumn(property, complexGetter, CreateMemberAccessor(property)));
                }
            }
        }

        if (containerType is not IEntityType entity)
        {
            return;
        }

        foreach (var navigation in entity.GetNavigations())
        {
            if (navigation.IsCollection || !navigation.ForeignKey.IsOwnership)
            {
                continue;
            }

            var target = navigation.TargetEntityType;
            // Only table-sharing owned navigations (table splitting) flatten into the INSERT
            // target; JSON-mapped owned containers are excluded, and the visited-entity set
            // guards the recursive walk from bouncing back through inverse ownerships.
            if (EntityMemberResolver.GetContainerName(target) is not null
                || !EntityMemberResolver.SharesTableWith(target, rootEntity))
            {
                continue;
            }

            if (!visitedEntities.Add(target))
            {
                continue;
            }

            var ownedGetter = ChainGetter(containerGetter, (MemberInfo?)navigation.PropertyInfo ?? navigation.FieldInfo);
            CollectFlattenedValueColumns(rootEntity, target, ownedGetter, visitedEntities, ref result);

            foreach (var property in target.GetProperties())
            {
                if (IsInsertBindable(property))
                {
                    (result ??= []).Add(new FlattenedInsertColumn(property, ownedGetter, CreateMemberAccessor(property)));
                }
            }
        }
    }

    private static Func<object, object?> ChainGetter(Func<object, object?> previous, MemberInfo member)
    {
        // The member is resolved by the callers via PropertyInfo ?? FieldInfo, so it is
        // never null; a null would previously fall back to the identity getter and fail
        // with an InvalidCastException at bind instead of a diagnosable error.
        var next = GetMemberGetter(member);
        return instance =>
        {
            var container = previous(instance);
            return container is null ? null : next(container);
        };
    }

    internal static Func<object, object?> GetMemberGetter(MemberInfo member)
    {
        if (member is not (PropertyInfo or FieldInfo) || member.DeclaringType is null)
        {
            throw new InvalidOperationException($"Member '{member.Name}' cannot be read from an entity instance.");
        }

        // CLR-metadata-keyed static cache (permitted by the caching policy: MemberInfo keys,
        // no EF model objects captured; same lifetime class as ExpressionEvaluatorCache).
        return _memberGetterCache.GetOrAdd(member, static m =>
        {
            var instanceParam = Expression.Parameter(typeof(object), "container");
            var typedInstance = Expression.Convert(instanceParam, m.DeclaringType!);
            MemberExpression access = m is PropertyInfo propertyInfo
                ? Expression.Property(typedInstance, propertyInfo)
                : Expression.Field(typedInstance, (FieldInfo)m);
            var boxed = Expression.Convert(access, typeof(object));
            return Expression.Lambda<Func<object, object?>>(boxed, instanceParam).Compile();
        });
    }

    public static bool IsBindableScalar(IProperty property)
        => !property.IsShadowProperty()
           && property.PropertyInfo is not null
           && !property.IsPrimaryKey()
           && property.ValueGenerated == ValueGenerated.Never;

    /// <summary>
    /// Like <see cref="IsBindableScalar"/>, but allows primary keys. Used for upsert
    /// INSERT column lists where a non-store-generated key must be written explicitly.
    /// </summary>
    public static bool IsInsertBindable(IProperty property)
        => !property.IsShadowProperty()
           && property.PropertyInfo is not null
           && property.ValueGenerated == ValueGenerated.Never;

    private static Expression UnwrapConvert(Expression expression)
    {
        while (expression is UnaryExpression
               {
                   NodeType: ExpressionType.Convert
                   or ExpressionType.ConvertChecked
                   or ExpressionType.TypeAs
               } unary)
        {
            expression = unary.Operand;
        }

        return expression;
    }
}
