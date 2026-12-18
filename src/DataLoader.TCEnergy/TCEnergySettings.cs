using DataLoader.Core.Configuration;

namespace DataLoader.TCEnergy;

/// <summary>
/// TCEnergy settings, bound from <c>Loaders:TCEnergy</c> via
/// <c>AddLoaderSettings&lt;TCEnergySettings&gt;</c>. See docs/design/TCEnergy.md §11.
///
/// <para>⚠ Every list ships EMPTY as a class default: the configuration binder APPENDS to a
/// pre-populated list (the ICE lesson), so a default here would be doubled by appsettings.
/// <see cref="Validate"/> fails the run when a required list is empty.</para>
///
/// <para>All four feeds are public and anonymous, so there is no credential and nothing here
/// resolves through <c>SEE_DB</c>. The database uses integrated security.</para>
/// </summary>
internal sealed class TCEnergySettings : LoaderSettingsBase
{
    /// <summary>
    /// The staging allowance in the unit budget: a unit stages at most ~7 batches of 10,000 rows
    /// (the DOP history file). An estimate, used only to size the download deadline.
    /// </summary>
    public const int StageAllowanceSeconds = 35;

    public TCEnergySettings()
    {
        // Small public endpoints: fair use (design §5.7).
        MaxConcurrentWorkUnits = 2;
        RetryCount = 3;
        RetryDelayMs = 5000;

        // ⚠ Must exceed (RetryCount+1) x HttpTimeoutSeconds + backoff + the staging allowance +
        // ApplyCommandTimeoutSeconds (4 x 60 + 35 + 35 + 120 = 430 s shipped; the EIA lesson). See UnitBudgetSeconds.
        WorkUnitTimeoutSeconds = 600;
    }

    /// <summary>API Gateway root for <c>gdsr</c> and <c>chart/csv</c>, with or without a trailing slash.</summary>
    public string AwsBaseUrl { get; set; } = "https://f51561ras5.execute-api.us-west-2.amazonaws.com/production/";

    /// <summary>IIS root for the DOP JSON and its history file, with or without a trailing slash.</summary>
    public string WebBaseUrl { get; set; } = "https://www.tccustomerexpress.com/";

    /// <summary>Endpoints to run (names in <see cref="TCEnergyEndpoints"/>). Required.</summary>
    public List<string> EnabledEndpoints { get; set; } = new();

    /// <summary>Sent on every request. Accepted by both hosts (design §13a item 12).</summary>
    public string UserAgent { get; set; } = "ARM-DataLoaderPlatform";

    /// <summary>Seconds for ONE HTTP attempt, enforced inside the retry policy (per attempt).</summary>
    public int HttpTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Largest body accepted per endpoint name, in bytes (design §11: ≥ 20× the observed sizes).
    /// A missing name falls back to the descriptor's default. A dictionary binds by key (no append).
    /// </summary>
    public Dictionary<string, long> MaxResponseBytes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // ---- GDSR correction horizon (§5.2; the platform default made explicit) ----------------------

    /// <summary>Platform default 10. The GDSR descriptor floor is 2 (v3 is final by D+1 ~16:02 UTC).</summary>
    public int DaysBack { get; set; } = 10;

    /// <summary>Platform default 10. The GDSR descriptor floor is 2, so v1/v2 can never be frozen.</summary>
    public int SettledAfterDays { get; set; } = 10;

    /// <summary>The first gas day the vendor serves (2021-09-09 answers 502; API §3.6).</summary>
    public DateTime GdsrHistoryStart { get; set; } = new(2021, 9, 10);

    /// <summary>P4: build settled units for every gas day without a completed settled key.</summary>
    public bool FillSettledZone { get; set; } = true;

    /// <summary>Fill units per run, oldest first. 0 disables the backfill.</summary>
    public int FillMaxUnitsPerRun { get; set; } = 100;

    /// <summary>Gas days the vendor never serves (a confirmed permanent hole): excluded from the fill.</summary>
    public List<DateTime> GdsrKnownMissingDays { get; set; } = new();

    // ---- DOP history file and chart (§5.4, §5.5) -------------------------------------------------

    /// <summary>The history file is read once a day, at the first run at or after this Central hour.</summary>
    public int DopHistoryHourCentral { get; set; } = 11;

    /// <summary>Central hours of the chart reads ([7, 13, 19] shipped). Required when the chart is enabled.</summary>
    public List<int> ChartReadHoursCentral { get; set; } = new();

    /// <summary>The chart's first day must be at least this many days before today (the 39-day revision lag).</summary>
    public int ChartMinPastDays { get; set; } = 45;

    /// <summary>TC10: let the chart apply tombstone gas days after a SHORTER forward window (one release only).</summary>
    public bool ChartAllowHorizonShrink { get; set; }

    // ---- writes ----------------------------------------------------------------------------------

    /// <summary>Rows per stage call (the history file stages ~65k rows in ~7 calls).</summary>
    public int StageBatchRows { get; set; } = 10_000;

    /// <summary>Stage tokens older than this are swept by the stage procedure.</summary>
    public int StaleStageHours { get; set; } = 24;

    /// <summary>One apply. Must stay below <c>WorkUnitTimeoutSeconds</c>.</summary>
    public int ApplyCommandTimeoutSeconds { get; set; } = 120;

    // ---- post-run validation ---------------------------------------------------------------------

    /// <summary>Run the bounded <c>arm.usp_ValidateLoad</c> after the run (observational).</summary>
    public bool ValidateAfterRun { get; set; } = true;

    /// <summary>The validator's command timeout (design §8.5: 120 s; never ADO.NET's 30 s default).</summary>
    public int ValidationCommandTimeoutSeconds { get; set; } = 120;

    // ---- derived ---------------------------------------------------------------------------------

    public bool IsEnabled(string endpointName) =>
        EnabledEndpoints is not null &&
        EnabledEndpoints.Any(n => string.Equals(n?.Trim(), endpointName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The body cap for an endpoint: the setting, else the descriptor's default.</summary>
    public long MaxBytesFor(TCEnergyEndpoint endpoint) =>
        MaxResponseBytes is not null && MaxResponseBytes.TryGetValue(endpoint.Name, out var v) && v > 0
            ? v
            : endpoint.DefaultMaxResponseBytes;

    /// <summary>
    /// Worst-case wall time of ONE unit: every HTTP attempt at its full budget + backoff + the stage
    /// allowance + the apply. Must stay below <c>WorkUnitTimeoutSeconds</c>, or a unit that needs its
    /// retries is cancelled mid-way and the real vendor error is replaced by "work unit timed out"
    /// (the EIA lesson).
    /// </summary>
    public double UnitBudgetSeconds =>
        TCEnergyHttp.WorstCaseSeconds(RetryCount, HttpTimeoutSeconds, RetryDelayMs)
        + StageAllowanceSeconds
        + Math.Max(0, ApplyCommandTimeoutSeconds);

    /// <summary>
    /// The fetch phase's own deadline: <c>WorkUnitTimeoutSeconds</c> minus the stage allowance and the
    /// apply, at least 30 s; 0 when there is no unit timeout. When it fires, the unit fails naming the
    /// last answer instead of a generic "work unit timed out".
    /// </summary>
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
                if (TCEnergyEndpoints.Find(name) is null)
                    errors.Add($"EnabledEndpoints names unknown endpoint '{name}' (known: " +
                               $"{string.Join(", ", TCEnergyEndpoints.All.Select(e => e.Name))})");

            var duplicates = EnabledEndpoints
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .GroupBy(n => n.Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();
            if (duplicates.Count > 0)
                errors.Add($"EnabledEndpoints lists {string.Join(", ", duplicates)} more than once");
        }

        if (IsEnabled(TCEnergyEndpoints.Chart.Name))
        {
            if (ChartReadHoursCentral is null || ChartReadHoursCentral.Count == 0)
                errors.Add("ChartReadHoursCentral is empty");
            else if (ChartReadHoursCentral.Any(h => h is < 0 or > 23))
                errors.Add("ChartReadHoursCentral has an hour outside 0-23");
        }

        if (string.IsNullOrWhiteSpace(ConnectionString))
            errors.Add("ConnectionString is empty");

        foreach (var (url, name) in new[] { (AwsBaseUrl, nameof(AwsBaseUrl)), (WebBaseUrl, nameof(WebBaseUrl)) })
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                errors.Add($"{name} '{url}' is not an absolute https URL");

        if (string.IsNullOrWhiteSpace(UserAgent))
            errors.Add("UserAgent is empty");

        if (HttpTimeoutSeconds < 1) errors.Add($"HttpTimeoutSeconds={HttpTimeoutSeconds} must be at least 1");
        if (RetryCount < 0) errors.Add($"RetryCount={RetryCount} is negative");
        if (DaysBack < 0) errors.Add($"DaysBack={DaysBack} is negative");
        if (SettledAfterDays < 0) errors.Add($"SettledAfterDays={SettledAfterDays} is negative");
        if (FillMaxUnitsPerRun < 0) errors.Add($"FillMaxUnitsPerRun={FillMaxUnitsPerRun} is negative");
        if (GdsrHistoryStart.Date < TCEnergyEndpoints.GdsrVendorHistoryStart)
            errors.Add($"GdsrHistoryStart={TCEnergyTime.Iso(GdsrHistoryStart)} is before the vendor's first gas day " +
                       $"{TCEnergyTime.Iso(TCEnergyEndpoints.GdsrVendorHistoryStart)} (502 before it)");
        if (DopHistoryHourCentral is < 0 or > 23)
            errors.Add($"DopHistoryHourCentral={DopHistoryHourCentral} is outside 0-23");
        if (ChartMinPastDays < 0) errors.Add($"ChartMinPastDays={ChartMinPastDays} is negative");
        if (StageBatchRows is < 1 or > 100_000) errors.Add($"StageBatchRows={StageBatchRows} is outside [1, 100000]");
        if (StaleStageHours < 1) errors.Add($"StaleStageHours={StaleStageHours} must be at least 1");
        if (ApplyCommandTimeoutSeconds < 30)
            errors.Add($"ApplyCommandTimeoutSeconds={ApplyCommandTimeoutSeconds} is below 30");

        if (MaxResponseBytes is not null)
            foreach (var (name, bytes) in MaxResponseBytes)
            {
                if (TCEnergyEndpoints.Find(name) is null)
                    errors.Add($"MaxResponseBytes names unknown endpoint '{name}'");
                else if (bytes < 1024)
                    errors.Add($"MaxResponseBytes[{name}]={bytes} is below 1024");
            }

        return errors;
    }
}
