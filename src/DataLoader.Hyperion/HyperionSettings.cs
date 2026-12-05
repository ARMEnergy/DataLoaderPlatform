using DataLoader.Core.Configuration;

namespace DataLoader.Hyperion;

/// <summary>
/// Hyperion loader settings, bound from <c>Loaders:Hyperion</c> via
/// <c>AddLoaderSettings&lt;HyperionSettings&gt;</c> (which also wires the <c>SEE_DB</c>
/// indirection). See docs/design/Hyperion.md §7.
/// </summary>
internal sealed class HyperionSettings : LoaderSettingsBase
{
    /// <summary>The vendor's fixed page size (a requested page_size is ignored).</summary>
    public const int VendorPageSize = 10_000;

    public HyperionSettings()
    {
        // The legacy loader ran strictly serially; the vendor's limits are undocumented.
        MaxConcurrentWorkUnits = 1;
        RetryCount = 3;
        RetryDelayMs = 5000;

        // ⚠ Must exceed a whole unit, not one page: a settled ProductionByWell month is ~100
        // pages at 12-40 s each (up to ~70 minutes), and HyperionSettingsTests asserts the
        // single-page worst case (HyperionHttp.WorstCaseSeconds) fits as well (the EIA lesson).
        WorkUnitTimeoutSeconds = 10_800;
    }

    /// <summary>Base URL without a trailing slash.</summary>
    public string BaseUrl { get; set; } = "https://hyperion.api.synmax.com/v3";

    /// <summary>
    /// The <c>access_key</c> header value. <c>"SEE_DB"</c> in appsettings; resolved at run time
    /// from <c>core.Param(LoaderName='Hyperion', ParamName='AccessKey')</c> or the environment
    /// override <c>DATALOADER_Loaders__Hyperion__AccessKey</c>.
    /// 🔒 Never in a log line or an exception message.
    /// </summary>
    public string AccessKey { get; set; } = "SEE_DB";

    /// <summary>Seconds for ONE HTTP attempt (inside the Polly policy, per attempt).</summary>
    public int HttpTimeoutSeconds { get; set; } = 300;

    /// <summary>Minimum spacing between request starts, loader-wide. The legacy loader slept 100 ms.</summary>
    public int RequestDelayMs { get; set; } = 250;

    /// <summary>A unit needing more pages than this fails rather than spinning (a settled PBW month is ~100).</summary>
    public int MaxPages { get; set; } = 150;

    /// <summary>Daily units (and intraday ones) are built only from this Central hour on.</summary>
    public int EarliestHourCentral { get; set; } = 5;

    /// <summary>The last Central hour in which the intraday (DailyProduction) unit is built.</summary>
    public int IntradayLastHourCentral { get; set; } = 20;

    /// <summary>
    /// Correction horizon for <see cref="HyperionMode.DailyWindow"/> endpoints:
    /// <c>[today−DaysBack, today]</c> is re-read once per Central day. A descriptor's
    /// <c>MinDaysBack</c> is a floor. Platform default for corrections: 10.
    /// </summary>
    public int DaysBack { get; set; } = 10;

    /// <summary>DailyProduction's window, <c>[today−IntradayDaysBack, today]</c> (legacy StartDaysBack 15).</summary>
    public int IntradayDaysBack { get; set; } = 15;

    /// <summary>
    /// ProductionByWell months <c>[M−ProductionHotMonths, M]</c> are re-read once a week; older
    /// months are settled (read once, by a backfill). Recent months fill in for 6+ months
    /// (2026-12-02: 2026-10 had 181k rows of a settled month's ~800k).
    /// </summary>
    public int ProductionHotMonths { get; set; } = 6;

    /// <summary>
    /// The first production month the vendor has (dbo's history starts 2018-01). A backfill
    /// month from here on must return rows - an empty answer fails it so it is retried, instead
    /// of being recorded done forever under its settled key. Earlier months may be empty.
    /// </summary>
    public DateTime ProductionHistoryStart { get; set; } = new(2018, 1, 1);

    /// <summary>
    /// ShortTermForecast: a vintage V dated before <c>M-01 + VintageCutoffDays</c> belongs to
    /// forecast month M; a later one is the NEXT month's vintage published early. Vintages are
    /// stamped around month end, sometimes on the 1st (dbo holds 2025-08-01, 2026-04-01 and
    /// 2026-09-01, each loaded for its own month), so the cutoff sits mid-month.
    /// </summary>
    public int VintageCutoffDays { get; set; } = 15;

    /// <summary>The weekday whose Central date keys the weekly ProductionByWell refresh.</summary>
    public DayOfWeek ProductionRefreshDay { get; set; } = DayOfWeek.Saturday;

    /// <summary>
    /// A targeted backfill: when BOTH are set, endpoints that support it ADD settled units over
    /// these Central dates (inclusive) — day chunks of <see cref="BackfillChunkDays"/> for
    /// date-windowed endpoints, whole months for ProductionByWell. Ship empty; set for one run
    /// with <c>DATALOADER_Loaders__Hyperion__BackfillFrom</c> / <c>__BackfillTo</c>.
    /// <para>
    /// ⚠ The loader deliberately ignores <c>LoaderRunContext.DateFrom/DateTo</c>: the host fills
    /// them on EVERY run from <c>Platform:DefaultDaysBackStart</c> (90), so honouring them would
    /// make every ordinary run a 91-day backfill (the GridStatusIO 2026-11-19 lesson).
    /// </para>
    /// </summary>
    public DateTime? BackfillFrom { get; set; }

    /// <inheritdoc cref="BackfillFrom"/>
    public DateTime? BackfillTo { get; set; }

    /// <summary>
    /// Endpoints (or table names) the backfill applies to; empty = every endpoint that supports
    /// one. Set as <c>DATALOADER_Loaders__Hyperion__BackfillEndpoints__0=productionbywell</c>.
    /// </summary>
    public List<string> BackfillEndpoints { get; set; } = new();

    /// <summary>Central days per backfill unit for date-windowed endpoints.</summary>
    public int BackfillChunkDays { get; set; } = 30;

    /// <summary>Fail a unit on a JSON field the generated registry does not know.</summary>
    public bool FailOnUnknownColumns { get; set; } = true;

    /// <summary>Rows per TVP merge call (the merge is an upsert, so splitting a unit is safe).</summary>
    public int BatchSize { get; set; } = 20_000;

    /// <summary>Per-endpoint enable switch (endpoint or table name); overrides the descriptor default.</summary>
    public Dictionary<string, bool> EndpointEnabled { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="endpoint"/> runs.</summary>
    public bool IsEnabled(HyperionEndpoint endpoint)
    {
        if (EndpointEnabled is not null)
            foreach (var (name, enabled) in EndpointEnabled)
                if (string.Equals(name, endpoint.Name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, endpoint.Table.Table, StringComparison.OrdinalIgnoreCase))
                    return enabled;
        return endpoint.EnabledByDefault;
    }

    /// <summary>Whether the backfill window applies to <paramref name="endpoint"/>.</summary>
    public bool BackfillApplies(HyperionEndpoint endpoint) =>
        endpoint.SupportsBackfill &&
        (BackfillEndpoints is null || BackfillEndpoints.Count == 0 ||
         BackfillEndpoints.Any(n => string.Equals(n, endpoint.Name, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(n, endpoint.Table.Table, StringComparison.OrdinalIgnoreCase)));
}
