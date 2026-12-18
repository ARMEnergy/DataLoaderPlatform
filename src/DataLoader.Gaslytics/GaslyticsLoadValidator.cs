using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.Gaslytics;

/// <summary>
/// Calls the bounded <c>arm.usp_ValidateLoad</c> after the run (design §7.4). OBSERVATIONAL: its
/// findings are logged as warnings and it never fails the run, and a failure of the validator
/// itself is logged too, never swallowed silently.
///
/// <para>⚠ The command timeout is ≥ 300 s, NOT ADO.NET's 30 s default: Criterion's validator expired
/// at 30 s on 2026-10-02 and, because a validator swallows its own failure, took every other check
/// down with it while the run reported success. Its windows come from <see cref="GaslyticsWindows"/>,
/// the provider's own helper, so the validator checks exactly what the provider loads.</para>
/// </summary>
internal sealed class GaslyticsLoadValidator
{
    private readonly GaslyticsSettings _settings;
    private readonly ILogger _logger;

    public GaslyticsLoadValidator(GaslyticsSettings settings, ILogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task ValidateAsync(GaslyticsWindows windows, CancellationToken ct)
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
                    _logger.LogInformation("Gaslytics validation {Severity} {Check}: {Detail}", severity, check, detail);
                else
                    _logger.LogWarning("Gaslytics validation {Severity} {Check}: {Detail}", severity, check, detail);
            }

            if (findings == 0)
                _logger.LogInformation("Gaslytics validation: no findings");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Gaslytics validation could not run ({Error}); arm.usp_ValidateLoad findings for this run are unknown",
                ex.Message);
        }
    }

    /// <summary>The command, without opening a connection (a test seam for the timeout and windows).</summary>
    internal SqlCommand CreateCommand(SqlConnection connection, GaslyticsWindows windows)
    {
        var cmd = new SqlCommand("arm.usp_ValidateLoad", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = Math.Max(300, _settings.ValidationCommandTimeoutSeconds)
        };

        var deadlinePassed = windows.StartCentral.Hour >= _settings.ForecastDeadlineHourCentral;

        cmd.Parameters.Add("@Today", SqlDbType.Date).Value = windows.Today;
        cmd.Parameters.Add("@ForecastDeadlineHourCentral", SqlDbType.Int).Value = _settings.ForecastDeadlineHourCentral;
        cmd.Parameters.Add("@ForecastDeadlinePassed", SqlDbType.Bit).Value = deadlinePassed;
        cmd.Parameters.Add("@FlowsCheckDays", SqlDbType.Int).Value = windows.ValidatorFlowsCheckDays;
        cmd.Parameters.Add("@BalancesCheckDays", SqlDbType.Int).Value = windows.ValidatorBalancesCheckDays;
        cmd.Parameters.Add("@StaleStageHours", SqlDbType.Int).Value = Math.Max(1, _settings.StaleStageHours);
        return cmd;
    }
}
