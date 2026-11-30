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
    IReadOnlyList<DispatchEvent> Healed)
{
    /// <summary>
    /// The <see cref="DispatchEventKind.PassError"/> events of <see cref="Failures"/> and <see cref="Healed"/>, one
    /// group per distinct cleaned error text (<see cref="WatchdogDispatcherEvaluator.GroupPassErrors"/>). Derived, so
    /// it can never disagree with the two lists. Persisted as one finding per group.
    /// </summary>
    public IReadOnlyList<PassErrorGroup> PassErrorGroups =>
        WatchdogDispatcherEvaluator.GroupPassErrors(Failures.Concat(Healed));
}

/// <summary>
/// Pass errors with the same cleaned text once the varying trailing notes ("(+N more)", the truncation marker) are
/// dropped, oldest first; <see cref="CleanedDetail"/> is the newest pass's own text. <see cref="ErrorHash"/> is the
/// first 12 lowercase hex chars of SHA-256 over the text without those notes (UTF-8), so the key is stable across passes.
/// The group is healed only when its NEWEST pass is: an older healed pass followed by the same error means it is back.
/// </summary>
public sealed record PassErrorGroup(string ErrorHash, string CleanedDetail, IReadOnlyList<DispatchEvent> Events)
{
    public DispatchEvent Oldest => Events[0];
    public DispatchEvent Newest => Events[^1];
    public bool Healed => Newest.Healed;
}

/// <summary>
/// Which of the asked-about requests and passes have healed since (no time window). <see cref="CleanPassInWindow"/>:
/// a dispatcher pass completed without <c>ErrorText</c> inside the report window; only read when an open
/// <c>passerror:</c> finding is asked about, false otherwise.
/// </summary>
public sealed record DispatchResolution(IReadOnlySet<long> HealedRequestIds, IReadOnlySet<long> HealedPassIds)
{
    public bool CleanPassInWindow { get; init; }
}

/// <summary>What a <c>DISPATCH_FAILED</c> key identifies.</summary>
public enum DispatchFailedKeyKind
{
    /// <summary><c>DISPATCH_FAILED|&lt;RequestId&gt;</c></summary>
    Request,

    /// <summary><c>DISPATCH_FAILED|pass:&lt;PassId&gt;</c> (a pass that never completed).</summary>
    Pass,

    /// <summary><c>DISPATCH_FAILED|passerror:&lt;12 hex&gt;</c> (one distinct pass error text).</summary>
    PassError
}

/// <summary>A parsed <c>DISPATCH_FAILED</c> key: exactly one of the three ids is set, matching <see cref="Kind"/>.</summary>
public sealed record DispatchFailedKeyParts(DispatchFailedKeyKind Kind, long? RequestId, long? PassId, string? ErrorHash);
