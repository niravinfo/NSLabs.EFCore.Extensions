using Microsoft.EntityFrameworkCore.Metadata;

namespace NSLabs.EFCore.Extensions.Internal;

internal enum BulkOperationKind
{
    Update,
    Delete,
    Upsert
}

internal sealed class BoundAssignment
{
    /// <summary>
    /// Target column property. Null only for whole-container JSON writes: the owned-ToJson
    /// container column has no <see cref="IProperty"/> (Task 5 metadata spike, EF 10.0.15/11.0.0),
    /// so such a target travels as <see cref="ContainerColumnName"/> with the bind-time
    /// serialized document in <see cref="Value"/>. For per-path JSON writes this is the
    /// terminal scalar property (identity, writability and value conversion).
    /// </summary>
    public IProperty? Property { get; init; }

    public object? Value { get; init; }

    /// <summary>Container column for JSON writes (whole-document and per-path); null for plain columns.</summary>
    public string? ContainerColumnName { get; init; }

    /// <summary>
    /// Container-relative patch path ("$.City") when this Set targets a path inside a JSON
    /// container; null for whole-document and plain-column writes.
    /// </summary>
    public string? JsonPatchPath { get; init; }

    public SqlNode? ValueExpression { get; init; }

    public bool IsComputed => ValueExpression is not null;

    public bool IsJsonWrite => ContainerColumnName is not null;
}

internal sealed class BoundUpsertRow
{
    public required IReadOnlyList<BoundAssignment> InsertValues { get; init; }

    public required IReadOnlyList<object?> KeyValues { get; init; }
}

internal sealed class BoundUpsertSpec
{
    public required List<IProperty> ConflictProperties { get; init; }

    /// <summary>All columns carried in the MERGE source, in emission order.</summary>
    public required List<IProperty> InsertColumns { get; init; }

    /// <summary>Columns written on match when no explicit Update(...) payload exists.</summary>
    public required List<IProperty> UpdateColumns { get; init; }

    public SqlNode? Guard { get; set; }

    public List<BoundUpsertRow> Rows { get; } = [];
}

internal sealed class BoundOperation
{
    public required int GlobalIndex { get; init; }

    public required BulkOperationKind Kind { get; init; }

    public required IEntityType EntityType { get; init; }

    public List<BoundAssignment> Assignments { get; } = [];

    public List<SqlNode> PredicateParts { get; } = [];

    public BoundUpsertSpec? UpsertSpec { get; set; }
}
