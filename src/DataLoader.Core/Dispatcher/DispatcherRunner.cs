using DataLoader.Core.Configuration;
using DataLoader.Core.Watchdog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.Core.Dispatcher;

/// <summary>
/// One dispatcher pass (<c>DataLoader.Host.exe --dispatch</c>, every 5 minutes from <c>\DLP\Dispatcher</c>).
/// It starts loaders as their own processes and exits within seconds; it never loads data and never takes a
/// loader lock (spec B §4.1). Exit codes: 0 clean (also: disabled, or another pass holds the lock),
/// 1 a request failed or the pass had an error, 2 cancelled.
/// </summary>
public sealed class DispatcherRunner
{
    internal const string AlreadyRunning = "already running";

    private readonly IDispatcherStore _store;
    private readonly ILoaderProcessLauncher _launcher;
    private readonly ITaskSchedulerClient _tasks;
    private readonly IProcessInspector _processes;
    private readonly DispatcherSettings _settings;
    private readonly PlatformSettings _platform;
    private readonly TimeProvider _time;
    private readonly ILogger<DispatcherRunner> _logger;

    public DispatcherRunner(
        IDispatcherStore store,
        ILoaderProcessLauncher launcher,
        ITaskSchedulerClient tasks,
        IProcessInspector processes,
        IOptions<DispatcherSettings> settings,
        IOptions<PlatformSettings> platform,
        TimeProvider time,
        ILogger<DispatcherRunner> logger)
    {
        _store = store;
        _launcher = launcher;
        _tasks = tasks;
        _processes = processes;
        _settings = settings.Value;
        _platform = platform.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>Test seam for the task-start confirmation wait.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (d, ct) => Task.Delay(d, ct);

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (!_settings.Enabled)
        {
            _logger.LogInformation("Dispatcher disabled (Platform:Dispatcher:Enabled = false); nothing to do");
            return 0;
        }

        await using var session = await _store.TryOpenSessionAsync(cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            _logger.LogInformation("Another dispatcher pass holds DataLoader:Dispatcher; exiting without a pass");
            return 0;
        }

        var appVersion = WatchdogFindingMapper.AppVersionFromBaseDirectory(AppContext.BaseDirectory);
        var passId = await session.BeginPassAsync(Environment.MachineName, appVersion, cancellationToken).ConfigureAwait(false);
        var pass = new PassState();
        var cancelled = false;

        try
        {
            await KillOverrunsAsync(session, pass, cancellationToken).ConfigureAwait(false);
            await RecordDueSlotsAsync(session, pass, cancellationToken).ConfigureAwait(false);
            await StartQueuedAsync(session, pass, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
            pass.Errors.Add("pass cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Dispatcher pass {PassId} aborted", passId);
            pass.Errors.Add($"pass aborted: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            await session.CompletePassAsync(passId, pass.Totals(), pass.ErrorText(), _settings.PassRetentionDays,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not close dispatcher pass {PassId}", passId);
            pass.Errors.Add("could not close the pass");
        }

        _logger.LogInformation(
            "Dispatcher pass {PassId}: {Created} request(s) created, {Started} started, {Skipped} skipped, {Failed} failed, {Killed} killed, {Errors} error(s)",
            passId, pass.Created, pass.Started, pass.Skipped, pass.Failed, pass.Killed, pass.Errors.Count);

        if (cancelled) return 2;
        return pass.Errors.Count == 0 && pass.Failed == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ kill (spec A.4)

    private async Task KillOverrunsAsync(IDispatcherSession session, PassState pass, CancellationToken ct)
    {
        var deadlines = _platform.RunDeadlineMinutes.Values.Where(v => v > 0).ToList();
        if (deadlines.Count == 0) return;

        var lookbackHours = (int)Math.Ceiling((deadlines.Max() + _settings.KillGraceMinutes) / 60.0) + 1;
        var now = _time.GetUtcNow();
        var grace = TimeSpan.FromMinutes(_settings.KillGraceMinutes);

        foreach (var r in await session.GetLaunchedAsync(lookbackHours, ct).ConfigureAwait(false))
        {
            var deadline = _platform.RunDeadlineFor(r.LoaderName);
            if (deadline is null) continue;
            if (now - r.StartedAt < deadline.Value + grace) continue;

            try
            {
                var live = _processes.TryGetStartTime(r.ProcessId);
                if (live is null || r.ProcessStartedAt is null || live.Value != r.ProcessStartedAt.Value) continue;

                _processes.KillTree(r.ProcessId);
                var minutes = (int)(now - r.StartedAt).TotalMinutes;
                var detail = $"killed after {minutes} min: run deadline {deadline.Value.TotalMinutes:0} + grace {_settings.KillGraceMinutes} min";
                _logger.LogWarning("Killed {Loader} (pid {Pid}, request {RequestId}): {Detail}", r.LoaderName, r.ProcessId, r.RequestId, detail);
                if (await session.MarkKilledAsync(r.RequestId, detail, ct).ConfigureAwait(false)) pass.Killed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors.Add($"{r.LoaderName}: could not kill pid {r.ProcessId}: {ex.Message}");
            }
        }
    }

    // ------------------------------------------------------------------ slots (spec B §4.2 step 2)

    private async Task RecordDueSlotsAsync(IDispatcherSession session, PassState pass, CancellationToken ct)
    {
        var (schedules, cron) = await session.GetSchedulesAsync(ct).ConfigureAwait(false);
        var plan = SlotPlanner.Plan(schedules, cron, CentralTime.Now(_time), _settings.OnTimeToleranceMinutes);
        pass.Errors.AddRange(plan.Errors);

        foreach (var d in plan.Decisions)
        {
            try
            {
                switch (await session.RecordSlotAsync(d, ct).ConfigureAwait(false))
                {
                    case SlotOutcome.Queued:
                        pass.Created++;
                        break;
                    case SlotOutcome.Skipped:
                        pass.Created++;
                        pass.Skipped++;
                        break;
                    case SlotOutcome.Retry:
                        pass.Errors.Add($"{d.LoaderName}: slot {d.DueAt:yyyy-MM-dd HH:mm zzz} collided twice; the next pass retries it");
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors.Add($"{d.LoaderName}: could not record slot {d.DueAt:yyyy-MM-dd HH:mm zzz}: {ex.Message}");
            }
        }
    }

    // ------------------------------------------------------------------ starts (spec B §4.2 step 3, A.6)

    private sealed record StartResult(RunRequestStatus Status, string Detail, int? ProcessId = null, DateTimeOffset? ProcessStartedAt = null);

    private async Task StartQueuedAsync(IDispatcherSession session, PassState pass, CancellationToken ct)
    {
        foreach (var q in await session.GetQueuedAsync(_settings.MaxStartsPerPass, ct).ConfigureAwait(false))
        {
            StartResult result;
            try
            {
                result = await StartOneAsync(session, q, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = new StartResult(RunRequestStatus.Failed, $"{ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                await session.CompleteRequestAsync(q.RequestId, result.Status, result.Detail, result.ProcessId,
                    result.ProcessStartedAt, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors.Add($"{q.LoaderName}: could not record request {q.RequestId} as {result.Status}: {ex.Message}");
                continue;
            }

            switch (result.Status)
            {
                case RunRequestStatus.Started: pass.Started++; break;
                case RunRequestStatus.Skipped: pass.Skipped++; break;
                case RunRequestStatus.Failed:
                    pass.Failed++;
                    _logger.LogWarning("Request {RequestId} for {Loader} failed: {Detail}", q.RequestId, q.LoaderName, result.Detail);
                    break;
            }
        }
    }

    private async Task<StartResult> StartOneAsync(IDispatcherSession session, QueuedRequest q, CancellationToken ct)
    {
        if (q.Source is null || q.IsEnabled != true)
            return new StartResult(RunRequestStatus.Failed, "the loader has no enabled core.LoaderSchedule row");

        if (await session.IsLoaderRunningAsync(q.LoaderName, ct).ConfigureAwait(false))
            return new StartResult(RunRequestStatus.Skipped, AlreadyRunning);

        if (q.Source == ScheduleSource.TaskScheduler)
            return await StartTaskAsync(q, ct).ConfigureAwait(false);

        var launched = _launcher.Launch(q.LoaderName, q.DueAt);
        var job = launched.BrokeAwayFromJob ? "outside the dispatcher's job" : "inside the dispatcher's job";
        return new StartResult(RunRequestStatus.Started, $"pid {launched.ProcessId} ({job})", launched.ProcessId, launched.StartedAt);
    }

    private async Task<StartResult> StartTaskAsync(QueuedRequest q, CancellationToken ct)
    {
        if (!TaskNameRule.IsValid(q.TaskName))
            return new StartResult(RunRequestStatus.Failed, $"invalid TaskName '{q.TaskName}'");

        var name = q.TaskName!;
        var before = _tasks.GetState(name);
        if (!before.Exists) return new StartResult(RunRequestStatus.Failed, $"task {name} does not exist");
        if (!before.IsEnabled) return new StartResult(RunRequestStatus.Failed, $"task {name} is disabled");
        if (before.IsRunning) return new StartResult(RunRequestStatus.Skipped, $"task {name} is busy");

        _tasks.Run(name);

        var attempts = Math.Max(1, _settings.TaskStartConfirmSeconds / 2);
        for (var i = 0; i < attempts; i++)
        {
            var after = _tasks.GetState(name);
            if (after.IsRunning || after.LastRunTime > before.LastRunTime)
                return new StartResult(RunRequestStatus.Started, $"task accepted: {name}");
            await Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }

        return new StartResult(RunRequestStatus.Failed,
            $"task {name} did not start within {_settings.TaskStartConfirmSeconds}s");
    }

    // ------------------------------------------------------------------ pass bookkeeping

    private sealed class PassState
    {
        public int Created, Started, Skipped, Failed, Killed;
        public List<string> Errors { get; } = new();

        public PassTotals Totals() => new(Created, Started, Skipped, Failed, Killed);

        public string? ErrorText() => Errors.Count == 0 ? null : string.Join(" | ", Errors);
    }
}
