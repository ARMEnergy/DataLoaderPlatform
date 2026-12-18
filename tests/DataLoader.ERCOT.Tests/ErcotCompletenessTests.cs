using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>§5.9 with the DST-day fixtures 2025-11-02, 2026-03-08, 2026-11-01 (§12 "completeness").</summary>
public class ErcotCompletenessTests
{
    internal static List<AslRow> AslDay(DateTime d) =>
        ErcotTime.DayLabels(d, 3, true).Select(l => new AslRow(d, l.HourEnding, l.Repeat, new decimal?[] { 1, 2, 3, 4, 10 }, 'D', null)).ToList();

    [Theory]
    [InlineData("2026-12-14", 24)]
    [InlineData("2026-03-08", 23)]
    [InlineData("2025-11-02", 25)]
    [InlineData("2026-11-01", 25)]
    public void Asl_ExactlySlotsRows(string day, int slots)
    {
        var d = DateTime.Parse(day);
        var rows = AslDay(d);
        Assert.Equal(slots, rows.Count);
        Assert.True(ErcotCompleteness.Asl(d, rows).Complete);
        Assert.False(ErcotCompleteness.Asl(d, rows.Skip(1).ToList()).Complete);
    }

    [Fact]
    public void Asl_FallBackWithoutTheSecondHe02_IsIncomplete()
    {
        var d = new DateTime(2024, 11, 3);
        var check = ErcotCompleteness.Asl(d, AslDay(d).Where(r => !r.Dst).ToList());
        Assert.False(check.Complete);
        Assert.Contains("HE 02 Y", check.Reason);
    }

    /// <summary>A full LF posting: every model × every slot of D..D+7.</summary>
    internal static List<ForecastRow> LfPosting(ErcotReport r, DateTime posted, bool flag = false, char source = 'D', long? doc = null)
    {
        var spec = r.Forecast!;
        var models = spec.ExpectedModels == 8 ? new[] { "A3", "A6", "E", "E1", "E2", "E3", "M", "X" } : new[] { "E", "E1", "E2", "E3" };
        var rows = new List<ForecastRow>();
        for (var d = posted.Date; d <= posted.Date.AddDays(7); d = d.AddDays(1))
            foreach (var l in ErcotTime.DayLabels(d, r.SpringAbsentHour, spec.FallBackRepeat))
                foreach (var m in models)
                    rows.Add(new ForecastRow(posted, flag, d, l.HourEnding, l.Repeat, m, Enumerable.Repeat<decimal?>(1m, spec.Values.Count).ToArray(),
                        spec.HasInUseFlag ? m == "X" : null, source, doc));
        return rows;
    }

    [Theory]
    [InlineData("lf-weather-zone", "2026-12-15T10:30:00", 1536)]
    [InlineData("lf-study-area", "2026-12-15T10:30:00", 768)]
    [InlineData("lf-weather-zone", "2026-10-31T12:30:00", 1544)]
    [InlineData("lf-study-area", "2026-10-31T12:30:00", 768)]
    [InlineData("lf-weather-zone", "2026-03-04T10:30:00", 1528)]
    [InlineData("lf-study-area", "2026-03-04T10:30:00", 764)]
    public void LoadForecast_RowsPerPosting(string report, string posted, int expected)
    {
        var r = ErcotReports.Find(report)!;
        var p = DateTime.Parse(posted);
        var rows = LfPosting(r, p);
        Assert.Equal(expected, rows.Count);
        var check = ErcotCompleteness.ForecastPosting(r, p, false, rows);
        Assert.True(check.Complete, check.Reason);
        Assert.False(ErcotCompleteness.ForecastPosting(r, p, false, rows.Skip(1).ToList()).Complete);
    }

    [Fact]
    public void Lfwz_ExactlyOneInUseModel_AndTheModelCount()
    {
        var r = ErcotReports.LfWeatherZone;
        var p = new DateTime(2026, 12, 15, 10, 30, 0);
        var rows = LfPosting(r, p);
        Assert.False(ErcotCompleteness.ForecastPosting(r, p, false, rows.Select(x => x with { InUseFlag = false }).ToList()).Complete);
        Assert.False(ErcotCompleteness.ForecastPosting(r, p, false, rows.Where(x => x.Model != "M").ToList()).Complete);
    }

    /// <summary>
    /// The in-use model is chosen per delivery DAY: the real 2026-12-16 00:30 posting used X on 12-16..18 and
    /// 12-21..23 and M on 12-19..20 (Mako). One posting, two in-use models, every slot with exactly one: complete.
    /// The first live run failed 16 such postings under the old per-posting rule.
    /// </summary>
    [Fact]
    public void Lfwz_TheInUseModelMayChangeByDeliveryDay_ButEachSlotHasExactlyOne()
    {
        var r = ErcotReports.LfWeatherZone;
        var p = new DateTime(2026, 12, 16, 0, 30, 0);
        var mDays = new[] { new DateTime(2026, 12, 19), new DateTime(2026, 12, 20) };
        var rows = LfPosting(r, p)
            .Select(x => x with { InUseFlag = mDays.Contains(x.DeliveryDate) ? x.Model == "M" : x.Model == "X" })
            .ToList();

        var ok = ErcotCompleteness.ForecastPosting(r, p, false, rows);
        Assert.True(ok.Complete, ok.Reason);

        // A slot with two in-use models, or none, is still incomplete.
        var twoInOneSlot = rows.Select(x => x.DeliveryDate == mDays[0] && x.HourEnding == 5 && x.Model == "X" ? x with { InUseFlag = true } : x).ToList();
        var two = ErcotCompleteness.ForecastPosting(r, p, false, twoInOneSlot);
        Assert.False(two.Complete);
        Assert.Contains("exactly one inUseFlag", two.Reason);

        var noneInOneSlot = rows.Select(x => x.DeliveryDate == mDays[0] && x.HourEnding == 5 && x.Model == "M" ? x with { InUseFlag = false } : x).ToList();
        Assert.False(ErcotCompleteness.ForecastPosting(r, p, false, noneInOneSlot).Complete);
    }

    /// <summary>A rolling WPP/solar posting of <paramref name="count"/> labels from (D−2, HE h+1) in the product's sequence.</summary>
    internal static List<ForecastRow> Rolling(ErcotReport r, DateTime posted, bool flag, int count, char source = 'D', long? doc = null)
    {
        var rows = new List<ForecastRow>();
        var day = posted.Date.AddDays(-2);
        var he = posted.Hour + 1;
        var labels = new List<HourLabel>();
        for (var d = day; labels.Count < count + 30; d = d.AddDays(1))
            labels.AddRange(ErcotTime.DayLabels(d, r.SpringAbsentHour, true));
        var start = labels.FindIndex(l => l.Date == day && l.HourEnding >= he);
        if (ErcotTime.IsFallBack(day) && he == 2 && posted.Date == day.AddDays(2) && posted.Hour == 1)
            start = labels.FindIndex(l => l.Date == day && l.HourEnding == 2 && l.Repeat);
        foreach (var l in labels.Skip(start).Take(count))
            rows.Add(new ForecastRow(posted, flag, l.Date, l.HourEnding, l.Repeat, null,
                Enumerable.Repeat<decimal?>(1m, r.Forecast!.Values.Count).ToArray(), null, source, doc));
        return rows;
    }

    [Theory]
    // Ordinary postings: 216.
    [InlineData("wpp", "2026-12-15T10:55:12", false, 216)]
    [InlineData("solar", "2026-12-15T10:55:16", false, 216)]
    // Spring-forward 2026-03-08: 215 while the 216 positions from (D-2, HE h+1) hold the product's absent label.
    [InlineData("wpp", "2026-03-08T00:55:00", false, 215)]
    [InlineData("wpp", "2026-03-10T01:55:00", false, 215)]
    [InlineData("wpp", "2026-03-10T02:55:00", false, 215)]
    [InlineData("wpp", "2026-03-10T03:55:00", false, 216)]
    [InlineData("solar", "2026-03-10T00:55:00", false, 215)]
    [InlineData("solar", "2026-03-10T01:55:00", false, 215)]
    [InlineData("solar", "2026-03-10T02:55:00", false, 216)]
    [InlineData("wpp", "2026-03-01T02:55:00", false, 216)]
    [InlineData("wpp", "2026-03-01T03:55:00", false, 215)]
    // Fall-back 2026-11-01 (and 2025-11-02): 217 only for F 01:55 CST .. F+2 00:55.
    [InlineData("wpp", "2026-11-01T01:55:11", false, 216)]
    [InlineData("wpp", "2026-11-01T01:55:17", true, 217)]
    [InlineData("solar", "2026-11-01T02:55:00", false, 217)]
    [InlineData("wpp", "2026-11-03T00:55:00", false, 217)]
    [InlineData("wpp", "2026-11-03T01:55:00", false, 216)]
    [InlineData("solar", "2026-10-31T10:55:00", false, 216)]
    [InlineData("wpp", "2025-11-02T01:55:11", true, 217)]
    [InlineData("wpp", "2025-11-02T01:55:11", false, 216)]
    public void WppSolar_The215_216_217Bands(string report, string posted, bool flag, int expected)
    {
        var r = ErcotReports.Find(report)!;
        var p = DateTime.Parse(posted);
        Assert.Equal(expected, ErcotCompleteness.RollingExpected(r, p, flag));

        var rows = Rolling(r, p, flag, expected);
        var check = ErcotCompleteness.ForecastPosting(r, p, flag, rows);
        Assert.True(check.Complete, check.Reason);
        Assert.False(ErcotCompleteness.ForecastPosting(r, p, flag, rows.Take(expected - 1).ToList()).Complete);
    }

    [Fact]
    public void WppSolar_AHoleInTheRangeIsIncomplete()
    {
        // e.g. WPP 2026-03-10 21:55 served 187 rows at the source (§13a item 6).
        var r = ErcotReports.Wpp;
        var p = new DateTime(2026, 12, 15, 10, 55, 12);
        var rows = Rolling(r, p, false, 217);
        rows.RemoveAt(100);
        var check = ErcotCompleteness.ForecastPosting(r, p, false, rows);
        Assert.False(check.Complete);
        Assert.Contains("hole", check.Reason);
    }

    [Fact]
    public void WppSolar_HE2YIsMandatory_WhenTheRangeCoversTheFallBackRepeat()
    {
        // B6: a 216 posting whose forward part covers F must hold 2 Y and end one label earlier (real 2025 data).
        var r = ErcotReports.Wpp;
        var p = new DateTime(2025, 10, 31, 10, 55, 0);
        var rows = Rolling(r, p, false, 216);
        Assert.True(ErcotCompleteness.ForecastPosting(r, p, false, rows).Complete);
        Assert.Contains(rows, x => x.Dst);

        // The same count WITHOUT 2 Y (extended by one label at the end instead) is refused.
        var without = rows.Where(x => !x.Dst).ToList();
        var last = without[^1];
        without.Add(last with { HourEnding = last.HourEnding == 24 ? 1 : last.HourEnding + 1, DeliveryDate = last.HourEnding == 24 ? last.DeliveryDate.AddDays(1) : last.DeliveryDate });
        Assert.Equal(216, without.Count);
        Assert.False(ErcotCompleteness.ForecastPosting(r, p, false, without).Complete);
    }

    private static ErcotEnvelope RealEnvelope(string gz)
    {
        using var input = new System.IO.Compression.GZipStream(new MemoryStream(RepoPaths.FixtureBytes(gz)), System.IO.Compression.CompressionMode.Decompress);
        using var ms = new MemoryStream();
        input.CopyTo(ms);
        return ErcotEnvelope.Open(ms.ToArray());
    }

    [Fact]
    public void RealData_SpringForward2026_TwoWppPostingsOf215_InTheExactSequence()
    {
        // Cut from scratchpad/probes/ERCOT/api/wpp_spring_2026.json (postings 2026-03-08 01:55:35 and 03:55:32).
        var r = ErcotReports.Wpp;
        var (postings, discarded) = ErcotUnitReader.ReadForecastApi(RealEnvelope("api/wpp_spring_2026_two_postings.json.gz"), r,
            new DateTime(2026, 3, 8), new DateTime(2026, 3, 8, 4, 59, 59), "t");
        Assert.Equal(0, discarded);
        Assert.Equal(2, postings.Count);
        foreach (var posting in postings.Values)
        {
            Assert.Equal(215, posting.Rows.Count);
            Assert.Equal(215, ErcotCompleteness.RollingExpected(r, posting.PostedWall, false));
            var check = ErcotCompleteness.ForecastPosting(r, posting.PostedWall, false, posting.Rows);
            Assert.True(check.Complete, $"{posting}: {check.Reason}");
            Assert.DoesNotContain(posting.Rows, x => x.DeliveryDate == new DateTime(2026, 3, 8) && x.HourEnding == 3);
        }

        // The same rows judged as SOLAR (absent label HE 2) are refused: the products label the day differently.
        var any = postings.Values.First();
        Assert.False(ErcotCompleteness.ForecastPosting(ErcotReports.Solar, any.PostedWall, false, any.Rows).Complete);
    }

    [Fact]
    public void RealData_FallBack2025_216And217Shapes_AndTheSharedHour()
    {
        // Cut from scratchpad/probes/ERCOT/api/wpp_fallback_2025.json (postings 00:55:11, 01:55:11 (both), 02:55:11).
        var r = ErcotReports.Wpp;
        var env = RealEnvelope("api/wpp_fallback_2025_three_times.json.gz");
        var (postings, discarded) = ErcotUnitReader.ReadForecastApi(env, r, new DateTime(2025, 11, 2), new DateTime(2025, 11, 2, 3, 59, 59), "t");

        // The data endpoint's 01:55:11 rows (both postings, 433) are discarded; only the archive pair loads them.
        Assert.Equal(433, discarded);
        var p0055 = postings[new DateTime(2025, 11, 2, 0, 55, 11)];
        var p0255 = postings[new DateTime(2025, 11, 2, 2, 55, 11)];
        Assert.Equal(216, p0055.Rows.Count);
        Assert.Equal(217, p0255.Rows.Count);
        Assert.True(ErcotCompleteness.ForecastPosting(r, p0055.PostedWall, false, p0055.Rows).Complete);
        Assert.True(ErcotCompleteness.ForecastPosting(r, p0255.PostedWall, false, p0255.Rows).Complete);
        Assert.Contains(p0055.Rows, x => x.DeliveryDate == new DateTime(2025, 11, 2) && x.HourEnding == 2 && x.Dst);
        Assert.Equal(new HourLabel(new DateTime(2025, 11, 8), 23, false), p0055.Rows.Select(x => x.Label).Max());

        // The shared 01:55:11 time holds exactly a 216-label CDT posting plus a 217-label CST one.
        var expected = ErcotCompleteness.RollingLabels(r, new DateTime(2025, 11, 2, 1, 55, 11), ErcotCompleteness.RollingExpected(r, new DateTime(2025, 11, 2, 1, 55, 11), false))
            .Concat(ErcotCompleteness.RollingLabels(r, new DateTime(2025, 11, 2, 1, 55, 11), ErcotCompleteness.RollingExpected(r, new DateTime(2025, 11, 2, 1, 55, 11), true)))
            .GroupBy(l => l).ToDictionary(g => g.Key, g => g.Count());
        var shared = SharedHourLabels(r);
        Assert.Equal(expected.OrderBy(kv => kv.Key).ToList(), shared.OrderBy(kv => kv.Key).ToList());
    }

    private static Dictionary<HourLabel, int> SharedHourLabels(ErcotReport r)
    {
        var env = RealEnvelope("api/wpp_fallback_2025_three_times.json.gz");
        var map = new ErcotRowMap(env.Fields);
        var batch = new List<ErcotCell[]>();
        var counts = new Dictionary<HourLabel, int>();
        while (env.ReadRows(1000, batch) > 0)
            foreach (var c in batch)
            {
                if (ErcotRowMap.Text(c, map["postedDatetime"]) != "2025-11-02T01:55:11") continue;
                var label = new HourLabel(ErcotValues.ParseApiDate(ErcotRowMap.Text(c, map["deliveryDate"]), "t"),
                    ErcotValues.ParseHourEnding(ErcotRowMap.Text(c, map["hourEnding"]), ErcotHourFormat.Integer, "t"), ErcotRowMap.Bool(c, map["DSTFlag"], "t"));
                counts[label] = counts.TryGetValue(label, out var n) ? n + 1 : 1;
            }

        return counts;
    }

    [Fact]
    public void Dam_RectangularDay_ProbeAndMedian()
    {
        var d = new DateTime(2026, 11, 1);
        var perPoint = Enumerable.Range(0, 1000).ToDictionary(i => i, _ => 25);
        Assert.True(ErcotCompleteness.DamDay(d, 25_000, 25_000, perPoint, 1000, 1010).Complete);
        Assert.False(ErcotCompleteness.DamDay(d, 25_000, 25_100, perPoint, 1000, 1010).Complete);
        Assert.False(ErcotCompleteness.DamDay(d, 25_000, null, perPoint, 1000, 1200).Complete);
        Assert.True(ErcotCompleteness.DamDay(d, 25_000, null, perPoint, 1000, null).Complete);
        Assert.False(ErcotCompleteness.DamDay(d, 0, null, new Dictionary<int, int>(), 0, null).Complete);

        var ragged = new Dictionary<int, int>(perPoint) { [5] = 24, [6] = 26 };
        Assert.False(ErcotCompleteness.DamDay(d, 25_000, null, ragged, 1000, null).Complete);
        Assert.False(ErcotCompleteness.DamDay(new DateTime(2026, 11, 2), 25_000, null, perPoint, 1000, null).Complete);
    }

    private static Dictionary<(DateTime, bool), int> ScedRuns(DateTime day, int everyMinutes = 5, int points = 1000)
    {
        var runs = new Dictionary<(DateTime, bool), int>();
        for (var t = day.AddSeconds(12); t < day.AddDays(1); t = t.AddMinutes(everyMinutes))
        {
            if (ErcotTime.IsGap(t)) continue;
            runs[(t, false)] = points;
            if (ErcotTime.IsRepeatHour(t)) runs[(t, true)] = points;
        }

        return runs;
    }

    [Theory]
    [InlineData("2026-12-15")]
    [InlineData("2026-03-08")]
    [InlineData("2026-11-01")]
    public void Sced_ACompleteDayPasses_OnDstDaysToo(string day)
    {
        var d = DateTime.Parse(day);
        var stats = ErcotCompleteness.ScedStats(d, ScedRuns(d));
        var check = ErcotCompleteness.ScedDay(stats, 15, Array.Empty<ErcotKnownVendorGap>(), out var known);
        Assert.True(check.Complete, check.Reason);
        Assert.Empty(known);
    }

    [Fact]
    public void Sced_AGapOver15Minutes_FailsUnlessListed()
    {
        var d = new DateTime(2026, 1, 8);
        var runs = ScedRuns(d).Where(kv => !(kv.Key.Item1.Hour == 10 && kv.Key.Item1.Minute is >= 0 and < 65)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var stats = ErcotCompleteness.ScedStats(d, runs);
        Assert.False(ErcotCompleteness.ScedDay(stats, 15, Array.Empty<ErcotKnownVendorGap>(), out _).Complete);

        // B4: the entry must match the gap's POSITION (the run before it, to the minute) and SIZE (within a minute).
        var listed = new ErcotKnownVendorGap { Report = "sced", Date = d, GapStart = new DateTime(2026, 1, 8, 9, 55, 0), MaxGapMinutes = 65m, Reason = "vendor" };
        var check = ErcotCompleteness.ScedDay(stats, 15, new[] { listed }, out var known);
        Assert.True(check.Complete, check.Reason);
        Assert.Single(known);

        var elsewhere = new ErcotKnownVendorGap { Report = "sced", Date = d, GapStart = new DateTime(2026, 1, 8, 14, 0, 0), MaxGapMinutes = 65m, Reason = "vendor" };
        Assert.False(ErcotCompleteness.ScedDay(stats, 15, new[] { elsewhere }, out _).Complete);
        var tooBig = new ErcotKnownVendorGap { Report = "sced", Date = d, GapStart = new DateTime(2026, 1, 8, 9, 55, 0), MaxGapMinutes = 120m, Reason = "vendor" };
        Assert.False(ErcotCompleteness.ScedDay(stats, 15, new[] { tooBig }, out _).Complete);

        // A second, unlisted gap the same day still fails.
        var twoGaps = runs.Where(kv => !(kv.Key.Item1.Hour == 15 && kv.Key.Item1.Minute < 30)).ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.False(ErcotCompleteness.ScedDay(ErcotCompleteness.ScedStats(d, twoGaps), 15, new[] { listed }, out _).Complete);
    }

    [Fact]
    public void Sced_PointCountWithinOnePercentOfTheModal()
    {
        var d = new DateTime(2026, 9, 2);
        var runs = ScedRuns(d, points: 1118);
        foreach (var k in runs.Keys.Where(k => k.Item1.Hour >= 14).ToList()) runs[k] = 1123;
        Assert.True(ErcotCompleteness.ScedDay(ErcotCompleteness.ScedStats(d, runs), 15, Array.Empty<ErcotKnownVendorGap>(), out _).Complete);
        runs[runs.Keys.First()] = 900;
        Assert.False(ErcotCompleteness.ScedDay(ErcotCompleteness.ScedStats(d, runs), 15, Array.Empty<ErcotKnownVendorGap>(), out _).Complete);
    }
}
