using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.Sqlite;

// Task 7 mirror of the SqlServer JsonColumnWriteGoldenSqlTests: JSON column writes on
// SQLite; whole-document replacement and per-path json_set patches. Whole-document SET
// serializes the POCO at bind time exactly like SQL Server; per-path SET folds all paths
// of one container into a single nested json_set chain at the first path-Set's position
// (inner = first Set), mirroring EF's own patch nesting.
//
// DELIBERATE provider divergence (note for Task 11 docs): with a SQL NULL value,
// json_set stores JSON null at the path; it does NOT remove the member like SQL
// Server's JSON_MODIFY default mode does. This is provider-faithful: mirror SQLite's
// own json_set semantics rather than emulating JSON_MODIFY's removal.
public class JsonColumnWriteGoldenSqlTests
{
    [Fact]
    public void Whole_document_set_serializes_poco_json()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, new ContactInfo
                {
                    Email = "a@b.c",
                    City = "Austin",
                    ZipCode = 78701
                })));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = @p0 " +
            "WHERE \"Id\" = @p1;",
            sql);

        var p = SqliteHarness.Params(parameters);
        Assert.Equal("{\"City\":\"Austin\",\"Email\":\"a@b.c\",\"ZipCode\":78701}", p["@p0"]);
        Assert.Equal(1, p["@p1"]);

        // EF writes null members explicitly in a fresh document (whole-document writes
        // replace the column like an EF insert, so City:null is present, not omitted).
        var (_, nullOmitted) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, new ContactInfo
                {
                    Email = "a@b.c",
                    City = null,
                    ZipCode = 78701
                })));
        Assert.Equal("{\"City\":null,\"Email\":\"a@b.c\",\"ZipCode\":78701}", SqliteHarness.Params(nullOmitted)["@p0"]);

        // Setting the whole container to null replaces the document with SQL NULL.
        var (nullSql, nullParams) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, (ContactInfo?)null)));
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = @p0 " +
            "WHERE \"Id\" = @p1;",
            nullSql);
        Assert.Null(SqliteHarness.Params(nullParams)["@p0"]);
    }

    [Fact]
    public void Single_path_set_patches_with_json_set()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = json_set(\"Contact\", '$.City', @p0) " +
            "WHERE \"Id\" = @p1;",
            sql);

        var p = SqliteHarness.Params(parameters);
        Assert.Equal("Austin", p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void Two_paths_merge_into_one_nested_chain_inner_first()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Contact.ZipCode, 78701)));

        // Inner = FIRST Set ($.City); user call order; one column position; matching
        // the SQL Server golden's JSON_MODIFY nesting semantics exactly.
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = json_set(json_set(\"Contact\", '$.City', @p0), '$.ZipCode', @p1) " +
            "WHERE \"Id\" = @p2;",
            sql);

        var p = SqliteHarness.Params(parameters);
        Assert.Equal("Austin", p["@p0"]);
        Assert.Equal(78701, p["@p1"]);
        Assert.Equal(1, p["@p2"]);
    }

    [Fact]
    public void Null_patch_value_pins_json_set_json_null_semantics()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set<string>(x => x.Contact.City, (string?)null)));

        // Documented SQLite semantics for the SQL NULL new value: json_set stores a
        // JSON null at the path; it does NOT remove the member (JSON_MODIFY's default
        // mode on SQL Server does). Deliberate, provider-faithful divergence.
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = json_set(\"Contact\", '$.City', @p0) " +
            "WHERE \"Id\" = @p1;",
            sql);

        var p = SqliteHarness.Params(parameters);
        Assert.Null(p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void Parameter_counter_shared_with_plain_columns()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 7)
                .Set(x => x.Name, "n")
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Active, true)));

        // Emission order = user call order; the folded chain sits at the first
        // path-Set's position and its params number sequentially with the rest.
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0, " +
            "\"Contact\" = json_set(\"Contact\", '$.City', @p1), " +
            "\"Active\" = @p2 " +
            "WHERE \"Id\" = @p3;",
            sql);

        var p = SqliteHarness.Params(parameters);
        Assert.Equal("n", p["@p0"]);
        Assert.Equal("Austin", p["@p1"]);
        Assert.Equal(true, p["@p2"]);
        Assert.Equal(7, p["@p3"]);
    }

    [Fact]
    public void Computed_path_patch_value_composes()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, x => x.Name)));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = json_set(\"Contact\", '$.City', \"Name\") " +
            "WHERE \"Id\" = @p0;",
            sql);
        Assert.Single(parameters);
    }

    [Fact]
    public void Whole_and_path_same_container_throws_in_both_orders()
    {
        var pathThenWhole = Record.Exception(() => SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Contact, new ContactInfo { Email = "a@b.c" }))));

        var wholeThenPath = Record.Exception(() => SqliteHarness.GenerateSingle(b => b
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
        var ex = Record.Exception(() => SqliteHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Contact.City, "Dallas"))));

        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("JSON path '$.City' on container 'Contact'", ex.Message);
    }

    [Fact]
    public void Upsert_matched_update_patches_bare_container_column()
    {
        var chunks = SqliteHarness.Generate(b => b
            .Upsert<Customer>(u => u
                .MatchOn(x => x.Id)
                .Update(x => x.Contact.City, "Austin")
                .Insert(new Customer { Id = 5, Code = "C1", Name = "N" })));

        Assert.Single(chunks);
        var sql = SqliteHarness.Normalize(chunks[0].CommandText);

        // SQLite upsert matched-update style: bare quoted columns, no target alias -
        // the container reference is plain "Contact", not [t].[Contact].
        // F1 fix: the INSERT payload also carries the flattened owned Profile columns
        // (Profile_DisplayName, Profile_VerifiedAt); the JSON container stays excluded.
        Assert.Equal(
            "INSERT INTO \"Customers\" (\"Id\", \"Active\", \"Code\", \"Name\", \"Profile_DisplayName\", \"Profile_VerifiedAt\") " +
            "VALUES (@p0, @p1, @p2, @p3, @p4, @p5) " +
            "ON CONFLICT (\"Id\") DO UPDATE SET \"Contact\" = json_set(\"Contact\", '$.City', @p6);",
            sql);

        var p = SqliteHarness.Params(chunks[0].Parameters);
        Assert.Equal(5, p["@p0"]);
        Assert.Equal(false, p["@p1"]);
        Assert.Equal("C1", p["@p2"]);
        Assert.Equal("N", p["@p3"]);
        Assert.Equal("Austin", p["@p6"]);
    }

    [Fact]
    public void Chunk_budget_counts_one_param_per_path_value()
    {
        // SQLite emits one statement per operation; the planner counts each merged
        // path value as 1 parameter (op #0: 2 path values + 1 Where = 3). With
        // MaxParametersPerCommand = 3 the operation fits exactly; proving planning
        // and emission agree on the merged chain's parameter cost.
        var options = new BulkExecuteOptions { MaxParametersPerCommand = 3 };
        var chunks = SqliteHarness.Generate(b =>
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

        var first = SqliteHarness.Normalize(chunks[0].CommandText);
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = json_set(json_set(\"Contact\", '$.City', @p0), '$.ZipCode', @p1) " +
            "WHERE \"Id\" = @p2;",
            first);
        Assert.Equal(3, chunks[0].Parameters.Count);

        var second = SqliteHarness.Normalize(chunks[1].CommandText);
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0 " +
            "WHERE \"Id\" = @p1;",
            second);
        Assert.Equal(2, chunks[1].Parameters.Count);
    }

    [Fact]
    public void Bool_path_patch_uses_ef_json_boolean_token()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact!.Vip, true)));

        // json_set with a raw bool parameter would store the JSON number 1 (the
        // Microsoft.Data.Sqlite binder binds bool as INTEGER), which EF cannot
        // materialize back as a bool. The patch value is the EF JSON writer token
        // ("true") wrapped in json(), so a real JSON boolean lands in the document.
        Assert.Equal(
            "UPDATE \"JsonEnumCustomers\" SET \"Contact\" = json_set(\"Contact\", '$.Vip', json(@p0)) " +
            "WHERE \"Id\" = @p1;",
            sql);

        var p = SqliteHarness.Params(parameters);
        Assert.Equal("true", p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void TimeOnly_path_patch_uses_ef_json_writer_format()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<TypedJsonCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact!.At, new TimeOnly(12, 0))));

        // The binder would store "12:00:00"; EF's JSON writer (and the library's own
        // Where comparison format) uses "12:00:00.0000000".
        Assert.Equal(
            "UPDATE \"TypedJsonCustomers\" SET \"Contact\" = json_set(\"Contact\", '$.At', json(@p0)) " +
            "WHERE \"Id\" = @p1;",
            sql);

        var p = SqliteHarness.Params(parameters);
        Assert.Equal("\"12:00:00.0000000\"", p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void TimeSpan_path_patch_uses_ef_json_writer_format()
    {
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<TypedJsonCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact!.Span, TimeSpan.FromMinutes(90))));

        Assert.Equal(
            "UPDATE \"TypedJsonCustomers\" SET \"Contact\" = json_set(\"Contact\", '$.Span', json(@p0)) " +
            "WHERE \"Id\" = @p1;",
            sql);

        var p = SqliteHarness.Params(parameters);
        Assert.Equal("\"1:30:00\"", p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void Ulong_max_value_path_patch_throws_instead_of_corrupting()
    {
        // The binder would wrap ulong.MaxValue to -1 (unchecked long cast); SQLite
        // JSON numbers also cannot represent it exactly. Fail loudly at generation.
        var ex = Record.Exception(() => SqliteHarness.GenerateSingle(b => b
            .Update<TypedJsonCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact!.Big, ulong.MaxValue))));

        Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("ulong", ex.Message);
    }

    [Fact]
    public void Computed_bool_path_patch_from_non_parameter_throws()
    {
        // A SQL-sourced bool (column / json_extract) is INTEGER 1/0 in SQLite, which
        // json_set would store as a JSON number. Reject loudly instead of corrupting.
        var ex = Record.Exception(() => SqliteHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact!.Vip, x => x.Contact!.Vip))));

        Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("Vip", ex.Message);
    }

    [Fact]
    public void Computed_bool_path_patch_from_captured_parameter_uses_token()
    {
        var vip = true;
        var (sql, parameters) = SqliteHarness.GenerateSingle(b => b
            .Update<JsonEnumCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact!.Vip, x => vip)));

        Assert.Equal(
            "UPDATE \"JsonEnumCustomers\" SET \"Contact\" = json_set(\"Contact\", '$.Vip', json(@p0)) " +
            "WHERE \"Id\" = @p1;",
            sql);

        var p = SqliteHarness.Params(parameters);
        Assert.Equal("true", p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }
}
