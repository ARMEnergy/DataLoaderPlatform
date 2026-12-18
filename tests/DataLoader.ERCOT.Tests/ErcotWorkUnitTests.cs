using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>§5, §12 "keys and windows": every key byte for byte, both clocks, tiers, fill, deferral inputs.</summary>
public class ErcotWorkUnitTests
{
    private static readonly DateTime Start = new(2026, 12, 17, 9, 7, 30);

    private static ErcotHistory History(params string[] done) => new(true, done.ToHashSet(StringComparer.Ordinal));

    private static ErcotProviderInputs Inputs(ErcotHistory? h = null, long? asl = null, long? damSpp = null, long? damLmp = null,
        Dictionary<string, ErcotDocList>? docs = null, ErcotAppliedAnnual? applied = null) =>
        new(h ?? History(), applied ?? new ErcotAppliedAnnual(true, new Dictionary<(int, int), long>()), asl,
            new Dictionary<string, long?> { ["dam-spp"] = damSpp, ["dam-lmp"] = damLmp }, docs ?? new Dictionary<string, ErcotDocList>());

    private static List<ErcotWorkUnit> Build(ErcotReport r, ErcotWindows w, ErcotProviderInputs i, ErcotSettings? s = null) =>
        new ErcotWorkUnitProvider(s ?? Make.Settings()).Build(r, w, i).Units;

    [Fact]
    public void KeyFormats_ByteForByte()
    {
        var d = new DateTime(2026, 12, 16);
        var slot = new DateTime(2026, 12, 17, 9, 7, 0);
        var run = Guid.Parse("0a0b0c0d-0e0f-1011-1213-141516171819");
        var doc = new MisDocument(1309975345, "RTMLZHBSPP_2026", "rpt.00013061.0000000000000000.20261213.081539758.RTMLZHBSPP_2026.zip",
            "2026-12-13T08:15:37-06:00", 12986736, 2026, new DateTime(2026, 12, 13, 8, 15, 39, 758));

        Assert.Equal("asl;day=20261216;fresh", ErcotKeys.AslFresh(d));
        Assert.Equal("asl;day=20261216;run=20261217", ErcotKeys.AslHot(d, slot));
        Assert.Equal("asl;day=20261216", ErcotKeys.AslSettled(d));
        Assert.Equal("wpp;recent;run=2026121709", ErcotKeys.ForecastRecent(ErcotReports.Wpp, slot));
        Assert.Equal("lf-weather-zone;postday=20261216;run=20261217", ErcotKeys.ForecastPostDayHot(ErcotReports.LfWeatherZone, d, slot));
        Assert.Equal("lf-study-area;postday=20261216", ErcotKeys.ForecastPostDaySettled(ErcotReports.LfStudyArea, d));
        Assert.Equal("solar;fallback=20261101", ErcotKeys.ForecastFallback(ErcotReports.Solar, new DateTime(2026, 11, 1)));
        Assert.Equal("dam-spp;day=20261216;fresh", ErcotKeys.DamSppFresh(d));
        Assert.Equal("dam-spp;day=20261216;run=20261217", ErcotKeys.DamSppHot(d, slot));
        Assert.Equal("dam-spp;day=20261216", ErcotKeys.DamSppSettled(d));
        Assert.Equal("dam-lmp;day=20261216", ErcotKeys.DamLmp(d));
        Assert.Equal("dam-lmp;day=20261216;audit=20261217", ErcotKeys.DamLmpAudit(d, slot));
        Assert.Equal("sced;recent;run=2026121709", ErcotKeys.ScedRecent(slot));
        Assert.Equal("sced;day=20261216", ErcotKeys.ScedDay(d));
        Assert.Equal("sced;day=20261216;audit=20261217", ErcotKeys.ScedAudit(d, slot));
        Assert.Equal("rtm-hubzone;year=2026;doc=1309975345;pub=20261213081539758", ErcotKeys.Annual(ErcotReports.RtmHubZone, doc));
        Assert.Equal("dam-hubzone;list-failed;run=0a0b0c0d0e0f10111213141516171819", ErcotKeys.ListFailed(ErcotReports.DamHubZone, run));
        Assert.Equal("fuelmix;run=2026121709", ErcotKeys.FuelMix(slot));
        Assert.Equal("corr;ep=rtm_price_corrections_splmp;run=20261217", ErcotKeys.CorrectionsHot(ErcotCorrectionEndpoints.RtmSplmp, slot));
        Assert.Equal("corr;ep=dam_price_corrections_spp;cmonth=202611", ErcotKeys.CorrectionsMonth(ErcotCorrectionEndpoints.DamSpp, new DateTime(2026, 11, 1)));
        Assert.Equal("ercot;api-circuit-open;run=0a0b0c0d0e0f10111213141516171819", ErcotKeys.CircuitOpen(run));
    }

    [Fact]
    public void TwoClocks_KeysFollowTheSlot_WindowsFollowTheStart()
    {
        // A slot of 23:57 that started at 00:03 the next day: the token is the slot's, "today" the start's.
        var s = Make.Settings();
        var w = Make.Windows(s, new DateTime(2026, 12, 18, 0, 3, 0), new DateTime(2026, 12, 17, 23, 57, 0));
        Assert.Equal(new DateTime(2026, 12, 18), w.Today);
        var units = Build(ErcotReports.Wpp, w, Inputs());
        Assert.Contains(units, u => u.Key == "wpp;recent;run=2026121723");
        Assert.Contains(units, u => u.Key == "wpp;postday=20261217;run=20261217");
        Assert.Equal(new DateTime(2026, 12, 18, 0, 3, 0), w.RecentTo);
    }

    [Fact]
    public void ForecastRecentWindow_IsStartHourMinusThreeToTheStart_AndClampedAfterTheDailyPass()
    {
        var s = Make.Settings();
        var night = Make.Windows(s, new DateTime(2026, 12, 17, 1, 7, 12));
        Assert.False(night.DailyPass);
        Assert.Equal(new DateTime(2026, 12, 16, 22, 0, 0), night.ForecastRecentFrom);
        Assert.Equal(new DateTime(2026, 12, 17, 1, 7, 12), night.RecentTo);

        // §3.1: on-demand runs use the same keys AND gates (no daily pass before 08:00).
        var onDemand = Make.Windows(s, new DateTime(2026, 12, 17, 1, 7, 12), onDemand: true);
        Assert.False(onDemand.DailyPass);
        Assert.Equal(new DateTime(2026, 12, 16, 22, 0, 0), onDemand.ForecastRecentFrom);

        var morning = Make.Windows(s, new DateTime(2026, 12, 17, 8, 7, 12));
        Assert.True(morning.DailyPass);
        Assert.Equal(new DateTime(2026, 12, 17, 5, 0, 0), morning.ForecastRecentFrom);
    }

    [Fact]
    public void OnDemandRuns_UseTheSameGates()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, new DateTime(2026, 12, 17, 5, 7, 0), onDemand: true);
        Assert.False(w.AslFreshGate);
        Assert.False(w.DamFreshGate);
        Assert.False(w.DailyPass);
        Assert.Null(new ErcotWorkUnitProvider(s).AslProbeDay(w, History()));
        Assert.Null(new ErcotWorkUnitProvider(s).DamProbeDay(ErcotReports.DamSpp, w, History()));
        var scheduled = ErcotReports.All.SelectMany(r => Build(r, Make.Windows(s, new DateTime(2026, 12, 17, 5, 7, 0)), Inputs())).Select(u => u.Key);
        var demanded = ErcotReports.All.SelectMany(r => Build(r, w, Inputs())).Select(u => u.Key);
        Assert.Equal(scheduled, demanded);
    }

    [Fact]
    public void Forecast_NoTwoUnitsOfOneRunShareAPosting()
    {
        var s = Make.Settings();
        foreach (var start in new[] { new DateTime(2026, 12, 17, 8, 7, 0), new DateTime(2026, 12, 17, 1, 7, 0), new DateTime(2026, 12, 17, 23, 7, 0) })
            foreach (var onDemand in new[] { false, true })
            {
                var w = Make.Windows(s, start, onDemand: onDemand);
                var units = Build(ErcotReports.LfWeatherZone, w, Inputs(History())).Where(u => u.Kind == ErcotUnitKind.ForecastWindow).ToList();
                for (var i = 0; i < units.Count; i++)
                    for (var j = i + 1; j < units.Count; j++)
                        Assert.False(units[i].From <= units[j].To && units[j].From <= units[i].To,
                            $"{units[i].Key} overlaps {units[j].Key} ({start}, onDemand {onDemand})");
            }
    }

    [Fact]
    public void Forecast_HotSettledFill_DaysAndTiers()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Start);
        var units = Build(ErcotReports.Wpp, w, Inputs(History()));
        var hot = units.Where(u => u.Tier == ErcotTier.DailyPass).Select(u => u.Day!.Value).ToList();
        Assert.Equal(Enumerable.Range(1, 9).Select(i => Start.Date.AddDays(-i)).OrderBy(d => d), hot.OrderBy(d => d));
        Assert.Single(units, u => u.Tier == ErcotTier.Settled && u.Day == Start.Date.AddDays(-10) && u.Key == "wpp;postday=20261207");

        var fill = units.Where(u => u.Tier == ErcotTier.Fill).ToList();
        Assert.Equal(40, fill.Count);
        Assert.Equal(new DateTime(2023, 12, 11), fill[0].Day);
        Assert.True(fill.Select(u => u.Day).SequenceEqual(fill.Select(u => u.Day).OrderBy(d => d)), "the fill runs oldest first");
        Assert.All(fill, u => Assert.True(u.Deferrable && u.IsFill));
        Assert.All(fill, u => Assert.Equal($"wpp;postday={u.Day:yyyyMMdd}", u.Key));
    }

    [Fact]
    public void Fill_SkipsCompletedAndFailedToday_AndIsAbsentWithoutHistory()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Start);
        var h = new ErcotHistory(true, new HashSet<string> { "asl;day=20231211" }, new HashSet<string> { "asl;day=20231212" });
        var fill = Build(ErcotReports.Asl, w, Inputs(h)).Where(u => u.Tier == ErcotTier.Fill).ToList();
        Assert.Equal(new DateTime(2023, 12, 13), fill[0].Day);

        Assert.DoesNotContain(Build(ErcotReports.Asl, w, Inputs(ErcotHistory.Unavailable)), u => u.Tier == ErcotTier.Fill);
        Assert.DoesNotContain(Build(ErcotReports.DamLmp, w, Inputs(ErcotHistory.Unavailable)), u => u.Tier == ErcotTier.Fill);
    }

    [Fact]
    public void Asl_FreshIsProbeGatedUntilTheDeadline()
    {
        var s = Make.Settings();
        var early = Make.Windows(s, new DateTime(2026, 12, 17, 7, 7, 0));
        Assert.DoesNotContain(Build(ErcotReports.Asl, early, Inputs(asl: 20)), u => u.Tier == ErcotTier.AslFresh);
        var fresh = Assert.Single(Build(ErcotReports.Asl, early, Inputs(asl: 24)), u => u.Tier == ErcotTier.AslFresh);
        Assert.Equal("asl;day=20261216;fresh", fresh.Key);
        Assert.Equal(24, fresh.ProbeTotal);

        var late = Make.Windows(s, new DateTime(2026, 12, 17, 12, 7, 0));
        Assert.Single(Build(ErcotReports.Asl, late, Inputs(asl: 0)), u => u.Tier == ErcotTier.AslFresh);

        var beforeGate = Make.Windows(s, new DateTime(2026, 12, 17, 5, 7, 0));
        Assert.Null(new ErcotWorkUnitProvider(s).AslProbeDay(beforeGate, History()));
        Assert.Null(new ErcotWorkUnitProvider(s).AslProbeDay(early, History("asl;day=20261216;fresh")));
    }

    [Fact]
    public void Dam_FreshIsProbeGated_AndBuiltAfterTheDeadlineToFailOnZeroRows()
    {
        var s = Make.Settings();
        var noon = Make.Windows(s, new DateTime(2026, 12, 17, 12, 27, 0));
        Assert.DoesNotContain(Build(ErcotReports.DamSpp, noon, Inputs(damSpp: 0)), u => u.Tier == ErcotTier.DamFresh);
        var spp = Assert.Single(Build(ErcotReports.DamSpp, noon, Inputs(damSpp: 27432)), u => u.Tier == ErcotTier.DamFresh);
        Assert.Equal("dam-spp;day=20261218;fresh", spp.Key);
        Assert.Equal(27432, spp.ProbeTotal);
        var lmp = Assert.Single(Build(ErcotReports.DamLmp, noon, Inputs(damLmp: 474720)), u => u.Tier == ErcotTier.DamFresh);
        Assert.Equal("dam-lmp;day=20261218", lmp.Key);

        var late = Make.Windows(s, new DateTime(2026, 12, 17, 17, 7, 0));
        var u = Assert.Single(Build(ErcotReports.DamSpp, late, Inputs(damSpp: 0)), x => x.Tier == ErcotTier.DamFresh);
        Assert.Null(u.ProbeTotal);

        var morning = Make.Windows(s, new DateTime(2026, 12, 17, 11, 7, 0));
        Assert.Null(new ErcotWorkUnitProvider(s).DamProbeDay(ErcotReports.DamSpp, morning, History()));
    }

    [Fact]
    public void DamWindowRun_BuildsNoDeferrableWork_AndOnlyProbeGatedFreshUnitsAreNew()
    {
        // 12:17 slot: every hourly key of the 12:07 run is done; the blackout keeps the fill out.
        var s = Make.Settings();
        var w = Make.Windows(s, new DateTime(2026, 12, 17, 12, 17, 0));
        Assert.True(w.Blackout);
        var units = ErcotReports.All.SelectMany(r => Build(r, w, Inputs(damSpp: 27000, damLmp: 470000))).ToList();
        Assert.Contains(units, u => u.Tier == ErcotTier.DamFresh);
        // Deferrable units may be listed, but the pipeline defers all of them in a blackout slot (see the pipeline tests).
        Assert.All(units.Where(u => u.Tier is ErcotTier.Fill or ErcotTier.Audit), u => Assert.True(u.Deferrable));
        // "These extra runs find every hourly key already done" (§5.1): apart from the probe-gated DAM tier,
        // every non-deferrable unit of the 12:17 run has exactly the key the 12:07 run built (so it skips).
        var at1207 = ErcotReports.All.SelectMany(r => Build(r, Make.Windows(s, new DateTime(2026, 12, 17, 12, 7, 0)), Inputs(damSpp: 0, damLmp: 0)))
            .Where(u => !u.Deferrable && u.Tier != ErcotTier.DamFresh).Select(u => u.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var at1217 = units.Where(u => !u.Deferrable && u.Tier != ErcotTier.DamFresh).Select(u => u.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.NotEmpty(at1217);
        Assert.Equal(at1207, at1217);
    }

    [Fact]
    public void DamLmp_SettlesOnFirstRead_FillsToToday_AuditsSaturdays()
    {
        var s = Make.Settings();
        var saturday = Make.Windows(s, new DateTime(2026, 12, 19, 3, 7, 0));
        var units = Build(ErcotReports.DamLmp, saturday, Inputs(History("dam-lmp;day=20261217", "dam-lmp;day=20261218", "dam-lmp;day=20261219")));
        Assert.DoesNotContain(units, u => u.Tier is ErcotTier.DailyPass or ErcotTier.Settled);
        var audit = units.Where(u => u.Tier == ErcotTier.Audit).Select(u => u.Key).ToList();
        Assert.Equal(new[] { "dam-lmp;day=20261217;audit=20261219", "dam-lmp;day=20261218;audit=20261219", "dam-lmp;day=20261219;audit=20261219" }, audit);
        // A10: the not-yet-read days within DaysBack (12-09..12-16) lead the fill, ahead of the 2025-06-18 backlog.
        Assert.Equal(new DateTime(2026, 12, 9), units.First(u => u.Tier == ErcotTier.Fill).Day);
        Assert.Equal(4, units.Count(u => u.Tier == ErcotTier.Fill));

        // A9: a day whose first read is still pending (its fill unit is in this run) is not audited.
        var pending = Build(ErcotReports.DamLmp, saturday, Inputs(History(Enumerable.Range(0, 11).Where(i => i != 1)
            .Select(i => ErcotKeys.DamLmp(new DateTime(2026, 12, 19).AddDays(-i))).ToArray())));
        Assert.Contains(pending, u => u.Key == "dam-lmp;day=20261218" && u.Tier == ErcotTier.Fill);
        Assert.DoesNotContain(pending, u => u.Key == "dam-lmp;day=20261218;audit=20261219");
        Assert.Contains(pending, u => u.Key == "dam-lmp;day=20261217;audit=20261219");

        var friday = Make.Windows(s, new DateTime(2026, 12, 18, 3, 7, 0));
        Assert.DoesNotContain(Build(ErcotReports.DamLmp, friday, Inputs()), u => u.Tier == ErcotTier.Audit);
        var offSettings = Make.Settings(x => x.AuditDayOfWeek = null);
        Assert.DoesNotContain(Build(ErcotReports.DamLmp, Make.Windows(offSettings, new DateTime(2026, 12, 19, 3, 7, 0)), Inputs(), offSettings),
            u => u.Tier == ErcotTier.Audit);
    }

    [Fact]
    public void Sced_RecentEveryRun_DayFrom04_AuditAndFill()
    {
        var s = Make.Settings();
        var three = Make.Windows(s, new DateTime(2026, 12, 17, 3, 7, 0));
        var units = Build(ErcotReports.Sced, three, Inputs(History()));
        var recent = Assert.Single(units, u => u.Tier == ErcotTier.ScedRecent);
        Assert.Equal(new DateTime(2026, 12, 17, 0, 0, 0), recent.From);
        Assert.DoesNotContain(units, u => u.Key == "sced;day=20261216");

        var four = Make.Windows(s, new DateTime(2026, 12, 17, 4, 7, 0));
        units = Build(ErcotReports.Sced, four, Inputs(History()));
        var day = Assert.Single(units, u => u.Key == "sced;day=20261216");
        Assert.Equal(ErcotTier.Settled, day.Tier);
        Assert.Equal(new DateTime(2026, 12, 16), day.From);
        Assert.Equal(new DateTime(2026, 12, 16, 23, 59, 59), day.To);
        Assert.Equal(new DateTime(2026, 12, 17, 1, 0, 0), Assert.Single(units, u => u.Tier == ErcotTier.ScedRecent).From);
        // A10: with nothing read yet, the days within DaysBack (from 12-07) lead the 2025-08-01 backlog.
        Assert.Equal(new DateTime(2026, 12, 7), units.First(u => u.Tier == ErcotTier.Fill).Day);
        var backlog = Build(ErcotReports.Sced, four, Inputs(History(Enumerable.Range(2, 9).Select(i => ErcotKeys.ScedDay(new DateTime(2026, 12, 17).AddDays(-i))).ToArray())));
        Assert.Equal(new DateTime(2025, 8, 1), backlog.First(u => u.Tier == ErcotTier.Fill).Day);
    }

    [Fact]
    public void Sced_TheAuditCoversTheDaysEndingAtTodayMinus2_NeverYesterday()
    {
        var s = Make.Settings();
        var saturday = Make.Windows(s, new DateTime(2026, 12, 19, 5, 7, 0));
        var units = Build(ErcotReports.Sced, saturday, Inputs(History("sced;day=20261216", "sced;day=20261217", "sced;day=20261218")));
        Assert.Equal(new[] { "sced;day=20261216;audit=20261219", "sced;day=20261217;audit=20261219" },
            units.Where(u => u.Tier == ErcotTier.Audit).Select(u => u.Key));
        // The day unit for yesterday is pending in this run; it is never also audited.
        Assert.DoesNotContain(units, u => u.Key.StartsWith("sced;day=20261218;audit", StringComparison.Ordinal));
        var notDone = Build(ErcotReports.Sced, saturday, Inputs(History("sced;day=20261216")));
        Assert.DoesNotContain(notDone, u => u.Key == "sced;day=20261217;audit=20261219");
    }

    [Fact]
    public void Fill_RecentFailedDaysComeAheadOfTheOldestFirstBacklog()
    {
        // A10: yesterday's DAM LMP failed its first read; it must not wait behind ~550 backlog days at 4 a run.
        var s = Make.Settings();
        var w = Make.Windows(s, Start);
        var units = Build(ErcotReports.DamLmp, w, Inputs(History(Enumerable.Range(0, 11).Where(i => i != 1)
            .Select(i => ErcotKeys.DamLmp(Start.Date.AddDays(-i))).ToArray())));
        var fill = units.Where(u => u.Tier == ErcotTier.Fill).Select(u => u.Day).ToList();
        Assert.Equal(Start.Date.AddDays(-1), fill[0]);
        Assert.Equal(new DateTime(2025, 6, 18), fill[1]);
        Assert.Equal(4, fill.Count);
    }

    [Fact]
    public void Corrections_HotWindowRunsToTomorrowEndOfDay_OnTheCorrectionTimeAxis()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Start);
        var units = Build(ErcotReports.Corrections, w, Inputs(History()));
        var hot = units.Where(u => u.Tier == ErcotTier.DailyPass).ToList();
        Assert.Equal(4, hot.Count);
        Assert.All(hot, u =>
        {
            Assert.Equal(new DateTime(2026, 12, 8, 0, 0, 0), u.From);
            Assert.Equal(new DateTime(2026, 12, 18, 23, 59, 59), u.To);
        });

        var settled = units.Where(u => u.Tier == ErcotTier.Settled).Select(u => u.Key).ToList();
        Assert.Contains("corr;ep=rtm_price_corrections_splmp;cmonth=202611", settled);
        var fill = units.Where(u => u.Tier == ErcotTier.Fill).ToList();
        Assert.Equal(24, fill.Count);
        Assert.Equal("corr;ep=dam_price_corrections_spp;cmonth=201104", fill[0].Key);
        Assert.All(fill, u => Assert.Equal(u.Day!.Value.AddMonths(1).AddSeconds(-1), u.To));
    }

    [Fact]
    public void Corrections_FallbackEndpointUsesTheDeliveryWindow()
    {
        var w = Make.Windows(Make.Settings(), Start);
        var settled = new DateTime(2026, 11, 1);
        Assert.Equal(settled, w.CorrectionsSettledMonth);
    }

    [Fact]
    public void Fallback_OnePerFallBackDay_FromF0300_StableKey()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Start);
        var units = Build(ErcotReports.LfStudyArea, w, Inputs(History())).Where(u => u.Kind == ErcotUnitKind.ForecastFallback).ToList();
        Assert.Equal(new[] { "lf-study-area;fallback=20241103", "lf-study-area;fallback=20251102", "lf-study-area;fallback=20261101" }, units.Select(u => u.Key));
        Assert.All(units, u => Assert.Equal(u.Day!.Value.AddHours(1), u.From));
        Assert.All(units, u => Assert.Equal(u.Day!.Value.AddHours(1).AddMinutes(59).AddSeconds(59), u.To));

        var onF = Make.Windows(s, new DateTime(2026, 11, 1, 2, 7, 0));
        Assert.DoesNotContain(Build(ErcotReports.Wpp, onF, Inputs(History())), u => u.Key == "wpp;fallback=20261101");
        var at3 = Make.Windows(s, new DateTime(2026, 11, 1, 3, 7, 0));
        var u3 = Assert.Single(Build(ErcotReports.Wpp, at3, Inputs(History())), u => u.Key == "wpp;fallback=20261101");
        Assert.False(u3.Deferrable);
    }

    [Fact]
    public void Annual_UnitPerListedDocument_SkipsAppliedOrLowerDocIds_WithAWarning()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Start);
        var docs = ErcotMisClient.ParseAnnualList(RepoPaths.FixtureBytes("mis/doclist_13061.json"), ErcotReports.RtmHubZone, w.Today);
        Assert.Equal(17, docs.Count);

        var all = new ErcotWorkUnitProvider(s).Build(ErcotReports.RtmHubZone, w, Inputs(docs: new() { ["rtm-hubzone"] = ErcotDocList.Ok(docs) }));
        Assert.Equal(17, all.Units.Count);
        Assert.Contains(all.Units, u => u.Key == "rtm-hubzone;year=2026;doc=1309975345;pub=20261213081539758");

        var applied = new ErcotAppliedAnnual(true, new Dictionary<(int, int), long> { [(13061, 2025)] = 1177737535, [(13061, 2024)] = 2000000000 });
        var b = new ErcotWorkUnitProvider(s).Build(ErcotReports.RtmHubZone, w, Inputs(docs: new() { ["rtm-hubzone"] = ErcotDocList.Ok(docs) }, applied: applied));
        Assert.Equal(15, b.Units.Count);
        Assert.Single(b.Warnings, x => x.Contains("2024") && x.Contains("LOWER"));

        var none = new ErcotWorkUnitProvider(s).Build(ErcotReports.RtmHubZone, w,
            Inputs(docs: new() { ["rtm-hubzone"] = ErcotDocList.Ok(docs) }, applied: ErcotAppliedAnnual.Unavailable));
        Assert.Empty(none.Units);
        Assert.Single(none.Warnings);
    }

    [Fact]
    public void Annual_ListFailedUnit_AndMisDownSkipsTheReport()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Start);
        var failed = Build(ErcotReports.DamHubZone, w, Inputs(docs: new() { ["dam-hubzone"] = ErcotDocList.Failed("ResponseFaultList") }));
        var u = Assert.Single(failed);
        Assert.Equal(ErcotUnitKind.ListFailed, u.Kind);
        Assert.Equal("dam-hubzone;list-failed;run=11111111222233334444555555555555", u.Key);

        var down = new ErcotWorkUnitProvider(s).Build(ErcotReports.DamHubZone, w, Inputs(docs: new() { ["dam-hubzone"] = ErcotDocList.Down("HTML") }));
        Assert.Empty(down.Units);
        Assert.Single(down.Warnings);
    }

    [Fact]
    public void ValidatorWindows_ComeFromTheProvidersHelper()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Start);
        Assert.Equal(w.SettledFrom, w.ValidatorAslFrom);
        Assert.Equal(Start.Date.AddDays(-10), w.ValidatorForecastFrom);
        Assert.Equal(Start.Date.AddDays(-1), w.ValidatorForecastTo);
        Assert.Equal(Start.Date.AddDays(-3), w.ValidatorScedFrom);
        Assert.Equal(Start.Date.AddDays(-2), w.ValidatorAslTo);
    }
}
