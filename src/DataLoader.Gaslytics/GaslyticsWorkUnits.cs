using DataLoader.Core.Abstractions;

namespace DataLoader.Gaslytics;

/// <summary>The tiers of design §4.1–§4.3. Also the order units are listed (and so started) in.</summary>
internal enum GaslyticsTier
{
    ForecastVintage,
    FlowsRecent,
    FlowsFarFuture,
    FlowsHot,
    FlowsSettled,
    FlowsAggregateHot,
    FlowsAggregateSettled,
    FlowsThr,
    FlowsAudit,
    FlowsFill,
    BalancesRecent,
    BalancesWeekly
}

/// <summary>One scope of one endpoint, read in full and applied once (P1, P2).</summary>
internal sealed class GaslyticsWorkUnit : WorkUnit
{
    public required GaslyticsScope Scope { get; init; }
    public required GaslyticsTier Tier { get; init; }
    public required string ResumeKey { get; init; }
    public required string Label { get; init; }

    /// <summary>Not started once the run has sent <c>RunRequestSoftCap</c> requests (§4.5); runs in a later slot.</summary>
    public bool Deferrable { get; init; }

    /// <summary>A fill unit (P4): also not started once today's ledger reaches <c>BackfillStopAtRequests</c>.</summary>
    public bool IsFill { get; init; }

    public GaslyticsEndpoint Endpoint => Scope.Endpoint;
    public override string Key => ResumeKey;
    public override string DisplayName => $"{Endpoint.Name} {Label}";
}

/// <summary>What the flows provider needs besides the run context (§6.1: probes + load history).</summary>
/// <param name="History">Completed settled keys; <see cref="GaslyticsHistory.Unavailable"/> disables the fill.</param>
/// <param name="VendorMin">The earliest Daily day the vendor serves; null disables Fill and Audit.</param>
/// <param name="Aggregates">Discovered period dates per aggregate frequency; null when the daily pass did not run discovery.</param>
internal sealed record GaslyticsFlowsInputs(
    GaslyticsHistory History,
    DateTime? VendorMin,
    IReadOnlyDictionary<string, IReadOnlyList<DateTime>>? Aggregates);

/// <summary>
/// Every date window of one run, computed once from the settings and the run's two clocks, and
/// shared by the provider AND the post-run validator so they cannot disagree (resume-key skill,
/// check 5).
///
/// <para><b>Two clocks (platform rule, §4.0).</b> <see cref="Slot"/> (the dispatcher's slot, else the
/// start, in Central) decides every key token (<c>run=</c>, <c>slot=</c>, <c>week=</c>, <c>audit=</c>)
/// and every hour gate. <see cref="Today"/> (the run START, in Central) decides every date window and
/// the forecast deadline. <c>LoaderRunContext.DateFrom/DateTo</c> are ignored (the host fills them on
/// every run; the Hyperion/GridStatusIO lesson).</para>
/// </summary>
internal sealed class GaslyticsWindows
{
    /// <summary>Pipeline-flows Daily descriptor floors (§4.1): 86 new rows still arrive at 10.8 days.</summary>
    public const int FlowsMinDaysBack = 28;

    /// <inheritdoc cref="FlowsMinDaysBack"/>
    public const int FlowsMinSettledAfterDays = 21;

    /// <summary>The audit cycle's fixed anchor, so every day is audited exactly once per cycle.</summary>
    public static readonly DateTime AuditEpoch = new(2000, 1, 1);

    public GaslyticsWindows(GaslyticsSettings settings, LoaderRunContext context)
        : this(settings, GaslyticsTime.ToCentral(context.StartedAtUtc), GaslyticsTime.ToCentral(context.ScheduleClockUtc),
               context.IsOnDemandRequest)
    {
    }

    public GaslyticsWindows(GaslyticsSettings settings, DateTime startCentral, DateTime slotCentral, bool onDemand)
    {
        StartCentral = startCentral;
        Today = startCentral.Date;
        Slot = slotCentral;
        OnDemand = onDemand;

        // Floors, never overrides: an operator setting can widen a horizon, never narrow one the
        // vendor needs. The settled band keeps at least one day, so Hot and Fill never touch.
        FlowsSettledAfterDays = Math.Max(Math.Max(0, settings.SettledAfterDays), FlowsMinSettledAfterDays);
        FlowsDaysBack = Math.Max(Math.Max(Math.Max(0, settings.DaysBack), FlowsMinDaysBack), FlowsSettledAfterDays + 1);

        // Clamped to the settle floor (defensive: Validate() rejects a wider value). A Recent window
        // reaching past it would run into the settled band and every run would throw "overlap".
        RecentFrom = Today.AddDays(-Math.Min(Math.Max(0, settings.RecentDaysBack), FlowsSettledAfterDays));
        RecentTo = Today.AddDays(Math.Max(0, settings.ForwardDays));
        FarFutureFrom = RecentTo.AddDays(1);

        HotFrom = Today.AddDays(-FlowsSettledAfterDays);
        HotTo = RecentFrom.AddDays(-1);

        SettledFrom = Today.AddDays(-FlowsDaysBack);
        SettledTo = Today.AddDays(-(FlowsSettledAfterDays + 1));

        FillTo = SettledFrom.AddDays(-1);
        ThrTo = FillTo;
        ThrFrom = Today.AddDays(-Math.Max(Math.Max(0, settings.ThrHotDays), FlowsDaysBack + 1));
        AuditTo = ThrFrom.AddDays(-1);

        DailyPass = onDemand || Slot.Hour >= settings.CorrectionHourCentral;

        BalancesRecentFrom = Today.AddDays(-(Math.Max(1, settings.BalancesRecentDays) - 1));
        BalancesFullTo = BalancesRecentFrom.AddDays(-1);
    }

    public DateTime StartCentral { get; }
    public DateTime Today { get; }
    public DateTime Slot { get; }
    public bool OnDemand { get; }

    /// <summary>Hot, aggregates, THR and audit run from <c>CorrectionHourCentral</c> on (or on demand).</summary>
    public bool DailyPass { get; }

    public int FlowsDaysBack { get; }
    public int FlowsSettledAfterDays { get; }

    public DateTime RecentFrom { get; }
    public DateTime RecentTo { get; }
    public DateTime FarFutureFrom { get; }
    public DateTime HotFrom { get; }
    public DateTime HotTo { get; }
    public DateTime SettledFrom { get; }
    public DateTime SettledTo { get; }
    public DateTime FillTo { get; }
    public DateTime ThrFrom { get; }
    public DateTime ThrTo { get; }
    public DateTime AuditTo { get; }

    public DateTime BalancesRecentFrom { get; }
    public DateTime BalancesFullTo { get; }

    /// <summary>The validator's flows window: [today−(FlowsDaysBack+7), today−1] (35 with the floors).</summary>
    public int ValidatorFlowsCheckDays => FlowsDaysBack + 7;

    /// <summary>The validator's balances window: the recent tier's closed part, [today−399, today−1].</summary>
    public int ValidatorBalancesCheckDays => (Today - BalancesRecentFrom).Days;
}

/// <summary>
/// Builds the units of one run (design §4). A PURE function of the settings, the run context and
/// what the pipeline read first (load history, VendorMin, aggregate discovery): it sends nothing,
/// so every key, window and gate is testable without a vendor or a database.
/// </summary>
internal sealed class GaslyticsWorkUnitProvider
{
    private readonly GaslyticsSettings _settings;

    public GaslyticsWorkUnitProvider(GaslyticsSettings settings) => _settings = settings;

    // ---- modeled-demand-forecast (§4.3) --------------------------------------------------------

    public List<GaslyticsWorkUnit> BuildForecast(GaslyticsWindows w) => new()
    {
        new GaslyticsWorkUnit
        {
            Scope = GaslyticsScope.Forecast(),
            Tier = GaslyticsTier.ForecastVintage,
            ResumeKey = $"{GaslyticsDescriptors.ForecastName};run={GaslyticsTime.CompactHour(w.Slot)}",
            Label = $"current vintage (run {GaslyticsTime.CompactHour(w.Slot)})"
        }
    };

    // ---- pipeline-flows (§4.1) -----------------------------------------------------------------

    public List<GaslyticsWorkUnit> BuildFlows(GaslyticsWindows w, GaslyticsFlowsInputs inputs)
    {
        const string name = GaslyticsDescriptors.FlowsName;
        var units = new List<GaslyticsWorkUnit>();
        var hour = GaslyticsTime.CompactHour(w.Slot);
        var day = GaslyticsTime.Compact(w.Slot.Date);
        var history = inputs.History;

        // Recent: every run, D in [today−3, today+2]. D+2 (and beyond) is legitimately empty and
        // shrink-exempt: forward schedules come and go (API §3.15).
        for (var d = w.RecentFrom; d <= w.RecentTo; d = d.AddDays(1))
        {
            var forward = d >= w.Today.AddDays(2);
            units.Add(Unit(GaslyticsScope.FlowsDay(d, emptySucceeds: forward, shrinkExempt: forward),
                GaslyticsTier.FlowsRecent, $"{name};day={GaslyticsTime.Iso(d)};run={hour}",
                $"day {GaslyticsTime.Iso(d)} (recent, run {hour})"));
        }

        // Far future: every run, [today+3, open).
        units.Add(Unit(GaslyticsScope.FlowsFuture(w.FarFutureFrom), GaslyticsTier.FlowsFarFuture,
            $"{name};future;run={hour}", $"future from {GaslyticsTime.Iso(w.FarFutureFrom)} (run {hour})"));

        if (w.DailyPass)
            for (var d = w.HotFrom; d <= w.HotTo; d = d.AddDays(1))
                units.Add(Unit(GaslyticsScope.FlowsDay(d, false, false), GaslyticsTier.FlowsHot,
                    $"{name};day={GaslyticsTime.Iso(d)};run={day}", $"day {GaslyticsTime.Iso(d)} (hot, {day})",
                    deferrable: true));

        // Settled band: each day's one final read under its stable key, every run until done.
        for (var d = w.SettledFrom; d <= w.SettledTo; d = d.AddDays(1))
        {
            var key = SettledDayKey(d);
            if (history.Available && history.IsCompleted(key)) continue;
            units.Add(Unit(GaslyticsScope.FlowsDay(d, false, false), GaslyticsTier.FlowsSettled, key,
                $"day {GaslyticsTime.Iso(d)} (settled)", deferrable: true));
        }

        // The fill (P4): oldest first, only with a readable history and a known VendorMin.
        var fillDays = new List<DateTime>();
        var fillEnabled = _settings.FillSettledZone && history.Available && inputs.VendorMin is not null;
        if (fillEnabled)
            for (var d = inputs.VendorMin!.Value.Date; d <= w.FillTo; d = d.AddDays(1))
                if (!history.IsCompleted(SettledDayKey(d)))
                    fillDays.Add(d);

        // Aggregates: discovered, never computed. Hot until the period ends + the settle floor.
        if (w.DailyPass && inputs.Aggregates is not null)
        {
            var settled = new List<(DateTime Period, string Frequency)>();
            foreach (var frequency in GaslyticsDescriptors.FlowAggregateFrequencies)
            {
                if (!inputs.Aggregates.TryGetValue(frequency, out var periods)) continue;
                foreach (var p in periods.OrderBy(x => x))
                {
                    var hot = w.Today.AddDays(-w.FlowsSettledAfterDays) <= GaslyticsTime.PeriodEnd(p, frequency);
                    if (hot)
                        units.Add(Unit(GaslyticsScope.FlowsAggregate(p, frequency), GaslyticsTier.FlowsAggregateHot,
                            $"{name};freq={frequency};day={GaslyticsTime.Iso(p)};run={day}",
                            $"{frequency} {GaslyticsTime.Iso(p)} (hot, {day})", deferrable: true));
                    else if (_settings.FillSettledZone && history.Available &&
                             !history.IsCompleted(SettledAggregateKey(frequency, p)))
                        settled.Add((p, frequency));
                }
            }

            foreach (var (p, frequency) in settled.OrderBy(s => s.Period).ThenBy(s => s.Frequency, StringComparer.Ordinal))
                units.Add(Unit(GaslyticsScope.FlowsAggregate(p, frequency), GaslyticsTier.FlowsAggregateSettled,
                    SettledAggregateKey(frequency, p), $"{frequency} {GaslyticsTime.Iso(p)} (settled)",
                    deferrable: true, isFill: true));
        }

        // THR warm: one Daily THR range a day. A fill unit reads its whole day, THR rows included, so
        // the range is SPLIT around this run's fill days and no two units overlap. Unsplit, the key is
        // `thr;run=D`; a segment's key names its range, so each segment is its own unit.
        if (w.DailyPass && w.ThrFrom <= w.ThrTo)
        {
            var segments = Segments(w.ThrFrom, w.ThrTo, fillDays);
            var whole = segments.Count == 1 && segments[0].From == w.ThrFrom && segments[0].To == w.ThrTo;
            foreach (var (from, to) in segments)
                units.Add(Unit(GaslyticsScope.FlowsThr(from, to), GaslyticsTier.FlowsThr,
                    whole ? $"{name};thr;run={day}"
                          : $"{name};thr;from={GaslyticsTime.Iso(from)};to={GaslyticsTime.Iso(to)};run={day}",
                    $"THR {GaslyticsTime.Iso(from)}..{GaslyticsTime.Iso(to)} ({day})", deferrable: true));
        }

        // Audit (O4): each settled day older than the THR tier, re-read once per AuditCycleDays.
        if (w.DailyPass && _settings.AuditCycleDays > 0 && inputs.VendorMin is not null)
        {
            var cycle = _settings.AuditCycleDays;
            var slotPhase = Mod((w.Slot.Date - GaslyticsWindows.AuditEpoch).Days, cycle);
            var fillSet = fillDays.ToHashSet();
            var from = inputs.VendorMin.Value.Date.AddDays(Math.Max(0, _settings.VendorHistoryMarginDays));

            for (var d = from; d <= w.AuditTo; d = d.AddDays(1))
            {
                if (Mod((d - GaslyticsWindows.AuditEpoch).Days, cycle) != slotPhase) continue;
                if (fillSet.Contains(d)) continue; // the fill reads it under its settled key
                units.Add(Unit(GaslyticsScope.FlowsDay(d, false, false), GaslyticsTier.FlowsAudit,
                    $"{name};day={GaslyticsTime.Iso(d)};audit={day}", $"day {GaslyticsTime.Iso(d)} (audit, {day})",
                    deferrable: true));
            }
        }

        foreach (var d in fillDays)
            units.Add(Unit(GaslyticsScope.FlowsDay(d, false, false), GaslyticsTier.FlowsFill, SettledDayKey(d),
                $"day {GaslyticsTime.Iso(d)} (fill)", deferrable: true, isFill: true));

        AssertNoOverlap(units);
        return units;
    }

    /// <summary>The stable settled key of a Daily flow day, shared by the settled band and the fill.</summary>
    public static string SettledDayKey(DateTime day) => $"{GaslyticsDescriptors.FlowsName};day={GaslyticsTime.Iso(day)}";

    /// <summary>The stable settled key of an aggregate period.</summary>
    public static string SettledAggregateKey(string frequency, DateTime period) =>
        $"{GaslyticsDescriptors.FlowsName};freq={frequency};day={GaslyticsTime.Iso(period)}";

    // ---- market-balances-data (§4.2) -----------------------------------------------------------

    public List<GaslyticsWorkUnit> BuildBalances(GaslyticsWindows w)
    {
        const string name = GaslyticsDescriptors.BalancesName;
        var units = new List<GaslyticsWorkUnit>();
        var frequencies = (_settings.BalancesFrequencies ?? new List<string>())
            .Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim())
            .Distinct(StringComparer.Ordinal).ToList();

        // Recent: [today−399, open) per frequency, keyed on the latest read hour at or before the
        // slot, so a failed 08:10 read is retried at 09:10 under the same key.
        var readSlot = LatestReadSlot(w.Slot);
        if (readSlot is { } rs)
        {
            var slotToken = $"{GaslyticsTime.Compact(rs.Date)}-{rs.Hour:00}";
            var ceilingDays = Math.Max(1, _settings.BalancesRecentDays) + 31;
            foreach (var frequency in frequencies)
                units.Add(Unit(GaslyticsScope.Balances(w.BalancesRecentFrom, null, frequency, ceilingDays),
                    GaslyticsTier.BalancesRecent, $"{name};freq={frequency};recent;slot={slotToken}",
                    $"{frequency} from {GaslyticsTime.Iso(w.BalancesRecentFrom)} (recent, slot {slotToken})"));
        }

        // Weekly full refresh: each calendar year from BalancesHistoryStart, clipped at today−400.
        // The FIRST refresh is the backfill. Keyed on the latest refresh start at or before the slot.
        var week = LatestRefreshDay(w);
        var start = _settings.BalancesHistoryStart.Date;
        for (var year = start.Year; year <= w.BalancesFullTo.Year; year++)
        {
            var from = new DateTime(year, 1, 1) < start ? start : new DateTime(year, 1, 1);
            var to = new DateTime(year, 12, 31) > w.BalancesFullTo ? w.BalancesFullTo : new DateTime(year, 12, 31);
            if (from > to) continue;

            foreach (var frequency in frequencies)
                units.Add(Unit(GaslyticsScope.Balances(from, to, frequency, (to - from).Days + 1),
                    GaslyticsTier.BalancesWeekly,
                    $"{name};freq={frequency};year={year};week={GaslyticsTime.Compact(week)}",
                    $"{frequency} {GaslyticsTime.Iso(from)}..{GaslyticsTime.Iso(to)} (week of {GaslyticsTime.Iso(week)})",
                    deferrable: true));
        }

        AssertNoOverlap(units);
        return units;
    }

    /// <summary>
    /// The latest (date, hour) at or before <paramref name="slot"/> whose hour is a
    /// <c>BalancesReadHoursCentral</c> entry: today's, else yesterday's last read hour. Null only
    /// when no read hour is configured.
    /// </summary>
    internal (DateTime Date, int Hour)? LatestReadSlot(DateTime slot)
    {
        var hours = (_settings.BalancesReadHoursCentral ?? new List<int>())
            .Where(h => h is >= 0 and <= 23).Distinct().OrderBy(h => h).ToList();
        if (hours.Count == 0) return null;

        var today = hours.Where(h => h <= slot.Hour).ToList();
        return today.Count > 0 ? (slot.Date, today.Max()) : (slot.Date.AddDays(-1), hours.Max());
    }

    /// <summary>
    /// The weekly refresh's key date: the latest <c>FullRefreshDay</c> at or before the slot whose
    /// <c>FullRefreshHourCentral</c> has passed (so before 10:00 on the refresh day, last week's
    /// units continue). On-demand runs bypass the hour gate (§4.0), never the key rule otherwise.
    /// </summary>
    internal DateTime LatestRefreshDay(GaslyticsWindows w)
    {
        var day = GaslyticsTime.LastWeekday(w.Slot.Date, _settings.FullRefreshDay);
        if (day == w.Slot.Date && w.Slot.Hour < _settings.FullRefreshHourCentral && !w.OnDemand)
            day = day.AddDays(-7);
        return day;
    }

    // ---- shared --------------------------------------------------------------------------------

    private static GaslyticsWorkUnit Unit(
        GaslyticsScope scope, GaslyticsTier tier, string key, string label, bool deferrable = false, bool isFill = false) => new()
    {
        Scope = scope,
        Tier = tier,
        ResumeKey = key,
        Label = label,
        Deferrable = deferrable,
        IsFill = isFill
    };

    private static int Mod(int value, int modulus) => ((value % modulus) + modulus) % modulus;

    /// <summary>The maximal sub-ranges of [<paramref name="from"/>, <paramref name="to"/>] that contain none of <paramref name="excluded"/>.</summary>
    internal static List<(DateTime From, DateTime To)> Segments(DateTime from, DateTime to, IEnumerable<DateTime> excluded)
    {
        var holes = excluded.Select(d => d.Date).Where(d => d >= from && d <= to).Distinct().OrderBy(d => d);
        var segments = new List<(DateTime From, DateTime To)>();
        var start = from;
        foreach (var hole in holes)
        {
            if (hole > start) segments.Add((start, hole.AddDays(-1)));
            start = hole.AddDays(1);
        }

        if (start <= to) segments.Add((start, to));
        return segments;
    }

    /// <summary>
    /// §4.1: no two units of one run may cover the same live row, and no key may repeat. Both are
    /// programming errors in this provider, so they throw.
    /// </summary>
    internal static void AssertNoOverlap(IReadOnlyList<GaslyticsWorkUnit> units)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var unit in units)
            if (!keys.Add(unit.Key))
                throw new InvalidOperationException($"Gaslytics: work-unit key '{unit.Key}' appears twice in one run.");

        foreach (var group in units.Where(u => !u.Scope.IsVintage)
                                   .GroupBy(u => (u.Endpoint.Name, u.Scope.DateFrequency)))
        {
            var sorted = group.OrderBy(u => u.Scope.From).ToList();
            for (var i = 0; i < sorted.Count; i++)
            {
                var end = sorted[i].Scope.To ?? DateTime.MaxValue.Date;
                for (var j = i + 1; j < sorted.Count && sorted[j].Scope.From <= end; j++)
                    if (sorted[i].Scope.Overlaps(sorted[j].Scope))
                        throw new InvalidOperationException(
                            $"Gaslytics: units '{sorted[i].Key}' and '{sorted[j].Key}' overlap " +
                            $"({sorted[i].Scope.Describe()} / {sorted[j].Scope.Describe()}).");
            }
        }
    }
}
