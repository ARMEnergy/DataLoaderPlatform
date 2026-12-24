using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Polly.Timeout;

namespace DataLoader.Misc.Vaisala;

/// <summary>Seam over the three GETs the loaders make, so discovery and the reader can be tested without HTTP.</summary>
public interface IVaisalaApi
{
    /// <summary><c>GET /projects</c>. The caller disposes the document.</summary>
    Task<JsonDocument> GetProjectsAsync(CancellationToken cancellationToken);

    /// <summary><c>GET /projects/{project}/forecasts</c> (the source listing). The caller disposes the document.</summary>
    Task<JsonDocument> GetForecastSourcesAsync(string projectPathValue, string projectLabel, CancellationToken cancellationToken);

    /// <summary>
    /// <c>GET /projects/{project}/forecasts/{source}?limit=10&amp;variables=…&amp;max_creation_time=…</c>: the
    /// newest ≤ 10 runs strictly before <paramref name="maxCreationTimeExclusive"/>. The caller disposes the document.
    /// </summary>
    Task<JsonDocument> GetForecastPageAsync(VaisalaProject project, DateTimeOffset maxCreationTimeExclusive, string where, CancellationToken cancellationToken);
}

/// <summary>
/// Builds and sends each request, attaches the credential PER REQUEST (never a default header), and
/// classifies the response per the status matrix (design §7, API doc §8). Polly (outer) has already
/// retried 408/429/5xx/transport/timeout by the time a response reaches here.
///
/// <para>🔒 The credential travels only in <c>Authorization: Basic</c> (3TIER) or <c>X-API-TOKEN</c>
/// (Xweather) — never in a URL. A 401/403 body is never read into text (Xweather echoes the token);
/// any other body excerpt is redacted (<see cref="VaisalaRedaction"/>) and bounded to 300 chars.</para>
/// </summary>
public sealed class VaisalaApiClient : IVaisalaApi
{
    public const string TokenHeader = "X-API-TOKEN";

    /// <summary>The vendor's maximum <c>limit</c> (API doc §4: <c>limit=11</c> answers 400).</summary>
    public const int PageLimit = 10;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly VaisalaApiDescriptor _descriptor;
    private readonly HttpClient _http;
    private readonly VaisalaSettingsBase _settings;
    private readonly VaisalaRunGuard _guard;
    private readonly ILogger _logger;

    public VaisalaApiClient(VaisalaApiDescriptor descriptor, HttpClient http, VaisalaSettingsBase settings, VaisalaRunGuard guard, ILogger logger)
    {
        _descriptor = descriptor;
        _http = http;
        _settings = settings;
        _guard = guard;
        _logger = logger;
    }

    // ---- paths (contain no secret: the credential is a header) -----------------------------

    public const string ProjectsPath = "/projects";

    /// <summary>Path segments are <see cref="Uri.EscapeDataString"/>-encoded (<c>Aktina%20Solar</c>, design §8).</summary>
    public static string SourcesPath(string projectPathValue) => $"/projects/{Uri.EscapeDataString(projectPathValue)}/forecasts";

    /// <summary>
    /// The page request (design §4). Variable names are escaped one by one and joined with a literal
    /// comma, as live-verified (<c>variables=power,power_P50</c>); the bound is UTC <c>Z</c>, URL-encoded.
    /// </summary>
    public static string PagePathAndQuery(VaisalaApiDescriptor descriptor, VaisalaProject project, DateTimeOffset maxCreationTimeExclusive)
    {
        var variables = string.Join(",", project.Requested.Select(v => Uri.EscapeDataString(v.ApiName)));
        return $"{SourcesPath(project.PathValue)}/{Uri.EscapeDataString(descriptor.Source)}" +
               $"?limit={PageLimit.ToString(Inv)}" +
               $"&variables={variables}" +
               $"&max_creation_time={Uri.EscapeDataString(VaisalaTime.FormatBound(maxCreationTimeExclusive))}";
    }

    public Uri BuildUri(string pathAndQuery) => new($"{_settings.BaseUrl.TrimEnd('/')}{pathAndQuery}", UriKind.Absolute);

    // ---- the three GETs ----------------------------------------------------------------------

    public Task<JsonDocument> GetProjectsAsync(CancellationToken cancellationToken) =>
        GetJsonAsync(ProjectsPath, $"{_descriptor.LoaderId} project listing", cancellationToken);

    public Task<JsonDocument> GetForecastSourcesAsync(string projectPathValue, string projectLabel, CancellationToken cancellationToken) =>
        GetJsonAsync(SourcesPath(projectPathValue), $"{_descriptor.LoaderId} {projectLabel} source listing", cancellationToken);

    public Task<JsonDocument> GetForecastPageAsync(VaisalaProject project, DateTimeOffset maxCreationTimeExclusive, string where, CancellationToken cancellationToken) =>
        GetJsonAsync(PagePathAndQuery(_descriptor, project, maxCreationTimeExclusive), where, cancellationToken);

    private async Task<JsonDocument> GetJsonAsync(string pathAndQuery, string where, CancellationToken cancellationToken)
    {
        _guard.ThrowIfTripped();
        _logger.LogDebug("[{Loader}] {Where}: GET {PathAndQuery}", _descriptor.LoaderId, where, pathAndQuery);

        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(pathAndQuery));
        AddCredential(request);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutRejectedException ex)
        {
            throw new VaisalaRequestException(null,
                $"{where}: no response within {_settings.HttpTimeoutSeconds}s on any of {_settings.RetryCount + 1} attempt(s)", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new VaisalaRequestException(null,
                $"{where}: transport failure after {_settings.RetryCount + 1} attempt(s) ({ex.GetType().Name}: {Clean(ex.Message)})");
        }

        using (response)
        {
            var status = (int)response.StatusCode;

            // 🔒 Checked BEFORE the body is touched: a 401/403 body may carry the token.
            if (status is 401 or 403)
                Reject(status, request.RequestUri?.Host ?? "the vendor", where);

            var body = await SafeReadAsync(response, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                try { return JsonDocument.Parse(body); }
                catch (JsonException) { throw new VaisalaContractException($"{where}: HTTP 200 but the body was not JSON"); }
            }

            var excerpt = Excerpt(body);
            var tail = excerpt.Length > 0 ? ": " + excerpt : string.Empty;

            // 🔒 Redirects are never followed (the credential header would go with them).
            if (status is >= 300 and <= 399)
                throw new VaisalaContractException($"{where}: HTTP {status} redirect; redirects are never followed because the credential header would be forwarded", status);

            if (status == 400)
                throw new VaisalaRequestException(400, $"{where}: the vendor rejected the request as malformed (HTTP 400){tail}");

            if (status == 404)
                throw new VaisalaRequestException(404, $"{where}: HTTP 404, the project or source is unknown to the vendor (renamed, removed, or a case change){tail}");

            if (VaisalaHttpPolicy.IsRetryableStatus(response.StatusCode))
                throw new VaisalaRequestException(status, $"{where}: HTTP {status} after {_settings.RetryCount} retr(ies){tail}");

            throw new VaisalaRequestException(status, $"{where}: unexpected HTTP {status}{tail}");
        }
    }

    private void AddCredential(HttpRequestMessage request)
    {
        switch (_settings)
        {
            case Vaisala3TierSettings basic when _descriptor.Auth == VaisalaAuthKind.Basic:
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic.BasicParameter());
                break;
            case VaisalaXweatherSettings token when _descriptor.Auth == VaisalaAuthKind.ApiToken:
                request.Headers.TryAddWithoutValidation(TokenHeader, token.ApiToken);
                break;
            default:
                throw new InvalidOperationException(
                    $"{_descriptor.LoaderId}: settings type {_settings.GetType().Name} does not carry the {_descriptor.Auth} credential");
        }
    }

    /// <summary>
    /// Trips the run guard (so every later request is refused unsent with <see cref="VaisalaRunHaltedException"/>)
    /// and fails THIS request with its own message. Neither text carries a credential or the response body.
    /// </summary>
    [DoesNotReturn]
    private void Reject(int status, string host, string where)
    {
        var check = $"check core.Param({_descriptor.LoaderId}, {_settings.CredentialParamNames})";
        _guard.Trip($"{_descriptor.LoaderId}: the vendor refused the credentials (HTTP {status}); {check}");
        throw new VaisalaCredentialRejectedException(status, $"{where}: HTTP {status} from {host}: credential rejected; run halted ({check})");
    }

    private string Clean(string? text) => VaisalaRedaction.Clean(text, _settings.SecretValues());

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return string.Empty; }
    }

    /// <summary>
    /// The vendor's own refusal text (API doc §4, §8): 3TIER <c>{"message":…}</c>, Xweather
    /// <c>{"errors":[{"message":…}]}</c> or <c>{"message","title"}</c>; a non-JSON body as text. Always
    /// redacted (configured secrets literally, then <c>ErrorTextRedactor</c>) and ≤ 300 chars.
    /// </summary>
    internal string Excerpt(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    return Clean(m.GetString()?.Trim());
                if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                {
                    var messages = errors.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var em) && em.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetProperty("message").GetString()!.Trim())
                        .ToList();
                    if (messages.Count > 0) return Clean(string.Join("; ", messages));
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: fall through to the plain-text excerpt.
        }
        return Clean(body.Trim());
    }
}
