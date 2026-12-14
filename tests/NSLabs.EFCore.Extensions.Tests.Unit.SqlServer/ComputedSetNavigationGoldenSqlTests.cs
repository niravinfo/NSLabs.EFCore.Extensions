using Microsoft.EntityFrameworkCore;
using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// Tier 1: FK reference navigations in computed SET RHS. Every golden pins the exact
// subquery shape: (SELECT [n{k}].{col} FROM {table} AS [n{k}] WHERE {inner} = {outer}...).
public class ComputedSetNavigationGoldenSqlTests
{
    private const string ItemOrderAmountSubquery =
        "CAST((SELECT [n0].[Amount] FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [Items].[OrderNo]) AS int)";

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
            "CAST((SELECT [n0].[Amount] FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [t].[OrderNo]) AS int) " +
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

    // A bare bool terminal two navigation hops deep must wrap as a comparison against
    // one TRUE parameter, exactly like the one-hop case: the terminal node is
    // SqlNavigationNode{ SqlNavigationNode{ SqlColumnNode }}, so the wrap has to unwrap
    // the whole chain. SQL Server rejects the raw subquery in CASE WHEN.
    [Fact]
    public void Multi_hop_bool_navigation_terminal_in_conditional_compares_to_true()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.ExplicitOrderedItem.Active ? 1 : 0)));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Items] SET [Key3] = CASE WHEN (SELECT (SELECT [n1].[Active] FROM [Items] AS [n1] " +
            "WHERE [n1].[Id] = [n0].[ExplicitOrderItemId]) " +
            "FROM [Orders] AS [n0] WHERE [n0].[OrderNo] = [Items].[OrderNo]) = @p0 THEN @p1 ELSE @p2 END " +
            "WHERE [Id] = @p3; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal(true, p["@p0"]);
        Assert.Equal(1, p["@p1"]);
        Assert.Equal(0, p["@p2"]);
        Assert.Equal(1, p["@p3"]);
    }

    [Fact]
    public void Navigation_enum_equality_converts_parameter_through_terminal_converter()
    {
        // Order.Status carries HasConversion<int>() in the shared model: the comparison
        // parameter must reach the subquery as the provider value (int 1), converted
        // through the terminal property's converter like a direct column comparison.
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order.Status == OrderStatus.Shipped ? 1 : 0)));

        Assert.Contains(
            "CASE WHEN (SELECT [n0].[Status] FROM [Orders] AS [n0] " +
            "WHERE [n0].[OrderNo] = [Items].[OrderNo]) = @p0 THEN @p1 ELSE @p2 END",
            sql);
        var p = Harness.Params(parameters);
        Assert.Equal(1, p["@p0"]);
        Assert.Equal(1, p["@p1"]);
        Assert.Equal(0, p["@p2"]);
        Assert.Equal(1, p["@p3"]);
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

    // The terminal property behind a navigation carries HasConversion<string>(): the
    // enum-normalized parameter (int) must convert to the provider string, exactly like
    // a direct column comparison. A raw int parameter would compare the stored text
    // against a number (provider error on Npgsql, wrong match elsewhere).
    [Fact]
    public void Navigation_string_converted_enum_equality_converts_parameter()
    {
        var (sql, parameters) = GenerateNavStringStatus(b => b
            .Update<NavStringStatusRoot>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Target.Status == OrderStatus.Shipped ? 1 : 0)));

        Assert.Contains(
            "(SELECT [n0].[Status] FROM [NavStringStatusTargets] AS [n0] " +
            "WHERE [n0].[Id] = [NavStringStatusRoots].[NavStringStatusTargetId]) = @p0",
            sql);
        Assert.Equal("Shipped", Harness.Params(parameters)["@p0"]);
    }

    [Fact]
    public void Navigation_string_converted_enum_relational_converts_parameter()
    {
        var (sql, parameters) = GenerateNavStringStatus(b => b
            .Update<NavStringStatusRoot>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Target.Status < OrderStatus.Delivered ? 1 : 0)));

        Assert.Contains(
            "(SELECT [n0].[Status] FROM [NavStringStatusTargets] AS [n0] " +
            "WHERE [n0].[Id] = [NavStringStatusRoots].[NavStringStatusTargetId]) < @p0",
            sql);
        Assert.Equal("Delivered", Harness.Params(parameters)["@p0"]);
    }

    [Fact]
    public void Navigation_json_string_converted_enum_equality_converts_parameter()
    {
        // JSON terminal inside a navigation subquery: same conversion rule as a direct
        // JSON read (the stored JSON representation is the provider value).
        var (sql, parameters) = GenerateNavStringStatus(b => b
            .Update<NavStringStatusRoot>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Target.Contact.Status == OrderStatus.Shipped ? 1 : 0)));

        Assert.Contains("JSON_VALUE([n0].[Contact], '$.Status')", sql);
        Assert.Equal("Shipped", Harness.Params(parameters)["@p0"]);
    }

    private static (string Sql, IReadOnlyList<SqlParam> Parameters) GenerateNavStringStatus(Action<IBulkBatch> build)
    {
        using var context = new NavStringStatusContext();
        var batch = new BulkBatch(context);
        build(batch);
        var chunks = new SqlServerProvider().Generate(
            batch.Operations,
            Harness.BulkExecuteOptionsDefaults.MaxParametersPerCommand,
            context);
        var chunk = Assert.Single(chunks);
        return (Harness.Normalize(chunk.CommandText), chunk.Parameters);
    }

    [Fact]
    public void Navigation_after_owned_hop_reads_related_scalar()
    {
        // Valid EF shape: Root.OwnsOne(Child) (table-sharing) + Child.HasOne(Warehouse).
        // The navigation tail must start at the root and walk the owned hop first;
        // restarting at the root entity for the Warehouse hop threw
        // "Property 'OwnedNavRoot.Warehouse' is not part of the EF model".
        var (sql, parameters) = GenerateOwnedNav(b => b
            .Update<OwnedNavRoot>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Name, x => x.Child!.Warehouse!.Code)));

        Assert.Contains(
            "(SELECT [n0].[Code] FROM [OwnedNavWarehouses] AS [n0] " +
            "WHERE [n0].[Id] = [OwnedNavRoots].[Child_WarehouseId])",
            sql);
        var p0 = Assert.Single(parameters);
        Assert.Equal("@p0", p0.Name);
        Assert.Equal(1, p0.Value);
    }

    [Fact]
    public void Whole_reference_navigation_null_guard_in_SET_rhs_names_navigation()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Item>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Key3, x => x.Order == null ? -1 : (int)x.Order.Amount))));

        Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("reference navigation", ex.Message);
    }

    private static (string Sql, IReadOnlyList<SqlParam> Parameters) GenerateOwnedNav(Action<IBulkBatch> build)
    {
        using var context = new OwnedNavContext();
        var batch = new BulkBatch(context);
        build(batch);
        var chunks = new SqlServerProvider().Generate(
            batch.Operations,
            Harness.BulkExecuteOptionsDefaults.MaxParametersPerCommand,
            context);
        var chunk = Assert.Single(chunks);
        return (Harness.Normalize(chunk.CommandText), chunk.Parameters);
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

// Test-local model for converter-through-navigation: the target's Status column and its
// JSON contact Status both store the enum as a string, so a comparison parameter is only
// correct once the terminal property's converter has run.
public sealed class NavStringStatusRoot
{
    public int Id { get; set; }

    public int? NavStringStatusTargetId { get; set; }

    public NavStringStatusTarget? Target { get; set; }

    public int Key3 { get; set; }
}

public sealed class NavStringStatusTarget
{
    public int Id { get; set; }

    public OrderStatus Status { get; set; }

    public NavStringStatusContact? Contact { get; set; }
}

public sealed class NavStringStatusContact
{
    public OrderStatus Status { get; set; }
}

internal sealed class NavStringStatusContext : DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.UseSqlServer("Server=tcp:localhost,1433;Database=BulkExtensionsTest;User Id=test;Password=test;TrustServerCertificate=True;");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NavStringStatusRoot>(entity =>
        {
            entity.ToTable("NavStringStatusRoots");
            entity.HasKey(x => x.Id);
            entity.HasOne(x => x.Target)
                .WithMany()
                .HasForeignKey(x => x.NavStringStatusTargetId);
        });

        modelBuilder.Entity<NavStringStatusTarget>(entity =>
        {
            entity.ToTable("NavStringStatusTargets");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasConversion<string>();
            entity.OwnsOne(x => x.Contact, b =>
            {
                b.ToJson();
                b.Property(x => x.Status).HasConversion<string>();
            });
        });
    }
}

// Test-local model for navigation-after-owned-hop: the owned Child (table-sharing,
// flattened onto the root row) owns the FK to Warehouse.
public sealed class OwnedNavRoot
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public OwnedNavChild? Child { get; set; }
}

public sealed class OwnedNavChild
{
    public int WarehouseId { get; set; }

    public OwnedNavWarehouse? Warehouse { get; set; }
}

public sealed class OwnedNavWarehouse
{
    public int Id { get; set; }

    public string Code { get; set; } = "";
}

internal sealed class OwnedNavContext : DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.UseSqlServer("Server=tcp:localhost,1433;Database=BulkExtensionsTest;User Id=test;Password=test;TrustServerCertificate=True;");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OwnedNavRoot>(entity =>
        {
            entity.ToTable("OwnedNavRoots");
            entity.HasKey(x => x.Id);
            entity.OwnsOne(x => x.Child, b =>
                b.HasOne(x => x.Warehouse).WithMany().HasForeignKey(x => x.WarehouseId));
        });

        modelBuilder.Entity<OwnedNavWarehouse>(entity =>
        {
            entity.ToTable("OwnedNavWarehouses");
            entity.HasKey(x => x.Id);
        });
    }
}
