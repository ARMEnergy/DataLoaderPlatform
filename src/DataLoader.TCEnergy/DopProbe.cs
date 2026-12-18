using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.TCEnergy;

internal enum DopProbeOutcome
{
    /// <summary>304 to <c>If-None-Match</c>: unchanged since the newest APPLIED JSON version. No unit.</summary>
    NotModified,

    /// <summary>200: one unit <c>dop;lm=…</c> carrying the body.</summary>
    Fetched,

    /// <summary>The GET failed after retries, or answered a status other than 200/304: a fetch-failed unit.</summary>
    Failed
}

/// <summary>The enumeration-time conditional GET's result (design §5.3).</summary>
/// <param name="IfNoneMatch">The ETag sent (from <c>arm</c>), or null for an unconditional GET.</param>
/// <param name="IsRunStop">401/403/407/429: the run stops (design §5.7).</param>
/// <param name="IsEndpointStop">404: the file moved; the endpoint stops.</param>
internal sealed record DopProbeResult(
    DopProbeOutcome Outcome,
    TCEnergyResponse? Response,
    string? Error,
    string? IfNoneMatch,
    bool IsRunStop = false,
    bool IsEndpointStop = false);

/// <summary>The newest JSON-seen DOP version's ETag IN ARM (<c>arm.usp_GetDopLatestEtag</c>).</summary>
internal interface IDopEtagSource
{
    /// <summary>The ETag, or null when arm holds no JSON-seen version, or when the read failed (then: unconditional GET).</summary>
    Task<string?> ReadLatestEtagAsync(CancellationToken ct);
}

internal sealed class SqlDopEtagSource : IDopEtagSource
{
    private readonly string _connectionString;
    private readonly ILogger _logger;

    public SqlDopEtagSource(string connectionString, ILogger logger)
    {
        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task<string?> ReadLatestEtagAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            await using var cmd = new SqlCommand("arm.usp_GetDopLatestEtag", conn)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = 60
            };

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null; // no JSON-seen version yet

            var ordinal = reader.GetOrdinal("LastETag");
            return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Safe direction: an unconditional GET costs 470 bytes, and a publication already applied has a
            // completed key, so it skips before staging anything.
            _logger.LogWarning("TCEnergy: could not read arm.usp_GetDopLatestEtag ({Error}); the DOP GET is unconditional this run",
                ex.Message);
            return null;
        }
    }
}

/// <summary>
/// The DOP probe (design §5.3): ONE GET per run of the 470-byte current-state file, conditional on the
/// ETag of the newest JSON-seen version IN ARM. Why arm and not the last fetch: a version that was
/// fetched but never applied (the DB was down) is fetched again by construction. A 304 builds no unit; a
/// 200 builds one unit keyed on its <c>Last-Modified</c> that CARRIES the body, so the publication seen
/// is exactly the one applied.
/// </summary>
internal sealed class DopProbe
{
    private readonly TCEnergyFetcher _fetcher;
    private readonly IDopEtagSource _etags;
    private readonly ILogger _logger;

    public DopProbe(TCEnergyFetcher fetcher, IDopEtagSource etags, ILogger logger)
    {
        _fetcher = fetcher;
        _etags = etags;
        _logger = logger;
    }

    public async Task<DopProbeResult> ProbeAsync(CancellationToken ct)
    {
        var etag = await _etags.ReadLatestEtagAsync(ct).ConfigureAwait(false);
        var uri = _fetcher.Api.DopUri();

        TCEnergyResponse response;
        try
        {
            response = await _fetcher.FetchAsync(TCEnergyEndpoints.Dop, uri, noRetryOn502: false, etag, "dop", ct)
                                     .ConfigureAwait(false);
        }
        catch (TCEnergyUnitException ex)
        {
            _logger.LogError("TCEnergy dop: the conditional GET failed: {Error}", ex.Message);
            return new DopProbeResult(DopProbeOutcome.Failed, null, ex.Message, etag);
        }

        switch (response.StatusCode)
        {
            case 304:
                _logger.LogInformation("TCEnergy dop: 304 Not Modified (If-None-Match {ETag}); no DOP unit this run", etag);
                return new DopProbeResult(DopProbeOutcome.NotModified, response, null, etag);

            case 200:
                _logger.LogInformation(
                    "TCEnergy dop: 200, {Bytes} bytes, Last-Modified {LastModified}, ETag {ETag} (If-None-Match {Sent})",
                    response.Body.Length, response.LastModified?.UtcDateTime.ToString("u") ?? "(none)", response.ETag ?? "(none)",
                    etag ?? "(none: unconditional)");
                return new DopProbeResult(DopProbeOutcome.Fetched, response, null, etag);

            default:
                var failure = TCEnergyHttp.StatusFailure("dop", response);
                _logger.LogError("TCEnergy dop: {Error}", failure.Message);
                return new DopProbeResult(DopProbeOutcome.Failed, response, failure.Message, etag,
                    IsRunStop: failure is TCEnergyRunStopException,
                    IsEndpointStop: failure is TCEnergyEndpointStopException);
        }
    }
}
