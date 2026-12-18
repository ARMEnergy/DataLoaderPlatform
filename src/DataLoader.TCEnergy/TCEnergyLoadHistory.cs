using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.TCEnergy;

/// <summary>
/// The loader's SETTLED GDSR keys (<c>gdsr;day={yyyyMMdd}</c>) that completed, and those whose attempt
/// FAILED since the start of today (Central), or "unavailable".
/// </summary>
internal sealed class TCEnergyLoadHistorySnapshot
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>(StringComparer.Ordinal);

    public static TCEnergyLoadHistorySnapshot Unavailable { get; } = new(false, new HashSet<string>(StringComparer.Ordinal));

    public TCEnergyLoadHistorySnapshot(bool available, IReadOnlySet<string> completedKeys, IReadOnlySet<string>? failedTodayKeys = null)
    {
        Available = available;
        CompletedKeys = completedKeys;
        FailedTodayKeys = failedTodayKeys ?? None;
    }

    /// <summary>False when the read failed: then NO fill units are built (P4), never a guessed set.</summary>
    public bool Available { get; }

    public IReadOnlySet<string> CompletedKeys { get; }

    /// <summary>
    /// Settled keys with a FAILED attempt (closed, <c>IsComplete = 0</c>) since midnight Central and no
    /// success. The fill skips them until tomorrow, so days that always fail (a vendor hole, a stamp
    /// <see cref="AlbertaTime"/> refuses) cannot occupy the whole <c>FillMaxUnitsPerRun</c> cap run after run.
    /// </summary>
    public IReadOnlySet<string> FailedTodayKeys { get; }

    public bool IsCompleted(string key) => CompletedKeys.Contains(key);

    public bool FailedEarlierToday(string key) => FailedTodayKeys.Contains(key);
}

/// <summary>Reads the settled GDSR keys' history; a seam so the pipeline is testable without a database.</summary>
internal interface ITCEnergyLoadHistory
{
    /// <summary>The completed settled keys only (no failure window).</summary>
    Task<TCEnergyLoadHistorySnapshot> ReadAsync(CancellationToken ct);

    /// <summary>
    /// The completed settled keys, plus those that failed at or after <paramref name="failedSinceUtc"/>
    /// (the start of today, Central). An implementation that cannot tell reports no failures.
    /// </summary>
    Task<TCEnergyLoadHistorySnapshot> ReadAsync(DateTime failedSinceUtc, CancellationToken ct) => ReadAsync(ct);
}

/// <summary>
/// One read per run of the settled GDSR keys from <c>core.LoadLog</c> (the <c>EiaLoadHistory</c> /
/// <c>GaslyticsLoadHistory</c> precedent). It drives the fill (P4): a settled unit is built for every gas
/// day from <c>GdsrHistoryStart</c> WITHOUT a completed key, so the first deploy backfills itself (~1,925
/// days at 100 per run) and an outage of any length heals itself. Keys that failed earlier today are
/// returned too, so the fill skips them until tomorrow and keeps advancing past days that always fail.
///
/// <para>⚠ Reads the PLATFORM database (<c>Platform:LoadLogConnectionString</c>), strictly read-only.
/// Returns <see cref="TCEnergyLoadHistorySnapshot.Unavailable"/> on any failure: the fail-safe direction,
/// because building fill units from an empty-but-"available" set would re-read the whole history.</para>
/// <para>Only settled keys are read: hot and fresh keys carry <c>;run=</c> and accumulate by the dozen a
/// day, but nothing here needs them. A failure is a CLOSED row with <c>IsComplete = 0</c>
/// (<c>CompletedAtUtc</c> set); a row still open (<c>CompletedAtUtc</c> NULL) is neither.</para>
/// </summary>
internal sealed class SqlTCEnergyLoadHistory : ITCEnergyLoadHistory
{
    /// <summary>
    /// One seek on <c>IX_LoadLog_LoaderId_WorkUnitKey</c> (it INCLUDEs IsComplete and CompletedAtUtc). Per
    /// key: Done = any success; FailedSince = any closed failure at or after <c>@FailedSinceUtc</c>.
    /// </summary>
    internal const string Query =
        "SELECT WorkUnitKey, " +
        "MAX(CASE WHEN IsComplete = 1 THEN 1 ELSE 0 END) AS Done, " +
        "MAX(CASE WHEN IsComplete = 0 AND CompletedAtUtc >= @FailedSinceUtc THEN 1 ELSE 0 END) AS FailedSince " +
        "FROM core.LoadLog " +
        "WHERE LoaderId = @LoaderId " +
        "AND WorkUnitKey LIKE 'gdsr;day=%' " +
        "AND WorkUnitKey NOT LIKE '%;run=%' " +
        "AND (IsComplete = 1 OR CompletedAtUtc >= @FailedSinceUtc) " +
        "GROUP BY WorkUnitKey";

    private readonly string? _connectionString;
    private readonly ILogger _logger;

    public SqlTCEnergyLoadHistory(string? loadLogConnectionString, ILogger logger)
    {
        _connectionString = loadLogConnectionString;
        _logger = logger;
    }

    /// <summary>Completed keys only: no failure window (the far-future bound matches no row).</summary>
    public Task<TCEnergyLoadHistorySnapshot> ReadAsync(CancellationToken ct) => ReadAsync(DateTime.MaxValue, ct);

    public async Task<TCEnergyLoadHistorySnapshot> ReadAsync(DateTime failedSinceUtc, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            _logger.LogWarning(
                "TCEnergy: no Platform:LoadLogConnectionString, so no load history; the GDSR fill is off for this run");
            return TCEnergyLoadHistorySnapshot.Unavailable;
        }

        var done = new HashSet<string>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);

            await using var cmd = new SqlCommand(Query, conn) { CommandTimeout = 120 };
            cmd.Parameters.Add("@LoaderId", System.Data.SqlDbType.NVarChar, 100).Value = TCEnergyModule.Id;
            cmd.Parameters.Add("@FailedSinceUtc", System.Data.SqlDbType.DateTime2).Value =
                DateTime.SpecifyKind(failedSinceUtc, DateTimeKind.Unspecified);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = reader.GetString(0);
                if (reader.GetInt32(1) == 1) done.Add(key);
                else if (reader.GetInt32(2) == 1) failed.Add(key);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "TCEnergy: could not read the load history ({Error}); the GDSR fill is off for this run", ex.Message);
            return TCEnergyLoadHistorySnapshot.Unavailable;
        }

        _logger.LogInformation(
            "TCEnergy: load history holds {Count} completed settled GDSR key(s); {Failed} failed earlier today and wait for tomorrow",
            done.Count, failed.Count);
        return new TCEnergyLoadHistorySnapshot(true, done, failed);
    }
}
