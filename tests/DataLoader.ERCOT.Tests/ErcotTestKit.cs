using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;

namespace DataLoader.ERCOT.Tests;

internal static class RepoPaths
{
    public static string RepoRoot { get; } = FindRepoRoot();
    public static string SqlDirectory => Path.Combine(RepoRoot, "sql", "ERCOT");
    public static string DatabaseScript => Path.Combine(SqlDirectory, "001_CreateERCOTDatabase.sql");
    public static string TvpScript => Path.Combine(SqlDirectory, "002_CreateERCOTTvpTypes.sql");
    public static string ProceduresScript => Path.Combine(SqlDirectory, "003_CreateERCOTProcedures.sql");
    public static string AppSettings => Path.Combine(RepoRoot, "src", "DataLoader.Host", "appsettings.json");
    public static string ModuleSource => Path.Combine(RepoRoot, "src", "DataLoader.ERCOT");
    public static string Fixtures => Path.Combine(AppContext.BaseDirectory, "Fixtures");

    public static string Fixture(string relative) => File.ReadAllText(Path.Combine(Fixtures, relative));
    public static byte[] FixtureBytes(string relative) => File.ReadAllBytes(Path.Combine(Fixtures, relative));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "sql", "ERCOT"))) return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate sql/ERCOT from '{AppContext.BaseDirectory}'.");
    }
}

/// <summary>Minimal T-SQL slicing for the shapes 001/002/003 use (the Gaslytics test helper). Not a parser.</summary>
internal static class SqlText
{
    internal readonly record struct Column(string Name, string SqlType, bool NotNull);

    internal readonly record struct Parameter(string Name, string SqlType, bool HasDefault);

    public static string StripComments(string sql)
    {
        var withoutBlocks = Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        return Regex.Replace(withoutBlocks, @"--[^\r\n]*", " ");
    }

    private static string ObjectPattern(string qualifiedName) =>
        string.Join(@"\.", qualifiedName.Split('.').Select(p => $@"\[?{Regex.Escape(p)}\]?"));

    public static IReadOnlyList<Column> ParseType(string sql, string typeName)
    {
        var body = Body(sql, $@"CREATE\s+TYPE\s+{ObjectPattern(typeName)}\s+AS\s+TABLE\s*\(");
        return body is null ? Array.Empty<Column>() : ParseColumns(body);
    }

    public static IReadOnlyList<Column> ParseTable(string sql, string tableName)
    {
        var body = Body(sql, $@"CREATE\s+TABLE\s+{ObjectPattern(tableName)}\s*\(") ?? throw new InvalidOperationException($"No CREATE TABLE {tableName}.");
        return ParseColumns(body);
    }

    public static IReadOnlyList<string> DeclaredTypeNames(string sql) =>
        Regex.Matches(StripComments(sql), @"CREATE\s+TYPE\s+([A-Za-z0-9_\.\[\]]+)\s+AS\s+TABLE", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value.Replace("[", string.Empty).Replace("]", string.Empty)).ToList();

    public static IReadOnlyList<Parameter> ProcedureParameters(string sql, string procName)
    {
        var code = StripComments(sql);
        var header = new Regex($@"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+{ObjectPattern(procName)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase).Match(code);
        if (!header.Success) throw new InvalidOperationException($"No procedure {procName}.");
        var rest = code[(header.Index + header.Length)..];
        var end = Regex.Match(rest, @"\bAS\s+BEGIN\b", RegexOptions.IgnoreCase);
        var list = rest[..end.Index];
        var result = new List<Parameter>();
        foreach (var raw in SplitTopLevel(list))
        {
            var item = Regex.Replace(raw, @"\s+", " ").Trim();
            if (item.Length == 0) continue;
            var m = Regex.Match(item, @"^(?<n>@\w+)\s+(?<t>[\w\.\[\]]+(?:\(\s*(?:\d+|MAX)\s*(?:,\s*\d+\s*)?\))?)(?<rest>.*)$", RegexOptions.IgnoreCase);
            if (!m.Success) throw new InvalidOperationException($"Cannot parse parameter '{item}'.");
            result.Add(new Parameter(m.Groups["n"].Value, m.Groups["t"].Value.Replace(" ", string.Empty).ToUpperInvariant(), m.Groups["rest"].Value.Contains('=')));
        }

        return result;
    }

    private static string? Body(string sql, string headerPattern)
    {
        var code = StripComments(sql);
        var match = new Regex(headerPattern, RegexOptions.IgnoreCase).Match(code);
        if (!match.Success) return null;
        var open = match.Index + match.Length - 1;
        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            if (code[i] == '(') depth++;
            else if (code[i] == ')' && --depth == 0) return code[(open + 1)..i];
        }

        throw new InvalidOperationException("Unbalanced parentheses.");
    }

    private static IReadOnlyList<Column> ParseColumns(string body)
    {
        var columns = new List<Column>();
        foreach (var raw in SplitTopLevel(body))
        {
            var item = Regex.Replace(raw, @"\s+", " ").Trim();
            if (item.Length == 0 || item.StartsWith("CONSTRAINT", StringComparison.OrdinalIgnoreCase) ||
                item.StartsWith("PRIMARY", StringComparison.OrdinalIgnoreCase) || item.StartsWith("INDEX", StringComparison.OrdinalIgnoreCase))
                continue;
            var m = Regex.Match(item, @"^\[?(?<n>\w+)\]?\s+(?<t>[A-Z0-9]+(?:\(\s*\d+\s*(?:,\s*\d+\s*)?\))?)\s*(?<nn>NOT NULL|NULL)?", RegexOptions.IgnoreCase);
            if (!m.Success) continue; // computed columns (AS ...) and the like
            columns.Add(new Column(m.Groups["n"].Value, Regex.Replace(m.Groups["t"].Value, @"\s+", string.Empty).ToUpperInvariant(),
                m.Groups["nn"].Value.Equals("NOT NULL", StringComparison.OrdinalIgnoreCase)));
        }

        return columns;
    }

    private static IEnumerable<string> SplitTopLevel(string body)
    {
        var depth = 0;
        var start = 0;
        var quoted = false;
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '\'') quoted = !quoted;
            if (quoted) continue;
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

/// <summary>One recorded request.</summary>
internal sealed record SentRequest(Uri Uri, HttpMethod Method, string? Authorization, string? SubscriptionKey)
{
    public string PathAndQuery => Uri.PathAndQuery;
}

/// <summary>An HTTP transport that answers from a delegate and records every request. No network.</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<SentRequest, int, CancellationToken, Task<HttpResponseMessage>> _respond;
    private readonly object _gate = new();
    private int _inFlight;

    public StubHandler(Func<SentRequest, int, HttpResponseMessage> respond) => _respond = (r, n, _) => Task.FromResult(respond(r, n));

    /// <summary>An asynchronous answer (one that can hang until cancelled).</summary>
    public StubHandler(Func<SentRequest, int, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

    /// <summary>The most requests that were ever in flight at once.</summary>
    public int MaxInFlight { get; private set; }

    public List<SentRequest> Requests { get; } = new();

    /// <summary>Runs before each answer (e.g. advancing a manual clock to simulate a slow answer).</summary>
    public Action<SentRequest>? BeforeAnswer { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        SentRequest sent;
        int n;
        lock (_gate)
        {
            sent = new SentRequest(request.RequestUri!, request.Method, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("Ocp-Apim-Subscription-Key", out var v) ? v.FirstOrDefault() : null);
            Requests.Add(sent);
            n = Requests.Count;
            _inFlight++;
            MaxInFlight = Math.Max(MaxInFlight, _inFlight);
        }

        try
        {
            BeforeAnswer?.Invoke(sent);
            return await _respond(sent, n, ct);
        }
        finally
        {
            lock (_gate) _inFlight--;
        }
    }
}

internal static class Http
{
    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status(int status, string body = "") =>
        new((HttpStatusCode)status) { Content = new StringContent(body) };

    public static HttpResponseMessage Zip(byte[] body, bool disposition = true)
    {
        var content = new ByteArrayContent(body);
        if (disposition) content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment") { FileName = "doc.zip" };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    public static HttpResponseMessage TooMany(int? retryAfterSeconds = null)
    {
        var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{ \"statusCode\": 429, \"message\": \"Rate limit is exceeded. Try again in 1 seconds.\" }")
        };
        if (retryAfterSeconds is { } s) r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(s));
        return r;
    }

    public static Dictionary<string, string> Query(SentRequest r) =>
        r.Uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : string.Empty));
}

/// <summary>Builds data-endpoint envelopes the way the vendor shapes them (fields + positional rows + echo).</summary>
internal static class Envelope
{
    public static string Build(IReadOnlyList<(string Name, string Type)> fields, IEnumerable<object?[]> rows, IReadOnlyDictionary<string, string> echo,
        int pageSize = ErcotSettings.VendorMaxPageSize, bool dataBeforeFields = false, long? totalRecords = null, int? totalPages = null)
    {
        var data = rows.ToList();
        var total = totalRecords ?? data.Count;
        var meta = new Dictionary<string, object?>
        {
            ["totalRecords"] = total, ["pageSize"] = pageSize, ["totalPages"] = totalPages ?? (total > 0 ? 1 : 0),
            ["currentPage"] = total > 0 ? 1 : 0,
            ["query"] = new Dictionary<string, object?> { ["parameterCount"] = echo.Count, ["parameters"] = echo, ["sortedBy"] = "x: DESC" }
        };
        var fieldObjs = fields.Select((f, i) => new Dictionary<string, object?>
        {
            ["name"] = f.Name, ["label"] = f.Name, ["cardinality"] = i + 1, ["dataType"] = f.Type, ["searchable"] = true, ["sortable"] = true,
            ["hasRange"] = f.Type is "DATE" or "DATETIME" or "DOUBLE" or "INTEGER"
        }).ToList();

        var sb = new StringBuilder("{");
        sb.Append("\"_meta\":").Append(JsonSerializer.Serialize(meta)).Append(',');
        sb.Append("\"report\":{\"reportName\":\"x\"},");
        var dataJson = "\"data\":" + JsonSerializer.Serialize(data);
        var fieldsJson = "\"fields\":" + JsonSerializer.Serialize(fieldObjs);
        sb.Append(dataBeforeFields ? dataJson + "," + fieldsJson : fieldsJson + "," + dataJson);
        sb.Append(",\"_links\":{}}");
        return sb.ToString();
    }

    public static IReadOnlyList<(string, string)> Fields(ErcotReport r) => r.Fields.Select(f => (f.Name, f.DataType)).ToList();

    public static IReadOnlyList<(string, string)> Fields(ErcotCorrectionEndpoint e) => e.Fields.Select(f => (f.Name, f.DataType)).ToList();

    /// <summary>The echo of a request's filters.</summary>
    public static IReadOnlyDictionary<string, string> EchoOf(SentRequest r) =>
        Http.Query(r).Where(kv => kv.Key != "size").ToDictionary(kv => kv.Key, kv => kv.Value);
}

internal sealed class FakeStagedScopeWriter : IStagedScopeWriter
{
    public FakeStagedScopeWriter(StagedScopeTable table) => Table = table;

    public StagedScopeTable Table { get; }
    public List<FakeStagedScopeSession> Sessions { get; } = new();

    public Func<FakeStagedScopeSession, StagedScopeApplyRequest, StagedScopeApplyResult> Apply { get; set; } =
        (s, _) => new StagedScopeApplyResult(s.StagedRows, 0, 0);

    public IStagedScopeSession BeginSession()
    {
        var s = new FakeStagedScopeSession(this);
        lock (Sessions) Sessions.Add(s);
        return s;
    }

    public FakeStagedScopeSession Last => Sessions[^1];
}

internal sealed class FakeStagedScopeSession : IStagedScopeSession
{
    private readonly FakeStagedScopeWriter _writer;

    public FakeStagedScopeSession(FakeStagedScopeWriter writer) => _writer = writer;

    public Guid LoadToken { get; } = Guid.NewGuid();
    public int StagedRows { get; private set; }
    public int StageCalls { get; private set; }
    public bool Applied { get; private set; }
    public List<object?[]> Rows { get; } = new();
    public StagedScopeApplyRequest? ApplyRequest { get; private set; }
    public bool Discarded { get; private set; }

    public object? Param(string name) => ApplyRequest?.ScopeParameters.FirstOrDefault(p => p.Name == name)?.Value;

    public Task<int> StageAsync(IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        if (Applied) throw new InvalidOperationException("already applied");
        if (rows.Count == 0) return Task.FromResult(0);
        Rows.AddRange(rows);
        StageCalls++;
        StagedRows += rows.Count;
        return Task.FromResult(rows.Count);
    }

    public Task<StagedScopeApplyResult> ApplyAsync(StagedScopeApplyRequest request, CancellationToken ct)
    {
        if (Applied) throw new InvalidOperationException("already applied");
        ApplyRequest = request;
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

internal sealed class FakeLoadLog : ILoadLogRepository
{
    private long _id;

    public HashSet<string> Completed { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<string> Begun { get; } = new();
    public ConcurrentQueue<(string Key, int Records)> Succeeded { get; } = new();
    public ConcurrentQueue<(string Key, string Message)> Failed { get; } = new();

    public Task<LoadLogHandle?> BeginAsync(string loaderId, Guid runId, string workUnitKey, string workUnitDisplay, CancellationToken ct)
    {
        Begun.Enqueue(workUnitKey);
        lock (Completed)
            if (Completed.Contains(workUnitKey)) return Task.FromResult<LoadLogHandle?>(null);
        return Task.FromResult<LoadLogHandle?>(new LoadLogHandle
        {
            LoadLogId = Interlocked.Increment(ref _id), LoaderId = loaderId, WorkUnitKey = workUnitKey, StartedAtUtc = DateTime.UtcNow
        });
    }

    public Task CompleteSuccessAsync(LoadLogHandle handle, int recordsProcessed, CancellationToken ct)
    {
        Succeeded.Enqueue((handle.WorkUnitKey, recordsProcessed));
        lock (Completed) Completed.Add(handle.WorkUnitKey);
        return Task.CompletedTask;
    }

    public Task CompleteFailureAsync(LoadLogHandle handle, string errorMessage, CancellationToken ct)
    {
        Failed.Enqueue((handle.WorkUnitKey, errorMessage));
        return Task.CompletedTask;
    }

    public Task BeginRunAsync(Guid runId, CancellationToken ct) => Task.CompletedTask;
    public Task CompleteRunAsync(Guid runId, bool success, CancellationToken ct) => Task.CompletedTask;
}

internal sealed class ListLogger : ILogger, ILoggerFactory
{
    public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();

    public string All => string.Join("\n", Entries.Select(e => $"{e.Level}: {e.Text}"));

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue((logLevel, formatter(state, exception) + (exception is null ? string.Empty : " | " + exception)));

    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
}

/// <summary>A manual clock: <see cref="Advance"/> moves both the wall time and the timestamp.</summary>
internal sealed class ManualTime : TimeProvider
{
    private long _ticks;
    private readonly DateTimeOffset _start;

    public ManualTime(DateTimeOffset? start = null) => _start = start ?? new DateTimeOffset(2026, 12, 17, 18, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

    public override DateTimeOffset GetUtcNow() => _start.AddTicks(Interlocked.Read(ref _ticks));
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}

internal sealed class FakeTokens : IErcotTokenProvider
{
    public int Gets;
    public int Refreshes;
    public string Token { get; set; } = "tok-AAAA-1111";

    public string? CurrentToken => Token;

    public Task<string> GetTokenAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Gets);
        return Task.FromResult(Token);
    }

    public Task<string> RefreshAsync(string staleToken, CancellationToken ct)
    {
        Interlocked.Increment(ref Refreshes);
        Token = "tok-BBBB-2222";
        return Task.FromResult(Token);
    }
}

internal static class Make
{
    public const string SecretKey = "sub-key-SECRET-0123456789";
    public const string SecretTokenUrl = "https://ercotb2c.b2clogin.com/token?username=svc%40arm&password=P%40ss-SECRET-987&client_id=cid-SECRET";

    public static ErcotSettings Settings(Action<ErcotSettings>? tweak = null)
    {
        var s = new ErcotSettings
        {
            ConnectionString = "Server=test;Database=ERCOT;Integrated Security=SSPI;",
            TokenUrl = SecretTokenUrl,
            SubscriptionKey = SecretKey,
            RetryCount = 3,
            RetryDelayMs = 1,
            RetryAfterDefaultMs = 1,
            HttpTimeoutSeconds = 30,
            RequestsPerMinute = 6_000_000,
            MisMinIntervalMs = 0,
            StageBatchRows = 10_000
        };
        s.EnabledReports.AddRange(ErcotReports.All.Select(r => r.Name));
        s.CorrectionsEndpoints.AddRange(ErcotCorrectionEndpoints.All.Select(e => e.Name));
        s.FillBlackoutHoursCentral.AddRange(new[] { 11, 12, 13 });
        tweak?.Invoke(s);
        return s;
    }

    /// <summary>Windows for a run starting (and slotted) at a Central wall-clock time.</summary>
    public static ErcotWindows Windows(ErcotSettings s, DateTime startCentral, DateTime? slotCentral = null, bool onDemand = false) =>
        new(s, startCentral, slotCentral ?? startCentral, onDemand, Guid.Parse("11111111-2222-3333-4444-555555555555"));

    public static LoaderRunContext Context(DateTime startCentral, CancellationToken ct = default) => new()
    {
        RunId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        StartedAtUtc = ErcotTime.Instant(startCentral, false).UtcDateTime,
        CancellationToken = ct
    };

    public sealed record ApiRig(ErcotApiClient Client, StubHandler Stub, ErcotSettings Settings, ErcotApiCircuit Circuit, ErcotRunGuard Guard,
        ErcotRequestMeter Meter, ManualTime Time, FakeTokens Tokens, ListLogger Log, HttpClient Http);

    /// <summary>An api.ercot.com client over the REAL handler chain (policy, pacing, circuit, buffering, auth) and a stub transport.</summary>
    public static ApiRig Api(Func<SentRequest, int, HttpResponseMessage> respond, ErcotSettings? s = null)
    {
        s ??= Settings();
        var stub = new StubHandler(respond);
        var time = new ManualTime();
        var tokens = new FakeTokens();
        var log = new ListLogger();
        var circuit = new ErcotApiCircuit(s.SlowFailureSeconds);
        var guard = new ErcotRunGuard();
        var meter = new ErcotRequestMeter();
        var deps = new ErcotHttpDeps(s, tokens, new ErcotRateLimiter(s.RequestsPerMinute), ErcotRateLimiter.FromIntervalMs(0), circuit, guard, meter, time, log,
            new SemaphoreSlim(1, 1));
        var http = new HttpClient(ErcotHttp.Compose(stub, ErcotHttp.ApiHandlers, deps)) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new ErcotApiClient(http, s, circuit, tokens, log);
        return new ApiRig(client, stub, s, circuit, guard, meter, time, tokens, log, http);
    }

    /// <summary>The api client over a given transport and token provider (the hung-B2C test).</summary>
    public static ApiRig Api(StubHandler stub, IErcotTokenProvider tokens, ErcotSettings s, ManualTime? time = null)
    {
        time ??= new ManualTime();
        var log = new ListLogger();
        var circuit = new ErcotApiCircuit(s.SlowFailureSeconds);
        var guard = new ErcotRunGuard();
        var meter = new ErcotRequestMeter();
        var deps = new ErcotHttpDeps(s, tokens, new ErcotRateLimiter(s.RequestsPerMinute), ErcotRateLimiter.FromIntervalMs(0), circuit, guard, meter, time, log,
            new SemaphoreSlim(1, 1));
        var http = new HttpClient(ErcotHttp.Compose(stub, ErcotHttp.ApiHandlers, deps)) { Timeout = Timeout.InfiniteTimeSpan };
        return new ApiRig(new ErcotApiClient(http, s, circuit, tokens, log), stub, s, circuit, guard, meter, time, tokens as FakeTokens ?? new FakeTokens(), log, http);
    }

    public static HttpClient Plain(StubHandler stub, ErcotSettings s, IReadOnlyList<Func<ErcotHttpDeps, DelegatingHandler>> chain)
    {
        var deps = new ErcotHttpDeps(s, new FakeTokens(), new ErcotRateLimiter(6_000_000), ErcotRateLimiter.FromIntervalMs(0),
            new ErcotApiCircuit(s.SlowFailureSeconds), new ErcotRunGuard(), new ErcotRequestMeter(), TimeProvider.System, new ListLogger(),
            new SemaphoreSlim(1, 1));
        return new HttpClient(ErcotHttp.Compose(stub, chain, deps)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// Fake writers whose apply first checks every scope parameter the READER actually sent against the
    /// apply procedure's parameter list in <c>sql/ERCOT/003</c>, so every reader test pins the contract.
    /// </summary>
    public static Dictionary<string, IStagedScopeWriter> Writers(out Dictionary<string, FakeStagedScopeWriter> fakes)
    {
        fakes = ErcotTables.All.ToDictionary(t => t.Name, t => new FakeStagedScopeWriter(t)
        {
            Apply = (session, request) =>
            {
                ApplyContract.Check(t, request);
                return new StagedScopeApplyResult(session.StagedRows, 0, 0);
            }
        }, StringComparer.Ordinal);
        return fakes.ToDictionary(kv => kv.Key, kv => (IStagedScopeWriter)kv.Value, StringComparer.Ordinal);
    }

    public sealed class NoPoints : IErcotPointHistory
    {
        public double? Median { get; set; }
        public Task<double?> MedianPointsAsync(ErcotReport report, DateTime day, CancellationToken ct) => Task.FromResult(Median);
    }

    public sealed record ReaderRig(ErcotUnitReader Reader, ApiRig Api, Dictionary<string, FakeStagedScopeWriter> Writers, StubHandler MisStub,
        StubHandler DashStub, NoPoints Points);

    /// <summary>A unit reader over an asynchronous api stub (one whose answers can hang until cancelled).</summary>
    public static ReaderRig Reader(StubHandler api, ErcotSettings s, Func<SentRequest, int, HttpResponseMessage>? dashboard = null) =>
        Reader(Api(api, new FakeTokens(), s), s, null, dashboard);

    /// <summary>A unit reader whose api / MIS / dashboard transports are stubs and whose writers are fakes.</summary>
    public static ReaderRig Reader(Func<SentRequest, int, HttpResponseMessage> api, ErcotSettings? s = null,
        Func<SentRequest, int, HttpResponseMessage>? mis = null, Func<SentRequest, int, HttpResponseMessage>? dashboard = null)
    {
        s ??= Settings();
        return Reader(Api(api, s), s, mis, dashboard);
    }

    private static ReaderRig Reader(ApiRig rig, ErcotSettings s,
        Func<SentRequest, int, HttpResponseMessage>? mis, Func<SentRequest, int, HttpResponseMessage>? dashboard)
    {
        var misStub = new StubHandler(mis ?? ((_, _) => Http.Status(404)));
        var dashStub = new StubHandler(dashboard ?? ((_, _) => Http.Status(404)));
        var misClient = new ErcotMisClient(Plain(misStub, s, ErcotHttp.MisHandlers), s, rig.Log);
        var writers = Writers(out var fakes);
        var points = new NoPoints();
        var reader = new ErcotUnitReader(rig.Client, misClient, Plain(dashStub, s, ErcotHttp.DashboardHandlers), writers, s, points, new ErcotRunNotes(), rig.Log,
            rig.Time);
        return new ReaderRig(reader, rig, fakes, misStub, dashStub, points);
    }

    public static byte[] ZipOf(string entryName, string content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = zip.CreateEntry(entryName);
            using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
            w.Write(content);
        }

        return ms.ToArray();
    }

    public static byte[] ZipOf(string entryName, byte[] content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = zip.CreateEntry(entryName);
            using var s = e.Open();
            s.Write(content);
        }

        return ms.ToArray();
    }

    /// <summary>An archive list body (API §1.2).</summary>
    public static string ArchiveList(string emil, params (long DocId, string FriendlyName, string PostDatetime)[] docs) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["_meta"] = new Dictionary<string, object?> { ["totalRecords"] = docs.Length, ["pageSize"] = 1000, ["totalPages"] = docs.Length > 0 ? 1 : 0, ["currentPage"] = 1 },
            ["product"] = new Dictionary<string, object?> { ["emilId"] = emil, ["name"] = "x", ["reportTypeId"] = 1 },
            ["archives"] = docs.Select(d => new Dictionary<string, object?>
            {
                ["docId"] = d.DocId, ["friendlyName"] = d.FriendlyName, ["postDatetime"] = d.PostDatetime,
                ["_links"] = new Dictionary<string, object?> { ["endpoint"] = new Dictionary<string, object?> { ["href"] = "x" } }
            }).ToList()
        });
}

/// <summary>
/// A minimal XLSX writer for the annual-file tests: shared strings for text, numbers as <c>v</c>, cells
/// with <c>r</c> references (sparse when a value is null), and raw rows (the stray trailer row cut from the
/// RTM 2013 file).
/// </summary>
internal sealed class XlsxBuilder
{
    private readonly List<(string Name, List<string> RowsXml)> _sheets = new();
    private readonly List<string> _shared = new();

    public XlsxBuilder Sheet(string name)
    {
        _sheets.Add((name, new List<string>()));
        return this;
    }

    /// <summary>A row: string → shared string; decimal/int/double → number; null → no cell (sparse).</summary>
    public XlsxBuilder Row(params object?[] cells)
    {
        var sheet = _sheets[^1];
        var r = sheet.RowsXml.Count + 1;
        var sb = new StringBuilder($"<row r=\"{r}\">");
        for (var i = 0; i < cells.Length; i++)
        {
            var reference = $"{(char)('A' + i)}{r}";
            switch (cells[i])
            {
                case null: break;
                case string s:
                    var idx = _shared.IndexOf(s);
                    if (idx < 0) { _shared.Add(s); idx = _shared.Count - 1; }
                    sb.Append($"<c r=\"{reference}\" t=\"s\"><v>{idx}</v></c>");
                    break;
                case RawNumber raw:
                    sb.Append($"<c r=\"{reference}\"><v>{raw.Text}</v></c>");
                    break;
                default:
                    sb.Append($"<c r=\"{reference}\"><v>{Convert.ToString(cells[i], System.Globalization.CultureInfo.InvariantCulture)}</v></c>");
                    break;
            }
        }

        sb.Append("</row>");
        sheet.RowsXml.Add(sb.ToString());
        return this;
    }

    /// <summary>A verbatim row (its r attribute is rewritten to the next row number).</summary>
    public XlsxBuilder RawRow(string xmlWithoutR)
    {
        var sheet = _sheets[^1];
        var r = sheet.RowsXml.Count + 1;
        sheet.RowsXml.Add(xmlWithoutR.Replace("{r}", r.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return this;
    }

    public sealed record RawNumber(string Text);

    public byte[] Build()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string name, string text)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(text);
            }

            const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            var sheets = string.Join(string.Empty, _sheets.Select((s, i) => $"<sheet name=\"{s.Name}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>"));
            Put("xl/workbook.xml", $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"{main}\" xmlns:r=\"{rel}\"><sheets>{sheets}</sheets></workbook>");
            var rels = string.Join(string.Empty, _sheets.Select((_, i) =>
                $"<Relationship Id=\"rId{i + 1}\" Type=\"{rel}/worksheet\" Target=\"worksheets/Sheet{i + 1}.xml\"/>"));
            Put("xl/_rels/workbook.xml.rels",
                $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{rels}" +
                $"<Relationship Id=\"rId99\" Type=\"{rel}/sharedStrings\" Target=\"sharedStrings.xml\"/></Relationships>");
            for (var i = 0; i < _sheets.Count; i++)
                Put($"xl/worksheets/Sheet{i + 1}.xml",
                    $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"{main}\" xmlns:r=\"{rel}\"><dimension ref=\"A1\" /><sheetData>" +
                    string.Join(string.Empty, _sheets[i].RowsXml) + "</sheetData></worksheet>");
            Put("xl/sharedStrings.xml",
                $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><sst xmlns=\"{main}\" count=\"{_shared.Count}\" uniqueCount=\"{_shared.Count}\">" +
                string.Join(string.Empty, _shared.Select(s => $"<si><t>{System.Security.SecurityElement.Escape(s)}</t></si>")) + "</sst>");
        }

        return ms.ToArray();
    }
}

/// <summary>The apply-parameter contract: every scope parameter a reader sends exists on its apply in 003.</summary>
internal static class ApplyContract
{
    private static readonly string Procs = File.ReadAllText(RepoPaths.ProceduresScript);
    private static readonly ConcurrentDictionary<string, HashSet<string>> Cache = new(StringComparer.Ordinal);

    public static ConcurrentBag<(string Table, string Parameter)> Seen { get; } = new();

    public static void Check(StagedScopeTable table, StagedScopeApplyRequest request)
    {
        var declared = Cache.GetOrAdd(table.ApplyProcedure,
            p => SqlText.ProcedureParameters(Procs, p).Select(x => x.Name).ToHashSet(StringComparer.Ordinal));
        foreach (var p in request.ScopeParameters)
        {
            if (!declared.Contains(p.Name))
                throw new InvalidOperationException($"{table.ApplyProcedure} declares no {p.Name} (sql/ERCOT/003).");
            Seen.Add((table.Name, p.Name));
        }
    }
}
