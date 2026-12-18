using System.Globalization;
using System.Text.RegularExpressions;

namespace DataLoader.ERCOT;

/// <summary>A row the parser refuses (the wrong form, an over-length string, a price with &gt; 2 dp...). Fails the unit.</summary>
internal sealed class ErcotParseException : Exception
{
    public ErcotParseException(string message) : base(message) { }
}

/// <summary>
/// Value parsing (design §7.3). Numbers come from the JSON/CSV/XLSX TEXT as <see cref="decimal"/>,
/// invariantly, never through <see cref="double"/>: a price must round-trip REAL exactly (ER3), and a
/// double would turn <c>36.34</c> into <c>36.340000000000003</c> on the way in.
/// </summary>
internal static class ErcotValues
{
    private const NumberStyles NumberStyle = NumberStyles.Float;

    /// <summary>DECIMAL(12,2) bound: |x| &lt; 10^10.</summary>
    private const decimal PriceLimit = 10_000_000_000m;

    /// <summary>DECIMAL(19,6) bound: |x| &lt; 10^13.</summary>
    private const decimal MwLimit = 10_000_000_000_000m;

    private static readonly Regex TwoDigitHour = new(@"^(0[1-9]|1[0-9]|2[0-4]):00$", RegexOptions.Compiled);
    private static readonly Regex OneDigitHour = new(@"^([1-9]|1[0-9]|2[0-4]):00$", RegexOptions.Compiled);
    private static readonly Regex IntegerHour = new(@"^([1-9]|1[0-9]|2[0-4])$", RegexOptions.Compiled);
    // "01".."24" as written by every archive WPP/solar CSV seen; an unpadded "9" from an older file is the same
    // integer and is accepted too. Nothing else is ("9:00", "010", "25" fail).
    private static readonly Regex PaddedIntegerHour = new(@"^(0[1-9]|[1-9]|1[0-9]|2[0-4])$", RegexOptions.Compiled);

    public static decimal ParseDecimal(string? text, string what)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ErcotParseException($"{what}: empty number.");
        try
        {
            return decimal.Parse(text.Trim(), NumberStyle, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new ErcotParseException($"{what}: '{Clip(text)}' is not a number in range.");
        }
    }

    /// <summary>
    /// A price (DECIMAL(12,2)): more than 2 decimals FAILS the unit (it would break the exact REAL
    /// round-trip, ER3). The MIS CSV's leading spaces are trimmed.
    /// </summary>
    public static decimal ParsePrice(string? text, string what)
    {
        var value = ParseDecimal(text, what);
        if (decimal.Round(value, 2) != value)
            throw new ErcotParseException($"{what}: price '{Clip(text)}' has more than 2 decimals.");
        if (Math.Abs(value) >= PriceLimit)
            throw new ErcotParseException($"{what}: price '{Clip(text)}' overflows DECIMAL(12,2).");
        return value;
    }

    /// <summary>
    /// An annual-file price (§5.6): only the 2010 files carry float noise like <c>34.700000000000003</c>; a
    /// price within 1e-9 of a 2-dp value is rounded to it (and counted). Any other price with more than
    /// 2 dp still fails.
    /// </summary>
    public static decimal ParseAnnualPrice(string? text, string what, out bool rounded)
    {
        var value = ParseDecimal(text, what);
        var two = decimal.Round(value, 2, MidpointRounding.AwayFromZero);
        rounded = false;
        if (two != value)
        {
            if (Math.Abs(two - value) > 0.000000001m)
                throw new ErcotParseException($"{what}: price '{Clip(text)}' has more than 2 decimals (not float noise).");
            rounded = true;
        }

        if (Math.Abs(two) >= PriceLimit)
            throw new ErcotParseException($"{what}: price '{Clip(text)}' overflows DECIMAL(12,2).");
        return two;
    }

    /// <summary>
    /// A MW / forecast value (DECIMAL(19,6)): up to 4 dp seen. More than 6 → rounded half away from zero
    /// (float noise, TCEnergy §7.3), reported through <paramref name="rounded"/>. Overflow fails.
    /// </summary>
    public static decimal ParseMw(string? text, string what, out bool rounded)
    {
        var value = ParseDecimal(text, what);
        var six = decimal.Round(value, 6, MidpointRounding.AwayFromZero);
        rounded = six != value;
        if (Math.Abs(six) >= MwLimit)
            throw new ErcotParseException($"{what}: value '{Clip(text)}' overflows DECIMAL(19,6).");
        return six;
    }

    /// <summary>The descriptor's <c>hourEnding</c> form, strictly (§7.3). The wrong form fails the unit.</summary>
    public static int ParseHourEnding(string? text, ErcotHourFormat format, string what)
    {
        var t = text?.Trim() ?? string.Empty;
        var regex = format switch
        {
            ErcotHourFormat.TwoDigit => TwoDigitHour,
            ErcotHourFormat.OneDigit => OneDigitHour,
            ErcotHourFormat.PaddedInteger => PaddedIntegerHour,
            _ => IntegerHour
        };
        var m = regex.Match(t);
        if (!m.Success)
            throw new ErcotParseException(
                $"{what}: hourEnding '{Clip(text)}' is not the {format} form " +
                $"({format switch { ErcotHourFormat.TwoDigit => "\"01:00\"", ErcotHourFormat.OneDigit => "\"1:00\"", ErcotHourFormat.PaddedInteger => "\"01\"", _ => "1" }}..24).");
        return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>An integer 1..max (a delivery hour or interval as text or JSON number).</summary>
    public static int ParseSmallInt(string? text, int min, int max, string what)
    {
        var t = text?.Trim() ?? string.Empty;
        if (!int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
            throw new ErcotParseException($"{what}: '{Clip(text)}' is not an integer {min}..{max}.");
        return n;
    }

    /// <summary>CSV / XLSX flag: <c>N</c>/<c>Y</c>; anything else fails.</summary>
    public static bool ParseYesNo(string? text, string what) =>
        text?.Trim() switch
        {
            "N" => false,
            "Y" => true,
            _ => throw new ErcotParseException($"{what}: flag '{Clip(text)}' is not N/Y.")
        };

    /// <summary>API <c>DATE</c>: <c>yyyy-MM-dd</c>.</summary>
    public static DateTime ParseApiDate(string? text, string what) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : throw new ErcotParseException($"{what}: '{Clip(text)}' is not a yyyy-MM-dd date.");

    /// <summary>API <c>DATETIME</c>: <c>yyyy-MM-ddTHH:mm:ss</c>, Central wall-clock, no offset, no fraction.</summary>
    public static DateTime ParseApiDateTime(string? text, string what) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : throw new ErcotParseException($"{what}: '{Clip(text)}' is not a yyyy-MM-ddTHH:mm:ss wall-clock time.");

    /// <summary>MIS CSV / XLSX date text: <c>MM/dd/yyyy</c>.</summary>
    public static DateTime ParseUsDate(string? text, string what) =>
        DateTime.TryParseExact(text?.Trim(), "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : throw new ErcotParseException($"{what}: '{Clip(text)}' is not an MM/dd/yyyy date.");

    public static bool IsUsDate(string? text) =>
        DateTime.TryParseExact(text?.Trim(), "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>Archive <c>postDatetime</c>: Central wall-clock with milliseconds, no offset.</summary>
    public static DateTime ParseArchivePostDatetime(string? text, string what)
    {
        string[] formats = { "yyyy-MM-dd'T'HH:mm:ss.fff", "yyyy-MM-dd'T'HH:mm:ss.ff", "yyyy-MM-dd'T'HH:mm:ss.f", "yyyy-MM-dd'T'HH:mm:ss" };
        return DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : throw new ErcotParseException($"{what}: postDatetime '{Clip(text)}' is not a wall-clock timestamp.");
    }

    /// <summary>A string stored as published; over-length fails and names the column (§7.3).</summary>
    public static string Text(string? text, int maxLength, string column, string what)
    {
        if (string.IsNullOrEmpty(text))
            throw new ErcotParseException($"{what}: {column} is empty (a key column).");
        if (text.Length > maxLength)
            throw new ErcotParseException($"{what}: {column} '{Clip(text)}' is longer than {maxLength}.");
        return text;
    }

    /// <summary>Splits one CSV line (no embedded newlines; double quotes honoured), trimming each cell.</summary>
    public static string[] SplitCsv(string line)
    {
        if (line.IndexOf('"') < 0)
            return line.Split(',').Select(c => c.Trim()).ToArray();

        var cells = new List<string>();
        var sb = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else sb.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == ',') { cells.Add(sb.ToString().Trim()); sb.Clear(); }
            else sb.Append(ch);
        }

        cells.Add(sb.ToString().Trim());
        return cells.ToArray();
    }

    /// <summary>Quoted vendor text is clipped (and redacted by the caller) so a body never floods a message.</summary>
    public static string Clip(string? text, int max = 60) =>
        text is null ? "(null)" : text.Length <= max ? text : text[..max] + "...";
}
