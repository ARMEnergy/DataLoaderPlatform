using DataLoader.Core.Abstractions;
using DataLoader.Core.Concurrency;
using DataLoader.Core.Configuration;
using DataLoader.Core.Hosting;
using DataLoader.Core.Notifications;
using DataLoader.Core.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// The host's side of failure notification: who gets told, and when nobody
/// should be.
/// </summary>
public class PlatformHostNotificationTests
{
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
            Task.FromResult(new LoaderRunResult { LoaderId = id, Success = true }));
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
        public Task<IAsyncDisposable?> TryAcquireAsync(string loaderId, CancellationToken ct) =>
            Task.FromResult<IAsyncDisposable?>(new FakeLock());
    }

    private sealed class SkippingOverlapGuard : ILoaderOverlapGuard
    {
        public Task<IAsyncDisposable?> TryAcquireAsync(string loaderId, CancellationToken ct) =>
            Task.FromResult<IAsyncDisposable?>(null);
    }

    private sealed class FakeAdditionalProcesses : IAdditionalProcessRunner
    {
        /// <summary>Loaders whose post-run chain "fails"; every other loader's succeeds.</summary>
        public HashSet<string> FailFor { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Throw;

        public Task<AdditionalProcessFailure?> RunAsync(string loaderId, Guid runId, CancellationToken ct)
        {
            if (Throw) throw new InvalidOperationException("hook blew up");
            return Task.FromResult(FailFor.Contains(loaderId)
                ? new AdditionalProcessFailure(loaderId,
                    $"core.usp_RunAdditionalProcesses: 1 of 2 post-run step(s) failed for {loaderId}. First: Mako.dlp.merge_x: Msg 547",
                    TimeSpan.FromSeconds(46))
                : null);
        }
    }

    private sealed class FakeSweeper : ILoadLogSweeper
    {
        public int Returns;
        public Task<int> AbandonStaleAsync(Guid currentRunId, CancellationToken ct) => Task.FromResult(Returns);
    }

    /// <summary>Captures what the host decided to report, without a transport.</summary>
    private sealed class CapturingNotifier : IFailureNotifier
    {
        public readonly List<INotificationPayload> Payloads = new();
        public bool Throw;

        public Task<NotificationOutcome> NotifyAsync(INotificationPayload payload, CancellationToken ct)
        {
            Payloads.Add(payload);
            // The real notifier never throws. This proves the host does not
            // depend on that politeness.
            return Throw
                ? Task.FromException<NotificationOutcome>(new InvalidOperationException("notifier blew up"))
                : Task.FromResult(NotificationOutcome.Sent);
        }

        public RunFailureReport Single() => Assert.IsType<RunFailureReport>(Assert.Single(Payloads));
    }

    private static PlatformHost Build(
        IEnumerable<ILoaderModule> modules,
        IFailureNotifier? notifier = null,
        ILoadLogSweeper? sweeper = null,
        FakeAdditionalProcesses? hook = null)
        => new(
            new ServiceCollection().BuildServiceProvider(),
            modules.ToList(),
            new FakeRunLog(),
            new FakeOverlapGuard(),
            hook ?? new FakeAdditionalProcesses(),
            Options.Create(new PlatformSettings { MaxConcurrentLoaders = 1, AbandonStaleLoadLogs = true }),
            NullLogger<PlatformHost>.Instance,
            sweeper,
            notifier);

    // ------------------------------------------------------------------ tests

    [Fact]
    public async Task Notifies_WhenALoaderFails()
    {
        var notifier = new CapturingNotifier();

        var exit = await Build(new[] { FakeModule.Failing("Platts") }, notifier).RunAsync(default);

        Assert.Equal(1, exit);
        var report = notifier.Single();
        Assert.True(report.ShouldNotify);
        Assert.Equal("Platts", Assert.Single(report.Results).LoaderId);
    }

    [Fact]
    public async Task DoesNotNotify_WhenEverythingSucceeded()
    {
        var notifier = new CapturingNotifier();

        var exit = await Build(new[] { FakeModule.Succeeding("Platts") }, notifier).RunAsync(default);

        Assert.Equal(0, exit);
        // The host hands over a report UNCONDITIONALLY; deciding not to send is
        // the notifier's job. Assert the handoff happened before asserting what
        // it said, or this passes even if the call is deleted entirely.
        var report = notifier.Single();
        Assert.False(report.ShouldNotify);
    }

    [Fact]
    public async Task NotifiesOncePerRun_NotOncePerLoader()
    {
        // A run with several loaders must produce ONE report carrying all of
        // them, not one report each. Moving the notify call inside the
        // per-module lambda would silently turn a 4-loader run into 4 emails.
        var notifier = new CapturingNotifier();
        var modules = new[]
        {
            FakeModule.Failing("Platts"),
            FakeModule.Succeeding("Vulcan"),
            FakeModule.Failing("CWG")
        };

        var exit = await Build(modules, notifier).RunAsync(default);

        Assert.Equal(1, exit);
        var report = notifier.Single();                 // exactly one payload
        Assert.Equal(3, report.Results.Count);          // carrying every loader
        Assert.Equal(2, report.Results.Count(r => !r.Success));
    }

    [Fact]
    public async Task AnOverlapSkipIsNotReportedAsAFailure()
    {
        // The guard records Success = true with an explanatory message when
        // another process already holds the loader's lock. That is routine,
        // not news — and it happens on every schedule tick where a previous
        // run is still going.
        var notifier = new CapturingNotifier();
        var host = new PlatformHost(
            new ServiceCollection().BuildServiceProvider(),
            new ILoaderModule[] { FakeModule.Succeeding("Platts") },
            new FakeRunLog(),
            new SkippingOverlapGuard(),
            new FakeAdditionalProcesses(),
            Options.Create(new PlatformSettings { MaxConcurrentLoaders = 1, AbandonStaleLoadLogs = true }),
            NullLogger<PlatformHost>.Instance,
            null,
            notifier);

        var exit = await host.RunAsync(default);

        Assert.Equal(0, exit);
        Assert.False(notifier.Single().ShouldNotify);
    }

    [Fact]
    public async Task Notifies_WhenAnEarlierRunLeftRowsOpen_EvenThoughThisRunSucceeded()
    {
        var notifier = new CapturingNotifier();
        var sweeper = new FakeSweeper { Returns = 3 };

        var exit = await Build(new[] { FakeModule.Succeeding("Platts") }, notifier, sweeper).RunAsync(default);

        Assert.Equal(0, exit);                 // this run was fine
        var report = notifier.Single();
        Assert.Equal(3, report.StaleRowsClosed);
        Assert.True(report.ShouldNotify);      // but there is still news
    }

    [Fact]
    public async Task TheReportCarriesTheRunIdAndHostName()
    {
        var notifier = new CapturingNotifier();

        await Build(new[] { FakeModule.Failing("Platts") }, notifier).RunAsync(default);

        var report = notifier.Single();
        Assert.NotEqual(Guid.Empty, report.RunId);
        Assert.False(string.IsNullOrWhiteSpace(report.HostName));
    }

    [Fact]
    public async Task ANotifierThatThrowsDoesNotChangeTheRunsOutcome()
    {
        // Belt and braces: the real notifier swallows everything, but the host
        // must not rely on that.
        var notifier = new CapturingNotifier { Throw = true };

        var exit = await Build(new[] { FakeModule.Failing("Platts") }, notifier).RunAsync(default);

        Assert.Equal(1, exit);   // the loader's failure, not the notifier's
    }

    [Fact]
    public async Task ASucceedingRunWithAThrowingNotifierStillExitsZero()
    {
        var notifier = new CapturingNotifier { Throw = true };
        var sweeper = new FakeSweeper { Returns = 2 };   // forces a notify attempt

        var exit = await Build(new[] { FakeModule.Succeeding("Platts") }, notifier, sweeper).RunAsync(default);

        Assert.Equal(0, exit);
    }

    // ------------------------------------------------------- post-run chain (2026-12-01)

    [Fact]
    public async Task Notifies_WhenOnlyThePostRunChainFailed_AndTheExitCodeStaysZero()
    {
        // The Criterion case: the load succeeds, its Mako merge fails every run. Until
        // 2026-12-01 that reached nobody. It is reported now, without turning the load
        // into a failure.
        var notifier = new CapturingNotifier();
        var hook = new FakeAdditionalProcesses { FailFor = { "Criterion" } };

        var exit = await Build(new[] { FakeModule.Succeeding("Criterion") }, notifier, hook: hook).RunAsync(default);

        Assert.Equal(0, exit);
        var report = notifier.Single();
        Assert.True(report.ShouldNotify);
        Assert.True(Assert.Single(report.Results).Success);
        Assert.Equal("Criterion", Assert.Single(report.PostRunFailures).LoaderId);
    }

    [Fact]
    public async Task ReportsOnlyTheLoadersWhoseChainFailed()
    {
        var notifier = new CapturingNotifier();
        var hook = new FakeAdditionalProcesses { FailFor = { "EOX" } };
        var modules = new[] { FakeModule.Succeeding("Criterion"), FakeModule.Succeeding("EOX") };

        await Build(modules, notifier, hook: hook).RunAsync(default);

        Assert.Equal("EOX", Assert.Single(notifier.Single().PostRunFailures).LoaderId);
    }

    [Fact]
    public async Task AHookThatThrowsIsReportedAsAPostRunFailure_NotLost()
    {
        var notifier = new CapturingNotifier();
        var hook = new FakeAdditionalProcesses { Throw = true };

        var exit = await Build(new[] { FakeModule.Succeeding("Platts") }, notifier, hook: hook).RunAsync(default);

        Assert.Equal(0, exit);
        var failure = Assert.Single(notifier.Single().PostRunFailures);
        Assert.Equal("Platts", failure.LoaderId);
        Assert.Contains("hook blew up", failure.Message);
    }

    [Fact]
    public async Task WorksWithNoNotifierRegistered()
    {
        // The parameter is optional so existing host tests keep compiling and
        // so a deployment with notifications absent still runs.
        var exit = await Build(new[] { FakeModule.Failing("Platts") }).RunAsync(default);

        Assert.Equal(1, exit);
    }
}
