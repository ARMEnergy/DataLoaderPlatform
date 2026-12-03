using System.Globalization;

namespace DataLoader.Hyperion;

/// <summary>
/// The loader's only clock arithmetic. Central (<c>America/Chicago</c>) decides which day,
/// hour and month it is — the legacy loader ran on the server's Central clock, and the vendor's
/// dates are plain calendar dates. Nothing here reads machine local time; every instant comes
/// from an injected UTC "now".
/// </summary>
internal static class HyperionTime
{
    internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// US Central. The Windows id first (the production host), then IANA. No UTC fallback: every
    /// window and key depends on the Central date, and a silent fallback would shift them all.
    /// </summary>
    public static TimeZoneInfo Central { get; } = Resolve("Central Standard Time", "America/Chicago");

    private static TimeZoneInfo Resolve(string windowsId, string ianaId)
    {
        foreach (var id in new[] { windowsId, ianaId })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }

        throw new TimeZoneNotFoundException(
            $"Hyperion: neither '{windowsId}' nor '{ianaId}' is available on this host; day windows cannot be computed.");
    }

    /// <summary>The Central wall-clock reading of a UTC instant.</summary>
    public static DateTime ToCentral(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Central);

    /// <summary>First day of <paramref name="date"/>'s month.</summary>
    public static DateTime MonthStart(DateTime date) => new(date.Year, date.Month, 1);

    /// <summary>The most recent <paramref name="day"/> on or before <paramref name="date"/>.</summary>
    public static DateTime LastWeekday(DateTime date, DayOfWeek day) =>
        date.Date.AddDays(-(((int)date.DayOfWeek - (int)day + 7) % 7));

    /// <summary><c>yyyy-MM-dd</c>, invariant (request bodies and keys never depend on culture).</summary>
    public static string IsoDate(DateTime date) => date.ToString("yyyy-MM-dd", Inv);

    /// <summary><c>yyyyMMdd</c> for resume-key run tokens.</summary>
    public static string Compact(DateTime date) => date.ToString("yyyyMMdd", Inv);

    /// <summary><c>yyyy-MM</c> for month keys.</summary>
    public static string Month(DateTime date) => date.ToString("yyyy-MM", Inv);
}
