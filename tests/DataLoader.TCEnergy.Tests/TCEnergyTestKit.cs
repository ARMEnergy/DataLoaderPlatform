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

namespace DataLoader.TCEnergy.Tests;

// CODE_TESTER kit: deterministic, offline fakes and builders. No network, no database: every HTTP
// answer comes from Transport, every write lands in FakeScopeWriter, every load-log row in FakeLoadLog.

/// <summary>Paths, fixtures, settings and clocks.</summary>
internal static class Kit
{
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

    public static string SqlDirectory => Path.Combine(RepoRoot, "sql", "TCEnergy");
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

    public static string FixtureText(string relative) => Encoding.UTF8.GetString(Fixture(relative));

    /// <summary>The probe's <c>.meta.txt</c> as name → value ("Status" → "200 OK", "ETag" → "\"…\"").</summary>
    public static IReadOnlyDictionary<string, string> Meta(string relative)
    {
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadAllLines(FixturePath(relative + ".meta.txt")))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && !meta.ContainsKey(line[..colon].Trim())) meta[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return meta;
    }

    public static int Status(string relative) => int.Parse(Meta(relative)["Status"].Split(' ')[0], CultureInfo.InvariantCulture);

    /// <summary>Every captured GDSR body: (file, requested gas day, HTTP status).</summary>
    public static IEnumerable<(string File, DateTime Day, int Status)> GdsrFixtures() =>
        Directory.GetFiles(FixturePath("gdsr"), "gdsr_20*.json")
            .Select(Path.GetFileName)
            .Select(f => (File: "gdsr/" + f!, Match: Regex.Match(f!, @"^gdsr_(\d{4}-\d{2}-\d{2})")))
            .Select(x => (x.File, DateTime.ParseExact(x.Match.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture), Status(x.File)))
            .OrderBy(x => x.File, StringComparer.Ordinal);

    /// <summary>Settings for the reader and pipeline tests: every endpoint, the design's chart hours, no backoff.</summary>
    public static TCEnergySettings Settings(Action<TCEnergySettings>? tweak = null)
    {
        var s = new TCEnergySettings
        {
            ConnectionString = "Server=unit-test-no-such-host;Database=TCEnergy;Integrated Security=SSPI;",
            EnabledEndpoints = new List<string> { "gdsr", "dop", "dop-history", "chart" },
            ChartReadHoursCentral = new List<int> { 7, 13, 19 },
            RetryDelayMs = 0
        };
        tweak?.Invoke(s);
        return s;
    }

    public static readonly Guid RunId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    /// <summary>A US Central wall clock → UTC (the dispatcher's zone).</summary>
    public static DateTime Utc(DateTime central) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(central, DateTimeKind.Unspecified), DataLoader.Core.Dispatcher.CentralTime.Zone);

    /// <summary>A run context from Central wall clocks; <paramref name="slotCentral"/> null = no dispatcher slot.</summary>
    public static LoaderRunContext Context(
        DateTime startCentral, DateTime? slotCentral = null, bool onDemand = false, Guid? runId = null,
        DateTime? dateFrom = null, DateTime? dateTo = null, CancellationToken ct = default) => new()
    {
        RunId = runId ?? RunId,
        StartedAtUtc = Utc(startCentral),
        ScheduledAt = slotCentral is null ? null : new DateTimeOffset(Utc(slotCentral.Value), TimeSpan.Zero),
        IsOnDemandRequest = onDemand,
        DateFrom = dateFrom,
        DateTo = dateTo,
        CancellationToken = ct
    };

    public static TCEnergyWindows Windows(TCEnergySettings s, DateTime startCentral, DateTime? slotCentral = null) =>
        new(s, Context(startCentral, slotCentral));

    public static DateTime D(string iso) => DateTime.ParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>GDSR bodies: the real 2026-12-15 body re-stamped for any gas day, plus raw-text edits.</summary>
internal static class GdsrJson
{
    public const string TemplateFile = "gdsr/gdsr_2026-12-15.json";

    public static string Template => Kit.FixtureText(TemplateFile);

    /// <summary>The real body for gas day <paramref name="day"/> (gasDay echoed, asofDay D+1 10:02:20.257).</summary>
    public static string For(DateTime day, string? asOf = null) => Template
        .Replace("\"gasDay\": \"2026-12-15 08:00:00\"", $"\"gasDay\": \"{day:yyyy-MM-dd} 08:00:00\"")
        .Replace("\"asofDay\": \"2026-12-16 10:02:20.257000\"",
            $"\"asofDay\": \"{asOf ?? day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 10:02:20.257000"}\"");

    public static byte[] Bytes(DateTime day) => Encoding.UTF8.GetBytes(For(day));
}

/// <summary>What one request carried.</summary>
internal sealed record SentRequest(string Url, string? IfNoneMatch, string? UserAgent);

/// <summary>
/// The socket stand-in: answers by URL (a queue per URL, the last answer repeating; else
/// <see cref="Fallback"/>; else 404 "unrouted"), records every request in order, and stamps
/// <c>response.RequestMessage</c> exactly as <c>SocketsHttpHandler</c> does (the retry policy reads
/// the request's options through it).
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

    /// <summary>Answers any URL without a route (null = fall through to 404).</summary>
    public Func<string, HttpResponseMessage?>? Fallback { get; set; }

    /// <summary>Awaited before each answer (to hang a URL until cancelled, or to observe concurrency).</summary>
    public Func<string, CancellationToken, Task>? BeforeAnswer { get; set; }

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
        lock (_routes) _routes.Remove(url);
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
                request.Headers.TryGetValues("If-None-Match", out var inm) ? string.Join(",", inm) : null,
                request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : null));
            lock (Events) Events.Add("GET " + Urls.Describe(url));
        }

        if (BeforeAnswer is not null) await BeforeAnswer(url, ct);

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

        response.RequestMessage = request;   // as SocketsHttpHandler does
        return response;
    }
}

/// <summary>The four URLs exactly as the design names them (§2, §4).</summary>
internal static class Urls
{
    public const string Aws = "https://f51561ras5.execute-api.us-west-2.amazonaws.com/production/";
    public const string Web = "https://www.tccustomerexpress.com/";

    public static string Gdsr(DateTime day) => $"{Aws}gdsr?date={day:yyyy-MM-dd}";
    public const string Dop = Web + "alberta/dashboard/ngtl-dop-dashboard.json";
    public const string DopHistory = Web + "alberta/dashboard/ngtldash.csv";
    public const string Chart = Aws + "chart/csv";

    public static string Describe(string url) =>
        url.StartsWith(Aws + "gdsr?date=", StringComparison.Ordinal) ? "gdsr " + url[(Aws.Length + "gdsr?date=".Length)..]
        : url == Dop ? "dop"
        : url == DopHistory ? "dop-history"
        : url == Chart ? "chart"
        : url;
}

/// <summary>Response builders. Header values mirror the captured probes.</summary>
internal static class Res
{
    public static HttpResponseMessage Bytes(int status, byte[] body, string mediaType = "application/json") =>
        new((HttpStatusCode)status)
        {
            Content = new ByteArrayContent(body) { Headers = { { "Content-Type", mediaType } } }
        };

    public static HttpResponseMessage Text(int status, string body, string mediaType = "text/plain") =>
        Bytes(status, Encoding.UTF8.GetBytes(body), mediaType);

    public static HttpResponseMessage Json(int status, string body) => Bytes(status, Encoding.UTF8.GetBytes(body));

    public static HttpResponseMessage Html(int status = 200) =>
        Text(status, "<!DOCTYPE html><html><body>Request blocked by the edge</body></html>", "text/html");

    public static HttpResponseMessage Gdsr(DateTime day) => Json(200, GdsrJson.For(day));

    /// <summary>The captured 500 for D = today (API §3.4).</summary>
    public static HttpResponseMessage NotEnoughData() => Bytes(500, Kit.Fixture("gdsr/gdsr_2026-12-16.json"));

    /// <summary>The captured 502 (future, malformed and pre-history dates).</summary>
    public static HttpResponseMessage Gdsr502() => Bytes(502, Kit.Fixture("gdsr/gdsr_2026-12-17.json"));

    public static readonly DateTimeOffset DopLastModified = new(2026, 12, 16, 14, 25, 29, TimeSpan.Zero);
    public const string DopETag = "\"6a812d4d698ddd1:0\"";

    public static HttpResponseMessage Dop(byte[]? body = null, string? etag = DopETag, DateTimeOffset? lastModified = null, bool noLastModified = false)
    {
        var r = Bytes(200, body ?? Kit.Fixture("dop/dop_norn.json"));
        if (etag is not null) r.Headers.TryAddWithoutValidation("ETag", etag);
        if (!noLastModified) r.Content.Headers.LastModified = lastModified ?? DopLastModified;
        return r;
    }

    public static HttpResponseMessage NotModified() => new(HttpStatusCode.NotModified) { Content = new ByteArrayContent(Array.Empty<byte>()) };

    public const string ChartFile = "chart/chart_20261217T0130Z.csv.gz";
    public const string ChartDisposition = "attachment; filename=\"NGTL Chart Data 2025_06_17-2027_10_31.csv\"";

    public static HttpResponseMessage Chart(byte[]? body = null, string? disposition = ChartDisposition)
    {
        var r = Bytes(200, body ?? Kit.Fixture(ChartFile), "text/csv");
        if (disposition is not null) r.Content.Headers.TryAddWithoutValidation("Content-Disposition", disposition);
        return r;
    }

    public const string HistoryFile = "dop-history/ngtldash.csv.gz";

    public static HttpResponseMessage History(byte[]? body = null)
    {
        var r = Bytes(200, body ?? Kit.Fixture(HistoryFile), "application/octet-stream");
        r.Headers.TryAddWithoutValidation("ETag", "\"79ebba2ba58cdd1:0\"");
        r.Content.Headers.LastModified = new DateTimeOffset(2026, 12, 15, 15, 1, 32, TimeSpan.Zero);
        return r;
    }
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
        Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(_sent, 0, _sent.Length);

    protected override bool TryComputeLength(out long length)
    {
        length = _declared;
        return true;
    }
}

/// <summary>A body that sends a prefix and then stalls until the read is cancelled (bounded at 30 s).</summary>
internal sealed class StallingContent : HttpContent
{
    public StallingContent() => Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"message\": "), ct);
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
    }

    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new StallingStream());

    protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
        Task.FromResult<Stream>(new StallingStream());

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    private sealed class StallingStream : Stream
    {
        private bool _sentPrefix;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_sentPrefix)
            {
                _sentPrefix = true;
                var prefix = Encoding.UTF8.GetBytes("{\"message\": ");
                prefix.CopyTo(buffer);
                return prefix.Length;
            }
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
    public List<int> BatchSizes { get; } = new();
    public int ApplyCalls { get; private set; }
    public StagedScopeApplyRequest? ApplyRequest { get; private set; }
    public int StagedRowsAtApply { get; private set; } = -1;
    public List<Exception?> DiscardCauses { get; } = new();
    public bool Discarded { get; private set; }

    public object? Parameter(string name) => ApplyRequest!.ScopeParameters.Single(p => p.Name == name).Value;

    public StagedScopeParameter ParameterSpec(string name) => ApplyRequest!.ScopeParameters.Single(p => p.Name == name);

    public Task<int> StageAsync(IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        if (Applied) throw new InvalidOperationException("stage after apply");
        if (rows.Count == 0) return Task.FromResult(0);
        foreach (var r in rows) Rows.Add((object?[])r.Clone());
        BatchSizes.Add(rows.Count);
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
        StagedRowsAtApply = StagedRows;
        _writer.Event($"apply {_writer.Table.Name}");
        var result = _writer.Apply(this, request);   // may throw: then nothing is marked applied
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

    /// <summary>Configures each writer as it is created (e.g. an apply that refuses).</summary>
    public Action<FakeScopeWriter>? Configure { get; set; }

    public IStagedScopeWriter Create(StagedScopeTable table, string connectionString, StagedScopeWriterOptions? options)
    {
        var writer = new FakeScopeWriter(table, _events, options);
        Configure?.Invoke(writer);
        Writers[table.Name] = writer;
        ConnectionStrings.Add(connectionString);
        return writer;
    }

    public FakeScopeWriter Gdsr => Writers[TCEnergyEndpoints.GdsrTable.Name];
    public FakeScopeWriter Dop => Writers[TCEnergyEndpoints.DopTable.Name];
    public FakeScopeWriter Chart => Writers[TCEnergyEndpoints.ChartTable.Name];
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

/// <summary>The completed settled GDSR keys; <see cref="Snapshot"/> null = the read failed.</summary>
internal sealed class FakeLoadHistory : ITCEnergyLoadHistory
{
    public TCEnergyLoadHistorySnapshot Snapshot { get; set; } = TCEnergyLoadHistorySnapshot.Unavailable;
    public int Reads { get; private set; }

    /// <summary>The failure window the pipeline asked for (the start of today, Central, in UTC); null = not asked.</summary>
    public DateTime? FailedSinceUtc { get; private set; }

    public Task<TCEnergyLoadHistorySnapshot> ReadAsync(CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(Snapshot);
    }

    public Task<TCEnergyLoadHistorySnapshot> ReadAsync(DateTime failedSinceUtc, CancellationToken ct)
    {
        FailedSinceUtc = failedSinceUtc;
        return ReadAsync(ct);
    }

    /// <summary>Every settled key from <paramref name="from"/> to <paramref name="to"/> completed, minus <paramref name="except"/>.</summary>
    public static TCEnergyLoadHistorySnapshot Completed(DateTime from, DateTime to, params DateTime[] except)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var d = from; d <= to; d = d.AddDays(1))
            if (!except.Contains(d))
                keys.Add(TCEnergyWorkUnitProvider.GdsrSettledKey(d));
        return new TCEnergyLoadHistorySnapshot(true, keys);
    }
}

/// <summary><c>arm.usp_GetDopLatestEtag</c> in memory; <see cref="Throw"/> models an unclassified failure.</summary>
internal sealed class FakeEtagSource : IDopEtagSource
{
    public string? ETag { get; set; }
    public Exception? Throw { get; set; }
    public int Reads { get; private set; }

    public Task<string?> ReadLatestEtagAsync(CancellationToken ct)
    {
        Reads++;
        if (Throw is not null) throw Throw;
        return Task.FromResult(ETag);
    }
}

internal sealed class ListLogger : ILogger, ILoggerProvider, ILoggerFactory
{
    public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();

    public string All => string.Join("\n", Entries.Select(e => $"{e.Level}: {e.Text}"));

    public IEnumerable<string> At(LogLevel level) => Entries.Where(e => e.Level == level).Select(e => e.Text);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue((logLevel, formatter(state, exception)));

    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
}

/// <summary>Records every wait instead of waiting.</summary>
internal sealed class DelayRecorder
{
    public List<TimeSpan> Waits { get; } = new();

    public Task Delay(TimeSpan delay, CancellationToken ct)
    {
        lock (Waits) Waits.Add(delay);
        return Task.CompletedTask;
    }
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

/// <summary>Minimal T-SQL slicing for the shapes sql/TCEnergy 002/003 use (the Gaslytics/Eurostat helper). Not a parser.</summary>
internal static class SqlScript
{
    internal readonly record struct Column(string Name, string SqlType, bool NotNull);

    internal readonly record struct Parameter(string Name, string SqlType, bool ReadOnly, bool HasDefault, string? Default);

    public static string Read(string file) => File.ReadAllText(Path.Combine(Kit.SqlDirectory, file));

    public static string Types => Read("002_CreateTCEnergyTvpTypes.sql");
    public static string Procedures => Read("003_CreateTCEnergyProcedures.sql");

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
        var header = new Regex($@"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+{ObjectPattern(procName)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)
            .Match(code);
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
        var header = new Regex($@"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+{ObjectPattern(procName)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)
            .Match(code);
        if (!header.Success) throw new InvalidOperationException($"No procedure {procName}.");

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

            var m = Regex.Match(item,
                @"^\[?(?<n>\w+)\]?\s+(?<t>[A-Z0-9]+(?:\(\s*\d+\s*(?:,\s*\d+\s*)?\))?)\s*(?<nn>NOT NULL|NULL)?",
                RegexOptions.IgnoreCase);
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
/// The production reader stack over fakes: the REAL retry policy and buffering handler (the module's
/// order: retry → per-attempt timeout → buffering → transport), the real fetcher, stager, readers,
/// probe, provider and pipeline; fake writers, load log, load history and ETag source.
/// </summary>
internal sealed class Rig
{
    public Rig(Action<TCEnergySettings>? tweak = null)
    {
        Settings = Kit.Settings(tweak);
        Http = new Transport(Events);
        Writers = new FakeWriterFactory(Events);
        LoadLog = new FakeLoadLog(Events);
    }

    public List<string> Events { get; } = new();
    public TCEnergySettings Settings { get; }
    public Transport Http { get; }
    public FakeWriterFactory Writers { get; }
    public FakeLoadLog LoadLog { get; }
    public FakeLoadHistory History { get; } = new();
    public FakeEtagSource Etags { get; } = new();
    public ListLogger Log { get; } = new();
    public DelayRecorder Delays { get; } = new();

    /// <summary>A client built exactly as the module builds one (without IHttpClientFactory).</summary>
    public HttpClient Client(string name = "test")
    {
        var policy = TCEnergyHttp.Build(Settings.RetryCount, Settings.RetryDelayMs, Settings.HttpTimeoutSeconds, Log, name);
        var buffering = new TCEnergyBufferingHandler(TCEnergyEndpoints.All.Max(Settings.MaxBytesFor)) { InnerHandler = Http };
        return new HttpClient(new PolicyHttpMessageHandler(policy) { InnerHandler = buffering }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public TCEnergyApiClient Api() => new(Client("aws"), Client("web"), Settings, Log);

    public TCEnergyFetcher Fetcher(TimeSpan? budget = null) => new(Api(), Settings, budget);

    public TCEnergyStager Stager() => new(
        new[] { TCEnergyEndpoints.GdsrTable, TCEnergyEndpoints.DopTable, TCEnergyEndpoints.ChartTable }
            .Select(t => Writers.Create(t, Settings.ConnectionString, new StagedScopeWriterOptions())),
        Settings.StageBatchRows);

    public GdsrReader Gdsr() => new(Fetcher(), Stager(), Log);
    public DopReader Dop() => new(Fetcher(), Stager(), Log);
    public ChartReader Chart() => new(Fetcher(), Stager(), Settings, Log, Delays.Delay);
    public DopProbe Probe() => new(Fetcher(), Etags, Log);

    public TCEnergyRunState Run(DateTime startCentral, DateTime? slotCentral = null) =>
        new(Kit.RunId, Kit.Windows(Settings, startCentral, slotCentral));

    public TCEnergyPipeline Pipeline()
    {
        var fetcher = Fetcher();
        var stager = Stager();
        var reader = new TCEnergyUnitReader(
            new GdsrReader(fetcher, stager, Log),
            new DopReader(fetcher, stager, Log),
            new ChartReader(fetcher, stager, Settings, Log, Delays.Delay));
        return new TCEnergyPipeline(new TCEnergyWorkUnitProvider(Settings), reader, new DopProbe(fetcher, Etags, Log),
            History, LoadLog, Settings, Log);
    }

    /// <summary>Answers every endpoint with a healthy body (GDSR re-stamped per requested day).</summary>
    public Rig ServeHealthy()
    {
        Http.Fallback = url =>
            url.StartsWith(Urls.Aws + "gdsr?date=", StringComparison.Ordinal)
                ? Res.Gdsr(Kit.D(url[(Urls.Aws.Length + "gdsr?date=".Length)..]))
                : null;
        Http.Route(Urls.Dop, () => Res.Dop());
        Http.Route(Urls.Chart, () => Res.Chart());
        Http.Route(Urls.DopHistory, () => Res.History());
        return this;
    }

    public static TCEnergyWorkUnit GdsrUnit(TCEnergyUnitKind kind, DateTime day) => new()
    {
        Endpoint = TCEnergyEndpoints.Gdsr,
        Kind = kind,
        ResumeKey = TCEnergyWorkUnitProvider.GdsrSettledKey(day) + (kind == TCEnergyUnitKind.GdsrFresh ? ";run=x" : string.Empty),
        GasDay = day,
        Label = $"gas day {day:yyyy-MM-dd}"
    };

    public static TCEnergyWorkUnit Unit(TCEnergyEndpoint endpoint, TCEnergyUnitKind kind, DopProbeResult? probe = null) => new()
    {
        Endpoint = endpoint,
        Kind = kind,
        ResumeKey = endpoint.Name + ";test",
        Label = "test",
        Probe = probe
    };
}
