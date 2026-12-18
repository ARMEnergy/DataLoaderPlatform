using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.Eurostat;

/// <summary>
/// One withdrawal-guard trip (<c>arm.StageHold</c>, written by <c>usp_Apply_&lt;ds&gt;</c> before it raises
/// 51603). Release instants are stored in Central; they are compared as instants.
/// </summary>
internal sealed record EurostatStageHold(
    string DatasetCode,
    Guid LoadToken,
    DateTimeOffset? UpdateData,
    DateTimeOffset? UpdateStructure,
    int LiveRows,
    int StagedRows,
    int WithdrawCell,
    int WithdrawPeriod,
    int WithdrawCode,
    decimal MaxCellWithdrawFraction,
    decimal MaxStructuralWithdrawFraction,
    DateTime HeldAtUtc,
    DateTime? ReleaseLoadedAtUtc = null)
{
    // ReleaseLoadedAtUtc: arm.Dataset.LoadedAtUtc when arm.Dataset holds THIS hold's release (both
    // instants), i.e. when that release was last applied; null when it does not, or when unknown.

    /// <summary>
    /// True when the held release was applied AFTER this trip (an owner cap raise loaded it, or a later
    /// audit applied cleanly), so the hold no longer predicts anything: an audit or an epoch reload of a
    /// loaded release changes nothing and must proceed. Exact when <see cref="ReleaseLoadedAtUtc"/> is
    /// known; otherwise <paramref name="tokenAlreadyLoaded"/> (arm.Dataset holds the token) stands in.
    /// A trip AFTER the load (an audit that found mass withdrawals) is still honoured.
    /// </summary>
    public bool SupersededByLoad(bool tokenAlreadyLoaded) =>
        ReleaseLoadedAtUtc is { } loadedAt ? loadedAt > HeldAtUtc : tokenAlreadyLoaded;

    /// <summary>
    /// True when this trip was for the SAME release (both instants) of the same dataset under the SAME
    /// caps: re-applying it can only trip again, so the loader need not download it. A raised cap (the
    /// owner's override) no longer matches, so that release is downloaded and applied again.
    /// </summary>
    public bool Matches(string datasetCode, EurostatReleaseToken token, decimal cellCap, decimal structuralCap) =>
        string.Equals(DatasetCode, datasetCode, StringComparison.OrdinalIgnoreCase) &&
        UpdateData is { } data && data.UtcDateTime == token.UpdateData.UtcDateTime &&
        UpdateStructure?.UtcDateTime == token.UpdateStructure?.UtcDateTime &&
        MaxCellWithdrawFraction == decimal.Round(cellCap, 6) &&
        MaxStructuralWithdrawFraction == decimal.Round(structuralCap, 6);

    /// <summary>
    /// The held finding for a message. The stage token is named only while its rows can still exist:
    /// the stage procedure sweeps rows older than <paramref name="staleStageHours"/>, after which the
    /// message says the stage expired instead of pointing at rows that are gone.
    /// </summary>
    public string Describe(DateTime nowUtc, int staleStageHours)
    {
        var counts =
            $"S={LiveRows:N0} live row(s), {StagedRows:N0} staged; the release would tombstone Cell={WithdrawCell:N0} " +
            $"(max {MaxCellWithdrawFraction} x S), Period={WithdrawPeriod:N0} + Code={WithdrawCode:N0} (max " +
            $"{MaxStructuralWithdrawFraction} x S); tripped {HeldAtUtc:yyyy-MM-dd HH:mm} UTC";

        var hours = Math.Max(1, staleStageHours);
        var expired = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc) - HeldAtUtc >= TimeSpan.FromHours(hours);
        return expired
            ? $"{counts}; its stage has expired (stage rows are swept after StaleStageHours={hours} h)"
            : $"{counts}; stage token {LoadToken} is kept until about {HeldAtUtc.AddHours(hours):yyyy-MM-dd HH:mm} UTC";
    }
}

/// <summary>Reads the loaded release of each dataset from <c>arm.Dataset</c> (a 5-row table). Read-only.</summary>
internal interface IEurostatDatasetState
{
    /// <summary>Dataset code → loaded token; null when the table could not be read (the caller degrades, never fails).</summary>
    Task<IReadOnlyDictionary<string, EurostatReleaseToken>?> ReadAsync(CancellationToken ct);

    /// <summary>
    /// Recent withdrawal-guard trips (<c>arm.StageHold</c>), newest first. Empty when none are known or
    /// the table could not be read: the loader then downloads as it would without this check. The
    /// default (no holds) keeps implementations that predate it working.
    /// </summary>
    Task<IReadOnlyList<EurostatStageHold>> ReadHoldsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<EurostatStageHold>>(Array.Empty<EurostatStageHold>());
}

internal sealed class SqlEurostatDatasetState : IEurostatDatasetState
{
    private readonly string _connectionString;
    private readonly ILogger _logger;

    public SqlEurostatDatasetState(string connectionString, ILogger logger)
    {
        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task<IReadOnlyDictionary<string, EurostatReleaseToken>?> ReadAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            await using var cmd = new SqlCommand(
                "SELECT DatasetCode, UpdateData, UpdateStructure FROM arm.Dataset;", conn) { CommandTimeout = 60 };

            var result = new Dictionary<string, EurostatReleaseToken>(StringComparer.OrdinalIgnoreCase);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var code = reader.GetString(0);
                var data = reader.GetDateTimeOffset(1);
                DateTimeOffset? structure = reader.IsDBNull(2) ? null : reader.GetDateTimeOffset(2);
                result[code] = new EurostatReleaseToken(data, structure);
            }
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Eurostat: could not read arm.Dataset ({Error}); load kinds default to Release and the " +
                               "token-lag check is skipped", ex.Message);
            return null;
        }
    }

    public async Task<IReadOnlyList<EurostatStageHold>> ReadHoldsAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            // arm.Dataset.LoadedAtUtc rides along when arm.Dataset holds the hold's release (both instants;
            // DATETIMEOFFSET compares as instants), so the pipeline can ignore a trip a later load superseded.
            await using var cmd = new SqlCommand(
                "SELECT TOP (200) h.DatasetCode, h.LoadToken, h.UpdateData, h.UpdateStructure, h.LiveRows, h.StagedRows, " +
                "h.WithdrawCell, h.WithdrawPeriod, h.WithdrawCode, h.MaxCellWithdrawFraction, " +
                "h.MaxStructuralWithdrawFraction, h.HeldAtUtc, d.LoadedAtUtc " +
                "FROM arm.StageHold AS h " +
                "LEFT JOIN arm.Dataset AS d ON d.DatasetCode = h.DatasetCode AND d.UpdateData = h.UpdateData " +
                "AND (d.UpdateStructure = h.UpdateStructure OR (d.UpdateStructure IS NULL AND h.UpdateStructure IS NULL)) " +
                "ORDER BY h.HeldAtUtc DESC;", conn) { CommandTimeout = 60 };

            var holds = new List<EurostatStageHold>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                holds.Add(new EurostatStageHold(
                    reader.GetString(0),
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetDateTimeOffset(2),
                    reader.IsDBNull(3) ? null : reader.GetDateTimeOffset(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.GetInt32(6),
                    reader.GetInt32(7),
                    reader.GetInt32(8),
                    reader.GetDecimal(9),
                    reader.GetDecimal(10),
                    DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc),
                    reader.IsDBNull(12) ? null : DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc)));
            }
            return holds;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Eurostat: could not read arm.StageHold ({Error}); a release that already tripped the " +
                               "withdrawal guard will be downloaded and re-staged this run", ex.Message);
            return Array.Empty<EurostatStageHold>();
        }
    }
}

/// <summary>
/// After the run (design §8.3): the bounded <c>arm.usp_ValidateLoad</c>, plus the C# token-lag check.
/// OBSERVATIONAL: findings are logged as warnings and never fail the run, and a failure of the
/// validator itself is logged too, never swallowed silently.
///
/// <para>⚠ The command timeout is ≥ 300 s, NOT ADO.NET's 30 s default: Criterion's validator expired at
/// 30 s on 2026-10-02 and took every other check down with it while the run reported success.</para>
///
/// <para><b>Token lag.</b> For every dataset whose probe succeeded this run, the probe's token is
/// compared with <c>arm.Dataset</c>'s. A dataset still behind a release published more than
/// <c>StaleReleaseWarnHours</c> (30 h, about five slots) ago is a finding. It reads the same probe
/// results the provider built the units from, so the two can never disagree about "the release".</para>
/// </summary>
internal sealed class EurostatLoadValidator
{
    private readonly EurostatSettings _settings;
    private readonly IEurostatDatasetState _state;
    private readonly ILogger _logger;

    public EurostatLoadValidator(EurostatSettings settings, IEurostatDatasetState state, ILogger logger)
    {
        _settings = settings;
        _state = state;
        _logger = logger;
    }

    public async Task ValidateAsync(IReadOnlyList<EurostatProbeResult> probes, DateTime nowUtc, CancellationToken ct)
    {
        await RunProcedureAsync(ct).ConfigureAwait(false);

        var loaded = await _state.ReadAsync(ct).ConfigureAwait(false);
        if (loaded is null) return;

        foreach (var finding in TokenLagFindings(probes, loaded, nowUtc, _settings.StaleReleaseWarnHours))
            _logger.LogWarning("Eurostat validation WARN TokenLag: {Detail}", finding);
    }

    /// <summary>
    /// Pure: the datasets behind their published release for more than <paramref name="warnHours"/>.
    /// "Behind" means not loaded at all, or an older <c>UPDATE_DATA</c> or <c>UPDATE_STRUCTURE</c>.
    /// The lag is measured from the newer of the probe's two instants (the release that is missing).
    /// </summary>
    public static IReadOnlyList<string> TokenLagFindings(
        IReadOnlyList<EurostatProbeResult> probes,
        IReadOnlyDictionary<string, EurostatReleaseToken> loaded,
        DateTime nowUtc,
        int warnHours)
    {
        var findings = new List<string>();
        foreach (var probe in probes)
        {
            if (probe.Token is not { } published) continue;

            loaded.TryGetValue(probe.DatasetCode, out var stored);
            var behind = stored is null ||
                         stored.UpdateData.UtcDateTime < published.UpdateData.UtcDateTime ||
                         (published.UpdateStructure is { } ps &&
                          (stored.UpdateStructure is null || stored.UpdateStructure.Value.UtcDateTime < ps.UtcDateTime));
            if (!behind) continue;

            var releasedUtc = published.UpdateData.UtcDateTime;
            if (published.UpdateStructure is { } s && s.UtcDateTime > releasedUtc) releasedUtc = s.UtcDateTime;

            var lag = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc) - releasedUtc;
            if (lag.TotalHours <= warnHours) continue;

            findings.Add(
                $"{probe.DatasetCode}: Eurostat published {published} {lag.TotalHours:N0} h ago, but arm.Dataset holds " +
                $"{(stored is null ? "no release" : stored.ToString())} (StaleReleaseWarnHours {warnHours}). See the failed " +
                "units in core.LoadLog and Log\\Eurostat.log.");
        }
        return findings;
    }

    private async Task RunProcedureAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(_settings.ConnectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            await using var cmd = CreateCommand(conn);

            var findings = 0;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                findings++;
                var severity = reader["Severity"] as string ?? "?";
                var check = reader["Check"] as string ?? "?";
                var detail = reader["Detail"] as string ?? string.Empty;

                if (string.Equals(severity, "INFO", StringComparison.OrdinalIgnoreCase))
                    _logger.LogInformation("Eurostat validation {Severity} {Check}: {Detail}", severity, check, detail);
                else
                    _logger.LogWarning("Eurostat validation {Severity} {Check}: {Detail}", severity, check, detail);
            }

            if (findings == 0)
                _logger.LogInformation("Eurostat validation: arm.usp_ValidateLoad has no findings");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Eurostat validation could not run ({Error}); arm.usp_ValidateLoad findings for this run are unknown",
                ex.Message);
        }
    }

    /// <summary>The command, without opening a connection (a test seam for the timeout and parameters).</summary>
    internal SqlCommand CreateCommand(SqlConnection connection)
    {
        var cmd = new SqlCommand("arm.usp_ValidateLoad", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = Math.Max(300, _settings.ValidationCommandTimeoutSeconds)
        };
        cmd.Parameters.Add("@StaleStageHours", SqlDbType.Int).Value = Math.Max(1, _settings.StaleStageHours);
        return cmd;
    }
}
