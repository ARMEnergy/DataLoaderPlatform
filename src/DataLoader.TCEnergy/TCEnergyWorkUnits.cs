using DataLoader.Core.Abstractions;

namespace DataLoader.TCEnergy;

/// <summary>The unit kinds of design §5, in the order units are listed (and so started).</summary>
internal enum TCEnergyUnitKind
{
    /// <summary><c>dop;lm={UTC yyyyMMddHHmmss}</c> or <c>dop;lm=none;run={RunId:N}</c>: one DOP publication (R1), body held.</summary>
    Dop,

    /// <summary><c>dop;fetch-failed;run={RunId:N}</c>: the probe GET failed after retries; fails at once.</summary>
    DopFetchFailed,

    /// <summary><c>gdsr;day={yyyyMMdd};run={yyyyMMddHH}</c>: D = today − 1, re-read hourly; "not yet" is a 0-row success.</summary>
    GdsrFresh,

    /// <summary><c>gdsr;day={yyyyMMdd};run={yyyyMMdd}</c>: today − SettledAfterDays &lt; D ≤ today − 2, re-read daily.</summary>
    GdsrHot,

    /// <summary><c>gdsr;day={yyyyMMdd}</c>: today − DaysBack ≤ D ≤ today − SettledAfterDays, read once.</summary>
    GdsrSettled,

    /// <summary><c>gdsr;day={yyyyMMdd}</c> (the settled key): a day before the band with no completed key (P4).</summary>
    GdsrFill,

    /// <summary><c>chart;slot={yyyyMMdd}-{HH}</c>: the whole window, at each configured read hour.</summary>
    Chart,

    /// <summary><c>dop-history;run={yyyyMMdd}</c>: the vendor's history file, once a day from <c>DopHistoryHourCentral</c>.</summary>
    DopHistory
}

/// <summary>One unit of one run.</summary>
internal sealed class TCEnergyWorkUnit : WorkUnit
{
    public required TCEnergyEndpoint Endpoint { get; init; }
    public required TCEnergyUnitKind Kind { get; init; }
    public required string ResumeKey { get; init; }
    public required string Label { get; init; }

    /// <summary>The gas day of a GDSR unit.</summary>
    public DateTime? GasDay { get; init; }

    /// <summary>The DOP probe's result for a <see cref="TCEnergyUnitKind.Dop"/> or <see cref="TCEnergyUnitKind.DopFetchFailed"/> unit.</summary>
    public DopProbeResult? Probe { get; init; }

    public override string Key => ResumeKey;
    public override string DisplayName => $"{Endpoint.Name} {Label}";
}

/// <summary>
/// Every date window and gate of one run, computed once from the settings and the run's two clocks, and
/// shared by the provider AND the post-run validator so they cannot disagree (resume-key skill check 5).
///
/// <para><b>Two clocks (platform rule, design §5.1).</b> <see cref="Slot"/> (the dispatcher's slot, else
/// the start, in Central) decides every key token (<c>run=</c>, <c>slot=</c>) and every hour gate.
/// <see cref="Today"/> (the run START, in Central) decides every date window. <c>DateFrom</c>/<c>DateTo</c>
/// are ignored. On-demand runs build the same keys and gates as scheduled ones.</para>
/// </summary>
internal sealed class TCEnergyWindows
{
    /// <summary>GDSR descriptor floors (§5.2): v3 is final by D+1 ~16:02 UTC, so 2/2 can never freeze v1/v2.</summary>
    public const int GdsrMinDaysBack = 2;

    /// <inheritdoc cref="GdsrMinDaysBack"/>
    public const int GdsrMinSettledAfterDays = 2;

    public TCEnergyWindows(TCEnergySettings settings, LoaderRunContext context)
        : this(settings, TCEnergyTime.ToCentral(context.StartedAtUtc), TCEnergyTime.ToCentral(context.ScheduleClockUtc),
               context.IsOnDemandRequest)
    {
    }

    public TCEnergyWindows(TCEnergySettings settings, DateTime startCentral, DateTime slotCentral, bool onDemand)
    {
        StartCentral = startCentral;
        Today = startCentral.Date;
        TodayStartUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(Today, DateTimeKind.Unspecified), TCEnergyTime.Central);
        Slot = slotCentral;
        OnDemand = onDemand;

        // Floors, never overrides: a setting can widen a horizon, never narrow one the vendor needs. The
        // settled band keeps at least one day (DaysBack ≥ SettledAfterDays), so Hot and Fill never touch.
        GdsrSettledAfterDays = Math.Max(Math.Max(0, settings.SettledAfterDays), GdsrMinSettledAfterDays);
        GdsrDaysBack = Math.Max(Math.Max(Math.Max(0, settings.DaysBack), GdsrMinDaysBack), GdsrSettledAfterDays);
        HistoryStart = settings.GdsrHistoryStart.Date < TCEnergyEndpoints.GdsrVendorHistoryStart
            ? TCEnergyEndpoints.GdsrVendorHistoryStart
            : settings.GdsrHistoryStart.Date;

        FreshDay = Today.AddDays(-1);
        HotFrom = Today.AddDays(-(GdsrSettledAfterDays - 1));
        HotTo = Today.AddDays(-2);
        SettledFrom = Today.AddDays(-GdsrDaysBack);
        SettledTo = Today.AddDays(-GdsrSettledAfterDays);
        FillTo = SettledFrom.AddDays(-1);

        DopHistoryDue = Slot.Hour >= settings.DopHistoryHourCentral;

        var hours = settings.ChartReadHoursCentral ?? new List<int>();
        ChartSlotHour = hours.Where(h => h is >= 0 and <= 23 && h <= Slot.Hour).Select(h => (int?)h).DefaultIfEmpty(null).Max();
    }

    public DateTime StartCentral { get; }
    public DateTime Today { get; }

    /// <summary>Midnight of <see cref="Today"/> (Central) in UTC: "failed earlier today" for the fill.</summary>
    public DateTime TodayStartUtc { get; }

    public DateTime Slot { get; }
    public bool OnDemand { get; }

    public int GdsrDaysBack { get; }
    public int GdsrSettledAfterDays { get; }
    public DateTime HistoryStart { get; }

    /// <summary>D = today − 1: the only day where 500 "not enough data" or 502 means "not yet".</summary>
    public DateTime FreshDay { get; }

    /// <summary>The daily correction pass: [today − (SettledAfterDays − 1), today − 2]; empty when SettledAfterDays = 2.</summary>
    public DateTime HotFrom { get; }

    public DateTime HotTo { get; }

    /// <summary>The settled band: [today − DaysBack, today − SettledAfterDays] (one day with 10/10).</summary>
    public DateTime SettledFrom { get; }

    public DateTime SettledTo { get; }

    /// <summary>The fill (P4) covers [GdsrHistoryStart, FillTo], oldest first.</summary>
    public DateTime FillTo { get; }

    /// <summary>The history file is read at the first run at or after <c>DopHistoryHourCentral</c> (slot clock).</summary>
    public bool DopHistoryDue { get; }

    /// <summary>The latest configured chart hour at or before the slot hour; null before the first one.</summary>
    public int? ChartSlotHour { get; }

    /// <summary>
    /// The validator's GDSR window (check 1): the hot band [today − 9, today − 2] with 10/10, i.e. every day
    /// the daily pass re-reads. Clamped to one day when the hot band is empty.
    /// </summary>
    public DateTime ValidatorGdsrFrom => HotFrom <= HotTo ? HotFrom : HotTo;

    public DateTime ValidatorGdsrTo => HotTo;
}

/// <summary>
/// Builds the units of one run (design §5). A PURE function of the settings, the windows and what the
/// pipeline read first (the DOP probe, the load history): it sends nothing, so every key, window and
/// gate is testable without a vendor or a database.
/// </summary>
internal sealed class TCEnergyWorkUnitProvider
{
    private readonly TCEnergySettings _settings;

    public TCEnergyWorkUnitProvider(TCEnergySettings settings) => _settings = settings;

    /// <summary>
    /// The run's units in RUN order (design §5.7): DOP → GDSR (fresh, hot, settled, fill) → chart → DOP
    /// history. Throws if a key, or a GDSR gas day, would appear twice: no two units of one run may cover
    /// the same scope.
    /// </summary>
    public IReadOnlyList<TCEnergyWorkUnit> Build(
        TCEnergyWindows w, Guid runId, DopProbeResult? dopProbe, TCEnergyLoadHistorySnapshot history)
    {
        var units = new List<TCEnergyWorkUnit>();

        if (_settings.IsEnabled(TCEnergyEndpoints.Dop.Name) && dopProbe is not null)
            if (BuildDop(dopProbe, runId) is { } dop)
                units.Add(dop);

        if (_settings.IsEnabled(TCEnergyEndpoints.Gdsr.Name))
            units.AddRange(BuildGdsr(w, history));

        if (_settings.IsEnabled(TCEnergyEndpoints.Chart.Name) && w.ChartSlotHour is { } hour)
            units.Add(new TCEnergyWorkUnit
            {
                Endpoint = TCEnergyEndpoints.Chart,
                Kind = TCEnergyUnitKind.Chart,
                ResumeKey = ChartKey(w.Slot.Date, hour),
                Label = $"window (slot {TCEnergyTime.Compact(w.Slot.Date)} {hour:00}:00 Central)"
            });

        if (_settings.IsEnabled(TCEnergyEndpoints.DopHistory.Name) && w.DopHistoryDue)
            units.Add(new TCEnergyWorkUnit
            {
                Endpoint = TCEnergyEndpoints.DopHistory,
                Kind = TCEnergyUnitKind.DopHistory,
                ResumeKey = DopHistoryKey(w.Slot.Date),
                Label = $"file (run {TCEnergyTime.Compact(w.Slot.Date)})"
            });

        var duplicate = units.GroupBy(u => u.Key, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"TCEnergy: key '{duplicate.Key}' was built twice; units must never overlap.");

        var sameDay = units.Where(u => u.GasDay is not null).GroupBy(u => u.GasDay!.Value).FirstOrDefault(g => g.Count() > 1);
        if (sameDay is not null)
            throw new InvalidOperationException(
                $"TCEnergy: gas day {TCEnergyTime.Iso(sameDay.Key)} was built in two GDSR units; tiers must never overlap.");

        return units;
    }

    /// <summary>The DOP unit for a probe result (§5.3): none on a 304.</summary>
    public static TCEnergyWorkUnit? BuildDop(DopProbeResult probe, Guid runId) => probe.Outcome switch
    {
        DopProbeOutcome.NotModified => null,
        DopProbeOutcome.Fetched => new TCEnergyWorkUnit
        {
            Endpoint = TCEnergyEndpoints.Dop,
            Kind = TCEnergyUnitKind.Dop,
            ResumeKey = DopKey(probe.Response!.LastModified, runId),
            Label = probe.Response.LastModified is { } lm
                ? $"publication Last-Modified {lm.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC"
                : "publication (no Last-Modified)",
            Probe = probe
        },
        _ => new TCEnergyWorkUnit
        {
            Endpoint = TCEnergyEndpoints.Dop,
            Kind = TCEnergyUnitKind.DopFetchFailed,
            ResumeKey = DopFetchFailedKey(runId),
            Label = "fetch failed",
            Probe = probe
        }
    };

    private IEnumerable<TCEnergyWorkUnit> BuildGdsr(TCEnergyWindows w, TCEnergyLoadHistorySnapshot history)
    {
        var hourToken = TCEnergyTime.CompactHour(w.Slot);
        var dayToken = TCEnergyTime.Compact(w.Slot.Date);

        // A confirmed vendor hole (GdsrKnownMissingDays) is skipped in EVERY tier, so it neither fails the
        // hot pass for ~8 days nor the settled read once more, nor holds the fill.
        var missing = new HashSet<DateTime>((_settings.GdsrKnownMissingDays ?? new List<DateTime>()).Select(x => x.Date));
        bool Wanted(DateTime d) => d >= w.HistoryStart && !missing.Contains(d);

        // Fresh: D = today − 1, keyed on the slot hour, so each hour re-reads it once (v1, v2, v3 land).
        if (Wanted(w.FreshDay))
            yield return Gdsr(w.FreshDay, TCEnergyUnitKind.GdsrFresh, $"{GdsrSettledKey(w.FreshDay)};run={hourToken}",
                $"fresh (run {hourToken})");

        // Hot: the daily correction pass, newest first; excludes today − 1 (the fresh tier owns it).
        for (var d = w.HotTo; d >= w.HotFrom; d = d.AddDays(-1))
            if (Wanted(d))
                yield return Gdsr(d, TCEnergyUnitKind.GdsrHot, $"{GdsrSettledKey(d)};run={dayToken}", $"hot (run {dayToken})");

        // Settled: each day's one final read under its stable key, every run until done.
        for (var d = w.SettledTo; d >= w.SettledFrom; d = d.AddDays(-1))
            if (Wanted(d))
                yield return Gdsr(d, TCEnergyUnitKind.GdsrSettled, GdsrSettledKey(d), "settled");

        // Fill (P4): every older day without a completed settled key, OLDEST first, capped per run. A failed
        // history read builds none (never a guessed set: that would re-read ~1,925 days). A day whose settled
        // key already FAILED today is skipped until tomorrow: otherwise ≥ FillMaxUnitsPerRun days that always
        // fail (a vendor hole, a stamp AlbertaTime refuses) would take the whole cap every run and the fill
        // would never advance. Each such day is still tried once per Central day, so it keeps alerting.
        if (!_settings.FillSettledZone || _settings.FillMaxUnitsPerRun <= 0 || !history.Available)
            yield break;

        var built = 0;
        for (var d = w.HistoryStart; d <= w.FillTo && built < _settings.FillMaxUnitsPerRun; d = d.AddDays(1))
        {
            var key = GdsrSettledKey(d);
            if (!Wanted(d) || history.IsCompleted(key) || history.FailedEarlierToday(key)) continue;
            built++;
            yield return Gdsr(d, TCEnergyUnitKind.GdsrFill, key, "fill");
        }
    }

    private static TCEnergyWorkUnit Gdsr(DateTime gasDay, TCEnergyUnitKind kind, string key, string tier) => new()
    {
        Endpoint = TCEnergyEndpoints.Gdsr,
        Kind = kind,
        ResumeKey = key,
        GasDay = gasDay,
        Label = $"gas day {TCEnergyTime.Iso(gasDay)} ({tier})"
    };

    /// <summary><c>gdsr;day={yyyyMMdd}</c>: the settled (and fill) key, and the prefix of the hot and fresh keys.</summary>
    public static string GdsrSettledKey(DateTime gasDay) => $"gdsr;day={TCEnergyTime.Compact(gasDay)}";

    /// <summary><c>dop;lm={UTC yyyyMMddHHmmss}</c>, or <c>dop;lm=none;run={RunId:N}</c> without a Last-Modified (always runs).</summary>
    public static string DopKey(DateTimeOffset? lastModified, Guid runId) =>
        lastModified is { } lm ? $"dop;lm={TCEnergyTime.UtcStamp(lm)}" : $"dop;lm=none;run={runId:N}";

    /// <summary><c>dop;fetch-failed;run={RunId:N}</c>: unique per run, so it never skips (Eurostat's probe-failed precedent).</summary>
    public static string DopFetchFailedKey(Guid runId) => $"dop;fetch-failed;run={runId:N}";

    /// <summary><c>dop-history;run={yyyyMMdd}</c> (slot date, Central).</summary>
    public static string DopHistoryKey(DateTime slotDate) => $"dop-history;run={TCEnergyTime.Compact(slotDate)}";

    /// <summary><c>chart;slot={yyyyMMdd}-{HH}</c> (slot date, Central; HH = the configured read hour).</summary>
    public static string ChartKey(DateTime slotDate, int hour) => $"chart;slot={TCEnergyTime.Compact(slotDate)}-{hour:00}";
}
