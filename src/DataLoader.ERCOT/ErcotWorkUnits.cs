using System.Globalization;
using DataLoader.Core.Abstractions;

namespace DataLoader.ERCOT;

/// <summary>
/// The tiers of design §5.1's run order (time-critical first). Units start in this order; the last two
/// are deferrable (§5.12).
/// </summary>
internal enum ErcotTier
{
    DamFresh,
    ScedRecent,
    ForecastRecent,
    FuelMix,
    AslFresh,
    Annual,
    Fallback,
    DailyPass,
    Settled,
    Audit,
    Fill
}

internal enum ErcotUnitKind
{
    AslDay,
    ForecastWindow,
    ForecastFallback,
    DamDay,
    ScedWindow,
    ScedDay,
    Annual,
    FuelMix,
    CorrectionsWindow,

    /// <summary>The annual doc list was malformed: a unit that only records the failure (the Eurostat precedent).</summary>
    ListFailed
}

/// <summary>One scope of one report, read in full and applied once (P1, P2).</summary>
internal sealed class ErcotWorkUnit : WorkUnit
{
    public required ErcotReport Report { get; init; }
    public required ErcotUnitKind Kind { get; init; }
    public required ErcotTier Tier { get; init; }
    public required string ResumeKey { get; init; }
    public required string Label { get; init; }

    /// <summary>The operating / delivery / posting / fall-back day.</summary>
    public DateTime? Day { get; init; }

    /// <summary>Wall-clock bounds of a DATETIME window (forecast recent/post-day, SCED, corrections).</summary>
    public DateTime? From { get; init; }

    public DateTime? To { get; init; }

    /// <summary>The enumeration probe's <c>totalRecords</c> (fresh DAM/ASL units), else null.</summary>
    public long? ProbeTotal { get; init; }

    /// <summary>True for a post-day forecast unit (every expected posting of the day must be complete).</summary>
    public bool WholeDay { get; init; }

    /// <summary>Not started once the run is past its soft cap or in a blackout hour (§5.12).</summary>
    public bool Deferrable { get; init; }

    public bool IsFill { get; init; }

    public ErcotCorrectionEndpoint? Endpoint { get; init; }

    public MisDocument? Document { get; init; }

    /// <summary>A <see cref="ErcotUnitKind.ListFailed"/> unit's message.</summary>
    public string? FailureMessage { get; init; }

    public bool UsesApi => Report.Transport == ErcotTransport.Api;

    public override string Key => ResumeKey;
    public override string DisplayName => $"{Report.Name} {Label}";
}

/// <summary>
/// Every key format of design §5, byte for byte. Settled keys are stable and shared by the settled tier
/// and the fill; hot tokens (<c>run=</c>, <c>audit=</c>) come from the SCHEDULE clock.
/// </summary>
internal static class ErcotKeys
{
    private static string D(DateTime d) => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    private static string H(DateTime d) => d.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);

    public static string AslFresh(DateTime day) => $"asl;day={D(day)};fresh";
    public static string AslHot(DateTime day, DateTime slot) => $"asl;day={D(day)};run={D(slot)}";
    public static string AslSettled(DateTime day) => $"asl;day={D(day)}";

    public static string ForecastRecent(ErcotReport r, DateTime slot) => $"{r.Name};recent;run={H(slot)}";
    public static string ForecastPostDayHot(ErcotReport r, DateTime day, DateTime slot) => $"{r.Name};postday={D(day)};run={D(slot)}";
    public static string ForecastPostDaySettled(ErcotReport r, DateTime day) => $"{r.Name};postday={D(day)}";
    public static string ForecastFallback(ErcotReport r, DateTime fallBack) => $"{r.Name};fallback={D(fallBack)}";

    public static string DamSppFresh(DateTime day) => $"dam-spp;day={D(day)};fresh";
    public static string DamSppHot(DateTime day, DateTime slot) => $"dam-spp;day={D(day)};run={D(slot)}";
    public static string DamSppSettled(DateTime day) => $"dam-spp;day={D(day)}";
    public static string DamLmp(DateTime day) => $"dam-lmp;day={D(day)}";
    public static string DamLmpAudit(DateTime day, DateTime slot) => $"dam-lmp;day={D(day)};audit={D(slot)}";

    public static string ScedRecent(DateTime slot) => $"sced;recent;run={H(slot)}";
    public static string ScedDay(DateTime day) => $"sced;day={D(day)}";
    public static string ScedAudit(DateTime day, DateTime slot) => $"sced;day={D(day)};audit={D(slot)}";

    public static string Annual(ErcotReport r, MisDocument doc) => $"{r.Name};year={doc.Year};doc={doc.DocId};pub={doc.PubToken}";
    public static string ListFailed(ErcotReport r, Guid runId) => $"{r.Name};list-failed;run={runId:N}";

    public static string FuelMix(DateTime slot) => $"fuelmix;run={H(slot)}";

    public static string CorrectionsHot(ErcotCorrectionEndpoint e, DateTime slot) => $"corr;ep={e.Name};run={D(slot)}";
    public static string CorrectionsMonth(ErcotCorrectionEndpoint e, DateTime month) =>
        $"corr;ep={e.Name};cmonth={month.ToString("yyyyMM", CultureInfo.InvariantCulture)}";

    public static string CircuitOpen(Guid runId) => $"ercot;api-circuit-open;run={runId:N}";
}

/// <summary>
/// Every date window and gate of one run, computed once from the settings and the run's two clocks,
/// and shared by the provider AND the post-run validator so they cannot disagree (skill check 5).
///
/// <para><b>Two clocks (§3.1).</b> <see cref="Slot"/> (the dispatcher's slot, else the start, in Central)
/// decides every key token and every hour gate. <see cref="StartCentral"/> decides "today", every date
/// window, the recent windows' <c>To</c> bound and the ASL/DAM deadlines. <c>DateFrom</c>/<c>DateTo</c>
/// are ignored.</para>
/// </summary>
internal sealed class ErcotWindows
{
    public ErcotWindows(ErcotSettings settings, LoaderRunContext context)
        : this(settings, ErcotTime.ToCentralWall(context.StartedAtUtc), ErcotTime.ToCentralWall(context.ScheduleClockUtc),
               context.IsOnDemandRequest, context.RunId, context.StartedAtUtc)
    {
    }

    public ErcotWindows(ErcotSettings s, DateTime startCentral, DateTime slotCentral, bool onDemand, Guid runId, DateTime? startedUtc = null)
    {
        StartedUtc = startedUtc is { } u ? DateTime.SpecifyKind(u, DateTimeKind.Utc) : ErcotTime.Instant(ErcotTime.TruncateToSecond(startCentral), false).UtcDateTime;
        StartCentral = ErcotTime.TruncateToSecond(startCentral);
        Today = startCentral.Date;
        Slot = slotCentral;
        OnDemand = onDemand;
        RunId = runId;

        SettledAfterDays = Math.Max(2, s.SettledAfterDays);
        DaysBack = Math.Max(SettledAfterDays, s.DaysBack);

        // §3.1: on-demand runs use the same keys AND gates as scheduled runs (no bypass).
        DailyPass = Slot.Hour >= s.CorrectionHourCentral;
        HotOldest = Today.AddDays(-(SettledAfterDays - 1));
        SettledFrom = Today.AddDays(-DaysBack);
        SettledTo = Today.AddDays(-SettledAfterDays);
        FillTo = SettledFrom.AddDays(-1);

        Blackout = s.FillBlackoutHoursCentral?.Contains(Slot.Hour) == true;
        AuditDay = s.AuditDayOfWeek is { } dow && Slot.DayOfWeek == dow && Slot.Hour >= s.AuditHourCentral;

        AslFreshGate = Slot.Hour >= s.AslFirstHourCentral;
        AslDeadlinePassed = StartCentral.Hour >= s.AslDeadlineHourCentral;
        DamFreshGate = Slot.Hour >= s.DamFirstHourCentral;
        DamDeadlinePassed = StartCentral.Hour >= s.DamDeadlineHourCentral;
        ScedDayGate = Slot.Hour >= s.ScedSettleHourCentral;

        // The recent windows (§5.3.1, §5.5): From = (start hour − N):00:00, To = the start (seconds).
        var startHour = new DateTime(StartCentral.Year, StartCentral.Month, StartCentral.Day, StartCentral.Hour, 0, 0);
        ForecastRecentFrom = startHour.AddHours(-Math.Max(1, s.RecentHours));
        ScedRecentFrom = startHour.AddHours(-Math.Max(1, s.ScedRecentHours));
        RecentTo = StartCentral;

        // §5.3.3: no overlap inside a run. The newest posting-day scope built this run is yesterday (the
        // daily pass), so the recent window starts no earlier than today 00:00:00 then. Likewise SCED's
        // day unit for yesterday (from ScedSettleHourCentral).
        if (DailyPass && ForecastRecentFrom < Today) ForecastRecentFrom = Today;
        if (ScedDayGate && ScedRecentFrom < Today) ScedRecentFrom = Today;

        CorrectionsHotFrom = HotOldest;
        CorrectionsHotTo = Today.AddDays(1).AddHours(23).AddMinutes(59).AddSeconds(59);

        // The latest correction month whose last day < today − SettledAfterDays (§5.8).
        var cutoff = Today.AddDays(-SettledAfterDays);
        var month = new DateTime(cutoff.Year, cutoff.Month, 1);
        if (month.AddMonths(1).AddDays(-1) >= cutoff) month = month.AddMonths(-1);
        CorrectionsSettledMonth = month;

        RepairCutoff = StartCentral.AddMinutes(-Math.Max(0, s.RepairAfterMinutes));
    }

    public DateTime StartCentral { get; }

    /// <summary>The run start in UTC (ages such as the fuel-mix lastUpdated check).</summary>
    public DateTime StartedUtc { get; }
    public DateTime Today { get; }
    public DateTime Slot { get; }
    public bool OnDemand { get; }
    public Guid RunId { get; }

    public int DaysBack { get; }
    public int SettledAfterDays { get; }
    public bool DailyPass { get; }

    /// <summary>today − (SettledAfterDays − 1): the oldest hot day (today − 9 shipped).</summary>
    public DateTime HotOldest { get; }

    /// <summary>[today − DaysBack, today − SettledAfterDays]: the settled band (today − 10 shipped).</summary>
    public DateTime SettledFrom { get; }

    public DateTime SettledTo { get; }

    /// <summary>The fill's newest day: today − DaysBack − 1.</summary>
    public DateTime FillTo { get; }

    public bool Blackout { get; }
    public bool AuditDay { get; }
    public bool AslFreshGate { get; }
    public bool AslDeadlinePassed { get; }
    public bool DamFreshGate { get; }
    public bool DamDeadlinePassed { get; }
    public bool ScedDayGate { get; }

    public DateTime ForecastRecentFrom { get; }
    public DateTime ScedRecentFrom { get; }
    public DateTime RecentTo { get; }

    public DateTime CorrectionsHotFrom { get; }
    public DateTime CorrectionsHotTo { get; }
    public DateTime CorrectionsSettledMonth { get; }

    /// <summary>A posting nominally landed before this is overdue and repaired from the archive (R6).</summary>
    public DateTime RepairCutoff { get; }

    // ---- the validator's windows (§8.7; skill check 5) ---------------------------------------

    public DateTime ValidatorAslFrom => SettledFrom;
    public DateTime ValidatorAslTo => Today.AddDays(-2);
    public DateTime ValidatorForecastFrom => SettledFrom;
    public DateTime ValidatorForecastTo => Today.AddDays(-1);
    public DateTime ValidatorDamFrom => SettledFrom;
    public DateTime ValidatorScedFrom => Today.AddDays(-3);
    public DateTime ValidatorScedTo => Today.AddDays(-1);
}

/// <summary>The loader's completed STABLE keys (and those failed earlier today), or "unavailable".</summary>
internal sealed class ErcotHistory
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>(StringComparer.Ordinal);

    public static ErcotHistory Unavailable { get; } = new(false, new HashSet<string>(StringComparer.Ordinal));

    public ErcotHistory(bool available, IReadOnlySet<string> completed, IReadOnlySet<string>? failedToday = null)
    {
        Available = available;
        Completed = completed;
        FailedToday = failedToday ?? None;
    }

    /// <summary>False when the read failed: then NO fill unit is built (P4), never a guessed set.</summary>
    public bool Available { get; }

    public IReadOnlySet<string> Completed { get; }

    /// <summary>Keys that failed since midnight Central: the fill skips them until tomorrow (the TCEnergy rule).</summary>
    public IReadOnlySet<string> FailedToday { get; }

    public bool IsCompleted(string key) => Completed.Contains(key);
    public bool FailedEarlierToday(string key) => FailedToday.Contains(key);
}

/// <summary>The highest DocID already applied per (report type, year), read from <c>arm.AnnualDocument</c>.</summary>
internal sealed class ErcotAppliedAnnual
{
    public static ErcotAppliedAnnual Unavailable { get; } = new(false, new Dictionary<(int, int), long>());

    public ErcotAppliedAnnual(bool available, IReadOnlyDictionary<(int ReportTypeId, int Year), long> maxDocId)
    {
        Available = available;
        MaxDocId = maxDocId;
    }

    /// <summary>False when the read failed: then NO annual unit is built this run (orchestrator rule).</summary>
    public bool Available { get; }

    public IReadOnlyDictionary<(int ReportTypeId, int Year), long> MaxDocId { get; }

    public long? Applied(int reportTypeId, int year) => MaxDocId.TryGetValue((reportTypeId, year), out var d) ? d : null;
}
