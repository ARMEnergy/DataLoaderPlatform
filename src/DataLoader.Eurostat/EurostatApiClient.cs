using Microsoft.Extensions.Logging;

namespace DataLoader.Eurostat;

/// <summary>A final answer (after the retry policy): status, the whole body, the media type.</summary>
internal sealed record EurostatResponse(int StatusCode, ReadOnlyMemory<byte> Body, string? MediaType);

/// <summary>
/// The three Eurostat requests and the one GET behind them. Classification is the caller's: the
/// probe and the data path read the same statuses differently (design §4.1 vs §4.2).
///
/// <para>Two HTTP clients, because a probe and a 42 MB download need different per-attempt budgets
/// (<c>ProbeTimeoutSeconds</c> 30 vs <c>HttpTimeoutSeconds</c> 300). Both are configured identically
/// otherwise (see <see cref="EurostatModule"/>): infinite client timeout, retry wrapping a per-attempt
/// timeout, the body read inside the attempt, no redirects, no request logging. The URLs carry no
/// secret (the API is public), so they may be logged.</para>
/// </summary>
internal sealed class EurostatApiClient
{
    private readonly HttpClient _probe;
    private readonly HttpClient _data;
    private readonly ILogger _logger;

    public EurostatApiClient(HttpClient probeClient, HttpClient dataClient, EurostatSettings settings, ILogger logger)
    {
        _probe = probeClient;
        _data = dataClient;
        _logger = logger;
        var root = string.IsNullOrWhiteSpace(settings.BaseUrl) ? string.Empty : settings.BaseUrl.Trim();
        BaseUrl = root.EndsWith('/') ? root : root + "/";
    }

    /// <summary>The API root, always ending in '/'.</summary>
    public string BaseUrl { get; }

    /// <summary>The primary probe (design §3.2): the SDMX 2.1 dataflow, ~6 KB, with the change annotations.</summary>
    public string DataflowUri(string code) => $"{BaseUrl}sdmx/2.1/dataflow/ESTAT/{Uri.EscapeDataString(code)}";

    /// <summary>
    /// The fallback probe (design §3.2, §13a item 3): the latest period only, synchronous, carrying the
    /// dataset-level annotations. It has no code filter, so the 200-empty trap cannot arise.
    /// </summary>
    public string FallbackProbeUri(string code) =>
        $"{BaseUrl}statistics/1.0/data/{Uri.EscapeDataString(code)}?lang=EN&lastTimePeriod=1";

    /// <summary>The download (design §3.3): the full dataset, English labels, NO filters. Exactly the legacy URL.</summary>
    public string DataUri(string code) => $"{BaseUrl}statistics/1.0/data/{Uri.EscapeDataString(code)}?lang=EN";

    public Task<EurostatResponse> GetProbeAsync(string uri, CancellationToken ct) => SendAsync(_probe, uri, ct);

    public Task<EurostatResponse> GetDataAsync(string uri, CancellationToken ct) => SendAsync(_data, uri, ct);

    private async Task<EurostatResponse> SendAsync(HttpClient client, string uri, CancellationToken ct)
    {
        _logger.LogDebug("Eurostat GET {Uri}", uri);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);

        // ResponseHeadersRead: EurostatBufferingHandler has already read the body INSIDE the retry
        // attempt; letting HttpClient buffer again would copy a 42 MB body a second time.
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                                         .ConfigureAwait(false);

        ReadOnlyMemory<byte> body = response.Content is EurostatBufferedContent buffered
            ? buffered.Body
            : await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

        return new EurostatResponse((int)response.StatusCode, body, response.Content.Headers.ContentType?.MediaType);
    }
}
