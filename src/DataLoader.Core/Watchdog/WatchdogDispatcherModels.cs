namespace DataLoader.Core.Watchdog;

/// <summary>
/// What went wrong with one dispatch. The persisted <c>DetailJson.kind</c> is the enum name, so never rename one.
/// </summary>
public enum DispatchEventKind
{
    /// <summary>The dispatcher killed the loader at its run deadline (<c>KilledAt</c> set).</summary>
    Killed,

    /// <summary>Status Failed: no schedule row, a bad or busy task, or a launch that failed.</summary>
    RequestFailed,

    /// <summary>A Scheduled/CatchUp slot Skipped as "missed, outside the grace window".</summary>
    SlotMissed,

    /// <summary>Claimed (Started 'launching') but the launch was never recorded. It is never retried.</summary>
    LaunchLost,

    /// <summary>Launched with a pid but no process start time, so the run-deadline kill cannot act on it.</summary>
    NoProcessStartTime,

    /// <summary>A dispatcher pass that never completed (killed or crashed).</summary>
    PassUnfinished,

    /// <summary>A dispatcher pass that completed with <c>ErrorText</c>.</summary>
    PassError
}

/// <summary>
/// One dispatch event. Request events carry <see cref="RequestId"/>, pass events <see cref="PassId"/>.
/// <see cref="At"/> is Central (<c>datetimeoffset</c>): <c>KilledAt</c>, else <c>StartedAt</c> for requests;
/// <c>CompletedAt</c>, else <c>StartedAt</c> for passes. <see cref="Healed"/>: a later launch of the same loader
/// (or a later clean pass) succeeded.
/// </summary>
public sealed record DispatchEvent(
    DispatchEventKind Kind,
    long? RequestId,
    long? PassId,
    string? LoaderName,
    string? RequestType,
    DateTimeOffset At,
    string? Detail,
    bool Healed);

/// <summary>The oldest Queued request and how many are queued.</summary>
public sealed record OldestQueuedRequest(
    long RequestId, string LoaderName, string RequestType, DateTimeOffset RequestedAt, int QueuedCount);

/// <summary>
/// One read of the dispatcher tables. <see cref="DbNow"/> is the database's Central clock, so every age is
/// measured on the clock that wrote the rows. <see cref="HasPasses"/> false = the signals are not active.
/// </summary>
public sealed record DispatcherSnapshot(
    bool HasPasses,
    DateTimeOffset DbNow,
    DateTimeOffset? LastCompletedPassAt,
    DateTimeOffset? LastPassStartedAt,
    OldestQueuedRequest? OldestQueued,
    IReadOnlyList<DispatchEvent> Events)
{
    /// <summary>True when the dispatcher tables (or <c>LaunchRecordedAt</c>) are not visible: sql/Core/010 not deployed or no permission.</summary>
    public bool TablesMissing { get; init; }

    public static DispatcherSnapshot NoPasses(DateTimeOffset dbNow) =>
        new(false, dbNow, null, null, null, Array.Empty<DispatchEvent>());
}

/// <summary>The <c>DISPATCHER_SILENT</c> finding: <see cref="Line"/> is both the email line and the Summary.</summary>
public sealed record DispatcherSilence(
    string Line,
    DateTimeOffset DbNow,
    DateTimeOffset? LastCompletedPassAt,
    DateTimeOffset? LastPassStartedAt,
    OldestQueuedRequest? OldestQueued,
    int SilentAfterMinutes,
    int QueuedTooLongMinutes);

/// <summary>
/// <see cref="WatchdogDispatcherEvaluator"/>'s output. <see cref="Failures"/> are reported and emailed;
/// <see cref="Healed"/> are persisted as suppressed only.
/// </summary>
public sealed record WatchdogDispatcherResult(
    DispatcherSilence? Silent,
    IReadOnlyList<DispatchEvent> Failures,
    IReadOnlyList<DispatchEvent> Healed);

/// <summary>Which of the asked-about requests and passes have healed since (no time window).</summary>
public sealed record DispatchResolution(IReadOnlySet<long> HealedRequestIds, IReadOnlySet<long> HealedPassIds);
