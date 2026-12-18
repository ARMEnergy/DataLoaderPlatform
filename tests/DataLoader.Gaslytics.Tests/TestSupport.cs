using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataLoader.Gaslytics.Tests;

/// <summary>Locates the repo root (and sql/Gaslytics) by walking up from the test binaries.</summary>
internal static class RepoPaths
{
    public static string RepoRoot { get; } = FindRepoRoot();
    public static string SqlDirectory => Path.Combine(RepoRoot, "sql", "Gaslytics");
    public static string DatabaseScript => Path.Combine(SqlDirectory, "001_CreateGaslyticsDatabase.sql");
    public static string TvpScript => Path.Combine(SqlDirectory, "002_CreateGaslyticsTvpTypes.sql");
    public static string ProceduresScript => Path.Combine(SqlDirectory, "003_CreateGaslyticsProcedures.sql");
    public static string AppSettings => Path.Combine(RepoRoot, "src", "DataLoader.Host", "appsettings.json");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "sql", "Gaslytics"))) return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate sql/Gaslytics by walking up from '{AppContext.BaseDirectory}'.");
    }
}

/// <summary>Minimal T-SQL slicing for the shapes 001/002/003 use. Not a parser.</summary>
internal static class SqlText
{
    internal readonly record struct Column(string Name, string SqlType, bool NotNull);

    internal readonly record struct Parameter(string Name, string SqlType, bool ReadOnly, bool HasDefault);

    internal sealed record Table(IReadOnlyList<Column> Columns, IReadOnlyList<string> PrimaryKey);

    public static string StripComments(string sql)
    {
        var withoutBlocks = Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        return Regex.Replace(withoutBlocks, @"--[^\r\n]*", " ");
    }

    /// <summary><c>arm.X</c> → a pattern accepting <c>arm.X</c> and <c>[arm].[X]</c>.</summary>
    private static string ObjectPattern(string qualifiedName)
    {
        var parts = qualifiedName.Split('.');
        return string.Join(@"\.", parts.Select(p => $@"\[?{Regex.Escape(p)}\]?"));
    }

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

    /// <summary>The parameter list of <c>CREATE OR ALTER PROCEDURE name</c>, in declaration order.</summary>
    public static IReadOnlyList<Parameter> ProcedureParameters(string sql, string procName)
    {
        var code = StripComments(sql);
        var header = new Regex($@"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+{ObjectPattern(procName)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)
            .Match(code);
        if (!header.Success) throw new InvalidOperationException($"No procedure {procName}.");

        var rest = code[(header.Index + header.Length)..];
        var end = Regex.Match(rest, @"\bAS\s+BEGIN\b", RegexOptions.IgnoreCase);
        if (!end.Success) throw new InvalidOperationException($"No AS BEGIN after {procName}.");

        var list = rest[..end.Index];
        var result = new List<Parameter>();
        foreach (var raw in SplitTopLevel(list))
        {
            var item = Regex.Replace(raw, @"\s+", " ").Trim();
            if (item.Length == 0) continue;
            var m = Regex.Match(item, @"^(?<n>@\w+)\s+(?<t>[\w\.\[\]]+(?:\(\s*\d+\s*(?:,\s*\d+\s*)?\))?)(?<rest>.*)$");
            if (!m.Success) throw new InvalidOperationException($"Cannot parse parameter '{item}'.");
            var tail = m.Groups["rest"].Value;
            result.Add(new Parameter(
                m.Groups["n"].Value,
                Regex.Replace(m.Groups["t"].Value, @"\s+", string.Empty).Replace("[", string.Empty).Replace("]", string.Empty)
                     .ToUpperInvariant(),
                Regex.IsMatch(tail, @"\bREADONLY\b", RegexOptions.IgnoreCase),
                tail.Contains('=')));
        }

        return result;
    }

    /// <summary>Text of one procedure, from its CREATE to the next CREATE OR ALTER (or end of file).</summary>
    public static string ProcedureBody(string sql, string procName)
    {
        var header = new Regex($@"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+{ObjectPattern(procName)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)
            .Match(sql);
        if (!header.Success) throw new InvalidOperationException($"No procedure {procName}.");

        var after = sql[(header.Index + header.Length)..];
        var next = Regex.Match(after, @"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+", RegexOptions.IgnoreCase);
        return sql.Substring(header.Index, header.Length + (next.Success ? next.Index : after.Length));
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

/// <summary>One recorded request.</summary>
internal sealed record SentRequest(Uri Uri, string? Authorization)
{
    /// <summary>A decoded query parameter, or null.</summary>
    public string? Query(string name) => System.Web.HttpUtility.ParseQueryString(Uri.Query)[name];
}

/// <summary>An HTTP transport that answers from a delegate and records every request. No network.</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<SentRequest, int, CancellationToken, Task<HttpResponseMessage>> _respond;
    private readonly object _gate = new();

    public StubHandler(Func<SentRequest, int, HttpResponseMessage> respond)
        : this((r, n, _) => Task.FromResult(respond(r, n))) { }

    public StubHandler(Func<SentRequest, int, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

    public List<SentRequest> Requests { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        SentRequest sent;
        int n;
        lock (_gate)
        {
            sent = new SentRequest(request.RequestUri!, request.Headers.Authorization?.ToString());
            Requests.Add(sent);
            n = Requests.Count;
        }

        return _respond(sent, n, ct);
    }
}

internal static class Http
{
    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Ok(string body) => Json(HttpStatusCode.OK, body);

    public static HttpResponseMessage Status(int code, string body = "", params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(body, Encoding.UTF8) };
        foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }
}

/// <summary>Vendor-shaped JSON (docs/apis/Gaslytics.md §2.2, §6.2, §7.2, §8.2).</summary>
internal static class Vendor
{
    public static string DateTimeText(DateTime d) => d.ToString("yyyy-MM-dd'T'00:00:00", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A realistic value for every column the endpoint models, keyed by JSON field.</summary>
    public static Dictionary<string, object?> Row(GaslyticsEndpoint endpoint, IDictionary<string, object?>? overrides = null)
    {
        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var c in endpoint.Columns)
            row[c.JsonName] = c.Kind switch
            {
                GaslyticsColumnKind.String => c.JsonName switch
                {
                    "dateFrequency" => "Daily",
                    "nominationCycle" => "I3",
                    "componentPointId" => "1007312",
                    "locationTypeCode" => "D",
                    "uom" => "MMcf/d",
                    "modelId" => "110006",
                    "concept" => "Supply",
                    "category" => "Dry Gas Production",
                    _ => "x"
                },
                GaslyticsColumnKind.Date => "2026-12-09T00:00:00",
                GaslyticsColumnKind.UtcInstant => "2026-12-09T06:02:32.123456",
                GaslyticsColumnKind.WallClock => "2023-05-23T18:18:48.069",
                GaslyticsColumnKind.Int32 => 1,
                GaslyticsColumnKind.Int64 => 100000105721L,
                GaslyticsColumnKind.Decimal => 99.688m,
                GaslyticsColumnKind.Boolean => true,
                _ => throw new NotSupportedException(c.Kind.ToString())
            };

        if (overrides is not null)
            foreach (var (k, v) in overrides) row[k] = v;
        return row;
    }

    public static Dictionary<string, object?> Flows(
        DateTime flowDate, string frequency = "Daily", string cycle = "I3", int pipelineId = 1,
        string point = "1007312", string locationType = "D") =>
        Row(GaslyticsDescriptors.PipelineFlows, new Dictionary<string, object?>
        {
            ["flowDate"] = DateTimeText(flowDate),
            ["dateFrequency"] = frequency,
            ["nominationCycle"] = cycle,
            ["pipelineId"] = pipelineId,
            ["componentPointId"] = point,
            ["locationTypeCode"] = locationType
        });

    public static Dictionary<string, object?> Forecast(DateTime vintage, DateTime flowDate, int modelId) =>
        Row(GaslyticsDescriptors.DemandForecast, new Dictionary<string, object?>
        {
            ["forecastDate"] = DateTimeText(vintage),
            ["flowDate"] = DateTimeText(flowDate),
            ["modelId"] = modelId,
            ["volume"] = 4364.35m
        });

    public static Dictionary<string, object?> Balances(DateTime flowDate, int geographyPovId, int ranking, string frequency = "Daily") =>
        Row(GaslyticsDescriptors.MarketBalances, new Dictionary<string, object?>
        {
            ["flowDate"] = DateTimeText(flowDate),
            ["dateFrequency"] = frequency,
            ["geographyPovId"] = geographyPovId,
            ["rowOrderRanking"] = ranking,
            ["value"] = 48883m
        });

    /// <summary>One page: <c>{"metadata":{count,page,pageSize},"results":[...],"aggResultValue":null}</c>.</summary>
    public static string Page(IEnumerable<object> rows, long count, int pageSize, int page = 1) =>
        JsonSerializer.Serialize(new
        {
            metadata = new { count, page, pageSize, queryTime = 12 },
            results = rows,
            aggResultValue = (object?)null,
            facets = (object?)null
        });

    /// <summary>A <c>GroupBy=flowDate</c> answer: <c>results: null</c> and the distinct values.</summary>
    public static string GroupBy(IEnumerable<DateTime> dates) =>
        JsonSerializer.Serialize(new
        {
            metadata = new { count = 0, page = 1, pageSize = 1000 },
            results = (object?)null,
            aggResultValue = dates.Select(d => new Dictionary<string, string> { ["flowDate"] = DateTimeText(d) })
        });
}

/// <summary>Captures every log line (message plus exception text) so tests can search for secrets.</summary>
internal sealed class ListLogger : ILogger, ILoggerProvider, ILoggerFactory
{
    public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();

    public string All => string.Join("\n", Entries.Select(e => $"{e.Level}: {e.Text}"));

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue((logLevel, formatter(state, exception) + (exception is null ? string.Empty : " | " + exception)));

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider) { }

    public void Dispose() { }
}

/// <summary>An in-memory load log: records every key opened and how it closed.</summary>
internal sealed class FakeLoadLog : ILoadLogRepository
{
    private readonly Func<string, bool> _completed;
    private long _id;

    public FakeLoadLog(Func<string, bool>? alreadyCompleted = null) => _completed = alreadyCompleted ?? (_ => false);

    public ConcurrentQueue<string> Begun { get; } = new();
    public ConcurrentQueue<(string Key, int Records)> Succeeded { get; } = new();
    public ConcurrentQueue<(string Key, string Message)> Failed { get; } = new();

    public Task<LoadLogHandle?> BeginAsync(string loaderId, Guid runId, string workUnitKey, string workUnitDisplay, CancellationToken ct)
    {
        Begun.Enqueue(workUnitKey);
        if (_completed(workUnitKey)) return Task.FromResult<LoadLogHandle?>(null);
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
        Succeeded.Enqueue((handle.WorkUnitKey, recordsProcessed));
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

/// <summary>A request ledger answering from a delegate; counts reservations.</summary>
internal sealed class FakeLedger : IGaslyticsRequestLedger
{
    private readonly Func<int, GaslyticsBudgetReservation> _answer;
    private int _calls;

    public FakeLedger(Func<int, GaslyticsBudgetReservation> answer) => _answer = answer;

    public int Calls => Volatile.Read(ref _calls);

    public Task<GaslyticsBudgetReservation> ReserveAsync(CancellationToken ct) =>
        Task.FromResult(_answer(Interlocked.Increment(ref _calls)));

    public static FakeLedger Granting(int limit = 15_000) =>
        new(n => new GaslyticsBudgetReservation(true, n, limit, new DateTime(2026, 12, 16)));
}

internal static class Make
{
    /// <summary>A fake credential. The tests prove neither it, its password nor its Base64 form leaks.</summary>
    public const string Credential = "gasuser:S3cr3t-Pa55w0rd!";
    public const string Password = "S3cr3t-Pa55w0rd!";
    public static string Base64 => GaslyticsHttp.BasicHeaderValue(Credential);

    /// <summary>The run date most tests use: Wednesday 2026-12-16, US Central.</summary>
    public static readonly DateTime Today = new(2026, 12, 16);

    public static GaslyticsSettings Settings(Action<GaslyticsSettings>? tweak = null)
    {
        var s = new GaslyticsSettings
        {
            BasicCredential = Credential,
            // Empty on purpose: a SqlConnection with no connection string fails on Open with an
            // InvalidOperationException, before any network I/O. No test reaches a database.
            ConnectionString = string.Empty,
            RetryCount = 0,
            RetryDelayMs = 1,
            HttpTimeoutSeconds = 10,
            MaxConcurrentWorkUnits = 1,
            MaxRequestsPerSecond = 0
        };
        s.EnabledEndpoints.AddRange(new[] { "modeled-demand-forecast", "pipeline-flows", "market-balances-data" });
        s.BalancesFrequencies.AddRange(new[] { "Daily", "Weekly", "Monthly", "Seasonal", "Annual" });
        s.BalancesReadHoursCentral.AddRange(new[] { 8, 17 });
        tweak?.Invoke(s);
        return s;
    }

    /// <summary>A Central wall clock as UTC.</summary>
    public static DateTime Utc(DateTime central) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(central, DateTimeKind.Unspecified), GaslyticsTime.Central);

    public static LoaderRunContext Context(
        DateTime startCentral, DateTime? slotCentral = null, bool onDemand = false, CancellationToken ct = default,
        DateTime? dateFrom = null, DateTime? dateTo = null) => new()
    {
        RunId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        StartedAtUtc = Utc(startCentral),
        ScheduledAt = slotCentral is null ? null : new DateTimeOffset(Utc(slotCentral.Value), TimeSpan.Zero),
        IsOnDemandRequest = onDemand,
        DateFrom = dateFrom,
        DateTo = dateTo,
        CancellationToken = ct
    };

    public static GaslyticsWindows Windows(
        GaslyticsSettings settings, DateTime startCentral, DateTime? slotCentral = null, bool onDemand = false) =>
        new(settings, startCentral, slotCentral ?? startCentral, onDemand);

    public static GaslyticsWorkUnit Unit(GaslyticsScope scope, GaslyticsTier tier = GaslyticsTier.FlowsRecent, string? key = null) => new()
    {
        Scope = scope,
        Tier = tier,
        ResumeKey = key ?? $"{scope.Endpoint.Name};test",
        Label = "test"
    };

    public static GaslyticsApiClient Api(HttpMessageHandler http, GaslyticsSettings settings, ILogger? logger = null) =>
        new(new HttpClient(http) { Timeout = Timeout.InfiniteTimeSpan }, settings, logger ?? NullLogger.Instance);

    public static StagedScopeWriter Writer(GaslyticsEndpoint endpoint, GaslyticsSettings settings, ILogger? logger = null) =>
        new(endpoint.StagedTable, settings.ConnectionString, null, logger ?? NullLogger.Instance);

    public static GaslyticsSourceReader Reader(
        GaslyticsEndpoint endpoint, HttpMessageHandler http, GaslyticsSettings settings, ListLogger? log = null)
    {
        ILogger logger = (ILogger?)log ?? NullLogger.Instance;
        return new GaslyticsSourceReader(endpoint, Api(http, settings, logger), Writer(endpoint, settings, logger), settings, logger);
    }

    public static GaslyticsHistory History(params string[] completedKeys) =>
        new(true, completedKeys.ToHashSet(StringComparer.Ordinal));
}
