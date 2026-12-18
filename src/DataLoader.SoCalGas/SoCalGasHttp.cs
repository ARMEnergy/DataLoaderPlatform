using System.Net;
using System.Text;
using DataLoader.Core.Notifications;
using DataLoader.Core.Resilience;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Timeout;

namespace DataLoader.SoCalGas;

/// <summary>A unit failed for a reason the vendor's answer (or the payload) made plain; fails that unit only.</summary>
internal class SoCalGasUnitException : Exception
{
    public SoCalGasUnitException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// The answer refused US rather than the request (403/429, or a 503 carrying <c>Retry-After</c>; also
/// 401/407 from an anonymous site, i.e. a WAF or a proxy): stop the WHOLE run (design §4.1, §5.6;
/// resume-key skill check 4a). Units not yet started open no load-log row. Never retried.
/// </summary>
internal sealed class SoCalGasRunStopException : SoCalGasUnitException
{
    public SoCalGasRunStopException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>A body over its cap. Deliberately NOT an <see cref="HttpRequestException"/>, so nothing retries it.</summary>
internal sealed class SoCalGasBodyTooLargeException : Exception
{
    public SoCalGasBodyTooLargeException(string message) : base(message) { }
}

/// <summary>A page that does not have the shape this loader knows (a layout change): fails the unit, never retried in the run.</summary>
internal sealed class SoCalGasFormatException : Exception
{
    public SoCalGasFormatException(string message) : base(message) { }
}

/// <summary>Retry/timeout policy, status classification, decoding and quoting for every SoCalGas request.</summary>
internal static class SoCalGasHttp
{
    public const string ClientName = "SoCalGas.Envoy";

    /// <summary>The body cap of one request (decoded bytes), read by <see cref="SoCalGasBufferingHandler"/>.</summary>
    public static readonly HttpRequestOptionsKey<long> MaxBytesOption = new("SoCalGas.MaxBytes");

    /// <summary>The Polly context key of a <see cref="SoCalGasRetryTrail"/> (the last problem, for a deadline message).</summary>
    public const string TrailContextKey = "SoCalGas.Trail";

    private const int MaxQuotedChars = 300;

    /// <summary>
    /// Per-attempt timeout INSIDE a retry (<see cref="PerAttemptHttpTimeout.Wrap"/>); the client's own
    /// <c>Timeout</c> is infinite (the EIA lesson).
    ///
    /// <para>Retried (design §4): 408, 502, 503 WITHOUT <c>Retry-After</c>, 504, a per-attempt timeout, and
    /// a connection reset / DNS / TLS fault or a body dropped mid-copy (all seen by the legacy).
    /// Backoff <c>RetryDelayMs × 2^(n−1)</c>.</para>
    /// <para>Never retried: every 200 (the vendor answers 200 for every outcome; the body decides), 3xx
    /// (not followed), 403/429 and a 503 with <c>Retry-After</c> (stop the run), other 4xx, 500, and a body
    /// over its cap.</para>
    /// </summary>
    public static IAsyncPolicy<HttpResponseMessage> Build(
        int retryCount, int retryDelayMs, int attemptTimeoutSeconds, ILogger logger)
    {
        var retry = Policy<HttpResponseMessage>
            .Handle<HttpRequestException>()
            .Or<TimeoutRejectedException>()
            .Or<TaskCanceledException>(ex => ex.InnerException is TimeoutException)
            .OrResult(IsRetryable)
            .WaitAndRetryAsync(
                Math.Max(0, retryCount),
                attempt => Backoff(attempt, retryDelayMs),
                (outcome, delay, attempt, context) =>
                {
                    var reason = outcome.Exception is TimeoutRejectedException
                        ? $"no response within {attemptTimeoutSeconds}s (per-attempt budget)"
                        : outcome.Exception is not null
                            ? Quote(outcome.Exception.GetType().Name + ": " + outcome.Exception.Message)
                            : $"HTTP {(int)outcome.Result.StatusCode}";

                    if (context.TryGetValue(TrailContextKey, out var o) && o is SoCalGasRetryTrail trail)
                        trail.Record(reason);

                    logger.LogWarning("SoCalGas: retry {Attempt} in {Delay}ms after {Reason}", attempt, delay.TotalMilliseconds, reason);
                    return Task.CompletedTask;
                });

        return PerAttemptHttpTimeout.Wrap(retry, attemptTimeoutSeconds);
    }

    /// <summary>Which responses the policy retries (see <see cref="Build"/>).</summary>
    public static bool IsRetryable(HttpResponseMessage response) => response.StatusCode switch
    {
        HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout => true,
        HttpStatusCode.ServiceUnavailable => response.Headers.RetryAfter is null,
        _ => false
    };

    /// <summary>Exponential backoff: <c>retryDelayMs × 2^(attempt−1)</c>.</summary>
    public static TimeSpan Backoff(int attempt, int retryDelayMs) =>
        TimeSpan.FromMilliseconds(Math.Max(0, retryDelayMs) * Math.Pow(2, Math.Max(0, attempt - 1)));

    /// <summary>Worst-case wall time of ONE logical request, every retry included (395 s with the shipped 3/90/5000).</summary>
    public static double WorstCaseSeconds(int retryCount, int attemptTimeoutSeconds, int retryDelayMs) =>
        PerAttemptHttpTimeout.WorstCaseSeconds(retryCount, attemptTimeoutSeconds, a => Backoff(a, retryDelayMs));

    /// <summary>True for the transport failures the policy retries (and gives up on): connection, DNS, TLS, timeouts.</summary>
    public static bool IsTransport(Exception ex) =>
        ex is HttpRequestException or TimeoutRejectedException ||
        ex is TaskCanceledException { InnerException: TimeoutException };

    /// <summary>True for the statuses that refuse THIS CLIENT, not the request: the run stops (design §4.1).</summary>
    public static bool IsRunStop(int status, bool hasRetryAfter) =>
        status is 401 or 403 or 407 or 429 || (status == 503 && hasRetryAfter);

    /// <summary>The exception a non-200 final status calls for (design §4): run stop or an ordinary unit failure.</summary>
    public static SoCalGasUnitException StatusFailure(string what, SoCalGasResponse response)
    {
        var text = $"{what}: HTTP {response.StatusCode}: {Describe(response)}";
        if (IsRunStop(response.StatusCode, response.HasRetryAfter))
            return new SoCalGasRunStopException(
                $"{text}. Envoy is anonymous, so {response.StatusCode}{(response.HasRetryAfter ? " with Retry-After" : string.Empty)} " +
                "means a WAF or throttling refused this client; the run stops and nothing is retried. Lower the cadence " +
                "(SC3) before retrying (docs/runbooks/socalgas.md).");

        return response.StatusCode switch
        {
            >= 300 and < 400 => new SoCalGasUnitException(
                $"{text}. Redirects are not followed (Location: {Quote(response.Location ?? "(none)")})."),
            408 or 502 or 503 or 504 => new SoCalGasUnitException($"{text} (after the retry policy). Transient; the next run retries."),
            _ => new SoCalGasUnitException($"{text}. Every Envoy outcome is normally HTTP 200; deterministic, not retried.")
        };
    }

    /// <summary>
    /// Decodes a body by its OWN declared charset (§2: Daily Operations UTF-8, the ledger ISO-8859-4, the
    /// msg:6006 page ISO-8859-1), else the page's usual one. Unknown charsets fail the unit.
    /// </summary>
    public static string Decode(SoCalGasResponse response, SoCalGasEndpoint endpoint)
    {
        var name = string.IsNullOrWhiteSpace(response.CharSet) ? endpoint.FallbackCharset : response.CharSet.Trim().Trim('"');
        Encoding encoding;
        try
        {
            encoding = Encoding.GetEncoding(name);
        }
        catch (ArgumentException ex)
        {
            throw new SoCalGasUnitException($"{endpoint.Name}: unknown response charset '{Quote(name)}'; nothing applied.", ex);
        }

        var span = response.Body.Span;
        if (encoding is UTF8Encoding && span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        return encoding.GetString(span);
    }

    /// <summary>The start of a body as text, quoted for a message: redacted, one line, ≤ 300 characters.</summary>
    public static string Describe(SoCalGasResponse response)
    {
        if (response.Body.IsEmpty) return "(empty body)";
        var take = response.Body.Length > 1200 ? response.Body[..1200] : response.Body;
        return Quote(Encoding.Latin1.GetString(take.Span));
    }

    /// <summary>
    /// Vendor text made safe for a log, <c>core.LoadLog</c> or an email: the platform's
    /// <see cref="ErrorTextRedactor"/> (SoCalGas has no secret, but the rule applies to every loader), one
    /// line, at most 300 characters.
    /// </summary>
    public static string Quote(string? text)
    {
        var redacted = ErrorTextRedactor.Redact(text).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return redacted.Length <= MaxQuotedChars ? redacted : redacted[..MaxQuotedChars] + "...";
    }
}

/// <summary>What the retry policy went through for one logical request, so a deadline can name the real cause.</summary>
internal sealed class SoCalGasRetryTrail
{
    private int _retries;
    private string? _last;

    public int Retries => Volatile.Read(ref _retries);
    public string? LastProblem => Volatile.Read(ref _last);

    public void Record(string reason)
    {
        Interlocked.Increment(ref _retries);
        Volatile.Write(ref _last, reason);
    }
}

/// <summary>A response body already read into memory, with the instant its headers arrived.</summary>
internal sealed class SoCalGasBufferedContent : HttpContent
{
    private readonly byte[] _buffer;
    private readonly int _length;

    public SoCalGasBufferedContent(byte[] buffer, int length, DateTimeOffset headersAtUtc)
    {
        _buffer = buffer;
        _length = length;
        HeadersAtUtc = headersAtUtc;
    }

    public ReadOnlyMemory<byte> Body => _buffer.AsMemory(0, _length);

    /// <summary>When the response headers arrived (the fetch instant, design §7.2 step 2).</summary>
    public DateTimeOffset HeadersAtUtc { get; }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        stream.WriteAsync(_buffer, 0, _length);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
        stream.WriteAsync(_buffer, 0, _length, cancellationToken);

    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        Task.FromResult<Stream>(new MemoryStream(_buffer, 0, _length, writable: false));
}

/// <summary>
/// Reads the whole (decompressed) response body INSIDE the retry policy's attempt, so the per-attempt
/// timeout covers the body and a connection dropped mid-body is retried (the Gaslytics/TCEnergy pattern).
/// It enforces the request's cap on the DECOMPRESSED stream (design §6): the 223 MB all-zero ledger page is
/// aborted at 8 MB without being read. A stream that ends early surfaces as <see cref="HttpRequestException"/>.
/// </summary>
internal sealed class SoCalGasBufferingHandler : DelegatingHandler
{
    private const int ChunkBytes = 81_920;
    private readonly long _defaultMaxBytes;

    public SoCalGasBufferingHandler(long defaultMaxBytes) => _defaultMaxBytes = Math.Max(1, defaultMaxBytes);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var maxBytes = request.Options.TryGetValue(SoCalGasHttp.MaxBytesOption, out var cap) && cap > 0 ? cap : _defaultMaxBytes;

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var headersAt = DateTimeOffset.UtcNow;
        try
        {
            byte[] buffer;
            int length;
            await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                using var memory = new MemoryStream();
                var chunk = new byte[ChunkBytes];
                while (true)
                {
                    var n = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                    if (n == 0) break;
                    if (memory.Length + n > maxBytes)
                        throw new SoCalGasBodyTooLargeException(
                            $"the decoded response body exceeds the {maxBytes:N0}-byte cap (MaxResponseBytes); the stream was aborted");
                    memory.Write(chunk, 0, n);
                }

                buffer = memory.GetBuffer();
                length = (int)memory.Length;
            }

            var content = new SoCalGasBufferedContent(buffer, length, headersAt);
            foreach (var header in response.Content.Headers)
                if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    content.Headers.TryAddWithoutValidation(header.Key, header.Value);

            var original = response.Content;
            response.Content = content;
            original.Dispose();
            return response;
        }
        catch (IOException ex)
        {
            response.Dispose();
            throw new HttpRequestException($"The response body could not be read completely ({ex.Message}).", ex);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Process-wide pacer: request STARTS at least <c>MinRequestIntervalMs</c> apart, retries included (design §5.6:
/// ≥ 2 s on a public utility site). A singleton, so pacing survives handler rotation.
/// </summary>
internal sealed class SoCalGasRequestPacer
{
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private DateTime _nextUtc = DateTime.MinValue;

    public SoCalGasRequestPacer(int minIntervalMs) => _interval = TimeSpan.FromMilliseconds(Math.Max(0, minIntervalMs));

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (_interval <= TimeSpan.Zero) return;

        TimeSpan delay;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var slot = _nextUtc > now ? _nextUtc : now;
            _nextUtc = slot + _interval;
            delay = slot - now;
        }

        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Paces every send (retries included) through the shared <see cref="SoCalGasRequestPacer"/>.</summary>
internal sealed class SoCalGasPacingHandler : DelegatingHandler
{
    private readonly SoCalGasRequestPacer _pacer;

    public SoCalGasPacingHandler(SoCalGasRequestPacer pacer) => _pacer = pacer;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _pacer.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
