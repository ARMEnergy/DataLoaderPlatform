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
    internal const string NoSchedule = "the loader has no core.LoaderSchedule row";
    internal const string ScheduleDisabled = "schedule disabled";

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

        var problems = _settings.Validate();
        if (problems.Count > 0)
        {
            _logger.LogError("Dispatcher not run: invalid settings: {Problems}", string.Join("; ", problems));
            return 1;
        }

        // A database outage is an ordinary failed pass (exit 1): it must not escape to Program's outer catch,
        // which would email a "startup failure" every 5 minutes for as long as the outage lasts.
        IDispatcherSession? session;
        try
        {
            session = await _store.TryOpenSessionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 2;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Dispatcher pass not run: could not open the dispatcher session");
            return 1;
        }

        if (session is null)
        {
            _logger.LogInformation("Another dispatcher pass holds DataLoader:Dispatcher; exiting without a pass");
            return 0;
        }

        try
        {
            return await RunPassAsync(session, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not close the dispatcher session cleanly");
            }
        }
    }

    private async Task<int> RunPassAsync(IDispatcherSession session, CancellationToken cancellationToken)
    {
        long passId;
        try
        {
            var appVersion = WatchdogFindingMapper.AppVersionFromBaseDirectory(AppContext.BaseDirectory);
            passId = await session.BeginPassAsync(Environment.MachineName, appVersion, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 2;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Dispatcher pass not run: could not record its start in core.DispatcherPass");
            return 1;
        }

        var pass = new PassState();
        var cancelled = false;

        // Each step in its own try: one failing step (a bad query, a broken COM call) does not stop the others.
        // A cancel stops the pass; the steps check the token between items.
        try
        {
            await RunStepAsync("kill", passId, pass, () => KillOverrunsAsync(session, pass, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            await RunStepAsync("slots", passId, pass, () => RecordDueSlotsAsync(session, pass, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            await RunStepAsync("starts", passId, pass, () => StartQueuedAsync(session, pass, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
            pass.Errors.Add("pass cancelled");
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

    private async Task RunStepAsync(string name, long passId, PassState pass, Func<Task> step, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Dispatcher pass {PassId}: the {Step} step failed", passId, name);
            pass.Errors.Add($"{name} step failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ kill (spec A.4)

    /// <summary>The longest run deadline accepted: 7 days.</summary>
    internal const double MaxRunDeadlineMinutes = 10080;

    /// <summary>
    /// How long after its <c>KillAfterAt</c> a launched row is still inspected (and, if still running, killed):
    /// a row is considered only while <c>KillAfterAt ≤ now</c> and <c>KillAfterAt &gt; now − 2 h</c>. A run that
    /// could not be killed within that window (access denied, a failing Win32 call) is not retried every pass
    /// for the rest of the lookback, which would repeat the same pass error every 5 minutes for days; it is left
    /// to the watchdog's STUCK check, which reports a <c>core.LoaderRun</c> row still open after
    /// <c>StuckAfterHours</c>. A row that is gone or had its pid reused is unaffected (nothing to do either way).
    /// </summary>
    internal static readonly TimeSpan KillRetryWindow = TimeSpan.FromHours(2);

    /// <summary>The smallest <c>usp_DispatcherGetLaunched</c> lookback, whatever the configured deadlines.</summary>
    internal const int MinKillLookbackHours = 48;

    /// <summary>A usable run deadline: finite, above 0 and at most <see cref="MaxRunDeadlineMinutes"/>.</summary>
    private static bool IsUsableDeadline(double minutes) =>
        double.IsFinite(minutes) && minutes > 0 && minutes <= MaxRunDeadlineMinutes;

    /// <summary>
    /// The usable <c>Platform:RunDeadlineMinutes</c> values; each unusable one (non-finite, ≤ 0, above 7 days)
    /// is ignored with a warning naming its key. Read once per pass.
    /// </summary>
    private List<double> UsableDeadlines()
    {
        var usable = new List<double>();
        foreach (var (key, minutes) in _platform.RunDeadlineMinutes)
        {
            if (IsUsableDeadline(minutes)) usable.Add(minutes);
            else
                _logger.LogWarning(
                    "Platform:RunDeadlineMinutes:{Loader} = {Minutes} ignored by the dispatcher: must be above 0 and at most {Max} (7 days)",
                    key, minutes, MaxRunDeadlineMinutes);
        }
        return usable;
    }

    /// <summary>The loader's deadline when it is usable (case-insensitive key), else null.</summary>
    private TimeSpan? UsableDeadlineFor(string loaderName)
    {
        foreach (var (key, minutes) in _platform.RunDeadlineMinutes)
        {
            if (string.Equals(key, loaderName, StringComparison.OrdinalIgnoreCase))
                return IsUsableDeadline(minutes) ? TimeSpan.FromMinutes(minutes) : null;
        }
        return null;
    }

    /// <summary>
    /// The post-run chain's budget: <c>core.usp_RunAdditionalProcesses</c> runs AFTER a loader reaches its run
    /// deadline (on the operator token, not under the deadline), bounded by
    /// <c>Platform:AdditionalProcessesTimeoutSeconds</c>. The kill time includes it, so a kill never lands
    /// mid-chain (Platts' chain measured 988 s). ≤ 0 counts as 0, and so does the budget when
    /// <c>Platform:RunAdditionalProcesses</c> is false (no chain runs).
    /// </summary>
    private TimeSpan PostRunChainBudget() => !_platform.RunAdditionalProcesses ? TimeSpan.Zero :
        TimeSpan.FromSeconds(Math.Max(0, _platform.AdditionalProcessesTimeoutSeconds));

    private async Task KillOverrunsAsync(IDispatcherSession session, PassState pass, CancellationToken ct)
    {
        // Each row carries the kill time fixed at its launch (KillAfterAt), so the config read here only sizes
        // the lookback: the largest usable deadline + post-run chain budget + grace, rounded up to hours, +1, and
        // never under 48 h, so a run launched before a deadline was lowered or removed is still returned. A
        // process started before the lookback is never returned and so never killed. Computed in double: usable
        // deadlines are at most 7 days and the chain budget at most int.MaxValue seconds, so the result fits an int.
        var deadlines = UsableDeadlines();
        var longest = deadlines.Count == 0 ? 0.0 : deadlines.Max();
        var lookbackHours = (int)Math.Max(MinKillLookbackHours,
            Math.Ceiling((longest + PostRunChainBudget().TotalMinutes + _settings.KillGraceMinutes) / 60.0)
            + KillRetryWindow.TotalHours + 1);
        var now = _time.GetUtcNow();
        var orphanSnapshot = new OrphanSnapshotCache();   // at most one orphan-search snapshot per pass

        foreach (var r in await session.GetLaunchedAsync(lookbackHours, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            // No kill time: launched without a deadline, never killed (whatever the config says now).
            if (r.KillAfterAt is not { } killAfter || now < killAfter) continue;
            // Past the retry window: given up on, left to the watchdog's STUCK check.
            if (now - killAfter > KillRetryWindow) continue;
            // No recorded creation time: a reused pid could not be told apart, so it is never killed.
            if (r.ProcessStartedAt is not { } expectedStart) continue;

            KillOutcome outcome;
            try
            {
                outcome = _processes.KillTreeIfStartedAt(r.ProcessId, expectedStart, orphanSnapshot, r.RequestId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not kill {Loader} (pid {Pid}, request {RequestId})", r.LoaderName, r.ProcessId, r.RequestId);
                pass.Errors.Add($"{r.LoaderName}: could not kill pid {r.ProcessId}: {ex.Message}");
                continue;
            }

            if (outcome != KillOutcome.Killed) continue;   // Gone: it finished. Mismatch: the pid is someone else's.

            var minutes = (int)(now - r.StartedAt).TotalMinutes;
            var detail = $"killed after {minutes} min: past its kill time {CentralTime.ToCentral(killAfter):yyyy-MM-dd HH:mm zzz} (run deadline + post-run chain budget + grace, fixed at launch)";
            _logger.LogWarning("Killed {Loader} (pid {Pid}, request {RequestId}): {Detail}", r.LoaderName, r.ProcessId, r.RequestId, detail);
            try
            {
                if (await session.MarkKilledAsync(r.RequestId, detail, CancellationToken.None).ConfigureAwait(false)) pass.Killed++;
            }
            catch (Exception ex)
            {
                pass.Errors.Add($"{r.LoaderName}: killed pid {r.ProcessId} but could not record it on request {r.RequestId}: {ex.Message}");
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

    // Two kinds of write, never mixed:
    //  * a DECISION made before any side effect (no schedule, schedule disabled, already running,
    //    bad/missing/disabled/busy task) -> CompleteRequestAsync, Queued -> Skipped | Failed (never Started);
    //  * a START (run a task, launch a process) -> ClaimRequestAsync FIRST (Queued -> Started 'launching'),
    //    then the side effect, then RecordLaunchAsync. A failure after the claim leaves the request Started,
    //    never Queued, so no later pass can start the loader a second time.
    // The token is checked just BEFORE the claim and the claim itself runs uncancellable: a cancel landing
    // between the claim's commit and its answer would leave a claimed request nobody launches or records.
    // Every write that follows a decision or a side effect uses CancellationToken.None too: a cancelled pass
    // must still record what it already did.

    private async Task StartQueuedAsync(IDispatcherSession session, PassState pass, CancellationToken ct)
    {
        foreach (var q in await session.GetQueuedAsync(_settings.MaxStartsPerPass, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await StartOneAsync(session, q, pass, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A failure before the claim (lock check, task state read) or OF the claim lands here; nothing was
                // started. The request normally stays Queued for the next pass. If a claim committed but its answer
                // was lost, the row is Started 'launching' with no LaunchRecordedAt: never launched, never launched
                // twice. After a successful claim, every outcome is recorded through RecordLaunchAsync instead.
                _logger.LogError(ex, "Request {RequestId} for {Loader}: could not be handled", q.RequestId, q.LoaderName);
                pass.Errors.Add($"{q.LoaderName}: request {q.RequestId}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private async Task StartOneAsync(IDispatcherSession session, QueuedRequest q, PassState pass, CancellationToken ct)
    {
        if (q.Source is null)
        {
            await DecideAsync(session, q, pass, RunRequestStatus.Failed, NoSchedule).ConfigureAwait(false);
            return;
        }

        if (q.IsEnabled == false)
        {
            await DecideAsync(session, q, pass, RunRequestStatus.Skipped, ScheduleDisabled).ConfigureAwait(false);
            return;
        }

        if (IsPastItsGraceWindow(q))
        {
            await DecideAsync(session, q, pass, RunRequestStatus.Skipped,
                $"{SlotPlanner.MissedDetail} (queued since {q.RequestedAt:yyyy-MM-dd HH:mm zzz})").ConfigureAwait(false);
            return;
        }

        if (await session.IsLoaderRunningAsync(q.LoaderName, ct).ConfigureAwait(false))
        {
            await DecideAsync(session, q, pass, RunRequestStatus.Skipped, AlreadyRunning).ConfigureAwait(false);
            return;
        }

        if (q.Source == ScheduleSource.TaskScheduler)
            await StartTaskAsync(session, q, pass, ct).ConfigureAwait(false);
        else
            await LaunchProcessAsync(session, q, pass, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A Queued SLOT (Scheduled/CatchUp) that waited past its grace window, e.g. behind a running loader or a
    /// stopped dispatcher, is not started late. The grace is the larger of the schedule's CatchUpMinutes and
    /// OnTimeToleranceMinutes, because the planner queues a slot within OnTimeToleranceMinutes even when
    /// CatchUpMinutes is smaller. OnDemand requests (no DueAt) are never skipped this way.
    /// </summary>
    private bool IsPastItsGraceWindow(QueuedRequest q)
    {
        if (q.DueAt is not { } due || q.CatchUpMinutes is not { } catchUp) return false;
        var grace = Math.Max(catchUp, _settings.OnTimeToleranceMinutes);
        return due.AddMinutes(grace) < _time.GetUtcNow();
    }

    private async Task DecideAsync(IDispatcherSession session, QueuedRequest q, PassState pass, RunRequestStatus status, string detail)
    {
        try
        {
            await session.CompleteRequestAsync(q.RequestId, status, detail, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not record request {RequestId} for {Loader} as {Status}", q.RequestId, q.LoaderName, status);
            pass.Errors.Add($"{q.LoaderName}: could not record request {q.RequestId} as {status}: {ex.Message}");
            return;
        }

        Count(q, pass, status, detail);
    }

    /// <summary>
    /// Claims the request; false (and a log line) when someone else completed it first. A cancel is honoured
    /// only BEFORE the claim; the claim command itself is not cancellable.
    /// </summary>
    private async Task<bool> ClaimAsync(IDispatcherSession session, QueuedRequest q, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (await session.ClaimRequestAsync(q.RequestId, CancellationToken.None).ConfigureAwait(false)) return true;
        _logger.LogInformation("Request {RequestId} for {Loader} is no longer Queued (completed elsewhere); not starting it",
            q.RequestId, q.LoaderName);
        return false;
    }

    /// <summary>Records a claimed start. Never throws: a failed record is a pass error, and the loader is not started again.</summary>
    private async Task RecordLaunchAsync(
        IDispatcherSession session, QueuedRequest q, PassState pass, bool succeeded, string detail,
        int? processId = null, DateTimeOffset? processStartedAt = null, DateTimeOffset? killAfterAt = null)
    {
        try
        {
            await session.RecordLaunchAsync(q.RequestId, succeeded, detail, processId, processStartedAt, killAfterAt,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Request {RequestId} for {Loader}: started (pid {Pid}, start time {StartedAt:o}) but the start could not be recorded; it stays Started 'launching' and is NOT started again",
                q.RequestId, q.LoaderName, processId, processStartedAt);
            pass.Errors.Add(
                $"{q.LoaderName}: request {q.RequestId} {(succeeded ? "started" : "failed to start")}" +
                (processId is { } pid ? $" (pid {pid}, start {processStartedAt:yyyy-MM-dd HH:mm:ss.fffffff zzz})" : "") +
                $" but could not be recorded: {ex.Message}");
            if (succeeded) pass.Started++; else pass.Failed++;
            return;
        }

        Count(q, pass, succeeded ? RunRequestStatus.Started : RunRequestStatus.Failed, detail);
    }

    private void Count(QueuedRequest q, PassState pass, RunRequestStatus status, string detail)
    {
        switch (status)
        {
            case RunRequestStatus.Started: pass.Started++; break;
            case RunRequestStatus.Skipped: pass.Skipped++; break;
            case RunRequestStatus.Failed:
                pass.Failed++;
                _logger.LogWarning("Request {RequestId} for {Loader} failed: {Detail}", q.RequestId, q.LoaderName, detail);
                break;
        }
    }

    private async Task LaunchProcessAsync(IDispatcherSession session, QueuedRequest q, PassState pass, CancellationToken ct)
    {
        if (!await ClaimAsync(session, q, ct).ConfigureAwait(false)) return;

        LaunchedProcess launched;
        try
        {
            launched = _launcher.Launch(q.LoaderName, q.RequestId, q.DueAt);
        }
        catch (Exception ex)
        {
            await RecordLaunchAsync(session, q, pass, false, $"{ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
            return;
        }

        var detail = LaunchDetail(launched);
        // All three job outcomes are normal and are recorded in Detail only, never as a pass error:
        // - "no job": the dispatcher is in no job object. This is what ARMH-OPSDB01 shows under the
        //   \DLP\Dispatcher task (every launch from 2026-12-05 on), so the loader is simply its own process.
        // - "inside the dispatcher's job": the task's job forbids breakaway. Seen in acceptance test 1
        //   (2026-11-27, not on PROD); the loader still survived the task's normal end and its time-limit
        //   termination (0x41306), and the task returned to Ready while the loader ran.
        // - "left the dispatcher's job": the job allowed CREATE_BREAKAWAY_FROM_JOB.
        if (launched.StartedAt is null)
            _logger.LogWarning("{Loader} (pid {Pid}, request {RequestId}): start time unknown; this run cannot be killed at its run deadline",
                q.LoaderName, launched.ProcessId, q.RequestId);

        // The kill time is fixed NOW, from the deadline, post-run chain budget and grace in force at launch
        // (spec A.4): start + deadline + AdditionalProcessesTimeoutSeconds + KillGraceMinutes. A later config
        // change applies to later runs only. No usable deadline: null, never killed.
        DateTimeOffset? killAfterAt = UsableDeadlineFor(q.LoaderName) is { } deadline
            ? CentralTime.ToCentral(launched.StartedAt ?? _time.GetUtcNow())
                + deadline + PostRunChainBudget() + TimeSpan.FromMinutes(_settings.KillGraceMinutes)
            : null;

        await RecordLaunchAsync(session, q, pass, true, detail, launched.ProcessId, launched.StartedAt, killAfterAt)
            .ConfigureAwait(false);
    }

    internal static string LaunchDetail(LaunchedProcess launched)
    {
        var job = launched.BrokeAwayFromJob ? "left the dispatcher's job"
            : !launched.DispatcherInJob ? "no job"
            : "inside the dispatcher's job";
        var detail = $"pid {launched.ProcessId} ({job})";
        return launched.StartedAt is null
            ? detail + "; start time unknown: this run cannot be killed at its run deadline"
            : detail;
    }

    private async Task StartTaskAsync(IDispatcherSession session, QueuedRequest q, PassState pass, CancellationToken ct)
    {
        if (!TaskNameRule.IsValid(q.TaskName))
        {
            await DecideAsync(session, q, pass, RunRequestStatus.Failed, $"invalid TaskName '{q.TaskName}'").ConfigureAwait(false);
            return;
        }

        var name = q.TaskName!;
        var before = _tasks.GetState(name);
        if (!before.Exists)
        {
            await DecideAsync(session, q, pass, RunRequestStatus.Failed, $"task {name} does not exist").ConfigureAwait(false);
            return;
        }
        if (!before.IsEnabled)
        {
            await DecideAsync(session, q, pass, RunRequestStatus.Failed, $"task {name} is disabled").ConfigureAwait(false);
            return;
        }
        if (before.IsRunning)
        {
            await DecideAsync(session, q, pass, RunRequestStatus.Skipped, $"task busy: {name}").ConfigureAwait(false);
            return;
        }

        if (!await ClaimAsync(session, q, ct).ConfigureAwait(false)) return;

        try
        {
            _tasks.Run(name);
        }
        catch (Exception ex)
        {
            await RecordLaunchAsync(session, q, pass, false, $"{ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
            return;
        }

        bool accepted;
        try
        {
            accepted = await ConfirmTaskStartedAsync(name, before, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await RecordLaunchAsync(session, q, pass, true, $"task run requested: {name} (confirmation cancelled)").ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await RecordLaunchAsync(session, q, pass, true,
                $"task run requested: {name} (confirmation failed: {ex.GetType().Name}: {ex.Message})").ConfigureAwait(false);
            return;
        }

        if (accepted)
            await RecordLaunchAsync(session, q, pass, true, $"task accepted: {name}").ConfigureAwait(false);
        else
            await RecordLaunchAsync(session, q, pass, false,
                $"not accepted: {name} did not start within {_settings.TaskStartConfirmSeconds}s").ConfigureAwait(false);
    }

    /// <summary>Check, wait 2 s, check, ..., and a final check after the last wait (spec A.6).</summary>
    private async Task<bool> ConfirmTaskStartedAsync(string name, TaskState before, CancellationToken ct)
    {
        bool Started()
        {
            var after = _tasks.GetState(name);
            return after.IsRunning || after.LastRunTime > before.LastRunTime;
        }

        var waits = Math.Max(1, _settings.TaskStartConfirmSeconds / 2);
        if (Started()) return true;
        for (var i = 0; i < waits; i++)
        {
            await Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (Started()) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ pass bookkeeping

    private sealed class PassState
    {
        public int Created, Started, Skipped, Failed, Killed;
        public List<string> Errors { get; } = new();

        public PassTotals Totals() => new(Created, Started, Skipped, Failed, Killed);

        public string? ErrorText() => FormatErrors(Errors);
    }

    /// <summary><c>core.DispatcherPass.ErrorText</c> is NVARCHAR(2000).</summary>
    internal const int MaxErrorText = 2000;

    /// <summary>
    /// Joins the errors with <c> | </c>, at most <see cref="MaxErrorText"/> chars. When they do not fit, whole
    /// errors are kept from the start and <c> … (+N more)</c> counts exactly the ones left out (a lone first
    /// error too long to fit is cut, and counts as shown).
    /// </summary>
    internal static string? FormatErrors(IReadOnlyList<string> errors)
    {
        if (errors.Count == 0) return null;
        var all = string.Join(" | ", errors);
        if (all.Length <= MaxErrorText) return all;

        static string Suffix(int more) => $" … (+{more} more)";

        var sb = new System.Text.StringBuilder();
        var shown = 0;
        for (; shown < errors.Count; shown++)
        {
            var piece = (shown == 0 ? "" : " | ") + errors[shown];
            var left = errors.Count - shown - 1;
            if (sb.Length + piece.Length + (left > 0 ? Suffix(left).Length : 0) > MaxErrorText) break;
            sb.Append(piece);
        }

        if (shown == 0)
        {
            var suffix = errors.Count > 1 ? Suffix(errors.Count - 1) : " …";
            return errors[0][..(MaxErrorText - suffix.Length)] + suffix;
        }

        return sb.Append(Suffix(errors.Count - shown)).ToString();
    }
}
