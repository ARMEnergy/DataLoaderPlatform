using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// Resume keys, windows and gates (design §4, §11): every key format per tier, the two clocks
/// (slot for tokens and hour gates, start for windows), both 2026 DST days, the audit cycle and the
/// fill. The provider is a pure function, so none of this needs a vendor or a database.
/// </summary>
public class GaslyticsWorkUnitTests
{
    /// <summary>Wednesday 2026-12-16 10:10 Central: a daily-pass slot.</summary>
    private static readonly DateTime Slot1010 = Make.Today.AddHours(10).AddMinutes(10);

    private static readonly DateTime VendorMin = new(2021, 12, 16);

    private static List<GaslyticsWorkUnit> Flows(
        GaslyticsSettings s, DateTime startCentral, GaslyticsHistory? history = null, DateTime? vendorMin = null,
        IReadOnlyDictionary<string, IReadOnlyList<DateTime>>? aggregates = null, DateTime? slotCentral = null, bool onDemand = false) =>
        new GaslyticsWorkUnitProvider(s).BuildFlows(
            Make.Windows(s, startCentral, slotCentral, onDemand),
            new GaslyticsFlowsInputs(history ?? GaslyticsHistory.Unavailable, vendorMin, aggregates));

    private static IEnumerable<string> Keys(IEnumerable<GaslyticsWorkUnit> units, GaslyticsTier tier) =>
        units.Where(u => u.Tier == tier).Select(u => u.Key);

    /// <summary>Every settled key from <paramref name="from"/> to <paramref name="to"/>.</summary>
    private static string[] SettledKeys(DateTime from, DateTime to) =>
        Enumerable.Range(0, (to - from).Days + 1)
                  .Select(i => GaslyticsWorkUnitProvider.SettledDayKey(from.AddDays(i))).ToArray();

    // ---- windows --------------------------------------------------------------------------------

    [Fact]
    public void WindowsMatchTheDesignWithTheFlowsFloors()
    {
        var w = Make.Windows(Make.Settings(), Slot1010);

        Assert.Equal(new DateTime(2026, 12, 13), w.RecentFrom);
        Assert.Equal(new DateTime(2026, 12, 18), w.RecentTo);
        Assert.Equal(new DateTime(2026, 12, 19), w.FarFutureFrom);
        Assert.Equal(new DateTime(2026, 11, 25), w.HotFrom);      // today-21
        Assert.Equal(new DateTime(2026, 12, 12), w.HotTo);        // today-4
        Assert.Equal(new DateTime(2026, 11, 18), w.SettledFrom);  // today-28
        Assert.Equal(new DateTime(2026, 11, 24), w.SettledTo);    // today-22
        Assert.Equal(new DateTime(2026, 11, 17), w.FillTo);       // today-29
        Assert.Equal(new DateTime(2026, 9, 17), w.ThrFrom);       // today-90
        Assert.Equal(new DateTime(2026, 11, 17), w.ThrTo);
        Assert.Equal(new DateTime(2026, 9, 16), w.AuditTo);       // today-91
        Assert.Equal(new DateTime(2025, 11, 12), w.BalancesRecentFrom); // today-399
        Assert.Equal(new DateTime(2025, 11, 11), w.BalancesFullTo);     // today-400
        Assert.Equal(21, w.FlowsSettledAfterDays);
        Assert.Equal(28, w.FlowsDaysBack);
    }

    [Fact]
    public void TheDescriptorFloorsCannotBeNarrowedByConfiguration()
    {
        var w = Make.Windows(Make.Settings(s => { s.SettledAfterDays = 3; s.DaysBack = 5; }), Slot1010);
        Assert.Equal(21, w.FlowsSettledAfterDays);
        Assert.Equal(28, w.FlowsDaysBack);

        var wider = Make.Windows(Make.Settings(s => { s.SettledAfterDays = 30; s.DaysBack = 40; }), Slot1010);
        Assert.Equal(30, wider.FlowsSettledAfterDays);
        Assert.Equal(40, wider.FlowsDaysBack);
    }

    [Fact]
    public void ValidatorWindowsComeFromTheProvidersHelper()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Slot1010);
        Assert.Equal(35, w.ValidatorFlowsCheckDays);
        Assert.Equal(399, w.ValidatorBalancesCheckDays);

        var validator = new GaslyticsLoadValidator(s, NullLogger.Instance);
        using var cmd = validator.CreateCommand(new SqlConnection(), w);
        Assert.True(cmd.CommandTimeout >= 300, "The validator must not run on ADO.NET's 30 s default (the Criterion rule).");
        Assert.Equal(Make.Today, cmd.Parameters["@Today"].Value);
        Assert.Equal(35, cmd.Parameters["@FlowsCheckDays"].Value);
        Assert.Equal(399, cmd.Parameters["@BalancesCheckDays"].Value);
        Assert.Equal(true, cmd.Parameters["@ForecastDeadlinePassed"].Value);

        using var early = validator.CreateCommand(new SqlConnection(), Make.Windows(s, Make.Today.AddHours(9).AddMinutes(59)));
        Assert.Equal(false, early.Parameters["@ForecastDeadlinePassed"].Value);

        // Every parameter it sends exists on the proc in 003.
        var declared = SqlText.ProcedureParameters(File.ReadAllText(RepoPaths.ProceduresScript), "arm.usp_ValidateLoad")
                              .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (SqlParameter p in cmd.Parameters)
            Assert.Contains(p.ParameterName, declared);
    }

    // ---- forecast (§4.3) ------------------------------------------------------------------------

    [Fact]
    public void ForecastKeyIsTheSlotHour()
    {
        var s = Make.Settings();
        var unit = Assert.Single(new GaslyticsWorkUnitProvider(s).BuildForecast(Make.Windows(s, Slot1010)));
        Assert.Equal("modeled-demand-forecast;run=2026121610", unit.Key);
        Assert.Equal(GaslyticsTier.ForecastVintage, unit.Tier);
        Assert.False(unit.Deferrable);

        // Started late: the slot (08:10), never the start (09:05), names the token.
        var late = new GaslyticsWindows(s, Make.Context(Make.Today.AddHours(9).AddMinutes(5), Make.Today.AddHours(8).AddMinutes(10)));
        Assert.Equal("modeled-demand-forecast;run=2026121608", new GaslyticsWorkUnitProvider(s).BuildForecast(late)[0].Key);
    }

    // ---- pipeline-flows tiers (§4.1) ------------------------------------------------------------

    [Fact]
    public void RecentAndFarFutureKeysAndEmptyRules()
    {
        var units = Flows(Make.Settings(), Slot1010);

        Assert.Equal(
            new[] { "13", "14", "15", "16", "17", "18" }.Select(d => $"pipeline-flows;day=2026-12-{d};run=2026121610"),
            Keys(units, GaslyticsTier.FlowsRecent));

        var recent = units.Where(u => u.Tier == GaslyticsTier.FlowsRecent).ToList();
        Assert.All(recent, u => Assert.False(u.Deferrable));
        // §4.6: D-3..D+1 always carry rows (0 = failure, shrink guard applies); D+2 may be empty.
        Assert.Equal(new[] { false, false, false, false, false, true }, recent.Select(u => u.Scope.EmptySucceeds));
        Assert.Equal(new[] { false, false, false, false, false, true }, recent.Select(u => u.Scope.ShrinkExempt));

        var future = Assert.Single(units, u => u.Tier == GaslyticsTier.FlowsFarFuture);
        Assert.Equal("pipeline-flows;future;run=2026121610", future.Key);
        Assert.Equal(new DateTime(2026, 12, 19), future.Scope.From);
        Assert.Null(future.Scope.To);
        Assert.False(future.Deferrable);
    }

    [Fact]
    public void HotDailyPassIsKeyedOnTheSlotDate()
    {
        var units = Flows(Make.Settings(), Slot1010);
        var hot = units.Where(u => u.Tier == GaslyticsTier.FlowsHot).ToList();

        Assert.Equal(18, hot.Count);
        Assert.Equal("pipeline-flows;day=2026-11-25;run=20261216", hot.First().Key);
        Assert.Equal("pipeline-flows;day=2026-12-12;run=20261216", hot.Last().Key);
        Assert.All(hot, u => Assert.True(u.Deferrable && !u.IsFill));
        Assert.All(hot, u => Assert.Equal(u.Scope.From, u.Scope.To));
    }

    [Fact]
    public void SettledBandUsesTheStableKeyAndSkipsCompletedDays()
    {
        var history = Make.History("pipeline-flows;day=2026-11-20");
        var units = Flows(Make.Settings(), Slot1010, history: history);

        Assert.Equal(
            new[] { "18", "19", "21", "22", "23", "24" }.Select(d => $"pipeline-flows;day=2026-11-{d}"),
            Keys(units, GaslyticsTier.FlowsSettled));
        Assert.All(units.Where(u => u.Tier == GaslyticsTier.FlowsSettled), u => Assert.True(u.Deferrable && !u.IsFill));

        // Without a readable history the band is still built (the load log skips done keys at BeginAsync).
        Assert.Equal(7, Flows(Make.Settings(), Slot1010).Count(u => u.Tier == GaslyticsTier.FlowsSettled));
    }

    [Fact]
    public void NoHotDayEverGetsASettledKey()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Slot1010);
        var units = Flows(s, Slot1010, Make.History(), VendorMin);

        foreach (var u in units.Where(u => u.Scope.From >= w.HotFrom && u.Scope.From <= w.RecentTo))
            Assert.Contains(";run=", u.Key);
    }

    [Fact]
    public void TheDailyPassIsGatedOnTheSlotHourNotTheStart()
    {
        var s = Make.Settings();
        var aggregates = new Dictionary<string, IReadOnlyList<DateTime>> { ["Monthly"] = new[] { new DateTime(2026, 12, 1) } };
        var gated = new[] { GaslyticsTier.FlowsHot, GaslyticsTier.FlowsAggregateHot, GaslyticsTier.FlowsThr, GaslyticsTier.FlowsAudit };

        // Slot 08:10, started 09:40: still before CorrectionHourCentral (9) by the slot.
        var early = Flows(s, Make.Today.AddHours(9).AddMinutes(40),
            Make.History(SettledKeys(VendorMin, new DateTime(2026, 11, 17))), VendorMin, aggregates,
            slotCentral: Make.Today.AddHours(8).AddMinutes(10));
        Assert.DoesNotContain(early, u => gated.Contains(u.Tier));

        var at9 = Flows(s, Make.Today.AddHours(9).AddMinutes(10),
            Make.History(SettledKeys(VendorMin, new DateTime(2026, 11, 17))), VendorMin, aggregates);
        Assert.All(gated, t => Assert.Contains(at9, u => u.Tier == t));

        // On demand bypasses the hour gate; keys stay the same shape.
        var onDemand = Flows(s, Make.Today.AddHours(6),
            Make.History(SettledKeys(VendorMin, new DateTime(2026, 11, 17))), VendorMin, aggregates, onDemand: true);
        Assert.All(gated, t => Assert.Contains(onDemand, u => u.Tier == t));
        Assert.Contains("pipeline-flows;thr;run=20261216", onDemand.Select(u => u.Key));
    }

    [Fact]
    public void FillIsOldestFirstPacedAndSharesTheSettledKey()
    {
        var s = Make.Settings();
        var history = Make.History("pipeline-flows;day=2026-11-05", "pipeline-flows;day=2026-11-10");
        var units = Flows(s, Slot1010, history: history, vendorMin: new DateTime(2026, 11, 1));

        var fill = units.Where(u => u.Tier == GaslyticsTier.FlowsFill).ToList();
        var expected = Enumerable.Range(0, 17).Select(i => new DateTime(2026, 11, 1).AddDays(i))
            .Where(d => d.Day is not (5 or 10)).Select(GaslyticsWorkUnitProvider.SettledDayKey).ToList();

        Assert.Equal(expected, fill.Select(u => u.Key));
        Assert.Equal("pipeline-flows;day=2026-11-01", fill[0].Key);
        Assert.Equal(fill.OrderBy(u => u.Scope.From).Select(u => u.Key), fill.Select(u => u.Key));
        Assert.All(fill, u => Assert.True(u.Deferrable && u.IsFill));

        // The fill comes last, so every other tier is served first under the soft cap (§4.5).
        var firstFill = units.FindIndex(u => u.Tier == GaslyticsTier.FlowsFill);
        Assert.All(units.Skip(firstFill), u => Assert.Equal(GaslyticsTier.FlowsFill, u.Tier));
    }

    [Fact]
    public void NoFillWithoutAReadableHistoryAVendorMinOrTheSwitch()
    {
        var s = Make.Settings();
        Assert.DoesNotContain(Flows(s, Slot1010, GaslyticsHistory.Unavailable, VendorMin), u => u.IsFill);
        Assert.DoesNotContain(Flows(s, Slot1010, Make.History(), vendorMin: null), u => u.IsFill);
        Assert.DoesNotContain(Flows(Make.Settings(x => x.FillSettledZone = false), Slot1010, Make.History(), VendorMin), u => u.IsFill);
    }

    [Fact]
    public void ThrWarmIsSplitAroundTheFillDaysInsideItsRange()
    {
        var s = Make.Settings();

        // Fill reads 2026-11-01..11-17, the tail of the THR range [09-17, 11-17]: THR keeps the part
        // the fill does not read, under a key naming its range, and the two never overlap.
        var overlapping = Flows(s, Slot1010, Make.History(), new DateTime(2026, 11, 1));
        var segment = Assert.Single(overlapping, u => u.Tier == GaslyticsTier.FlowsThr);
        Assert.Equal("pipeline-flows;thr;from=2026-09-17;to=2026-10-31;run=20261216", segment.Key);
        Assert.Equal(new DateTime(2026, 9, 17), segment.Scope.From);
        Assert.Equal(new DateTime(2026, 10, 31), segment.Scope.To);
        Assert.Equal(2_000 * 45, segment.Scope.Ceiling);
        GaslyticsWorkUnitProvider.AssertNoOverlap(overlapping);

        // A fill day in the middle splits the range in two.
        var hole = SettledKeys(VendorMin, new DateTime(2026, 11, 17)).Where(k => k != "pipeline-flows;day=2026-10-01").ToArray();
        var split = Flows(s, Slot1010, Make.History(hole), VendorMin).Where(u => u.Tier == GaslyticsTier.FlowsThr).ToList();
        Assert.Equal(new[]
        {
            "pipeline-flows;thr;from=2026-09-17;to=2026-09-30;run=20261216",
            "pipeline-flows;thr;from=2026-10-02;to=2026-11-17;run=20261216"
        }, split.Select(u => u.Key));

        // Fill only reads a day before the range: THR is built over [today-90, today-29].
        var completed = SettledKeys(VendorMin, new DateTime(2026, 11, 17)).Where(k => k != "pipeline-flows;day=2022-03-01").ToArray();
        var units = Flows(s, Slot1010, Make.History(completed), VendorMin);
        var thr = Assert.Single(units, u => u.Tier == GaslyticsTier.FlowsThr);
        Assert.Equal("pipeline-flows;thr;run=20261216", thr.Key);
        Assert.Equal(new DateTime(2026, 9, 17), thr.Scope.From);
        Assert.Equal(new DateTime(2026, 11, 17), thr.Scope.To);
        Assert.Equal("THR", thr.Scope.LocationTypeCode);
        Assert.Equal("pipeline-flows;day=2022-03-01", Assert.Single(units, u => u.Tier == GaslyticsTier.FlowsFill).Key);
    }

    [Fact]
    public void AggregatesAreHotUntilPeriodEndPlusTheSettleFloorThenSettledOnce()
    {
        var aggregates = new Dictionary<string, IReadOnlyList<DateTime>>
        {
            ["Weekly"] = new[] { new DateTime(2026, 11, 12), new DateTime(2026, 11, 19), new DateTime(2026, 12, 10) },
            ["Monthly"] = new[] { new DateTime(2026, 10, 1), new DateTime(2026, 11, 1), new DateTime(2026, 12, 1) },
            ["Seasonal"] = new[] { new DateTime(2026, 4, 1), new DateTime(2026, 11, 1) },
            ["Annual"] = new[] { new DateTime(2025, 1, 1), new DateTime(2026, 1, 1) }
        };

        var units = Flows(Make.Settings(), Slot1010, Make.History("pipeline-flows;freq=Weekly;day=2026-11-05"), null, aggregates);

        Assert.Equal(new[]
        {
            "pipeline-flows;freq=Weekly;day=2026-11-19;run=20261216",   // ends 11-25 = today-21: still hot
            "pipeline-flows;freq=Weekly;day=2026-12-10;run=20261216",
            "pipeline-flows;freq=Monthly;day=2026-11-01;run=20261216",
            "pipeline-flows;freq=Monthly;day=2026-12-01;run=20261216",
            "pipeline-flows;freq=Seasonal;day=2026-11-01;run=20261216",
            "pipeline-flows;freq=Annual;day=2026-01-01;run=20261216"
        }, Keys(units, GaslyticsTier.FlowsAggregateHot));

        // Cold periods, oldest first, under their stable settled key.
        Assert.Equal(new[]
        {
            "pipeline-flows;freq=Annual;day=2025-01-01",
            "pipeline-flows;freq=Seasonal;day=2026-04-01",
            "pipeline-flows;freq=Monthly;day=2026-10-01",
            "pipeline-flows;freq=Weekly;day=2026-11-12"
        }, Keys(units, GaslyticsTier.FlowsAggregateSettled));
        Assert.All(units.Where(u => u.Tier == GaslyticsTier.FlowsAggregateSettled), u => Assert.True(u.IsFill && u.Deferrable));
        Assert.All(units.Where(u => u.Tier == GaslyticsTier.FlowsAggregateHot), u => Assert.True(u.Deferrable && !u.IsFill));

        // A completed cold period is not re-read; without a history no cold period is built.
        var done = Flows(Make.Settings(), Slot1010, Make.History("pipeline-flows;freq=Monthly;day=2026-10-01"), null, aggregates);
        Assert.DoesNotContain("pipeline-flows;freq=Monthly;day=2026-10-01", done.Select(u => u.Key));
        Assert.DoesNotContain(Flows(Make.Settings(), Slot1010, GaslyticsHistory.Unavailable, null, aggregates),
            u => u.Tier == GaslyticsTier.FlowsAggregateSettled);

        // No discovery, no aggregate units (never a computed calendar).
        Assert.DoesNotContain(Flows(Make.Settings(), Slot1010, Make.History(), null, null),
            u => u.Tier is GaslyticsTier.FlowsAggregateHot or GaslyticsTier.FlowsAggregateSettled);
    }

    [Theory]
    [InlineData("Weekly", "2026-12-10", "2026-12-16")]
    [InlineData("Monthly", "2026-02-01", "2026-02-28")]
    [InlineData("Monthly", "2028-02-01", "2028-02-29")]
    [InlineData("Seasonal", "2026-04-01", "2026-10-31")]
    [InlineData("Seasonal", "2026-11-01", "2027-03-31")]
    [InlineData("Annual", "2026-01-01", "2026-12-31")]
    public void PeriodEndPerFrequency(string frequency, string start, string end) =>
        Assert.Equal(DateTime.Parse(end), GaslyticsTime.PeriodEnd(DateTime.Parse(start), frequency));

    [Theory]
    [InlineData("Seasonal", "2026-05-01")]
    [InlineData("Quarterly", "2026-01-01")]
    public void AnUnknownPeriodShapeNeverEndsSoItStaysHot(string frequency, string start) =>
        Assert.Equal(DateTime.MaxValue.Date, GaslyticsTime.PeriodEnd(DateTime.Parse(start), frequency));

    // ---- audit (O4) -----------------------------------------------------------------------------

    /// <summary>
    /// Over any 182 consecutive slot dates, every settled day that stays inside the audit window is
    /// re-read EXACTLY once, under <c>;audit=&lt;slot date&gt;</c>, and each run audits ~10 days.
    /// </summary>
    [Fact]
    public void TheAuditCoversEachSettledDayExactlyOncePerCycle()
    {
        var s = Make.Settings(x => x.FillSettledZone = false);
        var first = Make.Today;
        var counts = new Dictionary<DateTime, int>();

        for (var i = 0; i < 182; i++)
        {
            var slot = first.AddDays(i).AddHours(10).AddMinutes(10);
            var w = Make.Windows(s, slot);
            var audit = Flows(s, slot, Make.History(), VendorMin).Where(u => u.Tier == GaslyticsTier.FlowsAudit).ToList();

            Assert.InRange(audit.Count, 9, 11);
            foreach (var u in audit)
            {
                var d = u.Scope.From!.Value;
                Assert.Equal($"pipeline-flows;day={GaslyticsTime.Iso(d)};audit={GaslyticsTime.Compact(slot.Date)}", u.Key);
                Assert.InRange(d, VendorMin.AddDays(30), w.AuditTo);
                Assert.True(u.Deferrable && !u.IsFill);
                counts[d] = counts.GetValueOrDefault(d) + 1;
            }
        }

        // Days inside the window on all 182 runs: [VendorMin+30, first-91].
        for (var d = VendorMin.AddDays(30); d <= first.AddDays(-91); d = d.AddDays(1))
            Assert.True(counts.GetValueOrDefault(d) == 1, $"{GaslyticsTime.Iso(d)} was audited {counts.GetValueOrDefault(d)} time(s) in one cycle.");
    }

    [Fact]
    public void TheAuditPhaseFollowsTheSlotDateNotTheStart()
    {
        var s = Make.Settings(x => x.FillSettledZone = false);
        // Slot 23:10 on 12-15, started 00:25 on 12-16: same phase as any 12-15 slot.
        var crossed = Flows(s, Make.Today.AddMinutes(25), Make.History(), VendorMin,
                slotCentral: Make.Today.AddDays(-1).AddHours(23).AddMinutes(10))
            .Where(u => u.Tier == GaslyticsTier.FlowsAudit).ToList();
        var sameDay = Flows(s, Make.Today.AddDays(-1).AddHours(10), Make.History(), VendorMin)
            .Where(u => u.Tier == GaslyticsTier.FlowsAudit).ToList();

        Assert.NotEmpty(crossed);
        Assert.All(crossed, u => Assert.EndsWith(";audit=20261215", u.Key));
        Assert.Equal(sameDay.Select(u => u.Key), crossed.Select(u => u.Key));
    }

    [Fact]
    public void TheAuditIsOffWithACycleOfZeroOrWithoutVendorMin()
    {
        Assert.DoesNotContain(Flows(Make.Settings(x => { x.AuditCycleDays = 0; x.FillSettledZone = false; }), Slot1010, Make.History(), VendorMin),
            u => u.Tier == GaslyticsTier.FlowsAudit);
        Assert.DoesNotContain(Flows(Make.Settings(x => x.FillSettledZone = false), Slot1010, Make.History(), null),
            u => u.Tier == GaslyticsTier.FlowsAudit);
    }

    [Fact]
    public void TheAuditNeverRereadsADayTheFillReads()
    {
        var units = Flows(Make.Settings(), Slot1010, Make.History(), VendorMin);
        Assert.DoesNotContain(units, u => u.Tier == GaslyticsTier.FlowsAudit);
        GaslyticsWorkUnitProvider.AssertNoOverlap(units);
    }

    // ---- overlap and ordering -------------------------------------------------------------------

    [Fact]
    public void AFullRunHasNoOverlappingScopesNoRepeatedKeyAndRunsTheTiersInDesignOrder()
    {
        var aggregates = new Dictionary<string, IReadOnlyList<DateTime>>
        {
            ["Weekly"] = new[] { new DateTime(2026, 11, 12), new DateTime(2026, 12, 10) },
            ["Monthly"] = new[] { new DateTime(2026, 10, 1), new DateTime(2026, 12, 1) }
        };
        var completed = SettledKeys(VendorMin, new DateTime(2026, 11, 17)).Where(k => k != "pipeline-flows;day=2022-03-01").ToArray();
        var units = Flows(Make.Settings(), Slot1010, Make.History(completed), VendorMin, aggregates);

        foreach (var t in Enum.GetValues<GaslyticsTier>().Where(t => t.ToString().StartsWith("Flows", StringComparison.Ordinal)))
            Assert.Contains(units, u => u.Tier == t);

        Assert.Equal(units.Count, units.Select(u => u.Key).Distinct(StringComparer.Ordinal).Count());
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
                Assert.False(units[i].Scope.Overlaps(units[j].Scope), $"'{units[i].Key}' overlaps '{units[j].Key}'.");

        // §4.5: Recent, Far future, Hot, Settled, Aggregates, THR, Audit, Fill.
        Assert.Equal(units.Select(u => u.Tier).OrderBy(t => t), units.Select(u => u.Tier));
    }

    [Fact]
    public void TheOverlapAssertionCatchesAProgrammingError()
    {
        var a = Make.Unit(GaslyticsScope.FlowsDay(Make.Today, false, false), key: "a");
        var b = Make.Unit(GaslyticsScope.FlowsThr(Make.Today.AddDays(-3), Make.Today), key: "b");
        var c = Make.Unit(GaslyticsScope.FlowsDay(Make.Today.AddDays(-9), false, false), key: "a");

        Assert.Contains("overlap", Assert.Throws<InvalidOperationException>(() => GaslyticsWorkUnitProvider.AssertNoOverlap(new[] { a, b })).Message);
        Assert.Contains("appears twice", Assert.Throws<InvalidOperationException>(() => GaslyticsWorkUnitProvider.AssertNoOverlap(new[] { a, c })).Message);
    }

    /// <summary>
    /// An operator who widens the Recent window into the settled band must get either a validation
    /// error or a run whose units still do not overlap; never a flows endpoint that cannot build its
    /// units on every run.
    /// </summary>
    [Fact]
    public void AWidenedRecentWindowIsRejectedOrStillYieldsDisjointUnits()
    {
        var s = Make.Settings(x =>
        {
            x.RecentDaysBack = 25;
            x.ConnectionString = "Server=never-opened;Database=Gaslytics";   // so Validate() judges only the window
        });
        if (s.Validate().Any(e => e.Contains("RecentDaysBack", StringComparison.Ordinal))) return;

        Assert.Empty(s.Validate());
        var units = Flows(s, Slot1010, Make.History());
        GaslyticsWorkUnitProvider.AssertNoOverlap(units);
    }

    // ---- market balances (§4.2) -----------------------------------------------------------------

    [Fact]
    public void BalancesRecentAndWeeklyKeys()
    {
        var s = Make.Settings();
        var units = new GaslyticsWorkUnitProvider(s).BuildBalances(Make.Windows(s, Slot1010));

        var recent = units.Where(u => u.Tier == GaslyticsTier.BalancesRecent).ToList();
        Assert.Equal(new[] { "Daily", "Weekly", "Monthly", "Seasonal", "Annual" }
            .Select(f => $"market-balances-data;freq={f};recent;slot=20261216-08"), recent.Select(u => u.Key));
        Assert.All(recent, u =>
        {
            Assert.False(u.Deferrable);
            Assert.Equal(new DateTime(2025, 11, 12), u.Scope.From);
            Assert.Null(u.Scope.To);
            Assert.Equal(5_000 * 431, u.Scope.Ceiling);
        });

        // The first weekly refresh is the backfill: every calendar year from 2005, clipped at today-400.
        var weekly = units.Where(u => u.Tier == GaslyticsTier.BalancesWeekly).ToList();
        Assert.Equal(21 * 5, weekly.Count);
        Assert.Equal("market-balances-data;freq=Daily;year=2005;week=20261212", weekly[0].Key);
        var last = weekly.Single(u => u.Key == "market-balances-data;freq=Annual;year=2025;week=20261212");
        Assert.Equal(new DateTime(2025, 1, 1), last.Scope.From);
        Assert.Equal(new DateTime(2025, 11, 11), last.Scope.To);
        Assert.All(weekly, u => Assert.True(u.Deferrable && !u.IsFill));
        Assert.DoesNotContain(units, u => u.Key.Contains(";run=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(5, "20261215-17")]   // before the first read hour: yesterday's last read
    [InlineData(8, "20261216-08")]
    [InlineData(9, "20261216-08")]   // a failed 08:10 read retries at 09:10 under the SAME key
    [InlineData(16, "20261216-08")]
    [InlineData(17, "20261216-17")]
    [InlineData(23, "20261216-17")]
    public void BalancesRecentSlotIsTheLatestReadHourAtOrBeforeTheSlot(int hour, string token)
    {
        var s = Make.Settings();
        var units = new GaslyticsWorkUnitProvider(s).BuildBalances(Make.Windows(s, Make.Today.AddHours(hour).AddMinutes(10)));
        Assert.Contains($"market-balances-data;freq=Daily;recent;slot={token}", units.Select(u => u.Key));
    }

    [Theory]
    [InlineData("2026-12-18 23:10", false, "20261212")] // Friday: last Saturday
    [InlineData("2026-12-19 09:10", false, "20261212")] // Saturday before 10:00: last week's units continue
    [InlineData("2026-12-19 10:10", false, "20261219")] // Saturday from 10:00: the new refresh starts
    [InlineData("2026-12-20 05:10", false, "20261219")] // Sunday
    [InlineData("2026-12-19 06:00", true, "20261219")]  // on demand bypasses the hour gate
    public void BalancesWeeklyKeyIsTheLatestRefreshStart(string slot, bool onDemand, string week)
    {
        var s = Make.Settings();
        var units = new GaslyticsWorkUnitProvider(s).BuildBalances(Make.Windows(s, DateTime.Parse(slot), null, onDemand));
        Assert.All(units.Where(u => u.Tier == GaslyticsTier.BalancesWeekly), u => Assert.EndsWith($";week={week}", u.Key));
    }

    // ---- the two clocks -------------------------------------------------------------------------

    [Fact]
    public void SlotDecidesTokensAndGatesStartDecidesWindowsAndDateFromToAreIgnored()
    {
        var s = Make.Settings();
        // Slot 23:10 on 12-15; the run actually started 00:25 on 12-16. The host's DateFrom/DateTo
        // are set to something absurd and must change nothing.
        var ctx = Make.Context(Make.Today.AddMinutes(25), Make.Today.AddDays(-1).AddHours(23).AddMinutes(10),
            dateFrom: new DateTime(2020, 1, 1), dateTo: new DateTime(2020, 1, 31));
        var w = new GaslyticsWindows(s, ctx);
        var provider = new GaslyticsWorkUnitProvider(s);

        Assert.Equal(Make.Today, w.Today);
        Assert.Equal(23, w.Slot.Hour);
        Assert.True(w.DailyPass);

        Assert.Equal("modeled-demand-forecast;run=2026121523", provider.BuildForecast(w)[0].Key);

        var flows = provider.BuildFlows(w, new GaslyticsFlowsInputs(GaslyticsHistory.Unavailable, null, null));
        Assert.Equal("pipeline-flows;day=2026-12-13;run=2026121523", flows.First(u => u.Tier == GaslyticsTier.FlowsRecent).Key);
        Assert.Equal("pipeline-flows;day=2026-11-25;run=20261215", flows.First(u => u.Tier == GaslyticsTier.FlowsHot).Key);

        var balances = provider.BuildBalances(w);
        Assert.Contains("market-balances-data;freq=Daily;recent;slot=20261215-17", balances.Select(u => u.Key));
        Assert.Equal(new DateTime(2025, 11, 12), balances.First().Scope.From);
    }

    [Fact]
    public void WithoutADispatcherSlotTheStartIsTheSlot()
    {
        var w = new GaslyticsWindows(Make.Settings(), Make.Context(Slot1010));
        Assert.Equal(Slot1010, w.Slot);
        Assert.Equal(Slot1010, w.StartCentral);
    }

    // ---- DST (2026-11-01 fall-back, 2026-03-08 spring-forward) ----------------------------------

    public static TheoryData<string> DstDays() => new() { "2026-11-01", "2026-03-08" };

    /// <summary>
    /// The 19 dispatcher slots of a DST day (cron <c>10 5-23 * * *</c> Central), given as UTC as the
    /// host passes them, produce 19 distinct hourly tokens named by the Central wall-clock hour.
    /// </summary>
    [Theory]
    [MemberData(nameof(DstDays))]
    public void EveryDispatcherSlotOfADstDayGetsItsOwnCentralHourToken(string day)
    {
        var s = Make.Settings();
        var date = DateTime.Parse(day);
        var keys = new List<string>();

        for (var h = 5; h <= 23; h++)
        {
            var utc = Make.Utc(date.AddHours(h).AddMinutes(10));
            var ctx = new DataLoader.Core.Abstractions.LoaderRunContext
            {
                RunId = Guid.NewGuid(),
                StartedAtUtc = utc,
                ScheduledAt = new DateTimeOffset(utc, TimeSpan.Zero),
                CancellationToken = CancellationToken.None
            };
            var w = new GaslyticsWindows(s, ctx);
            Assert.Equal(date, w.Today);
            keys.Add(new GaslyticsWorkUnitProvider(s).BuildForecast(w)[0].Key);
        }

        Assert.Equal(Enumerable.Range(5, 19).Select(h => $"modeled-demand-forecast;run={date:yyyyMMdd}{h:00}"), keys);
    }

    [Fact]
    public void TheDstOffsetDecidesWhichCentralHourAndDayAUtcStartBelongsTo()
    {
        var s = Make.Settings();
        GaslyticsWindows At(DateTime utc) => new(s, new DataLoader.Core.Abstractions.LoaderRunContext
        {
            RunId = Guid.NewGuid(), StartedAtUtc = utc, CancellationToken = CancellationToken.None
        });

        // 2026-11-01 is CST (-6) after 02:00: 11:10 UTC is 05:10 Central, not 06:10.
        Assert.Equal("modeled-demand-forecast;run=2026110105",
            new GaslyticsWorkUnitProvider(s).BuildForecast(At(new DateTime(2026, 11, 1, 11, 10, 0)))[0].Key);
        // 05:30 UTC on 11-02 is 23:30 CST on 11-01 (CDT would make it 00:30 on 11-02).
        Assert.Equal(new DateTime(2026, 11, 1), At(new DateTime(2026, 11, 2, 5, 30, 0)).Today);

        // 2026-03-08 is CDT (-5) after 02:00: 10:10 UTC is 05:10 Central.
        Assert.Equal("modeled-demand-forecast;run=2026030805",
            new GaslyticsWorkUnitProvider(s).BuildForecast(At(new DateTime(2026, 3, 8, 10, 10, 0)))[0].Key);
        // 05:30 UTC on 03-09 is 00:30 CDT on 03-09 (CST would make it 23:30 on 03-08).
        Assert.Equal(new DateTime(2026, 3, 9), At(new DateTime(2026, 3, 9, 5, 30, 0)).Today);
        // 05:30 UTC on 03-08 is still 23:30 CST on 03-07.
        Assert.Equal(new DateTime(2026, 3, 7), At(new DateTime(2026, 3, 8, 5, 30, 0)).Today);
    }

    [Theory]
    [MemberData(nameof(DstDays))]
    public void ADstDayIsOneFlowDayWithOneSettledKey(string day)
    {
        var date = DateTime.Parse(day);
        var s = Make.Settings();
        // Run 22 days later: the DST day is in the settled band.
        var units = Flows(s, date.AddDays(22).AddHours(10), history: Make.History());
        var unit = Assert.Single(units, u => u.Scope.From == date);
        Assert.Equal(GaslyticsTier.FlowsSettled, unit.Tier);
        Assert.Equal($"pipeline-flows;day={day}", unit.Key);
        Assert.Equal($"flowDate = \"{day}\" AND dateFrequency = \"Daily\"", unit.Scope.Filter);
    }
}
