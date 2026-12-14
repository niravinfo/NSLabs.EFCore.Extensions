# EF Parity Probe Matrix (2026-12-13)

Method: throwaway offline probe (deleted after capture; this file is the record).
Queries via EF `ToQueryString()` on dummy connection strings (no server contacted).
ExecuteUpdate shapes captured through a wrapper DbConnection/DbCommand that records
EF's generated command text and aborts before execution. Providers: SqlServer
(compatibility level 160), Sqlite, Npgsql. Both shipped EF lines probed:
net10.0 / EF 10.0.15 and net11.0 / EF 11.0.0. Tables show the net10.0 row; rows that
differ on net11.0 are marked † with the net11.0 fragment appended. Query fragments
start at WHERE (full SELECT lists omitted); ExecuteUpdate rows are full statements.
A cell reading THROWS records EF's exception (truncated).

## TFM differences (net10.0 vs net11.0)

- coalesce_where [SqlServer] (Q)
- concat_where_json [SqlServer] (Q)
- set_bool_contains_bare [SqlServer] (E)
- set_bool_contains_ternary [SqlServer] (E)
- set_bool_equals_bare [SqlServer] (E)
- set_bool_comparison_bare [SqlServer] (E)
- set_bool_not_bare [SqlServer] (E)
- set_bool_and_bare [SqlServer] (E)
- set_bool_json_contains_ternary [SqlServer] (E)
- concat_set_json [SqlServer] (E)
- concat_set_method [SqlServer] (E)
- concat_set_column [SqlServer] (E)
- datepart_set [SqlServer] (E)
- datepart_over_navigation_set [SqlServer] (E)
- cast_set_div [SqlServer] (E)
- cast_set_nav [SqlServer] (E)
- datepart_json_timeonly_hour [Sqlite] (Q)
- datepart_json_timeonly_minute [Sqlite] (Q)
- datepart_json_timeonly_second [Sqlite] (Q)
- datepart_direct_timeonly_hour [Sqlite] (Q)
- datepart_direct_timeonly_minute [Sqlite] (Q)
- datepart_direct_timeonly_second [Sqlite] (Q)
- datepart_json_shape_hour [Sqlite] (Q)
- datepart_flattened_shape_hour [Sqlite] (Q)
- datepart_over_navigation_set [Sqlite] (E)
- cast_checked_long [Sqlite] (Q)
- cast_set_nav [Sqlite] (E)
- datepart_in [Npgsql] (Q)
- datepart_over_navigation_set [Npgsql] (E)
- cast_set_nav [Npgsql] (E)

Categories: (1) SqlServer ExecuteUpdate gains a `SET NOCOUNT OFF;` preamble on
net11.0 — core SET forms identical. (2) SqlServer `coalesce_where` /`concat_where_json`/
`concat_set_json`: EF10 `COALESCE(x,'')`, EF11 `ISNULL(x,'')` for the coalesce EF
itself injects (library emits COALESCE on both TFMs — retained, semantically equal).
(3) Sqlite TimeOnly parts + `datepart_json_shape_hour`/`datepart_flattened_shape_hour`:
EF10 Sqlite throws, EF11 Sqlite translates via CAST(strftime(...) AS INTEGER).
(4) `cast_checked_long` Sqlite: EF11 drops both casts. (5) `datepart_in` Npgsql:
parameter annotation formatting only. (6) Navigation SET throws: exception type/message
differ, both throw.


## Phase 1 — JSON and closure helpers in Where

| Shape | Provider | Kind | EF result (fragment) |
|---|---|---|---|
| json_in_int | SqlServer | Q | WHERE CAST(JSON_VALUE([c].[Contact], '$.ZipCode') AS int) IN (@zips1, @zips2) |
| json_in_int_static | SqlServer | Q | WHERE CAST(JSON_VALUE([c].[Contact], '$.ZipCode') AS int) IN (@zips1, @zips2) |
| json_in_not | SqlServer | Q | WHERE CAST(JSON_VALUE([c].[Contact], '$.ZipCode') AS int) NOT IN (@zips1, @zips2) OR CAST(JSON_VALUE([c].[Contact], '$.ZipCode') AS int) IS NULL |
| json_in_string | SqlServer | Q | WHERE JSON_VALUE([c].[Contact], '$.City') = @cities1 |
| json_contains | SqlServer | Q | WHERE JSON_VALUE([c].[Contact], '$.City') LIKE N'%Aus%' |
| json_startswith | SqlServer | Q | WHERE JSON_VALUE([c].[Contact], '$.City') LIKE N'Aus%' |
| json_endswith | SqlServer | Q | WHERE JSON_VALUE([c].[Contact], '$.City') LIKE N'%tin' |
| json_string_equals | SqlServer | Q | WHERE JSON_VALUE([c].[Contact], '$.City') = N'Austin' |
| json_isnullorempty | SqlServer | Q | WHERE JSON_VALUE([c].[Contact], '$.City') IS NULL OR JSON_VALUE([c].[Contact], '$.City') LIKE N'' |
| json_isnullorwhitespace | SqlServer | Q | WHERE JSON_VALUE([c].[Contact], '$.City') IS NULL OR JSON_VALUE([c].[Contact], '$.City') = N'' |
| json_ef_like | SqlServer | Q | WHERE JSON_VALUE([c].[Contact], '$.City') LIKE N'A%' |
| flattened_in | SqlServer | Q | WHERE [i].[Details_Zone] = @sixes1 |
| json_in_int | Sqlite | Q | WHERE "c"."Contact" ->> 'ZipCode' IN (@zips1, @zips2) |
| json_in_int_static | Sqlite | Q | WHERE "c"."Contact" ->> 'ZipCode' IN (@zips1, @zips2) |
| json_in_not | Sqlite | Q | WHERE "c"."Contact" ->> 'ZipCode' NOT IN (@zips1, @zips2) OR "c"."Contact" ->> 'ZipCode' IS NULL |
| json_in_string | Sqlite | Q | WHERE "c"."Contact" ->> 'City' = @cities1 |
| json_contains | Sqlite | Q | WHERE instr("c"."Contact" ->> 'City', 'Aus') > 0 |
| json_startswith | Sqlite | Q | WHERE "c"."Contact" ->> 'City' LIKE 'Aus%' |
| json_endswith | Sqlite | Q | WHERE "c"."Contact" ->> 'City' LIKE '%tin' |
| json_string_equals | Sqlite | Q | WHERE "c"."Contact" ->> 'City' = 'Austin' |
| json_isnullorempty | Sqlite | Q | WHERE "c"."Contact" ->> 'City' IS NULL OR "c"."Contact" ->> 'City' = '' |
| json_isnullorwhitespace | Sqlite | Q | WHERE "c"."Contact" ->> 'City' IS NULL OR trim("c"."Contact" ->> 'City') = '' |
| json_ef_like | Sqlite | Q | WHERE "c"."Contact" ->> 'City' LIKE 'A%' |
| flattened_in | Sqlite | Q | WHERE "i"."Details_Zone" = @sixes1 |
| json_in_int | Npgsql | Q | WHERE (CAST(c."Contact" ->> 'ZipCode' AS integer)) = ANY (@zips) OR ((CAST(c."Contact" ->> 'ZipCode' AS integer)) IS NULL AND array_position(@zips, NULL) IS NOT NULL) |
| json_in_int_static | Npgsql | Q | WHERE (CAST(c."Contact" ->> 'ZipCode' AS integer)) = ANY (@zips) OR ((CAST(c."Contact" ->> 'ZipCode' AS integer)) IS NULL AND array_position(@zips, NULL) IS NOT NULL) |
| json_in_not | Npgsql | Q | WHERE NOT ((CAST(c."Contact" ->> 'ZipCode' AS integer)) = ANY (@zips) AND (CAST(c."Contact" ->> 'ZipCode' AS integer)) = ANY (@zips) IS NOT NULL) AND ((CAST(c."Contact" ->> 'ZipCode' AS integer)) IS NOT NULL OR array_position(@zips, NULL) IS NULL) |
| json_in_string | Npgsql | Q | WHERE (c."Contact" ->> 'City') = ANY (@cities) OR ((c."Contact" ->> 'City') IS NULL AND array_position(@cities, NULL) IS NOT NULL) |
| json_contains | Npgsql | Q | WHERE c."Contact" ->> 'City' LIKE '%Aus%' |
| json_startswith | Npgsql | Q | WHERE c."Contact" ->> 'City' LIKE 'Aus%' |
| json_endswith | Npgsql | Q | WHERE c."Contact" ->> 'City' LIKE '%tin' |
| json_string_equals | Npgsql | Q | WHERE (c."Contact" ->> 'City') = 'Austin' |
| json_isnullorempty | Npgsql | Q | WHERE (c."Contact" ->> 'City') IS NULL OR (c."Contact" ->> 'City') = '' |
| json_isnullorwhitespace | Npgsql | Q | WHERE (c."Contact" ->> 'City') IS NULL OR btrim(c."Contact" ->> 'City', E' \t\n\r') = '' |
| json_ef_like | Npgsql | Q | WHERE c."Contact" ->> 'City' LIKE 'A%' |
| flattened_in | Npgsql | Q | WHERE i."Details_Zone" = ANY (@sixes) |

## Phase 2 — Where value expressions, concat, SET concat

| Shape | Provider | Kind | EF result (fragment) |
|---|---|---|---|
| arith_json_add | SqlServer | Q | WHERE CAST(JSON_VALUE([c].[Contact], '$.ZipCode') AS int) + 1 > 5 |
| arith_json_mul | SqlServer | Q | WHERE CAST(JSON_VALUE([c].[Contact], '$.ZipCode') AS int) * 2 = 10 |
| arith_direct | SqlServer | Q | WHERE [i].[Key2] + 1 > 5 |
| math_abs_int | SqlServer | Q | WHERE ABS([i].[Key2]) > 3 |
| math_abs_decimal | SqlServer | Q | WHERE ABS([o].[Amount]) > 3.0 |
| math_min_max | SqlServer | Q | WHERE LEAST([i].[Key2], 3) = GREATEST([i].[Key2], 4) OR (LEAST([i].[Key2], 3) IS NULL AND GREATEST([i].[Key2], 4) IS NULL) |
| math_round_decimal | SqlServer | Q | WHERE ROUND([o].[Amount], 0) > 3.0 |
| math_ceiling_decimal | SqlServer | Q | WHERE CEILING([o].[Amount]) > 3.0 |
| math_floor_decimal | SqlServer | Q | WHERE FLOOR([o].[Amount]) > 3.0 |
| math_truncate_decimal | SqlServer | Q | WHERE ROUND([o].[Amount], 0, 1) > 3.0 |
| str_toupper_direct | SqlServer | Q | WHERE UPPER([i].[Key1]) = N'X' |
| str_toupper_json | SqlServer | Q | WHERE UPPER(JSON_VALUE([c].[Contact], '$.City')) = N'X' |
| str_trim | SqlServer | Q | WHERE LTRIM(RTRIM([i].[Key1])) = N'X' |
| str_substring | SqlServer | Q | WHERE SUBSTRING([i].[Key1], 1 + 1, LEN([i].[Key1])) = N'x' |
| str_replace_direct | SqlServer | Q | WHERE REPLACE([i].[Key1], N'a', N'b') = N'x' |
| str_length_direct | SqlServer | Q | WHERE CAST(LEN([i].[Key1]) AS int) > 3 |
| str_length_flattened | SqlServer | Q | WHERE CAST(LEN([i].[Details_City]) AS int) > 3 |
| str_length_json | SqlServer | Q | WHERE CAST(LEN(JSON_VALUE([c].[Contact], '$.City')) AS int) > 3 |
| negate_where | SqlServer | Q | WHERE -[i].[Key2] < 3 |
| coalesce_where | SqlServer | Q | WHERE COALESCE([i].[Details_City], N'x') = N'y' † net11: WHERE ISNULL([i].[Details_City], N'x') = N'y' |
| concat_where_column | SqlServer | Q | WHERE [i].[Key1] + [i].[Details_Street] = N'x' |
| concat_where_json | SqlServer | Q | WHERE COALESCE(JSON_VALUE([c].[Contact], '$.City'), N'') + N'a' = N'x' † net11: WHERE ISNULL(JSON_VALUE([c].[Contact], '$.City'), N'') + N'a' = N'x' |
| concat_where_method | SqlServer | Q | WHERE LTRIM(RTRIM([i].[Key1])) + N'a' = N'x' |
| concat_where_nested | SqlServer | Q | WHERE [i].[Key1] + [i].[Details_Street] + N'a' = N'x' |
| closure_in_over_toupper | SqlServer | Q | WHERE UPPER([i].[Key1]) = @upperCities1 |
| closure_toupper_contains | SqlServer | Q | WHERE UPPER([i].[Key1]) LIKE N'%A%' |
| closure_json_toupper_contains | SqlServer | Q | WHERE UPPER(JSON_VALUE([c].[Contact], '$.City')) LIKE N'%A%' |
| closure_in_over_arith | SqlServer | Q | WHERE [i].[Key2] + 1 = @sixes1 |
| concat_set_json | SqlServer | E | UPDATE [c]  SET [c].[Name] = COALESCE(JSON_VALUE([c].[Contact], '$.City'), N'') + N'a'  FROM [Customers] AS [c]  WHERE [c].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [c]  SET [c].[Name] = ISNULL(JSON_VALUE([c].[Contact], '$.City'), N'') + N'a'  FROM [Customers] AS [c]  WHERE [c].[Id] = 1 |
| concat_set_method | SqlServer | E | UPDATE [i]  SET [i].[Key1] = LTRIM(RTRIM([i].[Key1])) + N'a'  FROM [Items] AS [i]  WHERE [i].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [i]  SET [i].[Key1] = LTRIM(RTRIM([i].[Key1])) + N'a'  FROM [Items] AS [i]  WHERE [i].[Id] = 1 |
| concat_set_column | SqlServer | E | UPDATE [i]  SET [i].[Key1] = [i].[Key1] + N'a'  FROM [Items] AS [i]  WHERE [i].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [i]  SET [i].[Key1] = [i].[Key1] + N'a'  FROM [Items] AS [i]  WHERE [i].[Id] = 1 |
| arith_json_add | Sqlite | Q | WHERE "c"."Contact" ->> 'ZipCode' + 1 > 5 |
| arith_json_mul | Sqlite | Q | WHERE "c"."Contact" ->> 'ZipCode' * 2 = 10 |
| arith_direct | Sqlite | Q | WHERE "i"."Key2" + 1 > 5 |
| math_abs_int | Sqlite | Q | WHERE abs("i"."Key2") > 3 |
| math_abs_decimal | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<ProbeOrder>()      .Where(p => Math.Abs(p.Amount) > 3)' could not be translated. Additional information: Translation of method 'System.Math.Abs' failed. If this method can be mapped to your custom function, see https://go.microsoft.com/fwlink/?linkid=2132413 for more information. Either rewri |
| math_min_max | Sqlite | Q | WHERE min("i"."Key2", 3) = max("i"."Key2", 4) |
| math_round_decimal | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<ProbeOrder>()      .Where(p => Math.Round(p.Amount) > 3)' could not be translated. Additional information: Translation of method 'System.Math.Round' failed. If this method can be mapped to your custom function, see https://go.microsoft.com/fwlink/?linkid=2132413 for more information. Either r |
| math_ceiling_decimal | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<ProbeOrder>()      .Where(p => Math.Ceiling(p.Amount) > 3)' could not be translated. Additional information: Translation of method 'System.Math.Ceiling' failed. If this method can be mapped to your custom function, see https://go.microsoft.com/fwlink/?linkid=2132413 for more information. Eith |
| math_floor_decimal | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<ProbeOrder>()      .Where(p => Math.Floor(p.Amount) > 3)' could not be translated. Additional information: Translation of method 'System.Math.Floor' failed. If this method can be mapped to your custom function, see https://go.microsoft.com/fwlink/?linkid=2132413 for more information. Either r |
| math_truncate_decimal | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<ProbeOrder>()      .Where(p => Math.Truncate(p.Amount) > 3)' could not be translated. Additional information: Translation of method 'System.Math.Truncate' failed. If this method can be mapped to your custom function, see https://go.microsoft.com/fwlink/?linkid=2132413 for more information. Ei |
| str_toupper_direct | Sqlite | Q | WHERE upper("i"."Key1") = 'X' |
| str_toupper_json | Sqlite | Q | WHERE upper("c"."Contact" ->> 'City') = 'X' |
| str_trim | Sqlite | Q | WHERE trim("i"."Key1") = 'X' |
| str_substring | Sqlite | Q | WHERE substr("i"."Key1", 1 + 1) = 'x' |
| str_replace_direct | Sqlite | Q | WHERE replace("i"."Key1", 'a', 'b') = 'x' |
| str_length_direct | Sqlite | Q | WHERE length("i"."Key1") > 3 |
| str_length_flattened | Sqlite | Q | WHERE length("i"."Details_City") > 3 |
| str_length_json | Sqlite | Q | WHERE length("c"."Contact" ->> 'City') > 3 |
| negate_where | Sqlite | Q | WHERE -"i"."Key2" < 3 |
| coalesce_where | Sqlite | Q | WHERE COALESCE("i"."Details_City", 'x') = 'y' |
| concat_where_column | Sqlite | Q | WHERE "i"."Key1" \|\| "i"."Details_Street" = 'x' |
| concat_where_json | Sqlite | Q | WHERE COALESCE("c"."Contact" ->> 'City', '') \|\| 'a' = 'x' |
| concat_where_method | Sqlite | Q | WHERE trim("i"."Key1") \|\| 'a' = 'x' |
| concat_where_nested | Sqlite | Q | WHERE "i"."Key1" \|\| "i"."Details_Street" \|\| 'a' = 'x' |
| closure_in_over_toupper | Sqlite | Q | WHERE upper("i"."Key1") = @upperCities1 |
| closure_toupper_contains | Sqlite | Q | WHERE instr(upper("i"."Key1"), 'A') > 0 |
| closure_json_toupper_contains | Sqlite | Q | WHERE instr(upper("c"."Contact" ->> 'City'), 'A') > 0 |
| closure_in_over_arith | Sqlite | Q | WHERE "i"."Key2" + 1 = @sixes1 |
| concat_set_json | Sqlite | E | UPDATE "Customers" AS "c"  SET "Name" = COALESCE("c"."Contact" ->> 'City', '') \|\| 'a'  WHERE "c"."Id" = 1 |
| concat_set_method | Sqlite | E | UPDATE "Items" AS "i"  SET "Key1" = trim("i"."Key1") \|\| 'a'  WHERE "i"."Id" = 1 |
| concat_set_column | Sqlite | E | UPDATE "Items" AS "i"  SET "Key1" = "i"."Key1" \|\| 'a'  WHERE "i"."Id" = 1 |
| arith_json_add | Npgsql | Q | WHERE (CAST(c."Contact" ->> 'ZipCode' AS integer)) + 1 > 5 |
| arith_json_mul | Npgsql | Q | WHERE (CAST(c."Contact" ->> 'ZipCode' AS integer)) * 2 = 10 |
| arith_direct | Npgsql | Q | WHERE i."Key2" + 1 > 5 |
| math_abs_int | Npgsql | Q | WHERE abs(i."Key2") > 3 |
| math_abs_decimal | Npgsql | Q | WHERE abs(o."Amount") > 3.0 |
| math_min_max | Npgsql | Q | WHERE LEAST(i."Key2", 3) = GREATEST(i."Key2", 4) OR (LEAST(i."Key2", 3) IS NULL AND GREATEST(i."Key2", 4) IS NULL) |
| math_round_decimal | Npgsql | Q | WHERE round(o."Amount") > 3.0 |
| math_ceiling_decimal | Npgsql | Q | WHERE ceiling(o."Amount") > 3.0 |
| math_floor_decimal | Npgsql | Q | WHERE floor(o."Amount") > 3.0 |
| math_truncate_decimal | Npgsql | Q | WHERE trunc(o."Amount") > 3.0 |
| str_toupper_direct | Npgsql | Q | WHERE upper(i."Key1") = 'X' |
| str_toupper_json | Npgsql | Q | WHERE upper(c."Contact" ->> 'City') = 'X' |
| str_trim | Npgsql | Q | WHERE btrim(i."Key1", E' \t\n\r') = 'X' |
| str_substring | Npgsql | Q | WHERE substring(i."Key1", 2) = 'x' |
| str_replace_direct | Npgsql | Q | WHERE replace(i."Key1", 'a', 'b') = 'x' |
| str_length_direct | Npgsql | Q | WHERE length(i."Key1")::int > 3 |
| str_length_flattened | Npgsql | Q | WHERE length(i."Details_City")::int > 3 |
| str_length_json | Npgsql | Q | WHERE length(c."Contact" ->> 'City')::int > 3 |
| negate_where | Npgsql | Q | WHERE -i."Key2" < 3 |
| coalesce_where | Npgsql | Q | WHERE COALESCE(i."Details_City", 'x') = 'y' |
| concat_where_column | Npgsql | Q | WHERE i."Key1" \|\| i."Details_Street" = 'x' |
| concat_where_json | Npgsql | Q | WHERE COALESCE(c."Contact" ->> 'City', '') \|\| 'a' = 'x' |
| concat_where_method | Npgsql | Q | WHERE btrim(i."Key1", E' \t\n\r') \|\| 'a' = 'x' |
| concat_where_nested | Npgsql | Q | WHERE i."Key1" \|\| i."Details_Street" \|\| 'a' = 'x' |
| closure_in_over_toupper | Npgsql | Q | WHERE upper(i."Key1") = ANY (@upperCities) |
| closure_toupper_contains | Npgsql | Q | WHERE upper(i."Key1") LIKE '%A%' |
| closure_json_toupper_contains | Npgsql | Q | WHERE upper(c."Contact" ->> 'City') LIKE '%A%' |
| closure_in_over_arith | Npgsql | Q | WHERE i."Key2" + 1 = ANY (@sixes) |
| concat_set_json | Npgsql | E | UPDATE "Customers" AS c  SET "Name" = COALESCE(c."Contact" ->> 'City', '') \|\| 'a'  WHERE c."Id" = 1 |
| concat_set_method | Npgsql | E | UPDATE "Items" AS i  SET "Key1" = btrim(i."Key1", E' \t\n\r') \|\| 'a'  WHERE i."Id" = 1 |
| concat_set_column | Npgsql | E | UPDATE "Items" AS i  SET "Key1" = i."Key1" \|\| 'a'  WHERE i."Id" = 1 |

## Phase 3 — SET boolean roots (ExecuteUpdate captures)

| Shape | Provider | Kind | EF result (fragment) |
|---|---|---|---|
| set_bool_contains_bare | SqlServer | E | UPDATE [i]  SET [i].[Active] = CASE      WHEN [i].[Key1] LIKE N'%A%' THEN CAST(1 AS bit)      ELSE CAST(0 AS bit)  END  FROM [Items] AS [i]  WHERE [i].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [i]  SET [i].[Active] = CASE      WHEN [i].[Key1] LIKE N'%A%' THEN CAST(1 AS bit)      ELSE CAST(0 AS bit)  END  FROM [Items] AS [i]  WHERE [i].[Id] = 1 |
| set_bool_contains_ternary | SqlServer | E | UPDATE [i]  SET [i].[Key3] = CASE      WHEN [i].[Key1] LIKE N'%A%' THEN 1      ELSE 0  END  FROM [Items] AS [i]  WHERE [i].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [i]  SET [i].[Key3] = CASE      WHEN [i].[Key1] LIKE N'%A%' THEN 1      ELSE 0  END  FROM [Items] AS [i]  WHERE [i].[Id] = 1 |
| set_bool_equals_bare | SqlServer | E | UPDATE [i]  SET [i].[Active] = CASE      WHEN [i].[Key1] = N'A' THEN CAST(1 AS bit)      ELSE CAST(0 AS bit)  END  FROM [Items] AS [i]  WHERE [i].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [i]  SET [i].[Active] = CASE      WHEN [i].[Key1] = N'A' THEN CAST(1 AS bit)      ELSE CAST(0 AS bit)  END  FROM [Items] AS [i]  WHERE [i].[Id] = 1 |
| set_bool_comparison_bare | SqlServer | E | UPDATE [i]  SET [i].[Active] = CASE      WHEN [i].[Key2] > 3 THEN CAST(1 AS bit)      ELSE CAST(0 AS bit)  END  FROM [Items] AS [i]  WHERE [i].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [i]  SET [i].[Active] = CASE      WHEN [i].[Key2] > 3 THEN CAST(1 AS bit)      ELSE CAST(0 AS bit)  END  FROM [Items] AS [i]  WHERE [i].[Id] = 1 |
| set_bool_not_bare | SqlServer | E | UPDATE [i]  SET [i].[Active] = ~[i].[Active]  FROM [Items] AS [i]  WHERE [i].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [i]  SET [i].[Active] = ~[i].[Active]  FROM [Items] AS [i]  WHERE [i].[Id] = 1 |
| set_bool_and_bare | SqlServer | E | UPDATE [i]  SET [i].[Active] = CASE      WHEN [i].[Active] = CAST(1 AS bit) AND [i].[Key2] > 3 THEN CAST(1 AS bit)      ELSE CAST(0 AS bit)  END  FROM [Items] AS [i]  WHERE [i].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [i]  SET [i].[Active] = CASE      WHEN [i].[Active] = CAST(1 AS bit) AND [i].[Key2] > 3 THEN CAST(1 AS bit)      ELSE CAST(0 AS bit)  END  FROM [Items] AS [i]  WHERE [i].[Id] = 1 |
| set_bool_json_contains_ternary | SqlServer | E | UPDATE [c]  SET [c].[Code] = CASE      WHEN JSON_VALUE([c].[Contact], '$.City') LIKE N'%A%' THEN N'y'      ELSE N'n'  END  FROM [Customers] AS [c]  WHERE [c].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [c]  SET [c].[Code] = CASE      WHEN JSON_VALUE([c].[Contact], '$.City') LIKE N'%A%' THEN N'y'      ELSE N'n'  END  FROM [Customers] AS [c]  WHERE [c].[Id] = 1 |
| set_bool_contains_bare | Sqlite | E | UPDATE "Items" AS "i"  SET "Active" = instr("i"."Key1", 'A') > 0  WHERE "i"."Id" = 1 |
| set_bool_contains_ternary | Sqlite | E | UPDATE "Items" AS "i"  SET "Key3" = CASE      WHEN instr("i"."Key1", 'A') > 0 THEN 1      ELSE 0  END  WHERE "i"."Id" = 1 |
| set_bool_equals_bare | Sqlite | E | UPDATE "Items" AS "i"  SET "Active" = "i"."Key1" = 'A'  WHERE "i"."Id" = 1 |
| set_bool_comparison_bare | Sqlite | E | UPDATE "Items" AS "i"  SET "Active" = "i"."Key2" > 3  WHERE "i"."Id" = 1 |
| set_bool_not_bare | Sqlite | E | UPDATE "Items" AS "i"  SET "Active" = NOT ("i"."Active")  WHERE "i"."Id" = 1 |
| set_bool_and_bare | Sqlite | E | UPDATE "Items" AS "i"  SET "Active" = "i"."Active" AND "i"."Key2" > 3  WHERE "i"."Id" = 1 |
| set_bool_json_contains_ternary | Sqlite | E | UPDATE "Customers" AS "c"  SET "Code" = CASE      WHEN instr("c"."Contact" ->> 'City', 'A') > 0 THEN 'y'      ELSE 'n'  END  WHERE "c"."Id" = 1 |
| set_bool_contains_bare | Npgsql | E | UPDATE "Items" AS i  SET "Active" = i."Key1" LIKE '%A%'  WHERE i."Id" = 1 |
| set_bool_contains_ternary | Npgsql | E | UPDATE "Items" AS i  SET "Key3" = CASE      WHEN i."Key1" LIKE '%A%' THEN 1      ELSE 0  END  WHERE i."Id" = 1 |
| set_bool_equals_bare | Npgsql | E | UPDATE "Items" AS i  SET "Active" = i."Key1" = 'A'  WHERE i."Id" = 1 |
| set_bool_comparison_bare | Npgsql | E | UPDATE "Items" AS i  SET "Active" = i."Key2" > 3  WHERE i."Id" = 1 |
| set_bool_not_bare | Npgsql | E | UPDATE "Items" AS i  SET "Active" = NOT (i."Active")  WHERE i."Id" = 1 |
| set_bool_and_bare | Npgsql | E | UPDATE "Items" AS i  SET "Active" = i."Active" AND i."Key2" > 3  WHERE i."Id" = 1 |
| set_bool_json_contains_ternary | Npgsql | E | UPDATE "Customers" AS c  SET "Code" = CASE      WHEN c."Contact" ->> 'City' LIKE '%A%' THEN 'y'      ELSE 'n'  END  WHERE c."Id" = 1 |

## Phase 4 — Date/time member parts

| Shape | Provider | Kind | EF result (fragment) |
|---|---|---|---|
| datepart_direct_year | SqlServer | Q | WHERE DATEPART(year, [i].[CreatedAt]) = 2026 |
| datepart_direct_month | SqlServer | Q | WHERE DATEPART(month, [i].[CreatedAt]) = 1 |
| datepart_direct_day | SqlServer | Q | WHERE DATEPART(day, [i].[CreatedAt]) = 2 |
| datepart_direct_hour | SqlServer | Q | WHERE DATEPART(hour, [i].[CreatedAt]) = 3 |
| datepart_direct_minute | SqlServer | Q | WHERE DATEPART(minute, [i].[CreatedAt]) = 4 |
| datepart_direct_second | SqlServer | Q | WHERE DATEPART(second, [i].[CreatedAt]) = 5 |
| datepart_direct_date | SqlServer | Q | WHERE CONVERT(date, [i].[CreatedAt]) = '2026-01-01T00:00:00.0000000Z' |
| datepart_direct_timeofday | SqlServer | Q | WHERE CONVERT(time, [i].[CreatedAt]) = '00:00:00' |
| datepart_flattened | SqlServer | Q | WHERE DATEPART(year, [c].[Profile_VerifiedAt]) = 2026 AND DATEPART(hour, [c].[Profile_VerifiedAt]) = 3 |
| datepart_json_datetime_year | SqlServer | Q | WHERE DATEPART(year, CAST(JSON_VALUE([t].[Contact], '$.Created') AS datetime2)) = 2026 |
| datepart_json_datetime_date | SqlServer | Q | WHERE CONVERT(date, CAST(JSON_VALUE([t].[Contact], '$.Created') AS datetime2)) = '2026-01-01T00:00:00.0000000Z' |
| datepart_json_timeonly_hour | SqlServer | Q | WHERE DATEPART(hour, CAST(JSON_VALUE([t].[Contact], '$.At') AS time)) = 3 |
| datepart_json_timeonly_minute | SqlServer | Q | WHERE DATEPART(minute, CAST(JSON_VALUE([t].[Contact], '$.At') AS time)) = 4 |
| datepart_json_timeonly_second | SqlServer | Q | WHERE DATEPART(second, CAST(JSON_VALUE([t].[Contact], '$.At') AS time)) = 5 |
| datepart_direct_timeonly_hour | SqlServer | Q | WHERE DATEPART(hour, [t].[At]) = 3 |
| datepart_direct_timeonly_minute | SqlServer | Q | WHERE DATEPART(minute, [t].[At]) = 4 |
| datepart_direct_timeonly_second | SqlServer | Q | WHERE DATEPART(second, [t].[At]) = 5 |
| datepart_direct_dateonly_year | SqlServer | Q | WHERE DATEPART(year, [t].[Day]) = 2026 |
| datepart_direct_dateonly_month | SqlServer | Q | WHERE DATEPART(month, [t].[Day]) = 1 |
| datepart_direct_dateonly_day | SqlServer | Q | WHERE DATEPART(day, [t].[Day]) = 2 |
| datepart_direct_offset_year | SqlServer | Q | WHERE DATEPART(year, [t].[StampOffset]) = 2026 |
| datepart_direct_offset_date | SqlServer | Q | WHERE CONVERT(date, [t].[StampOffset]) = '2026-01-01T00:00:00.0000000Z' |
| datepart_json_shape_year | SqlServer | Q | WHERE DATEPART(year, CAST(JSON_VALUE([t].[Json], '$.Stamp') AS datetime2)) = 2026 |
| datepart_json_shape_hour | SqlServer | Q | WHERE DATEPART(hour, CAST(JSON_VALUE([t].[Json], '$.At') AS time)) = 3 |
| datepart_flattened_shape_year | SqlServer | Q | WHERE DATEPART(year, [t].[Flat_Stamp]) = 2026 |
| datepart_flattened_shape_hour | SqlServer | Q | WHERE DATEPART(hour, [t].[Flat_At]) = 3 |
| timespan_totalminutes | SqlServer | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.TotalMinutes > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.micr |
| timespan_totaldays | SqlServer | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.TotalDays > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.microso |
| timespan_totalhours | SqlServer | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.TotalHours > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.micros |
| timespan_totalseconds | SqlServer | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.TotalSeconds > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.micr |
| timespan_days | SqlServer | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.Days > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.microsoft.co |
| timespan_hours | SqlServer | Q | WHERE DATEPART(hour, [t].[Span]) > 3 |
| datepart_in | SqlServer | Q | WHERE DATEPART(year, [i].[CreatedAt]) = @years1 |
| arith_over_datepart | SqlServer | Q | WHERE DATEPART(year, [i].[CreatedAt]) + 1 > 2020 |
| datepart_set | SqlServer | E | UPDATE [i]  SET [i].[Key3] = DATEPART(year, [i].[CreatedAt])  FROM [Items] AS [i]  WHERE [i].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [i]  SET [i].[Key3] = DATEPART(year, [i].[CreatedAt])  FROM [Items] AS [i]  WHERE [i].[Id] = 1 |
| datepart_over_navigation_set | SqlServer | E | THROWS ArgumentException: Property 'Int32 Key3' is not defined for type 'Microsoft.EntityFrameworkCore.Query.TransparentIdentifierFactory+TransparentIdentifier`2[ProbeItem,ProbeOrder]' (Parameter 'property') † net11: THROWS InvalidOperationException: The following 'ExecuteUpdate' or 'ExecuteDelete' expression could not be translated, see inner exception for more details: 'DbSet<ProbeItem>()      .Where(p => p.Id == 1)      .LeftJoin(          inner: DbSet<ProbeOrder>(),           outerKeySelector: p => EF.Property<string>(p, "OrderNo"),           innerKeySelector: |
| datepart_direct_year | Sqlite | Q | WHERE CAST(strftime('%Y', "i"."CreatedAt") AS INTEGER) = 2026 |
| datepart_direct_month | Sqlite | Q | WHERE CAST(strftime('%m', "i"."CreatedAt") AS INTEGER) = 1 |
| datepart_direct_day | Sqlite | Q | WHERE CAST(strftime('%d', "i"."CreatedAt") AS INTEGER) = 2 |
| datepart_direct_hour | Sqlite | Q | WHERE CAST(strftime('%H', "i"."CreatedAt") AS INTEGER) = 3 |
| datepart_direct_minute | Sqlite | Q | WHERE CAST(strftime('%M', "i"."CreatedAt") AS INTEGER) = 4 |
| datepart_direct_second | Sqlite | Q | WHERE CAST(strftime('%S', "i"."CreatedAt") AS INTEGER) = 5 |
| datepart_direct_date | Sqlite | Q | WHERE rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', "i"."CreatedAt", 'start of day'), '0'), '.') = '2026-01-01 00:00:00' |
| datepart_direct_timeofday | Sqlite | Q | WHERE rtrim(rtrim(strftime('%H:%M:%f', "i"."CreatedAt"), '0'), '.') = '00:00:00' |
| datepart_flattened | Sqlite | Q | WHERE CAST(strftime('%Y', "c"."Profile_VerifiedAt") AS INTEGER) = 2026 AND CAST(strftime('%H', "c"."Profile_VerifiedAt") AS INTEGER) = 3 |
| datepart_json_datetime_year | Sqlite | Q | WHERE CAST(strftime('%Y', "t"."Contact" ->> 'Created') AS INTEGER) = 2026 |
| datepart_json_datetime_date | Sqlite | Q | WHERE rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', "t"."Contact" ->> 'Created', 'start of day'), '0'), '.') = '2026-01-01 00:00:00' |
| datepart_json_timeonly_hour | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<ProbeTypedCustomer>()      .Where(p => EF.Property<ProbeTypedContact>(p, "Contact").At.Hour == 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList' † net11: WHERE CAST(strftime('%H', "t"."Contact" ->> 'At') AS INTEGER) = 3 |
| datepart_json_timeonly_minute | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<ProbeTypedCustomer>()      .Where(p => EF.Property<ProbeTypedContact>(p, "Contact").At.Minute == 4)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToLis † net11: WHERE CAST(strftime('%M', "t"."Contact" ->> 'At') AS INTEGER) = 4 |
| datepart_json_timeonly_second | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<ProbeTypedCustomer>()      .Where(p => EF.Property<ProbeTypedContact>(p, "Contact").At.Second == 5)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToLis † net11: WHERE CAST(strftime('%S', "t"."Contact" ->> 'At') AS INTEGER) = 5 |
| datepart_direct_timeonly_hour | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.At.Hour == 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.microsoft.com † net11: WHERE CAST(strftime('%H', "t"."At") AS INTEGER) = 3 |
| datepart_direct_timeonly_minute | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.At.Minute == 4)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.microsoft.c † net11: WHERE CAST(strftime('%M', "t"."At") AS INTEGER) = 4 |
| datepart_direct_timeonly_second | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.At.Second == 5)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.microsoft.c † net11: WHERE CAST(strftime('%S', "t"."At") AS INTEGER) = 5 |
| datepart_direct_dateonly_year | Sqlite | Q | WHERE CAST(strftime('%Y', "t"."Day") AS INTEGER) = 2026 |
| datepart_direct_dateonly_month | Sqlite | Q | WHERE CAST(strftime('%m', "t"."Day") AS INTEGER) = 1 |
| datepart_direct_dateonly_day | Sqlite | Q | WHERE CAST(strftime('%d', "t"."Day") AS INTEGER) = 2 |
| datepart_direct_offset_year | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.StampOffset.Year == 2026)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.m |
| datepart_direct_offset_date | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.StampOffset.Date == 1/1/2026 12:00:00 AM)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. |
| datepart_json_shape_year | Sqlite | Q | WHERE CAST(strftime('%Y', "t"."Json" ->> 'Stamp') AS INTEGER) = 2026 |
| datepart_json_shape_hour | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => EF.Property<TemporalShape>(t, "Json").At.Hour == 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToList † net11: WHERE CAST(strftime('%H', "t"."Json" ->> 'At') AS INTEGER) = 3 |
| datepart_flattened_shape_year | Sqlite | Q | WHERE CAST(strftime('%Y', "t"."Flat_Stamp") AS INTEGER) = 2026 |
| datepart_flattened_shape_hour | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Flat.At.Hour == 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.microsof † net11: WHERE CAST(strftime('%H', "t"."Flat_At") AS INTEGER) = 3 |
| timespan_totalminutes | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.TotalMinutes > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.micr |
| timespan_totaldays | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.TotalDays > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.microso |
| timespan_totalhours | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.TotalHours > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.micros |
| timespan_totalseconds | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.TotalSeconds > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.micr |
| timespan_days | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.Days > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.microsoft.co |
| timespan_hours | Sqlite | Q | THROWS InvalidOperationException: The LINQ expression 'DbSet<TemporalEntry>()      .Where(t => t.Span.Hours > 3)' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.microsoft.c |
| datepart_in | Sqlite | Q | WHERE CAST(strftime('%Y', "i"."CreatedAt") AS INTEGER) = @years1 |
| arith_over_datepart | Sqlite | Q | WHERE CAST(strftime('%Y', "i"."CreatedAt") AS INTEGER) + 1 > 2020 |
| datepart_set | Sqlite | E | UPDATE "Items" AS "i"  SET "Key3" = CAST(strftime('%Y', "i"."CreatedAt") AS INTEGER)  WHERE "i"."Id" = 1 |
| datepart_over_navigation_set | Sqlite | E | THROWS ArgumentException: Property 'Int32 Key3' is not defined for type 'Microsoft.EntityFrameworkCore.Query.TransparentIdentifierFactory+TransparentIdentifier`2[ProbeItem,ProbeOrder]' (Parameter 'property') † net11: THROWS InvalidOperationException: The following 'ExecuteUpdate' or 'ExecuteDelete' expression could not be translated, see inner exception for more details: 'DbSet<ProbeItem>()      .Where(p => p.Id == 1)      .LeftJoin(          inner: DbSet<ProbeOrder>(),           outerKeySelector: p => EF.Property<string>(p, "OrderNo"),           innerKeySelector: |
| datepart_direct_year | Npgsql | Q | WHERE date_part('year', i."CreatedAt" AT TIME ZONE 'UTC')::int = 2026 |
| datepart_direct_month | Npgsql | Q | WHERE date_part('month', i."CreatedAt" AT TIME ZONE 'UTC')::int = 1 |
| datepart_direct_day | Npgsql | Q | WHERE date_part('day', i."CreatedAt" AT TIME ZONE 'UTC')::int = 2 |
| datepart_direct_hour | Npgsql | Q | WHERE date_part('hour', i."CreatedAt" AT TIME ZONE 'UTC')::int = 3 |
| datepart_direct_minute | Npgsql | Q | WHERE date_part('minute', i."CreatedAt" AT TIME ZONE 'UTC')::int = 4 |
| datepart_direct_second | Npgsql | Q | WHERE date_part('second', i."CreatedAt" AT TIME ZONE 'UTC')::int = 5 |
| datepart_direct_date | Npgsql | Q | WHERE date_trunc('day', i."CreatedAt", 'UTC') = TIMESTAMPTZ '2026-01-01T00:00:00Z' |
| datepart_direct_timeofday | Npgsql | Q | WHERE CAST(i."CreatedAt" AT TIME ZONE 'UTC' AS time) = TIME '00:00:00' |
| datepart_flattened | Npgsql | Q | WHERE date_part('year', c."Profile_VerifiedAt" AT TIME ZONE 'UTC')::int = 2026 AND date_part('hour', c."Profile_VerifiedAt" AT TIME ZONE 'UTC')::int = 3 |
| datepart_json_datetime_year | Npgsql | Q | WHERE date_part('year', (CAST(t."Contact" ->> 'Created' AS timestamp with time zone)) AT TIME ZONE 'UTC')::int = 2026 |
| datepart_json_datetime_date | Npgsql | Q | WHERE date_trunc('day', CAST(t."Contact" ->> 'Created' AS timestamp with time zone), 'UTC') = TIMESTAMPTZ '2026-01-01T00:00:00Z' |
| datepart_json_timeonly_hour | Npgsql | Q | WHERE date_part('hour', CAST(t."Contact" ->> 'At' AS time without time zone))::int = 3 |
| datepart_json_timeonly_minute | Npgsql | Q | WHERE date_part('minute', CAST(t."Contact" ->> 'At' AS time without time zone))::int = 4 |
| datepart_json_timeonly_second | Npgsql | Q | WHERE date_part('second', CAST(t."Contact" ->> 'At' AS time without time zone))::int = 5 |
| datepart_direct_timeonly_hour | Npgsql | Q | WHERE date_part('hour', t."At")::int = 3 |
| datepart_direct_timeonly_minute | Npgsql | Q | WHERE date_part('minute', t."At")::int = 4 |
| datepart_direct_timeonly_second | Npgsql | Q | WHERE date_part('second', t."At")::int = 5 |
| datepart_direct_dateonly_year | Npgsql | Q | WHERE date_part('year', t."Day")::int = 2026 |
| datepart_direct_dateonly_month | Npgsql | Q | WHERE date_part('month', t."Day")::int = 1 |
| datepart_direct_dateonly_day | Npgsql | Q | WHERE date_part('day', t."Day")::int = 2 |
| datepart_direct_offset_year | Npgsql | Q | WHERE date_part('year', t."StampOffset" AT TIME ZONE 'UTC')::int = 2026 |
| datepart_direct_offset_date | Npgsql | Q | THROWS ArgumentException: 'timestamp without time zone' literal cannot be generated for a UTC DateTime |
| datepart_json_shape_year | Npgsql | Q | WHERE date_part('year', (CAST(t."Json" ->> 'Stamp' AS timestamp with time zone)) AT TIME ZONE 'UTC')::int = 2026 |
| datepart_json_shape_hour | Npgsql | Q | WHERE date_part('hour', CAST(t."Json" ->> 'At' AS time without time zone))::int = 3 |
| datepart_flattened_shape_year | Npgsql | Q | WHERE date_part('year', t."Flat_Stamp" AT TIME ZONE 'UTC')::int = 2026 |
| datepart_flattened_shape_hour | Npgsql | Q | WHERE date_part('hour', t."Flat_At")::int = 3 |
| timespan_totalminutes | Npgsql | Q | WHERE date_part('epoch', t."Span") / 60.0 > 3.0 |
| timespan_totaldays | Npgsql | Q | WHERE date_part('epoch', t."Span") / 86400.0 > 3.0 |
| timespan_totalhours | Npgsql | Q | WHERE date_part('epoch', t."Span") / 3600.0 > 3.0 |
| timespan_totalseconds | Npgsql | Q | WHERE date_part('epoch', t."Span") > 3.0 |
| timespan_days | Npgsql | Q | WHERE floor(date_part('day', t."Span"))::int > 3 |
| timespan_hours | Npgsql | Q | WHERE floor(date_part('hour', t."Span"))::int > 3 |
| datepart_in | Npgsql | Q | WHERE date_part('year', i."CreatedAt" AT TIME ZONE 'UTC')::int = ANY (@years) † net11: WHERE date_part('year', i."CreatedAt" AT TIME ZONE 'UTC')::int = ANY (@years) OR (date_part('year', i."CreatedAt" AT TIME ZONE 'UTC')::int IS NULL AND array_position(@years, NULL) IS NOT NULL) |
| arith_over_datepart | Npgsql | Q | WHERE date_part('year', i."CreatedAt" AT TIME ZONE 'UTC')::int + 1 > 2020 |
| datepart_set | Npgsql | E | UPDATE "Items" AS i  SET "Key3" = date_part('year', i."CreatedAt" AT TIME ZONE 'UTC')::int  WHERE i."Id" = 1 |
| datepart_over_navigation_set | Npgsql | E | THROWS ArgumentException: Property 'Int32 Key3' is not defined for type 'Microsoft.EntityFrameworkCore.Query.TransparentIdentifierFactory+TransparentIdentifier`2[ProbeItem,ProbeOrder]' (Parameter 'property') † net11: THROWS InvalidOperationException: The following 'ExecuteUpdate' or 'ExecuteDelete' expression could not be translated, see inner exception for more details: 'DbSet<ProbeItem>()      .Where(p => p.Id == 1)      .LeftJoin(          inner: DbSet<ProbeOrder>(),           outerKeySelector: p => EF.Property<string>(p, "OrderNo"),           innerKeySelector: |

## Phase 5 — Convert casts

| Shape | Provider | Kind | EF result (fragment) |
|---|---|---|---|
| cast_direct_double_cmp | SqlServer | Q | WHERE CAST([i].[Key2] AS float) = 1.5E0 |
| cast_direct_double_div | SqlServer | Q | WHERE CAST([i].[Key2] AS float) / CAST([i].[Key3] AS float) > 1.5E0 |
| cast_flattened_double_div | SqlServer | Q | WHERE CAST([i].[Details_Zone] AS float) / CAST([i].[Key2] AS float) > 1.5E0 |
| cast_json_double | SqlServer | Q | WHERE CAST(CAST(JSON_VALUE([c].[Contact], '$.ZipCode') AS int) AS float) > 1.5E0 |
| cast_nav_int | SqlServer | Q | WHERE CAST([o].[Amount] AS int) > 3 |
| cast_int_math_ceiling | SqlServer | Q | WHERE CAST(CEILING(CAST([i].[Key2] AS float)) AS int) = 3 |
| cast_noop_int | SqlServer | Q | WHERE [i].[Key2] = 3 |
| cast_enum_int | SqlServer | Q | WHERE [i].[Status] = 1 |
| cast_nullable_double | SqlServer | Q | WHERE CAST([i].[Key2] AS float) = 1.5E0 |
| cast_decimal | SqlServer | Q | WHERE CAST([i].[Key2] AS decimal(18,2)) > 3.0 |
| cast_checked_long | SqlServer | Q | WHERE CAST(CAST([i].[Key2] AS bigint) AS int) = 3 |
| cast_set_div | SqlServer | E | UPDATE [i]  SET [i].[Score] = CAST([i].[Details_Zone] AS float) / CAST([i].[Key2] AS float)  FROM [Items] AS [i]  WHERE [i].[Id] = 1 † net11: SET NOCOUNT OFF;  UPDATE [i]  SET [i].[Score] = CAST([i].[Details_Zone] AS float) / CAST([i].[Key2] AS float)  FROM [Items] AS [i]  WHERE [i].[Id] = 1 |
| cast_set_nav | SqlServer | E | THROWS ArgumentException: Property 'Int32 Key3' is not defined for type 'Microsoft.EntityFrameworkCore.Query.TransparentIdentifierFactory+TransparentIdentifier`2[ProbeItem,ProbeOrder]' (Parameter 'property') † net11: THROWS InvalidOperationException: The following 'ExecuteUpdate' or 'ExecuteDelete' expression could not be translated, see inner exception for more details: 'DbSet<ProbeItem>()      .Where(p => p.Id == 1)      .LeftJoin(          inner: DbSet<ProbeOrder>(),           outerKeySelector: p => EF.Property<string>(p, "OrderNo"),           innerKeySelector: |
| cast_direct_double_cmp | Sqlite | Q | WHERE CAST("i"."Key2" AS REAL) = 1.5 |
| cast_direct_double_div | Sqlite | Q | WHERE CAST("i"."Key2" AS REAL) / CAST("i"."Key3" AS REAL) > 1.5 |
| cast_flattened_double_div | Sqlite | Q | WHERE CAST("i"."Details_Zone" AS REAL) / CAST("i"."Key2" AS REAL) > 1.5 |
| cast_json_double | Sqlite | Q | WHERE CAST("c"."Contact" ->> 'ZipCode' AS REAL) > 1.5 |
| cast_nav_int | Sqlite | Q | WHERE CAST("o"."Amount" AS INTEGER) > 3 |
| cast_int_math_ceiling | Sqlite | Q | WHERE CAST(ceiling(CAST("i"."Key2" AS REAL)) AS INTEGER) = 3 |
| cast_noop_int | Sqlite | Q | WHERE "i"."Key2" = 3 |
| cast_enum_int | Sqlite | Q | WHERE "i"."Status" = 1 |
| cast_nullable_double | Sqlite | Q | WHERE CAST("i"."Key2" AS REAL) = 1.5 |
| cast_decimal | Sqlite | Q | WHERE ef_compare(CAST("i"."Key2" AS TEXT), '3.0') > 0 |
| cast_checked_long | Sqlite | Q | WHERE CAST(CAST("i"."Key2" AS INTEGER) AS INTEGER) = 3 † net11: WHERE "i"."Key2" = 3 |
| cast_set_div | Sqlite | E | UPDATE "Items" AS "i"  SET "Score" = CAST("i"."Details_Zone" AS REAL) / CAST("i"."Key2" AS REAL)  WHERE "i"."Id" = 1 |
| cast_set_nav | Sqlite | E | THROWS ArgumentException: Property 'Int32 Key3' is not defined for type 'Microsoft.EntityFrameworkCore.Query.TransparentIdentifierFactory+TransparentIdentifier`2[ProbeItem,ProbeOrder]' (Parameter 'property') † net11: THROWS InvalidOperationException: The following 'ExecuteUpdate' or 'ExecuteDelete' expression could not be translated, see inner exception for more details: 'DbSet<ProbeItem>()      .Where(p => p.Id == 1)      .LeftJoin(          inner: DbSet<ProbeOrder>(),           outerKeySelector: p => EF.Property<string>(p, "OrderNo"),           innerKeySelector: |
| cast_direct_double_cmp | Npgsql | Q | WHERE i."Key2"::double precision = 1.5 |
| cast_direct_double_div | Npgsql | Q | WHERE i."Key2"::double precision / i."Key3"::double precision > 1.5 |
| cast_flattened_double_div | Npgsql | Q | WHERE i."Details_Zone"::double precision / i."Key2"::double precision > 1.5 |
| cast_json_double | Npgsql | Q | WHERE CAST(CAST(c."Contact" ->> 'ZipCode' AS integer) AS double precision) > 1.5 |
| cast_nav_int | Npgsql | Q | WHERE o."Amount"::int > 3 |
| cast_int_math_ceiling | Npgsql | Q | WHERE ceiling(i."Key2"::double precision)::int = 3 |
| cast_noop_int | Npgsql | Q | WHERE i."Key2" = 3 |
| cast_enum_int | Npgsql | Q | WHERE i."Status" = 1 |
| cast_nullable_double | Npgsql | Q | WHERE i."Key2"::double precision = 1.5 |
| cast_decimal | Npgsql | Q | WHERE i."Key2"::numeric > 3.0 |
| cast_checked_long | Npgsql | Q | WHERE i."Key2"::bigint::int = 3 |
| cast_set_div | Npgsql | E | UPDATE "Items" AS i  SET "Score" = i."Details_Zone"::double precision / i."Key2"::double precision  WHERE i."Id" = 1 |
| cast_set_nav | Npgsql | E | THROWS ArgumentException: Property 'Int32 Key3' is not defined for type 'Microsoft.EntityFrameworkCore.Query.TransparentIdentifierFactory+TransparentIdentifier`2[ProbeItem,ProbeOrder]' (Parameter 'property') † net11: THROWS InvalidOperationException: The following 'ExecuteUpdate' or 'ExecuteDelete' expression could not be translated, see inner exception for more details: 'DbSet<ProbeItem>()      .Where(p => p.Id == 1)      .LeftJoin(          inner: DbSet<ProbeOrder>(),           outerKeySelector: p => EF.Property<string>(p, "OrderNo"),           innerKeySelector: |

## Decisions forced by probes

These rulings bind Tasks 2–6. Where a spec example contradicts a probe row, the probe wins.

1. **Concat (all providers, Where and SET).** SqlServer: `+`. Sqlite/Npgsql: `||`.
   A direct JSON string operand is wrapped by EF in `COALESCE(read, '')` on all three
   providers (SqlServer net11: `ISNULL(read, '')`). Column operands, method results
   (`Trim()` etc.), and nested concats get **no** coalesce — NULL propagates. Library
   consequence (Task 3): recursive string recognition on SQLite/Npgsql, `+` recognition
   not needed on SqlServer for operand classification, but the JSON coalesce wrap **is**
   needed on SqlServer too. Library emits `COALESCE(...)` on both TFMs.

2. **Bool SET roots (ExecuteUpdate).** SqlServer: `CASE WHEN <pred> THEN CAST(1 AS bit)
   ELSE CAST(0 AS bit) END` for LIKE/comparison/Equals/AND roots. The NOT root is EF's
   `~[col]` bitwise form; library ruling: use the CASE form for NOT roots too (bool-correct
   on bit columns; textual divergence accepted). Sqlite: bare predicate; EF renders
   `Contains` as `instr(col, x) > 0` — library keeps its pre-existing LIKE form (retained
   divergence, semantically equal incl. NULL). Npgsql: bare predicate with LIKE.

3. **Math on Sqlite.** EF Sqlite translates `Abs(int)` and `Min/Max`, but throws for
   `Abs/Round/Ceiling/Floor/Truncate` on **decimal** (both TFMs). Library SET already
   emits these for decimal on Sqlite and works; Task 3 mirrors SET in Where. Ruling:
   retained divergence, extended from Abs to the whole decimal Math family on Sqlite,
   documented in README. SqlServer `Min/Max` EF form adds NULL-propagation OR-clauses;
   library keeps LEAST/GREATEST (existing SET behavior).

4. **Casts.** Spellings: SqlServer `CAST(x AS float|int|bigint|decimal(18,2))`;
   Sqlite `CAST(x AS REAL|INTEGER)` (decimal cast in comparisons goes through EF's
   `ef_compare(CAST(x AS TEXT), ...)` — Task 6 must check the library's existing SQLite
   decimal-comparison machinery before choosing a form); Npgsql postfix `x::double
   precision`, `x::int`, `x::bigint`, `x::numeric`. No-op rule: int→int and enum→int emit
   **no** cast. Nullable targets emit the same cast as non-nullable. JSON terminal casts
   compose: SqlServer/Npgsql emit inner property-type cast + outer cast; Sqlite emits a
   single `CAST(json_extract(...) AS REAL)`. String `.Length` equivalent: SqlServer EF
   wraps `LEN()` in `CAST(... AS int)` — library LEN stays bare (returns int already).

5. **Date parts.** SqlServer: `DATEPART(year|month|day|hour|minute|second, x)`,
   `CONVERT(date, x)` for Date, `CONVERT(time, x)` for TimeOfDay. Sqlite: numeric parts
   `CAST(strftime('%Y'|'%m'|'%d'|'%H'|'%M'|'%S', x) AS INTEGER)`; Date =
   `rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', x, 'start of day'), '0'), '.')`;
   TimeOfDay = `rtrim(rtrim(strftime('%H:%M:%f', x), '0'), '.')`. TimeOnly parts on Sqlite:
   EF10 throws, EF11 translates (strftime form) — Task 5 ruling needed (support on both
   TFMs vs NET11-only gate). DateTimeOffset parts on Sqlite throw on both TFMs.
   Npgsql: numeric parts `date_part('year', x AT TIME ZONE 'UTC')::int` for
   DateTime/DateTimeOffset operands, plain `date_part('year', x)::int` for
   DateOnly/TimeOnly; Date = `date_trunc('day', x, 'UTC')` (DateTime) /
   `date_trunc('day', x AT TIME ZONE 'UTC')` (offset_date row, constant-shape dependent —
   Task 5 pins from the Date rows as probed per operand type); TimeOfDay =
   `CAST(x AT TIME ZONE 'UTC' AS time)`.

6. **TimeSpan parts (spec correction).** The spec assumed EF rejects all TimeSpan parts.
   Probes: SqlServer translates **only** `Hours` (`DATEPART(hour, span)`); Sqlite rejects
   all probed parts; Npgsql translates all probed parts (`date_part('epoch', span) / N.0`
   for totals, `floor(date_part('day'|'hour', span))::int` for components). Ruling: Task 5
   supports exactly the probed (part × provider) cells via extended date-part enum values,
   and rejects the rest loudly. The spec non-goal is superseded by this matrix.

7. **Navigation values in SET.** EF `ExecuteUpdate` throws for value expressions through
   a navigation on all providers (EF10: TransparentIdentifier ArgumentException; EF11:
   untranslatable LeftJoin). The library's correlated-subquery support (already shipped)
   exceeds EF here and is retained; probes do not gate it. Query-side navigation casts/
   date parts (JOIN form) are recorded in their rows for reference.

8. **Single-element IN.** EF SqlServer optimizes 1-element `Contains` to equality in
   queries; library keeps `IN (@p0)` uniformly (existing behavior). Form-only divergence.