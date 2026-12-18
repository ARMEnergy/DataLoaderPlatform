using DataLoader.Core.Dispatcher;

namespace DataLoader.Core.Time;

/// <summary>How a US Pacific wall-clock reading resolved against the rule table.</summary>
public enum UsPacificLocalKind
{
    /// <summary>PST, −08:00.</summary>
    Standard,

    /// <summary>PDT, −07:00.</summary>
    Daylight,

    /// <summary>The fall-back hour (01:00–01:59 on the 1st Sunday of November) happened twice: resolved to the EARLIER (PDT) instant.</summary>
    Ambiguous,

    /// <summary>The spring-forward gap (02:00–02:59 on the 2nd Sunday of March) does not exist: refused.</summary>
    Nonexistent,

    /// <summary>Before 2007-03-11 02:00, outside the rule table: refused.</summary>
    OutOfRange
}

/// <summary>
/// A US Pacific wall-clock reading resolved by <see cref="UsPacificTime"/>. <see cref="Instant"/> is null
/// when the reading was refused (<see cref="UsPacificLocalKind.Nonexistent"/> or
/// <see cref="UsPacificLocalKind.OutOfRange"/>).
/// </summary>
public readonly record struct UsPacificLocalResult(DateTime Local, DateTimeOffset? Instant, UsPacificLocalKind Kind)
{
    /// <summary>True when the reading has an instant (possibly the earlier of two, see <see cref="UsPacificLocalKind.Ambiguous"/>).</summary>
    public bool IsResolved => Instant is not null;

    /// <summary>True for the three kinds a caller should warn about: ambiguous, nonexistent, out of range.</summary>
    public bool NeedsWarning => Kind is UsPacificLocalKind.Ambiguous or UsPacificLocalKind.Nonexistent or UsPacificLocalKind.OutOfRange;

    /// <summary>The instant in US Central (the platform's <c>DATETIMEOFFSET(0)</c> zone), or null when refused.</summary>
    public DateTimeOffset? Central => Instant is { } i ? CentralTime.ToCentral(i) : null;

    /// <summary>A one-line explanation for a warning; null when the reading resolved plainly.</summary>
    public string? Warning => Kind switch
    {
        UsPacificLocalKind.Ambiguous =>
            $"Pacific stamp {Local:yyyy-MM-dd HH:mm:ss} lies in the fall-back hour (it happened twice); the earlier (PDT) instant was taken",
        UsPacificLocalKind.Nonexistent =>
            $"Pacific stamp {Local:yyyy-MM-dd HH:mm:ss} lies in the spring-forward gap (no such local time); refused",
        UsPacificLocalKind.OutOfRange =>
            $"Pacific stamp {Local:yyyy-MM-dd HH:mm:ss} is before {UsPacificTime.RuleTableStart:yyyy-MM-dd HH:mm}, outside the US 2007 rule table; refused",
        _ => null
    };
}

/// <summary>
/// US Pacific time by a FIXED RULE TABLE in code (the US 2007 rule), never by an operating-system time-zone
/// lookup. Vendor-agnostic: shared by every loader whose source publishes Pacific wall-clock stamps or
/// Pacific gas days (SoCalGas, PGE; <c>docs/design/SoCalGas.md</c> §3.1, decision SC6).
///
/// <para>⚠ Why not <see cref="TimeZoneInfo"/>: a silent dependency on OS time-zone data is what broke the
/// TCEnergy Alberta stamps (Windows still answers −07:00 for a province that moved to UTC-6 year-round).
/// A rule change here needs a code change, by design. And why not "Central − 2 h": Pacific and Central
/// switch at their own local 02:00, an hour apart in UTC, so on each DST night the gap is 1 h or 3 h for
/// an hour.</para>
///
/// <list type="table">
///   <item>Local stamp before 2007-03-11 02:00: <b>refused</b> (<see cref="UsPacificLocalKind.OutOfRange"/>).</item>
///   <item>From the 2nd Sunday of March 02:00 to the 1st Sunday of November 02:00: PDT, −07:00.</item>
///   <item>Otherwise: PST, −08:00.</item>
///   <item>The spring-forward gap, 02:00–02:59 on the 2nd Sunday of March: <b>refused</b>
///     (<see cref="UsPacificLocalKind.Nonexistent"/>).</item>
///   <item>The fall-back overlap, 01:00–01:59 on the 1st Sunday of November: the EARLIER instant (PDT),
///     flagged <see cref="UsPacificLocalKind.Ambiguous"/> so the caller warns.</item>
/// </list>
///
/// <para>The UTC → Pacific direction (a "vendor today", the Pacific date of an instant) is exact and has
/// no gap or overlap: daylight from the 2nd Sunday of March 10:00 UTC to the 1st Sunday of November
/// 09:00 UTC.</para>
/// </summary>
public static class UsPacificTime
{
    public static readonly TimeSpan Pst = TimeSpan.FromHours(-8);
    public static readonly TimeSpan Pdt = TimeSpan.FromHours(-7);

    /// <summary>The first local reading the table knows: the US 2007 rule's first transition.</summary>
    public static readonly DateTime RuleTableStart = new(2007, 3, 11, 2, 0, 0, DateTimeKind.Unspecified);

    /// <summary>The first UTC instant the table knows (2007-03-11 10:00 UTC = 02:00 PST).</summary>
    public static readonly DateTime RuleTableStartUtc = new(2007, 3, 11, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The local start of daylight time in <paramref name="year"/>: the 2nd Sunday of March, 02:00 (PST).</summary>
    public static DateTime DaylightStartLocal(int year) => NthSunday(year, 3, 2).AddHours(2);

    /// <summary>The local end of daylight time in <paramref name="year"/>: the 1st Sunday of November, 02:00 (PDT).</summary>
    public static DateTime DaylightEndLocal(int year) => NthSunday(year, 11, 1).AddHours(2);

    /// <summary>Resolves a Pacific wall-clock reading (its <see cref="DateTime.Kind"/> is ignored). Never throws.</summary>
    public static UsPacificLocalResult FromLocal(DateTime local)
    {
        var l = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);

        if (l < RuleTableStart)
            return new UsPacificLocalResult(l, null, UsPacificLocalKind.OutOfRange);

        var start = DaylightStartLocal(l.Year);
        var end = DaylightEndLocal(l.Year);

        if (l >= start && l < start.AddHours(1))
            return new UsPacificLocalResult(l, null, UsPacificLocalKind.Nonexistent);

        if (l >= end.AddHours(-1) && l < end)
            return new UsPacificLocalResult(l, new DateTimeOffset(l, Pdt), UsPacificLocalKind.Ambiguous);

        return l >= start.AddHours(1) && l < end
            ? new UsPacificLocalResult(l, new DateTimeOffset(l, Pdt), UsPacificLocalKind.Daylight)
            : new UsPacificLocalResult(l, new DateTimeOffset(l, Pst), UsPacificLocalKind.Standard);
    }

    /// <summary>The Pacific offset in force at a UTC instant. Throws before <see cref="RuleTableStartUtc"/>.</summary>
    public static TimeSpan OffsetAtUtc(DateTime utc)
    {
        var u = AsUtc(utc);
        if (u < RuleTableStartUtc)
            throw new ArgumentOutOfRangeException(nameof(utc), u,
                $"UsPacificTime: {u:yyyy-MM-dd HH:mm:ss} UTC is before the US 2007 rule table ({RuleTableStartUtc:yyyy-MM-dd HH:mm} UTC).");

        // Daylight from 02:00 PST (= 10:00 UTC) on the 2nd Sunday of March to 02:00 PDT (= 09:00 UTC) on the
        // 1st Sunday of November. In UTC these are unambiguous, so the direction has no gap and no overlap.
        var startUtc = DateTime.SpecifyKind(DaylightStartLocal(u.Year).AddHours(8), DateTimeKind.Utc);
        var endUtc = DateTime.SpecifyKind(DaylightEndLocal(u.Year).AddHours(7), DateTimeKind.Utc);
        return u >= startUtc && u < endUtc ? Pdt : Pst;
    }

    /// <summary>A UTC instant as a Pacific <see cref="DateTimeOffset"/> (wall clock + offset).</summary>
    public static DateTimeOffset FromUtc(DateTime utc)
    {
        var u = AsUtc(utc);
        return new DateTimeOffset(u, TimeSpan.Zero).ToOffset(OffsetAtUtc(u));
    }

    /// <summary>The Pacific wall-clock reading of an instant.</summary>
    public static DateTimeOffset FromInstant(DateTimeOffset instant) => FromUtc(instant.UtcDateTime);

    /// <summary>The Pacific calendar date of a UTC instant (a "vendor today", a Pacific report day).</summary>
    public static DateTime DateOf(DateTime utc) => FromUtc(utc).Date;

    /// <summary>The Pacific calendar date of an instant.</summary>
    public static DateTime DateOf(DateTimeOffset instant) => FromUtc(instant.UtcDateTime).Date;

    /// <summary>The <paramref name="n"/>th Sunday of a month, at midnight.</summary>
    public static DateTime NthSunday(int year, int month, int n)
    {
        var first = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var offset = ((int)DayOfWeek.Sunday - (int)first.DayOfWeek + 7) % 7;
        return first.AddDays(offset + 7 * (n - 1));
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
