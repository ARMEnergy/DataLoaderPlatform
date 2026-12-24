using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.NUCORE;

/// <summary>The two lookups System Date detection needs from SQL. Read-only.</summary>
internal interface INucoreIntradayStore
{
    /// <summary>P: the latest <c>SystemDate</c> below <paramref name="systemDate"/> in <c>NUCORE.dbo.PositionSummary</c>.</summary>
    Task<DateTime?> GetPriorSystemDateAsync(DateTime systemDate, CancellationToken cancellationToken);

    /// <summary>When an intraday run first recorded <paramref name="systemDate"/> as current (UTC), or null.</summary>
    Task<DateTime?> GetFirstSightingUtcAsync(DateTime systemDate, CancellationToken cancellationToken);
}

internal sealed class SqlNucoreIntradayStore : INucoreIntradayStore
{
    private readonly string _nucoreConnectionString;
    private readonly string _platformConnectionString;

    public SqlNucoreIntradayStore(string nucoreConnectionString, string platformConnectionString)
    {
        _nucoreConnectionString = nucoreConnectionString;
        _platformConnectionString = platformConnectionString;
    }

    public async Task<DateTime?> GetPriorSystemDateAsync(DateTime systemDate, CancellationToken cancellationToken)
    {
        // A seek on CIX_PositionSummary (SystemDate).
        const string Sql = "SELECT MAX(SystemDate) FROM dbo.PositionSummary WHERE SystemDate < @SystemDate;";

        await using var conn = new SqlConnection(_nucoreConnectionString);
        await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new SqlCommand(Sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@SystemDate", SqlDbType.DateTime2).Value = systemDate.Date;

        var value = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is DateTime d ? d.Date : null;
    }

    public async Task<DateTime?> GetFirstSightingUtcAsync(DateTime systemDate, CancellationToken cancellationToken)
    {
        // Index-only: IX_LoadLog_LoaderId_WorkUnitKey (LoaderId, WorkUnitKey) INCLUDE (IsComplete,
        // CompletedAtUtc). The prefix holds no LIKE wildcard ("SystemDate;s=2026-12-21;"), so it is
        // a range seek. NVARCHAR parameters, matching the columns, keep it one.
        const string Sql = @"
SELECT MIN(CompletedAtUtc)
    FROM core.LoadLog
    WHERE LoaderId = @LoaderId
      AND WorkUnitKey LIKE @KeyPrefix
      AND IsComplete = 1;";

        await using var conn = new SqlConnection(_platformConnectionString);
        await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new SqlCommand(Sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@LoaderId", SqlDbType.NVarChar, 100).Value = NucoreIntradayModule.Id;
        cmd.Parameters.Add("@KeyPrefix", SqlDbType.NVarChar, 450).Value =
            NucoreIntradayWindow.ProbeKeyPrefix(systemDate) + "%";

        var value = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
    }
}

/// <summary>
/// Finds NuCore's current System Date (S), the one before it (P), and whether this run is inside the
/// post-roll grace window.
///
/// <para>
/// NuCore creates a new System Date at its Date-Roll, normally early on the next business morning;
/// until then the current one is still the previous business day, and there is no roll on ARM
/// holidays. So S is DETECTED, never computed from a calendar: PositionSummary is asked for today,
/// then each earlier weekday, one row at a time, exactly as the Power P&amp;L Dashboard does. If it
/// cannot be found, or a probe fails, the run fails. S is never guessed.
/// </para>
/// </summary>
internal sealed class NucoreSystemDateDetector
{
    private readonly NucoreSourceReader _positionSummary;
    private readonly INucoreIntradayStore _store;
    private readonly int _maxSteps;
    private readonly int _graceMinutes;
    private readonly ILogger _logger;

    public NucoreSystemDateDetector(
        NucoreSourceReader positionSummary, INucoreIntradayStore store, int maxSteps, int graceMinutes, ILogger logger)
    {
        _positionSummary = positionSummary;
        _store = store;
        _maxSteps = maxSteps;
        _graceMinutes = graceMinutes;
        _logger = logger;
    }

    /// <param name="today">Today's date in US Central.</param>
    /// <param name="utcNow">Now, UTC; compared with the first sighting, which <c>core.LoadLog</c> stores in UTC.</param>
    public async Task<NucoreSystemDates> DetectAsync(DateTime today, DateTime utcNow, CancellationToken cancellationToken)
    {
        DateTime? current = null;
        var probes = 0;
        var asked = new List<DateTime>();

        foreach (var candidate in NucoreIntradayWindow.ProbeCandidates(today, _maxSteps))
        {
            probes++;
            asked.Add(candidate);
            if (await _positionSummary.HasRowsForDateAsync(candidate, cancellationToken).ConfigureAwait(false))
            {
                current = candidate;
                break;
            }
        }

        if (current is not { } s)
            throw new NucoreContractException(
                $"No current System Date found: PositionSummary had no rows for any of " +
                $"{string.Join(", ", asked.Select(NucoreTime.FormatDate))} (ProbeMaxSteps {_maxSteps}). " +
                "The System Date is never guessed, so nothing was read this run.");

        var prior = await _store.GetPriorSystemDateAsync(s, cancellationToken).ConfigureAwait(false);
        var firstSeen = await _store.GetFirstSightingUtcAsync(s, cancellationToken).ConfigureAwait(false);

        // In grace when no earlier run has recorded S yet (this run is the first to see it), or the
        // first one that did is younger than the grace window.
        var inGrace = _graceMinutes > 0 &&
                      (firstSeen is null || utcNow - firstSeen.Value < TimeSpan.FromMinutes(_graceMinutes));

        _logger.LogInformation(
            "NUCORE_Intraday: System Date {S:yyyy-MM-dd} after {Probes} probe(s); prior {P}; first seen {First}; " +
            "{Grace}",
            s, probes, prior?.ToString("yyyy-MM-dd") ?? "(none stored)",
            firstSeen is { } f ? $"{f:yyyy-MM-dd HH:mm} UTC" : "now",
            inGrace && prior is not null
                ? $"in post-roll grace ({_graceMinutes} min), so the prior day is read too"
                : "not in grace");

        return new NucoreSystemDates(s, prior, inGrace, probes, firstSeen);
    }
}
