using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// Tier 3: JSON column writes (SQL Server); whole-document replacement and per-path
// JSON_MODIFY patches, mirroring EF's own JSON_MODIFY nesting for owned-ToJson
// containers. Whole-document SET serializes the container at bind time through
// JsonDocumentWritePlan (EF's own JSON value writers, EF JSON names and EF document
// layout); per-path SET folds all paths of one container into a single
// nested JSON_MODIFY chain at the first path-Set's position (inner = first Set).
// A NULL patch parameter pins JSON_MODIFY's own documented removal semantics.
public class JsonColumnWriteGoldenSqlTests
{
    [Fact]
    public void Whole_document_set_serializes_poco_json()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, new ContactInfo
                {
                    Email = "a@b.c",
                    City = "Austin",
                    ZipCode = 78701
                })));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Contact] = @p0 " +
            "WHERE [Id] = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal("{\"City\":\"Austin\",\"Email\":\"a@b.c\",\"ZipCode\":78701}", p["@p0"]);
        Assert.Equal(1, p["@p1"]);

        // EF writes null members explicitly in a fresh document (whole-document writes
        // replace the column like an EF insert, so City:null is present, not omitted).
        var (_, nullOmitted) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, new ContactInfo
                {
                    Email = "a@b.c",
                    City = null,
                    ZipCode = 78701
                })));
        Assert.Equal("{\"City\":null,\"Email\":\"a@b.c\",\"ZipCode\":78701}", Harness.Params(nullOmitted)["@p0"]);

        // Setting the whole container to null replaces the document with SQL NULL.
        var (nullSql, nullParams) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, (ContactInfo?)null)));
        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Contact] = @p0 " +
            "WHERE [Id] = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            nullSql);
        Assert.Null(Harness.Params(nullParams)["@p0"]);
    }

    [Fact]
    public void Single_path_set_patches_with_JSON_MODIFY()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")));

        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Contact] = JSON_MODIFY([Contact], '$.City', @p0) " +
            "WHERE [Id] = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal("Austin", p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void Two_paths_merge_into_one_nested_chain_inner_first()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Contact.ZipCode, 78701)));

        // Inner = FIRST Set ($.City); user call order; one column position.
        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Contact] = JSON_MODIFY(JSON_MODIFY([Contact], '$.City', @p0), '$.ZipCode', @p1) " +
            "WHERE [Id] = @p2; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal("Austin", p["@p0"]);
        Assert.Equal(78701, p["@p1"]);
        Assert.Equal(1, p["@p2"]);
    }

    [Fact]
    public void Null_patch_value_pins_JSON_MODIFY_removal_semantics()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set<string>(x => x.Contact.City, (string?)null)));

        // Documented SQL Server semantics for the NULL new value: JSON_MODIFY
        // removes the member. The library pins that choice rather than inventing
        // an explicit-null wrapper (JSON_QUERY('null')) EF does not emit either.
        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Contact] = JSON_MODIFY([Contact], '$.City', @p0) " +
            "WHERE [Id] = @p1; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Null(p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void Parameter_counter_shared_with_plain_columns()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 7)
                .Set(x => x.Name, "n")
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Active, true)));

        // Emission order = user call order; the folded chain sits at the first
        // path-Set's position and its params number sequentially with the rest.
        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Name] = @p0, " +
            "[Contact] = JSON_MODIFY([Contact], '$.City', @p1), " +
            "[Active] = @p2 " +
            "WHERE [Id] = @p3; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal("n", p["@p0"]);
        Assert.Equal("Austin", p["@p1"]);
        Assert.Equal(true, p["@p2"]);
        Assert.Equal(7, p["@p3"]);
    }

    [Fact]
    public void Computed_path_patch_value_composes()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, x => x.Name)));

        // A computed SET RHS is the patch's new-value argument, exactly as it
        // is a plain column assignment's RHS.
        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Contact] = JSON_MODIFY([Contact], '$.City', [Name]) " +
            "WHERE [Id] = @p0; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);
        Assert.Single(parameters);
    }

    [Fact]
    public void Whole_and_path_same_container_throws_in_both_orders()
    {
        var pathThenWhole = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Contact, new ContactInfo { Email = "a@b.c" }))));

        var wholeThenPath = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, new ContactInfo { Email = "a@b.c" })
                .Set(x => x.Contact.City, "Austin"))));

        Assert.IsType<InvalidOperationException>(pathThenWhole);
        Assert.Contains("whole JSON container 'Contact'", pathThenWhole.Message);
        Assert.IsType<InvalidOperationException>(wholeThenPath);
        Assert.Contains("whole JSON container 'Contact'", wholeThenPath.Message);
    }

    [Fact]
    public void Same_path_twice_throws()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Contact.City, "Dallas"))));

        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("JSON path '$.City' on container 'Contact'", ex.Message);
    }

    [Fact]
    public void Upsert_matched_update_patches_qualified_by_target_alias()
    {
        var (sql, parameters) = Harness.GenerateSingle(b => b
            .Upsert<Customer>(u => u
                .MatchOn(x => x.Id)
                .Update(x => x.Contact.City, "Austin")
                .Insert(new Customer { Id = 5, Code = "C1", Name = "N" })));

        // The outer reference is the MERGE target alias [t], matching EF's own
        // correlated JSON patch shape.
        Assert.Equal(
            "DECLARE @rc0 int; " +
            // F1 fix: the INSERT payload (MERGE source) also carries the flattened owned Profile
        // columns; the JSON container column stays excluded (structural gap by design).
        "MERGE INTO [Customers] WITH (HOLDLOCK) AS [t] USING (VALUES (@p0, @p1, @p2, @p3, @p4, @p5)) AS [s] ([Id], [Active], [Code], [Name], [Profile_DisplayName], [Profile_VerifiedAt]) " +
            "ON [t].[Id] = [s].[Id] " +
            "WHEN MATCHED THEN UPDATE SET [Contact] = JSON_MODIFY([t].[Contact], '$.City', @p6) " +
            "WHEN NOT MATCHED THEN INSERT ([Id], [Active], [Code], [Name], [Profile_DisplayName], [Profile_VerifiedAt]) VALUES ([s].[Id], [s].[Active], [s].[Code], [s].[Name], [s].[Profile_DisplayName], [s].[Profile_VerifiedAt]); " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            sql);

        var p = Harness.Params(parameters);
        Assert.Equal(5, p["@p0"]);
        Assert.Equal(false, p["@p1"]);
        Assert.Equal("C1", p["@p2"]);
        Assert.Equal("N", p["@p3"]);
        Assert.Equal("Austin", p["@p6"]);
    }

    [Fact]
    public void Chunk_split_counts_one_param_per_path_value()
    {
        // Op #0: 2 path-Set values + 1 Where param = 3 params; Op #1: 2 more.
        // MaxParametersPerCommand = 3 forces a chunk split between the operations,
        // proving the planner counted each merged path value as 1 parameter
        // (merged chain emission consumes exactly the same 3/@chunk).
        var options = new BulkExecuteOptions { MaxParametersPerCommand = 3 };
        var chunks = Harness.Generate(b =>
        {
            b.Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Contact.ZipCode, 78701));
            b.Update<Customer>(op => op
                .Where(x => x.Id == 2)
                .Set(x => x.Name, "n"));
        }, options);

        Assert.Equal(2, chunks.Count);

        var first = Harness.Normalize(chunks[0].CommandText);
        Assert.Equal(
            "DECLARE @rc0 int; " +
            "UPDATE [Customers] SET [Contact] = JSON_MODIFY(JSON_MODIFY([Contact], '$.City', @p0), '$.ZipCode', @p1) " +
            "WHERE [Id] = @p2; " +
            "SET @rc0 = @@ROWCOUNT; " +
            "SELECT @rc0 AS Op0;",
            first);
        Assert.Equal(3, chunks[0].Parameters.Count);

        var second = Harness.Normalize(chunks[1].CommandText);
        Assert.Equal(
            "DECLARE @rc1 int; " +
            "UPDATE [Customers] SET [Name] = @p0 " +
            "WHERE [Id] = @p1; " +
            "SET @rc1 = @@ROWCOUNT; " +
            "SELECT @rc1 AS Op1;",
            second);
        Assert.Equal(2, chunks[1].Parameters.Count);
    }

}

// The computed (lambda) whole-document SET fence: enforced at bind in BulkBatch for
// Update Set(...) and Upsert Update(...). A whole container document is serialized at
// bind time, so it cannot be the result of a computed SQL expression; the plan explains
// the rule to the caller instead.
public class JsonComputedWholeDocumentFenceTests
{
    [Fact]
    public void Computed_whole_document_set_throws()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, x => x.Contact))));

        Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("Computed SET expressions are not supported for the whole JSON container 'Contact'", ex.Message);
    }

    [Fact]
    public void Computed_whole_document_upsert_update_throws()
    {
        var ex = Record.Exception(() => Harness.GenerateSingle(b => b
            .Upsert<Customer>(u => u
                .MatchOn(x => x.Id)
                .Update(x => x.Contact, x => x.Contact)
                .Insert(new Customer { Id = 1, Code = "C1", Name = "N1" }))));

        Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("Computed update expressions are not supported for the whole JSON container 'Contact'", ex.Message);
    }
}
