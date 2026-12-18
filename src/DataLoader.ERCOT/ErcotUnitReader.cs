using System.Data;
using System.Text.Json;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;

namespace DataLoader.ERCOT;

/// <summary>What one unit did: rows read, what its apply changed, and the warnings it raised.</summary>
internal sealed record ErcotUnitOutcome(long RowsRead, StagedScopeApplyResult Applied, IReadOnlyList<string> Warnings);

/// <summary>The trailing complete-day point-count median a DAM day is compared against (§5.9); null when unknown.</summary>
internal interface IErcotPointHistory
{
    Task<double?> MedianPointsAsync(ErcotReport report, DateTime day, CancellationToken ct);
}

/// <summary>Things warned about once per run, whatever the number of units (an unknown fuel).</summary>
internal sealed class ErcotRunNotes
{
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    public bool FirstTime(string key)
    {
        lock (_warned) return _warned.Add(key);
    }
}

/// <summary>Stages rows in batches of <c>StageBatchRows</c> (one batch in memory, §7.2).</summary>
internal sealed class ErcotStager
{
    private readonly IStagedScopeSession _session;
    private readonly int _batch;
    private List<object?[]> _rows;

    public ErcotStager(IStagedScopeSession session, int batch)
    {
        _session = session;
        _batch = Math.Max(1, batch);
        _rows = new List<object?[]>(Math.Min(_batch, 4096));
    }

    public int Added { get; private set; }

    public async Task AddAsync(object?[] row, CancellationToken ct)
    {
        _rows.Add(row);
        Added++;
        if (_rows.Count >= _batch) await FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        if (_rows.Count == 0) return;
        var batch = _rows;
        _rows = new List<object?[]>(Math.Min(_batch, 4096));
        await _session.StageAsync(batch, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// One unit's read loop (design §7.2): new <c>LoadToken</c> → fetch (§4) → stream rows, build (§7.3),
/// assert in scope and new within the unit → completeness (§5.9), archive repair (R6) where §5 allows →
/// stage every <c>StageBatchRows</c> → apply ONCE (§7.4) → on failure discard (a shrink-guard trip keeps
/// its stage for diagnosis).
/// </summary>
internal sealed class ErcotUnitReader
{
    private readonly ErcotApiClient _api;
    private readonly ErcotMisClient _mis;
    private readonly HttpClient _dashboard;
    private readonly IReadOnlyDictionary<string, IStagedScopeWriter> _writers;
    private readonly ErcotSettings _s;
    private readonly IErcotPointHistory _points;
    private readonly ErcotRunNotes _notes;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    public ErcotUnitReader(
        ErcotApiClient api, ErcotMisClient mis, HttpClient dashboard, IReadOnlyDictionary<string, IStagedScopeWriter> writers,
        ErcotSettings settings, IErcotPointHistory points, ErcotRunNotes notes, ILogger logger, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _api = api;
        _mis = mis;
        _dashboard = dashboard;
        _writers = writers;
        _s = settings;
        _points = points;
        _notes = notes;
        _logger = logger;
    }

    public Task<ErcotUnitOutcome> ReadAsync(ErcotWorkUnit unit, ErcotWindows w, CancellationToken ct)
    {
        // A4: every ADDITIONAL request of the unit (an archive repair, the fall-back pair's downloads, a
        // re-request after an empty 200) must fit WorkUnitTimeoutSeconds with the apply still to come.
        var budget = new ErcotUnitBudget(_s, _time);
        return unit.Kind switch
        {
            ErcotUnitKind.AslDay => AslAsync(unit, budget, ct),
            ErcotUnitKind.ForecastWindow => ForecastWindowAsync(unit, w, budget, ct),
            ErcotUnitKind.ForecastFallback => FallbackAsync(unit, budget, ct),
            ErcotUnitKind.DamDay => DamAsync(unit, budget, ct),
            ErcotUnitKind.ScedWindow or ErcotUnitKind.ScedDay => ScedAsync(unit, budget, ct),
            ErcotUnitKind.Annual => AnnualAsync(unit, w, ct),
            ErcotUnitKind.FuelMix => FuelMixAsync(unit, w, ct),
            ErcotUnitKind.CorrectionsWindow => CorrectionsAsync(unit, budget, ct),
            _ => throw new InvalidOperationException($"{unit.Key}: no reader for unit kind {unit.Kind}.")
        };
    }

    private static void WarnRounded(ErcotRowStats stats, List<string> warnings)
    {
        if (stats.Rounded > 0)
            warnings.Add($"{stats.Rounded} value(s) carried more than 6 decimals and were rounded half away from zero (§7.3)");
    }

    private IStagedScopeWriter Writer(StagedScopeTable table) =>
        _writers.TryGetValue(table.Name, out var w) ? w : throw new InvalidOperationException($"No writer for {table.Name}.");

    private IReadOnlyCollection<string> Extra(ErcotReport r) => _s.ExtraFieldsFor(r);

    /// <summary>Runs <paramref name="body"/> in a fresh session, discarding the stage on any failure.</summary>
    private static async Task<ErcotUnitOutcome> InSessionAsync(IStagedScopeWriter writer, Func<IStagedScopeSession, Task<ErcotUnitOutcome>> body)
    {
        var session = writer.BeginSession();
        try
        {
            return await body(session).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await session.TryDiscardAsync(ex).ConfigureAwait(false);
            throw;
        }
    }

    private static StagedScopeParameter P(string name, SqlDbType type, object? value, int size = 0) => new(name, type, value, size);

    private static string DocsJson(IEnumerable<(ErcotReport Report, ErcotArchiveDocument Doc, string UsedFor, int Rows)> docs)
    {
        var list = docs.Select(d => new Dictionary<string, object?>
        {
            ["emil"] = d.Report.Emil,
            ["docId"] = d.Doc.DocId,
            ["friendlyName"] = d.Doc.FriendlyName,
            ["postDatetime"] = d.Doc.PostDatetime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture),
            ["isRepeatPosting"] = d.Doc.IsRepeatPosting,
            ["usedFor"] = d.UsedFor,
            ["rows"] = d.Rows
        }).ToList();
        return JsonSerializer.Serialize(list);
    }

    private ErcotKnownVendorGap? Gap(ErcotReport r, Func<ErcotKnownVendorGap, bool> match) =>
        (_s.KnownVendorGaps ?? new List<ErcotKnownVendorGap>())
        .FirstOrDefault(g => string.Equals(g.Report, r.Name, StringComparison.OrdinalIgnoreCase) && match(g));

    /// <summary>Two copies of one posting hold exactly the same (slot, model) keys.</summary>
    private static bool SameSlots(IReadOnlyCollection<ForecastRow> a, IReadOnlyCollection<ForecastRow> b) =>
        a.Count == b.Count &&
        a.Select(x => (x.Label, x.Model ?? string.Empty)).ToHashSet().SetEquals(b.Select(x => (x.Label, x.Model ?? string.Empty)));

    private static ErcotUnitException Fail(string what, Exception ex) => ex switch
    {
        ErcotUnitException u => u,
        ErcotParseException or ErcotTimeException => new ErcotUnitException($"{what}: {ex.Message}"),
        ErcotEnvelopeException e => new ErcotUnitException($"{what}: {e.Message}"),
        _ => new ErcotUnitException($"{what}: {ex.Message}", ex)
    };

    // =================================================================================================
    // ASL (§5.2)
    // =================================================================================================

    private Task<ErcotUnitOutcome> AslAsync(ErcotWorkUnit unit, ErcotUnitBudget budget, CancellationToken ct) =>
        InSessionAsync(Writer(ErcotTables.ActualSystemLoad), async session =>
        {
            var r = unit.Report;
            var d = unit.Day!.Value;
            var what = unit.DisplayName;
            var warnings = new List<string>();

            var stats = new ErcotRowStats();
            var request = ErcotRequest.Range(r.ApiPath, r.FilterField, r.FilterDataType, d, d);
            var env = await _api.GetDataAsync(request, r.Fields, Extra(r), what, ct, budget).ConfigureAwait(false);
            var dataRows = ReadAslApi(env, r, d, what, stats);

            var rows = dataRows;
            ErcotArchiveDocument? doc = null;
            var check = ErcotCompleteness.Asl(d, dataRows);
            if (!check.Complete)
            {
                // R6: repair from the archive document posted D+1.
                var (archiveRows, archiveDoc, archiveWhy) = await RepairAslAsync(r, d, what, budget, $"data endpoint: {check.Reason}", stats, ct)
                    .ConfigureAwait(false);
                var archiveCheck = archiveRows is null ? (ErcotCheck?)null : ErcotCompleteness.Asl(d, archiveRows);
                if (archiveCheck is { Complete: true })
                {
                    rows = archiveRows!;
                    doc = archiveDoc;
                    warnings.Add($"data endpoint incomplete ({check.Reason}); repaired from archive DocID {archiveDoc!.DocId}");
                }
                else if (Gap(r, g => g.Date?.Date == d && (g.ObservedRows == dataRows.Count || g.ObservedRows == archiveRows?.Count)) is { } gap)
                {
                    if (gap.ObservedRows != dataRows.Count && archiveRows is not null)
                    {
                        rows = archiveRows;
                        doc = archiveDoc;
                    }

                    warnings.Add($"short at every source, applied as served ({rows.Count} rows) because KnownVendorGaps lists it: {gap.Reason}");
                }
                else
                {
                    throw new ErcotUnitException(
                        $"{what}: missing in data endpoint and archive (data endpoint: {check.Reason}; archive: {archiveWhy ?? archiveCheck?.Reason}). " +
                        "Retried every run; a day ERCOT never published in full goes into KnownVendorGaps.");
                }
            }

            var stager = new ErcotStager(session, _s.StageBatchRows);
            foreach (var row in rows.OrderBy(x => x.Label)) await stager.AddAsync(row.ToTvp(), ct).ConfigureAwait(false);
            await stager.FlushAsync(ct).ConfigureAwait(false);

            var parameters = new List<StagedScopeParameter> { P("@OperatingDay", SqlDbType.Date, d) };
            if (doc is not null)
                parameters.Add(P("@ArchiveDocumentsJson", SqlDbType.NVarChar, DocsJson(new[] { (r, doc, "repair", rows.Count) })));

            var applied = await session.ApplyAsync(
                new StagedScopeApplyRequest(parameters, _s.MaxDeleteFraction, false, $"ASL {d:yyyy-MM-dd}"), ct).ConfigureAwait(false);
            if (applied.Updated > 0) warnings.Add($"{applied.Updated} ASL value(s) changed (no revision was seen before)");
            WarnRounded(stats, warnings);
            return new ErcotUnitOutcome(env.RowsRead + (doc is null ? 0 : rows.Count), applied, warnings);
        });

    private static List<AslRow> ReadAslApi(ErcotEnvelope env, ErcotReport r, DateTime d, string what, ErcotRowStats stats)
    {
        var map = new ErcotRowMap(env.Fields);
        int iDay = map["operatingDay"], iHe = map["hourEnding"], iDst = map["DSTFlag"];
        var iv = new[] { map["north"], map["south"], map["west"], map["houston"], map["total"] };
        var rows = new List<AslRow>();
        var seen = new HashSet<HourLabel>();
        var batch = new List<ErcotCell[]>();
        try
        {
            while (env.ReadRows(1000, batch) > 0)
                foreach (var c in batch)
                {
                    var day = ErcotValues.ParseApiDate(ErcotRowMap.Text(c, iDay), what);
                    if (day != d) throw new ErcotUnitException($"{what}: a row for {day:yyyy-MM-dd} is outside the requested day (filter ignored).");
                    var he = ErcotValues.ParseHourEnding(ErcotRowMap.Text(c, iHe), r.HourFormat, what);
                    var dst = ErcotRowMap.Bool(c, iDst, what);
                    ErcotTime.ValidateLabel(day, he, dst, r.SpringAbsentHour, what);
                    // §7.3: an ASL value is never NULL (9,025 rows checked, API §4.1); a NULL fails the unit.
                    var values = iv.Select(i => (decimal?)Mw(ErcotRowMap.Text(c, i) ?? throw new ErcotParseException($"{what}: {day:yyyy-MM-dd} HE {he}: an ASL value is null."),
                        what, stats)).ToArray();
                    var row = new AslRow(day, he, dst, values, 'D', null);
                    if (!seen.Add(row.Label)) throw new ErcotUnitException($"{what}: {row.Label} appears twice (unstable read).");
                    rows.Add(row);
                }
        }
        catch (Exception ex) when (ex is not ErcotUnitException) { throw Fail(what, ex); }

        if (env.RowsRead != env.TotalRecords)
            throw new ErcotUnitException($"{what}: {env.RowsRead} rows read but totalRecords {env.TotalRecords} (truncated).");
        return rows;
    }

    private async Task<(List<AslRow>? Rows, ErcotArchiveDocument? Doc, string? Why)> RepairAslAsync(
        ErcotReport r, DateTime d, string what, ErcotUnitBudget budget, string lastError, ErcotRowStats stats, CancellationToken ct)
    {
        var posted = d.AddDays(1);
        budget.EnsureRoomForAnotherRequest(what, lastError);
        var docs = (await _api.ListArchiveAsync(r.Emil, posted, posted.AddDays(1).AddSeconds(-1), what, ct, budget).ConfigureAwait(false))
            .Where(x => x.IsCsv && !x.IsRepeatPosting).ToList();
        if (docs.Count == 0) return (null, null, $"no _csv document posted {posted:yyyy-MM-dd}");
        if (docs.Count > 1) return (null, null, $"{docs.Count} _csv documents posted {posted:yyyy-MM-dd} (exactly one expected)");

        budget.EnsureRoomForAnotherRequest(what, lastError);
        var csv = await _api.DownloadArchiveCsvAsync(r.Emil, docs[0], what, ct, budget).ConfigureAwait(false);
        return (ParseAslCsv(csv, r, d, $"{what} archive {docs[0].DocId}", stats), docs[0], null);
    }

    /// <summary>A MW value (§7.3): decimal from text, more than 6 dp rounded and COUNTED (warned per unit).</summary>
    private static decimal Mw(string text, string what, ErcotRowStats? stats)
    {
        var value = ErcotValues.ParseMw(text, what, out var rounded);
        if (rounded && stats is not null) stats.Rounded++;
        return value;
    }

    internal static List<AslRow> ParseAslCsv(ErcotCsvDocument csv, ErcotReport r, DateTime d, string what, ErcotRowStats? stats = null)
    {
        var index = HeaderIndex(csv.Header, r.ArchiveHeaders, what);
        var rows = new List<AslRow>();
        var seen = new HashSet<HourLabel>();
        try
        {
            foreach (var c in csv.Rows)
            {
                if (c.Length != csv.Header.Count) throw new ErcotUnitException($"{what}: a CSV row has {c.Length} cells, the header {csv.Header.Count}.");
                var day = ErcotValues.ParseUsDate(c[index["OperDay"]], what);
                if (day != d) throw new ErcotUnitException($"{what}: a row for {day:yyyy-MM-dd} in the document for {d:yyyy-MM-dd}.");
                var he = ErcotValues.ParseHourEnding(c[index["HourEnding"]], ErcotHourFormat.TwoDigit, what);
                var dst = ErcotValues.ParseYesNo(c[index["DSTFlag"]], what);
                ErcotTime.ValidateLabel(day, he, dst, r.SpringAbsentHour, what);
                var values = new[] { "NORTH", "SOUTH", "WEST", "HOUSTON", "TOTAL" }
                    .Select(h => (decimal?)Mw(string.IsNullOrEmpty(c[index[h]])
                        ? throw new ErcotParseException($"{what}: {day:yyyy-MM-dd} HE {he}: {h} is empty (an ASL value is never null).")
                        : c[index[h]], what, stats)).ToArray();
                var row = new AslRow(day, he, dst, values, 'A', csv.Document.DocId);
                if (!seen.Add(row.Label)) throw new ErcotUnitException($"{what}: {row.Label} appears twice.");
                rows.Add(row);
            }
        }
        catch (Exception ex) when (ex is not ErcotUnitException) { throw Fail(what, ex); }

        return rows;
    }

    /// <summary>The archive CSV must carry EXACTLY the descriptor's header set (§5.3.4); columns are mapped by name.</summary>
    internal static Dictionary<string, int> HeaderIndex(IReadOnlyList<string> header, IReadOnlyList<string> expected, string what)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < header.Count; i++)
            if (!index.TryAdd(header[i], i))
                throw new ErcotUnitException($"{what}: the archive CSV header repeats '{header[i]}'.");

        var missing = expected.Where(h => !index.ContainsKey(h)).ToList();
        var extra = header.Where(h => !expected.Contains(h, StringComparer.Ordinal)).ToList();
        if (missing.Count + extra.Count > 0)
            throw new ErcotUnitException(
                $"{what}: the archive CSV header changed (missing: [{string.Join(", ", missing)}]; unknown: [{string.Join(", ", extra)}]).");
        return index;
    }

    // =================================================================================================
    // Forecasts (§5.3)
    // =================================================================================================

    private Task<ErcotUnitOutcome> ForecastWindowAsync(ErcotWorkUnit unit, ErcotWindows w, ErcotUnitBudget budget, CancellationToken ct) =>
        InSessionAsync(Writer(unit.Report.Table!), async session =>
        {
            var r = unit.Report;
            var spec = r.Forecast!;
            var from = unit.From!.Value;
            var to = unit.To!.Value;
            var what = unit.DisplayName;
            var warnings = new List<string>();

            var stats = new ErcotRowStats();
            var request = ErcotRequest.Range(r.ApiPath, r.FilterField, r.FilterDataType, from, to);
            var env = await _api.GetDataAsync(request, r.Fields, Extra(r), what, ct, budget).ConfigureAwait(false);
            var (postings, discarded) = ReadForecastApi(env, r, from, to, what, stats);
            if (discarded > 0)
                warnings.Add($"{discarded} data-endpoint row(s) posted in the fall-back repeated hour discarded (the fall-back unit loads that hour, §3.3)");

            var accepted = new List<ForecastPosting>();
            var docs = new List<(ErcotReport, ErcotArchiveDocument, string, int)>();
            var failures = new List<string>();
            var verdicts = postings.Values.ToDictionary(p => p, p => ErcotCompleteness.ForecastPosting(r, p.PostedWall, false, p.Rows));
            var expected = ExpectedPostingHours(unit, w, spec);

            foreach (var (day, hour) in expected)
            {
                var inHour = postings.Values.Where(p => p.PostedWall.Date == day && p.PostedWall.Hour == hour).ToList();
                if (inHour.Any(p => verdicts[p].Complete)) continue;

                var partial = inHour.OrderByDescending(p => p.Rows.Count).FirstOrDefault();
                var lastError = $"data endpoint: posting {day:yyyy-MM-dd} {hour:00}:xx {(partial is null ? "missing" : verdicts[partial].Reason)}";
                var (repaired, repairDoc, why) = await RepairForecastAsync(r, day, hour, what, budget, lastError, stats, ct).ConfigureAwait(false);
                var repairCheck = repaired is null ? (ErcotCheck?)null : ErcotCompleteness.ForecastPosting(r, repaired.PostedWall, false, repaired.Rows);
                var label = $"{day:yyyy-MM-dd} {hour:00}:xx";

                if (repaired is not null && repairCheck is { Complete: true })
                {
                    foreach (var p in inHour) postings.Remove(p.PostedWall);
                    postings[repaired.PostedWall] = repaired;
                    verdicts[repaired] = repairCheck.Value;
                    docs.Add((r, repairDoc!, "repair", repaired.Rows.Count));
                    warnings.Add($"posting {label} {(partial is null ? "missing from" : "incomplete on")} the data endpoint; repaired from archive DocID {repairDoc!.DocId}");
                    continue;
                }

                var postedWall = partial?.PostedWall ?? repaired?.PostedWall;
                var gap = Gap(r, g => g.PostedWall is { } gw && !g.PostedRepeatFlag &&
                                      (postedWall is { } pw ? gw == pw : gw.Date == day && gw.Hour == hour) &&
                                      (g.ObservedRows == (partial?.Rows.Count ?? 0) || (repaired is not null && g.ObservedRows == repaired.Rows.Count)));
                if (gap is not null)
                {
                    if (partial is not null && gap.ObservedRows == partial.Rows.Count)
                        verdicts[partial] = ErcotCheck.Ok(partial.Rows.Count);
                    else if (repaired is not null)
                    {
                        foreach (var p in inHour) postings.Remove(p.PostedWall);
                        postings[repaired.PostedWall] = repaired;
                        verdicts[repaired] = ErcotCheck.Ok(repaired.Rows.Count);
                        docs.Add((r, repairDoc!, "repair", repaired.Rows.Count));
                    }

                    warnings.Add($"posting {label} short at every source; applied as served ({gap.ObservedRows} rows) because KnownVendorGaps lists it: {gap.Reason}");
                    continue;
                }

                // Published short, identically at both sources. An archive document never changes, so when the
                // data endpoint's copy holds exactly the same slots (and models) as the archive's, that IS ERCOT's
                // final publication: apply it as published, with a loud warning. First seen 2026-12-18: WPP and
                // solar 2026-12-12 08:55 each 215 of 216 rows (the window ended an hour early), in both sources
                // and in the legacy's Mako copy. KnownVendorGaps stays for a posting that is absent, or that the
                // two sources disagree on (one of them may still be loading).
                if (partial is not null && repaired is not null && partial.Rows.Count > 0 && SameSlots(partial.Rows, repaired.Rows))
                {
                    var shortBy = verdicts[partial].Reason;
                    verdicts[partial] = ErcotCheck.Ok(partial.Rows.Count);
                    warnings.Add($"posting {label} PUBLISHED SHORT by ERCOT: the data endpoint and archive DocID {repairDoc!.DocId} " +
                                 $"carry the same {partial.Rows.Count} row(s) ({shortBy}); applied as published");
                    continue;
                }

                failures.Add($"{label}: data endpoint {(partial is null ? "missing" : verdicts[partial].Reason)}; archive {why ?? repairCheck?.Reason}");
            }

            foreach (var p in postings.Values.OrderBy(p => p.PostedWall))
            {
                if (verdicts[p].Complete) accepted.Add(p);
                else warnings.Add($"posting {p} incomplete ({verdicts[p].Reason}); skipped, not yet due for repair");
            }

            // B5 (§5.9): a change of the LF model set between consecutive postings is a warning.
            if (r.Forecast!.ExpectedModels > 0)
            {
                IReadOnlySet<string>? previous = null;
                foreach (var p in accepted)
                {
                    var models = p.Rows.Select(x => x.Model ?? string.Empty).ToHashSet(StringComparer.Ordinal);
                    if (previous is not null && !models.SetEquals(previous))
                        warnings.Add($"the model set changed at posting {p}: +[{string.Join(", ", models.Except(previous))}] " +
                                     $"-[{string.Join(", ", previous.Except(models))}]");
                    previous = models;
                }
            }

            WarnRounded(stats, warnings);
            var stager = new ErcotStager(session, _s.StageBatchRows);
            var staged = 0;
            foreach (var p in accepted)
                foreach (var row in p.Rows.OrderBy(x => x.DeliveryDate).ThenBy(x => x.Label).ThenBy(x => x.Model, StringComparer.Ordinal))
                {
                    await stager.AddAsync(row.ToTvp(r), ct).ConfigureAwait(false);
                    staged++;
                }

            await stager.FlushAsync(ct).ConfigureAwait(false);

            var parameters = new List<StagedScopeParameter>
            {
                P("@PostedFrom", SqlDbType.DateTime2, from), P("@PostedTo", SqlDbType.DateTime2, to)
            };
            if (docs.Count > 0) parameters.Add(P("@ArchiveDocumentsJson", SqlDbType.NVarChar, DocsJson(docs)));

            var applied = await session.ApplyAsync(
                new StagedScopeApplyRequest(parameters, 0m, false, $"{r.Name} postings {ErcotTime.Iso(from)}..{ErcotTime.Iso(to)}"), ct)
                .ConfigureAwait(false);
            if (applied.Updated > 0)
                warnings.Add($"VINTAGE CHANGED: {applied.Updated} value(s) of already-stored postings differ (evidence against immutability, §13 item 5)");

            if (failures.Count > 0)
                throw new ErcotUnitException(
                    $"{what}: {failures.Count} posting(s) missing in data endpoint and archive ({string.Join("; ", failures.Take(5))}). " +
                    $"The {accepted.Count} complete posting(s) were applied; a posting ERCOT never published in full goes into KnownVendorGaps.");

            return new ErcotUnitOutcome(env.RowsRead + docs.Sum(x => x.Item4), applied, warnings);
        });

    /// <summary>
    /// The posting hours a forecast unit must hold (§5.3): a post-day unit every hour of D (none at 02 on
    /// the spring-forward day; none at 01 on the fall-back day, which the fall-back unit owns); a recent
    /// unit only the OVERDUE hours of its window (nominally posted before <c>RepairAfterMinutes</c> ago).
    /// </summary>
    internal static IReadOnlyList<(DateTime Day, int Hour)> ExpectedPostingHours(ErcotWorkUnit unit, ErcotWindows w, ForecastSpec spec)
    {
        var list = new List<(DateTime, int)>();
        var from = unit.From!.Value;
        var to = unit.To!.Value;
        for (var t = new DateTime(from.Year, from.Month, from.Day, from.Hour, 0, 0); t <= to; t = t.AddHours(1))
        {
            if (ErcotTime.IsSpringForward(t) && t.Hour == 2) continue;
            if (ErcotTime.IsFallBack(t) && t.Hour == 1) continue;
            if (!unit.WholeDay)
            {
                var nominal = t.AddMinutes(spec.NominalMinute);
                if (nominal < from || nominal > to || nominal > w.RepairCutoff) continue;
            }

            list.Add((t.Date, t.Hour));
        }

        return list;
    }

    internal static (Dictionary<DateTime, ForecastPosting> Postings, int Discarded) ReadForecastApi(
        ErcotEnvelope env, ErcotReport r, DateTime from, DateTime to, string what, ErcotRowStats? stats = null)
    {
        var spec = r.Forecast!;
        var map = new ErcotRowMap(env.Fields);
        int iPosted = map["postedDatetime"], iDate = map["deliveryDate"], iHe = map["hourEnding"], iDst = map["DSTFlag"];
        var iModel = spec.ExpectedModels > 0 ? map["model"] : -1;
        var iInUse = spec.HasInUseFlag ? map["inUseFlag"] : -1;
        var iValues = spec.Values.Select(v => map[v.ApiName]).ToArray();

        var postings = new Dictionary<DateTime, ForecastPosting>();
        var keys = new HashSet<(DateTime, string?, HourLabel)>();
        var discarded = 0;
        var batch = new List<ErcotCell[]>();
        try
        {
            while (env.ReadRows(5000, batch) > 0)
                foreach (var c in batch)
                {
                    var posted = ErcotValues.ParseApiDateTime(ErcotRowMap.Text(c, iPosted), what);
                    if (posted < from || posted > to)
                        throw new ErcotUnitException($"{what}: a row posted {ErcotTime.Iso(posted)} is outside the window (filter ignored).");
                    if (ErcotTime.IsRepeatHour(posted))
                    {
                        // §3.3: the data endpoint cannot tell the fall-back pair apart; only the fall-back unit loads that hour.
                        discarded++;
                        continue;
                    }

                    var row = BuildForecastRow(r, posted, false, 'D', null,
                        ErcotValues.ParseApiDate(ErcotRowMap.Text(c, iDate), what),
                        ErcotRowMap.Text(c, iHe), spec.ApiHourFormat, ErcotRowMap.Bool(c, iDst, what),
                        iModel >= 0 ? ErcotRowMap.Text(c, iModel) : null,
                        iInUse >= 0 ? ErcotRowMap.Bool(c, iInUse, what) : null,
                        iValues.Select(i => ErcotRowMap.Text(c, i)).ToArray(), what, stats);

                    if (!keys.Add((posted, row.Model, row.Label)))
                        throw new ErcotUnitException($"{what}: posting {ErcotTime.Iso(posted)} {row.Model} {row.Label} appears twice (unstable read).");
                    if (!postings.TryGetValue(posted, out var p)) postings[posted] = p = new ForecastPosting(posted, false);
                    p.Rows.Add(row);
                }
        }
        catch (Exception ex) when (ex is not ErcotUnitException) { throw Fail(what, ex); }

        if (env.RowsRead != env.TotalRecords)
            throw new ErcotUnitException($"{what}: {env.RowsRead} rows read but totalRecords {env.TotalRecords} (truncated).");
        return (postings, discarded);
    }

    /// <summary>Builds one forecast row from either source (§7.3). Values are parsed as decimal from text.</summary>
    internal static ForecastRow BuildForecastRow(
        ErcotReport r, DateTime postedWall, bool repeatFlag, char source, long? docId, DateTime deliveryDate, string? hourText,
        ErcotHourFormat hourFormat, bool dst, string? model, bool? inUse, string?[] values, string what, ErcotRowStats? stats = null)
    {
        var spec = r.Forecast!;
        var he = ErcotValues.ParseHourEnding(hourText, hourFormat, what);
        if (dst && !spec.FallBackRepeat)
            throw new ErcotUnitException($"{what}: {r.Name} carries DSTFlag = 1 on {deliveryDate:yyyy-MM-dd} HE {he}; it never publishes a 25th hour (API §4.3).");
        ErcotTime.ValidateLabel(deliveryDate, he, dst, r.SpringAbsentHour, what);
        // The posted instant must exist (a spring-gap posting time is refused, §3.2).
        ErcotTime.Instant(postedWall, repeatFlag);

        string? m = null;
        if (spec.ExpectedModels > 0) m = ErcotValues.Text(model, 8, "Model", what);

        var parsed = new decimal?[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            if (string.IsNullOrEmpty(values[i]))
            {
                // B2 (§7.3): only WPP/solar gen* and HSLSystemWide may be NULL (the future hours).
                if (!spec.Values[i].Nullable)
                    throw new ErcotUnitException($"{what}: {spec.Values[i].Column} is null on {deliveryDate:yyyy-MM-dd} HE {he} (never null for {r.Name}).");
                continue;
            }

            parsed[i] = Mw(values[i]!, $"{what} {spec.Values[i].Column}", stats);
        }

        if (spec.HasInUseFlag && inUse is null)
            throw new ErcotUnitException($"{what}: inUseFlag is null.");

        return new ForecastRow(postedWall, repeatFlag, deliveryDate, he, dst, m, parsed, spec.HasInUseFlag ? inUse : null, source, docId);
    }

    /// <summary>Parses one forecast archive CSV by ITS OWN header names (§5.3.4, §13a item 4).</summary>
    internal static ForecastPosting ParseForecastCsv(ErcotReport r, ErcotCsvDocument csv, bool repeatFlag, string what, ErcotRowStats? stats = null)
    {
        var spec = r.Forecast!;
        var index = HeaderIndex(csv.Header, spec.ArchiveHeaders, what);
        var posting = new ForecastPosting(csv.Document.PostedWall, repeatFlag) { ArchiveDocument = csv.Document };
        var keys = new HashSet<(string?, HourLabel)>();
        try
        {
            foreach (var c in csv.Rows)
            {
                if (c.Length != csv.Header.Count) throw new ErcotUnitException($"{what}: a CSV row has {c.Length} cells, the header {csv.Header.Count}.");
                var row = BuildForecastRow(r, csv.Document.PostedWall, repeatFlag, 'A', csv.Document.DocId,
                    ErcotValues.ParseUsDate(c[index[spec.ArchiveDateHeader]], what), c[index[spec.ArchiveHourHeader]], spec.ArchiveHourFormat,
                    ErcotValues.ParseYesNo(c[index[spec.ArchiveDstHeader]], what),
                    spec.ArchiveModelHeader is { } mh ? c[index[mh]] : null,
                    spec.ArchiveInUseHeader is { } ih ? ErcotValues.ParseYesNo(c[index[ih]], what) : null,
                    spec.Values.Select(v => c[index[v.ArchiveHeader]]).ToArray(), what, stats);
                if (!keys.Add((row.Model, row.Label)))
                    throw new ErcotUnitException($"{what}: {row.Model} {row.Label} appears twice in the document.");
                posting.Rows.Add(row);
            }
        }
        catch (Exception ex) when (ex is not ErcotUnitException) { throw Fail(what, ex); }

        return posting;
    }

    private async Task<(ForecastPosting? Posting, ErcotArchiveDocument? Doc, string? Why)> RepairForecastAsync(
        ErcotReport r, DateTime day, int hour, string what, ErcotUnitBudget budget, string lastError, ErcotRowStats stats, CancellationToken ct)
    {
        var from = day.AddHours(hour);
        budget.EnsureRoomForAnotherRequest(what, lastError);
        var docs = (await _api.ListArchiveAsync(r.Emil, from, from.AddMinutes(59).AddSeconds(59), what, ct, budget).ConfigureAwait(false))
            .Where(x => x.IsCsv && !x.IsRepeatPosting).ToList();
        if (docs.Count == 0) return (null, null, "not listed");
        if (docs.Count > 1) return (null, null, $"{docs.Count} _csv documents in one hour (exactly one expected)");

        budget.EnsureRoomForAnotherRequest(what, lastError);
        var csv = await _api.DownloadArchiveCsvAsync(r.Emil, docs[0], what, ct, budget).ConfigureAwait(false);
        return (ParseForecastCsv(r, csv, false, $"{what} archive {docs[0].DocId}", stats), docs[0], null);
    }

    /// <summary>
    /// The fall-back unit (E2, §5.3.4): the archive pair of F 01:00–01:59 defines the two postings — the
    /// <c>_csv</c> document is <c>PostedRepeatFlag</c> 0 (CDT), the <c>_xhr_csv</c> one 1 (CST). Exactly two
    /// documents, and the <c>_xhr</c> docId must be the greater (§3.3 guard).
    /// </summary>
    private Task<ErcotUnitOutcome> FallbackAsync(ErcotWorkUnit unit, ErcotUnitBudget budget, CancellationToken ct) =>
        InSessionAsync(Writer(unit.Report.Table!), async session =>
        {
            var r = unit.Report;
            var f = unit.Day!.Value;
            var what = unit.DisplayName;
            var warnings = new List<string>();
            var from = f.AddHours(1);
            var to = from.AddMinutes(59).AddSeconds(59);

            var stats = new ErcotRowStats();
            var listed = await _api.ListArchiveAsync(r.Emil, from, to, what, ct, budget).ConfigureAwait(false);
            var (plain, xhr) = SelectFallbackPair(listed, what);

            var postings = new List<ForecastPosting>();
            foreach (var (doc, flag) in new[] { (plain, false), (xhr, true) })
            {
                budget.EnsureRoomForAnotherRequest(what, $"downloading the fall-back pair (DocID {doc.DocId}) after the list");
                var csv = await _api.DownloadArchiveCsvAsync(r.Emil, doc, what, ct, budget).ConfigureAwait(false);
                var posting = ParseForecastCsv(r, csv, flag, $"{what} archive {doc.DocId}", stats);
                var check = ErcotCompleteness.ForecastPosting(r, posting.PostedWall, flag, posting.Rows);
                if (!check.Complete)
                {
                    var gap = Gap(r, g => g.PostedWall == posting.PostedWall && g.PostedRepeatFlag == flag && g.ObservedRows == posting.Rows.Count);
                    if (gap is null)
                        throw new ErcotUnitException(
                            $"{what}: archive DocID {doc.DocId} ({doc.FriendlyName}) is incomplete ({check.Reason}); retried next run, or listed in KnownVendorGaps.");
                    warnings.Add($"DocID {doc.DocId} short ({posting.Rows.Count} rows) but listed in KnownVendorGaps: {gap.Reason}");
                }

                postings.Add(posting);
            }

            WarnRounded(stats, warnings);
            var stager = new ErcotStager(session, _s.StageBatchRows);
            foreach (var p in postings)
                foreach (var row in p.Rows) await stager.AddAsync(row.ToTvp(r), ct).ConfigureAwait(false);
            await stager.FlushAsync(ct).ConfigureAwait(false);

            var docsJson = DocsJson(postings.Select(p => (r, p.ArchiveDocument!, "fallback", p.Rows.Count)));
            var parameters = new List<StagedScopeParameter>
            {
                P("@PostedFrom", SqlDbType.DateTime2, from), P("@PostedTo", SqlDbType.DateTime2, to),
                P("@ArchiveDocumentsJson", SqlDbType.NVarChar, docsJson)
            };
            var applied = await session.ApplyAsync(
                new StagedScopeApplyRequest(parameters, 0m, false, $"{r.Name} fall-back pair {f:yyyy-MM-dd}"), ct).ConfigureAwait(false);
            return new ErcotUnitOutcome(postings.Sum(p => p.Rows.Count), applied, warnings);
        });

    /// <summary>Exactly one <c>…_csv</c> and one <c>…_xhr_csv</c>, the <c>_xhr</c> docId the greater (§3.3).</summary>
    internal static (ErcotArchiveDocument Plain, ErcotArchiveDocument Xhr) SelectFallbackPair(IReadOnlyList<ErcotArchiveDocument> listed, string what)
    {
        var csv = listed.Where(d => d.IsCsv).ToList();
        var xhr = csv.Where(d => d.IsRepeatPosting).ToList();
        var plain = csv.Where(d => !d.IsRepeatPosting).ToList();
        if (csv.Count != 2 || xhr.Count != 1 || plain.Count != 1)
            throw new ErcotUnitException(
                $"{what}: the archive lists {csv.Count} _csv document(s) in the fall-back hour ({plain.Count} plain, {xhr.Count} _xhr); " +
                "exactly one _csv and one _xhr_csv are required. The vendor naming may have changed: do not hand-load.");
        if (xhr[0].DocId <= plain[0].DocId)
            throw new ErcotUnitException(
                $"{what}: the _xhr_csv docId {xhr[0].DocId} is not greater than the _csv docId {plain[0].DocId}; the 'second posting' " +
                "convention does not hold (§3.3 guard). Ask ERCOT which is CST; do not hand-load.");
        return (plain[0], xhr[0]);
    }

    // =================================================================================================
    // DAM SPP / DAM LMP (§5.4)
    // =================================================================================================

    private Task<ErcotUnitOutcome> DamAsync(ErcotWorkUnit unit, ErcotUnitBudget budget, CancellationToken ct) =>
        InSessionAsync(Writer(unit.Report.Table!), async session =>
        {
            var r = unit.Report;
            var d = unit.Day!.Value;
            var what = unit.DisplayName;
            var lmp = r.Kind == ErcotReportKind.DamLmp;
            var warnings = new List<string>();

            var request = ErcotRequest.Range(r.ApiPath, r.FilterField, r.FilterDataType, d, d);
            var env = await _api.GetDataAsync(request, r.Fields, Extra(r), what, ct, budget).ConfigureAwait(false);

            var map = new ErcotRowMap(env.Fields);
            int iDate = map["deliveryDate"], iHe = map["hourEnding"], iDst = map["DSTFlag"];
            int iPoint = map[lmp ? "busName" : "settlementPoint"], iPrice = map[lmp ? "LMP" : "settlementPointPrice"];
            var maxLen = lmp ? 150 : 50;
            var pointIds = new Dictionary<string, int>(StringComparer.Ordinal);
            var labelsPerPoint = new Dictionary<int, int>();
            var keys = new HashSet<long>();
            var stager = new ErcotStager(session, _s.StageBatchRows);
            var batch = new List<ErcotCell[]>();
            try
            {
                while (env.ReadRows(_s.StageBatchRows, batch) > 0)
                    foreach (var c in batch)
                    {
                        var day = ErcotValues.ParseApiDate(ErcotRowMap.Text(c, iDate), what);
                        if (day != d) throw new ErcotUnitException($"{what}: a row for {day:yyyy-MM-dd} is outside the requested day (filter ignored).");
                        var he = ErcotValues.ParseHourEnding(ErcotRowMap.Text(c, iHe), r.HourFormat, what);
                        var dst = ErcotRowMap.Bool(c, iDst, what);
                        ErcotTime.ValidateLabel(day, he, dst, r.SpringAbsentHour, what);
                        var point = ErcotValues.Text(ErcotRowMap.Text(c, iPoint), maxLen, lmp ? "BusName" : "SettlementPoint", what);
                        var price = ErcotValues.ParsePrice(ErcotRowMap.Text(c, iPrice), $"{what} {point}");

                        if (!pointIds.TryGetValue(point, out var id)) pointIds[point] = id = pointIds.Count;
                        if (!keys.Add(((long)id << 8) | ((long)he << 1) | (dst ? 1L : 0L)))
                            throw new ErcotUnitException($"{what}: {point} HE {he} {(dst ? "Y" : "N")} appears twice (unstable read).");
                        labelsPerPoint[id] = labelsPerPoint.TryGetValue(id, out var n) ? n + 1 : 1;

                        await stager.AddAsync(new object?[] { day, (byte)he, dst, point, price }, ct).ConfigureAwait(false);
                    }
            }
            catch (Exception ex) when (ex is not ErcotUnitException and not OperationCanceledException) { throw Fail(what, ex); }

            await stager.FlushAsync(ct).ConfigureAwait(false);
            if (env.RowsRead != env.TotalRecords)
                throw new ErcotUnitException($"{what}: {env.RowsRead} rows read but totalRecords {env.TotalRecords} (truncated).");

            var median = env.RowsRead > 0 ? await _points.MedianPointsAsync(r, d, ct).ConfigureAwait(false) : null;
            if (median is null && env.RowsRead > 0)
                warnings.Add("no trailing point-count median (no history or the read failed); the ±5% guard was skipped");
            var check = ErcotCompleteness.DamDay(d, env.RowsRead, unit.ProbeTotal, labelsPerPoint, pointIds.Count, median);
            if (!check.Complete)
            {
                if (Gap(r, g => g.Date?.Date == d && g.ObservedRows == env.RowsRead) is { } gap)
                    warnings.Add($"incomplete ({check.Reason}) but listed in KnownVendorGaps: {gap.Reason}");
                else
                    throw new ErcotUnitException($"{what}: incomplete ({check.Reason}); retried next run.");
            }

            var applied = await session.ApplyAsync(new StagedScopeApplyRequest(
                new[] { P("@DeliveryDate", SqlDbType.Date, d) }, _s.MaxDeleteFraction, false, $"{r.Name} {d:yyyy-MM-dd}"), ct).ConfigureAwait(false);
            if (applied.Updated > 0 && unit.Tier == ErcotTier.Audit)
                warnings.Add($"AUDIT: {applied.Updated} DAM LMP value(s) changed on a re-read (evidence for keeping or widening the audit, ER11)");
            return new ErcotUnitOutcome(env.RowsRead, applied, warnings);
        });

    // =================================================================================================
    // SCED (§5.5)
    // =================================================================================================

    private Task<ErcotUnitOutcome> ScedAsync(ErcotWorkUnit unit, ErcotUnitBudget budget, CancellationToken ct) =>
        InSessionAsync(Writer(ErcotTables.ScedLmp), async session =>
        {
            var r = unit.Report;
            var from = unit.From!.Value;
            var to = unit.To!.Value;
            var what = unit.DisplayName;
            var warnings = new List<string>();

            var request = ErcotRequest.Range(r.ApiPath, r.FilterField, r.FilterDataType, from, to);
            var env = await _api.GetDataAsync(request, r.Fields, Extra(r), what, ct, budget).ConfigureAwait(false);

            var map = new ErcotRowMap(env.Fields);
            int iTs = map["SCEDTimestamp"], iFlag = map["repeatHourFlag"], iPoint = map["settlementPoint"], iLmp = map["LMP"];
            var runs = new Dictionary<(DateTime, bool), int>();
            var runIds = new Dictionary<(DateTime, bool), int>();
            var pointIds = new Dictionary<string, int>(StringComparer.Ordinal);
            var keys = new HashSet<long>();
            var stager = new ErcotStager(session, _s.StageBatchRows);
            var batch = new List<ErcotCell[]>();
            try
            {
                while (env.ReadRows(_s.StageBatchRows, batch) > 0)
                    foreach (var c in batch)
                    {
                        var ts = ErcotValues.ParseApiDateTime(ErcotRowMap.Text(c, iTs), what);
                        if (ts < from || ts > to)
                            throw new ErcotUnitException($"{what}: a row at {ErcotTime.Iso(ts)} is outside the window (filter ignored).");
                        var flag = ErcotRowMap.Bool(c, iFlag, what);
                        ErcotTime.Instant(ts, flag); // refuses a spring-gap time and a flag outside the repeated hour
                        var point = ErcotValues.Text(ErcotRowMap.Text(c, iPoint), 50, "SettlementPoint", what);
                        var lmpValue = ErcotValues.ParsePrice(ErcotRowMap.Text(c, iLmp), $"{what} {point}");

                        if (!runIds.TryGetValue((ts, flag), out var runId)) runIds[(ts, flag)] = runId = runIds.Count;
                        if (!pointIds.TryGetValue(point, out var pid)) pointIds[point] = pid = pointIds.Count;
                        if (!keys.Add(((long)runId << 32) | (uint)pid))
                            throw new ErcotUnitException($"{what}: {ErcotTime.Iso(ts)} {(flag ? "Y" : "N")} {point} appears twice (unstable read).");
                        runs[(ts, flag)] = runs.TryGetValue((ts, flag), out var n) ? n + 1 : 1;

                        await stager.AddAsync(new object?[] { ts, flag, point, lmpValue }, ct).ConfigureAwait(false);
                    }
            }
            catch (Exception ex) when (ex is not ErcotUnitException and not OperationCanceledException) { throw Fail(what, ex); }

            await stager.FlushAsync(ct).ConfigureAwait(false);
            if (env.RowsRead != env.TotalRecords)
                throw new ErcotUnitException($"{what}: {env.RowsRead} rows read but totalRecords {env.TotalRecords} (truncated).");

            if (unit.Kind == ErcotUnitKind.ScedDay)
            {
                var d = unit.Day!.Value;
                var stats = ErcotCompleteness.ScedStats(d, runs.ToDictionary(kv => (kv.Key.Item1, kv.Key.Item2), kv => kv.Value));
                var listed = (_s.KnownVendorGaps ?? new List<ErcotKnownVendorGap>())
                    .Where(g => string.Equals(g.Report, r.Name, StringComparison.OrdinalIgnoreCase) && g.Date?.Date == d).ToList();
                var check = ErcotCompleteness.ScedDay(stats, _s.ScedMaxGapMinutes, listed, out var known);
                if (!check.Complete)
                    throw new ErcotUnitException($"{what}: incomplete ({check.Reason}); retried next run, or listed in KnownVendorGaps after checking the vendor.");
                warnings.AddRange(known);
            }
            else if (env.RowsRead == 0)
            {
                warnings.Add("0 SCED rows in the recent window");
            }

            var applied = await session.ApplyAsync(new StagedScopeApplyRequest(
                new[] { P("@ScedFrom", SqlDbType.DateTime2, from), P("@ScedTo", SqlDbType.DateTime2, to) }, 0m, false,
                $"SCED {ErcotTime.Iso(from)}..{ErcotTime.Iso(to)}"), ct).ConfigureAwait(false);
            if (applied.Updated > 0)
                warnings.Add($"VINTAGE CHANGED: {applied.Updated} SCED LMP value(s) differ from those stored");
            return new ErcotUnitOutcome(env.RowsRead, applied, warnings);
        });

    // =================================================================================================
    // Annual hub/zone (§5.6)
    // =================================================================================================

    private Task<ErcotUnitOutcome> AnnualAsync(ErcotWorkUnit unit, ErcotWindows w, CancellationToken ct) =>
        InSessionAsync(Writer(unit.Report.Table!), async session =>
        {
            var r = unit.Report;
            var doc = unit.Document!;
            var what = unit.DisplayName;
            var warnings = new List<string>();
            if (ErcotMisClient.PublishDateWarning(doc) is { } pw) warnings.Add(pw);

            var zip = await _mis.DownloadAsync(doc, what, ct).ConfigureAwait(false);
            await using var xlsx = ErcotAnnualReader.OpenWorkbook(zip, what);
            var completeness = new AnnualCompleteness(r, _s.KnownVendorGaps ?? new List<ErcotKnownVendorGap>());
            var stager = new ErcotStager(session, _s.StageBatchRows);
            var parsed = await ErcotAnnualReader.ReadAsync(xlsx, r, doc.Year, completeness, stager.AddAsync, what, ct).ConfigureAwait(false);
            await stager.FlushAsync(ct).ConfigureAwait(false);

            if (parsed.TrailerRowsSkipped > 0)
                warnings.Add($"{parsed.TrailerRowsSkipped} stray trailer row(s) skipped (an Excel serial date with empty point and price, §5.6)");
            if (parsed.FloatNoiseRounded > 0)
                warnings.Add($"{parsed.FloatNoiseRounded} price(s) within 1e-9 of a 2-dp value rounded (float noise; only the 2010 files carried it when measured)");

            var final = doc.PublishedWall.Year > doc.Year;
            var check = completeness.Check(doc.Year, doc.PublishedWall, final);
            warnings.AddRange(completeness.Warnings);
            if (!check.Complete)
                throw new ErcotUnitException($"{what}: incomplete year ({check.Reason}); retried next run.");

            var parameters = new[]
            {
                P("@Year", SqlDbType.SmallInt, (short)doc.Year), P("@DocId", SqlDbType.BigInt, doc.DocId),
                P("@FriendlyName", SqlDbType.VarChar, doc.FriendlyName, 200), P("@ConstructedName", SqlDbType.VarChar, doc.ConstructedName, 300),
                P("@PublishedWall", SqlDbType.DateTime2, doc.PublishedWall),
                P("@PublishDateText", SqlDbType.VarChar, string.IsNullOrEmpty(doc.PublishDateText) ? null : doc.PublishDateText, 40),
                P("@ContentSize", SqlDbType.BigInt, doc.ContentSize)
            };
            var applied = await session.ApplyAsync(
                new StagedScopeApplyRequest(parameters, _s.MaxDeleteFraction, false, $"{r.Name} {doc.Year} DocID {doc.DocId}"), ct).ConfigureAwait(false);
            return new ErcotUnitOutcome(parsed.Rows, applied, warnings);
        });

    // =================================================================================================
    // Fuel mix (§5.7)
    // =================================================================================================

    private Task<ErcotUnitOutcome> FuelMixAsync(ErcotWorkUnit unit, ErcotWindows w, CancellationToken ct) =>
        InSessionAsync(Writer(ErcotTables.FuelMix), async session =>
        {
            var warnings = new List<string>();
            var body = await ErcotFuelMix.FetchAsync(_dashboard, _s, ct).ConfigureAwait(false);
            var read = ErcotFuelMix.Parse(body, w.StartedUtc, warnings);
            foreach (var fuel in read.UnknownFuels)
                if (_notes.FirstTime($"fuel:{fuel}"))
                    warnings.Add($"unknown fuel '{fuel}' stored; not mapped to Mako until arm.FuelMixFuel is seeded with it");

            var stager = new ErcotStager(session, _s.StageBatchRows);
            foreach (var row in read.Rows) await stager.AddAsync(row, ct).ConfigureAwait(false);
            await stager.FlushAsync(ct).ConfigureAwait(false);

            var parameters = new[]
            {
                new StagedScopeParameter("@LastUpdated", SqlDbType.DateTimeOffset, read.LastUpdated),
                P("@MonthlyCapacityJson", SqlDbType.NVarChar, read.MonthlyCapacityJson)
            };
            var applied = await session.ApplyAsync(
                new StagedScopeApplyRequest(parameters, 0m, false, $"fuel mix lastUpdated {read.LastUpdated:yyyy-MM-dd HH:mm:sszzz}"), ct)
                .ConfigureAwait(false);
            if (applied.Updated > 0)
                warnings.Add($"VINTAGE CHANGED: {applied.Updated} fuel-mix value(s) differ from an earlier read");
            return new ErcotUnitOutcome(read.Rows.Count, applied, warnings);
        });

    // =================================================================================================
    // Price corrections (§5.8)
    // =================================================================================================

    private Task<ErcotUnitOutcome> CorrectionsAsync(ErcotWorkUnit unit, ErcotUnitBudget budget, CancellationToken ct) =>
        InSessionAsync(Writer(unit.Endpoint!.Table), async session =>
        {
            var e = unit.Endpoint!;
            var from = unit.From!.Value;
            var to = unit.To!.Value;
            var what = unit.DisplayName;
            var warnings = new List<string>();
            var byTime = e.CorrectionTimeRange;
            var splmp = e.Shape == ErcotCorrectionShape.RtmSplmp;

            ErcotRequest request;
            if (byTime) request = ErcotRequest.Range(e.ApiPath, "priceCorrectionTime", "DATETIME", from, to);
            else if (splmp) request = ErcotRequest.Range(e.ApiPath, "SCEDTimestamp", "DATETIME", from.Date, to.Date.AddDays(1).AddSeconds(-1));
            else request = ErcotRequest.Range(e.ApiPath, "deliveryDate", "DATE", from.Date, to.Date);

            var env = await _api.GetDataAsync(request, e.Fields, Extra(unit.Report), what, ct, budget).ConfigureAwait(false);
            if (byTime && env.Fields.FirstOrDefault(f => string.Equals(f.Name, "priceCorrectionTime", StringComparison.OrdinalIgnoreCase)) is { HasRange: false })
                throw new ErcotUnitException(
                    $"{what}: priceCorrectionTime is not range-filterable on {e.Name}; set its descriptor to the delivery-date fallback (§5.8).");

            var stager = new ErcotStager(session, _s.StageBatchRows);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var batch = new List<ErcotCell[]>();
            var map = new ErcotRowMap(env.Fields);
            try
            {
                while (env.ReadRows(_s.StageBatchRows, batch) > 0)
                    foreach (var c in batch)
                    {
                        var row = BuildCorrectionRow(e, map, c, what, out var key);
                        var wall = (DateTime)row[splmp ? 3 : 7]!;
                        if (byTime && (wall < from || wall > to))
                            throw new ErcotUnitException($"{what}: a correction stamped {ErcotTime.Iso(wall)} is outside the window (filter ignored).");
                        if (!byTime)
                        {
                            var at = splmp ? ((DateTime)row[0]!).Date : (DateTime)row[1]!;
                            if (at < from.Date || at > to.Date)
                                throw new ErcotUnitException($"{what}: a correction for {at:yyyy-MM-dd} is outside the fallback window (filter ignored).");
                        }

                        if (!keys.Add(key)) throw new ErcotUnitException($"{what}: correction {key} appears twice (unstable read).");
                        await stager.AddAsync(row, ct).ConfigureAwait(false);
                    }
            }
            catch (Exception ex) when (ex is not ErcotUnitException and not OperationCanceledException) { throw Fail(what, ex); }

            await stager.FlushAsync(ct).ConfigureAwait(false);
            if (env.RowsRead != env.TotalRecords)
                throw new ErcotUnitException($"{what}: {env.RowsRead} rows read but totalRecords {env.TotalRecords} (truncated).");

            var parameters = new List<StagedScopeParameter> { P("@Endpoint", SqlDbType.VarChar, e.Name, 40) };
            if (byTime)
            {
                parameters.Add(P("@CorrectedFrom", SqlDbType.DateTime2, from));
                parameters.Add(P("@CorrectedTo", SqlDbType.DateTime2, to));
            }
            else
            {
                parameters.Add(P("@DeliveryFrom", SqlDbType.Date, from.Date));
                parameters.Add(P("@DeliveryTo", SqlDbType.Date, to.Date));
            }

            var applied = await session.ApplyAsync(
                new StagedScopeApplyRequest(parameters, _s.MaxDeleteFraction, false, $"{e.Name} {ErcotTime.Iso(from)}..{ErcotTime.Iso(to)}"), ct)
                .ConfigureAwait(false);
            return new ErcotUnitOutcome(env.RowsRead, applied, warnings);
        });

    /// <summary>
    /// One correction row in its table's TVP order (§8.6). DAM <c>spp</c>/<c>eblmp</c> stage
    /// <c>DeliveryInterval</c> 0 and <c>PointType</c> ''; RTM <c>spp</c> an interval 1..4 and a non-empty
    /// type; RTM <c>splmp</c> is SCED-keyed (its <c>DSTFlag</c> is the repeated-hour flag) and goes to
    /// <c>arm.ScedPriceCorrection</c> only. <c>PriceCorrectionAt</c> is NULL in the fall-back repeated hour.
    /// </summary>
    internal static object?[] BuildCorrectionRow(ErcotCorrectionEndpoint e, ErcotRowMap map, ErcotCell[] c, string what, out string key)
    {
        var correctionWall = ErcotValues.ParseApiDateTime(ErcotRowMap.Text(c, map["priceCorrectionTime"]), what);
        var correctionAt = ErcotTime.InstantOrNullInRepeatHour(correctionWall);
        var dst = ErcotRowMap.Bool(c, map["DSTFlag"], what);

        if (e.Shape == ErcotCorrectionShape.RtmSplmp)
        {
            var ts = ErcotValues.ParseApiDateTime(ErcotRowMap.Text(c, map["SCEDTimestamp"]), what);
            ErcotTime.Instant(ts, dst);
            var point = ErcotValues.Text(ErcotRowMap.Text(c, map["settlementPointName"]), 50, "SettlementPoint", what);
            var original = ErcotValues.ParsePrice(ErcotRowMap.Text(c, map["LMPOriginal"]), what);
            var corrected = ErcotValues.ParsePrice(ErcotRowMap.Text(c, map["LMPCorrected"]), what);
            key = $"{ErcotTime.Iso(ts)}|{dst}|{point}|{ErcotTime.Iso(correctionWall)}";
            return new object?[] { ts, dst, point, correctionWall, original, corrected, correctionAt };
        }

        var date = ErcotValues.ParseApiDate(ErcotRowMap.Text(c, map["deliveryDate"]), what);
        var hour = ErcotValues.ParseSmallInt(ErcotRowMap.Text(c, map["deliveryHour"]), 1, 24, $"{what} deliveryHour");
        ErcotTime.ValidateLabel(date, hour, dst, 3, what);

        int interval;
        string name, type;
        decimal orig, corr;
        switch (e.Shape)
        {
            case ErcotCorrectionShape.DamSpp:
                interval = 0;
                name = ErcotValues.Text(ErcotRowMap.Text(c, map["settlementPoint"]), 150, "PointName", what);
                type = string.Empty;
                orig = ErcotValues.ParsePrice(ErcotRowMap.Text(c, map["SPPOriginal"]), what);
                corr = ErcotValues.ParsePrice(ErcotRowMap.Text(c, map["SPPCorrected"]), what);
                break;
            case ErcotCorrectionShape.DamEblmp:
                interval = 0;
                name = ErcotValues.Text(ErcotRowMap.Text(c, map["electricalBus"]), 150, "PointName", what);
                type = string.Empty;
                orig = ErcotValues.ParsePrice(ErcotRowMap.Text(c, map["LMPOriginal"]), what);
                corr = ErcotValues.ParsePrice(ErcotRowMap.Text(c, map["LMPCorrected"]), what);
                break;
            case ErcotCorrectionShape.RtmSpp:
                interval = ErcotValues.ParseSmallInt(ErcotRowMap.Text(c, map["deliveryInterval"]), 1, 4, $"{what} deliveryInterval");
                name = ErcotValues.Text(ErcotRowMap.Text(c, map["settlementPointName"]), 150, "PointName", what);
                type = ErcotValues.Text(ErcotRowMap.Text(c, map["settlementPointType"]), 10, "PointType", what);
                orig = ErcotValues.ParsePrice(ErcotRowMap.Text(c, map["SPPOriginal"]), what);
                corr = ErcotValues.ParsePrice(ErcotRowMap.Text(c, map["SPPCorrected"]), what);
                break;
            default:
                throw new InvalidOperationException($"Unknown correction shape {e.Shape}.");
        }

        key = $"{date:yyyyMMdd}|{hour}|{interval}|{dst}|{name}|{type}|{ErcotTime.Iso(correctionWall)}";
        return new object?[] { e.Name, date, (byte)hour, (byte)interval, dst, name, type, correctionWall, orig, corr, correctionAt };
    }
}

/// <summary>Per-unit parse counters that become one warning each (§7.3: MW values rounded past 6 dp).</summary>
internal sealed class ErcotRowStats
{
    public int Rounded;
}
