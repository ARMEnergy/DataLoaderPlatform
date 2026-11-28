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
        public Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>()));
        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class DispatcherRepo : IDispatcherWatchRepository
    {
        public DispatchResolution Resolution = new(new HashSet<long>(), new HashSet<long>());
        public Exception? Throw;
        public (IReadOnlyCollection<long> Requests, IReadOnlyCollection<long> Passes)? Asked;

        public Task<DispatcherSnapshot> GetSnapshotAsync(WatchdogDispatcherSettings s, CancellationToken ct) => throw new NotSupportedException();

        public Task<DispatchResolution> ResolveAsync(IReadOnlyCollection<long> r, IReadOnlyCollection<long> p, CancellationToken ct)
        {
            Asked = (r, p);
            if (Throw is not null) throw Throw;
            return Task.FromResult(Resolution);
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

    private static WatchdogFindingSink Sink(Store store, DispatcherRepo? repo) =>
        new(store, new Repo(), Options.Create(Settings()), repo, NullLogger<WatchdogFindingSink>.Instance);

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
        await Sink(store, new DispatcherRepo()).RecordPassAsync(Pass(true, false, WatchdogDegradedCodes.DispatcherQuery), default);
        Assert.Contains(store.Recorded!.Findings, f => f.FindingKey == "DEGRADED|DISPATCH_RESOLUTION");
    }

    [Fact]
    public async Task NoDispatcherRepository_StillHintsAgedOut()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42") } };
        await Sink(store, null).RecordPassAsync(Pass(true), default);
        Assert.Equal("AgedOutUnresolved", Assert.Single(store.Hints).ResolutionReason);
    }
}
