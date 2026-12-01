using System.Data;
using DataLoader.Core.Configuration;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.Core.Persistence;

/// <summary>
/// Calls <c>core.usp_RunAdditionalProcesses</c> once per loader, after that
/// loader finishes and before the run row is closed. The proc is a dispatch
/// shell owned by the DBA side — it decides what post-load work (if any) a
/// given loader needs, across whatever databases it needs to touch.
///
/// <para>
/// Used by <see cref="Hosting.PlatformHost"/>. It is deliberately NOT called
/// when the overlap guard skipped the loader (another process holds the lock
/// and is already doing this work) or when the run was cancelled.
/// </para>
/// </summary>
public interface IAdditionalProcessRunner
{
    /// <summary>
    /// Runs the post-load hook for <paramref name="loaderId"/> under
    /// <paramref name="runId"/>. Never throws. A failure is logged and RETURNED,
    /// never thrown. Post-processing that cannot run must not turn a successful
    /// load into a failed one: the loader's Success and the exit code are left
    /// alone. But it is a failure all the same, so the host puts it in the
    /// failure email. Returns null when the chain succeeded or did not run.
    /// </summary>
    Task<AdditionalProcessFailure?> RunAsync(string loaderId, Guid runId, CancellationToken cancellationToken);
}

/// <summary>
/// The post-run chain (<c>core.usp_RunAdditionalProcesses</c>) failed for one loader.
/// <see cref="Message"/> is the exception text as the server sent it. Since 2026-12-01
/// the proc raises once after its last step ("N of M post-run step(s) failed for X.
/// First: …"). It can also be a timeout, a connection failure, or an older proc's
/// 3930. It is redacted when the email is rendered, not here.
/// </summary>
public sealed record AdditionalProcessFailure(string LoaderId, string Message, TimeSpan Elapsed);

public sealed class SqlAdditionalProcessRunner : IAdditionalProcessRunner
{
    private readonly PlatformSettings _settings;
    private readonly ILogger<SqlAdditionalProcessRunner> _logger;

    public SqlAdditionalProcessRunner(IOptions<PlatformSettings> settings, ILogger<SqlAdditionalProcessRunner> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<AdditionalProcessFailure?> RunAsync(string loaderId, Guid runId, CancellationToken cancellationToken)
    {
        if (!_settings.RunAdditionalProcesses)
        {
            _logger.LogDebug(
                "[{Loader}] Platform:RunAdditionalProcesses is false — skipping core.usp_RunAdditionalProcesses",
                loaderId);
            return null;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await using var conn = new SqlConnection(_settings.LoadLogConnectionString);
            await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);

            await using var cmd = new SqlCommand("core.usp_RunAdditionalProcesses", conn)
            {
                CommandType = CommandType.StoredProcedure,

                // NOT the 30-second ADO.NET default. This proc fans out to post-load
                // work across several databases, which is exactly the shape that
                // outgrows 30s — and this repo has already been bitten twice by that
                // default (Criterion's validator, and a GasProduction merge batch).
                // A client-side expiry here aborts whatever the proc was midway
                // through, so the ceiling is deliberately generous.
                CommandTimeout = Math.Max(1, _settings.AdditionalProcessesTimeoutSeconds)
            };
            cmd.Parameters.Add("@LoaderName", SqlDbType.VarChar, 150).Value = loaderId;
            cmd.Parameters.Add("@RunId", SqlDbType.UniqueIdentifier).Value = runId;

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "[{Loader}] core.usp_RunAdditionalProcesses completed in {Elapsed}", loaderId, sw.Elapsed);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The operator stopped the run. That is not a chain failure; the host leaves via
            // cancellation and sends no email.
            _logger.LogWarning(
                "[{Loader}] core.usp_RunAdditionalProcesses cancelled after {Elapsed} (the run was stopped)",
                loaderId, sw.Elapsed);
            return null;
        }
        catch (Exception ex)
        {
            // Not thrown — see the interface doc. The loader's result and the host's exit
            // code are not touched; the failure goes back to the host for the email.
            _logger.LogError(ex,
                "[{Loader}] core.usp_RunAdditionalProcesses failed after {Elapsed} — the loader's outcome is " +
                "unchanged, but its post-run processing did NOT complete for RunId {RunId}",
                loaderId, sw.Elapsed, runId);
            return new AdditionalProcessFailure(loaderId, Describe(ex), sw.Elapsed);
        }
    }

    /// <summary>
    /// The exception as one readable message. A command timeout (SqlException -2) names the
    /// budget that ran out, because "Execution Timeout Expired" alone does not say the chain
    /// was cut off by <c>Platform:AdditionalProcessesTimeoutSeconds</c>.
    /// </summary>
    internal string Describe(Exception ex) =>
        ex is SqlException { Number: -2 }
            ? $"Timed out after Platform:AdditionalProcessesTimeoutSeconds ({_settings.AdditionalProcessesTimeoutSeconds}s); " +
              $"the step running at that moment was cancelled and later steps did not run. {ex.Message}"
            : ex.Message;
}
