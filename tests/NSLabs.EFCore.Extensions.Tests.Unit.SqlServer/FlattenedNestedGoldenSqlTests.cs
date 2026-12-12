using NSLabs.EFCore.Extensions;
using NSLabs.EFCore.Extensions.Tests.Common;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

/// <summary>
/// Tier 2 goldens: complex-type and owned-entity members flattened into same-table
/// columns, used as computed SET RHS values, Where reads, and SET targets.
/// Column names are EF's actual flattened mappings (verified against the model):
/// Item.Details -> [Details_Street], [Details_City], [Details_Zone];
/// Customer.Profile (owned) -> [Profile_DisplayName].
/// </summary>
public class FlattenedNestedGoldenSqlTests
{
    [Fact]
    public void Flattened_complex_column_in_SET()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key2, x => x.Details.Zone + 1)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Items] SET [Key2] = ([Details_Zone] + @p0) WHERE [Id] = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal(1, p["@p0"]!);
        Assert.Equal(1, p["@p1"]!);
    }

    [Fact]
    public void Flattened_owned_column_in_SET()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Profile.DisplayName + "!")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Name] = ([Profile_DisplayName] + @p0) WHERE [Id] = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal("!", p["@p0"]!);
        Assert.Equal(1, p["@p1"]!);
    }

    [Fact]
    public void Flattened_column_in_Where()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Details.City == "Portland")
                .Set(x => x.Key2, 1)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Items] SET [Key2] = @p0 WHERE [Details_City] = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal(1, p["@p0"]!);
        Assert.Equal("Portland", p["@p1"]!);
    }

    [Fact]
    public void SET_target_through_flattened_member_binds_real_column()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Details.Street, "Main")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Items] SET [Details_Street] = @p0 WHERE [Id] = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal("Main", p["@p0"]!);
        Assert.Equal(1, p["@p1"]!);
    }

    [Fact]
    public void SET_target_through_FK_navigation_throws()
    {
        var ex = Assert.Throws<NotSupportedException>(() => Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Order!.OrderNo, "O-9"))));

        Assert.Contains("SET target", ex.Message);

        var direct = Assert.Throws<NotSupportedException>(() => Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Order, new Order()))));

        Assert.Contains("SET target", direct.Message);
    }

    [Fact]
    public void Whole_flattened_container_as_SET_target_throws()
    {
        var complex = Assert.Throws<NotSupportedException>(() => Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Details, new ItemDetails()))));

        Assert.Contains("SET target", complex.Message);

        var owned = Assert.Throws<NotSupportedException>(() => Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Profile, new CustomerProfile()))));

        Assert.Contains("SET target", owned.Message);
    }
}
