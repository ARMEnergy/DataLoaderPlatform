namespace DataLoader.NUCORE;

/// <summary>
/// The intraday loader's own settings, bound from <c>Loaders:NUCORE_Intraday</c>.
///
/// <para>
/// Everything else - the API base URL, the key (<c>core.Param</c> <c>NUCORE</c>/<c>ApiKey</c>, so
/// there is still exactly one secret), the NUCORE connection string, paging and batching - comes
/// from <c>Loaders:NUCORE</c>, so the two loaders cannot drift apart. That is also why this is a
/// plain options class and not a <c>LoaderSettingsBase</c>: it has no <c>SEE_DB</c> values to
/// resolve.
/// </para>
/// </summary>
internal sealed class NucoreIntradaySettings
{
    public const string SectionName = "Loaders:" + NucoreIntradayModule.Id;

    /// <summary>
    /// The endpoints read intraday, from <see cref="NucoreIntradayWindow.Supported"/>; any other name
    /// is warned about and ignored.
    ///
    /// <para>⚠ EMPTY by default on purpose. The configuration binder APPENDS the appsettings list to
    /// a pre-filled one, so a default here could never be narrowed from config. The shipped list
    /// lives in appsettings.json.</para>
    /// </summary>
    public List<string> EnabledEndpoints { get; set; } = new();

    /// <summary>
    /// The most PositionSummary probes one run makes while looking for the current System Date,
    /// stepping back one weekday at a time from today. 7 covers a Monday after a four-day weekend
    /// with room to spare; finding nothing fails the run rather than guessing.
    /// </summary>
    public int ProbeMaxSteps { get; set; } = 7;

    /// <summary>
    /// For this long after an intraday run first sees a new System Date S, every run also re-reads
    /// the System Date before it (P). That gives the day NuCore just closed at least one read after
    /// its Date-Roll; without it, a Friday or a day before a holiday keeps its pre-roll copy for good
    /// (the daily run read 2026-12-18 for the last time before the roll that closed it). 0 = never.
    /// </summary>
    public int PostRollGraceMinutes { get; set; } = 180;

    /// <summary>
    /// Fail a PositionSummary day, before writing, when more than this percentage of its rows are
    /// exact repeats (a read taken during the Date-Roll). See <see cref="NucoreDoubledReadGuard"/>.
    /// </summary>
    public double DoubledReadMaxRepeatPercent { get; set; } = 20;

    /// <summary>Units of one endpoint read at the same time (S, P, and the RtHourly/TradeBlotter dates).</summary>
    public int MaxConcurrentWorkUnits { get; set; } = 4;

    /// <summary>
    /// Seconds before ONE HTTP attempt times out. Shorter than the daily's 300: an intraday unit is
    /// one day of one endpoint (ProductSpecCurves' ~50,000 rows take ~25 s in all), and the run has
    /// to finish inside its 10-minute slot.
    /// </summary>
    public int HttpTimeoutSeconds { get; set; } = 120;

    /// <summary>Retries after the first attempt, for 408/429/502/503/504 and timeouts.</summary>
    public int RetryCount { get; set; } = 2;

    /// <summary>
    /// Budget for one unit. ⚠ Must cover <c>(RetryCount + 1) × HttpTimeoutSeconds</c> (360 s
    /// shipped), or a unit is cancelled mid-retry and reported as a unit timeout instead of the
    /// vendor error behind it - the coupling that bit EIA.
    /// </summary>
    public int WorkUnitTimeoutSeconds { get; set; } = 420;

    /// <summary>The daily settings with this loader's overrides applied, on a copy.</summary>
    internal NucoreSettings ApplyTo(NucoreSettings daily)
    {
        var effective = daily.Copy();
        effective.MaxConcurrentWorkUnits = MaxConcurrentWorkUnits;
        effective.HttpTimeoutSeconds = HttpTimeoutSeconds;
        effective.RetryCount = RetryCount;
        effective.WorkUnitTimeoutSeconds = WorkUnitTimeoutSeconds;
        effective.DoubledReadMaxRepeatPercent = DoubledReadMaxRepeatPercent;
        return effective;
    }
}
