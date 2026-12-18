using System.Globalization;
using Xunit;

namespace DataLoader.TCEnergy.Tests;

/// <summary>
/// Keys and windows (design §5, §12 "Tests to pin"): every key format byte for byte; the two clocks
/// (<c>ScheduleClockUtc</c> for slot decisions only, <c>StartedAtUtc</c> for every date window); fresh and
/// hot never overlap; fill and settled never duplicate; the fill runs oldest first and is absent when the
/// history read fails; the floors; the chart and history gates.
/// </summary>
public class TCEnergyWorkUnitTests
{
    private static readonly DateTime At1105 = new(2026, 12, 16, 11, 5, 0);   // Central

    private static DopProbeResult Fetched(DateTimeOffset? lastModified = null) =>
        new(DopProbeOutcome.Fetched, new TCEnergyResponse(200, Kit.Fixture("dop/dop_norn.json"), "application/json", Res.DopETag,
            lastModified ?? Res.DopLastModified), null, null);

    private static IReadOnlyList<TCEnergyWorkUnit> Build(
        TCEnergySettings s, DateTime startCentral, DateTime? slotCentral = null, DopProbeResult? probe = null,
        TCEnergyLoadHistorySnapshot? history = null, bool onDemand = false) =>
        new TCEnergyWorkUnitProvider(s).Build(new TCEnergyWindows(s, Kit.Context(startCentral, slotCentral, onDemand)), Kit.RunId, probe,
            history ?? TCEnergyLoadHistorySnapshot.Unavailable);

    private static IEnumerable<string> Days(DateTime from, int count, int step, string format) =>
        Enumerable.Range(0, count).Select(i => string.Format(CultureInfo.InvariantCulture, format, from.AddDays(i * step)));

    // ---- the whole run, byte for byte ----------------------------------------------------------------

    [Fact]
    public void An_11_05_run_lists_DOP_GDSR_fresh_hot_settled_fill_then_chart_then_history_with_exact_keys()
    {
        var history = FakeLoadHistory.Completed(Kit.D("2021-09-10"), Kit.D("2021-09-10"));
        var units = Build(Kit.Settings(), At1105, At1105, Fetched(), history);

        var expected = new List<string> { "dop;lm=20261216142529", "gdsr;day=20261215;run=2026121611" };
        expected.AddRange(Days(Kit.D("2026-12-14"), 8, -1, "gdsr;day={0:yyyyMMdd};run=20261216"));
        expected.Add("gdsr;day=20261206");
        expected.AddRange(Days(Kit.D("2021-09-11"), 100, 1, "gdsr;day={0:yyyyMMdd}"));
        expected.Add("chart;slot=20261216-07");
        expected.Add("dop-history;run=20261216");

        Assert.Equal(expected, units.Select(u => u.Key));
        Assert.Equal(
            new[] { TCEnergyUnitKind.Dop, TCEnergyUnitKind.GdsrFresh }
                .Concat(Enumerable.Repeat(TCEnergyUnitKind.GdsrHot, 8))
                .Append(TCEnergyUnitKind.GdsrSettled)
                .Concat(Enumerable.Repeat(TCEnergyUnitKind.GdsrFill, 100))
                .Append(TCEnergyUnitKind.Chart)
                .Append(TCEnergyUnitKind.DopHistory),
            units.Select(u => u.Kind));

        foreach (var u in units.Where(u => u.GasDay is not null))
            Assert.StartsWith($"gdsr;day={u.GasDay:yyyyMMdd}", u.Key, StringComparison.Ordinal);
        Assert.All(units.Where(u => u.Kind is TCEnergyUnitKind.Dop or TCEnergyUnitKind.DopFetchFailed), u => Assert.NotNull(u.Probe));
        Assert.Equal(units.Count, units.Select(u => u.Key).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void The_GDSR_tiers_partition_the_last_ten_days_and_the_fill_lies_strictly_before_them()
    {
        var history = FakeLoadHistory.Completed(Kit.D("2021-09-10"), Kit.D("2026-11-30"));   // 2026-12-01..05 unfilled
        var units = Build(Kit.Settings(), At1105, history: history);
        var gdsr = units.Where(u => u.GasDay is not null).ToList();

        Assert.Equal(gdsr.Count, gdsr.Select(u => u.GasDay).Distinct().Count());   // no day twice in one run
        var recent = gdsr.Where(u => u.Kind != TCEnergyUnitKind.GdsrFill).Select(u => u.GasDay!.Value).OrderBy(d => d).ToList();
        Assert.Equal(Enumerable.Range(1, 10).Select(i => Kit.D("2026-12-16").AddDays(-i)).OrderBy(d => d), recent);

        Assert.Equal(new[] { "2026-12-01", "2026-12-02", "2026-12-03", "2026-12-04", "2026-12-05" }.Select(Kit.D),
            gdsr.Where(u => u.Kind == TCEnergyUnitKind.GdsrFill).Select(u => u.GasDay!.Value));   // oldest first, ends at today − 11

        Assert.Single(gdsr, u => u.Kind == TCEnergyUnitKind.GdsrFresh && u.GasDay == Kit.D("2026-12-15"));
        Assert.DoesNotContain(gdsr, u => u.Kind == TCEnergyUnitKind.GdsrHot && u.GasDay == Kit.D("2026-12-15"));
    }

    [Fact]
    public void The_settled_key_is_stable_across_runs_and_shared_with_the_fill()
    {
        var a = Build(Kit.Settings(), At1105);
        var b = Build(Kit.Settings(), At1105.AddHours(8), At1105.AddHours(8));

        Assert.Equal("gdsr;day=20261206", Assert.Single(a, u => u.Kind == TCEnergyUnitKind.GdsrSettled).Key);
        Assert.Equal("gdsr;day=20261206", Assert.Single(b, u => u.Kind == TCEnergyUnitKind.GdsrSettled).Key);
        Assert.Equal("gdsr;day=20210910", TCEnergyWorkUnitProvider.GdsrSettledKey(Kit.D("2021-09-10")));

        // The fresh key moves every hour, the hot key every day.
        Assert.Equal("gdsr;day=20261215;run=2026121619", Assert.Single(b, u => u.Kind == TCEnergyUnitKind.GdsrFresh).Key);
        Assert.Equal("gdsr;day=20261214;run=20261216", b.First(u => u.Kind == TCEnergyUnitKind.GdsrHot).Key);
    }

    // ---- the two clocks ------------------------------------------------------------------------------

    [Fact]
    public void A_late_slot_keys_tokens_and_gates_on_the_slot_and_windows_on_the_start()
    {
        // The 23:50 slot started at 00:02 the next day: "today" is the START's date (12-17), every token
        // and gate the SLOT's (12-16, hour 23).
        var units = Build(Kit.Settings(), new DateTime(2026, 12, 17, 0, 2, 0), new DateTime(2026, 12, 16, 23, 50, 0));

        Assert.Equal("gdsr;day=20261216;run=2026121623", Assert.Single(units, u => u.Kind == TCEnergyUnitKind.GdsrFresh).Key);
        Assert.Equal(Days(Kit.D("2026-12-15"), 8, -1, "gdsr;day={0:yyyyMMdd};run=20261216"),
            units.Where(u => u.Kind == TCEnergyUnitKind.GdsrHot).Select(u => u.Key));
        Assert.Equal("gdsr;day=20261207", Assert.Single(units, u => u.Kind == TCEnergyUnitKind.GdsrSettled).Key);
        Assert.Equal("chart;slot=20261216-19", Assert.Single(units, u => u.Kind == TCEnergyUnitKind.Chart).Key);
        Assert.Equal("dop-history;run=20261216", Assert.Single(units, u => u.Kind == TCEnergyUnitKind.DopHistory).Key);
    }

    [Fact]
    public void A_start_past_an_hour_boundary_does_not_open_that_hours_gates()
    {
        // The 10:50 slot started at 11:58: the 11:00 history gate is NOT open, the chart slot is 07.
        var units = Build(Kit.Settings(), new DateTime(2026, 12, 16, 11, 58, 0), new DateTime(2026, 12, 16, 10, 50, 0));

        Assert.DoesNotContain(units, u => u.Kind == TCEnergyUnitKind.DopHistory);
        Assert.Equal("chart;slot=20261216-07", Assert.Single(units, u => u.Kind == TCEnergyUnitKind.Chart).Key);
        Assert.Equal("gdsr;day=20261215;run=2026121610", Assert.Single(units, u => u.Kind == TCEnergyUnitKind.GdsrFresh).Key);
    }

    [Fact]
    public void Without_a_slot_the_start_is_the_slot_and_on_demand_runs_build_the_same_keys()
    {
        var scheduled = Build(Kit.Settings(), At1105, At1105).Select(u => u.Key);
        var taskScheduler = Build(Kit.Settings(), At1105).Select(u => u.Key);
        var onDemand = Build(Kit.Settings(), At1105, onDemand: true).Select(u => u.Key);

        Assert.Equal(scheduled, taskScheduler);
        Assert.Equal(scheduled, onDemand);
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(6, null, false)]
    [InlineData(7, "07", false)]
    [InlineData(10, "07", false)]
    [InlineData(11, "07", true)]
    [InlineData(12, "07", true)]
    [InlineData(13, "13", true)]
    [InlineData(18, "13", true)]
    [InlineData(19, "19", true)]
    [InlineData(23, "19", true)]
    public void The_chart_slot_is_the_latest_read_hour_at_or_before_the_slot_and_the_history_opens_at_11(int hour, string? chartHour, bool history)
    {
        var slot = new DateTime(2026, 12, 16, hour, 50, 0);
        var units = Build(Kit.Settings(), slot, slot);

        var chart = units.SingleOrDefault(u => u.Kind == TCEnergyUnitKind.Chart);
        Assert.Equal(chartHour is null ? null : $"chart;slot=20261216-{chartHour}", chart?.Key);
        Assert.Equal(history, units.Any(u => u.Kind == TCEnergyUnitKind.DopHistory));
    }

    [Fact]
    public void The_windows_convert_both_clocks_to_Central_across_daylight_time()
    {
        var s = Kit.Settings();
        var summer = new TCEnergyWindows(s, new DataLoader.Core.Abstractions.LoaderRunContext
        {
            RunId = Kit.RunId,
            StartedAtUtc = new DateTime(2026, 7, 16, 4, 30, 0, DateTimeKind.Utc),   // 23:30 CDT on 07-15
            CancellationToken = default
        });
        Assert.Equal(Kit.D("2026-07-15"), summer.Today);
        Assert.Equal(23, summer.Slot.Hour);

        var winter = new TCEnergyWindows(s, new DataLoader.Core.Abstractions.LoaderRunContext
        {
            RunId = Kit.RunId,
            StartedAtUtc = new DateTime(2026, 12, 17, 5, 30, 0, DateTimeKind.Utc),  // 23:30 CST on 12-16
            ScheduledAt = new DateTimeOffset(2026, 12, 17, 5, 20, 0, TimeSpan.Zero),
            CancellationToken = default
        });
        Assert.Equal(Kit.D("2026-12-16"), winter.Today);
        Assert.Equal(new DateTime(2026, 12, 16, 23, 20, 0), winter.Slot);
    }

    [Fact]
    public void The_repeated_Central_hour_on_fall_back_day_reuses_one_fresh_token()
    {
        var s = Kit.Settings();
        string FreshKey(DateTimeOffset slotUtc) => new TCEnergyWorkUnitProvider(s)
            .Build(new TCEnergyWindows(s, new DataLoader.Core.Abstractions.LoaderRunContext
            {
                RunId = Kit.RunId,
                StartedAtUtc = slotUtc.UtcDateTime.AddMinutes(1),
                ScheduledAt = slotUtc,
                CancellationToken = default
            }), Kit.RunId, null, TCEnergyLoadHistorySnapshot.Unavailable)
            .Single(u => u.Kind == TCEnergyUnitKind.GdsrFresh).Key;

        var cdt = FreshKey(new DateTimeOffset(2026, 11, 1, 6, 5, 0, TimeSpan.Zero));   // 01:05 CDT
        var cst = FreshKey(new DateTimeOffset(2026, 11, 1, 7, 5, 0, TimeSpan.Zero));   // 01:05 CST
        Assert.Equal("gdsr;day=20261031;run=2026110101", cdt);
        Assert.Equal(cdt, cst);   // one fresh read skipped: harmless (§5.1)
    }

    [Fact]
    public void Keys_are_Gregorian_and_invariant_whatever_the_thread_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("th-TH");   // Buddhist calendar: 2569
            var keys = Build(Kit.Settings(), At1105, At1105, Fetched()).Select(u => u.Key).ToList();
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            Assert.Equal(Build(Kit.Settings(), At1105, At1105, Fetched()).Select(u => u.Key), keys);
            Assert.Contains("gdsr;day=20261215;run=2026121611", keys);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // ---- DOP units ------------------------------------------------------------------------------------

    [Fact]
    public void DOP_units_follow_the_probe()
    {
        var s = Kit.Settings();
        Assert.Equal("dop;lm=20261216142529", Build(s, At1105, probe: Fetched())[0].Key);
        Assert.DoesNotContain(Build(s, At1105, probe: new DopProbeResult(DopProbeOutcome.NotModified, null, null, Res.DopETag)),
            u => u.Endpoint == TCEnergyEndpoints.Dop);
        Assert.Equal("dop;fetch-failed;run=11111111222233334444555555555555",
            Build(s, At1105, probe: new DopProbeResult(DopProbeOutcome.Failed, null, "x", null))[0].Key);
        Assert.DoesNotContain(Build(s, At1105, probe: null), u => u.Endpoint == TCEnergyEndpoints.Dop);

        var noLm = Fetched() with { Response = Fetched().Response! with { LastModified = null } };
        var a = Build(s, At1105, probe: noLm, onDemand: false)[0].Key;
        var b = new TCEnergyWorkUnitProvider(s).Build(new TCEnergyWindows(s, Kit.Context(At1105)), Guid.NewGuid(), noLm,
            TCEnergyLoadHistorySnapshot.Unavailable)[0].Key;
        Assert.StartsWith("dop;lm=none;run=", a, StringComparison.Ordinal);
        Assert.NotEqual(a, b);   // unique per run: it always runs, the apply de-duplicates by content
    }

    // ---- fill (P4) ------------------------------------------------------------------------------------

    [Fact]
    public void No_fill_without_a_load_history_or_when_it_is_switched_off()
    {
        var all = FakeLoadHistory.Completed(Kit.D("2021-09-12"), Kit.D("2021-09-12"));
        Assert.DoesNotContain(Build(Kit.Settings(), At1105, history: TCEnergyLoadHistorySnapshot.Unavailable), u => u.Kind == TCEnergyUnitKind.GdsrFill);
        Assert.DoesNotContain(Build(Kit.Settings(s => s.FillSettledZone = false), At1105, history: all), u => u.Kind == TCEnergyUnitKind.GdsrFill);
        Assert.DoesNotContain(Build(Kit.Settings(s => s.FillMaxUnitsPerRun = 0), At1105, history: all), u => u.Kind == TCEnergyUnitKind.GdsrFill);
        Assert.Equal(100, Build(Kit.Settings(), At1105, history: all).Count(u => u.Kind == TCEnergyUnitKind.GdsrFill));
    }

    [Fact]
    public void Known_missing_days_are_skipped_and_the_cap_counts_built_units_only()
    {
        var s = Kit.Settings(x =>
        {
            x.FillMaxUnitsPerRun = 3;
            x.GdsrKnownMissingDays = new List<DateTime> { Kit.D("2021-09-11"), Kit.D("2021-09-13") };
        });
        var history = new TCEnergyLoadHistorySnapshot(true, new HashSet<string> { "gdsr;day=20210912" });

        var fill = Build(s, At1105, history: history).Where(u => u.Kind == TCEnergyUnitKind.GdsrFill).Select(u => u.Key);

        Assert.Equal(new[] { "gdsr;day=20210910", "gdsr;day=20210914", "gdsr;day=20210915" }, fill);
    }

    [Fact]
    public void The_fill_starts_at_GdsrHistoryStart_and_never_before_the_vendors_first_day()
    {
        var later = Build(Kit.Settings(s => { s.GdsrHistoryStart = Kit.D("2026-01-01"); s.FillMaxUnitsPerRun = 2; }), At1105,
            history: new TCEnergyLoadHistorySnapshot(true, new HashSet<string>()));
        Assert.Equal(new[] { "gdsr;day=20260101", "gdsr;day=20260102" }, later.Where(u => u.Kind == TCEnergyUnitKind.GdsrFill).Select(u => u.Key));

        var earlier = Build(Kit.Settings(s => { s.GdsrHistoryStart = Kit.D("2021-01-01"); s.FillMaxUnitsPerRun = 1; }), At1105,
            history: new TCEnergyLoadHistorySnapshot(true, new HashSet<string>()));
        Assert.Equal("gdsr;day=20210910", Assert.Single(earlier, u => u.Kind == TCEnergyUnitKind.GdsrFill).Key);   // 2021-09-09 answers 502
    }

    [Fact]
    public void Near_the_vendors_first_day_no_tier_asks_for_a_day_before_it()
    {
        var first = Build(Kit.Settings(), new DateTime(2021, 9, 11, 9, 5, 0), history: new TCEnergyLoadHistorySnapshot(true, new HashSet<string>()));
        Assert.Equal(new[] { "gdsr;day=20210910;run=2021091109" }, first.Where(u => u.GasDay is not null).Select(u => u.Key));

        Assert.DoesNotContain(Build(Kit.Settings(), new DateTime(2021, 9, 10, 9, 5, 0)), u => u.GasDay is not null);
    }

    // ---- floors (§5.2) ---------------------------------------------------------------------------------

    [Fact]
    public void Lowering_the_horizon_below_2_2_never_freezes_v1_or_v2()
    {
        var units = Build(Kit.Settings(s => { s.DaysBack = 0; s.SettledAfterDays = 0; s.EnabledEndpoints = new List<string> { "gdsr" }; }),
            new DateTime(2026, 12, 16, 9, 5, 0));
        Assert.Equal(new[] { "gdsr;day=20261215;run=2026121609", "gdsr;day=20261214" }, units.Select(u => u.Key));

        var w = Kit.Windows(Kit.Settings(s => { s.DaysBack = 0; s.SettledAfterDays = 0; }), At1105);
        Assert.Equal((2, 2), (w.GdsrDaysBack, w.GdsrSettledAfterDays));
        Assert.True(w.HotFrom > w.HotTo);   // an empty hot band
        Assert.Equal((w.HotTo, w.HotTo), (w.ValidatorGdsrFrom, w.ValidatorGdsrTo));   // clamped to one day
    }

    [Theory]
    [InlineData(10, 10, 8, 1)]
    [InlineData(10, 3, 1, 8)]
    [InlineData(1, 5, 3, 1)]    // SettledAfterDays above DaysBack: DaysBack is raised so the band keeps one day
    [InlineData(30, 10, 8, 21)]
    public void The_hot_and_settled_bands_follow_the_settings_above_the_floors(int daysBack, int settledAfter, int hot, int settled)
    {
        var units = Build(Kit.Settings(s => { s.DaysBack = daysBack; s.SettledAfterDays = settledAfter; }), At1105);
        Assert.Equal(hot, units.Count(u => u.Kind == TCEnergyUnitKind.GdsrHot));
        Assert.Equal(settled, units.Count(u => u.Kind == TCEnergyUnitKind.GdsrSettled));
        Assert.Single(units, u => u.Kind == TCEnergyUnitKind.GdsrFresh);

        var w = Kit.Windows(Kit.Settings(s => { s.DaysBack = daysBack; s.SettledAfterDays = settledAfter; }), At1105);
        Assert.Equal(w.HotTo, units.Where(u => u.Kind == TCEnergyUnitKind.GdsrHot).Select(u => u.GasDay).DefaultIfEmpty(w.HotTo).Max());
        Assert.Equal(w.FillTo.AddDays(1), w.SettledFrom);
    }

    [Fact]
    public void The_validator_checks_exactly_the_hot_band_the_provider_rereads()
    {
        var w = Kit.Windows(Kit.Settings(), At1105);
        var hot = Build(Kit.Settings(), At1105).Where(u => u.Kind == TCEnergyUnitKind.GdsrHot).Select(u => u.GasDay!.Value).ToList();
        Assert.Equal((hot.Min(), hot.Max()), (w.ValidatorGdsrFrom, w.ValidatorGdsrTo));
    }

    // ---- endpoints switched off ----------------------------------------------------------------------

    [Theory]
    [InlineData("dop")]
    [InlineData("gdsr")]
    [InlineData("chart")]
    [InlineData("dop-history")]
    public void A_disabled_endpoint_builds_no_unit(string endpoint)
    {
        var s = Kit.Settings(x => x.EnabledEndpoints.Remove(endpoint));
        var units = Build(s, At1105, probe: Fetched(), history: new TCEnergyLoadHistorySnapshot(true, new HashSet<string>()));
        Assert.DoesNotContain(units, u => u.Endpoint.Name == endpoint);
        Assert.NotEmpty(units);
    }
}
