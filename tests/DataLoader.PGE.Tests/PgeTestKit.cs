using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace DataLoader.PGE.Tests;

// CODE_TESTER kit: deterministic, offline fakes and builders. No network, no database.

internal static class Kit
{
    public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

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

    public static string SqlDirectory => Path.Combine(RepoRoot, "sql", "PGE");
    public static string AppSettings => Path.Combine(RepoRoot, "src", "DataLoader.Host", "appsettings.json");

    public static string FixturePath(string relative) => Path.Combine(AppContext.BaseDirectory, "Fixtures", relative);
    public static byte[] Fixture(string relative) => File.ReadAllBytes(FixturePath(relative));
    public static string Text(string relative) => Encoding.UTF8.GetString(Fixture(relative));

    public static DateTime D(string iso) => DateTime.ParseExact(iso, "yyyy-MM-dd", Inv);

    public static PgeSettings Settings(Action<PgeSettings>? tweak = null)
    {
        var s = new PgeSettings
        {
            ConnectionString = "Server=unit-test-no-such-host;Database=PGE;Integrated Security=SSPI;",
            EnabledEndpoints = new List<string> { "storage", "supplydemand" },
            RecentActualHoursCentral = Enumerable.Range(7, 17).ToList(),
            RetryDelayMs = 0,
            MinRequestIntervalMs = 0
        };
        tweak?.Invoke(s);
        return s;
    }

    public static readonly Guid RunId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    public static DateTime Utc(DateTime central) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(central, DateTimeKind.Unspecified), DataLoader.Core.Dispatcher.CentralTime.Zone);

    public static LoaderRunContext Context(DateTime startCentral, DateTime? slotCentral = null, DateTime? dateFrom = null) => new()
    {
        RunId = RunId,
        StartedAtUtc = Utc(startCentral),
        ScheduledAt = slotCentral is null ? null : new DateTimeOffset(Utc(slotCentral.Value), TimeSpan.Zero),
        DateFrom = dateFrom,
        CancellationToken = CancellationToken.None
    };

    public static PgeWindows Windows(PgeSettings s, DateTime startCentral, DateTime? slotCentral = null) => new(s, Context(startCentral, slotCentral));
}

/// <summary>Archive bodies: real ones, sliced, and grammar-exact synthetic ones for any date range.</summary>
internal static class Body
{
    /// <summary>The verification read of 12/16 21:07 PT: 12/19..12/13, after plan 3 (D column = plan 3).</summary>
    public const string StorageVerify = "verify/stor_2026-12-13_to_19.txt";
    public const string SupplyVerify = "verify/sd_2026-12-13_to_19.txt";

    /// <summary>
    /// A synthetic body for days <paramref name="from"/>..<paramref name="to"/> (written descending) with the seed's labels and
    /// sections; <paramref name="token"/> gives each (day, ordinal) token (default: a plausible non-zero value).
    /// </summary>
    public static string For(PgeEndpoint endpoint, DateTime from, DateTime to, Func<DateTime, PgeRowSeed, string>? token = null)
    {
        var days = Enumerable.Range(0, (to - from).Days + 1).Select(i => to.AddDays(-i)).ToList();
        var sb = new StringBuilder();
        sb.Append(string.Concat(days.Select(d => d.ToString("M/d/yyyy", Kit.Inv) + "\t"))).Append('\n');
        string? section = null;
        foreach (var seed in PgeDescriptors.RowsOf(endpoint))
        {
            if (endpoint.HasSectionHeaders && seed.Section != section)
            {
                section = seed.Section;
                sb.Append(section).Append('\n');
            }
            sb.Append(seed.Label).Append('\t');
            foreach (var d in days) sb.Append((token ?? DefaultToken)(d, seed)).Append('\t');
            sb.Append('\n');
        }
        return sb.ToString();
    }

    public static string DefaultToken(DateTime day, PgeRowSeed seed) => seed switch
    {
        { AllowsDecimal: true } => "48.3",
        { Endpoint: "storage", Ordinal: 14 } => "38,147",
        { Endpoint: "storage", Ordinal: 15 } => "117,745",
        { Endpoint: "storage", Ordinal: 16 } => "155,892",
        _ => (seed.Ordinal * 10 + day.Day).ToString(Kit.Inv)
    };

    /// <summary>Keeps the first <paramref name="columns"/> value columns of a real body (its newest days).</summary>
    public static string KeepNewest(string body, int columns)
    {
        var lines = body.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var result = new List<string>();
        foreach (var line in lines)
        {
            if (line.Length == 0) { result.Add(line); continue; }
            if (!line.Contains('\t')) { result.Add(line); continue; }
            var tokens = line.Split('\t').ToList();
            if (tokens[^1].Length == 0) tokens.RemoveAt(tokens.Count - 1);
            var isDateLine = result.Count == 0;
            var keep = isDateLine ? tokens.Take(columns) : tokens.Take(1 + columns);
            result.Add(string.Join("\t", keep) + "\t");
        }
        return string.Join("\n", result);
    }

    /// <summary>Drops the newest value column (the vendor's horizon not rolled: T..T+2 for a T..T+3 request).</summary>
    public static string DropNewest(string body)
    {
        var lines = body.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        return string.Join("\n", lines.Select((line, i) =>
        {
            if (!line.Contains('\t')) return line;
            var tokens = line.Split('\t').ToList();
            tokens.RemoveAt(i == 0 ? 0 : 1);
            return string.Join("\t", tokens);
        }));
    }

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
}

internal sealed record SentRequest(string Url, string? UserAgent);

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

    public int Count(string url) => Requests.Count(r => r == url);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        await Task.Yield();
        var url = request.RequestUri!.ToString();
        lock (Sent)
        {
            Sent.Add(new SentRequest(url, request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : null));
            lock (Events) Events.Add("GET " + url);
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
            response = Res.Text(404, "unrouted in test");
        }

        response.RequestMessage = request;
        return response;
    }
}

internal static class Urls
{
    public const string Base = "https://www.pge.com/";

    public static string For(PgeEndpoint e, DateTime from, DateTime to) =>
        $"{Base}{e.Path}?start_date={to.ToString("yyyy-MM-dd", Kit.Inv)}&end_date={from.ToString("yyyy-MM-dd", Kit.Inv)}";

    public static string Storage(DateTime from, DateTime to) => For(PgeDescriptors.Storage, from, to);
    public static string Supply(DateTime from, DateTime to) => For(PgeDescriptors.SupplyDemand, from, to);

    /// <summary>(endpoint, start_date, end_date) of a request URL.</summary>
    public static (PgeEndpoint Endpoint, DateTime Start, DateTime End)? Parse(string url)
    {
        var m = Regex.Match(url, @"/bin/pipeline/(storageactivityarchive|supplydemandarchive)\?start_date=(\d{4}-\d{2}-\d{2})&end_date=(\d{4}-\d{2}-\d{2})$");
        if (!m.Success) return null;
        var e = m.Groups[1].Value == "storageactivityarchive" ? PgeDescriptors.Storage : PgeDescriptors.SupplyDemand;
        return (e, Kit.D(m.Groups[2].Value), Kit.D(m.Groups[3].Value));
    }

    public static string Describe(string url) =>
        Parse(url) is { } p ? $"{p.Endpoint.Name} {p.End:yyyy-MM-dd}..{p.Start:yyyy-MM-dd}" : url;
}

internal static class Res
{
    public static HttpResponseMessage Text(int status, string body, string contentType = "text/plain; charset=utf-8") => Bytes(status, Encoding.UTF8.GetBytes(body), contentType);

    public static HttpResponseMessage Bytes(int status, byte[] body, string? contentType = "text/plain; charset=utf-8")
    {
        var content = new ByteArrayContent(body);
        if (contentType is not null) content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        return new HttpResponseMessage((HttpStatusCode)status) { Content = content };
    }

    public static HttpResponseMessage Archive(string body) => Text(200, body);

    public static HttpResponseMessage Fixture(string file) => Bytes(200, Kit.Fixture(file));

    public static HttpResponseMessage Status(int status, string body = "x", bool retryAfter = false, string? location = null)
    {
        var r = Text(status, body, "text/html; charset=iso-8859-1");
        if (retryAfter) r.Headers.TryAddWithoutValidation("Retry-After", "120");
        if (location is not null) r.Headers.Location = new Uri(location);
        return r;
    }

    /// <summary>The storage archive's answer to a malformed date (the saved body).</summary>
    public static HttpResponseMessage Storage301() =>
        Status(301, Kit.Text("raw/stor_start_date_abc_end_date_2026-12-14.txt"), location: "http://www.pge.com/en/errors/500.html");

    public static PgeResponse Response(byte[] body, string? charset = "utf-8", DateTimeOffset? at = null, int status = 200) =>
        new(status, body, "text/plain", charset, false, null, at ?? new DateTimeOffset(2026, 12, 17, 5, 7, 5, TimeSpan.Zero));
}

/// <summary>A body that sends a prefix and then drops the connection (an IOException mid-read).</summary>
internal sealed class DroppingContent : HttpContent
{
    private readonly byte[] _prefix;

    public DroppingContent(byte[] prefix)
    {
        _prefix = prefix;
        Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=utf-8");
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
        return Task.FromResult(StagedRows);
    }

    public async Task<bool> TryDiscardAsync(Exception? cause)
    {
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

    public FakeScopeWriter Actual => Writers[PgeDescriptors.ActualTable.Name];
    public FakeScopeWriter Forecast => Writers[PgeDescriptors.ForecastTable.Name];
}

/// <summary>The version semantics of <c>arm.usp_Apply_ForecastValue</c> in memory: a new version only when the hash differs from the issue day's latest.</summary>
internal sealed class ForecastVersionStore
{
    public Dictionary<(string Endpoint, DateTime Issue), List<byte[]>> Versions { get; } = new();

    public StagedScopeApplyResult Apply(FakeScopeSession session, StagedScopeApplyRequest request)
    {
        var key = ((string)session.Parameter("@Endpoint")!, (DateTime)session.Parameter("@IssueDate")!);
        var hash = (byte[])session.Parameter("@ContentHash")!;
        if (!Versions.TryGetValue(key, out var list)) Versions[key] = list = new();
        if (list.Count > 0 && list[^1].SequenceEqual(hash)) return new StagedScopeApplyResult(0, 0, 0);
        list.Add(hash);
        return new StagedScopeApplyResult(session.StagedRows, 0, 0);
    }
}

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
        }
        return Task.CompletedTask;
    }

    public Task CompleteFailureAsync(LoadLogHandle handle, string errorMessage, CancellationToken ct)
    {
        lock (this) Failed.Add((handle.WorkUnitKey, errorMessage));
        return Task.CompletedTask;
    }

    public Task BeginRunAsync(Guid runId, CancellationToken ct) => Task.CompletedTask;
    public Task CompleteRunAsync(Guid runId, bool success, CancellationToken ct) => Task.CompletedTask;

    public string FailureOf(string key) => Failed.Single(f => f.Key == key).Message;
}

internal sealed class FakeLoadHistory : IPgeLoadHistory
{
    public PgeLoadHistorySnapshot Snapshot { get; set; } = PgeLoadHistorySnapshot.Unavailable;
    public int Reads { get; private set; }
    public DateTime? FailedSinceUtc { get; private set; }

    public Task<PgeLoadHistorySnapshot> ReadAsync(DateTime failedSinceUtc, CancellationToken ct)
    {
        Reads++;
        FailedSinceUtc = failedSinceUtc;
        return Task.FromResult(Snapshot);
    }

    public static PgeLoadHistorySnapshot Of(IEnumerable<string>? completed = null, IEnumerable<string>? failedToday = null) =>
        new(true, new HashSet<string>(completed ?? Array.Empty<string>(), StringComparer.Ordinal),
            new HashSet<string>(failedToday ?? Array.Empty<string>(), StringComparer.Ordinal));
}

internal sealed class ListLogger : ILogger, ILoggerProvider, ILoggerFactory
{
    public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();

    public IEnumerable<string> At(LogLevel level) => Entries.Where(e => e.Level == level).Select(e => e.Text);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue((logLevel, formatter(state, exception)));

    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
}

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

/// <summary>Minimal T-SQL slicing for the shapes sql/PGE 002/003 use. Not a parser.</summary>
internal static class SqlScript
{
    internal readonly record struct Column(string Name, string SqlType, bool NotNull);

    internal readonly record struct Parameter(string Name, string SqlType, bool ReadOnly, bool HasDefault, string? Default);

    public static string Read(string file) => File.ReadAllText(Path.Combine(Kit.SqlDirectory, file));

    public static string Database => Read("001_CreatePGEDatabase.sql");
    public static string Types => Read("002_CreatePGETvpTypes.sql");
    public static string Procedures => Read("003_CreatePGEProcedures.sql");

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

    public static string Body(string sql, string kind, string name)
    {
        var code = StripComments(sql);
        var header = new Regex($@"CREATE\s+OR\s+ALTER\s+{kind}\s+{ObjectPattern(name)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase).Match(code);
        if (!header.Success) throw new InvalidOperationException($"No {kind} {name}.");
        var after = code[(header.Index + header.Length)..];
        var next = Regex.Match(after, @"CREATE\s+OR\s+ALTER\s+(PROCEDURE|VIEW)\s+", RegexOptions.IgnoreCase);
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

/// <summary>The production stack over fakes: the REAL retry policy and buffering handler, fetcher, stager, reader, provider and pipeline.</summary>
internal sealed class Rig
{
    public Rig(Action<PgeSettings>? tweak = null)
    {
        Settings = Kit.Settings(tweak);
        Http = new Transport(Events);
        Writers = new FakeWriterFactory(Events);
        LoadLog = new FakeLoadLog(Events);
    }

    public List<string> Events { get; } = new();
    public PgeSettings Settings { get; }
    public Transport Http { get; }
    public FakeWriterFactory Writers { get; }
    public FakeLoadLog LoadLog { get; }
    public FakeLoadHistory History { get; } = new();
    public ListLogger Log { get; } = new();
    public ForecastVersionStore Versions { get; } = new();

    public HttpClient Client()
    {
        var policy = PgeHttp.Build(Settings.RetryCount, Settings.RetryDelayMs, Settings.HttpTimeoutSeconds, Log);
        var buffering = new PgeBufferingHandler(Settings.MaxResponseBytes) { InnerHandler = Http };
        return new HttpClient(new PolicyHttpMessageHandler(policy) { InnerHandler = buffering }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public PgeApiClient Api() => new(Client(), Settings, Log);
    public PgeFetcher Fetcher() => new(Api(), Settings);

    private PgeStager? _stager;

    public PgeStager Stager()
    {
        if (_stager is not null) return _stager;
        Writers.Configure ??= w =>
        {
            if (w.Table.Name == PgeDescriptors.ForecastTable.Name) w.Apply = Versions.Apply;
        };
        return _stager = new PgeStager(new[] { PgeDescriptors.ActualTable, PgeDescriptors.ForecastTable }
            .Select(t => Writers.Create(t, Settings.ConnectionString, new StagedScopeWriterOptions())));
    }

    public PgeArchiveReader Reader() => new(Fetcher(), Stager(), Settings, Log);

    public PgeRunState Run(DateTime startCentral, DateTime? slotCentral = null) => new(Kit.RunId, Kit.Windows(Settings, startCentral, slotCentral));

    public PgePipeline Pipeline() => new(new PgeWorkUnitProvider(Settings), Reader(), History, LoadLog, Settings, Log);

    /// <summary>Answers every archive request with a synthetic body of exactly the requested days.</summary>
    public Rig ServeHealthy()
    {
        Http.Fallback = url => Urls.Parse(url) is { } p ? Res.Archive(Body.For(p.Endpoint, p.End, p.Start)) : null;
        return this;
    }

    public static PgeWorkUnit Unit(PgeEndpoint e, PgeUnitKind kind, DateTime from, DateTime to) => new()
    {
        Endpoint = e,
        Kind = kind,
        ResumeKey = $"test;{e.Name};{kind};{from:yyyyMMdd}",
        Scope = ArchiveScope.Create(e, from, to),
        Label = "test",
        IssueDate = kind == PgeUnitKind.Forecast ? from : null
    };
}
