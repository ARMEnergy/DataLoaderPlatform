using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DataLoader.Gaslytics;

/// <summary>
/// One GET against the vendor, classified per the status matrix (design §3), returning the parsed
/// body. Shared by <see cref="GaslyticsSourceReader"/> and <see cref="GaslyticsProbe"/> so a probe
/// and a page are judged by the same rules.
///
/// <para>The HTTP-level retries (408/5xx/per-second 429/timeouts) happen inside the client's Polly
/// policy. What reaches here is final, except one content-level transient the policy cannot see:
/// a 200 with an EMPTY or non-JSON body (the legacy saw 157), which is re-requested up to
/// <c>RetryCount</c> times. Every re-request passes the budget handler, so it reserves a request.</para>
/// </summary>
internal sealed class GaslyticsApiClient
{
    private const int MaxQuotedChars = 300;

    private readonly HttpClient _http;
    private readonly GaslyticsSettings _settings;
    private readonly ILogger _logger;

    public GaslyticsApiClient(HttpClient http, GaslyticsSettings settings, ILogger logger)
    {
        _http = http;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>
    /// <c>{BaseUrl}/{endpoint}?{query}</c>, every value escaped. The query carries no secret
    /// (authentication is a header), so the URI may be logged.
    /// </summary>
    public string BuildUri(string endpoint, IEnumerable<KeyValuePair<string, string>> query)
    {
        var parts = query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}");
        return $"{_settings.BaseUrl.TrimEnd('/')}/{endpoint}?{string.Join("&", parts)}";
    }

    /// <summary>
    /// GETs <paramref name="uri"/> and returns the JSON body of a 200 that is data (not the error
    /// envelope). Throws <see cref="GaslyticsRunStopException"/>, <see cref="GaslyticsEndpointStopException"/>
    /// or <see cref="GaslyticsUnitException"/> per the status matrix.
    /// </summary>
    public async Task<JsonDocument> GetJsonAsync(string uri, string what, CancellationToken ct)
    {
        var attempts = Math.Max(0, _settings.RetryCount) + 1;

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            _logger.LogDebug("Gaslytics GET {Uri}", uri);

            byte[] body;
            // The body is already buffered here: GaslyticsBufferingHandler reads it INSIDE each Polly
            // attempt (registered just inside the policy), so the per-attempt timeout covers the
            // ~13 MB download and a stream dropped mid-body is retried. The reads below are from
            // memory. (HttpClient's own ResponseContentRead buffering runs OUTSIDE the policy and
            // would cover neither.)
            using (var response = await _http.GetAsync(uri, ct).ConfigureAwait(false))
            {
                if (response.StatusCode != HttpStatusCode.OK)
                    await ThrowForStatusAsync(response, what, ct).ConfigureAwait(false);

                body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            }

            JsonDocument? document = null;
            string? transient = null;

            if (body.Length == 0 || body.AsSpan().Trim(" \t\r\n"u8).Length == 0)
                transient = "an empty body";
            else
            {
                try
                {
                    document = JsonDocument.Parse(body);
                }
                catch (JsonException ex)
                {
                    transient = $"a body that is not JSON ({ex.Message})";
                }
            }

            if (document is not null)
            {
                EnsureNotErrorEnvelope(document, what);
                return document;
            }

            if (attempt >= attempts)
                throw new GaslyticsUnitException(
                    $"{what}: HTTP 200 with {transient}, {attempts} time(s). Treated as a truncated response " +
                    "(transient); nothing was applied.");

            var delay = GaslyticsHttp.Backoff(attempt, _settings.RetryDelayMs);
            _logger.LogWarning("Gaslytics {What}: HTTP 200 with {Problem}; re-requesting in {Delay}ms",
                what, transient, delay.TotalMilliseconds);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>A 200 carrying <c>status</c>/<c>error</c>/<c>cause</c> and no <c>metadata</c> is an error, not data.</summary>
    private void EnsureNotErrorEnvelope(JsonDocument document, string what)
    {
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;
        if (root.TryGetProperty("metadata", out _) || root.TryGetProperty("aggResultValue", out _)) return;

        if (root.TryGetProperty("cause", out _) || root.TryGetProperty("error", out _) || root.TryGetProperty("status", out _))
        {
            var cause = QuoteCause(root);
            document.Dispose();
            throw new GaslyticsUnitException($"{what}: HTTP 200 carrying the error envelope: {cause}");
        }
    }

    /// <summary>Maps a final non-200 to the status-matrix action (§3). Always throws.</summary>
    private async Task ThrowForStatusAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var cause = await ReadCauseAsync(response, ct).ConfigureAwait(false);
        var quoted = cause is null ? string.Empty : $": {cause}";

        if (status is >= 300 and < 400)
            throw new GaslyticsUnitException(
                $"{what}: HTTP {status} redirect, not followed (the Basic credential is never re-sent to another URL).");

        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                throw new GaslyticsRunStopException(
                    $"{what}: HTTP 401{quoted}. The credential was refused; one credential serves every endpoint, " +
                    "so the run is stopped. Check core.Param(LoaderName='Gaslytics', ParamName='BasicCredential').");

            case HttpStatusCode.Forbidden:
                if (await HasEntitlementWarningAsync(response, ct).ConfigureAwait(false))
                    throw new GaslyticsEndpointStopException(
                        $"{what}: HTTP 403 with an entitlement warning{quoted}. This endpoint is stopped for the run.");
                throw new GaslyticsRunStopException(
                    $"{what}: HTTP 403{quoted}. No entitlement warning in the body, so the credential itself is " +
                    "refused; the run is stopped.");

            case HttpStatusCode.NotFound:
                throw new GaslyticsEndpointStopException(
                    $"{what}: HTTP 404 (wrong path; the vendor's 404 has an empty body). This endpoint is stopped for the run.");

            case HttpStatusCode.UnprocessableEntity:
                throw new GaslyticsUnitException(
                    $"{what}: HTTP 422 (a deterministic request error; never retried){quoted}");

            case HttpStatusCode.TooManyRequests:
                throw new GaslyticsRunStopException(
                    GaslyticsHttp.IsDailyQuota(response)
                        ? $"{what}: HTTP 429 with {GaslyticsHttp.RemainingDayHeader} = 0: the vendor's DAILY quota is spent; the run is stopped."
                        : $"{what}: HTTP 429 persisted through every retry{quoted}; the run is stopped rather than spend more of a shared quota.");

            default:
                throw new GaslyticsUnitException($"{what}: HTTP {status}{quoted}");
        }
    }

    private async Task<string?> ReadCauseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string text;
        try
        {
            text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return QuoteCause(document.RootElement);
        }
        catch (JsonException)
        {
        }

        return Quote(text);
    }

    private static async Task<bool> HasEntitlementWarningAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return false;
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("metadata", out var metadata) &&
                   metadata.ValueKind == JsonValueKind.Object &&
                   metadata.TryGetProperty("warning", out var warning) &&
                   warning.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or HttpRequestException)
        {
            return false;
        }
    }

    /// <summary>The useful part of the vendor's error envelope (<c>cause</c>, else <c>error</c>), redacted and shortened.</summary>
    private string QuoteCause(JsonElement root)
    {
        foreach (var name in new[] { "cause", "error", "message" })
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(value.GetString()))
                return Quote(value.GetString()!);

        return Quote(root.GetRawText());
    }

    private string Quote(string text)
    {
        var redacted = GaslyticsHttp.Redact(text, _settings.BasicCredential).Replace('\r', ' ').Replace('\n', ' ');
        return redacted.Length <= MaxQuotedChars
            ? redacted
            : redacted[..MaxQuotedChars] + "...";
    }

    /// <summary>Parses a vendor date (<c>yyyy-MM-ddT00:00:00</c>); null if it is not one.</summary>
    public static DateTime? ParseDate(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String) return null;
        var text = element.GetString();
        if (DateTime.TryParseExact(text, new[] { "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) && value.TimeOfDay == TimeSpan.Zero)
            return value.Date;
        return null;
    }
}
