using System.Globalization;

namespace DataLoader.ERCOT;

/// <summary>A wall-clock value or label the fixed Central rule refuses (a spring-gap instant, a stray flag).</summary>
internal sealed class ErcotTimeException : Exception
{
    public ErcotTimeException(string message) : base(message) { }
}

/// <summary>
/// One hour-ending delivery label as published: the Central date, HE 1..24 and the DST flag (true only
/// on the second occurrence of the fall-back day's HE 2). Ordered by date, hour, then flag (N before Y),
/// which is the publication order.
/// </summary>
internal readonly record struct HourLabel(DateTime Date, int HourEnding, bool Repeat) : IComparable<HourLabel>
{
    public int CompareTo(HourLabel other)
    {
        var c = Date.CompareTo(other.Date);
        if (c != 0) return c;
        c = HourEnding.CompareTo(other.HourEnding);
        return c != 0 ? c : Repeat.CompareTo(other.Repeat);
    }

    public override string ToString() =>
        $"{Date:yyyy-MM-dd} HE {HourEnding:00}{(Repeat ? " Y" : string.Empty)}";
}

/// <summary>
/// US Central time by the FIXED 2007 rule (design §3.2): standard −06:00, daylight −05:00 from the second
/// Sunday of March 02:00 to the first Sunday of November 02:00. A pure function, NEVER a
/// <see cref="TimeZoneInfo"/> lookup for an ambiguous label (the CWG lesson). It mirrors the SQL rule
/// functions <c>arm.fn_CentralInstant</c> and <c>arm.fn_CentralLabelEnd</c> exactly, because every apply
/// cross-checks the derived instants the loader stages against them (51602).
/// </summary>
internal static class ErcotTime
{
    public static readonly TimeSpan Cdt = TimeSpan.FromHours(-5);
    public static readonly TimeSpan Cst = TimeSpan.FromHours(-6);

    /// <summary>Second Sunday of March.</summary>
    public static DateTime SpringForward(int year)
    {
        var d = new DateTime(year, 3, 1);
        while (d.DayOfWeek != DayOfWeek.Sunday) d = d.AddDays(1);
        return d.AddDays(7);
    }

    /// <summary>First Sunday of November.</summary>
    public static DateTime FallBack(int year)
    {
        var d = new DateTime(year, 11, 1);
        while (d.DayOfWeek != DayOfWeek.Sunday) d = d.AddDays(1);
        return d;
    }

    public static bool IsSpringForward(DateTime day) => day.Date == SpringForward(day.Year);

    public static bool IsFallBack(DateTime day) => day.Date == FallBack(day.Year);

    /// <summary>Hour-ending slots of a Central day: 23 spring-forward, 25 fall-back, 24 otherwise (§5.9).</summary>
    public static int Slots(DateTime day) => IsSpringForward(day) ? 23 : IsFallBack(day) ? 25 : 24;

    /// <summary>SF 02:00 wall-clock: the spring gap is [DstStartWall, DstStartWall + 1 h).</summary>
    public static DateTime DstStartWall(int year) => SpringForward(year).AddHours(2);

    /// <summary>FB 02:00 wall-clock: the first CST instant after the repeated hour.</summary>
    public static DateTime DstEndWall(int year) => FallBack(year).AddHours(2);

    /// <summary>FB 01:00 wall-clock: the repeated hour is [RepeatFromWall, DstEndWall).</summary>
    public static DateTime RepeatFromWall(int year) => FallBack(year).AddHours(1);

    /// <summary>True inside the spring-forward gap (02:00–02:59:59 on SF), where no instant exists.</summary>
    public static bool IsGap(DateTime wall)
    {
        var start = DstStartWall(wall.Year);
        return wall >= start && wall < start.AddHours(1);
    }

    /// <summary>True inside the fall-back repeated hour [FB 01:00, FB 02:00): the only place a repeat flag may be set.</summary>
    public static bool IsRepeatHour(DateTime wall) => wall >= RepeatFromWall(wall.Year) && wall < DstEndWall(wall.Year);

    /// <summary>
    /// A wall-clock INSTANT (a SCED time, a posting time, a correction time, a fuel-mix stamp) plus its
    /// repeat flag → Central <see cref="DateTimeOffset"/>: −06:00 when the flag is set or standard time
    /// applies, −05:00 otherwise. Mirrors <c>arm.fn_CentralInstant</c>. Throws for a spring-gap wall-clock
    /// and for a flag set outside the fall-back repeated hour.
    /// </summary>
    public static DateTimeOffset Instant(DateTime wall, bool repeatFlag)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (IsGap(wall))
            throw new ErcotTimeException(
                $"{Iso(wall)} lies in the spring-forward gap of {SpringForward(wall.Year):yyyy-MM-dd}; no Central instant exists.");
        if (repeatFlag && !IsRepeatHour(wall))
            throw new ErcotTimeException(
                $"{Iso(wall)} carries a repeat flag outside the fall-back repeated hour of {FallBack(wall.Year):yyyy-MM-dd}.");

        var dstFrom = DstStartWall(wall.Year).AddHours(1);
        var offset = repeatFlag ? Cst : wall >= dstFrom && wall < DstEndWall(wall.Year) ? Cdt : Cst;
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>
    /// <c>PriceCorrectionAt</c> (§8.6): NULL inside the fall-back repeated hour (ambiguous, the correction
    /// time has no flag), otherwise <see cref="Instant"/> with flag 0. A spring-gap wall-clock throws.
    /// </summary>
    public static DateTimeOffset? InstantOrNullInRepeatHour(DateTime wall) =>
        IsRepeatHour(wall) ? null : Instant(wall, false);

    /// <summary>
    /// The instant a delivery LABEL ends (§3.2, <c>arm.fn_CentralLabelEnd</c>): <c>date + n h</c> wall-clock
    /// (HE 24 = next day 00:00), −06:00 when the flag is set or the end lies in standard time, −05:00
    /// otherwise, where daylight time for an END is (SF 02:00, FB 02:00]. So fall-back HE 02 N = 07:00Z,
    /// HE 02 Y = 08:00Z, and spring-forward HE 02 and HE 03 are both 08:00Z. Which spring label a product
    /// publishes is <see cref="ValidateLabel"/>'s concern, not this.
    /// </summary>
    public static DateTimeOffset LabelEnd(DateTime date, int hourEnding, bool repeatFlag)
    {
        if (hourEnding is < 1 or > 24)
            throw new ErcotTimeException($"HE {hourEnding} on {date:yyyy-MM-dd} is outside 1..24.");

        var end = DateTime.SpecifyKind(date.Date.AddHours(hourEnding), DateTimeKind.Unspecified);
        var offset = repeatFlag ? Cst : end > DstStartWall(end.Year) && end <= DstEndWall(end.Year) ? Cdt : Cst;
        return new DateTimeOffset(end, offset);
    }

    /// <summary>
    /// Refuses a label the product does not publish (§3.2): HE outside 1..24; a DST flag anywhere but HE 2
    /// of the fall-back day; the product's ABSENT spring-forward label (<paramref name="springAbsentHour"/>:
    /// 3 for ASL, LF, WPP, DAM and the annual files; 2 for solar). Since the other spring label is the only
    /// one accepted, "both labels in one scope" is refused too.
    /// </summary>
    public static void ValidateLabel(DateTime date, int hourEnding, bool repeatFlag, int springAbsentHour, string what)
    {
        if (hourEnding is < 1 or > 24)
            throw new ErcotTimeException($"{what}: HE {hourEnding} on {date:yyyy-MM-dd} is outside 1..24.");
        if (repeatFlag && !(IsFallBack(date) && hourEnding == 2))
            throw new ErcotTimeException(
                $"{what}: a DST/repeated-hour flag on {date:yyyy-MM-dd} HE {hourEnding}, outside HE 2 of the fall-back day.");
        if (IsSpringForward(date) && hourEnding == springAbsentHour)
            throw new ErcotTimeException(
                $"{what}: HE {hourEnding} on the spring-forward day {date:yyyy-MM-dd}, a label this product does not publish " +
                $"(its absent spring label is HE {springAbsentHour:00}).");
    }

    /// <summary>
    /// The labels a product publishes for one Central day, in order: HE 1..24, without the product's
    /// absent spring label on SF, and with HE 2 Y after HE 2 N on FB when <paramref name="fallBackRepeat"/>
    /// (LFSA alone has no 25th hour, API §4.3).
    /// </summary>
    public static IEnumerable<HourLabel> DayLabels(DateTime day, int springAbsentHour, bool fallBackRepeat)
    {
        day = day.Date;
        var sf = IsSpringForward(day);
        var fb = IsFallBack(day);
        for (var he = 1; he <= 24; he++)
        {
            if (sf && he == springAbsentHour) continue;
            yield return new HourLabel(day, he, false);
            if (fb && fallBackRepeat && he == 2) yield return new HourLabel(day, 2, true);
        }
    }

    /// <summary>A UTC instant → Central wall-clock. Unambiguous in this direction (no lookup needed).</summary>
    public static DateTime ToCentralWall(DateTime utc)
    {
        utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        var y = utc.Year;
        // SF 02:00 CST = 08:00Z; FB 02:00 CDT = 07:00Z.
        var dstStartUtc = SpringForward(y).AddHours(8);
        var dstEndUtc = FallBack(y).AddHours(7);
        var offset = utc >= dstStartUtc && utc < dstEndUtc ? Cdt : Cst;
        return DateTime.SpecifyKind(utc + offset, DateTimeKind.Unspecified);
    }

    /// <summary>A UTC instant → Central <see cref="DateTimeOffset"/>.</summary>
    public static DateTimeOffset ToCentral(DateTime utc)
    {
        var wall = ToCentralWall(utc);
        var offset = TimeSpan.FromTicks(wall.Ticks - DateTime.SpecifyKind(utc, DateTimeKind.Utc).Ticks);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary><c>yyyy-MM-dd</c> (a DATE filter).</summary>
    public static string Date(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary><c>yyyy-MM-ddTHH:mm:ss</c> (a DATETIME filter: always with a time, never date-only).</summary>
    public static string Iso(DateTime d) => d.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Truncates to whole seconds (the document posted time, §3.3).</summary>
    public static DateTime TruncateToSecond(DateTime d) => new(d.Ticks - d.Ticks % TimeSpan.TicksPerSecond, d.Kind);
}
