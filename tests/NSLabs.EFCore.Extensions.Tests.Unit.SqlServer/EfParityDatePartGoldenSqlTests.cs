namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// Phase 4 (EF-parity gaps): DateTime/TimeOnly/DateOnly/DateTimeOffset parts
// and probed TimeSpan parts, emitted as EF's SqlServer forms (DATEPART /
// CONVERT), pinned from the probe matrix.
public class EfParityDatePartGoldenSqlTests
{
    [Fact]
    public void DirectYear_renders_datepart()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.CreatedAt.Year == 2026)
            .Set(x => x.Key3, 1)));
        Assert.Contains("DATEPART(year, [CreatedAt]) = @p", sql);
    }

    [Fact]
    public void DirectDate_renders_convert_date()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.CreatedAt.Date == new DateTime(2026, 1, 1))
            .Set(x => x.Key3, 1)));
        Assert.Contains("CONVERT(date, [CreatedAt]) = @p", sql);
    }

    [Fact]
    public void DirectTimeOfDay_renders_convert_time()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.CreatedAt.TimeOfDay == TimeSpan.Zero)
            .Set(x => x.Key3, 1)));
        Assert.Contains("CONVERT(time, [CreatedAt]) = @p", sql);
    }

    [Fact]
    public void FlattenedHour_renders_datepart()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Customer>(op => op
            .Where(x => x.Profile.VerifiedAt.Hour == 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("DATEPART(hour, [Profile_VerifiedAt]) = @p", sql);
    }

    [Fact]
    public void JsonYear_renders_datepart_over_cast_json_value()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => x.Contact.Created.Year == 2026)
            .Set(x => x.Name, "n")));
        Assert.Contains("DATEPART(year, CAST(JSON_VALUE([Contact], '$.Created') AS datetime2)) = @p", sql);
    }

    [Fact]
    public void JsonTimeOnlyHour_renders_datepart_over_cast_json_value()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<TypedJsonCustomer>(op => op
            .Where(x => x.Contact.At.Hour == 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("DATEPART(hour, CAST(JSON_VALUE([Contact], '$.At') AS time)) = @p", sql);
    }

    [Fact]
    public void DirectDateOnlyYear_renders_datepart()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.Day.Year == 2026)
            .Set(x => x.Name, "n")));
        Assert.Contains("DATEPART(year, [Day]) = @p", sql);
    }

    [Fact]
    public void DirectTimeOnlyHour_renders_datepart()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.At.Hour == 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("DATEPART(hour, [At]) = @p", sql);
    }

    [Fact]
    public void DirectOffsetYear_renders_datepart()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.StampOffset.Year == 2026)
            .Set(x => x.Name, "n")));
        Assert.Contains("DATEPART(year, [StampOffset]) = @p", sql);
    }

    [Fact]
    public void InOverYear_renders_in_over_datepart()
    {
        var years = new[] { 2026 };
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => years.Contains(x.CreatedAt.Year))
            .Set(x => x.Key3, 1)));
        Assert.Contains("DATEPART(year, [CreatedAt]) IN (", sql);
    }

    [Fact]
    public void TimeSpanHours_renders_datepart()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.Span.Hours > 3)
            .Set(x => x.Name, "n")));
        Assert.Contains("DATEPART(hour, [Span]) > @p", sql);
    }

    [Fact]
    public void TimeSpanTotalMinutes_throws_not_supported()
    {
        var ex = Assert.Throws<NotSupportedException>(() => Harness.GenerateSingle(b => b.Update<CalendarEntry>(op => op
            .Where(x => x.Span.TotalMinutes > 3)
            .Set(x => x.Name, "n"))));
        Assert.Contains("TimeSpan", ex.Message);
    }

    [Fact]
    public void SetDatePart_renders_datepart_in_set()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key2, x => x.CreatedAt.Year)));
        Assert.Contains("SET [Key2] = DATEPART(year, [CreatedAt])", sql);
    }

    [Fact]
    public void SetDatePartChain_renders_datepart_over_convert_date()
    {
        var (sql, _) = Harness.GenerateSingle(b => b.Update<Item>(op => op
            .Where(x => x.Id == 1)
            .Set(x => x.Key2, x => x.CreatedAt.Date.Day)));
        Assert.Contains("DATEPART(day, CONVERT(date, [CreatedAt]))", sql);
    }
}
