namespace NSLabs.EFCore.Extensions.Tests.Unit.Npgsql;

// Phase 4 (EF-parity gaps): date/time parts via EF Npgsql's date_part forms
// (AT TIME ZONE 'UTC' for DateTime/DateTimeOffset operands only), pinned
// from the probe matrix.
public class EfParityDatePartGoldenSqlTests
{
    [Fact]
    public void DirectYear_renders_date_part_at_time_zone()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.CreatedAt.Year == 2026)
            .Set(x => x.Key3, 1)));
        Assert.Contains("date_part('year', \"CreatedAt\" AT TIME ZONE 'UTC')::int = @p", sql);
    }

    [Fact]
    public void DirectDate_renders_date_trunc_day_utc()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.CreatedAt.Date == DateTime.SpecifyKind(new DateTime(2026, 1, 1), DateTimeKind.Utc))
            .Set(x => x.Key3, 1)));
        Assert.Contains("date_trunc('day', \"CreatedAt\", 'UTC') = @p", sql);
    }

    [Fact]
    public void DirectTimeOfDay_renders_cast_time_at_time_zone()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.CreatedAt.TimeOfDay == TimeSpan.Zero)
            .Set(x => x.Key3, 1)));
        Assert.Contains("CAST(\"CreatedAt\" AT TIME ZONE 'UTC' AS time) = @p", sql);
    }

    [Fact]
    public void FlattenedHour_renders_date_part_at_time_zone()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Profile.VerifiedAt.Hour == 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("date_part('hour', \"Profile_VerifiedAt\" AT TIME ZONE 'UTC')::int = @p", sql);
    }

    [Fact]
    public void JsonYear_renders_date_part_over_cast_json_extract()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => x.Contact.Created.Year == 2026)
            .Set(x => x.Name, "n")));
        Assert.Contains("date_part('year', CAST(\"Contact\"->>'Created' AS timestamp with time zone) AT TIME ZONE 'UTC')::int = @p", sql);
    }

    [Fact]
    public void JsonTimeOnlyHour_renders_date_part_over_cast()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => x.Contact.At.Hour == 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("date_part('hour', CAST(\"Contact\"->>'At' AS time without time zone))::int = @p", sql);
    }

    [Fact]
    public void DirectDateOnlyYear_renders_date_part_without_time_zone()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.Day.Year == 2026)
            .Set(x => x.Name, "n")));
        Assert.Contains("date_part('year', \"Day\")::int = @p", sql);
    }

    [Fact]
    public void DirectTimeOnlyHour_renders_date_part_without_time_zone()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.At.Hour == 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("date_part('hour', \"At\")::int = @p", sql);
    }

    [Fact]
    public void DirectOffsetYear_renders_date_part_at_time_zone()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.StampOffset.Year == 2026)
            .Set(x => x.Name, "n")));
        Assert.Contains("date_part('year', \"StampOffset\" AT TIME ZONE 'UTC')::int = @p", sql);
    }

    [Fact]
    public void TimeSpanTotalMinutes_renders_epoch_division()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.Span.TotalMinutes > 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("date_part('epoch', \"Span\") / 60.0 > @p", sql);
    }

    [Fact]
    public void TimeSpanHours_renders_floor_date_part()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.Span.Hours > 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("floor(date_part('hour', \"Span\"))::int > @p", sql);
    }

    [Fact]
    public void SetDatePart_renders_date_part_in_set()
    {
        var (sql, _) = NpgsqlHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key2, x => x.CreatedAt.Year)));
        Assert.Contains("SET \"Key2\" = date_part('year', \"CreatedAt\" AT TIME ZONE 'UTC')::int", sql);
    }
}
