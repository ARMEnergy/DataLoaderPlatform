using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.SoCalGas;

/// <summary>
/// Calls the bounded <c>arm.usp_ValidateLoad</c> after the run (design §8.5). OBSERVATIONAL: its findings are
/// logged (INFO as information, the rest as warnings), it never fails the run, and a failure of the validator
/// itself is logged too, never swallowed silently.
///
/// <para>⚠ The command timeout is 120 s at least, NOT ADO.NET's 30 s default (the Criterion lesson). Its
/// windows come from <see cref="SoCalGasWindows"/>, the provider's own helper, so the validator checks exactly
/// what the provider loads (resume-key skill check 5): T, the hot band's length, the window length.</para>
/// </summary>
internal sealed class SoCalGasLoadValidator
{
    private readonly SoCalGasSettings _settings;
    private readonly ILogger _logger;

    public SoCalGasLoadValidator(SoCalGasSettings settings, ILogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task ValidateAsync(SoCalGasWindows windows, CancellationToken ct)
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
                    _logger.LogInformation("SoCalGas validation {Severity} {Check}: {Detail}", severity, check, detail);
                else
                    _logger.LogWarning("SoCalGas validation {Severity} {Check}: {Detail}", severity, check, detail);
            }

            if (findings == 0)
                _logger.LogInformation("SoCalGas validation: arm.usp_ValidateLoad has no findings");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "SoCalGas validation could not run ({Error}); arm.usp_ValidateLoad findings for this run are unknown", ex.Message);
        }
    }

    /// <summary>The command, without opening a connection (a test seam for the timeout and the windows).</summary>
    internal SqlCommand CreateCommand(SqlConnection connection, SoCalGasWindows windows)
    {
        var cmd = new SqlCommand("arm.usp_ValidateLoad", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = Math.Max(120, _settings.ValidationCommandTimeoutSeconds)
        };

        cmd.Parameters.Add("@Today", SqlDbType.Date).Value = windows.Today;
        // Check 1 covers the correction pass's pages [T − (SettledAfterDays − 1), T − 1].
        cmd.Parameters.Add("@CheckDays", SqlDbType.Int).Value = Math.Max(1, windows.OpsSettledAfterDays - 1);
        cmd.Parameters.Add("@WindowDays", SqlDbType.Int).Value = Math.Clamp(_settings.MaintenanceWindowDays, 1, SoCalGasDescriptors.MaxLedgerDays);
        cmd.Parameters.Add("@StaleStageHours", SqlDbType.Int).Value = Math.Max(1, _settings.StaleStageHours);
        return cmd;
    }
}
