using DataLoader.Core.Dispatcher;
using DataLoader.Core.Time;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// <see cref="UsPacificTime"/> (docs/design/SoCalGas.md §3.1, SC6): the US 2007 rule coded as a table, never an
/// OS time-zone lookup. The oracle is an INDEPENDENT hard-coded list of the 2007–2027 transition Sundays (not the
/// code's own "nth Sunday" arithmetic), plus Windows' "Pacific Standard Time" zone hour by hour where it applies
/// (2007-03-11 02:00 onward), plus the design's two conversion vectors to Central.
/// </summary>
public class UsPacificTimeTests
{
    private static readonly TimeSpan Pst = TimeSpan.FromHours(-8);
    private static readonly TimeSpan Pdt = TimeSpan.FromHours(-7);

    /// <summary>2nd Sunday of March / 1st Sunday of November, 2007–2027, written out by hand.</summary>
    private static readonly (int Year, int SpringDay, int FallDay)[] Transitions =
    {
        (2007, 11, 4), (2008, 9, 2), (2009, 8, 1), (2010, 14, 7), (2011, 13, 6), (2012, 11, 4), (2013, 10, 3),
        (2014, 9, 2), (2015, 8, 1), (2016, 13, 6), (2017, 12, 5), (2018, 11, 4), (2019, 10, 3), (2020, 8, 1),
        (2021, 14, 7), (2022, 13, 6), (2023, 12, 5), (2024, 10, 3), (2025, 9, 2), (2026, 8, 1), (2027, 14, 7)
    };

    public static TheoryData<int> Years
    {
        get
        {
            var data = new TheoryData<int>();
            foreach (var t in Transitions) data.Add(t.Year);
            return data;
        }
    }

    private static (DateTime Spring, DateTime Fall) SundaysOf(int year)
    {
        var t = Transitions.Single(x => x.Year == year);
        return (new DateTime(year, 3, t.SpringDay), new DateTime(year, 11, t.FallDay));
    }

    /// <summary>DateTimeOffset equality compares instants only; this also compares the wall clock and offset.</summary>
    private static void AssertExact(DateTimeOffset expected, DateTimeOffset? actual)
    {
        Assert.NotNull(actual);
        Assert.True(expected.EqualsExact(actual!.Value), $"expected {expected:O}, got {actual.Value:O}");
    }

    private static DateTime Utc(int y, int mo, int d, int h, int mi = 0, int s = 0) => new(y, mo, d, h, mi, s, DateTimeKind.Utc);

    private static TimeZoneInfo WindowsPacific()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"); }
    }

    // ---- the hand-written table and the rule helpers ------------------------------------------------------

    [Fact]
    public void The_oracle_table_is_itself_Sundays_in_the_right_weeks()
    {
        foreach (var (year, springDay, fallDay) in Transitions)
        {
            var spring = new DateTime(year, 3, springDay);
            var fall = new DateTime(year, 11, fallDay);
            Assert.Equal(DayOfWeek.Sunday, spring.DayOfWeek);
            Assert.Equal(DayOfWeek.Sunday, fall.DayOfWeek);
            Assert.InRange(springDay, 8, 14);   // the 2nd Sunday
            Assert.InRange(fallDay, 1, 7);      // the 1st Sunday
        }
        Assert.Equal(21, Transitions.Length);
        Assert.Equal(Enumerable.Range(2007, 21), Transitions.Select(t => t.Year));
    }

    [Theory]
    [MemberData(nameof(Years))]
    public void NthSunday_and_the_daylight_boundaries_match_the_table(int year)
    {
        var (spring, fall) = SundaysOf(year);

        Assert.Equal(spring, UsPacificTime.NthSunday(year, 3, 2));
        Assert.Equal(fall, UsPacificTime.NthSunday(year, 11, 1));
        Assert.Equal(spring.AddHours(2), UsPacificTime.DaylightStartLocal(year));
        Assert.Equal(fall.AddHours(2), UsPacificTime.DaylightEndLocal(year));
        Assert.Equal(DateTimeKind.Unspecified, UsPacificTime.DaylightStartLocal(year).Kind);
    }

    [Theory]
    [InlineData(2026, 2, 1, "2026-02-01")]   // the month starts on a Sunday: offset 0
    [InlineData(2026, 2, 4, "2026-02-22")]
    [InlineData(2026, 3, 1, "2026-03-01")]
    [InlineData(2026, 3, 2, "2026-03-08")]
    [InlineData(2026, 11, 1, "2026-11-01")]
    [InlineData(2027, 11, 1, "2027-11-07")]   // the month starts on a Monday: offset 6
    [InlineData(2028, 3, 2, "2028-03-12")]
    [InlineData(2024, 12, 5, "2024-12-29")]
    public void NthSunday_counts_from_the_first_of_the_month(int year, int month, int n, string expected)
    {
        var sunday = UsPacificTime.NthSunday(year, month, n);
        Assert.Equal(DateTime.Parse(expected), sunday);
        Assert.Equal(DayOfWeek.Sunday, sunday.DayOfWeek);
        Assert.Equal(TimeSpan.Zero, sunday.TimeOfDay);
    }

    [Fact]
    public void The_constants_are_the_US_2007_rule()
    {
        Assert.Equal(Pst, UsPacificTime.Pst);
        Assert.Equal(Pdt, UsPacificTime.Pdt);
        Assert.Equal(new DateTime(2007, 3, 11, 2, 0, 0), UsPacificTime.RuleTableStart);
        Assert.Equal(Utc(2007, 3, 11, 10), UsPacificTime.RuleTableStartUtc);
        Assert.Equal(DateTimeKind.Utc, UsPacificTime.RuleTableStartUtc.Kind);
        Assert.Equal(UsPacificTime.RuleTableStart - Pst, DateTime.SpecifyKind(UsPacificTime.RuleTableStartUtc, DateTimeKind.Unspecified));
    }

    // ---- local -> instant: every boundary 2007–2027 ---------------------------------------------------------

    [Theory]
    [MemberData(nameof(Years))]
    public void Spring_forward_refuses_the_gap_and_switches_to_PDT_at_03_00(int year)
    {
        var (spring, _) = SundaysOf(year);

        var before = UsPacificTime.FromLocal(spring.AddHours(2).AddSeconds(-1));   // 01:59:59
        if (year == 2007)
            Assert.Equal(UsPacificLocalKind.OutOfRange, before.Kind);               // the table starts AT the 2007 gap
        else
        {
            Assert.Equal(UsPacificLocalKind.Standard, before.Kind);
            Assert.Equal(Pst, before.Instant!.Value.Offset);
        }

        foreach (var gap in new[] { spring.AddHours(2), spring.AddHours(2.5), spring.AddHours(3).AddSeconds(-1) })
        {
            var r = UsPacificTime.FromLocal(gap);
            Assert.Equal(UsPacificLocalKind.Nonexistent, r.Kind);
            Assert.Null(r.Instant);
            Assert.Null(r.Central);
            Assert.False(r.IsResolved);
            Assert.True(r.NeedsWarning);
            Assert.Contains("spring-forward gap", r.Warning);
            Assert.Contains(gap.ToString("yyyy-MM-dd HH:mm:ss"), r.Warning);
        }

        var after = UsPacificTime.FromLocal(spring.AddHours(3));                    // 03:00 PDT
        Assert.Equal(UsPacificLocalKind.Daylight, after.Kind);
        Assert.Equal(Pdt, after.Instant!.Value.Offset);
        Assert.Equal(spring.AddHours(10), after.Instant.Value.UtcDateTime);         // 03:00 PDT = 10:00 UTC, the same instant as 02:00 PST

        Assert.Equal(Pdt, UsPacificTime.FromLocal(spring.AddDays(1).AddHours(12)).Instant!.Value.Offset);
        if (year > 2007)
            Assert.Equal(Pst, UsPacificTime.FromLocal(spring.AddDays(-1).AddHours(12)).Instant!.Value.Offset);
    }

    [Theory]
    [MemberData(nameof(Years))]
    public void Fall_back_resolves_the_repeated_hour_to_the_earlier_PDT_instant(int year)
    {
        var (_, fall) = SundaysOf(year);

        var before = UsPacificTime.FromLocal(fall.AddHours(1).AddSeconds(-1));      // 00:59:59 PDT
        Assert.Equal(UsPacificLocalKind.Daylight, before.Kind);
        Assert.Equal(Pdt, before.Instant!.Value.Offset);
        Assert.False(before.NeedsWarning);
        Assert.Null(before.Warning);

        foreach (var repeated in new[] { fall.AddHours(1), fall.AddHours(1.5), fall.AddHours(2).AddSeconds(-1) })
        {
            var r = UsPacificTime.FromLocal(repeated);
            Assert.Equal(UsPacificLocalKind.Ambiguous, r.Kind);
            Assert.True(r.IsResolved);
            Assert.True(r.NeedsWarning);
            Assert.Equal(Pdt, r.Instant!.Value.Offset);                                // the EARLIER of the two instants
            Assert.Equal(repeated.AddHours(7), r.Instant.Value.UtcDateTime);
            Assert.Contains("fall-back hour", r.Warning);
            Assert.Contains("earlier (PDT)", r.Warning);
        }

        var after = UsPacificTime.FromLocal(fall.AddHours(2));                      // 02:00 PST
        Assert.Equal(UsPacificLocalKind.Standard, after.Kind);
        Assert.Equal(Pst, after.Instant!.Value.Offset);
        Assert.Equal(fall.AddHours(10), after.Instant.Value.UtcDateTime);
        Assert.Equal(Pst, UsPacificTime.FromLocal(fall.AddDays(1).AddHours(12)).Instant!.Value.Offset);
    }

    [Fact]
    public void The_ambiguous_hour_is_exactly_one_hour_earlier_than_its_PST_twin()
    {
        // 2026-11-01 01:30 happened at 08:30 UTC (PDT) and again at 09:30 UTC (PST); the table takes 08:30.
        var r = UsPacificTime.FromLocal(new DateTime(2026, 11, 1, 1, 30, 0));
        Assert.Equal(Utc(2026, 11, 1, 8, 30), r.Instant!.Value.UtcDateTime);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 1, 30, 0, Pst).UtcDateTime - TimeSpan.FromHours(1), r.Instant.Value.UtcDateTime);
    }

    [Theory]
    [InlineData("2007-03-11 01:59:59")]
    [InlineData("2007-01-15 12:00:00")]
    [InlineData("2006-07-04 12:00:00")]
    [InlineData("2000-01-01 00:00:00")]
    [InlineData("0001-01-01 00:00:00")]
    public void A_stamp_before_the_rule_table_is_refused_never_thrown(string local)
    {
        var r = UsPacificTime.FromLocal(DateTime.Parse(local));
        Assert.Equal(UsPacificLocalKind.OutOfRange, r.Kind);
        Assert.Null(r.Instant);
        Assert.Null(r.Central);
        Assert.True(r.NeedsWarning);
        Assert.Contains("before 2007-03-11 02:00", r.Warning);
        Assert.Contains("refused", r.Warning);
    }

    [Fact]
    public void The_first_reading_the_table_knows_is_the_2007_gap_which_is_itself_refused_as_nonexistent()
    {
        Assert.Equal(UsPacificLocalKind.Nonexistent, UsPacificTime.FromLocal(UsPacificTime.RuleTableStart).Kind);
        Assert.Equal(UsPacificLocalKind.Daylight, UsPacificTime.FromLocal(UsPacificTime.RuleTableStart.AddHours(1)).Kind);
    }

    [Fact]
    public void The_input_Kind_is_ignored_and_the_reading_is_kept_unspecified()
    {
        var wall = new DateTime(2026, 6, 1, 20, 17, 0);
        foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Utc, DateTimeKind.Local })
        {
            var r = UsPacificTime.FromLocal(DateTime.SpecifyKind(wall, kind));
            Assert.Equal(DateTimeKind.Unspecified, r.Local.Kind);
            Assert.Equal(wall, r.Local);
            AssertExact(new DateTimeOffset(wall, Pdt), r.Instant);
        }
    }

    [Fact]
    public void A_plain_reading_has_no_warning()
    {
        foreach (var local in new[] { new DateTime(2026, 1, 15, 8, 0, 0), new DateTime(2026, 7, 15, 8, 0, 0) })
        {
            var r = UsPacificTime.FromLocal(local);
            Assert.False(r.NeedsWarning);
            Assert.Null(r.Warning);
            Assert.True(r.IsResolved);
        }
    }

    // ---- UTC -> Pacific: exact, no gap, no overlap ------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Years))]
    public void OffsetAtUtc_switches_at_10_00_UTC_in_March_and_09_00_UTC_in_November(int year)
    {
        var (spring, fall) = SundaysOf(year);
        var springUtc = DateTime.SpecifyKind(spring.AddHours(10), DateTimeKind.Utc);
        var fallUtc = DateTime.SpecifyKind(fall.AddHours(9), DateTimeKind.Utc);

        if (year > 2007)
            Assert.Equal(Pst, UsPacificTime.OffsetAtUtc(springUtc.AddSeconds(-1)));
        Assert.Equal(Pdt, UsPacificTime.OffsetAtUtc(springUtc));
        Assert.Equal(Pdt, UsPacificTime.OffsetAtUtc(fallUtc.AddSeconds(-1)));
        Assert.Equal(Pst, UsPacificTime.OffsetAtUtc(fallUtc));

        // FromUtc gives the wall clock: 01:59:59 PST -> 03:00 PDT; 01:59:59 PDT -> 01:00 PST.
        AssertExact(new DateTimeOffset(spring.AddHours(3), Pdt), UsPacificTime.FromUtc(springUtc));
        AssertExact(new DateTimeOffset(fall.AddHours(1).AddSeconds(59 * 60 + 59), Pdt), UsPacificTime.FromUtc(fallUtc.AddSeconds(-1)));
        AssertExact(new DateTimeOffset(fall.AddHours(1), Pst), UsPacificTime.FromUtc(fallUtc));
    }

    [Fact]
    public void Before_the_rule_table_the_UTC_direction_throws()
    {
        var first = UsPacificTime.RuleTableStartUtc;
        Assert.Equal(Pdt, UsPacificTime.OffsetAtUtc(first));
        Assert.Throws<ArgumentOutOfRangeException>(() => UsPacificTime.OffsetAtUtc(first.AddSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => UsPacificTime.FromUtc(Utc(2006, 12, 1, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => UsPacificTime.DateOf(Utc(2007, 1, 1, 0)));
    }

    [Fact]
    public void An_unspecified_Kind_is_read_as_UTC()
    {
        var utc = Utc(2026, 12, 17, 5, 3, 54);
        var unspecified = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);
        Assert.Equal(UsPacificTime.FromUtc(utc), UsPacificTime.FromUtc(unspecified));
        Assert.Equal(UsPacificTime.OffsetAtUtc(utc), UsPacificTime.OffsetAtUtc(unspecified));
        AssertExact(new DateTimeOffset(2026, 12, 16, 21, 3, 54, Pst), UsPacificTime.FromUtc(utc));
    }

    [Theory]
    [InlineData("2026-12-17T05:03:54Z", "2026-12-16")]   // 21:03 PT on 12/16 (the §13a verification GETs)
    [InlineData("2026-12-17T07:59:59Z", "2026-12-16")]
    [InlineData("2026-12-17T08:00:00Z", "2026-12-17")]   // PST midnight
    [InlineData("2026-07-01T06:59:59Z", "2026-06-30")]
    [InlineData("2026-07-01T07:00:00Z", "2026-07-01")]   // PDT midnight
    [InlineData("2026-03-08T07:59:59Z", "2026-03-07")]
    [InlineData("2026-03-08T08:00:00Z", "2026-03-08")]   // midnight before the spring gap is still PST
    [InlineData("2026-11-01T06:59:59Z", "2026-10-31")]
    [InlineData("2026-11-01T07:00:00Z", "2026-11-01")]   // midnight before fall-back is still PDT
    public void DateOf_is_the_Pacific_calendar_date_of_an_instant(string instant, string expected)
    {
        var o = DateTimeOffset.Parse(instant, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(DateTime.Parse(expected), UsPacificTime.DateOf(o.UtcDateTime));
        Assert.Equal(DateTime.Parse(expected), UsPacificTime.DateOf(o));
        Assert.Equal(DateTime.Parse(expected), UsPacificTime.DateOf(o.ToOffset(TimeSpan.FromHours(5))));   // any offset, same instant
        Assert.Equal(UsPacificTime.FromUtc(o.UtcDateTime), UsPacificTime.FromInstant(o));
    }

    // ---- cross-check against Windows' "Pacific Standard Time" where it applies -------------------------------

    [Fact]
    public void Every_UTC_hour_2007_to_2027_agrees_with_the_Windows_Pacific_zone()
    {
        var zone = WindowsPacific();
        var disagreements = new List<string>();
        for (var u = UsPacificTime.RuleTableStartUtc; u < Utc(2028, 1, 1, 0); u = u.AddHours(1))
        {
            var expected = zone.GetUtcOffset(u);
            if (UsPacificTime.OffsetAtUtc(u) != expected) disagreements.Add($"{u:O}");
            if (disagreements.Count > 5) break;
        }

        Assert.Empty(disagreements);
    }

    [Fact]
    public void Every_local_half_hour_2007_to_2027_agrees_with_the_Windows_Pacific_zone()
    {
        var zone = WindowsPacific();
        var problems = new List<string>();
        var counts = new Dictionary<UsPacificLocalKind, int>();

        for (var l = UsPacificTime.RuleTableStart; l < new DateTime(2028, 1, 1); l = l.AddMinutes(30))
        {
            var r = UsPacificTime.FromLocal(l);
            counts[r.Kind] = counts.GetValueOrDefault(r.Kind) + 1;

            if (zone.IsInvalidTime(l))
            {
                if (r.Kind != UsPacificLocalKind.Nonexistent) problems.Add($"{l:yyyy-MM-dd HH:mm} invalid in Windows, {r.Kind} here");
            }
            else if (zone.IsAmbiguousTime(l))
            {
                var earlier = zone.GetAmbiguousTimeOffsets(l).Max();   // -07:00: the earlier instant
                if (r.Kind != UsPacificLocalKind.Ambiguous || r.Instant!.Value.Offset != earlier)
                    problems.Add($"{l:yyyy-MM-dd HH:mm} ambiguous in Windows, {r.Kind} {r.Instant?.Offset} here");
            }
            else if (r.Instant?.Offset != zone.GetUtcOffset(l) || r.NeedsWarning)
                problems.Add($"{l:yyyy-MM-dd HH:mm} Windows {zone.GetUtcOffset(l)}, here {r.Kind} {r.Instant?.Offset}");

            if (problems.Count > 5) break;
        }

        Assert.Empty(problems);
        Assert.Equal(21 * 2, counts[UsPacificLocalKind.Nonexistent]);   // 02:00 and 02:30, once a year
        Assert.Equal(21 * 2, counts[UsPacificLocalKind.Ambiguous]);     // 01:00 and 01:30, once a year
        Assert.False(counts.ContainsKey(UsPacificLocalKind.OutOfRange));
    }

    [Fact]
    public void Local_and_UTC_directions_round_trip_away_from_the_transitions()
    {
        for (var u = Utc(2025, 1, 1, 0, 7); u < Utc(2028, 1, 1, 0); u = u.AddMinutes(97))
        {
            var wall = UsPacificTime.FromUtc(u);
            var back = UsPacificTime.FromLocal(wall.DateTime);
            if (back.Kind is UsPacificLocalKind.Ambiguous)
            {
                // The second pass of the fall-back hour maps back to the earlier instant: one hour early, by design.
                Assert.True(back.Instant!.Value.UtcDateTime == u || back.Instant.Value.UtcDateTime == u.AddHours(-1), $"{u:O}");
                continue;
            }

            Assert.True(back.IsResolved, $"{u:O}");
            Assert.Equal(u, back.Instant!.Value.UtcDateTime);
            Assert.Equal(wall.Offset, back.Instant.Value.Offset);
        }
    }

    // ---- to Central: the design's vectors and the DST nights ---------------------------------------------------

    [Fact]
    public void The_design_vectors_convert_to_Central()
    {
        // §3.1: "11/01/2026 08:20 PM PCT" -> PST -> 2026-11-01 22:20 -06:00.
        var winter = UsPacificTime.FromLocal(new DateTime(2026, 11, 1, 20, 20, 0));
        Assert.Equal(UsPacificLocalKind.Standard, winter.Kind);
        AssertExact(new DateTimeOffset(2026, 11, 1, 22, 20, 0, TimeSpan.FromHours(-6)), winter.Central);
        Assert.Equal(TimeSpan.FromHours(-6), winter.Central!.Value.Offset);

        // §3.1: "06/01/2026 08:17 PM PCT" -> PDT -> 2026-06-01 22:17 -05:00.
        var summer = UsPacificTime.FromLocal(new DateTime(2026, 6, 1, 20, 17, 0));
        Assert.Equal(UsPacificLocalKind.Daylight, summer.Kind);
        AssertExact(new DateTimeOffset(2026, 6, 1, 22, 17, 0, TimeSpan.FromHours(-5)), summer.Central);
        Assert.Equal(TimeSpan.FromHours(-5), summer.Central!.Value.Offset);

        Assert.Equal(CentralTime.ToCentral(summer.Instant!.Value), summer.Central);
    }

    [Fact]
    public void On_the_DST_nights_Central_is_not_Pacific_plus_two_hours()
    {
        // Spring 2026: Central jumped at 08:00 UTC, Pacific at 10:00 UTC. 01:30 PST = 09:30 UTC = 04:30 CDT: 3 h apart.
        var spring = UsPacificTime.FromLocal(new DateTime(2026, 3, 8, 1, 30, 0)).Central!.Value;
        AssertExact(new DateTimeOffset(2026, 3, 8, 4, 30, 0, TimeSpan.FromHours(-5)), spring);

        // Fall 2026: Central fell back at 07:00 UTC, Pacific at 09:00 UTC. 01:30 PDT (the earlier) = 08:30 UTC = 02:30 CST: 1 h apart.
        var fall = UsPacificTime.FromLocal(new DateTime(2026, 11, 1, 1, 30, 0)).Central!.Value;
        AssertExact(new DateTimeOffset(2026, 11, 1, 2, 30, 0, TimeSpan.FromHours(-6)), fall);

        // Any ordinary hour: 2 h apart.
        var plain = UsPacificTime.FromLocal(new DateTime(2026, 12, 16, 20, 19, 0)).Central!.Value;
        AssertExact(new DateTimeOffset(2026, 12, 16, 22, 19, 0, TimeSpan.FromHours(-6)), plain);
    }

    [Fact]
    public void A_refused_reading_has_no_Central_instant()
    {
        Assert.Null(UsPacificTime.FromLocal(new DateTime(2026, 3, 8, 2, 30, 0)).Central);
        Assert.Null(UsPacificTime.FromLocal(new DateTime(2005, 3, 8, 2, 30, 0)).Central);
    }
}
