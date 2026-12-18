using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace DataLoader.SoCalGas;

/// <summary>
/// One maintenance read range, validated BEFORE a request is built (design §4.2, P2): a bad <c>fromDate</c>
/// draws a 223 MB all-zero page and a reversed range a silent empty one, so neither may ever be sent.
/// </summary>
internal sealed record LedgerScope(DateTime From, DateTime To)
{
    public int Days => (To - From).Days + 1;

    /// <summary>The column dates F..L in order.</summary>
    public IEnumerable<DateTime> Dates => Enumerable.Range(0, Days).Select(i => From.AddDays(i));

    /// <summary>Refused in code: F or L missing, F &gt; L, or more than 122 days. Throws <see cref="SoCalGasUnitException"/>.</summary>
    public static LedgerScope Create(DateTime? from, DateTime? to)
    {
        if (from is null || to is null)
            throw new SoCalGasUnitException("maintenance: a ledger range needs both dates; refused without a request");
        var f = from.Value.Date;
        var l = to.Value.Date;
        if (f > l)
            throw new SoCalGasUnitException(
                $"maintenance: range {SoCalGasTime.Iso(f)}..{SoCalGasTime.Iso(l)} is reversed (the vendor would answer an empty page); refused without a request");
        if ((l - f).Days + 1 > SoCalGasDescriptors.MaxLedgerDays)
            throw new SoCalGasUnitException(
                $"maintenance: range {SoCalGasTime.Iso(f)}..{SoCalGasTime.Iso(l)} spans {(l - f).Days + 1} days, more than " +
                $"{SoCalGasDescriptors.MaxLedgerDays}; refused without a request");
        if (f.Year < 2000)
            throw new SoCalGasUnitException($"maintenance: {SoCalGasTime.Iso(f)} is before 2000; refused without a request");
        return new LedgerScope(f, l);
    }

    public override string ToString() => $"{SoCalGasTime.Iso(From)}..{SoCalGasTime.Iso(To)}";
}

/// <summary>One capacity cell (Kind <c>C</c>): per (FlowDate, PointNo), as published (reductions positive).</summary>
internal sealed record LedgerCapacity(
    DateTime FlowDate, byte PointNo, decimal FirmCapacity, decimal AvailableFirmCapacity, decimal? CapacityReduction, bool IsClamped)
{
    /// <summary>The TVP row, in <c>arm.LedgerCell_Type</c> order (sql/SoCalGas/002).</summary>
    public object?[] ToTvpRow() => new object?[]
    {
        "C", FlowDate, PointNo, string.Empty, FirmCapacity, AvailableFirmCapacity, CapacityReduction, null, null
    };
}

/// <summary>One maintenance event (Kind <c>E</c>): per (FlowDate, PointNo, EventId).</summary>
internal sealed record LedgerEvent(DateTime FlowDate, byte PointNo, string EventId, decimal Reduction, string? Description)
{
    /// <summary>The TVP row, in <c>arm.LedgerCell_Type</c> order (sql/SoCalGas/002).</summary>
    public object?[] ToTvpRow() => new object?[]
    {
        "E", FlowDate, PointNo, EventId, null, null, null, Reduction, Description
    };
}

/// <summary>One parsed ledger read, validated end to end (design §7.3).</summary>
internal sealed class LedgerRead
{
    public required LedgerScope Scope { get; init; }
    public required PacificStamp LastPublished { get; init; }
    public required IReadOnlyList<LedgerCapacity> Capacity { get; init; }
    public required IReadOnlyList<LedgerEvent> Events { get; init; }

    /// <summary>Cosmetic drift and clamp notices: warned once per run, never a failure.</summary>
    public required IReadOnlyList<(string Key, string Message)> Warnings { get; init; }

    public IEnumerable<object?[]> TvpRows => Capacity.Select(c => c.ToTvpRow()).Concat(Events.Select(e => e.ToTvpRow()));

    public int RowCount => Capacity.Count + Events.Count;
}

/// <summary>
/// The maintenance ledger (decoded by its own charset, ISO-8859-4): the table gives the 27 point rows, the
/// available capacity and the displayed reduction per cell; the embedded <c>maintData</c> script gives firm
/// capacity and the per-event reductions, descriptions and ids (design §7.3, API §2.5–§2.6).
///
/// <list type="bullet">
///   <item><b>Year:</b> column i is <c>F + i</c>; its header must equal <c>(F + i).ToString("MMM dd")</c>. No year is
///     ever appended to a string, so Feb 29 and year ends cannot break it.</item>
///   <item><b>Invariants</b> per non-header cell: <c>Available = max(0, firm − Σ)</c>, displayed reduction = Σ,
///     comment = Σ, every event id numeric. A cell with Σ &gt; firm and Available 0 is the vendor's CLAMP: valid
///     data, stored as published (<c>IsClamped</c> is computed in SQL); warned on a point other than 26/27.</item>
///   <item><b>Arrays:</b> every <c>reductions</c>/<c>descr</c>/<c>event</c> array ends with one <c>0</c>/<c>''</c>/<c>''</c>
///     sentinel, and a cell WITHOUT events also carries one all-empty placeholder entry before it (<c>[0, 0]</c>,
///     verified on the saved pages); all-empty entries are skipped, every other entry is an event.</item>
///   <item><b>Header points</b> (1, 25): blank in the table, must stay blank (a value is a warning); not stored.</item>
///   <item>Any other mismatch, a missing row or block, a wrong sentinel, an event id on two points, a repeated
///     (FlowDate, PointNo, EventId), or every capacity in the read being 0 (the garbage shape) fails the unit.</item>
/// </list>
/// </summary>
internal static class LedgerParser
{
    private const RegexOptions Opts = RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static readonly Regex LastPublishedText = new(@"Last\s+Published\s+Date:\s*([^<]*)<", Opts);
    private static readonly Regex Table = new(@"<table\b[^>]*\bclass\s*=\s*""[^""]*\bledger_table\b[^""]*""[^>]*>", Opts);
    private static readonly Regex TableEnd = new(@"</table\s*>", Opts);
    private static readonly Regex FirstRow = new(@"<tr\b[^>]*>(.*?)</tr\s*>", Opts);
    private static readonly Regex HeaderCell = new(@"<th\b[^>]*>(.*?)</th\s*>", Opts);
    private static readonly Regex PointRow = new(@"<tr\b[^>]*\bid\s*=\s*""maintStyle(\d+)""[^>]*>(.*?)</tr\s*>", Opts);
    private static readonly Regex LabelCell = new(@"<td\b[^>]*\bclass\s*=\s*""ledger_data""[^>]*>(.*?)</td\s*>", Opts);
    private static readonly Regex DataCell = new(@"<td\b([^>]*\bid\s*=\s*""mi-data-cell""[^>]*)>(.*?)</td\s*>", Opts);
    private static readonly Regex Panel = new(@"showReductionDetailsPanel\(\s*this\s*,\s*'(\d+)'\s*,\s*'([^']*)'\s*,\s*'([YN])'\s*\)", Opts);
    private static readonly Regex Comment = new(@"<!--(.*?)-->", Opts);
    private static readonly Regex Available = new(@"<div\b[^>]*\bclass\s*=\s*""mi-available-cap-value""[^>]*>(.*?)</div\s*>", Opts);
    private static readonly Regex Reduction = new(@"<div\b[^>]*\bclass\s*=\s*""mi-reduction-value""[^>]*>(.*?)</div\s*>", Opts);
    private static readonly Regex Integer = new(@"^\d{1,3}(,\d{3})*$|^\d+$", RegexOptions.CultureInvariant);
    private static readonly Regex Paren = new(@"^\((.*)\)$", RegexOptions.CultureInvariant);
    private static readonly Regex EventIdShape = new(@"^\d+$", RegexOptions.CultureInvariant);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);

    /// <summary>The column header of a date: invariant <c>MMM dd</c> (<c>Dec 01</c>, <c>Feb 29</c>).</summary>
    public static string DayLabel(DateTime date) => date.ToString("MMM dd", Inv);

    /// <summary>Only the <c>Last Published Date</c> stamp (the probe's R1 token). Never throws.</summary>
    public static PacificStamp ReadLastPublished(string html)
    {
        var m = LastPublishedText.Match(html);
        return m.Success
            ? SoCalGasTime.ParsePct(DailyOpsParser.Clean(m.Groups[1].Value), "Last Published Date")
            : PacificStamp.Missing("Last Published Date");
    }

    /// <summary>Parses and validates a ledger page for <paramref name="scope"/>. Throws <see cref="SoCalGasFormatException"/>.</summary>
    public static LedgerRead Parse(string html, LedgerScope scope)
    {
        var warnings = new List<(string, string)>();
        var stamp = ReadLastPublished(html);
        if (stamp.Warning is { } sw)
            warnings.Add(($"maint:stamp:{sw}", sw));

        // 1. The table and its day columns (year derived from F, never from the text).
        var start = Table.Match(html);
        if (!start.Success)
            throw new SoCalGasFormatException("the ledger table (table.ledger_table) is missing (layout change or an edge error page)");
        var end = TableEnd.Match(html, start.Index);
        var table = end.Success ? html[start.Index..end.Index] : html[start.Index..];

        var head = FirstRow.Match(table);
        var headers = head.Success
            ? HeaderCell.Matches(head.Groups[1].Value).Select(m => DailyOpsParser.Clean(m.Groups[1].Value)).ToList()
            : new List<string>();
        var dayHeaders = headers.Where(h => h.Length > 0).ToList();
        if (dayHeaders.Count == 0)
            throw new SoCalGasFormatException("the ledger has no date columns (a reversed or empty range; it cannot happen given the range guard)");

        var dates = scope.Dates.ToList();
        var labels = dates.Select(DayLabel).ToList();
        if (!dayHeaders.SequenceEqual(labels, StringComparer.Ordinal))
            throw new SoCalGasFormatException(
                $"the ledger's {dayHeaders.Count} date column(s) '{SoCalGasHttp.Quote(string.Join(",", dayHeaders.Take(5)))}…' are not " +
                $"{scope} ({labels.Count} columns from '{labels[0]}'): the range was ignored, or drift");

        // 2. The 27 point rows, in seed order, with one cell per day.
        var rows = PointRow.Matches(table);
        var points = SoCalGasDescriptors.Points;
        if (rows.Count != points.Count)
            throw new SoCalGasFormatException($"the ledger has {rows.Count} point row(s), not {points.Count} (layout change)");

        var tableCells = new Dictionary<(int Point, int Day), (string? Available, string? Reduction, string? Comment)>();
        for (var r = 0; r < rows.Count; r++)
        {
            var seed = points[r];
            var rowNo = int.Parse(rows[r].Groups[1].Value, Inv);
            if (rowNo != seed.PointNo)
                throw new SoCalGasFormatException($"ledger row {r + 1} is maintStyle{rowNo}, expected maintStyle{seed.PointNo} (layout change)");

            var body = rows[r].Groups[2].Value;
            var labelMatch = LabelCell.Match(body);
            var label = labelMatch.Success ? Spaces.Replace(DailyOpsParser.Clean(labelMatch.Groups[1].Value).Replace(' ', ' '), " ").Trim() : string.Empty;
            if (!string.Equals(label, seed.Label, StringComparison.Ordinal))
                warnings.Add(($"maint:label:{seed.PointNo}:{label}", $"point {seed.PointNo}: label drift '{label}' (seed '{seed.Label}'); the seed name is kept"));

            var cells = DataCell.Matches(body);
            if (cells.Count != dates.Count)
                throw new SoCalGasFormatException($"point {seed.PointNo} has {cells.Count} cell(s) for {dates.Count} day(s) (layout change)");

            for (var d = 0; d < cells.Count; d++)
            {
                var attrs = cells[d].Groups[1].Value;
                var panel = Panel.Match(attrs);
                if (!panel.Success)
                    throw new SoCalGasFormatException($"point {seed.PointNo} day {labels[d]}: no showReductionDetailsPanel arguments (layout change)");
                if (int.Parse(panel.Groups[1].Value, Inv) != seed.PointNo)
                    throw new SoCalGasFormatException($"point {seed.PointNo} day {labels[d]}: the cell names point {panel.Groups[1].Value}");
                if (!string.Equals(panel.Groups[2].Value, labels[d], StringComparison.Ordinal))
                    throw new SoCalGasFormatException(
                        $"point {seed.PointNo} cell {d + 1} is dated '{SoCalGasHttp.Quote(panel.Groups[2].Value)}', expected '{labels[d]}'");
                if ((panel.Groups[3].Value == "Y") != seed.IsHeader)
                    throw new SoCalGasFormatException(
                        $"point {seed.PointNo}: header flag '{panel.Groups[3].Value}' differs from the seed (IsHeader={seed.IsHeader})");

                var inner = cells[d].Groups[2].Value;
                var available = Inner(Available.Match(inner));
                var reduction = Inner(Reduction.Match(inner));
                var comment = Comment.Match(inner) is { Success: true } c ? DailyOpsParser.Clean(c.Groups[1].Value) : null;
                tableCells[(seed.PointNo, d)] = (Empty(available), Empty(reduction), Empty(comment));
            }
        }

        // 3. maintData: firm capacity and the events, one block per point.
        var blocks = MaintDataParser.ParseBlocks(html);
        foreach (var p in points)
            if (!blocks.ContainsKey(p.PointNo))
                throw new SoCalGasFormatException($"maintData has no block for point {p.PointNo} (layout change or truncation)");
        var extraPoints = blocks.Keys.Where(k => points.All(p => p.PointNo != k)).ToList();
        if (extraPoints.Count > 0)
            throw new SoCalGasFormatException($"maintData holds unknown point(s) {string.Join(", ", extraPoints)} (layout change)");

        var capacity = new List<LedgerCapacity>(dates.Count * (points.Count - 2));
        var events = new List<LedgerEvent>();
        var eventPoint = new Dictionary<string, byte>(StringComparer.Ordinal);
        var anyNonZero = false;

        foreach (var p in points)
        {
            var block = blocks[p.PointNo];
            var dayKeys = block.Keys.Where(k => k is not ("head" or "subhead")).ToList();
            var unexpected = dayKeys.Where(k => !labels.Contains(k, StringComparer.Ordinal)).ToList();
            if (unexpected.Count > 0)
                throw new SoCalGasFormatException(
                    $"maintData point {p.PointNo} holds day(s) outside the range: {SoCalGasHttp.Quote(string.Join(", ", unexpected.Take(5)))}");

            for (var d = 0; d < dates.Count; d++)
            {
                var date = dates[d];
                var what = $"point {p.PointNo} {SoCalGasTime.Iso(date)}";
                if (block[labels[d]] is not JsObject day)
                    throw new SoCalGasFormatException($"maintData has no '{labels[d]}' entry for point {p.PointNo} (truncation)");

                if (day["flowDate"] is not string flowDate || !string.Equals(flowDate, labels[d], StringComparison.Ordinal))
                    throw new SoCalGasFormatException($"{what}: maintData flowDate is not '{labels[d]}'");

                var firm = ParseScriptNumber(day["firmCapacity"], what, "firmCapacity");
                var reductions = ScriptArray(day["reductions"], what, "reductions");
                var descr = ScriptArray(day["descr"], what, "descr");
                var ids = ScriptArray(day["event"], what, "event");

                if (reductions.Count == 0 || reductions.Count != descr.Count || reductions.Count != ids.Count)
                    throw new SoCalGasFormatException(
                        $"{what}: reductions/descr/event have {reductions.Count}/{descr.Count}/{ids.Count} element(s); they must be equal " +
                        "and end with the sentinel");

                var last = reductions.Count - 1;
                if (ParseScriptNumber(reductions[last], what, "reductions sentinel") != 0m ||
                    descr[last] is not "" || ids[last] is not "")
                    throw new SoCalGasFormatException($"{what}: the arrays do not end with the 0/''/'' sentinel (truncation or drift)");

                // Before the sentinel: the events, plus, on a cell without events, ONE all-empty (0, '', '')
                // placeholder entry (a no-event cell publishes [0, 0] / ['', ''] / ['', '']). Placeholder entries
                // are skipped; any other entry is an event and must carry a numeric id.
                var entries = Enumerable.Range(0, last)
                    .Where(i => !(ParseScriptNumber(reductions[i], what, $"reductions[{i}]") == 0m && descr[i] is "" && ids[i] is ""))
                    .ToList();

                var (availText, reductionText, commentText) = tableCells[(p.PointNo, d)];

                if (p.IsHeader)
                {
                    if (availText is not null || reductionText is not null)
                        warnings.Add(($"maint:header-value:{p.PointNo}", $"header point {p.PointNo} shows a value in the table; it stays unstored"));
                    if (entries.Count > 0)
                        warnings.Add(($"maint:header-event:{p.PointNo}", $"header point {p.PointNo} carries {entries.Count} event(s) in maintData; not stored"));
                    continue;
                }

                if (entries.Count > SoCalGasDescriptors.MaxEventsPerCell)
                    throw new SoCalGasFormatException($"{what}: {entries.Count} events, more than {SoCalGasDescriptors.MaxEventsPerCell}");

                var sum = 0m;
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var i in entries)
                {
                    var reductionValue = ParseScriptNumber(reductions[i], what, $"reductions[{i}]");
                    if (ids[i] is not string id || id.Length == 0 || !EventIdShape.IsMatch(id))
                        throw new SoCalGasFormatException($"{what}: event id '{SoCalGasHttp.Quote(ids[i] as string)}' is not a non-empty number");
                    if (id.Length > SoCalGasDescriptors.EventIdMaxLength)
                        throw new SoCalGasFormatException($"{what}: event id '{id}' is longer than {SoCalGasDescriptors.EventIdMaxLength}");
                    if (!seenIds.Add(id))
                        throw new SoCalGasFormatException($"{what}: event {id} appears twice (never observed, API §2.9)");
                    if (eventPoint.TryGetValue(id, out var other) && other != p.PointNo)
                        throw new SoCalGasFormatException($"event {id} appears on points {other} and {p.PointNo} (never observed, API §2.9)");
                    eventPoint[id] = p.PointNo;

                    if (descr[i] is not string text)
                        throw new SoCalGasFormatException($"{what}: descr[{i}] is not a string");
                    if (text.Length > SoCalGasDescriptors.DescriptionMaxLength)
                        throw new SoCalGasFormatException(
                            $"{what}: event {id}'s description is {text.Length} characters, more than NVARCHAR({SoCalGasDescriptors.DescriptionMaxLength}); " +
                            "widen the column before this page can load");

                    sum += reductionValue;
                    events.Add(new LedgerEvent(date, p.PointNo, id, reductionValue, text.Length == 0 ? null : text));
                }

                if (availText is null)
                    throw new SoCalGasFormatException($"{what}: the table shows no available capacity (layout change)");
                var available = ParseTableInteger(availText, what, "available capacity");
                decimal? displayed = reductionText is null ? null : ParseTableInteger(StripParens(reductionText), what, "displayed reduction");
                decimal? commented = commentText is null ? null : ParseTableInteger(commentText, what, "reduction comment");

                var expectedAvailable = Math.Max(0m, firm - sum);
                if (available != expectedAvailable)
                    throw new SoCalGasFormatException(
                        $"{what}: Available {available} <> max(0, firm {firm} - reductions {sum}) = {expectedAvailable} (invariant, API §2.6)");
                if ((displayed ?? 0m) != sum)
                    throw new SoCalGasFormatException($"{what}: displayed reduction {displayed?.ToString(Inv) ?? "(blank)"} <> sum of events {sum}");
                if ((commented ?? 0m) != sum)
                    throw new SoCalGasFormatException($"{what}: the reduction comment {commented?.ToString(Inv) ?? "(blank)"} <> sum of events {sum}");

                var clamped = sum > firm;
                if (clamped && !SoCalGasDescriptors.ClampExpectedPoints.Contains(p.PointNo))
                    warnings.Add(($"maint:clamp:{p.PointNo}",
                        $"point {p.PointNo} ({p.Label}): reductions exceed firm capacity and Available is clamped at 0 " +
                        "(valid data; usual on the storage points 26/27, also seen on point 13 in 03/2024); stored as published with IsClamped = 1"));

                if (firm != 0m || available != 0m) anyNonZero = true;
                capacity.Add(new LedgerCapacity(date, p.PointNo, firm, available, sum > 0m ? sum : null, clamped));
            }
        }

        if (!anyNonZero)
            throw new SoCalGasFormatException(
                "every firm and available capacity in the read is 0: the garbage shape of an ignored range (API §2.2); nothing applied");

        return new LedgerRead { Scope = scope, LastPublished = stamp, Capacity = capacity, Events = events, Warnings = warnings };
    }

    private static string? Inner(Match m) => m.Success ? DailyOpsParser.Clean(m.Groups[1].Value) : null;

    private static string? Empty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string StripParens(string text) => Paren.Match(text) is { Success: true } m ? m.Groups[1].Value.Trim() : text;

    private static decimal ParseTableInteger(string text, string what, string field)
    {
        var t = WebUtility.HtmlDecode(text).Trim();
        if (!Integer.IsMatch(t))
            throw new SoCalGasFormatException($"{what}: {field} '{SoCalGasHttp.Quote(t)}' is not an unsigned integer (layout change)");
        return decimal.Parse(t.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.None, Inv);
    }

    private static List<object> ScriptArray(object? value, string what, string field) =>
        value as List<object> ?? throw new SoCalGasFormatException($"{what}: maintData '{field}' is missing or not an array");

    /// <summary>A script number: a number token or a quoted integer string (<c>firmCapacity:'65376'</c>); ≤ 3 decimals.</summary>
    private static decimal ParseScriptNumber(object? value, string what, string field)
    {
        var raw = value switch
        {
            JsNumber n => n.Raw,
            string s => s.Trim(),
            _ => throw new SoCalGasFormatException($"{what}: maintData '{field}' is missing or not a number")
        };

        if (!decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, Inv, out var d) ||
            d.Scale > SoCalGasDescriptors.ValueScale)
            throw new SoCalGasFormatException($"{what}: maintData '{field}' value '{SoCalGasHttp.Quote(raw)}' is not a number with ≤ 3 decimals");
        if (d < 0m)
            throw new SoCalGasFormatException($"{what}: maintData '{field}' value {raw} is negative (reductions are published positive)");
        return d;
    }
}
