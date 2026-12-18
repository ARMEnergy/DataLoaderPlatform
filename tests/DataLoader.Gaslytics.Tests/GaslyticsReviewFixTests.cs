using DataLoader.Core.Abstractions;
using DataLoader.Core.Configuration;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// The review fixes of 2026-12-16: probe answers are checked against their own question (P2 for
/// probes), the THR warm range is split around fill days, <c>RecentDaysBack</c> and
/// <c>VendorHistoryMarginDays</c> are validated and clamped, and writers come from the shared
/// <see cref="IStagedScopeWriterFactory"/>.
/// </summary>
public class GaslyticsReviewFixTests
{
    private static readonly DateTime Slot = Make.Today.AddHours(10).AddMinutes(10);
    private static readonly DateTime VendorMin = new(2021, 12, 16);

    private static GaslyticsProbe Probe(StubHandler http) => new(Make.Api(http, Make.Settings()), NullLogger.Instance);

    // ---- VendorMin: every date must lie within the filter's own bound -----------------------------------

    [Fact]
    public async Task VendorMinAcceptsADateExactlyAtItsBound()
    {
        var bound = GaslyticsProbe.VendorMinBound(Make.Today);
        Assert.Equal(new DateTime(2022, 2, 14), bound);   // today - 5y + 60d

        var http = new StubHandler((_, _) => Http.Ok(Vendor.GroupBy(new[] { VendorMin, bound })));
        Assert.Equal(VendorMin, await Probe(http).VendorMinAsync(Make.Today, CancellationToken.None));
    }

    [Theory]
    [InlineData("2022-02-15")]   // one day past the bound
    [InlineData("2026-12-16")]   // an ignored filter: every Daily day up to today
    public async Task VendorMinFailsWhenAnyReturnedDateIsPastTheFilterBound(string late)
    {
        var http = new StubHandler((_, _) => Http.Ok(Vendor.GroupBy(new[] { VendorMin, new DateTime(2022, 1, 3), DateTime.Parse(late) })));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Probe(http).VendorMinAsync(Make.Today, CancellationToken.None));

        Assert.Contains("beyond the filter's bound 2022-02-14", ex.Message);
        Assert.Contains(late, ex.Message);
    }

    // ---- VendorMin: and no date older than the vendor's rolling Daily window -----------------------------

    [Fact]
    public async Task VendorMinAcceptsADateExactlyAtItsLowerBound()
    {
        var lower = GaslyticsProbe.VendorMinLowerBound(Make.Today);
        Assert.Equal(new DateTime(2021, 11, 16), lower);   // today - 5y - 30d (named constants, not settings)

        var http = new StubHandler((_, _) => Http.Ok(Vendor.GroupBy(new[] { lower, VendorMin })));
        Assert.Equal(lower, await Probe(http).VendorMinAsync(Make.Today, CancellationToken.None));
    }

    /// <summary>
    /// If the vendor ignores only the <c>dateFrequency</c> part of the filter, the 2007+ aggregate dates
    /// come back, all under the upper bound; VendorMin must not become 2007.
    /// </summary>
    [Theory]
    [InlineData("2021-11-15")]   // one day before the lower bound
    [InlineData("2007-01-01")]   // the aggregates' first month-start
    public async Task VendorMinFailsWhenTheEarliestDateIsOlderThanTheDailyWindow(string early)
    {
        var http = new StubHandler((_, _) => Http.Ok(Vendor.GroupBy(new[] { DateTime.Parse(early), VendorMin })));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Probe(http).VendorMinAsync(Make.Today, CancellationToken.None));

        Assert.Contains($"earliest date {early} is before 2021-11-16", ex.Message);
        Assert.Contains("dateFrequency filter was not applied", ex.Message);
    }

    // ---- aggregate discovery: every date must fit its frequency's calendar -------------------------------

    [Theory]
    [InlineData("Weekly", "2026-12-03,2026-12-10,2026-12-17")]           // one weekday (Thursday)
    [InlineData("Weekly", "2026-12-07,2026-12-14")]                      // any ONE weekday is accepted
    [InlineData("Monthly", "2026-10-01,2026-11-01,2026-12-01")]
    [InlineData("Seasonal", "2026-04-01,2026-11-01")]
    [InlineData("Annual", "2025-01-01,2026-01-01")]
    [InlineData("Weekly", "")]
    public async Task DiscoveryAcceptsDatesThatFitTheFrequencysCalendar(string frequency, string dates)
    {
        var list = dates.Length == 0 ? Array.Empty<DateTime>() : dates.Split(',').Select(DateTime.Parse).ToArray();
        var http = new StubHandler((_, _) => Http.Ok(Vendor.GroupBy(list)));

        var periods = await Probe(http).DiscoverAggregatesAsync(frequency, CancellationToken.None);

        Assert.Equal(list.OrderBy(d => d), periods);
    }

    [Theory]
    [InlineData("Weekly", "2026-12-03,2026-12-09", "Weekly periods share one weekday")]
    [InlineData("Monthly", "2026-11-01,2026-12-02", "not the 1st of a month")]
    [InlineData("Seasonal", "2026-04-01,2026-05-01", "neither 04-01 nor 11-01")]
    [InlineData("Seasonal", "2026-11-02", "neither 04-01 nor 11-01")]
    [InlineData("Annual", "2026-01-01,2026-07-01", "not 01-01")]
    [InlineData("Monthly", "2026-12-01,2026-12-02,2026-12-03,2026-12-04", "not the 1st of a month")]   // an ignored filter: Daily days
    public async Task DiscoveryFailsUnlessEveryDateFitsTheCalendar(string frequency, string dates, string reason)
    {
        var http = new StubHandler((_, _) => Http.Ok(Vendor.GroupBy(dates.Split(',').Select(DateTime.Parse))));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Probe(http).DiscoverAggregatesAsync(frequency, CancellationToken.None));

        Assert.Contains(reason, ex.Message);
        Assert.Contains($"dateFrequency = \"{frequency}\"", ex.Message);
    }

    [Fact]
    public void AnUnknownFrequencyIsNotJudged() =>
        Assert.Null(GaslyticsProbe.CalendarViolation("Quarterly", new[] { new DateTime(2026, 2, 17) }));

    /// <summary>
    /// In the pipeline a failed discovery fails only that frequency (no calendar fallback), and a
    /// VendorMin probe that fails its bound check builds no Fill or Audit units AND is a failed unit
    /// (so the run's status, the failure email and the watchdog see it); every tier that does not
    /// depend on VendorMin still runs.
    /// </summary>
    [Fact]
    public async Task AFailedProbeCostsOnlyWhatDependsOnIt()
    {
        var s = Make.Settings();
        var http = new StubHandler((r, _) =>
        {
            var filter = r.Query("filter")!;
            if (filter.Contains("flowDate <=")) return Http.Ok(Vendor.GroupBy(new[] { VendorMin, Make.Today }));   // past its bound
            if (filter.Contains("Weekly")) return Http.Ok(Vendor.GroupBy(new[] { new DateTime(2026, 12, 10) }));
            if (filter.Contains("Monthly")) return Http.Ok(Vendor.GroupBy(new[] { new DateTime(2026, 12, 1), new DateTime(2026, 12, 2) }));
            if (filter.Contains("Seasonal")) return Http.Ok(Vendor.GroupBy(new[] { new DateTime(2026, 11, 1) }));
            if (filter.Contains("Annual")) return Http.Ok(Vendor.GroupBy(new[] { new DateTime(2026, 1, 1) }));
            throw new InvalidOperationException($"unexpected request {r.Uri}");
        });
        var log = new ListLogger();
        var api = Make.Api(http, s, log);
        var loadLog = new FakeLoadLog(_ => true);   // every unit "done": no page is ever requested
        var pipeline = new GaslyticsPipeline(GaslyticsDescriptors.PipelineFlows, new GaslyticsWorkUnitProvider(s),
            new GaslyticsSourceReader(GaslyticsDescriptors.PipelineFlows, api,
                new FakeStagedScopeWriter(GaslyticsDescriptors.PipelineFlows.StagedTable, new List<string>()), s, log),
            new GaslyticsProbe(api, log), history: null, new GaslyticsRequestMeter(), new GaslyticsRunGuard(), loadLog, s, log);

        var result = await pipeline.ExecuteAsync(Make.Context(Slot));

        Assert.False(result.Success);
        Assert.Equal(2, result.WorkUnitsFailed);
        var vendorMin = Assert.Single(result.FailedUnits, f => f.Key == "pipeline-flows;vendormin");
        Assert.Contains("beyond the filter's bound", vendorMin.ErrorText);
        var failed = Assert.Single(result.FailedUnits, f => f.Key == "pipeline-flows;discovery;freq=Monthly");
        Assert.Contains("not the 1st of a month", failed.ErrorText);
        Assert.Contains("pipeline-flows;day=2026-12-16;run=2026121610", loadLog.Begun);   // Recent still ran
        Assert.Contains("pipeline-flows;thr;run=20261216", loadLog.Begun);                // THR does not need VendorMin

        var begun = loadLog.Begun.ToList();
        Assert.Contains("pipeline-flows;freq=Weekly;day=2026-12-10;run=20261216", begun);
        Assert.Contains("pipeline-flows;freq=Seasonal;day=2026-11-01;run=20261216", begun);
        Assert.Contains("pipeline-flows;freq=Annual;day=2026-01-01;run=20261216", begun);
        Assert.DoesNotContain(begun, k => k.Contains("freq=Monthly", StringComparison.Ordinal));
        Assert.DoesNotContain(begun, k => k.Contains(";audit=", StringComparison.Ordinal));    // no VendorMin, no audit
        Assert.Contains(log.Entries, e => e.Text.Contains("VendorMin probe failed"));
        Assert.Equal(5, http.Requests.Count);   // 1 VendorMin + 4 discovery, no page
    }

    // ---- THR warm split around fill days -------------------------------------------------------------

    [Theory]
    [InlineData("", "09-17..11-17")]
    [InlineData("09-17", "09-18..11-17")]                       // a hole on the first day
    [InlineData("11-17", "09-17..11-16")]                       // ... and on the last
    [InlineData("10-01", "09-17..09-30|10-02..11-17")]
    [InlineData("10-01,10-02,10-03", "09-17..09-30|10-04..11-17")]   // consecutive holes leave no empty segment
    [InlineData("10-01,11-01,10-01", "09-17..09-30|10-02..10-31|11-02..11-17")]
    [InlineData("08-01,12-01", "09-17..11-17")]                 // holes outside the range are ignored
    public void SegmentsAreTheRangeMinusTheHoles(string holes, string expected)
    {
        DateTime At(string md) => DateTime.Parse($"2026-{md}");
        var excluded = holes.Length == 0 ? Array.Empty<DateTime>() : holes.Split(',').Select(At).ToArray();

        var segments = GaslyticsWorkUnitProvider.Segments(At("09-17"), At("11-17"), excluded);

        Assert.Equal(expected.Split('|'), segments.Select(s => $"{s.From:MM-dd}..{s.To:MM-dd}"));
    }

    [Fact]
    public void AFillOverTheWholeThrRangeLeavesNoThrUnit()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Slot);
        var completed = Enumerable.Range(0, (w.ThrFrom - VendorMin).Days)
            .Select(i => GaslyticsWorkUnitProvider.SettledDayKey(VendorMin.AddDays(i))).ToArray();   // done up to ThrFrom-1

        var units = new GaslyticsWorkUnitProvider(s).BuildFlows(w, new GaslyticsFlowsInputs(Make.History(completed), VendorMin, null));

        Assert.DoesNotContain(units, u => u.Tier == GaslyticsTier.FlowsThr);
        Assert.Equal(62, units.Count(u => u.Tier == GaslyticsTier.FlowsFill));
        GaslyticsWorkUnitProvider.AssertNoOverlap(units);
    }

    [Fact]
    public void SplitThrSegmentsAreDisjointFromEachOtherAndFromEveryFillDay()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, Slot);
        var holes = new[] { new DateTime(2026, 9, 17), new DateTime(2026, 10, 5), new DateTime(2026, 10, 6), new DateTime(2026, 11, 17) };
        var completed = Enumerable.Range(0, (w.FillTo - VendorMin).Days + 1).Select(i => VendorMin.AddDays(i))
            .Where(d => !holes.Contains(d)).Select(GaslyticsWorkUnitProvider.SettledDayKey).ToArray();

        var units = new GaslyticsWorkUnitProvider(s).BuildFlows(w, new GaslyticsFlowsInputs(Make.History(completed), VendorMin, null));
        var thr = units.Where(u => u.Tier == GaslyticsTier.FlowsThr).ToList();

        Assert.Equal(new[]
        {
            "pipeline-flows;thr;from=2026-09-18;to=2026-10-04;run=20261216",
            "pipeline-flows;thr;from=2026-10-07;to=2026-11-16;run=20261216"
        }, thr.Select(u => u.Key));
        Assert.All(thr, u => Assert.Equal(2_000 * ((u.Scope.To!.Value - u.Scope.From!.Value).Days + 1), u.Scope.Ceiling));
        Assert.Equal(holes, units.Where(u => u.Tier == GaslyticsTier.FlowsFill).Select(u => u.Scope.From!.Value));

        // Every THR day is covered exactly once: by a segment or by a fill day.
        for (var d = w.ThrFrom; d <= w.ThrTo; d = d.AddDays(1))
        {
            var day = d;
            var covering = units.Count(u => u.Scope.LocationTypeCode == "THR" && u.Scope.From <= day && u.Scope.To >= day)
                           + units.Count(u => u.Tier == GaslyticsTier.FlowsFill && u.Scope.From == day);
            Assert.Equal(1, covering);
        }

        GaslyticsWorkUnitProvider.AssertNoOverlap(units);
    }

    // ---- RecentDaysBack and VendorHistoryMarginDays ------------------------------------------------------

    private static IEnumerable<string> RecentErrors(GaslyticsSettings s) =>
        s.Validate().Where(e => e.Contains("RecentDaysBack", StringComparison.Ordinal));

    [Theory]
    [InlineData(10, 21, true)]
    [InlineData(10, 22, false)]
    [InlineData(10, 25, false)]
    [InlineData(30, 30, true)]    // a wider SettledAfterDays widens the limit
    [InlineData(30, 31, false)]
    [InlineData(3, 0, true)]
    public void ValidateRejectsARecentWindowPastMaxOfSettledAfterDaysAnd21(int settledAfterDays, int recentDaysBack, bool valid)
    {
        var s = Make.Settings(x => { x.SettledAfterDays = settledAfterDays; x.RecentDaysBack = recentDaysBack; });
        Assert.Equal(valid, !RecentErrors(s).Any());
    }

    [Fact]
    public void ARejectedRecentWindowIsStillClampedSoUnitsNeverOverlap()
    {
        var s = Make.Settings(x => x.RecentDaysBack = 40);
        var w = Make.Windows(s, Slot);

        Assert.Equal(Make.Today.AddDays(-21), w.RecentFrom);            // clamped to the settle floor
        Assert.True(w.RecentFrom > w.SettledTo);
        Assert.True(w.HotFrom > w.HotTo, "the hot band is empty when Recent reaches the settle floor");

        var units = new GaslyticsWorkUnitProvider(s).BuildFlows(w, new GaslyticsFlowsInputs(Make.History(), null, null));
        Assert.Equal(24, units.Count(u => u.Tier == GaslyticsTier.FlowsRecent));   // today-21 .. today+2
        Assert.DoesNotContain(units, u => u.Tier == GaslyticsTier.FlowsHot);
        GaslyticsWorkUnitProvider.AssertNoOverlap(units);
    }

    [Fact]
    public void ANegativeVendorHistoryMarginIsRejected()
    {
        Assert.Contains(Make.Settings(x => x.VendorHistoryMarginDays = -1).Validate(),
            e => e.Contains("VendorHistoryMarginDays=-1", StringComparison.Ordinal));
        Assert.DoesNotContain(Make.Settings(x => x.VendorHistoryMarginDays = 0).Validate(),
            e => e.Contains("VendorHistoryMarginDays", StringComparison.Ordinal));
    }

    // ---- the writer factory seam ---------------------------------------------------------------------

    private sealed class RecordingFactory : IStagedScopeWriterFactory
    {
        public List<(StagedScopeTable Table, string ConnectionString, StagedScopeWriterOptions? Options)> Created { get; } = new();

        public IStagedScopeWriter Create(StagedScopeTable table, string connectionString, StagedScopeWriterOptions? options)
        {
            Created.Add((table, connectionString, options));
            return new FakeStagedScopeWriter(table, new List<string>());
        }
    }

    private sealed class NoParams : ISeeDbParamStore
    {
        public string? GetParam(string loaderName, string paramName) => null;
    }

    /// <summary>The module takes its writers from <see cref="IStagedScopeWriterFactory"/> (TryAdd: a registered one wins).</summary>
    [Fact]
    public void ThePipelinesGetTheirWritersFromTheRegisteredFactory()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Loaders:Gaslytics:BasicCredential"] = Make.Credential,
            ["Loaders:Gaslytics:ConnectionString"] = "Server=never-opened;Database=Gaslytics",
            ["Loaders:Gaslytics:StaleStageHours"] = "0",
            ["Loaders:Gaslytics:ApplyCommandTimeoutSeconds"] = "900"
        }).Build();

        var factory = new RecordingFactory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISeeDbParamStore>(new NoParams());
        services.AddSingleton<ILoadLogRepository>(new FakeLoadLog());
        services.AddSingleton<IStagedScopeWriterFactory>(factory);
        new GaslyticsModule().RegisterServices(services, configuration);
        using var sp = services.BuildServiceProvider();

        Assert.Same(factory, sp.GetRequiredService<IStagedScopeWriterFactory>());
        var pipelines = sp.GetRequiredService<IReadOnlyList<IGaslyticsPipeline>>();

        Assert.Equal(GaslyticsDescriptors.All.Select(e => e.Name), pipelines.Select(p => p.Endpoint.Name));
        Assert.Equal(GaslyticsDescriptors.All.Select(e => e.StagedTable), factory.Created.Select(c => c.Table));
        Assert.All(factory.Created, c =>
        {
            Assert.Equal("never-opened", new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(c.ConnectionString).DataSource);
            Assert.Equal(1, c.Options!.StaleStageHours);              // clamped to at least an hour
            Assert.Equal(900, c.Options.ApplyCommandTimeoutSeconds);
        });
    }

    [Fact]
    public void WithoutARegisteredFactoryTheModuleUsesTheCoreOne()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Loaders:Gaslytics:BasicCredential"] = Make.Credential,
            ["Loaders:Gaslytics:ConnectionString"] = "Server=never-opened;Database=Gaslytics"
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISeeDbParamStore>(new NoParams());
        new GaslyticsModule().RegisterServices(services, configuration);
        using var sp = services.BuildServiceProvider();

        Assert.IsType<StagedScopeWriterFactory>(sp.GetRequiredService<IStagedScopeWriterFactory>());
    }
}
