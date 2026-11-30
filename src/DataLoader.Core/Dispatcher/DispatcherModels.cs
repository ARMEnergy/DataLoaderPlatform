namespace DataLoader.Core.Dispatcher;

/// <summary>One enabled <c>core.LoaderSchedule</c> row (<c>usp_DispatcherGetSchedules</c> set 1).</summary>
public sealed record LoaderScheduleRow(
    int LoaderId,
    string LoaderName,
    ScheduleSource Source,
    string? TaskName,
    int CatchUpMinutes,
    DateTimeOffset ScheduleSourceChangedAt,
    DateTimeOffset? LastDueAt,
    long? QueuedRequestId);

/// <summary>One cron line of a Dispatcher-source loader (set 2).</summary>
public sealed record CronLine(int LoaderScheduleCronId, int LoaderId, string Expression);

/// <summary>A slot the planner wants recorded. <see cref="Skip"/>: missed outside the grace window.</summary>
public sealed record SlotDecision(
    int LoaderId,
    string LoaderName,
    DateTimeOffset DueAt,
    RunRequestType Type,
    bool Skip,
    string? Detail);

/// <summary><c>usp_DispatcherRecordSlot</c>'s <c>@Outcome</c>.</summary>
public enum SlotOutcome { Queued, Skipped, AlreadyHandled, Retry }

public sealed record PlanResult(IReadOnlyList<SlotDecision> Decisions, IReadOnlyList<string> Errors);

/// <summary>One Queued request (<c>usp_DispatcherGetQueued</c>). The schedule columns
/// (<see cref="Source"/>, <see cref="TaskName"/>, <see cref="IsEnabled"/>, <see cref="CatchUpMinutes"/>) are NULL
/// when the loader has no schedule row.</summary>
public sealed record QueuedRequest(
    long RequestId,
    int LoaderId,
    string LoaderName,
    RunRequestType Type,
    DateTimeOffset? DueAt,
    DateTimeOffset RequestedAt,
    ScheduleSource? Source,
    string? TaskName,
    bool? IsEnabled,
    int? CatchUpMinutes);

/// <summary>A process the dispatcher started and has not killed (<c>usp_DispatcherGetLaunched</c>).</summary>
/// <param name="KillAfterAt">Fixed at launch: start + run deadline + AdditionalProcessesTimeoutSeconds (≤ 0 as 0) +
/// KillGraceMinutes as configured THEN. Null:
/// launched without a deadline, never killed (a later config change does not apply to a run in flight).</param>
public sealed record LaunchedRequest(
    long RequestId,
    string LoaderName,
    int ProcessId,
    DateTimeOffset? ProcessStartedAt,
    DateTimeOffset StartedAt,
    DateTimeOffset? KillAfterAt);

public sealed record PassTotals(int RequestsCreated, int Started, int Skipped, int Failed, int Killed);
