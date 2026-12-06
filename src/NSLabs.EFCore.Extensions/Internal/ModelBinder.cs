using System.Collections.Concurrent;
using System.Linq.Expressions;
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

    private const string ConverterKey = ModelScopedCache.KeyPrefix + "ModelBinder:Converter";

    /// <summary>
    /// Wraps a possibly-null cached value: runtime annotation values must be non-null.
    /// </summary>
    private sealed record ConverterHolder(ValueConverter? Converter);

    /// <summary>
    /// A per-property, model-scoped pair of the compiled member getter and the provider
    /// converter. Resolved once per batch/plan and then applied per row, so the hot
    /// per-row path never touches metadata or annotation lookups (design doc: resolution
    /// happens at translate time, once per operation — never per row).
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

    public static IProperty ResolveSelector(LambdaExpression selector, IEntityType entityType)
    {
        var body = UnwrapConvert(selector.Body);

        // Anonymous-type check first: its selector shape is also a chain-less member expression,
        // but x => new { ... } must keep the dedicated diagnostic.
        if (body is NewExpression newExpression && newExpression.Members is not null)
        {
            throw new NotSupportedException("Anonymous-type selectors are not valid here; use a single property selector like x => x.Prop.");
        }

        var chain = new List<System.Reflection.MemberInfo>(2);
        if (body is MemberExpression member
            && EntityMemberResolver.TryExtractMemberChain(body, selector.Parameters[0], chain))
        {
            return ResolveSetTargetSelector(selector, entityType, chain);
        }

        throw new NotSupportedException(
            $"Selector '{selector}' is not supported. Only direct member selectors like x => x.Prop are supported.");
    }

    private static IProperty ResolveSetTargetSelector(LambdaExpression selector, IEntityType entityType, List<System.Reflection.MemberInfo> chain)
    {
        var resolution = EntityMemberResolver.ResolveChain(entityType, chain);
        if (resolution.Kind == MemberResolutionKind.ScalarColumn)
        {
            // Root property or flattened nested member: identical BoundAssignment as a root property.
            return resolution.ScalarProperty!;
        }

        throw new NotSupportedException(
            $"Selector '{selector}' is not supported as a SET target: {DescribeSetTargetFailure(resolution)}. " +
            SetTargetHint);
    }

    private static string DescribeSetTargetFailure(MemberResolution resolution)
        => resolution.Kind switch
        {
            MemberResolutionKind.ReferenceNavigation =>
                $"navigation '{resolution.Navigation!.Name}' targets another table",
            MemberResolutionKind.CollectionNavigation =>
                $"'{resolution.Navigation!.Name}' is a collection navigation",
            MemberResolutionKind.JsonScalar =>
                $"'{resolution.JsonPath}' is a JSON-mapped member (JSON writes are not supported yet)",
            MemberResolutionKind.ComplexMember when resolution.JsonPath is not null =>
                $"'{resolution.JsonPath}' is a whole JSON-mapped container (JSON writes are not supported yet)",
            MemberResolutionKind.ComplexMember =>
                "it names a whole flattened container; set the terminal member instead, e.g. Set(x => x.Details.Street, value)",
            _ => throw new InvalidOperationException($"Unexpected SET-target resolution kind {resolution.Kind}.")
        };

    private const string SetTargetHint = "SET targets must resolve to a column of the entity's own table.";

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
            throw new InvalidOperationException(
                $"Column '{GetColumnName(property, property.DeclaringType as IEntityType ?? throw new InvalidOperationException())}' for property '{property.Name}' is store-generated and cannot be assigned by bulk operations.");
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

    private static Func<object, object?> GetOrCreateGetter(IProperty property)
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
