using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace DataLoader.SoCalGas.Tests;

// CODE_TESTER kit: deterministic, offline fakes and builders. No network, no database: every HTTP answer comes
// from Transport, every write lands in FakeScopeWriter, every load-log row in FakeLoadLog.

/// <summary>Paths, fixtures, settings and clocks.</summary>
internal static class Kit
{
    public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static Kit() => SoCalGasDescriptors.RegisterEncodings();

    public static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DataLoaderPlatform.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }
    }

    public static string SqlDirectory => Path.Combine(RepoRoot, "sql", "SoCalGas");
    public static string AppSettings => Path.Combine(RepoRoot, "src", "DataLoader.Host", "appsettings.json");

    public static string FixturePath(string relative) => Path.Combine(AppContext.BaseDirectory, "Fixtures", relative);

    /// <summary>A fixture's bytes, gunzipped when it ends in <c>.gz</c>.</summary>
    public static byte[] Fixture(string relative)
    {
        var bytes = File.ReadAllBytes(FixturePath(relative));
        if (!relative.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) return bytes;
        using var input = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    public static DateTime D(string iso) => DateTime.ParseExact(iso, "yyyy-MM-dd", Inv);

    /// <summary>Every saved Daily Operations data page: (fixture, page E from its name).</summary>
    public static IReadOnlyList<(string File, DateTime Page)> OpsPages() =>
        Directory.GetFiles(FixturePath("ops"), "dailyops_*.html.gz")
            .Select(Path.GetFileName)
            .Select(f => ("ops/" + f!, D(Regex.Match(f!, @"dailyops_(\d{4}-\d{2}-\d{2})").Groups[1].Value)))
            .OrderBy(x => x.Item2)
            .ToList();

    /// <summary>Every saved ledger body: (fixture, F, L from its name).</summary>
    public static IReadOnlyList<(string File, DateTime From, DateTime To)> LedgerBodies() =>
        Directory.GetFiles(FixturePath("maint"), "maint_*.html.gz")
            .Select(Path.GetFileName)
            .Select(f => (f!, Regex.Match(f!, @"maint_(\d{4}-\d{2}-\d{2})_(\d{4}-\d{2}-\d{2})")))
            .Select(x => ("maint/" + x.Item1, D(x.Item2.Groups[1].Value), D(x.Item2.Groups[2].Value)))
            .OrderBy(x => x.Item2)
            .ToList();

    public static string OpsFile(DateTime e) => $"ops/dailyops_{e:yyyy-MM-dd}.html.gz";
    public static string LedgerFile(DateTime from, DateTime to) => $"maint/maint_{from:yyyy-MM-dd}_{to:yyyy-MM-dd}.html.gz";

    /// <summary>A UTF-8 Daily Operations page as the loader decodes it.</summary>
    public static string OpsHtml(string file) => Encoding.UTF8.GetString(Fixture(file));

    /// <summary>A ledger page decoded by its own charset (ISO-8859-4).</summary>
    public static string LedgerHtml(string file) => Encoding.GetEncoding("iso-8859-4").GetString(Fixture(file));

    /// <summary>Settings for reader and pipeline tests: both pages, the design's probe hours, no backoff, no pacing.</summary>
    public static SoCalGasSettings Settings(Action<SoCalGasSettings>? tweak = null)
    {
        var s = new SoCalGasSettings
        {
            ConnectionString = "Server=unit-test-no-such-host;Database=SoCalGas;Integrated Security=SSPI;",
            EnabledEndpoints = new List<string> { "daily-operations", "maintenance" },
            MaintenanceProbeHoursCentral = Enumerable.Range(6, 18).ToList(),
            RetryDelayMs = 0,
            MinRequestIntervalMs = 0
        };
        tweak?.Invoke(s);
        return s;
    }

    public static readonly Guid RunId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    /// <summary>A US Central wall clock → UTC.</summary>
    public static DateTime Utc(DateTime central) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(central, DateTimeKind.Unspecified), DataLoader.Core.Dispatcher.CentralTime.Zone);

    /// <summary>A run context from Central wall clocks; <paramref name="slotCentral"/> null = no dispatcher slot.</summary>
    public static LoaderRunContext Context(
        DateTime startCentral, DateTime? slotCentral = null, Guid? runId = null, DateTime? dateFrom = null, CancellationToken ct = default) => new()
    {
        RunId = runId ?? RunId,
        StartedAtUtc = Utc(startCentral),
        ScheduledAt = slotCentral is null ? null : new DateTimeOffset(Utc(slotCentral.Value), TimeSpan.Zero),
        DateFrom = dateFrom,
        CancellationToken = ct
    };

    public static SoCalGasWindows Windows(SoCalGasSettings s, DateTime startCentral, DateTime? slotCentral = null) =>
        new(s, Context(startCentral, slotCentral));
}

/// <summary>Daily Operations bodies: real pages, re-stamped for another gas day, and targeted edits.</summary>
internal static class Ops
{
    public static readonly DateTime TemplateDay = new(2026, 12, 15);

    public static string Template => Kit.OpsHtml(Kit.OpsFile(TemplateDay));

    /// <summary>
    /// The real 2026-12-15 page re-stamped for page <paramref name="e"/>: every date of E0−1..E0+3 (hidden input,
    /// header columns, the stamp) moves by E − E0; nothing else changes.
    /// </summary>
    public static string For(DateTime e, string? template = null, DateTime? templateDay = null)
    {
        var e0 = templateDay ?? TemplateDay;
        var shift = (e.Date - e0).Days;
        return Regex.Replace(template ?? Template, @"\b(\d{2})/(\d{2})/(\d{4})\b", m =>
        {
            var d = DateTime.ParseExact(m.Value, "MM/dd/yyyy", Kit.Inv);
            return d >= e0.AddDays(-1) && d <= e0.AddDays(3) ? d.AddDays(shift).ToString("MM/dd/yyyy", Kit.Inv) : m.Value;
        });
    }

    /// <summary>Replaces one cell's <c>realValue</c> (the hashed value).</summary>
    public static string SetRealValue(string html, string rowId, string role, string value)
    {
        var at = html.IndexOf($"id=\"{rowId}_{role}\"", StringComparison.Ordinal);
        if (at < 0) throw new InvalidOperationException($"no cell {rowId}_{role}");
        var rv = html.IndexOf("realValue=\"", at, StringComparison.Ordinal) + "realValue=\"".Length;
        var end = html.IndexOf('"', rv);
        return html[..rv] + value + html[end..];
    }

    public static string RealValue(string html, string rowId, string role)
    {
        var at = html.IndexOf($"id=\"{rowId}_{role}\"", StringComparison.Ordinal);
        var rv = html.IndexOf("realValue=\"", at, StringComparison.Ordinal) + "realValue=\"".Length;
        return html[rv..html.IndexOf('"', rv)];
    }

    /// <summary>The whole <c>&lt;tr&gt;</c> of one data row.</summary>
    public static (int Start, int End) RowSpan(string html, string rowId)
    {
        var at = html.IndexOf($"<td id=\"{rowId}\"", StringComparison.Ordinal);
        var start = html.LastIndexOf("<tr", at, StringComparison.Ordinal);
        var end = html.IndexOf("</tr>", at, StringComparison.Ordinal) + "</tr>".Length;
        return (start, end);
    }

    public static string RemoveRow(string html, string rowId)
    {
        var (s, e) = RowSpan(html, rowId);
        return html[..s] + html[e..];
    }

    /// <summary>Adds a copy of <paramref name="rowId"/>'s row under a new id (an unknown vendor row).</summary>
    public static string DuplicateRowAs(string html, string rowId, string newId)
    {
        var (s, e) = RowSpan(html, rowId);
        var row = html[s..e].Replace($"id=\"{rowId}", $"id=\"{newId}", StringComparison.Ordinal);
        return html[..e] + "\n" + row + html[e..];
    }

    public static byte[] Bytes(string html) => Encoding.UTF8.GetBytes(html);
}

/// <summary>A synthetic but grammar-exact maintenance ledger page (the real pages' markup), for edge cases the saved pages lack.</summary>
internal sealed class LedgerBuilder
{
    private readonly Dictionary<(byte Point, DateTime Day), Cell> _cells = new();

    public LedgerBuilder(DateTime from, DateTime to, string lastPublished = "12/14/2026 12:21 PM PCT")
    {
        From = from;
        To = to;
        LastPublished = lastPublished;
    }

    public DateTime From { get; }
    public DateTime To { get; }
    public string LastPublished { get; set; }

    /// <summary>Overrides the date labels written to the page (to simulate drift); null = the real labels.</summary>
    public Func<DateTime, string>? LabelOverride { get; set; }

    /// <summary>Appended verbatim inside the script (for grammar tests).</summary>
    public string ExtraScript { get; set; } = string.Empty;

    public sealed class Cell
    {
        public decimal Firm { get; set; }
        public List<(string Id, decimal Reduction, string Descr)> Events { get; } = new();
        public string? AvailableText { get; set; }
        public string? ReductionText { get; set; }
        public string? CommentText { get; set; }
        public bool OmitSentinel { get; set; }
        public bool OmitEmptyPlaceholder { get; set; }
    }

    public IEnumerable<DateTime> Days => Enumerable.Range(0, (To - From).Days + 1).Select(i => From.AddDays(i));

    public Cell this[byte point, DateTime day]
    {
        get
        {
            if (!_cells.TryGetValue((point, day), out var c))
                _cells[(point, day)] = c = new Cell { Firm = SoCalGasDescriptors.Points[point - 1].IsHeader ? 0 : 100_000 + point * 1_000 };
            return c;
        }
    }

    public LedgerBuilder Event(byte point, DateTime day, string id, decimal reduction, string descr = "Maintenance")
    {
        this[point, day].Events.Add((id, reduction, descr));
        return this;
    }

    private static string N(decimal d) => d.ToString("#,##0", Kit.Inv);
    private string Label(DateTime d) => LabelOverride?.Invoke(d) ?? d.ToString("MMM dd", Kit.Inv);

    public string Build()
    {
        var sb = new StringBuilder();
        sb.Append("<html><body>\n<div class=\"caption\">Last Published Date: ").Append(LastPublished).Append("</div>\n");
        sb.Append("<table class=\"ledger_table sticky-first-2-column sticky-header border-start-0\">\n<thead>\n<tr>\n");
        sb.Append("<th class=\"p-0 border-end-0\"></th>\n<th><br></th>\n");
        foreach (var d in Days) sb.Append("<th>").Append(Label(d)).Append("</th>\n");
        sb.Append("</tr>\n<thead>\n<tbody>\n");

        foreach (var p in SoCalGasDescriptors.Points)
        {
            sb.Append($"<tr colspan=\"10\" id=\"maintStyle{p.PointNo}\" name=\"maintStyle{p.PointNo}\">\n<td class=\"maintStyle{p.PointNo}\"></td>\n");
            sb.Append("<td class=\"ledger_data\" style=\"vertical-align:middle;\">&nbsp;&nbsp;")
              .Append(WebUtility.HtmlEncode(p.Label).Replace(" ", "&nbsp;", StringComparison.Ordinal)).Append("</td>\n");
            foreach (var d in Days)
            {
                var c = this[p.PointNo, d];
                var sum = c.Events.Sum(e => e.Reduction);
                string available, reduction, comment;
                if (p.IsHeader)
                {
                    available = c.AvailableText ?? string.Empty;
                    reduction = c.ReductionText ?? string.Empty;
                    comment = c.CommentText ?? "  ";
                }
                else
                {
                    available = c.AvailableText ?? N(Math.Max(0m, c.Firm - sum));
                    reduction = c.ReductionText ?? (sum > 0 ? $"<span class=\"negative_number\">({N(sum)})</span>" : string.Empty);
                    comment = c.CommentText ?? (sum > 0 ? N(sum) + "  " : "  ");
                }

                sb.Append($"<td id=\"mi-data-cell\" class=\"\" title=\"{Label(d)} - {p.Label}\" align=\"center\" onclick=\"showReductionDetailsPanel(this,'{p.PointNo}','{Label(d)}', '{(p.IsHeader ? "Y" : "N")}');\" >\n");
                sb.Append($"<a href =\"javascript:void(0);\" id = \"d$1\"><div class=\"mi_data\" id=\"{p.PointNo}_{Label(d)}\">\n");
                sb.Append($"<!-- {comment} -->\n<div class=\"mi-available-cap-value\">{available}</div>\n<div class=\"mi-reduction-value\">{reduction}</div>\n");
                sb.Append("</div></a>\n</td>\n");
            }
            sb.Append("</tr>\n");
        }

        sb.Append("</tbody>\n</table>\n<script>\n");
        foreach (var p in SoCalGasDescriptors.Points)
        {
            var label = p.Label.Replace("'", "\\'", StringComparison.Ordinal);
            sb.Append($"maintData.capacity['{p.PointNo}']={{head:'{label}',subhead:'{label}',\n");
            foreach (var d in Days)
            {
                var c = this[p.PointNo, d];
                var reductions = c.Events.Select(e => e.Reduction.ToString(Kit.Inv)).ToList();
                var descr = c.Events.Select(e => "'" + e.Descr.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\n", "\\n") + "'").ToList();
                var ids = c.Events.Select(e => "'" + e.Id + "'").ToList();
                if (c.Events.Count == 0 && !c.OmitEmptyPlaceholder)
                {
                    reductions.Add("0");
                    descr.Add("''");
                    ids.Add("''");
                }
                if (!c.OmitSentinel)
                {
                    reductions.Add("0");
                    descr.Add("''");
                    ids.Add("''");
                }

                sb.Append($"'{Label(d)}':{{flowDate:'{Label(d)}',firmCapacity:'{c.Firm.ToString(Kit.Inv)}',\n");
                sb.Append("'reductions':[\n").Append(string.Join(",\n", reductions)).Append("],'descr':[\n")
                  .Append(string.Join(",\n", descr)).Append("],'event':[\n").Append(string.Join(",\n", ids)).Append("],\n},\n");
            }
            sb.Append("};\n");
        }
        sb.Append(ExtraScript).Append("</script>\n</body></html>\n");
        return sb.ToString();
    }

    public byte[] Bytes()
    {
        SoCalGasDescriptors.RegisterEncodings();
        return Encoding.GetEncoding("iso-8859-4").GetBytes(Build());
    }
}

/// <summary>What one request carried.</summary>
internal sealed record SentRequest(string Url, string? UserAgent, string? AcceptEncoding);

/// <summary>
/// The socket stand-in: answers by URL (a queue per URL, the last answer repeating; else <see cref="Fallback"/>; else
/// 404 "unrouted"), records every request in order, and stamps <c>response.RequestMessage</c> as SocketsHttpHandler does.
/// </summary>
internal sealed class Transport : HttpMessageHandler
{
    private readonly Dictionary<string, List<Func<HttpResponseMessage>>> _routes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);

    public Transport(List<string>? events = null) => Events = events ?? new List<string>();

    public List<string> Events { get; }
    public List<SentRequest> Sent { get; } = new();
    public List<string> Unrouted { get; } = new();

    public IReadOnlyList<string> Requests
    {
        get { lock (Sent) return Sent.Select(s => s.Url).ToList(); }
    }

    public Func<string, HttpResponseMessage?>? Fallback { get; set; }

    public Transport Route(string url, params Func<HttpResponseMessage>[] answers)
    {
        lock (_routes)
        {
            if (!_routes.TryGetValue(url, out var list)) _routes[url] = list = new List<Func<HttpResponseMessage>>();
            list.AddRange(answers);
        }
        return this;
    }

    public Transport Reroute(string url, params Func<HttpResponseMessage>[] answers)
    {
        lock (_routes)
        {
            _routes.Remove(url);
            _calls.Remove(url);
        }
        return Route(url, answers);
    }

    public int Count(string url) => Requests.Count(r => r == url);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        await Task.Yield();
        var url = request.RequestUri!.ToString();
        lock (Sent)
        {
            Sent.Add(new SentRequest(url,
                request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : null,
                request.Headers.AcceptEncoding.ToString() is { Length: > 0 } ae ? ae : null));
            lock (Events) Events.Add("GET " + Urls.Describe(url));
        }

        Func<HttpResponseMessage>? answer = null;
        lock (_routes)
        {
            if (_routes.TryGetValue(url, out var answers) && answers.Count > 0)
            {
                var n = _calls.TryGetValue(url, out var c) ? c : 0;
                _calls[url] = n + 1;
                answer = answers[Math.Min(n, answers.Count - 1)];
            }
        }

        var response = answer?.Invoke() ?? Fallback?.Invoke(url);
        if (response is null)
        {
            lock (Unrouted) Unrouted.Add(url);
            response = Res.Html(Encoding.UTF8.GetBytes("unrouted in test"), status: 404);
        }

        response.RequestMessage = request;
        return response;
    }
}

/// <summary>The two Envoy URLs exactly as the loader builds them.</summary>
internal static class Urls
{
    public const string Base = "https://www.socalgas-envoy.com/";
    public const string OpsPrefix = Base + "Public/ViewExternalDailyOperations.getDailyOperation?estimateDate=";
    public const string LedgerPrefix = Base + "Public/ViewExternalSystemMaintenance.getMaintenanceImpactLedger?fromDate=";

    public static string Ops(DateTime e) => OpsPrefix + e.ToString("MM/dd/yyyy", Kit.Inv);

    public static string Ledger(DateTime from, DateTime to) =>
        $"{LedgerPrefix}{from.ToString("MM/dd/yyyy", Kit.Inv)}&toDate={to.ToString("MM/dd/yyyy", Kit.Inv)}";

    public static string Floor => Ops(new DateTime(2000, 1, 1));

    public static DateTime? OpsDay(string url) =>
        url.StartsWith(OpsPrefix, StringComparison.Ordinal)
            ? DateTime.ParseExact(url[OpsPrefix.Length..], "MM/dd/yyyy", Kit.Inv)
            : null;

    public static (DateTime From, DateTime To)? LedgerRange(string url)
    {
        if (!url.StartsWith(LedgerPrefix, StringComparison.Ordinal)) return null;
        var m = Regex.Match(url, @"fromDate=(\d{2}/\d{2}/\d{4})&toDate=(\d{2}/\d{2}/\d{4})");
        return (DateTime.ParseExact(m.Groups[1].Value, "MM/dd/yyyy", Kit.Inv), DateTime.ParseExact(m.Groups[2].Value, "MM/dd/yyyy", Kit.Inv));
    }

    public static string Describe(string url) =>
        OpsDay(url) is { } e ? $"ops {e:yyyy-MM-dd}"
        : LedgerRange(url) is { } r ? $"maint {r.From:yyyy-MM-dd}..{r.To:yyyy-MM-dd}"
        : url;
}

/// <summary>Response builders. Charsets mirror the saved headers (Daily Operations UTF-8, ledger ISO-8859-4, msg:6006 ISO-8859-1).</summary>
internal static class Res
{
    public static HttpResponseMessage Html(byte[] body, string? charset = "UTF-8", int status = 200)
    {
        var content = new ByteArrayContent(body);
        content.Headers.TryAddWithoutValidation("Content-Type", charset is null ? "text/html" : $"text/html; charset={charset}");
        return new HttpResponseMessage((HttpStatusCode)status) { Content = content };
    }

    public static HttpResponseMessage OpsPage(DateTime e) => Html(Ops.Bytes(Ops.For(e)));
    public static HttpResponseMessage OpsPage(string html) => Html(Ops.Bytes(html));

    public static HttpResponseMessage NotPublished() => Html(Kit.Fixture("ops/msg6006_2026-12-17.html"), "ISO-8859-1");
    public static HttpResponseMessage BeforeFloor() => Html(Kit.Fixture("ops/msg24526_2015-01-01.html"), "UTF-8");
    public static HttpResponseMessage Malformed() => Html(Kit.Fixture("ops/msg6007_abc.html"), "UTF-8");

    public static HttpResponseMessage Ledger(byte[] body) => Html(body, "ISO-8859-4");

    public static HttpResponseMessage Ledger(LedgerBuilder b) => Ledger(b.Bytes());

    public static HttpResponseMessage Status(int status, string body = "x", bool retryAfter = false, string? location = null)
    {
        var r = Html(Encoding.UTF8.GetBytes(body), "UTF-8", status);
        if (retryAfter) r.Headers.TryAddWithoutValidation("Retry-After", "120");
        if (location is not null) r.Headers.Location = new Uri(location);
        return r;
    }

    public static SoCalGasResponse Response(byte[] body, string? charset, DateTimeOffset? at = null, int status = 200) =>
        new(status, body, "text/html", charset, false, null, at ?? new DateTimeOffset(2026, 12, 16, 4, 20, 0, TimeSpan.Zero));
}

/// <summary>A body that declares more bytes than it sends (a connection dropped mid-body).</summary>
internal sealed class ShortContent : HttpContent
{
    private readonly byte[] _sent;
    private readonly long _declared;

    public ShortContent(byte[] sent, long declared)
    {
        _sent = sent;
        _declared = declared;
        Headers.TryAddWithoutValidation("Content-Type", "text/html; charset=UTF-8");
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(_sent, 0, _sent.Length);

    protected override bool TryComputeLength(out long length)
    {
        length = _declared;
        return true;
    }
}

/// <summary>A body that sends a prefix and then drops the connection (an IOException mid-read).</summary>
internal sealed class DroppingContent : HttpContent
{
    private readonly byte[] _prefix;

    public DroppingContent(byte[] prefix)
    {
        _prefix = prefix;
        Headers.TryAddWithoutValidation("Content-Type", "text/html; charset=UTF-8");
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();

    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Dropping(_prefix));

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    private sealed class Dropping : Stream
    {
        private readonly byte[] _prefix;
        private bool _sent;
        public Dropping(byte[] prefix) => _prefix = prefix;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_sent) throw new IOException("The response ended prematurely.");
            _sent = true;
            var n = Math.Min(buffer.Length, _prefix.Length);
            _prefix.AsSpan(0, n).CopyTo(buffer.Span);
            return ValueTask.FromResult(n);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>An endless stream of '0' bytes (the 223 MB all-zero ledger shape), counting what was read.</summary>
internal sealed class EndlessZeroContent : HttpContent
{
    public long BytesServed;

    public EndlessZeroContent() => Headers.TryAddWithoutValidation("Content-Type", "text/html; charset=ISO-8859-4");

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();

    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Zeros(this));

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    private sealed class Zeros : Stream
    {
        private readonly EndlessZeroContent _owner;
        public Zeros(EndlessZeroContent owner) => _owner = owner;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_owner.BytesServed > 300L * 1024 * 1024) return 0;   // a hard stop for a broken test
            buffer.AsSpan(offset, count).Fill((byte)'0');
            _owner.BytesServed += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_owner.BytesServed > 300L * 1024 * 1024) return ValueTask.FromResult(0);
            buffer.Span.Fill((byte)'0');
            _owner.BytesServed += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>An in-memory session with the real session's discard rule (never after apply, never with nothing staged, never for a guard trip).</summary>
internal sealed class FakeScopeSession : IStagedScopeSession
{
    private readonly FakeScopeWriter _writer;

    public FakeScopeSession(FakeScopeWriter writer) => _writer = writer;

    public Guid LoadToken { get; } = Guid.NewGuid();
    public int StagedRows { get; private set; }
    public int StageCalls { get; private set; }
    public bool Applied { get; private set; }

    public List<object?[]> Rows { get; } = new();
    public int ApplyCalls { get; private set; }
    public StagedScopeApplyRequest? ApplyRequest { get; private set; }
    public List<Exception?> DiscardCauses { get; } = new();
    public bool Discarded { get; private set; }

    public object? Parameter(string name) => ApplyRequest!.ScopeParameters.Single(p => p.Name == name).Value;

    public Task<int> StageAsync(IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        if (Applied) throw new InvalidOperationException("stage after apply");
        if (rows.Count == 0) return Task.FromResult(0);
        foreach (var r in rows) Rows.Add((object?[])r.Clone());
        StageCalls++;
        StagedRows += rows.Count;
        _writer.Event($"stage {_writer.Table.Name} {rows.Count}");
        return Task.FromResult(rows.Count);
    }

    public Task<StagedScopeApplyResult> ApplyAsync(StagedScopeApplyRequest request, CancellationToken ct)
    {
        ApplyCalls++;
        if (Applied) throw new InvalidOperationException("applied twice");
        ApplyRequest = request;
        _writer.Event($"apply {_writer.Table.Name}");
        var result = _writer.Apply(this, request);
        Applied = true;
        return Task.FromResult(result);
    }

    public Task<int> DiscardAsync(CancellationToken ct)
    {
        Discarded = true;
        _writer.Event($"discard {_writer.Table.Name}");
        return Task.FromResult(StagedRows);
    }

    public async Task<bool> TryDiscardAsync(Exception? cause)
    {
        DiscardCauses.Add(cause);
        if (Applied || StageCalls == 0 || StagedScopeWriter.KeepsStage(cause)) return false;
        await DiscardAsync(CancellationToken.None);
        return true;
    }
}

internal sealed class FakeScopeWriter : IStagedScopeWriter
{
    private readonly List<string> _events;

    public FakeScopeWriter(StagedScopeTable table, List<string> events, StagedScopeWriterOptions? options = null)
    {
        Table = table;
        _events = events;
        Options = options;
    }

    public StagedScopeTable Table { get; }
    public StagedScopeWriterOptions? Options { get; }
    public List<FakeScopeSession> Sessions { get; } = new();

    /// <summary>What the apply procedure answers; throw to refuse.</summary>
    public Func<FakeScopeSession, StagedScopeApplyRequest, StagedScopeApplyResult> Apply { get; set; } =
        (s, _) => new StagedScopeApplyResult(s.StagedRows, 0, 0);

    public FakeScopeSession Session => Sessions.Single();

    public IStagedScopeSession BeginSession()
    {
        var session = new FakeScopeSession(this);
        lock (Sessions) Sessions.Add(session);
        Event($"begin {Table.Name}");
        return session;
    }

    internal void Event(string e)
    {
        lock (_events) _events.Add(e);
    }
}

internal sealed class FakeWriterFactory : IStagedScopeWriterFactory
{
    private readonly List<string> _events;

    public FakeWriterFactory(List<string> events) => _events = events;

    public Dictionary<string, FakeScopeWriter> Writers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> ConnectionStrings { get; } = new();
    public Action<FakeScopeWriter>? Configure { get; set; }

    public IStagedScopeWriter Create(StagedScopeTable table, string connectionString, StagedScopeWriterOptions? options)
    {
        var writer = new FakeScopeWriter(table, _events, options);
        Configure?.Invoke(writer);
        Writers[table.Name] = writer;
        ConnectionStrings.Add(connectionString);
        return writer;
    }

    public FakeScopeWriter Ops => Writers[SoCalGasDescriptors.DailyOpsTable.Name];
    public FakeScopeWriter Ledger => Writers[SoCalGasDescriptors.LedgerTable.Name];
}

/// <summary>
/// The version semantics of <c>arm.usp_Apply_DailyOpsValue</c> in memory (design §7.4): a new version only when the
/// content hash differs from page E's LATEST version (so A → B → A is three versions), else "seen again".
/// </summary>
internal sealed class VersionStore
{
    public Dictionary<DateTime, List<(byte[] Hash, char SeenBy, DateTimeOffset SeenAt)>> Pages { get; } = new();

    public StagedScopeApplyResult Apply(FakeScopeSession session, StagedScopeApplyRequest request)
    {
        var e = (DateTime)session.Parameter("@EstimateDate")!;
        var hash = (byte[])session.Parameter("@ContentHash")!;
        var seenBy = ((string)session.Parameter("@SeenBy")!)[0];
        var seenAt = (DateTimeOffset)session.Parameter("@SeenAt")!;
        if (!Pages.TryGetValue(e, out var versions)) Pages[e] = versions = new();
        if (versions.Count > 0 && versions[^1].Hash.SequenceEqual(hash)) return new StagedScopeApplyResult(0, 0, 0);
        versions.Add((hash, seenBy, seenAt));
        return new StagedScopeApplyResult(session.StagedRows, 0, 0);
    }
}

/// <summary>An in-memory load log: records every key opened and how it closed. Completed keys skip.</summary>
internal sealed class FakeLoadLog : ILoadLogRepository
{
    private readonly List<string> _events;
    private long _id;

    public FakeLoadLog(List<string> events) => _events = events;

    public HashSet<string> Completed { get; } = new(StringComparer.Ordinal);
    public List<string> Begun { get; } = new();
    public List<(string Key, int Records)> Succeeded { get; } = new();
    public List<(string Key, string Message)> Failed { get; } = new();

    public Task<LoadLogHandle?> BeginAsync(string loaderId, Guid runId, string workUnitKey, string workUnitDisplay, CancellationToken ct)
    {
        lock (this)
        {
            Begun.Add(workUnitKey);
            lock (_events) _events.Add($"begin-log {workUnitKey}");
            if (Completed.Contains(workUnitKey)) return Task.FromResult<LoadLogHandle?>(null);
        }
        return Task.FromResult<LoadLogHandle?>(new LoadLogHandle
        {
            LoadLogId = Interlocked.Increment(ref _id),
            LoaderId = loaderId,
            WorkUnitKey = workUnitKey,
            StartedAtUtc = DateTime.UtcNow
        });
    }

    public Task CompleteSuccessAsync(LoadLogHandle handle, int recordsProcessed, CancellationToken ct)
    {
        lock (this)
        {
            Succeeded.Add((handle.WorkUnitKey, recordsProcessed));
            Completed.Add(handle.WorkUnitKey);
            lock (_events) _events.Add($"ok {handle.WorkUnitKey}");
        }
        return Task.CompletedTask;
    }

    public Task CompleteFailureAsync(LoadLogHandle handle, string errorMessage, CancellationToken ct)
    {
        lock (this)
        {
            Failed.Add((handle.WorkUnitKey, errorMessage));
            lock (_events) _events.Add($"fail {handle.WorkUnitKey}");
        }
        return Task.CompletedTask;
    }

    public Task BeginRunAsync(Guid runId, CancellationToken ct) => Task.CompletedTask;
    public Task CompleteRunAsync(Guid runId, bool success, CancellationToken ct) => Task.CompletedTask;

    public string FailureOf(string key) => Failed.Single(f => f.Key == key).Message;
}

internal sealed class FakeLoadHistory : ISoCalGasLoadHistory
{
    public SoCalGasLoadHistorySnapshot Snapshot { get; set; } = SoCalGasLoadHistorySnapshot.Unavailable;
    public int Reads { get; private set; }
    public DateTime? FailedSinceUtc { get; private set; }
    public DateTime? HourStartUtc { get; private set; }

    public Task<SoCalGasLoadHistorySnapshot> ReadAsync(DateTime failedSinceUtc, DateTime hourStartUtc, CancellationToken ct)
    {
        Reads++;
        FailedSinceUtc = failedSinceUtc;
        HourStartUtc = hourStartUtc;
        return Task.FromResult(Snapshot);
    }

    public static SoCalGasLoadHistorySnapshot Of(IEnumerable<string>? completed = null, IEnumerable<string>? failedToday = null, IEnumerable<string>? thisHour = null) =>
        new(true,
            new HashSet<string>(completed ?? Array.Empty<string>(), StringComparer.Ordinal),
            new HashSet<string>(failedToday ?? Array.Empty<string>(), StringComparer.Ordinal),
            new HashSet<string>(thisHour ?? Array.Empty<string>(), StringComparer.Ordinal));
}

internal sealed class FakeFloorStore : IVendorFloorStore
{
    public VendorFloorState State { get; set; } = new(true, null, null);
    public List<(DateTime Floor, DateTimeOffset ProbedAt)> Writes { get; } = new();
    public bool ThrowOnWrite { get; set; }
    public int Reads { get; private set; }

    public Task<VendorFloorState> ReadAsync(CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(State);
    }

    public Task WriteAsync(DateTime floorDate, DateTimeOffset probedAtCentral, CancellationToken ct)
    {
        if (ThrowOnWrite) throw new InvalidOperationException("the floor store is down");
        Writes.Add((floorDate, probedAtCentral));
        return Task.CompletedTask;
    }
}

internal sealed class ListLogger : ILogger, ILoggerProvider, ILoggerFactory
{
    public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();

    public string All => string.Join("\n", Entries.Select(e => $"{e.Level}: {e.Text}"));

    public IEnumerable<string> At(LogLevel level) => Entries.Where(e => e.Level == level).Select(e => e.Text);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue((logLevel, formatter(state, exception)));

    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
}

/// <summary>Builds <see cref="SqlException"/>s with a chosen number (no server): the type has no public constructor.</summary>
internal static class SqlErrors
{
    public static SqlException Make(int number, string message)
    {
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        var ctor = typeof(SqlError).GetConstructors(any)
            .Where(c => c.GetParameters().Length >= 7 && c.GetParameters()[0].ParameterType == typeof(int))
            .OrderBy(c => c.GetParameters().Length)
            .First();
        var args = ctor.GetParameters().Select((p, i) =>
        {
            if (i == 0) return (object?)number;
            if (p.ParameterType == typeof(byte)) return p.Name!.Contains("Class", StringComparison.OrdinalIgnoreCase) ? (byte)16 : (byte)1;
            if (p.ParameterType == typeof(string))
                return p.Name!.Contains("message", StringComparison.OrdinalIgnoreCase) ? message : "unit-test";
            if (p.ParameterType == typeof(int)) return 1;
            if (p.ParameterType == typeof(uint)) return 0u;
            return p.HasDefaultValue ? p.DefaultValue : null;
        }).ToArray();
        var error = (SqlError)ctor.Invoke(args);

        var collection = (SqlErrorCollection)typeof(SqlErrorCollection).GetConstructors(any)
            .Single(c => c.GetParameters().Length == 0).Invoke(null);
        typeof(SqlErrorCollection).GetMethod("Add", any)!.Invoke(collection, new object[] { error });

        var create = typeof(SqlException).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.Name == "CreateException")
            .Select(m => (Method: m, Parameters: m.GetParameters()))
            .First(m => m.Parameters.Length == 2 &&
                        m.Parameters[0].ParameterType == typeof(SqlErrorCollection) &&
                        m.Parameters[1].ParameterType == typeof(string));
        return (SqlException)create.Method.Invoke(null, new object?[] { collection, "16.0" })!;
    }
}

/// <summary>Minimal T-SQL slicing for the shapes sql/SoCalGas 002/003 use (the TCEnergy helper). Not a parser.</summary>
internal static class SqlScript
{
    internal readonly record struct Column(string Name, string SqlType, bool NotNull);

    internal readonly record struct Parameter(string Name, string SqlType, bool ReadOnly, bool HasDefault, string? Default);

    public static string Read(string file) => File.ReadAllText(Path.Combine(Kit.SqlDirectory, file));

    public static string Database => Read("001_CreateSoCalGasDatabase.sql");
    public static string Types => Read("002_CreateSoCalGasTvpTypes.sql");
    public static string Procedures => Read("003_CreateSoCalGasProcedures.sql");

    public static string StripComments(string sql)
    {
        var withoutBlocks = Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        return Regex.Replace(withoutBlocks, @"--[^\r\n]*", " ");
    }

    private static string ObjectPattern(string qualifiedName) =>
        string.Join(@"\.", qualifiedName.Split('.').Select(p => $@"\[?{Regex.Escape(p)}\]?"));

    public static IReadOnlyList<Column> ParseType(string sql, string typeName)
    {
        var code = StripComments(sql);
        var match = new Regex($@"CREATE\s+TYPE\s+{ObjectPattern(typeName)}\s+AS\s+TABLE\s*\(", RegexOptions.IgnoreCase).Match(code);
        if (!match.Success) return Array.Empty<Column>();

        var open = match.Index + match.Length - 1;
        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            if (code[i] == '(') depth++;
            else if (code[i] == ')' && --depth == 0) return ParseColumns(code[(open + 1)..i]);
        }
        throw new InvalidOperationException("Unbalanced parentheses.");
    }

    public static IReadOnlyList<string> DeclaredTypeNames(string sql) =>
        Regex.Matches(StripComments(sql), @"CREATE\s+TYPE\s+([A-Za-z0-9_\.\[\]]+)\s+AS\s+TABLE", RegexOptions.IgnoreCase)
             .Select(m => m.Groups[1].Value.Replace("[", string.Empty).Replace("]", string.Empty))
             .ToList();

    public static IReadOnlyList<string> ProcedureNames(string sql) =>
        Regex.Matches(StripComments(sql), @"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+([A-Za-z0-9_\.\[\]]+)", RegexOptions.IgnoreCase)
             .Select(m => m.Groups[1].Value.Replace("[", string.Empty).Replace("]", string.Empty))
             .ToList();

    public static IReadOnlyList<Parameter> ProcedureParameters(string sql, string procName)
    {
        var code = StripComments(sql);
        var header = new Regex($@"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+{ObjectPattern(procName)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase).Match(code);
        if (!header.Success) throw new InvalidOperationException($"No procedure {procName}.");

        var rest = code[(header.Index + header.Length)..];
        var end = Regex.Match(rest, @"\bAS\s+BEGIN\b", RegexOptions.IgnoreCase);
        if (!end.Success) throw new InvalidOperationException($"No AS BEGIN after {procName}.");

        var result = new List<Parameter>();
        foreach (var raw in SplitTopLevel(rest[..end.Index]))
        {
            var item = Regex.Replace(raw, @"\s+", " ").Trim();
            if (item.Length == 0) continue;
            var m = Regex.Match(item, @"^(?<n>@\w+)\s+(?<t>[\w\.\[\]]+(?:\(\s*\d+\s*(?:,\s*\d+\s*)?\))?)(?<rest>.*)$");
            if (!m.Success) throw new InvalidOperationException($"Cannot parse parameter '{item}'.");
            var tail = m.Groups["rest"].Value;
            var eq = tail.IndexOf('=');
            result.Add(new Parameter(
                m.Groups["n"].Value,
                Regex.Replace(m.Groups["t"].Value, @"\s+", string.Empty).Replace("[", string.Empty).Replace("]", string.Empty).ToUpperInvariant(),
                Regex.IsMatch(tail, @"\bREADONLY\b", RegexOptions.IgnoreCase),
                eq >= 0,
                eq >= 0 ? tail[(eq + 1)..].Trim() : null));
        }

        return result;
    }

    public static string ProcedureBody(string sql, string procName)
    {
        var code = StripComments(sql);
        var header = new Regex($@"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+{ObjectPattern(procName)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase).Match(code);
        if (!header.Success) throw new InvalidOperationException($"No procedure {procName}.");

        var after = code[(header.Index + header.Length)..];
        var next = Regex.Match(after, @"CREATE\s+OR\s+ALTER\s+(PROCEDURE|VIEW)\s+", RegexOptions.IgnoreCase);
        return code.Substring(header.Index, header.Length + (next.Success ? next.Index : after.Length));
    }

    public static string ViewBody(string sql, string viewName)
    {
        var code = StripComments(sql);
        var header = new Regex($@"CREATE\s+OR\s+ALTER\s+VIEW\s+{ObjectPattern(viewName)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase).Match(code);
        if (!header.Success) throw new InvalidOperationException($"No view {viewName}.");
        var after = code[(header.Index + header.Length)..];
        var next = Regex.Match(after, @"\bGO\b", RegexOptions.IgnoreCase);
        return code.Substring(header.Index, header.Length + (next.Success ? next.Index : after.Length));
    }

    private static IReadOnlyList<Column> ParseColumns(string body)
    {
        var columns = new List<Column>();
        foreach (var raw in SplitTopLevel(body))
        {
            var item = Regex.Replace(raw, @"\s+", " ").Trim();
            if (item.Length == 0) continue;
            if (Regex.IsMatch(item, @"^(CONSTRAINT|PRIMARY|INDEX|UNIQUE|CHECK)\b", RegexOptions.IgnoreCase)) continue;

            var m = Regex.Match(item, @"^\[?(?<n>\w+)\]?\s+(?<t>[A-Z0-9]+(?:\(\s*\d+\s*(?:,\s*\d+\s*)?\))?)\s*(?<nn>NOT NULL|NULL)?", RegexOptions.IgnoreCase);
            if (!m.Success) throw new InvalidOperationException($"Cannot parse column '{item}'.");

            columns.Add(new Column(
                m.Groups["n"].Value,
                Regex.Replace(m.Groups["t"].Value, @"\s+", string.Empty).ToUpperInvariant(),
                m.Groups["nn"].Value.Equals("NOT NULL", StringComparison.OrdinalIgnoreCase)));
        }
        return columns;
    }

    private static IEnumerable<string> SplitTopLevel(string body)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '(') depth++;
            else if (body[i] == ')') depth--;
            else if (body[i] == ',' && depth == 0)
            {
                yield return body[start..i];
                start = i + 1;
            }
        }
        yield return body[start..];
    }
}

/// <summary>
/// The production reader stack over fakes: the REAL retry policy, buffering handler (the module's order: retry →
/// per-attempt timeout → buffering → transport), fetcher, stager, readers, probes, provider and pipeline; fake
/// writers, load log, load history and floor store.
/// </summary>
internal sealed class Rig
{
    public Rig(Action<SoCalGasSettings>? tweak = null)
    {
        Settings = Kit.Settings(tweak);
        Http = new Transport(Events);
        Writers = new FakeWriterFactory(Events);
        LoadLog = new FakeLoadLog(Events);
    }

    public List<string> Events { get; } = new();
    public SoCalGasSettings Settings { get; }
    public Transport Http { get; }
    public FakeWriterFactory Writers { get; }
    public FakeLoadLog LoadLog { get; }
    public FakeLoadHistory History { get; } = new();
    public FakeFloorStore Floor { get; } = new();
    public ListLogger Log { get; } = new();
    public VersionStore Versions { get; } = new();

    /// <summary>A client built as the module builds one (without IHttpClientFactory).</summary>
    public HttpClient Client()
    {
        var policy = SoCalGasHttp.Build(Settings.RetryCount, Settings.RetryDelayMs, Settings.HttpTimeoutSeconds, Log);
        var buffering = new SoCalGasBufferingHandler(SoCalGasDescriptors.All.Max(Settings.MaxBytesFor)) { InnerHandler = Http };
        return new HttpClient(new PolicyHttpMessageHandler(policy) { InnerHandler = buffering }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public SoCalGasApiClient Api() => new(Client(), Settings, Log);
    public SoCalGasFetcher Fetcher(TimeSpan? budget = null) => new(Api(), Settings, budget);

    private SoCalGasStager? _stager;

    public SoCalGasStager Stager()
    {
        if (_stager is not null) return _stager;
        Writers.Configure ??= w =>
        {
            if (w.Table.Name == SoCalGasDescriptors.DailyOpsTable.Name) w.Apply = Versions.Apply;
        };
        return _stager = new SoCalGasStager(new[] { SoCalGasDescriptors.DailyOpsTable, SoCalGasDescriptors.LedgerTable }
            .Select(t => Writers.Create(t, Settings.ConnectionString, new StagedScopeWriterOptions())));
    }

    public DailyOpsReader OpsReader() => new(Fetcher(), Stager(), Log);
    public LedgerReader LedgerReader() => new(Fetcher(), Stager(), Settings, Log);

    public SoCalGasRunState Run(DateTime startCentral, DateTime? slotCentral = null) =>
        new(Kit.RunId, Kit.Windows(Settings, startCentral, slotCentral));

    public SoCalGasPipeline Pipeline()
    {
        var fetcher = Fetcher();
        var stager = Stager();
        var reader = new SoCalGasUnitReader(new DailyOpsReader(fetcher, stager, Log), new LedgerReader(fetcher, stager, Settings, Log));
        return new SoCalGasPipeline(new SoCalGasWorkUnitProvider(Settings), reader, new LedgerTokenProbe(fetcher, Log),
            new VendorFloorProbe(fetcher, Log), Floor, History, LoadLog, Settings, Log);
    }

    /// <summary>
    /// Answers every Daily Operations page with the real 12/15 page re-stamped, the floor probe with msg:24526, and
    /// every ledger range with a synthetic page of that range.
    /// </summary>
    public Rig ServeHealthy(Func<DateTime, string>? opsFor = null)
    {
        Http.Fallback = url =>
        {
            if (url == Urls.Floor) return Res.BeforeFloor();
            if (Urls.OpsDay(url) is { } e) return Res.OpsPage(opsFor?.Invoke(e) ?? Ops.For(e));
            if (Urls.LedgerRange(url) is { } r) return Res.Ledger(new LedgerBuilder(r.From, r.To).Event(2, r.From, "7885", 21_792));
            return null;
        };
        return this;
    }

    public static SoCalGasWorkUnit OpsUnit(SoCalGasUnitKind kind, DateTime page, char seenBy = 'L') => new()
    {
        Endpoint = SoCalGasDescriptors.DailyOperations,
        Kind = kind,
        ResumeKey = SoCalGasWorkUnitProvider.OpsSettledKey(page) + ";test",
        EstimateDate = page,
        SeenBy = seenBy,
        Label = "test"
    };

    public static SoCalGasWorkUnit LedgerUnit(SoCalGasUnitKind kind, DateTime from, DateTime to, char readKind = 'W', LedgerProbeResult? probe = null) => new()
    {
        Endpoint = SoCalGasDescriptors.Maintenance,
        Kind = kind,
        ResumeKey = $"maint;test;{from:yyyyMMdd}",
        Scope = new LedgerScope(from, to),
        ReadKind = readKind,
        Probe = probe,
        Label = "test"
    };
}
