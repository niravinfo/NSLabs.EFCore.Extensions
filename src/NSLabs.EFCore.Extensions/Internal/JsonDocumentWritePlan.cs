using System.Buffers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.Json;

namespace NSLabs.EFCore.Extensions.Internal;

/// <summary>
/// Model-scoped write plan for one whole-document JSON container type: per-property
/// getters, EF JSON names and EF's own <see cref="JsonValueReaderWriter"/>s, rendered
/// with <see cref="Utf8JsonWriter"/> in EF's document layout (scalars sorted by JSON
/// name first, then nested objects/arrays; null members written explicitly; shadow
/// properties skipped). Built once per container type and cached as a runtime
/// annotation on the container metadata (cache lifetime == model lifetime); child
/// plans are resolved lazily at write time so self-referencing types terminate.
/// </summary>
internal sealed class JsonDocumentWritePlan
{
    private const string PlanKey = ModelScopedCache.KeyPrefix + "JsonDocumentWritePlan";

    private sealed record ScalarMember(string JsonName, Func<object, object?> Getter, JsonValueReaderWriter ReaderWriter);

    // ChildType is resolved to its (cached) plan lazily at write time, never at plan-build
    // time: eager recursion would not terminate for self-referencing complex types.
    private sealed record NestedMember(string JsonName, Func<object, object?> Getter, ITypeBase ChildType, bool IsCollection);

    private readonly ScalarMember[] _scalars;

    private readonly NestedMember[] _nested;

    private readonly Type _clrType;

    private JsonDocumentWritePlan(ITypeBase containerType)
    {
        EnsureNotHierarchy(containerType);
        _clrType = containerType.ClrType;

        var scalars = new List<ScalarMember>();
        foreach (var property in containerType.GetProperties())
        {
            // Shadow properties (e.g. the owned FK) have no CLR member and EF does not
            // write them into the JSON document.
            if (property.IsShadowProperty())
            {
                continue;
            }

            if (property.PropertyInfo is null && property.FieldInfo is null)
            {
                throw new InvalidOperationException(
                    $"Property '{property.Name}' on '{containerType.DisplayName()}' has no CLR member to read from an instance; " +
                    "it cannot be written as part of a JSON document.");
            }

            var readerWriter = property.GetRelationalTypeMapping()?.JsonValueReaderWriter
                ?? throw new InvalidOperationException(
                    $"Property '{property.Name}' on '{containerType.DisplayName()}' has no JSON value writer; " +
                    "it cannot be written as part of an EF JSON document (EF itself supplies no writer for this mapping).");

            scalars.Add(new ScalarMember(
                property.GetJsonPropertyName() ?? property.Name,
                ModelBinder.GetOrCreateGetter(property),
                readerWriter));
        }

        _scalars = scalars.OrderBy(static s => s.JsonName, StringComparer.OrdinalIgnoreCase).ToArray();

        var nested = new List<NestedMember>();
        if (containerType is IEntityType entity)
        {
            foreach (var navigation in entity.GetNavigations())
            {
                // Only principal -> dependent ownership navigations are JSON members of
                // this document; inverse navigations back to an owner are not.
                if (!navigation.ForeignKey.IsOwnership
                    || !ReferenceEquals(navigation, navigation.ForeignKey.PrincipalToDependent))
                {
                    continue;
                }

                EnsureNotHierarchy(navigation.TargetEntityType);
                nested.Add(new NestedMember(
                    navigation.TargetEntityType.GetJsonPropertyName() ?? navigation.Name,
                    NestedGetter(navigation.Name, (MemberInfo?)navigation.PropertyInfo ?? navigation.FieldInfo),
                    navigation.TargetEntityType,
                    navigation.IsCollection));
            }
        }

        foreach (var complexProperty in containerType.GetComplexProperties())
        {
            EnsureNotHierarchy(complexProperty.ComplexType);
            nested.Add(new NestedMember(
                complexProperty.GetJsonPropertyName() ?? complexProperty.Name,
                NestedGetter(complexProperty.Name, EfMember(complexProperty)),
                complexProperty.ComplexType,
                complexProperty.IsCollection));
        }

        _nested = nested.OrderBy(static n => n.JsonName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Hierarchy containers (entity or complex): the member set depends on the runtime
    // type and EF emits a discriminator, neither of which a single declared-type plan
    // can reproduce. Checked for the container itself and for every nested child type
    // at plan-build time, so a null hierarchy child also fails fast instead of writing
    // a plausible-looking document.
    private static void EnsureNotHierarchy(ITypeBase type)
    {
        var inHierarchy = type switch
        {
            IEntityType entityType => entityType.BaseType is not null || entityType.GetDerivedTypes().Any(),
            IComplexType complexType => complexType.BaseType is not null || complexType.GetDerivedTypes().Any(),
            _ => false
        };

        if (inHierarchy)
        {
            throw new NotSupportedException(
                $"JSON container '{type.DisplayName()}' is part of an inheritance hierarchy; " +
                "whole-document writes for polymorphic containers are not supported. Set individual scalar members per path instead.");
        }
    }

    // EF access-mode-aware member for a complex property (PreferField by default),
    // mirroring ModelBinder.GetOrCreateGetter for scalars. Null when the property has
    // no CLR member at all, which NestedGetter reports with its existing diagnostic.
    private static MemberInfo? EfMember(IPropertyBase propertyBase)
        => propertyBase.PropertyInfo is null && propertyBase.FieldInfo is null
            ? null
            : propertyBase.GetMemberInfo(forMaterialization: false, forSet: false);

    private static Func<object, object?> NestedGetter(string memberName, MemberInfo? member)
        => member is null
            ? throw new NotSupportedException(
                $"JSON member '{memberName}' has no CLR property or backing field to read from an instance; whole-document JSON writes require a readable member.")
            : ModelBinder.GetMemberGetter(member);

    public static JsonDocumentWritePlan GetOrCreate(ITypeBase containerType)
        => ModelScopedCache.GetOrAdd(containerType, PlanKey, containerType, static ct => new JsonDocumentWritePlan(ct));

    public string Write(object instance)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteObjectBody(writer, instance);
            writer.Flush();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // HandlesNullWrites exists only on EF11's JsonValueReaderWriter; on EF10 we always
    // write JSON null ourselves for null values (EF10 writers are never invoked with null).
    private static bool HandlesNullWrites(JsonValueReaderWriter readerWriter)
    {
#if NET11_0_OR_GREATER
        return readerWriter.HandlesNullWrites;
#else
        return false;
#endif
    }

    /// <summary>Writes a root JSON array document (a complex-collection container).</summary>
    public string WriteArray(System.Collections.IEnumerable values)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var element in values)
            {
                if (element is null)
                {
                    writer.WriteNullValue();
                    continue;
                }

                if (!_clrType.IsInstanceOfType(element))
                {
                    throw new InvalidOperationException(
                        $"Cannot serialize a collection element of type '{element.GetType().Name}' as JSON container '{_clrType.Name}'; " +
                        "whole-document writes require instances of the mapped container type (EF serializes the declared shape).");
                }

                WriteObjectBody(writer, element);
            }

            writer.WriteEndArray();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal void WriteObjectBody(Utf8JsonWriter writer, object instance)
    {
        writer.WriteStartObject();
        foreach (var scalar in _scalars)
        {
            var value = scalar.Getter(instance);
            writer.WritePropertyName(scalar.JsonName);
            if (value is null && !HandlesNullWrites(scalar.ReaderWriter))
            {
                writer.WriteNullValue();
            }
            else
            {
                scalar.ReaderWriter.ToJson(writer, value);
            }
        }

        foreach (var nested in _nested)
        {
            var value = nested.Getter(instance);
            writer.WritePropertyName(nested.JsonName);
            if (value is null)
            {
                writer.WriteNullValue();
                continue;
            }

            var childPlan = GetOrCreate(nested.ChildType);
            if (nested.IsCollection)
            {
                writer.WriteStartArray();
                foreach (var element in (System.Collections.IEnumerable)value)
                {
                    if (element is null)
                    {
                        writer.WriteNullValue();
                    }
                    else
                    {
                        childPlan.WriteObjectBody(writer, element);
                    }
                }

                writer.WriteEndArray();
            }
            else
            {
                childPlan.WriteObjectBody(writer, value);
            }
        }

        writer.WriteEndObject();
    }
}