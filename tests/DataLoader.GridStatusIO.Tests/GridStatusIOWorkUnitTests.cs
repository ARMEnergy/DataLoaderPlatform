using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.GridStatusIO.Tests;

/// <summary>Work units for the four modes (docs/design/GridStatusIO.md §4.1), with "now" pinned.</summary>
public class GridStatusIOWorkUnitTests
{
    private static List<GridStatusIOWorkUnit> Units(
        string dataset, DateTime nowUtc, GridStatusIOSettings? settings = null,
        DateTime? from = null, DateTime? to = null)
    {
        // A backfill is driven by the loader's own settings, never the context window.
        settings ??= new GridStatusIOSettings();
        if (from is not null) settings.BackfillFrom = from;
        if (to is not null) settings.BackfillTo = to;
        var provider = new GridStatusIOWorkUnitProvider(
            GridStatusIODescriptors.Find(dataset)!, settings, new FixedClock(nowUtc), NullLogger.Instance);
        return provider.Build(TestContext.Run());
    }

    [Fact]
    public void TheHostsDefaultRunWindowIsIgnored()
    {
        // PlatformHost fills DateFrom/DateTo on EVERY run from Platform:DefaultDaysBackStart (90).
        // Honouring it made every scheduled run a 91-day backfill (2026-11-19, key exhausted).
        var provider = new GridStatusIOWorkUnitProvider(GridStatusIODescriptors.Find("pjm_load")!,
            new GridStatusIOSettings(), new FixedClock(Noon), NullLogger.Instance);
        var units = provider.Build(TestContext.Run(new DateTime(2026, 8, 21), new DateTime(2026, 11, 19)));
        Assert.Equal(new[] { "pjm_load;days=2026-11-09..2026-11-18;run=20261119" },
            units.Select(u => u.Key));
    }

    /// <summary>Only the units a backfill ADDS on top of the scheduled ones.</summary>
    private static List<GridStatusIOWorkUnit> Backfill(
        string dataset, DateTime nowUtc, GridStatusIOSettings? settings = null,
        DateTime? from = null, DateTime? to = null)
    {
        var scheduled = Units(dataset, nowUtc).Select(u => u.Key).ToHashSet();
        return Units(dataset, nowUtc, settings, from, to).Where(u => !scheduled.Contains(u.Key)).ToList();
    }

    [Fact]
    public void ABackfillWithFromAfterToFailsLoudly()
    {
        Assert.Throws<InvalidOperationException>(() =>
            Units("pjm_load", Noon, from: new DateTime(2026, 11, 5), to: new DateTime(2026, 11, 1)));
    }

    [Fact]
    public void ABackfillWithOnlyOneBoundFailsLoudly()
    {
        Assert.Throws<InvalidOperationException>(() => Units("pjm_load", Noon, from: new DateTime(2026, 11, 5)));
        Assert.Throws<InvalidOperationException>(() => Units("pjm_load", Noon, to: new DateTime(2026, 11, 5)));
    }

    [Fact]
    public void ABackfillAddsToTheScheduledUnitsAndNeverDuplicatesAKey()
    {
        // While the backfill env vars are set, the scheduled units must keep running — above
        // all the day-ahead slots, or a backfill run could lose a CAISO delivery day.
        var at1800 = Utc(2026, 11, 20, 0);
        var scheduled = Units("caiso_lmp_day_ahead_hourly", at1800).Select(u => u.Key).ToList();
        var withBackfill = Units("caiso_lmp_day_ahead_hourly", at1800,
            from: new DateTime(2026, 11, 1), to: new DateTime(2026, 11, 18)).Select(u => u.Key).ToList();
        Assert.Equal(scheduled, withBackfill.Take(scheduled.Count));
        Assert.True(withBackfill.Count > scheduled.Count);

        // Overlapping the correction pass: the shared hot span appears once.
        var overlap = Units("pjm_load", Noon, from: new DateTime(2026, 11, 8), to: new DateTime(2026, 11, 18));
        Assert.Equal(overlap.Count, overlap.Select(u => u.Key).Distinct().Count());
        Assert.Single(overlap, u => u.Key == "pjm_load;days=2026-11-09..2026-11-18;run=20261119");
    }

    [Fact]
    public void SettledCorrectionDaysKeepStableKeysWhenDaysBackExceedsSettledAfterDays()
    {
        // DaysBack 30 / SettledAfterDays 10: the 21 settled days are one-day units with stable
        // keys, so the next day's run re-reads only the ONE day that newly settled.
        var s = new GridStatusIOSettings { DaysBack = 30, SettledAfterDays = 10 };
        var d1 = Units("pjm_load", Noon, s).Where(u => !u.IsHot).Select(u => u.Key).ToHashSet();
        var d2 = Units("pjm_load", Noon.AddDays(1), s).Where(u => !u.IsHot).Select(u => u.Key).ToHashSet();
        Assert.Equal(21, d1.Count);
        Assert.Equal(new[] { "pjm_load;day=2026-11-10" }, d2.Except(d1));
    }

    private static DateTime Utc(int y, int m, int d, int h = 0, int min = 0) => new(y, m, d, h, min, 0, DateTimeKind.Utc);

    // 2026-11-19 18:00 UTC = 12:00 CST.
    private static readonly DateTime Noon = Utc(2026, 11, 19, 18);

    // ------------------------------------------------------------------ DailyIntervals

    [Fact]
    public void DailyIntervalsReadTheWholeCorrectionWindowAsOneHotUnit()
    {
        // Defaults DaysBack 10 / SettledAfterDays 11: 2026-11-09 .. 2026-11-18, every day hot,
        // so the window is ONE request whose key carries the run date (re-read once a day).
        var unit = Assert.Single(Units("spp_fuel_mix_detailed", Noon));

        Assert.Equal("spp_fuel_mix_detailed;days=2026-11-09..2026-11-18;run=20261119", unit.Key);
        Assert.True(unit.IsHot);
        // Central days in CST are [06:00Z, next 06:00Z): 11-09 06Z .. 11-19 06Z.
        Assert.Equal(Utc(2026, 11, 9, 6), unit.StartUtc);
        Assert.Equal(Utc(2026, 11, 19, 6), unit.EndUtc);
        Assert.Equal(new DateTime(2026, 11, 19), unit.ReportDay);
    }

    [Fact]
    public void EveryDayIsStillReadTenTimes()
    {
        // The request saving must not change the correction horizon: across 20 consecutive
        // daily runs, each day in the middle is covered by exactly 10 of them (D+1 … D+10).
        var reads = new Dictionary<DateTime, int>();
        for (var d = 0; d < 20; d++)
            foreach (var u in Units("pjm_load", Noon.AddDays(d)))
                for (var t = u.StartUtc; t < u.EndUtc; t = t.AddHours(1))
                    if (GridStatusIOTime.ToCentral(t).Hour == 12)
                    {
                        var day = GridStatusIOTime.CentralDate(t);
                        reads[day] = reads.GetValueOrDefault(day) + 1;
                    }

        Assert.Equal(10, reads[new DateTime(2026, 11, 19)]);
        Assert.Equal(10, reads[new DateTime(2026, 11, 25)]);
    }

    [Fact]
    public void DailyIntervalsUseTheCentralDateNotTheUtcDate()
    {
        // 2026-11-20 04:30 UTC is still 2026-11-19 22:30 Central.
        var units = Units("pjm_load", Utc(2026, 11, 20, 4, 30));
        Assert.Equal("pjm_load;days=2026-11-09..2026-11-18;run=20261119", units[^1].Key);
    }

    [Fact]
    public void AesoDatasetsStayHotForTwelveDaysAndTheSettingCanOnlyWiden()
    {
        // Floors 12/13: 12 days, all hot, one request.
        var unit = Assert.Single(Units("aeso_fuel_mix", Noon));
        Assert.Equal("aeso_fuel_mix;days=2026-11-07..2026-11-18;run=20261119", unit.Key);
        Assert.True(unit.IsHot);

        // A smaller global setting cannot narrow the descriptor's floor...
        var narrowed = Units("aeso_fuel_mix", Noon, new GridStatusIOSettings { DaysBack = 0, SettledAfterDays = 0 });
        Assert.Equal(unit.Key, Assert.Single(narrowed).Key);
        // ...but a larger one widens it.
        var wide = Assert.Single(Units("aeso_fuel_mix", Noon, new GridStatusIOSettings { DaysBack = 15, SettledAfterDays = 16 }));
        Assert.Equal("aeso_fuel_mix;days=2026-11-04..2026-11-18;run=20261119", wide.Key);
    }

    [Theory]
    [InlineData(2026, 3, 8, 23)]   // spring forward
    [InlineData(2026, 11, 1, 25)]  // fall back
    [InlineData(2026, 11, 2, 24)]  // ordinary
    public void CentralDayWindowsAreDstCorrect(int y, int m, int d, int hours)
    {
        var day = new DateTime(y, m, d);
        var units = Backfill("pjm_load", Noon, from: day, to: day);

        var unit = Assert.Single(units);
        Assert.Equal(hours, (unit.EndUtc - unit.StartUtc).TotalHours);
        Assert.Equal(GridStatusIOTime.CentralMidnightUtc(day), unit.StartUtc);
    }

    [Fact]
    public void SpringForwardAndFallBackDayBoundsAreTheExactUtcInstants()
    {
        var spring = Assert.Single(Backfill("pjm_load", Noon, from: new DateTime(2026, 3, 8), to: new DateTime(2026, 3, 8)));
        Assert.Equal(Utc(2026, 3, 8, 6), spring.StartUtc);   // CST midnight
        Assert.Equal(Utc(2026, 3, 9, 5), spring.EndUtc);     // CDT midnight

        var fall = Assert.Single(Backfill("pjm_load", Noon, from: new DateTime(2026, 11, 1), to: new DateTime(2026, 11, 1)));
        Assert.Equal(Utc(2026, 11, 1, 5), fall.StartUtc);    // CDT midnight
        Assert.Equal(Utc(2026, 11, 2, 6), fall.EndUtc);      // CST midnight
    }

    [Fact]
    public void ARunWindowIsCutIntoChunksOfBackfillChunkDays()
    {
        // 25 settled days -> 10 + 10 + 5, stable keys, contiguous, no gap or overlap.
        var units = Backfill("pjm_load", Noon, from: new DateTime(2026, 9, 1), to: new DateTime(2026, 9, 25));
        Assert.Equal(
            new[]
            {
                "pjm_load;days=2026-09-01..2026-09-10",
                "pjm_load;days=2026-09-11..2026-09-20",
                "pjm_load;days=2026-09-21..2026-09-25",
            },
            units.Select(u => u.Key));
        for (var i = 1; i < units.Count; i++) Assert.Equal(units[i - 1].EndUtc, units[i].StartUtc);
        Assert.Equal(GridStatusIOTime.CentralMidnightUtc(new DateTime(2026, 9, 26)), units[^1].EndUtc);
        Assert.All(units, u => Assert.False(u.IsHot));

        var oneDay = Backfill("pjm_load", Noon, new GridStatusIOSettings { BackfillChunkDays = 1 },
            new DateTime(2026, 9, 1), new DateTime(2026, 9, 3));
        Assert.Equal(new[] { "pjm_load;day=2026-09-01", "pjm_load;day=2026-09-02", "pjm_load;day=2026-09-03" },
            oneDay.Select(u => u.Key));
    }

    [Fact]
    public void ARunWindowBypassesTheEarliestHourGateForIntervalModes()
    {
        var early = Utc(2026, 11, 19, 9); // 03:00 CST
        Assert.Empty(Units("pjm_load", early));
        Assert.Single(Backfill("pjm_load", early, from: new DateTime(2026, 10, 1), to: new DateTime(2026, 10, 1)));
    }

    // -------------------------------------------------------------------- EmptyFails

    [Fact]
    public void EveryProviderBuiltUnitDecidesItsEmptyRuleExplicitly()
    {
        var now = Utc(2026, 11, 19, 23);   // 17:00 CST: today's DayAhead slots and tomorrow's 14:00 exist
        foreach (var d in GridStatusIODescriptors.All)
            Assert.All(Units(d.Name, now), u => Assert.NotNull(u.EmptyFails));
    }

    [Fact]
    public void OnlyASingleHotDayOrARecentUnitMayBeEmpty()
    {
        // Settled day and a multi-day hot span must have rows: an empty answer is an outage.
        Assert.All(Units("pjm_load", Noon), u => Assert.True(u.EmptyFails));

        // A single hot day (e.g. yesterday in a backfill) may lag at the vendor.
        var yesterday = Assert.Single(Backfill("pjm_load", Noon, from: new DateTime(2026, 11, 18), to: new DateTime(2026, 11, 18)));
        Assert.True(yesterday.IsHot);
        Assert.False(yesterday.EmptyFails);

        // The recent unit may be empty; the correction pass is the backstop.
        Assert.False(Units("ercot_spp_real_time_15_min", Noon).Single(u => u.Label.StartsWith("recent=")).EmptyFails);

        // EIA may always be empty.
        Assert.False(Assert.Single(Units("eia_monthly_generator_inventory_retired", Noon)).EmptyFails);
    }

    // ------------------------------------------------------------ EarliestHourCentral

    [Fact]
    public void BeforeEarliestHourCentralDailyAndSnapshotBuildNothingButHourlyStillRuns()
    {
        var at0459 = Utc(2026, 11, 19, 10, 59); // 04:59 CST
        Assert.Empty(Units("pjm_load", at0459));
        Assert.Empty(Units("caiso_load_forecast", at0459));
        Assert.NotEmpty(Units("ercot_spp_real_time_15_min", at0459));

        var at0500 = Utc(2026, 11, 19, 11); // 05:00 CST
        Assert.NotEmpty(Units("pjm_load", at0500));
        Assert.Single(Units("caiso_load_forecast", at0500));
    }

    [Fact]
    public void TheEarliestHourGateFollowsCentralDaylightTime()
    {
        // 2026-07-01 10:00 UTC = 05:00 CDT (UTC-5): open. 09:59 UTC = 04:59 CDT: closed.
        Assert.NotEmpty(Units("pjm_load", Utc(2026, 7, 1, 10)));
        Assert.Empty(Units("pjm_load", Utc(2026, 7, 1, 9, 59)));
    }

    // ---------------------------------------------------------------- HourlyIntervals

    private static List<GridStatusIOWorkUnit> RecentUnits(List<GridStatusIOWorkUnit> units) =>
        units.Where(u => u.Label.StartsWith("recent=", StringComparison.Ordinal)).ToList();

    private static List<GridStatusIOWorkUnit> DayUnits(List<GridStatusIOWorkUnit> units) =>
        units.Where(u => u.Label.StartsWith("day", StringComparison.Ordinal)).ToList();

    [Fact]
    public void TheRecentUnitIsOneRequestPerThreeHourUtcSlot()
    {
        // 2026-11-19 18:25 UTC: slot 18Z -> ONE request for closed hours [15:00Z, 18:00Z).
        var recent = Assert.Single(RecentUnits(Units("ercot_spp_real_time_15_min", Utc(2026, 11, 19, 18, 25))));

        Assert.Equal(Utc(2026, 11, 19, 15), recent.StartUtc);
        Assert.Equal(Utc(2026, 11, 19, 18), recent.EndUtc);
        Assert.True(recent.IsHot);
        Assert.Equal("ercot_spp_real_time_15_min;recent;run=2026111918", recent.Key);

        // The 19Z and 20Z hourly runs rebuild the SAME key (skipped when done, retried when
        // failed); the next slot starts at 21Z with the next three hours. Contiguous, no overlap.
        foreach (var at in new[] { Utc(2026, 11, 19, 19, 2), Utc(2026, 11, 19, 20, 59) })
            Assert.Equal(recent.Key, Assert.Single(RecentUnits(Units("ercot_spp_real_time_15_min", at))).Key);

        var next = Assert.Single(RecentUnits(Units("ercot_spp_real_time_15_min", Utc(2026, 11, 19, 21, 2))));
        Assert.Equal("ercot_spp_real_time_15_min;recent;run=2026111921", next.Key);
        Assert.Equal(recent.EndUtc, next.StartUtc);
    }

    [Fact]
    public void RecentEveryHoursOneRestoresHourlyReads()
    {
        var s = new GridStatusIOSettings { RecentEveryHours = 1 };
        Assert.Equal("ercot_spp_real_time_15_min;recent;run=2026111919",
            Assert.Single(RecentUnits(Units("ercot_spp_real_time_15_min", Utc(2026, 11, 19, 19, 2), s))).Key);
    }

    [Fact]
    public void RecentHoursSetsTheWidthOfTheOneRecentUnit()
    {
        var recent = Assert.Single(RecentUnits(Units("ercot_spp_real_time_15_min", Utc(2026, 11, 19, 18, 25),
            new GridStatusIOSettings { RecentHours = 6 })));
        Assert.Equal(Utc(2026, 11, 19, 12), recent.StartUtc);
        Assert.Equal(Utc(2026, 11, 19, 18), recent.EndUtc);
    }

    [Fact]
    public void LagHoursDropsTheNewestHourFromTheRecentUnit()
    {
        var recent = Assert.Single(RecentUnits(Units("nyiso_standardized_hourly", Utc(2026, 11, 19, 18, 25))));
        Assert.Equal(Utc(2026, 11, 19, 15), recent.StartUtc);
        Assert.Equal(Utc(2026, 11, 19, 17), recent.EndUtc);
    }

    [Fact]
    public void TheRecentUnitIsPureUtcAcrossTheFallBackNight()
    {
        // 2026-11-01 07:00 UTC is the instant CDT ends; the window stays exactly 3 UTC hours.
        var all = Units("ercot_lmp_by_settlement_point", Utc(2026, 11, 1, 8, 10));
        var recent = Assert.Single(RecentUnits(all));
        Assert.Equal(3, (recent.EndUtc - recent.StartUtc).TotalHours);
        Assert.Equal(all.Count, all.Select(u => u.Key).Distinct().Count());
    }

    [Fact]
    public void AScheduledHourlyRunIsOneRecentUnitPlusTheDailyCorrectionPass()
    {
        var at1825 = Units("ercot_spp_real_time_15_min", Utc(2026, 11, 19, 18, 25));
        var days = DayUnits(at1825);

        // Recent unit first (freshness), then the correction pass; nothing else.
        Assert.Equal(1 + 1, at1825.Count);
        Assert.Equal(days, at1825.Skip(1));

        Assert.Single(days);
        Assert.Equal("ercot_spp_real_time_15_min;days=2026-11-09..2026-11-18;run=20261119", days[^1].Key);
        Assert.Equal(GridStatusIOTime.CentralMidnightUtc(new DateTime(2026, 11, 9)), days[^1].StartUtc);
        Assert.Equal(GridStatusIOTime.CentralMidnightUtc(new DateTime(2026, 11, 19)), days[^1].EndUtc);

        // The key carries the Central DATE, not the hour: later runs that day reuse it, so the
        // hourly schedule re-reads the correction span once per day, not once per run.
        Assert.Equal(days.Select(u => u.Key),
            DayUnits(Units("ercot_spp_real_time_15_min", Utc(2026, 11, 19, 23, 5))).Select(u => u.Key));

        // Not gated by EarliestHourCentral: present at 04:59 Central too.
        Assert.Single(DayUnits(Units("ercot_spp_real_time_15_min", Utc(2026, 11, 19, 10, 59))));
    }

    [Fact]
    public void TheHourlyCorrectionPassFollowsTheDaysBackAndSettledSettings()
    {
        var days = DayUnits(Units("ercot_spp_real_time_15_min", Noon,
            new GridStatusIOSettings { DaysBack = 4, SettledAfterDays = 2 }));

        // 11-15..11-18: settled while D <= today - 2 (11-15..11-17, stable one-day keys), hot after (11-18).
        Assert.Equal(new[]
        {
            "ercot_spp_real_time_15_min;day=2026-11-15",
            "ercot_spp_real_time_15_min;day=2026-11-16",
            "ercot_spp_real_time_15_min;day=2026-11-17",
            "ercot_spp_real_time_15_min;day=2026-11-18;run=20261119",
        }, days.Select(u => u.Key));

        Assert.Empty(DayUnits(Units("ercot_spp_real_time_15_min", Noon, new GridStatusIOSettings { DaysBack = 0 })));
    }

    [Fact]
    public void ARunWindowOnAnHourlyDatasetIsChunkedCentralDaysNotHours()
    {
        // The 2026-11-19 backfill built one unit per HOUR (2,184 per dataset for 91 days) and
        // exhausted the key. A backfill now costs one unit per chunk of up to 10 days.
        var units = Backfill("ercot_lmp_by_settlement_point", Noon, from: new DateTime(2026, 10, 30), to: new DateTime(2026, 11, 1));

        var unit = Assert.Single(units);
        Assert.Equal("ercot_lmp_by_settlement_point;days=2026-10-30..2026-11-01", unit.Key);
        Assert.Empty(RecentUnits(units));

        // Central days, DST-correct: 10-30 00:00 CDT .. 11-02 00:00 CST.
        Assert.Equal(Utc(2026, 10, 30, 5), unit.StartUtc);
        Assert.Equal(Utc(2026, 11, 2, 6), unit.EndUtc);
    }

    [Fact]
    public void ARunWindowKeepsTheHotRuleForRecentDays()
    {
        // 11-07..11-08 are older than today − 11 (settled); 11-09..11-18 is hot and is exactly the
        // scheduled correction span, so the backfill adds only the settled chunk.
        var units = Backfill("ercot_lmp_by_settlement_point", Noon, from: new DateTime(2026, 11, 7), to: new DateTime(2026, 11, 18));
        var added = Assert.Single(units);
        Assert.Equal("ercot_lmp_by_settlement_point;days=2026-11-07..2026-11-08", added.Key);
        Assert.False(added.IsHot);

        var hot = Backfill("ercot_lmp_by_settlement_point", Noon, from: new DateTime(2026, 11, 12), to: new DateTime(2026, 11, 19));
        Assert.Equal("ercot_lmp_by_settlement_point;days=2026-11-12..2026-11-19;run=20261119", Assert.Single(hot).Key);
        Assert.True(hot[0].IsHot);
    }

    // ----------------------------------------------------------------------- DayAhead

    private static List<GridStatusIOWorkUnit> SlotUnits(List<GridStatusIOWorkUnit> units) =>
        units.Where(u => u.Label.StartsWith("da=", StringComparison.Ordinal)).ToList();

    /// <summary>Slot units for delivery days today and later (excludes the past-day retries).</summary>
    private static List<GridStatusIOWorkUnit> CurrentSlotUnits(List<GridStatusIOWorkUnit> units, DateTime today) =>
        SlotUnits(units).Where(u => string.CompareOrdinal(u.Label, $"da={GridStatusIOTime.IsoDate(today)}") >= 0).ToList();

    [Fact]
    public void DayAheadReadsTomorrowAtEachPassedSlotAndRetriesYesterdaysSlots()
    {
        var today = new DateTime(2026, 11, 19);

        // 2026-11-19 13:59 CST: no slot for tomorrow has passed; today's slots (on 11-18) have.
        var at1359 = CurrentSlotUnits(Units("ercot_spp_day_ahead_hourly", Utc(2026, 11, 19, 19, 59)), today);
        Assert.Equal(new[]
        {
            "ercot_spp_day_ahead_hourly;da=2026-11-19;slot=14",
            "ercot_spp_day_ahead_hourly;da=2026-11-19;slot=18",
        }, at1359.Select(u => u.Key));

        // 14:00 CST: tomorrow's first slot appears.
        var at1400 = CurrentSlotUnits(Units("ercot_spp_day_ahead_hourly", Utc(2026, 11, 19, 20)), today);
        Assert.Contains("ercot_spp_day_ahead_hourly;da=2026-11-20;slot=14", at1400.Select(u => u.Key));
        Assert.DoesNotContain("ercot_spp_day_ahead_hourly;da=2026-11-20;slot=18", at1400.Select(u => u.Key));

        // 18:00 CST: both.
        var at1800 = CurrentSlotUnits(Units("ercot_spp_day_ahead_hourly", Utc(2026, 11, 20, 0)), today);
        Assert.Equal(4, at1800.Count);

        // A delivery-day unit spans that Central day; keys are stable (read once per slot).
        var tomorrow18 = at1800.Single(u => u.Key.EndsWith("da=2026-11-20;slot=18"));
        Assert.Equal(GridStatusIOTime.CentralMidnightUtc(new DateTime(2026, 11, 20)), tomorrow18.StartUtc);
        Assert.Equal(GridStatusIOTime.CentralMidnightUtc(new DateTime(2026, 11, 21)), tomorrow18.EndUtc);
        Assert.False(tomorrow18.IsHot);
    }

    [Fact]
    public void TheLastSlotIsRetriedForSevenPastDeliveryDays()
    {
        // A last slot that failed must keep being asked for after its delivery day ends:
        // CAISO has no correction pass. Completed keys are skipped before any request.
        var units = SlotUnits(Units("caiso_lmp_day_ahead_hourly", Utc(2026, 11, 19, 18)));   // 12:00 CST
        var past = units.Where(u => string.CompareOrdinal(u.Label, "da=2026-11-19") < 0).ToList();

        Assert.Equal(Enumerable.Range(12, 7).Select(d => $"caiso_lmp_day_ahead_hourly;da=2026-11-{d};slot=18"),
            past.Select(u => u.Key));
        Assert.All(past, u => Assert.True(u.EmptyFails));
        // Key continuity across midnight: 23:59 on D−1 and 00:01 on D name the same slot key.
        Assert.Contains("caiso_lmp_day_ahead_hourly;da=2026-11-20;slot=18",
            Units("caiso_lmp_day_ahead_hourly", Utc(2026, 11, 20, 5, 59)).Select(u => u.Key));
        Assert.Contains("caiso_lmp_day_ahead_hourly;da=2026-11-20;slot=18",
            Units("caiso_lmp_day_ahead_hourly", Utc(2026, 11, 20, 6, 1)).Select(u => u.Key));
    }

    [Fact]
    public void ADayAheadWindowIsTheMarketsOwnDay()
    {
        // CAISO is Pacific: delivery day 2026-11-20 = [08:00Z, next 08:00Z). A Central window
        // would hold 2 hours of the PREVIOUS day's publication, so the last slot's
        // "must have rows" check would pass even when D is unpublished.
        var caiso = Units("caiso_lmp_day_ahead_hourly", Utc(2026, 11, 20, 0)).Single(u => u.Key.EndsWith("da=2026-11-20;slot=18"));
        Assert.Equal(Utc(2026, 11, 20, 8), caiso.StartUtc);
        Assert.Equal(Utc(2026, 11, 21, 8), caiso.EndUtc);

        var ercot = Units("ercot_spp_day_ahead_hourly", Utc(2026, 11, 20, 0)).Single(u => u.Key.EndsWith("da=2026-11-20;slot=18"));
        Assert.Equal(Utc(2026, 11, 20, 6), ercot.StartUtc);
        Assert.Equal(Utc(2026, 11, 21, 6), ercot.EndUtc);

        // DST in the market zone: Pacific fall-back day 2026-11-01 is 25 hours.
        var fall = Units("caiso_lmp_day_ahead_hourly", Utc(2026, 11, 2, 18)).Single(u => u.Key.EndsWith("da=2026-11-01;slot=18"));
        Assert.Equal(25, (fall.EndUtc - fall.StartUtc).TotalHours);
    }

    [Fact]
    public void OnlyTheLastDayAheadSlotMustReturnRows()
    {
        var units = SlotUnits(Units("caiso_lmp_day_ahead_hourly", Utc(2026, 11, 20, 0)));
        Assert.All(units.Where(u => u.Key.EndsWith("slot=14")), u => Assert.False(u.EmptyFails));
        Assert.All(units.Where(u => u.Key.EndsWith("slot=18")), u => Assert.True(u.EmptyFails));
    }

    [Fact]
    public void CaisoDayAheadHasNoCorrectionPassButErcotDayAheadDoes()
    {
        var caiso = Units("caiso_lmp_day_ahead_hourly", Utc(2026, 11, 20, 0));
        Assert.Empty(DayUnits(caiso));
        Assert.Equal(caiso, SlotUnits(caiso));

        var ercot = DayUnits(Units("ercot_spp_day_ahead_hourly", Utc(2026, 11, 20, 0)));
        Assert.Single(ercot);
        Assert.Empty(RecentUnits(Units("ercot_spp_day_ahead_hourly", Utc(2026, 11, 20, 0))));
    }

    [Fact]
    public void ARunWindowOnADayAheadDatasetIsChunkedDaysOnly()
    {
        var units = Backfill("caiso_lmp_day_ahead_hourly", Noon, from: new DateTime(2026, 11, 1), to: new DateTime(2026, 11, 12));
        Assert.Equal(new[]
        {
            "caiso_lmp_day_ahead_hourly;days=2026-11-01..2026-11-08",
            "caiso_lmp_day_ahead_hourly;days=2026-11-09..2026-11-12;run=20261119",
        }, units.Select(u => u.Key));
        Assert.Empty(SlotUnits(units));
    }

    // ------------------------------------------------------------------ DailySnapshot

    [Fact]
    public void DailySnapshotIsOneStableUnitPerReportDayOverItsWindow()
    {
        var unit = Assert.Single(Units("caiso_load_forecast", Noon));

        Assert.Equal("caiso_load_forecast;report=2026-11-19", unit.Key);
        Assert.Equal(Utc(2026, 11, 18, 6), unit.StartUtc);   // today−1, CST midnight
        Assert.Equal(Utc(2026, 11, 26, 6), unit.EndUtc);     // today+7
        Assert.Equal(new DateTime(2026, 11, 19), unit.ReportDay);

        // Later the same day: the same key, so a success is not repeated.
        Assert.Equal(unit.Key, Assert.Single(Units("caiso_load_forecast", Noon.AddHours(5))).Key);
    }

    [Fact]
    public void DailySnapshotWindowCrossingDstUsesEachEndsOwnOffset()
    {
        // Report 2026-10-30: window [2026-10-29 00:00 CDT, 2026-11-06 00:00 CST) — the two ends
        // straddle the 2026-11-01 fall-back, so they carry different UTC offsets.
        var unit = Assert.Single(Units("pjm_load_forecast", Utc(2026, 10, 30, 18)));
        Assert.Equal(Utc(2026, 10, 29, 5), unit.StartUtc);
        Assert.Equal(Utc(2026, 11, 6, 6), unit.EndUtc);
    }

    [Fact]
    public void EiaSnapshotReadsOneHundredEightyDaysBackAndSkipsTheWindowCheck()
    {
        var unit = Assert.Single(Units("eia_monthly_generator_inventory_operating", Noon));
        Assert.Equal(GridStatusIOTime.CentralMidnightUtc(new DateTime(2026, 11, 19).AddDays(-180)), unit.StartUtc);
        Assert.Equal(GridStatusIOTime.CentralMidnightUtc(new DateTime(2026, 11, 20)), unit.EndUtc);
        Assert.False(unit.Dataset.CheckTimeWindow);
    }

    [Fact]
    public void DailySnapshotIgnoresTheRunWindow()
    {
        var unit = Assert.Single(Units("aeso_load_forecast", Noon, from: new DateTime(2026, 1, 1), to: new DateTime(2026, 1, 5)));
        Assert.Equal("aeso_load_forecast;report=2026-11-19", unit.Key);
    }

    // ------------------------------------------------------------------------- Budget

    /// <summary>Distinct unit keys one dataset produces over a full Central day of hourly runs.</summary>
    private static int UnitsPerDay(string dataset)
    {
        var keys = new HashSet<string>();
        // 2026-11-19 00:00 CST = 06:00Z; runs at :05 past every hour. Keys already built on the
        // previous day (DayAhead "today" slots) were read yesterday, so they are excluded.
        var yesterday = new HashSet<string>();
        for (var h = 0; h < 24; h++)
            foreach (var u in Units(dataset, Utc(2026, 11, 18, 6, 5).AddHours(h))) yesterday.Add(u.Key);
        for (var h = 0; h < 24; h++)
            foreach (var u in Units(dataset, Utc(2026, 11, 19, 6, 5).AddHours(h)))
                if (!yesterday.Contains(u.Key)) keys.Add(u.Key);
        return keys.Count;
    }

    [Theory]
    [InlineData("pjm_load", 1)]                          // one 10-day window
    [InlineData("aeso_fuel_mix", 1)]
    [InlineData("ercot_spp_real_time_15_min", 8 + 1)]    // 3-hour recent slots + correction
    [InlineData("nyiso_standardized_hourly", 8 + 1)]
    [InlineData("ercot_spp_day_ahead_hourly", 2 + 1)]    // two slots + correction
    [InlineData("caiso_lmp_day_ahead_hourly", 2)]        // two slots, no correction
    [InlineData("pjm_load_forecast", 1)]
    public void SteadyStateUnitsPerDatasetPerDay(string dataset, int expected)
    {
        // The request budget (docs/design/GridStatusIO.md §4.1a). Units, not pages; a page is a
        // request too. Changing a number here means re-costing the month against the key.
        Assert.Equal(expected, UnitsPerDay(dataset));
    }

    [Fact]
    public void ASteadyStateDayFitsTheDailyCapWithHeadroom()
    {
        // Owner limit 2026-12-01: 100 requests/day, enforced by DailyRequestLimit. Units only;
        // pages add ~3/day (miso_lmp's 10-day window is 101,760 rows = 2 pages; a full CAISO DA
        // day is 2 pages), so units must leave room for those AND for retries.
        var perDay = GridStatusIODescriptors.All
            .Where(d => d.EnabledByDefault)
            .Sum(d => UnitsPerDay(d.Name));
        Assert.Equal(17 + 3 * 9 + 3 + 2 + 20, perDay);   // 69
        Assert.True(perDay + 5 <= new GridStatusIOSettings().DailyRequestLimit - 25,
            $"{perDay} units/day leaves too little of the daily cap for pages and retries");
    }

    // ------------------------------------------------------------------- ReportDate

    [Fact]
    public void ReportDateIsTheReportDayAtFiveAm()
    {
        Assert.Equal(new DateTime(2026, 11, 19, 5, 0, 0), GridStatusIOTime.ReportDateValue(new DateTime(2026, 11, 19)));
    }

    [Fact]
    public void EveryDescriptorMatchesTheDesignTable()
    {
        foreach (var d in GridStatusIODescriptors.All)
        {
            switch (d.Mode)
            {
                case GridStatusIOMode.DailyIntervals:
                    Assert.Equal(-1, d.LastDayOffset);
                    // Only the four legacy 12-day AESO datasets carry a floor; the rest use the setting.
                    var aeso12 = d.Name is "aeso_fuel_mix" or "aeso_interchange" or "aeso_supply_and_demand" or "aeso_load";
                    Assert.Equal(aeso12 ? 12 : (int?)null, d.MinDaysBack);
                    Assert.Equal(aeso12 ? 13 : (int?)null, d.MinSettledAfterDays);
                    break;
                case GridStatusIOMode.HourlyIntervals:
                    Assert.Equal(d.Name == "nyiso_standardized_hourly" ? 1 : 0, d.LagHours);
                    break;
                case GridStatusIOMode.DayAhead:
                    Assert.Equal(new[] { 14, 18 }, d.DayAheadSlotsCentral);
                    Assert.Equal(d.Name == "caiso_lmp_day_ahead_hourly", d.NoCorrections);
                    break;
                case GridStatusIOMode.DailySnapshot:
                    Assert.Equal(d.Name.StartsWith("eia_", StringComparison.Ordinal), !d.CheckTimeWindow);
                    break;
            }
        }

        Assert.Equal(17, GridStatusIODescriptors.All.Count(d => d.Mode == GridStatusIOMode.DailyIntervals));
        Assert.Equal(3, GridStatusIODescriptors.All.Count(d => d.Mode == GridStatusIOMode.HourlyIntervals));
        Assert.Equal(2, GridStatusIODescriptors.All.Count(d => d.Mode == GridStatusIOMode.DayAhead));
        Assert.Equal(22, GridStatusIODescriptors.All.Count(d => d.Mode == GridStatusIOMode.DailySnapshot));
        Assert.Single(GridStatusIODescriptors.All, d => d.NoCorrections);
        Assert.Equal(
            new[] { "aeso_solar_forecast_7_day", "aeso_wind_forecast_7_day" },
            GridStatusIODescriptors.All.Where(d => !d.EnabledByDefault).Select(d => d.Name));

        // Every forecast table (HasReportDate) is a snapshot dataset.
        Assert.All(GridStatusIODescriptors.All.Where(d => d.Table.HasReportDate),
            d => Assert.Equal(GridStatusIOMode.DailySnapshot, d.Mode));
    }
}
