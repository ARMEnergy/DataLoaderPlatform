using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.Eurostat.Tests;

// CODE_TESTER kit: deterministic, offline fakes and builders (no network, no database). The names
// differ from TestSupport.cs (the CODER's StubHandler / RecordingWriter), which stays as it is.

/// <summary>The three URLs the loader may ask for, exactly as the design specifies them (§3.2, §3.3).</summary>
internal static class Urls
{
    public const string Base = "https://ec.europa.eu/eurostat/api/dissemination/";

    public static string Dataflow(string code) => $"{Base}sdmx/2.1/dataflow/ESTAT/{code}";
    public static string Fallback(string code) => $"{Base}statistics/1.0/data/{code}?lang=EN&lastTimePeriod=1";
    public static string Data(string code) => $"{Base}statistics/1.0/data/{code}?lang=EN";

    /// <summary>"dataflow nrg_x" / "fallback nrg_x" / "data nrg_x" for an event log.</summary>
    public static string Describe(string url)
    {
        foreach (var d in EurostatDescriptors.All)
        {
            if (url == Dataflow(d.Code)) return $"dataflow {d.Code}";
            if (url == Fallback(d.Code)) return $"fallback {d.Code}";
            if (url == Data(d.Code)) return $"data {d.Code}";
        }
        return $"other {url}";
    }
}

/// <summary>Canned responses.</summary>
internal static class R
{
    public static HttpResponseMessage Body(int status, string body, string mediaType = "application/json") =>
        new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    public static HttpResponseMessage Bytes(int status, byte[] body, string mediaType = "application/json")
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        return new HttpResponseMessage((HttpStatusCode)status) { Content = content };
    }

    public static HttpResponseMessage Json(string body) => Body(200, body);
    public static HttpResponseMessage Xml(string body, int status = 200) => Body(status, body, "application/xml");
    public static HttpResponseMessage Html(string body = "<!DOCTYPE html><html><body>Service under maintenance</body></html>") =>
        Body(200, body, "text/html");

    /// <summary>A JSON-stat error body: <c>{"error":[{"status":s,"id":id,"label":"..."}]}</c>.</summary>
    public static string ErrorBody(int status, int id, string label) =>
        $"{{\"error\":[{{\"status\":{status},\"id\":{id},\"label\":\"{label}\"}}]}}";

    public static HttpResponseMessage Error(int status, int id, string label) => Body(status, ErrorBody(status, id, label));

    public const string AsyncLabel = "ASYNCHRONOUS_RESPONSE. Your request will be treated asynchronously. Please try again later.";

    public static HttpResponseMessage Async() => Error(413, 413, AsyncLabel);
}

/// <summary>
/// An HTTP transport answering per exact URL from a sequence (the last answer repeats), recording
/// every request into a shared event list. An unrouted URL answers 404 and is recorded in <see cref="Unrouted"/>.
/// </summary>
internal sealed class RoutedHandler : HttpMessageHandler
{
    private readonly Dictionary<string, List<Func<HttpResponseMessage>>> _routes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);

    public RoutedHandler(List<string>? events = null) => Events = events ?? new List<string>();

    public List<string> Events { get; }
    public List<string> Requests { get; } = new();
    public List<string> Unrouted { get; } = new();

    /// <summary>Called before each answer is produced (e.g. to observe the in-flight state).</summary>
    public Action<string>? OnRequest { get; set; }

    /// <summary>Awaited before each answer (e.g. to hang one URL until the request is cancelled).</summary>
    public Func<string, CancellationToken, Task>? BeforeAnswer { get; set; }

    public RoutedHandler Route(string url, params Func<HttpResponseMessage>[] answers)
    {
        if (!_routes.TryGetValue(url, out var list)) _routes[url] = list = new List<Func<HttpResponseMessage>>();
        list.AddRange(answers);
        return this;
    }

    /// <summary>Replaces every answer for the URL.</summary>
    public RoutedHandler Reroute(string url, params Func<HttpResponseMessage>[] answers)
    {
        _routes.Remove(url);
        return Route(url, answers);
    }

    public int Count(string url) => Requests.Count(r => r == url);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        await Task.Yield();
        var url = request.RequestUri!.ToString();
        lock (Requests)
        {
            Requests.Add(url);
            Events.Add("GET " + Urls.Describe(url));
        }
        OnRequest?.Invoke(url);
        if (BeforeAnswer is not null) await BeforeAnswer(url, ct);

        if (!_routes.TryGetValue(url, out var answers) || answers.Count == 0)
        {
            Unrouted.Add(url);
            return R.Body(404, "unrouted in test", "text/plain");
        }

        var n = _calls.TryGetValue(url, out var c) ? c : 0;
        _calls[url] = n + 1;
        var answer = answers[Math.Min(n, answers.Count - 1)];
        return answer();   // may throw: a transport fault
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

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        stream.WriteAsync(_sent, 0, _sent.Length);

    protected override bool TryComputeLength(out long length)
    {
        length = _declared;
        return true;
    }
}

/// <summary>A body that sends a prefix and then never finishes until the read is cancelled (bounded at 30 s).</summary>
internal sealed class StallingContent : HttpContent
{
    public StallingContent() => Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"version\":\"2.0\","), ct);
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
                var prefix = Encoding.UTF8.GetBytes("{\"version\":\"2.0\",");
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

    public Task<int> StageAsync(IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        if (Applied) throw new InvalidOperationException("stage after apply");
        if (rows.Count == 0) return Task.FromResult(0);
        foreach (var r in rows) Rows.Add((object?[])r.Clone());
        BatchSizes.Add(rows.Count);
        StageCalls++;
        StagedRows += rows.Count - _writer.LostRowsPerBatch;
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
    public int LostRowsPerBatch { get; set; }

    /// <summary>What the apply procedure answers; throw to refuse.</summary>
    public Func<FakeScopeSession, StagedScopeApplyRequest, StagedScopeApplyResult> Apply { get; set; } =
        (s, _) => new StagedScopeApplyResult(s.StagedRows, 0, 0);

    public FakeScopeSession Session => Sessions.Single();

    public IStagedScopeSession BeginSession()
    {
        var session = new FakeScopeSession(this);
        Sessions.Add(session);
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

    /// <summary>Configures each writer as it is created (e.g. an apply that refuses).</summary>
    public Action<FakeScopeWriter>? Configure { get; set; }

    public IStagedScopeWriter Create(StagedScopeTable table, string connectionString, StagedScopeWriterOptions? options)
    {
        var writer = new FakeScopeWriter(table, _events, options);
        Configure?.Invoke(writer);
        Writers[table.Name] = writer;
        return writer;
    }

    public FakeScopeWriter For(EurostatDatasetDescriptor d) => Writers[d.TableName];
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
        Begun.Add(workUnitKey);
        lock (_events) _events.Add($"begin-log {workUnitKey}");
        if (Completed.Contains(workUnitKey)) return Task.FromResult<LoadLogHandle?>(null);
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
        Succeeded.Add((handle.WorkUnitKey, recordsProcessed));
        Completed.Add(handle.WorkUnitKey);
        lock (_events) _events.Add($"ok {handle.WorkUnitKey}");
        return Task.CompletedTask;
    }

    public Task CompleteFailureAsync(LoadLogHandle handle, string errorMessage, CancellationToken ct)
    {
        Failed.Add((handle.WorkUnitKey, errorMessage));
        lock (_events) _events.Add($"fail {handle.WorkUnitKey}");
        return Task.CompletedTask;
    }

    public Task BeginRunAsync(Guid runId, CancellationToken ct) => Task.CompletedTask;
    public Task CompleteRunAsync(Guid runId, bool success, CancellationToken ct) => Task.CompletedTask;
}

/// <summary><c>arm.Dataset</c> as a dictionary; null models "could not be read".</summary>
internal sealed class FakeDatasetState : IEurostatDatasetState
{
    public Dictionary<string, EurostatReleaseToken>? Loaded { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Reads { get; private set; }

    public Task<IReadOnlyDictionary<string, EurostatReleaseToken>?> ReadAsync(CancellationToken ct)
    {
        Reads++;
        return Task.FromResult<IReadOnlyDictionary<string, EurostatReleaseToken>?>(Loaded);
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

/// <summary>
/// A small, VALID JSON-stat 2.0 body for any descriptor: by default one code per non-time dimension
/// (geo has two) and two months, dense values. Every knob is settable so a test can break exactly one thing.
/// </summary>
internal sealed class JsonStat
{
    private static readonly Dictionary<string, string[]> DefaultCodes = new(StringComparer.Ordinal)
    {
        ["freq"] = new[] { "M" },
        ["nrg_bal"] = new[] { "IPRD" },
        ["siec"] = new[] { "G3000" },
        ["partner"] = new[] { "NO" },
        ["unit"] = new[] { "MIO_M3" },
        ["indic_nrg"] = new[] { "HDD" },
        ["geo"] = new[] { "AT", "BE" },
        ["time"] = new[] { "2026-01", "2026-02" }
    };

    public JsonStat(EurostatDatasetDescriptor dataset)
    {
        Dataset = dataset;
        Ids = dataset.DimensionIds.ToList();
        foreach (var id in Ids) Codes[id] = (DefaultCodes.TryGetValue(id, out var c) ? c : new[] { "X" }).ToList();
        Dense();
    }

    /// <summary>Refills <see cref="Values"/> with one value per cell of the current cube (after changing codes).</summary>
    public JsonStat Dense()
    {
        Values.Clear();
        var cells = CellCount;
        for (long i = 0; i < cells; i++) Values[i] = (i + 1).ToString(CultureInfo.InvariantCulture) + ".5";
        return this;
    }

    public EurostatDatasetDescriptor Dataset { get; }
    public List<string> Ids { get; set; }
    public Dictionary<string, List<string>> Codes { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, string>> LabelOverrides { get; } = new(StringComparer.Ordinal);

    /// <summary>Flat index → the JSON number text.</summary>
    public SortedDictionary<long, string> Values { get; } = new();

    /// <summary>Flat index → status string.</summary>
    public SortedDictionary<long, string> Status { get; } = new();

    public Dictionary<string, string> StatusLabels { get; } = new(StringComparer.Ordinal)
    {
        ["p"] = "provisional", ["e"] = "estimated", ["m"] = "missing value; data cannot exist", ["|C"] = "|confidential",
        ["bp"] = "break in time series, provisional"
    };

    public string? Updated { get; set; } = "2026-12-16T11:00:00+0100";
    public string? UpdateStructure { get; set; } = "2026-12-15T23:00:00+0100";

    /// <summary>The OBS_COUNT annotation's title; null = the number of values (always consistent).</summary>
    public string? ObsCount { get; set; }

    public bool OmitObsCount { get; set; }
    public string? ExtensionId { get; set; }
    public string DsdVersion { get; set; } = "211.0";
    public string Title { get; set; } = "Synthetic dataset";
    public string Class { get; set; } = "dataset";
    public List<string> ExtraAnnotations { get; } = new();
    public Dictionary<string, long>? SizeOverride { get; set; }
    public bool ValueAsArray { get; set; }
    public bool StatusAsArray { get; set; }
    public bool IndexAsArray { get; set; }

    /// <summary>Root properties in this order (default puts <c>value</c> before the structure, as Eurostat does).</summary>
    public string[] RootOrder { get; set; } = { "version", "class", "label", "source", "updated", "value", "status", "id", "size", "dimension", "extension" };

    public long CellCount => Ids.Aggregate(1L, (acc, id) => acc * Codes[id].Count);

    public EurostatReleaseToken Token => new(Instant(Updated!), UpdateStructure is null ? null : Instant(UpdateStructure));

    private static DateTimeOffset Instant(string text) =>
        EurostatTime.TryParseVendorTimestamp(text, out var v) ? v : throw new FormatException($"test body timestamp '{text}'");

    /// <summary>The probe that agrees with this body (as the primary dataflow probe would give it).</summary>
    public EurostatProbeResult Probe(EurostatProbeSource source = EurostatProbeSource.Dataflow) => new()
    {
        DatasetCode = Dataset.Code,
        Token = Token,
        ObsCount = source == EurostatProbeSource.Dataflow ? long.Parse(ObsCount ?? Values.Count.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) : null,
        PeriodOldest = Codes["time"].Min(),
        PeriodLatest = Codes["time"].Max(),
        DsdVersion = DsdVersion,
        Source = source
    };

    /// <summary>The dataflow XML that agrees with this body.</summary>
    public string Dataflow() => Xml.Dataflow(Dataset.Code, Updated, UpdateStructure, ObsCount ?? Values.Count.ToString(CultureInfo.InvariantCulture));

    public string Build()
    {
        string Q(string s) => System.Text.Json.JsonSerializer.Serialize(s);

        var parts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["version"] = Q("2.0"),
            ["class"] = Q(Class),
            ["label"] = Q(Title),
            ["source"] = Q("ESTAT"),
            ["updated"] = Updated is null ? "null" : Q(Updated)
        };

        if (ValueAsArray)
        {
            var cells = CellCount;
            parts["value"] = "[" + string.Join(",", Enumerable.Range(0, (int)cells)
                .Select(i => Values.TryGetValue(i, out var v) ? v : "null")) + "]";
        }
        else
        {
            parts["value"] = "{" + string.Join(",", Values.Reverse().Select(kv => $"\"{kv.Key}\":{kv.Value}")) + "}";
        }

        if (Status.Count > 0)
        {
            parts["status"] = StatusAsArray
                ? "[" + string.Join(",", Enumerable.Range(0, (int)CellCount).Select(i => Status.TryGetValue(i, out var s) ? Q(s) : "null")) + "]"
                : "{" + string.Join(",", Status.Select(kv => $"\"{kv.Key}\":{Q(kv.Value)}")) + "}";
        }

        parts["id"] = "[" + string.Join(",", Ids.Select(Q)) + "]";
        parts["size"] = "[" + string.Join(",", Ids.Select(id => SizeOverride is not null && SizeOverride.TryGetValue(id, out var s)
            ? s.ToString(CultureInfo.InvariantCulture)
            : Codes[id].Count.ToString(CultureInfo.InvariantCulture))) + "]";

        var dims = new List<string>();
        foreach (var id in Ids)
        {
            var codes = Codes[id];
            var index = IndexAsArray
                ? "[" + string.Join(",", codes.Select(Q)) + "]"
                : "{" + string.Join(",", codes.Select((c, p) => $"{Q(c)}:{p}")) + "}";
            var labels = "{" + string.Join(",", codes.Select(c => $"{Q(c)}:{Q(Label(id, c))}")) + "}";
            dims.Add($"{Q(id)}:{{\"label\":{Q(id + " label")},\"category\":{{\"index\":{index},\"label\":{labels}}}}}");
        }
        parts["dimension"] = "{" + string.Join(",", dims) + "}";

        var annotations = new List<string>();
        if (!OmitObsCount)
            annotations.Add($"{{\"type\":\"OBS_COUNT\",\"title\":{Q(ObsCount ?? Values.Count.ToString(CultureInfo.InvariantCulture))}}}");
        annotations.Add($"{{\"type\":\"OBS_PERIOD_OVERALL_LATEST\",\"title\":{Q(Codes["time"].Max()!)}}}");
        annotations.Add($"{{\"type\":\"OBS_PERIOD_OVERALL_OLDEST\",\"title\":{Q(Codes["time"].Min()!)}}}");
        annotations.Add("{\"type\":\"DISSEMINATION_TIMESTAMP_DATA\",\"date\":\"2026-12-16T11:00:00+0100\"}");
        if (Updated is not null) annotations.Add($"{{\"type\":\"UPDATE_DATA\",\"date\":{Q(Updated)}}}");
        if (UpdateStructure is not null) annotations.Add($"{{\"type\":\"UPDATE_STRUCTURE\",\"date\":{Q(UpdateStructure)}}}");
        annotations.AddRange(ExtraAnnotations);

        var statusLabels = StatusLabels.Count == 0
            ? string.Empty
            : ",\"status\":{\"label\":{" + string.Join(",", StatusLabels.Select(kv => $"{Q(kv.Key)}:{Q(kv.Value)}")) + "}}";

        parts["extension"] =
            $"{{\"lang\":\"EN\",\"id\":{Q(ExtensionId ?? Dataset.Code.ToUpperInvariant())},\"agencyId\":\"ESTAT\",\"version\":\"1.0\"," +
            $"\"datastructure\":{{\"id\":{Q(Dataset.Code.ToUpperInvariant())},\"agencyId\":\"ESTAT\",\"version\":{Q(DsdVersion)}}}," +
            $"\"annotation\":[{string.Join(",", annotations)}]{statusLabels}," +
            "\"positions-with-no-data\":{}}";

        return "{" + string.Join(",", RootOrder.Where(parts.ContainsKey).Select(k => $"{Q(k)}:{parts[k]}")) + "}";
    }

    public string Label(string id, string code) =>
        LabelOverrides.TryGetValue(id, out var o) && o.TryGetValue(code, out var l) ? l : $"{id} {code} label";
}

/// <summary>SDMX 2.1 dataflow documents shaped like the saved live bodies (§13a item 2).</summary>
internal static class Xml
{
    public static string Dataflow(
        string code, string? updateData, string? updateStructure, string? obsCount,
        bool reverse = false, string? id = null, IEnumerable<(string Type, string Title)>? extra = null)
    {
        var annotations = new List<(string Type, string Title)>
        {
            ("DISSEMINATION_OBJECT_TYPE", "DATASET"),
            ("DISSEMINATION_TIMESTAMP_DATA", "2026-12-16T11:00:00+0100"),
            ("OBS_PERIOD_OVERALL_OLDEST", "2026-01"),
            ("OBS_PERIOD_OVERALL_LATEST", "2026-02")
        };
        if (obsCount is not null) annotations.Add(("OBS_COUNT", obsCount));
        if (updateStructure is not null) annotations.Add(("UPDATE_STRUCTURE", updateStructure));
        if (updateData is not null) annotations.Add(("UPDATE_DATA", updateData));
        if (extra is not null) annotations.AddRange(extra);
        if (reverse) annotations.Reverse();

        var body = string.Concat(annotations.Select(a =>
            $"<c:Annotation><c:AnnotationTitle>{System.Security.SecurityElement.Escape(a.Title)}</c:AnnotationTitle>" +
            $"<c:AnnotationType>{a.Type}</c:AnnotationType></c:Annotation>"));

        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
               "<m:Structure xmlns:m=\"http://www.sdmx.org/resources/sdmxml/schemas/v2_1/message\" " +
               "xmlns:s=\"http://www.sdmx.org/resources/sdmxml/schemas/v2_1/structure\" " +
               "xmlns:c=\"http://www.sdmx.org/resources/sdmxml/schemas/v2_1/common\">" +
               "<m:Header><m:ID>DF1</m:ID><m:Test>false</m:Test></m:Header><m:Structures><s:Dataflows>" +
               $"<s:Dataflow id=\"{id ?? code.ToUpperInvariant()}\" agencyID=\"ESTAT\" version=\"1.0\" isFinal=\"false\">" +
               $"<c:Annotations>{body}</c:Annotations><c:Name xml:lang=\"en\">Synthetic</c:Name>" +
               $"<s:Structure><Ref id=\"{code.ToUpperInvariant()}\" version=\"211.0\" agencyID=\"ESTAT\" package=\"datastructure\" class=\"DataStructure\"/></s:Structure>" +
               "</s:Dataflow></s:Dataflows></m:Structures></m:Structure>";
    }
}

/// <summary>One dataset's reader over a routed transport, a fake writer and recorded waits.</summary>
internal sealed class ReaderRig
{
    private ReaderRig(EurostatDatasetDescriptor dataset, EurostatSettings settings, EurostatProbeResult probe)
    {
        Dataset = dataset;
        Settings = settings;
        Probe = probe;
        Http = new RoutedHandler(Events);
        Writer = new FakeScopeWriter(dataset.StagedTable, Events);
    }

    public EurostatDatasetDescriptor Dataset { get; }
    public EurostatSettings Settings { get; }
    public EurostatProbeResult Probe { get; set; }
    public List<string> Events { get; } = new();
    public RoutedHandler Http { get; }
    public FakeScopeWriter Writer { get; }
    public DelayRecorder Delays { get; } = new();
    public ListLogger Log { get; } = new();
    public EurostatUnitKind Kind { get; set; } = EurostatUnitKind.Release;
    public bool TokenAlreadyLoaded { get; set; }
    public bool AllowOlderRelease { get; set; }
    public string DataUrl => Urls.Data(Dataset.Code);

    /// <summary>A rig whose data URL serves <paramref name="body"/> and whose probe agrees with it.</summary>
    public static ReaderRig For(JsonStat body, Action<EurostatSettings>? tweak = null, EurostatProbeResult? probe = null)
    {
        var rig = new ReaderRig(body.Dataset, TestSupport.Settings(tweak), probe ?? body.Probe());
        var json = body.Build();
        rig.Http.Route(rig.DataUrl, () => R.Json(json));
        return rig;
    }

    /// <summary>A rig with no data route yet (add answers to <see cref="Http"/>).</summary>
    public static ReaderRig Empty(EurostatDatasetDescriptor dataset, EurostatProbeResult probe, Action<EurostatSettings>? tweak = null) =>
        new(dataset, TestSupport.Settings(tweak), probe);

    public EurostatSourceReader Reader(HttpMessageHandler? handler = null)
    {
        var h = handler ?? Http;
        var api = new EurostatApiClient(new HttpClient(h), new HttpClient(h), Settings, Log);
        return new EurostatSourceReader(Dataset, api, Writer, Settings, Log, Delays.Delay);
    }

    public EurostatWorkUnit Unit() => new()
    {
        Dataset = Dataset,
        Kind = Kind,
        Key = EurostatWorkUnitProvider.ReleaseKey(Dataset.Code, Probe.Token!, 1),
        DisplayName = Dataset.Code,
        Probe = Probe,
        TokenAlreadyLoaded = TokenAlreadyLoaded,
        AllowOlderRelease = AllowOlderRelease
    };

    public Task<EurostatUnitOutcome> ReadAsync(HttpMessageHandler? handler = null) =>
        Reader(handler).ReadAsync(Unit(), PipelineRig.RunId, CancellationToken.None);

    /// <summary>Rows staged in this unit's (only) session, or none when no session began.</summary>
    public List<object?[]> Rows => Writer.Sessions.SelectMany(s => s.Rows).ToList();

    public bool Applied => Writer.Sessions.Any(s => s.Applied);
    public bool Discarded => Writer.Sessions.Any(s => s.Discarded);
}

/// <summary>
/// The whole pipeline over fakes, wired exactly as <c>EurostatModule.BuildPipeline</c> wires it (the
/// readers' and the probe's waits are recorded, not awaited). One shared event list sees every GET,
/// load-log call and stage/apply/discard, in order.
/// </summary>
internal sealed class PipelineRig
{
    public PipelineRig(Action<EurostatSettings>? tweak = null)
    {
        Settings = TestSupport.Settings(tweak);
        Http = new RoutedHandler(Events);
        Writers = new FakeWriterFactory(Events);
        LoadLog = new FakeLoadLog(Events);
    }

    public List<string> Events { get; } = new();
    public EurostatSettings Settings { get; }
    public RoutedHandler Http { get; }
    public FakeWriterFactory Writers { get; }
    public FakeLoadLog LoadLog { get; }
    public FakeDatasetState State { get; } = new();
    public ListLogger Log { get; } = new();
    public DelayRecorder Delays { get; } = new();
    public Dictionary<string, JsonStat> Bodies { get; } = new(StringComparer.Ordinal);

    /// <summary>Routes a consistent dataflow + full body for every enabled dataset.</summary>
    public PipelineRig ServeAll(Action<JsonStat>? tweak = null)
    {
        foreach (var d in EurostatDescriptors.All.Where(Settings.IsEnabled))
        {
            var body = new JsonStat(d);
            tweak?.Invoke(body);
            Serve(body);
        }
        return this;
    }

    public PipelineRig Serve(JsonStat body)
    {
        Bodies[body.Dataset.Code] = body;
        var dataflow = body.Dataflow();
        var json = body.Build();
        Http.Reroute(Urls.Dataflow(body.Dataset.Code), () => R.Xml(dataflow));
        Http.Reroute(Urls.Data(body.Dataset.Code), () => R.Json(json));
        return this;
    }

    public EurostatPipeline Build()
    {
        var api = new EurostatApiClient(new HttpClient(Http), new HttpClient(Http), Settings, Log);
        var datasets = EurostatDescriptors.All.Where(Settings.IsEnabled).ToList();
        var readers = new Dictionary<string, EurostatSourceReader>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in datasets)
        {
            var writer = Writers.Create(d.StagedTable, Settings.ConnectionString, EurostatModule.WriterOptions(Settings, d));
            readers[d.Code] = new EurostatSourceReader(d, api, writer, Settings, Log, Delays.Delay);
        }

        return new EurostatPipeline(datasets, new EurostatReleaseProbe(api, Settings, Log, Delays.Delay),
            new EurostatWorkUnitProvider(Settings), readers, State, LoadLog, Settings, Log);
    }

    public static readonly Guid RunId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    /// <summary>A run context. Times are US Central wall clocks; <paramref name="slotCentral"/> null = Task Scheduler (no slot).</summary>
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

    public static DateTime Utc(DateTime central) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(central, DateTimeKind.Unspecified), EurostatTime.Central);

    /// <summary>A weekday 16:20 Central slot: never the audit.</summary>
    public static readonly DateTime Weekday = new(2026, 12, 16, 16, 20, 0);

    /// <summary>Saturday 06:20 Central: the shipped audit slot.</summary>
    public static readonly DateTime AuditSlot = new(2026, 12, 19, 6, 20, 0);

    public List<string> DataGets => Http.Requests.Where(u => Urls.Describe(u).StartsWith("data ", StringComparison.Ordinal)).ToList();
}

/// <summary>Minimal T-SQL slicing for the shapes sql/Eurostat 001/002/003 use (the Gaslytics helper). Not a parser.</summary>
internal static class SqlScript
{
    internal readonly record struct Column(string Name, string SqlType, bool NotNull);

    internal readonly record struct Parameter(string Name, string SqlType, bool ReadOnly, bool HasDefault, string? Default);

    internal sealed record Table(IReadOnlyList<Column> Columns, IReadOnlyList<string> PrimaryKey);

    public static string Read(string file) => File.ReadAllText(Path.Combine(TestSupport.SqlDirectory, file));

    public static string Database => Read("001_CreateEurostatDatabase.sql");
    public static string Types => Read("002_CreateEurostatTvpTypes.sql");
    public static string Procedures => Read("003_CreateEurostatProcedures.sql");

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
        return body is null ? Array.Empty<Column>() : ParseColumns(body).Columns;
    }

    public static IReadOnlyList<string> DeclaredTypeNames(string sql) =>
        Regex.Matches(StripComments(sql), @"CREATE\s+TYPE\s+([A-Za-z0-9_\.\[\]]+)\s+AS\s+TABLE", RegexOptions.IgnoreCase)
             .Select(m => m.Groups[1].Value.Replace("[", string.Empty).Replace("]", string.Empty))
             .ToList();

    public static Table ParseTable(string sql, string tableName)
    {
        var body = Body(sql, $@"CREATE\s+TABLE\s+{ObjectPattern(tableName)}\s*\(")
                   ?? throw new InvalidOperationException($"No CREATE TABLE {tableName}.");
        return ParseColumns(body);
    }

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
                Regex.Replace(m.Groups["t"].Value, @"\s+", string.Empty).Replace("[", string.Empty).Replace("]", string.Empty)
                     .ToUpperInvariant(),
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
        var next = Regex.Match(after, @"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+", RegexOptions.IgnoreCase);
        return code.Substring(header.Index, header.Length + (next.Success ? next.Index : after.Length));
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

    private static Table ParseColumns(string body)
    {
        var columns = new List<Column>();
        var pk = new List<string>();

        foreach (var raw in SplitTopLevel(body))
        {
            var item = Regex.Replace(raw, @"\s+", " ").Trim();
            if (item.Length == 0) continue;

            if (item.StartsWith("CONSTRAINT", StringComparison.OrdinalIgnoreCase) ||
                item.StartsWith("PRIMARY", StringComparison.OrdinalIgnoreCase) ||
                item.StartsWith("INDEX", StringComparison.OrdinalIgnoreCase))
            {
                var pkMatch = Regex.Match(item, @"PRIMARY KEY(?: CLUSTERED| NONCLUSTERED)? \((?<cols>[^)]*)\)", RegexOptions.IgnoreCase);
                if (pkMatch.Success)
                    pk.AddRange(pkMatch.Groups["cols"].Value.Split(',')
                        .Select(c => Regex.Replace(c.Trim().Trim('[', ']'), @"\s+(ASC|DESC)$", string.Empty, RegexOptions.IgnoreCase)));
                continue;
            }

            var m = Regex.Match(item,
                @"^\[?(?<n>\w+)\]?\s+(?<t>[A-Z0-9]+(?:\(\s*\d+\s*(?:,\s*\d+\s*)?\))?)\s*(?<nn>NOT NULL|NULL)?",
                RegexOptions.IgnoreCase);
            if (!m.Success) throw new InvalidOperationException($"Cannot parse column '{item}'.");

            columns.Add(new Column(
                m.Groups["n"].Value,
                Regex.Replace(m.Groups["t"].Value, @"\s+", string.Empty).ToUpperInvariant(),
                m.Groups["nn"].Value.Equals("NOT NULL", StringComparison.OrdinalIgnoreCase)));
        }

        return new Table(columns, pk);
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
