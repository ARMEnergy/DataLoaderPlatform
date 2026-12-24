using System.Globalization;

namespace DataLoader.NUCORE;

/// <summary>What one intraday run found out about NuCore's System Dates.</summary>
/// <param name="Current">S: the current System Date, detected by probing PositionSummary.</param>
/// <param name="Prior">P: the latest System Date below S already stored in <c>dbo.PositionSummary</c>, if any.</param>
/// <param name="InGrace">True while S is newer than <c>PostRollGraceMinutes</c> since an intraday run first saw it.</param>
/// <param name="Probes">How many probe requests it took.</param>
/// <param name="FirstSeenUtc">When an earlier intraday run first recorded S; null if this run is the first.</param>
internal sealed record NucoreSystemDates(
    DateTime Current, DateTime? Prior, bool InGrace, int Probes, DateTime? FirstSeenUtc)
{
    /// <summary>True when this run also re-reads P.</summary>
    public bool ReadsPrior => InGrace && Prior is not null;
}

/// <summary>How an endpoint's intraday dates are chosen.</summary>
internal enum NucoreIntradayWindowKind
{
    /// <summary>S, plus P while in grace. The endpoint is keyed on the System Date.</summary>
    SystemDate,

    /// <summary>Every calendar date from S (from P while in grace) to tomorrow. RtHourlyPositions' flow dates.</summary>
    ThroughTomorrow,

    /// <summary>Every calendar date from S to today. TradeBlotterView's trade dates.</summary>
    ThroughToday
}

/// <summary>
/// The intraday windows and resume keys. Pure: no clock, no I/O, so every rule here is unit-tested.
/// </summary>
internal static class NucoreIntradayWindow
{
    /// <summary>
    /// The endpoints the intraday run can read. VarResults and Volatilities are deliberately absent
    /// (not needed intraday; Volatilities is heavy), and PositionDetails and
    /// SettlementPublicationIndexPrices have no System Date window at all.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, NucoreIntradayWindowKind> Supported =
        new Dictionary<string, NucoreIntradayWindowKind>(StringComparer.OrdinalIgnoreCase)
        {
            [NucoreDescriptors.PositionSummary]   = NucoreIntradayWindowKind.SystemDate,
            [NucoreDescriptors.PnlExplain]        = NucoreIntradayWindowKind.SystemDate,
            [NucoreDescriptors.ProductSpecCurves] = NucoreIntradayWindowKind.SystemDate,
            [NucoreDescriptors.CurveScalars]      = NucoreIntradayWindowKind.SystemDate,
            [NucoreDescriptors.RtHourlyPositions] = NucoreIntradayWindowKind.ThroughTomorrow,
            [NucoreDescriptors.TradeBlotterView]  = NucoreIntradayWindowKind.ThroughToday,
        };

    /// <summary>
    /// The order endpoints run in: what the dashboard reads first lands first, and ProductSpecCurves
    /// (the slowest, ~25 s) runs last.
    /// </summary>
    public static readonly IReadOnlyList<string> RunOrder = new[]
    {
        NucoreDescriptors.PositionSummary,
        NucoreDescriptors.PnlExplain,
        NucoreDescriptors.CurveScalars,
        NucoreDescriptors.RtHourlyPositions,
        NucoreDescriptors.TradeBlotterView,
        NucoreDescriptors.ProductSpecCurves,
    };

    /// <summary>The dates one endpoint reads this run, oldest first.</summary>
    public static IReadOnlyList<DateTime> DatesFor(NucoreIntradayWindowKind kind, NucoreSystemDates dates, DateTime today)
    {
        var s = dates.Current.Date;
        today = today.Date;

        switch (kind)
        {
            case NucoreIntradayWindowKind.SystemDate:
                return dates.ReadsPrior ? new[] { dates.Prior!.Value.Date, s } : new[] { s };

            case NucoreIntradayWindowKind.ThroughTomorrow:
                return Range(dates.ReadsPrior ? dates.Prior!.Value.Date : s, today.AddDays(1));

            case NucoreIntradayWindowKind.ThroughToday:
                return Range(s, today);

            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    /// <summary>
    /// The candidate System Dates, newest first: today if it is a weekday, then each earlier
    /// weekday. NuCore creates no System Date on a weekend; holidays need no calendar, because an
    /// empty probe simply moves on to the weekday before.
    /// </summary>
    public static IEnumerable<DateTime> ProbeCandidates(DateTime today, int maxSteps)
    {
        var day = today.Date;
        var taken = 0;
        var steps = Math.Max(1, maxSteps);

        while (taken < steps)
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                yield return day;
                taken++;
            }
            day = day.AddDays(-1);
        }
    }

    // ---------------------------------------------------------------------- resume keys

    /// <summary>The probe row's display. Constant, so the watchdog's display-based resolver can match it.</summary>
    public const string ProbeDisplay = "SystemDate";

    /// <summary>
    /// An endpoint unit's key. ⚠ Carries the run id, so nothing intraday ever settles, and it is
    /// recorded under the <c>NUCORE_Intraday</c> loader, so it can never make the daily run skip a
    /// unit: <c>core.usp_BeginLoadLog</c> decides "already loaded" on (loader, key).
    /// </summary>
    public static string UnitKey(string endpoint, DateTime date, Guid runId) =>
        $"{endpoint};date={Format(date)};run={runId:N}";

    /// <summary>
    /// The probe row's key. It records what this run found, which the status view and the next
    /// runs' grace check read: <c>SystemDate;s=2026-12-21;p=2026-12-18;grace=1;run=&lt;id&gt;</c>.
    /// </summary>
    public static string ProbeKey(NucoreSystemDates dates, Guid runId) =>
        $"{ProbeKeyPrefix(dates.Current)}p={(dates.Prior is { } p ? Format(p) : "none")};" +
        $"grace={(dates.ReadsPrior ? 1 : 0)};run={runId:N}";

    /// <summary>The probe row's key when detection failed: nothing was found to record.</summary>
    public static string FailedProbeKey(Guid runId) => $"{ProbeDisplay};run={runId:N}";

    /// <summary>The prefix every probe row that found <paramref name="systemDate"/> starts with.</summary>
    public static string ProbeKeyPrefix(DateTime systemDate) => $"{ProbeDisplay};s={Format(systemDate)};";

    private static string Format(DateTime date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTime[] Range(DateTime from, DateTime to)
    {
        if (to < from) return new[] { from };
        var days = (int)(to - from).TotalDays + 1;
        var result = new DateTime[days];
        for (var i = 0; i < days; i++) result[i] = from.AddDays(i);
        return result;
    }
}
