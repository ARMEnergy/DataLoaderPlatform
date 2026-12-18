using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DataLoader.Core.Notifications;
using DataLoader.Core.Resilience;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Timeout;

namespace DataLoader.Eurostat;

/// <summary>A unit failed for a reason the vendor's answer (or the payload) made plain; fails that unit only.</summary>
internal class EurostatUnitException : Exception
{
    public EurostatUnitException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// The answer refused US rather than the request (401/403/407, a fair-use 429), or a maintenance
/// page persisted through every retry: stop the WHOLE run (design §5.7, resume-key skill check 4a).
/// Units not yet started then open no load-log row, so the other datasets are not hammered.
/// </summary>
internal sealed class EurostatRunStopException : EurostatUnitException
{
    public EurostatRunStopException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// A body over <c>MaxBodyMegabytes</c>. Deliberately NOT an <see cref="HttpRequestException"/>, so the
/// retry policy never re-downloads it.
/// </summary>
internal sealed class EurostatBodyTooLargeException : Exception
{
    public EurostatBodyTooLargeException(string message) : base(message) { }
}

/// <summary>What a final status (or a root <c>error</c> entry's status) means (design §4).</summary>
internal enum EurostatStatusAction
{
    Ok,

    /// <summary>413 ASYNCHRONOUS_RESPONSE, or any 413 except EXTRACTION_TOO_BIG: resend the same URL later.</summary>
    AsyncResend,

    /// <summary>413 EXTRACTION_TOO_BIG (&gt; 5M cells, documented, never observed): fail, no retry.</summary>
    ExtractionTooBig,

    /// <summary>401/403/407/429: stop the run, no retry.</summary>
    RunStop,

    /// <summary>3xx (not followed), 400, 404, other 4xx: fail, no retry.</summary>
    Deterministic,

    /// <summary>408/5xx that outlasted the retry policy: fail this time; the next slot retries.</summary>
    Transient
}

/// <summary>The first entry of a JSON-stat error body: <c>{"error":[{"status":413,"id":413,"label":"..."}]}</c>.</summary>
internal readonly record struct EurostatVendorError(int? Status, int? Id, string? Label);

/// <summary>Retry/timeout policy, status classification and quoting for every Eurostat request.</summary>
internal static class EurostatHttp
{
    public const string ProbeClientName = "Eurostat.Probe";
    public const string DataClientName = "Eurostat.Data";

    /// <summary>Names the platform; Eurostat needs no contact data (design §6).</summary>
    public const string UserAgent = "ARM-DataLoaderPlatform/1.0 (Eurostat loader; serial requests)";

    public const string AsyncLabelPrefix = "ASYNCHRONOUS_RESPONSE";
    public const string TooBigLabelPrefix = "EXTRACTION_TOO_BIG";

    private const int MaxQuotedChars = 300;

    /// <summary>
    /// Per-attempt timeout INSIDE a retry (<see cref="PerAttemptHttpTimeout.Wrap"/>); the client's own
    /// <c>Timeout</c> is infinite (the EIA lesson, D7).
    ///
    /// <para>Retried: 408, 500, 502, 503, 504, a per-attempt timeout, a connection/DNS/TLS fault and a
    /// body dropped mid-copy (the buffering handler surfaces it as <see cref="HttpRequestException"/>).
    /// Backoff <c>RetryDelayMs × 2^(n−1)</c>.</para>
    /// <para>Never retried here: 413 (the reader's own async loop resends it on its cadence), 429 and
    /// 401/403/407 (stop the run), 3xx (not followed), 400/404, and a body over the cap.</para>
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
                (outcome, delay, attempt, _) =>
                {
                    var reason = outcome.Exception is TimeoutRejectedException
                        ? $"no response within {attemptTimeoutSeconds}s (per-attempt budget)"
                        : outcome.Exception is not null
                            ? Quote(outcome.Exception.GetType().Name + ": " + outcome.Exception.Message)
                            : $"HTTP {(int)outcome.Result.StatusCode}";
                    logger.LogWarning("Eurostat {Client}: retry {Attempt} in {Delay}ms after {Reason}",
                        clientName, attempt, delay.TotalMilliseconds, reason);
                    return Task.CompletedTask;
                });

        return PerAttemptHttpTimeout.Wrap(retry, attemptTimeoutSeconds);
    }

    /// <summary>Which responses the policy retries (see <see cref="Build"/>).</summary>
    public static bool IsRetryable(HttpResponseMessage response) =>
        response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    /// <summary>Exponential backoff: <c>retryDelayMs × 2^(attempt−1)</c>.</summary>
    public static TimeSpan Backoff(int attempt, int retryDelayMs) =>
        TimeSpan.FromMilliseconds(Math.Max(0, retryDelayMs) * Math.Pow(2, Math.Max(0, attempt - 1)));

    /// <summary>
    /// Worst-case wall time of ONE logical request, every retry included:
    /// <c>(RetryCount+1) × timeout</c> + backoff (1,235 s for a download with the shipped 3/300/5000).
    /// </summary>
    public static double WorstCaseSeconds(int retryCount, int attemptTimeoutSeconds, int retryDelayMs) =>
        PerAttemptHttpTimeout.WorstCaseSeconds(retryCount, attemptTimeoutSeconds, a => Backoff(a, retryDelayMs));

    /// <summary>True for the transport failures the policy retries (and gives up on): connection, DNS, TLS, timeouts.</summary>
    public static bool IsTransport(Exception ex) =>
        ex is HttpRequestException or TimeoutRejectedException ||
        ex is TaskCanceledException { InnerException: TimeoutException };

    /// <summary>Maps a final status (or a root <c>error</c> entry's status) to its action (design §4).</summary>
    public static EurostatStatusAction Classify(int status, string? label) => status switch
    {
        200 => EurostatStatusAction.Ok,
        413 when label is not null &&
                 label.TrimStart().StartsWith(TooBigLabelPrefix, StringComparison.OrdinalIgnoreCase)
            => EurostatStatusAction.ExtractionTooBig,
        413 => EurostatStatusAction.AsyncResend,
        401 or 403 or 407 or 429 => EurostatStatusAction.RunStop,
        408 or 500 or 502 or 503 or 504 => EurostatStatusAction.Transient,
        >= 500 and < 600 => EurostatStatusAction.Transient,
        _ => EurostatStatusAction.Deterministic
    };

    /// <summary>Strips a UTF-8 BOM, which <c>Utf8JsonReader</c> refuses.</summary>
    public static ReadOnlyMemory<byte> TrimBom(ReadOnlyMemory<byte> body) =>
        body.Length >= 3 && body.Span[0] == 0xEF && body.Span[1] == 0xBB && body.Span[2] == 0xBF ? body[3..] : body;

    /// <summary>True when the first non-blank byte opens a JSON object (an HTML maintenance page opens with '&lt;').</summary>
    public static bool LooksLikeJsonObject(ReadOnlySpan<byte> body)
    {
        foreach (var b in body)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0xEF or 0xBB or 0xBF) continue;
            return b == (byte)'{';
        }
        return false;
    }

    /// <summary>The first entry of a JSON error body (<c>error</c> as an array or an object); null if it is not one.</summary>
    public static EurostatVendorError? TryReadJsonError(ReadOnlyMemory<byte> body)
    {
        if (!LooksLikeJsonObject(body.Span)) return null;
        try
        {
            using var doc = JsonDocument.Parse(TrimBom(body));
            return doc.RootElement.TryGetProperty("error", out var error) ? ReadError(error) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads the first entry of a root <c>error</c> value.</summary>
    public static EurostatVendorError? ReadError(JsonElement error)
    {
        var entry = error.ValueKind switch
        {
            JsonValueKind.Array when error.GetArrayLength() > 0 => error[0],
            JsonValueKind.Object => error,
            _ => default
        };
        if (entry.ValueKind != JsonValueKind.Object) return new EurostatVendorError(null, null, null);

        static int? Int(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

        var label = entry.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
        return new EurostatVendorError(Int(entry, "status"), Int(entry, "id"), label);
    }

    /// <summary>
    /// A SOAP fault's <c>faultcode N: faultstring</c> (the SDMX API's error shape, API §6.3); null if
    /// the body is not one.
    /// </summary>
    public static string? TryReadSoapFault(ReadOnlyMemory<byte> body)
    {
        try
        {
            var doc = ParseXml(body);
            var fault = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Fault");
            if (fault is null) return null;
            var code = fault.Descendants().FirstOrDefault(e => e.Name.LocalName == "faultcode")?.Value;
            var text = fault.Descendants().FirstOrDefault(e => e.Name.LocalName == "faultstring")?.Value;
            return $"fault {code ?? "?"}: {text ?? "(no faultstring)"}";
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Parses XML with DTDs prohibited (no external entities from a vendor body).</summary>
    public static XDocument ParseXml(ReadOnlyMemory<byte> body)
    {
        using var stream = new MemoryStream(body.ToArray(), writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true
        });
        return XDocument.Load(reader);
    }

    /// <summary>
    /// The useful part of a non-200 body, quoted for a message: a JSON error's label, a SOAP fault, or
    /// the start of the text. Redacted, one line, at most 300 characters.
    /// </summary>
    public static string Describe(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty) return "(empty body)";

        if (TryReadJsonError(body) is { } error)
            return Quote($"status {error.Status?.ToString() ?? "?"} id {error.Id?.ToString() ?? "?"}: {error.Label ?? "(no label)"}");

        if (TryReadSoapFault(body) is { } fault)
            return Quote(fault);

        return Quote(Snippet(body));
    }

    /// <summary>The first ~300 characters of a body as text.</summary>
    public static string Snippet(ReadOnlyMemory<byte> body)
    {
        var take = body.Length > 1200 ? body[..1200] : body;
        return Encoding.UTF8.GetString(take.Span);
    }

    /// <summary>
    /// Vendor text made safe for a log, <c>core.LoadLog</c> or an email: the platform's
    /// <see cref="ErrorTextRedactor"/> (Eurostat has no secret, but the rule applies to every loader),
    /// one line, at most 300 characters.
    /// </summary>
    public static string Quote(string? text)
    {
        var redacted = ErrorTextRedactor.Redact(text).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return redacted.Length <= MaxQuotedChars ? redacted : redacted[..MaxQuotedChars] + "...";
    }
}

/// <summary>
/// A response body already read into memory by <see cref="EurostatBufferingHandler"/>. The API client
/// reads <see cref="Body"/> directly, so a 42 MB body is never copied again.
/// </summary>
internal sealed class EurostatBufferedContent : HttpContent
{
    private readonly byte[] _buffer;
    private readonly int _length;

    public EurostatBufferedContent(byte[] buffer, int length)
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
/// timeout (the Gaslytics pattern). Without it the body would be read after the handler chain
/// returned, i.e. outside the policy: the per-attempt timeout would cover the headers only (a stalled
/// 42 MB body would hang until <c>WorkUnitTimeoutSeconds</c>), and a connection dropped mid-body
/// ("Error while copying content to a stream", D10) would never be retried.
///
/// <para>It also enforces <c>MaxBodyMegabytes</c>: a declared or actual length over the cap throws
/// <see cref="EurostatBodyTooLargeException"/>, which nothing retries. A stream that ends early or
/// drops surfaces as <see cref="HttpRequestException"/>, which the policy retries.</para>
/// </summary>
internal sealed class EurostatBufferingHandler : DelegatingHandler
{
    private const int ChunkBytes = 81_920;
    private readonly long _maxBytes;

    public EurostatBufferingHandler(long maxBytes) => _maxBytes = Math.Max(1, maxBytes);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        try
        {
            var declared = response.Content.Headers.ContentLength;
            if (declared > _maxBytes)
                throw new EurostatBodyTooLargeException(
                    $"the response declares {declared:N0} bytes, over MaxBodyMegabytes ({_maxBytes / (1024 * 1024)} MB)");

            byte[] buffer;
            int length;
            await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                (buffer, length) = declared is { } exact
                    ? await ReadExactAsync(stream, exact, cancellationToken).ConfigureAwait(false)
                    : await ReadBoundedAsync(stream, _maxBytes, cancellationToken).ConfigureAwait(false);
            }

            var content = new EurostatBufferedContent(buffer, length);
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
                throw new EurostatBodyTooLargeException(
                    $"the response body exceeds MaxBodyMegabytes ({maxBytes / (1024 * 1024)} MB)");
            memory.Write(chunk, 0, n);
        }
        return (memory.GetBuffer(), (int)memory.Length);
    }
}
