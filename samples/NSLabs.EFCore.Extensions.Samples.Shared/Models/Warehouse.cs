namespace NSLabs.EFCore.Extensions.Samples.Models;

public class Warehouse
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Short code derived from other data in the nested-shape examples.</summary>
    public string Code { get; set; } = string.Empty;

    public int ManagerId { get; set; }

    // Tier 1: FK reference navigation. Used as a computed Set value it becomes
    // a correlated scalar subquery (never a join or a Set target).
    public Manager? Manager { get; set; }

    // Tier 2: complex type. EF flattens this to plain columns (Details_City,
    // Details_Street, Details_Zone) on the Warehouses table.
    public WarehouseDetails Details { get; set; } = new();

    // Tier 3: JSON-mapped owned entity (OwnsOne + ToJson). Stored as a single
    // JSON document column named Contact.
    public WarehouseContact? Contact { get; set; }
}

/// <summary>Complex type: stored as flattened columns of the owning row.</summary>
public class WarehouseDetails
{
    public string City { get; set; } = string.Empty;

    public string Street { get; set; } = string.Empty;

    public int Zone { get; set; }
}

/// <summary>JSON-mapped owned entity: stored as one JSON document column.</summary>
public class WarehouseContact
{
    public string Email { get; set; } = string.Empty;

    public string City { get; set; } = string.Empty;

    public int ZipCode { get; set; }
}
