using System.Net;
using System.Text;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// An in-memory <see cref="IStagedScopeWriter"/>: records every session, stage batch, apply and
/// discard into a shared event list (which the HTTP stub also writes), so a test can see the exact
/// order "GET page n → stage → GET page n+1 → … → apply". No database.
/// </summary>
internal sealed class FakeStagedScopeWriter : IStagedScopeWriter
{
    private readonly List<string> _events;

    public FakeStagedScopeWriter(StagedScopeTable table, List<string> events)
    {
        Table = table;
        _events = events;
    }

    public StagedScopeTable Table { get; }

    public List<FakeStagedScopeSession> Sessions { get; } = new();

    /// <summary>What the apply procedure answers; throw a <see cref="StagedScopeApplyException"/> to refuse.</summary>
    public Func<FakeStagedScopeSession, StagedScopeApplyRequest, StagedScopeApplyResult> Apply { get; set; } =
        (s, _) => new StagedScopeApplyResult(s.StagedRows, 0, 0);

    /// <summary>Rows the "stage procedure" silently loses per batch (a stage that under-reports).</summary>
    public int LostRowsPerBatch { get; set; }

    public int Applies => Sessions.Sum(s => s.ApplyCalls);

    public IStagedScopeSession BeginSession()
    {
        var session = new FakeStagedScopeSession(this);
        Sessions.Add(session);
        Event("begin");
        return session;
    }

    internal void Event(string e)
    {
        lock (_events) _events.Add(e);
    }
}

internal sealed class FakeStagedScopeSession : IStagedScopeSession
{
    private readonly FakeStagedScopeWriter _writer;

    public FakeStagedScopeSession(FakeStagedScopeWriter writer) => _writer = writer;

    public Guid LoadToken { get; } = Guid.NewGuid();
    public int StagedRows { get; private set; }
    public int StageCalls { get; private set; }
    public bool Applied { get; private set; }

    public List<IReadOnlyList<object?[]>> Batches { get; } = new();
    public int ApplyCalls { get; private set; }
    public StagedScopeApplyRequest? ApplyRequest { get; private set; }
    public int StagedRowsAtApply { get; private set; } = -1;
    public List<Exception?> DiscardCauses { get; } = new();
    public bool Discarded { get; private set; }

    public Task<int> StageAsync(IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        if (Applied) throw new InvalidOperationException("already applied");
        if (rows.Count == 0) return Task.FromResult(0);
        Batches.Add(rows.ToList());
        StageCalls++;
        StagedRows += rows.Count - _writer.LostRowsPerBatch;
        _writer.Event($"stage {rows.Count}");
        return Task.FromResult(rows.Count);
    }

    public Task<StagedScopeApplyResult> ApplyAsync(StagedScopeApplyRequest request, CancellationToken ct)
    {
        ApplyCalls++;
        if (Applied) throw new InvalidOperationException("already applied");
        ApplyRequest = request;
        StagedRowsAtApply = StagedRows;
        _writer.Event("apply");
        var result = _writer.Apply(this, request);   // may throw: then nothing is marked applied
        Applied = true;
        return Task.FromResult(result);
    }

    public Task<int> DiscardAsync(CancellationToken ct)
    {
        Discarded = true;
        _writer.Event("discard");
        return Task.FromResult(StagedRows);
    }

    /// <summary>The real session's rule: never after an apply, never with nothing staged, never for a shrink guard.</summary>
    public async Task<bool> TryDiscardAsync(Exception? cause)
    {
        DiscardCauses.Add(cause);
        if (Applied || StageCalls == 0 || StagedScopeWriter.KeepsStage(cause)) return false;
        await DiscardAsync(CancellationToken.None);
        return true;
    }
}

/// <summary>A response body that sends a prefix and then never finishes (until the read is cancelled).</summary>
internal sealed class StallingContent : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"metadata\":{\"count\":"), ct);
        // Bounded, so a broken test can never hang the suite; the per-attempt timeout is 1 s.
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

/// <summary>A response body that sends a prefix and then drops the connection.</summary>
internal sealed class ResettingContent : HttpContent
{
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"metadata\":{\"count\":"));
        throw new IOException("Unable to read data from the transport connection: An existing connection was forcibly closed by the remote host.");
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

internal static class Seam
{
    internal sealed record Harness(
        GaslyticsSourceReader Reader, FakeStagedScopeWriter Writer, StubHandler Http, List<string> Events,
        ListLogger Log, GaslyticsSettings Settings);

    /// <summary>A reader over the fake writer; every GET is logged as "GET {page}" in the shared event list.</summary>
    public static Harness Reader(GaslyticsEndpoint endpoint, Func<SentRequest, int, HttpResponseMessage> respond, GaslyticsSettings? s = null)
    {
        s ??= Make.Settings();
        var events = new List<string>();
        var http = new StubHandler((r, n) =>
        {
            lock (events) events.Add($"GET {r.Query("page")}");
            return respond(r, n);
        });
        var writer = new FakeStagedScopeWriter(endpoint.StagedTable, events);
        var log = new ListLogger();
        var reader = new GaslyticsSourceReader(endpoint, Make.Api(http, s, log), writer, s, log);
        return new Harness(reader, writer, http, events, log, s);
    }

    /// <summary>Serves <paramref name="rows"/> in pages of <paramref name="pageSize"/>, each declaring <paramref name="count"/>.</summary>
    public static HttpResponseMessage Serve(SentRequest r, IReadOnlyList<object> rows, int pageSize, long? count = null)
    {
        var page = int.Parse(r.Query("page")!);
        return Http.Ok(Vendor.Page(rows.Skip((page - 1) * pageSize).Take(pageSize), count ?? rows.Count, pageSize, page));
    }

    public static int Page(SentRequest r) => int.Parse(r.Query("page")!);

    public static object[] FlowsRows(DateTime day, int n) =>
        Enumerable.Range(0, n).Select(i => (object)Vendor.Flows(day, point: $"P{i:000}")).ToArray();
}
