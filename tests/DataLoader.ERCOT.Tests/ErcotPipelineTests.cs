using DataLoader.Core.Sinks;
using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>§4.2, §5.12: tier order, deferral, run stop, report stop and the api.ercot.com circuit, at the pipeline level.</summary>
public class ErcotPipelineTests
{
    private sealed class FakeSource : IErcotEnumerationSource
    {
        public Dictionary<string, long> Totals { get; } = new();
        public Func<ErcotReport, IReadOnlyList<MisDocument>>? Docs { get; set; }
        public List<string> Probed { get; } = new();

        public Task<long> ProbeDayAsync(ErcotReport report, DateTime day, CancellationToken ct)
        {
            Probed.Add($"{report.Name} {day:yyyy-MM-dd}");
            return Task.FromResult(Totals.TryGetValue(report.Name, out var t) ? t : 0);
        }

        public Task<IReadOnlyList<MisDocument>> DocListAsync(ErcotReport report, DateTime today, CancellationToken ct) =>
            Task.FromResult(Docs?.Invoke(report) ?? (IReadOnlyList<MisDocument>)Array.Empty<MisDocument>());
    }

    private sealed class FakeHistory : IErcotLoadHistory
    {
        public ErcotHistory History { get; set; } = new(true, new HashSet<string>(StringComparer.Ordinal));
        public Task<ErcotHistory> ReadAsync(DateTime failedSinceUtc, CancellationToken ct) => Task.FromResult(History);
    }

    private sealed class FakeAnnual : IErcotAnnualState
    {
        public Task<ErcotAppliedAnnual> ReadAsync(CancellationToken ct) => Task.FromResult(new ErcotAppliedAnnual(true, new Dictionary<(int, int), long>()));
    }

    private sealed class FakeRunner : IErcotUnitRunner
    {
        public List<string> Ran { get; } = new();
        public Func<ErcotWorkUnit, Task<ErcotUnitOutcome>>? Behaviour { get; set; }

        public Task<ErcotUnitOutcome> ReadAsync(ErcotWorkUnit unit, ErcotWindows w, CancellationToken ct)
        {
            lock (Ran) Ran.Add(unit.Key);
            return Behaviour?.Invoke(unit) ?? Task.FromResult(new ErcotUnitOutcome(1, new StagedScopeApplyResult(1, 0, 0), Array.Empty<string>()));
        }
    }

    private sealed record Rig(ErcotPipeline Pipeline, FakeRunner Runner, FakeSource Source, FakeHistory History, FakeLoadLog Log,
        ErcotRunGuard Guard, ErcotApiCircuit Circuit, ErcotSettings Settings, ListLogger Logger);

    private static Rig Build(Action<ErcotSettings>? tweak = null)
    {
        var s = Make.Settings(x =>
        {
            x.MaxConcurrentWorkUnits = 1;
            tweak?.Invoke(x);
        });
        var runner = new FakeRunner();
        var source = new FakeSource();
        var history = new FakeHistory();
        var log = new FakeLoadLog();
        var guard = new ErcotRunGuard();
        var circuit = new ErcotApiCircuit(60);
        var logger = new ListLogger();
        var pipeline = new ErcotPipeline(s, new ErcotWorkUnitProvider(s), runner, source, history, new FakeAnnual(), log, guard, circuit,
            TimeProvider.System, logger);
        return new Rig(pipeline, runner, source, history, log, guard, circuit, s, logger);
    }

    private static Task<DataLoader.Core.Abstractions.LoaderRunResult> Run(Rig rig, DateTime startCentral) =>
        rig.Pipeline.ExecuteAsync(Make.Context(startCentral), Make.Windows(rig.Settings, startCentral));

    [Fact]
    public async Task UnitsStartInTierOrder_TimeCriticalFirst()
    {
        var rig = Build(s => { s.EnabledReports.Clear(); s.EnabledReports.AddRange(new[] { "asl", "dam-spp", "sced", "fuelmix", "wpp" }); });
        rig.Source.Totals["dam-spp"] = 27000;
        rig.Source.Totals["asl"] = 24;
        var result = await Run(rig, new DateTime(2026, 12, 17, 14, 7, 0));
        Assert.True(result.Success, result.ErrorMessage);

        var tiers = rig.Pipeline.LastUnits.Select(u => u.Tier).ToList();
        Assert.Equal(tiers.OrderBy(t => t), tiers);
        Assert.Equal("dam-spp;day=20261218;fresh", rig.Runner.Ran[0]);
        Assert.Equal("sced;recent;run=2026121714", rig.Runner.Ran[1]);
        Assert.Equal("wpp;recent;run=2026121714", rig.Runner.Ran[2]);
        Assert.Equal("fuelmix;run=2026121714", rig.Runner.Ran[3]);
        Assert.Equal("asl;day=20261216;fresh", rig.Runner.Ran[4]);
    }

    [Fact]
    public async Task ADamWindowRunDefersEveryDeferrableUnit_AndOpensNoLoadLogRowForThem()
    {
        var rig = Build(s => { s.EnabledReports.Clear(); s.EnabledReports.AddRange(new[] { "dam-spp", "dam-lmp", "wpp" }); });
        rig.Source.Totals["dam-spp"] = 27000;
        rig.Source.Totals["dam-lmp"] = 474000;
        await Run(rig, new DateTime(2026, 12, 17, 12, 17, 0));

        var deferrable = rig.Pipeline.LastUnits.Where(u => u.Deferrable).Select(u => u.Key).ToList();
        Assert.NotEmpty(deferrable);
        Assert.DoesNotContain(rig.Log.Begun, k => deferrable.Contains(k));
        Assert.Equal(deferrable.Count, rig.Pipeline.Deferred.Values.Sum());
        Assert.Contains("dam-spp;day=20261218;fresh", rig.Runner.Ran);
        Assert.Contains("dam-lmp;day=20261218", rig.Runner.Ran);
    }

    [Fact]
    public async Task TheSoftCapDefersFillAndAudit_NotTheRest()
    {
        var rig = Build(s => { s.RunSoftCapMinutes = 0; s.EnabledReports.Clear(); s.EnabledReports.Add("asl"); });
        await Run(rig, new DateTime(2026, 12, 17, 9, 7, 0));
        Assert.DoesNotContain(rig.Runner.Ran, k => rig.Pipeline.LastUnits.Single(u => u.Key == k).Deferrable);
        Assert.Contains(rig.Runner.Ran, k => k.Contains(";run=20261217"));
        Assert.Contains(rig.Runner.Ran, k => k == "asl;day=20261207");
    }

    [Fact]
    public async Task TheCircuitOpens_NoFurtherApiUnitStarts_MisAndDashboardCarryOn_OneRunFailure()
    {
        var rig = Build(s => { s.EnabledReports.Clear(); s.EnabledReports.AddRange(new[] { "sced", "wpp", "fuelmix", "dam-hubzone", "asl" }); });
        rig.Source.Docs = _ => new[]
        {
            new MisDocument(1309975000, "DAMLZHBSPP_2026", "c", "2026-12-13T08:15:37-06:00", 1, 2026, new DateTime(2026, 12, 13, 8, 15, 0)),
            new MisDocument(1100000000, "DAMLZHBSPP_2025", "c", "2026-01-01T08:44:09-06:00", 1, 2025, new DateTime(2026, 1, 1, 8, 44, 0))
        };
        rig.Runner.Behaviour = unit =>
        {
            if (unit.Key.StartsWith("sced;recent", StringComparison.Ordinal))
            {
                rig.Circuit.Record(CircuitOutcome.Slow, "HTTP 504 after 240s");
                rig.Circuit.Record(CircuitOutcome.Slow, "HTTP 504 after 240s");
                throw new ErcotCircuitOpenException("api.ercot.com circuit opened while this request was in flight");
            }

            return Task.FromResult(new ErcotUnitOutcome(1, new StagedScopeApplyResult(1, 0, 0), Array.Empty<string>()));
        };

        var result = await Run(rig, new DateTime(2026, 12, 17, 9, 7, 0));

        Assert.False(result.Success);
        Assert.Contains("API circuit open", result.ErrorMessage);
        // The in-flight API unit failed; no other API unit opened a load-log row.
        var apiKeys = rig.Pipeline.LastUnits.Where(u => u.UsesApi).Select(u => u.Key).ToList();
        Assert.Equal(new[] { "sced;recent;run=2026121709" }, rig.Log.Begun.Where(apiKeys.Contains).ToList());
        // MIS and the dashboard still ran.
        Assert.Contains("fuelmix;run=2026121709", rig.Runner.Ran);
        Assert.Contains(rig.Runner.Ran, k => k.StartsWith("dam-hubzone;year=2026", StringComparison.Ordinal));
        // One run-level failure row.
        Assert.Single(rig.Log.Failed, f => f.Key == "ercot;api-circuit-open;run=11111111222233334444555555555555");
        Assert.True(rig.Pipeline.NotStarted.Values.Sum() > 10);
    }

    [Fact]
    public async Task ARunStop_StartsNothingElse()
    {
        var rig = Build(s => { s.EnabledReports.Clear(); s.EnabledReports.AddRange(new[] { "sced", "wpp", "fuelmix" }); });
        rig.Runner.Behaviour = unit => unit.Key.StartsWith("sced", StringComparison.Ordinal)
            ? throw new ErcotRunStopException("api.ercot.com answered HTTP 403 (subscription refused)")
            : Task.FromResult(new ErcotUnitOutcome(1, new StagedScopeApplyResult(1, 0, 0), Array.Empty<string>()));
        var result = await Run(rig, new DateTime(2026, 12, 17, 9, 7, 0));
        Assert.False(result.Success);
        Assert.True(rig.Guard.IsTripped);
        Assert.Single(rig.Runner.Ran);
        Assert.Contains("Run STOPPED", result.ErrorMessage);
    }

    [Fact]
    public async Task AReportStop_StopsOnlyThatReport()
    {
        var rig = Build(s => { s.EnabledReports.Clear(); s.EnabledReports.AddRange(new[] { "wpp", "solar" }); });
        rig.Runner.Behaviour = unit => unit.Report.Name == "wpp"
            ? throw new ErcotReportStopException("HTTP 404 (wrong path)")
            : Task.FromResult(new ErcotUnitOutcome(1, new StagedScopeApplyResult(1, 0, 0), Array.Empty<string>()));
        var result = await Run(rig, new DateTime(2026, 12, 17, 9, 7, 0));
        Assert.False(result.Success);
        Assert.Single(rig.Runner.Ran, k => k.StartsWith("wpp", StringComparison.Ordinal));
        Assert.Contains(rig.Runner.Ran, k => k.StartsWith("solar;postday", StringComparison.Ordinal));
        Assert.Contains("wpp stopped", result.ErrorMessage);
    }

    [Fact]
    public async Task ACorrectionsEndpointStop_BlocksOnlyThatEndpoint()
    {
        // A7: an unverified _splmp path answering 404 must not block the confirmed _spp endpoints.
        var rig = Build(s => { s.EnabledReports.Clear(); s.EnabledReports.Add("corrections"); });
        rig.Runner.Behaviour = unit => unit.Endpoint == ErcotCorrectionEndpoints.RtmSplmp
            ? throw new ErcotReportStopException("HTTP 404 (wrong path)")
            : Task.FromResult(new ErcotUnitOutcome(1, new StagedScopeApplyResult(1, 0, 0), Array.Empty<string>()));
        var result = await Run(rig, new DateTime(2026, 12, 17, 9, 7, 0));
        Assert.False(result.Success);
        Assert.Single(rig.Runner.Ran, k => k.Contains("rtm_price_corrections_splmp", StringComparison.Ordinal));
        Assert.Contains(rig.Runner.Ran, k => k == "corr;ep=dam_price_corrections_spp;cmonth=202611");
        Assert.Contains(rig.Runner.Ran, k => k.StartsWith("corr;ep=rtm_price_corrections_spp;cmonth=", StringComparison.Ordinal));
        Assert.Contains("corrections/rtm_price_corrections_splmp stopped", result.ErrorMessage);
        Assert.Equal("corrections/rtm_price_corrections_splmp", ErcotPipeline.StopKey(rig.Pipeline.LastUnits.First(u => u.Endpoint == ErcotCorrectionEndpoints.RtmSplmp)));
    }

    [Fact]
    public async Task AnInFlightApiAttemptOfAnotherUnit_IsCancelledWhenTheCircuitOpens_RealRunnerPath()
    {
        // A11: concurrency 2; SCED's request hangs while WPP's two slow 504s open the circuit.
        var s = Make.Settings(x =>
        {
            x.MaxConcurrentWorkUnits = 2;
            x.EnabledReports.Clear();
            x.EnabledReports.AddRange(new[] { "sced", "wpp" });
        });
        var scedInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Make.ReaderRig? rig = null;
        var stub = new StubHandler(async (r, _, ct) =>
        {
            if (r.Uri.AbsolutePath.EndsWith("lmp_node_zone_hub", StringComparison.Ordinal))
            {
                scedInFlight.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }

            await scedInFlight.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            rig!.Api.Time.Advance(TimeSpan.FromSeconds(240));
            return Http.Status(504, "GatewayTimeout");
        });
        rig = Make.Reader(stub, s);

        var log = new FakeLoadLog();
        var pipeline = new ErcotPipeline(s, new ErcotWorkUnitProvider(s), new ErcotUnitRunner(rig.Reader), new FakeSource(), new FakeHistory(),
            new FakeAnnual(), log, rig.Api.Guard, rig.Api.Circuit, TimeProvider.System, new ListLogger());
        var start = new DateTime(2026, 12, 17, 9, 7, 0);
        var result = await pipeline.ExecuteAsync(Make.Context(start), Make.Windows(s, start));

        Assert.False(result.Success);
        Assert.True(rig.Api.Circuit.IsOpen);
        Assert.Contains(log.Failed, f => f.Key == "sced;recent;run=2026121709" && f.Message.Contains("circuit opened while this request was in flight"));
        Assert.Contains(log.Failed, f => f.Key == "wpp;recent;run=2026121709");
        Assert.Single(log.Failed, f => f.Key == "ercot;api-circuit-open;run=11111111222233334444555555555555");
        Assert.DoesNotContain(log.Begun, k => k.StartsWith("wpp;postday", StringComparison.Ordinal));
        Assert.Equal(3, stub.Requests.Count); // 1 hung SCED + 2 slow WPP attempts; nothing after the circuit opened
    }

    [Fact]
    public async Task ADocListFailure_RecordsOneListFailedRow_TheOtherReportsRun()
    {
        var rig = Build(s => { s.EnabledReports.Clear(); s.EnabledReports.AddRange(new[] { "rtm-hubzone", "fuelmix" }); });
        var failing = new FailingDocs();
        var pipeline = new ErcotPipeline(rig.Settings, new ErcotWorkUnitProvider(rig.Settings), rig.Runner, failing, rig.History, new FakeAnnual(),
            rig.Log, rig.Guard, rig.Circuit, TimeProvider.System, rig.Logger);
        var result = await pipeline.ExecuteAsync(Make.Context(new DateTime(2026, 12, 17, 9, 7, 0)), Make.Windows(rig.Settings, new DateTime(2026, 12, 17, 9, 7, 0)));
        Assert.False(result.Success);
        Assert.Single(rig.Log.Failed, f => f.Key == "rtm-hubzone;list-failed;run=11111111222233334444555555555555");
        Assert.Contains("fuelmix;run=2026121709", rig.Runner.Ran);
    }

    private sealed class FailingDocs : IErcotEnumerationSource
    {
        public Task<long> ProbeDayAsync(ErcotReport report, DateTime day, CancellationToken ct) => Task.FromResult(0L);

        public Task<IReadOnlyList<MisDocument>> DocListAsync(ErcotReport report, DateTime today, CancellationToken ct) =>
            throw new ErcotUnitException("MIS doc list 13061: a ResponseFaultList (the request was refused).");
    }

    [Fact]
    public async Task ACompletedKeySkipsWithoutARead()
    {
        var rig = Build(s => { s.EnabledReports.Clear(); s.EnabledReports.Add("fuelmix"); });
        lock (rig.Log.Completed) rig.Log.Completed.Add("fuelmix;run=2026121709");
        var result = await Run(rig, new DateTime(2026, 12, 17, 9, 7, 0));
        Assert.Empty(rig.Runner.Ran);
        Assert.Equal(1, result.WorkUnitsSkipped);
    }

    [Fact]
    public async Task RecordsProcessed_CountsChangesOnly()
    {
        var rig = Build(s => { s.EnabledReports.Clear(); s.EnabledReports.Add("fuelmix"); });
        rig.Runner.Behaviour = _ => Task.FromResult(new ErcotUnitOutcome(4000, new StagedScopeApplyResult(0, 0, 0), Array.Empty<string>()));
        var result = await Run(rig, new DateTime(2026, 12, 17, 9, 7, 0));
        Assert.Equal(0, result.RecordsProcessed);
        Assert.Single(rig.Log.Succeeded, s => s.Records == 0);
    }
}
