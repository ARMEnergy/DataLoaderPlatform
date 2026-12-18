using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DataLoader.Core.Dispatcher;
using DataLoader.Core.Time;

namespace DataLoader.PGE;

/// <summary>
/// The loader's clock arithmetic (design §3): Central decides keys and hour gates (the slot clock); the Pacific
/// date of the run start (T, via Core's <see cref="UsPacificTime"/>) decides every window.
/// </summary>
internal static class PgeTime
{
    internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static DateTime ToCentral(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), CentralTime.Zone);

    public static DateTime CentralToUtc(DateTime centralLocal) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(centralLocal, DateTimeKind.Unspecified), CentralTime.Zone);

    /// <summary>An instant as Central <c>DATETIMEOFFSET(0)</c>, sub-second precision truncated.</summary>
    public static DateTimeOffset ToCentralSecond(DateTimeOffset instant)
    {
        var central = CentralTime.ToCentral(instant);
        return new DateTimeOffset(central.Ticks - central.Ticks % TimeSpan.TicksPerSecond, central.Offset);
    }

    public static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", Inv);
    public static string Compact(DateTime date) => date.ToString("yyyyMMdd", Inv);
    public static string CompactMonth(DateTime date) => date.ToString("yyyyMM", Inv);
    public static string CompactHour(DateTime central) => central.ToString("yyyyMMddHH", Inv);
    public static string CompactMinute(DateTime central) => central.ToString("yyyyMMddHHmm", Inv);

    public static string IsoWeek(DateTime date) =>
        $"{ISOWeek.GetYear(date).ToString("0000", Inv)}-W{ISOWeek.GetWeekOfYear(date).ToString("00", Inv)}";

    public static DateTime MonthStart(DateTime date) => new(date.Year, date.Month, 1);
    public static DateTime MonthEnd(DateTime date) => MonthStart(date).AddMonths(1).AddDays(-1);

    /// <summary>The first day of the oldest month NOT yet settled-eligible (a month is eligible once its last day ≤ T − S).</summary>
    public static DateTime HotFrom(DateTime today, int settledAfterDays)
    {
        var boundary = today.AddDays(-Math.Max(0, settledAfterDays));
        return boundary.AddDays(1).Day == 1 ? boundary.AddDays(1) : MonthStart(boundary);
    }
}

/// <summary>One parsed cell: (GasDay, RowOrdinal) of one endpoint, as published, and its placeholder flag.</summary>
internal sealed record PgeCell(DateTime GasDay, byte RowOrdinal, decimal? Value, string RawToken, bool IsPlaceholder)
{
    public object?[] ToActualRow(string endpoint) => new object?[] { endpoint, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder };

    public object?[] ToForecastRow(string endpoint, DateTime issueDate) =>
        new object?[] { endpoint, issueDate, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder };
}

/// <summary>One parsed archive body: its column dates (descending, as published) and its cells (placeholders not yet set).</summary>
internal sealed class PgeArchive
{
    public required IReadOnlyList<DateTime> Dates { get; init; }
    public required IReadOnlyList<PgeCell> Cells { get; init; }

    public bool IsEmpty => Dates.Count == 0;
}

/// <summary>
/// TSV → cells (design §7.3). Line 1 is the column dates (<c>M/d/yyyy</c>, not zero-padded, trailing tab, no label
/// column), strictly descending. Storage: a line with no tab is a section header and must be the next of
/// Injection, Withdrawal, Balancing Gas, Inventory, right before its first row. S&amp;D: 31 data lines, sections by
/// position. Every label must equal the seed's at that position, so a template change fails instead of
/// mis-grouping. Tokens: <c>1,309</c>, <c>40038</c>, <c>-0</c>, <c>48.3</c> (decimal rows only, scale ≤ 4),
/// <c>N/A</c> (rows that allow it), empty only in the beyond-horizon empty body; anything else fails.
/// </summary>
internal static class PgeArchiveParser
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly Regex Grouped = new(@"^-?\d{1,3}(,\d{3})+$", RegexOptions.CultureInvariant);
    private static readonly Regex Plain = new(@"^-?\d+$", RegexOptions.CultureInvariant);
    private static readonly Regex Decimal = new(@"^-?\d+\.\d+$", RegexOptions.CultureInvariant);

    public static PgeArchive Parse(string text, PgeEndpoint endpoint)
    {
        var lines = text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToList();
        while (lines.Count > 1 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0)
            throw new PgeFormatException("the body has no lines");

        var dates = ParseDates(lines[0]);
        var seeds = PgeDescriptors.RowsOf(endpoint);
        var cells = new List<PgeCell>(dates.Count * seeds.Count);
        var sections = endpoint.HasSectionHeaders ? PgeDescriptors.StorageSections : Array.Empty<(string, byte)>();
        var nextSection = 0;
        var ordinal = 0;

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!line.Contains('\t'))
            {
                var header = line.Trim();
                if (!endpoint.HasSectionHeaders)
                    throw new PgeFormatException($"line {i + 1} '{PgeHttp.Quote(header)}' has no tab; S&D has no section header lines (layout change)");
                if (nextSection >= sections.Count || !string.Equals(header, sections[nextSection].Section, StringComparison.Ordinal) ||
                    sections[nextSection].FirstOrdinal != ordinal + 1)
                    throw new PgeFormatException(
                        $"line {i + 1}: section header '{PgeHttp.Quote(header)}' where " +
                        (nextSection < sections.Count ? $"'{sections[nextSection].Section}' before row {sections[nextSection].FirstOrdinal}" : "no further section") +
                        " was expected (layout change)");
                nextSection++;
                continue;
            }

            ordinal++;
            if (ordinal > seeds.Count)
                throw new PgeFormatException($"{endpoint.Name}: more than {seeds.Count} data lines (layout change)");

            var seed = seeds[ordinal - 1];
            if (endpoint.HasSectionHeaders && (nextSection == 0 || sections[nextSection - 1].Section != seed.Section))
                throw new PgeFormatException($"{endpoint.Name} row {ordinal} '{seed.Label}' is not under section '{seed.Section}' (layout change)");

            var tokens = line.Split('\t').ToList();
            if (tokens.Count > 1 && tokens[^1].Length == 0)
                tokens.RemoveAt(tokens.Count - 1);

            var label = tokens[0].Trim();
            if (!string.Equals(label, seed.Label, StringComparison.Ordinal))
                throw new PgeFormatException(
                    $"{endpoint.Name} row {ordinal} is labelled '{PgeHttp.Quote(label)}', expected '{seed.Label}' (layout change: update the seed)");

            if (tokens.Count - 1 != dates.Count)
                throw new PgeFormatException($"{endpoint.Name} row {ordinal} '{seed.Label}' holds {tokens.Count - 1} value(s) for {dates.Count} date(s)");

            for (var c = 0; c < dates.Count; c++)
            {
                var (value, raw) = ParseToken(tokens[c + 1], seed, dates[c]);
                cells.Add(new PgeCell(dates[c], seed.Ordinal, value, raw, false));
            }
        }

        if (ordinal != seeds.Count)
            throw new PgeFormatException($"{endpoint.Name}: {ordinal} data line(s), expected {seeds.Count} (layout change or truncation)");
        if (endpoint.HasSectionHeaders && nextSection != sections.Count)
            throw new PgeFormatException($"{endpoint.Name}: {nextSection} section header(s), expected {sections.Count} (layout change)");

        return new PgeArchive { Dates = dates, Cells = cells };
    }

    /// <summary>Line 1: tab-separated <c>M/d/yyyy</c> dates, strictly descending; empty for the beyond-horizon body.</summary>
    public static IReadOnlyList<DateTime> ParseDates(string line)
    {
        var tokens = line.Split('\t').ToList();
        while (tokens.Count > 0 && tokens[^1].Trim().Length == 0)
            tokens.RemoveAt(tokens.Count - 1);

        var dates = new List<DateTime>(tokens.Count);
        foreach (var t in tokens)
        {
            if (!DateTime.TryParseExact(t.Trim(), "M/d/yyyy", Inv, DateTimeStyles.None, out var d))
                throw new PgeFormatException($"date line token '{PgeHttp.Quote(t)}' is not M/d/yyyy (layout change)");
            if (dates.Count > 0 && d >= dates[^1])
                throw new PgeFormatException($"the date line is not strictly descending at {d:M/d/yyyy} (layout change)");
            dates.Add(d);
        }

        return dates;
    }

    private static (decimal? Value, string Raw) ParseToken(string token, PgeRowSeed seed, DateTime day)
    {
        var raw = token.Trim();
        var what = $"row {seed.Ordinal} '{seed.Label}' on {PgeTime.Iso(day)}";

        if (raw.Length > PgeDescriptors.RawTokenMaxLength)
            throw new PgeFormatException($"{what}: token '{PgeHttp.Quote(raw)}' is longer than {PgeDescriptors.RawTokenMaxLength}");

        if (raw == PgeDescriptors.NotAvailableToken)
        {
            if (!seed.AllowsNA)
                throw new PgeFormatException($"{what}: N/A on a row that does not allow it (layout change)");
            return (null, raw);
        }

        if (Grouped.IsMatch(raw) || Plain.IsMatch(raw))
            return (Normalise(decimal.Parse(raw.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.AllowLeadingSign, Inv)), raw);

        if (Decimal.IsMatch(raw))
        {
            if (!seed.AllowsDecimal)
                throw new PgeFormatException($"{what}: decimal '{raw}' on an integer row (layout change)");
            var value = decimal.Parse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, Inv);
            if (value.Scale > PgeDescriptors.ValueScale)
                throw new PgeFormatException($"{what}: '{raw}' has more than {PgeDescriptors.ValueScale} decimals (DECIMAL(19,4))");
            return (Normalise(value), raw);
        }

        throw new PgeFormatException($"{what}: token '{PgeHttp.Quote(raw)}' is outside the grammar (empty only beyond the horizon)");
    }

    /// <summary><c>-0</c> is 0.</summary>
    private static decimal Normalise(decimal value) => value == 0m ? 0m : value;
}

/// <summary>
/// The placeholder rules of design §5.4, set by the row builder from the descriptor, and the forecast content hash.
/// A placeholder is stored as published (value 0) with <c>IsPlaceholder = 1</c>; the <c>vw_Mako_*</c> views never
/// send it to Mako.
/// </summary>
internal static class PgeRowBuilder
{
    /// <summary>The NULL marker in the hash (values are numbers, so it cannot collide).</summary>
    private const string NullMarker = "NULL";

    /// <summary>
    /// Actuals: storage — a column where every row but Base (and every <c>N/A</c>) is 0 is wholly unpublished (all
    /// cells flagged); otherwise <c>Working = 0</c> flags Working and Total. S&amp;D — a column whose 31 values are all
    /// 0/-0 is wholly unpublished. Any other 0 is a real zero (actual Imbalance included, §5.4).
    /// </summary>
    public static IReadOnlyList<PgeCell> Actuals(PgeEndpoint endpoint, PgeArchive archive)
    {
        var seeds = PgeDescriptors.RowsOf(endpoint).ToDictionary(r => r.Ordinal);
        var result = new List<PgeCell>(archive.Cells.Count);

        foreach (var column in archive.Cells.GroupBy(c => c.GasDay))
        {
            var cells = column.ToList();
            bool wholeColumn;
            bool workingZero = false;

            if (endpoint.HasSectionHeaders)
            {
                wholeColumn = cells.Where(c => c.RowOrdinal != PgeDescriptors.StorageBaseOrdinal && c.Value is not null).All(c => c.Value == 0m);
                workingZero = cells.Any(c => seeds[c.RowOrdinal].ActualRule == PgeActualPlaceholderRule.StorageWorking && c.Value == 0m);
            }
            else
                wholeColumn = cells.All(c => c.Value == 0m);

            foreach (var c in cells)
            {
                var rule = seeds[c.RowOrdinal].ActualRule;
                var flagged = wholeColumn || (workingZero && rule is PgeActualPlaceholderRule.StorageWorking or PgeActualPlaceholderRule.StorageTotal);
                result.Add(c with { IsPlaceholder = flagged });
            }
        }

        return result;
    }

    /// <summary>
    /// Forecasts: only the rows flagged <c>ForecastZeroIsPlaceholder</c> (storage Imbalance, Working, Total) are
    /// placeholders where 0, on any forecast day D..D+3 (§5.4, §13a item 9). Base and every flow or S&amp;D cell are as
    /// published.
    /// </summary>
    public static IReadOnlyList<PgeCell> Forecast(PgeEndpoint endpoint, PgeArchive archive)
    {
        var seeds = PgeDescriptors.RowsOf(endpoint).ToDictionary(r => r.Ordinal);
        return archive.Cells
            .Select(c => c with { IsPlaceholder = seeds[c.RowOrdinal].ForecastZeroIsPlaceholder && c.Value == 0m })
            .ToList();
    }

    /// <summary>
    /// SHA-256 over (GasDay, RowOrdinal, Value or NULL) of the published values, placeholder zeros included,
    /// ordered by day then ordinal, joined with U+001F (design §7.3). The flag is derived, so it is not hashed.
    /// </summary>
    public static byte[] ContentHash(IEnumerable<PgeCell> cells)
    {
        var parts = new List<string>();
        foreach (var c in cells.OrderBy(c => c.GasDay).ThenBy(c => c.RowOrdinal))
        {
            parts.Add(PgeTime.Iso(c.GasDay));
            parts.Add(c.RowOrdinal.ToString(CultureInfo.InvariantCulture));
            parts.Add(c.Value is { } v ? (v == 0m ? "0" : v.ToString("0.####", CultureInfo.InvariantCulture)) : NullMarker);
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001F', parts)));
    }
}
