namespace NSLabs.EFCore.Extensions.Tests.Unit.Sqlite;

// Phase 4 (EF-parity gaps): date/time parts via EF Sqlite's strftime forms.
// TimeOnly parts use the EF11 form on both TFMs (documented divergence from
// EF10 Sqlite, which rejects them); DateTimeOffset/TimeSpan parts throw.
public class EfParityDatePartGoldenSqlTests
{
    [Fact]
    public void DirectYear_renders_strftime_cast()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.CreatedAt.Year == 2026)
            .Set(x => x.Key3, 1)));
        Assert.Contains("CAST(strftime('%Y', \"CreatedAt\") AS INTEGER) = @p", sql);
    }

    [Fact]
    public void DirectDate_renders_rtrim_strftime_start_of_day()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.CreatedAt.Date == new DateTime(2026, 1, 1))
            .Set(x => x.Key3, 1)));
        Assert.Contains("rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', \"CreatedAt\", 'start of day'), '0'), '.') = @p", sql);
    }

    [Fact]
    public void DirectTimeOfDay_renders_rtrim_strftime()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.CreatedAt.TimeOfDay == TimeSpan.Zero)
            .Set(x => x.Key3, 1)));
        Assert.Contains("rtrim(rtrim(strftime('%H:%M:%f', \"CreatedAt\"), '0'), '.') = @p", sql);
    }

    [Fact]
    public void JsonYear_renders_strftime_over_json_extract()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => x.Contact.Created.Year == 2026)
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(strftime('%Y', json_extract(\"Contact\", '$.Created')) AS INTEGER) = @p", sql);
    }

    [Fact]
    public void JsonTimeOnlyHour_renders_strftime_over_json_extract()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => x.Contact.At.Hour == 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(strftime('%H', json_extract(\"Contact\", '$.At')) AS INTEGER) = @p", sql);
    }

    [Fact]
    public void DirectTimeOnlyHour_renders_strftime_cast()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.At.Hour == 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(strftime('%H', \"At\") AS INTEGER) = @p", sql);
    }

    [Fact]
    public void DirectDateOnlyYear_renders_strftime_cast()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.Day.Year == 2026)
            .Set(x => x.Name, "n")));
        Assert.Contains("CAST(strftime('%Y', \"Day\") AS INTEGER) = @p", sql);
    }

    [Fact]
    public void DirectOffsetYear_throws_not_supported()
    {
        var ex = Assert.Throws<NotSupportedException>(() => SqliteHarness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.StampOffset.Year == 2026)
            .Set(x => x.Name, "n"))));
        Assert.Contains("not supported", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TimeSpanTotalMinutes_throws_not_supported()
    {
        var ex = Assert.Throws<NotSupportedException>(() => SqliteHarness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.Span.TotalMinutes > 3)
            .Set(x => x.Name, "n"))));
        Assert.Contains("not supported", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SetDatePart_renders_strftime_cast_in_set()
    {
        var (sql, _) = SqliteHarness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key2, x => x.CreatedAt.Year)));
        Assert.Contains("SET \"Key2\" = CAST(strftime('%Y', \"CreatedAt\") AS INTEGER)", sql);
    }
}
