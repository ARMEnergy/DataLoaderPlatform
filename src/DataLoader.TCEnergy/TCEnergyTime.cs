using System.Globalization;
using DataLoader.Core.Dispatcher;

namespace DataLoader.TCEnergy;

/// <summary>
/// The loader's Central clock arithmetic (design §3, §5.1). US Central decides every day, hour and
/// key token; nothing here reads machine local time. Alberta wall-clock stamps are converted by
/// <see cref="AlbertaTime"/>, never by a Windows time-zone lookup.
/// </summary>
internal static class TCEnergyTime
{
    internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>US Central (the platform's one zone; <see cref="CentralTime"/>).</summary>
    public static TimeZoneInfo Central => CentralTime.Zone;

    /// <summary>The Central wall-clock reading of a UTC instant.</summary>
    public static DateTime ToCentral(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Central);

    /// <summary>An instant as a Central <see cref="DateTimeOffset"/> (the <c>DATETIMEOFFSET(0)</c> columns).</summary>
    public static DateTimeOffset ToCentralOffset(DateTimeOffset instant) => CentralTime.ToCentral(instant);

    /// <summary>Drops sub-second precision (the typed columns are <c>DATETIMEOFFSET(0)</c>; the text keeps it).</summary>
    public static DateTimeOffset TruncateToSecond(DateTimeOffset value) =>
        new(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond, value.Offset);

    /// <summary><c>yyyy-MM-dd</c>: request dates and messages.</summary>
    public static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", Inv);

    /// <summary><c>yyyyMMdd</c>: key dates and daily run tokens.</summary>
    public static string Compact(DateTime date) => date.ToString("yyyyMMdd", Inv);

    /// <summary><c>yyyyMMddHH</c>: hourly run tokens.</summary>
    public static string CompactHour(DateTime central) => central.ToString("yyyyMMddHH", Inv);

    /// <summary><c>yyyyMMddHHmmss</c> of a UTC instant: the DOP <c>lm=</c> token (Eurostat's key precedent).</summary>
    public static string UtcStamp(DateTimeOffset instant) => instant.UtcDateTime.ToString("yyyyMMddHHmmss", Inv);
}

/// <summary>An Alberta wall-clock stamp the rule table refuses (before 2007-03-11, or a spring-forward gap).</summary>
internal sealed class AlbertaTimeException : Exception
{
    public AlbertaTimeException(string message) : base(message) { }
}

/// <summary>
/// Alberta local stamps (<c>asofDay</c>, <c>toleranceLastChanged</c>) → instants, by a FIXED RULE TABLE
/// in code (design §3.1; the CWG fixed-offset rule: an unrecognised case is refused, never guessed).
///
/// <para>⚠ It never calls <see cref="TimeZoneInfo"/> for Alberta: Windows' "Mountain Standard Time"
/// still answers −07:00 for winter 2026, but Alberta has been UTC-6 year-round since 2026-11-01
/// (permanent Alberta Time, API §2), so a lookup is an hour wrong every winter from now on. Any
/// future provincial change needs a code change, by design.</para>
///
/// <list type="table">
///   <item>Before 2007-03-11 02:00: <b>refused</b>.</item>
///   <item>2007-03-11 → 2026-03-08 02:00: the US/Canada 2007 rule, −06:00 (MDT) from the 2nd Sunday of
///     March 02:00 to the 1st Sunday of November 02:00, else −07:00 (MST).</item>
///   <item>The spring-forward gap 02:00–02:59 on a 2nd Sunday of March (2007–2026): <b>refused</b>.</item>
///   <item>The fall-back overlap 01:00–01:59 on a 1st Sunday of November (2007–2025): the EARLIER
///     instant (MDT), flagged ambiguous so the caller warns.</item>
///   <item>From 2026-03-08 03:00: −06:00 permanently (MDT, then ABT with no fall-back).</item>
/// </list>
/// </summary>
internal static class AlbertaTime
{
    public static readonly TimeSpan Mdt = TimeSpan.FromHours(-6);
    public static readonly TimeSpan Mst = TimeSpan.FromHours(-7);

    /// <summary>The first local stamp the table knows (the 2007 rule's first transition).</summary>
    public static readonly DateTime TableStart = new(2007, 3, 11, 2, 0, 0);

    /// <summary>From here on, UTC-6 permanently (the 2026 spring-forward, then ABT from 2026-11-01).</summary>
    public static readonly DateTime PermanentFrom = new(2026, 3, 8, 3, 0, 0);

    /// <summary>The instant of an Alberta wall-clock stamp, with its offset. Throws <see cref="AlbertaTimeException"/>.</summary>
    public static DateTimeOffset ToInstant(DateTime local) => ToInstant(local, out _);

    /// <summary>
    /// The instant of an Alberta wall-clock stamp. <paramref name="ambiguous"/> is true for a stamp in a
    /// 2007–2025 fall-back hour (resolved to the earlier, MDT instant).
    /// </summary>
    public static DateTimeOffset ToInstant(DateTime local, out bool ambiguous)
    {
        ambiguous = false;
        var l = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);

        if (l < TableStart)
            throw new AlbertaTimeException(
                $"Alberta stamp {l:yyyy-MM-dd HH:mm:ss} is before {TableStart:yyyy-MM-dd HH:mm}, outside the fixed rule table " +
                "(design §3.1); refused rather than guessed. Extend AlbertaTime if the vendor really serves it.");

        var year = l.Year;
        var springForward = NthSunday(year, 3, 2).AddHours(2); // 02:00 local standard → 03:00 daylight

        // The gap exists in every year the 2007 rule applies, 2026 included (2026-03-08 02:00-02:59).
        if (year <= 2026 && l >= springForward && l < springForward.AddHours(1))
            throw new AlbertaTimeException(
                $"Alberta stamp {l:yyyy-MM-dd HH:mm:ss} lies in the spring-forward gap (02:00-02:59 on {springForward:yyyy-MM-dd}); " +
                "no such local time exists. Refused.");

        if (l >= PermanentFrom)
            return new DateTimeOffset(l, Mdt);

        var fallBack = NthSunday(year, 11, 1).AddHours(2); // 02:00 local daylight → 01:00 standard
        if (l >= fallBack.AddHours(-1) && l < fallBack)
        {
            // 01:00-01:59 happened twice; take the earlier (MDT) instant (§3.1).
            ambiguous = true;
            return new DateTimeOffset(l, Mdt);
        }

        var daylight = l >= springForward.AddHours(1) && l < fallBack;
        return new DateTimeOffset(l, daylight ? Mdt : Mst);
    }

    /// <summary>The instant of an Alberta stamp, expressed in US Central (stored as <c>DATETIMEOFFSET(0)</c>).</summary>
    public static DateTimeOffset ToCentral(DateTime local, out bool ambiguous) =>
        TCEnergyTime.ToCentralOffset(ToInstant(local, out ambiguous));

    /// <summary>The <paramref name="n"/>th Sunday of a month, at midnight.</summary>
    internal static DateTime NthSunday(int year, int month, int n)
    {
        var first = new DateTime(year, month, 1);
        var offset = ((int)DayOfWeek.Sunday - (int)first.DayOfWeek + 7) % 7;
        return first.AddDays(offset + 7 * (n - 1));
    }
}
