namespace DataLoader.Core.Dispatcher;

public interface IDispatcherStore
{
    /// <summary>
    /// Opens the pass's connection and takes app lock <c>DataLoader:Dispatcher</c> (Session, no wait).
    /// Null when another pass holds it. Disposing the session releases the lock.
    /// </summary>
    Task<IDispatcherSession?> TryOpenSessionAsync(CancellationToken cancellationToken);
}

/// <summary>
/// One pass's calls, all on the connection that holds the dispatcher lock.
/// ⚠ Never call these inside a transaction (spec A.14).
/// </summary>
public interface IDispatcherSession : IAsyncDisposable
{
    Task<long> BeginPassAsync(string hostName, string? appVersion, CancellationToken cancellationToken);

    Task<(IReadOnlyList<LoaderScheduleRow> Schedules, IReadOnlyList<CronLine> CronLines)> GetSchedulesAsync(
        CancellationToken cancellationToken);

    Task<SlotOutcome> RecordSlotAsync(SlotDecision slot, CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedRequest>> GetQueuedAsync(int maxRows, CancellationToken cancellationToken);

    /// <summary>APPLOCK_TEST on <c>DataLoader:&lt;name&gt;</c> without acquiring it.</summary>
    Task<bool> IsLoaderRunningAsync(string loaderName, CancellationToken cancellationToken);

    /// <summary>
    /// A decision made before any side effect: Queued -> Skipped | Failed. Never Started: only
    /// <see cref="ClaimRequestAsync"/> starts a request.
    /// </summary>
    Task CompleteRequestAsync(long requestId, RunRequestStatus status, string? detail, CancellationToken cancellationToken);

    /// <summary>
    /// Queued -> Started ('launching'), BEFORE a task is run or a process launched. False: the request is no
    /// longer Queued, so nothing may be started for it.
    /// </summary>
    Task<bool> ClaimRequestAsync(long requestId, CancellationToken cancellationToken);

    /// <summary>
    /// After a claimed start, exactly once (it stamps <c>LaunchRecordedAt</c>): <paramref name="succeeded"/>
    /// records the process (null for a task) and its <paramref name="killAfterAt"/> (null: never killed),
    /// otherwise the request becomes Failed. Throws (51014) when the request is not a claimed, unrecorded,
    /// unkilled one.
    /// </summary>
    Task RecordLaunchAsync(
        long requestId, bool succeeded, string? detail, int? processId, DateTimeOffset? processStartedAt,
        DateTimeOffset? killAfterAt, CancellationToken cancellationToken);

    Task<IReadOnlyList<LaunchedRequest>> GetLaunchedAsync(int lookbackHours, CancellationToken cancellationToken);

    /// <summary>True when the request was marked (false: unknown or already killed).</summary>
    Task<bool> MarkKilledAsync(long requestId, string detail, CancellationToken cancellationToken);

    Task CompletePassAsync(
        long passId, PassTotals totals, string? errorText, int retentionDays, CancellationToken cancellationToken);
}
