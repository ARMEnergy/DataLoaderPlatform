using System.Globalization;

namespace DataLoader.GridStatusIO;

/// <summary>
/// The loader's only clock arithmetic.
///
/// <para>
/// <b>Central (<c>America/Chicago</c>) decides which DAY it is</b> — a Central day's window is
/// <c>[D 00:00 CT, D+1 00:00 CT)</c> converted to UTC through <see cref="TimeZoneInfo"/>, so a
/// spring-forward day is 23 hours and a fall-back day 25. A fixed offset would be wrong for
/// one of the two halves of the year. <b>Hours are pure UTC</b>, and so is every request bound.
/// </para>
/// <para>
/// Nothing here ever reads machine local time; every instant is derived from an injected
/// UTC "now".
/// </para>
/// </summary>
internal static class GridStatusIOTime
{
    internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// US Central. The Windows id is tried first (the production host), then the IANA id.
    /// Unlike some loaders this does NOT fall back to UTC: every window and every resume key
    /// depends on the Central day, and a silent UTC fallback would shift all of them by
    /// 5-6 hours. A host with no time-zone data fails loudly at first use instead.
    /// </summary>
    public static TimeZoneInfo Central { get; } = Resolve("Central Standard Time", "America/Chicago");

    /// <summary>
    /// US Pacific — CAISO's market day. Used only for DayAhead delivery-day windows, which must
    /// follow the MARKET's day or a Central-day window straddles two DA publications.
    /// </summary>
    public static TimeZoneInfo Pacific { get; } = Resolve("Pacific Standard Time", "America/Los_Angeles");

    private static TimeZoneInfo Resolve(string windowsId, string ianaId)
    {
        foreach (var id in new[] { windowsId, ianaId })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }

        throw new TimeZoneNotFoundException(
            $"GridStatusIO: neither '{windowsId}' nor '{ianaId}' is available on this host; " +
            "day windows cannot be computed.");
    }

    /// <summary>The UTC instant of midnight starting <paramref name="date"/> in <paramref name="zone"/>.</summary>
    public static DateTime MidnightUtc(DateTime date, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified), zone);

    /// <summary>The Central wall-clock reading of a UTC instant.</summary>
    public static DateTime ToCentral(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Central);

    /// <summary>The Central calendar date of a UTC instant.</summary>
    public static DateTime CentralDate(DateTime utc) => ToCentral(utc).Date;

    /// <summary>
    /// The UTC instant of Central midnight starting <paramref name="centralDate"/>. Midnight is
    /// never inside a US DST gap or overlap (transitions happen at 02:00), so this is
    /// unambiguous.
    /// </summary>
    public static DateTime CentralMidnightUtc(DateTime centralDate) =>
        TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(centralDate.Date, DateTimeKind.Unspecified), Central);

    /// <summary>Truncates a UTC instant to the start of its hour.</summary>
    public static DateTime FloorHour(DateTime utc) =>
        new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);

    /// <summary>Request-bound format: <c>yyyy-MM-ddTHH:mm:ssZ</c>, invariant culture.</summary>
    public static string IsoUtc(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", Inv);

    /// <summary><c>yyyy-MM-dd</c>, invariant culture (resume keys must never depend on the ambient culture).</summary>
    public static string IsoDate(DateTime date) => date.ToString("yyyy-MM-dd", Inv);

    /// <summary>
    /// <c>ReportDate</c> for a report day: the Central date at 05:00, as a DATETIME meaning UTC —
    /// the same anchor the legacy loader wrote (docs/design/GridStatusIO.md §5).
    /// </summary>
    public static DateTime ReportDateValue(DateTime reportCentralDate) =>
        DateTime.SpecifyKind(reportCentralDate.Date.AddHours(5), DateTimeKind.Unspecified);
}
