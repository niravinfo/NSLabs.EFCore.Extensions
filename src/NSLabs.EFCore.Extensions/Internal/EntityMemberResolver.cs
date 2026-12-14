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
    IProperty? ScalarProperty = null,      // ScalarColumn terminal; terminal logical scalar for JsonScalar
    IProperty? ContainerProperty = null,   // JsonScalar container. Always null in practice: the Task 5
                                           // spike (EF 10.0.15/11.0.0, owned-ToJson) verified EF maps the
                                           // container column onto the owner table without an IProperty,
                                           // so the container travels by name below instead.
    string? JsonPath = null,               // JsonScalar terminal: container-relative path, e.g. "$.City"
    INavigation? Navigation = null,
    ITypeBase? NextType = null,            // ComplexMember: continue the walk here
    string? ContainerColumnName = null,   // JsonScalar / JSON container hop: the owner-table container
                                           // column name, from GetContainerColumnName() (spike-verified API)
    bool ContainerIsCollection = false);  // JSON container hop on a complex collection: the whole
                                           // document is a JSON array, not an object

/// <summary>
/// Resolves one member (hop) against a type in the EF model, walking complex properties and
/// table-sharing owned navigations so nested shapes flatten into ordinary same-table columns.
/// One responsibility: hop resolution. Expression-shape handling stays in the translators.
/// </summary>
internal static class EntityMemberResolver
{
    private const string HopCacheKey = ModelScopedCache.KeyPrefix + "EntityMemberResolver:HopCache";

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
            if (GetContainerName(type) is not { } container)
            {
                return new MemberResolution(MemberResolutionKind.ScalarColumn, ScalarProperty: scalar);
            }

            // Verified against EF 10.0.15 and 11.0.0 by the Task 5 metadata spike:
            // GetContainerColumnName() is the public relational extension exposing the
            // container column ("Contact"); it replaces the previous raw-annotation probe,
            // and no container IProperty exists on the owner (its absence is also verified),
            // so the resolution carries the resolved column name instead. The path is
            // container-relative: path functions take the container column separately.
            // Review item 11: EF writes a byte[] JSON member as base64 text, but the
            // providers' JSON reads cast that text to binary without base64-decoding
            // (CAST(... AS varbinary(max)) / bytea, bare SQLite text), so a byte[]
            // read or per-path patch could never match the stored value. Fail loud
            // at this single choke point (predicate reads, computed-SET reads and
            // per-path SET targets all resolve through here); whole-document writes
            // do not (JsonDocumentWritePlan reads properties directly) and keep
            // working. Runs only on a cache-miss hop resolution, never per row.
            if (scalar.ClrType == typeof(byte[]))
            {
                throw new NotSupportedException(
                    $"JSON member '{type.DisplayName()}.{member.Name}' is a byte[] value; EF stores byte[] JSON members as base64 text and provider JSON reads do not base64-decode that text to binary, so byte[] JSON reads and per-path patches are not supported. Whole-document writes (Set(x => x.Container, poco)) store the base64 document correctly and remain supported.");
            }

            var jsonName = scalar.GetJsonPropertyName() ?? member.Name;
            ValidateJsonPathSegment(jsonName);
            return new MemberResolution(
                MemberResolutionKind.JsonScalar,
                ScalarProperty: scalar,
                ContainerColumnName: container,
                JsonPath: "$." + jsonName);
        }

        if (type is IComplexType complex && complex.FindComplexProperty(member) is { } complexProperty)
        {
            return ContainerHop(complexProperty.ComplexType, complexProperty.Name, complexProperty.IsCollection);
        }

        if (type is IEntityType entity)
        {
            if (entity.FindComplexProperty(member) is { } rootComplexProperty)
            {
                return ContainerHop(rootComplexProperty.ComplexType, rootComplexProperty.Name, rootComplexProperty.IsCollection);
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

    private static readonly char[] JsonPathSegmentInvalidChars = ['.', '\\', '[', ']'];

    /// <summary>
    /// Rejects a JSON property name that cannot appear as one segment of the dot-joined
    /// paths built here: on every provider '.' (and '['/']' on SQL Server/SQLite, '\\'
    /// on SQLite paths and in PostgreSQL patch arrays) is path syntax, so a name like
    /// "unit.price" would silently be re-pathed as nested navigation instead of matching
    /// the single key the whole-document writer emits. Failing here, where the path is
    /// built, keeps every consumer safe; whole-document writes never build a path and
    /// are unaffected. Runs once per cached hop (terminal names) or per chain walk
    /// (intermediate names) over a short name, so it adds no measurable cost.
    /// </summary>
    internal static void ValidateJsonPathSegment(string segment)
    {
        if (segment.IndexOfAny(JsonPathSegmentInvalidChars) >= 0)
        {
            throw new NotSupportedException(
                $"JSON property name '{segment}' contains path-significant characters ('.', '\\\\', '[', ']') and cannot be used in JSON path reads/patches: " +
                "it would be interpreted as nested navigation instead of one property. " +
                "Rename it without those characters (for example HasJsonPropertyName(\"unit_price\")). Whole-document JSON writes are unaffected.");
        }
    }

    private static MemberResolution ContainerHop(ITypeBase target, string memberName, bool isCollection = false)
    {
        if (GetContainerName(target) is { } container)
        {
            // JSON-mapped container: carry the container column on the hop; hops below
            // resolve as JsonScalar terminals with container-relative paths.
            return new MemberResolution(
                MemberResolutionKind.ComplexMember,
                NextType: target,
                JsonPath: memberName,
                ContainerColumnName: container,
                ContainerIsCollection: isCollection);
        }

        return new MemberResolution(MemberResolutionKind.ComplexMember, NextType: target);
    }

    /// <summary>
    /// Maps a member to a supported scalar date/time part by declaring type and
    /// name. Only parts EF translates somewhere (probe matrix) map; everything
    /// else returns false and keeps the existing diagnostics.
    /// </summary>
    internal static bool TryParseDatePart(MemberInfo member, out SqlDatePart part)
    {
        part = default;
        var decl = member.DeclaringType;
        if (decl == typeof(TimeSpan))
        {
            switch (member.Name)
            {
                case "TotalDays": part = SqlDatePart.TotalDays; return true;
                case "TotalHours": part = SqlDatePart.TotalHours; return true;
                case "TotalMinutes": part = SqlDatePart.TotalMinutes; return true;
                case "TotalSeconds": part = SqlDatePart.TotalSeconds; return true;
                case "Days": part = SqlDatePart.Days; return true;
                case "Hours": part = SqlDatePart.Hours; return true;
                default: return false;
            }
        }

        if (decl == typeof(DateTime) || decl == typeof(DateTimeOffset) || decl == typeof(DateOnly) || decl == typeof(TimeOnly))
        {
            switch (member.Name)
            {
                case "Year": part = SqlDatePart.Year; return true;
                case "Month": part = SqlDatePart.Month; return true;
                case "Day": part = SqlDatePart.Day; return true;
                case "Hour": part = SqlDatePart.Hour; return true;
                case "Minute": part = SqlDatePart.Minute; return true;
                case "Second": part = SqlDatePart.Second; return true;
                case "Date": part = SqlDatePart.Date; return true;
                case "TimeOfDay": part = SqlDatePart.TimeOfDay; return true;
                default: return false;
            }
        }

        return false;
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
    /// their own (existing) messages. A JsonScalar terminal returns a container-relative path
    /// ("$.City") plus the container column name; the container itself is emitted separately,
    /// mirroring EF's path functions (JSON_VALUE([Contact], '$.City')).
    /// </summary>
    public static MemberResolution ResolveChain(ITypeBase root, IReadOnlyList<MemberInfo> chain)
    {
        var current = root;
        var jsonPrefix = (string?)null;               // path segments nested inside the JSON container
        var containerMemberName = (string?)null;      // the container's own member name (whole-container terminal)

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

                    // A scalar mid-chain cannot be traversed further; name the actual
                    // shape (mapped scalar + unsupported member) instead of claiming
                    // the member is missing from the model.
                    throw new InvalidOperationException(
                        $"Property '{current.DisplayName()}.{chain[i].Name}' is a scalar; member '{chain[i + 1].Name}' cannot be read through it and is not supported in bulk operations. Read or compare the scalar '{chain[i].Name}' directly (supported scalar parts such as Length and date/time parts are handled by the translators).");

                case MemberResolutionKind.JsonScalar:
                    if (i != chain.Count - 1)
                    {
                        // A JSON scalar is terminal for chain walking: further members
                        // (e.g. x.Contact.City.Length) are intercepted by the translators
                        // when supported (Length/date parts); anything reaching here is
                        // an unsupported member on a mapped scalar — name that shape.
                        throw new InvalidOperationException(
                            $"Property '{current.DisplayName()}.{chain[i].Name}' is a scalar JSON member; member '{chain[i + 1].Name}' cannot be read through it and is not supported in bulk operations. Read or compare the scalar '{chain[i].Name}' directly (supported scalar parts such as Length and date/time parts are handled by the translators).");
                    }

                    // Terminal path is container-relative; only the segments between the
                    // container and the terminal go into the path. The container column
                    // travels in ContainerColumnName (emitted as the function's first argument).
                    // hop.JsonPath is always anchored ("$.City"); jsonPrefix segments are plain names.
                    var path = jsonPrefix is null
                        ? hop.JsonPath!.Substring(2)
                        : jsonPrefix + "." + hop.JsonPath!.Substring(2);
                    return hop with { JsonPath = "$." + path };

                case MemberResolutionKind.ComplexMember:
                    var enteredContainer = false;
                    if (containerMemberName is null
                        && hop.ContainerColumnName is not null
                        && hop.JsonPath is { } containerName)
                    {
                        // Entering the container: its name is the column, not a path segment.
                        // EF reports that column on nested types too, so the guard stops
                        // nested hops from resetting the accumulated prefix.
                        containerMemberName = containerName;
                        enteredContainer = true;
                    }
                    else if (containerMemberName is not null)
                    {
                        // Nested members are path segments; the target type's JSON name covers
                        // both complex properties and owned navigations, with the CLR name
                        // as fallback.
                        var segment = hop.NextType?.GetJsonPropertyName() ?? chain[i].Name;
                        ValidateJsonPathSegment(segment);
                        jsonPrefix = jsonPrefix is null ? segment : jsonPrefix + "." + segment;
                    }

                    if (i == chain.Count - 1)
                    {
                        if (containerMemberName is not null && !enteredContainer)
                        {
                            // A bare sub-document written to the container column would not
                            // round-trip without a JSON_QUERY wrapper.
                            throw new InvalidOperationException(
                                $"Nested JSON sub-document target '{containerMemberName}.{jsonPrefix}' is not supported. " +
                                $"Set individual scalar members inside the container or the whole container '{containerMemberName}'.");
                        }

                        // Whole JSON container as terminal: JsonPath is container-relative and
                        // NULL for the container itself; the container column travels separately.
                        return containerMemberName is null
                            ? hop
                            : hop with { JsonPath = jsonPrefix is null ? null : "$." + jsonPrefix };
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

    // Verified public API (Task 5 spike, EF 10.0.15 and 11.0.0):
    // RelationalTypeExtensions.GetContainerColumnName(IReadOnlyTypeBase) reads the
    // container mapping that ToJson() sets; it accepts complex types and entity types alike
    // and returns null on non-container types. This replaces the previous raw-annotation probe.
    internal static string? GetContainerName(ITypeBase type)
        => type.GetContainerColumnName() is { Length: > 0 } container ? container : null;

    // Schema + table identity (StoreObjectIdentifier carries both): comparing the
    // table name alone misclassified an owned entity that lives in a same-named
    // table in another schema as a flattened same-table member. Unresolvable
    // identifiers keep the old false result (loud navigation diagnostic upstream).
    internal static bool SharesTableWith(IEntityType owned, IEntityType owner)
    {
        var ownedTable = StoreObjectIdentifier.Create(owned, StoreObjectType.Table);
        var ownerTable = StoreObjectIdentifier.Create(owner, StoreObjectType.Table);
        return ownedTable is not null && ownerTable is not null
            && ownedTable.Value.Schema == ownerTable.Value.Schema
            && ownedTable.Value.Name == ownerTable.Value.Name;
    }
}
