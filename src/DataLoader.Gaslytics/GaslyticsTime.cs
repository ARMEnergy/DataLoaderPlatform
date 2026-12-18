using System.Globalization;
using DataLoader.Core.Dispatcher;

namespace DataLoader.Gaslytics;

/// <summary>
/// The loader's only clock arithmetic. US Central decides every day, hour and key token
/// (design §4.0); the vendor's <c>flowDate</c>/<c>forecastDate</c> are plain calendar dates with no
/// zone, and <c>lastModifiedDate</c> is UTC (API §4). Nothing here reads machine local time.
/// </summary>
internal static class GaslyticsTime
{
    internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>US Central (the platform's one zone; <see cref="CentralTime"/>).</summary>
    public static TimeZoneInfo Central => CentralTime.Zone;

    /// <summary>The Central wall-clock reading of a UTC instant.</summary>
    public static DateTime ToCentral(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Central);

    /// <summary>
    /// A vendor UTC wall-clock reading (no zone marker) as a Central <see cref="DateTimeOffset"/>,
    /// rounded to the millisecond (the column is <c>DATETIMEOFFSET(3)</c>). The offset is kept, so the
    /// repeated fall-back hour stays unambiguous.
    /// </summary>
    public static DateTimeOffset UtcToCentralOffset(DateTime utcWallClock)
    {
        var utc = new DateTimeOffset(DateTime.SpecifyKind(RoundToMillisecond(utcWallClock), DateTimeKind.Unspecified), TimeSpan.Zero);
        return TimeZoneInfo.ConvertTime(utc, Central);
    }

    /// <summary>Rounds to whole milliseconds, half away from zero (as SQL Server's conversion to scale 3).</summary>
    public static DateTime RoundToMillisecond(DateTime value)
    {
        const long tick = TimeSpan.TicksPerMillisecond;
        var remainder = value.Ticks % tick;
        var floor = value.Ticks - remainder;
        return new DateTime(remainder * 2 >= tick ? floor + tick : floor, value.Kind);
    }

    /// <summary><c>yyyy-MM-dd</c>: filter literals and key dates.</summary>
    public static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", Inv);

    /// <summary><c>yyyyMMdd</c>: daily run tokens.</summary>
    public static string Compact(DateTime date) => date.ToString("yyyyMMdd", Inv);

    /// <summary><c>yyyyMMddHH</c>: hourly run tokens.</summary>
    public static string CompactHour(DateTime central) => central.ToString("yyyyMMddHH", Inv);

    /// <summary>The most recent <paramref name="day"/> on or before <paramref name="date"/>.</summary>
    public static DateTime LastWeekday(DateTime date, DayOfWeek day) =>
        date.Date.AddDays(-(((int)date.DayOfWeek - (int)day + 7) % 7));

    /// <summary>
    /// Last day of the aggregate period starting at <paramref name="start"/> (design §4.1):
    /// Weekly P+6 (conservative under either dating convention), Monthly the month's last day,
    /// Seasonal 04-01→10-31 and 11-01→03-31, Annual 12-31. An unknown frequency, or a Seasonal date
    /// that is neither 04-01 nor 11-01, is treated as never ending (always hot), the safe direction.
    /// </summary>
    public static DateTime PeriodEnd(DateTime start, string frequency) => frequency switch
    {
        "Weekly" => start.AddDays(6),
        "Monthly" => new DateTime(start.Year, start.Month, 1).AddMonths(1).AddDays(-1),
        "Seasonal" when start.Month == 4 && start.Day == 1 => new DateTime(start.Year, 10, 31),
        "Seasonal" when start.Month == 11 && start.Day == 1 => new DateTime(start.Year + 1, 3, 31),
        "Annual" => new DateTime(start.Year, 12, 31),
        _ => DateTime.MaxValue.Date
    };
}
