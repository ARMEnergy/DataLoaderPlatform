using System.Net;
using System.Text;
using DataLoader.Core.Notifications;
using DataLoader.Core.Resilience;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Timeout;

namespace DataLoader.PGE;

/// <summary>A unit failed for a reason the vendor's answer (or the payload) made plain; fails that unit only.</summary>
internal class PgeUnitException : Exception
{
    public PgeUnitException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// The answer refused US rather than the request (403/429, a 503 carrying <c>Retry-After</c>; also 401/407 from
/// an anonymous site): the CDN or a WAF. Stop the WHOLE run (design §4; resume-key skill check 4a). Never retried.
/// </summary>
internal sealed class PgeRunStopException : PgeUnitException
{
    public PgeRunStopException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>A body over its cap. Deliberately NOT an <see cref="HttpRequestException"/>, so nothing retries it.</summary>
internal sealed class PgeBodyTooLargeException : Exception
{
    public PgeBodyTooLargeException(string message) : base(message) { }
}

/// <summary>A body that is not the archive's grammar (a layout change): fails the unit, never retried in the run.</summary>
internal sealed class PgeFormatException : Exception
{
    public PgeFormatException(string message) : base(message) { }
}

/// <summary>Retry/timeout policy, status classification and quoting for every PGE request.</summary>
internal static class PgeHttp
{
    public const string ClientName = "PGE.Archive";

    /// <summary>The body cap of one request (decoded bytes), read by <see cref="PgeBufferingHandler"/>.</summary>
    public static readonly HttpRequestOptionsKey<long> MaxBytesOption = new("PGE.MaxBytes");

    /// <summary>The Polly context key of a <see cref="PgeRetryTrail"/>.</summary>
    public const string TrailContextKey = "PGE.Trail";

    private const int MaxQuotedChars = 300;

    /// <summary>
    /// Per-attempt timeout INSIDE a retry (<see cref="PerAttemptHttpTimeout.Wrap"/>); the client's own
    /// <c>Timeout</c> is infinite (the EIA lesson). Retried (design §4): 408, 502, 503 WITHOUT
    /// <c>Retry-After</c>, 504, a per-attempt timeout, a connection reset / DNS / TLS fault. Never retried: 200
    /// (the 0-byte S&amp;D answer is a malformed request, not a glitch), 3xx (the storage 301 is a malformed
    /// request), 403/429 and 503 + <c>Retry-After</c> (stop the run), other 4xx, 500, an over-cap body.
    /// </summary>
    public static IAsyncPolicy<HttpResponseMessage> Build(int retryCount, int retryDelayMs, int attemptTimeoutSeconds, ILogger logger)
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

                    if (context.TryGetValue(TrailContextKey, out var o) && o is PgeRetryTrail trail)
                        trail.Record(reason);

                    logger.LogWarning("PGE: retry {Attempt} in {Delay}ms after {Reason}", attempt, delay.TotalMilliseconds, reason);
                    return Task.CompletedTask;
                });

        return PerAttemptHttpTimeout.Wrap(retry, attemptTimeoutSeconds);
    }

    public static bool IsRetryable(HttpResponseMessage response) => response.StatusCode switch
    {
        HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout => true,
        HttpStatusCode.ServiceUnavailable => response.Headers.RetryAfter is null,
        _ => false
    };

    public static TimeSpan Backoff(int attempt, int retryDelayMs) =>
        TimeSpan.FromMilliseconds(Math.Max(0, retryDelayMs) * Math.Pow(2, Math.Max(0, attempt - 1)));

    /// <summary>Worst-case wall time of ONE logical request, every retry included (155 s with the shipped 3/30/5000).</summary>
    public static double WorstCaseSeconds(int retryCount, int attemptTimeoutSeconds, int retryDelayMs) =>
        PerAttemptHttpTimeout.WorstCaseSeconds(retryCount, attemptTimeoutSeconds, a => Backoff(a, retryDelayMs));

    public static bool IsTransport(Exception ex) =>
        ex is HttpRequestException or TimeoutRejectedException ||
        ex is TaskCanceledException { InnerException: TimeoutException };

    public static bool IsRunStop(int status, bool hasRetryAfter) =>
        status is 401 or 403 or 407 or 429 || (status == 503 && hasRetryAfter);

    /// <summary>The exception a non-200 final status calls for (design §4).</summary>
    public static PgeUnitException StatusFailure(string what, PgeResponse response, PgeEndpoint endpoint)
    {
        var text = $"{what}: HTTP {response.StatusCode}";
        if (IsRunStop(response.StatusCode, response.HasRetryAfter))
            return new PgeRunStopException(
                $"{text}: {Describe(response)}. The archive is anonymous, so this means the CDN or a WAF refused this client; the " +
                "run stops and nothing is retried. Lower the cadence before retrying (docs/runbooks/pge.md).");

        return response.StatusCode switch
        {
            301 when endpoint.HasSectionHeaders => new PgeUnitException(
                $"{text} to {Quote(response.Location ?? "(no Location)")}: the storage archive's answer to a MALFORMED date (a bug: " +
                "dates are formatted by code). Not followed, not retried."),
            >= 300 and < 400 => new PgeUnitException($"{text}: redirects are not followed (Location: {Quote(response.Location ?? "(none)")})."),
            408 or 502 or 503 or 504 => new PgeUnitException($"{text} (after the retry policy). Transient; the next run retries."),
            _ => new PgeUnitException($"{text}: {Describe(response)}. Deterministic; not retried.")
        };
    }

    /// <summary>Decodes a body by its declared charset (the archive says utf-8), else UTF-8.</summary>
    public static string Decode(PgeResponse response)
    {
        var name = string.IsNullOrWhiteSpace(response.CharSet) ? "utf-8" : response.CharSet.Trim().Trim('"');
        Encoding encoding;
        try
        {
            encoding = Encoding.GetEncoding(name);
        }
        catch (ArgumentException ex)
        {
            throw new PgeUnitException($"unknown response charset '{Quote(name)}'; nothing applied.", ex);
        }

        var span = response.Body.Span;
        if (encoding is UTF8Encoding && span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        return encoding.GetString(span);
    }

    public static string Describe(PgeResponse response)
    {
        if (response.Body.IsEmpty) return "(empty body)";
        var take = response.Body.Length > 600 ? response.Body[..600] : response.Body;
        return Quote(Encoding.UTF8.GetString(take.Span));
    }

    /// <summary>Vendor text made safe for a log, <c>core.LoadLog</c> or an email (<see cref="ErrorTextRedactor"/>, one line, ≤ 300 chars).</summary>
    public static string Quote(string? text)
    {
        var redacted = ErrorTextRedactor.Redact(text).Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        return redacted.Length <= MaxQuotedChars ? redacted : redacted[..MaxQuotedChars] + "...";
    }
}

/// <summary>What the retry policy went through for one logical request, so a deadline can name the real cause.</summary>
internal sealed class PgeRetryTrail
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
internal sealed class PgeBufferedContent : HttpContent
{
    private readonly byte[] _buffer;
    private readonly int _length;

    public PgeBufferedContent(byte[] buffer, int length, DateTimeOffset headersAtUtc)
    {
        _buffer = buffer;
        _length = length;
        HeadersAtUtc = headersAtUtc;
    }

    public ReadOnlyMemory<byte> Body => _buffer.AsMemory(0, _length);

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
/// Reads the whole (decompressed) body INSIDE the retry attempt, under the request's cap (the TCEnergy/SoCalGas
/// pattern): the per-attempt timeout covers the body, and a drop mid-body is retried as <see cref="HttpRequestException"/>.
/// </summary>
internal sealed class PgeBufferingHandler : DelegatingHandler
{
    private const int ChunkBytes = 16_384;
    private readonly long _defaultMaxBytes;

    public PgeBufferingHandler(long defaultMaxBytes) => _defaultMaxBytes = Math.Max(1, defaultMaxBytes);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var maxBytes = request.Options.TryGetValue(PgeHttp.MaxBytesOption, out var cap) && cap > 0 ? cap : _defaultMaxBytes;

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
                        throw new PgeBodyTooLargeException($"the decoded response body exceeds the {maxBytes:N0}-byte cap (MaxResponseBytes)");
                    memory.Write(chunk, 0, n);
                }

                buffer = memory.GetBuffer();
                length = (int)memory.Length;
            }

            var content = new PgeBufferedContent(buffer, length, headersAt);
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

/// <summary>Process-wide pacer: request STARTS at least <c>MinRequestIntervalMs</c> apart, retries included (design §5.6).</summary>
internal sealed class PgeRequestPacer
{
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private DateTime _nextUtc = DateTime.MinValue;

    public PgeRequestPacer(int minIntervalMs) => _interval = TimeSpan.FromMilliseconds(Math.Max(0, minIntervalMs));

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

internal sealed class PgePacingHandler : DelegatingHandler
{
    private readonly PgeRequestPacer _pacer;

    public PgePacingHandler(PgeRequestPacer pacer) => _pacer = pacer;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _pacer.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
