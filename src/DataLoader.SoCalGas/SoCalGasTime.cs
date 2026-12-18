using System.Globalization;
using DataLoader.Core.Dispatcher;
using DataLoader.Core.Time;

namespace DataLoader.SoCalGas;

/// <summary>
/// A vendor stamp (<c>Last updated</c>, <c>Last Published Date</c>): the published text, its Pacific
/// wall-clock reading, and its Central instant. A stamp NEVER fails a unit (design §3.1): an unparsable or
/// refused stamp keeps its text, has no instant, and carries a <see cref="Warning"/>.
/// </summary>
internal sealed record PacificStamp(string? Text, DateTime? Local, DateTimeOffset? Central, string? Warning)
{
    public static PacificStamp Missing(string what) => new(null, null, null, $"{what} stamp not found on the page");
}

/// <summary>
/// The loader's clock arithmetic (design §3). Central decides every key token and hour gate (the slot clock);
/// the Pacific date of the run START ("vendor today", T) decides every window. Pacific stamps go through
/// Core's <see cref="UsPacificTime"/> rule table, never an OS time-zone lookup and never "Central − 2 h".
/// </summary>
internal static class SoCalGasTime
{
    internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>The vendor's stamp suffix, in PST and PDT alike.</summary>
    public const string PctSuffix = "PCT";

    /// <summary>The Central wall-clock reading of a UTC instant.</summary>
    public static DateTime ToCentral(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), CentralTime.Zone);

    /// <summary>Central midnight of a Central date, in UTC.</summary>
    public static DateTime CentralToUtc(DateTime centralLocal) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(centralLocal, DateTimeKind.Unspecified), CentralTime.Zone);

    /// <summary>An instant as Central <c>DATETIMEOFFSET(0)</c>: Central offset, sub-second precision dropped (truncated, not rounded).</summary>
    public static DateTimeOffset ToCentralSecond(DateTimeOffset instant)
    {
        var central = CentralTime.ToCentral(instant);
        return new DateTimeOffset(central.Ticks - central.Ticks % TimeSpan.TicksPerSecond, central.Offset);
    }

    /// <summary><c>yyyy-MM-dd</c>: messages.</summary>
    public static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", Inv);

    /// <summary><c>yyyyMMdd</c>: key dates and daily run tokens.</summary>
    public static string Compact(DateTime date) => date.ToString("yyyyMMdd", Inv);

    /// <summary><c>yyyyMM</c>: month keys.</summary>
    public static string CompactMonth(DateTime date) => date.ToString("yyyyMM", Inv);

    /// <summary><c>yyyyMMddHH</c>: hourly tokens.</summary>
    public static string CompactHour(DateTime central) => central.ToString("yyyyMMddHH", Inv);

    /// <summary><c>yyyyMMddHHmm</c>: slot tokens and the <c>lp=</c> token.</summary>
    public static string CompactMinute(DateTime local) => local.ToString("yyyyMMddHHmm", Inv);

    /// <summary><c>yyyy-'W'ww</c>: the ISO week of a date (audit keys).</summary>
    public static string IsoWeek(DateTime date) =>
        $"{ISOWeek.GetYear(date).ToString("0000", Inv)}-W{ISOWeek.GetWeekOfYear(date).ToString("00", Inv)}";

    /// <summary>
    /// Parses <c>MM/dd/yyyy hh:mm AM PCT</c> (the suffix is the same in PST and PDT) and resolves it through
    /// the rule table. Never throws.
    /// </summary>
    public static PacificStamp ParsePct(string? text, string what)
    {
        if (string.IsNullOrWhiteSpace(text))
            return PacificStamp.Missing(what);

        var published = text.Trim();
        if (published.Length > SoCalGasDescriptors.StampTextMaxLength)
            published = published[..SoCalGasDescriptors.StampTextMaxLength];

        var core = published.EndsWith(" " + PctSuffix, StringComparison.Ordinal)
            ? published[..^(PctSuffix.Length + 1)].TrimEnd()
            : null;

        if (core is null ||
            !DateTime.TryParseExact(core, "MM/dd/yyyy hh:mm tt", Inv, DateTimeStyles.None, out var local))
            return new PacificStamp(published, null, null,
                $"{what} stamp '{SoCalGasHttp.Quote(published)}' is not 'MM/dd/yyyy hh:mm AM PCT'; stored as text only");

        var resolved = UsPacificTime.FromLocal(local);
        return new PacificStamp(published, local, resolved.Central is { } c ? ToCentralSecond(c) : null,
            resolved.Warning is { } w ? $"{what}: {w}" : null);
    }

    /// <summary>The first day of <paramref name="date"/>'s month.</summary>
    public static DateTime MonthStart(DateTime date) => new(date.Year, date.Month, 1);

    /// <summary>The last day of <paramref name="date"/>'s month.</summary>
    public static DateTime MonthEnd(DateTime date) => MonthStart(date).AddMonths(1).AddDays(-1);

    /// <summary>
    /// HotFrom (design §5.4): the first day of the oldest month NOT yet settled-eligible. A month is eligible
    /// once its last day ≤ <paramref name="today"/> − <paramref name="settledAfterDays"/>.
    /// </summary>
    public static DateTime HotFrom(DateTime today, int settledAfterDays)
    {
        var boundary = today.AddDays(-Math.Max(0, settledAfterDays)); // the newest day an eligible month may end on
        return boundary.AddDays(1).Day == 1 ? boundary.AddDays(1) : MonthStart(boundary);
    }
}
