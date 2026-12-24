using DataLoader.Misc.Vaisala;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>Design §3 / API doc §5: strict parse, hour-ending on the instant, Central windows, DST days.</summary>
public sealed class TimeTests
{
    [Theory]
    [InlineData("2026-12-23T12:34:40-06:00", true)]
    [InlineData("2026-07-21T13:48:56-05:00", true)]
    [InlineData("2026-12-23T12:34:40", false)]            // no offset: the instant would be a guess
    [InlineData("2026-12-23T12:34:40.5-06:00", false)]    // fractional seconds: DATETIMEOFFSET(0) would truncate the key
    [InlineData("2026-12-23T12:34:40.000-06:00", false)]
    [InlineData("2026-12-23 12:34:40-06:00", false)]
    [InlineData("2026-12-23", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Vendor_timestamps_parse_only_in_the_verified_shape(string? text, bool ok)
    {
        Assert.Equal(ok, VaisalaTime.TryParseVendor(text, out _));
    }

    [Fact]
    public void Hour_ending_steps_on_the_instant_across_the_2025_11_02_fall_back()
    {
        // A run starting 01:00 CDT: the next label is the REPEATED 01:00, now CST, then 02:00 CST.
        var start = Samples.T("2025-11-02T01:00:00-05:00");
        var labels = Enumerable.Range(0, 4).Select(i => VaisalaTime.HourEnding(start, i)).ToList();

        Assert.Equal(new[] { "2025-11-02T01:00:00-05:00", "2025-11-02T01:00:00-06:00", "2025-11-02T02:00:00-06:00", "2025-11-02T03:00:00-06:00" },
            labels.Select(Samples.V));
        Assert.Equal(new[] { 6, 7, 8, 9 }, labels.Select(l => l.UtcDateTime.Hour));   // one absolute hour apart
        Assert.Equal(4, labels.Distinct().Count());
    }

    [Fact]
    public void Hour_ending_steps_on_the_instant_across_the_2026_03_08_spring_forward()
    {
        // 02:00 CST does not exist on 2026-03-08: 01:00 CST + 1 h is 03:00 CDT.
        var start = Samples.T("2026-03-08T01:00:00-06:00");
        var labels = Enumerable.Range(0, 3).Select(i => VaisalaTime.HourEnding(start, i)).ToList();

        Assert.Equal(new[] { "2026-03-08T01:00:00-06:00", "2026-03-08T03:00:00-05:00", "2026-03-08T04:00:00-05:00" }, labels.Select(Samples.V));
        Assert.Equal(new[] { 7, 8, 9 }, labels.Select(l => l.UtcDateTime.Hour));
    }

    [Fact]
    public void Hour_ending_is_expressed_in_Central_even_when_the_vendor_sends_another_offset()
    {
        var label = VaisalaTime.HourEnding(Samples.T("2026-12-23T21:00:00+00:00"), 1);
        Assert.Equal("2026-12-23T16:00:00-06:00", Samples.V(label));
    }

    [Theory]
    [InlineData(2025, 11, 2, 25, "2025-11-02T00:00:00-05:00")]
    [InlineData(2026, 3, 8, 23, "2026-03-08T00:00:00-06:00")]
    [InlineData(2026, 12, 22, 24, "2026-12-22T00:00:00-06:00")]
    [InlineData(2026, 7, 21, 24, "2026-07-21T00:00:00-05:00")]
    public void A_Central_day_window_is_midnight_to_midnight_as_instants(int y, int m, int d, int hours, string from)
    {
        var day = Samples.D(y, m, d);
        Assert.Equal(from, Samples.V(VaisalaTime.CentralMidnight(day)));
        Assert.Equal(TimeSpan.FromHours(hours), VaisalaTime.CentralMidnight(day.AddDays(1)) - VaisalaTime.CentralMidnight(day));
    }

    [Theory]
    [InlineData("2026-12-23T05:59:59Z", "2026-12-22")]   // 23:59:59 CST
    [InlineData("2026-12-23T06:00:00Z", "2026-12-23")]
    [InlineData("2026-07-21T04:59:59Z", "2026-07-20")]   // 23:59:59 CDT
    [InlineData("2026-07-21T05:00:00Z", "2026-07-21")]
    public void Today_is_the_Central_date(string utc, string expected)
    {
        var at = DateTime.SpecifyKind(DateTime.Parse(utc.TrimEnd('Z'), System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
        Assert.Equal(expected, VaisalaTime.Format(VaisalaTime.TodayCentral(at)));
        // An Unspecified kind is still read as UTC (LoaderRunContext.StartedAtUtc).
        Assert.Equal(expected, VaisalaTime.Format(VaisalaTime.TodayCentral(DateTime.SpecifyKind(at, DateTimeKind.Unspecified))));
    }

    [Fact]
    public void The_paging_bound_is_UTC_with_a_Z()
    {
        Assert.Equal("2025-11-03T06:00:00Z", VaisalaTime.FormatBound(Samples.T("2025-11-03T00:00:00-06:00")));
        Assert.Equal("2026-07-21T21:34:15Z", VaisalaTime.FormatBound(Samples.T("2026-07-21T16:34:14-05:00").AddSeconds(1)));
    }

    [Fact]
    public void Slot_tokens_are_the_Central_hour_and_date_of_the_clock()
    {
        var clock = new DateTime(2026, 12, 23, 5, 50, 0, DateTimeKind.Utc);   // 23:50 CST on 12-22
        Assert.Equal("2026-12-22T23-06:00", VaisalaTime.SlotHourToken(clock));
        Assert.Equal("2026-12-22", VaisalaTime.SlotDayToken(clock));
    }

    [Theory]
    [InlineData("2026-11-01T06:50:00Z", "2026-11-01T01-05:00")]   // 01:50 CDT
    [InlineData("2026-11-01T07:50:00Z", "2026-11-01T01-06:00")]   // 01:50 CST: the repeated hour, its own token
    [InlineData("2026-07-21T18:50:00Z", "2026-07-21T13-05:00")]
    public void The_hourly_token_carries_the_Central_offset(string utc, string expected)
    {
        var at = DateTime.SpecifyKind(DateTime.Parse(utc.TrimEnd('Z'), System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
        Assert.Equal(expected, VaisalaTime.SlotHourToken(at));
    }

    [Fact]
    public void A_run_whose_start_is_off_the_hour_or_whose_period_is_not_an_hour_fails()
    {
        var p = Samples.Aktina(new[] { VaisalaApis.ThreeTier.Variable("power")! });
        var good = Samples.Run(Samples.T("2026-12-22T12:34:40-06:00"), Samples.T("2026-12-22T15:00:00-06:00"), 2, p.Requested);
        VaisalaForecastReader.ParseRun(System.Text.Json.JsonDocument.Parse(good.ToJsonString()).RootElement, VaisalaApis.ThreeTier, p, "t");

        var offHour = good.DeepClone().AsObject();
        offHour["start_time"] = "2026-12-22T15:30:00-06:00";
        Assert.Contains("whole hour", Assert.Throws<VaisalaDataException>(() =>
            VaisalaForecastReader.ParseRun(System.Text.Json.JsonDocument.Parse(offHour.ToJsonString()).RootElement, VaisalaApis.ThreeTier, p, "t")).Message);

        var halfHourly = good.DeepClone().AsObject();
        halfHourly["sample_period"] = 1800;
        Assert.Contains("sample_period", Assert.Throws<VaisalaDataException>(() =>
            VaisalaForecastReader.ParseRun(System.Text.Json.JsonDocument.Parse(halfHourly.ToJsonString()).RootElement, VaisalaApis.ThreeTier, p, "t")).Message);

        var fractional = good.DeepClone().AsObject();
        fractional["creation_time"] = "2026-12-22T12:34:40.250-06:00";
        Assert.Contains("fractional seconds", Assert.Throws<VaisalaDataException>(() =>
            VaisalaForecastReader.ParseRun(System.Text.Json.JsonDocument.Parse(fractional.ToJsonString()).RootElement, VaisalaApis.ThreeTier, p, "t")).Message);
    }
}
