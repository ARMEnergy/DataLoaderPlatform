using System.Globalization;
using DataLoader.Core.Dispatcher;

namespace DataLoader.Misc.Vaisala;

/// <summary>
/// Vaisala time (design §3, API doc §5). Every vendor timestamp carries its offset, so it is parsed as
/// an INSTANT and stepped on the instant; only then is it expressed in US Central through Core's
/// <see cref="CentralTime"/> (the platform's one Central helper). A wall-clock <see cref="DateTime"/> is
/// never stepped: on 2025-11-02 that would repeat or skip an hour.
/// </summary>
public static class VaisalaTime
{
    /// <summary>The ONLY accepted vendor shape: whole seconds plus an explicit <c>±hh:mm</c> offset.</summary>
    public const string VendorFormat = "yyyy-MM-dd'T'HH:mm:sszzz";

    /// <summary><c>max_creation_time</c> is always sent as UTC with a literal <c>Z</c> (design §4).</summary>
    public const string BoundFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    public const string DateFormat = "yyyy-MM-dd";

    /// <summary>The only sample period whose hour-ending semantics were verified (design §3).</summary>
    public const int SamplePeriodSeconds = 3600;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// Strict parse. A value without an offset, or with fractional seconds, is refused: the first would
    /// change the instant (and so the key), the second could not be stored in <c>DATETIMEOFFSET(0)</c>
    /// without truncation, which could collapse two runs onto one key.
    /// </summary>
    public static bool TryParseVendor(string? text, out DateTimeOffset value) =>
        DateTimeOffset.TryParseExact(text, VendorFormat, Inv, DateTimeStyles.None, out value);

    /// <summary>The instant expressed in US Central (CST −06:00 / CDT −05:00).</summary>
    public static DateTimeOffset ToCentral(DateTimeOffset instant) => CentralTime.ToCentral(instant);

    /// <summary>A <see cref="DateTime"/> the platform documents as UTC (its Kind may be Unspecified).</summary>
    public static DateTimeOffset FromUtc(DateTime utc) => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    /// <summary>The loader's "today": the Central calendar date of <paramref name="utc"/>.</summary>
    public static DateOnly TodayCentral(DateTime utc) => DateOnly.FromDateTime(ToCentral(FromUtc(utc)).DateTime);

    /// <summary>
    /// Central midnight of <paramref name="day"/> as an instant. US transitions happen at 02:00, so midnight
    /// is never skipped or repeated; a zone where it were would be refused rather than guessed.
    /// </summary>
    public static DateTimeOffset CentralMidnight(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var zone = CentralTime.Zone;
        if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local))
            throw new InvalidOperationException($"Central midnight of {Format(day)} is not a unique instant");
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary><c>HourEndingAt[i] = start + i × 3600 s</c>, on the instant, then in Central (design §3).</summary>
    public static DateTimeOffset HourEnding(DateTimeOffset start, int index) =>
        ToCentral(start.AddSeconds((long)index * SamplePeriodSeconds));

    /// <summary><c>max_creation_time</c> text: UTC, whole seconds, <c>Z</c>.</summary>
    public static string FormatBound(DateTimeOffset bound) => bound.UtcDateTime.ToString(BoundFormat, Inv);

    public static string Format(DateOnly day) => day.ToString(DateFormat, Inv);

    /// <summary>A vendor-shaped rendering of an instant, for messages.</summary>
    public static string Format(DateTimeOffset instant) => instant.ToString(VendorFormat, Inv);

    /// <summary>
    /// Today's hourly hot token: the Central wall-clock hour of the slot WITH its offset (design §6),
    /// e.g. <c>2026-11-01T01-05:00</c>. The offset keeps the repeated fall-back hour (01:xx CDT, then
    /// 01:xx CST) as two tokens, so the second hourly run is not skipped as already loaded.
    /// </summary>
    public static string SlotHourToken(DateTime clockUtc) => ToCentral(FromUtc(clockUtc)).ToString("yyyy-MM-dd'T'HHzzz", Inv);

    /// <summary>The daily hot token: the Central date of the slot (design §6).</summary>
    public static string SlotDayToken(DateTime clockUtc) => ToCentral(FromUtc(clockUtc)).ToString(DateFormat, Inv);
}
