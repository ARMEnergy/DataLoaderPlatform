using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DataLoader.ERCOT;

/// <summary>
/// One scope's request (design §3.5, P2): the filters in send order, their echo, and the page size. Built
/// per descriptor <c>dataType</c>: DATE bounds <c>yyyy-MM-dd</c>, DATETIME bounds always
/// <c>yyyy-MM-ddTHH:mm:ss</c>. A reversed window is refused client-side (the API would answer an empty
/// 200). No request sends <c>sort</c> or <c>page</c> (§13a item 22).
/// </summary>
internal sealed class ErcotRequest
{
    private ErcotRequest(string path, IReadOnlyList<KeyValuePair<string, string>> filters, int size)
    {
        Path = path;
        Filters = filters;
        Size = size;
    }

    public string Path { get; }
    public IReadOnlyList<KeyValuePair<string, string>> Filters { get; }
    public int Size { get; }

    /// <summary>A range request on <paramref name="field"/> (<c>{field}From</c>/<c>{field}To</c>, both inclusive).</summary>
    public static ErcotRequest Range(string path, string field, string dataType, DateTime from, DateTime to, int size = ErcotSettings.VendorMaxPageSize)
    {
        if (to < from)
            throw new ErcotUnitException(
                $"refused a reversed window {field} {ErcotTime.Iso(from)} > {ErcotTime.Iso(to)} (the API would answer an empty 200).");

        var isDate = string.Equals(dataType, "DATE", StringComparison.OrdinalIgnoreCase);
        if (isDate && (from.TimeOfDay != TimeSpan.Zero || to.TimeOfDay != TimeSpan.Zero))
            throw new ErcotUnitException($"a DATE filter {field} was given a time of day.");

        string Fmt(DateTime d) => isDate ? ErcotTime.Date(d) : ErcotTime.Iso(d);
        return new ErcotRequest(path, new[]
        {
            new KeyValuePair<string, string>($"{field}From", Fmt(from)),
            new KeyValuePair<string, string>($"{field}To", Fmt(to))
        }, Math.Clamp(size, 1, ErcotSettings.VendorMaxPageSize));
    }

    /// <summary>The query string, byte for byte: the filters in order, then <c>size</c>. ':' is left as is.</summary>
    public string QueryString =>
        string.Join("&", Filters.Select(kv => $"{kv.Key}={Escape(kv.Value)}").Append($"size={Size}"));

    public string Uri(string baseUrl) => $"{baseUrl.TrimEnd('/')}/{Path}?{QueryString}";

    public override string ToString() => $"{Path}?{QueryString}";

    private static string Escape(string v) => System.Uri.EscapeDataString(v).Replace("%3A", ":", StringComparison.Ordinal);
}

/// <summary>
/// A unit's time budget for ADDITIONAL requests (archive repairs, the fall-back pair's downloads, a
/// re-request after an empty 200): before each, the elapsed time plus one request's worst case
/// (<c>(RetryCount+1) × HttpTimeoutSeconds</c> + backoff) plus the apply's command timeout must fit
/// <c>WorkUnitTimeoutSeconds</c>. Otherwise the unit fails NOW, naming the last vendor error, rather than
/// dying later as a bare "work unit timed out" that hides it (the EIA lesson).
/// </summary>
internal sealed class ErcotUnitBudget
{
    private readonly ErcotSettings _settings;
    private readonly TimeProvider _time;
    private readonly long _start;

    public ErcotUnitBudget(ErcotSettings settings, TimeProvider time)
    {
        _settings = settings;
        _time = time;
        _start = time.GetTimestamp();
    }

    public TimeSpan Elapsed => _time.GetElapsedTime(_start);

    public void EnsureRoomForAnotherRequest(string what, string? lastVendorError)
    {
        if (_settings.WorkUnitTimeoutSeconds <= 0) return;
        var elapsed = Elapsed.TotalSeconds;
        if (elapsed + ErcotHttp.WorstCaseUnitSeconds(_settings) <= _settings.WorkUnitTimeoutSeconds) return;
        throw new ErcotUnitException(
            $"{what}: repair budget exhausted after {elapsed:N0}s: one more request can take {ErcotHttp.WorstCaseRequestSeconds(_settings):N0}s " +
            $"plus the {_settings.ApplyCommandTimeoutSeconds}s apply, beyond WorkUnitTimeoutSeconds {_settings.WorkUnitTimeoutSeconds}. " +
            $"Last vendor error: {lastVendorError ?? "(none)"}");
    }
}

/// <summary>One archive document (§1.2, §4.3).</summary>
internal sealed record ErcotArchiveDocument(long DocId, string FriendlyName, string PostDatetimeText, DateTime PostDatetime)
{
    public bool IsCsv => FriendlyName.EndsWith("_csv", StringComparison.OrdinalIgnoreCase);
    public bool IsRepeatPosting => FriendlyName.EndsWith("_xhr_csv", StringComparison.OrdinalIgnoreCase);

    /// <summary>The posted time: <c>postDatetime</c> truncated to seconds (§3.3), never the ConstructedName time.</summary>
    public DateTime PostedWall => ErcotTime.TruncateToSecond(PostDatetime);
}

/// <summary>A downloaded archive document's single CSV: its header and data lines.</summary>
internal sealed record ErcotCsvDocument(ErcotArchiveDocument Document, string EntryName, IReadOnlyList<string> Header, IReadOnlyList<string[]> Rows);

/// <summary>
/// GETs against api.ercot.com classified per the status matrix (§4.2, §4.3). HTTP-level retries
/// (408/429/499/5xx/timeouts) happen inside the client's Polly policy; what reaches here is final,
/// except an empty or non-JSON 200 body, which is re-requested up to <c>RetryCount</c> times.
/// </summary>
internal sealed class ErcotApiClient
{
    private const int MaxQuotedChars = 200;

    private readonly HttpClient _http;
    private readonly ErcotSettings _settings;
    private readonly ErcotApiCircuit _circuit;
    private readonly IErcotTokenProvider? _tokens;
    private readonly ILogger _logger;

    public ErcotApiClient(HttpClient http, ErcotSettings settings, ErcotApiCircuit circuit, IErcotTokenProvider? tokens, ILogger logger)
    {
        _http = http;
        _settings = settings;
        _circuit = circuit;
        _tokens = tokens;
        _logger = logger;
    }

    /// <summary>
    /// GETs one data page and validates the envelope: the echo (filters only, §3.5), <c>pageSize</c> and
    /// <c>currentPage</c>, <c>totalPages ≤ 1</c>, and the field set (ER14). The caller streams the rows.
    /// </summary>
    public async Task<ErcotEnvelope> GetDataAsync(
        ErcotRequest request, IReadOnlyList<ErcotField> expectedFields, IReadOnlyCollection<string> allowedExtra, string what,
        CancellationToken ct, ErcotUnitBudget? budget = null)
    {
        var body = await GetBytesAsync(request.Uri(_settings.ApiBaseUrl), what, ct, json: true, budget).ConfigureAwait(false);
        ErcotEnvelope envelope = body.Envelope!;

        AssertEcho(request, envelope, what);
        AssertFields(expectedFields, allowedExtra, envelope, what);
        return envelope;
    }

    /// <summary>A <c>size=1</c> probe's <c>totalRecords</c> (DAM/ASL enumeration, §5.2, §5.4).</summary>
    public async Task<long> ProbeTotalAsync(ErcotRequest request, IReadOnlyList<ErcotField> expectedFields, IReadOnlyCollection<string> allowedExtra,
        string what, CancellationToken ct)
    {
        var envelope = await GetDataAsync(request, expectedFields, allowedExtra, what, ct).ConfigureAwait(false);
        return envelope.TotalRecords;
    }

    /// <summary>
    /// The echo assertion (§3.5): <c>_meta.query.parameters</c> must equal exactly the filters sent — same
    /// key set, each value string-equal. An injected parameter (the NP4-183/NP6-788 "today" default) or
    /// an ignored filter fails the unit with no retry. <c>pageSize</c> must equal the sent size and
    /// <c>currentPage</c> 1 (0 on an empty result); <c>totalPages &gt; 1</c> fails.
    /// </summary>
    public static void AssertEcho(ErcotRequest request, ErcotEnvelope envelope, string what)
    {
        var sent = request.Filters.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var echoed = envelope.Parameters;
        var missing = sent.Keys.Where(k => !echoed.ContainsKey(k)).ToList();
        var injected = echoed.Keys.Where(k => !sent.ContainsKey(k)).ToList();
        var differing = sent.Keys.Where(k => echoed.TryGetValue(k, out var v) && !string.Equals(v, sent[k], StringComparison.Ordinal)).ToList();
        if (missing.Count + injected.Count + differing.Count > 0)
            throw new ErcotUnitException(
                $"{what}: _meta.query.parameters does not echo the request (injected: [{string.Join(", ", injected)}]; " +
                $"ignored: [{string.Join(", ", missing)}]; changed: [{string.Join(", ", differing.Select(k => $"{k}={ErcotValues.Clip(echoed[k])}"))}]). " +
                "An injected default or an ignored filter: not retried.");

        if (envelope.TotalRecords < 0)
            throw new ErcotUnitException($"{what}: _meta.totalRecords is missing.");
        if (envelope.PageSize != request.Size)
            throw new ErcotUnitException($"{what}: _meta.pageSize {envelope.PageSize} differs from the size sent ({request.Size}).");
        var pageOk = envelope.TotalRecords == 0 ? envelope.CurrentPage is 0 or 1 : envelope.CurrentPage == 1;
        if (!pageOk)
            throw new ErcotUnitException($"{what}: _meta.currentPage {envelope.CurrentPage} is not the first page.");
        if (envelope.TotalPages > 1)
            throw new ErcotUnitException(
                $"{what}: totalPages {envelope.TotalPages} > 1 ({envelope.TotalRecords} rows outgrew size {request.Size}); not retried.");
    }

    /// <summary>
    /// The field-set check (ER14): every expected field present; an unknown field fails unless the report's
    /// <c>AllowedExtraFields</c> lists it. Names compare case-insensitively (the mapping is by name).
    /// </summary>
    public static void AssertFields(IReadOnlyList<ErcotField> expected, IReadOnlyCollection<string> allowedExtra, ErcotEnvelope envelope, string what)
    {
        var served = envelope.Fields.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = expected.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = expected.Where(f => !served.Contains(f.Name)).Select(f => f.Name).ToList();
        var extra = envelope.Fields.Select(f => f.Name)
            .Where(n => !known.Contains(n) && !allowedExtra.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count + extra.Count > 0)
            throw new ErcotUnitException(
                $"{what}: the response's fields[] changed (missing: [{string.Join(", ", missing)}]; unknown: [{string.Join(", ", extra)}]). " +
                "A contract change: not retried. A reviewed addition goes into Loaders:ERCOT:AllowedExtraFields.");
        if (envelope.Fields.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != envelope.Fields.Count)
            throw new ErcotUnitException($"{what}: the response's fields[] names a field twice.");
    }

    /// <summary>Lists archive documents posted in [from, to] (both wall-clock, inclusive; §4.3).</summary>
    public async Task<IReadOnlyList<ErcotArchiveDocument>> ListArchiveAsync(
        string emil, DateTime from, DateTime to, string what, CancellationToken ct, ErcotUnitBudget? budget = null)
    {
        var request = ErcotRequest.Range($"archive/{emil.ToLowerInvariant()}", "postDatetime", "DATETIME", from, to, size: 1000);
        var bytes = await GetBytesAsync(request.Uri(_settings.ApiBaseUrl), what, ct, json: false, budget).ConfigureAwait(false);
        // Both bounds are inclusive on the wall-clock second; a document outside them (a filter the vendor
        // ignored) never joins the window's set.
        return ParseArchiveList(bytes.Body, emil, what).Where(d => d.PostedWall >= from && d.PostedWall <= to).ToList();
    }

    internal static IReadOnlyList<ErcotArchiveDocument> ParseArchiveList(byte[] body, string emil, string what)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new ErcotUnitException($"{what}: the archive list is not JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("product", out var product) || !product.TryGetProperty("emilId", out var e) ||
                !string.Equals(e.GetString(), emil, StringComparison.OrdinalIgnoreCase))
                throw new ErcotUnitException($"{what}: the archive list's product.emilId is not {emil}.");

            if (root.TryGetProperty("_meta", out var meta) && meta.TryGetProperty("totalPages", out var pages) &&
                pages.TryGetInt64(out var p) && p > 1)
                throw new ErcotUnitException($"{what}: the archive list has {p} pages at size 1000.");

            var list = new List<ErcotArchiveDocument>();
            if (!root.TryGetProperty("archives", out var archives) || archives.ValueKind == JsonValueKind.Null)
                return list;
            if (archives.ValueKind != JsonValueKind.Array)
                throw new ErcotUnitException($"{what}: the archive list's 'archives' is not an array.");

            foreach (var a in archives.EnumerateArray())
            {
                var docId = a.GetProperty("docId").GetInt64();
                var friendly = a.GetProperty("friendlyName").GetString() ?? string.Empty;
                var posted = a.GetProperty("postDatetime").GetString() ?? string.Empty;
                list.Add(new ErcotArchiveDocument(docId, friendly, posted, ErcotValues.ParseArchivePostDatetime(posted, what)));
            }

            return list;
        }
    }

    /// <summary>
    /// Downloads one archive document (§4.3): good only with <c>Content-Disposition</c>, a body starting
    /// <c>PK</c> and exactly one CSV inside. Anything else fails the unit (retry next run); it is never
    /// recorded as permanently missing.
    /// </summary>
    public async Task<ErcotCsvDocument> DownloadArchiveCsvAsync(
        string emil, ErcotArchiveDocument document, string what, CancellationToken ct, ErcotUnitBudget? budget = null)
    {
        var uri = $"{_settings.ApiBaseUrl.TrimEnd('/')}/archive/{emil.ToLowerInvariant()}?download={document.DocId}";
        // §4.3: a download that fails (a 404 included) fails the UNIT only; it never stops the report.
        var result = await GetBytesAsync(uri, what, ct, json: false, budget, notFoundFailsUnit: true).ConfigureAwait(false);
        if (!result.HasContentDisposition)
            throw new ErcotUnitException($"{what}: archive document {document.DocId} answered without Content-Disposition (not a document).");
        return ReadSingleCsv(result.Body, document, what);
    }

    internal static ErcotCsvDocument ReadSingleCsv(byte[] zipBody, ErcotArchiveDocument document, string what)
    {
        if (zipBody.Length < 2 || zipBody[0] != (byte)'P' || zipBody[1] != (byte)'K')
            throw new ErcotUnitException($"{what}: archive document {document.DocId} is not a zip (no PK signature).");

        try
        {
            using var zip = new ZipArchive(new MemoryStream(zipBody, writable: false), ZipArchiveMode.Read);
            var csvs = zip.Entries.Where(en => en.Length > 0 || !en.FullName.EndsWith('/'))
                .Where(en => en.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)).ToList();
            if (csvs.Count != 1)
                throw new ErcotUnitException($"{what}: archive document {document.DocId} holds {csvs.Count} CSV file(s), not exactly one.");

            using var reader = new StreamReader(csvs[0].Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var header = reader.ReadLine() ?? throw new ErcotUnitException($"{what}: archive document {document.DocId} has an empty CSV.");
            var rows = new List<string[]>();
            string? line;
            while ((line = reader.ReadLine()) is not null)
                if (line.Trim().Length > 0)
                    rows.Add(ErcotValues.SplitCsv(line));
            return new ErcotCsvDocument(document, csvs[0].FullName, ErcotValues.SplitCsv(header), rows);
        }
        catch (InvalidDataException)
        {
            throw new ErcotUnitException($"{what}: archive document {document.DocId} is a corrupt zip.");
        }
    }

    private sealed record Fetched(byte[] Body, bool HasContentDisposition, ErcotEnvelope? Envelope);

    private async Task<Fetched> GetBytesAsync(
        string uri, string what, CancellationToken ct, bool json, ErcotUnitBudget? budget = null, bool notFoundFailsUnit = false)
    {
        var attempts = Math.Max(0, _settings.RetryCount) + 1;
        string? transient = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // A re-request after an empty or non-JSON 200 is an ADDITIONAL request: it must fit the unit's budget.
            if (attempt > 1) budget?.EnsureRoomForAnotherRequest(what, $"HTTP 200 with {transient}");
            _logger.LogDebug("ERCOT GET {Uri}", uri);

            byte[] body;
            bool disposition;
            using (var response = await _http.GetAsync(uri, ct).ConfigureAwait(false))
            {
                if (response.StatusCode != HttpStatusCode.OK)
                    await ThrowForStatusAsync(response, what, ct, notFoundFailsUnit).ConfigureAwait(false);
                body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                disposition = response.Content.Headers.ContentDisposition is not null;
            }

            if (!json) return new Fetched(body, disposition, null);

            try
            {
                return new Fetched(body, disposition, ErcotEnvelope.Open(body));
            }
            catch (ErcotEnvelopeException ex) when (ex.Transient)
            {
                transient = ex.Message;
                _logger.LogWarning("ERCOT {What}: HTTP 200 with {Problem}; re-requesting ({Attempt}/{Attempts})", what, ex.Message, attempt, attempts);
            }
            catch (ErcotEnvelopeException ex)
            {
                throw new ErcotUnitException($"{what}: {ex.Message}; not retried.");
            }
        }

        throw new ErcotUnitException($"{what}: HTTP 200 with {transient} on all {attempts} attempt(s) (truncated); retried next run.");
    }

    private async Task ThrowForStatusAsync(HttpResponseMessage response, string what, CancellationToken ct, bool notFoundFailsUnit)
    {
        var status = (int)response.StatusCode;
        var quoted = await QuoteAsync(response, ct).ConfigureAwait(false);
        var tail = string.IsNullOrEmpty(quoted) ? string.Empty : $": {quoted}";
        // Once the circuit is open the policy stops retrying, so the attempt count is not "RetryCount + 1".
        var attempts = _circuit.IsOpen
            ? $"; retries stopped because the api.ercot.com circuit opened ({_circuit.Reason})"
            : $" after the retry policy (up to {_settings.RetryCount + 1} attempts)";

        throw status switch
        {
            400 => new ErcotUnitException($"{what}: HTTP 400 (malformed request: a bad date, an unknown parameter, a page past the end){tail}; not retried."),
            401 => new ErcotRunStopException($"{what}: HTTP 401 after a token refresh; the run stops."),
            403 => new ErcotRunStopException($"{what}: HTTP 403 (subscription refused); the run stops."),
            404 when notFoundFailsUnit => new ErcotUnitException($"{what}: HTTP 404 on an archive download{tail}; the unit fails and retries next run."),
            404 => new ErcotReportStopException($"{what}: HTTP 404 (wrong path){tail}; the report stops for this run."),
            429 => new ErcotUnitException($"{what}: HTTP 429{attempts}{tail}."),
            _ when status is 408 or 499 or >= 500 => new ErcotUnitException(
                $"{what}: HTTP {status}{attempts}{tail}; retried next run."),
            >= 300 and < 400 => new ErcotUnitException($"{what}: HTTP {status} (a redirect, not followed){tail}."),
            _ => new ErcotUnitException($"{what}: HTTP {status}{tail}.")
        };
    }

    /// <summary>The body's start, redacted (ErrorTextRedactor plus the ERCOT secrets), for a failure message.</summary>
    private async Task<string> QuoteAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (text.Length > MaxQuotedChars) text = text[..MaxQuotedChars] + "...";
            return ErcotHttp.Redact(text, _settings, _tokens?.CurrentToken);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }
}
