using DataLoader.Core.Configuration;

namespace DataLoader.ERCOT;

/// <summary>
/// One vendor gap the operator has confirmed (design §5.9, §11.1): a scope ERCOT published short, or with
/// a hole, at EVERY source. Listing it lets the unit complete with a warning instead of failing on every
/// run. A support lever, never a guess: each entry names its report, its scope, what was observed and why.
/// </summary>
internal sealed class ErcotKnownVendorGap
{
    /// <summary>The report (an <c>EnabledReports</c> name: <c>wpp</c>, <c>sced</c>, <c>rtm-hubzone</c>, ...).</summary>
    public string Report { get; set; } = string.Empty;

    /// <summary>The operating/delivery day (ASL, DAM, SCED, the annual files).</summary>
    public DateTime? Date { get; set; }

    /// <summary>A forecast posting's wall-clock time, to the second (forecasts).</summary>
    public DateTime? PostedWall { get; set; }

    /// <summary>The second fall-back posting (<c>PostedRepeatFlag</c> 1); forecasts only.</summary>
    public bool PostedRepeatFlag { get; set; }

    /// <summary>Annual files: the delivery hour of a label absent at the source for every point.</summary>
    public int? Hour { get; set; }

    /// <summary>Annual RTM file: the delivery interval (1..4) of that label.</summary>
    public int? Interval { get; set; }

    /// <summary>Annual files: the repeated-hour flag of that label.</summary>
    public bool RepeatedHourFlag { get; set; }

    /// <summary>The rows the source actually serves for the scope (forecast posting, ASL day, DAM day).</summary>
    public int? ObservedRows { get; set; }

    /// <summary>SCED: the size (minutes) of the listed gap; the observed gap must be within a minute of it.</summary>
    public decimal? MaxGapMinutes { get; set; }

    /// <summary>
    /// SCED: where the listed gap starts, as the Central wall-clock of the last SCED run BEFORE it (the day's
    /// 00:00 for a gap at the start of the day). Matched to the minute: a gap elsewhere that day is not covered.
    /// </summary>
    public DateTime? GapStart { get; set; }

    /// <summary>Why it is a vendor gap, and where it was verified. Required.</summary>
    public string Reason { get; set; } = string.Empty;

    public override string ToString() =>
        $"{Report} {(Date is { } d ? d.ToString("yyyy-MM-dd") : PostedWall is { } p ? p.ToString("yyyy-MM-dd HH:mm:ss") + (PostedRepeatFlag ? " R" : string.Empty) : "?")}" +
        (Hour is { } h ? $" HE {h}" : string.Empty) + (Interval is { } i ? $" int {i}" : string.Empty) +
        (Hour is not null ? (RepeatedHourFlag ? " Y" : " N") : string.Empty) +
        (ObservedRows is { } r ? $" ({r} rows)" : string.Empty) + (MaxGapMinutes is { } g ? $" (gap {g} min{(GapStart is { } gs ? $" from {gs:HH:mm}" : string.Empty)})" : string.Empty);
}

/// <summary>
/// ERCOT settings, bound from <c>Loaders:ERCOT</c> via <c>AddLoaderSettings&lt;ErcotSettings&gt;</c> (which
/// wires the <c>SEE_DB</c> indirection). Design §11.1.
///
/// <para>⚠ Every list and dictionary ships EMPTY as a class default: the configuration binder APPENDS to a
/// pre-populated list (the ICE lesson). Per-report fill floors and caps fall back to the descriptor's
/// defaults (§5.11, §5.12) when a key is absent. <see cref="Validate"/> fails the run on an empty or
/// unknown <see cref="EnabledReports"/>.</para>
/// <para>🔒 <see cref="TokenUrl"/> (the whole Azure AD B2C URL: its query string carries the username,
/// password and client id) and <see cref="SubscriptionKey"/> are <c>SEE_DB</c> and resolve from
/// <c>core.Param</c>. Neither is ever logged or quoted in an exception message.</para>
/// </summary>
internal sealed class ErcotSettings : LoaderSettingsBase
{
    /// <summary>The data endpoint's silent page-size clamp (API §1.3).</summary>
    public const int VendorMaxPageSize = 2_000_000;

    public ErcotSettings()
    {
        MaxConcurrentWorkUnits = 2;
        RetryCount = 3;
        RetryDelayMs = 5000;

        // ⚠ Must exceed (RetryCount+1) × HttpTimeoutSeconds + backoff + ApplyCommandTimeoutSeconds
        // (4 × 300 + 35 + 900 = 2,135 s); a test pins it (the EIA lesson).
        WorkUnitTimeoutSeconds = 2400;
    }

    // ---- endpoints and secrets -------------------------------------------------------------------

    public string ApiBaseUrl { get; set; } = "https://api.ercot.com/api/public-reports/";

    /// <summary>🔒 The whole B2C token URL. <c>SEE_DB</c> → <c>core.Param('ERCOT','TokenUrl')</c>.</summary>
    public string TokenUrl { get; set; } = "SEE_DB";

    /// <summary>The subscription-key header NAME (not secret).</summary>
    public string SubscriptionKeyHeader { get; set; } = "Ocp-Apim-Subscription-Key";

    /// <summary>🔒 The subscription-key VALUE. <c>SEE_DB</c> → <c>core.Param('ERCOT','SubscriptionKey')</c>.</summary>
    public string SubscriptionKey { get; set; } = "SEE_DB";

    public string MisBaseUrl { get; set; } = "https://www.ercot.com/";

    public string DashboardUrl { get; set; } = "https://www.ercot.com/api/1/services/read/dashboards/fuel-mix.json";

    public string UserAgent { get; set; } = "ARM-DataLoaderPlatform";

    /// <summary>Reports to run (names in <see cref="ErcotReports"/>). Required.</summary>
    public List<string> EnabledReports { get; set; } = new();

    // ---- correction horizon (skill check 0; §5.10) ----------------------------------------------

    /// <summary>Platform default 10 (explicit in appsettings).</summary>
    public int DaysBack { get; set; } = 10;

    /// <summary>Platform default 10 (explicit in appsettings).</summary>
    public int SettledAfterDays { get; set; } = 10;

    // ---- request budget (§6, §4.2) -------------------------------------------------------------

    /// <summary>Paces every api.ercot.com send, retries included (80% of the observed ~30/min).</summary>
    public int RequestsPerMinute { get; set; } = 24;

    /// <summary>More 429s than this in one run STOP the run (something else spends the key).</summary>
    public int Max429PerRun { get; set; } = 20;

    /// <summary>The wait after a 429 without <c>Retry-After</c> (2 s; a test seam).</summary>
    public int RetryAfterDefaultMs { get; set; } = 2000;

    // ---- tiers and gates (§5) ------------------------------------------------------------------

    public int RecentHours { get; set; } = 3;
    public int ScedRecentHours { get; set; } = 3;
    public int RepairAfterMinutes { get; set; } = 120;
    public int CorrectionHourCentral { get; set; } = 8;
    public int AslFirstHourCentral { get; set; } = 6;
    public int AslDeadlineHourCentral { get; set; } = 12;
    public int DamFirstHourCentral { get; set; } = 12;
    public int DamDeadlineHourCentral { get; set; } = 17;
    public int ScedSettleHourCentral { get; set; } = 4;
    public int ScedMaxGapMinutes { get; set; } = 15;

    /// <summary>Corrections endpoints (ER5, §5.8). Required when <c>corrections</c> is enabled.</summary>
    public List<string> CorrectionsEndpoints { get; set; } = new();

    /// <summary>The delivery-date fallback window for an endpoint without a <c>priceCorrectionTime</c> range filter.</summary>
    public int CorrectionsFallbackDaysBack { get; set; } = 200;

    /// <summary>The weekly audit's weekday; null turns the audit off.</summary>
    public DayOfWeek? AuditDayOfWeek { get; set; } = DayOfWeek.Saturday;

    public int AuditHourCentral { get; set; } = 3;
    public int DamLmpAuditDays { get; set; } = 3;
    public int ScedAuditDays { get; set; } = 2;

    // ---- fill (P4, §5.11, §5.12) ---------------------------------------------------------------

    /// <summary>Per report; an absent key uses the descriptor default (§5.11).</summary>
    public Dictionary<string, DateTime> FillFrom { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per report; an absent key uses the descriptor default (§5.12). 0 stops that report's fill.</summary>
    public Dictionary<string, int> FillMaxUnitsPerRun { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A deferrable unit is not started once the run has lasted this long.</summary>
    public int RunSoftCapMinutes { get; set; } = 30;

    /// <summary>Central hours in which no deferrable unit starts (the DAM window). Class default EMPTY.</summary>
    public List<int> FillBlackoutHoursCentral { get; set; } = new();

    // ---- support levers ------------------------------------------------------------------------

    /// <summary>Confirmed vendor gaps (§5.9). Class default EMPTY.</summary>
    public List<ErcotKnownVendorGap> KnownVendorGaps { get; set; } = new();

    /// <summary>Per report: reviewed field additions the field-set check accepts (ER14).</summary>
    public Dictionary<string, List<string>> AllowedExtraFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Day mirrors' shrink guard (§7.4): 0, so any would-be tombstone refuses (51603).</summary>
    public decimal MaxDeleteFraction { get; set; }

    // ---- HTTP ----------------------------------------------------------------------------------

    /// <summary>One attempt. Must exceed the gateway's 240 s cut so its 499/504 arrives (§4.2).</summary>
    public int HttpTimeoutSeconds { get; set; } = 300;

    /// <summary>A 5xx/499 at least this long after sending, or a per-attempt timeout, is a SLOW failure.</summary>
    public int SlowFailureSeconds { get; set; } = 60;

    public int MisMinIntervalMs { get; set; } = 1000;

    // ---- writes --------------------------------------------------------------------------------

    public int StageBatchRows { get; set; } = 10_000;
    public int StaleStageHours { get; set; } = 24;
    public int ApplyCommandTimeoutSeconds { get; set; } = 900;

    // ---- validation ----------------------------------------------------------------------------

    public bool ValidateAfterRun { get; set; } = true;
    public int ValidationCommandTimeoutSeconds { get; set; } = 120;

    // ---- derived -------------------------------------------------------------------------------

    public bool IsEnabled(ErcotReport report) =>
        EnabledReports is not null &&
        EnabledReports.Any(n => string.Equals(n?.Trim(), report.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The fill floor of a report: the setting when present, else the descriptor default.</summary>
    public DateTime EffectiveFillFrom(ErcotReport report) =>
        FillFrom is not null && FillFrom.TryGetValue(report.Name, out var d) ? d.Date : report.DefaultFillFrom;

    /// <summary>The fill cap of a report: the setting when present, else the descriptor default.</summary>
    public int EffectiveFillMax(ErcotReport report) =>
        FillMaxUnitsPerRun is not null && FillMaxUnitsPerRun.TryGetValue(report.Name, out var n) ? Math.Max(0, n) : report.DefaultFillMax;

    public IReadOnlyCollection<string> ExtraFieldsFor(ErcotReport report) =>
        AllowedExtraFields is not null && AllowedExtraFields.TryGetValue(report.Name, out var l) && l is not null
            ? l
            : Array.Empty<string>();

    public bool AnyApiReportEnabled => ErcotReports.All.Any(r => r.Transport == ErcotTransport.Api && IsEnabled(r));

    /// <summary>Settings that make a run impossible or unsafe. Never includes a secret's value.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (EnabledReports is null || EnabledReports.Count == 0)
            errors.Add("EnabledReports is empty");
        else
            foreach (var name in EnabledReports)
                if (ErcotReports.Find(name) is null)
                    errors.Add($"EnabledReports names unknown report '{name}' (known: {string.Join(", ", ErcotReports.All.Select(r => r.Name))})");

        if (AnyApiReportEnabled)
        {
            if (IsUnresolved(TokenUrl))
                errors.Add("TokenUrl is empty or the unresolved SEE_DB sentinel (no core.Param(LoaderName='ERCOT', ParamName='TokenUrl') row)");
            else if (!Uri.TryCreate(TokenUrl, UriKind.Absolute, out var t) || t.Scheme != Uri.UriSchemeHttps)
                errors.Add("TokenUrl is not an absolute https URL (its value is not shown)");
            if (IsUnresolved(SubscriptionKey))
                errors.Add("SubscriptionKey is empty or the unresolved SEE_DB sentinel (no core.Param(LoaderName='ERCOT', ParamName='SubscriptionKey') row)");
            if (string.IsNullOrWhiteSpace(SubscriptionKeyHeader))
                errors.Add("SubscriptionKeyHeader is empty");
        }

        foreach (var (url, name) in new[] { (ApiBaseUrl, nameof(ApiBaseUrl)), (MisBaseUrl, nameof(MisBaseUrl)), (DashboardUrl, nameof(DashboardUrl)) })
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
                errors.Add($"{name} '{url}' is not an absolute https URL");

        if (string.IsNullOrWhiteSpace(ConnectionString)) errors.Add("ConnectionString is empty");
        if (RequestsPerMinute <= 0) errors.Add($"RequestsPerMinute={RequestsPerMinute} must be positive");
        if (Max429PerRun < 0) errors.Add($"Max429PerRun={Max429PerRun} is negative");
        if (HttpTimeoutSeconds <= 0) errors.Add($"HttpTimeoutSeconds={HttpTimeoutSeconds} must be positive");
        if (SlowFailureSeconds <= 0) errors.Add($"SlowFailureSeconds={SlowFailureSeconds} must be positive");
        // A per-attempt timeout at or below the slow threshold could never count as a slow failure, so the
        // circuit breaker (§4.2) would never open during an outage.
        if (HttpTimeoutSeconds > 0 && SlowFailureSeconds > 0 && HttpTimeoutSeconds <= SlowFailureSeconds)
            errors.Add($"HttpTimeoutSeconds={HttpTimeoutSeconds} must exceed SlowFailureSeconds={SlowFailureSeconds}, or a per-attempt timeout never counts toward the circuit breaker");
        if (DaysBack < 1 || SettledAfterDays < 2)
            errors.Add($"DaysBack={DaysBack} / SettledAfterDays={SettledAfterDays}: the hot tier needs SettledAfterDays >= 2");
        if (MaxDeleteFraction is < 0m or > 1m) errors.Add($"MaxDeleteFraction={MaxDeleteFraction} is outside [0, 1]");
        if (StageBatchRows < 1) errors.Add($"StageBatchRows={StageBatchRows} must be positive");
        if (RecentHours < 1 || ScedRecentHours < 1) errors.Add("RecentHours and ScedRecentHours must be at least 1");
        if (CorrectionHourCentral < RecentHours)
            errors.Add($"CorrectionHourCentral={CorrectionHourCentral} is below RecentHours={RecentHours}; the recent window would reach into the daily pass's days (§5.3.3)");
        foreach (var (h, name) in new[]
                 {
                     (CorrectionHourCentral, nameof(CorrectionHourCentral)), (AslFirstHourCentral, nameof(AslFirstHourCentral)),
                     (AslDeadlineHourCentral, nameof(AslDeadlineHourCentral)), (DamFirstHourCentral, nameof(DamFirstHourCentral)),
                     (DamDeadlineHourCentral, nameof(DamDeadlineHourCentral)), (ScedSettleHourCentral, nameof(ScedSettleHourCentral)),
                     (AuditHourCentral, nameof(AuditHourCentral))
                 })
            if (h is < 0 or > 23) errors.Add($"{name}={h} is outside 0-23");
        if (FillBlackoutHoursCentral is not null && FillBlackoutHoursCentral.Any(h => h is < 0 or > 23))
            errors.Add("FillBlackoutHoursCentral has an hour outside 0-23");

        if (ErcotReports.Find("corrections") is { } corr && IsEnabled(corr))
        {
            if (CorrectionsEndpoints is null || CorrectionsEndpoints.Count == 0)
                errors.Add("CorrectionsEndpoints is empty while 'corrections' is enabled");
            else
                foreach (var e in CorrectionsEndpoints)
                    if (ErcotCorrectionEndpoints.Find(e) is null)
                        errors.Add($"CorrectionsEndpoints names unknown endpoint '{e}' (known: {string.Join(", ", ErcotCorrectionEndpoints.All.Select(x => x.Name))})");
        }

        foreach (var key in FillFrom?.Keys ?? Enumerable.Empty<string>())
            if (ErcotReports.Find(key) is null) errors.Add($"FillFrom names unknown report '{key}'");
        foreach (var key in FillMaxUnitsPerRun?.Keys ?? Enumerable.Empty<string>())
            if (ErcotReports.Find(key) is null) errors.Add($"FillMaxUnitsPerRun names unknown report '{key}'");
        foreach (var key in AllowedExtraFields?.Keys ?? Enumerable.Empty<string>())
            if (ErcotReports.Find(key) is null) errors.Add($"AllowedExtraFields names unknown report '{key}'");

        foreach (var gap in KnownVendorGaps ?? new List<ErcotKnownVendorGap>())
            errors.AddRange(ValidateGap(gap));

        return errors;
    }

    private static IEnumerable<string> ValidateGap(ErcotKnownVendorGap gap)
    {
        var report = ErcotReports.Find(gap.Report);
        if (report is null)
        {
            yield return $"KnownVendorGaps entry names unknown report '{gap.Report}'";
            yield break;
        }

        if (string.IsNullOrWhiteSpace(gap.Reason))
            yield return $"KnownVendorGaps entry {gap} has no Reason";

        switch (report.Kind)
        {
            case ErcotReportKind.Forecast:
                if (gap.PostedWall is null || gap.ObservedRows is null)
                    yield return $"KnownVendorGaps entry {gap}: a forecast gap needs PostedWall and ObservedRows";
                break;
            case ErcotReportKind.Sced:
                if (gap.Date is null || gap.MaxGapMinutes is null || gap.GapStart is null)
                    yield return $"KnownVendorGaps entry {gap}: a SCED gap needs Date, GapStart and MaxGapMinutes";
                break;
            case ErcotReportKind.RtmHubZone:
                if (gap.Date is null || gap.Hour is null || gap.Interval is null)
                    yield return $"KnownVendorGaps entry {gap}: an RTM annual gap needs Date, Hour, Interval (and RepeatedHourFlag)";
                break;
            case ErcotReportKind.DamHubZone:
                if (gap.Date is null || gap.Hour is null)
                    yield return $"KnownVendorGaps entry {gap}: a DAM annual gap needs Date and Hour (and RepeatedHourFlag)";
                break;
            case ErcotReportKind.Asl:
            case ErcotReportKind.DamSpp:
            case ErcotReportKind.DamLmp:
                if (gap.Date is null || gap.ObservedRows is null)
                    yield return $"KnownVendorGaps entry {gap}: needs Date and ObservedRows";
                break;
            default:
                yield return $"KnownVendorGaps entry {gap}: report '{report.Name}' takes no vendor-gap entries";
                break;
        }
    }

    private static bool IsUnresolved(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim().Equals("SEE_DB", StringComparison.OrdinalIgnoreCase);
}
