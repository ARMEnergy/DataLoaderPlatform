using DataLoader.Core.Abstractions;
using DataLoader.Core.Concurrency;
using DataLoader.Core.Configuration;
using DataLoader.Core.Hosting;
using DataLoader.Core.Notifications;
using DataLoader.Core.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// The host's side of the opt-in failure-streak rule (<c>Platform:Notifications:Loaders</c>):
/// which payloads reach the notifier, and that every loader without the rule, and every run the
/// rule cannot judge, is reported exactly as before.
/// </summary>
public class PlatformHostFailureStreakTests
{
    private const string Intraday = "NUCORE_Intraday";

    // ------------------------------------------------------------------ fakes

    private sealed class FakeModule : ILoaderModule
    {
        private readonly Func<LoaderRunContext, Task<LoaderRunResult>> _run;
        public FakeModule(string id, Func<LoaderRunContext, Task<LoaderRunResult>> run)
        {
            LoaderId = id; _run = run;
        }
        public string LoaderId { get; }
        public string DisplayName => LoaderId;
        public void RegisterServices(IServiceCollection services, IConfiguration configuration) { }
        public Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context) => _run(context);

        public static FakeModule Succeeding(string id) => new(id, _ =>
            Task.FromResult(new LoaderRunResult { LoaderId = id, Success = true, WorkUnitsTotal = 3, WorkUnitsSucceeded = 3 }));
        public static FakeModule Failing(string id) => new(id, _ =>
            Task.FromResult(LoaderRunResult.Failed(id, "boom", TimeSpan.Zero)));
    }

    private sealed class FakeRunLog : ILoadLogRepository
    {
        public Task BeginRunAsync(Guid runId, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteRunAsync(Guid runId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task<LoadLogHandle?> BeginAsync(string l, Guid r, string k, string d, CancellationToken ct) =>
            Task.FromResult<LoadLogHandle?>(null);
        public Task CompleteSuccessAsync(LoadLogHandle h, int n, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteFailureAsync(LoadLogHandle h, string m, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeLock : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeOverlapGuard : ILoaderOverlapGuard
    {
        public bool Skip;
        public Task<IAsyncDisposable?> TryAcquireAsync(string loaderId, CancellationToken ct) =>
            Task.FromResult<IAsyncDisposable?>(Skip ? null : new FakeLock());
    }

    private sealed class FakeAdditionalProcesses : IAdditionalProcessRunner
    {
        public HashSet<string> FailFor { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<AdditionalProcessFailure?> RunAsync(string loaderId, Guid runId, CancellationToken ct) =>
            Task.FromResult(FailFor.Contains(loaderId)
                ? new AdditionalProcessFailure(loaderId, "merge failed", TimeSpan.FromSeconds(1))
                : null);
    }

    private sealed class FakeSweeper : ILoadLogSweeper
    {
        public int Returns;
        public Task<int> AbandonStaleAsync(Guid currentRunId, CancellationToken ct) => Task.FromResult(Returns);
    }

    private sealed class CapturingNotifier : IFailureNotifier
    {
        public readonly List<INotificationPayload> Payloads = new();
        public Task<NotificationOutcome> NotifyAsync(INotificationPayload payload, CancellationToken ct)
        {
            Payloads.Add(payload);
            return Task.FromResult(NotificationOutcome.Sent);
        }
    }

    private sealed class FakeHistory : IFailureStreakHistory
    {
        public IReadOnlyList<StreakHistoryRun> Rows = Array.Empty<StreakHistoryRun>();
        public Exception? Throw;
        public bool Hang;
        public readonly List<(string Loader, Guid RunId, DateTime NowCentral)> Calls = new();

        public async Task<IReadOnlyList<StreakHistoryRun>> GetRecentRunsAsync(
            string loaderName, Guid currentRunId, DateTime nowCentral, CancellationToken cancellationToken)
        {
            Calls.Add((loaderName, currentRunId, nowCentral));
            if (Hang) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Throw is not null) throw Throw;
            return Rows;
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public readonly List<(LogLevel Level, string Message)> Entries = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    // ------------------------------------------------------------------ helpers

    private static readonly DateTime Earlier = new(2026, 12, 21, 13, 0, 0);

    private static StreakHistoryRun F(int minutesAfter) => new(Earlier.AddMinutes(minutesAfter), false, true);
    private static StreakHistoryRun S(int minutesAfter) => new(Earlier.AddMinutes(minutesAfter), true, false);

    private static NotificationSettings Settings(string loader = Intraday, int alertAfter = 3,
        double repeatAfterHours = 6, bool notifyRecovery = true) => new()
    {
        Loaders =
        {
            [loader] = new LoaderNotificationSettings
            {
                AlertAfterConsecutiveFailures = alertAfter,
                RepeatAfterHours = repeatAfterHours,
                NotifyRecovery = notifyRecovery
            }
        }
    };

    private static FailureStreakGate Gate(NotificationSettings settings, FakeHistory history,
        ILogger<FailureStreakGate>? logger = null) =>
        new(settings, history, logger ?? NullLogger<FailureStreakGate>.Instance);

    private static PlatformHost Build(
        IEnumerable<ILoaderModule> modules,
        IFailureNotifier notifier,
        FailureStreakGate? gate,
        FakeSweeper? sweeper = null,
        FakeAdditionalProcesses? hook = null,
        FakeOverlapGuard? guard = null)
        => new(
            new ServiceCollection().BuildServiceProvider(),
            modules.ToList(),
            new FakeRunLog(),
            guard ?? new FakeOverlapGuard(),
            hook ?? new FakeAdditionalProcesses(),
            Options.Create(new PlatformSettings { MaxConcurrentLoaders = 1, AbandonStaleLoadLogs = true }),
            NullLogger<PlatformHost>.Instance,
            sweeper,
            notifier,
            gate);

    // ------------------------------------------------------------------ unchanged behaviour

    [Fact]
    public async Task ALoaderWithoutARule_IsReportedOnEveryFailure_AndNoHistoryIsRead()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { F(10), S(0) } };

        var exit = await Build(new[] { FakeModule.Failing("Platts") }, notifier, Gate(Settings(), history))
            .RunAsync(default);

        Assert.Equal(1, exit);
        var report = Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads));
        Assert.True(report.ShouldNotify);
        Assert.Null(report.Footnote);
        Assert.Empty(history.Calls);
    }

    [Fact]
    public async Task ARuleWithAlertAfterZero_IsOff()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { S(0) } };

        await Build(new[] { FakeModule.Failing(Intraday) }, notifier, Gate(Settings(alertAfter: 0), history))
            .RunAsync(default);

        Assert.True(Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads)).ShouldNotify);
        Assert.Empty(history.Calls);
    }

    [Fact]
    public async Task ANegativeRule_IsOffWithAWarning_AndTheFailureIsSent()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { S(0) } };
        var logger = new CapturingLogger<FailureStreakGate>();

        var exit = await Build(new[] { FakeModule.Failing(Intraday) }, notifier,
            Gate(Settings(alertAfter: -3), history, logger)).RunAsync(default);

        Assert.Equal(1, exit);
        Assert.True(Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads)).ShouldNotify);
        Assert.Empty(history.Calls);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(Intraday));
    }

    [Fact]
    public async Task WithoutAGate_TheHostBehavesAsBefore()
    {
        var notifier = new CapturingNotifier();

        await Build(new[] { FakeModule.Failing(Intraday) }, notifier, gate: null).RunAsync(default);

        Assert.True(Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads)).ShouldNotify);
    }

    [Fact]
    public async Task ASuccessWithoutAStreak_HandsOverTheReportAsBefore()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { S(10), F(0) } };

        var exit = await Build(new[] { FakeModule.Succeeding(Intraday) }, notifier, Gate(Settings(), history))
            .RunAsync(default);

        Assert.Equal(0, exit);
        Assert.False(Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads)).ShouldNotify);
    }

    // ------------------------------------------------------------------ the rule applied

    [Fact]
    public async Task AFailureBelowTheThreshold_IsSuppressed_AndTheExitCodeIsUnchanged()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { F(10), S(0) } };   // this run is failure #2

        var exit = await Build(new[] { FakeModule.Failing(Intraday) }, notifier, Gate(Settings(), history))
            .RunAsync(default);

        Assert.Equal(1, exit);
        Assert.Empty(notifier.Payloads);
        var call = Assert.Single(history.Calls);
        Assert.Equal(Intraday, call.Loader);
        Assert.NotEqual(Guid.Empty, call.RunId);
    }

    [Fact]
    public async Task TheNthFailure_IsSent_WithAFootnoteSayingWhy()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { F(20), F(10), S(0) } };

        await Build(new[] { FakeModule.Failing(Intraday) }, notifier, Gate(Settings(), history)).RunAsync(default);

        var report = Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads));
        Assert.True(report.ShouldNotify);
        Assert.StartsWith("Alerting after 3 consecutive failed runs", report.Footnote);
        Assert.Contains("Alerting after 3 consecutive failed runs", report.BuildMessage().Body);
        // The history read excluded this very run by the id the report carries.
        Assert.Equal(report.RunId, Assert.Single(history.Calls).RunId);
    }

    [Fact]
    public async Task TheRuleMatchesTheLoaderNameCaseInsensitively()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { F(10), S(0) } };

        await Build(new[] { FakeModule.Failing(Intraday) }, notifier, Gate(Settings("nucore_intraday"), history))
            .RunAsync(default);

        Assert.Empty(notifier.Payloads);
    }

    [Fact]
    public async Task ASuppressedFailure_IsStillSent_WhenTheRunAlsoClosedStaleRows()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { F(10), S(0) } };

        await Build(new[] { FakeModule.Failing(Intraday) }, notifier, Gate(Settings(), history),
            sweeper: new FakeSweeper { Returns = 2 }).RunAsync(default);

        var report = Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads));
        Assert.Equal(2, report.StaleRowsClosed);
        Assert.Single(report.Results, r => !r.Success);
        Assert.Null(report.Footnote);   // exactly as today
    }

    [Fact]
    public async Task ASuppressedFailure_IsStillSent_WhenThePostRunChainFailed()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { F(10), S(0) } };
        var hook = new FakeAdditionalProcesses { FailFor = { Intraday } };

        await Build(new[] { FakeModule.Failing(Intraday) }, notifier, Gate(Settings(), history), hook: hook)
            .RunAsync(default);

        var report = Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads));
        Assert.Single(report.PostRunFailures);
    }

    [Fact]
    public async Task AFailedHistoryRead_FailsOpen_AndSendsAsToday()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Throw = new InvalidOperationException("db down") };
        var logger = new CapturingLogger<FailureStreakGate>();

        var exit = await Build(new[] { FakeModule.Failing(Intraday) }, notifier,
            Gate(Settings(), history, logger)).RunAsync(default);

        Assert.Equal(1, exit);
        var report = Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads));
        Assert.True(report.ShouldNotify);
        Assert.Null(report.Footnote);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("fail open"));
    }

    [Fact]
    public async Task AHistoryReadThatHangs_IsCutOff_AndTheFailureIsSent()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Hang = true };
        var gate = new FailureStreakGate(Settings(), history, NullLogger<FailureStreakGate>.Instance)
        {
            HistoryReadTimeout = TimeSpan.FromMilliseconds(50)
        };

        await Build(new[] { FakeModule.Failing(Intraday) }, notifier, gate).RunAsync(default);

        Assert.True(Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads)).ShouldNotify);
    }

    [Fact]
    public async Task TwoLoadersInOneRun_TheRuleIsNotApplied()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { F(10), S(0) } };
        var settings = Settings();
        settings.Loaders["Platts"] = new LoaderNotificationSettings { AlertAfterConsecutiveFailures = 3 };

        await Build(new[] { FakeModule.Failing(Intraday), FakeModule.Failing("Platts") }, notifier,
            Gate(settings, history)).RunAsync(default);

        var report = Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads));
        Assert.Equal(2, report.Results.Count(r => !r.Success));
        Assert.Empty(history.Calls);
    }

    [Fact]
    public async Task AnOverlapSkip_IsNeutral_AndReadsNoHistory()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { F(20), F(10), F(0) } };

        var exit = await Build(new[] { FakeModule.Succeeding(Intraday) }, notifier, Gate(Settings(), history),
            guard: new FakeOverlapGuard { Skip = true }).RunAsync(default);

        Assert.Equal(0, exit);
        Assert.False(Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads)).ShouldNotify);
        Assert.Empty(history.Calls);
    }

    [Fact]
    public async Task ARecoveryAfterAnAlertedStreak_SendsTheReportAndARecoveryNotice()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { F(60), F(50), F(40), F(30), F(20), F(10), F(0), S(-10) } };

        var exit = await Build(new[] { FakeModule.Succeeding(Intraday) }, notifier, Gate(Settings(), history))
            .RunAsync(default);

        Assert.Equal(0, exit);
        Assert.Equal(2, notifier.Payloads.Count);
        Assert.False(Assert.IsType<RunFailureReport>(notifier.Payloads[0]).ShouldNotify);

        var notice = Assert.IsType<FailureStreakRecoveryNotice>(notifier.Payloads[1]);
        Assert.True(notice.ShouldNotify);
        Assert.Equal(Intraday, notice.LoaderId);
        Assert.Equal(7, notice.FailedRuns);
        Assert.Equal(Earlier, notice.FirstFailedRunStartCentral);
        Assert.Equal(Earlier.AddMinutes(60), notice.LastFailedRunStartCentral);
        Assert.Equal(((RunFailureReport)notifier.Payloads[0]).RunId, notice.RunId);
        Assert.Equal("RECOVERED: NUCORE_Intraday after 7 failed runs", notice.BuildMessage().Subject);
    }

    [Fact]
    public async Task NoRecoveryNotice_WhenNotifyRecoveryIsOff_AndNoHistoryIsRead()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Rows = new[] { F(20), F(10), F(0), S(-10) } };

        await Build(new[] { FakeModule.Succeeding(Intraday) }, notifier,
            Gate(Settings(notifyRecovery: false), history)).RunAsync(default);

        Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads));
        Assert.Empty(history.Calls);
    }

    [Fact]
    public async Task AFailedHistoryReadOnASuccess_SendsNoRecoveryNotice_AndDoesNotThrow()
    {
        var notifier = new CapturingNotifier();
        var history = new FakeHistory { Throw = new InvalidOperationException("db down") };

        var exit = await Build(new[] { FakeModule.Succeeding(Intraday) }, notifier, Gate(Settings(), history))
            .RunAsync(default);

        Assert.Equal(0, exit);
        Assert.False(Assert.IsType<RunFailureReport>(Assert.Single(notifier.Payloads)).ShouldNotify);
    }

    // ------------------------------------------------------------------ the recovery notice itself

    [Fact]
    public void TheRecoveryNotice_NamesTheHostLoaderRunAndTheStreak()
    {
        var runId = Guid.NewGuid();
        var notice = new FailureStreakRecoveryNotice
        {
            HostName = "ARMH-OPSDB01",
            LoaderId = Intraday,
            RunId = runId,
            RecoveredRunStartCentral = new DateTime(2026, 12, 21, 14, 30, 5),
            FailedRuns = 7,
            FirstFailedRunStartCentral = new DateTime(2026, 12, 21, 13, 10, 2),
            LastFailedRunStartCentral = new DateTime(2026, 12, 21, 14, 20, 3),
            AlertAfterConsecutiveFailures = 3
        };

        var message = notice.BuildMessage();

        Assert.Equal("RECOVERED: NUCORE_Intraday after 7 failed runs", message.Subject);
        Assert.Contains("ARMH-OPSDB01", message.Body);
        Assert.Contains(runId.ToString(), message.Body);
        Assert.Contains("2026-12-21 13:10:02 Central", message.Body);
        Assert.Contains("2026-12-21 14:20:03 Central", message.Body);
        Assert.Contains("2026-12-21 14:30:05 Central", message.Body);
        Assert.Contains(@"Log\NUCORE_Intraday.log", message.Body);
    }

    [Fact]
    public void TheRecoveryNotice_SaysAtLeast_WhenTheStreakStartIsUnknown()
    {
        var notice = new FailureStreakRecoveryNotice
        {
            HostName = "h", LoaderId = Intraday, FailedRuns = 1008, StreakStartKnown = false,
            AlertAfterConsecutiveFailures = 3
        };

        Assert.Equal("RECOVERED: NUCORE_Intraday after at least 1008 failed runs", notice.BuildMessage().Subject);
    }

    [Fact]
    public async Task TheRecoveryNotice_GoesThroughTheNotifiersSubjectPrefix()
    {
        var sender = new CapturingSender();
        var notifier = new FailureNotifier(sender,
            new NotificationSettings { Enabled = true, SubjectPrefix = "[DataLoader]" },
            NullLogger<FailureNotifier>.Instance);

        var outcome = await notifier.NotifyAsync(new FailureStreakRecoveryNotice
        {
            HostName = "h", LoaderId = Intraday, FailedRuns = 7, AlertAfterConsecutiveFailures = 3
        }, default);

        Assert.Equal(NotificationOutcome.Sent, outcome);
        Assert.Equal("[DataLoader] RECOVERED: NUCORE_Intraday after 7 failed runs", Assert.Single(sender.Sent).Subject);
    }

    private sealed class CapturingSender : INotificationSender
    {
        public readonly List<NotificationMessage> Sent = new();
        public Task SendAsync(NotificationMessage message, CancellationToken cancellationToken)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    // ------------------------------------------------------------------ the SQL read's shape

    [Fact]
    public void TheHistoryRead_IsABoundedReadOnlySelectForOneLoader_ExcludingTheCurrentRun()
    {
        var sql = SqlFailureStreakHistory.RecentRunsSql;

        Assert.Contains("SELECT TOP (2000) s.StartTime, s.Success, s.HasErrors", sql);
        Assert.Contains("FROM core.LoaderRun_Summary AS s", sql);
        Assert.Contains("s.LoaderName = @LoaderName", sql);
        Assert.Contains("s.StartTime >= DATEADD(day, -7, @NowCentral)", sql);
        Assert.Contains("r.LoaderRunId = s.LoaderRunId", sql);
        Assert.Contains("r.RunId = @RunId", sql);
        Assert.Contains("NOT EXISTS", sql);
        Assert.Contains("ORDER BY s.LoaderRunId DESC", sql);
        Assert.Equal(2000, SqlFailureStreakHistory.MaxRows);
        Assert.Equal(7, SqlFailureStreakHistory.LookbackDays);

        foreach (var verb in new[] { "INSERT", "UPDATE", "DELETE", "MERGE", "EXEC", "DROP", "ALTER", "CREATE", "TRUNCATE" })
            Assert.DoesNotContain(verb, sql, StringComparison.OrdinalIgnoreCase);
    }
}
