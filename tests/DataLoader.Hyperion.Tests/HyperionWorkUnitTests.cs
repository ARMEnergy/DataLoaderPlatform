using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Hyperion.Tests;

/// <summary>Work units per mode (docs/design/Hyperion.md §4): windows, resume keys, gates, backfill.</summary>
public class HyperionWorkUnitTests
{
    // Wednesday 2026-12-02, 05:15 Central - the legacy daily run's time.
    private static readonly DateTime Wed0515 = new(2026, 12, 2, 5, 15, 0);

    private static List<HyperionWorkUnit> Units(string endpoint, DateTime startCentral, DateTime? slotCentral = null,
        Action<HyperionSettings>? tweak = null) =>
        new HyperionWorkUnitProvider(Make.Endpoint(endpoint), Make.Settings(tweak), NullLogger.Instance)
            .Build(Make.Run(startCentral, slotCentral));

    [Fact]
    public void DailyProductionReadsSixteenDaysUnderAnHourlyKey()
    {
        var u = Assert.Single(Units("dailyproduction", Wed0515));
        Assert.Equal(new DateTime(2026, 11, 17), u.From);
        Assert.Equal(new DateTime(2026, 12, 2), u.To);
        Assert.Equal("dailyproduction;days=2026-11-17..2026-12-02;run=2026120205", u.Key);
        Assert.True(u.EmptyFails);
    }

    [Theory]
    [InlineData(4, 0)]    // before EarliestHourCentral
    [InlineData(5, 1)]
    [InlineData(18, 1)]
    [InlineData(20, 1)]   // IntradayLastHourCentral
    [InlineData(21, 0)]
    public void DailyProductionRunsOnlyInsideItsCentralHours(int hour, int expected) =>
        Assert.Equal(expected, Units("dailyproduction", new DateTime(2026, 12, 2, hour, 15, 0)).Count);

    [Theory]
    [InlineData("rigs", 10, "2026-11-22")]
    [InlineData("fraccrews", 10, "2026-11-22")]
    [InlineData("dailyfrackedfeet", 10, "2026-11-22")]
    [InlineData("ducsbyoperator", 30, "2026-11-02")]
    [InlineData("completions", 60, "2026-10-03")]
    [InlineData("wells", 365, "2025-12-02")]
    public void DailyWindowEndpointsReadTheirCorrectionWindowOnceADay(string endpoint, int back, string from)
    {
        var u = Assert.Single(Units(endpoint, Wed0515));
        Assert.Equal(DateTime.Parse(from), u.From);
        Assert.Equal(new DateTime(2026, 12, 2), u.To);
        Assert.Equal((u.To!.Value - u.From!.Value).Days, back);
        Assert.Equal($"{endpoint};days={from}..2026-12-02;run=20261202", u.Key);
        Assert.True(u.EmptyFails);

        // Every later run that day builds the SAME key, so the load log skips it once done.
        Assert.Equal(u.Key, Assert.Single(Units(endpoint, new DateTime(2026, 12, 2, 21, 15, 0))).Key);
    }

    [Fact]
    public void TheDaysBackSettingWidensButTheEndpointFloorWins()
    {
        Assert.Equal(new DateTime(2026, 11, 12), Units("rigs", Wed0515, tweak: s => s.DaysBack = 20).Single().From);
        // ducsbyoperator's floor is 30; DaysBack 20 cannot narrow it.
        Assert.Equal(new DateTime(2026, 11, 2), Units("ducsbyoperator", Wed0515, tweak: s => s.DaysBack = 20).Single().From);
    }

    [Fact]
    public void NoDailyUnitBeforeFiveCentral()
    {
        foreach (var e in HyperionDescriptors.All)
            Assert.Empty(Units(e.Name, new DateTime(2026, 12, 2, 4, 59, 0)));
    }

    [Fact]
    public void LongTermForecastIsADailySnapshotWithoutDates()
    {
        var u = Assert.Single(Units("longtermforecast", Wed0515));
        Assert.Null(u.From);
        Assert.Null(u.To);
        Assert.Equal("longtermforecast;run=20261202", u.Key);
        Assert.True(u.EmptyFails);
    }

    [Fact]
    public void ShortTermForecastAsksForTheCurrentMonthDaily()
    {
        var u = Assert.Single(Units("shorttermforecast", Wed0515));
        Assert.Equal(new DateTime(2026, 12, 1), u.From);
        Assert.Equal(new DateTime(2026, 12, 1), u.To);
        Assert.Equal("shorttermforecast;month=2026-12;run=20261202", u.Key);
    }

    [Fact]
    public void ProductionByWellRereadsSevenMonthsUnderTheWeekOfTheLastSaturday()
    {
        var units = Units("productionbywell", Wed0515);
        Assert.Equal(7, units.Count);
        Assert.Equal(
            new[] { "2026-06", "2026-07", "2026-08", "2026-09", "2026-10", "2026-11", "2026-12" },
            units.Select(u => HyperionTime.Month(u.From!.Value)));
        Assert.All(units, u => Assert.Equal(u.From, u.To));
        Assert.All(units, u => Assert.EndsWith(";week=20261128", u.Key));   // Saturday 2026-11-28
        Assert.Equal("productionbywell;month=2026-06;week=20261128", units[0].Key);

        // The newest two months are still filling (2026-11 was 40k placeholders on 12-02).
        Assert.Equal(new[] { true, true, true, true, true, false, false }, units.Select(u => u.EmptyFails));
    }

    [Fact]
    public void TheProductionWeekRollsOverOnSaturday()
    {
        Assert.EndsWith(";week=20261128", Units("productionbywell", new DateTime(2026, 12, 4, 5, 0, 0))[0].Key);  // Friday
        Assert.EndsWith(";week=20261205", Units("productionbywell", new DateTime(2026, 12, 5, 5, 0, 0))[0].Key);  // Saturday
    }

    [Fact]
    public void RunTokensFollowTheSlotWhileWindowsFollowTheStart()
    {
        // Dispatcher slot 18:15 on 12-02, process started late at 00:05 on 12-03.
        var u = Assert.Single(Units("dailyproduction", new DateTime(2026, 12, 3, 0, 5, 0), new DateTime(2026, 12, 2, 18, 15, 0)));
        Assert.EndsWith(";run=2026120218", u.Key);
        Assert.Equal(new DateTime(2026, 12, 3), u.To);
    }

    [Fact]
    public void BackfillAddsSettledChunksWithoutARunToken()
    {
        var units = Units("fraccrews", Wed0515, tweak: s =>
        {
            s.BackfillFrom = new DateTime(2026, 11, 1);
            s.BackfillTo = new DateTime(2026, 12, 2);
        });

        Assert.Equal(3, units.Count);   // the scheduled unit + two 30-day chunks
        Assert.Equal("fraccrews;days=2026-11-01..2026-11-30", units[1].Key);
        Assert.Equal("fraccrews;days=2026-12-01..2026-12-02", units[2].Key);
        Assert.False(units[1].EmptyFails);
    }

    [Fact]
    public void BackfillIsNotGatedByTheHourAndStopsAtToday()
    {
        var units = Units("rigs", new DateTime(2026, 12, 2, 2, 0, 0), tweak: s =>
        {
            s.BackfillFrom = new DateTime(2026, 11, 25);
            s.BackfillTo = new DateTime(2027, 1, 1);
        });
        Assert.Equal("rigs;days=2026-11-25..2026-12-02", Assert.Single(units).Key);
    }

    [Fact]
    public void BackfillEndpointsRestrictsWhichEndpointsBackfill()
    {
        void Tweak(HyperionSettings s)
        {
            s.BackfillFrom = new DateTime(2025, 10, 1);
            s.BackfillTo = new DateTime(2026, 12, 2);
            s.BackfillEndpoints = new List<string> { "ProductionByWell" };   // table name works too
        }

        Assert.Single(Units("fraccrews", Wed0515, tweak: Tweak));

        var pbw = Units("productionbywell", Wed0515, tweak: Tweak);
        var settled = pbw.Where(u => !u.Key.Contains(";week=")).ToList();
        // 2025-10 .. 2026-05: the months before the hot range (2026-06 onwards is re-read weekly).
        Assert.Equal(8, settled.Count);
        Assert.Equal("productionbywell;month=2025-10", settled[0].Key);
        Assert.Equal("productionbywell;month=2026-05", settled[^1].Key);
        // Read once under a settled key: an empty answer must fail, or the month is lost for good.
        Assert.All(settled, u => Assert.True(u.EmptyFails));
    }

    [Fact]
    public void ProductionMonthsBeforeTheVendorsHistoryMayBeEmpty()
    {
        var units = Units("productionbywell", Wed0515, tweak: s =>
        {
            s.BackfillFrom = new DateTime(2017, 11, 1);
            s.BackfillTo = new DateTime(2018, 2, 28);
        }).Where(u => !u.Key.Contains(";week=")).ToList();

        Assert.Equal(new[] { false, false, true, true }, units.Select(u => u.EmptyFails));   // 2017-11, 12 | 2018-01, 02
    }

    [Theory]
    [InlineData("longtermforecast")]
    [InlineData("shorttermforecast")]
    public void SnapshotEndpointsIgnoreABackfill(string endpoint)
    {
        var units = Units(endpoint, Wed0515, tweak: s =>
        {
            s.BackfillFrom = new DateTime(2026, 1, 1);
            s.BackfillTo = new DateTime(2026, 12, 2);
        });
        Assert.Single(units);
    }

    [Fact]
    public void HalfABackfillWindowFailsLoudly()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Units("rigs", Wed0515, tweak: s => s.BackfillFrom = new DateTime(2026, 11, 1)));
        Assert.Contains("BOTH", ex.Message);
    }

    [Fact]
    public void TheHostsDefaultRunWindowIsIgnored()
    {
        // The host sets DateFrom/DateTo on EVERY run (DefaultDaysBackStart 90); honouring it made
        // every GridStatusIO run a 91-day backfill.
        var ctx = Make.Run(Wed0515);
        var withWindow = new DataLoader.Core.Abstractions.LoaderRunContext
        {
            RunId = ctx.RunId, StartedAtUtc = ctx.StartedAtUtc, CancellationToken = ctx.CancellationToken,
            DateFrom = new DateTime(2026, 9, 3), DateTo = new DateTime(2026, 12, 2)
        };
        var units = new HyperionWorkUnitProvider(Make.Endpoint("rigs"), Make.Settings(), NullLogger.Instance).Build(withWindow);
        Assert.Equal(new DateTime(2026, 11, 22), Assert.Single(units).From);
    }

    [Fact]
    public void NoEndpointEverBuildsAReversedWindow()
    {
        // The vendor answers a reversed range with 200 and nothing - indistinguishable from empty.
        for (var day = new DateTime(2026, 1, 1); day < new DateTime(2027, 1, 1); day = day.AddDays(7))
            foreach (var e in HyperionDescriptors.All)
                foreach (var u in Units(e.Name, day.AddHours(6), tweak: s =>
                         {
                             s.BackfillFrom = day.AddDays(-45);
                             s.BackfillTo = day;
                         }))
                    if (u.From is not null) Assert.True(u.From <= u.To, $"{u.Key}: reversed window");
    }

    [Fact]
    public void EveryKeyIsUniqueWithinARun()
    {
        foreach (var e in HyperionDescriptors.All)
        {
            var keys = Units(e.Name, Wed0515, tweak: s =>
            {
                s.BackfillFrom = new DateTime(2025, 1, 1);
                s.BackfillTo = new DateTime(2026, 12, 2);
            }).Select(u => u.Key).ToList();
            Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        }
    }
}
