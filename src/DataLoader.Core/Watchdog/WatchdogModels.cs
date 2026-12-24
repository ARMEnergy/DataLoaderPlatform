namespace DataLoader.Core.Watchdog;

/// <summary>
/// A loader's most recent run start, as recorded in
/// <c>core.LoaderRun_Summary</c>.
///
/// <para>⚠ <c>LastStartCentral</c> is US CENTRAL, not UTC — production's
/// <c>usp_CompleteLoaderRun</c> converts before storing. The name says so
/// because mixing it with a UTC clock reports the entire platform overdue.</para>
///
/// <para><see cref="LastSuccessStartCentral"/> is the start of the most recent run with
/// <c>Success = 1</c> (also CENTRAL), or null when the loader has no successful run on
/// record. Only <see cref="WatchdogLoaderSettings.GapFromLastSuccess"/> loaders read it.</para>
/// </summary>
public sealed record LoaderLastRun(string LoaderName, DateTime LastStartCentral, DateTime? LastSuccessStartCentral = null);

/// <summary>
/// A <c>core.LoaderRun</c> row that never closed. Its timestamp IS UTC — a
/// different table with a different convention from <see cref="LoaderLastRun"/>.
///
/// <para><see cref="LoaderName"/> is the loader the run was for, or null when that
/// cannot be known. <c>core.LoaderRun</c> has no name column; production's
/// <c>usp_BeginLoadLog</c> inserts the <c>core.LoaderRun_Summary</c> row (with
/// <c>LoaderName</c>) when the run's FIRST work unit begins, long before
/// <c>usp_CompleteLoaderRun</c>, so a killed run normally has one; the run's first
/// <c>core.LoadLog</c> row is the fallback. A run killed before its first unit has
/// neither and stays nameless. That summary row is one per run, so a multi-loader run
/// (never scheduled in production) is named after its first loader only.</para>
/// </summary>
public sealed record StuckRun(Guid RunId, DateTime StartedAtUtc, string? HostName, string? LoaderName = null);

/// <summary>
/// A run that recorded <c>Success = 0</c>. Timestamp is Central.
///
/// <para><see cref="UnresolvedUnits"/> is how many of this run's failed work units still
/// have NO later successful <c>core.LoadLog</c> row, per
/// <see cref="Watchdog.WatchdogFailureResolver"/>. When
/// <see cref="WatchdogSettings.SkipAlertIfResolved"/> is off, nothing is evaluated and
/// this equals <see cref="UnitsFailed"/> — "unresolved" here means "not checked", not
/// "confirmed still broken", which is exactly the pre-feature behaviour.</para>
///
/// <para><see cref="RunId"/> is the <c>core.LoaderRun</c> GUID — the identity of the
/// persisted <c>FAILED|&lt;RunId&gt;</c> finding (see <see cref="WatchdogFindingMapper"/>).
/// Not shown in the email.</para>
/// </summary>
public sealed record RecentFailure(
    Guid RunId, string LoaderName, DateTime StartTimeCentral, int UnitsFailed, int UnitsTotal, int UnresolvedUnits);

/// <summary>How one attempt of a post-run step ended, as read from <c>core.AdditionalProcesses_Log</c>.</summary>
public enum AddProcOutcome
{
    /// <summary><c>IsComplete = 1</c>.</summary>
    Succeeded,

    /// <summary><c>IsComplete = 0</c>: the chain caught the error and recorded it.</summary>
    Failed,

    /// <summary>
    /// No outcome recorded (<c>EndTime</c> NULL) although the run has closed: the chain itself
    /// died around this step. Causes: the pre-2026-12-01 proc's 3930 on a doomed
    /// transaction (Criterion, Platts, EvolutionMarkets, ICE), the host's chain timeout,
    /// or a lost connection. An attempt whose run is still open is in progress, or STUCK's
    /// business, and is never read.
    /// </summary>
    Aborted
}

/// <summary>
/// One row of <c>core.AdditionalProcesses_Log</c> within the look-back.
/// <see cref="StartTimeCentral"/> is CENTRAL (the proc stamps it with <c>GETDATE()</c> on a
/// Central server). <see cref="RunId"/> is the <c>core.LoaderRun</c> GUID, or null when the
/// row's run cannot be found.
/// </summary>
public sealed record AddProcAttempt(
    int StepId, string LoaderName, string ProcessText, DateTime StartTimeCentral,
    AddProcOutcome Outcome, string? ErrorMessage, Guid? RunId);

/// <summary>
/// One post-run step with at least one failed or aborted attempt in the look-back.
/// <see cref="Healed"/> means a LATER attempt succeeded: it is persisted already resolved
/// (or closes an open finding as <c>SelfHealed</c>) and is not emailed. The Last* fields
/// describe the newest failed or aborted attempt.
/// </summary>
public sealed record AddProcFailure(
    int StepId,
    string LoaderName,
    string ProcessText,
    int FailedAttempts,
    DateTime LastFailedCentral,
    AddProcOutcome LastOutcome,
    string? LastError,
    Guid? LastRunId,
    DateTime? LastSucceededCentral)
{
    public bool Healed => LastSucceededCentral is { } s && s > LastFailedCentral;
}

/// <summary>
/// A loader that has not run recently enough.
///
/// <para><see cref="LastStartCentral"/> is always the last run of any outcome (null: never
/// ran). <see cref="HoursSinceLastRun"/> is the gap that was compared against
/// <see cref="MaxGapHours"/>: since <see cref="LastStartCentral"/> normally, since
/// <see cref="LastSuccessCentral"/> when <see cref="GapFromLastSuccess"/>, weekdays only
/// with <see cref="WatchdogLoaderSettings.SkipWeekends"/>, and +∞ when there is nothing to
/// measure from (never ran, or never succeeded).</para>
///
/// <para><see cref="GapFromLastSuccess"/> mirrors the loader's setting;
/// <see cref="LastSuccessCentral"/> is set only with it, and null there means no successful
/// run on record. Both default to the original start-based shape.</para>
/// </summary>
public sealed record OverdueLoader(
    string LoaderName,
    DateTime? LastStartCentral,
    double HoursSinceLastRun,
    int MaxGapHours,
    bool GapFromLastSuccess = false,
    DateTime? LastSuccessCentral = null);

// ------------------------------------------------------------------------------------
// Resolution inputs/outputs for WatchdogFailureResolver. Deliberately separate from the
// models above: those describe what the WATCHDOG REPORTS, these describe the raw
// core.LoadLog rows the RESOLUTION ALGORITHM reasons over, before it has decided what
// (if anything) gets reported.
// ------------------------------------------------------------------------------------

/// <summary>
/// One <c>core.LoaderRun_Summary</c> row with <c>Success = 0</c> — a candidate for the
/// RECENT FAILURES signal, before resolution decides whether it still needs reporting.
/// <see cref="RunId"/> is the join key back to its <c>core.LoadLog</c> rows (see
/// <see cref="FailedWorkUnit"/>) — <c>core.LoaderRun_Summary</c> itself has no
/// work-unit-level detail, only these run-level totals.
/// </summary>
public sealed record FailedRunCandidate(
    Guid RunId, string LoaderName, DateTime StartTimeCentral, int UnitsFailed, int UnitsTotal);

/// <summary>
/// One <c>core.LoadLog</c> row with <c>IsComplete = 0</c> belonging to a
/// <see cref="FailedRunCandidate"/> — the "this unit failed" half of resolution.
///
/// <para><see cref="WorkUnitKey"/> is carried only for completeness/debugging. Resolution
/// itself must never compare it — see <see cref="Watchdog.WatchdogFailureResolver"/>.</para>
/// </summary>
public sealed record FailedWorkUnit(
    Guid RunId, string LoaderId, string WorkUnitKey, string WorkUnitDisplay, DateTime StartedAtUtc);

/// <summary>
/// A successful (<c>IsComplete = 1</c>) <c>core.LoadLog</c> start for a display that also
/// failed — the "did it later succeed" half of resolution. Not tied to any particular run: a
/// hot-keyed failure is resolved by a DIFFERENT run's success row, so this type carries no
/// <see cref="FailedRunCandidate.RunId"/>.
///
/// <para>Since 2026-12-16 <c>SqlWatchdogRepository</c> returns ONE per
/// <c>(LoaderId, WorkUnitDisplay)</c>, the latest, with <see cref="WorkUnitKey"/> empty
/// (one row stands for many keys). The resolver accepts any number per display and only ever
/// uses the latest, and never reads <see cref="WorkUnitKey"/>.</para>
/// </summary>
public sealed record SuccessfulWorkUnit(
    string LoaderId, string WorkUnitKey, string WorkUnitDisplay, DateTime StartedAtUtc);

/// <summary>
/// <see cref="Watchdog.WatchdogFailureResolver"/>'s output: which candidates still need
/// reporting, and which were suppressed because every one of their failed work units later
/// succeeded. Kept as two lists rather than filtering silently down to one, so
/// <c>WatchdogRunner</c> can log what it suppressed instead of the signal just going quiet.
/// </summary>
public sealed record RecentFailuresResult(
    IReadOnlyList<RecentFailure> Failures, IReadOnlyList<RecentFailure> Suppressed);

// ------------------------------------------------------------------------------------
// Persistence (core.WatchdogPass / core.WatchdogFinding — sql/Core/007). These describe
// what a pass RECORDS, which is detection only: acknowledgement and notification state
// belong to the DBA Agent, never here.
// ------------------------------------------------------------------------------------

/// <summary>
/// Signal codes, exactly as the <c>CK_WatchdogFinding_Signal</c> CHECK constraint and
/// <c>core.WatchdogPass.SignalsChecked</c> spell them. Part of the persisted contract —
/// the DBA Agent keys on these, so never rename one.
/// </summary>
public static class WatchdogSignals
{
    public const string Overdue = "OVERDUE";
    public const string Stuck = "STUCK";
    public const string Failed = "FAILED";
    public const string Misconfigured = "MISCONFIGURED";
    public const string Degraded = "DEGRADED";

    /// <summary>
    /// "Ran successfully but wrote an unusual number of rows" — see
    /// <see cref="WatchdogVolumeEvaluator"/>.
    ///
    /// <para>⚠ Deliberately NOT in <see cref="All"/>. It is opt-in
    /// (<see cref="WatchdogDataVolumeSettings.Enabled"/>), and with it off a pass must be
    /// byte-for-byte what it was before it existed — including <c>SignalsChecked</c>, which
    /// is persisted. Callers opt in through
    /// <see cref="WatchdogFindingMapper.ComputeSignals(IEnumerable{string}, bool)"/>.</para>
    /// </summary>
    public const string DataVolume = "DATA_VOLUME";

    /// <summary>
    /// The loader dispatcher (<c>--dispatch</c>) stopped: no completed <c>core.DispatcherPass</c> recently,
    /// or a Queued request waiting too long. One finding at a time (key = the signal). Closes NotDetected.
    /// </summary>
    public const string DispatcherSilent = "DISPATCHER_SILENT";

    /// <summary>
    /// One dispatch that went wrong (failed, killed, lost, missed, unprotected, or a pass that failed).
    /// Keyed per request or per pass; closes like FAILED (SelfHealed / AgedOutUnresolved).
    /// </summary>
    public const string DispatchFailed = "DISPATCH_FAILED";

    /// <summary>
    /// The dispatcher signals. NOT in <see cref="All"/>: active only when <c>Platform:Dispatcher:Enabled</c>
    /// and at least one <c>core.DispatcherPass</c> row exists, so with the dispatcher off a pass is
    /// byte-for-byte what it was before they existed. Opted in through
    /// <see cref="WatchdogFindingMapper.ComputeSignals(IEnumerable{string}, bool, bool)"/>.
    /// </summary>
    public static readonly IReadOnlyList<string> Dispatcher = new[] { DispatcherSilent, DispatchFailed };

    /// <summary>
    /// A post-run step (<c>core.AdditionalProcesses</c>, typically a Mako merge) that failed
    /// and has not succeeded since (added 2026-12-01). Read from
    /// <c>core.AdditionalProcesses_Log</c>, so it is independent of the host's email. It also
    /// sees a chain that aborted without recording the step's outcome. One finding per
    /// (loader, step): <c>ADDPROC_FAILED|&lt;Loader&gt;|&lt;stepId&gt;</c>. It closes like FAILED:
    /// <c>SelfHealed</c> when a later attempt of the step succeeds, otherwise
    /// <c>AgedOutUnresolved</c>.
    ///
    /// <para>In <see cref="All"/>, so every pass checks it. ⚠ <c>sql/Core/007</c> must be
    /// deployed before the release that emits it, or the CHECK constraint rejects the
    /// finding and the pass is not persisted.</para>
    /// </summary>
    public const string AddProcFailed = "ADDPROC_FAILED";

    /// <summary>Every signal a normal pass evaluates, in the order they are listed.</summary>
    public static readonly IReadOnlyList<string> All = new[] { Overdue, Misconfigured, Stuck, Failed, AddProcFailed, Degraded };
}

/// <summary>
/// Hint values the sink sends that are NOT resolution reasons — the
/// <c>CK_WatchdogFinding_ResolutionReason</c> constraint cannot store them and the proc
/// never writes them to the table. Kept apart from <see cref="WatchdogResolutionReasons"/>
/// so nobody mistakes one for the other.
/// </summary>
public static class WatchdogResolutionHints
{
    /// <summary>
    /// "Not re-detected, but NOT fixed either — leave it open." Sent for an open
    /// <c>DATA_VOLUME</c> finding whose day is still in the window but could not be judged
    /// this pass (too few samples, median too small, loader config invalid, no successful
    /// run that day). Without it the proc would close it <c>NotDetected</c> — silence
    /// mistaken for health. It ages out later as <c>AgedOutUnresolved</c>.
    /// <c>sql/Core/008</c> honours it for <c>DATA_VOLUME</c> only.
    /// </summary>
    public const string KeepOpen = "KeepOpen";
}

/// <summary>
/// Stable codes for a check that could not run. The human reason changes with every
/// exception; the code does not, so it is what <c>DEGRADED|&lt;code&gt;</c> keys on.
/// </summary>
public static class WatchdogDegradedCodes
{
    /// <summary>The primary history query failed — the pass knows nothing.</summary>
    public const string HistoryQuery = "HISTORY_QUERY";
    public const string StuckQuery = "STUCK_QUERY";
    public const string FailuresQuery = "FAILURES_QUERY";
    public const string NoLoadersConfigured = "NO_LOADERS_CONFIGURED";

    /// <summary>
    /// The <c>DATA_VOLUME</c> reads (<see cref="IWatchdogRepository.GetDailyVolumesAsync"/>,
    /// <see cref="IWatchdogRepository.GetVolumeExcludedDaysAsync"/>) or the evaluation over
    /// them failed. Blinds <c>DATA_VOLUME</c> only, so no open volume finding closes.
    /// </summary>
    public const string VolumeQuery = "VOLUME_QUERY";

    /// <summary>
    /// Persistence-only: the sink could not work out whether an open FAILED finding that
    /// left the look-back window had self-healed. FAILED is then treated as degraded for
    /// this pass, so nothing closes on a guess. Never appears in the email.
    /// </summary>
    public const string FailureResolution = "FAILURE_RESOLUTION";

    /// <summary>The dispatcher snapshot read (or its evaluation) failed. Blinds both dispatcher signals.</summary>
    public const string DispatcherQuery = "DISPATCHER_QUERY";

    /// <summary>The <c>core.AdditionalProcesses_Log</c> read failed. Blinds <c>ADDPROC_FAILED</c> only.</summary>
    public const string AddProcQuery = "ADDPROC_QUERY";

    /// <summary>
    /// Persistence-only: the sink could not tell whether an open DISPATCH_FAILED finding that left the window
    /// healed. DISPATCH_FAILED is degraded for the pass, so nothing closes on a guess.
    /// </summary>
    public const string DispatchResolution = "DISPATCH_RESOLUTION";

    /// <summary>
    /// Which signals each code blinds. A code not listed here blinds nothing extra.
    ///
    /// <para>⚠ NO_LOADERS_CONFIGURED must blind OVERDUE and MISCONFIGURED: with an empty
    /// <c>Loaders</c> section the evaluator reports nothing, and treating that as "checked"
    /// would close every open OVERDUE finding — silence mistaken for health.</para>
    ///
    /// <para>⚠ It must blind DATA_VOLUME too: with no loaders every open volume finding
    /// would otherwise look "gone from config" and close as <c>ConfigRemoved</c>.
    /// HISTORY_QUERY blinds everything including DATA_VOLUME. Listing DATA_VOLUME here
    /// changes nothing for <see cref="WatchdogFindingMapper.ComputeSignals(IEnumerable{string})"/>,
    /// which only ever considers <see cref="WatchdogSignals.All"/>.</para>
    ///
    /// <para>NO_LOADERS_CONFIGURED does not blind the dispatcher signals: they read core.DispatcherPass, not Platform:Watchdog:Loaders.</para>
    /// </summary>
    public static IReadOnlyList<string> SignalsBlindedBy(string code) => code switch
    {
        HistoryQuery => WatchdogSignals.All
            .Append(WatchdogSignals.DataVolume)
            .Concat(WatchdogSignals.Dispatcher)
            .ToArray(),
        NoLoadersConfigured => new[] { WatchdogSignals.Overdue, WatchdogSignals.Misconfigured, WatchdogSignals.DataVolume },
        StuckQuery => new[] { WatchdogSignals.Stuck },
        FailuresQuery or FailureResolution => new[] { WatchdogSignals.Failed },
        AddProcQuery => new[] { WatchdogSignals.AddProcFailed },
        VolumeQuery => new[] { WatchdogSignals.DataVolume },
        DispatcherQuery => WatchdogSignals.Dispatcher.ToArray(),
        DispatchResolution => new[] { WatchdogSignals.DispatchFailed },
        _ => Array.Empty<string>()
    };
}

/// <summary>
/// One check that could not run. <see cref="EmailLine"/> is exactly the string the email
/// has always shown under COULD NOT CHECK; <see cref="Reason"/> is the short redacted
/// exception text persisted in <c>DetailJson.reason</c>.
/// </summary>
public sealed record DegradedCheck(string Code, string EmailLine, string Reason);

/// <summary>Pass-level status, as the <c>CK_WatchdogPass_Status</c> constraint spells it.</summary>
public enum WatchdogPassStatus
{
    Complete,
    Degraded,

    /// <summary>The primary history query failed.</summary>
    Failed
}

/// <summary>
/// One row of <c>core.WatchdogFindingType</c>. Property ORDER mirrors the TVP's column
/// order, which <c>SqlWatchdogFindingSink.BuildFindingsTable</c> must match by name,
/// order and type.
/// </summary>
public sealed record WatchdogFindingRow(
    string FindingKey,
    string Signal,
    string? LoaderName,
    Guid? RunId,
    string Severity,
    string Summary,
    string DetailJson,
    bool IsSuppressed);

/// <summary>What one pass hands the sink.</summary>
public sealed record WatchdogPassRecord(
    DateTime StartedAtUtc,
    string HostName,
    WatchdogPassStatus Status,
    IReadOnlyList<string> SignalsChecked,
    IReadOnlyList<string> SignalsDegraded,
    IReadOnlyList<WatchdogFindingRow> Findings,
    string? AppVersion)
{
    /// <summary>
    /// This pass's <c>DATA_VOLUME</c> outcome — window, judged-in-range days, per-loader
    /// baselines — which the sink needs to choose a closing hint for every open volume
    /// finding NOT re-detected (design §A3). Null when the volume check did not run
    /// (disabled, invalid section, degraded); never persisted itself.
    ///
    /// <para>An init-only member rather than a constructor parameter, so every existing
    /// construction of this record compiles and behaves unchanged.</para>
    /// </summary>
    public WatchdogVolumeResult? Volume { get; init; }

    /// <summary>
    /// True when <c>Platform:Dispatcher:Enabled</c> is false (and the runner was given dispatcher settings).
    /// The sink then closes any dispatcher finding still open. False when the dispatcher is merely not
    /// running yet (no passes) — nothing closes then. Never persisted itself.
    /// </summary>
    public bool DispatcherSwitchedOff { get; init; }
}

// ------------------------------------------------------------------------------------
// DATA_VOLUME (design 2026-11-20). Read-side rows, then the evaluator's output.
// ------------------------------------------------------------------------------------

/// <summary>
/// One loader-day of <c>core.LoaderRun_Summary</c>, summed over EVERY run that started
/// that Central day — failed ones included (design §A1).
///
/// <para>⚠ Why all runs, not just successful ones: on a retry day the rows are split
/// between a failed run and its successful retry (AGSI: ~480 on the failed run, 1–8 on the
/// retry), so a success-only sum reads as a 98% drop EVERY day. A loader-day only EXISTS
/// — can be judged, can be a sample — when <see cref="SuccessfulRuns"/> ≥ 1; a day of
/// nothing but failures is FAILED's business, and the repository never returns it.</para>
///
/// <para><see cref="DayCentral"/> is <c>CAST(StartTime AS date)</c>; <c>StartTime</c> is
/// already Central. <see cref="LoaderRunIds"/> lists every run of the day (all of them,
/// ascending — the mapper caps what it persists).</para>
/// </summary>
public sealed record DailyVolume(
    string LoaderName,
    DateOnly DayCentral,
    long Rows,
    int SuccessfulRuns,
    int TotalRuns,
    IReadOnlyList<int> LoaderRunIds);

/// <summary>A (loader, Central day) pair — the identity of a <c>DATA_VOLUME</c> finding.</summary>
public readonly record struct VolumeLoaderDay(string LoaderName, DateOnly DayCentral);

/// <summary>Which way a day was abnormal. The persisted <c>direction</c> is the enum name.</summary>
public enum VolumeDirection
{
    /// <summary>Wrote 0 rows against a non-zero median. Warning.</summary>
    Zero,

    /// <summary>Below <c>median × LowPercent / 100</c>. Warning.</summary>
    Low,

    /// <summary>Above <c>median × HighMultiple</c>. Info — usually a rerun or a backfill.</summary>
    High
}

/// <summary>One baseline sample: a same-weekday day and the rows written on it.</summary>
public readonly record struct VolumeSample(DateOnly DayCentral, long Rows);

/// <summary>
/// One abnormal loader-day, with everything the finding's Summary and DetailJson need.
/// <see cref="LoaderName"/> is the config's canonical spelling. <see cref="Ratio"/> is
/// <c>Rows / MedianRows</c>, unrounded (the mapper rounds to 2 dp). <see cref="LowPercent"/>
/// and <see cref="HighMultiple"/> are the EFFECTIVE values (per-loader override applied).
/// </summary>
public sealed record VolumeAnomaly(
    string LoaderName,
    DateOnly DayCentral,
    VolumeDirection Direction,
    long Rows,
    int SuccessfulRuns,
    int TotalRuns,
    double MedianRows,
    double Ratio,
    int LowPercent,
    double HighMultiple,
    IReadOnlyList<VolumeSample> Samples,
    IReadOnlyList<DateOnly> ExcludedSampleDays,
    DateOnly? BaselineFromCentral,
    IReadOnlyList<int> LoaderRunIds);

/// <summary>A window day that could not be judged, and why. Logged only; never persisted.</summary>
public sealed record UnjudgedVolumeDay(string LoaderName, DateOnly DayCentral, string Reason);

/// <summary>A loader whose per-loader volume config is invalid, and why. Logged at Warning.</summary>
public sealed record SkippedVolumeLoader(string LoaderName, string Reason);

/// <summary>
/// <see cref="WatchdogVolumeEvaluator"/>'s output for one pass.
///
/// <para><see cref="WindowStart"/>/<see cref="WindowEnd"/> are the oldest/newest day
/// judged (<c>today − WindowDays</c> … <c>today − 1</c>). <see cref="JudgedInRange"/> are
/// the loader-days judged and found normal — the only ones an open finding may close
/// <c>NotDetected</c> for. <see cref="BaselineFromByLoader"/> holds the parsed
/// <c>BaselineFromCentral</c> of every EVALUATED loader that has one (canonical name,
/// case-insensitive).</para>
/// </summary>
public sealed record WatchdogVolumeResult(
    DateOnly WindowStart,
    DateOnly WindowEnd,
    IReadOnlyList<VolumeAnomaly> Anomalies,
    IReadOnlyCollection<VolumeLoaderDay> JudgedInRange,
    IReadOnlyList<UnjudgedVolumeDay> Unjudged,
    IReadOnlyList<SkippedVolumeLoader> SkippedLoaders,
    IReadOnlyDictionary<string, DateOnly> BaselineFromByLoader);

/// <summary>One currently-open finding, as read back from <c>core.vw_WatchdogFinding_Open</c>.</summary>
public sealed record OpenWatchdogFinding(string FindingKey, string Signal, string? LoaderName, Guid? RunId);

/// <summary>
/// One FAILED finding already CLOSED as <c>AgedOutUnresolved</c>, read back so a later pass can
/// ask whether its data has loaded since (<see cref="WatchdogResolutionReasons.LoadedLater"/>).
/// </summary>
public sealed record AgedOutFailedFinding(string FindingKey, Guid RunId);

/// <summary>One row of <c>core.WatchdogResolutionHintType</c>.</summary>
public sealed record WatchdogResolutionHint(string FindingKey, string ResolutionReason);

/// <summary>Resolution reasons, as the <c>CK_WatchdogFinding_ResolutionReason</c> constraint spells them.</summary>
public static class WatchdogResolutionReasons
{
    public const string NotDetected = "NotDetected";
    public const string SelfHealed = "SelfHealed";
    public const string AgedOutUnresolved = "AgedOutUnresolved";
    public const string LoaderDisabled = "LoaderDisabled";
    public const string ConfigRemoved = "ConfigRemoved";

    /// <summary>
    /// A FAILED finding that closed <see cref="AgedOutUnresolved"/> (nothing had recovered when it
    /// left the window), and whose every failed work unit has succeeded SINCE (added 2026-12-16).
    /// A later pass re-closes the row with this reason; the original age-out moves into
    /// <c>DetailJson</c> as <c>agedOutAtUtc</c> / <c>agedOutPassId</c>.
    ///
    /// <para>Kept apart from <see cref="SelfHealed"/> on purpose: SelfHealed recovered before
    /// the finding left the window, without anyone; LoadedLater recovered after it was reported
    /// as not fixed, usually because someone fixed it. And <see cref="AgedOutUnresolved"/> keeps
    /// meaning "not fixed". ⚠ The column and the hint TVP are VARCHAR(20), which is why this is
    /// not <c>EquivalentLoadedLater</c> (21 characters).</para>
    /// </summary>
    public const string LoadedLater = "LoadedLater";
}
