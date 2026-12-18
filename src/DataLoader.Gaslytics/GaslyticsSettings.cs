using DataLoader.Core.Configuration;

namespace DataLoader.Gaslytics;

/// <summary>
/// Gaslytics settings, bound from <c>Loaders:Gaslytics</c> via
/// <c>AddLoaderSettings&lt;GaslyticsSettings&gt;</c> (which wires the <c>SEE_DB</c> indirection).
/// See docs/design/Gaslytics.md §10.
///
/// <para>⚠ Every list ships EMPTY as a class default: the configuration binder APPENDS to a
/// pre-populated list (the ICE lesson), so a default here would be doubled by appsettings.
/// <see cref="Validate"/> fails the run when a required list is empty.</para>
/// </summary>
internal sealed class GaslyticsSettings : LoaderSettingsBase
{
    /// <summary>The vendor's maximum page size; 10001 answers 422 (API §2.4).</summary>
    public const int VendorMaxPageSize = 10_000;

    public GaslyticsSettings()
    {
        MaxConcurrentWorkUnits = 3;
        RetryCount = 3;
        RetryDelayMs = 5000;

        // ⚠ Must exceed (RetryCount+1) x HttpTimeoutSeconds + backoff (≈ 395 s) for ONE request,
        // and a whole unit is up to ~17 pages plus one apply (the EIA lesson; design §10).
        WorkUnitTimeoutSeconds = 1800;
    }

    /// <summary>Base URL, with or without a trailing slash.</summary>
    public string BaseUrl { get; set; } = "https://api.ci.spglobal.com/analytics/gas/na-gas/v1/";

    /// <summary>
    /// The raw <c>user:password</c>, Base64-encoded per request into <c>Authorization: Basic</c>.
    /// <c>"SEE_DB"</c> in appsettings; resolved from
    /// <c>core.Param(LoaderName='Gaslytics', ParamName='BasicCredential')</c>.
    /// 🔒 Never logged, in any form: the header's Base64 value IS the secret.
    /// </summary>
    public string BasicCredential { get; set; } = "SEE_DB";

    /// <summary>Endpoints to run (names in <see cref="GaslyticsDescriptors"/>). Required.</summary>
    public List<string> EnabledEndpoints { get; set; } = new();

    /// <summary>Rows per page. 10,000 is the vendor maximum; the default without it is 1,000.</summary>
    public int PageSize { get; set; } = VendorMaxPageSize;

    /// <summary>Seconds for ONE HTTP attempt, enforced inside the retry policy (per attempt).</summary>
    public int HttpTimeoutSeconds { get; set; } = 90;

    /// <summary>Client-side pace limit for every request this process sends. The vendor allows 10/s.</summary>
    public int MaxRequestsPerSecond { get; set; } = 5;

    // ---- correction horizon (§4.1, the platform default made explicit) -------------------------

    /// <summary>Platform default 10. The pipeline-flows Daily descriptor floor is 28 (§4.1).</summary>
    public int DaysBack { get; set; } = 10;

    /// <summary>Platform default 10. The pipeline-flows Daily descriptor floor is 21 (§4.1).</summary>
    public int SettledAfterDays { get; set; } = 10;

    /// <summary>Recent tier: D in [today−RecentDaysBack, today+ForwardDays], read every run.</summary>
    public int RecentDaysBack { get; set; } = 3;

    /// <inheritdoc cref="RecentDaysBack"/>
    public int ForwardDays { get; set; } = 2;

    /// <summary>The daily pass (Hot, aggregates, THR, audit) runs from this Central hour on.</summary>
    public int CorrectionHourCentral { get; set; } = 9;

    /// <summary>THR warm tier: [today−ThrHotDays, today−29], Daily THR rows, once a day.</summary>
    public int ThrHotDays { get; set; } = 90;

    /// <summary>Each settled day older than <see cref="ThrHotDays"/> is re-read once per cycle. 0 = audit off.</summary>
    public int AuditCycleDays { get; set; } = 182;

    /// <summary>The audit stays this many days inside the vendor's rolling window.</summary>
    public int VendorHistoryMarginDays { get; set; } = 30;

    /// <summary>P4: build settled units for every vendor-served settled scope without a completed key.</summary>
    public bool FillSettledZone { get; set; } = true;

    // ---- market balances (§4.2) ----------------------------------------------------------------

    /// <summary>Recent tier: [today−(BalancesRecentDays−1), open), read at <see cref="BalancesReadHoursCentral"/>.</summary>
    public int BalancesRecentDays { get; set; } = 400;

    /// <summary>Central hours of the recent balances read. Required.</summary>
    public List<int> BalancesReadHoursCentral { get; set; } = new();

    /// <summary>Frequencies loaded into arm (O5: Mako gets Daily only). Required.</summary>
    public List<string> BalancesFrequencies { get; set; } = new();

    /// <summary>The weekly full refresh starts at this year (balances history begins 2005-01-01).</summary>
    public DateTime BalancesHistoryStart { get; set; } = new(2005, 1, 1);

    /// <summary>The weekday of the weekly full balances refresh.</summary>
    public DayOfWeek FullRefreshDay { get; set; } = DayOfWeek.Saturday;

    /// <summary>The weekly refresh starts at this Central hour on <see cref="FullRefreshDay"/>.</summary>
    public int FullRefreshHourCentral { get; set; } = 10;

    // ---- forecast (§4.3) -----------------------------------------------------------------------

    /// <summary>A run STARTING at or after this Central hour fails if today's vintage is not published.</summary>
    public int ForecastDeadlineHourCentral { get; set; } = 10;

    // ---- writes (§6.3) -------------------------------------------------------------------------

    /// <summary>Shrink guard: the largest fraction of a scope's live keys one apply may tombstone.</summary>
    public decimal MaxDeleteFraction { get; set; } = 0.01m;

    /// <summary>Stage tokens older than this are swept by the stage procedure.</summary>
    public int StaleStageHours { get; set; } = 24;

    /// <summary>One apply (a ~105k-row day in one transaction). Must stay below <c>WorkUnitTimeoutSeconds</c>.</summary>
    public int ApplyCommandTimeoutSeconds { get; set; } = 600;

    // ---- request budget (P3, §5) ---------------------------------------------------------------

    /// <summary>HARD daily cap in <c>arm.ApiRequestBudget</c> (UTC day). 15,000 in the shadow, 18,000 after.</summary>
    public int DailyRequestBudget { get; set; } = 15_000;

    /// <summary>Fill units are not started once today's ledger has reached this.</summary>
    public int BackfillStopAtRequests { get; set; } = 12_000;

    /// <summary>Deferrable units are not started once this run has sent this many requests.</summary>
    public int RunRequestSoftCap { get; set; } = 450;

    // ---- post-run validation -------------------------------------------------------------------

    /// <summary>Run the bounded <c>arm.usp_ValidateLoad</c> after the endpoints (observational).</summary>
    public bool ValidateAfterRun { get; set; } = true;

    /// <summary>The validator's command timeout (≥ 300 s, the Criterion rule).</summary>
    public int ValidationCommandTimeoutSeconds { get; set; } = 300;

    // ---- derived ------------------------------------------------------------------------------

    /// <summary>The page size actually sent: clamped to [1, 10000].</summary>
    public int EffectivePageSize => Math.Clamp(PageSize, 1, VendorMaxPageSize);

    public bool IsEnabled(GaslyticsEndpoint endpoint) =>
        EnabledEndpoints is not null &&
        EnabledEndpoints.Any(n => string.Equals(n?.Trim(), endpoint.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Settings that make a run impossible or unsafe. Never includes a secret's value. An empty
    /// result means the run may proceed.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (EnabledEndpoints is null || EnabledEndpoints.Count == 0)
            errors.Add("EnabledEndpoints is empty");
        else
            foreach (var name in EnabledEndpoints)
                if (GaslyticsDescriptors.Find(name) is null)
                    errors.Add($"EnabledEndpoints names unknown endpoint '{name}' (known: " +
                               $"{string.Join(", ", GaslyticsDescriptors.All.Select(e => e.Name))})");

        var balancesEnabled = IsEnabled(GaslyticsDescriptors.MarketBalances);
        if (balancesEnabled && (BalancesFrequencies is null || BalancesFrequencies.Count == 0))
            errors.Add("BalancesFrequencies is empty");
        if (balancesEnabled && (BalancesReadHoursCentral is null || BalancesReadHoursCentral.Count == 0))
            errors.Add("BalancesReadHoursCentral is empty");
        if (BalancesReadHoursCentral is not null && BalancesReadHoursCentral.Any(h => h is < 0 or > 23))
            errors.Add("BalancesReadHoursCentral has an hour outside 0-23");

        if (string.IsNullOrWhiteSpace(BasicCredential) ||
            BasicCredential.Equals("SEE_DB", StringComparison.OrdinalIgnoreCase))
            errors.Add("BasicCredential is empty or the unresolved SEE_DB sentinel " +
                       "(no core.Param(LoaderName='Gaslytics', ParamName='BasicCredential') row)");

        if (string.IsNullOrWhiteSpace(ConnectionString))
            errors.Add("ConnectionString is empty");

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            errors.Add($"BaseUrl '{BaseUrl}' is not an absolute https URL");

        if (DailyRequestBudget <= 0)
            errors.Add($"DailyRequestBudget={DailyRequestBudget}: every request would be refused");

        if (MaxDeleteFraction is < 0m or > 1m)
            errors.Add($"MaxDeleteFraction={MaxDeleteFraction} is outside [0, 1]");

        if (BalancesRecentDays < 1) errors.Add($"BalancesRecentDays={BalancesRecentDays} must be at least 1");
        if (RecentDaysBack < 0) errors.Add($"RecentDaysBack={RecentDaysBack} is negative");
        if (ForwardDays < 0) errors.Add($"ForwardDays={ForwardDays} is negative");

        // Tier windows must stay disjoint (§4.1). Hot is [today−settle, today−RecentDaysBack−1] and the
        // settled band starts at today−settle−1, so a Recent window reaching past the settle horizon
        // would overlap the settled band and every run would fail to build its units.
        var settle = Math.Max(SettledAfterDays, GaslyticsWindows.FlowsMinSettledAfterDays);
        if (RecentDaysBack > settle)
            errors.Add($"RecentDaysBack={RecentDaysBack} reaches past the settle horizon of {settle} day(s) " +
                       "(max(SettledAfterDays, 21)); the Recent and Settled tiers would overlap");
        if (VendorHistoryMarginDays < 0)
            errors.Add($"VendorHistoryMarginDays={VendorHistoryMarginDays} is negative; the audit would read days " +
                       "the vendor no longer serves");

        return errors;
    }
}
