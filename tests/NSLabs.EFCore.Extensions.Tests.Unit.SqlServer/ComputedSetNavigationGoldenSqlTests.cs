using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// Tier 1: FK reference navigations in computed SET RHS. Every golden pins the exact
// subquery shape: (SELECT [n{k}].{col} FROM {table} AS [n{k}] WHERE {inner} = {outer}...).
public class ComputedSetNavigationGoldenSqlTests
{
    private const string ItemOrderAmountSubquery =
        "(SELECT [n0].[Amount] FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [Items].[OrderNo])";

    [Fact]
    public void Single_hop_reference_navigation_reads_related_scalar()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => (int)x.Order.Amount)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Items] SET [Key3] = " + ItemOrderAmountSubquery + " " +
            "WHERE [Id] = @p0; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        // The navigation itself contributes 0 parameters; the only param is the Where.
        var p0 = Assert.Single(parameters);
        Assert.Equal("@p0", p0.Name);
        Assert.Equal(1, p0.Value);
    }

    [Fact]
    public void Nav_set_contributes_no_params_and_shares_counter_with_constant_set()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => (int)x.Order.Amount)
                .Set(x => x.Key2, 7)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Items] SET [Key3] = " + ItemOrderAmountSubquery + ", [Key2] = @p0 " +
            "WHERE [Id] = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal(7, p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void Fk_on_related_table_flips_join_sides()
    {
        var (sql, _) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => (int)x.ExplicitOrder.Status + 1)));

        // FK declared on Order (related side): inner col = [ExplicitOrderItemId] (on [Orders]),
        // outer col = [Id] (on [Items]). The join flip of the Item.Order case, whose FK is
        // declared on the departure side.
        Assert.Contains(
            "SET [Key3] = ((SELECT [n0].[Status] FROM [Orders] AS [n0] " +
            "WHERE [n0].[ExplicitOrderItemId] = [Items].[Id]) + @p0)",
            sql);
    }

    [Fact]
    public void Upsert_matched_update_qualifies_outer_refs_with_target_alias()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Upsert<Item>(u => u
                .MatchOn(x => x.Id)
                .Update(x => x.Key3, x => (int)x.Order.Amount)
                .Insert(new Item { Id = 42, Key1 = "k" })));

        Assert.Contains(
            "WHEN MATCHED THEN UPDATE SET [Key3] = " +
            "(SELECT [n0].[Amount] FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [t].[OrderNo]) " +
            "WHEN NOT MATCHED",
            sql);

        Assert.Equal(42, Harness.Params(parameters)["@p0"]);
    }

    [Fact]
    public void Coalesce_over_navigation_yields_sql_null_for_unmatched_join()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.ExplicitOrderItemId ?? 0)));

        Assert.Contains(
            "SET [Key3] = COALESCE((SELECT [n0].[ExplicitOrderItemId] FROM [Orders] AS [n0] " +
            "WHERE [n0].[OrderNo] = [Items].[OrderNo]), @p0)",
            sql);
        Assert.Equal(0, Harness.Params(parameters)["@p0"]);
    }

    // SQL three-valued logic: a bare (SELECT ...) = @null comparison is UNKNOWN
    // for every row, so the CASE would always take ELSE; == null over a navigation
    // read must become IS NULL over the subquery (mirrors the JSON read fix).
    [Fact]
    public void Null_equality_over_navigation_in_SET_rhs_is_IS_NULL_test()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.ExplicitOrderItemId == null ? -1 : 7)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Items] SET [Key3] = CASE WHEN (SELECT [n0].[ExplicitOrderItemId] FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [Items].[OrderNo]) IS NULL THEN @p0 ELSE @p1 END " +
            "WHERE [Id] = @p2; " +
            "SET @rc0 = @@ROWCOUNT; SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal(-1, p["@p0"]);
        Assert.Equal(7, p["@p1"]);
        Assert.Equal(1, p["@p2"]);
    }

    [Fact]
    public void Not_null_equality_over_navigation_in_SET_rhs_is_IS_NOT_NULL_test()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => null != x.Order.ExplicitOrderItemId ? 7 : -1)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Items] SET [Key3] = CASE WHEN (SELECT [n0].[ExplicitOrderItemId] FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [Items].[OrderNo]) IS NOT NULL THEN @p0 ELSE @p1 END " +
            "WHERE [Id] = @p2; " +
            "SET @rc0 = @@ROWCOUNT; SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal(7, p["@p0"]);
        Assert.Equal(-1, p["@p1"]);
        Assert.Equal(1, p["@p2"]);
    }

    [Fact]
    public void Composite_fk_and_joins_all_pairs()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key1, x => x.CustomerPair.Tier)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Items] SET [Key1] = (SELECT [n0].[Tier] FROM [CustomerComps] AS [n0] " +
            "WHERE [n0].[ItemKey1] = [Items].[Key1] AND [n0].[ItemKey2] = [Items].[Key2]) " +
            "WHERE [Id] = @p0; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        Assert.Single(parameters);
    }

    [Fact]
    public void Multi_hop_nests_subqueries()
    {
        var (sql, _) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.ExplicitOrderedItem.Key3)));

        // hop 1: Item.Order ([n0] over [Orders]), hop 2: Order.ExplicitOrderedItem ([n1] over
        // [Items], FK on the Order side so inner col = [Id], outer = [n0].[ExplicitOrderItemId]).
        Assert.Contains(
            "SET [Key3] = (SELECT (SELECT [n1].[Key3] FROM [Items] AS [n1] " +
            "WHERE [n1].[Id] = [n0].[ExplicitOrderItemId]) " +
            "FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [Items].[OrderNo])",
            sql);
    }

    [Fact]
    public void Collection_navigation_in_set_rhs_throws()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Order>(op => op
                .Where(x => x.OrderNo == "O-1")
                .Set(x => x.Status, x => (OrderStatus)x.Customers.Count))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("collection navigation", notSupported.Message);
    }

    [Fact]
    public void Collection_navigation_after_reference_hop_throws_with_collection_message()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.Customers.Count))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("collection navigation", notSupported.Message);
    }


    [Fact]
    public void Reference_navigation_in_where_throws()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Order.Amount > 5m)
                .Set(x => x.Key3, 1))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("reference navigation", notSupported.Message);
        Assert.DoesNotContain("is not part of the EF model", notSupported.Message);
    }

    [Fact]
    public void Direct_reference_navigation_in_where_throws()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Order != null)
                .Set(x => x.Key3, 1))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("reference navigation", notSupported.Message);
    }

    [Fact]
    public void Collection_navigation_in_where_throws()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Order>(op => op
                .Where(x => x.Customers.Count > 0)
                .Set(x => x.Status, OrderStatus.Shipped))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("collection navigation", notSupported.Message);
    }

    [Fact]
    public void Collection_navigation_after_reference_hop_in_where_throws()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Order.Customers.Count > 0)
                .Set(x => x.Key3, 1))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("collection navigation", notSupported.Message);
    }

    [Fact]
    public void Nav_set_costs_zero_params_for_chunk_budgeting()
    {
        var chunks = Harness.Generate(b =>
        {
            for (var i = 0; i < 3; i++)
            {
                var id = i + 1;
                b.Update<Item>(op => op
                    .Where(x => x.Id == id)
                    .Set(x => x.Key3, x => (int)x.Order.Amount));
            }
        }, new BulkExecuteOptions { MaxParametersPerCommand = 2 });

        // Each op costs exactly 1 param (the Where); a nav SET adds none. Budget 2 packs
        // ops 0+1 into the first chunk and op 2 into the second.
        Assert.Equal(2, chunks.Count);
        var first = Harness.Normalize(chunks[0].CommandText);
        Assert.Contains("UPDATE [Items] SET [Key3] = " + ItemOrderAmountSubquery + " WHERE [Id] = @p0;", first);
        Assert.Contains("@p1;", first);
        var second = Harness.Normalize(chunks[1].CommandText);
        Assert.Contains("WHERE [Id] = @p0;", second);
        Assert.Equal(2, chunks[0].Parameters.Count);
        Assert.Single(chunks[1].Parameters);
    }

    [Fact]
    public void Method_call_wraps_navigation_subquery()
    {
        var (sql, _) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key1, x => x.CustomerPair.Tier.Trim())));

        Assert.Contains(
            "SET [Key1] = LTRIM(RTRIM((SELECT [n0].[Tier] FROM [CustomerComps] AS [n0] " +
            "WHERE [n0].[ItemKey1] = [Items].[Key1] AND [n0].[ItemKey2] = [Items].[Key2])))",
            sql);
    }
}
