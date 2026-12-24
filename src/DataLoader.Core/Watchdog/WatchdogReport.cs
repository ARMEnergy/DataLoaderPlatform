using System.Text;
using DataLoader.Core.Notifications;

namespace DataLoader.Core.Watchdog;

/// <summary>
/// What one watchdog pass found. Implements <see cref="INotificationPayload"/>
/// so it travels the same notifier path as an in-process run failure.
/// </summary>
public sealed class WatchdogReport : INotificationPayload
{
    /// <summary>Supplied by the caller, not read from the environment — see
    /// <see cref="INotificationPayload"/>, whose members must stay pure so the
    /// rendered alert is testable without a clock or a machine name.</summary>
    public string HostName { get; init; } = string.Empty;

    /// <summary>US Central, matching every other timestamp in this report.</summary>
    public DateTime GeneratedAtCentral { get; init; }

    public IReadOnlyList<OverdueLoader> Overdue { get; init; } = Array.Empty<OverdueLoader>();
    public IReadOnlyList<StuckRun> Stuck { get; init; } = Array.Empty<StuckRun>();
    public IReadOnlyList<RecentFailure> RecentFailures { get; init; } = Array.Empty<RecentFailure>();

    /// <summary>
    /// Loaders configured but unusable — <c>MaxGapHours</c> missing or ≤ 0.
    ///
    /// <para>Reported rather than skipped, because silently ignoring a
    /// misconfigured loader is exactly the blindness this component exists to
    /// prevent: the loader could stop running for a month and nothing would
    /// say so. <c>MaxGapHours</c> defaults to 0 while <c>Enabled</c> defaults
    /// to true, so an entry like <c>"Platts": {}</c> lands here.</para>
    /// </summary>
    public IReadOnlyList<string> Misconfigured { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Signals this pass could not check, with the reason.
    ///
    /// <para>A watchdog that can only half-see must say so. Silently returning
    /// "no stuck runs" when the stuck-run query threw would be a false
    /// all-clear — the single most damaging thing this component can emit.</para>
    /// </summary>
    public IReadOnlyList<string> Degraded { get; init; } = Array.Empty<string>();

    /// <summary>
    /// One line — <c>Findings were NOT persisted: &lt;redacted reason&gt;</c> — when the
    /// findings sink failed this pass; null otherwise.
    ///
    /// <para>⚠ Deliberately NOT part of <see cref="ShouldNotify"/>: persistence is an
    /// additional sink, and the email's "when to send" rules stay exactly as they were.
    /// A persistence failure on an all-clear pass is logged at Error and shows up as a
    /// missing <c>core.WatchdogPass</c> row, which the off-box heartbeat check watches.</para>
    /// </summary>
    public string? PersistenceWarning { get; init; }

    /// <summary>
    /// <c>DATA_VOLUME</c> anomalies to EMAIL. Empty unless
    /// <see cref="WatchdogDataVolumeSettings.Notify"/> is on — with it off the anomalies are
    /// persisted (the mapper takes them separately) and this report, its subject, body and
    /// <see cref="ShouldNotify"/> are exactly what they were before the signal existed.
    /// </summary>
    public IReadOnlyList<VolumeAnomaly> VolumeAnomalies { get; init; } = Array.Empty<VolumeAnomaly>();

    /// <summary>
    /// <c>DISPATCHER_SILENT</c> to email; null when the dispatcher signals were not active or nothing is wrong.
    /// The dispatcher signals are always emailed when active (there is no Notify switch): a silent dispatcher
    /// means no loader starts at all.
    /// </summary>
    public DispatcherSilence? DispatcherSilent { get; init; }

    /// <summary>
    /// Unhealed dispatch events to email, PassError events excluded (those are in
    /// <see cref="DispatchPassErrorGroups"/>). Healed ones are persisted only.
    /// </summary>
    public IReadOnlyList<DispatchEvent> DispatchFailures { get; init; } = Array.Empty<DispatchEvent>();

    /// <summary>
    /// PassError groups that are NOT healed (<see cref="PassErrorGroup.Healed"/>: the newest pass is not), whole,
    /// with their healed passes too: the same groups, and the same lines, as the persisted findings.
    /// </summary>
    public IReadOnlyList<PassErrorGroup> DispatchPassErrorGroups { get; init; } = Array.Empty<PassErrorGroup>();

    /// <summary>
    /// Unhealed <c>ADDPROC_FAILED</c> steps to email: a post-run step whose newest attempt in the
    /// look-back failed or aborted with no later success. Healed ones are persisted only,
    /// like a suppressed FAILED.
    /// </summary>
    public IReadOnlyList<AddProcFailure> AddProcFailures { get; init; } = Array.Empty<AddProcFailure>();

    private int DispatchFailureCount => DispatchFailures.Count + DispatchPassErrorGroups.Count;

    public bool ShouldNotify =>
        Overdue.Count > 0 || Stuck.Count > 0 || RecentFailures.Count > 0 ||
        Misconfigured.Count > 0 || Degraded.Count > 0 || VolumeAnomalies.Count > 0 ||
        DispatcherSilent is not null || DispatchFailureCount > 0 || AddProcFailures.Count > 0;

    /// <summary>
    /// Throws if nothing is worth reporting, matching
    /// <see cref="RunFailureReport.BuildMessage"/> — two types implementing one
    /// interface should not disagree on this. <c>FailureNotifier</c> always
    /// checks <see cref="ShouldNotify"/> first, so reaching here with it false
    /// can only be a caller bug — failing loudly beats silently mailing a
    /// nonsense empty "WATCHDOG: " alert.
    /// </summary>
    public NotificationMessage BuildMessage()
    {
        if (!ShouldNotify)
            throw new InvalidOperationException(
                "BuildMessage() was called on a report with nothing to report. " +
                "Check ShouldNotify first, as FailureNotifier does.");

        return new(BuildSubject(), BuildBody());
    }

    private string BuildSubject()
    {
        var parts = new List<string>();
        if (Overdue.Count > 0) parts.Add($"{Overdue.Count} loader{(Overdue.Count == 1 ? "" : "s")} overdue");
        if (DispatcherSilent is not null) parts.Add("dispatcher silent");
        if (DispatchFailureCount > 0)
            parts.Add($"{DispatchFailureCount} dispatch failure{(DispatchFailureCount == 1 ? "" : "s")}");
        if (Stuck.Count > 0) parts.Add($"{Stuck.Count} run{(Stuck.Count == 1 ? "" : "s")} stuck");
        if (RecentFailures.Count > 0) parts.Add($"{RecentFailures.Count} recent failure{(RecentFailures.Count == 1 ? "" : "s")}");
        if (AddProcFailures.Count > 0) parts.Add($"{AddProcFailures.Count} post-run step{(AddProcFailures.Count == 1 ? "" : "s")} failing");
        if (VolumeAnomalies.Count > 0) parts.Add($"{VolumeAnomalies.Count} row-volume anomal{(VolumeAnomalies.Count == 1 ? "y" : "ies")}");
        if (Misconfigured.Count > 0) parts.Add($"{Misconfigured.Count} loader{(Misconfigured.Count == 1 ? "" : "s")} misconfigured");
        if (Degraded.Count > 0) parts.Add($"{Degraded.Count} check{(Degraded.Count == 1 ? "" : "s")} degraded");
        return $"WATCHDOG: {string.Join(", ", parts)}";
    }

    private string BuildBody()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Watchdog pass on {HostName} at {GeneratedAtCentral:yyyy-MM-dd HH:mm} Central");
        sb.AppendLine();

        if (Overdue.Count > 0)
        {
            sb.AppendLine("OVERDUE — expected to have run by now");
            sb.AppendLine(new string('-', 60));
            foreach (var o in Overdue.OrderByDescending(o => o.HoursSinceLastRun))
                sb.AppendLine($"  {OverdueLine(o)}");
            sb.AppendLine();
        }

        if (DispatcherSilent is not null || DispatchFailureCount > 0)
        {
            sb.AppendLine(@"DISPATCHER — loaders are started by DataLoader.Host.exe --dispatch (\DLP\Dispatcher)");
            sb.AppendLine(new string('-', 60));
            if (DispatcherSilent is not null)
                sb.AppendLine($"  {DispatcherSilent.Line}");
            foreach (var line in DispatchEmailLines(DispatchFailures, DispatchPassErrorGroups))
                sb.AppendLine($"  {line}");
            sb.AppendLine();
        }

        if (Stuck.Count > 0)
        {
            sb.AppendLine("STUCK — a run row that never closed, i.e. the process was killed");
            sb.AppendLine(new string('-', 60));
            foreach (var s in Stuck.OrderBy(s => s.StartedAtUtc))
                sb.AppendLine($"  {StuckLine(s)}");
            sb.AppendLine();
        }

        if (RecentFailures.Count > 0)
        {
            sb.AppendLine("RECENT FAILURES");
            sb.AppendLine(new string('-', 60));
            foreach (var f in RecentFailures.OrderByDescending(f => f.StartTimeCentral))
                sb.AppendLine($"  {FailureLine(f)}");
            sb.AppendLine();
        }

        if (AddProcFailures.Count > 0)
        {
            sb.AppendLine("POST-RUN STEPS FAILING — core.AdditionalProcesses (e.g. Mako merges); the loads ran, downstream did not get them");
            sb.AppendLine(new string('-', 60));
            foreach (var a in AddProcFailures
                         .OrderBy(a => a.LoaderName, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(a => a.StepId))
                sb.AppendLine($"  {AddProcLine(a)}");
            sb.AppendLine();
        }

        if (VolumeAnomalies.Count > 0)
        {
            sb.AppendLine("ROW VOLUME — ran successfully but wrote an unusual number of rows (rows WRITTEN, not available)");
            sb.AppendLine(new string('-', 60));
            foreach (var a in VolumeAnomalies
                         .OrderBy(a => a.LoaderName, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(a => a.DayCentral))
                sb.AppendLine($"  {VolumeLine(a)}");
            sb.AppendLine();
        }

        if (Misconfigured.Count > 0)
        {
            sb.AppendLine("MISCONFIGURED — threshold missing or invalid, neither healthy nor overdue");
            sb.AppendLine(new string('-', 60));
            foreach (var name in Misconfigured.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"  {MisconfiguredLine(name)}");
            sb.AppendLine();
        }

        if (Degraded.Count > 0)
        {
            sb.AppendLine("COULD NOT CHECK — this pass is incomplete; absence of a finding above is NOT evidence of health");
            sb.AppendLine(new string('-', 60));
            foreach (var d in Degraded.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"  {d}");
            sb.AppendLine();
        }

        // Not `Log\<Loader>.log` — this pass is not about any one loader, and
        // pointing there (as RunFailureReport does) would misdirect whoever
        // reads the alert. It is its own scheduled task with its own log, at
        // Log\Watchdog.log, once IT wires the \DLP\Watchdog task to redirect
        // its console output there the same way every other `.cmd` launcher does.
        if (!string.IsNullOrEmpty(PersistenceWarning))
        {
            sb.AppendLine(PersistenceWarning);
            sb.AppendLine();
        }

        sb.AppendLine(@"Full output: C:\ETL_Tools\DataLoaderPlatform\Log\Watchdog.log");
        return sb.ToString();
    }

    // ---------------------------------------------------------------------------------
    // One line per finding, shared with WatchdogFindingMapper so the persisted Summary is
    // the SAME text as the email line and the two cannot drift. The email indents each
    // line by two spaces; these return it unindented.
    // ---------------------------------------------------------------------------------

    private static string CleanDetail(string? detail) => WatchdogDispatcherEvaluator.CleanDetail(detail);

    /// <summary>
    /// The email's dispatch lines, oldest first: one per unhealed non-PassError event and one per unhealed PassError
    /// group (an all-day outage would otherwise list one line per pass), the group line being exactly the persisted
    /// finding's Summary (<see cref="PassErrorGroupLine"/>).
    /// </summary>
    internal static IEnumerable<string> DispatchEmailLines(
        IReadOnlyList<DispatchEvent> events, IReadOnlyList<PassErrorGroup> passErrorGroups) =>
        events.Select(e => (e.At, Line: DispatchLine(e)))
            .Concat(passErrorGroups.Select(g => (g.Oldest.At, Line: PassErrorGroupLine(g))))
            .OrderBy(x => x.At)
            .Select(x => x.Line);

    /// <summary>
    /// One PassError group — the email line and the persisted Summary. A single pass reads as
    /// <see cref="DispatchLine"/>; several as <c>Dispatcher passes 1-3 (3 passes, … to …) recorded the same errors: …</c>.
    /// </summary>
    internal static string PassErrorGroupLine(PassErrorGroup group)
    {
        var same = group.Events;
        if (same.Count == 1) return DispatchLine(same[0]);

        var ids = same.Select(x => x.PassId ?? 0).ToList();
        var consecutive = ids.Max() - ids.Min() + 1 == ids.Count;
        var idText = consecutive
            ? $"{ids.Min()}-{ids.Max()}"
            : string.Join(", ", ids.OrderBy(i => i));
        return $"Dispatcher passes {idText} ({same.Count} passes, " +
               $"{WatchdogDispatcherEvaluator.Central(same.Min(x => x.At))} to " +
               $"{WatchdogDispatcherEvaluator.Central(same.Max(x => x.At))}) recorded the same errors" +
               (group.CleanedDetail.Length == 0 ? string.Empty : $": {group.CleanedDetail}");
    }

    /// <summary>One dispatch event — the persisted Summary and the email line.</summary>
    internal static string DispatchLine(DispatchEvent e)
    {
        var at = WatchdogDispatcherEvaluator.Central(e.At);
        var who = e.LoaderName ?? "Unknown loader";
        var type = e.RequestType ?? "request";
        var cleaned = CleanDetail(e.Detail);
        var detail = cleaned.Length == 0 ? string.Empty : $": {cleaned}";
        return e.Kind switch
        {
            DispatchEventKind.Killed =>
                $"{who}: request {e.RequestId} was killed at {at} after overrunning its run deadline",
            DispatchEventKind.RequestFailed =>
                $"{who}: {type} request {e.RequestId} failed at {at}{detail}",
            DispatchEventKind.SlotMissed =>
                $"{who}: {type} slot (request {e.RequestId}) was not run at {at}{detail}",
            DispatchEventKind.LaunchLost =>
                $"{who}: {type} request {e.RequestId} was claimed at {at} but its launch was never recorded; " +
                @"it will not be retried (see Log\Dispatcher.log)",
            DispatchEventKind.NoProcessStartTime =>
                $"{who}: request {e.RequestId} started at {at}, but its process start time was not recorded, " +
                "so the run-deadline kill cannot stop it",
            DispatchEventKind.PassUnfinished =>
                $"Dispatcher pass {e.PassId} started at {at} and never completed (killed or crashed)",
            DispatchEventKind.PassError =>
                $"Dispatcher pass {e.PassId} at {at} recorded errors{detail}",
            _ => $"{who}: dispatch event {e.Kind} at {at}{detail}"
        };
    }

    /// <summary>
    /// One OVERDUE line — the email line and the persisted Summary. A
    /// <see cref="WatchdogLoaderSettings.GapFromLastSuccess"/> loader that has run says the gap
    /// is measured from its last SUCCESS and also names its last run, so a loader that is
    /// running but failing is not mistaken for one that stopped:
    /// <c>NUCORE_Intraday: no successful run for 1.4h (last success 2026-12-21 13:10 Central,
    /// last run 2026-12-21 14:20 Central, threshold 1h)</c>, or <c>… no successful run on record
    /// (last run …)</c>. Every other line is unchanged.
    /// </summary>
    internal static string OverdueLine(OverdueLoader o)
    {
        if (o.LastStartCentral is null)
            return $"{o.LoaderName}: has NEVER run (threshold {o.MaxGapHours}h)";

        if (o.GapFromLastSuccess)
        {
            return o.LastSuccessCentral is null
                ? $"{o.LoaderName}: no successful run on record " +
                  $"(last run {o.LastStartCentral:yyyy-MM-dd HH:mm} Central, threshold {o.MaxGapHours}h)"
                : $"{o.LoaderName}: no successful run for {o.HoursSinceLastRun:F1}h " +
                  $"(last success {o.LastSuccessCentral:yyyy-MM-dd HH:mm} Central, " +
                  $"last run {o.LastStartCentral:yyyy-MM-dd HH:mm} Central, threshold {o.MaxGapHours}h)";
        }

        return $"{o.LoaderName}: last started {o.LastStartCentral:yyyy-MM-dd HH:mm} Central, " +
               $"{o.HoursSinceLastRun:F1}h ago (threshold {o.MaxGapHours}h)";
    }

    internal static string StuckLine(StuckRun s) =>
        $"{s.LoaderName ?? "Unknown loader"} run {s.RunId} started {s.StartedAtUtc:yyyy-MM-dd HH:mm} UTC " +
        $"on {s.HostName ?? "unknown host"}";

    internal static string FailureLine(RecentFailure f)
    {
        // Shown only when it adds information: if UnresolvedUnits == UnitsFailed,
        // either nothing resolved yet or resolution was never evaluated
        // (SkipAlertIfResolved = false) — either way the plain count already says
        // everything there is to say, and this keeps that path's text identical to
        // before this feature existed.
        var unresolvedSuffix = f.UnresolvedUnits < f.UnitsFailed
            ? $" ({f.UnresolvedUnits} unresolved)"
            : string.Empty;
        return $"{f.LoaderName}: {f.StartTimeCentral:yyyy-MM-dd HH:mm} Central, " +
               $"{f.UnitsFailed}/{f.UnitsTotal} units failed{unresolvedSuffix}";
    }

    /// <summary>Longest error excerpt an <see cref="AddProcLine"/> carries; the full text is in the log table.</summary>
    internal const int MaxAddProcErrorChars = 200;

    /// <summary>
    /// <c>Criterion step 12 (Mako.dlp.merge_criterion_financial): 16 failed attempts, last 2026-12-01 13:00
    /// Central, aborted without recording an error</c> — the persisted Summary and the email line.
    /// The error text is redacted and cut, because it is a downstream proc's message and goes into email.
    /// </summary>
    internal static string AddProcLine(AddProcFailure a)
    {
        var attempts = a.FailedAttempts == 1 ? "1 failed attempt" : $"{a.FailedAttempts} failed attempts";
        var head = $"{a.LoaderName} step {a.StepId} ({ErrorTextRedactor.Redact(a.ProcessText)}): {attempts}, " +
                   $"last {a.LastFailedCentral:yyyy-MM-dd HH:mm} Central";
        if (a.Healed)
            head += $", succeeded since at {a.LastSucceededCentral:yyyy-MM-dd HH:mm} Central";

        if (a.LastOutcome == AddProcOutcome.Aborted)
            return head + ", aborted without recording an error (the chain died around this step)";

        var error = string.Join(' ', ErrorTextRedactor.Redact(a.LastError)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (error.Length == 0) return head;
        if (error.Length > MaxAddProcErrorChars) error = error[..MaxAddProcErrorChars] + "…";
        return $"{head}: {error}";
    }

    internal static string MisconfiguredLine(string name) =>
        $"{name}: MaxGapHours is missing or <= 0 (Platform:Watchdog:Loaders:{name}:MaxGapHours)";

    /// <summary>
    /// <c>Marex loaded 2,500 rows on Thu 2026-11-19 (Central), 29% of its usual Thursday (8,700).</c>
    /// / <c>… 3.6x its usual Monday (190,000).</c> — the persisted Summary and the email line.
    /// InvariantCulture throughout, so the thousands separator does not follow the box's locale.
    /// </summary>
    internal static string VolumeLine(VolumeAnomaly a)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var day = a.DayCentral.ToDateTime(TimeOnly.MinValue);
        var head = string.Format(inv, "{0} loaded {1:N0} rows on {2:ddd yyyy-MM-dd} (Central), ",
            a.LoaderName, a.Rows, day);
        var weekday = a.DayCentral.DayOfWeek.ToString();
        var median = Math.Round(a.MedianRows, MidpointRounding.AwayFromZero).ToString("N0", inv);

        return a.Direction == VolumeDirection.High
            ? head + string.Format(inv, "{0:0.0}x its usual {1} ({2}).", a.Ratio, weekday, median)
            : head + string.Format(inv, "{0} of its usual {1} ({2}).", LowPercentText(a), weekday, median);
    }

    /// <summary>
    /// The percentage in a Low/Zero line. Whole percent normally (<c>29%</c>), but never text
    /// that contradicts the verdict: a Low at 49.6% against a 50% threshold would round to
    /// "50%", and a non-zero day would round to "0%" — so those show one decimal place,
    /// rounded DOWN (<c>49.6%</c>), or <c>&lt;1%</c> below one percent. A Zero day is <c>0%</c>.
    /// </summary>
    internal static string LowPercentText(VolumeAnomaly a)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var pct = a.Ratio * 100;
        if (a.Rows > 0 && pct < 1) return "<1%";

        var whole = Math.Round(pct, MidpointRounding.AwayFromZero);
        // (A non-zero day under 1% was handled above, so "0%" can only mean a Zero day here.)
        if (whole >= a.LowPercent && a.Rows > 0)
            return (Math.Floor(pct * 10) / 10).ToString("0.0", inv) + "%";

        return whole.ToString("0", inv) + "%";
    }

    /// <summary>
    /// A copy of this report carrying <paramref name="warning"/> as
    /// <see cref="PersistenceWarning"/>. The report is otherwise immutable, and the
    /// warning is only known after the evaluator built it.
    /// </summary>
    public WatchdogReport WithPersistenceWarning(string? warning) =>
        Copy(warning, VolumeAnomalies, DispatcherSilent, DispatchFailures, DispatchPassErrorGroups, AddProcFailures);

    /// <summary>
    /// A copy carrying the UNHEALED entries of <paramref name="failures"/> as
    /// <see cref="AddProcFailures"/>. The check runs beside <see cref="WatchdogEvaluator.Evaluate"/>,
    /// like the dispatcher's, so its signature stays as it was.
    /// </summary>
    public WatchdogReport WithAddProcFailures(IReadOnlyList<AddProcFailure> failures) =>
        Copy(PersistenceWarning, VolumeAnomalies, DispatcherSilent, DispatchFailures, DispatchPassErrorGroups,
            failures.Where(f => !f.Healed).ToList());

    /// <summary>
    /// A copy carrying <paramref name="anomalies"/> as <see cref="VolumeAnomalies"/>. Only
    /// called with <see cref="WatchdogDataVolumeSettings.Notify"/> on; the volume check runs
    /// beside <see cref="WatchdogEvaluator.Evaluate"/>, not inside it, so its signature and
    /// every existing report stay as they were.
    /// </summary>
    public WatchdogReport WithVolumeAnomalies(IReadOnlyList<VolumeAnomaly> anomalies) =>
        Copy(PersistenceWarning, anomalies, DispatcherSilent, DispatchFailures, DispatchPassErrorGroups, AddProcFailures);

    /// <summary>
    /// A copy carrying the dispatcher's silence and unhealed events. The dispatcher check runs beside
    /// <see cref="WatchdogEvaluator.Evaluate"/>, not inside it, so its signature stays as it was.
    /// </summary>
    public WatchdogReport WithDispatcher(WatchdogDispatcherResult result) =>
        Copy(PersistenceWarning, VolumeAnomalies, result.Silent,
            result.Failures.Where(e => e.Kind != DispatchEventKind.PassError).ToList(),
            result.PassErrorGroups.Where(g => !g.Healed).ToList(),
            AddProcFailures);

    // ⚠ Every init-only member must be listed here, or one With* call silently drops it.
    private WatchdogReport Copy(
        string? persistenceWarning,
        IReadOnlyList<VolumeAnomaly> volumeAnomalies,
        DispatcherSilence? dispatcherSilent,
        IReadOnlyList<DispatchEvent> dispatchFailures,
        IReadOnlyList<PassErrorGroup> dispatchPassErrorGroups,
        IReadOnlyList<AddProcFailure> addProcFailures) => new()
    {
        HostName = HostName,
        GeneratedAtCentral = GeneratedAtCentral,
        Overdue = Overdue,
        Stuck = Stuck,
        RecentFailures = RecentFailures,
        Misconfigured = Misconfigured,
        Degraded = Degraded,
        PersistenceWarning = persistenceWarning,
        VolumeAnomalies = volumeAnomalies,
        DispatcherSilent = dispatcherSilent,
        DispatchFailures = dispatchFailures,
        DispatchPassErrorGroups = dispatchPassErrorGroups,
        AddProcFailures = addProcFailures
    };
}
