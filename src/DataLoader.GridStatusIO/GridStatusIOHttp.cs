using System.Net;
using DataLoader.Core.Notifications;
using DataLoader.Core.Resilience;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Timeout;

namespace DataLoader.GridStatusIO;

/// <summary>The retry/timeout policy and the redaction for every GridStatus request.</summary>
internal static class GridStatusIOHttp
{
    /// <summary>
    /// Per-attempt timeout INSIDE a retry (<see cref="PerAttemptHttpTimeout.Wrap"/>), with the
    /// client's own <c>Timeout</c> left infinite by the module — the EIA lesson.
    ///
    /// <para>
    /// ⚠ <b>400 is never retried.</b> GridStatus answers an INVALID API key with HTTP 400
    /// (<c>{"detail":"Invalid API key."}</c>), not 401, and a bad parameter with 400 too; both
    /// are deterministic. 401/403/404 likewise. Only 408, 5xx and timeouts retry.
    /// </para>
    /// <para>
    /// ⚠ <b>429 is never retried either.</b> The vendor's limit is 1,200 requests per HOUR per
    /// key; a 2/4/8-second backoff cannot outlast it, and each retry spends more of a key the
    /// legacy loader shares (2026-11-19: up to 4 requests per failed unit). The reader turns a
    /// 429 into a run stop instead (<see cref="GridStatusIOQuotaGuard"/>).
    /// </para>
    /// <para>
    /// Every retry also waits on the loader-wide <paramref name="throttle"/>, so a retry is
    /// spaced like any other request and counts against the same hourly budget.
    /// </para>
    /// </summary>
    public static IAsyncPolicy<HttpResponseMessage> Build(
        int retryCount, int retryDelayMs, int attemptTimeoutSeconds, ILogger logger, string? apiKey = null,
        GridStatusIORequestThrottle? throttle = null)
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
                        // Redact (not bare ErrorTextRedactor): it also strips the literal key,
                        // which the generic rules cannot recognise without a "name=" prefix.
                        ? Redact(outcome.Exception.GetType().Name + ": " + outcome.Exception.Message, apiKey)
                        : $"HTTP {(int)outcome.Result.StatusCode}";
                    logger.LogWarning("GridStatusIO: retry {Attempt} in {Delay}ms after {Reason}",
                        attempt, delay.TotalMilliseconds, reason);

                    // Polly sleeps AFTER this returns, so the retry starts no sooner than both the
                    // throttle slot and the backoff.
                    if (throttle is not null)
                        await throttle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                });

        return PerAttemptHttpTimeout.Wrap(retry, attemptTimeoutSeconds);
    }

    /// <summary>Exponential backoff: <c>retryDelayMs × 2^(attempt−1)</c>.</summary>
    public static TimeSpan Backoff(int attempt, int retryDelayMs) =>
        TimeSpan.FromMilliseconds(Math.Max(0, retryDelayMs) * Math.Pow(2, attempt - 1));

    /// <summary>
    /// Worst-case wall time of fetching ONE page, every retry included. Two nested layers:
    /// the Polly policy retries the request up to headers
    /// (<c>(RetryCount+1) × HttpTimeoutSeconds + backoff</c>); the reader's page-level loop then
    /// re-runs that whole request plus a body read bounded by <c>HttpTimeoutSeconds</c> up to
    /// <c>RetryCount</c> more times, with the same backoff and the request throttle in front of
    /// each attempt.
    /// </summary>
    public static double WorstCaseSeconds(GridStatusIOSettings s)
    {
        var retries = Math.Max(0, s.RetryCount);
        var spacing = Math.Max(0, s.RequestDelayMs) / 1000d;

        // Each Polly retry also waits for a throttle slot before its backoff.
        var headers = PerAttemptHttpTimeout.WorstCaseSeconds(
            s.RetryCount, s.HttpTimeoutSeconds, a => Backoff(a, s.RetryDelayMs)) + retries * spacing;
        var perPageAttempt = headers + Math.Max(1, s.HttpTimeoutSeconds) + spacing;

        var pageBackoff = 0d;
        for (var a = 1; a <= retries; a++) pageBackoff += Backoff(a, s.RetryDelayMs).TotalSeconds;

        return (retries + 1) * perPageAttempt + pageBackoff;
    }

    /// <summary>408 and every 5xx. NOT 429: an hourly rate limit stops the run instead.</summary>
    public static bool IsTransientStatus(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout || (int)status >= 500;

    /// <summary>
    /// Strips secrets from text before it reaches a log or <c>core.LoadLog</c>: the platform's
    /// <see cref="ErrorTextRedactor"/> rules, plus a literal replacement of the configured key
    /// itself — the one string that must never leak, whatever shape it arrives in.
    /// </summary>
    public static string Redact(string? text, string? apiKey)
    {
        var result = ErrorTextRedactor.Redact(text);
        if (!string.IsNullOrEmpty(apiKey) && apiKey.Length >= 4 &&
            !string.Equals(apiKey, "SEE_DB", StringComparison.Ordinal))
            result = result.Replace(apiKey, "***REDACTED***", StringComparison.Ordinal);
        return result;
    }
}
