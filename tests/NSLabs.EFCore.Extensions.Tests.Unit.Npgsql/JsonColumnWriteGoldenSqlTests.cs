using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.Npgsql;

// Task 8 mirror of the SqlServer/Sqlite JsonColumnWriteGoldenSqlTests: JSON column writes on
// PostgreSQL; whole-document replacement and per-path jsonb_set patches. Whole-document SET
// serializes the POCO at bind time exactly like the other providers, but the pre-serialized
// text parameter is cast ::jsonb because the column is jsonb. Per-path SET folds all paths
// of one container into a single nested jsonb_set chain at the first path-Set's position
// (inner = first Set), matching the cross-provider contract (JSON_MODIFY / json_set nesting).
// Patch values wrap in COALESCE(to_jsonb(...), 'null'::jsonb) because jsonb_set's third
// argument must be jsonb and
// the raw value arrives as a bare CLR scalar (to_jsonb('Austin') = "Austin", unlike
// 'Austin'::jsonb which errors; 'Austin' is not valid JSON).
//
// A SQL NULL patch value stores a JSON null at the path only: jsonb_set is STRICT and
// to_jsonb(SQL NULL) is SQL NULL, which would otherwise NULL the WHOLE document, and an
// untyped NULL parameter cannot drive to_jsonb(anyelement) at all. Known-null patches
// emit the 'null'::jsonb literal with no parameter; runtime-null values are covered by
// COALESCE(to_jsonb(...), 'null'::jsonb). This matches SQLite's json_set; SQL Server's
// JSON_MODIFY removes the member instead. See the generator comment.
public class JsonColumnWriteGoldenSqlTests
{
    [Fact]
    public void Whole_document_set_serializes_poco_json_with_jsonb_cast()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, new ContactInfo
                {
                    Email = "a@b.c",
                    City = "Austin",
                    ZipCode = 78701
                })));

        // The bind-time serialized document is text; the "Contact" column is jsonb, so the
        // parameter carries an explicit ::jsonb cast (the brief's pinned convention).
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = @p0::jsonb " +
            "WHERE \"Id\" = @p1;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("{\"City\":\"Austin\",\"Email\":\"a@b.c\",\"ZipCode\":78701}", p["@p0"]);
        Assert.Equal(1, p["@p1"]);

        // EF writes null members explicitly in a fresh document (whole-document writes
        // replace the column like an EF insert, so City:null is present, not omitted).
        var (_, nullOmitted) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, new ContactInfo
                {
                    Email = "a@b.c",
                    City = null,
                    ZipCode = 78701
                })));
        Assert.Equal("{\"City\":null,\"Email\":\"a@b.c\",\"ZipCode\":78701}", NpgsqlHarness.Params(nullOmitted)["@p0"]);

        // Setting the whole container to null replaces the document with SQL NULL.
        var (nullSql, nullParams) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, (ContactInfo?)null)));
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = @p0::jsonb " +
            "WHERE \"Id\" = @p1;",
            nullSql);
        Assert.Null(NpgsqlHarness.Params(nullParams)["@p0"]);
    }

    [Fact]
    public void Single_path_set_patches_with_jsonb_set()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = jsonb_set(\"Contact\", '{\"City\"}', COALESCE(to_jsonb(@p0), 'null'::jsonb)) " +
            "WHERE \"Id\" = @p1;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("Austin", p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void Two_paths_merge_into_one_nested_chain_inner_first()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Contact.ZipCode, 78701)));

        // Inner = FIRST Set ($.City); user call order; one column position; matching
        // the SQL Server JSON_MODIFY and SQLite json_set goldens' nesting semantics.
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = jsonb_set(jsonb_set(\"Contact\", '{\"City\"}', COALESCE(to_jsonb(@p0), 'null'::jsonb)), '{\"ZipCode\"}', COALESCE(to_jsonb(@p1), 'null'::jsonb)) " +
            "WHERE \"Id\" = @p2;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("Austin", p["@p0"]);
        Assert.Equal(78701, p["@p1"]);
        Assert.Equal(1, p["@p2"]);
    }

    [Fact]
    public void Null_patch_value_stores_json_null_at_path()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set<string>(x => x.Contact.City, (string?)null)));

        // jsonb_set is STRICT and to_jsonb(NULL) is SQL NULL, so a bare to_jsonb(@p0)
        // would NULL the entire document; worse, an untyped NULL parameter cannot drive
        // to_jsonb(anyelement) at all (PG 42804). A patch value already known to be SQL
        // NULL therefore emits the 'null'::jsonb literal and no parameter, storing a JSON
        // null at the path only, matching SQLite's json_set. SQL Server's JSON_MODIFY
        // still removes the member instead.
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = jsonb_set(\"Contact\", '{\"City\"}', 'null'::jsonb) " +
            "WHERE \"Id\" = @p0;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Single(parameters);
        Assert.Equal(1, p["@p0"]);
    }

    [Fact]
    public void Computed_null_patch_value_emits_json_null_literal()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, x => (string?)null)));

        // Same known-null shape as the constant case: a direct NULL parameter node emits
        // no parameter. (A computed expression that is merely null at runtime, e.g. a
        // nullable column, keeps the COALESCE(to_jsonb(...)) form.)
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = jsonb_set(\"Contact\", '{\"City\"}', 'null'::jsonb) " +
            "WHERE \"Id\" = @p0;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Single(parameters);
        Assert.Equal(1, p["@p0"]);
    }

    [Fact]
    public void Parameter_counter_shared_with_plain_columns()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 7)
                .Set(x => x.Name, "n")
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Active, true)));

        // Emission order = user call order; the folded chain sits at the first
        // path-Set's position and its params number sequentially with the rest.
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0, " +
            "\"Contact\" = jsonb_set(\"Contact\", '{\"City\"}', COALESCE(to_jsonb(@p1), 'null'::jsonb)), " +
            "\"Active\" = @p2 " +
            "WHERE \"Id\" = @p3;",
            sql);

        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("n", p["@p0"]);
        Assert.Equal("Austin", p["@p1"]);
        Assert.Equal(true, p["@p2"]);
        Assert.Equal(7, p["@p3"]);
    }

    [Fact]
    public void Computed_path_patch_value_composes()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, x => x.Name)));

        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = jsonb_set(\"Contact\", '{\"City\"}', COALESCE(to_jsonb(\"Name\"), 'null'::jsonb)) " +
            "WHERE \"Id\" = @p0;",
            sql);
        Assert.Single(parameters);
    }

    [Fact]
    public void Whole_and_path_same_container_throws_in_both_orders()
    {
        var pathThenWhole = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Contact, new ContactInfo { Email = "a@b.c" }))));

        var wholeThenPath = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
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
        var ex = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin")
                .Set(x => x.Contact.City, "Dallas"))));

        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("JSON path '$.City' on container 'Contact'", ex.Message);
    }

    [Fact]
    public void Upsert_matched_update_patches_container_with_table_qualifier()
    {
        var chunks = NpgsqlHarness.Generate(b => b
            .Upsert<Customer>(u => u
                .MatchOn(x => x.Id)
                .Update(x => x.Contact.City, "Austin")
                .Insert(new Customer { Id = 5, Code = "C1", Name = "N" })));

        Assert.Single(chunks);
        var sql = NpgsqlHarness.Normalize(chunks[0].CommandText);

        // PG DO UPDATE matched-update convention: target columns qualified as the quoted
        // table name; the container reference is "Customers"."Contact", matching the
        // generator's guard/style convention (unlike SQLite's bare "Contact").
        Assert.Equal(
            // F1 fix: the insert payload also carries the flattened owned Profile columns; the JSON
            // container column stays excluded (structural gap by design).
            "INSERT INTO \"Customers\" (\"Id\", \"Active\", \"Code\", \"Name\", \"Profile_DisplayName\", \"Profile_VerifiedAt\") VALUES (@p0, @p1, @p2, @p3, @p4, @p5) " +
            "ON CONFLICT (\"Id\") DO UPDATE SET \"Contact\" = jsonb_set(\"Customers\".\"Contact\", '{\"City\"}', COALESCE(to_jsonb(@p6), 'null'::jsonb));",
            sql);

        var p = NpgsqlHarness.Params(chunks[0].Parameters);
        Assert.Equal(5, p["@p0"]);
        Assert.Equal(false, p["@p1"]);
        Assert.Equal("C1", p["@p2"]);
        Assert.Equal("N", p["@p3"]);
        Assert.Equal("Austin", p["@p6"]);
    }

    [Fact]
    public void Chunk_budget_counts_one_param_per_path_value()
    {
        // Npgsql emits one statement per operation; the planner counts each merged
        // path value as 1 parameter (op #0: 2 path values + 1 Where = 3). With
        // MaxParametersPerCommand = 3 the operation fits exactly; proving planning
        // and emission agree on the merged chain's parameter cost.
        var options = new BulkExecuteOptions { MaxParametersPerCommand = 3 };
        var chunks = NpgsqlHarness.Generate(b =>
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

        var first = NpgsqlHarness.Normalize(chunks[0].CommandText);
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Contact\" = jsonb_set(jsonb_set(\"Contact\", '{\"City\"}', COALESCE(to_jsonb(@p0), 'null'::jsonb)), '{\"ZipCode\"}', COALESCE(to_jsonb(@p1), 'null'::jsonb)) " +
            "WHERE \"Id\" = @p2;",
            first);
        Assert.Equal(3, chunks[0].Parameters.Count);

        var second = NpgsqlHarness.Normalize(chunks[1].CommandText);
        Assert.Equal(
            "UPDATE \"Customers\" SET \"Name\" = @p0 " +
            "WHERE \"Id\" = @p1;",
            second);
        Assert.Equal(2, chunks[1].Parameters.Count);
    }

    [Fact]
    public void Path_patch_quotes_whitespace_padded_json_name()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<WeirdNameCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact!.City, "Austin")));

        // Bare segment '{ city }' parses in PG as key "city" (whitespace trimmed);
        // the quoted segment preserves the exact JSON property name.
        Assert.Equal(
            "UPDATE \"WeirdNameCustomers\" SET \"Contact\" = jsonb_set(\"Contact\", '{\" city \"}', COALESCE(to_jsonb(@p0), 'null'::jsonb)) " +
            "WHERE \"Id\" = @p1;",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("Austin", p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }

    [Fact]
    public void Path_patch_quotes_null_json_name()
    {
        var (sql, parameters) = NpgsqlHarness.GenerateSingle(b => b
            .Update<WeirdNameCustomer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact!.NullValue, "v")));

        // Bare '{null}' is ARRAY[NULL] in PG - an unaddressable path. Quoted, it is
        // the one-element array containing the string "null".
        Assert.Equal(
            "UPDATE \"WeirdNameCustomers\" SET \"Contact\" = jsonb_set(\"Contact\", '{\"null\"}', COALESCE(to_jsonb(@p0), 'null'::jsonb)) " +
            "WHERE \"Id\" = @p1;",
            sql);
        var p = NpgsqlHarness.Params(parameters);
        Assert.Equal("v", p["@p0"]);
        Assert.Equal(1, p["@p1"]);
    }
}
