using System.Net;
using DataLoader.Core.Notifications;
using DataLoader.Core.Resilience;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Timeout;

namespace DataLoader.Hyperion;

/// <summary>The retry/timeout policy and the redaction for every Hyperion request.</summary>
internal static class HyperionHttp
{
    /// <summary>
    /// Per-attempt timeout INSIDE a retry (<see cref="PerAttemptHttpTimeout.Wrap"/>), with the
    /// client's own <c>Timeout</c> left infinite by the module — the EIA lesson.
    /// Retried: transport errors, timeouts, 408, 429 and 5xx. Never: 401 (bad key — the run
    /// stops), 400/403/404 (deterministic). Each retry also waits on the loader-wide throttle.
    /// </summary>
    public static IAsyncPolicy<HttpResponseMessage> Build(
        int retryCount, int retryDelayMs, int attemptTimeoutSeconds, ILogger logger, string? accessKey = null,
        HyperionRequestThrottle? throttle = null)
    {
        var retry = Policy<HttpResponseMessage>
            .Handle<HttpRequestException>()
            .Or<TimeoutRejectedException>()
            .Or<TaskCanceledException>(ex => ex.InnerException is TimeoutException)
            .OrResult(r => IsTransientStatus(r.StatusCode))
            .WaitAndRetryAsync(
                Math.Max(0, retryCount),
                attempt => Backoff(attempt, retryDelayMs),
                onRetryAsync: async (outcome, delay, attempt, _) =>
                {
                    var reason = outcome.Exception is not null
                        ? Redact(outcome.Exception.GetType().Name + ": " + outcome.Exception.Message, accessKey)
                        : $"HTTP {(int)outcome.Result.StatusCode}";
                    logger.LogWarning("Hyperion: retry {Attempt} in {Delay}ms after {Reason}",
                        attempt, delay.TotalMilliseconds, reason);
                    if (throttle is not null)
                        await throttle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                });

        return PerAttemptHttpTimeout.Wrap(retry, attemptTimeoutSeconds);
    }

    /// <summary>Exponential backoff: <c>retryDelayMs × 2^(attempt−1)</c>.</summary>
    public static TimeSpan Backoff(int attempt, int retryDelayMs) =>
        TimeSpan.FromMilliseconds(Math.Max(0, retryDelayMs) * Math.Pow(2, attempt - 1));

    /// <summary>
    /// Worst-case wall time of fetching ONE page, every retry included: the Polly layer up to
    /// headers, then the reader's page-level loop that re-runs the request plus a body read
    /// bounded by <c>HttpTimeoutSeconds</c>, up to <c>RetryCount</c> more times.
    /// </summary>
    public static double WorstCaseSeconds(HyperionSettings s)
    {
        var retries = Math.Max(0, s.RetryCount);
        var spacing = Math.Max(0, s.RequestDelayMs) / 1000d;

        var headers = PerAttemptHttpTimeout.WorstCaseSeconds(
            s.RetryCount, s.HttpTimeoutSeconds, a => Backoff(a, s.RetryDelayMs)) + retries * spacing;
        var perPageAttempt = headers + Math.Max(1, s.HttpTimeoutSeconds) + spacing;

        var pageBackoff = 0d;
        for (var a = 1; a <= retries; a++) pageBackoff += Backoff(a, s.RetryDelayMs).TotalSeconds;

        return (retries + 1) * perPageAttempt + pageBackoff;
    }

    /// <summary>408, 429 and every 5xx.</summary>
    public static bool IsTransientStatus(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    /// <summary>
    /// Strips secrets from text before it reaches a log or <c>core.LoadLog</c>: the platform's
    /// <see cref="ErrorTextRedactor"/> rules plus a literal replacement of the configured key.
    /// </summary>
    public static string Redact(string? text, string? accessKey)
    {
        var result = ErrorTextRedactor.Redact(text);
        if (!string.IsNullOrEmpty(accessKey) && accessKey.Length >= 4 &&
            !string.Equals(accessKey, "SEE_DB", StringComparison.Ordinal))
            result = result.Replace(accessKey, "***REDACTED***", StringComparison.Ordinal);
        return result;
    }
}

/// <summary>
/// Spaces request STARTS at least <c>RequestDelayMs</c> apart across the whole loader. The
/// legacy loader slept 100 ms between pages and the vendor's limits are undocumented.
/// </summary>
internal sealed class HyperionRequestThrottle
{
    private readonly TimeSpan _spacing;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset? _last;

    public HyperionRequestThrottle(int delayMs, TimeProvider clock)
    {
        _spacing = TimeSpan.FromMilliseconds(Math.Max(0, delayMs));
        _clock = clock;
    }

    public async Task WaitAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_last is not null && _spacing > TimeSpan.Zero)
            {
                var wait = _last.Value + _spacing - _clock.GetUtcNow();
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, _clock, ct).ConfigureAwait(false);
            }

            _last = _clock.GetUtcNow();
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// Stops the WHOLE run once the vendor refuses the access key (HTTP 401). Every endpoint shares
/// the key, so every later request would be refused too; carrying on would only turn each
/// remaining unit into a failed <c>core.LoadLog</c> row. The reader trips it and throws; the
/// module runs each pipeline under <see cref="Token"/>, so remaining units are never started
/// and resume on the next run.
/// </summary>
internal sealed class HyperionRunGuard : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private string? _reason;

    public CancellationToken Token => _cts.Token;
    public bool IsTripped => _reason is not null;
    public string? Reason => _reason;

    /// <summary>Records the first (already redacted) reason and cancels <see cref="Token"/>.</summary>
    public void Trip(string reason)
    {
        if (Interlocked.CompareExchange(ref _reason, reason, null) is null)
            _cts.Cancel();
    }

    public void Dispose() => _cts.Dispose();
}
