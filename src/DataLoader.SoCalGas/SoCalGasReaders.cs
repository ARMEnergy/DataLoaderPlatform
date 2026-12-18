using System.Collections.Concurrent;
using System.Data;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.SoCalGas;

/// <summary>What one unit did. "Not yet published" / "below the floor" are 0-row SUCCESSES with nothing staged (§7.2 step 4).</summary>
internal sealed class SoCalGasUnitOutcome
{
    public StagedScopeApplyResult Applied { get; private init; }
    public bool NotYet { get; private init; }
    public required string Note { get; init; }

    public static SoCalGasUnitOutcome AppliedRows(StagedScopeApplyResult applied, string note) => new() { Applied = applied, Note = note };

    public static SoCalGasUnitOutcome Empty(string note) => new() { NotYet = true, Note = note };
}

/// <summary>Per-run state the readers share: the run id, the windows, and warn-once-per-run bookkeeping.</summary>
internal sealed class SoCalGasRunState
{
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);

    public SoCalGasRunState(Guid runId, SoCalGasWindows windows)
    {
        RunId = runId;
        Windows = windows;
    }

    public Guid RunId { get; }
    public SoCalGasWindows Windows { get; }

    /// <summary>Logs <paramref name="message"/> as a warning the first time <paramref name="key"/> is seen this run.</summary>
    public void WarnOnce(string key, ILogger logger, string message)
    {
        if (_warned.TryAdd(key, 0))
            logger.LogWarning("SoCalGas: {Message}", message);
    }
}

/// <summary>Reads one unit of a given kind; the seam between the pipeline and the two readers.</summary>
internal interface ISoCalGasUnitReader
{
    Task<SoCalGasUnitOutcome> ReadAsync(SoCalGasWorkUnit unit, SoCalGasRunState run, CancellationToken ct);
}

/// <summary>Routes a unit to its reader.</summary>
internal sealed class SoCalGasUnitReader : ISoCalGasUnitReader
{
    private readonly DailyOpsReader _ops;
    private readonly LedgerReader _ledger;

    public SoCalGasUnitReader(DailyOpsReader ops, LedgerReader ledger)
    {
        _ops = ops;
        _ledger = ledger;
    }

    public Task<SoCalGasUnitOutcome> ReadAsync(SoCalGasWorkUnit unit, SoCalGasRunState run, CancellationToken ct) =>
        unit.IsOps ? _ops.ReadAsync(unit, run, ct) : _ledger.ReadAsync(unit, run, ct);
}

/// <summary>
/// One Daily Operations unit: page E → the status matrix of design §4.1 → 140 cells → stage once → apply once
/// (§7.4). The apply stores a NEW VERSION only when the content hash differs from page E's latest version;
/// otherwise it only moves <c>LastSeenAt</c>, so a healthy re-read reports 0 changes.
/// </summary>
internal sealed class DailyOpsReader
{
    private readonly SoCalGasFetcher _fetcher;
    private readonly SoCalGasStager _stager;
    private readonly ILogger _logger;

    public DailyOpsReader(SoCalGasFetcher fetcher, SoCalGasStager stager, ILogger logger)
    {
        _fetcher = fetcher;
        _stager = stager;
        _logger = logger;
    }

    public async Task<SoCalGasUnitOutcome> ReadAsync(SoCalGasWorkUnit unit, SoCalGasRunState run, CancellationToken ct)
    {
        var e = unit.EstimateDate ?? throw new InvalidOperationException($"{unit.Key}: a Daily Operations unit must carry its page.");
        var what = $"daily-operations {SoCalGasTime.Iso(e)}";
        var endpoint = SoCalGasDescriptors.DailyOperations;

        var response = await _fetcher.FetchOkAsync(endpoint, _fetcher.Api.DailyOpsUri(e), what, ct).ConfigureAwait(false);
        var html = SoCalGasHttp.Decode(response, endpoint);
        var classification = DailyOpsParser.Classify(html);

        switch (classification.Kind)
        {
            case DailyOpsPageKind.Data:
                break;

            case DailyOpsPageKind.NotPublished when unit.Kind == SoCalGasUnitKind.OpsLive:
                return SoCalGasUnitOutcome.Empty("not yet published (msg:6006); the next poll re-reads it");

            case DailyOpsPageKind.NotPublished:
                throw new SoCalGasUnitException(
                    $"{what}: msg:6006 (\"no data available\") for a PAST page ({unit.Kind}): the vendor no longer serves a page it " +
                    $"published. Nothing applied. {classification.Message}");

            case DailyOpsPageKind.BeforeFloor when unit.Kind == SoCalGasUnitKind.OpsFill:
                run.WarnOnce($"ops:below-floor:{SoCalGasTime.Compact(e)}", _logger,
                    $"{what}: below the vendor floor ({(classification.FloorDate is { } f ? SoCalGasTime.Iso(f) : "date unknown")}) before " +
                    "the fill read it; the page is lost to arm (Mako source 1 keeps its legacy vintage). Recorded done");
                return SoCalGasUnitOutcome.Empty("below the vendor floor (msg:24526); recorded done, the page can never be read again");

            case DailyOpsPageKind.BeforeFloor:
                throw new SoCalGasUnitException(
                    $"{what}: msg:24526 inside the normal window ({unit.Kind}): the vendor floor " +
                    $"({(classification.FloorDate is { } f2 ? SoCalGasTime.Iso(f2) : "date unknown")}) moved past DaysBack. Raise it with " +
                    "the owner (docs/runbooks/socalgas.md); nothing to retry.");

            case DailyOpsPageKind.Malformed:
                throw new SoCalGasUnitException(
                    $"{what}: msg:6007 (malformed date) for a request the code formatted: a bug, not retried. {classification.Message}");

            default:
                throw new SoCalGasUnitException(
                    $"{what}: a 200 without table#ledger_table and without a known [msg:] code ({classification.Message ?? SoCalGasHttp.Describe(response)}): " +
                    "a layout change or an edge error page. Nothing applied; not retried in this run.");
        }

        DailyOpsPage page;
        try
        {
            page = DailyOpsParser.Parse(html, e);
        }
        catch (SoCalGasFormatException ex)
        {
            throw new SoCalGasUnitException($"{what}: {ex.Message}. Nothing was applied; not retried in this run.", ex);
        }

        foreach (var (key, message) in page.Warnings)
            run.WarnOnce(key, _logger, $"{what}: {message}");
        foreach (var rowId in page.UnknownRowIds)
            run.WarnOnce($"ops:unknown-row:{rowId}", _logger,
                $"daily-operations: unknown vendor row '{rowId}' is stored in arm.DailyOpsValue but not mapped to Mako until arm.DailyOpsRow names it");

        var seenAt = SoCalGasTime.ToCentralSecond(response.FetchedAtUtc);
        var request = new StagedScopeApplyRequest(
            new[]
            {
                new StagedScopeParameter("@EstimateDate", SqlDbType.Date, e),
                new StagedScopeParameter("@SeenAt", SqlDbType.DateTimeOffset, seenAt),
                new StagedScopeParameter("@SeenBy", SqlDbType.Char, unit.SeenBy.ToString(), Size: 1),
                new StagedScopeParameter("@ContentHash", SqlDbType.Binary, page.ContentHash, Size: 32),
                new StagedScopeParameter("@LastUpdatedText", SqlDbType.VarChar, page.LastUpdated.Text, Size: SoCalGasDescriptors.StampTextMaxLength),
                new StagedScopeParameter("@LastUpdatedAt", SqlDbType.DateTimeOffset, page.LastUpdated.Central)
            },
            // Accepted for the P1 contract and ignored: this apply never deletes (§7.4).
            MaxDeleteFraction: 0m,
            ShrinkExempt: false,
            ScopeDescription: $"page {SoCalGasTime.Iso(e)} seen {seenAt:yyyy-MM-dd HH:mm:ss zzz} by {unit.SeenBy}");

        var applied = await _stager.StageAndApplyAsync(
            SoCalGasDescriptors.DailyOpsTable, page.Cells.Select(c => c.ToTvpRow(e)), request, what, ct).ConfigureAwait(false);

        var note = applied.Inserted > 0
            ? $"NEW VERSION ({page.Cells.Count} cells), Last updated {page.LastUpdated.Text ?? "(none)"}"
            : $"unchanged, Last updated {page.LastUpdated.Text ?? "(none)"}";
        return SoCalGasUnitOutcome.AppliedRows(applied, note);
    }
}

/// <summary>
/// One maintenance unit: [F, L] (validated before any request) → the ledger table and <c>maintData</c> →
/// capacity cells and events in ONE TVP → stage once → apply once (§7.4). The probe-apply unit takes the
/// probe's held body instead of sending a request.
/// </summary>
internal sealed class LedgerReader
{
    private readonly SoCalGasFetcher _fetcher;
    private readonly SoCalGasStager _stager;
    private readonly SoCalGasSettings _settings;
    private readonly ILogger _logger;

    public LedgerReader(SoCalGasFetcher fetcher, SoCalGasStager stager, SoCalGasSettings settings, ILogger logger)
    {
        _fetcher = fetcher;
        _stager = stager;
        _settings = settings;
        _logger = logger;
    }

    public async Task<SoCalGasUnitOutcome> ReadAsync(SoCalGasWorkUnit unit, SoCalGasRunState run, CancellationToken ct)
    {
        // P2: the range is refused in code before any request (a bad fromDate draws 223 MB of zeros).
        var scope = LedgerScope.Create(unit.Scope?.From, unit.Scope?.To);
        var what = $"maintenance {scope} ({unit.ReadKind})";
        var endpoint = SoCalGasDescriptors.Maintenance;

        SoCalGasResponse response;
        if (unit.Kind == SoCalGasUnitKind.MaintProbe)
            response = unit.Probe?.Response ?? throw new InvalidOperationException($"{unit.Key}: a probe-apply unit must carry the probe's body.");
        else
            response = await _fetcher.FetchOkAsync(endpoint, _fetcher.Api.LedgerUri(scope.From, scope.To), what, ct).ConfigureAwait(false);

        var html = SoCalGasHttp.Decode(response, endpoint);

        LedgerRead read;
        try
        {
            read = LedgerParser.Parse(html, scope);
        }
        catch (SoCalGasFormatException ex)
        {
            throw new SoCalGasUnitException($"{what}: {ex.Message}. Nothing was applied; not retried in this run.", ex);
        }

        foreach (var (key, message) in read.Warnings)
            run.WarnOnce(key, _logger, $"maintenance: {message}");

        var readAt = SoCalGasTime.ToCentralSecond(response.FetchedAtUtc);
        var request = new StagedScopeApplyRequest(
            new[]
            {
                new StagedScopeParameter("@From", SqlDbType.Date, scope.From),
                new StagedScopeParameter("@To", SqlDbType.Date, scope.To),
                new StagedScopeParameter("@ReadAt", SqlDbType.DateTimeOffset, readAt),
                new StagedScopeParameter("@ReadKind", SqlDbType.Char, unit.ReadKind.ToString(), Size: 1),
                new StagedScopeParameter("@LastPublishedText", SqlDbType.VarChar, read.LastPublished.Text, Size: SoCalGasDescriptors.StampTextMaxLength),
                new StagedScopeParameter("@LastPublishedAt", SqlDbType.DateTimeOffset, read.LastPublished.Central),
                new StagedScopeParameter("@RunId", SqlDbType.UniqueIdentifier, run.RunId)
            },
            MaxDeleteFraction: 0m,
            // AllowEmptyLedger (support runbook) releases the empty-event guard (51603) for one release.
            ShrinkExempt: _settings.AllowEmptyLedger,
            ScopeDescription: $"ledger {scope} read {readAt:yyyy-MM-dd HH:mm:ss zzz} ({unit.ReadKind})");

        var applied = await _stager.StageAndApplyAsync(SoCalGasDescriptors.LedgerTable, read.TvpRows, request, what, ct).ConfigureAwait(false);

        return SoCalGasUnitOutcome.AppliedRows(applied,
            $"{read.Capacity.Count} cell(s), {read.Events.Count} event(s), Last Published {read.LastPublished.Text ?? "(none)"}; " +
            $"versions opened {applied.Inserted}, closed {applied.Updated}");
    }
}

/// <summary>
/// Stage in batches, apply ONCE, discard on failure (P1, through Core's <see cref="IStagedScopeWriter"/>,
/// unchanged). A 51603 guard trip KEEPS its stage for diagnosis (the writer decides); every other failure,
/// 51605 "older read" included, discards it. Refusals become unit failures with an actionable message.
/// </summary>
internal sealed class SoCalGasStager
{
    /// <summary>The applies' "older read" error (not one of the writer's classified kinds).</summary>
    public const int OlderReadErrorNumber = 51605;

    /// <summary>Rows per stage call: a page is 140 rows and a 122-day ledger ~6,000, so this is one call in practice.</summary>
    public const int BatchRows = 10_000;

    private readonly IReadOnlyDictionary<string, IStagedScopeWriter> _writers;

    public SoCalGasStager(IEnumerable<IStagedScopeWriter> writers) =>
        _writers = writers.ToDictionary(w => w.Table.Name, StringComparer.OrdinalIgnoreCase);

    public async Task<StagedScopeApplyResult> StageAndApplyAsync(
        StagedScopeTable table, IEnumerable<object?[]> rows, StagedScopeApplyRequest request, string what, CancellationToken ct)
    {
        if (!_writers.TryGetValue(table.Name, out var writer))
            throw new InvalidOperationException($"SoCalGas: no staged-scope writer for {table.Name} (a wiring fault).");

        var session = writer.BeginSession();
        try
        {
            var batch = new List<object?[]>(Math.Min(BatchRows, 1024));
            foreach (var row in rows)
            {
                batch.Add(row);
                if (batch.Count < BatchRows) continue;
                await session.StageAsync(batch, ct).ConfigureAwait(false);
                batch = new List<object?[]>(1024);
            }

            if (batch.Count > 0)
                await session.StageAsync(batch, ct).ConfigureAwait(false);

            if (session.StagedRows == 0)
                throw new SoCalGasUnitException($"{what}: nothing to stage; nothing applied.");

            return await session.ApplyAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await session.TryDiscardAsync(ex).ConfigureAwait(false);

            switch (ex)
            {
                case StagedScopeApplyException apply:
                    throw new SoCalGasUnitException(DescribeApplyFailure(apply, what, session.LoadToken), apply);

                case SqlException { Number: OlderReadErrorNumber } older:
                    throw new SoCalGasUnitException(
                        $"{what}: OLDER READ refused (51605): {SoCalGasHttp.Quote(older.Message)} Runs are serialised by the overlap " +
                        "guard, so this is not expected; the next run re-reads. The stage was discarded.", older);
            }

            throw;
        }
    }

    private static string DescribeApplyFailure(StagedScopeApplyException ex, string what, Guid token)
    {
        var detail = SoCalGasHttp.Quote(ex.Message);
        return ex.Kind switch
        {
            StagedScopeFailureKind.ShrinkGuard =>
                $"{what}: EVENT GUARD TRIPPED (51603), nothing changed: {detail} Stage token {token} is KEPT for diagnosis " +
                "(arm.StageHold). Look at the page; if the vendor really cleared every event, run once on demand with " +
                "AllowEmptyLedger: true, then remove it (docs/runbooks/socalgas.md).",
            StagedScopeFailureKind.ApplyLockTimeout =>
                $"{what}: the apply lock was not granted in 120 s (51604); nothing changed. The next run retries. {detail}",
            _ => $"{what}: the apply refused the staged scope ({ex.Kind}, {ex.SqlErrorNumber}); nothing changed and the stage " +
                 $"was discarded. A builder/contract fault or a layout the parser let through: {detail}"
        };
    }
}
