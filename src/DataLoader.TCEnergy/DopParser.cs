using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DataLoader.TCEnergy;

/// <summary>One DOP value: the published text and what the grammar reads from it (design §7.3).</summary>
internal sealed record DopCell(string Area, string Metric, string RawText, string CanonicalText, decimal? Value, bool IsUnrestricted);

/// <summary>One DOP version: a scheduled date and its 24 cells in descriptor order, identified by its content hash.</summary>
internal sealed class DopVersionPayload
{
    public required DateTime ScheduledDate { get; init; }
    public required IReadOnlyList<DopCell> Cells { get; init; }

    /// <summary>SHA-256 over the 24 canonical texts in descriptor order, joined with U+001F.</summary>
    public required byte[] ContentHash { get; init; }

    /// <summary>The 1-based position of this row within its date, in file order (history file only).</summary>
    public short? HistoryOrdinal { get; init; }

    public string? DashGasDay { get; init; }
    public string? DashMessage { get; init; }

    /// <summary>The 24 <c>arm.DopValue_Type</c> rows (9 columns, TVP order).</summary>
    public IEnumerable<object?[]> ToTvpRows() =>
        Cells.Select(c => new object?[]
        {
            ScheduledDate, ContentHash, HistoryOrdinal, c.Area, c.Metric, c.RawText, c.CanonicalText, c.Value, c.IsUnrestricted
        });
}

/// <summary>
/// The DOP value grammar (design §7.3, API §5.2, §13a item 11). Every DOP value is a STRING:
/// <list type="bullet">
///   <item><b>Canonical text</b> = the raw value with U+00A0 replaced by a space, whitespace runs collapsed,
///     trimmed. The raw text is kept too, as published.</item>
///   <item><b>IsUnrestricted</b> = canonical is <c>''</c> or <c>Unrestricted</c> (case-insensitive): the
///     vendor's own note says blank means unrestricted.</item>
///   <item><b>CGD/NGD</b> value = the leading number when the canonical text is <c>&lt;number&gt;</c> or
///     <c>&lt;number&gt; (&lt;anything&gt;)</c>: <c>"331 (100% FT-R, 0% IT-R starting @ 17:00)"</c> → 331,
///     <c>"132 (unrestricted for ID1)"</c> → 132 and NOT unrestricted. <c>"Firm Only"</c>, <c>"0% IT"</c>,
///     <c>"partial FT"</c> → NULL and not unrestricted.</item>
///   <item><b>FT/IT percent</b> value = the canonical text when it is a number (<c>"40.1"</c>). Blank → NULL
///     and unrestricted; other text → NULL with the raw text kept and a warning (never seen in 2,711 rows).</item>
/// </list>
/// </summary>
internal static partial class DopValueGrammar
{
    /// <summary>The hash joins the canonical texts with U+001F (unit separator), which no value contains.</summary>
    public const char HashSeparator = '\u001F';

    [GeneratedRegex(@"^(?<n>[+-]?\d+(?:\.\d+)?)(?:\s*\(.*\))?$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"^[+-]?\d+(?:\.\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainNumber();

    /// <summary>NBSP → space, whitespace runs → one space, trimmed.</summary>
    public static string Canonical(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        var pendingSpace = false;
        foreach (var ch in raw)
        {
            var c = ch == '\u00A0' ? ' ' : ch;
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace) sb.Append(' ');
            pendingSpace = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static bool IsUnrestricted(string canonical) =>
        canonical.Length == 0 || string.Equals(canonical, "Unrestricted", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads one value. <paramref name="unparsedPercent"/> is set when a percent field carries text the
    /// grammar does not know (stored as NULL with its raw text; the caller warns once per run).
    /// </summary>
    public static DopCell Read(string area, string metric, string raw, string column, out bool unparsedPercent)
    {
        unparsedPercent = false;
        if (raw.Length > TCEnergyEndpoints.DopTextMaxLength)
            throw new TCEnergyFormatException(
                $"{column}: {raw.Length} characters, longer than NVARCHAR({TCEnergyEndpoints.DopTextMaxLength})");

        var canonical = Canonical(raw);
        var unrestricted = IsUnrestricted(canonical);
        decimal? value = null;

        if (TCEnergyEndpoints.IsPercentMetric(metric))
        {
            if (PlainNumber().IsMatch(canonical))
                value = TCEnergyNumbers.Parse(canonical, TCEnergyEndpoints.DopPrecision, TCEnergyEndpoints.DopScale, column);
            else if (!unrestricted)
                unparsedPercent = true;
        }
        else if (!unrestricted && LeadingNumber().Match(canonical) is { Success: true } match)
        {
            value = TCEnergyNumbers.Parse(match.Groups["n"].Value, TCEnergyEndpoints.DopPrecision, TCEnergyEndpoints.DopScale, column);
        }

        return new DopCell(area, metric, raw, canonical, value, unrestricted);
    }

    /// <summary>SHA-256 over the canonical texts in the given (descriptor) order, joined with U+001F, UTF-8.</summary>
    public static byte[] ContentHash(IEnumerable<string> canonicalTexts) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(HashSeparator, canonicalTexts)));
}

/// <summary>The DOP JSON and the DOP history file → versions (design §5.3, §5.4, §7.3).</summary>
internal static class DopParser
{
    /// <summary>
    /// The DOP JSON (API §5.2): a 25-key object of strings. <c>scheduledDate</c> must be <c>yyyy-MM-dd</c>
    /// within [today − 7, today + 1]; all 24 value keys must be present as strings. <c>dashGasDay</c> /
    /// <c>dashMessage</c> are kept when present (excluded from the hash); any other extra key is reported
    /// in <paramref name="unknownKeys"/>.
    /// </summary>
    public static DopVersionPayload ParseJson(
        ReadOnlyMemory<byte> body, DateTime todayCentral, out IReadOnlyList<string> unknownKeys, out int unparsedPercents)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(TCEnergyHttp.TrimBom(body));
        }
        catch (JsonException ex)
        {
            throw new TCEnergyFormatException($"the DOP body is not valid JSON ({ex.Message}): {TCEnergyHttp.Describe(body)}", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new TCEnergyFormatException("the DOP body is not a JSON object");

            var dateText = root.TryGetProperty(TCEnergyEndpoints.DopScheduledDateKey, out var d) && d.ValueKind == JsonValueKind.String
                ? d.GetString()!
                : throw new TCEnergyFormatException("scheduledDate is missing or not a string");
            var scheduled = ParseDate(dateText, "scheduledDate");

            var earliest = todayCentral.Date.AddDays(-TCEnergyEndpoints.DopScheduledDateMaxAgeDays);
            var latest = todayCentral.Date.AddDays(TCEnergyEndpoints.DopScheduledDateMaxLeadDays);
            if (scheduled < earliest || scheduled > latest)
                throw new TCEnergyFormatException(
                    $"scheduledDate {dateText} is outside [{TCEnergyTime.Iso(earliest)}, {TCEnergyTime.Iso(latest)}] (today − 7 .. today + 1, Central)");

            var cells = new List<DopCell>(TCEnergyEndpoints.DopCells.Count);
            var expected = new HashSet<string>(StringComparer.Ordinal) { TCEnergyEndpoints.DopScheduledDateKey };
            unparsedPercents = 0;

            foreach (var (area, metric) in TCEnergyEndpoints.DopCells)
            {
                var key = TCEnergyEndpoints.DopJsonKey(area, metric);
                expected.Add(key);
                if (!root.TryGetProperty(key, out var v))
                    throw new TCEnergyFormatException($"'{key}' is missing (drift)");
                if (v.ValueKind != JsonValueKind.String)
                    throw new TCEnergyFormatException($"'{key}' is {v.ValueKind}, not a string (drift)");

                cells.Add(DopValueGrammar.Read(area.Area, metric, v.GetString()!, key, out var unparsed));
                if (unparsed) unparsedPercents++;
            }

            var dashGasDay = OptionalText(root, TCEnergyEndpoints.DopDashGasDayKey, TCEnergyEndpoints.DopDashGasDayMaxLength);
            var dashMessage = OptionalText(root, TCEnergyEndpoints.DopDashMessageKey, TCEnergyEndpoints.DopDashMessageMaxLength);
            expected.Add(TCEnergyEndpoints.DopDashGasDayKey);
            expected.Add(TCEnergyEndpoints.DopDashMessageKey);

            unknownKeys = root.EnumerateObject().Select(p => p.Name).Where(n => !expected.Contains(n)).ToArray();

            return new DopVersionPayload
            {
                ScheduledDate = scheduled,
                Cells = cells,
                ContentHash = DopValueGrammar.ContentHash(cells.Select(c => c.CanonicalText)),
                HistoryOrdinal = null, // stored as 0 by arm.usp_Stage_DopValue
                DashGasDay = dashGasDay,
                DashMessage = dashMessage
            };
        }
    }

    /// <summary>The parsed history file: every row as a version, with its ordinal within its date.</summary>
    internal sealed record DopHistoryFile(IReadOnlyList<DopVersionPayload> Versions, DateTime WindowFrom, DateTime WindowTo, int UnparsedPercents);

    /// <summary>
    /// The vendor's history file <c>ngtldash.csv</c> (design §4.3, §13a items 10a/10e): UTF-8 with a BOM,
    /// CRLF, an UNQUOTED header of the 25 expected names verbatim (a quoted header is accepted too), then
    /// RFC 4180 records of 25 fields with <c>yyyy-MM-dd</c> dates. Rows out of date order are accepted;
    /// ordinals count within a date in file order. The newest date must be ≥ today − 7.
    /// </summary>
    public static DopHistoryFile ParseHistory(ReadOnlyMemory<byte> body, DateTime todayCentral)
    {
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(TCEnergyHttp.TrimBom(body).Span);
        }
        catch (DecoderFallbackException ex)
        {
            throw new TCEnergyFormatException("the history file is not valid UTF-8", ex);
        }

        var records = Rfc4180.Parse(text);
        if (records.Count == 0)
            throw new TCEnergyFormatException("the history file is empty");

        var header = records[0];
        var expectedHeader = TCEnergyEndpoints.DopHistoryHeader;
        if (header.Count != expectedHeader.Count || !header.SequenceEqual(expectedHeader, StringComparer.Ordinal))
            throw new TCEnergyFormatException(
                $"the history file's header is not the expected {expectedHeader.Count} names verbatim: " +
                $"'{TCEnergyHttp.Quote(string.Join(",", header))}'");

        if (records.Count == 1)
            throw new TCEnergyFormatException("the history file has a header and no rows");

        var versions = new List<DopVersionPayload>(records.Count - 1);
        var ordinals = new Dictionary<DateTime, int>();
        var unparsedPercents = 0;

        for (var i = 1; i < records.Count; i++)
        {
            var record = records[i];
            var line = i + 1;
            if (record.Count != expectedHeader.Count)
                throw new TCEnergyFormatException(
                    $"history file record {line} has {record.Count} field(s), expected {expectedHeader.Count}");

            var date = ParseDate(record[0], $"history file record {line} Date");
            var ordinal = ordinals.TryGetValue(date, out var n) ? n + 1 : 1;
            if (ordinal > short.MaxValue)
                throw new TCEnergyFormatException($"history file date {TCEnergyTime.Iso(date)} has more than {short.MaxValue} rows");
            ordinals[date] = ordinal;

            var cells = new List<DopCell>(TCEnergyEndpoints.DopCells.Count);
            var column = 1;
            foreach (var (area, metric) in TCEnergyEndpoints.DopCells)
            {
                cells.Add(DopValueGrammar.Read(area.Area, metric, record[column],
                    $"history file record {line} '{expectedHeader[column]}'", out var unparsed));
                if (unparsed) unparsedPercents++;
                column++;
            }

            versions.Add(new DopVersionPayload
            {
                ScheduledDate = date,
                Cells = cells,
                ContentHash = DopValueGrammar.ContentHash(cells.Select(c => c.CanonicalText)),
                HistoryOrdinal = (short)ordinal
            });
        }

        var from = versions.Min(v => v.ScheduledDate);
        var to = versions.Max(v => v.ScheduledDate);
        var stale = todayCentral.Date.AddDays(-TCEnergyEndpoints.DopHistoryMaxStaleDays);
        if (to < stale)
            throw new TCEnergyFormatException(
                $"the history file is STALE: its newest date is {TCEnergyTime.Iso(to)}, before {TCEnergyTime.Iso(stale)} (today − 7)");

        return new DopHistoryFile(versions, from, to, unparsedPercents);
    }

    private static DateTime ParseDate(string text, string what) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new TCEnergyFormatException($"{what} '{TCEnergyHttp.Quote(text)}' is not yyyy-MM-dd");

    private static string? OptionalText(JsonElement root, string key, int maxLength)
    {
        if (!root.TryGetProperty(key, out var e) || e.ValueKind == JsonValueKind.Null) return null;

        var text = e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText();
        if (text.Length > maxLength)
            throw new TCEnergyFormatException($"'{key}' is {text.Length} characters, longer than NVARCHAR({maxLength})");
        return text;
    }
}

/// <summary>
/// A minimal RFC 4180 reader: comma-separated fields, optional double quotes with <c>""</c> escapes
/// (a quoted field may hold commas and line breaks), CRLF or LF record ends. A trailing empty line is
/// ignored; a stray quote inside an unquoted field, or an unterminated quote, fails.
/// </summary>
internal static class Rfc4180
{
    public static IReadOnlyList<IReadOnlyList<string>> Parse(string text)
    {
        var records = new List<IReadOnlyList<string>>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var i = 0;
        var line = 1;
        var atFieldStart = true;
        var quoted = false;

        void EndField()
        {
            fields.Add(field.ToString());
            field.Clear();
            atFieldStart = true;
            quoted = false;
        }

        void EndRecord()
        {
            EndField();
            records.Add(fields.ToArray());
            fields.Clear();
        }

        while (i < text.Length)
        {
            var c = text[i];

            if (atFieldStart && c == '"')
            {
                quoted = true;
                atFieldStart = false;
                i++;
                // Read up to the closing quote.
                while (true)
                {
                    if (i >= text.Length)
                        throw new TCEnergyFormatException($"CSV line {line}: an unterminated quoted field");
                    var q = text[i];
                    if (q == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            field.Append('"');
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    if (q == '\n') line++;
                    field.Append(q);
                    i++;
                }

                // After a closing quote: a separator, a record end, or the end of the text.
                if (i < text.Length && text[i] is not (',' or '\r' or '\n'))
                    throw new TCEnergyFormatException($"CSV line {line}: text after a closing quote");
                continue;
            }

            switch (c)
            {
                case ',':
                    EndField();
                    i++;
                    break;

                case '\r' when i + 1 < text.Length && text[i + 1] == '\n':
                    EndRecord();
                    i += 2;
                    line++;
                    break;

                case '\n':
                case '\r':
                    EndRecord();
                    i++;
                    line++;
                    break;

                case '"' when !quoted:
                    throw new TCEnergyFormatException($"CSV line {line}: a quote inside an unquoted field");

                default:
                    field.Append(c);
                    atFieldStart = false;
                    i++;
                    break;
            }
        }

        // The last record, unless the text ended with a line break (a trailing empty line).
        if (!atFieldStart || field.Length > 0 || fields.Count > 0)
            EndRecord();

        return records;
    }
}
