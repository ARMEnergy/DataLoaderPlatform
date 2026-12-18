using System.Globalization;
using System.Text.RegularExpressions;
using DataLoader.Core.Dispatcher;

namespace DataLoader.Eurostat;

/// <summary>
/// The loader's only clock arithmetic (design §3.1, §5.2, §5.3). Eurostat's release instants carry
/// an explicit offset (<c>+0100</c>/<c>+0200</c>) and convert unambiguously; key tokens are UTC;
/// the audit gate and its date are US Central. Nothing here reads machine local time.
/// </summary>
internal static class EurostatTime
{
    internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // yyyy-MM-ddTHH:mm:ss±hhmm, exactly (API §3.1, §5). Anything else makes a probe unusable.
    private static readonly Regex VendorTimestamp = new(
        @"^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})([+-])(\d{2})(\d{2})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MonthlyPeriod = new(
        @"^(\d{4})-(0[1-9]|1[0-2])$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>US Central (the platform's one zone).</summary>
    public static TimeZoneInfo Central => CentralTime.Zone;

    /// <summary>Parses <c>yyyy-MM-ddTHH:mm:ss±hhmm</c> strictly; false for any other shape or an impossible value.</summary>
    public static bool TryParseVendorTimestamp(string? text, out DateTimeOffset value)
    {
        value = default;
        if (text is null) return false;

        var m = VendorTimestamp.Match(text);
        if (!m.Success) return false;

        int Part(int group) => int.Parse(m.Groups[group].Value, NumberStyles.None, Inv);

        try
        {
            var offset = new TimeSpan(Part(8), Part(9), 0);
            if (Part(9) >= 60 || offset > TimeSpan.FromHours(14)) return false;
            if (m.Groups[7].Value == "-") offset = -offset;
            value = new DateTimeOffset(Part(1), Part(2), Part(3), Part(4), Part(5), Part(6), offset);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>A key token: the instant in UTC as <c>yyyyMMddHHmmss</c> (design §5.2).</summary>
    public static string Token(DateTimeOffset instant) =>
        instant.UtcDateTime.ToString("yyyyMMddHHmmss", Inv);

    /// <summary>An instant for messages, in its own offset (<c>2026-12-16T11:00:00+01:00</c>).</summary>
    public static string Iso(DateTimeOffset instant) => instant.ToString("yyyy-MM-dd'T'HH:mm:sszzz", Inv);

    /// <summary>An instant for messages, or <c>none</c>.</summary>
    public static string Iso(DateTimeOffset? instant) => instant is { } v ? Iso(v) : "none";

    /// <summary>Parses a monthly period code <c>YYYY-MM</c> (month 01-12) to the first day of the month.</summary>
    public static bool TryParsePeriod(string? code, out DateTime firstOfMonth)
    {
        firstOfMonth = default;
        if (code is null) return false;
        var m = MonthlyPeriod.Match(code);
        if (!m.Success) return false;

        var year = int.Parse(m.Groups[1].Value, NumberStyles.None, Inv);
        if (year < 1) return false;
        firstOfMonth = new DateTime(year, int.Parse(m.Groups[2].Value, NumberStyles.None, Inv), 1);
        return true;
    }

    /// <summary><c>YYYY-MM</c> for messages.</summary>
    public static string Period(DateTime firstOfMonth) => firstOfMonth.ToString("yyyy-MM", Inv);

    /// <summary>The Central wall-clock reading of a UTC instant.</summary>
    public static DateTime ToCentral(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Central);

    /// <summary><c>yyyyMMdd</c>: the audit key's date.</summary>
    public static string Compact(DateTime date) => date.ToString("yyyyMMdd", Inv);

    /// <summary>Months from <paramref name="from"/> to <paramref name="to"/> (both first-of-month).</summary>
    public static int MonthsBetween(DateTime from, DateTime to) =>
        (to.Year - from.Year) * 12 + to.Month - from.Month;
}
