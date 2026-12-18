using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace DataLoader.ERCOT;

/// <summary>One MIS document of an annual report (API §2.1). Every field is the list's text, verbatim.</summary>
internal sealed record MisDocument(
    long DocId,
    string FriendlyName,
    string ConstructedName,
    string PublishDateText,
    long? ContentSize,
    int Year,
    DateTime PublishedWall)
{
    /// <summary>The R1 version token's time: <c>ConstructedName</c>'s <c>yyyyMMddHHmmssfff</c> (§5.6).</summary>
    public string PubToken => PublishedWall.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
}

/// <summary>
/// MIS (www.ercot.com) document lists and downloads (design §4.4). MIS answers HTTP 200 for EVERY
/// failure, so each answer is judged by its content: a list is good only with
/// <c>ListDocsByRptTypeRes.DocumentList</c> holding documents; a download only with
/// <c>Content-Disposition</c>, a <c>PK</c> body and the listed size.
/// </summary>
internal sealed class ErcotMisClient
{
    private static readonly Regex ConstructedNamePattern = new(
        @"^(?<prefix>[A-Za-z]+)\.(?<type>\d{8})\.(?<duns>\d{16})\.(?<date>\d{8})\.(?<time>\d{9})\.(?<friendly>.+)\.zip$",
        RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly ErcotSettings _settings;
    private readonly ILogger _logger;

    public ErcotMisClient(HttpClient http, ErcotSettings settings, ILogger logger)
    {
        _http = http;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>
    /// The annual report's document list. Throws <see cref="ErcotMisUnavailableException"/> for HTML /
    /// 503 (maintenance: skip the report this run) and <see cref="ErcotUnitException"/> for a
    /// <c>ResponseFaultList</c>, an empty list or a missing year (wrong id: the report fails).
    /// </summary>
    public async Task<IReadOnlyList<MisDocument>> GetAnnualDocumentsAsync(ErcotReport report, DateTime today, CancellationToken ct)
    {
        var uri = $"{_settings.MisBaseUrl.TrimEnd('/')}/misapp/servlets/IceDocListJsonWS?reportTypeId={report.ReportTypeId}";
        byte[] body;
        try
        {
            using var response = await _http.GetAsync(uri, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable || (int)response.StatusCode >= 500)
                throw new ErcotMisUnavailableException($"MIS doc list {report.ReportTypeId}: HTTP {(int)response.StatusCode} (maintenance)");
            if (response.StatusCode != HttpStatusCode.OK)
                throw new ErcotUnitException($"MIS doc list {report.ReportTypeId}: HTTP {(int)response.StatusCode}.");
            body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ErcotMisUnavailableException($"MIS doc list {report.ReportTypeId}: {ex.GetType().Name} (unreachable)");
        }
        catch (Exception ex) when (ex is Polly.Timeout.TimeoutRejectedException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // The doc list's own budget (60 s, one retry) ran out: maintenance-like, the report is skipped (§4.4).
            throw new ErcotMisUnavailableException(
                $"MIS doc list {report.ReportTypeId}: no answer within {ErcotHttp.DocListTimeoutSeconds}s on {ErcotHttp.DocListRetryCount + 1} attempt(s)");
        }

        return ParseAnnualList(body, report, today);
    }

    internal static IReadOnlyList<MisDocument> ParseAnnualList(byte[] body, ErcotReport report, DateTime today)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            // HTML from a maintenance page (API §2.3): not a failure, the report is skipped.
            throw new ErcotMisUnavailableException($"MIS doc list {report.ReportTypeId}: the body is not JSON (maintenance page)");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ErcotUnitException($"MIS doc list {report.ReportTypeId}: the body is not a JSON object.");
            if (root.TryGetProperty("ResponseFaultList", out _))
                throw new ErcotUnitException($"MIS doc list {report.ReportTypeId}: a ResponseFaultList (the request was refused).");
            if (!root.TryGetProperty("ListDocsByRptTypeRes", out var res) || !res.TryGetProperty("DocumentList", out var list) ||
                list.ValueKind != JsonValueKind.Array)
                throw new ErcotUnitException($"MIS doc list {report.ReportTypeId}: no ListDocsByRptTypeRes.DocumentList.");
            if (list.GetArrayLength() == 0)
                throw new ErcotUnitException(
                    $"MIS doc list {report.ReportTypeId}: an EMPTY list. An annual list always holds every year, so this is a wrong id, not 'nothing yet'.");

            var docs = new List<MisDocument>();
            foreach (var item in list.EnumerateArray())
            {
                var d = item.TryGetProperty("Document", out var inner) ? inner : item;
                docs.Add(ParseDocument(d, report));
            }

            // ≥ 1 document per year from the first listed year to the current year − 1 (§4.4).
            var years = docs.Select(x => x.Year).ToHashSet();
            for (var y = years.Min(); y <= today.Year - 1; y++)
                if (!years.Contains(y))
                    throw new ErcotUnitException($"MIS doc list {report.ReportTypeId}: no document for {y} (listed {years.Min()}..{years.Max()}).");

            return docs.OrderBy(x => x.Year).ThenBy(x => x.DocId).ToList();
        }
    }

    private static MisDocument ParseDocument(JsonElement d, ErcotReport report)
    {
        string S(string name) =>
            d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

        var what = $"MIS doc list {report.ReportTypeId}";
        if (!long.TryParse(S("DocID"), NumberStyles.None, CultureInfo.InvariantCulture, out var docId))
            throw new ErcotUnitException($"{what}: a document has no numeric DocID.");

        var friendly = S("FriendlyName");
        var m = Regex.Match(friendly, $"^{Regex.Escape(report.MisPrefix)}_(?<y>\\d{{4}})$");
        if (!m.Success)
            throw new ErcotUnitException($"{what}: FriendlyName '{ErcotValues.Clip(friendly)}' is not {report.MisPrefix}_<year>.");
        var year = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);

        var constructed = S("ConstructedName");
        var wall = ParseConstructedName(constructed, report.ReportTypeId, friendly, what);
        long? size = long.TryParse(S("ContentSize"), NumberStyles.None, CultureInfo.InvariantCulture, out var cs) ? cs : null;
        return new MisDocument(docId, friendly, constructed, S("PublishDate"), size, year, wall);
    }

    /// <summary>
    /// <c>{Prefix}.{8-digit type}.{16-digit DUNS}.{yyyyMMdd}.{HHmmssfff}.{FriendlyName}.zip</c> → the Central
    /// wall-clock publish time (§3.4). This, never <c>PublishDate</c>, is the version time.
    /// </summary>
    public static DateTime ParseConstructedName(string constructed, int reportTypeId, string friendlyName, string what)
    {
        var m = ConstructedNamePattern.Match(constructed);
        if (!m.Success)
            throw new ErcotUnitException($"{what}: ConstructedName '{ErcotValues.Clip(constructed, 120)}' does not match Prefix.type.DUNS.yyyyMMdd.HHmmssfff.Name.zip.");
        if (int.Parse(m.Groups["type"].Value, CultureInfo.InvariantCulture) != reportTypeId)
            throw new ErcotUnitException($"{what}: ConstructedName names report type {m.Groups["type"].Value}, not {reportTypeId}.");
        if (!string.Equals(m.Groups["friendly"].Value, friendlyName, StringComparison.Ordinal))
            throw new ErcotUnitException($"{what}: ConstructedName's friendly name differs from FriendlyName '{friendlyName}'.");
        if (!DateTime.TryParseExact(m.Groups["date"].Value + m.Groups["time"].Value, "yyyyMMddHHmmssfff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
            throw new ErcotUnitException($"{what}: ConstructedName time '{m.Groups["date"].Value}.{m.Groups["time"].Value}' is not a time.");
        return wall;
    }

    /// <summary>
    /// <c>PublishDate</c>'s WALL-CLOCK part vs the <c>ConstructedName</c> time: a warning above 10 s
    /// (they differ by ~2 s). The offset is TODAY's, not the publication's (API §2.4), so the text is never
    /// converted to an instant, never a key and never a change detector; it is stored verbatim.
    /// </summary>
    public static string? PublishDateWarning(MisDocument doc)
    {
        var text = doc.PublishDateText;
        if (text.Length < 19 ||
            !DateTime.TryParseExact(text[..19], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
            return $"PublishDate '{ErcotValues.Clip(text)}' has no wall-clock part";
        var diff = Math.Abs((wall - doc.PublishedWall).TotalSeconds);
        return diff > 10 ? $"PublishDate wall-clock {text[..19]} differs from the ConstructedName time by {diff:N0}s" : null;
    }

    /// <summary>
    /// Downloads a document (§4.4): good only with <c>Content-Disposition</c>, a <c>PK</c> body and, when
    /// listed, size = <c>ContentSize</c>. The 105-byte XML or any non-zip body fails the unit (retry next
    /// run): never a permanent "not found" (D1).
    /// </summary>
    public async Task<byte[]> DownloadAsync(MisDocument doc, string what, CancellationToken ct)
    {
        var uri = $"{_settings.MisBaseUrl.TrimEnd('/')}/misdownload/servlets/mirDownload?doclookupId={doc.DocId}";
        using var response = await _http.GetAsync(uri, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new ErcotUnitException($"{what}: MIS download of DocID {doc.DocId} answered HTTP {(int)response.StatusCode}; retried next run.");

        var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        CheckDownload(body, response.Content.Headers.ContentDisposition is not null, doc, what);
        return body;
    }

    internal static void CheckDownload(byte[] body, bool hasContentDisposition, MisDocument doc, string what)
    {
        var isZip = body.Length >= 2 && body[0] == (byte)'P' && body[1] == (byte)'K';
        if (!hasContentDisposition || !isZip)
        {
            var hint = !isZip && body.Length < 400
                ? $" (a {body.Length}-byte non-zip body: '{ErcotValues.Clip(System.Text.Encoding.UTF8.GetString(body).Replace('\n', ' '), 120)}')"
                : string.Empty;
            throw new ErcotUnitException(
                $"{what}: MIS DocID {doc.DocId} did not answer a document{hint}; retried next run, never recorded as missing.");
        }

        if (doc.ContentSize is { } size && size != body.Length)
            throw new ErcotUnitException($"{what}: MIS DocID {doc.DocId} is {body.Length} bytes, the list says {size}; retried next run.");
    }
}
