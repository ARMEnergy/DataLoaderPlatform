using Microsoft.Extensions.Logging;
using Polly;

namespace DataLoader.TCEnergy;

/// <summary>A final answer (after the retry policy): status, the whole body and the headers the loader reads.</summary>
/// <param name="ETag">The <c>ETag</c> header verbatim (quotes included), or null.</param>
/// <param name="LastModified">The <c>Last-Modified</c> header (real GMT on both hosts, design §3.1), or null.</param>
/// <param name="ContentDisposition">The raw <c>Content-Disposition</c> header (the chart's window), or null.</param>
/// <param name="Location">The <c>Location</c> of a 3xx (redirects are not followed), or null.</param>
internal sealed record TCEnergyResponse(
    int StatusCode,
    ReadOnlyMemory<byte> Body,
    string? MediaType,
    string? ETag = null,
    DateTimeOffset? LastModified = null,
    string? ContentDisposition = null,
    string? Location = null);

/// <summary>Per-request options for <see cref="TCEnergyApiClient.GetAsync"/>.</summary>
/// <param name="MaxBytes">The body cap for this request.</param>
/// <param name="IfNoneMatch">An entity tag for a conditional GET (the DOP probe), or null.</param>
/// <param name="NoRetryOn502">True on the fresh GDSR request: a 502 is "not yet", so it is not retried.</param>
/// <param name="Trail">Receives every retry's reason, so a deadline can name the real cause.</param>
internal sealed record TCEnergyRequest(
    long MaxBytes, string? IfNoneMatch = null, bool NoRetryOn502 = false, TCEnergyRetryTrail? Trail = null);

/// <summary>
/// The TCEnergy requests and the one GET behind them. Classification is the caller's: each feed reads
/// the same status differently (design §4.1–§4.4).
///
/// <para>Two HTTP clients, one per host (<c>aws</c> = API Gateway, <c>web</c> = IIS), configured
/// identically (see <see cref="TCEnergyModule"/>): infinite client timeout, retry wrapping a per-attempt
/// timeout, the body read inside the attempt, no redirects, no request logging, the platform
/// User-Agent. The URLs carry no secret (the feeds are anonymous), so they may be logged.</para>
/// </summary>
internal sealed class TCEnergyApiClient
{
    private readonly HttpClient _aws;
    private readonly HttpClient _web;
    private readonly ILogger _logger;

    public TCEnergyApiClient(HttpClient awsClient, HttpClient webClient, TCEnergySettings settings, ILogger logger)
    {
        _aws = awsClient;
        _web = webClient;
        _logger = logger;
        AwsBaseUrl = WithSlash(settings.AwsBaseUrl);
        WebBaseUrl = WithSlash(settings.WebBaseUrl);
    }

    public string AwsBaseUrl { get; }
    public string WebBaseUrl { get; }

    /// <summary><c>gdsr?date=yyyy-MM-dd</c>. The date is ALWAYS sent: omitting it returns the latest day with a 200.</summary>
    public string GdsrUri(DateTime gasDay) => $"{AwsBaseUrl}{TCEnergyEndpoints.Gdsr.Path}?date={TCEnergyTime.Iso(gasDay)}";

    /// <summary>The DOP JSON. No <c>rn</c> cache-buster: the vendor ignores it (API §5.1).</summary>
    public string DopUri() => $"{WebBaseUrl}{TCEnergyEndpoints.Dop.Path}";

    public string DopHistoryUri() => $"{WebBaseUrl}{TCEnergyEndpoints.DopHistory.Path}";

    public string ChartUri() => $"{AwsBaseUrl}{TCEnergyEndpoints.Chart.Path}";

    /// <summary>The client for a host.</summary>
    public HttpClient ClientFor(TCEnergyHost host) => host == TCEnergyHost.Aws ? _aws : _web;

    public async Task<TCEnergyResponse> GetAsync(TCEnergyHost host, string uri, TCEnergyRequest options, CancellationToken ct)
    {
        _logger.LogDebug("TCEnergy GET {Uri}", uri);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Options.Set(TCEnergyHttp.MaxBytesOption, options.MaxBytes);
        if (options.NoRetryOn502) request.Options.Set(TCEnergyHttp.NoRetryOn502Option, true);
        if (!string.IsNullOrWhiteSpace(options.IfNoneMatch))
            request.Headers.TryAddWithoutValidation("If-None-Match", options.IfNoneMatch);
        if (options.Trail is not null)
        {
            var context = new Context { [TCEnergyHttp.TrailContextKey] = options.Trail };
            request.SetPolicyExecutionContext(context);
        }

        // ResponseHeadersRead: TCEnergyBufferingHandler has already read the body INSIDE the retry attempt.
        using var response = await ClientFor(host).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                                                  .ConfigureAwait(false);

        ReadOnlyMemory<byte> body = response.Content is TCEnergyBufferedContent buffered
            ? buffered.Body
            : await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

        return new TCEnergyResponse(
            (int)response.StatusCode,
            body,
            response.Content.Headers.ContentType?.MediaType,
            Header(response.Headers, "ETag"),
            response.Content.Headers.LastModified,
            Header(response.Content.Headers, "Content-Disposition"),
            response.Headers.Location?.ToString());
    }

    private static string? Header(System.Net.Http.Headers.HttpHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) ? string.Join(", ", values).Trim() : null;

    private static string WithSlash(string? url)
    {
        var root = string.IsNullOrWhiteSpace(url) ? string.Empty : url.Trim();
        return root.EndsWith('/') ? root : root + "/";
    }
}
