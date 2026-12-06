using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace NSLabs.EFCore.Extensions.Internal;

/// <summary>Outcome of resolving one member against an <see cref="ITypeBase"/>.</summary>
internal enum MemberResolutionKind
{
    /// <summary>Terminal scalar mapped to a same-table column (root, flattened, or owned shared-table).</summary>
    ScalarColumn,

    /// <summary>Terminal scalar inside a JSON-mapped container (path precomputed). Consumed by the JSON tier.</summary>
    JsonScalar,

    /// <summary>Reference navigation (join/other table). Not yet translated.</summary>
    ReferenceNavigation,

    /// <summary>Collection navigation. Always throws.</summary>
    CollectionNavigation,

    /// <summary>Flattened complex/owned container member: continue the walk in <see cref="MemberResolution.NextType"/>.</summary>
    ComplexMember
}

/// <summary>
/// Result of one hop of a member-chain walk against EF metadata. Immutable pure data;
/// cached per (ITypeBase, MemberInfo) on the metadata object via <see cref="ModelScopedCache"/>
/// so cache lifetime == model lifetime (design doc "Caching & lifetime").
/// </summary>
internal sealed record MemberResolution(
    MemberResolutionKind Kind,
    IProperty? ScalarProperty = null,     // ScalarColumn terminal; terminal logical scalar for JsonScalar
    IProperty? ContainerProperty = null,  // JsonScalar container
    string? JsonPath = null,              // e.g. "$.Contact.City", precomputed
    INavigation? Navigation = null,
    ITypeBase? NextType = null);          // ComplexMember: continue the walk here

/// <summary>
/// Resolves one member (hop) against a type in the EF model, walking complex properties and
/// table-sharing owned navigations so nested shapes flatten into ordinary same-table columns.
/// One responsibility: hop resolution. Expression-shape handling stays in the translators.
/// </summary>
internal static class EntityMemberResolver
{
    private const string HopCacheKey = ModelScopedCache.KeyPrefix + "EntityMemberResolver:HopCache";

    private const string ContainerColumnNameAnnotation = "Relational:ContainerColumnName";

    /// <summary>One hop against an entity type. Cached per metadata object via ModelScopedCache.</summary>
    public static MemberResolution Resolve(IEntityType entityType, MemberInfo member)
    {
        var cache = ModelScopedCache.GetOrAdd(entityType, HopCacheKey, entityType, static _ => new ConcurrentDictionary<MemberInfo, MemberResolution>());
        return cache.GetOrAdd(member, static (m, et) => ResolveUncached(et, m), entityType);
    }

    /// <summary>One hop against a complex type. Cached per metadata object via ModelScopedCache.</summary>
    public static MemberResolution Resolve(IComplexType complexType, MemberInfo member)
    {
        var cache = ModelScopedCache.GetOrAdd(complexType, HopCacheKey, complexType, static _ => new ConcurrentDictionary<MemberInfo, MemberResolution>());
        return cache.GetOrAdd(member, static (m, ct) => ResolveUncached(ct, m), complexType);
    }

    private static MemberResolution ResolveUncached(ITypeBase type, MemberInfo member)
    {
        // Fast first, exactly as before: root scalar members pay one cache lookup + FindProperty.
        if (FindProperty(type, member) is { } scalar)
        {
            // A property of a JSON-mapped container is addressed by JSON path, not by a same-table column.
            if (!IsJsonContainer(type))
            {
                return new MemberResolution(MemberResolutionKind.ScalarColumn, ScalarProperty: scalar);
            }

            return new MemberResolution(
                MemberResolutionKind.JsonScalar,
                ScalarProperty: scalar,
                ContainerProperty: FindContainerProperty(type),
                JsonPath: "$." + member.Name);
        }

        if (type is IComplexType complex && complex.FindComplexProperty(member) is { } complexProperty)
        {
            return ContainerHop(complexProperty.ComplexType, complexProperty.Name);
        }

        if (type is IEntityType entity)
        {
            if (entity.FindComplexProperty(member) is { } rootComplexProperty)
            {
                return ContainerHop(rootComplexProperty.ComplexType, rootComplexProperty.Name);
            }

            if (entity.FindNavigation(member) is { } navigation)
            {
                if (navigation.IsCollection)
                {
                    return new MemberResolution(MemberResolutionKind.CollectionNavigation, Navigation: navigation);
                }

                var target = navigation.TargetEntityType;
                if (navigation.ForeignKey.IsOwnership && SharesTableWith(target, entity))
                {
                    // Owned, table-sharing navigation: flattened container, continue the walk.
                    return ContainerHop(target, navigation.Name);
                }

                return new MemberResolution(MemberResolutionKind.ReferenceNavigation, Navigation: navigation);
            }
        }

        // Shared "not part of the EF model" diagnostic; kept byte-identical with the pre-resolver behavior.
        throw new InvalidOperationException(
            $"Property '{type.DisplayName()}.{member.Name}' is not part of the EF model and cannot be used in bulk operations.");
    }

    private static MemberResolution ContainerHop(ITypeBase target, string memberName)
    {
        if (IsJsonContainer(target))
        {
            // JSON-mapped container: record the path prefix; hops below resolve as JsonScalar terminals.
            return new MemberResolution(MemberResolutionKind.ComplexMember, NextType: target, JsonPath: memberName);
        }

        return new MemberResolution(MemberResolutionKind.ComplexMember, NextType: target);
    }

    /// <summary>
    /// Extracts the member chain rooted at <paramref name="entityParameter"/> (root -> leaf),
    /// unwrapping Convert/ConvertChecked/TypeAs casts between links. Returns false for chains
    /// rooted anywhere else (captured variables, EF.Functions, ...).
    /// </summary>
    public static bool TryExtractMemberChain(Expression expression, ParameterExpression entityParameter, List<MemberInfo> chain)
    {
        chain.Clear();
        var node = expression;
        while (true)
        {
            switch (node)
            {
                case MemberExpression { Expression: not null } member:
                    chain.Add(member.Member);
                    node = member.Expression;
                    break;
                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } unary:
                    node = unary.Operand;
                    break;
                case ParameterExpression parameter:
                    if (ReferenceEquals(parameter, entityParameter))
                    {
                        chain.Reverse();
                        return chain.Count > 0;
                    }
                    return false;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Walks a chain hop by hop. Terminal ScalarColumn requires the walk to have consumed every
    /// link; intermediate ScalarColumn or any navigation ends the walk so callers can throw with
    /// their own (existing) messages.
    /// </summary>
    public static MemberResolution ResolveChain(ITypeBase root, IReadOnlyList<MemberInfo> chain)
    {
        var current = root;
        var jsonPrefix = (string?)null;
        for (var i = 0; i < chain.Count; i++)
        {
            var hop = current is IEntityType entityType
                ? Resolve(entityType, chain[i])
                : Resolve((IComplexType)current, chain[i]);

            switch (hop.Kind)
            {
                case MemberResolutionKind.ScalarColumn:
                    if (i == chain.Count - 1)
                    {
                        return hop;
                    }

                    // A scalar mid-chain cannot be traversed further; use the diagnostic the
                    // unsupported-member path already produces for the offending member.
                    throw new InvalidOperationException(
                        $"Property '{current.DisplayName()}.{chain[i + 1].Name}' is not part of the EF model and cannot be used in bulk operations.");

                case MemberResolutionKind.JsonScalar:
                    // Precompute the full path once, combining the container prefix with the terminal segment.
                    var path = jsonPrefix is null ? hop.JsonPath! : jsonPrefix + "." + hop.JsonPath!.TrimStart('$', '.');
                    return hop with { JsonPath = "$." + path.TrimStart('$', '.') };

                case MemberResolutionKind.ComplexMember:
                    if (hop.JsonPath is { } prefix)
                    {
                        jsonPrefix = jsonPrefix is null ? prefix : jsonPrefix + "." + prefix;
                    }

                    if (i == chain.Count - 1)
                    {
                        // Whole container as terminal (legal only for JSON writes in a later task).
                        return jsonPrefix is null ? hop : hop with { JsonPath = "$." + jsonPrefix };
                    }

                    current = hop.NextType!;
                    break;

                default:
                    // ReferenceNavigation / CollectionNavigation: navigation semantics are later tiers.
                    return hop;
            }
        }

        return new MemberResolution(MemberResolutionKind.ComplexMember, NextType: current);
    }

    private static IProperty? FindProperty(ITypeBase type, MemberInfo member)
        => type is IEntityType entity
            ? entity.FindProperty(member) ?? entity.FindProperty(member.Name)
            : ((IComplexType)type).FindProperty(member) ?? ((IComplexType)type).FindProperty(member.Name);

    private static bool IsJsonContainer(ITypeBase type)
        => type.FindAnnotation(ContainerColumnNameAnnotation)?.Value is string containerName && containerName.Length > 0;

    private static IProperty? FindContainerProperty(ITypeBase type)
    {
        if (type is not IEntityType entity || entity.FindAnnotation(ContainerColumnNameAnnotation)?.Value is not string containerName)
        {
            return null;
        }

        // The JSON container column is not always materialized as a CLR property on the owner;
        // when it is (shadow or real), return it so later tasks can emit the column name directly.
        return entity.FindProperty(containerName);
    }

    private static bool SharesTableWith(IEntityType owned, IEntityType owner)
        => owned.GetTableName() is { } ownedTable && ownedTable == owner.GetTableName();
}
