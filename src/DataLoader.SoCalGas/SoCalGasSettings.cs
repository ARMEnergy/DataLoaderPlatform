using DataLoader.Core.Configuration;

namespace DataLoader.SoCalGas;

/// <summary>
/// SoCalGas settings, bound from <c>Loaders:SoCalGas</c> via <c>AddLoaderSettings&lt;SoCalGasSettings&gt;</c>.
/// See docs/design/SoCalGas.md §11.
///
/// <para>⚠ Every list ships EMPTY as a class default: the configuration binder APPENDS to a pre-populated
/// list (the ICE lesson), so a default here would be doubled by appsettings. <see cref="Validate"/> fails
/// the run when a required list is empty.</para>
///
/// <para>Both pages are public and anonymous: there is no credential and nothing resolves through
/// <c>SEE_DB</c>. The database uses integrated security.</para>
/// </summary>
internal sealed class SoCalGasSettings : LoaderSettingsBase
{
    /// <summary>
    /// The staging allowance in the unit budget (one stage call of ≤ ~6,000 rows). An estimate, used only to
    /// size the fetch deadline; the design's budget (§11) counts HTTP + backoff + apply.
    /// </summary>
    public const int StageAllowanceSeconds = 30;

    public SoCalGasSettings()
    {
        // Serial against a public utility bulletin board (design §5.6, §6).
        MaxConcurrentWorkUnits = 1;
        RetryCount = 3;
        RetryDelayMs = 5000;

        // ⚠ Must exceed (RetryCount+1) x HttpTimeoutSeconds + backoff + ApplyCommandTimeoutSeconds
        // (4 x 90 + 35 + 120 = 515 s shipped; the EIA lesson). See UnitBudgetSeconds.
        WorkUnitTimeoutSeconds = 600;
    }

    /// <summary>The Envoy root, with or without a trailing slash.</summary>
    public string BaseUrl { get; set; } = "https://www.socalgas-envoy.com/";

    /// <summary>Pages to read (<c>daily-operations</c>, <c>maintenance</c>). Required.</summary>
    public List<string> EnabledEndpoints { get; set; } = new();

    /// <summary>Sent on every request (the TCEnergy precedent).</summary>
    public string UserAgent { get; set; } = "ARM-DataLoaderPlatform";

    /// <summary>Seconds for ONE HTTP attempt, enforced inside the retry policy. The legacy saw 100 s maintenance timeouts.</summary>
    public int HttpTimeoutSeconds { get; set; } = 90;

    /// <summary>At least this long between two request STARTS, retries included (design §5.6: 2,000 ms).</summary>
    public int MinRequestIntervalMs { get; set; } = 2000;

    /// <summary>Largest decoded body per page name, in bytes. A missing name falls back to the descriptor (1 MB / 8 MB).</summary>
    public Dictionary<string, long> MaxResponseBytes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // ---- correction horizon (§5.5; the platform default made explicit) ---------------------------

    /// <summary>Platform default 10. Daily Operations floor 2; maintenance past days floor 10.</summary>
    public int DaysBack { get; set; } = 10;

    /// <summary>Platform default 10. Daily Operations floor 2; maintenance past days floor 10.</summary>
    public int SettledAfterDays { get; set; } = 10;

    /// <summary>The daily correction pass (and the vendor floor probe) runs at the first run at or after this Central hour.</summary>
    public int CorrectionHourCentral { get; set; } = 13;

    /// <summary>P4: build settled units for every page / month without a completed settled key.</summary>
    public bool FillSettledZone { get; set; } = true;

    /// <summary>Daily Operations fill pages per run, oldest first. 0 disables that backfill.</summary>
    public int OpsFillMaxUnitsPerRun { get; set; } = 20;

    /// <summary>Maintenance fill months per run, oldest first. 0 disables that backfill.</summary>
    public int MaintFillMaxUnitsPerRun { get; set; } = 2;

    // ---- maintenance ledger (§5.4) ----------------------------------------------------------------

    /// <summary>The forward window read on a new day or a new <c>Last Published Date</c> (the vendor default, 90).</summary>
    public int MaintenanceWindowDays { get; set; } = 90;

    /// <summary>Central hours in which the first run probes the ledger (one-day GET). Required when maintenance is enabled.</summary>
    public List<int> MaintenanceProbeHoursCentral { get; set; } = new();

    /// <summary>SC5: the first month of the maintenance current-view backfill.</summary>
    public DateTime MaintenanceHistoryStart { get; set; } = new(2015, 1, 1);

    /// <summary>The weekly audit re-reads [today − this, the last settled-eligible day] (0 disables it).</summary>
    public int MaintAuditDays { get; set; } = 90;

    /// <summary>The audit runs on this day, at the first run at or after <see cref="CorrectionHourCentral"/>.</summary>
    public DayOfWeek AuditDay { get; set; } = DayOfWeek.Sunday;

    /// <summary>
    /// Support runbook only: releases the ledger apply's empty-event guard (51603) by sending
    /// <c>@ShrinkExempt = 1</c>. A one-release setting; set it back to false afterwards.
    /// </summary>
    public bool AllowEmptyLedger { get; set; }

    // ---- writes ----------------------------------------------------------------------------------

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

    public bool IsEnabled(SoCalGasEndpoint endpoint) =>
        EnabledEndpoints is not null &&
        EnabledEndpoints.Any(n => string.Equals(n?.Trim(), endpoint.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The body cap for a page: the setting, else the descriptor's default.</summary>
    public long MaxBytesFor(SoCalGasEndpoint endpoint) =>
        MaxResponseBytes is not null && MaxResponseBytes.TryGetValue(endpoint.Name, out var v) && v > 0
            ? v
            : endpoint.DefaultMaxResponseBytes;

    /// <summary>
    /// Worst-case wall time of ONE unit (design §11): every HTTP attempt at its full budget + backoff + the
    /// apply. Must stay below <c>WorkUnitTimeoutSeconds</c>, or a unit that needs its retries is cancelled
    /// mid-way and the real vendor error is replaced by "work unit timed out" (the EIA lesson).
    /// </summary>
    public double UnitBudgetSeconds =>
        SoCalGasHttp.WorstCaseSeconds(RetryCount, HttpTimeoutSeconds, RetryDelayMs) + Math.Max(0, ApplyCommandTimeoutSeconds);

    /// <summary>
    /// The fetch phase's own deadline: <c>WorkUnitTimeoutSeconds</c> minus the stage allowance and the apply,
    /// at least 30 s; 0 when there is no unit timeout. When it fires, the unit fails naming the last answer.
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
                if (SoCalGasDescriptors.Find(name) is null)
                    errors.Add($"EnabledEndpoints names unknown endpoint '{name}' (known: " +
                               $"{string.Join(", ", SoCalGasDescriptors.All.Select(e => e.Name))})");

            var duplicates = EnabledEndpoints
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .GroupBy(n => n.Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();
            if (duplicates.Count > 0)
                errors.Add($"EnabledEndpoints lists {string.Join(", ", duplicates)} more than once");
        }

        if (IsEnabled(SoCalGasDescriptors.Maintenance))
        {
            if (MaintenanceProbeHoursCentral is null || MaintenanceProbeHoursCentral.Count == 0)
                errors.Add("MaintenanceProbeHoursCentral is empty");
            else if (MaintenanceProbeHoursCentral.Any(h => h is < 0 or > 23))
                errors.Add("MaintenanceProbeHoursCentral has an hour outside 0-23");
        }

        if (string.IsNullOrWhiteSpace(ConnectionString))
            errors.Add("ConnectionString is empty");

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            errors.Add($"BaseUrl '{BaseUrl}' is not an absolute https URL");

        if (string.IsNullOrWhiteSpace(UserAgent))
            errors.Add("UserAgent is empty");

        if (HttpTimeoutSeconds < 1) errors.Add($"HttpTimeoutSeconds={HttpTimeoutSeconds} must be at least 1");
        if (RetryCount < 0) errors.Add($"RetryCount={RetryCount} is negative");
        if (MinRequestIntervalMs < 0) errors.Add($"MinRequestIntervalMs={MinRequestIntervalMs} is negative");
        if (DaysBack < 0) errors.Add($"DaysBack={DaysBack} is negative");
        if (SettledAfterDays < 0) errors.Add($"SettledAfterDays={SettledAfterDays} is negative");
        if (CorrectionHourCentral is < 0 or > 23) errors.Add($"CorrectionHourCentral={CorrectionHourCentral} is outside 0-23");
        if (OpsFillMaxUnitsPerRun < 0) errors.Add($"OpsFillMaxUnitsPerRun={OpsFillMaxUnitsPerRun} is negative");
        if (MaintFillMaxUnitsPerRun < 0) errors.Add($"MaintFillMaxUnitsPerRun={MaintFillMaxUnitsPerRun} is negative");
        if (MaintenanceWindowDays is < 1 or > SoCalGasDescriptors.MaxLedgerDays)
            errors.Add($"MaintenanceWindowDays={MaintenanceWindowDays} is outside [1, {SoCalGasDescriptors.MaxLedgerDays}]");
        if (MaintAuditDays < 0) errors.Add($"MaintAuditDays={MaintAuditDays} is negative");
        if (MaintenanceHistoryStart.Year < 2000) errors.Add($"MaintenanceHistoryStart={MaintenanceHistoryStart:yyyy-MM-dd} is before 2000");
        if (StaleStageHours < 1) errors.Add($"StaleStageHours={StaleStageHours} must be at least 1");
        if (ApplyCommandTimeoutSeconds < 30) errors.Add($"ApplyCommandTimeoutSeconds={ApplyCommandTimeoutSeconds} is below 30");

        if (MaxResponseBytes is not null)
            foreach (var (name, bytes) in MaxResponseBytes)
            {
                if (SoCalGasDescriptors.Find(name) is null)
                    errors.Add($"MaxResponseBytes names unknown endpoint '{name}'");
                else if (bytes < 1024)
                    errors.Add($"MaxResponseBytes[{name}]={bytes} is below 1024");
            }

        return errors;
    }
}
