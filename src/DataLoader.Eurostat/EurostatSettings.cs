using DataLoader.Core.Configuration;

namespace DataLoader.Eurostat;

/// <summary>
/// Eurostat settings, bound from <c>Loaders:Eurostat</c> via
/// <c>AddLoaderSettings&lt;EurostatSettings&gt;</c>. See docs/design/Eurostat.md §11.
///
/// <para>⚠ Every list ships EMPTY as a class default: the configuration binder APPENDS to a
/// pre-populated list (the ICE lesson), so a default here would be doubled by appsettings.
/// <see cref="Validate"/> fails the run when <see cref="EnabledDatasets"/> is empty.</para>
///
/// <para>There is deliberately NO <c>DaysBack</c> / <c>SettledAfterDays</c> (design §5.5, a written
/// deviation from the platform's 10/10 default): every changed release re-reads the dataset's whole
/// history, which is strictly wider than any date window, and the release token is the only
/// horizon knob. <c>DateFrom</c>/<c>DateTo</c> on the run context are ignored for the same reason.
/// The language is fixed to <c>EN</c> in code (U4); it is not a setting. The API is public, so
/// there is no credential and nothing here resolves through <c>SEE_DB</c>.</para>
/// </summary>
internal sealed class EurostatSettings : LoaderSettingsBase
{
    /// <summary>Upper bound for <see cref="MaxBodyMegabytes"/>: a body is held as one byte array.</summary>
    public const int MaxBodyMegabytesCeiling = 1024;

    /// <summary>
    /// The stage allowance in the unit budget (design §11): an estimate of the time to stage the
    /// largest dataset (~2.66M rows in 50,000-row batches). §13 item 9 measures it.
    /// </summary>
    public const int StageAllowanceSeconds = 300;

    public EurostatSettings()
    {
        // Serial on purpose: Eurostat asks clients for one extraction at a time (API §1).
        MaxConcurrentWorkUnits = 1;
        RetryCount = 3;
        RetryDelayMs = 5000;

        // ⚠ Must exceed the async wait + every HTTP attempt + backoff + staging + the apply
        // (≈ 3,335 s with the shipped values; the EIA lesson). See UnitBudgetSeconds.
        WorkUnitTimeoutSeconds = 3600;
    }

    /// <summary>The dissemination API root, with or without a trailing slash.</summary>
    public string BaseUrl { get; set; } = "https://ec.europa.eu/eurostat/api/dissemination/";

    /// <summary>
    /// Datasets to load (codes in <see cref="EurostatDescriptors"/>). Required. The RUN order is the
    /// descriptors' (§5.7: the small datasets never wait behind a 15-minute async wait), whatever
    /// the order here.
    /// </summary>
    public List<string> EnabledDatasets { get; set; } = new();

    /// <summary>Seconds for ONE data download attempt, enforced inside the retry policy. The 42 MB body took 31.8 s.</summary>
    public int HttpTimeoutSeconds { get; set; } = 300;

    /// <summary>Seconds for ONE probe attempt (the dataflow takes 0.3-0.5 s).</summary>
    public int ProbeTimeoutSeconds { get; set; } = 30;

    /// <summary>Wait between resends of the identical URL after a 413 ASYNCHRONOUS_RESPONSE (§3.4).</summary>
    public int AsyncRetryDelaySeconds { get; set; } = 45;

    /// <summary>Total async wait per unit before it fails as transient; the next slot retries (§3.4).</summary>
    public int AsyncMaxWaitSeconds { get; set; } = 900;

    /// <summary>Largest body accepted, in MB (6x the largest dataset). A larger body fails the unit.</summary>
    public int MaxBodyMegabytes { get; set; } = 256;

    /// <summary>Rows per <c>arm.usp_Stage_&lt;ds&gt;</c> call.</summary>
    public int StageBatchRows { get; set; } = 50_000;

    /// <summary>One apply: a whole dataset in one transaction (first load of ti/te ≈ 2.66M inserts).</summary>
    public int ApplyCommandTimeoutSeconds { get; set; } = 900;

    // ---- withdrawal guard (§7.5) ------------------------------------------------------------

    /// <summary>
    /// Cell withdrawals allowed per release, as a fraction of the live rows. Sent as the shared
    /// writer's <c>@MaxDeleteFraction</c>, which the apply uses as its cell cap.
    /// </summary>
    public decimal MaxCellWithdrawFraction { get; set; } = 0.01m;

    /// <summary>Period + Code withdrawals allowed per release (chdd's annual slide ≈ 2.2%, CF_NR ≈ 3.7%).</summary>
    public decimal MaxStructuralWithdrawFraction { get; set; } = 0.10m;

    /// <summary>Dataset codes whose apply may accept a release OLDER than the loaded one (one release only).</summary>
    public List<string> AllowOlderReleaseFor { get; set; } = new();

    // ---- reload and audit (§5.4) ----------------------------------------------------------

    /// <summary>Part of every key. Raising it reloads every dataset once at the next slot.</summary>
    public int ReloadEpoch { get; set; } = 1;

    /// <summary>
    /// The weekday of the weekly audit re-read, as a day name (<c>Saturday</c>). Empty or null turns
    /// the audit OFF. A string rather than <see cref="DayOfWeek"/>? so that a JSON <c>null</c> binds
    /// predictably.
    /// </summary>
    public string? AuditDayOfWeek { get; set; } = "Saturday";

    /// <summary>The Central hour of the audit slot (06:20 with the shipped cron).</summary>
    public int AuditHourCentral { get; set; } = 6;

    // ---- housekeeping and validation ------------------------------------------------------

    /// <summary>Stage tokens older than this are swept by the stage procedure.</summary>
    public int StaleStageHours { get; set; } = 24;

    /// <summary>A dataset behind its published release for longer than this is a validator finding (§8.3).</summary>
    public int StaleReleaseWarnHours { get; set; } = 30;

    /// <summary>Run the bounded <c>arm.usp_ValidateLoad</c> and the token-lag check after the run (observational).</summary>
    public bool ValidateAfterRun { get; set; } = true;

    /// <summary>The validator's command timeout (≥ 300 s, the Criterion rule).</summary>
    public int ValidationCommandTimeoutSeconds { get; set; } = 300;

    // ---- derived ------------------------------------------------------------------------------

    /// <summary>The configured audit weekday; null when the audit is off. Throws nothing (see <see cref="Validate"/>).</summary>
    public DayOfWeek? AuditDay =>
        !string.IsNullOrWhiteSpace(AuditDayOfWeek) &&
        Enum.TryParse<DayOfWeek>(AuditDayOfWeek.Trim(), ignoreCase: true, out var day) &&
        Enum.IsDefined(day)
            ? day
            : null;

    public long MaxBodyBytes => (long)Math.Clamp(MaxBodyMegabytes, 1, MaxBodyMegabytesCeiling) * 1024 * 1024;

    public bool IsEnabled(EurostatDatasetDescriptor dataset) =>
        EnabledDatasets is not null &&
        EnabledDatasets.Any(c => string.Equals(c?.Trim(), dataset.Code, StringComparison.OrdinalIgnoreCase));

    public bool AllowsOlderRelease(EurostatDatasetDescriptor dataset) =>
        AllowOlderReleaseFor is not null &&
        AllowOlderReleaseFor.Any(c => string.Equals(c?.Trim(), dataset.Code, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The worst-case wall time of one unit (design §11): the async wait + every download attempt at
    /// its full budget + backoff + the stage allowance + the apply. Must stay below
    /// <c>WorkUnitTimeoutSeconds</c>, or a unit that needs its retries is cancelled mid-way and the
    /// real vendor error is replaced by "work unit timed out" (the EIA lesson). A test pins it.
    /// </summary>
    public double UnitBudgetSeconds =>
        Math.Max(0, AsyncMaxWaitSeconds)
        + EurostatHttp.WorstCaseSeconds(RetryCount, HttpTimeoutSeconds, RetryDelayMs)
        + StageAllowanceSeconds
        + Math.Max(0, ApplyCommandTimeoutSeconds);

    /// <summary>
    /// The download phase's own deadline: <c>WorkUnitTimeoutSeconds</c> minus the stage allowance and
    /// the apply (2,400 s shipped), at least 60 s; 0 when there is no unit timeout. The 413 resends and the
    /// maintenance-page re-requests are loops <see cref="UnitBudgetSeconds"/> counts only once, so a long
    /// run of them could otherwise outlive the unit and fail as a generic "work unit timed out", hiding the
    /// real answer. When this fires, the unit fails naming the last answer (the reader's own deadline).
    /// </summary>
    public int DownloadBudgetSeconds =>
        WorkUnitTimeoutSeconds > 0
            ? Math.Max(60, WorkUnitTimeoutSeconds - StageAllowanceSeconds - Math.Max(0, ApplyCommandTimeoutSeconds))
            : 0;

    /// <summary>Settings that make a run impossible or unsafe. An empty result means the run may proceed.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (EnabledDatasets is null || EnabledDatasets.Count == 0)
            errors.Add("EnabledDatasets is empty");
        else
        {
            foreach (var code in EnabledDatasets)
                if (EurostatDescriptors.Find(code) is null)
                    errors.Add($"EnabledDatasets names unknown dataset '{code}' (known: " +
                               $"{string.Join(", ", EurostatDescriptors.All.Select(d => d.Code))})");

            var duplicates = EnabledDatasets
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .GroupBy(c => c.Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();
            if (duplicates.Count > 0)
                errors.Add($"EnabledDatasets lists {string.Join(", ", duplicates)} more than once");
        }

        if (AllowOlderReleaseFor is not null)
            foreach (var code in AllowOlderReleaseFor)
                if (EurostatDescriptors.Find(code) is null)
                    errors.Add($"AllowOlderReleaseFor names unknown dataset '{code}'");

        if (string.IsNullOrWhiteSpace(ConnectionString))
            errors.Add("ConnectionString is empty");

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            errors.Add($"BaseUrl '{BaseUrl}' is not an absolute https URL");

        if (HttpTimeoutSeconds < 1) errors.Add($"HttpTimeoutSeconds={HttpTimeoutSeconds} must be at least 1");
        if (ProbeTimeoutSeconds < 1) errors.Add($"ProbeTimeoutSeconds={ProbeTimeoutSeconds} must be at least 1");
        if (AsyncRetryDelaySeconds < 1) errors.Add($"AsyncRetryDelaySeconds={AsyncRetryDelaySeconds} must be at least 1");
        if (AsyncMaxWaitSeconds < 0) errors.Add($"AsyncMaxWaitSeconds={AsyncMaxWaitSeconds} is negative");
        if (RetryCount < 0) errors.Add($"RetryCount={RetryCount} is negative");

        if (MaxBodyMegabytes is < 1 or > MaxBodyMegabytesCeiling)
            errors.Add($"MaxBodyMegabytes={MaxBodyMegabytes} is outside [1, {MaxBodyMegabytesCeiling}]");

        if (StageBatchRows is < 1 or > 200_000)
            errors.Add($"StageBatchRows={StageBatchRows} is outside [1, 200000]");

        if (ApplyCommandTimeoutSeconds < 30)
            errors.Add($"ApplyCommandTimeoutSeconds={ApplyCommandTimeoutSeconds} is below 30");

        if (MaxCellWithdrawFraction is < 0m or > 1m)
            errors.Add($"MaxCellWithdrawFraction={MaxCellWithdrawFraction} is outside [0, 1]");
        if (MaxStructuralWithdrawFraction is < 0m or > 1m)
            errors.Add($"MaxStructuralWithdrawFraction={MaxStructuralWithdrawFraction} is outside [0, 1]");

        if (ReloadEpoch < 0) errors.Add($"ReloadEpoch={ReloadEpoch} is negative");

        if (!string.IsNullOrWhiteSpace(AuditDayOfWeek) && AuditDay is null)
            errors.Add($"AuditDayOfWeek '{AuditDayOfWeek}' is not a day name (use e.g. Saturday, or null to turn the audit off)");
        if (AuditHourCentral is < 0 or > 23)
            errors.Add($"AuditHourCentral={AuditHourCentral} is outside 0-23");

        if (StaleStageHours < 1) errors.Add($"StaleStageHours={StaleStageHours} must be at least 1");
        if (StaleReleaseWarnHours < 1) errors.Add($"StaleReleaseWarnHours={StaleReleaseWarnHours} must be at least 1");

        return errors;
    }
}
