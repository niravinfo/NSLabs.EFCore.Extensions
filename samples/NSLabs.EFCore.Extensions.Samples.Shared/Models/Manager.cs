namespace NSLabs.EFCore.Extensions.Samples.Models;

public class Manager
{
    public int Id { get; set; }

    public string FullName { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    /// <summary>Maximum number of sites this manager is allowed to oversee.</summary>
    public int MaxSites { get; set; }
}
