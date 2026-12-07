using Microsoft.EntityFrameworkCore;

namespace NSLabs.EFCore.Extensions.Tests.Integration.SqlServer;

/// <summary>
/// Valid-by-default seed values for SQL Server: upsert INSERT payloads carry flattened
/// owned columns (e.g. Profile_VerifiedAt), whose CLR default (DateTime.MinValue) overflows
/// SQL Server's datetime range. Seeds that rely on the default must use a valid date.
/// </summary>
internal static class SeedProfiles
{
    public static readonly DateTime VerifiedAt = new(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc);

    public static CustomerProfile Valid => new() { VerifiedAt = VerifiedAt };
}

[Collection("sqlserver")]
public abstract class SqlServerTestBase(SqlServerFixture fixture)
{
    protected SqlServerFixture Fixture { get; } = fixture;

    protected void RequireDatabase()
    {
        if (Fixture.UnavailableReason is { } reason)
        {
            Assert.Skip(reason);
        }
    }
}
