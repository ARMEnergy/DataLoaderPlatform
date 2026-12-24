using System.Data;
using System.Globalization;
using DataLoader.Core.Configuration;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace DataLoader.Core.Notifications;

/// <summary>
/// Reads the failure-streak history from <c>core.LoaderRun_Summary</c> (a production TABLE, one
/// row per run, named after the run's first loader to begin a unit).
///
/// <para>⚠ An inline, parameterised, read-only SELECT, like <c>SqlWatchdogRepository</c>: the rule
/// adds no SQL objects. It runs on <see cref="PlatformSettings.LoadLogConnectionString"/> with the
/// <see cref="PlatformSettings.LoadLogCommandTimeoutSeconds"/> command timeout.</para>
///
/// <para>⚠ <c>StartTime</c> is CENTRAL (production's <c>usp_CompleteLoaderRun</c> converts it), so
/// the 7-day bound takes a Central "now" from the caller. Rows are ordered by
/// <c>LoaderRunId</c>, the identity <c>core.LoaderRun</c> assigns when a run begins, rather than by
/// <c>StartTime</c>: the two agree, except in the repeated hour of the fall-back day, where
/// Central wall-clock times go backwards and would reorder the streak.</para>
///
/// <para>The current run is excluded by its <c>RunId</c> through <c>core.LoaderRun</c>. By the time
/// this runs, its own summary row already exists and is closed. Rows with a NULL
/// <c>LoaderName</c> (a run that wrote no <c>core.LoadLog</c> row, such as an overlap skip) do not
/// match the name filter, which is what makes them neutral.</para>
/// </summary>
public sealed class SqlFailureStreakHistory : IFailureStreakHistory
{
    /// <summary>Row cap on one read. A 10-minute loader writes ~1,008 rows in the 7-day window.</summary>
    public const int MaxRows = 2000;

    /// <summary>How far back the read looks, in days before the Central "now".</summary>
    public const int LookbackDays = 7;

    /// <summary>
    /// The read. Internal so a test can pin its shape: that loader only, the current run excluded,
    /// newest first, bounded by <see cref="MaxRows"/> and <see cref="LookbackDays"/>.
    /// </summary>
    internal const string RecentRunsSql = @"
SELECT TOP (2000) s.StartTime, s.Success, s.HasErrors
    FROM core.LoaderRun_Summary AS s
    WHERE s.LoaderName = @LoaderName
      AND s.StartTime >= DATEADD(day, -7, @NowCentral)
      AND NOT EXISTS (
            SELECT 1
                FROM core.LoaderRun AS r
                WHERE r.LoaderRunId = s.LoaderRunId
                  AND r.RunId = @RunId
          )
    ORDER BY s.LoaderRunId DESC;";

    private readonly PlatformSettings _settings;

    public SqlFailureStreakHistory(IOptions<PlatformSettings> settings) => _settings = settings.Value;

    public async Task<IReadOnlyList<StreakHistoryRun>> GetRecentRunsAsync(
        string loaderName, Guid currentRunId, DateTime nowCentral, CancellationToken cancellationToken)
    {
        // Bound to its own `await using` BEFORE OpenAsync, as in SqlWatchdogRepository, so a
        // failed open cannot leak the connection.
        await using var conn = new SqlConnection(_settings.LoadLogConnectionString);
        await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = new SqlCommand(RecentRunsSql, conn);
        if (_settings.LoadLogCommandTimeoutSeconds > 0)
            cmd.CommandTimeout = _settings.LoadLogCommandTimeoutSeconds;

        // Typed to match production's columns (LoaderName VARCHAR(150), StartTime DATETIME), so
        // the comparisons never convert the column side.
        cmd.Parameters.Add("@LoaderName", SqlDbType.VarChar, 150).Value = loaderName;
        cmd.Parameters.Add("@NowCentral", SqlDbType.DateTime).Value = nowCentral;
        cmd.Parameters.Add("@RunId", SqlDbType.UniqueIdentifier).Value = currentRunId;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<StreakHistoryRun>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new StreakHistoryRun(
                reader.GetDateTime(0),
                ReadBit(reader, 1),
                ReadBit(reader, 2)));
        }
        return rows;
    }

    /// <summary>Convert rather than GetBoolean: these are production's column types, which the repo DDL only mirrors.</summary>
    private static bool? ReadBit(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Convert.ToBoolean(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
}
