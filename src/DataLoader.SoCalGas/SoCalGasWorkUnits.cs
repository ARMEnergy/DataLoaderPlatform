using DataLoader.Core.Abstractions;
using DataLoader.Core.Time;

namespace DataLoader.SoCalGas;

/// <summary>The unit kinds of design §5, in run order (§5.6).</summary>
internal enum SoCalGasUnitKind
{
    /// <summary><c>ops;day={T};slot={yyyyMMddHHmm}</c>: page T, every run (S2 version capture). msg:6006 is a 0-row success.</summary>
    OpsLive,

    /// <summary><c>maint;win;from={T};lp={yyyyMMddHHmm}</c> (R1), or <c>…;lp=unknown;run={RunId:N}</c>: [T, T + 89].</summary>
    MaintWindow,

    /// <summary><c>maint;day={T};slot={yyyyMMddHH}</c>: the hourly probe's held one-day body, applied only when the window unit is skipped as done.</summary>
    MaintProbe,

    /// <summary><c>ops;day={E};run={yyyyMMdd}</c>: T − SettledAfterDays &lt; E ≤ T − 1, the daily correction pass.</summary>
    OpsHot,

    /// <summary><c>maint;past;run={yyyyMMdd}</c>: [HotFrom, T − 1], the daily correction pass.</summary>
    MaintPastHot,

    /// <summary><c>ops;day={E}</c>: T − DaysBack ≤ E ≤ T − SettledAfterDays, read once.</summary>
    OpsSettled,

    /// <summary><c>maint;m={yyyyMM}</c>: the newest settled-eligible month, read once.</summary>
    MaintSettled,

    /// <summary><c>maint;audit;week={yyyy-'W'ww};part={n}</c>: the weekly late-edit audit, ≤ 31-day parts.</summary>
    MaintAudit,

    /// <summary><c>ops;day={E}</c> (the settled key): a page from the vendor floor without a completed key (P4). msg:24526 is a 0-row success.</summary>
    OpsFill,

    /// <summary><c>maint;m={yyyyMM}</c> (the settled key): a month from <c>MaintenanceHistoryStart</c> without a completed key (P4).</summary>
    MaintFill
}

/// <summary>One unit of one run.</summary>
internal sealed class SoCalGasWorkUnit : WorkUnit
{
    public required SoCalGasEndpoint Endpoint { get; init; }
    public required SoCalGasUnitKind Kind { get; init; }
    public required string ResumeKey { get; init; }
    public required string Label { get; init; }

    /// <summary>The page E of a Daily Operations unit.</summary>
    public DateTime? EstimateDate { get; init; }

    /// <summary><c>@SeenBy</c>: L live, C correction, F fill/settled.</summary>
    public char SeenBy { get; init; }

    /// <summary>The read range of a maintenance unit (validated when the unit is built).</summary>
    public LedgerScope? Scope { get; init; }

    /// <summary><c>@ReadKind</c>: W window, P probe, H past hot, S settled/fill, A audit.</summary>
    public char ReadKind { get; init; }

    /// <summary>The probe's held body (<see cref="SoCalGasUnitKind.MaintProbe"/> only).</summary>
    public LedgerProbeResult? Probe { get; init; }

    public bool IsOps => Endpoint.Kind == SoCalGasEndpointKind.DailyOperations;

    public override string Key => ResumeKey;
    public override string DisplayName => $"{Endpoint.Name} {Label}";
}

/// <summary>
/// Every date window and gate of one run, computed once from the settings and the run's two clocks, and
/// shared by the provider AND the post-run validator so they cannot disagree (resume-key skill check 5).
///
/// <para><b>Two clocks (platform rule, design §3.3).</b> <see cref="Slot"/> (the dispatcher's slot, else the
/// start, in Central) decides every key token (<c>slot=</c>, <c>run=</c>, <c>week=</c>) and every hour gate.
/// <see cref="Today"/> = T, the PACIFIC date of the run start (Core's <see cref="UsPacificTime"/>), decides
/// every vendor-facing window. <c>DateFrom</c>/<c>DateTo</c> are ignored; on-demand runs behave as scheduled ones.</para>
/// </summary>
internal sealed class SoCalGasWindows
{
    /// <summary>Daily Operations descriptor floors (§5.5): final by E+1 morning, so 2/2 never freezes the late republish.</summary>
    public const int OpsMinDaysBack = 2;

    /// <inheritdoc cref="OpsMinDaysBack"/>
    public const int OpsMinSettledAfterDays = 2;

    /// <summary>Maintenance past-day floor (§5.5): edits were seen within 10 days; beyond is unmeasured.</summary>
    public const int MaintMinSettledAfterDays = 10;

    /// <summary>The largest audit part (design §5.4).</summary>
    public const int AuditPartDays = 31;

    /// <summary>The vendor floor probe's request date: far before any floor, so the answer is msg:24526 with the floor in the text.</summary>
    public static readonly DateTime FloorProbeDate = new(2000, 1, 1);

    public SoCalGasWindows(SoCalGasSettings settings, LoaderRunContext context)
        : this(settings, context.StartedAtUtc, context.ScheduleClockUtc)
    {
    }

    public SoCalGasWindows(SoCalGasSettings settings, DateTime startUtc, DateTime slotUtc)
    {
        StartUtc = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
        Today = UsPacificTime.DateOf(StartUtc);
        Slot = SoCalGasTime.ToCentral(slotUtc);
        var startCentral = SoCalGasTime.ToCentral(StartUtc);
        TodayStartUtc = SoCalGasTime.CentralToUtc(startCentral.Date);
        HourStartUtc = SoCalGasTime.CentralToUtc(Slot.Date.AddHours(Slot.Hour));
        CorrectionInstantUtc = SoCalGasTime.CentralToUtc(Slot.Date.AddHours(Math.Clamp(settings.CorrectionHourCentral, 0, 23)));

        // Floors, never overrides; the settled band keeps at least one day (DaysBack ≥ SettledAfterDays).
        OpsSettledAfterDays = Math.Max(Math.Max(0, settings.SettledAfterDays), OpsMinSettledAfterDays);
        OpsDaysBack = Math.Max(Math.Max(Math.Max(0, settings.DaysBack), OpsMinDaysBack), OpsSettledAfterDays);
        MaintSettledAfterDays = Math.Max(Math.Max(0, settings.SettledAfterDays), MaintMinSettledAfterDays);

        OpsHotFrom = Today.AddDays(-(OpsSettledAfterDays - 1));
        OpsHotTo = Today.AddDays(-1);
        OpsSettledFrom = Today.AddDays(-OpsDaysBack);
        OpsSettledTo = Today.AddDays(-OpsSettledAfterDays);
        OpsFillTo = OpsSettledFrom.AddDays(-1);

        MaintHotFrom = SoCalGasTime.HotFrom(Today, MaintSettledAfterDays);
        SettledMonth = SoCalGasTime.MonthStart(MaintHotFrom.AddDays(-1));
        HistoryStartMonth = SoCalGasTime.MonthStart(settings.MaintenanceHistoryStart.Date);

        WindowFrom = Today;
        WindowTo = Today.AddDays(Math.Max(1, settings.MaintenanceWindowDays) - 1);

        CorrectionDue = Slot.Hour >= settings.CorrectionHourCentral;
        AuditDue = CorrectionDue && Slot.DayOfWeek == settings.AuditDay && settings.MaintAuditDays > 0;
        ProbeHour = settings.MaintenanceProbeHoursCentral?.Contains(Slot.Hour) == true;
        AuditFrom = Today.AddDays(-Math.Max(0, settings.MaintAuditDays));
    }

    public DateTime StartUtc { get; }

    /// <summary>T: the Pacific date of the run start ("vendor today").</summary>
    public DateTime Today { get; }

    /// <summary>The slot (else start), Central wall clock: keys and hour gates.</summary>
    public DateTime Slot { get; }

    /// <summary>Central midnight of the run start's Central date, in UTC: "failed earlier today" for the fills.</summary>
    public DateTime TodayStartUtc { get; }

    /// <summary>The slot hour's start (Central), in UTC: "probed earlier this hour".</summary>
    public DateTime HourStartUtc { get; }

    /// <summary>The slot date at <c>CorrectionHourCentral</c>, in UTC: the vendor floor is re-probed once a day after it.</summary>
    public DateTime CorrectionInstantUtc { get; }

    public int OpsDaysBack { get; }
    public int OpsSettledAfterDays { get; }
    public int MaintSettledAfterDays { get; }

    /// <summary>The correction pass: [T − (SettledAfterDays − 1), T − 1] (9 pages with 10/10).</summary>
    public DateTime OpsHotFrom { get; }

    public DateTime OpsHotTo { get; }

    /// <summary>The settled band: [T − DaysBack, T − SettledAfterDays] (one page with 10/10).</summary>
    public DateTime OpsSettledFrom { get; }

    public DateTime OpsSettledTo { get; }

    /// <summary>The fill covers [vendor floor, OpsFillTo], oldest first.</summary>
    public DateTime OpsFillTo { get; }

    /// <summary>The first day of the oldest month not yet settled-eligible (last day ≤ T − SettledAfterDays).</summary>
    public DateTime MaintHotFrom { get; }

    /// <summary>The newest settled-eligible month (its first day): the settled tier's month.</summary>
    public DateTime SettledMonth { get; }

    public DateTime HistoryStartMonth { get; }

    public DateTime WindowFrom { get; }
    public DateTime WindowTo { get; }

    /// <summary>Slot hour ≥ <c>CorrectionHourCentral</c>: the correction pass (its keys make it once a day).</summary>
    public bool CorrectionDue { get; }

    /// <summary>The audit day, at or after the correction hour, with a non-zero audit.</summary>
    public bool AuditDue { get; }

    /// <summary>The slot hour is a maintenance probe hour.</summary>
    public bool ProbeHour { get; }

    public DateTime AuditFrom { get; }

    /// <summary>The past hot range [HotFrom, T − 1]; null when empty.</summary>
    public LedgerScope? PastHot => MaintHotFrom <= Today.AddDays(-1) ? new LedgerScope(MaintHotFrom, Today.AddDays(-1)) : null;
}

/// <summary>
/// Builds the units of one run (design §5). A PURE function of the settings, the windows and what the
/// pipeline read first (the load history, the vendor floor, the ledger probe): it sends nothing, so every
/// key, window and gate is testable without a vendor or a database.
/// </summary>
internal sealed class SoCalGasWorkUnitProvider
{
    private readonly SoCalGasSettings _settings;

    public SoCalGasWorkUnitProvider(SoCalGasSettings settings) => _settings = settings;

    /// <summary>True when the hourly ledger probe should be sent this run (design §5.4): a probe hour, and neither
    /// this hour's probe apply nor a window read of T completed earlier in the hour. Unknown history: probe.</summary>
    public bool LedgerProbeDue(SoCalGasWindows w, SoCalGasLoadHistorySnapshot history)
    {
        if (!_settings.IsEnabled(SoCalGasDescriptors.Maintenance) || !w.ProbeHour) return false;
        if (!history.Available) return true;

        var probeKey = ProbeKey(w.Today, w.Slot);
        var windowPrefix = $"maint;win;from={SoCalGasTime.Compact(w.Today)};";
        return !history.CompletedThisHourKeys.Any(k =>
            string.Equals(k, probeKey, StringComparison.Ordinal) || k.StartsWith(windowPrefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// The run's units in RUN order (§5.6): live page → maintenance window/probe → correction pass → past hot →
    /// settled → audit → fills. Throws if a key, or a Daily Operations page, would appear twice.
    /// </summary>
    public IReadOnlyList<SoCalGasWorkUnit> Build(
        SoCalGasWindows w, Guid runId, SoCalGasLoadHistorySnapshot history, DateTime? vendorFloor, LedgerProbeResult? probe,
        bool includeLive = true)
    {
        var units = new List<SoCalGasWorkUnit>();
        var ops = _settings.IsEnabled(SoCalGasDescriptors.DailyOperations);
        var maint = _settings.IsEnabled(SoCalGasDescriptors.Maintenance);
        var dayToken = SoCalGasTime.Compact(w.Slot.Date);

        // 1. The live page (S2): every run. The pipeline runs it BEFORE the enumeration GETs (the version
        //    capture never waits) and builds the rest with includeLive = false.
        if (includeLive && BuildLive(w) is { } live)
            units.Add(live);

        // 2. The maintenance window (R1) and the probe apply.
        if (maint && probe is not null)
            units.AddRange(BuildWindow(w, runId, probe));

        // 3. The Daily Operations correction pass, newest first.
        if (ops && w.CorrectionDue)
            for (var d = w.OpsHotTo; d >= w.OpsHotFrom; d = d.AddDays(-1))
                units.Add(Ops(d, SoCalGasUnitKind.OpsHot, $"{OpsSettledKey(d)};run={dayToken}", 'C', $"hot (run {dayToken})"));

        // 4. The maintenance past hot range: once a day.
        if (maint && w.CorrectionDue && w.PastHot is { } pastHot)
            units.Add(Maint(SoCalGasUnitKind.MaintPastHot, $"maint;past;run={dayToken}", pastHot, 'H', $"past hot {pastHot} (run {dayToken})"));

        // 5. Settled: each page's and the newest eligible month's one final read under its stable key.
        if (ops)
            for (var d = w.OpsSettledTo; d >= w.OpsSettledFrom; d = d.AddDays(-1))
                units.Add(Ops(d, SoCalGasUnitKind.OpsSettled, OpsSettledKey(d), 'F', "settled"));

        LedgerScope? settledScope = null;
        if (maint && w.SettledMonth >= w.HistoryStartMonth && !history.IsCompleted(MonthKey(w.SettledMonth)))
        {
            settledScope = MonthScope(w.SettledMonth);
            units.Add(Maint(SoCalGasUnitKind.MaintSettled, MonthKey(w.SettledMonth), settledScope, 'S', $"month {settledScope} (settled)"));
        }

        // 6. The weekly audit: [T − MaintAuditDays, HotFrom − 1], minus the settled month read in this same run.
        var auditDays = new HashSet<DateTime>();
        if (maint && w.AuditDue)
        {
            var auditTo = settledScope is not null ? settledScope.From.AddDays(-1) : w.MaintHotFrom.AddDays(-1);
            var week = SoCalGasTime.IsoWeek(w.Slot.Date);
            var part = 0;
            for (var from = w.AuditFrom; from <= auditTo; from = from.AddDays(SoCalGasWindows.AuditPartDays))
            {
                var to = from.AddDays(SoCalGasWindows.AuditPartDays - 1);
                if (to > auditTo) to = auditTo;
                var scope = LedgerScope.Create(from, to);
                part++;
                units.Add(Maint(SoCalGasUnitKind.MaintAudit, $"maint;audit;week={week};part={part}", scope, 'A',
                    $"audit {scope} (week {week} part {part})"));
                foreach (var d in scope.Dates) auditDays.Add(d);
            }
        }

        // 7. Fills (P4): oldest first, capped, never from a failed history read or without a stored floor. A key that
        //    FAILED earlier today waits for tomorrow, so pages that always fail cannot take the whole cap every run.
        if (ops && _settings.FillSettledZone && _settings.OpsFillMaxUnitsPerRun > 0 && history.Available && vendorFloor is { } floor)
        {
            var built = 0;
            for (var d = floor.Date; d <= w.OpsFillTo && built < _settings.OpsFillMaxUnitsPerRun; d = d.AddDays(1))
            {
                var key = OpsSettledKey(d);
                if (history.IsCompleted(key) || history.FailedEarlierToday(key)) continue;
                built++;
                units.Add(Ops(d, SoCalGasUnitKind.OpsFill, key, 'F', "fill"));
            }
        }

        if (maint && _settings.FillSettledZone && _settings.MaintFillMaxUnitsPerRun > 0 && history.Available)
        {
            var built = 0;
            for (var m = w.HistoryStartMonth; m < w.SettledMonth && built < _settings.MaintFillMaxUnitsPerRun; m = m.AddMonths(1))
            {
                var key = MonthKey(m);
                var scope = MonthScope(m);
                if (history.IsCompleted(key) || history.FailedEarlierToday(key)) continue;
                if (scope.Dates.Any(auditDays.Contains)) continue; // the audit reads it this run; the fill takes it next run
                built++;
                units.Add(Maint(SoCalGasUnitKind.MaintFill, key, scope, 'S', $"month {scope} (fill)"));
            }
        }

        var duplicate = units.GroupBy(u => u.Key, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"SoCalGas: key '{duplicate.Key}' was built twice; units must never overlap.");

        var samePage = units.Where(u => u.EstimateDate is not null).GroupBy(u => u.EstimateDate!.Value).FirstOrDefault(g => g.Count() > 1);
        if (samePage is not null)
            throw new InvalidOperationException(
                $"SoCalGas: page {SoCalGasTime.Iso(samePage.Key)} was built in two Daily Operations units; tiers must never overlap.");

        return units;
    }

    /// <summary>The live unit (page T, key <c>ops;day={T};slot={yyyyMMddHHmm}</c>), or null when Daily Operations is disabled.</summary>
    public SoCalGasWorkUnit? BuildLive(SoCalGasWindows w) =>
        _settings.IsEnabled(SoCalGasDescriptors.DailyOperations)
            ? Ops(w.Today, SoCalGasUnitKind.OpsLive, LiveKey(w.Today, w.Slot), 'L', $"live (slot {SoCalGasTime.CompactMinute(w.Slot)})")
            : null;

    /// <summary><c>ops;day={T:yyyyMMdd};slot={yyyyMMddHHmm}</c> (slot, Central).</summary>
    public static string LiveKey(DateTime today, DateTime slotCentral) =>
        $"{OpsSettledKey(today)};slot={SoCalGasTime.CompactMinute(slotCentral)}";

    private IEnumerable<SoCalGasWorkUnit> BuildWindow(SoCalGasWindows w, Guid runId, LedgerProbeResult probe)
    {
        var window = LedgerScope.Create(w.WindowFrom, w.WindowTo);
        var token = probe.Outcome == LedgerProbeOutcome.Fetched ? probe.LastPublished?.Local : null;

        yield return Maint(SoCalGasUnitKind.MaintWindow, WindowKey(w.Today, token, runId), window, 'W',
            token is { } lp
                ? $"window {window} (Last Published {lp:yyyy-MM-dd HH:mm} PT)"
                : $"window {window} (token unknown: {(probe.Outcome == LedgerProbeOutcome.Fetched ? "stamp unparsable" : "probe failed")})");

        // The probe body is applied only when the window unit is skipped as already done (pipeline rule), so
        // today's column is stored hourly at ~7 KB on the wire instead of 2.4 MB. A failed probe, or an
        // unknown token (the window always runs), builds no probe apply.
        if (token is not null)
            yield return new SoCalGasWorkUnit
            {
                Endpoint = SoCalGasDescriptors.Maintenance,
                Kind = SoCalGasUnitKind.MaintProbe,
                ResumeKey = ProbeKey(w.Today, w.Slot),
                Scope = probe.Scope,
                ReadKind = 'P',
                Probe = probe,
                Label = $"probe {probe.Scope} (slot {SoCalGasTime.CompactHour(w.Slot)})"
            };
    }

    private static SoCalGasWorkUnit Ops(DateTime page, SoCalGasUnitKind kind, string key, char seenBy, string tier) => new()
    {
        Endpoint = SoCalGasDescriptors.DailyOperations,
        Kind = kind,
        ResumeKey = key,
        EstimateDate = page,
        SeenBy = seenBy,
        Label = $"page {SoCalGasTime.Iso(page)} ({tier})"
    };

    private static SoCalGasWorkUnit Maint(SoCalGasUnitKind kind, string key, LedgerScope scope, char readKind, string label) => new()
    {
        Endpoint = SoCalGasDescriptors.Maintenance,
        Kind = kind,
        ResumeKey = key,
        Scope = scope,
        ReadKind = readKind,
        Label = label
    };

    private static LedgerScope MonthScope(DateTime month) => LedgerScope.Create(month, SoCalGasTime.MonthEnd(month));

    /// <summary><c>ops;day={yyyyMMdd}</c>: the settled (and fill) key, and the prefix of the live and hot keys.</summary>
    public static string OpsSettledKey(DateTime page) => $"ops;day={SoCalGasTime.Compact(page)}";

    /// <summary><c>maint;m={yyyyMM}</c>: the settled (and fill) month key.</summary>
    public static string MonthKey(DateTime month) => $"maint;m={SoCalGasTime.CompactMonth(month)}";

    /// <summary><c>maint;day={T:yyyyMMdd};slot={yyyyMMddHH}</c>: the probe apply (slot hour, Central).</summary>
    public static string ProbeKey(DateTime today, DateTime slotCentral) =>
        $"maint;day={SoCalGasTime.Compact(today)};slot={SoCalGasTime.CompactHour(slotCentral)}";

    /// <summary>
    /// <c>maint;win;from={T};lp={Last Published, Pacific wall clock, yyyyMMddHHmm}</c> (R1), or
    /// <c>maint;win;from={T};lp=unknown;run={RunId:N}</c> when the token is unknown: unique per run, so it always runs.
    /// </summary>
    public static string WindowKey(DateTime today, DateTime? lastPublishedLocal, Guid runId) =>
        lastPublishedLocal is { } lp
            ? $"maint;win;from={SoCalGasTime.Compact(today)};lp={SoCalGasTime.CompactMinute(lp)}"
            : $"maint;win;from={SoCalGasTime.Compact(today)};lp=unknown;run={runId:N}";
}
