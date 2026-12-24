namespace DataLoader.Core.Notifications;

/// <summary>
/// Reads one loader's recent run outcomes for the failure-streak rule
/// (<see cref="FailureStreakPolicy"/>). Separate from the rule so the rule stays pure and the
/// host can be tested with a fake.
/// </summary>
public interface IFailureStreakHistory
{
    /// <summary>
    /// Earlier runs of <paramref name="loaderName"/>, NEWEST FIRST, excluding the run
    /// <paramref name="currentRunId"/>, bounded to the 7 days before <paramref name="nowCentral"/>
    /// and to <see cref="SqlFailureStreakHistory.MaxRows"/> rows. Times are US Central.
    ///
    /// <para>May throw; <see cref="FailureStreakGate"/> treats any failure as "send as today".</para>
    /// </summary>
    Task<IReadOnlyList<StreakHistoryRun>> GetRecentRunsAsync(
        string loaderName, Guid currentRunId, DateTime nowCentral, CancellationToken cancellationToken);
}
