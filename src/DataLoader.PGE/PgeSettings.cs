using DataLoader.Core.Configuration;

namespace DataLoader.PGE;

/// <summary>
/// PGE settings, bound from <c>Loaders:PGE</c> via <c>AddLoaderSettings&lt;PgeSettings&gt;</c>.
/// See docs/design/PGE.md §11.
///
/// <para>⚠ Every list ships EMPTY as a class default: the configuration binder APPENDS to a pre-populated
/// list (the ICE lesson). <see cref="Validate"/> fails the run when a required list is empty.</para>
///
/// <para>The archive is public and anonymous: no credential, nothing through <c>SEE_DB</c>.</para>
/// </summary>
internal sealed class PgeSettings : LoaderSettingsBase
{
    /// <summary>The only <see cref="ForecastSource"/> built: JSON modes wait for the J0 contract (design §5.2, §15).</summary>
    public const string ArchiveSource = "Archive";

    /// <summary>
    /// The staging allowance in the unit budget (one stage call of ≤ ~1,900 rows). Sizes the fetch deadline only:
    /// 300 − 15 − 120 = 165 s, which must stay ≥ one request's worst case (4 × 30 + 35 = 155 s) so the deadline never
    /// cuts the last retry.
    /// </summary>
    public const int StageAllowanceSeconds = 15;

    public PgeSettings()
    {
        MaxConcurrentWorkUnits = 1;
        RetryCount = 3;
        RetryDelayMs = 5000;

        // ⚠ Must exceed (RetryCount+1) x HttpTimeoutSeconds + backoff + ApplyCommandTimeoutSeconds
        // (4 x 30 + 35 + 120 = 275 s shipped; the EIA lesson). See UnitBudgetSeconds.
        WorkUnitTimeoutSeconds = 300;
    }

    /// <summary>The PG&amp;E root, with or without a trailing slash.</summary>
    public string BaseUrl { get; set; } = "https://www.pge.com/";

    /// <summary>Endpoints to read (<c>storage</c>, <c>supplydemand</c>). Required.</summary>
    public List<string> EnabledEndpoints { get; set; } = new();

    public string UserAgent { get; set; } = "ARM-DataLoaderPlatform";

    /// <summary>Seconds for ONE HTTP attempt, enforced inside the retry policy.</summary>
    public int HttpTimeoutSeconds { get; set; } = 30;

    /// <summary>At least this long between two request STARTS, retries included (design §5.6: 2,000 ms).</summary>
    public int MinRequestIntervalMs { get; set; } = 2000;

    /// <summary>Largest decoded body, in bytes (256 KB; a 61-day S&amp;D body is ~8 KB).</summary>
    public long MaxResponseBytes { get; set; } = 256 * 1024;

    // ---- correction horizon (§5.3, §5.5; the platform default made explicit) ----------------------

    /// <summary>Platform default 10. Floors: storage 10, S&amp;D 2. The validator's gas-day window.</summary>
    public int DaysBack { get; set; } = 10;

    /// <summary>Platform default 10. Floors: storage 10, S&amp;D 2. A month settles once its last day ≤ T − this.</summary>
    public int SettledAfterDays { get; set; } = 10;

    /// <summary>The recent tier re-reads [T − this, T − 1] hourly (D−1 is released mid-morning; inventory later).</summary>
    public int RecentActualDays { get; set; } = 3;

    /// <summary>Central hours in which the first run reads the recent tier (7..23). Required.</summary>
    public List<int> RecentActualHoursCentral { get; set; } = new();

    /// <summary>The daily hot pass and the weekly audit run at the first run at or after this Central hour.</summary>
    public int CorrectionHourCentral { get; set; } = 13;

    /// <summary>The weekly audit re-reads [T − this, the last settled-eligible day] (0 disables it).</summary>
    public int AuditDays { get; set; } = 120;

    public DayOfWeek AuditDay { get; set; } = DayOfWeek.Sunday;

    /// <summary>S4: the first month of the actuals backfill.</summary>
    public DateTime ActualHistoryStart { get; set; } = new(2015, 1, 1);

    /// <summary>P4: build settled units for every month without a completed key.</summary>
    public bool FillSettledZone { get; set; } = true;

    /// <summary>Fill units per run (both endpoints together), oldest first. 0 disables the backfill.</summary>
    public int FillMaxUnitsPerRun { get; set; } = 4;

    // ---- forecasts (§5.2) -------------------------------------------------------------------------

    /// <summary>The forecast read covers T..T + this. Fixed at 3 by the apply's contract (4 gas days).</summary>
    public int ForecastDays { get; set; } = PgeDescriptors.ForecastDays;

    /// <summary><c>Archive</c> (ships). <c>Json</c> / <c>ArchiveWithJsonIdentity</c> wait for J0 and are refused.</summary>
    public string ForecastSource { get; set; } = ArchiveSource;

    // ---- writes ----------------------------------------------------------------------------------

    /// <summary>Shrink guard of the actuals apply (impossible while the label sequence is asserted; a defence).</summary>
    public decimal MaxDeleteFraction { get; set; } = 0.01m;

    public int StaleStageHours { get; set; } = 24;

    /// <summary>One apply. Must stay below <c>WorkUnitTimeoutSeconds</c>.</summary>
    public int ApplyCommandTimeoutSeconds { get; set; } = 120;

    // ---- post-run validation ---------------------------------------------------------------------

    public bool ValidateAfterRun { get; set; } = true;

    /// <summary>The validator's command timeout (design §8.4: 120 s; never ADO.NET's 30 s default).</summary>
    public int ValidationCommandTimeoutSeconds { get; set; } = 120;

    // ---- derived ---------------------------------------------------------------------------------

    public bool IsEnabled(PgeEndpoint endpoint) =>
        EnabledEndpoints is not null &&
        EnabledEndpoints.Any(n => string.Equals(n?.Trim(), endpoint.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Worst-case wall time of ONE unit (design §11): every HTTP attempt + backoff + the apply.</summary>
    public double UnitBudgetSeconds =>
        PgeHttp.WorstCaseSeconds(RetryCount, HttpTimeoutSeconds, RetryDelayMs) + Math.Max(0, ApplyCommandTimeoutSeconds);

    /// <summary>The fetch phase's own deadline (unit budget minus the stage allowance and the apply, ≥ 30 s; 0 without a unit timeout).</summary>
    public int FetchBudgetSeconds =>
        WorkUnitTimeoutSeconds > 0
            ? Math.Max(30, WorkUnitTimeoutSeconds - StageAllowanceSeconds - Math.Max(0, ApplyCommandTimeoutSeconds))
            : 0;

    /// <summary>Settings that make a run impossible or unsafe. An empty result means the run may proceed.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (EnabledEndpoints is null || EnabledEndpoints.Count == 0)
            errors.Add("EnabledEndpoints is empty");
        else
        {
            foreach (var name in EnabledEndpoints)
                if (PgeDescriptors.Find(name) is null)
                    errors.Add($"EnabledEndpoints names unknown endpoint '{name}' (known: {string.Join(", ", PgeDescriptors.All.Select(e => e.Name))})");

            var duplicates = EnabledEndpoints
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .GroupBy(n => n.Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();
            if (duplicates.Count > 0)
                errors.Add($"EnabledEndpoints lists {string.Join(", ", duplicates)} more than once");
        }

        if (RecentActualHoursCentral is null || RecentActualHoursCentral.Count == 0)
            errors.Add("RecentActualHoursCentral is empty");
        else if (RecentActualHoursCentral.Any(h => h is < 0 or > 23))
            errors.Add("RecentActualHoursCentral has an hour outside 0-23");

        if (!string.Equals(ForecastSource?.Trim(), ArchiveSource, StringComparison.OrdinalIgnoreCase))
            errors.Add($"ForecastSource '{ForecastSource}' is not built: only '{ArchiveSource}' ships until the J0 JSON contract " +
                       "is documented and J1 passes (design §5.2)");

        if (ForecastDays != PgeDescriptors.ForecastDays)
            errors.Add($"ForecastDays={ForecastDays} must be {PgeDescriptors.ForecastDays} (the forecast apply stores exactly T..T+3)");

        if (string.IsNullOrWhiteSpace(ConnectionString))
            errors.Add("ConnectionString is empty");

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            errors.Add($"BaseUrl '{BaseUrl}' is not an absolute https URL");

        if (string.IsNullOrWhiteSpace(UserAgent))
            errors.Add("UserAgent is empty");

        if (HttpTimeoutSeconds < 1) errors.Add($"HttpTimeoutSeconds={HttpTimeoutSeconds} must be at least 1");
        if (RetryCount < 0) errors.Add($"RetryCount={RetryCount} is negative");
        if (MinRequestIntervalMs < 0) errors.Add($"MinRequestIntervalMs={MinRequestIntervalMs} is negative");
        if (MaxResponseBytes < 1024) errors.Add($"MaxResponseBytes={MaxResponseBytes} is below 1024");
        if (DaysBack < 0) errors.Add($"DaysBack={DaysBack} is negative");
        if (SettledAfterDays < 0) errors.Add($"SettledAfterDays={SettledAfterDays} is negative");
        if (RecentActualDays < 1) errors.Add($"RecentActualDays={RecentActualDays} must be at least 1");
        if (CorrectionHourCentral is < 0 or > 23) errors.Add($"CorrectionHourCentral={CorrectionHourCentral} is outside 0-23");
        if (AuditDays < 0) errors.Add($"AuditDays={AuditDays} is negative");
        if (FillMaxUnitsPerRun < 0) errors.Add($"FillMaxUnitsPerRun={FillMaxUnitsPerRun} is negative");
        if (ActualHistoryStart.Year < 2000) errors.Add($"ActualHistoryStart={ActualHistoryStart:yyyy-MM-dd} is before 2000");
        if (MaxDeleteFraction is < 0m or > 1m) errors.Add($"MaxDeleteFraction={MaxDeleteFraction} is outside [0, 1]");
        if (StaleStageHours < 1) errors.Add($"StaleStageHours={StaleStageHours} must be at least 1");
        if (ApplyCommandTimeoutSeconds < 30) errors.Add($"ApplyCommandTimeoutSeconds={ApplyCommandTimeoutSeconds} is below 30");

        return errors;
    }
}
