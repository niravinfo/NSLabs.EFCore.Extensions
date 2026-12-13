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
/// keep their static dictionaries.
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
    /// Returns the type-scoped store (any <see cref="ITypeBase"/>: entity or complex type),
    /// creating it at most once per (model, key). The store dies with the model that owns
    /// <paramref name="typeBase"/>.
    /// </summary>
    public static TStore GetOrAdd<TArg, TStore>(ITypeBase typeBase, string key, TArg arg, Func<TArg, TStore> factory)
        where TStore : class
        => GetOrAddCore(typeBase, key, arg, factory);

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
        // Fast path, lock-free. Thread-safety is verified, not assumed: on the referenced
        // EF Core versions (10.0.15 and 11.0.0, both TFMs of this library), the runtime
        // annotation store behind IAnnotatable (AnnotatableBase._runtimeAnnotations) is a
        // System.Collections.Concurrent.ConcurrentDictionary<string, Annotation> (inspection
        // of the shipped assemblies; see the Task 2 report). Its contract guarantees that
        // concurrent readers racing a writer observe either no entry or the fully published
        // entry, and never a torn state; our values are reference types fully constructed
        // before publication, so a reader can only see "absent" (and fall through to the
        // cold path) or the complete TStore.
        if (metadata.FindRuntimeAnnotationValue(key) is TStore existing)
        {
            return existing;
        }

        // Cold path: creation is serialized per metadata object so AddRuntimeAnnotation
        // cannot run twice for the same key (EF is free to throw on duplicate keys), and
        // the double-check after taking the lock resolves races consistently. A model is
        // built once per application, so this lock runs only on first-touch, never on the
        // hot path.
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
