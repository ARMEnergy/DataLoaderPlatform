using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DataLoader.ERCOT;

/// <summary>The bearer token for api.ercot.com (design §4.1).</summary>
internal interface IErcotTokenProvider
{
    /// <summary>The cached token, minting one when there is none or it is within 5 minutes of <c>exp</c>.</summary>
    Task<string> GetTokenAsync(CancellationToken ct);

    /// <summary>
    /// Re-mints only if the cached token still equals <paramref name="staleToken"/> (single flight: of two
    /// units that hit 401 together, the second reuses the first's fresh token).
    /// </summary>
    Task<string> RefreshAsync(string staleToken, CancellationToken ct);

    /// <summary>The current token, for redaction only; never logged.</summary>
    string? CurrentToken { get; }
}

/// <summary>
/// ERCOT's Azure AD B2C token (design §4.1, the NUCORE/IIR JWT precedent). A POST with no body to the
/// token URL, whose query string carries the username, password and client id; the <c>id_token</c> of
/// the JSON answer is the bearer token. Cached until <c>exp</c> − 5 min (55 min when the JWT has no
/// <c>exp</c>; the lifetime measured 3,600 s, §13a item 10). One mint at a time (single flight).
///
/// <para>Status matrix: 200 with <c>id_token</c> → cache. 200 without it, 400, 401, 403 → STOP the run
/// (credential refused), no retry. 408 / 429 / 5xx / timeout / connection fault → 3 attempts with
/// backoff, then stop the run.</para>
/// <para>🔒 Neither the URL, its query string, the response body nor the token is ever logged or put in
/// an exception message: every message here is a fixed text plus an HTTP status.</para>
/// </summary>
internal sealed class ErcotTokenProvider : IErcotTokenProvider
{
    public const int Attempts = 3;
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LifetimeWithoutExp = TimeSpan.FromMinutes(55);

    private readonly Func<HttpClient> _client;
    private readonly ErcotSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    public ErcotTokenProvider(Func<HttpClient> client, ErcotSettings settings, TimeProvider time, ILogger logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public string? CurrentToken => Volatile.Read(ref _token);

    /// <summary>Mints performed (tests).</summary>
    public int Mints { get; private set; }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var current = Volatile.Read(ref _token);
        if (current is not null && _time.GetUtcNow() < _expiresAt) return current;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expiresAt) return _token;
            return await MintAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> RefreshAsync(string staleToken, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_token is not null && !string.Equals(_token, staleToken, StringComparison.Ordinal) && _time.GetUtcNow() < _expiresAt)
                return _token;
            return await MintAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> MintAsync(CancellationToken ct)
    {
        var url = _settings.TokenUrl;
        if (string.IsNullOrWhiteSpace(url) || url.Trim().Equals("SEE_DB", StringComparison.OrdinalIgnoreCase))
            throw new ErcotRunStopException(
                "ERCOT: TokenUrl is not resolved (no core.Param(LoaderName='ERCOT', ParamName='TokenUrl') row); no request was sent.");

        string? lastTransient = null;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 1)
                await Task.Delay(ErcotHttp.Backoff(attempt - 1, _settings.RetryDelayMs), _time, ct).ConfigureAwait(false);

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.HttpTimeoutSeconds, 1, 120)));

            HttpResponseMessage response;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                response = await _client().SendAsync(request, attemptCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastTransient = "no answer within the per-attempt timeout";
                _logger.LogWarning("ERCOT token: attempt {Attempt}/{Attempts}: {Reason}", attempt, Attempts, lastTransient);
                continue;
            }
            catch (HttpRequestException ex)
            {
                // 🔒 The exception text can carry the URL; only its type and status are kept.
                lastTransient = $"connection fault ({ex.GetType().Name}{(ex.StatusCode is { } s ? $" {(int)s}" : string.Empty)})";
                _logger.LogWarning("ERCOT token: attempt {Attempt}/{Attempts}: {Reason}", attempt, Attempts, lastTransient);
                continue;
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var token = ReadIdToken(body);
                    if (string.IsNullOrWhiteSpace(token))
                        throw new ErcotRunStopException(
                            "ERCOT token request answered HTTP 200 without an id_token: the credential was refused. " +
                            "Check core.Param ERCOT/TokenUrl against the vendor portal.");

                    var exp = ReadExp(token);
                    var now = _time.GetUtcNow();
                    _expiresAt = exp is { } e ? e - RefreshMargin : now + LifetimeWithoutExp;
                    if (_expiresAt <= now) _expiresAt = now + TimeSpan.FromMinutes(1);
                    Volatile.Write(ref _token, token);
                    Mints++;
                    _logger.LogInformation("ERCOT token: minted; cached until {Until:u}", _expiresAt);
                    return token;
                }

                if (status is 400 or 401 or 403)
                    throw new ErcotRunStopException(
                        $"ERCOT token request refused (HTTP {status}): credential problem. Check core.Param ERCOT/TokenUrl " +
                        "against the vendor portal; rotate there, then update the row (never in chat).");

                if (status is 408 or 429 || status >= 500)
                {
                    lastTransient = $"HTTP {status}";
                    _logger.LogWarning("ERCOT token: attempt {Attempt}/{Attempts}: {Reason}", attempt, Attempts, lastTransient);
                    continue;
                }

                throw new ErcotRunStopException($"ERCOT token request answered HTTP {status}; the run stops.");
            }
        }

        throw new ErcotRunStopException($"ERCOT token request failed {Attempts} times (last: {lastTransient}); the run stops.");
    }

    /// <summary>The <c>id_token</c> of the B2C answer, or null. The body is never quoted.</summary>
    internal static string? ReadIdToken(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("id_token", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The JWT payload's <c>exp</c> (seconds since the epoch), or null. Reads that one claim only.</summary>
    internal static DateTimeOffset? ReadExp(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            return doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>
/// Stamps <c>Authorization: Bearer</c> and the subscription-key header on the request; the retry policy
/// re-sends the stamped message on each attempt. It is the OUTERMOST handler of the api chain: the token
/// mint (up to 3 attempts of its own) runs outside the per-attempt timeout and the circuit's slow-failure
/// clock, so a hung B2C host stops the run (§4.1) instead of looking like an api.ercot.com outage. On a
/// 401 it refreshes the token ONCE and resends through the whole chain (retry, pacing, meter, circuit); a
/// second 401 STOPS the run (§4.2). 401 is not in the retry predicate, so this handler owns it.
/// 🔒 Neither value is ever logged; redirects are not followed, so the headers can only go to api.ercot.com.
/// </summary>
internal sealed class ErcotAuthHandler : DelegatingHandler
{
    private readonly IErcotTokenProvider _tokens;
    private readonly ErcotSettings _settings;

    public ErcotAuthHandler(IErcotTokenProvider tokens, ErcotSettings settings)
    {
        _tokens = tokens;
        _settings = settings;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = _settings.SubscriptionKey;
        if (string.IsNullOrWhiteSpace(key) || key.Trim().Equals("SEE_DB", StringComparison.OrdinalIgnoreCase))
            throw new ErcotRunStopException(
                "ERCOT: SubscriptionKey is not resolved (no core.Param(LoaderName='ERCOT', ParamName='SubscriptionKey') row); no request was sent.");

        var token = await _tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        Stamp(request, token, key);

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        response.Dispose();
        var fresh = await _tokens.RefreshAsync(token, cancellationToken).ConfigureAwait(false);
        Stamp(request, fresh, key);

        var second = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (second.StatusCode != HttpStatusCode.Unauthorized)
            return second;

        second.Dispose();
        throw new ErcotRunStopException(
            "api.ercot.com answered HTTP 401 again after a token refresh: the token or the subscription key is refused. " +
            "Check core.Param ERCOT/TokenUrl and ERCOT/SubscriptionKey against the vendor portal.");
    }

    private void Stamp(HttpRequestMessage request, string token, string key)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Remove(_settings.SubscriptionKeyHeader);
        request.Headers.TryAddWithoutValidation(_settings.SubscriptionKeyHeader, key);
    }
}
