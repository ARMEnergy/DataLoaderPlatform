using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.TCEnergy;

/// <summary>
/// Calls the bounded <c>arm.usp_ValidateLoad</c> after the run (design §8.5). OBSERVATIONAL: its findings
/// are logged (INFO as information, the rest as warnings) and it never fails the run, and a failure of the
/// validator itself is logged too, never swallowed silently.
///
/// <para>⚠ The command timeout is the design's 120 s at least, NOT ADO.NET's 30 s default: Criterion's
/// validator expired at 30 s on 2026-10-02 and took every other check down with it while the run reported
/// success. Its windows come from <see cref="TCEnergyWindows"/>, the provider's own helper, so the validator
/// checks exactly what the provider loads (resume-key skill check 5).</para>
/// </summary>
internal sealed class TCEnergyLoadValidator
{
    /// <summary>Check 2: the newest DOP <c>ScheduledDate</c> is ≥ today − 1 after this Central hour (a warning).</summary>
    public const int DopDeadlineHourCentral = 12;

    private readonly TCEnergySettings _settings;
    private readonly ILogger _logger;

    public TCEnergyLoadValidator(TCEnergySettings settings, ILogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task ValidateAsync(TCEnergyWindows windows, CancellationToken ct)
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
                    _logger.LogInformation("TCEnergy validation {Severity} {Check}: {Detail}", severity, check, detail);
                else
                    _logger.LogWarning("TCEnergy validation {Severity} {Check}: {Detail}", severity, check, detail);
            }

            if (findings == 0)
                _logger.LogInformation("TCEnergy validation: arm.usp_ValidateLoad has no findings");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "TCEnergy validation could not run ({Error}); arm.usp_ValidateLoad findings for this run are unknown", ex.Message);
        }
    }

    /// <summary>The command, without opening a connection (a test seam for the timeout and the windows).</summary>
    internal SqlCommand CreateCommand(SqlConnection connection, TCEnergyWindows windows)
    {
        var cmd = new SqlCommand("arm.usp_ValidateLoad", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = Math.Max(120, _settings.ValidationCommandTimeoutSeconds)
        };

        cmd.Parameters.Add("@Today", SqlDbType.Date).Value = windows.Today;
        cmd.Parameters.Add("@GdsrFrom", SqlDbType.Date).Value = windows.ValidatorGdsrFrom;
        cmd.Parameters.Add("@GdsrTo", SqlDbType.Date).Value = windows.ValidatorGdsrTo;
        cmd.Parameters.Add("@DopDeadlineHourCentral", SqlDbType.Int).Value = DopDeadlineHourCentral;
        cmd.Parameters.Add("@DopDeadlinePassed", SqlDbType.Bit).Value = windows.StartCentral.Hour >= DopDeadlineHourCentral;
        cmd.Parameters.Add("@ChartActualFromDays", SqlDbType.Int).Value = Math.Max(0, _settings.ChartMinPastDays);
        cmd.Parameters.Add("@StaleStageHours", SqlDbType.Int).Value = Math.Max(1, _settings.StaleStageHours);
        return cmd;
    }
}
