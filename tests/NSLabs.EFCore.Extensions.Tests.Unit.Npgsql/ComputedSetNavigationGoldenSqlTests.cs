using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.Npgsql;

// Task 8 mirror of the SqlServer/Sqlite ComputedSetNavigationGoldenSqlTests: FK reference
// navigations in computed SET RHS, emitted as ANSI correlated scalar subqueries with
// PostgreSQL quoting. PG has no MERGE target alias: the matched-update path qualifies target
// columns as the quoted table name ("Table"."Col" per this generator's DO UPDATE convention),
// while plain UPDATE correlates to the bare quoted target table.
public class ComputedSetNavigationGoldenSqlTests
{
    private const string ItemOrderAmountSubquery =
        "(SELECT \"n0\".\"Amount\" FROM \"Orders\" AS \"n0\" WHERE \"n0\".\"OrderNo\" = \"Items\".\"OrderNo\")::int";

    [Fact]
    public void Single_hop_reference_navigation_reads_related_scalar()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => (int)x.Order.Amount)));

        Assert.Equal(
            "UPDATE \"Items\" SET \"Key3\" = " + ItemOrderAmountSubquery + " " +
            "WHERE \"Id\" = @p0;",
            sql);

        // The navigation itself contributes 0 parameters; the only param is the Where.
        var p0 = Assert.Single(parameters);
        Assert.Equal("@p0", p0.Name);
        Assert.Equal(1, p0.Value);
    }

    [Fact]
    public void Nav_set_contributes_no_params_and_shares_counter_with_constant_set()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => (int)x.Order.Amount)
                .Set(x => x.Key2, 7)));

        Assert.Equal(
            "UPDATE \"Items\" SET \"Key3\" = " + ItemOrderAmountSubquery + ", \"Key2\" = @p0 " +
            "WHERE \"Id\" = @p1;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal(7, p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void Fk_on_related_table_flips_join_sides()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => (int)x.ExplicitOrder.Status + 1)));

        // FK declared on Order (related side): inner col = "ExplicitOrderItemId" (on "Orders"),
        // outer col = "Id" (on "Items").
        Assert.Contains(
            "SET \"Key3\" = ((SELECT \"n0\".\"Status\" FROM \"Orders\" AS \"n0\" " +
            "WHERE \"n0\".\"ExplicitOrderItemId\" = \"Items\".\"Id\") + @p0)",
            sql);
    }

    [Fact]
    public void Upsert_matched_update_correlates_to_target_table_name()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Upsert<Item>(u => u
                .MatchOn(x => x.Id)
                .Update(x => x.Key3, x => (int)x.Order.Amount)
                .Insert(new Item { Id = 42, Key1 = "k" })));

        // PG DO UPDATE matches this generator's convention of qualifying target columns as
        // the quoted table name ("Table"."Col"), so the correlated outer reference is
        // "Items"."OrderNo"; not SQL Server's [t] alias, not SQLite's bare column.
        Assert.Contains(
            "ON CONFLICT (\"Id\") DO UPDATE SET \"Key3\" = " +
            "(SELECT \"n0\".\"Amount\" FROM \"Orders\" AS \"n0\" WHERE \"n0\".\"OrderNo\" = \"Items\".\"OrderNo\")",
            sql);

        Assert.Equal(42, NpgsqlHarness.Params(parameters)["@p0"]);
    }

    [Fact]
    public void Coalesce_over_navigation_yields_sql_null_for_unmatched_join()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.ExplicitOrderItemId ?? 0)));

        Assert.Contains(
            "SET \"Key3\" = COALESCE((SELECT \"n0\".\"ExplicitOrderItemId\" FROM \"Orders\" AS \"n0\" " +
            "WHERE \"n0\".\"OrderNo\" = \"Items\".\"OrderNo\"), @p0)",
            sql);
        Assert.Equal(0, NpgsqlHarness.Params(parameters)["@p0"]);
    }

    // SQL three-valued logic: a bare (SELECT ...) = @null comparison is UNKNOWN
    // for every row, so the CASE would always take ELSE; == null over a navigation
    // read must become IS NULL over the subquery (mirrors the JSON read fix).
    [Fact]
    public void Null_equality_over_navigation_in_SET_rhs_is_IS_NULL_test()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.ExplicitOrderItemId == null ? -1 : 7)));

        Assert.Equal(
            "UPDATE \"Items\" SET \"Key3\" = CASE WHEN (SELECT \"n0\".\"ExplicitOrderItemId\" FROM \"Orders\" AS \"n0\" WHERE \"n0\".\"OrderNo\" = \"Items\".\"OrderNo\") IS NULL THEN @p0 ELSE @p1 END " +
            "WHERE \"Id\" = @p2;",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal(-1, p["@p0"]);
        Assert.Equal(7, p["@p1"]);
        Assert.Equal(1, p["@p2"]);
    }

    [Fact]
    public void Not_null_equality_over_navigation_in_SET_rhs_is_IS_NOT_NULL_test()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => null != x.Order.ExplicitOrderItemId ? 7 : -1)));

        Assert.Equal(
            "UPDATE \"Items\" SET \"Key3\" = CASE WHEN (SELECT \"n0\".\"ExplicitOrderItemId\" FROM \"Orders\" AS \"n0\" WHERE \"n0\".\"OrderNo\" = \"Items\".\"OrderNo\") IS NOT NULL THEN @p0 ELSE @p1 END " +
            "WHERE \"Id\" = @p2;",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal(7, p["@p0"]);
        Assert.Equal(-1, p["@p1"]);
        Assert.Equal(1, p["@p2"]);
    }

    [Fact]
    public void Composite_fk_and_joins_all_pairs()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key1, x => x.CustomerPair.Tier)));

        Assert.Equal(
            "UPDATE \"Items\" SET \"Key1\" = (SELECT \"n0\".\"Tier\" FROM \"CustomerComps\" AS \"n0\" " +
            "WHERE \"n0\".\"ItemKey1\" = \"Items\".\"Key1\" AND \"n0\".\"ItemKey2\" = \"Items\".\"Key2\") " +
            "WHERE \"Id\" = @p0;",
            sql);
        Assert.Single(parameters);
    }

    [Fact]
    public void Multi_hop_nests_subqueries()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.ExplicitOrderedItem.Key3)));

        // hop 1: Item.Order ("n0" over "Orders"), hop 2: Order.ExplicitOrderedItem ("n1" over
        // "Items", FK on the Order side so inner col = "Id", outer = "n0"."ExplicitOrderItemId").
        Assert.Contains(
            "SET \"Key3\" = (SELECT (SELECT \"n1\".\"Key3\" FROM \"Items\" AS \"n1\" " +
            "WHERE \"n1\".\"Id\" = \"n0\".\"ExplicitOrderItemId\") " +
            "FROM \"Orders\" AS \"n0\" WHERE \"n0\".\"OrderNo\" = \"Items\".\"OrderNo\")",
            sql);
    }

    [Fact]
    public void Nav_counter_is_deterministic_per_statement()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => (int)x.Order.Amount)
                .Set(x => x.Key1, x => x.CustomerPair.Tier)));

        // Depth-first emission order: the first Set's subquery takes "n0", the second "n1".
        Assert.Contains("FROM \"Orders\" AS \"n0\"", sql);
        Assert.Contains("FROM \"CustomerComps\" AS \"n1\"", sql);
        Assert.DoesNotContain("n2", sql);
    }

    // Two hops here: the bool terminal is SqlNavigationNode{ SqlNavigationNode{
    // SqlColumnNode }}, so the TRUE-comparison wrap must unwrap the whole chain.
    [Fact]
    public void Multi_hop_bool_navigation_terminal_in_conditional_compares_to_true()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.ExplicitOrderedItem.Active ? 1 : 0)));

        Assert.Contains(
            "CASE WHEN (SELECT (SELECT \"n1\".\"Active\" FROM \"Items\" AS \"n1\" " +
            "WHERE \"n1\".\"Id\" = \"n0\".\"ExplicitOrderItemId\") " +
            "FROM \"Orders\" AS \"n0\" WHERE \"n0\".\"OrderNo\" = \"Items\".\"OrderNo\") = @p0 THEN @p1 ELSE @p2 END",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal(true, p["@p0"]);
        Assert.Equal(1, p["@p1"]);
        Assert.Equal(0, p["@p2"]);
        Assert.Equal(1, p["@p3"]);
    }

    [Fact]
    public void Collection_navigation_in_set_rhs_throws()
    {
        var ex = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Order>(op => op
                .Where(x => x.OrderNo == "O-1")
                .Set(x => x.Status, x => (OrderStatus)x.Customers.Count))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("collection navigation", notSupported.Message);
    }

    [Fact]
    public void Collection_navigation_after_reference_hop_throws_with_collection_message()
    {
        var ex = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.Customers.Count))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("collection navigation", notSupported.Message);
    }


    [Fact]
    public void Reference_navigation_in_where_throws()
    {
        var ex = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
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
        var ex = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Order != null)
                .Set(x => x.Key3, 1))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("reference navigation", notSupported.Message);
    }

    [Fact]
    public void Collection_navigation_in_where_throws()
    {
        var ex = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Order>(op => op
                .Where(x => x.Customers.Count > 0)
                .Set(x => x.Status, OrderStatus.Shipped))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("collection navigation", notSupported.Message);
    }

    [Fact]
    public void Collection_navigation_after_reference_hop_in_where_throws()
    {
        var ex = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Order.Customers.Count > 0)
                .Set(x => x.Key3, 1))));

        var notSupported = Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("collection navigation", notSupported.Message);
    }

    [Fact]
    public void Nav_set_costs_zero_params_for_operation_budgeting()
    {
        // Npgsql emits one statement per operation; the planner still throws when a single
        // operation exceeds the budget. With MaxParametersPerCommand=3, three nav UPDATEs
        // (1 param each; the nav contributes 0) all generate instead of throwing.
        var chunks = NpgsqlHarness.Generate(b =>
        {
            for (var i = 0; i < 3; i++)
            {
                var id = i + 1;
                b.Update<Item>(op => op
                    .Where(x => x.Id == id)
                    .Set(x => x.Key3, x => (int)x.Order.Amount));
            }
        }, new BulkExecuteOptions { MaxParametersPerCommand = 3 });

        Assert.Equal(3, chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            var sql = NpgsqlHarness.Normalize(chunks[i].CommandText);
            Assert.Contains(
                "SET \"Key3\" = " + ItemOrderAmountSubquery + " WHERE \"Id\" = @p0;",
                sql);
            Assert.Single(chunks[i].Parameters);
        }
    }

    [Fact]
    public void Method_call_wraps_navigation_subquery()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key1, x => x.CustomerPair.Tier.Trim())));

        // PostgreSQL maps Trim to TRIM (single function), like SQLite.
        Assert.Contains(
            "SET \"Key1\" = TRIM((SELECT \"n0\".\"Tier\" FROM \"CustomerComps\" AS \"n0\" " +
            "WHERE \"n0\".\"ItemKey1\" = \"Items\".\"Key1\" AND \"n0\".\"ItemKey2\" = \"Items\".\"Key2\"))",
            sql);
    }
}