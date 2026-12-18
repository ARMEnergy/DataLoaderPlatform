using System.Net;
using System.Text;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataLoader.Eurostat.Tests;

internal static class TestSupport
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

    public static string SqlDirectory => Path.Combine(RepoRoot, "sql", "Eurostat");
    public static string TvpScript => Path.Combine(SqlDirectory, "002_CreateEurostatTvpTypes.sql");
    public static string AppSettings => Path.Combine(RepoRoot, "src", "DataLoader.Host", "appsettings.json");

    public static byte[] Fixture(string relative) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", relative));

    public static EurostatSettings Settings(Action<EurostatSettings>? tweak = null)
    {
        var s = new EurostatSettings
        {
            ConnectionString = "Server=unit-test;Database=Eurostat;Integrated Security=SSPI;",
            EnabledDatasets = EurostatDescriptors.All.Select(d => d.Code).ToList(),
            RetryDelayMs = 0
        };
        tweak?.Invoke(s);
        return s;
    }

    public static EurostatApiClient Api(StubHandler handler, EurostatSettings? settings = null) =>
        new(new HttpClient(handler), new HttpClient(handler), settings ?? Settings(), NullLogger.Instance);

    public static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;
}

/// <summary>Answers each request from a queue per URL (the last answer repeats); records every URL asked.</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Dictionary<string, Queue<Func<HttpResponseMessage>>> _answers = new(StringComparer.Ordinal);

    public List<string> Requests { get; } = new();

    public StubHandler On(string url, HttpStatusCode status, byte[] body, string mediaType = "application/json")
    {
        if (!_answers.TryGetValue(url, out var queue)) _answers[url] = queue = new Queue<Func<HttpResponseMessage>>();
        queue.Enqueue(() => new HttpResponseMessage(status)
        {
            Content = new ByteArrayContent(body) { Headers = { { "Content-Type", mediaType } } }
        });
        return this;
    }

    public StubHandler On(string url, HttpStatusCode status, string body, string mediaType = "application/json") =>
        On(url, status, Encoding.UTF8.GetBytes(body), mediaType);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        Requests.Add(url);
        if (!_answers.TryGetValue(url, out var queue) || queue.Count == 0)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });
        var answer = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
        return Task.FromResult(answer());
    }
}

/// <summary>A writer that records what would be staged and applied; no database.</summary>
internal sealed class RecordingWriter : IStagedScopeWriter, IStagedScopeSession
{
    public RecordingWriter(EurostatDatasetDescriptor dataset) => Table = dataset.StagedTable;

    public StagedScopeTable Table { get; }
    public List<object?[]> Rows { get; } = new();
    public StagedScopeApplyRequest? Applied { get; private set; }
    public bool Discarded { get; private set; }
    public Exception? ApplyFailure { get; set; }

    public Guid LoadToken { get; } = Guid.NewGuid();
    public int StagedRows => Rows.Count;
    public int StageCalls { get; private set; }
    bool IStagedScopeSession.Applied => Applied is not null;

    public IStagedScopeSession BeginSession() => this;

    public Task<int> StageAsync(IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        foreach (var row in rows) Rows.Add((object?[])row.Clone());
        StageCalls++;
        return Task.FromResult(rows.Count);
    }

    public Task<StagedScopeApplyResult> ApplyAsync(StagedScopeApplyRequest request, CancellationToken ct)
    {
        if (ApplyFailure is not null) throw ApplyFailure;
        Applied = request;
        return Task.FromResult(new StagedScopeApplyResult(Rows.Count, 0, 0));
    }

    public Task<int> DiscardAsync(CancellationToken ct)
    {
        Discarded = true;
        return Task.FromResult(Rows.Count);
    }

    public Task<bool> TryDiscardAsync(Exception? cause)
    {
        if (StagedScopeWriter.KeepsStage(cause)) return Task.FromResult(false);
        Discarded = true;
        return Task.FromResult(true);
    }

    public object? Parameter(string name) => Applied!.ScopeParameters.Single(p => p.Name == name).Value;
}
