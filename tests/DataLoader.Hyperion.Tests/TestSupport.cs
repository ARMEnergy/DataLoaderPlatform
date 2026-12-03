using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataLoader.Hyperion.Tests;

/// <summary>Locates the repo root (and sql/Hyperion) by walking up from the test binaries.</summary>
internal static class RepoPaths
{
    public static string RepoRoot { get; } = FindRepoRoot();
    public static string SqlDirectory => Path.Combine(RepoRoot, "sql", "Hyperion");
    public static string TablesScript => Path.Combine(SqlDirectory, "001_CreateHyperionArmTables.sql");
    public static string TvpScript => Path.Combine(SqlDirectory, "002_CreateHyperionTvpTypes.sql");
    public static string ProceduresScript => Path.Combine(SqlDirectory, "003_CreateHyperionProcedures.sql");
    public static string DropScript => Path.Combine(SqlDirectory, "999_DropHyperionObjects.sql");
    public static string CopyScript => Path.Combine(SqlDirectory, "cutover", "01_CopyDboHistoryToArm.sql");
    public static string RepointScript => Path.Combine(SqlDirectory, "cutover", "02_RepointDboViewsToArm.sql");
    public static string RevertScript => Path.Combine(SqlDirectory, "cutover", "99_RevertDboViewsToDbo.sql");
    public static string AppSettings => Path.Combine(RepoRoot, "src", "DataLoader.Host", "appsettings.json");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "sql", "Hyperion"))) return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate sql/Hyperion by walking up from '{AppContext.BaseDirectory}'.");
    }
}

/// <summary>Minimal T-SQL slicing for the generated scripts' own shapes — not a parser.</summary>
internal static class SqlText
{
    internal readonly record struct Column(string Name, string SqlType, bool NotNull);

    internal sealed record Body(IReadOnlyList<Column> Columns, IReadOnlyList<string> PrimaryKey);

    public static string StripComments(string sql)
    {
        var withoutBlocks = Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        return Regex.Replace(withoutBlocks, @"--[^\r\n]*", " ");
    }

    public static Body? ParseType(string sql, string name) =>
        ParseBody(sql, $@"CREATE\s+TYPE\s+\[arm\]\.\[{Regex.Escape(name)}\]\s+AS\s+TABLE\s*\(");

    public static Body? ParseTable(string sql, string name) =>
        ParseBody(sql, $@"CREATE\s+TABLE\s+\[arm\]\.\[{Regex.Escape(name)}\]\s*\(");

    public static IReadOnlyList<string> AlteredProcedures(string sql) =>
        Regex.Matches(StripComments(sql), @"ALTER\s+PROCEDURE\s+\[arm\]\.\[(?<n>[^\]]+)\]", RegexOptions.IgnoreCase)
             .Select(m => m.Groups["n"].Value).ToList();

    private static Body? ParseBody(string sql, string headerPattern)
    {
        var code = StripComments(sql);
        var match = new Regex(headerPattern, RegexOptions.IgnoreCase).Match(code);
        if (!match.Success) return null;

        var open = match.Index + match.Length - 1;
        var depth = 0;
        var close = -1;
        for (var i = open; i < code.Length; i++)
        {
            if (code[i] == '(') depth++;
            else if (code[i] == ')' && --depth == 0) { close = i; break; }
        }
        if (close < 0) throw new InvalidOperationException("Unbalanced parentheses.");

        var columns = new List<Column>();
        var pk = new List<string>();

        foreach (var raw in SplitTopLevel(code[(open + 1)..close]))
        {
            var item = Regex.Replace(raw, @"\s+", " ").Trim();
            if (item.Length == 0) continue;

            var pkMatch = Regex.Match(item, @"PRIMARY KEY(?: CLUSTERED)? \((?<cols>[^)]*)\)", RegexOptions.IgnoreCase);
            if (pkMatch.Success && (item.StartsWith("PRIMARY", StringComparison.OrdinalIgnoreCase) ||
                                    item.StartsWith("CONSTRAINT", StringComparison.OrdinalIgnoreCase)))
            {
                pk.AddRange(pkMatch.Groups["cols"].Value.Split(',').Select(c => c.Trim().Trim('[', ']')));
                continue;
            }
            if (item.StartsWith("CONSTRAINT", StringComparison.OrdinalIgnoreCase)) continue;   // UNIQUE (Id)

            item = Regex.Replace(item, @"\bIDENTITY\s*\(\s*\d+\s*,\s*\d+\s*\)", string.Empty, RegexOptions.IgnoreCase);
            item = Regex.Replace(item, @"\bCONSTRAINT\b.*$", string.Empty, RegexOptions.IgnoreCase).Trim();

            var m = Regex.Match(item, @"^\[(?<n>[^\]]+)\]\s+(?<t>[A-Z0-9]+(?:\(\s*\d+\s*(?:,\s*\d+\s*)?\))?)\s*(?<nn>NOT NULL|NULL)?\s*$",
                RegexOptions.IgnoreCase);
            if (!m.Success) throw new InvalidOperationException($"Cannot parse column '{raw.Trim()}'.");

            columns.Add(new Column(
                m.Groups["n"].Value,
                Regex.Replace(m.Groups["t"].Value, @"\s+", string.Empty).ToUpperInvariant(),
                m.Groups["nn"].Value.Equals("NOT NULL", StringComparison.OrdinalIgnoreCase)));
        }

        return new Body(columns, pk);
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
        if (start < body.Length) yield return body[start..];
    }
}

/// <summary>One recorded POST.</summary>
internal sealed record SentRequest(Uri Uri, string Body, string? AccessKey)
{
    /// <summary><c>pagination.start</c> of the body.</summary>
    public int Start => JsonDocument.Parse(Body).RootElement.GetProperty("pagination").GetProperty("start").GetInt32();

    public string? Field(string name) =>
        JsonDocument.Parse(Body).RootElement.TryGetProperty(name, out var v) ? v.GetString() : null;
}

/// <summary>An HTTP transport that answers from a delegate and records every request.</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<SentRequest, int, HttpResponseMessage> _respond;

    public StubHandler(Func<SentRequest, int, (HttpStatusCode, string)> respond)
        : this((req, n) =>
        {
            var (status, body) = respond(req, n);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        })
    { }

    public StubHandler(Func<SentRequest, int, HttpResponseMessage> respond) => _respond = respond;

    public List<SentRequest> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
        var sent = new SentRequest(request.RequestUri!, body,
            request.Headers.TryGetValues("access_key", out var v) ? v.Single() : null);
        Requests.Add(sent);
        return _respond(sent, Requests.Count);
    }
}

/// <summary>Builds vendor-shaped responses.</summary>
internal static class Vendor
{
    /// <summary>One page: <c>{"data":[...],"pagination":{...}}</c>.</summary>
    public static string Page(IEnumerable<object> rows, int start, long totalCount) =>
        JsonSerializer.Serialize(new
        {
            data = rows,
            pagination = new { page_size = 10000, start, total_count = totalCount }
        });

    /// <summary>The vendor's answer to a malformed request: 200 with an empty pagination object.</summary>
    public const string Malformed = "{\"data\":[],\"pagination\":{}}";

    public static Dictionary<string, object?> FracFeet(string date, string region = "Permian", string sub = "Delaware", double feet = 1234.5) =>
        new() { ["date"] = date, ["fracked_feet"] = feet, ["region"] = region, ["sub_region"] = sub };

    public static Dictionary<string, object?> Duc(string date, string? op, string county = "Reeves", int count = 3) =>
        new()
        {
            ["count"] = count, ["county"] = county, ["date"] = date, ["operator_name"] = op,
            ["region"] = "Permian", ["state_ab"] = "TX", ["sub_region"] = "Delaware"
        };

    public static Dictionary<string, object?> Stf(long api, string date, string vintage) =>
        new()
        {
            ["api"] = api, ["county_name"] = "Reeves", ["date"] = date, ["forecast_run_date"] = vintage,
            ["gas_daily"] = 1.5, ["gas_monthly"] = 45.0, ["oil_daily"] = 2.0, ["oil_monthly"] = 60.0,
            ["operator_name"] = "ACME", ["region"] = "Permian", ["state_ab"] = "TX", ["sub_region"] = "Delaware"
        };
}

/// <summary>A vintage store answering a fixed count, recording what it was asked.</summary>
internal sealed class FakeVintages : IHyperionVintageStore
{
    private readonly long _count;
    public FakeVintages(long count) => _count = count;
    public List<(DateTime Month, DateTime Vintage)> Asked { get; } = new();

    public Task<long> CountAsync(DateTime forecastMonth, DateTime vintage, CancellationToken ct)
    {
        Asked.Add((forecastMonth, vintage));
        return Task.FromResult(_count);
    }
}

/// <summary>Collects every batch handed to the sink.</summary>
internal sealed class RecordingWriter
{
    public List<IReadOnlyList<HyperionRow>> Batches { get; } = new();
    public int Rows => Batches.Sum(b => b.Count);

    public Task<int> WriteAsync(IReadOnlyList<HyperionRow> rows, CancellationToken ct)
    {
        Batches.Add(rows.ToList());
        return Task.FromResult(rows.Count);
    }
}

/// <summary>A body that yields some bytes and then fails, like a dropped connection.</summary>
internal sealed class BrokenContent : HttpContent
{
    private readonly byte[] _prefix;
    public BrokenContent(string prefix) => _prefix = Encoding.UTF8.GetBytes(prefix);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        await stream.WriteAsync(_prefix);

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        Task.FromResult<Stream>(new BrokenStream(_prefix));

    protected override bool TryComputeLength(out long length) { length = 0; return false; }

    private sealed class BrokenStream : Stream
    {
        private readonly byte[] _prefix;
        private int _pos;
        public BrokenStream(byte[] prefix) => _prefix = prefix;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos < _prefix.Length)
            {
                var n = Math.Min(buffer.Length, _prefix.Length - _pos);
                _prefix.AsMemory(_pos, n).CopyTo(buffer);
                _pos += n;
                return ValueTask.FromResult(n);
            }
            throw new IOException("The response ended prematurely (simulated).");
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, default).GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

internal static class Make
{
    public const string Key = "test-access-key-1234";

    /// <summary>A run context whose start (and, unless given, slot) is the given CENTRAL wall clock.</summary>
    public static LoaderRunContext Run(DateTime startCentral, DateTime? slotCentral = null) => new()
    {
        RunId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        StartedAtUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(startCentral, DateTimeKind.Unspecified), HyperionTime.Central),
        ScheduledAt = slotCentral is null
            ? null
            : new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(slotCentral.Value, DateTimeKind.Unspecified), HyperionTime.Central)),
        CancellationToken = CancellationToken.None
    };

    public static HyperionSettings Settings(Action<HyperionSettings>? tweak = null)
    {
        var s = new HyperionSettings
        {
            AccessKey = Key,
            RetryCount = 0,
            RetryDelayMs = 1,
            RequestDelayMs = 0,
            HttpTimeoutSeconds = 10,
            ConnectionString = "Server=unused"
        };
        tweak?.Invoke(s);
        return s;
    }

    public static HyperionEndpoint Endpoint(string name) =>
        HyperionDescriptors.Find(name) ?? throw new ArgumentException($"No endpoint {name}.");

    public static HyperionWorkUnit Unit(string endpoint, DateTime? from, DateTime? to, bool emptyFails = true) => new()
    {
        Endpoint = Endpoint(endpoint),
        From = from,
        To = to,
        EmptyFails = emptyFails,
        ResumeKey = $"{endpoint};test",
        Label = "test"
    };

    public static (HyperionSourceReader Reader, StubHandler Http, HyperionRunGuard Guard) Reader(
        string endpoint, StubHandler http, HyperionSettings? settings = null, IHyperionVintageStore? vintages = null)
    {
        var s = settings ?? Settings();
        var guard = new HyperionRunGuard();
        var client = new HttpClient(http) { Timeout = Timeout.InfiniteTimeSpan };
        var reader = new HyperionSourceReader(Endpoint(endpoint), client, s,
            new HyperionRequestThrottle(0, TimeProvider.System), NullLogger.Instance, vintages, guard);
        return (reader, http, guard);
    }
}
