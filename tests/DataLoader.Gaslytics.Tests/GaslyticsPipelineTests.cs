using System.Reflection;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// The streaming pipeline (design §4.5, §6.1): idempotency before any request, deferral that opens
/// no load-log row, and the run/endpoint stops of the status matrix. Fakes only: an in-memory load
/// log, a stub vendor, and a writer with no connection string (never reached in these tests).
/// </summary>
public class GaslyticsPipelineTests
{
    private static readonly DateTime Slot = Make.Today.AddHours(10).AddMinutes(10);

    internal sealed record Harness(
        GaslyticsPipeline Pipeline, FakeLoadLog LoadLog, StubHandler Http, ListLogger Log,
        GaslyticsRunGuard Guard, GaslyticsRequestMeter Meter);

    internal static Harness Build(
        GaslyticsEndpoint endpoint, StubHandler http, GaslyticsSettings s, FakeLoadLog? loadLog = null,
        GaslyticsRunGuard? guard = null, GaslyticsRequestMeter? meter = null, ListLogger? log = null)
    {
        log ??= new ListLogger();
        loadLog ??= new FakeLoadLog();
        guard ??= new GaslyticsRunGuard();
        meter ??= new GaslyticsRequestMeter();
        var api = Make.Api(http, s, log);
        // Always an EMPTY connection string here, whatever the settings say: no test may reach SQL.
        var writer = new StagedScopeWriter(endpoint.StagedTable, string.Empty, null, log);
        var reader = new GaslyticsSourceReader(endpoint, api, writer, s, log);
        var pipeline = new GaslyticsPipeline(endpoint, new GaslyticsWorkUnitProvider(s), reader, probe: null, history: null,
            meter, guard, loadLog, s, log);
        return new Harness(pipeline, loadLog, http, log, guard, meter);
    }

    private static string[] FlowsNonDeferrableKeys() =>
        new[] { "13", "14", "15", "16", "17", "18" }.Select(d => $"pipeline-flows;day=2026-12-{d};run=2026121610")
            .Append("pipeline-flows;future;run=2026121610").ToArray();

    [Fact]
    public async Task ACompletedKeyIsSkippedBeforeAnyRequest()
    {
        var h = Build(GaslyticsDescriptors.PipelineFlows, new StubHandler((_, _) => Http.Ok("{}")), Make.Settings(),
            new FakeLoadLog(_ => true));

        var result = await h.Pipeline.ExecuteAsync(Make.Context(Slot));

        Assert.True(result.Success);
        Assert.Empty(h.Http.Requests);
        Assert.Equal(33, h.LoadLog.Begun.Count);   // 6 recent + far future + 18 hot + 7 settled + THR
        Assert.Equal(33, result.WorkUnitsSkipped);
    }

    /// <summary>§4.5: past the soft cap a deferrable unit is not started, opens NO load-log row and is not a failure.</summary>
    [Fact]
    public async Task DeferredUnitsOpenNoLoadLogRowAndAreNotFailures()
    {
        var h = Build(GaslyticsDescriptors.PipelineFlows, new StubHandler((_, _) => Http.Ok("{}")),
            Make.Settings(x => x.RunRequestSoftCap = 0), new FakeLoadLog(_ => true));

        var result = await h.Pipeline.ExecuteAsync(Make.Context(Slot));

        Assert.Equal(FlowsNonDeferrableKeys().OrderBy(k => k), h.LoadLog.Begun.OrderBy(k => k));
        Assert.True(result.Success);
        Assert.Equal(0, result.WorkUnitsFailed);
        Assert.Equal(7, result.WorkUnitsTotal);   // deferred units are left out of the totals
        Assert.Contains(h.Log.Entries, e => e.Text.Contains("26 deferred"));
        Assert.Empty(h.Http.Requests);
    }

    [Fact]
    public void AFillUnitAlsoStopsAtTheLedgerThresholdOtherDeferrableUnitsDoNot()
    {
        var s = Make.Settings(x => { x.RunRequestSoftCap = 450; x.BackfillStopAtRequests = 12_000; });
        var h = Build(GaslyticsDescriptors.PipelineFlows, new StubHandler((_, _) => Http.Ok("{}")), s);
        var method = typeof(GaslyticsPipeline).GetMethod("ShouldDefer", BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? throw new MissingMethodException("GaslyticsPipeline.ShouldDefer");

        bool Defers(GaslyticsWorkUnit u) => (bool)method.Invoke(h.Pipeline, new object?[] { u, null })!;

        var fill = new GaslyticsWorkUnit
        {
            Scope = GaslyticsScope.FlowsDay(new DateTime(2022, 1, 1), false, false), Tier = GaslyticsTier.FlowsFill,
            ResumeKey = "pipeline-flows;day=2022-01-01", Label = "fill", Deferrable = true, IsFill = true
        };
        var hot = new GaslyticsWorkUnit
        {
            Scope = GaslyticsScope.FlowsDay(new DateTime(2026, 12, 1), false, false), Tier = GaslyticsTier.FlowsHot,
            ResumeKey = "pipeline-flows;day=2026-12-01;run=20261216", Label = "hot", Deferrable = true
        };

        h.Meter.Record(new GaslyticsBudgetReservation(true, 11_999, 15_000, Make.Today));
        Assert.False(Defers(fill));
        h.Meter.Record(new GaslyticsBudgetReservation(true, 12_000, 15_000, Make.Today));
        Assert.True(Defers(fill));
        Assert.False(Defers(hot));

        for (var i = 0; i < 450; i++) h.Meter.Record(new GaslyticsBudgetReservation(true, 100, 15_000, Make.Today));
        Assert.True(Defers(hot));
    }

    [Fact]
    public async Task BelowTheSoftCapEveryDeferrableUnitIsStarted()
    {
        var h = Build(GaslyticsDescriptors.PipelineFlows, new StubHandler((_, _) => Http.Ok("{}")), Make.Settings(),
            new FakeLoadLog(_ => true));
        await h.Pipeline.ExecuteAsync(Make.Context(Slot));
        Assert.Contains("pipeline-flows;day=2026-11-25;run=20261216", h.LoadLog.Begun);
        Assert.Contains("pipeline-flows;day=2026-11-18", h.LoadLog.Begun);
    }

    [Fact]
    public async Task A422FailsOnlyItsOwnUnit()
    {
        var h = Build(GaslyticsDescriptors.PipelineFlows,
            new StubHandler((_, _) => Http.Status(422, "{\"status\":422,\"cause\":\"bad filter\"}")),
            Make.Settings(x => x.RunRequestSoftCap = 0));

        var result = await h.Pipeline.ExecuteAsync(Make.Context(Slot));

        Assert.False(result.Success);
        Assert.Equal(7, result.WorkUnitsFailed);
        Assert.Equal(7, h.LoadLog.Begun.Count);
        Assert.Equal(7, h.LoadLog.Failed.Count);
        Assert.All(h.LoadLog.Failed, f => Assert.Contains("HTTP 422", f.Message));
        Assert.False(h.Guard.IsTripped);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public async Task A404StopsThisEndpointAndItsRemainingUnitsNeverStart()
    {
        var h = Build(GaslyticsDescriptors.PipelineFlows, new StubHandler((_, _) => Http.Status(404)),
            Make.Settings(x => x.RunRequestSoftCap = 0));

        var result = await h.Pipeline.ExecuteAsync(Make.Context(Slot));

        Assert.False(result.Success);
        Assert.StartsWith("pipeline-flows stopped:", result.ErrorMessage);
        Assert.Single(h.LoadLog.Begun);
        Assert.Single(h.Http.Requests);
        Assert.False(h.Guard.IsTripped);
    }

    /// <summary>
    /// A 401 on the forecast stops the WHOLE run: the later endpoints are never attempted, nothing
    /// else is requested and no further load-log row is opened (design §3, §4.5).
    /// </summary>
    [Fact]
    public async Task A401StopsTheRunAndTheLaterEndpointsAreNeverAttempted()
    {
        var s = Make.Settings(x =>
        {
            x.ConnectionString = "Server=unused-by-this-test;Database=Gaslytics";   // Validate() needs one
            x.ValidateAfterRun = false;
        });
        var http = new StubHandler((_, _) => Http.Status(401, "{\"status\":401,\"error\":\"Unauthorized\"}"));
        var loadLog = new FakeLoadLog();
        var guard = new GaslyticsRunGuard();
        var meter = new GaslyticsRequestMeter();
        var log = new ListLogger();

        var pipelines = GaslyticsDescriptors.All
            .Select(e => (IGaslyticsPipeline)Build(e, http, s, loadLog, guard, meter, log).Pipeline).ToList();

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(log);
        services.AddSingleton<IOptions<GaslyticsSettings>>(Options.Create(s));
        services.AddSingleton(guard);
        services.AddSingleton(meter);
        services.AddSingleton<IReadOnlyList<IGaslyticsPipeline>>(pipelines);
        await using var sp = services.BuildServiceProvider();

        var result = await new GaslyticsModule().RunAsync(sp, Make.Context(Slot));

        Assert.False(result.Success);
        Assert.Contains("Run STOPPED", result.ErrorMessage);
        Assert.Contains("Not attempted: pipeline-flows, market-balances-data", result.ErrorMessage);
        Assert.Single(http.Requests);
        Assert.Equal(new[] { "modeled-demand-forecast;run=2026121610" }, loadLog.Begun);
        Assert.Contains("HTTP 401", Assert.Single(loadLog.Failed).Message);
        Assert.True(guard.IsTripped);
    }

    [Fact]
    public async Task AnInvalidConfigurationFailsTheRunBeforeAnyRequest()
    {
        var s = Make.Settings(x => x.BasicCredential = "SEE_DB");
        var http = new StubHandler((_, _) => Http.Ok("{}"));
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(new ListLogger());
        services.AddSingleton<IOptions<GaslyticsSettings>>(Options.Create(s));
        await using var sp = services.BuildServiceProvider();

        var result = await new GaslyticsModule().RunAsync(sp, Make.Context(Slot));

        Assert.False(result.Success);
        Assert.Contains("BasicCredential is empty or the unresolved SEE_DB sentinel", result.ErrorMessage);
        Assert.Contains("ConnectionString is empty", result.ErrorMessage);
        Assert.Empty(http.Requests);
    }
}
