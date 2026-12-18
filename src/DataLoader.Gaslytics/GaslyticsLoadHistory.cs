using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.Gaslytics;

/// <summary>The loader's completed SETTLED keys, or "unavailable".</summary>
internal sealed class GaslyticsHistory
{
    public static GaslyticsHistory Unavailable { get; } = new(false, new HashSet<string>(StringComparer.Ordinal));

    public GaslyticsHistory(bool available, IReadOnlySet<string> completedKeys)
    {
        Available = available;
        CompletedKeys = completedKeys;
    }

    /// <summary>False when the read failed: then NO fill units are built (P4), never a guessed set.</summary>
    public bool Available { get; }

    public IReadOnlySet<string> CompletedKeys { get; }

    public bool IsCompleted(string key) => CompletedKeys.Contains(key);
}

/// <summary>
/// One read per run of the loader's completed settled keys from <c>core.LoadLog</c> (the
/// <c>EiaLoadHistory</c> precedent). It drives the settled-zone fill (P4): a settled unit is built
/// for every vendor-served settled scope WITHOUT a completed key, so an outage of any length heals
/// itself and the first deploy backfills itself.
///
/// <para>⚠ Reads the PLATFORM database (<c>Platform:LoadLogConnectionString</c>), strictly
/// read-only. Returns <see cref="GaslyticsHistory.Unavailable"/> on any failure: the fail-safe
/// direction, because building fill units from an empty-but-"available" set would re-read the
/// whole vendor window (~20,000 requests).</para>
/// <para>Only settled keys are read: hot keys carry <c>;run=</c>, <c>;audit=</c>, <c>;slot=</c> or
/// <c>;week=</c> tokens and accumulate by the hundred a day, but nothing here needs them.</para>
/// </summary>
internal sealed class GaslyticsLoadHistory
{
    private readonly string? _connectionString;
    private readonly ILogger _logger;

    public GaslyticsLoadHistory(string? loadLogConnectionString, ILogger logger)
    {
        _connectionString = loadLogConnectionString;
        _logger = logger;
    }

    public async Task<GaslyticsHistory> ReadAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            _logger.LogWarning(
                "Gaslytics: no Platform:LoadLogConnectionString, so no load history; the settled-zone fill " +
                "is off for this run");
            return GaslyticsHistory.Unavailable;
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);

            await using var cmd = new SqlCommand(
                "SELECT DISTINCT WorkUnitKey " +
                "FROM core.LoadLog " +
                "WHERE LoaderId = @LoaderId " +
                "AND IsComplete = 1 " +
                "AND WorkUnitKey LIKE 'pipeline-flows;%' " +
                "AND WorkUnitKey NOT LIKE '%;run=%' " +
                "AND WorkUnitKey NOT LIKE '%;audit=%'",
                conn) { CommandTimeout = 120 };
            cmd.Parameters.Add("@LoaderId", System.Data.SqlDbType.VarChar, 100).Value = GaslyticsModule.Id;

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                keys.Add(reader.GetString(0));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Gaslytics: could not read the load history ({Error}); the settled-zone fill is off for this run",
                ex.Message);
            return GaslyticsHistory.Unavailable;
        }

        _logger.LogInformation("Gaslytics: load history holds {Count} completed settled key(s)", keys.Count);
        return new GaslyticsHistory(true, keys);
    }
}
