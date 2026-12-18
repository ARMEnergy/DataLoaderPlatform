namespace DataLoader.ERCOT;

/// <summary>An annual report's MIS doc list as the enumeration saw it.</summary>
internal sealed record ErcotDocList(IReadOnlyList<MisDocument>? Documents, string? Failure, bool Unavailable)
{
    public static ErcotDocList Ok(IReadOnlyList<MisDocument> docs) => new(docs, null, false);
    public static ErcotDocList Failed(string message) => new(null, message, false);
    public static ErcotDocList Down(string message) => new(null, message, true);
}

/// <summary>
/// What the pure provider needs besides settings and windows (§7.1): the load history, the applied
/// annual DocIDs, the enumeration probes' <c>totalRecords</c> (null = not probed or the probe failed) and
/// the MIS doc lists.
/// </summary>
internal sealed record ErcotProviderInputs(
    ErcotHistory History,
    ErcotAppliedAnnual Applied,
    long? AslFreshTotal,
    IReadOnlyDictionary<string, long?> DamFreshTotals,
    IReadOnlyDictionary<string, ErcotDocList> DocLists)
{
    public static ErcotProviderInputs Empty(ErcotHistory history) => new(
        history, ErcotAppliedAnnual.Unavailable, null,
        new Dictionary<string, long?>(StringComparer.Ordinal), new Dictionary<string, ErcotDocList>(StringComparer.Ordinal));
}

/// <summary>The units of one report plus what the enumeration has to say about the ones it did not build.</summary>
internal sealed class ErcotBuild
{
    public List<ErcotWorkUnit> Units { get; } = new();
    public List<string> Notes { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// PURE: settings + both clocks + probes + load history → units (design §5, §7.1). No I/O; the pipeline
/// performs the probes it asks for (<see cref="AslProbeDay"/>, <see cref="DamProbeDay"/>) and passes the
/// answers in.
/// </summary>
internal sealed class ErcotWorkUnitProvider
{
    private readonly ErcotSettings _s;

    public ErcotWorkUnitProvider(ErcotSettings settings) => _s = settings;

    // ---- probes the pipeline must perform -------------------------------------------------------

    /// <summary>The fresh ASL day to probe (today − 1), or null when the gate is closed or the key is done.</summary>
    public DateTime? AslProbeDay(ErcotWindows w, ErcotHistory history)
    {
        if (!w.AslFreshGate) return null;
        var d = w.Today.AddDays(-1);
        return history.IsCompleted(ErcotKeys.AslFresh(d)) ? null : d;
    }

    /// <summary>The fresh DAM delivery day to probe (today + 1), or null when the gate is closed or the key is done.</summary>
    public DateTime? DamProbeDay(ErcotReport report, ErcotWindows w, ErcotHistory history)
    {
        if (!w.DamFreshGate) return null;
        var d = w.Today.AddDays(1);
        var key = report.Kind == ErcotReportKind.DamLmp ? ErcotKeys.DamLmp(d) : ErcotKeys.DamSppFresh(d);
        return history.IsCompleted(key) ? null : d;
    }

    // ---- units ----------------------------------------------------------------------------------

    public ErcotBuild Build(ErcotReport report, ErcotWindows w, ErcotProviderInputs inputs)
    {
        var b = new ErcotBuild();
        switch (report.Kind)
        {
            case ErcotReportKind.Asl: BuildAsl(report, w, inputs, b); break;
            case ErcotReportKind.Forecast: BuildForecast(report, w, inputs, b); break;
            case ErcotReportKind.DamSpp: BuildDamSpp(report, w, inputs, b); break;
            case ErcotReportKind.DamLmp: BuildDamLmp(report, w, inputs, b); break;
            case ErcotReportKind.Sced: BuildSced(report, w, inputs, b); break;
            case ErcotReportKind.RtmHubZone:
            case ErcotReportKind.DamHubZone: BuildAnnual(report, w, inputs, b); break;
            case ErcotReportKind.FuelMix:
                b.Units.Add(new ErcotWorkUnit
                {
                    Report = report, Kind = ErcotUnitKind.FuelMix, Tier = ErcotTier.FuelMix,
                    ResumeKey = ErcotKeys.FuelMix(w.Slot), Label = $"run {w.Slot:yyyy-MM-dd HH}"
                });
                break;
            case ErcotReportKind.Corrections: BuildCorrections(report, w, inputs, b); break;
            default: throw new InvalidOperationException($"Unknown report kind {report.Kind}.");
        }

        return b;
    }

    // ---- ASL (§5.2) -------------------------------------------------------------------------------

    private void BuildAsl(ErcotReport r, ErcotWindows w, ErcotProviderInputs inputs, ErcotBuild b)
    {
        var fresh = AslProbeDay(w, inputs.History);
        if (fresh is { } fd)
        {
            var expected = ErcotTime.Slots(fd);
            if (inputs.AslFreshTotal == expected || w.AslDeadlinePassed)
                b.Units.Add(Day(r, ErcotUnitKind.AslDay, ErcotTier.AslFresh, ErcotKeys.AslFresh(fd), fd, "fresh",
                    probe: inputs.AslFreshTotal == expected ? expected : null));
            else
                b.Notes.Add($"asl {fd:yyyy-MM-dd}: not yet on the data endpoint (probe {inputs.AslFreshTotal?.ToString() ?? "n/a"} of {expected} rows; " +
                            $"the unit runs regardless from {_s.AslDeadlineHourCentral}:00 and repairs from the archive)");
        }

        if (w.DailyPass)
        {
            for (var d = w.HotOldest; d <= w.Today.AddDays(-2); d = d.AddDays(1))
                b.Units.Add(Day(r, ErcotUnitKind.AslDay, ErcotTier.DailyPass, ErcotKeys.AslHot(d, w.Slot), d, "hot"));
            for (var d = w.SettledFrom; d <= w.SettledTo; d = d.AddDays(1))
                b.Units.Add(Day(r, ErcotUnitKind.AslDay, ErcotTier.Settled, ErcotKeys.AslSettled(d), d, "settled"));
        }

        AddDayFill(r, w, inputs.History, b, _s.EffectiveFillFrom(r), w.FillTo, ErcotKeys.AslSettled,
            d => Day(r, ErcotUnitKind.AslDay, ErcotTier.Fill, ErcotKeys.AslSettled(d), d, "fill", deferrable: true, fill: true));
    }

    // ---- forecasts (§5.3) -------------------------------------------------------------------------

    private void BuildForecast(ErcotReport r, ErcotWindows w, ErcotProviderInputs inputs, ErcotBuild b)
    {
        if (w.ForecastRecentFrom <= w.RecentTo)
            b.Units.Add(new ErcotWorkUnit
            {
                Report = r, Kind = ErcotUnitKind.ForecastWindow, Tier = ErcotTier.ForecastRecent,
                ResumeKey = ErcotKeys.ForecastRecent(r, w.Slot), From = w.ForecastRecentFrom, To = w.RecentTo,
                Label = $"recent {ErcotTime.Iso(w.ForecastRecentFrom)}..{ErcotTime.Iso(w.RecentTo)}"
            });

        // Fall-back units (§5.3.4): one per fall-back day F in [FillFrom, today], from F 03:00 on.
        var fillFrom = _s.EffectiveFillFrom(r);
        for (var y = fillFrom.Year; y <= w.Today.Year; y++)
        {
            var f = ErcotTime.FallBack(y);
            if (f < fillFrom || f > w.Today) continue;
            if (w.Slot < f.AddHours(3)) continue;
            var key = ErcotKeys.ForecastFallback(r, f);
            if (inputs.History.IsCompleted(key)) continue;
            if (!inputs.History.Available && f < w.SettledFrom) continue;
            // An older pair that already failed today (not listed, naming changed) waits for tomorrow rather
            // than spending archive requests every run; on F itself it retries every run.
            if (f < w.Today && inputs.History.FailedEarlierToday(key)) continue;
            b.Units.Add(new ErcotWorkUnit
            {
                Report = r, Kind = ErcotUnitKind.ForecastFallback, Tier = ErcotTier.Fallback, ResumeKey = key, Day = f,
                From = f.AddHours(1), To = f.AddHours(1).AddMinutes(59).AddSeconds(59), Label = $"fallback {f:yyyy-MM-dd}",
                Deferrable = f < w.Today
            });
        }

        if (w.DailyPass)
        {
            for (var d = w.HotOldest; d <= w.Today.AddDays(-1); d = d.AddDays(1))
                b.Units.Add(PostDay(r, ErcotTier.DailyPass, ErcotKeys.ForecastPostDayHot(r, d, w.Slot), d, "hot"));
            for (var d = w.SettledFrom; d <= w.SettledTo; d = d.AddDays(1))
                b.Units.Add(PostDay(r, ErcotTier.Settled, ErcotKeys.ForecastPostDaySettled(r, d), d, "settled"));
        }

        AddDayFill(r, w, inputs.History, b, fillFrom, w.FillTo, d => ErcotKeys.ForecastPostDaySettled(r, d),
            d => PostDay(r, ErcotTier.Fill, ErcotKeys.ForecastPostDaySettled(r, d), d, "fill", deferrable: true, fill: true));
    }

    private static ErcotWorkUnit PostDay(ErcotReport r, ErcotTier tier, string key, DateTime d, string what,
        bool deferrable = false, bool fill = false) => new()
    {
        Report = r, Kind = ErcotUnitKind.ForecastWindow, Tier = tier, ResumeKey = key, Day = d, WholeDay = true,
        From = d, To = d.AddDays(1).AddSeconds(-1), Label = $"postday {d:yyyy-MM-dd} {what}", Deferrable = deferrable, IsFill = fill
    };

    // ---- DAM (§5.4) -------------------------------------------------------------------------------

    private void BuildDamSpp(ErcotReport r, ErcotWindows w, ErcotProviderInputs inputs, ErcotBuild b)
    {
        AddDamFresh(r, w, inputs, b, ErcotKeys.DamSppFresh);

        if (w.DailyPass)
        {
            for (var d = w.HotOldest; d <= w.Today; d = d.AddDays(1))
                b.Units.Add(Day(r, ErcotUnitKind.DamDay, ErcotTier.DailyPass, ErcotKeys.DamSppHot(d, w.Slot), d, "hot"));
            for (var d = w.SettledFrom; d <= w.SettledTo; d = d.AddDays(1))
                b.Units.Add(Day(r, ErcotUnitKind.DamDay, ErcotTier.Settled, ErcotKeys.DamSppSettled(d), d, "settled"));
        }

        AddDayFill(r, w, inputs.History, b, _s.EffectiveFillFrom(r), w.FillTo, ErcotKeys.DamSppSettled,
            d => Day(r, ErcotUnitKind.DamDay, ErcotTier.Fill, ErcotKeys.DamSppSettled(d), d, "fill", deferrable: true, fill: true));
    }

    /// <summary>
    /// DAM LMP deviates (ER11): a day settles on its first complete read; the fill reaches today; a weekly
    /// audit re-reads the last <c>DamLmpAuditDays</c> days.
    /// </summary>
    private void BuildDamLmp(ErcotReport r, ErcotWindows w, ErcotProviderInputs inputs, ErcotBuild b)
    {
        AddDamFresh(r, w, inputs, b, ErcotKeys.DamLmp);

        AddDayFill(r, w, inputs.History, b, _s.EffectiveFillFrom(r), w.Today, ErcotKeys.DamLmp,
            d => Day(r, ErcotUnitKind.DamDay, ErcotTier.Fill, ErcotKeys.DamLmp(d), d, "fill", deferrable: true, fill: true));

        if (w.AuditDay)
            for (var d = w.Today.AddDays(-(Math.Max(1, _s.DamLmpAuditDays) - 1)); d <= w.Today; d = d.AddDays(1))
                if (!FirstReadPending(b, inputs.History, ErcotKeys.DamLmp(d)))
                    b.Units.Add(Day(r, ErcotUnitKind.DamDay, ErcotTier.Audit, ErcotKeys.DamLmpAudit(d, w.Slot), d, "audit", deferrable: true));
    }

    private void AddDamFresh(ErcotReport r, ErcotWindows w, ErcotProviderInputs inputs, ErcotBuild b, Func<DateTime, string> key)
    {
        if (DamProbeDay(r, w, inputs.History) is not { } d) return;

        inputs.DamFreshTotals.TryGetValue(r.Name, out var total);
        if (total is > 0)
            b.Units.Add(Day(r, ErcotUnitKind.DamDay, ErcotTier.DamFresh, key(d), d, "fresh", probe: total));
        else if (w.DamDeadlinePassed)
            // E5: the unit is built anyway and FAILS on 0 rows; this failure email replaces the legacy
            // 'ERCOT Loader Complete' mail.
            b.Units.Add(Day(r, ErcotUnitKind.DamDay, ErcotTier.DamFresh, key(d), d, "fresh (deadline passed)"));
        else
            b.Notes.Add($"{r.Name} {d:yyyy-MM-dd}: not yet published (probe {(total?.ToString() ?? "failed")}); " +
                        $"no unit before {_s.DamDeadlineHourCentral}:00");
    }

    // ---- SCED (§5.5) ------------------------------------------------------------------------------

    private void BuildSced(ErcotReport r, ErcotWindows w, ErcotProviderInputs inputs, ErcotBuild b)
    {
        if (w.ScedRecentFrom <= w.RecentTo)
            b.Units.Add(new ErcotWorkUnit
            {
                Report = r, Kind = ErcotUnitKind.ScedWindow, Tier = ErcotTier.ScedRecent, ResumeKey = ErcotKeys.ScedRecent(w.Slot),
                From = w.ScedRecentFrom, To = w.RecentTo, Label = $"recent {ErcotTime.Iso(w.ScedRecentFrom)}..{ErcotTime.Iso(w.RecentTo)}"
            });

        if (w.ScedDayGate)
        {
            var y = w.Today.AddDays(-1);
            if (!inputs.History.IsCompleted(ErcotKeys.ScedDay(y)))
                b.Units.Add(ScedDay(r, ErcotTier.Settled, ErcotKeys.ScedDay(y), y, "day"));
        }

        AddDayFill(r, w, inputs.History, b, _s.EffectiveFillFrom(r), w.Today.AddDays(-2), ErcotKeys.ScedDay,
            d => ScedDay(r, ErcotTier.Fill, ErcotKeys.ScedDay(d), d, "fill", deferrable: true, fill: true));

        // The audit covers the ScedAuditDays days ENDING at today − 2: yesterday is the day unit's first read
        // that same morning (from ScedSettleHourCentral), so auditing it would only race that read.
        if (w.AuditDay)
            for (var d = w.Today.AddDays(-(Math.Max(1, _s.ScedAuditDays) + 1)); d <= w.Today.AddDays(-2); d = d.AddDays(1))
                if (!FirstReadPending(b, inputs.History, ErcotKeys.ScedDay(d)))
                    b.Units.Add(ScedDay(r, ErcotTier.Audit, ErcotKeys.ScedAudit(d, w.Slot), d, "audit", deferrable: true));
    }

    private static ErcotWorkUnit ScedDay(ErcotReport r, ErcotTier tier, string key, DateTime d, string what,
        bool deferrable = false, bool fill = false) => new()
    {
        Report = r, Kind = ErcotUnitKind.ScedDay, Tier = tier, ResumeKey = key, Day = d, From = d, To = d.AddDays(1).AddSeconds(-1),
        Label = $"day {d:yyyy-MM-dd} {what}", Deferrable = deferrable, IsFill = fill
    };

    // ---- annual MIS documents (§5.6, R1) ----------------------------------------------------------

    private static void BuildAnnual(ErcotReport r, ErcotWindows w, ErcotProviderInputs inputs, ErcotBuild b)
    {
        if (!inputs.DocLists.TryGetValue(r.Name, out var list))
        {
            b.Notes.Add($"{r.Name}: no doc list this run");
            return;
        }

        if (list.Unavailable)
        {
            b.Warnings.Add($"{r.Name}: MIS unavailable ({list.Failure}); the report is skipped this run");
            return;
        }

        if (list.Failure is not null)
        {
            b.Units.Add(new ErcotWorkUnit
            {
                Report = r, Kind = ErcotUnitKind.ListFailed, Tier = ErcotTier.Annual, ResumeKey = ErcotKeys.ListFailed(r, w.RunId),
                Label = "doc list failed", FailureMessage = list.Failure
            });
            return;
        }

        if (!inputs.Applied.Available)
        {
            b.Warnings.Add($"{r.Name}: the applied DocIDs (arm.AnnualDocument) could not be read; no annual unit this run");
            return;
        }

        foreach (var doc in list.Documents!.OrderBy(d => d.Year).ThenBy(d => d.DocId))
        {
            var key = ErcotKeys.Annual(r, doc);
            if (inputs.History.IsCompleted(key)) continue;

            // Orchestrator rule (SQL review): never build a unit for a DocID ≤ the one already applied for
            // its year; 51605 stays the database-side backstop.
            if (inputs.Applied.Applied(r.ReportTypeId, doc.Year) is { } applied && doc.DocId <= applied)
            {
                if (doc.DocId < applied)
                    b.Warnings.Add($"{r.Name} {doc.Year}: MIS lists DocID {doc.DocId}, LOWER than DocID {applied} already applied; skipped");
                continue;
            }

            b.Units.Add(new ErcotWorkUnit
            {
                Report = r, Kind = ErcotUnitKind.Annual, Tier = ErcotTier.Annual, ResumeKey = key, Document = doc,
                Day = new DateTime(doc.Year, 1, 1), Label = $"{doc.Year} DocID {doc.DocId} ({doc.PublishedWall:yyyy-MM-dd HH:mm:ss})"
            });
        }
    }

    // ---- corrections (§5.8) -----------------------------------------------------------------------

    private void BuildCorrections(ErcotReport r, ErcotWindows w, ErcotProviderInputs inputs, ErcotBuild b)
    {
        var endpoints = (_s.CorrectionsEndpoints ?? new List<string>())
            .Select(ErcotCorrectionEndpoints.Find).Where(e => e is not null).Cast<ErcotCorrectionEndpoint>()
            .Distinct().ToList();
        var fillCandidates = new List<(DateTime Month, ErcotCorrectionEndpoint Endpoint)>();
        var floor = _s.FillFrom is not null && _s.FillFrom.TryGetValue(r.Name, out var f) ? f.Date : (DateTime?)null;

        foreach (var e in endpoints)
        {
            if (!e.CorrectionTimeRange)
            {
                // §5.8 fallback: a daily delivery-date window of CorrectionsFallbackDaysBack days.
                if (w.DailyPass)
                    b.Units.Add(new ErcotWorkUnit
                    {
                        Report = r, Kind = ErcotUnitKind.CorrectionsWindow, Tier = ErcotTier.DailyPass, Endpoint = e,
                        ResumeKey = ErcotKeys.CorrectionsHot(e, w.Slot), From = w.Today.AddDays(-Math.Max(1, _s.CorrectionsFallbackDaysBack)),
                        To = w.Today, Label = $"{e.Name} delivery fallback window"
                    });
                continue;
            }

            if (w.DailyPass)
            {
                b.Units.Add(new ErcotWorkUnit
                {
                    Report = r, Kind = ErcotUnitKind.CorrectionsWindow, Tier = ErcotTier.DailyPass, Endpoint = e,
                    ResumeKey = ErcotKeys.CorrectionsHot(e, w.Slot), From = w.CorrectionsHotFrom, To = w.CorrectionsHotTo,
                    Label = $"{e.Name} hot {ErcotTime.Iso(w.CorrectionsHotFrom)}..{ErcotTime.Iso(w.CorrectionsHotTo)}"
                });

                var m = w.CorrectionsSettledMonth;
                if (m >= e.FirstMonth)
                    b.Units.Add(Month(r, e, m, ErcotTier.Settled, "settled"));
            }

            if (!inputs.History.Available) continue;
            var first = floor is { } fl && fl > e.FirstMonth ? new DateTime(fl.Year, fl.Month, 1) : e.FirstMonth;
            for (var m = first; m < w.CorrectionsSettledMonth; m = m.AddMonths(1))
            {
                var key = ErcotKeys.CorrectionsMonth(e, m);
                if (inputs.History.IsCompleted(key) || inputs.History.FailedEarlierToday(key)) continue;
                fillCandidates.Add((m, e));
            }
        }

        var cap = _s.EffectiveFillMax(r);
        foreach (var (m, e) in fillCandidates.OrderBy(x => x.Month).ThenBy(x => endpoints.IndexOf(x.Endpoint)).Take(cap))
            b.Units.Add(Month(r, e, m, ErcotTier.Fill, "fill", fill: true));
    }

    private static ErcotWorkUnit Month(ErcotReport r, ErcotCorrectionEndpoint e, DateTime month, ErcotTier tier, string what, bool fill = false) => new()
    {
        Report = r, Kind = ErcotUnitKind.CorrectionsWindow, Tier = tier, Endpoint = e, ResumeKey = ErcotKeys.CorrectionsMonth(e, month),
        Day = month, From = month, To = month.AddMonths(1).AddSeconds(-1), Label = $"{e.Name} {month:yyyy-MM} {what}",
        Deferrable = fill, IsFill = fill
    };

    // ---- shared ------------------------------------------------------------------------------------

    private static ErcotWorkUnit Day(ErcotReport r, ErcotUnitKind kind, ErcotTier tier, string key, DateTime d, string what,
        long? probe = null, bool deferrable = false, bool fill = false) => new()
    {
        Report = r, Kind = kind, Tier = tier, ResumeKey = key, Day = d, ProbeTotal = probe, Label = $"{d:yyyy-MM-dd} {what}",
        Deferrable = deferrable, IsFill = fill
    };

    /// <summary>
    /// True when the day's first (settled-key) read is still outstanding: a unit for that key is already
    /// built in this run, or the history says the key has not completed. An audit of such a day would only
    /// race (or replace) its first read, so it is skipped (A9).
    /// </summary>
    private static bool FirstReadPending(ErcotBuild b, ErcotHistory history, string settledKey) =>
        b.Units.Any(u => u.Key == settledKey) || (history.Available && !history.IsCompleted(settledKey));

    /// <summary>
    /// The settled-zone fill (P4): every day in [from, to] without a completed settled key, at most
    /// <c>FillMaxUnitsPerRun</c>; none when the history read failed. Days within <c>DaysBack</c> of today
    /// come FIRST (a recent DAM LMP / SCED day whose first read failed must not wait behind a year of
    /// backlog), then the backlog oldest first. A key that already FAILED today is skipped until tomorrow,
    /// so days that always fail cannot hold the whole cap (TCEnergy).
    /// </summary>
    private void AddDayFill(ErcotReport r, ErcotWindows w, ErcotHistory history, ErcotBuild b, DateTime from, DateTime to,
        Func<DateTime, string> key, Func<DateTime, ErcotWorkUnit> make)
    {
        if (!history.Available)
        {
            b.Notes.Add($"{r.Name}: no load history this run, so no fill units");
            return;
        }

        var cap = _s.EffectiveFillMax(r);
        if (cap <= 0) return;
        var recentFrom = w.Today.AddDays(-w.DaysBack);
        var recent = new List<DateTime>();
        var backlog = new List<DateTime>();
        for (var d = from.Date; d <= to; d = d.AddDays(1))
        {
            var k = key(d);
            if (history.IsCompleted(k) || history.FailedEarlierToday(k)) continue;
            (d >= recentFrom ? recent : backlog).Add(d);
        }

        foreach (var d in recent.Concat(backlog).Take(cap))
            b.Units.Add(make(d));
    }
}
