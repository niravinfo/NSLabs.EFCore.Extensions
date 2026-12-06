using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace NSLabs.EFCore.Extensions.Internal;

/// <summary>
/// Model-scoped cache storage for values derived from EF model metadata (IModel/IEntityType/
/// IProperty/...). Prefixed cache keys are namespaced so they cannot collide with EF's own
/// or other libraries' runtime annotations.
/// </summary>
/// <remarks>
/// Caching &amp; lifetime policy (design doc "Caching &amp; lifetime", binding): caches whose keys or
/// values reference EF model metadata must never be stored in process-lifetime statics, because a
/// never-restarting application would pin every model it ever built. Instead, each cache entry
/// lives as a runtime annotation on the metadata object itself, so cache lifetime == model
/// lifetime (EF pattern, dotnet/efcore#22031) and a transient model becomes fully collectable.
/// Caches keyed purely by CLR metadata (e.g. <see cref="ExpressionEvaluatorCache"/>:
/// MemberInfo/Type/expression-shape keys, no EF model refs) are assembly-bounded by design and
/// deliberately keep their static dictionaries.
/// </remarks>
internal static class ModelScopedCache
{
    /// <summary>Namespace for all runtime-annotation cache keys used by this library.</summary>
    internal const string KeyPrefix = "NSLabs.EFCore.Extensions:";

    /// <summary>
    /// Returns the entity-type-scoped store, creating it at most once per (model, key).
    /// The store dies with the model that owns <paramref name="entityType"/>.
    /// </summary>
    public static TStore GetOrAdd<TArg, TStore>(IEntityType entityType, string key, TArg arg, Func<TArg, TStore> factory)
        where TStore : class
        => GetOrAddCore(entityType, key, arg, factory);

    /// <summary>
    /// Returns the complex-type-scoped store, creating it at most once per (model, key).
    /// The store dies with the model that owns <paramref name="complexType"/>.
    /// </summary>
    public static TStore GetOrAdd<TArg, TStore>(IComplexType complexType, string key, TArg arg, Func<TArg, TStore> factory)
        where TStore : class
        => GetOrAddCore(complexType, key, arg, factory);

    /// <summary>
    /// Returns the property-scoped store, creating it at most once per (model, key).
    /// The store dies with the model that owns <paramref name="property"/>.
    /// </summary>
    public static TStore GetOrAdd<TArg, TStore>(IProperty property, string key, TArg arg, Func<TArg, TStore> factory)
        where TStore : class
        => GetOrAddCore(property, key, arg, factory);

    private static TStore GetOrAddCore<TArg, TStore>(IAnnotatable metadata, string key, TArg arg, Func<TArg, TStore> factory)
        where TStore : class
    {
        // Fast path, lock-free: the annotation exists after the first hit.
        if (metadata.FindRuntimeAnnotationValue(key) is TStore existing)
        {
            return existing;
        }

        // Cold path: EF's annotation accessors are not guaranteed atomic, so creation is
        // serialized per metadata object (a model is built once; this lock is cold-only).
        lock (metadata)
        {
            if (metadata.FindRuntimeAnnotationValue(key) is TStore raced)
            {
                return raced;
            }

            var created = factory(arg);
            metadata.AddRuntimeAnnotation(key, created);
            return created;
        }
    }
}
