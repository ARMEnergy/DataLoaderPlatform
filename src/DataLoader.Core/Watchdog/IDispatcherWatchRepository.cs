namespace DataLoader.Core.Watchdog;

/// <summary>
/// The watchdog's read-only view of the dispatcher tables (<c>sql/Core/010</c>). A separate interface from
/// <see cref="IWatchdogRepository"/>, so existing fakes and callers are untouched.
/// </summary>
public interface IDispatcherWatchRepository
{
    /// <summary>
    /// Heartbeat, queue and the dispatch events of the last <see cref="WatchdogDispatcherSettings.ReportWindowHours"/>.
    /// Returns <see cref="DispatcherSnapshot.NoPasses"/> when the tables (or <c>LaunchRecordedAt</c>) do not exist.
    /// </summary>
    Task<DispatcherSnapshot> GetSnapshotAsync(WatchdogDispatcherSettings settings, CancellationToken cancellationToken);

    /// <summary>
    /// Which of these requests and passes have healed since, with no time window. With
    /// <paramref name="cleanPassWindowHours"/> set (an open <c>passerror:</c> finding is closing), also whether a
    /// dispatcher pass completed without <c>ErrorText</c> in the last that many hours
    /// (<see cref="DispatchResolution.CleanPassInWindow"/>); null skips that read and leaves it false.
    /// </summary>
    Task<DispatchResolution> ResolveAsync(
        IReadOnlyCollection<long> requestIds, IReadOnlyCollection<long> passIds, int? cleanPassWindowHours,
        CancellationToken cancellationToken);
}
