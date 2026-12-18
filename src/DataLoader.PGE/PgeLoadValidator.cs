using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.PGE;

/// <summary>
/// Calls the bounded <c>arm.usp_ValidateLoad</c> after the run (design §8.4). OBSERVATIONAL: findings are logged,
/// it never fails the run, and its own failure is logged too. ⚠ 120 s command timeout at least (the Criterion
/// lesson). T and the gas-day window come from <see cref="PgeWindows"/>, the provider's helper (skill check 5).
/// </summary>
internal sealed class PgeLoadValidator
{
    private readonly PgeSettings _settings;
    private readonly ILogger _logger;

    public PgeLoadValidator(PgeSettings settings, ILogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task ValidateAsync(PgeWindows windows, CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(_settings.ConnectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            await using var cmd = CreateCommand(conn, windows);

            var findings = 0;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                findings++;
                var severity = reader["Severity"] as string ?? "?";
                var check = reader["Check"] as string ?? "?";
                var detail = reader["Detail"] as string ?? string.Empty;

                if (string.Equals(severity, "INFO", StringComparison.OrdinalIgnoreCase))
                    _logger.LogInformation("PGE validation {Severity} {Check}: {Detail}", severity, check, detail);
                else
                    _logger.LogWarning("PGE validation {Severity} {Check}: {Detail}", severity, check, detail);
            }

            if (findings == 0)
                _logger.LogInformation("PGE validation: arm.usp_ValidateLoad has no findings");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("PGE validation could not run ({Error}); arm.usp_ValidateLoad findings for this run are unknown", ex.Message);
        }
    }

    /// <summary>The command, without opening a connection (a test seam for the timeout and the windows).</summary>
    internal SqlCommand CreateCommand(SqlConnection connection, PgeWindows windows)
    {
        var cmd = new SqlCommand("arm.usp_ValidateLoad", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = Math.Max(120, _settings.ValidationCommandTimeoutSeconds)
        };

        cmd.Parameters.Add("@Today", SqlDbType.Date).Value = windows.Today;
        // Check 1: [T − DaysBack, T − 2] (storage's effective DaysBack, the wider of the two).
        cmd.Parameters.Add("@CheckFromDays", SqlDbType.Int).Value =
            Math.Clamp(windows.For(PgeDescriptors.Storage).DaysBack, 2, 120);
        cmd.Parameters.Add("@StaleStageHours", SqlDbType.Int).Value = Math.Max(1, _settings.StaleStageHours);
        return cmd;
    }
}
