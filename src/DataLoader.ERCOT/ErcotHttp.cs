using System.Net;
using DataLoader.Core.Notifications;
using DataLoader.Core.Resilience;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Timeout;

namespace DataLoader.ERCOT;

/// <summary>A unit failed for a reason the vendor's answer (or the data) made plain; fails that unit only.</summary>
internal class ErcotUnitException : Exception
{
    public ErcotUnitException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>The answer refused the REPORT (a 404 path, a fuel-mix 403/429): its remaining units do not start.</summary>
internal sealed class ErcotReportStopException : ErcotUnitException
{
    public ErcotReportStopException(string message) : base(message) { }
}

/// <summary>
/// The answer refused the KEY (token refused, 401 after a refresh, 403, more than <c>Max429PerRun</c>
/// 429s): stop the WHOLE run (skill check 4a). One key serves every API report.
/// </summary>
internal sealed class ErcotRunStopException : ErcotUnitException
{
    public ErcotRunStopException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>The <c>api.ercot.com</c> circuit is open for this run (§4.2): no request was (re)sent.</summary>
internal sealed class ErcotCircuitOpenException : ErcotUnitException
{
    public ErcotCircuitOpenException(string message) : base(message) { }
}

/// <summary>MIS answered maintenance (HTML / 503): the report is skipped this run with a warning (§4.4).</summary>
internal sealed class ErcotMisUnavailableException : Exception
{
    public ErcotMisUnavailableException(string message) : base(message) { }
}

/// <summary>A run stop (§4): once tripped, no unit starts and units in flight are cancelled.</summary>
internal sealed class ErcotRunGuard : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private string? _reason;

    public CancellationToken Token => _cts.Token;
    public bool IsTripped => _reason is not null;
    public string? Reason => _reason;

    public void Trip(string reason)
    {
        if (Interlocked.CompareExchange(ref _reason, reason, null) is null)
            _cts.Cancel();
    }

    public void Dispose() => _cts.Dispose();
}

/// <summary>How one api.ercot.com attempt moves the circuit breaker's streak (design §4.2).</summary>
internal enum CircuitOutcome
{
    /// <summary>A 5xx or 499 at least SlowFailureSeconds after sending, or a per-attempt timeout: counts.</summary>
    Slow,

    /// <summary>A fast 5xx/499, or a fast connection fault: an ordinary transient; neither counts nor resets.</summary>
    Neutral,

    /// <summary>Any non-5xx answer (a success, a 4xx, a 429): the gateway is answering; resets the streak.</summary>
    Reset
}

/// <summary>
/// The <c>api.ercot.com</c> circuit breaker, per run (design §4.2). An outage answers slowly (500 after
/// ~134 s; 499/504 after ~240 s), so TWO CONSECUTIVE SLOW FAILURES trip it for the rest of the run. A
/// slow failure is a 5xx or 499 arriving at least <c>SlowFailureSeconds</c> after sending, or a
/// per-attempt timeout. A fast 5xx is NEUTRAL: it neither counts nor resets the streak, so a degraded
/// gateway mixing fast 503s with 240 s 504s still trips it. Only a non-5xx answer resets the streak.
/// The token mint is outside the attempt (the auth handler is outermost), so a hung B2C host is a token
/// failure (run stop), never a slow failure here. Once open, in-flight API attempts are cancelled, no API
/// retry is made and no further API unit starts; MIS and the dashboard carry on.
/// </summary>
internal sealed class ErcotApiCircuit : IDisposable
{
    public const int SlowFailuresToTrip = 2;

    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private int _consecutiveSlow;
    private string? _reason;

    public ErcotApiCircuit(int slowFailureSeconds) => SlowFailure = TimeSpan.FromSeconds(Math.Max(1, slowFailureSeconds));

    public TimeSpan SlowFailure { get; }
    public CancellationToken Token => _cts.Token;
    public bool IsOpen => Volatile.Read(ref _reason) is not null;
    public string? Reason => Volatile.Read(ref _reason);
    public int ConsecutiveSlowFailures { get { lock (_gate) return _consecutiveSlow; } }

    /// <summary>True for a 5xx or 499 (the gateway's own cut).</summary>
    public static bool IsServerFailure(HttpStatusCode status) => (int)status is >= 500 and <= 599 or 499;

    /// <summary>The outcome of an answer that took <paramref name="took"/>.</summary>
    public CircuitOutcome Classify(HttpStatusCode status, TimeSpan took) =>
        IsServerFailure(status) ? took >= SlowFailure ? CircuitOutcome.Slow : CircuitOutcome.Neutral : CircuitOutcome.Reset;

    /// <summary>Records one attempt's outcome; returns true if this outcome opened the circuit.</summary>
    public bool Record(CircuitOutcome outcome, string what)
    {
        lock (_gate)
        {
            if (_reason is not null) return false;
            switch (outcome)
            {
                case CircuitOutcome.Neutral:
                    return false;
                case CircuitOutcome.Reset:
                    _consecutiveSlow = 0;
                    return false;
            }

            _consecutiveSlow++;
            if (_consecutiveSlow < SlowFailuresToTrip) return false;
            _reason = $"api.ercot.com answered {SlowFailuresToTrip} consecutive slow failures (last: {what}); " +
                      "the API reports are deferred to the next run";
        }

        _cts.Cancel();
        return true;
    }

    public void Dispose() => _cts.Dispose();
}

/// <summary>Per-run request counters (429 budget, requests sent).</summary>
internal sealed class ErcotRequestMeter
{
    private int _api, _api429, _mis, _dashboard;

    public int ApiRequests => Volatile.Read(ref _api);
    public int Api429 => Volatile.Read(ref _api429);
    public int MisRequests => Volatile.Read(ref _mis);
    public int DashboardRequests => Volatile.Read(ref _dashboard);

    public void Api() => Interlocked.Increment(ref _api);
    public int Count429() => Interlocked.Increment(ref _api429);
    public void Mis() => Interlocked.Increment(ref _mis);
    public void Dashboard() => Interlocked.Increment(ref _dashboard);
}

/// <summary>
/// Process-wide pace limiter (the ICE precedent): request STARTS at least <c>60 / RequestsPerMinute</c>
/// seconds apart, retries included. A 429 pauses it (the SHARED limiter, §4.2) until <c>Retry-After</c>.
/// </summary>
internal sealed class ErcotRateLimiter
{
    private readonly TimeSpan _interval;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private DateTimeOffset _next = DateTimeOffset.MinValue;

    public ErcotRateLimiter(double requestsPerMinute, TimeProvider? time = null)
    {
        _interval = requestsPerMinute > 0 ? TimeSpan.FromMilliseconds(60_000d / requestsPerMinute) : TimeSpan.Zero;
        _time = time ?? TimeProvider.System;
    }

    public TimeSpan Interval => _interval;

    public static ErcotRateLimiter FromIntervalMs(int ms, TimeProvider? time = null) =>
        new(ms > 0 ? 60_000d / ms : 0, time);

    public async Task WaitAsync(CancellationToken ct)
    {
        TimeSpan delay;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var slot = _next > now ? _next : now;
            _next = slot + _interval;
            delay = slot - now;
        }

        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, _time, ct).ConfigureAwait(false);
    }

    /// <summary>No request starts before <paramref name="wait"/> from now (a 429's <c>Retry-After</c>).</summary>
    public void Pause(TimeSpan wait)
    {
        lock (_gate)
        {
            var until = _time.GetUtcNow() + wait;
            if (until > _next) _next = until;
        }
    }
}

/// <summary>Paces every send (retries included) through a shared <see cref="ErcotRateLimiter"/>.</summary>
internal sealed class ErcotPacingHandler : DelegatingHandler
{
    private readonly ErcotRateLimiter _limiter;

    public ErcotPacingHandler(ErcotRateLimiter limiter) => _limiter = limiter;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Reads the whole response body INSIDE the retry policy's attempt (the Gaslytics precedent), so the
/// per-attempt timeout covers the ~22 MB DAM LMP body and a stream dropped mid-body is retried. The
/// content stays buffered on the response.
/// </summary>
internal sealed class ErcotBufferingHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        try
        {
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
/// One API attempt as the circuit breaker and the 429 budget see it (§4.2). Sits inside the retry and
/// the pacing, outside the body buffering, so the time measured is send → whole body (never the token
/// mint, which the outermost auth handler performs before the retry policy starts). Refuses to send
/// once the circuit is open, and links the circuit's token so an attempt in flight is cancelled the
/// moment the circuit opens.
/// </summary>
internal sealed class ErcotApiAttemptHandler : DelegatingHandler
{
    private readonly ErcotApiCircuit _circuit;
    private readonly ErcotRunGuard _guard;
    private readonly ErcotRequestMeter _meter;
    private readonly ErcotRateLimiter _limiter;
    private readonly ErcotSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    public ErcotApiAttemptHandler(
        ErcotApiCircuit circuit, ErcotRunGuard guard, ErcotRequestMeter meter, ErcotRateLimiter limiter,
        ErcotSettings settings, TimeProvider time, ILogger logger)
    {
        _circuit = circuit;
        _guard = guard;
        _meter = meter;
        _limiter = limiter;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (_circuit.IsOpen)
            throw new ErcotCircuitOpenException($"api.ercot.com circuit is open: {_circuit.Reason}");
        if (_guard.IsTripped)
            throw new ErcotRunStopException($"Run stopped: {_guard.Reason}");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _circuit.Token);
        var started = _time.GetTimestamp();
        _meter.Api();

        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_circuit.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ErcotCircuitOpenException($"api.ercot.com circuit opened while this request was in flight: {_circuit.Reason}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !_guard.IsTripped)
        {
            // The per-attempt timeout (or the run) cancelled it. A per-attempt timeout is a slow failure; an
            // early cancellation is neutral.
            var elapsed = _time.GetElapsedTime(started);
            if (_circuit.Record(elapsed >= _circuit.SlowFailure ? CircuitOutcome.Slow : CircuitOutcome.Neutral,
                    $"no response within {elapsed.TotalSeconds:N0}s"))
                _logger.LogError("ERCOT: {Reason}", _circuit.Reason);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ErcotUnitException)
        {
            // A connection fault (no answer): slow only if it took that long, else neutral.
            var elapsed = _time.GetElapsedTime(started);
            if (_circuit.Record(elapsed >= _circuit.SlowFailure ? CircuitOutcome.Slow : CircuitOutcome.Neutral,
                    $"{ex.GetType().Name} after {elapsed.TotalSeconds:N0}s"))
                _logger.LogError("ERCOT: {Reason}", _circuit.Reason);
            throw;
        }

        var took = _time.GetElapsedTime(started);
        var status = response.StatusCode;
        if (_circuit.Record(_circuit.Classify(status, took), $"HTTP {(int)status} after {took.TotalSeconds:N0}s"))
            _logger.LogError("ERCOT: {Reason}", _circuit.Reason);

        if (status == HttpStatusCode.TooManyRequests)
        {
            var wait = ErcotHttp.RetryAfter(response, _settings.RetryAfterDefaultMs);
            _limiter.Pause(wait);
            var count = _meter.Count429();
            if (_settings.Max429PerRun >= 0 && count > _settings.Max429PerRun)
            {
                var reason = $"{count} HTTP 429 answers this run (Max429PerRun {_settings.Max429PerRun}): something else is " +
                             "spending the ERCOT key, or ERCOT lowered the limit";
                _guard.Trip(reason);
                response.Dispose();
                throw new ErcotRunStopException(reason);
            }
        }

        return response;
    }
}

/// <summary>Retry/timeout policies, status classification, the handler chain and redaction (design §4).</summary>
internal static class ErcotHttp
{
    public const string TokenClientName = "ERCOT.Token";
    public const string ApiClientName = "ERCOT.Api";
    public const string MisClientName = "ERCOT.Mis";
    public const string DashboardClientName = "ERCOT.Dashboard";

    /// <summary>The gateway's own outage answer: 499, empty body, no content type (§13a).</summary>
    public const int ClientClosedRequest = 499;

    /// <summary>
    /// The api.ercot.com retry policy wrapping a per-attempt timeout (<see cref="PerAttemptHttpTimeout.Wrap"/>;
    /// the client's own Timeout is infinite, the EIA lesson). Retried: 408, 429 (waiting
    /// <c>Retry-After</c>, else <c>RetryAfterDefaultMs</c>, plus jitter), 499, 500, 502, 503, 504, a
    /// per-attempt timeout, a connection fault. Never retried once the circuit is open or the run is
    /// stopped, and never: 400, 401, 403, 404 (deterministic).
    /// </summary>
    public static IAsyncPolicy<HttpResponseMessage> BuildApiPolicy(
        ErcotSettings s, ErcotApiCircuit circuit, ErcotRunGuard guard, ILogger logger) =>
        BuildPolicy(s.RetryCount, s.RetryDelayMs, s.RetryAfterDefaultMs, s.HttpTimeoutSeconds, "api.ercot.com", logger,
            () => !circuit.IsOpen && !guard.IsTripped);

    /// <summary>
    /// The MIS / dashboard policy: the same shape, with no circuit (they stayed healthy in the outage).
    /// <paramref name="retry429"/> is false for the dashboard: a 429 stops the fuel-mix pipeline at once (§4.5).
    /// </summary>
    public static IAsyncPolicy<HttpResponseMessage> BuildPlainPolicy(
        ErcotSettings s, string host, ErcotRunGuard guard, ILogger logger, bool retry429 = true, int? retryCount = null,
        int? attemptTimeoutSeconds = null) =>
        BuildPolicy(retryCount ?? s.RetryCount, s.RetryDelayMs, s.RetryAfterDefaultMs, attemptTimeoutSeconds ?? s.HttpTimeoutSeconds, host,
            logger, () => !guard.IsTripped, retry429);

    /// <summary>A MIS doc list gets a short per-attempt budget and one retry (§4.4): lists run serially before every unit.</summary>
    public const int DocListTimeoutSeconds = 60;

    /// <inheritdoc cref="DocListTimeoutSeconds"/>
    public const int DocListRetryCount = 1;

    /// <summary>True for a MIS doc-list request (as opposed to a document download).</summary>
    public static bool IsMisDocList(HttpRequestMessage request) =>
        request.RequestUri?.AbsolutePath.Contains("IceDocListJsonWS", StringComparison.OrdinalIgnoreCase) == true;

    private static IAsyncPolicy<HttpResponseMessage> BuildPolicy(
        int retryCount, int retryDelayMs, int retryAfterDefaultMs, int attemptTimeoutSeconds, string host, ILogger logger,
        Func<bool> mayRetry, bool retry429 = true)
    {
        var retry = Policy<HttpResponseMessage>
            .Handle<HttpRequestException>(_ => mayRetry())
            .Or<TimeoutRejectedException>(_ => mayRetry())
            .Or<TaskCanceledException>(ex => ex.InnerException is TimeoutException && mayRetry())
            .OrResult(r => IsRetryable(r.StatusCode) && (retry429 || r.StatusCode != HttpStatusCode.TooManyRequests) && mayRetry())
            .WaitAndRetryAsync(
                Math.Max(0, retryCount),
                (attempt, outcome, _) => Delay(attempt, retryDelayMs, retryAfterDefaultMs, outcome.Result),
                (outcome, delay, attempt, _) =>
                {
                    var reason = outcome.Exception is TimeoutRejectedException
                        ? $"no response within {attemptTimeoutSeconds}s (per-attempt budget)"
                        : outcome.Exception is not null
                            ? ErrorTextRedactor.Redact($"{outcome.Exception.GetType().Name}: {outcome.Exception.Message}")
                            : $"HTTP {(int)outcome.Result.StatusCode}";
                    logger.LogWarning("ERCOT {Host}: retry {Attempt} in {Delay}ms after {Reason}", host, attempt,
                        (long)delay.TotalMilliseconds, reason);
                    return Task.CompletedTask;
                });

        return PerAttemptHttpTimeout.Wrap(retry, attemptTimeoutSeconds);
    }

    public static bool IsRetryable(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
        || (int)status == ClientClosedRequest;

    /// <summary>The wait before retry <paramref name="attempt"/>: <c>Retry-After</c> for a 429, else exponential backoff.</summary>
    public static TimeSpan Delay(int attempt, int retryDelayMs, int retryAfterDefaultMs, HttpResponseMessage? response)
    {
        if (response?.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var wait = RetryAfter(response, retryAfterDefaultMs);
            // Jitter up to 10% so two units do not re-collide on the same second.
            var jitterMs = (int)Math.Min(500, wait.TotalMilliseconds / 10);
            return wait + TimeSpan.FromMilliseconds(jitterMs > 0 ? Random.Shared.Next(0, jitterMs + 1) : 0);
        }

        return Backoff(attempt, retryDelayMs);
    }

    /// <summary><c>Retry-After</c> (delta or date), else the default; capped at a minute.</summary>
    public static TimeSpan RetryAfter(HttpResponseMessage response, int defaultMs)
    {
        var retryAfter = response.Headers.RetryAfter;
        TimeSpan wait;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero) wait = delta;
        else if (retryAfter?.Date is { } when && when - DateTimeOffset.UtcNow > TimeSpan.Zero) wait = when - DateTimeOffset.UtcNow;
        else wait = TimeSpan.FromMilliseconds(Math.Max(0, defaultMs));
        return wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait;
    }

    /// <summary>Exponential backoff: <c>retryDelayMs × 2^(attempt−1)</c>.</summary>
    public static TimeSpan Backoff(int attempt, int retryDelayMs) =>
        TimeSpan.FromMilliseconds(Math.Max(0, retryDelayMs) * Math.Pow(2, Math.Max(0, attempt - 1)));

    /// <summary>
    /// Worst-case wall time of ONE logical request, every retry included: <c>(RetryCount+1) ×
    /// HttpTimeoutSeconds + backoff</c> (4 × 300 + 35 = 1,235 s shipped).
    /// </summary>
    public static double WorstCaseRequestSeconds(ErcotSettings s) =>
        PerAttemptHttpTimeout.WorstCaseSeconds(s.RetryCount, s.HttpTimeoutSeconds, a => Backoff(a, s.RetryDelayMs));

    /// <summary>The timeout coupling of §11.1: one request's worst case plus the apply's command timeout.</summary>
    public static double WorstCaseUnitSeconds(ErcotSettings s) => WorstCaseRequestSeconds(s) + s.ApplyCommandTimeoutSeconds;

    /// <summary>
    /// The api.ercot.com chain, OUTER to INNER (DI and tests share it). AUTH is outermost, so the token
    /// mint runs outside the per-attempt timeout and the slow-failure clock (a hung B2C host is a token
    /// failure, a run stop, never an api.ercot.com slow failure, §4.1/§4.2), and a 401's single resend goes
    /// back through the retry policy, the pacing, the meter and the circuit. Then: retry/timeout → pacing →
    /// attempt (circuit, 429 budget) → body buffering.
    /// </summary>
    public static IReadOnlyList<Func<ErcotHttpDeps, DelegatingHandler>> ApiHandlers { get; } = new Func<ErcotHttpDeps, DelegatingHandler>[]
    {
        d => new ErcotAuthHandler(d.Tokens, d.Settings),
        d => new PolicyHttpMessageHandler(BuildApiPolicy(d.Settings, d.Circuit, d.Guard, d.Logger)),
        d => new ErcotPacingHandler(d.ApiLimiter),
        d => new ErcotApiAttemptHandler(d.Circuit, d.Guard, d.Meter, d.ApiLimiter, d.Settings, d.Time, d.Logger),
        _ => new ErcotBufferingHandler()
    };

    /// <summary>
    /// The MIS chain, OUTER to INNER: one request at a time (§6: serial, downloads included; retries and
    /// the body inside the gate) → retry/timeout (a doc list: 60 s and one retry; a download: the full
    /// policy) → pacing (<c>MisMinIntervalMs</c>) → buffering.
    /// </summary>
    public static IReadOnlyList<Func<ErcotHttpDeps, DelegatingHandler>> MisHandlers { get; } = new Func<ErcotHttpDeps, DelegatingHandler>[]
    {
        d => new ErcotSerialHandler(d.MisGate),
        d =>
        {
            var list = BuildPlainPolicy(d.Settings, "MIS doc list", d.Guard, d.Logger, retryCount: DocListRetryCount,
                attemptTimeoutSeconds: DocListTimeoutSeconds);
            var download = BuildPlainPolicy(d.Settings, "MIS", d.Guard, d.Logger);
            return new PolicyHttpMessageHandler(request => IsMisDocList(request) ? list : download);
        },
        d => new ErcotPacingHandler(d.MisLimiter),
        _ => new ErcotBufferingHandler()
    };

    /// <summary>The dashboard chain, OUTER to INNER: retry/timeout (never on a 429, §4.5) → buffering.</summary>
    public static IReadOnlyList<Func<ErcotHttpDeps, DelegatingHandler>> DashboardHandlers { get; } = new Func<ErcotHttpDeps, DelegatingHandler>[]
    {
        d => new PolicyHttpMessageHandler(BuildPlainPolicy(d.Settings, "dashboard", d.Guard, d.Logger, retry429: false)),
        _ => new ErcotBufferingHandler()
    };

    /// <summary>Composes a chain over <paramref name="primary"/> (tests; DI adds the same factories in order).</summary>
    public static HttpMessageHandler Compose(
        HttpMessageHandler primary, IReadOnlyList<Func<ErcotHttpDeps, DelegatingHandler>> handlers, ErcotHttpDeps deps)
    {
        var inner = primary;
        for (var i = handlers.Count - 1; i >= 0; i--)
        {
            var h = handlers[i](deps);
            h.InnerHandler = inner;
            inner = h;
        }

        return inner;
    }

    /// <summary>
    /// Strips secrets from text before it reaches a log, <c>core.LoadLog</c> or an email: the platform's
    /// <see cref="ErrorTextRedactor"/> rules (URL query strings, key/token shapes), plus a literal
    /// replacement of the token URL, its query string, the subscription key and the current bearer token.
    /// </summary>
    public static string Redact(string? text, ErcotSettings? settings, string? bearer = null)
    {
        var result = ErrorTextRedactor.Redact(text);
        foreach (var secret in Secrets(settings, bearer))
            if (secret.Length >= 6)
                result = result.Replace(secret, "***REDACTED***", StringComparison.Ordinal);
        return result;
    }

    private static IEnumerable<string> Secrets(ErcotSettings? settings, string? bearer)
    {
        if (!string.IsNullOrEmpty(bearer)) yield return bearer;
        if (settings is null) yield break;
        if (IsReal(settings.TokenUrl))
        {
            yield return settings.TokenUrl;
            var q = settings.TokenUrl.IndexOf('?');
            if (q >= 0 && q < settings.TokenUrl.Length - 1) yield return settings.TokenUrl[(q + 1)..];
        }

        if (IsReal(settings.SubscriptionKey)) yield return settings.SubscriptionKey;
    }

    private static bool IsReal(string? s) => !string.IsNullOrWhiteSpace(s) && !s.Trim().Equals("SEE_DB", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the handler factories need; one instance per run (singletons in DI).</summary>
internal sealed record ErcotHttpDeps(
    ErcotSettings Settings,
    IErcotTokenProvider Tokens,
    ErcotRateLimiter ApiLimiter,
    ErcotRateLimiter MisLimiter,
    ErcotApiCircuit Circuit,
    ErcotRunGuard Guard,
    ErcotRequestMeter Meter,
    TimeProvider Time,
    ILogger Logger,
    SemaphoreSlim MisGate);

/// <summary>One request at a time through a shared gate (MIS is serial, §6), retries and body included.</summary>
internal sealed class ErcotSerialHandler : DelegatingHandler
{
    private readonly SemaphoreSlim _gate;

    public ErcotSerialHandler(SemaphoreSlim gate) => _gate = gate;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
