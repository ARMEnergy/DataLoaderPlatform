using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DataLoader.Core.Abstractions;

namespace DataLoader.GridStatusIO.Tests;

/// <summary>Locates the repo root (and sql/GridStatusIO) by walking up from the test binaries.</summary>
internal static class RepoPaths
{
    public static string RepoRoot { get; } = FindRepoRoot();
    public static string SqlDirectory => Path.Combine(RepoRoot, "sql", "GridStatusIO");
    public static string TablesScript => Path.Combine(SqlDirectory, "001_CreateGridStatusIOArmTables.sql");
    public static string TvpScript => Path.Combine(SqlDirectory, "002_CreateGridStatusIOTvpTypes.sql");
    public static string ProceduresScript => Path.Combine(SqlDirectory, "003_CreateGridStatusIOProcedures.sql");
    public static string DropScript => Path.Combine(SqlDirectory, "999_DropGridStatusIOObjects.sql");
    public static string AppSettings => Path.Combine(RepoRoot, "src", "DataLoader.Host", "appsettings.json");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "sql", "GridStatusIO"))) return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate sql/GridStatusIO by walking up from '{AppContext.BaseDirectory}'.");
    }
}

/// <summary>
/// Minimal T-SQL slicing for the generated scripts' own shapes — not a parser.
/// </summary>
internal static class SqlText
{
    internal readonly record struct Column(string Name, string SqlType, bool NotNull);

    internal sealed record Body(IReadOnlyList<Column> Columns, IReadOnlyList<string> PrimaryKey);

    /// <summary>Removes <c>--</c> line comments and <c>/* */</c> blocks.</summary>
    public static string StripComments(string sql)
    {
        var withoutBlocks = Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        return Regex.Replace(withoutBlocks, @"--[^\r\n]*", " ");
    }

    public static Body? ParseType(string sql, string schema, string name) =>
        ParseBody(sql, $@"CREATE\s+TYPE\s+\[{schema}\]\.\[{Regex.Escape(name)}\]\s+AS\s+TABLE\s*\(");

    public static Body? ParseTable(string sql, string schema, string name) =>
        ParseBody(sql, $@"CREATE\s+TABLE\s+\[{schema}\]\.\[{Regex.Escape(name)}\]\s*\(");

    public static IReadOnlyList<string> DeclaredTypes(string sql) =>
        Regex.Matches(StripComments(sql), @"CREATE\s+TYPE\s+\[arm\]\.\[(?<n>[^\]]+)\]\s+AS\s+TABLE", RegexOptions.IgnoreCase)
             .Select(m => m.Groups["n"].Value).ToList();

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
                pk.AddRange(pkMatch.Groups["cols"].Value.Split(',')
                    .Select(c => c.Trim().Trim('[', ']')));
                continue;
            }

            // Drop IDENTITY and inline DEFAULT constraints; keep "[name] TYPE [NOT] NULL".
            item = Regex.Replace(item, @"\bIDENTITY\s*\(\s*\d+\s*,\s*\d+\s*\)", string.Empty, RegexOptions.IgnoreCase);
            item = Regex.Replace(item, @"\bCONSTRAINT\b.*$", string.Empty, RegexOptions.IgnoreCase).Trim();

            var m = Regex.Match(item, @"^\[(?<n>[^\]]+)\]\s+(?<t>[A-Z0-9]+(?:\(\s*\d+\s*\))?)\s*(?<nn>NOT NULL|NULL)?\s*$",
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

/// <summary>A clock pinned to one UTC instant.</summary>
internal sealed class FixedClock : TimeProvider
{
    private DateTimeOffset _now;
    public FixedClock(DateTime utc) => _now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>An HTTP transport that answers from a delegate and records every request.</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _respond;

    public StubHandler(Func<HttpRequestMessage, int, (HttpStatusCode, string)> respond)
        : this((req, n) =>
        {
            var (status, body) = respond(req, n);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        })
    { }

    public StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) => _respond = respond;

    public List<Uri> Requests { get; } = new();
    public List<string?> ApiKeyHeaders { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request.RequestUri!);
        ApiKeyHeaders.Add(request.Headers.TryGetValues("x-api-key", out var v) ? v.Single() : null);
        return Task.FromResult(_respond(request, Requests.Count));
    }
}

/// <summary>A body that yields some bytes and then fails or stalls, like a dropped connection.</summary>
internal sealed class BrokenContent : HttpContent
{
    private readonly byte[] _prefix;
    private readonly bool _stall;

    public BrokenContent(string prefix, bool stall = false)
    {
        _prefix = Encoding.UTF8.GetBytes(prefix);
        _stall = stall;
    }

    protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
        await stream.WriteAsync(_prefix);

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        Task.FromResult<Stream>(new BrokenStream(_prefix, _stall));

    protected override bool TryComputeLength(out long length) { length = 0; return false; }

    private sealed class BrokenStream : Stream
    {
        private readonly byte[] _prefix;
        private readonly bool _stall;
        private int _pos;
        public BrokenStream(byte[] prefix, bool stall) { _prefix = prefix; _stall = stall; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos < _prefix.Length)
            {
                var n = Math.Min(buffer.Length, _prefix.Length - _pos);
                _prefix.AsMemory(_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }
            if (_stall) { await Task.Delay(Timeout.Infinite, ct); return 0; }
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

internal static class TestContext
{
    public static LoaderRunContext Run(DateTime? from = null, DateTime? to = null) => new()
    {
        RunId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        StartedAtUtc = DateTime.UtcNow,
        DateFrom = from,
        DateTo = to,
        CancellationToken = CancellationToken.None
    };

    public static string Query(Uri uri, string name)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&'))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && Uri.UnescapeDataString(part[..eq]) == name)
                return Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return string.Empty;
    }
}
