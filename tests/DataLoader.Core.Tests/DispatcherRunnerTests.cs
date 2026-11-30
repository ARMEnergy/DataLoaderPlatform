using DataLoader.Core.Configuration;
using DataLoader.Core.Dispatcher;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

public sealed class DispatcherRunnerTests
{
    private static DateTimeOffset C(int d, int h, int mi) => new(2026, 11, d, h, mi, 0, TimeSpan.FromHours(-6));

    // ------------------------------------------------------------------ fakes

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    private sealed class Req
    {
        public long Id;
        public int LoaderId;
        public string LoaderName = "";
        public RunRequestType Type;
        public RunRequestStatus Status = RunRequestStatus.Queued;
        public DateTimeOffset? DueAt;
        public DateTimeOffset RequestedAt = C(27, 0, 0);
        public string? Detail;
        public int? ProcessId;
        public DateTimeOffset? ProcessStartedAt;
        public DateTimeOffset? KillAfterAt;
        public bool LaunchRecorded;
    }

    /// <summary>Keeps warning messages so a test can check what was logged.</summary>
    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<DispatcherRunner>
    {
        public readonly List<string> Warnings = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class FakeSession : IDispatcherSession
    {
        public readonly List<LoaderScheduleRow> Schedules = new();
        public readonly List<CronLine> Cron = new();
        public readonly List<Req> Requests = new();
        public readonly HashSet<string> Running = new();
        /// <summary>Loaders whose schedule row has IsEnabled = 0 (GetQueued still returns their requests).</summary>
        public readonly HashSet<int> DisabledLoaders = new();
        public readonly List<LaunchedRequest> Launched = new();
        public readonly List<(long Id, string Detail)> Killed = new();
        public SlotOutcome? ForceOutcome;
        public int Began;
        public int? MaxRowsAsked;
        public PassTotals? Totals;
        public string? ErrorText;
        public bool Disposed;
        private long _next = 100;

        public Req AddOnDemand(int loaderId, string name)
        {
            var r = new Req { Id = _next++, LoaderId = loaderId, LoaderName = name, Type = RunRequestType.OnDemand };
            Requests.Add(r);
            return r;
        }

        /// <summary>A slot request left Queued by an earlier pass (e.g. the loader was running then).</summary>
        public Req AddQueuedSlot(int loaderId, string name, DateTimeOffset dueAt)
        {
            var r = new Req
            {
                Id = _next++, LoaderId = loaderId, LoaderName = name, Type = RunRequestType.CatchUp, DueAt = dueAt,
                RequestedAt = dueAt.AddMinutes(1)
            };
            Requests.Add(r);
            return r;
        }

        public Exception? BeginPassThrows;

        public Task<long> BeginPassAsync(string h, string? v, CancellationToken ct)
        {
            Began++;
            return BeginPassThrows is not null ? Task.FromException<long>(BeginPassThrows) : Task.FromResult(1L);
        }

        public Exception? GetSchedulesThrows, GetLaunchedThrows;

        public Task<(IReadOnlyList<LoaderScheduleRow>, IReadOnlyList<CronLine>)> GetSchedulesAsync(CancellationToken ct) =>
            GetSchedulesThrows is not null
                ? Task.FromException<(IReadOnlyList<LoaderScheduleRow>, IReadOnlyList<CronLine>)>(GetSchedulesThrows)
                // Like usp_DispatcherGetSchedules: enabled rows only.
                : Task.FromResult<(IReadOnlyList<LoaderScheduleRow>, IReadOnlyList<CronLine>)>((
                    Schedules.Where(s => !DisabledLoaders.Contains(s.LoaderId)).ToList(),
                    Cron.Where(c => !DisabledLoaders.Contains(c.LoaderId)).ToList()));

        public Task<SlotOutcome> RecordSlotAsync(SlotDecision d, CancellationToken ct)
        {
            if (ForceOutcome is { } forced) return Task.FromResult(forced);
            if (Requests.Any(r => r.LoaderId == d.LoaderId && r.DueAt >= d.DueAt)) return Task.FromResult(SlotOutcome.AlreadyHandled);
            var queued = Requests.FirstOrDefault(r => r.LoaderId == d.LoaderId && r.Status == RunRequestStatus.Queued);
            // Like usp_DispatcherRecordSlot: an OnDemand Queued request covers the slot; a Queued SLOT is
            // superseded by a newer one that is not a skip.
            var covered = !d.Skip && queued is { DueAt: null };
            if (!d.Skip && queued is { DueAt: not null })
            {
                queued.Status = RunRequestStatus.Skipped;
                var note = $"superseded by slot {d.DueAt:yyyy-MM-dd HH:mm zzz}";
                queued.Detail = queued.Detail is null ? note : queued.Detail + " | " + note;
            }
            var skip = d.Skip || covered;
            Requests.Add(new Req
            {
                Id = _next++, LoaderId = d.LoaderId, LoaderName = d.LoaderName, Type = d.Type, DueAt = d.DueAt,
                Status = skip ? RunRequestStatus.Skipped : RunRequestStatus.Queued,
                Detail = covered ? $"covered by request {queued!.Id}" : d.Detail
            });
            return Task.FromResult(skip ? SlotOutcome.Skipped : SlotOutcome.Queued);
        }

        public Task<IReadOnlyList<QueuedRequest>> GetQueuedAsync(int maxRows, CancellationToken ct)
        {
            MaxRowsAsked = maxRows;
            IReadOnlyList<QueuedRequest> list = Requests.Where(r => r.Status == RunRequestStatus.Queued).OrderBy(r => r.Id).Take(maxRows)
                .Select(r =>
                {
                    var s = Schedules.FirstOrDefault(x => x.LoaderId == r.LoaderId);
                    return new QueuedRequest(r.Id, r.LoaderId, r.LoaderName, r.Type, r.DueAt, r.RequestedAt,
                        s?.Source, s?.TaskName, s is null ? null : !DisabledLoaders.Contains(r.LoaderId), s?.CatchUpMinutes);
                }).ToList();
            return Task.FromResult(list);
        }

        /// <summary>Runs inside IsLoaderRunningAsync (e.g. to cancel the pass just before a claim).</summary>
        public Action? OnIsRunning;

        public Task<bool> IsLoaderRunningAsync(string name, CancellationToken ct)
        {
            OnIsRunning?.Invoke();
            return Task.FromResult(Running.Contains(name));
        }

        public Task CompleteRequestAsync(long id, RunRequestStatus status, string? detail, CancellationToken ct)
        {
            Assert.False(ct.CanBeCanceled, "CompleteRequest records a decision and must not be cancellable");
            Assert.True(status is RunRequestStatus.Skipped or RunRequestStatus.Failed,
                $"CompleteRequest with {status}: only the claim may start a request");
            var r = Requests.Single(x => x.Id == id);
            Assert.Equal(RunRequestStatus.Queued, r.Status);
            r.Status = status;
            r.Detail = r.Detail is null ? detail : r.Detail + " | " + detail;
            return Task.CompletedTask;
        }

        /// <summary>Forces ClaimRequestAsync's answer (null: the real rule, Queued -> claimed).</summary>
        public bool? ClaimResult;
        public Exception? ClaimThrows;
        public int ClaimCalls;
        public Exception? RecordLaunchThrows;
        public int RecordLaunchCalls;

        public Task<bool> ClaimRequestAsync(long id, CancellationToken ct)
        {
            ClaimCalls++;
            Assert.False(ct.CanBeCanceled, "the claim must not be cancelled mid-command");
            if (ClaimThrows is not null) return Task.FromException<bool>(ClaimThrows);
            var r = Requests.Single(x => x.Id == id);
            if (ClaimResult is { } forced) return Task.FromResult(forced);
            if (r.Status != RunRequestStatus.Queued) return Task.FromResult(false);
            r.Status = RunRequestStatus.Started;
            r.Detail = r.Detail is null ? "launching" : r.Detail + " | launching";
            return Task.FromResult(true);
        }

        public Task RecordLaunchAsync(long id, bool succeeded, string? detail, int? pid, DateTimeOffset? ps,
            DateTimeOffset? killAfterAt, CancellationToken ct)
        {
            RecordLaunchCalls++;
            Assert.False(ct.CanBeCanceled, "RecordLaunch follows a side effect and must not be cancellable");
            if (RecordLaunchThrows is not null) throw RecordLaunchThrows;
            var r = Requests.Single(x => x.Id == id);
            // Like usp_DispatcherRecordLaunch: Started, LaunchRecordedAt IS NULL, KilledAt IS NULL (else 51014).
            if (r.Status != RunRequestStatus.Started || r.LaunchRecorded)
                throw new InvalidOperationException($"request {id} is not a claimed request");
            r.LaunchRecorded = true;
            r.Status = succeeded ? RunRequestStatus.Started : RunRequestStatus.Failed;
            r.Detail = detail;
            r.ProcessId = succeeded ? pid : null;
            r.ProcessStartedAt = succeeded ? ps : null;
            r.KillAfterAt = succeeded ? killAfterAt : null;
            return Task.CompletedTask;
        }

        public int? LookbackAsked;

        public Task<IReadOnlyList<LaunchedRequest>> GetLaunchedAsync(int lookbackHours, CancellationToken ct)
        {
            LookbackAsked = lookbackHours;
            if (GetLaunchedThrows is not null) return Task.FromException<IReadOnlyList<LaunchedRequest>>(GetLaunchedThrows);
            return Task.FromResult<IReadOnlyList<LaunchedRequest>>(Launched);
        }

        public Task<bool> MarkKilledAsync(long id, string detail, CancellationToken ct)
        {
            Assert.False(ct.CanBeCanceled, "MarkKilled follows a kill and must not be cancellable");
            Killed.Add((id, detail));
            return Task.FromResult(true);
        }

        public Task CompletePassAsync(long passId, PassTotals totals, string? errorText, int retention, CancellationToken ct)
        {
            Totals = totals;
            ErrorText = errorText;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class FakeStore : IDispatcherStore
    {
        public FakeSession? Session = new();
        public int Opened;
        public Exception? OpenThrows;
        public Task<IDispatcherSession?> TryOpenSessionAsync(CancellationToken ct)
        {
            Opened++;
            if (OpenThrows is not null) return Task.FromException<IDispatcherSession?>(OpenThrows);
            return Task.FromResult<IDispatcherSession?>(Session);
        }
    }

    private sealed class FakeLauncher : ILoaderProcessLauncher
    {
        public readonly List<(string Name, DateTimeOffset? At)> Calls = new();
        public readonly List<long> RequestIds = new();
        public Exception? Throw;
        public static readonly DateTimeOffset Started = new(2026, 11, 27, 6, 5, 0, TimeSpan.FromHours(-6));
        public LaunchedProcess Result = new(4242, Started, BrokeAwayFromJob: true, DispatcherInJob: true);
        public LaunchedProcess Launch(string name, long requestId, DateTimeOffset? at)
        {
            Calls.Add((name, at));
            RequestIds.Add(requestId);
            if (Throw is not null) throw Throw;
            return Result;
        }
    }

    private sealed class FakeTasks : ITaskSchedulerClient
    {
        public TaskState State = new(true, true, false, new DateTime(2026, 11, 26, 6, 0, 0));
        public bool AcceptRun = true;
        /// <summary>When set, the run shows up only on this many-th GetState after Run (1 = the first check).</summary>
        public int? ShowsUpOnCheck;
        public readonly List<string> Runs = new();
        public Exception? GetStateThrows, RunThrows;
        private int _checksAfterRun;
        public TaskState GetState(string path)
        {
            if (GetStateThrows is not null) throw GetStateThrows;
            if (Runs.Count > 0 && ShowsUpOnCheck is { } n && ++_checksAfterRun == n)
                State = State with { LastRunTime = State.LastRunTime.AddDays(1) };
            return State;
        }
        public void Run(string path)
        {
            Runs.Add(path);
            if (RunThrows is not null) throw RunThrows;
            if (AcceptRun && ShowsUpOnCheck is null) State = State with { LastRunTime = State.LastRunTime.AddDays(1) };
        }
    }

    private sealed class FakeProcesses : IProcessInspector
    {
        public readonly Dictionary<int, DateTimeOffset> Alive = new();
        public readonly List<int> Killed = new();
        public readonly List<(int Pid, DateTimeOffset Expected)> Calls = new();
        public readonly List<OrphanSnapshotCache> Caches = new();
        public Exception? Throw;

        public KillOutcome KillTreeIfStartedAt(int pid, DateTimeOffset expected, OrphanSnapshotCache orphanSnapshot, long? requestId = null)
        {
            Calls.Add((pid, expected));
            Caches.Add(orphanSnapshot);
            if (Throw is not null) throw Throw;
            if (!Alive.TryGetValue(pid, out var actual)) return KillOutcome.Gone;
            if (actual != expected) return KillOutcome.Mismatch;
            Killed.Add(pid);
            Alive.Remove(pid);
            return KillOutcome.Killed;
        }
    }

    private sealed class Rig
    {
        public readonly FakeStore Store = new();
        public readonly FakeLauncher Launcher = new();
        public readonly FakeTasks Tasks = new();
        public readonly FakeProcesses Processes = new();
        public readonly FakeTime Time = new() { Now = C(27, 6, 2) };
        public readonly DispatcherSettings Settings = new();
        public readonly PlatformSettings Platform = new();
        public readonly CapturingLogger Log = new();
        public FakeSession Session => Store.Session!;

        public DispatcherRunner Runner() => new(Store, Launcher, Tasks, Processes, Options.Create(Settings),
            Options.Create(Platform), Time, Log) { Delay = (_, _) => Task.CompletedTask };

        /// <summary>A live (never cancelled) token, so a write that must use CancellationToken.None is told apart.</summary>
        public readonly CancellationTokenSource Cts = new();

        public Task<int> RunAsync() => Runner().RunAsync(Cts.Token);

        public void Dispatcher(int id, string name, params string[] cron) => Dispatcher(id, name, 120, cron);

        public void Dispatcher(int id, string name, int catchUpMinutes, params string[] cron)
        {
            Session.Schedules.Add(new LoaderScheduleRow(id, name, ScheduleSource.Dispatcher, null, catchUpMinutes, C(26, 0, 0), null, null));
            foreach (var c in cron) Session.Cron.Add(new CronLine(Session.Cron.Count + 1, id, c));
        }

        public void TaskSource(int id, string name, string? taskName) =>
            Session.Schedules.Add(new LoaderScheduleRow(id, name, ScheduleSource.TaskScheduler, taskName, 120, C(26, 0, 0), null, null));
    }

    // ------------------------------------------------------------------ tests

    [Fact]
    public async Task Disabled_DoesNothing()
    {
        var rig = new Rig();
        rig.Settings.Enabled = false;
        Assert.Equal(0, await rig.RunAsync());
        Assert.Equal(0, rig.Store.Opened);
    }

    // B §8 test 13
    [Fact]
    public async Task LockHeld_ExitsZero_WithoutAPass()
    {
        var rig = new Rig();
        rig.Store.Session = null;
        Assert.Equal(0, await rig.RunAsync());
    }

    // Fix A: a database outage is a failed pass (exit 1), not an exception that reaches Program's
    // "startup failure" email every 5 minutes.
    [Fact]
    public async Task OpenSessionThrows_ReturnsOne_AndNothingElseRuns()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 6 * * *");
        rig.Store.OpenThrows = new InvalidOperationException("server not found");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(1, rig.Store.Opened);
        Assert.Equal(0, rig.Session.Began);
        Assert.Empty(rig.Launcher.Calls);
        Assert.Null(rig.Session.Totals);
    }

    [Fact]
    public async Task OpenSessionCancelled_ReturnsTwo()
    {
        var rig = new Rig();
        rig.Cts.Cancel();
        rig.Store.OpenThrows = new OperationCanceledException(rig.Cts.Token);

        Assert.Equal(2, await rig.RunAsync());
    }

    [Fact]
    public async Task BeginPassThrows_ReturnsOne_AndDisposesTheSession()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 6 * * *");
        rig.Session.BeginPassThrows = new InvalidOperationException("connection lost");

        Assert.Equal(1, await rig.RunAsync());

        Assert.True(rig.Session.Disposed);
        Assert.Empty(rig.Launcher.Calls);
        Assert.Empty(rig.Session.Requests);
        Assert.Null(rig.Session.Totals);
    }

    [Fact]
    public async Task BeginPassCancelled_ReturnsTwo_AndDisposesTheSession()
    {
        var rig = new Rig();
        rig.Session.BeginPassThrows = new OperationCanceledException(rig.Cts.Token);
        rig.Cts.Cancel();

        Assert.Equal(2, await rig.RunAsync());
        Assert.True(rig.Session.Disposed);
    }

    // Fix C: settings are checked before the database is touched; dispatch mode only.
    [Theory]
    [InlineData(nameof(DispatcherSettings.OnTimeToleranceMinutes), 0)]
    [InlineData(nameof(DispatcherSettings.OnTimeToleranceMinutes), 61)]
    [InlineData(nameof(DispatcherSettings.MaxStartsPerPass), 0)]
    [InlineData(nameof(DispatcherSettings.MaxStartsPerPass), 101)]
    [InlineData(nameof(DispatcherSettings.PassRetentionDays), 0)]
    [InlineData(nameof(DispatcherSettings.PassRetentionDays), 3651)]
    [InlineData(nameof(DispatcherSettings.KillGraceMinutes), -1)]
    [InlineData(nameof(DispatcherSettings.KillGraceMinutes), 241)]
    [InlineData(nameof(DispatcherSettings.TaskStartConfirmSeconds), 1)]
    [InlineData(nameof(DispatcherSettings.TaskStartConfirmSeconds), 301)]
    public async Task InvalidSetting_ReturnsOne_WithoutOpeningTheDatabase(string key, int value)
    {
        var rig = new Rig();
        typeof(DispatcherSettings).GetProperty(key)!.SetValue(rig.Settings, value);

        var problems = rig.Settings.Validate();
        Assert.Contains(problems, p => p.Contains(key) && p.Contains(value.ToString()));

        Assert.Equal(1, await rig.RunAsync());
        Assert.Equal(0, rig.Store.Opened);
    }

    [Theory]
    [InlineData(1, 1, 1, 0, 2)]
    [InlineData(60, 100, 3650, 240, 3)]    // 100 x 3 = 300: the worst-case confirm wait is within its limit
    [InlineData(60, 1, 3650, 240, 300)]
    public void Settings_AtTheEdgesOfTheirRanges_AreValid(int onTime, int maxStarts, int retention, int grace, int confirm)
    {
        var s = new DispatcherSettings
        {
            OnTimeToleranceMinutes = onTime, MaxStartsPerPass = maxStarts, PassRetentionDays = retention,
            KillGraceMinutes = grace, TaskStartConfirmSeconds = confirm
        };
        Assert.Empty(s.Validate());
        Assert.Empty(new DispatcherSettings().Validate());
    }

    // A start whose \DLP\ task never shows as started waits TaskStartConfirmSeconds, sequentially, so the worst pass
    // is MaxStartsPerPass x TaskStartConfirmSeconds: it must stay within half of \DLP\Dispatcher's PT10M limit.
    [Theory]
    [InlineData(10, 30, true)]     // the shipped values: exactly 300
    [InlineData(100, 3, true)]
    [InlineData(11, 30, false)]    // 330
    [InlineData(2, 151, false)]    // 302
    [InlineData(100, 300, false)]  // each key in range, the product is not
    public async Task Settings_WorstCaseTaskConfirmWait_IsAtMost300s(int maxStarts, int confirm, bool valid)
    {
        var rig = new Rig();
        rig.Settings.MaxStartsPerPass = maxStarts;
        rig.Settings.TaskStartConfirmSeconds = confirm;

        var problems = rig.Settings.Validate();

        if (valid)
        {
            Assert.Empty(problems);
            return;
        }
        var p = Assert.Single(problems);
        Assert.Contains("Platform:Dispatcher:MaxStartsPerPass", p);
        Assert.Contains("Platform:Dispatcher:TaskStartConfirmSeconds", p);
        Assert.Contains((maxStarts * confirm).ToString(), p);
        Assert.Equal(1, await rig.RunAsync());
        Assert.Equal(0, rig.Store.Opened);
    }

    [Fact]
    public void Settings_ReportEveryProblemAtOnce()
    {
        var s = new DispatcherSettings { MaxStartsPerPass = 0, KillGraceMinutes = -5 };
        Assert.Equal(2, s.Validate().Count);
    }

    [Fact]
    public async Task InvalidSetting_IsIgnoredWhenDisabled()
    {
        var rig = new Rig();
        rig.Settings.Enabled = false;
        rig.Settings.MaxStartsPerPass = 0;
        Assert.Equal(0, await rig.RunAsync());
    }

    // B §8 test 7 + launch: a due slot is queued, then started as a process with the slot as DLP_SCHEDULED_AT
    [Fact]
    public async Task DueSlot_IsQueuedThenStarted()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 6 * * *");

        Assert.Equal(0, await rig.RunAsync());

        var r = Assert.Single(rig.Session.Requests);
        Assert.Equal(RunRequestStatus.Started, r.Status);
        Assert.Equal(4242, r.ProcessId);
        Assert.Equal(FakeLauncher.Started, r.ProcessStartedAt);
        Assert.StartsWith("pid 4242", r.Detail);
        Assert.Equal(("OilX", (DateTimeOffset?)C(27, 6, 0)), Assert.Single(rig.Launcher.Calls));
        Assert.Equal(r.Id, Assert.Single(rig.Launcher.RequestIds));
        Assert.Equal(new PassTotals(1, 1, 0, 0, 0), rig.Session.Totals);
        Assert.Null(rig.Session.ErrorText);
        Assert.True(rig.Session.Disposed);
    }

    [Fact]
    public async Task OnDemandForADispatcherLoader_StartsWithoutScheduledAt()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        rig.Session.AddOnDemand(1, "OilX");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(("OilX", (DateTimeOffset?)null), Assert.Single(rig.Launcher.Calls));
    }

    // B §8 test 3
    [Fact]
    public async Task RunningLoader_IsSkipped_AndNothingStarts()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        var r = rig.Session.AddOnDemand(1, "OilX");
        rig.Session.Running.Add("OilX");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Skipped, r.Status);
        Assert.Equal("already running", r.Detail);
        Assert.Empty(rig.Launcher.Calls);
    }

    // B §8 test 12
    [Fact]
    public async Task SlotWhileAnOnDemandIsQueued_IsSkippedAsCovered_AndOneStart()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 6 * * *");
        var onDemand = rig.Session.AddOnDemand(1, "OilX");

        Assert.Equal(0, await rig.RunAsync());

        var slot = rig.Session.Requests.Single(x => x.DueAt is not null);
        Assert.Equal(RunRequestStatus.Skipped, slot.Status);
        Assert.Equal($"covered by request {onDemand.Id}", slot.Detail);
        Assert.Single(rig.Launcher.Calls);
    }

    // Fix B.1: a Queued SLOT left by an earlier pass is superseded by the newer slot, which runs with its own
    // scheduled time (an OnDemand request still covers a slot, above).
    [Fact]
    public async Task NewSlot_SupersedesAQueuedSlot_AndRunsWithItsOwnTime()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 6 * * *");
        var old = rig.Session.AddQueuedSlot(1, "OilX", C(27, 5, 0));

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Skipped, old.Status);
        Assert.Equal("superseded by slot 2026-11-27 06:00 -06:00", old.Detail);
        Assert.Equal(("OilX", (DateTimeOffset?)C(27, 6, 0)), Assert.Single(rig.Launcher.Calls));
    }

    // Fix B.2: a Queued slot whose grace window has passed (it sat behind a running loader, or the dispatcher
    // was down) is not started hours late.
    [Fact]
    public async Task QueuedSlotOutsideItsGraceWindow_IsSkipped_NotStarted()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * 0");   // no slot due this pass
        var stale = rig.Session.AddQueuedSlot(1, "OilX", C(27, 3, 0));   // 03:00 + 120 min < 06:02

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Skipped, stale.Status);
        Assert.Equal("missed, outside the grace window (queued since 2026-11-27 03:01 -06:00)", stale.Detail);
        Assert.Empty(rig.Launcher.Calls);
        Assert.Equal(0, rig.Session.ClaimCalls);
    }

    [Fact]
    public async Task QueuedSlotInsideItsGraceWindow_IsStarted()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * 0");
        var slot = rig.Session.AddQueuedSlot(1, "OilX", C(27, 4, 10));   // 04:10 + 120 min > 06:02

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Started, slot.Status);
        Assert.Single(rig.Launcher.Calls);
    }

    // The planner queues a slot within OnTimeToleranceMinutes even when CatchUpMinutes is smaller, so the start
    // step's grace is the larger of the two; otherwise CatchUpMinutes = 0 would skip every on-time slot.
    [Fact]
    public async Task CatchUpZero_OnTimeSlot_IsStillStarted()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", 0, "0 6 * * *");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Single(rig.Launcher.Calls);
    }

    [Fact]
    public async Task OldOnDemandRequest_IsNeverSkippedAsMissed()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * 0");
        var r = rig.Session.AddOnDemand(1, "OilX");
        r.RequestedAt = C(25, 0, 0);

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Started, r.Status);
    }

    // B §8 test 2
    [Fact]
    public async Task TaskSchedulerLoader_RunsItsTask_AndIsStarted()
    {
        var rig = new Rig();
        rig.TaskSource(1, "IHSPointLogic", @"\DLP\IHS PointLogic");
        var r = rig.Session.AddOnDemand(1, "IHSPointLogic");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(@"\DLP\IHS PointLogic", Assert.Single(rig.Tasks.Runs));
        Assert.Equal(RunRequestStatus.Started, r.Status);
        Assert.Equal(@"task accepted: \DLP\IHS PointLogic", r.Detail);
        Assert.Empty(rig.Launcher.Calls);
    }

    // B §8 test 2 (second half)
    [Fact]
    public async Task InvalidTaskName_Fails_AndRunsNothing()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE;del");
        var r = rig.Session.AddOnDemand(1, "ICE");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Empty(rig.Tasks.Runs);
    }

    // spec A.6
    [Fact]
    public async Task BusyTask_IsSkipped()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        rig.Tasks.State = rig.Tasks.State with { IsRunning = true };
        var r = rig.Session.AddOnDemand(1, "ICE");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Skipped, r.Status);
        Assert.Equal(@"task busy: \DLP\ICE", r.Detail);
        Assert.Empty(rig.Tasks.Runs);
    }

    [Fact]
    public async Task TaskThatDoesNotStart_IsFailed()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        rig.Tasks.AcceptRun = false;
        var r = rig.Session.AddOnDemand(1, "ICE");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Equal(@"not accepted: \DLP\ICE did not start within 30s", r.Detail);
    }

    // The confirmation loop checks, waits, ... and checks once more AFTER the last wait before failing.
    [Theory]
    [InlineData(3, RunRequestStatus.Started)]   // seen only by the final check (after the 2nd and last wait)
    [InlineData(4, RunRequestStatus.Failed)]    // would need a 4th check: not made
    public async Task TaskConfirmation_HasAFinalCheckAfterTheLastWait(int showsUpOnCheck, RunRequestStatus expected)
    {
        var rig = new Rig();
        rig.Settings.TaskStartConfirmSeconds = 4;   // 2 waits of 2 s
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        rig.Tasks.ShowsUpOnCheck = showsUpOnCheck;
        var r = rig.Session.AddOnDemand(1, "ICE");
        var waits = 0;

        var runner = new DispatcherRunner(rig.Store, rig.Launcher, rig.Tasks, rig.Processes, Options.Create(rig.Settings),
            Options.Create(rig.Platform), rig.Time, NullLogger<DispatcherRunner>.Instance)
            { Delay = (_, _) => { waits++; return Task.CompletedTask; } };
        await runner.RunAsync(rig.Cts.Token);

        Assert.Equal(expected, r.Status);
        Assert.Equal(2, waits);
    }

    [Fact]
    public async Task DisabledOrMissingTask_IsFailed()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        rig.Tasks.State = rig.Tasks.State with { IsEnabled = false };
        var r = rig.Session.AddOnDemand(1, "ICE");

        Assert.Equal(1, await rig.RunAsync());
        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Contains("disabled", r.Detail);
    }

    [Fact]
    public async Task QueuedRequestWithoutASchedule_IsFailed()
    {
        var rig = new Rig();
        var r = rig.Session.AddOnDemand(9, "MISO");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Equal("the loader has no core.LoaderSchedule row", r.Detail);
    }

    // Fix G: a disabled schedule is a decision someone made, not a failure.
    [Fact]
    public async Task QueuedRequestWithADisabledSchedule_IsSkipped()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        rig.Session.DisabledLoaders.Add(1);
        var r = rig.Session.AddOnDemand(1, "OilX");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Skipped, r.Status);
        Assert.Equal("schedule disabled", r.Detail);
        Assert.Empty(rig.Launcher.Calls);
        Assert.Equal(0, rig.Session.ClaimCalls);
        Assert.Equal(1, rig.Session.Totals!.Skipped);
    }

    // Fix E: a claim that fails (e.g. a command timeout) starts nothing; the request is never recorded Started
    // by the runner.
    [Fact]
    public async Task ClaimThrows_NothingIsLaunched_AndItIsAPassError()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        var r = rig.Session.AddOnDemand(1, "OilX");
        rig.Session.ClaimThrows = new InvalidOperationException("claim timed out");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Empty(rig.Launcher.Calls);
        Assert.Equal(0, rig.Session.RecordLaunchCalls);
        Assert.Equal(RunRequestStatus.Queued, r.Status);
        Assert.Contains("claim timed out", rig.Session.ErrorText);
        Assert.Equal(0, rig.Session.Totals!.Started);
    }

    [Fact]
    public async Task ClaimThrows_TaskIsNotRun()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        rig.Session.AddOnDemand(1, "ICE");
        rig.Session.ClaimThrows = new InvalidOperationException("claim timed out");

        Assert.Equal(1, await rig.RunAsync());
        Assert.Empty(rig.Tasks.Runs);
        Assert.Equal(0, rig.Session.RecordLaunchCalls);
    }

    [Fact]
    public async Task TaskRunThrowsAfterTheClaim_RecordsTheLaunchFailed()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        var r = rig.Session.AddOnDemand(1, "ICE");
        rig.Tasks.RunThrows = new System.Runtime.InteropServices.COMException("RPC server unavailable");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(1, rig.Session.ClaimCalls);
        Assert.Equal(1, rig.Session.RecordLaunchCalls);
        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Contains("RPC server unavailable", r.Detail);
        Assert.Equal(1, rig.Session.Totals!.Failed);
    }

    [Fact]
    public async Task GetStateThrowsBeforeTheClaim_LeavesTheRequestQueued()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        var r = rig.Session.AddOnDemand(1, "ICE");
        rig.Tasks.GetStateThrows = new System.Runtime.InteropServices.COMException("Task Scheduler service not running");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Queued, r.Status);
        Assert.Equal(0, rig.Session.ClaimCalls);
        Assert.Empty(rig.Tasks.Runs);
        Assert.Contains("Task Scheduler service not running", rig.Session.ErrorText);
    }

    // Fix E: the token is checked just before the claim, and the claim itself runs with CancellationToken.None
    // (the fake asserts it), so a cancel never lands between the claim's commit and its answer.
    [Fact]
    public async Task CancelledJustBeforeTheClaim_ClaimsNothing()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        var r = rig.Session.AddOnDemand(1, "OilX");
        rig.Session.OnIsRunning = () => rig.Cts.Cancel();

        Assert.Equal(2, await rig.RunAsync());

        Assert.Equal(0, rig.Session.ClaimCalls);
        Assert.Empty(rig.Launcher.Calls);
        Assert.Equal(RunRequestStatus.Queued, r.Status);
    }

    [Fact]
    public async Task LaunchFailure_IsFailed_WithTheMessage()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        var r = rig.Session.AddOnDemand(1, "OilX");
        rig.Launcher.Throw = new FileNotFoundException("launcher not found: X");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Contains("launcher not found", r.Detail);
        Assert.Equal(1, rig.Session.Totals!.Failed);
    }

    // No double launch: the request is claimed before the launch, so a failed record cannot re-queue it.
    [Fact]
    public async Task RecordLaunchThrows_IsAPassError_AndTheLoaderIsNeverLaunchedTwice()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        var r = rig.Session.AddOnDemand(1, "OilX");
        rig.Session.RecordLaunchThrows = new InvalidOperationException("connection lost");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Single(rig.Launcher.Calls);
        Assert.Equal(RunRequestStatus.Started, r.Status);   // claimed, never back to Queued
        Assert.Contains("request " + r.Id, rig.Session.ErrorText);
        Assert.Contains("pid 4242", rig.Session.ErrorText);

        rig.Session.RecordLaunchThrows = null;
        rig.Time.Now = C(27, 6, 7);
        Assert.Equal(0, await rig.RunAsync());
        Assert.Single(rig.Launcher.Calls);
    }

    [Fact]
    public async Task ClaimLost_NothingIsLaunched()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        var r = rig.Session.AddOnDemand(1, "OilX");
        rig.Session.ClaimResult = false;

        Assert.Equal(0, await rig.RunAsync());

        Assert.Empty(rig.Launcher.Calls);
        Assert.Equal(0, rig.Session.RecordLaunchCalls);
        Assert.Equal(RunRequestStatus.Queued, r.Status);
        Assert.Equal(0, rig.Session.Totals!.Started);
        Assert.Equal(0, rig.Session.Totals.Failed);
    }

    [Fact]
    public async Task ClaimLost_TaskIsNotRun()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        rig.Session.AddOnDemand(1, "ICE");
        rig.Session.ClaimResult = false;

        Assert.Equal(0, await rig.RunAsync());
        Assert.Empty(rig.Tasks.Runs);
    }

    // B §8 test 19
    [Fact]
    public async Task ManyDue_StartsAtMostMaxStartsPerPass()
    {
        var rig = new Rig();
        rig.Settings.MaxStartsPerPass = 4;
        for (var i = 1; i <= 6; i++) rig.Dispatcher(i, "L" + i, "0 6 * * *");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(4, rig.Session.MaxRowsAsked);
        Assert.Equal(4, rig.Launcher.Calls.Count);
        Assert.Equal(2, rig.Session.Requests.Count(x => x.Status == RunRequestStatus.Queued));

        rig.Time.Now = C(27, 6, 7);
        Assert.Equal(0, await rig.RunAsync());
        Assert.Equal(6, rig.Launcher.Calls.Count);
    }

    // B §8 test 14
    [Fact]
    public async Task InvalidCron_PassCompletes_OthersHandled_ExitOne()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "Bad", "nope");
        rig.Dispatcher(2, "OilX", "0 6 * * *");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Single(rig.Launcher.Calls);
        Assert.Contains("nope", rig.Session.ErrorText);
        Assert.NotNull(rig.Session.Totals);
    }

    [Fact]
    public async Task RetryOutcome_IsAPassError()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 6 * * *");
        rig.Session.ForceOutcome = SlotOutcome.Retry;

        Assert.Equal(1, await rig.RunAsync());
        Assert.Contains("OilX", rig.Session.ErrorText);
    }

    /// <summary>A launched row whose kill time (fixed at launch, fix F) is 75 min after it started.</summary>
    private static LaunchedRequest Launched(DateTimeOffset started, DateTimeOffset? processStartedAt, DateTimeOffset? killAfterAt) =>
        new(55, "OilX", 777, processStartedAt, started, killAfterAt);

    // spec A.4, fix F: the kill time recorded at launch decides; the current config is not consulted.
    [Fact]
    public async Task OverrunningLoaderItStarted_IsKilled()
    {
        var rig = new Rig();
        var started = C(27, 4, 0);
        rig.Session.Launched.Add(Launched(started, started.AddSeconds(1), started.AddMinutes(75)));
        rig.Processes.Alive[777] = started.AddSeconds(1);
        rig.Time.Now = C(27, 5, 16);   // 76 min > 60 + 15

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(777, Assert.Single(rig.Processes.Killed));
        var killed = Assert.Single(rig.Session.Killed);
        Assert.Equal(55, killed.Id);
        Assert.Equal("killed after 76 min: past its kill time 2026-11-27 05:15 -06:00 (run deadline + post-run chain budget + grace, fixed at launch)",
            killed.Detail);
        Assert.Equal(1, rig.Session.Totals!.Killed);
    }

    // Fix F: a config change after the launch (deadline raised, or removed) does not save an overrunning run...
    [Theory]
    [InlineData(600.0)]
    [InlineData(null)]
    public async Task KillTimeFixedAtLaunch_Wins_OverTheCurrentConfig(double? currentDeadline)
    {
        var rig = new Rig();
        if (currentDeadline is { } d) rig.Platform.RunDeadlineMinutes["OilX"] = d;
        var started = C(27, 4, 0);
        rig.Session.Launched.Add(Launched(started, started.AddSeconds(1), started.AddMinutes(75)));
        rig.Processes.Alive[777] = started.AddSeconds(1);
        rig.Time.Now = C(27, 5, 16);

        Assert.Equal(0, await rig.RunAsync());
        Assert.Equal(777, Assert.Single(rig.Processes.Killed));
    }

    // Fix I: every kill in a pass shares one orphan-search snapshot cache; the next pass gets a new one.
    [Fact]
    public async Task KillStep_SharesOneOrphanSnapshotCachePerPass()
    {
        var rig = new Rig();
        var started = C(27, 4, 0);
        rig.Session.Launched.Add(Launched(started, started.AddSeconds(1), started.AddMinutes(75)));
        rig.Session.Launched.Add(new LaunchedRequest(56, "ICE", 778, started.AddSeconds(2), started, started.AddMinutes(75)));
        rig.Time.Now = C(27, 5, 16);

        await rig.RunAsync();
        Assert.Equal(2, rig.Processes.Caches.Count);
        Assert.Same(rig.Processes.Caches[0], rig.Processes.Caches[1]);

        await rig.RunAsync();
        Assert.NotSame(rig.Processes.Caches[0], rig.Processes.Caches[2]);
    }

    // ... and a run launched without a deadline (KillAfterAt NULL) is never killed, even if one is configured now.
    [Fact]
    public async Task RowWithoutAKillTime_IsNeverKilled()
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["OilX"] = 60;
        var started = C(25, 4, 0);
        rig.Session.Launched.Add(Launched(started, started, null));
        rig.Processes.Alive[777] = started;

        Assert.Equal(0, await rig.RunAsync());
        Assert.Empty(rig.Processes.Calls);
    }

    [Theory]
    [InlineData(74, true, true)]    // before the kill time fixed at launch
    [InlineData(80, false, true)]   // process id reused (start time differs)
    [InlineData(80, true, false)]   // process already gone
    public async Task NoKill_WhenWithinDeadline_OrPidReused_OrGone(int minutesElapsed, bool sameStart, bool alive)
    {
        var rig = new Rig();
        var started = C(27, 4, 0);
        rig.Session.Launched.Add(Launched(started, started.AddSeconds(1), started.AddMinutes(75)));
        if (alive) rig.Processes.Alive[777] = sameStart ? started.AddSeconds(1) : started.AddSeconds(2);
        rig.Time.Now = started.AddMinutes(minutesElapsed);

        Assert.Equal(0, await rig.RunAsync());

        Assert.Empty(rig.Processes.Killed);
        Assert.Empty(rig.Session.Killed);
    }

    // A run that could not be killed within KillRetryWindow (2 h) of its kill time is left to the watchdog's STUCK
    // check: it is not inspected (or reported as a kill failure) every 5 minutes for the rest of the lookback.
    [Theory]
    [InlineData(180, false)]   // 3 h past its kill time
    [InlineData(121, false)]
    [InlineData(119, true)]
    [InlineData(0, true)]      // exactly at its kill time
    public async Task KillStep_InspectsOnlyRowsWithinTheRetryWindow(int minutesPastKillTime, bool inspected)
    {
        var rig = new Rig();
        var started = C(27, 4, 0);
        var killAfter = started.AddMinutes(75);
        rig.Session.Launched.Add(Launched(started, started.AddSeconds(1), killAfter));
        rig.Processes.Throw = new System.ComponentModel.Win32Exception(5, "access denied");
        rig.Time.Now = killAfter.AddMinutes(minutesPastKillTime);

        Assert.Equal(inspected ? 1 : 0, await rig.RunAsync());

        Assert.Equal(inspected ? 1 : 0, rig.Processes.Calls.Count);
        Assert.Equal(TimeSpan.FromHours(2), DispatcherRunner.KillRetryWindow);
    }

    [Fact]
    public async Task KillFailure_IsAPassError_AndNotMarkedKilled()
    {
        var rig = new Rig();
        var started = C(27, 4, 0);
        rig.Session.Launched.Add(Launched(started, started.AddSeconds(1), started.AddMinutes(75)));
        rig.Processes.Throw = new System.ComponentModel.Win32Exception(5, "access denied");
        rig.Time.Now = C(27, 5, 16);

        Assert.Equal(1, await rig.RunAsync());

        Assert.Empty(rig.Session.Killed);
        Assert.Contains("could not kill pid 777", rig.Session.ErrorText);
    }

    [Fact]
    public async Task LaunchedWithoutAStartTime_IsNeverKilled()
    {
        var rig = new Rig();
        var started = C(27, 4, 0);
        rig.Session.Launched.Add(Launched(started, null, started.AddMinutes(75)));
        rig.Processes.Alive[777] = started;
        rig.Time.Now = C(27, 5, 16);

        Assert.Equal(0, await rig.RunAsync());

        Assert.Empty(rig.Processes.Calls);
        Assert.Empty(rig.Session.Killed);
    }

    // spec A.4 vs usp_DispatcherGetLaunched: a process older than the lookback is never returned, so never killed.
    // At least 48 h (a deadline removed or lowered since a launch is still covered), more for a longer deadline;
    // the post-run chain budget (AdditionalProcessesTimeoutSeconds, <= 0 counts as 0) is part of the kill time too.
    [Theory]
    [InlineData(null, 0, 48)]
    [InlineData(60.0, 1800, 48)]
    [InlineData(4000.0, 0, 70)]          // ceil((4000 + 15) / 60) + 1
    [InlineData(4000.0, -60, 70)]        // a negative chain budget counts as 0
    [InlineData(4000.0, 1800, 71)]       // ceil((4000 + 30 + 15) / 60) + 1
    [InlineData(10080.0, 0, 172)]        // the 7-day maximum: ceil(10095 / 60) + 1
    [InlineData(10080.0, 7200, 174)]     // ceil((10080 + 120 + 15) / 60) + 1
    public async Task KillLookback_IsAtLeast48h_AndCoversTheLargestDeadlinePlusChainPlusGrace(double? deadline, int chainSeconds, int expected)
    {
        var rig = new Rig();
        if (deadline is { } d) rig.Platform.RunDeadlineMinutes["OilX"] = d;
        rig.Platform.AdditionalProcessesTimeoutSeconds = chainSeconds;
        rig.Settings.KillGraceMinutes = 15;

        await rig.RunAsync();

        Assert.Equal(expected, rig.Session.LookbackAsked);
    }

    // A launched row is still retried for KillRetryWindow after its kill time, so the lookback must reach that far back.
    [Fact]
    public async Task KillLookback_ExceedingTheFloor_IncludesTheRetryWindow()
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["OilX"] = 3000;   // ceil(3015 / 60) = 51, + 2 h retry + 1 = 54
        rig.Platform.AdditionalProcessesTimeoutSeconds = 0;
        rig.Settings.KillGraceMinutes = 15;

        await rig.RunAsync();

        Assert.Equal(54, rig.Session.LookbackAsked);
    }

    // The chain budget counts only when the post-run chain actually runs.
    [Fact]
    public async Task Launch_KillTime_OmitsTheChainBudget_WhenAdditionalProcessesAreOff()
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["OilX"] = 60;
        rig.Platform.RunAdditionalProcesses = false;
        rig.Platform.AdditionalProcessesTimeoutSeconds = 1800;
        rig.Settings.KillGraceMinutes = 15;
        rig.Dispatcher(1, "OilX", "0 6 * * *");

        await rig.RunAsync();

        Assert.Equal(FakeLauncher.Started.AddMinutes(60 + 15), Assert.Single(rig.Session.Requests).KillAfterAt);
    }

    [Fact]
    public async Task KillLookback_OmitsTheChainBudget_WhenAdditionalProcessesAreOff()
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["OilX"] = 3000;
        rig.Platform.RunAdditionalProcesses = false;
        rig.Platform.AdditionalProcessesTimeoutSeconds = 21600;
        rig.Settings.KillGraceMinutes = 15;

        await rig.RunAsync();

        Assert.Equal(54, rig.Session.LookbackAsked);
    }

    // Fix C: a bad deadline never overflows the lookback or crashes a launch; it is ignored with a warning naming the key.
    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    [InlineData(1e300)]
    [InlineData(10081.0)]
    [InlineData(-5.0)]
    [InlineData(0.0)]
    public async Task InvalidDeadline_IsIgnored_WithAWarningNamingTheKey(double bad)
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["OilX"] = bad;
        rig.Dispatcher(1, "OilX", "0 6 * * *");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(48, rig.Session.LookbackAsked);
        var r = Assert.Single(rig.Session.Requests);
        Assert.Equal(RunRequestStatus.Started, r.Status);
        Assert.Null(r.KillAfterAt);
        Assert.Contains(rig.Log.Warnings, w => w.Contains("Platform:RunDeadlineMinutes:OilX"));
    }

    // Fix F: the kill time is fixed at launch from the deadline, the post-run chain budget and the grace in force
    // then. The chain (core.usp_RunAdditionalProcesses) runs AFTER the deadline on the operator token, bounded by
    // Platform:AdditionalProcessesTimeoutSeconds, so the kill must not land inside it.
    [Theory]
    [InlineData(1800, 60 + 30 + 15)]
    [InlineData(90, 60 + 1.5 + 15)]
    [InlineData(0, 60 + 15)]
    [InlineData(-5, 60 + 15)]   // <= 0 counts as no chain budget
    public async Task Launch_RecordsItsKillTime_FromTheDeadlineChainAndGrace(int chainSeconds, double expectedMinutes)
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["oilx"] = 60;   // matched case-insensitively
        rig.Platform.AdditionalProcessesTimeoutSeconds = chainSeconds;
        rig.Settings.KillGraceMinutes = 15;
        rig.Dispatcher(1, "OilX", "0 6 * * *");

        await rig.RunAsync();

        var r = Assert.Single(rig.Session.Requests);
        Assert.Equal(FakeLauncher.Started.AddMinutes(expectedMinutes), r.KillAfterAt);
    }

    [Fact]
    public async Task Launch_WithoutAStartTime_CountsTheKillTimeFromNow()
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["OilX"] = 60;
        rig.Launcher.Result = new LaunchedProcess(4242, null, true, true);
        rig.Dispatcher(1, "OilX", "0 6 * * *");

        await rig.RunAsync();

        // 60 deadline + 30 (the default 1800 s chain budget) + 15 grace
        Assert.Equal(rig.Time.Now.AddMinutes(105), Assert.Single(rig.Session.Requests).KillAfterAt);
    }

    [Fact]
    public async Task Launch_WithoutADeadline_HasNoKillTime_NorDoesATaskStart()
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["ICE"] = 60;   // a task start has no process to kill
        rig.Dispatcher(1, "OilX", "0 6 * * *");
        rig.TaskSource(2, "ICE", @"\DLP\ICE");
        rig.Session.AddOnDemand(2, "ICE");

        await rig.RunAsync();

        Assert.All(rig.Session.Requests, r => Assert.Equal(RunRequestStatus.Started, r.Status));
        Assert.All(rig.Session.Requests, r => Assert.Null(r.KillAfterAt));
    }

    // Fix 3: where the launched loader ended up relative to the dispatcher's job.
    [Theory]
    [InlineData(true, true, "pid 4242 (left the dispatcher's job)", 0)]
    [InlineData(false, false, "pid 4242 (no job)", 0)]
    // Inside the job is normal and NOT an error: acceptance test 1 showed the loader outlives the task.
    [InlineData(false, true, "pid 4242 (inside the dispatcher's job)", 0)]
    public async Task LaunchDetail_SaysWhereTheLoaderRuns(bool brokeAway, bool inJob, string detail, int exitCode)
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        var r = rig.Session.AddOnDemand(1, "OilX");
        rig.Launcher.Result = new LaunchedProcess(4242, FakeLauncher.Started, brokeAway, inJob);

        Assert.Equal(exitCode, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Started, r.Status);
        Assert.Equal(detail, r.Detail);
        Assert.Null(rig.Session.ErrorText);
    }

    [Fact]
    public async Task LaunchWithoutAStartTime_IsStarted_AndSaysItCannotBeKilled()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        var r = rig.Session.AddOnDemand(1, "OilX");
        rig.Launcher.Result = new LaunchedProcess(4242, null, true, true);

        await rig.RunAsync();

        Assert.Equal(RunRequestStatus.Started, r.Status);
        Assert.Equal(4242, r.ProcessId);
        Assert.Null(r.ProcessStartedAt);
        Assert.Contains("cannot be killed at its run deadline", r.Detail);
    }

    // One failing step does not stop the others.
    [Fact]
    public async Task FailingKillStep_StillRecordsSlotsAndStarts()
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["OilX"] = 60;
        rig.Session.GetLaunchedThrows = new InvalidOperationException("launched list broke");
        rig.Dispatcher(1, "OilX", "0 6 * * *");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Single(rig.Launcher.Calls);
        Assert.Contains("launched list broke", rig.Session.ErrorText);
        Assert.Equal(1, rig.Session.Totals!.Started);
    }

    [Fact]
    public async Task FailingSlotStep_StillStartsQueuedRequests()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        rig.Session.AddOnDemand(1, "OilX");
        rig.Session.GetSchedulesThrows = new InvalidOperationException("schedules broke");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Single(rig.Launcher.Calls);
        Assert.Contains("schedules broke", rig.Session.ErrorText);
    }

    [Fact]
    public async Task CancelledBeforeThePass_ReturnsTwo_AndStillClosesThePass()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 6 * * *");
        rig.Cts.Cancel();

        Assert.Equal(2, await rig.RunAsync());

        Assert.Empty(rig.Launcher.Calls);
        Assert.NotNull(rig.Session.Totals);
        Assert.Contains("cancelled", rig.Session.ErrorText);
        Assert.True(rig.Session.Disposed);
    }

    [Fact]
    public void ErrorText_IsCappedAt2000_AndCountsWhatWasLeftOut()
    {
        var errors = Enumerable.Range(1, 100).Select(i => $"error {i:000}: " + new string('x', 40)).ToList();

        var text = DispatcherRunner.FormatErrors(errors)!;

        Assert.True(text.Length <= 2000, $"{text.Length} chars");
        var shown = text.Split(" | ").Length;
        Assert.EndsWith($" … (+{100 - shown} more)", text);
        Assert.Contains($"error {shown:000}:", text);
        Assert.DoesNotContain($"error {shown + 1:000}:", text);
    }

    [Fact]
    public void ErrorText_OneHugeError_IsTruncated()
    {
        var text = DispatcherRunner.FormatErrors(new[] { new string('y', 5000), "second" })!;
        Assert.True(text.Length <= 2000);
        Assert.EndsWith(" … (+1 more)", text);

        Assert.Null(DispatcherRunner.FormatErrors(Array.Empty<string>()));
        Assert.Equal("a | b", DispatcherRunner.FormatErrors(new[] { "a", "b" }));
    }
}
