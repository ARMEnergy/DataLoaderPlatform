using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.PGE;

/// <summary>The loader's month keys (<c>act;ep=…;m={yyyyMM}</c>) that completed, and those that failed earlier today; or "unavailable".</summary>
internal sealed class PgeLoadHistorySnapshot
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>(StringComparer.Ordinal);

    public static PgeLoadHistorySnapshot Unavailable { get; } = new(false, None, None);

    public PgeLoadHistorySnapshot(bool available, IReadOnlySet<string> completedKeys, IReadOnlySet<string>? failedTodayKeys = null)
    {
        Available = available;
        CompletedKeys = completedKeys;
        FailedTodayKeys = failedTodayKeys ?? None;
    }

    /// <summary>False when the read failed: then NO fill units are built (P4), never a guessed set.</summary>
    public bool Available { get; }

    public IReadOnlySet<string> CompletedKeys { get; }
    public IReadOnlySet<string> FailedTodayKeys { get; }

    public bool IsCompleted(string key) => CompletedKeys.Contains(key);
    public bool FailedEarlierToday(string key) => FailedTodayKeys.Contains(key);
}

internal interface IPgeLoadHistory
{
    Task<PgeLoadHistorySnapshot> ReadAsync(DateTime failedSinceUtc, CancellationToken ct);
}

/// <summary>
/// One read per run of the month keys from <c>core.LoadLog</c> (the <c>EiaLoadHistory</c> precedent): it drives the
/// fill (S4: 2015-01 onward, both endpoints). ⚠ Reads the PLATFORM database, strictly read-only, and returns
/// <see cref="PgeLoadHistorySnapshot.Unavailable"/> on any failure (no fill: the fail-safe direction).
/// </summary>
internal sealed class SqlPgeLoadHistory : IPgeLoadHistory
{
    internal const string Query =
        "SELECT WorkUnitKey, " +
        "MAX(CASE WHEN IsComplete = 1 THEN 1 ELSE 0 END) AS Done, " +
        "MAX(CASE WHEN IsComplete = 0 AND CompletedAtUtc >= @FailedSinceUtc THEN 1 ELSE 0 END) AS FailedSince " +
        "FROM core.LoadLog " +
        "WHERE LoaderId = @LoaderId " +
        "AND WorkUnitKey LIKE 'act;ep=%;m=%' " +
        "AND (IsComplete = 1 OR CompletedAtUtc >= @FailedSinceUtc) " +
        "GROUP BY WorkUnitKey";

    private readonly string? _connectionString;
    private readonly ILogger _logger;

    public SqlPgeLoadHistory(string? loadLogConnectionString, ILogger logger)
    {
        _connectionString = loadLogConnectionString;
        _logger = logger;
    }

    public async Task<PgeLoadHistorySnapshot> ReadAsync(DateTime failedSinceUtc, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            _logger.LogWarning("PGE: no Platform:LoadLogConnectionString, so no load history; the fill is off for this run");
            return PgeLoadHistorySnapshot.Unavailable;
        }

        var done = new HashSet<string>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);

            await using var cmd = new SqlCommand(Query, conn) { CommandTimeout = 120 };
            cmd.Parameters.Add("@LoaderId", SqlDbType.NVarChar, 100).Value = PgeModule.Id;
            cmd.Parameters.Add("@FailedSinceUtc", SqlDbType.DateTime2).Value = DateTime.SpecifyKind(failedSinceUtc, DateTimeKind.Unspecified);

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
            _logger.LogWarning("PGE: could not read the load history ({Error}); the fill is off for this run", ex.Message);
            return PgeLoadHistorySnapshot.Unavailable;
        }

        _logger.LogInformation("PGE: load history holds {Count} completed month key(s); {Failed} failed earlier today", done.Count, failed.Count);
        return new PgeLoadHistorySnapshot(true, done, failed);
    }
}
