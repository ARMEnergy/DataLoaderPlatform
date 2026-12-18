using System.Net;
using System.Text;
using DataLoader.Core.Notifications;
using DataLoader.Core.Resilience;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Timeout;

namespace DataLoader.TCEnergy;

/// <summary>A unit failed for a reason the vendor's answer (or the payload) made plain; fails that unit only.</summary>
internal class TCEnergyUnitException : Exception
{
    public TCEnergyUnitException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// The answer refused US rather than the request (401/403/407 from an anonymous API, i.e. a WAF or a
/// proxy; or a fair-use 429): stop the WHOLE run (design §5.7, resume-key skill check 4a). Units not yet
/// started open no load-log row. Never retried.
/// </summary>
internal sealed class TCEnergyRunStopException : TCEnergyUnitException
{
    public TCEnergyRunStopException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>A 404: the path moved. Fails the unit and stops ITS endpoint for the rest of the run.</summary>
internal sealed class TCEnergyEndpointStopException : TCEnergyUnitException
{
    public TCEnergyEndpointStopException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>A body over its cap. Deliberately NOT an <see cref="HttpRequestException"/>, so nothing retries it.</summary>
internal sealed class TCEnergyBodyTooLargeException : Exception
{
    public TCEnergyBodyTooLargeException(string message) : base(message) { }
}

/// <summary>What a final HTTP status means for a unit (design §4), before any endpoint-specific reading.</summary>
internal enum TCEnergyStatusAction
{
    Ok,

    /// <summary>401/403/407/429: stop the run, no retry.</summary>
    RunStop,

    /// <summary>404: fail and stop the endpoint.</summary>
    EndpointStop,

    /// <summary>3xx (not followed), 400, other 4xx: fail, no retry.</summary>
    Deterministic,

    /// <summary>408/5xx after the policy's retries: fail this time; the next run retries.</summary>
    Transient
}

/// <summary>Retry/timeout policy, status classification and quoting for every TCEnergy request.</summary>
internal static class TCEnergyHttp
{
    public const string AwsClientName = "TCEnergy.Aws";
    public const string WebClientName = "TCEnergy.Web";

    /// <summary>The body cap of one request (bytes), read by <see cref="TCEnergyBufferingHandler"/>.</summary>
    public static readonly HttpRequestOptionsKey<long> MaxBytesOption = new("TCEnergy.MaxBytes");

    /// <summary>
    /// True on the FRESH GDSR request (D = today − 1): a 502 there is "not yet published" (design §4.1),
    /// so the policy must not spend four attempts on it.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> NoRetryOn502Option = new("TCEnergy.NoRetryOn502");

    /// <summary>The Polly context key of a <see cref="TCEnergyRetryTrail"/> (the last problem, for a deadline message).</summary>
    public const string TrailContextKey = "TCEnergy.Trail";

    private const int MaxQuotedChars = 300;

    /// <summary>
    /// Per-attempt timeout INSIDE a retry (<see cref="PerAttemptHttpTimeout.Wrap"/>); the client's own
    /// <c>Timeout</c> is infinite (the EIA lesson).
    ///
    /// <para>Retried (design §4): 408, 502, 503, 504, a per-attempt timeout, and a connection/DNS/TLS
    /// fault or a body dropped mid-copy (the buffering handler surfaces it as
    /// <see cref="HttpRequestException"/>). Backoff <c>RetryDelayMs × 2^(n−1)</c>.</para>
    /// <para>Never retried: 500 (the GDSR "not enough data" is a deterministic 500), 429 and
    /// 401/403/407 (stop the run), 3xx (not followed), 4xx, a body over its cap, and a 502 on a request
    /// flagged <see cref="NoRetryOn502Option"/>.</para>
    /// </summary>
    public static IAsyncPolicy<HttpResponseMessage> Build(
        int retryCount, int retryDelayMs, int attemptTimeoutSeconds, ILogger logger, string clientName)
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

                    if (context.TryGetValue(TrailContextKey, out var o) && o is TCEnergyRetryTrail trail)
                        trail.Record(reason);

                    logger.LogWarning("TCEnergy {Client}: retry {Attempt} in {Delay}ms after {Reason}",
                        clientName, attempt, delay.TotalMilliseconds, reason);
                    return Task.CompletedTask;
                });

        return PerAttemptHttpTimeout.Wrap(retry, attemptTimeoutSeconds);
    }

    /// <summary>Which responses the policy retries (see <see cref="Build"/>).</summary>
    public static bool IsRetryable(HttpResponseMessage response)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.RequestTimeout:
            case HttpStatusCode.ServiceUnavailable:
            case HttpStatusCode.GatewayTimeout:
                return true;

            case HttpStatusCode.BadGateway:
                return !(response.RequestMessage is { } request &&
                         request.Options.TryGetValue(NoRetryOn502Option, out var noRetry) && noRetry);

            default:
                return false;
        }
    }

    /// <summary>Exponential backoff: <c>retryDelayMs × 2^(attempt−1)</c>.</summary>
    public static TimeSpan Backoff(int attempt, int retryDelayMs) =>
        TimeSpan.FromMilliseconds(Math.Max(0, retryDelayMs) * Math.Pow(2, Math.Max(0, attempt - 1)));

    /// <summary>
    /// Worst-case wall time of ONE logical request, every retry included:
    /// <c>(RetryCount+1) × timeout</c> + backoff (275 s with the shipped 3/60/5000).
    /// </summary>
    public static double WorstCaseSeconds(int retryCount, int attemptTimeoutSeconds, int retryDelayMs) =>
        PerAttemptHttpTimeout.WorstCaseSeconds(retryCount, attemptTimeoutSeconds, a => Backoff(a, retryDelayMs));

    /// <summary>True for the transport failures the policy retries (and gives up on): connection, DNS, TLS, timeouts.</summary>
    public static bool IsTransport(Exception ex) =>
        ex is HttpRequestException or TimeoutRejectedException ||
        ex is TaskCanceledException { InnerException: TimeoutException };

    /// <summary>Maps a final status to its generic action (design §4); the readers add the endpoint-specific cases.</summary>
    public static TCEnergyStatusAction Classify(int status) => status switch
    {
        >= 200 and < 300 => TCEnergyStatusAction.Ok,
        401 or 403 or 407 or 429 => TCEnergyStatusAction.RunStop,
        404 => TCEnergyStatusAction.EndpointStop,
        408 => TCEnergyStatusAction.Transient,
        >= 500 and < 600 => TCEnergyStatusAction.Transient,
        _ => TCEnergyStatusAction.Deterministic
    };

    /// <summary>
    /// Throws the exception a non-2xx final status calls for (design §4): run stop, endpoint stop, or an
    /// ordinary unit failure. <paramref name="what"/> names the request in the message.
    /// </summary>
    public static Exception StatusFailure(string what, TCEnergyResponse response)
    {
        var text = $"{what}: HTTP {response.StatusCode}: {Describe(response.Body)}";
        return Classify(response.StatusCode) switch
        {
            TCEnergyStatusAction.RunStop => new TCEnergyRunStopException(
                $"{text}. The feeds are anonymous, so {response.StatusCode} means a WAF, a proxy or a fair-use " +
                "limit refused this client; the run stops and nothing is retried (design §4)."),
            TCEnergyStatusAction.EndpointStop => new TCEnergyEndpointStopException(
                $"{text}. The path moved or the vendor withdrew it; this endpoint stops for the rest of the run."),
            TCEnergyStatusAction.Transient => new TCEnergyUnitException(
                $"{text} (after the retry policy). Transient or a vendor fault; the next run retries."),
            _ when response.StatusCode is >= 300 and < 400 => new TCEnergyUnitException(
                $"{text}. Redirects are not followed (Location: {Quote(response.Location ?? "(none)")})."),
            _ => new TCEnergyUnitException($"{text}. Deterministic; not retried.")
        };
    }

    /// <summary>Strips a UTF-8 BOM.</summary>
    public static ReadOnlyMemory<byte> TrimBom(ReadOnlyMemory<byte> body) =>
        body.Length >= 3 && body.Span[0] == 0xEF && body.Span[1] == 0xBB && body.Span[2] == 0xBF ? body[3..] : body;

    /// <summary>True when the first non-blank byte opens a JSON object (an HTML edge page opens with '&lt;').</summary>
    public static bool LooksLikeJsonObject(ReadOnlySpan<byte> body)
    {
        foreach (var b in body)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0xEF or 0xBB or 0xBF) continue;
            return b == (byte)'{';
        }
        return false;
    }

    /// <summary>The start of a body as text, quoted for a message: redacted, one line, ≤ 300 characters.</summary>
    public static string Describe(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty) return "(empty body)";
        var take = body.Length > 1200 ? body[..1200] : body;
        return Quote(Encoding.UTF8.GetString(take.Span));
    }

    /// <summary>
    /// Vendor text made safe for a log, <c>core.LoadLog</c> or an email: the platform's
    /// <see cref="ErrorTextRedactor"/> (TCEnergy has no secret, but the rule applies to every loader),
    /// one line, at most 300 characters.
    /// </summary>
    public static string Quote(string? text)
    {
        var redacted = ErrorTextRedactor.Redact(text).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return redacted.Length <= MaxQuotedChars ? redacted : redacted[..MaxQuotedChars] + "...";
    }
}

/// <summary>What the retry policy went through for one logical request, so a deadline can name the real cause.</summary>
internal sealed class TCEnergyRetryTrail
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

/// <summary>
/// A response body already read into memory by <see cref="TCEnergyBufferingHandler"/>. The API client
/// reads <see cref="Body"/> directly, so a body is never copied again.
/// </summary>
internal sealed class TCEnergyBufferedContent : HttpContent
{
    private readonly byte[] _buffer;
    private readonly int _length;

    public TCEnergyBufferedContent(byte[] buffer, int length)
    {
        _buffer = buffer;
        _length = length;
    }

    public ReadOnlyMemory<byte> Body => _buffer.AsMemory(0, _length);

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
/// Reads the whole response body INSIDE the retry policy's attempt, just inside the per-attempt
/// timeout (the Gaslytics/Eurostat pattern). Without it the body would be read after the handler
/// chain returned, i.e. outside the policy: the per-attempt timeout would cover the headers only, and a
/// connection dropped mid-body would never be retried.
///
/// <para>It also enforces the request's body cap (<see cref="TCEnergyHttp.MaxBytesOption"/>, else the
/// client default): a declared or actual length over it throws <see cref="TCEnergyBodyTooLargeException"/>,
/// which nothing retries. A stream that ends early or drops surfaces as
/// <see cref="HttpRequestException"/>, which the policy retries.</para>
/// </summary>
internal sealed class TCEnergyBufferingHandler : DelegatingHandler
{
    private const int ChunkBytes = 81_920;
    private readonly long _defaultMaxBytes;

    public TCEnergyBufferingHandler(long defaultMaxBytes) => _defaultMaxBytes = Math.Max(1, defaultMaxBytes);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var maxBytes = request.Options.TryGetValue(TCEnergyHttp.MaxBytesOption, out var cap) && cap > 0 ? cap : _defaultMaxBytes;

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        try
        {
            var declared = response.Content.Headers.ContentLength;
            if (declared > maxBytes)
                throw new TCEnergyBodyTooLargeException(
                    $"the response declares {declared:N0} bytes, over the {maxBytes:N0}-byte cap (MaxResponseBytes)");

            byte[] buffer;
            int length;
            await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                (buffer, length) = declared is { } exact
                    ? await ReadExactAsync(stream, exact, cancellationToken).ConfigureAwait(false)
                    : await ReadBoundedAsync(stream, maxBytes, cancellationToken).ConfigureAwait(false);
            }

            var content = new TCEnergyBufferedContent(buffer, length);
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

    private static async Task<(byte[] Buffer, int Length)> ReadExactAsync(Stream stream, long length, CancellationToken ct)
    {
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
                throw new IOException($"the body ended after {read:N0} of {length:N0} declared bytes");
            read += n;
        }
        return (buffer, read);
    }

    private static async Task<(byte[] Buffer, int Length)> ReadBoundedAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        var chunk = new byte[ChunkBytes];
        while (true)
        {
            var n = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (n == 0) break;
            if (memory.Length + n > maxBytes)
                throw new TCEnergyBodyTooLargeException($"the response body exceeds the {maxBytes:N0}-byte cap (MaxResponseBytes)");
            memory.Write(chunk, 0, n);
        }
        return (memory.GetBuffer(), (int)memory.Length);
    }
}
