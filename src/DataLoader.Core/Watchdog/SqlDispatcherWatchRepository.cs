using DataLoader.Core.Configuration;
using DataLoader.Core.Dispatcher;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using System.Data;

namespace DataLoader.Core.Watchdog;

/// <summary>
/// Inline, parameterised SELECTs over <c>core.DispatcherPass</c> and <c>core.LoaderRunRequest</c>, like
/// <see cref="SqlWatchdogRepository"/>: the watchdog's read side adds no SQL objects. Read-only by construction
/// (a contract test rejects any write keyword).
///
/// <para>Every time here is Central <c>datetimeoffset</c>, compared with the database's own
/// <c>SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'</c>, the clock that wrote the rows.</para>
/// </summary>
public sealed class SqlDispatcherWatchRepository : IDispatcherWatchRepository
{
    /// <summary>Open findings are bounded by the report window; this only guards the 2,100-parameter limit.</summary>
    internal const int MaxIdsPerResolve = 500;

    internal const string MissedPrefix = SlotPlanner.MissedDetail;

    internal const string ExistsSql = @"
SELECT CASE WHEN OBJECT_ID(N'core.DispatcherPass', N'U') IS NOT NULL
             AND OBJECT_ID(N'core.LoaderRunRequest', N'U') IS NOT NULL
             AND OBJECT_ID(N'core.RunRequestType', N'U') IS NOT NULL
             AND COL_LENGTH(N'core.LoaderRunRequest', N'LaunchRecordedAt') IS NOT NULL
            THEN 1 ELSE 0 END;";

    /// <summary>
    /// A request event healed: a LATER request for the same loader started with its launch recorded
    /// (a later kill is its own Killed event), and (when it has a pid) with a process start time. <paramref name="outer"/> is the alias carrying
    /// <c>LoaderId</c> and <c>RequestId</c>.
    /// </summary>
    internal static string RequestHealedExists(string outer) =>
        "EXISTS (SELECT 1 FROM core.LoaderRunRequest AS r2" +
        $" WHERE r2.LoaderId = {outer}.LoaderId AND r2.RequestId > {outer}.RequestId" +
        " AND r2.RunRequestStatusId = 2 AND r2.LaunchRecordedAt IS NOT NULL" +
        " AND (r2.ProcessId IS NULL OR r2.ProcessStartedAt IS NOT NULL))";

    /// <summary>A pass event healed: a LATER pass completed without errors.</summary>
    internal static string PassHealedExists(string outer) =>
        "EXISTS (SELECT 1 FROM core.DispatcherPass AS p2" +
        $" WHERE p2.PassId > {outer}.PassId AND p2.CompletedAt IS NOT NULL AND p2.ErrorText IS NULL)";

    // Three result sets: heartbeat, oldest queued, events. The request kinds are disjoint by construction
    // (killed first; the rest require KilledAt IS NULL), so one request is at most one event.
    internal static readonly string SnapshotSql = @"
DECLARE @Now DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time';
DECLARE @WindowStart DATETIMEOFFSET(0) = DATEADD(HOUR, -@ReportWindowHours, @Now);

SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM core.DispatcherPass) THEN 1 ELSE 0 END AS BIT) AS HasPasses,
       @Now AS DbNow,
       (SELECT MAX(CompletedAt) FROM core.DispatcherPass) AS LastCompletedAt,
       (SELECT MAX(StartedAt)   FROM core.DispatcherPass) AS LastStartedAt;

SELECT TOP (1) r.RequestId, li.Name AS LoaderName, t.Code AS RequestType, r.RequestedAt,
       (SELECT COUNT(*) FROM core.LoaderRunRequest AS q WHERE q.RunRequestStatusId = 1) AS QueuedCount
  FROM core.LoaderRunRequest AS r
  JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
  JOIN core.RunRequestType   AS t  ON t.RunRequestTypeId = r.RunRequestTypeId
 WHERE r.RunRequestStatusId = 1
 ORDER BY r.RequestedAt, r.RequestId;

SELECT e.Kind, e.RequestId, e.PassId, e.LoaderName, e.RequestType, e.At, e.Detail,
       CAST(CASE WHEN e.RequestId IS NOT NULL AND " + RequestHealedExists("e") + @" THEN 1
                 WHEN e.PassId    IS NOT NULL AND " + PassHealedExists("e") + @" THEN 1
                 ELSE 0 END AS BIT) AS Healed
  FROM (
        SELECT CASE WHEN r.KilledAt IS NOT NULL       THEN 'Killed'
                    WHEN r.RunRequestStatusId = 4     THEN 'RequestFailed'
                    WHEN r.RunRequestStatusId = 3     THEN 'SlotMissed'
                    WHEN r.LaunchRecordedAt IS NULL   THEN 'LaunchLost'
                    ELSE 'NoProcessStartTime' END AS Kind,
               r.RequestId, CAST(NULL AS BIGINT) AS PassId, r.LoaderId,
               CAST(li.Name AS NVARCHAR(150)) AS LoaderName, CAST(t.Code AS NVARCHAR(20)) AS RequestType,
               COALESCE(r.KilledAt, r.StartedAt) AS At, r.Detail
          FROM core.LoaderRunRequest AS r
          JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
          JOIN core.RunRequestType   AS t  ON t.RunRequestTypeId = r.RunRequestTypeId
         WHERE r.KilledAt >= @WindowStart
            OR (r.KilledAt IS NULL AND r.StartedAt >= @WindowStart AND (
                    r.RunRequestStatusId = 4
                 OR (r.RunRequestStatusId = 3 AND CHARINDEX(@MissedPrefix, r.Detail) > 0)
                 OR (r.RunRequestStatusId = 2 AND r.LaunchRecordedAt IS NULL
                     AND r.StartedAt < DATEADD(MINUTE, -@LaunchLostAfterMinutes, @Now))
                 OR (r.RunRequestStatusId = 2 AND r.LaunchRecordedAt IS NOT NULL
                     AND r.ProcessId IS NOT NULL AND r.ProcessStartedAt IS NULL)))
        UNION ALL
        SELECT CASE WHEN p.CompletedAt IS NULL THEN 'PassUnfinished' ELSE 'PassError' END,
               CAST(NULL AS BIGINT), p.PassId, CAST(NULL AS INT),
               CAST(NULL AS NVARCHAR(150)), CAST(NULL AS NVARCHAR(20)),
               COALESCE(p.CompletedAt, p.StartedAt), p.ErrorText
          FROM core.DispatcherPass AS p
         WHERE (p.CompletedAt IS NULL AND p.StartedAt >= @WindowStart
                AND p.StartedAt < DATEADD(MINUTE, -@SilentAfterMinutes, @Now))
            OR (p.CompletedAt IS NOT NULL AND p.ErrorText IS NOT NULL AND p.CompletedAt >= @WindowStart)
       ) AS e
 ORDER BY e.At, e.RequestId, e.PassId;";

    /// <summary>Two result sets, always (an empty list becomes a SELECT that returns no rows).</summary>
    internal static string BuildResolveSql(int requestCount, int passCount)
    {
        var requests = requestCount == 0
            ? "SELECT CAST(NULL AS BIGINT) AS RequestId WHERE 1 = 0;"
            : "SELECT r.RequestId FROM core.LoaderRunRequest AS r WHERE r.RequestId IN (" +
              string.Join(", ", Enumerable.Range(0, requestCount).Select(i => $"@q{i}")) +
              ") AND " + RequestHealedExists("r") + ";";

        var passes = passCount == 0
            ? "SELECT CAST(NULL AS BIGINT) AS PassId WHERE 1 = 0;"
            : "SELECT p.PassId FROM core.DispatcherPass AS p WHERE p.PassId IN (" +
              string.Join(", ", Enumerable.Range(0, passCount).Select(i => $"@p{i}")) +
              ") AND " + PassHealedExists("p") + ";";

        return requests + Environment.NewLine + passes;
    }

    /// <summary>
    /// One row, one BIT: did any dispatcher pass complete without <c>ErrorText</c> in the last
    /// <c>@ReportWindowHours</c>? Decides whether a <c>passerror:</c> finding that left the window healed.
    /// </summary>
    internal const string CleanPassInWindowSql = @"
SELECT CAST(CASE WHEN EXISTS (
           SELECT 1 FROM core.DispatcherPass AS p
            WHERE p.CompletedAt IS NOT NULL AND p.ErrorText IS NULL
              AND p.CompletedAt >= DATEADD(HOUR, -@ReportWindowHours,
                                           SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'))
            THEN 1 ELSE 0 END AS BIT) AS CleanPassInWindow;";

    private readonly PlatformSettings _settings;

    public SqlDispatcherWatchRepository(IOptions<PlatformSettings> settings) => _settings = settings.Value;

    private SqlCommand Command(SqlConnection conn, string sql)
    {
        var cmd = new SqlCommand(sql, conn);
        if (_settings.LoadLogCommandTimeoutSeconds > 0)
            cmd.CommandTimeout = _settings.LoadLogCommandTimeoutSeconds;
        return cmd;
    }

    public async Task<DispatcherSnapshot> GetSnapshotAsync(
        WatchdogDispatcherSettings settings, CancellationToken cancellationToken)
    {
        // Bind before opening, as in SqlWatchdogRepository, so a failed open cannot leak the connection.
        await using var conn = new SqlConnection(_settings.LoadLogConnectionString);
        await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);

        await using (var exists = Command(conn, ExistsSql))
        {
            var present = Convert.ToInt32(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (present == 0)
                return DispatcherSnapshot.NoPasses(CentralTime.ToCentral(DateTimeOffset.UtcNow)) with { TablesMissing = true };
        }

        await using var cmd = Command(conn, SnapshotSql);
        cmd.Parameters.Add("@ReportWindowHours", SqlDbType.Int).Value = settings.EffectiveReportWindowHours;
        cmd.Parameters.Add("@LaunchLostAfterMinutes", SqlDbType.Int).Value = settings.EffectiveLaunchLostAfterMinutes;
        cmd.Parameters.Add("@SilentAfterMinutes", SqlDbType.Int).Value = settings.EffectiveSilentAfterMinutes;
        cmd.Parameters.Add("@MissedPrefix", SqlDbType.NVarChar, 100).Value = MissedPrefix;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var hasPasses = reader.GetBoolean(0);
        var dbNow = reader.GetDateTimeOffset(1);
        DateTimeOffset? lastCompleted = reader.IsDBNull(2) ? null : reader.GetDateTimeOffset(2);
        DateTimeOffset? lastStarted = reader.IsDBNull(3) ? null : reader.GetDateTimeOffset(3);
        if (!hasPasses)
            return DispatcherSnapshot.NoPasses(dbNow);

        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        OldestQueuedRequest? oldest = null;
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            oldest = new OldestQueuedRequest(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetDateTimeOffset(3), reader.GetInt32(4));

        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var events = new List<DispatchEvent>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(new DispatchEvent(
                Enum.Parse<DispatchEventKind>(reader.GetString(0)),
                reader.IsDBNull(1) ? null : reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetDateTimeOffset(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetBoolean(7)));
        }

        return new DispatcherSnapshot(true, dbNow, lastCompleted, lastStarted, oldest, events);
    }

    public async Task<DispatchResolution> ResolveAsync(
        IReadOnlyCollection<long> requestIds, IReadOnlyCollection<long> passIds, int? cleanPassWindowHours,
        CancellationToken cancellationToken)
    {
        var requests = requestIds.Distinct().ToList();
        var passes = passIds.Distinct().ToList();
        var healedRequests = new HashSet<long>();
        var healedPasses = new HashSet<long>();
        if (requests.Count == 0 && passes.Count == 0 && cleanPassWindowHours is null)
            return new DispatchResolution(healedRequests, healedPasses);

        await using var conn = new SqlConnection(_settings.LoadLogConnectionString);
        await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);

        var cleanPassInWindow = false;
        if (cleanPassWindowHours is { } hours)
        {
            await using var clean = Command(conn, CleanPassInWindowSql);
            clean.Parameters.Add("@ReportWindowHours", SqlDbType.Int).Value = hours;
            cleanPassInWindow = Convert.ToBoolean(await clean.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        // Each list in chunks of MaxIdsPerResolve (the 2,100-parameter limit); requests first, then passes.
        var batches = Chunks(requests, MaxIdsPerResolve).Select(c => (Requests: c, Passes: (IReadOnlyList<long>)Array.Empty<long>()))
            .Concat(Chunks(passes, MaxIdsPerResolve).Select(c => (Requests: (IReadOnlyList<long>)Array.Empty<long>(), Passes: c)));

        foreach (var (requestChunk, passChunk) in batches)
        {
            await using var cmd = Command(conn, BuildResolveSql(requestChunk.Count, passChunk.Count));
            for (var i = 0; i < requestChunk.Count; i++)
                cmd.Parameters.Add($"@q{i}", SqlDbType.BigInt).Value = requestChunk[i];
            for (var i = 0; i < passChunk.Count; i++)
                cmd.Parameters.Add($"@p{i}", SqlDbType.BigInt).Value = passChunk[i];

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                healedRequests.Add(reader.GetInt64(0));
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                healedPasses.Add(reader.GetInt64(0));
        }

        return new DispatchResolution(healedRequests, healedPasses) { CleanPassInWindow = cleanPassInWindow };
    }

    /// <summary>Splits <paramref name="ids"/> into consecutive lists of at most <paramref name="size"/>.</summary>
    internal static IEnumerable<IReadOnlyList<long>> Chunks(IReadOnlyList<long> ids, int size)
    {
        for (var i = 0; i < ids.Count; i += size)
            yield return ids.Skip(i).Take(size).ToList();
    }
}
