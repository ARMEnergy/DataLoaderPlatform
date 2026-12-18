using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DataLoader.SoCalGas;

/// <summary>What a 200 Daily Operations body is (design §4.1): every outcome is HTTP 200, the body decides.</summary>
internal enum DailyOpsPageKind
{
    /// <summary><c>table#ledger_table</c> present.</summary>
    Data,

    /// <summary><c>[msg:6006]</c>: no data for this date (not yet published).</summary>
    NotPublished,

    /// <summary><c>[msg:24526]</c>: before the archive floor; the floor date is in the text.</summary>
    BeforeFloor,

    /// <summary><c>[msg:6007]</c>: malformed request (a bug: dates are formatted by code).</summary>
    Malformed,

    /// <summary>No table and no known message: a layout change or an edge error page.</summary>
    Unknown
}

/// <summary>The classification of one body, with the floor date of a msg:24526 page.</summary>
internal sealed record DailyOpsClassification(DailyOpsPageKind Kind, DateTime? FloorDate, string? Message);

/// <summary>One value cell: <c>(RowId, ColumnRole)</c> of page E, its column date, <c>realValue</c> and display text.</summary>
internal sealed record DailyOpsCell(string RowId, string Role, int RoleIndex, DateTime ColumnDate, decimal? Value, string? DisplayText)
{
    /// <summary>The TVP row, in <c>arm.DailyOpsValue_Type</c> order (sql/SoCalGas/002).</summary>
    public object?[] ToTvpRow(DateTime estimateDate) => new object?[]
    {
        estimateDate, RowId, Role, ColumnDate, Value, DisplayText
    };
}

/// <summary>One parsed Daily Operations page, validated end to end (design §7.3).</summary>
internal sealed class DailyOpsPage
{
    public required DateTime EstimateDate { get; init; }
    public required PacificStamp LastUpdated { get; init; }
    public required IReadOnlyList<DailyOpsCell> Cells { get; init; }

    /// <summary>SHA-256 over every cell's (RowId, ColumnRole, Value or NULL), seed order then role; labels and display text excluded.</summary>
    public required byte[] ContentHash { get; init; }

    /// <summary>Cosmetic drift (labels, sections, group attributes, header labels): warned once per run, never a failure.</summary>
    public required IReadOnlyList<(string Key, string Message)> Warnings { get; init; }

    /// <summary>Vendor rows the seed does not know: stored, not mapped to Mako until the seed names them.</summary>
    public required IReadOnlyList<string> UnknownRowIds { get; init; }
}

/// <summary>
/// HTML → 140 cells, from the machine attributes (<c>td@id</c>, <c>groupType</c>, <c>realValue</c>), never
/// from display text (design §7.3, API §1.4). Everything is validated BEFORE anything is staged:
/// <list type="bullet">
///   <item><c>hiddenEstimateDate</c> must equal the requested E (a mismatch is a clamp or drift);</item>
///   <item>the header must be exactly five value columns dated E−1..E+3;</item>
///   <item>each data row exactly one label cell and five value cells, roles in page order, <c>CellId = RowId_role</c>;</item>
///   <item>every seed row present; an unknown extra row is stored with a warning;</item>
///   <item>every <c>realValue</c> empty or an invariant number with ≤ 3 decimals.</item>
/// </list>
/// A label, section or group-attribute drift on a known row is cosmetic: stored as published, warned, never
/// a failure (a failed live read loses a version forever, S2).
/// </summary>
internal static class DailyOpsParser
{
    private const RegexOptions Opts = RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static readonly Regex LedgerTable = new(@"<table\b[^>]*\bid\s*=\s*""ledger_table""[^>]*>", Opts);
    private static readonly Regex TableEnd = new(@"</table\s*>", Opts);
    private static readonly Regex MsgCode = new(@"\[msg:(\d+)\]", Opts);
    private static readonly Regex FloorText = new(@"earlier\s+than\s+(\d{2}/\d{2}/\d{4})", Opts);
    private static readonly Regex HiddenEstimate = new(@"<input\b[^>]*\bname\s*=\s*""hiddenEstimateDate""[^>]*>", Opts);
    private static readonly Regex LastUpdatedText = new(@"Last\s+updated:\s*([^<]*)<", Opts);
    private static readonly Regex Row = new(@"<tr\b([^>]*)>(.*?)</tr\s*>", Opts);
    private static readonly Regex HeaderCell = new(@"<th\b[^>]*>(.*?)</th\s*>", Opts);
    private static readonly Regex DataCell = new(@"<td\b([^>]*)>(.*?)</td\s*>", Opts);
    private static readonly Regex Attribute = new(@"([A-Za-z_][\w\-]*)\s*=\s*""([^""]*)""", Opts);
    private static readonly Regex Break = new(@"<br\s*/?>", Opts);
    private static readonly Regex Tag = new(@"<[^>]+>", Opts);
    private static readonly Regex Number = new(@"^-?\d{1,16}(\.\d+)?$", RegexOptions.CultureInvariant);

    private static readonly char[] TrimChars = { ' ', '\t', '\r', '\n', ' ' };

    /// <summary>The <c>NULL</c> marker in the content hash (values are numbers, so it cannot collide).</summary>
    private const string NullMarker = "NULL";

    /// <summary>Classifies a 200 body (design §4.1).</summary>
    public static DailyOpsClassification Classify(string html)
    {
        if (LedgerTable.IsMatch(html))
            return new DailyOpsClassification(DailyOpsPageKind.Data, null, null);

        var msg = MsgCode.Match(html);
        if (!msg.Success)
            return new DailyOpsClassification(DailyOpsPageKind.Unknown, null, null);

        var message = MessageAround(html, msg.Index);
        switch (msg.Groups[1].Value)
        {
            case "6006":
                return new DailyOpsClassification(DailyOpsPageKind.NotPublished, null, message);

            case "24526":
                var floor = FloorText.Match(html);
                DateTime? floorDate = floor.Success &&
                                      DateTime.TryParseExact(floor.Groups[1].Value, "MM/dd/yyyy", Inv, DateTimeStyles.None, out var d)
                    ? d
                    : null;
                return new DailyOpsClassification(DailyOpsPageKind.BeforeFloor, floorDate, message);

            case "6007":
                return new DailyOpsClassification(DailyOpsPageKind.Malformed, null, message);

            default:
                return new DailyOpsClassification(DailyOpsPageKind.Unknown, null, message);
        }
    }

    /// <summary>Parses and validates a data page for gas day <paramref name="expectedDate"/>. Throws <see cref="SoCalGasFormatException"/>.</summary>
    public static DailyOpsPage Parse(string html, DateTime expectedDate)
    {
        var e = expectedDate.Date;
        var warnings = new List<(string, string)>();

        // 1. hiddenEstimateDate is authoritative (API §1.3).
        var hidden = HiddenEstimate.Match(html);
        if (!hidden.Success)
            throw new SoCalGasFormatException("the page has no hiddenEstimateDate input (layout change)");
        var hiddenValue = Attributes(hidden.Value).GetValueOrDefault("value") ?? string.Empty;
        if (!DateTime.TryParseExact(hiddenValue.Trim(), "MM/dd/yyyy", Inv, DateTimeStyles.None, out var pageDate))
            throw new SoCalGasFormatException($"hiddenEstimateDate '{SoCalGasHttp.Quote(hiddenValue)}' is not MM/dd/yyyy");
        if (pageDate != e)
            throw new SoCalGasFormatException(
                $"hiddenEstimateDate is {SoCalGasTime.Iso(pageDate)} but {SoCalGasTime.Iso(e)} was requested: a clamp or drift. " +
                "Nothing applied; not retried in this run");

        // 2. The stamp never fails the unit (§3.1).
        var stampMatch = LastUpdatedText.Match(html);
        var stamp = stampMatch.Success
            ? SoCalGasTime.ParsePct(Clean(stampMatch.Groups[1].Value), "Last updated")
            : PacificStamp.Missing("Last updated");
        if (stamp.Warning is { } sw)
            warnings.Add(($"ops:stamp:{sw}", sw));

        // 3. The table.
        var start = LedgerTable.Match(html);
        if (!start.Success)
            throw new SoCalGasFormatException("table#ledger_table not found");
        var end = TableEnd.Match(html, start.Index);
        var table = end.Success ? html[start.Index..end.Index] : html[start.Index..];

        var roles = SoCalGasDescriptors.Roles;
        var cells = new List<DailyOpsCell>(SoCalGasDescriptors.SeedCellCount);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unknown = new List<string>();
        var headerSeen = false;
        string? section = null;

        foreach (Match tr in Row.Matches(table))
        {
            var rowClass = (Attributes(tr.Groups[1].Value).GetValueOrDefault("class") ?? string.Empty).Trim();
            var body = tr.Groups[2].Value;

            if (rowClass.Equals("header_row", StringComparison.OrdinalIgnoreCase))
            {
                if (headerSeen)
                    throw new SoCalGasFormatException("the table has two header rows (layout change)");
                headerSeen = true;
                ValidateHeader(body, e, warnings);
                continue;
            }

            if (rowClass.Equals("group_row", StringComparison.OrdinalIgnoreCase))
            {
                var th = HeaderCell.Match(body);
                section = th.Success ? Clean(th.Groups[1].Value) : string.Empty;
                continue;
            }

            var isDataRow = rowClass.Equals("even_row", StringComparison.OrdinalIgnoreCase) ||
                            rowClass.Equals("total_row", StringComparison.OrdinalIgnoreCase);
            if (!isDataRow)
            {
                // The constant footer (one colspan cell, no attributes). A row carrying value attributes under
                // an unknown class is a layout change.
                if (body.Contains("realValue", StringComparison.OrdinalIgnoreCase))
                    throw new SoCalGasFormatException($"a row with class '{SoCalGasHttp.Quote(rowClass)}' carries value cells (layout change)");
                continue;
            }

            if (!headerSeen)
                throw new SoCalGasFormatException("a data row precedes the header row (layout change)");

            var tds = DataCell.Matches(body);
            if (tds.Count != 1 + roles.Count)
                throw new SoCalGasFormatException(
                    $"a data row has {tds.Count - 1} value cell(s), not {roles.Count} (a 6th value column or a missing one: layout change)");

            var labelAttrs = Attributes(tds[0].Groups[1].Value);
            var rowId = (labelAttrs.GetValueOrDefault("id") ?? string.Empty).Trim();
            if (rowId.Length == 0)
                throw new SoCalGasFormatException("a data row's label cell has no id (layout change)");
            if (rowId.Length > SoCalGasDescriptors.RowIdMaxLength)
                throw new SoCalGasFormatException($"RowId '{SoCalGasHttp.Quote(rowId)}' is longer than {SoCalGasDescriptors.RowIdMaxLength}");
            if (!seen.Add(rowId))
                throw new SoCalGasFormatException($"RowId '{rowId}' appears twice on the page");

            var label = Clean(tds[0].Groups[2].Value);
            string? groupAttr = null;

            for (var i = 0; i < roles.Count; i++)
            {
                var role = roles[i];
                var attrs = Attributes(tds[i + 1].Groups[1].Value);
                var cellRole = attrs.GetValueOrDefault("groupType");
                if (!string.Equals(cellRole, role.Role, StringComparison.Ordinal))
                    throw new SoCalGasFormatException(
                        $"row {rowId} value cell {i + 1} has groupType '{SoCalGasHttp.Quote(cellRole)}', expected '{role.Role}' (layout change)");

                var cellId = attrs.GetValueOrDefault("id");
                if (!string.Equals(cellId, $"{rowId}_{role.Role}", StringComparison.Ordinal))
                    throw new SoCalGasFormatException(
                        $"row {rowId} value cell {i + 1} has id '{SoCalGasHttp.Quote(cellId)}', expected '{rowId}_{role.Role}'");

                groupAttr ??= attrs.GetValueOrDefault("group");

                var value = ParseValue(attrs.GetValueOrDefault("realValue"), rowId, role.Role);
                var display = Clean(tds[i + 1].Groups[2].Value);
                if (display.Length > SoCalGasDescriptors.DisplayTextMaxLength)
                    throw new SoCalGasFormatException(
                        $"row {rowId} {role.Role}: display text '{SoCalGasHttp.Quote(display)}' is longer than {SoCalGasDescriptors.DisplayTextMaxLength}");

                cells.Add(new DailyOpsCell(rowId, role.Role, i, e.AddDays(role.DayOffset), value, display.Length == 0 ? null : display));
            }

            var seed = SoCalGasDescriptors.FindRow(rowId);
            if (seed is null)
            {
                unknown.Add(rowId);
                continue;
            }

            if (!string.Equals(label, seed.Label, StringComparison.Ordinal))
                warnings.Add(($"ops:label:{rowId}:{label}", $"row {rowId}: label drift '{label}' (seed '{seed.Label}'); stored as published"));
            if (!string.Equals(section ?? string.Empty, seed.Section, StringComparison.Ordinal))
                warnings.Add(($"ops:section:{rowId}:{section}", $"row {rowId}: section drift '{section}' (seed '{seed.Section}')"));
            if (groupAttr is not null && !string.Equals(groupAttr, seed.GroupAttr, StringComparison.Ordinal))
                warnings.Add(($"ops:group:{rowId}:{groupAttr}", $"row {rowId}: group attribute drift '{groupAttr}' (seed '{seed.GroupAttr}')"));
        }

        if (!headerSeen)
            throw new SoCalGasFormatException("the table has no header row (layout change)");

        var missing = SoCalGasDescriptors.Rows.Where(r => !seen.Contains(r.RowId)).Select(r => r.RowId).ToList();
        if (missing.Count > 0)
            throw new SoCalGasFormatException($"seed row(s) missing from the page: {string.Join(", ", missing)} (layout change)");

        // Every seed cell outside the 14 structural blanks must carry a value (126 on every saved page). A blank,
        // or an all-blank page, stored as the latest version would delete those cells' Mako source-1 rows.
        var blank = cells
            .Where(c => c.Value is null && SoCalGasDescriptors.FindRow(c.RowId) is not null &&
                        !SoCalGasDescriptors.StructuralBlankCells.Contains((c.RowId, c.Role)))
            .Select(c => $"{c.RowId}_{c.Role}")
            .ToList();
        if (blank.Count > 0)
            throw new SoCalGasFormatException(
                $"{blank.Count} of the {SoCalGasDescriptors.PublishedSeedCellCount} always-published seed cells are blank " +
                $"({string.Join(", ", blank.Take(8))}{(blank.Count > 8 ? ", ..." : string.Empty)}): a partial or empty page. Not stored, " +
                "because as the latest version it would delete those cells from Mako source 1; the next poll re-reads it");

        return new DailyOpsPage
        {
            EstimateDate = e,
            LastUpdated = stamp,
            Cells = cells,
            ContentHash = ContentHash(cells),
            Warnings = warnings,
            UnknownRowIds = unknown
        };
    }

    /// <summary>
    /// SHA-256 over (RowId, ColumnRole, Value or NULL) for every cell, ordered by seed <c>SortOrder</c> then
    /// role (unknown rows last, by <c>RowId</c>), joined with U+001F (design §7.3). Labels and display text
    /// are NOT hashed: a version is a change of values.
    /// </summary>
    public static byte[] ContentHash(IEnumerable<DailyOpsCell> cells)
    {
        var ordered = cells
            .OrderBy(c => SoCalGasDescriptors.FindRow(c.RowId) is { } s ? s.SortOrder : int.MaxValue)
            .ThenBy(c => c.RowId, StringComparer.Ordinal)
            .ThenBy(c => c.RoleIndex);

        var parts = new List<string>();
        foreach (var c in ordered)
        {
            parts.Add(c.RowId);
            parts.Add(c.Role);
            parts.Add(c.Value is { } v ? Canonical(v) : NullMarker);
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001F', parts)));
    }

    /// <summary>An invariant, scale-free rendering of a value (0 never prints as -0).</summary>
    public static string Canonical(decimal value) => value == 0m ? "0" : value.ToString("0.###", Inv);

    private static void ValidateHeader(string body, DateTime e, List<(string, string)> warnings)
    {
        var ths = HeaderCell.Matches(body);
        var roles = SoCalGasDescriptors.Roles;
        if (ths.Count != 1 + roles.Count)
            throw new SoCalGasFormatException(
                $"the header has {ths.Count - 1} value column(s), not {roles.Count} (layout change)");

        for (var i = 0; i < roles.Count; i++)
        {
            var parts = Break.Split(ths[i + 1].Groups[1].Value);
            var label = parts.Length > 0 ? Clean(parts[0]) : string.Empty;
            var dateText = parts.Length > 1 ? Clean(parts[1]) : string.Empty;
            var expected = e.AddDays(roles[i].DayOffset);

            if (!DateTime.TryParseExact(dateText, "MM/dd/yyyy", Inv, DateTimeStyles.None, out var date) || date != expected)
                throw new SoCalGasFormatException(
                    $"header column {i + 1} is dated '{SoCalGasHttp.Quote(dateText)}', expected {expected:MM/dd/yyyy} (E{roles[i].DayOffset:+0;-0;+0})");

            if (!string.Equals(label, roles[i].HeaderLabel, StringComparison.Ordinal))
                warnings.Add(($"ops:header:{i}:{label}", $"header column {i + 1} label drift '{label}' (expected '{roles[i].HeaderLabel}')"));
        }
    }

    private static decimal? ParseValue(string? raw, string rowId, string role)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (text.Length == 0) return null;

        if (!Number.IsMatch(text))
            throw new SoCalGasFormatException($"row {rowId} {role}: realValue '{SoCalGasHttp.Quote(text)}' is not a number (layout change)");

        var dot = text.IndexOf('.');
        if (dot >= 0 && text.Length - dot - 1 > SoCalGasDescriptors.ValueScale)
            throw new SoCalGasFormatException(
                $"row {rowId} {role}: realValue '{text}' has more than {SoCalGasDescriptors.ValueScale} decimals (DECIMAL(19,3))");

        return decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, Inv);
    }

    /// <summary>The attributes of a tag (names case-insensitive, values HTML-decoded, first occurrence wins).</summary>
    internal static Dictionary<string, string> Attributes(string tag)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Attribute.Matches(tag))
            map.TryAdd(m.Groups[1].Value, WebUtility.HtmlDecode(m.Groups[2].Value));
        return map;
    }

    /// <summary>Inner HTML → text: tags removed, entities decoded, whitespace and NBSP trimmed at both ends.</summary>
    internal static string Clean(string inner) => WebUtility.HtmlDecode(Tag.Replace(inner, string.Empty)).Trim(TrimChars);

    private static string MessageAround(string html, int index)
    {
        var from = html.LastIndexOf('>', index);
        var to = html.IndexOf('<', index);
        var text = from >= 0 && to > from ? html[(from + 1)..to] : html.Substring(index, Math.Min(80, html.Length - index));
        return SoCalGasHttp.Quote(WebUtility.HtmlDecode(text).Trim(TrimChars));
    }
}
