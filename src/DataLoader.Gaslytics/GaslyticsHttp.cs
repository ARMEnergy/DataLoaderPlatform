using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using DataLoader.Core.Notifications;
using DataLoader.Core.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Timeout;

namespace DataLoader.Gaslytics;

/// <summary>A unit failed for a reason the vendor's answer made plain; fails that unit only.</summary>
internal class GaslyticsUnitException : Exception
{
    public GaslyticsUnitException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>The answer refused the ENDPOINT (404 path, entitlement 403): stop this endpoint's remaining units.</summary>
internal sealed class GaslyticsEndpointStopException : GaslyticsUnitException
{
    public GaslyticsEndpointStopException(string message) : base(message) { }
}

/// <summary>
/// The answer refused the KEY (401, a non-entitlement 403, a quota 429, our own ledger cap): stop
/// the WHOLE run. One credential serves every endpoint, so every later request would be refused
/// too, and carrying on burns a quota the legacy loader shares (resume-key skill, check 4a).
/// </summary>
internal sealed class GaslyticsRunStopException : GaslyticsUnitException
{
    public GaslyticsRunStopException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Retry/timeout policy, status classification and redaction for every Gaslytics request
/// (design §3).
/// </summary>
internal static class GaslyticsHttp
{
    public const string RemainingDayHeader = "x-ratelimit-remaining-day";
    public const string RateLimitResetHeader = "ratelimit-reset";

    /// <summary>
    /// Per-attempt timeout INSIDE a retry (<see cref="PerAttemptHttpTimeout.Wrap"/>); the client's
    /// own <c>Timeout</c> is infinite (the EIA lesson).
    ///
    /// <para>Retried: 408, 500, 502, 503, 504, a per-attempt timeout, a connection fault, and a
    /// 429 that is NOT the daily quota (<c>x-ratelimit-remaining-day</c> absent or &gt; 0). A 429
    /// waits <c>Retry-After</c>, else <c>ratelimit-reset</c>, else 1 s; everything else backs off
    /// <c>RetryDelayMs × 2^(n−1)</c>. Each attempt passes the budget handler, so each RESERVES a
    /// request.</para>
    /// <para>Never retried: 3xx (not followed), 401, 403, 404, 422 (deterministic), a quota 429.</para>
    /// </summary>
    public static IAsyncPolicy<HttpResponseMessage> Build(
        int retryCount, int retryDelayMs, int attemptTimeoutSeconds, ILogger logger, Func<string?> credential)
    {
        var retry = Policy<HttpResponseMessage>
            .Handle<HttpRequestException>()
            .Or<TimeoutRejectedException>()
            .Or<TaskCanceledException>(ex => ex.InnerException is TimeoutException)
            .OrResult(IsRetryable)
            .WaitAndRetryAsync(
                Math.Max(0, retryCount),
                (attempt, outcome, _) => Delay(attempt, retryDelayMs, outcome.Result),
                (outcome, delay, attempt, _) =>
                {
                    var reason = outcome.Exception is TimeoutRejectedException
                        ? $"no response within {attemptTimeoutSeconds}s (per-attempt budget)"
                        : outcome.Exception is not null
                            ? Redact(outcome.Exception.GetType().Name + ": " + outcome.Exception.Message, credential())
                            : $"HTTP {(int)outcome.Result.StatusCode}";
                    logger.LogWarning("Gaslytics: retry {Attempt} in {Delay}ms after {Reason}",
                        attempt, delay.TotalMilliseconds, reason);
                    return Task.CompletedTask;
                });

        return PerAttemptHttpTimeout.Wrap(retry, attemptTimeoutSeconds);
    }

    /// <summary>Which responses the policy retries (see <see cref="Build"/>).</summary>
    public static bool IsRetryable(HttpResponseMessage response) =>
        response.StatusCode switch
        {
            HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout => true,
            HttpStatusCode.TooManyRequests => !IsDailyQuota(response),
            _ => false
        };

    /// <summary>A 429 whose <c>x-ratelimit-remaining-day</c> reads 0: the daily quota, not the per-second limit.</summary>
    public static bool IsDailyQuota(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.TooManyRequests &&
        HeaderInt(response, RemainingDayHeader) is 0;

    /// <summary>The wait before retry <paramref name="attempt"/>.</summary>
    public static TimeSpan Delay(int attempt, int retryDelayMs, HttpResponseMessage? response)
    {
        if (response?.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = response.Headers.RetryAfter;
            if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero) return Cap(delta);
            if (retryAfter?.Date is { } when)
            {
                var wait = when - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero) return Cap(wait);
            }

            var reset = HeaderInt(response, RateLimitResetHeader);
            if (reset is > 0) return Cap(TimeSpan.FromSeconds(reset.Value));
            return TimeSpan.FromSeconds(1);
        }

        return Backoff(attempt, retryDelayMs);
    }

    /// <summary>Exponential backoff: <c>retryDelayMs × 2^(attempt−1)</c>.</summary>
    public static TimeSpan Backoff(int attempt, int retryDelayMs) =>
        TimeSpan.FromMilliseconds(Math.Max(0, retryDelayMs) * Math.Pow(2, Math.Max(0, attempt - 1)));

    /// <summary>A vendor-supplied wait is honoured up to a minute; longer is not a per-second limit.</summary>
    private static TimeSpan Cap(TimeSpan wait) => wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait;

    /// <summary>
    /// Worst-case wall time of ONE logical request, every retry included:
    /// <c>(RetryCount+1) × HttpTimeoutSeconds</c> + backoff (≈ 395 s with the shipped 3/90/5000).
    /// A test compares it with <c>WorkUnitTimeoutSeconds</c> (the EIA lesson).
    /// </summary>
    public static double WorstCaseSeconds(GaslyticsSettings s) =>
        PerAttemptHttpTimeout.WorstCaseSeconds(s.RetryCount, s.HttpTimeoutSeconds, a => Backoff(a, s.RetryDelayMs));

    private static int? HeaderInt(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) &&
        int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n
            : null;

    /// <summary>
    /// Strips secrets from text before it reaches a log, <c>core.LoadLog</c> or an email: the
    /// platform's <see cref="ErrorTextRedactor"/> rules, plus a literal replacement of the configured
    /// credential, its password half and its Base64 form (the <c>Authorization</c> header value).
    /// The vendor's 422 body does not echo the credential (§12a item 22); this runs anyway.
    /// </summary>
    public static string Redact(string? text, string? credential)
    {
        var result = ErrorTextRedactor.Redact(text);
        if (string.IsNullOrEmpty(credential) || credential.Equals("SEE_DB", StringComparison.OrdinalIgnoreCase))
            return result;

        foreach (var secret in SecretForms(credential))
            if (secret.Length >= 4)
                result = result.Replace(secret, "***REDACTED***", StringComparison.Ordinal);
        return result;
    }

    private static IEnumerable<string> SecretForms(string credential)
    {
        yield return credential;
        yield return BasicHeaderValue(credential);
        var colon = credential.IndexOf(':');
        if (colon >= 0 && colon < credential.Length - 1)
            yield return credential[(colon + 1)..];
    }

    /// <summary>Base64 of the UTF-8 <c>user:password</c>, as the legacy loader sends it (API §2.1).</summary>
    public static string BasicHeaderValue(string credential) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(credential));
}

/// <summary>
/// Stamps <c>Authorization: Basic base64(user:password)</c> on every send (each retry included).
/// 🔒 The value is never logged; the client has <c>RemoveAllLoggers()</c>, and redirects are not
/// followed, so the header can only ever go to the configured host.
/// </summary>
internal sealed class GaslyticsBasicAuthHandler : DelegatingHandler
{
    private readonly IOptions<GaslyticsSettings> _settings;
    private string? _source;
    private string? _header;

    public GaslyticsBasicAuthHandler(IOptions<GaslyticsSettings> settings) => _settings = settings;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var credential = _settings.Value.BasicCredential;
        if (string.IsNullOrWhiteSpace(credential) || credential.Equals("SEE_DB", StringComparison.OrdinalIgnoreCase))
            throw new GaslyticsRunStopException(
                "Gaslytics: BasicCredential is not resolved (no core.Param(LoaderName='Gaslytics', " +
                "ParamName='BasicCredential') row); no request was sent.");

        if (!ReferenceEquals(credential, _source))
        {
            _header = GaslyticsHttp.BasicHeaderValue(credential);
            _source = credential;
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _header);
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// Reads the whole response body INSIDE the retry policy's attempt, just inside the per-attempt
/// timeout. Without it the body would be buffered by <c>HttpClient</c> after the handler chain
/// returned, i.e. outside the policy: the per-attempt timeout would cover the headers only (a
/// stalled ~13 MB page would hang until <c>WorkUnitTimeoutSeconds</c>), and a connection reset
/// mid-body would never be retried.
///
/// <para>The read observes the attempt's token, so the optimistic per-attempt timeout cancels it
/// (surfacing as <c>TimeoutRejectedException</c>, retried). A dropped stream surfaces as
/// <see cref="HttpRequestException"/> (<c>HttpContent</c> wraps the <c>IOException</c>), also retried.
/// The content stays buffered on the returned response, so later reads cost nothing.</para>
/// </summary>
internal sealed class GaslyticsBufferingHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        try
        {
            // ReadAsByteArrayAsync(token) buffers the content in place, honouring the token.
            await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Process-wide pace limiter: request STARTS at least <c>1 / MaxRequestsPerSecond</c> apart across
/// every endpoint (the vendor allows 10/s per credential, shared with the legacy loader). A
/// singleton, so pacing survives handler rotation.
/// </summary>
internal sealed class GaslyticsRateLimiter
{
    private readonly double _minIntervalMs;
    private readonly object _gate = new();
    private DateTime _nextAvailableUtc = DateTime.MinValue;

    public GaslyticsRateLimiter(int maxRequestsPerSecond) =>
        _minIntervalMs = maxRequestsPerSecond > 0 ? 1000.0 / maxRequestsPerSecond : 0;

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (_minIntervalMs <= 0) return;

        TimeSpan delay;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var slot = _nextAvailableUtc > now ? _nextAvailableUtc : now;
            _nextAvailableUtc = slot.AddMilliseconds(_minIntervalMs);
            delay = slot - now;
        }

        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Paces every send (retries included) through the shared <see cref="GaslyticsRateLimiter"/>.</summary>
internal sealed class GaslyticsRateLimitingHandler : DelegatingHandler
{
    private readonly GaslyticsRateLimiter _limiter;

    public GaslyticsRateLimitingHandler(GaslyticsRateLimiter limiter) => _limiter = limiter;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
