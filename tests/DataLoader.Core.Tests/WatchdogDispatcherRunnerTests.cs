using DataLoader.Core.Dispatcher;
using DataLoader.Core.Notifications;
using DataLoader.Core.Watchdog;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

public class WatchdogDispatcherRunnerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.FromHours(-6));

    private sealed class Repo : IWatchdogRepository
    {
        public Task<IReadOnlyList<LoaderLastRun>> GetLastRunsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LoaderLastRun>>(new[] { new LoaderLastRun("NGX", DateTime.Now) });
        public Task<IReadOnlyList<StuckRun>> GetStuckRunsAsync(int h, int d, string? host, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StuckRun>>(Array.Empty<StuckRun>());
        public Task<RecentFailuresResult> GetRecentFailuresAsync(int h, DateTime n, bool s, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>()));
        public Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>()));
        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DailyVolume>>(Array.Empty<DailyVolume>());
        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<VolumeLoaderDay>>(Array.Empty<VolumeLoaderDay>());
    }

    private sealed class DispatcherRepo : IDispatcherWatchRepository
    {
        public DispatcherSnapshot Snapshot = DispatcherSnapshot.NoPasses(Now);
        public Exception? Throw;
        public int SnapshotCalls;

        public Task<DispatcherSnapshot> GetSnapshotAsync(WatchdogDispatcherSettings s, CancellationToken ct)
        {
            SnapshotCalls++;
            if (Throw is not null) throw Throw;
            return Task.FromResult(Snapshot);
        }

        public Task<DispatchResolution> ResolveAsync(IReadOnlyCollection<long> r, IReadOnlyCollection<long> p, int? cleanPassWindowHours, CancellationToken ct) =>
            Task.FromResult(new DispatchResolution(new HashSet<long>(), new HashSet<long>()));
    }

    private sealed class Sink : IWatchdogFindingSink
    {
        public WatchdogPassRecord? Pass;
        public Task<WatchdogPersistResult> RecordPassAsync(WatchdogPassRecord pass, CancellationToken ct)
        {
            Pass = pass;
            return Task.FromResult(new WatchdogPersistResult(1, null));
        }
    }

    private sealed class Notifier : IFailureNotifier
    {
        public WatchdogReport? Report;
        public Task<NotificationOutcome> NotifyAsync(INotificationPayload payload, CancellationToken ct)
        {
            Report = payload as WatchdogReport;
            return Task.FromResult(payload.ShouldNotify ? NotificationOutcome.Sent : NotificationOutcome.NothingToReport);
        }
    }

    private static WatchdogSettings Settings() => new()
    {
        Loaders = new(StringComparer.OrdinalIgnoreCase) { ["NGX"] = new WatchdogLoaderSettings { MaxGapHours = 100000 } }
    };

    private static (WatchdogRunner Runner, Sink Sink, Notifier Notifier) Build(
        DispatcherRepo? dispatcherRepo, bool? dispatcherEnabled)
    {
        var sink = new Sink();
        var notifier = new Notifier();
        var runner = dispatcherEnabled is null
            ? new WatchdogRunner(new Repo(), notifier, sink, Options.Create(Settings()), NullLogger<WatchdogRunner>.Instance)
            : new WatchdogRunner(new Repo(), notifier, sink, Options.Create(Settings()), dispatcherRepo,
                Options.Create(new DispatcherSettings { Enabled = dispatcherEnabled.Value }), NullLogger<WatchdogRunner>.Instance);
        return (runner, sink, notifier);
    }

    private static DispatcherSnapshot Healthy(params DispatchEvent[] events) =>
        new(true, Now, Now.AddMinutes(-3), Now.AddMinutes(-3), null, events);

    [Fact]
    public async Task OldConstructor_ChecksNoDispatcherSignal()
    {
        var (runner, sink, _) = Build(null, null);
        Assert.Equal(0, await runner.RunAsync(default));
        Assert.DoesNotContain("DISPATCHER_SILENT", sink.Pass!.SignalsChecked);
        Assert.DoesNotContain("DISPATCH_FAILED", sink.Pass.SignalsDegraded);
        Assert.DoesNotContain("DISPATCH_FAILED", sink.Pass.SignalsChecked);
        Assert.DoesNotContain(sink.Pass.Findings, f => f.Signal.StartsWith("DISPATCH"));
        Assert.False(sink.Pass.DispatcherSwitchedOff);
    }

    [Fact]
    public async Task Disabled_DoesNotQuery_AndIsMarkedSwitchedOff()
    {
        var repo = new DispatcherRepo();
        var (runner, sink, _) = Build(repo, false);
        await runner.RunAsync(default);
        Assert.Equal(0, repo.SnapshotCalls);
        Assert.DoesNotContain("DISPATCHER_SILENT", sink.Pass!.SignalsChecked);
        Assert.True(sink.Pass.DispatcherSwitchedOff);
    }

    [Fact]
    public async Task NoPassesYet_IsNotActive_AndNotSwitchedOff()
    {
        var repo = new DispatcherRepo { Snapshot = DispatcherSnapshot.NoPasses(Now) };
        var (runner, sink, notifier) = Build(repo, true);
        Assert.Equal(0, await runner.RunAsync(default));
        Assert.Equal(1, repo.SnapshotCalls);
        Assert.DoesNotContain("DISPATCHER_SILENT", sink.Pass!.SignalsChecked);
        Assert.False(sink.Pass.DispatcherSwitchedOff);
        Assert.False(notifier.Report!.ShouldNotify);
    }

    [Fact]
    public async Task Healthy_ChecksBothSignals_AndReportsNothing()
    {
        var (runner, sink, notifier) = Build(new DispatcherRepo { Snapshot = Healthy() }, true);
        await runner.RunAsync(default);
        Assert.Contains("DISPATCHER_SILENT", sink.Pass!.SignalsChecked);
        Assert.Contains("DISPATCH_FAILED", sink.Pass.SignalsChecked);
        Assert.Equal(WatchdogPassStatus.Complete, sink.Pass.Status);
        Assert.DoesNotContain(sink.Pass.Findings, f => f.Signal.StartsWith("DISPATCH"));
        Assert.False(notifier.Report!.ShouldNotify);
    }

    [Fact]
    public async Task Silent_IsPersisted_AndEmailed()
    {
        var snapshot = new DispatcherSnapshot(true, Now, Now.AddMinutes(-40), Now.AddMinutes(-40), null, Array.Empty<DispatchEvent>());
        var (runner, sink, notifier) = Build(new DispatcherRepo { Snapshot = snapshot }, true);
        await runner.RunAsync(default);
        Assert.Contains(sink.Pass!.Findings, f => f.FindingKey == "DISPATCHER_SILENT");
        Assert.NotNull(notifier.Report!.DispatcherSilent);
        Assert.Contains("dispatcher silent", notifier.Report.BuildMessage().Subject);
    }

    [Fact]
    public async Task FailedAndHealedEvents_FailedIsEmailed_HealedIsSuppressedOnly()
    {
        var failed = new DispatchEvent(DispatchEventKind.RequestFailed, 5, null, "NGX", "Scheduled", Now.AddMinutes(-20), "x", false);
        var healed = new DispatchEvent(DispatchEventKind.Killed, 4, null, "NGX", "Scheduled", Now.AddMinutes(-50), null, true);
        var (runner, sink, notifier) = Build(new DispatcherRepo { Snapshot = Healthy(failed, healed) }, true);

        await runner.RunAsync(default);

        Assert.Contains(sink.Pass!.Findings, f => f.FindingKey == "DISPATCH_FAILED|5" && !f.IsSuppressed);
        Assert.Contains(sink.Pass.Findings, f => f.FindingKey == "DISPATCH_FAILED|4" && f.IsSuppressed);
        Assert.Equal(new long?[] { 5 }, notifier.Report!.DispatchFailures.Select(e => e.RequestId));
    }

    [Fact]
    public async Task QueryFailure_DegradesBoth_IsEmailed_ExitZero()
    {
        var (runner, sink, notifier) = Build(new DispatcherRepo { Throw = new InvalidOperationException("boom") }, true);
        Assert.Equal(0, await runner.RunAsync(default));
        Assert.Equal(WatchdogPassStatus.Degraded, sink.Pass!.Status);
        Assert.Contains("DISPATCHER_SILENT", sink.Pass.SignalsDegraded);
        Assert.Contains("DISPATCH_FAILED", sink.Pass.SignalsDegraded);
        Assert.Contains(sink.Pass.Findings, f => f.FindingKey == "DEGRADED|DISPATCHER_QUERY");
        Assert.Contains(notifier.Report!.Degraded, d => d.StartsWith("dispatcher ("));
    }

    [Fact]
    public async Task EvaluatorThrows_DegradesBoth_ExitZero()
    {
        var bad = new DispatchEvent(DispatchEventKind.RequestFailed, null, null, "NGX", "Scheduled", Now.AddMinutes(-20), "x", false);
        var (runner, sink, _) = Build(new DispatcherRepo { Snapshot = Healthy(bad) }, true);
        Assert.Equal(0, await runner.RunAsync(default));
        Assert.Equal(WatchdogPassStatus.Degraded, sink.Pass!.Status);
        Assert.Contains("DISPATCHER_SILENT", sink.Pass.SignalsDegraded);
        Assert.Contains("DISPATCH_FAILED", sink.Pass.SignalsDegraded);
        Assert.DoesNotContain("DISPATCHER_SILENT", sink.Pass.SignalsChecked);
        Assert.Contains(sink.Pass.Findings, f => f.FindingKey == "DEGRADED|DISPATCHER_QUERY");
    }

    [Fact]
    public async Task VolumeEnabledWithoutNotify_DispatcherQueryFailure_IsStillEmailed()
    {
        var settings = Settings();
        settings.DataVolume.Enabled = true;
        settings.DataVolume.Notify = false;
        var sink = new Sink();
        var notifier = new Notifier();
        var runner = new WatchdogRunner(new Repo(), notifier, sink, Options.Create(settings),
            new DispatcherRepo { Throw = new InvalidOperationException("boom") },
            Options.Create(new DispatcherSettings { Enabled = true }), NullLogger<WatchdogRunner>.Instance);

        Assert.Equal(0, await runner.RunAsync(default));

        Assert.Contains(notifier.Report!.Degraded, d => d.StartsWith("dispatcher ("));
        Assert.DoesNotContain(notifier.Report.Degraded, d => d.StartsWith("row volume ("));
    }

    [Fact]
    public async Task DispatcherSettingsNull_IsInactive_NoSnapshot()
    {
        var repo = new DispatcherRepo();
        var sink = new Sink();
        var runner = new WatchdogRunner(new Repo(), new Notifier(), sink, Options.Create(Settings()), repo,
            null, NullLogger<WatchdogRunner>.Instance);

        Assert.Equal(0, await runner.RunAsync(default));

        Assert.Equal(0, repo.SnapshotCalls);
        Assert.False(sink.Pass!.DispatcherSwitchedOff);
        Assert.DoesNotContain("DISPATCHER_SILENT", sink.Pass.SignalsChecked);
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<WatchdogRunner>
    {
        public readonly List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task TablesMissing_LogsAWarning_DegradesBoth_IsEmailed_ExitZero()
    {
        var repo = new DispatcherRepo { Snapshot = DispatcherSnapshot.NoPasses(Now) with { TablesMissing = true } };
        var sink = new Sink();
        var notifier = new Notifier();
        var log = new CapturingLogger();
        var runner = new WatchdogRunner(new Repo(), notifier, sink, Options.Create(Settings()), repo,
            Options.Create(new DispatcherSettings { Enabled = true }), log);

        Assert.Equal(0, await runner.RunAsync(default));

        Assert.Contains(log.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains("core.DispatcherPass / core.LoaderRunRequest (with LaunchRecordedAt) are not visible"));
        Assert.DoesNotContain("DISPATCHER_SILENT", sink.Pass!.SignalsChecked);
        Assert.Contains("DISPATCHER_SILENT", sink.Pass.SignalsDegraded);
        Assert.Contains("DISPATCH_FAILED", sink.Pass.SignalsDegraded);
        Assert.Contains(sink.Pass.Findings, f => f.FindingKey == "DEGRADED|DISPATCHER_QUERY");
        Assert.Equal(WatchdogPassStatus.Degraded, sink.Pass.Status);
        Assert.Contains(notifier.Report!.Degraded, d => d.StartsWith("dispatcher ("));
        Assert.False(sink.Pass.DispatcherSwitchedOff);
    }

    private sealed class ThrowingOptions : IOptions<DispatcherSettings>
    {
        public DispatcherSettings Value => throw new InvalidOperationException("Platform:Dispatcher is not bindable");
    }

    [Fact]
    public async Task NonBindableDispatcherOptions_DegradeAsDispatcherQuery_ExitZero()
    {
        var sink = new Sink();
        var notifier = new Notifier();
        var runner = new WatchdogRunner(new Repo(), notifier, sink, Options.Create(Settings()), new DispatcherRepo(),
            new ThrowingOptions(), NullLogger<WatchdogRunner>.Instance);

        Assert.Equal(0, await runner.RunAsync(default));

        Assert.Equal(WatchdogPassStatus.Degraded, sink.Pass!.Status);
        Assert.Contains("DISPATCHER_SILENT", sink.Pass.SignalsDegraded);
        Assert.Contains("DISPATCH_FAILED", sink.Pass.SignalsDegraded);
        Assert.Contains(sink.Pass.Findings, f => f.FindingKey == "DEGRADED|DISPATCHER_QUERY");
    }

    [Fact]
    public async Task DisabledSevenArgRunner_IsIdenticalToTheFiveArgRunner()
    {
        // An overdue loader so there is an email to compare.
        static IWatchdogRepository OverdueRepo() => new OverdueWatchdogRepo();

        var sinkA = new Sink();
        var notifierA = new Notifier();
        var five = new WatchdogRunner(OverdueRepo(), notifierA, sinkA, Options.Create(OverdueSettings()),
            NullLogger<WatchdogRunner>.Instance);
        var sinkB = new Sink();
        var notifierB = new Notifier();
        var seven = new WatchdogRunner(OverdueRepo(), notifierB, sinkB, Options.Create(OverdueSettings()),
            new DispatcherRepo(), Options.Create(new DispatcherSettings { Enabled = false }),
            NullLogger<WatchdogRunner>.Instance);

        var exitA = await five.RunAsync(default);
        var exitB = await seven.RunAsync(default);

        Assert.Equal(exitA, exitB);
        Assert.Equal(sinkA.Pass!.SignalsChecked, sinkB.Pass!.SignalsChecked);
        Assert.Equal(sinkA.Pass.SignalsDegraded, sinkB.Pass.SignalsDegraded);
        Assert.Equal(sinkA.Pass.Findings.Select(f => f.FindingKey), sinkB.Pass.Findings.Select(f => f.FindingKey));
        Assert.True(notifierA.Report!.ShouldNotify);
        Assert.Equal(notifierA.Report.ShouldNotify, notifierB.Report!.ShouldNotify);
        var a = notifierA.Report.BuildMessage();
        var b = notifierB.Report.BuildMessage();
        Assert.Equal(a.Subject, b.Subject);
        Assert.Equal(a.Body, b.Body);
    }

    private static WatchdogSettings OverdueSettings() => new()
    {
        Loaders = new(StringComparer.OrdinalIgnoreCase) { ["NGX"] = new WatchdogLoaderSettings { MaxGapHours = 1 } }
    };

    private sealed class OverdueWatchdogRepo : IWatchdogRepository
    {
        private readonly Repo _inner = new();
        public Task<IReadOnlyList<LoaderLastRun>> GetLastRunsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LoaderLastRun>>(new[] { new LoaderLastRun("NGX", new DateTime(2020, 1, 1)) });
        public Task<IReadOnlyList<StuckRun>> GetStuckRunsAsync(int h, int d, string? host, CancellationToken ct) =>
            _inner.GetStuckRunsAsync(h, d, host, ct);
        public Task<RecentFailuresResult> GetRecentFailuresAsync(int h, DateTime n, bool s, CancellationToken ct) =>
            _inner.GetRecentFailuresAsync(h, n, s, ct);
        public Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            _inner.ResolveFailuresByRunIdAsync(ids, ct);
        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            _inner.GetDailyVolumesAsync(f, t, ct);
        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            _inner.GetVolumeExcludedDaysAsync(f, t, ct);
    }
}
