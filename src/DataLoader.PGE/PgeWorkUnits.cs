using DataLoader.Core.Abstractions;
using DataLoader.Core.Time;

namespace DataLoader.PGE;

/// <summary>The unit kinds of design §5, in run order (§5.6).</summary>
internal enum PgeUnitKind
{
    /// <summary><c>fc;ep={ep};issue={T:yyyyMMdd};slot={yyyyMMddHHmm}</c>: T..T+3, every run (late window included).</summary>
    Forecast,

    /// <summary><c>act;ep={ep};recent;run={yyyyMMddHH}</c>: [T − 3, T − 1], first run of each recent hour.</summary>
    Recent,

    /// <summary><c>act;ep={ep};hot;run={yyyyMMdd}</c>: [HotFrom, T − 4], first run at or after the correction hour.</summary>
    Hot,

    /// <summary><c>act;ep={ep};m={yyyyMM}</c>: the newest settled-eligible month, once.</summary>
    Settled,

    /// <summary><c>act;ep={ep};audit;week={yyyy-'W'ww};part={n}</c>: the weekly late-revision audit, ≤ 61-day parts.</summary>
    Audit,

    /// <summary><c>act;ep={ep};m={yyyyMM}</c> (the settled key): months from <c>ActualHistoryStart</c> without a completed key (P4, S4).</summary>
    Fill
}

/// <summary>One unit of one run.</summary>
internal sealed class PgeWorkUnit : WorkUnit
{
    public required PgeEndpoint Endpoint { get; init; }
    public required PgeUnitKind Kind { get; init; }
    public required string ResumeKey { get; init; }
    public required string Label { get; init; }
    public required ArchiveScope Scope { get; init; }

    /// <summary>The issue day T of a forecast unit.</summary>
    public DateTime? IssueDate { get; init; }

    public override string Key => ResumeKey;
    public override string DisplayName => $"{Endpoint.Name} {Label}";
}

/// <summary>One endpoint's actual-side windows (its effective horizon is max(setting, descriptor floor)).</summary>
internal sealed class PgeEndpointWindows
{
    public PgeEndpointWindows(PgeEndpoint endpoint, PgeSettings settings, DateTime today)
    {
        Endpoint = endpoint;
        SettledAfterDays = Math.Max(Math.Max(0, settings.SettledAfterDays), endpoint.MinSettledAfterDays);
        DaysBack = Math.Max(Math.Max(Math.Max(0, settings.DaysBack), endpoint.MinDaysBack), SettledAfterDays);
        HotFrom = PgeTime.HotFrom(today, SettledAfterDays);
        SettledMonth = PgeTime.MonthStart(HotFrom.AddDays(-1));

        // Recent [T − RecentActualDays, T − 1] and hot [HotFrom, T − RecentActualDays − 1]; clipped so they never overlap
        // the settled months (only possible with a horizon below the shipped 10/10).
        RecentFrom = today.AddDays(-Math.Max(1, settings.RecentActualDays));
        if (RecentFrom < HotFrom) RecentFrom = HotFrom;
        RecentTo = today.AddDays(-1);
        HotTo = RecentFrom.AddDays(-1);
    }

    public PgeEndpoint Endpoint { get; }
    public int SettledAfterDays { get; }
    public int DaysBack { get; }

    /// <summary>The first day of the oldest month not yet settled-eligible.</summary>
    public DateTime HotFrom { get; }

    public DateTime HotTo { get; }
    public DateTime RecentFrom { get; }
    public DateTime RecentTo { get; }

    /// <summary>The newest settled-eligible month (its first day).</summary>
    public DateTime SettledMonth { get; }
}

/// <summary>
/// Every window and gate of one run, computed once from the settings and the run's two clocks, shared by the
/// provider and the post-run validator (resume-key skill check 5). <see cref="Slot"/> (Central) decides key
/// tokens and hour gates; <see cref="Today"/> = T, the PACIFIC date of the run start, decides windows. A late-window
/// run at 00:12 CT is 22:12 PT of the PREVIOUS day, so it reads issue day T = the previous Central date (§3, §5.1).
/// </summary>
internal sealed class PgeWindows
{
    /// <summary>Actual tiers never run in the late window (00:12–01:57 CT): they are gated to slot hours from here on (§5.1).</summary>
    public const int ActualTiersFromHourCentral = 7;

    /// <summary>The largest audit part (design §5.3).</summary>
    public const int AuditPartDays = 61;

    public PgeWindows(PgeSettings settings, LoaderRunContext context)
        : this(settings, context.StartedAtUtc, context.ScheduleClockUtc)
    {
    }

    public PgeWindows(PgeSettings settings, DateTime startUtc, DateTime slotUtc)
    {
        StartUtc = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
        Today = UsPacificTime.DateOf(StartUtc);
        Slot = PgeTime.ToCentral(slotUtc);
        TodayStartUtc = PgeTime.CentralToUtc(PgeTime.ToCentral(StartUtc).Date);

        ActualTiersDue = Slot.Hour >= ActualTiersFromHourCentral;
        RecentDue = ActualTiersDue && settings.RecentActualHoursCentral?.Contains(Slot.Hour) == true;
        CorrectionDue = ActualTiersDue && Slot.Hour >= settings.CorrectionHourCentral;
        AuditDue = CorrectionDue && Slot.DayOfWeek == settings.AuditDay && settings.AuditDays > 0;
        AuditFrom = Today.AddDays(-Math.Max(0, settings.AuditDays));
        HistoryStartMonth = PgeTime.MonthStart(settings.ActualHistoryStart.Date);

        Endpoints = PgeDescriptors.All.ToDictionary(e => e.Name, e => new PgeEndpointWindows(e, settings, Today), StringComparer.Ordinal);
    }

    public DateTime StartUtc { get; }

    /// <summary>T: the Pacific date of the run start ("vendor today"), the forecast's issue day.</summary>
    public DateTime Today { get; }

    public DateTime Slot { get; }

    /// <summary>Central midnight of the start's Central date, in UTC: "failed earlier today" for the fill.</summary>
    public DateTime TodayStartUtc { get; }

    public bool ActualTiersDue { get; }
    public bool RecentDue { get; }
    public bool CorrectionDue { get; }
    public bool AuditDue { get; }
    public DateTime AuditFrom { get; }
    public DateTime HistoryStartMonth { get; }

    public IReadOnlyDictionary<string, PgeEndpointWindows> Endpoints { get; }

    public PgeEndpointWindows For(PgeEndpoint endpoint) => Endpoints[endpoint.Name];

    /// <summary>The forecast read: T..T+3.</summary>
    public DateTime ForecastTo => Today.AddDays(PgeDescriptors.ForecastDays);
}

/// <summary>
/// Builds the units of one run (design §5). A PURE function of the settings, the windows and the load history:
/// it sends nothing, so every key, window and gate is testable without a vendor or a database.
/// </summary>
internal sealed class PgeWorkUnitProvider
{
    private readonly PgeSettings _settings;

    public PgeWorkUnitProvider(PgeSettings settings) => _settings = settings;

    /// <summary>
    /// The run's units in RUN order (§5.6): forecasts → recent → hot → settled → audit → fill. Throws if a key
    /// would appear twice, or if two actual units of one endpoint would cover the same gas day.
    /// </summary>
    public IReadOnlyList<PgeWorkUnit> Build(PgeWindows w, PgeLoadHistorySnapshot history)
    {
        var endpoints = PgeDescriptors.All.Where(_settings.IsEnabled).ToList();
        var units = new List<PgeWorkUnit>();
        var slotMinute = PgeTime.CompactMinute(w.Slot);
        var hourToken = PgeTime.CompactHour(w.Slot);
        var dayToken = PgeTime.Compact(w.Slot.Date);
        var week = PgeTime.IsoWeek(w.Slot.Date);

        // 1. Forecasts: every run, late window included.
        foreach (var e in endpoints)
            units.Add(Unit(e, PgeUnitKind.Forecast, $"fc;ep={e.Name};issue={PgeTime.Compact(w.Today)};slot={slotMinute}",
                ArchiveScope.Create(e, w.Today, w.ForecastTo), $"forecast issue {PgeTime.Iso(w.Today)} (slot {slotMinute})", w.Today));

        if (!w.ActualTiersDue)
            return Checked(units);

        // 2. Recent: hourly.
        if (w.RecentDue)
            foreach (var e in endpoints)
            {
                var ew = w.For(e);
                if (ew.RecentFrom <= ew.RecentTo)
                    units.Add(Unit(e, PgeUnitKind.Recent, $"act;ep={e.Name};recent;run={hourToken}",
                        ArchiveScope.Create(e, ew.RecentFrom, ew.RecentTo), $"recent {PgeTime.Iso(ew.RecentFrom)}..{PgeTime.Iso(ew.RecentTo)} (run {hourToken})"));
            }

        // 3. Hot: the daily pass.
        if (w.CorrectionDue)
            foreach (var e in endpoints)
            {
                var ew = w.For(e);
                if (ew.HotFrom <= ew.HotTo)
                    units.Add(Unit(e, PgeUnitKind.Hot, $"act;ep={e.Name};hot;run={dayToken}",
                        ArchiveScope.Create(e, ew.HotFrom, ew.HotTo), $"hot {PgeTime.Iso(ew.HotFrom)}..{PgeTime.Iso(ew.HotTo)} (run {dayToken})"));
            }

        // 4. Settled: the newest eligible month, once (skipped before any request when the history says done).
        var settledBuilt = new Dictionary<string, ArchiveScope>(StringComparer.Ordinal);
        foreach (var e in endpoints)
        {
            var ew = w.For(e);
            var key = MonthKey(e, ew.SettledMonth);
            if (ew.SettledMonth < w.HistoryStartMonth || history.IsCompleted(key)) continue;
            var scope = MonthScope(e, ew.SettledMonth);
            settledBuilt[e.Name] = scope;
            units.Add(Unit(e, PgeUnitKind.Settled, key, scope, $"month {PgeTime.CompactMonth(ew.SettledMonth)} (settled)"));
        }

        // 5. Audit: [T − AuditDays, HotFrom − 1] in ≤ 61-day parts, minus the settled month read in this same run.
        var auditDays = new Dictionary<string, HashSet<DateTime>>(StringComparer.Ordinal);
        if (w.AuditDue)
            foreach (var e in endpoints)
            {
                var ew = w.For(e);
                var days = auditDays[e.Name] = new HashSet<DateTime>();
                var auditTo = settledBuilt.TryGetValue(e.Name, out var settled) ? settled.From.AddDays(-1) : ew.HotFrom.AddDays(-1);
                var part = 0;
                for (var from = w.AuditFrom; from <= auditTo; from = from.AddDays(PgeWindows.AuditPartDays))
                {
                    var to = from.AddDays(PgeWindows.AuditPartDays - 1);
                    if (to > auditTo) to = auditTo;
                    part++;
                    units.Add(Unit(e, PgeUnitKind.Audit, $"act;ep={e.Name};audit;week={week};part={part}",
                        ArchiveScope.Create(e, from, to), $"audit {PgeTime.Iso(from)}..{PgeTime.Iso(to)} (week {week} part {part})"));
                    for (var d = from; d <= to; d = d.AddDays(1)) days.Add(d);
                }
            }

        // 6. Fill (P4, S4): months oldest first, both endpoints in step, capped; never from a failed history read.
        //    A key that FAILED earlier today waits for tomorrow; a month the audit reads this run waits for the next run.
        if (_settings.FillSettledZone && _settings.FillMaxUnitsPerRun > 0 && history.Available)
        {
            var built = 0;
            var newestSettled = endpoints.Count == 0 ? w.HistoryStartMonth : endpoints.Max(e => w.For(e).SettledMonth);
            for (var m = w.HistoryStartMonth; m < newestSettled && built < _settings.FillMaxUnitsPerRun; m = m.AddMonths(1))
                foreach (var e in endpoints)
                {
                    if (built >= _settings.FillMaxUnitsPerRun) break;
                    if (m >= w.For(e).SettledMonth) continue;
                    var key = MonthKey(e, m);
                    if (history.IsCompleted(key) || history.FailedEarlierToday(key)) continue;
                    var scope = MonthScope(e, m);
                    if (auditDays.TryGetValue(e.Name, out var days) && Overlaps(scope, days)) continue;
                    built++;
                    units.Add(Unit(e, PgeUnitKind.Fill, key, scope, $"month {PgeTime.CompactMonth(m)} (fill)"));
                }
        }

        return Checked(units);
    }

    private static IReadOnlyList<PgeWorkUnit> Checked(List<PgeWorkUnit> units)
    {
        var duplicate = units.GroupBy(u => u.Key, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"PGE: key '{duplicate.Key}' was built twice; units must never overlap.");

        foreach (var group in units.Where(u => u.Kind != PgeUnitKind.Forecast).GroupBy(u => u.Endpoint.Name))
        {
            var seen = new HashSet<DateTime>();
            foreach (var u in group)
                for (var d = u.Scope.From; d <= u.Scope.To; d = d.AddDays(1))
                    if (!seen.Add(d))
                        throw new InvalidOperationException(
                            $"PGE: {group.Key} gas day {PgeTime.Iso(d)} was built in two actual units; recent, hot, settled, audit and fill must never overlap.");
        }

        return units;
    }

    private static bool Overlaps(ArchiveScope scope, HashSet<DateTime> days)
    {
        for (var d = scope.From; d <= scope.To; d = d.AddDays(1))
            if (days.Contains(d)) return true;
        return false;
    }

    private static PgeWorkUnit Unit(PgeEndpoint e, PgeUnitKind kind, string key, ArchiveScope scope, string label, DateTime? issue = null) => new()
    {
        Endpoint = e,
        Kind = kind,
        ResumeKey = key,
        Scope = scope,
        Label = label,
        IssueDate = issue
    };

    private static ArchiveScope MonthScope(PgeEndpoint e, DateTime month) => ArchiveScope.Create(e, month, PgeTime.MonthEnd(month));

    /// <summary><c>act;ep={ep};m={yyyyMM}</c>: the settled (and fill) month key.</summary>
    public static string MonthKey(PgeEndpoint e, DateTime month) => $"act;ep={e.Name};m={PgeTime.CompactMonth(month)}";
}
