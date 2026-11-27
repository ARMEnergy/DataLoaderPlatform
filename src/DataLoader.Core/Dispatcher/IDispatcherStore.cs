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

    Task CompleteRequestAsync(
        long requestId, RunRequestStatus status, string? detail, int? processId, DateTimeOffset? processStartedAt,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<LaunchedRequest>> GetLaunchedAsync(int lookbackHours, CancellationToken cancellationToken);

    /// <summary>True when the request was marked (false: unknown or already killed).</summary>
    Task<bool> MarkKilledAsync(long requestId, string detail, CancellationToken cancellationToken);

    Task CompletePassAsync(
        long passId, PassTotals totals, string? errorText, int retentionDays, CancellationToken cancellationToken);
}
