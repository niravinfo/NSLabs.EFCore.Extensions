using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.Npgsql;

// Task 8 flattened-tier mirrors of the SqlServer/Sqlite FlattenedNestedGoldenSqlTests:
// complex-type and owned-entity members resolve to ordinary flattened columns everywhere
// (the resolver is provider-neutral), so these pin the PostgreSQL rendering. Like SQLite,
// PostgreSQL string concat is ||, so the owned SET read matches the SQLite golden rather
// than SQL Server's CONCAT.
public class NpgsqlFlattenedNestedGoldenSqlTests
{
    [Fact]
    public void Flattened_complex_column_in_SET()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key2, x => x.Details.Zone + 1)));

        Assert.Equal(
            "UPDATE \"Items\" SET \"Key2\" = (\"Details_Zone\" + @p0) WHERE \"Id\" = @p1;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal(1, p["@p0"]!);
        Assert.Equal(1, p["@p1"]!);
    }

    [Fact]
    public void Flattened_owned_column_in_SET()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Profile.DisplayName + "!")));

        // String concat is || on PostgreSQL, like SQLite (unlike SQL Server's CONCAT).
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = (\"Profile_DisplayName\" || @p0) WHERE \"Id\" = @p1;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("!", p["@p0"]!);
        Assert.Equal(1, p["@p1"]!);
    }

    [Fact]
    public void Flattened_column_in_Where()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Details.City == "Portland")
                .Set(x => x.Key2, 1)));

        Assert.Equal(
            "UPDATE \"Items\" SET \"Key2\" = @p0 WHERE \"Details_City\" = @p1;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal(1, p["@p0"]!);
        Assert.Equal("Portland", p["@p1"]!);
    }

    [Fact]
    public void SET_target_through_flattened_member_binds_real_column()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Details.Street, "Main")));

        Assert.Equal(
            "UPDATE \"Items\" SET \"Details_Street\" = @p0 WHERE \"Id\" = @p1;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("Main", p["@p0"]!);
        Assert.Equal(1, p["@p1"]!);
    }

    [Fact]
    public void SET_target_through_FK_navigation_throws()
    {
        var ex = Assert.Throws<NotSupportedException>(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Order!.OrderNo, "O-9"))));

        Assert.Contains("SET target", ex.Message);

        var direct = Assert.Throws<NotSupportedException>(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Order, new Order()))));

        Assert.Contains("SET target", direct.Message);
    }

    [Fact]
    public void Whole_flattened_container_as_SET_target_throws()
    {
        var complex = Assert.Throws<NotSupportedException>(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Details, new ItemDetails()))));

        Assert.Contains("SET target", complex.Message);

        var owned = Assert.Throws<NotSupportedException>(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Profile, new CustomerProfile()))));

        Assert.Contains("SET target", owned.Message);
    }
}