using System.Collections.Concurrent;
using System.Data;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.PGE;

/// <summary>What one unit did. "Plan not yet posted" is a 0-row SUCCESS with nothing staged (design §5.2, PG2).</summary>
internal sealed class PgeUnitOutcome
{
    public StagedScopeApplyResult Applied { get; private init; }
    public bool NotYet { get; private init; }
    public required string Note { get; init; }

    public static PgeUnitOutcome AppliedRows(StagedScopeApplyResult applied, string note) => new() { Applied = applied, Note = note };

    public static PgeUnitOutcome Empty(string note) => new() { NotYet = true, Note = note };
}

/// <summary>Per-run state the reader shares: the run id, the windows, warn-once bookkeeping.</summary>
internal sealed class PgeRunState
{
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);

    public PgeRunState(Guid runId, PgeWindows windows)
    {
        RunId = runId;
        Windows = windows;
    }

    public Guid RunId { get; }
    public PgeWindows Windows { get; }

    public void WarnOnce(string key, ILogger logger, string message)
    {
        if (_warned.TryAdd(key, 0))
            logger.LogWarning("PGE: {Message}", message);
    }
}

internal interface IPgeUnitReader
{
    Task<PgeUnitOutcome> ReadAsync(PgeWorkUnit unit, PgeRunState run, CancellationToken ct);
}

/// <summary>
/// One archive unit (design §7.2): fetch the scope (later date in <c>start_date</c>) → classify by the date line
/// (§4) → parse everything → set placeholders → stage once → apply once.
/// <list type="bullet">
///   <item><b>Forecast</b>: four columns T..T+3 → a new version only if the content hash differs from issue day T's
///     latest (§7.4); three columns T..T+2 → "plan not yet posted", nothing stored (defect 4, PG2); an empty date line
///     → 0-row success with a warning; any other set fails.</item>
///   <item><b>Actuals</b>: exactly the requested days or the unit fails (a past day not served, the default 8 days,
///     the backward-range trap); the apply mirrors the range and updates only on change.</item>
///   <item>A 0-byte 200 is the S&amp;D answer to a malformed date (a bug): fail, no retry.</item>
/// </list>
/// </summary>
internal sealed class PgeArchiveReader : IPgeUnitReader
{
    private readonly PgeFetcher _fetcher;
    private readonly PgeStager _stager;
    private readonly PgeSettings _settings;
    private readonly ILogger _logger;

    public PgeArchiveReader(PgeFetcher fetcher, PgeStager stager, PgeSettings settings, ILogger logger)
    {
        _fetcher = fetcher;
        _stager = stager;
        _settings = settings;
        _logger = logger;
    }

    public async Task<PgeUnitOutcome> ReadAsync(PgeWorkUnit unit, PgeRunState run, CancellationToken ct)
    {
        var scope = unit.Scope;
        var endpoint = unit.Endpoint;
        var what = unit.Kind == PgeUnitKind.Forecast ? $"{endpoint.Name} forecast issue {PgeTime.Iso(scope.From)}" : $"{scope} ({unit.Kind})";

        var response = await _fetcher.FetchOkAsync(scope, what, ct).ConfigureAwait(false);
        if (response.Body.IsEmpty)
            throw new PgeUnitException(
                $"{what}: HTTP 200 with a 0-byte body: the S&D archive's answer to a MALFORMED date (a bug: dates are formatted by code). " +
                "Not retried.");

        PgeArchive archive;
        try
        {
            archive = PgeArchiveParser.Parse(PgeHttp.Decode(response), endpoint);
        }
        catch (PgeFormatException ex)
        {
            throw new PgeUnitException($"{what}: {ex.Message}. Nothing was applied; not retried in this run.", ex);
        }

        return unit.Kind == PgeUnitKind.Forecast
            ? await ApplyForecastAsync(unit, run, archive, response, what, ct).ConfigureAwait(false)
            : await ApplyActualsAsync(unit, archive, what, ct).ConfigureAwait(false);
    }

    private async Task<PgeUnitOutcome> ApplyForecastAsync(
        PgeWorkUnit unit, PgeRunState run, PgeArchive archive, PgeResponse response, string what, CancellationToken ct)
    {
        var scope = unit.Scope;
        var issue = unit.IssueDate ?? scope.From;
        var expected = scope.ExpectedDescending;            // T+3 .. T
        var clipped = expected.Skip(1).ToList();            // T+2 .. T: the horizon has not rolled

        if (archive.IsEmpty)
        {
            run.WarnOnce($"fc:empty:{unit.Endpoint.Name}:{PgeTime.Compact(issue)}", _logger,
                $"{what}: the archive returned an EMPTY date line for T..T+3 (T itself should always be served); nothing stored");
            return PgeUnitOutcome.Empty("not published (empty date line); nothing stored");
        }

        if (archive.Dates.SequenceEqual(clipped))
            return PgeUnitOutcome.Empty("plan not yet posted (the horizon stops at T+2); nothing stored");

        if (!archive.Dates.SequenceEqual(expected))
            throw new PgeUnitException(
                $"{what}: the archive returned {DescribeDates(archive.Dates)}, not T..T+3 ({DescribeDates(expected)}) nor the clipped T..T+2: " +
                "parameters ignored or swapped. Nothing applied; not retried in this run.");

        var cells = PgeRowBuilder.Forecast(unit.Endpoint, archive);
        var hash = PgeRowBuilder.ContentHash(cells);
        var seenAt = PgeTime.ToCentralSecond(response.FetchedAtUtc);

        // Archive mode (PG3/PG12): the plan identity stays NULL until the J0 JSON contract is documented.
        var request = new StagedScopeApplyRequest(
            new[]
            {
                new StagedScopeParameter("@Endpoint", SqlDbType.VarChar, unit.Endpoint.Name, Size: 12),
                new StagedScopeParameter("@IssueDate", SqlDbType.Date, issue),
                new StagedScopeParameter("@SeenAt", SqlDbType.DateTimeOffset, seenAt),
                new StagedScopeParameter("@Horizon", SqlDbType.Date, archive.Dates[0]),
                new StagedScopeParameter("@ContentHash", SqlDbType.Binary, hash, Size: 32),
                new StagedScopeParameter("@PlanNum", SqlDbType.VarChar, null, Size: 4),
                new StagedScopeParameter("@PlanTimestamp", SqlDbType.DateTimeOffset, null),
                new StagedScopeParameter("@PlanTimestampText", SqlDbType.VarChar, null, Size: 32),
                new StagedScopeParameter("@ValueSource", SqlDbType.Char, "A", Size: 1)
            },
            // Accepted for the P1 contract and ignored: the forecast apply never deletes (§7.4).
            MaxDeleteFraction: 0m,
            ShrinkExempt: false,
            ScopeDescription: $"{unit.Endpoint.Name} forecast issue {PgeTime.Iso(issue)} seen {seenAt:yyyy-MM-dd HH:mm:ss zzz}");

        var applied = await _stager.StageAndApplyAsync(
            PgeDescriptors.ForecastTable, cells.Select(c => c.ToForecastRow(unit.Endpoint.Name, issue)), request, what, ct).ConfigureAwait(false);

        var placeholders = cells.Count(c => c.IsPlaceholder);
        return PgeUnitOutcome.AppliedRows(applied, applied.Inserted > 0
            ? $"NEW VERSION ({cells.Count} cells, {placeholders} placeholder zero(s))"
            : "unchanged (seen again)");
    }

    private async Task<PgeUnitOutcome> ApplyActualsAsync(PgeWorkUnit unit, PgeArchive archive, string what, CancellationToken ct)
    {
        var scope = unit.Scope;
        var expected = scope.ExpectedDescending;
        if (!archive.Dates.SequenceEqual(expected))
        {
            var missing = expected.Except(archive.Dates).ToList();
            throw new PgeUnitException(
                $"{what}: the archive returned {DescribeDates(archive.Dates)}, not the requested {DescribeDates(expected)}" +
                (missing.Count > 0 && archive.Dates.All(expected.Contains) ? $" ({missing.Count} past day(s) not served)" : " (parameters ignored or swapped)") +
                ". Nothing applied; not retried in this run.");
        }

        var cells = PgeRowBuilder.Actuals(unit.Endpoint, archive);
        var request = new StagedScopeApplyRequest(
            new[]
            {
                new StagedScopeParameter("@Endpoint", SqlDbType.VarChar, unit.Endpoint.Name, Size: 12),
                new StagedScopeParameter("@GasDayFrom", SqlDbType.Date, scope.From),
                new StagedScopeParameter("@GasDayTo", SqlDbType.Date, scope.To)
            },
            MaxDeleteFraction: _settings.MaxDeleteFraction,
            ShrinkExempt: false,
            ScopeDescription: scope.ToString());

        var applied = await _stager.StageAndApplyAsync(
            PgeDescriptors.ActualTable, cells.Select(c => c.ToActualRow(unit.Endpoint.Name)), request, what, ct).ConfigureAwait(false);

        var placeholderDays = cells.Where(c => c.IsPlaceholder).Select(c => c.GasDay).Distinct().Count();
        return PgeUnitOutcome.AppliedRows(applied, $"{archive.Dates.Count} day(s), {cells.Count} cell(s), {placeholderDays} day(s) with placeholders");
    }

    private static string DescribeDates(IReadOnlyList<DateTime> dates) =>
        dates.Count == 0 ? "no dates" : $"{dates.Count} day(s) {PgeTime.Iso(dates[^1])}..{PgeTime.Iso(dates[0])}";
}

/// <summary>
/// Stage in batches, apply ONCE, discard on failure (P1, through Core's <see cref="IStagedScopeWriter"/>, unchanged).
/// A 51603 shrink-guard trip KEEPS its stage for diagnosis; every other failure, 51605 "older read" included,
/// discards it.
/// </summary>
internal sealed class PgeStager
{
    public const int OlderReadErrorNumber = 51605;
    public const int BatchRows = 10_000;

    private readonly IReadOnlyDictionary<string, IStagedScopeWriter> _writers;

    public PgeStager(IEnumerable<IStagedScopeWriter> writers) =>
        _writers = writers.ToDictionary(w => w.Table.Name, StringComparer.OrdinalIgnoreCase);

    public async Task<StagedScopeApplyResult> StageAndApplyAsync(
        StagedScopeTable table, IEnumerable<object?[]> rows, StagedScopeApplyRequest request, string what, CancellationToken ct)
    {
        if (!_writers.TryGetValue(table.Name, out var writer))
            throw new InvalidOperationException($"PGE: no staged-scope writer for {table.Name} (a wiring fault).");

        var session = writer.BeginSession();
        try
        {
            var batch = new List<object?[]>(256);
            foreach (var row in rows)
            {
                batch.Add(row);
                if (batch.Count < BatchRows) continue;
                await session.StageAsync(batch, ct).ConfigureAwait(false);
                batch = new List<object?[]>(256);
            }

            if (batch.Count > 0)
                await session.StageAsync(batch, ct).ConfigureAwait(false);

            if (session.StagedRows == 0)
                throw new PgeUnitException($"{what}: nothing to stage; nothing applied.");

            return await session.ApplyAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await session.TryDiscardAsync(ex).ConfigureAwait(false);

            switch (ex)
            {
                case StagedScopeApplyException apply:
                    throw new PgeUnitException(Describe(apply, what, session.LoadToken), apply);

                case SqlException { Number: OlderReadErrorNumber } older:
                    throw new PgeUnitException(
                        $"{what}: OLDER READ refused (51605): {PgeHttp.Quote(older.Message)} Runs are serialised by the overlap guard, so " +
                        "this is not expected; the next run re-reads. The stage was discarded.", older);
            }

            throw;
        }
    }

    private static string Describe(StagedScopeApplyException ex, string what, Guid token)
    {
        var detail = PgeHttp.Quote(ex.Message);
        return ex.Kind switch
        {
            StagedScopeFailureKind.ShrinkGuard =>
                $"{what}: SHRINK GUARD TRIPPED (51603), nothing changed: {detail} Stage token {token} is KEPT for diagnosis (arm.StageHold).",
            StagedScopeFailureKind.ApplyLockTimeout =>
                $"{what}: the apply lock was not granted in 120 s (51604); nothing changed. The next run retries. {detail}",
            _ => $"{what}: the apply refused the staged scope ({ex.Kind}, {ex.SqlErrorNumber}); nothing changed and the stage was " +
                 $"discarded. A builder/contract fault: {detail}"
        };
    }
}
