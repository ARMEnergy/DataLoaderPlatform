using Xunit;

namespace DataLoader.TCEnergy.Tests;

/// <summary>
/// <see cref="AlbertaTime"/> (design §3.1): a FIXED rule table, never a time-zone lookup. The oracle here
/// is an independent, hard-coded list of the 2007–2026 US/Canada transition Sundays (not the code's own
/// "nth Sunday" arithmetic), plus Windows' Mountain zone hour by hour where Alberta and it must agree.
/// </summary>
public class TCEnergyAlbertaTimeTests
{
    private static readonly TimeSpan Mdt = TimeSpan.FromHours(-6);
    private static readonly TimeSpan Mst = TimeSpan.FromHours(-7);

    /// <summary>2nd Sunday of March / 1st Sunday of November, 2007–2026 (the 2026 November date has NO fall-back).</summary>
    private static readonly (int Year, int SpringDay, int FallDay)[] Transitions =
    {
        (2007, 11, 4), (2008, 9, 2), (2009, 8, 1), (2010, 14, 7), (2011, 13, 6), (2012, 11, 4), (2013, 10, 3),
        (2014, 9, 2), (2015, 8, 1), (2016, 13, 6), (2017, 12, 5), (2018, 11, 4), (2019, 10, 3), (2020, 8, 1),
        (2021, 14, 7), (2022, 13, 6), (2023, 12, 5), (2024, 10, 3), (2025, 9, 2), (2026, 8, 1)
    };

    public static TheoryData<int> Years => new() { 2007, 2008, 2009, 2010, 2011, 2012, 2013, 2014, 2015, 2016, 2017, 2018, 2019, 2020, 2021, 2022, 2023, 2024, 2025, 2026 };

    // ---- the API §2 rows (vendor ReportDateTime vs its UTC Last-Modified) ----------------------------------

    [Theory]
    [InlineData("2012-01-15 09:01:30", "2012-01-15 16:01:30")]
    [InlineData("2022-01-15 09:01:20", "2022-01-15 16:01:20")]
    [InlineData("2025-01-15 09:11:25", "2025-01-15 16:11:25")]
    [InlineData("2026-07-15 10:00:43", "2026-07-15 16:00:43")]
    [InlineData("2026-12-15 10:00:55", "2026-12-15 16:00:55")]   // ABT: UTC-6 in winter
    public void The_vendor_stamps_of_API_section_2_convert_to_their_published_UTC(string local, string utc)
    {
        var instant = AlbertaTime.ToInstant(DateTime.Parse(local));
        Assert.Equal(DateTime.Parse(utc), instant.UtcDateTime);
    }

    [Fact]
    public void A_winter_2026_stamp_is_UTC_minus_6_whatever_Windows_says()
    {
        var instant = AlbertaTime.ToInstant(new DateTime(2026, 12, 16, 12, 0, 0), out var ambiguous);
        Assert.Equal(Mdt, instant.Offset);
        Assert.False(ambiguous);
        // Windows' Mountain zone does not know permanent Alberta Time (API §2): it says -7 here. The rule
        // table must not follow it. (Asserted only as a difference when this box's data is still the old one.)
        var windows = TimeZoneInfo.FindSystemTimeZoneById("Mountain Standard Time").GetUtcOffset(new DateTime(2026, 12, 16, 12, 0, 0));
        if (windows == Mst) Assert.NotEqual(windows, instant.Offset);
    }

    // ---- the 2007–2026 rule table ------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Years))]
    public void Spring_forward_refuses_the_gap_and_switches_to_MDT_at_03_00(int year)
    {
        var (_, springDay, _) = Transitions.Single(t => t.Year == year);
        var sunday = new DateTime(year, 3, springDay);
        Assert.Equal(DayOfWeek.Sunday, sunday.DayOfWeek);

        if (year > 2007)
            Assert.Equal(Mst, AlbertaTime.ToInstant(sunday.AddHours(2).AddSeconds(-1)).Offset);   // 01:59:59 MST
        Assert.Throws<AlbertaTimeException>(() => AlbertaTime.ToInstant(sunday.AddHours(2)));    // 02:00 does not exist
        Assert.Throws<AlbertaTimeException>(() => AlbertaTime.ToInstant(sunday.AddHours(2.5)));
        Assert.Throws<AlbertaTimeException>(() => AlbertaTime.ToInstant(sunday.AddHours(3).AddSeconds(-1)));
        Assert.Equal(Mdt, AlbertaTime.ToInstant(sunday.AddHours(3)).Offset);                      // 03:00 MDT
        if (year > 2007)
            Assert.Equal(Mst, AlbertaTime.ToInstant(sunday.AddDays(-1).AddHours(12)).Offset);
        Assert.Equal(Mdt, AlbertaTime.ToInstant(sunday.AddDays(1).AddHours(12)).Offset);
    }

    [Theory]
    [MemberData(nameof(Years))]
    public void Fall_back_resolves_the_repeated_hour_to_the_earlier_MDT_instant_until_2025(int year)
    {
        var (_, _, fallDay) = Transitions.Single(t => t.Year == year);
        var sunday = new DateTime(year, 11, fallDay);
        Assert.Equal(DayOfWeek.Sunday, sunday.DayOfWeek);

        var before = AlbertaTime.ToInstant(sunday.AddHours(1).AddSeconds(-1), out var amb0);   // 00:59:59
        var first = AlbertaTime.ToInstant(sunday.AddHours(1), out var amb1);                   // 01:00
        var last = AlbertaTime.ToInstant(sunday.AddHours(2).AddSeconds(-1), out var amb2);     // 01:59:59
        var after = AlbertaTime.ToInstant(sunday.AddHours(2), out var amb3);                   // 02:00

        Assert.Equal(Mdt, before.Offset);
        Assert.False(amb0);
        if (year <= 2025)
        {
            Assert.True(amb1 && amb2, "01:00-01:59 happened twice");
            Assert.Equal(Mdt, first.Offset);    // the EARLIER instant
            Assert.Equal(Mdt, last.Offset);
            Assert.Equal(Mst, after.Offset);
            Assert.False(amb3);
            Assert.Equal(Mst, AlbertaTime.ToInstant(sunday.AddDays(1).AddHours(12)).Offset);
        }
        else
        {
            // 2026-11-01: MDT became ABT with NO fall-back; UTC-6 straight through, nothing ambiguous.
            Assert.False(amb1 || amb2 || amb3);
            Assert.Equal(new[] { Mdt, Mdt, Mdt }, new[] { first.Offset, last.Offset, after.Offset });
        }
    }

    [Fact]
    public void The_2025_11_02_fall_back_takes_the_earlier_instant_and_reports_it_in_Central()
    {
        var central = AlbertaTime.ToCentral(new DateTime(2025, 11, 2, 1, 30, 0), out var ambiguous);
        Assert.True(ambiguous);
        Assert.Equal(new DateTime(2025, 11, 2, 7, 30, 0), central.UtcDateTime);   // 01:30 MDT, not 01:30 MST (08:30Z)
        Assert.Equal(TimeSpan.FromHours(-6), central.Offset);                     // Central had fallen back at 07:00Z
        Assert.Equal(new DateTime(2025, 11, 2, 1, 30, 0), central.DateTime);
    }

    [Fact]
    public void From_2026_03_08_03_00_every_hour_through_2027_is_UTC_minus_6_and_never_ambiguous_or_refused()
    {
        for (var l = new DateTime(2026, 3, 8, 3, 0, 0); l < new DateTime(2028, 1, 1); l = l.AddMinutes(30))
        {
            var instant = AlbertaTime.ToInstant(l, out var ambiguous);
            Assert.True(instant.Offset == Mdt && !ambiguous, $"{l:yyyy-MM-dd HH:mm}");
        }

        // The US 2027 gap and overlap do not exist in Alberta any more.
        Assert.Equal(Mdt, AlbertaTime.ToInstant(new DateTime(2027, 3, 14, 2, 30, 0)).Offset);
        Assert.False(AlbertaTime.ToInstant(new DateTime(2027, 11, 7, 1, 30, 0), out var amb).Offset != Mdt || amb);
    }

    [Fact]
    public void Between_2007_and_the_2026_spring_forward_the_table_equals_the_US_Canada_rule_hour_by_hour()
    {
        // Windows' Mountain zone is correct for Alberta before 2026-03-08 (the province followed the
        // 2007 US/Canada rule); it is used only as a second, independent oracle over that span.
        var mountain = TimeZoneInfo.FindSystemTimeZoneById("Mountain Standard Time");
        var mismatches = new List<string>();

        for (var l = new DateTime(2007, 3, 11, 3, 0, 0); l < new DateTime(2026, 3, 8, 2, 0, 0); l = l.AddHours(1))
        {
            if (mountain.IsInvalidTime(l))
            {
                try { AlbertaTime.ToInstant(l); mismatches.Add($"{l:u} accepted (gap)"); }
                catch (AlbertaTimeException) { }
                continue;
            }

            var instant = AlbertaTime.ToInstant(l, out var ambiguous);
            if (mountain.IsAmbiguousTime(l))
            {
                if (!ambiguous || instant.Offset != Mdt) mismatches.Add($"{l:u} ambiguous -> {instant.Offset}, flagged {ambiguous}");
            }
            else if (ambiguous || instant.Offset != mountain.GetUtcOffset(l))
                mismatches.Add($"{l:u} -> {instant.Offset} vs {mountain.GetUtcOffset(l)}");
        }

        Assert.True(mismatches.Count == 0, string.Join("; ", mismatches.Take(10)));
    }

    // ---- outside the table -------------------------------------------------------------------------------

    [Theory]
    [InlineData("2006-12-01 12:00:00")]
    [InlineData("1999-07-01 08:00:00")]
    [InlineData("2007-03-11 01:59:59")]
    [InlineData("2007-03-11 02:00:00")]
    public void A_stamp_before_the_table_is_refused_rather_than_guessed(string local)
    {
        var ex = Assert.Throws<AlbertaTimeException>(() => AlbertaTime.ToInstant(DateTime.Parse(local)));
        Assert.Contains("refused", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_first_stamp_the_table_knows_is_2007_03_11_03_00_MDT()
    {
        Assert.Equal(Mdt, AlbertaTime.ToInstant(new DateTime(2007, 3, 11, 3, 0, 0)).Offset);
        Assert.Equal(new DateTime(2007, 3, 11, 2, 0, 0), AlbertaTime.TableStart);
    }

    // ---- output: Central DateTimeOffset ------------------------------------------------------------------

    [Theory]
    [InlineData("2026-12-15 10:00:55", "2026-12-15T10:00:55-06:00")]   // ABT = CST in winter
    [InlineData("2026-07-15 10:00:43", "2026-07-15T11:00:43-05:00")]   // MDT one hour behind CDT
    [InlineData("2025-01-15 09:11:25", "2025-01-15T10:11:25-06:00")]   // MST one hour behind CST
    [InlineData("2026-11-02 16:44:14", "2026-11-02T16:44:14-06:00")]   // the late 2026-11-01 report (API §2)
    [InlineData("2026-03-08 03:30:00", "2026-03-08T04:30:00-05:00")]   // both zones just sprang forward
    public void The_stored_value_is_the_same_instant_expressed_in_US_Central(string local, string expected)
    {
        var central = AlbertaTime.ToCentral(DateTime.Parse(local), out _);
        var want = DateTimeOffset.Parse(expected);
        Assert.Equal(want.UtcDateTime, central.UtcDateTime);
        Assert.Equal(want.Offset, central.Offset);
    }
}
