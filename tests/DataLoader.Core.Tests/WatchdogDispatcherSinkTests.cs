using DataLoader.Core.Watchdog;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

public class WatchdogDispatcherSinkTests
{
    private sealed class Store : IWatchdogFindingStore
    {
        public List<OpenWatchdogFinding> Open = new();
        public WatchdogPassRecord? Recorded;
        public IReadOnlyList<WatchdogResolutionHint> Hints = Array.Empty<WatchdogResolutionHint>();

        public Task<IReadOnlyList<OpenWatchdogFinding>> ReadOpenFindingsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OpenWatchdogFinding>>(Open);

        public Task<WatchdogPersistResult> RecordPassAsync(
            WatchdogPassRecord pass, IReadOnlyList<WatchdogResolutionHint> hints, CancellationToken ct)
        {
            Recorded = pass;
            Hints = hints;
            return Task.FromResult(new WatchdogPersistResult(1, null));
        }
    }

    private sealed class Repo : IWatchdogRepository
    {
        public Task<IReadOnlyList<LoaderLastRun>> GetLastRunsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<StuckRun>> GetStuckRunsAsync(int h, int d, string? host, CancellationToken ct) => throw new NotSupportedException();
        public Task<RecentFailuresResult> GetRecentFailuresAsync(int h, DateTime n, bool s, CancellationToken ct) => throw new NotSupportedException();
        public TimeSpan ResolveDelay;
        public int ResolveCalls;
        public async Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            ResolveCalls++;
            if (ResolveDelay > TimeSpan.Zero) await Task.Delay(ResolveDelay, CancellationToken.None);
            return new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>());
        }
        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class DispatcherRepo : IDispatcherWatchRepository
    {
        public DispatchResolution Resolution = new(new HashSet<long>(), new HashSet<long>());
        public Exception? Throw;
        public (IReadOnlyCollection<long> Requests, IReadOnlyCollection<long> Passes)? Asked;
        public TimeSpan ResolveDelay;

        public Task<DispatcherSnapshot> GetSnapshotAsync(WatchdogDispatcherSettings s, CancellationToken ct) => throw new NotSupportedException();

        public async Task<DispatchResolution> ResolveAsync(IReadOnlyCollection<long> r, IReadOnlyCollection<long> p, int? cleanPassWindowHours, CancellationToken ct)
        {
            Asked = (r, p);
            if (ResolveDelay > TimeSpan.Zero) await Task.Delay(ResolveDelay, CancellationToken.None);
            if (Throw is not null) throw Throw;
            return Resolution;
        }
    }

    private static WatchdogSettings Settings() => new()
    {
        Loaders = new(StringComparer.OrdinalIgnoreCase) { ["NGX"] = new WatchdogLoaderSettings { MaxGapHours = 2 } }
    };

    private static WatchdogPassRecord Pass(bool dispatcherInScope, bool switchedOff = false, params string[] codes)
    {
        var (chk, deg) = WatchdogFindingMapper.ComputeSignals(codes, false, dispatcherInScope);
        return new WatchdogPassRecord(DateTime.UtcNow, "H",
            codes.Length > 0 ? WatchdogPassStatus.Degraded : WatchdogPassStatus.Complete,
            chk, deg, Array.Empty<WatchdogFindingRow>(), null) { DispatcherSwitchedOff = switchedOff };
    }

    private static WatchdogFindingSink Sink(Store store, DispatcherRepo? repo, Repo? failedRepo = null, WatchdogSettings? settings = null) =>
        new(store, failedRepo ?? new Repo(), Options.Create(settings ?? Settings()), repo, NullLogger<WatchdogFindingSink>.Instance);

    private static OpenWatchdogFinding Open(string key, string signal = "DISPATCH_FAILED") => new(key, signal, null, null);

    [Fact]
    public async Task LeftTheWindow_HealedIsSelfHealed_OthersAgedOut()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42"), Open("DISPATCH_FAILED|43"), Open("DISPATCH_FAILED|pass:7") } };
        var repo = new DispatcherRepo { Resolution = new(new HashSet<long> { 42 }, new HashSet<long>()) };

        await Sink(store, repo).RecordPassAsync(Pass(true), default);

        Assert.Equal(new long[] { 42, 43 }, repo.Asked!.Value.Requests);
        Assert.Equal(new long[] { 7 }, repo.Asked.Value.Passes);
        var hints = store.Hints.ToDictionary(h => h.FindingKey, h => h.ResolutionReason);
        Assert.Equal("SelfHealed", hints["DISPATCH_FAILED|42"]);
        Assert.Equal("AgedOutUnresolved", hints["DISPATCH_FAILED|43"]);
        Assert.Equal("AgedOutUnresolved", hints["DISPATCH_FAILED|pass:7"]);
    }

    [Fact]
    public async Task ResolutionFails_DegradesDispatchFailed_AndClosesNothing()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42") } };
        var repo = new DispatcherRepo { Throw = new InvalidOperationException("db") };

        await Sink(store, repo).RecordPassAsync(Pass(true), default);

        Assert.DoesNotContain("DISPATCH_FAILED", store.Recorded!.SignalsChecked);
        Assert.Contains("DISPATCH_FAILED", store.Recorded.SignalsDegraded);
        Assert.Contains("DISPATCHER_SILENT", store.Recorded.SignalsChecked);
        Assert.Equal(WatchdogPassStatus.Degraded, store.Recorded.Status);
        Assert.Contains(store.Recorded.Findings, f => f.FindingKey == "DEGRADED|DISPATCH_RESOLUTION");
        Assert.DoesNotContain(store.Hints, h => h.FindingKey.StartsWith("DISPATCH_FAILED"));
    }

    [Fact]
    public async Task NotInScope_NotSwitchedOff_LeavesLeftoversAlone()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42"), Open("DISPATCHER_SILENT", "DISPATCHER_SILENT") } };
        var repo = new DispatcherRepo();

        await Sink(store, repo).RecordPassAsync(Pass(false), default);

        Assert.Null(repo.Asked);
        Assert.DoesNotContain("DISPATCHER_SILENT", store.Recorded!.SignalsChecked);
        Assert.DoesNotContain("DISPATCH_FAILED", store.Recorded.SignalsChecked);
    }

    [Fact]
    public async Task SwitchedOff_WithLeftovers_ChecksBoth_SoTheyClose()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42"), Open("DISPATCHER_SILENT", "DISPATCHER_SILENT") } };
        var repo = new DispatcherRepo();

        await Sink(store, repo).RecordPassAsync(Pass(false, switchedOff: true), default);

        Assert.Contains("DISPATCHER_SILENT", store.Recorded!.SignalsChecked);
        Assert.Contains("DISPATCH_FAILED", store.Recorded.SignalsChecked);
        Assert.Equal("AgedOutUnresolved", Assert.Single(store.Hints, h => h.FindingKey == "DISPATCH_FAILED|42").ResolutionReason);
    }

    [Fact]
    public async Task SwitchedOff_NothingOpen_IsUnchanged()
    {
        var store = new Store();
        await Sink(store, new DispatcherRepo()).RecordPassAsync(Pass(false, switchedOff: true), default);
        Assert.DoesNotContain("DISPATCHER_SILENT", store.Recorded!.SignalsChecked);
    }

    [Fact]
    public async Task DegradedByQuery_CarriesAnOpenResolutionDegradation_Forward()
    {
        var store = new Store { Open = { Open("DEGRADED|DISPATCH_RESOLUTION", "DEGRADED") } };
        var repo = new DispatcherRepo();
        await Sink(store, repo).RecordPassAsync(Pass(true, false, WatchdogDegradedCodes.DispatcherQuery), default);
        Assert.Contains(store.Recorded!.Findings, f => f.FindingKey == "DEGRADED|DISPATCH_RESOLUTION");
        Assert.Null(repo.Asked);
        Assert.DoesNotContain(store.Hints, h => h.FindingKey.StartsWith("DISPATCH_FAILED"));
    }

    [Fact]
    public async Task SharedDeadline_TwoSlowResolutions_StillRecordThePass_AndDegradeBoth()
    {
        var guid = Guid.NewGuid();
        var store = new Store
        {
            Open =
            {
                Open("DISPATCH_FAILED|42"),
                new OpenWatchdogFinding("FAILED|X|" + guid, "FAILED", "X", guid)
            }
        };
        var dispatcher = new DispatcherRepo { ResolveDelay = TimeSpan.FromSeconds(1.5) };
        var failedRepo = new Repo { ResolveDelay = TimeSpan.FromSeconds(1.5) };
        var settings = Settings();
        settings.PersistTimeoutSeconds = 2; // budget 1s, shared

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Sink(store, dispatcher, failedRepo, settings).RecordPassAsync(Pass(true), default);
        sw.Stop();

        Assert.NotNull(store.Recorded);
        Assert.Contains("DISPATCH_FAILED", store.Recorded!.SignalsDegraded);
        Assert.Contains("FAILED", store.Recorded.SignalsDegraded);
        Assert.Contains(store.Recorded.Findings, f => f.FindingKey == "DEGRADED|DISPATCH_RESOLUTION");
        Assert.Contains(store.Recorded.Findings, f => f.FindingKey == "DEGRADED|FAILURE_RESOLUTION");
        Assert.Equal(0, failedRepo.ResolveCalls); // budget already spent: skipped, not attempted
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.8), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task InactivePass_OpenDispatcherFinding_CarriesDispatcherQueryDegradation()
    {
        var store = new Store { Open = { Open("DISPATCHER_SILENT", "DISPATCHER_SILENT"), Open("DEGRADED|DISPATCHER_QUERY", "DEGRADED") } };
        await Sink(store, new DispatcherRepo()).RecordPassAsync(Pass(false), default);
        Assert.Contains(store.Recorded!.Findings, f => f.FindingKey == "DEGRADED|DISPATCHER_QUERY");
    }

    [Fact]
    public async Task InactivePass_OpenDispatchFailed_CarriesResolutionDegradation()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42"), Open("DEGRADED|DISPATCH_RESOLUTION", "DEGRADED") } };
        await Sink(store, new DispatcherRepo()).RecordPassAsync(Pass(false), default);
        Assert.Contains(store.Recorded!.Findings, f => f.FindingKey == "DEGRADED|DISPATCH_RESOLUTION");
    }

    [Fact]
    public async Task InactivePass_OnlyTheDegradedRowOpen_LetsItClose()
    {
        var store = new Store { Open = { Open("DEGRADED|DISPATCHER_QUERY", "DEGRADED") } };
        await Sink(store, new DispatcherRepo()).RecordPassAsync(Pass(false), default);
        Assert.DoesNotContain(store.Recorded!.Findings, f => f.FindingKey == "DEGRADED|DISPATCHER_QUERY");
    }

    [Fact]
    public async Task SwitchedOff_DoesNotCarryDispatcherDegradations()
    {
        var store = new Store { Open = { Open("DISPATCHER_SILENT", "DISPATCHER_SILENT"), Open("DEGRADED|DISPATCHER_QUERY", "DEGRADED") } };
        await Sink(store, new DispatcherRepo()).RecordPassAsync(Pass(false, switchedOff: true), default);
        Assert.DoesNotContain(store.Recorded!.Findings, f => f.FindingKey == "DEGRADED|DISPATCHER_QUERY");
    }

    [Fact]
    public async Task SuccessfulResolution_DoesNotCarryAnOpenResolutionDegradation()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42"), Open("DEGRADED|DISPATCH_RESOLUTION", "DEGRADED") } };
        await Sink(store, new DispatcherRepo()).RecordPassAsync(Pass(true), default);
        Assert.DoesNotContain(store.Recorded!.Findings, f => f.FindingKey == "DEGRADED|DISPATCH_RESOLUTION");
    }

    [Fact]
    public async Task NoDispatcherRepository_StillHintsAgedOut()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42") } };
        await Sink(store, null).RecordPassAsync(Pass(true), default);
        Assert.Equal("AgedOutUnresolved", Assert.Single(store.Hints).ResolutionReason);
    }
}
