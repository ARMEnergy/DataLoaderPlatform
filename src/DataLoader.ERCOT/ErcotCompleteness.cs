namespace DataLoader.ERCOT;

/// <summary>The verdict on one scope: complete, or why not.</summary>
internal readonly record struct ErcotCheck(bool Complete, int Expected, string Reason)
{
    public static ErcotCheck Ok(int expected) => new(true, expected, string.Empty);
    public static ErcotCheck Short(int expected, string reason) => new(false, expected, reason);
}

/// <summary>
/// When a scope is "complete" (design §5.9). Pure functions over the rows a unit read; the SQL validator
/// (<c>arm.usp_ValidateLoad</c>, checks 1–4) applies the same counts after the fact.
/// </summary>
internal static class ErcotCompleteness
{
    // ---- ASL --------------------------------------------------------------------------------------

    /// <summary>Exactly <c>slots(D)</c> rows, one per (HE, DSTFlag); ASL's absent spring label is HE 03.</summary>
    public static ErcotCheck Asl(DateTime day, IReadOnlyCollection<AslRow> rows)
    {
        var expected = ErcotTime.DayLabels(day, ErcotReports.Asl.SpringAbsentHour, fallBackRepeat: true).ToHashSet();
        var got = rows.Select(r => r.Label).ToList();
        if (got.Count == expected.Count && got.ToHashSet().SetEquals(expected))
            return ErcotCheck.Ok(expected.Count);

        var missing = expected.Except(got).OrderBy(l => l).Take(5).ToList();
        return ErcotCheck.Short(expected.Count,
            $"{got.Count} of {expected.Count} hours{(missing.Count > 0 ? $"; missing {string.Join(", ", missing)}" : string.Empty)}");
    }

    // ---- forecast postings --------------------------------------------------------------------------

    /// <summary>The expected-row rule of one posting (§5.9, §13a item 6).</summary>
    public static ErcotCheck ForecastPosting(ErcotReport report, DateTime postedWall, bool repeatFlag, IReadOnlyCollection<ForecastRow> rows)
    {
        var spec = report.Forecast!;
        return spec.RollingWindow
            ? RollingPosting(report, postedWall, repeatFlag, rows)
            : LoadForecastPosting(report, postedWall, rows);
    }

    /// <summary>
    /// LFWZ / LFSA: every model has every slot of delivery days D..D+7 (D = posting date), with the
    /// expected model count and (LFWZ) exactly one in-use model in every slot.
    /// </summary>
    private static ErcotCheck LoadForecastPosting(ErcotReport report, DateTime postedWall, IReadOnlyCollection<ForecastRow> rows)
    {
        var spec = report.Forecast!;
        var d = postedWall.Date;
        var labels = new HashSet<HourLabel>();
        for (var day = d; day <= d.AddDays(7); day = day.AddDays(1))
            foreach (var l in ErcotTime.DayLabels(day, report.SpringAbsentHour, spec.FallBackRepeat))
                labels.Add(l);

        var expected = labels.Count * spec.ExpectedModels;
        var models = rows.GroupBy(r => r.Model ?? string.Empty, StringComparer.Ordinal).ToList();
        if (models.Count != spec.ExpectedModels)
            return ErcotCheck.Short(expected, $"{models.Count} model(s), {spec.ExpectedModels} expected");

        foreach (var m in models)
        {
            var got = m.Select(r => r.Label).ToList();
            if (got.Count != labels.Count || !got.ToHashSet().SetEquals(labels))
                return ErcotCheck.Short(expected, $"model {m.Key}: {got.Count} of {labels.Count} slots of {d:yyyy-MM-dd}..{d.AddDays(7):yyyy-MM-dd}");
        }

        // Exactly one in-use model per SLOT, not per posting: ERCOT picks the model per delivery day, so one
        // posting's window can use X on some days and M on others (all 216,408 slots of 1,127 Mako postings,
        // 2026-11-01..12-17, had exactly one; 260 of those postings used two or more models).
        if (spec.HasInUseFlag)
        {
            var bad = rows.GroupBy(r => r.Label)
                          .Select(g => new { Label = g.Key, InUse = g.Count(r => r.InUseFlag == true) })
                          .Where(s => s.InUse != 1)
                          .ToList();
            if (bad.Count > 0)
                return ErcotCheck.Short(expected,
                    $"{bad.Count} slot(s) without exactly one inUseFlag = true model (first: {bad[0].Label} has {bad[0].InUse})");
        }

        return ErcotCheck.Ok(expected);
    }

    /// <summary>
    /// WPP / solar's expected count (§13a item 6), exactly as validator check 2 computes it:
    /// <list type="bullet">
    ///   <item>215 when the 216 wall-clock label positions from (D − 2, HE h + 1) hold the product's ABSENT
    ///     spring label: offset = (SF − (D − 2)) days × 24 + (absent − 1) − h ∈ [0, 215];</item>
    ///   <item>217 for postings F 01:55 CST (<c>PostedRepeatFlag</c> 1) … F+2 00:55, whose backward part holds
    ///     both HE 02 of the fall-back day F;</item>
    ///   <item>216 otherwise (including postings whose forward part covers the whole 25-hour day).</item>
    /// </list>
    /// </summary>
    public static int RollingExpected(ErcotReport report, DateTime postedWall, bool repeatFlag)
    {
        var d = postedWall.Date;
        var h = postedWall.Hour;
        var sf = ErcotTime.SpringForward(postedWall.Year);
        var offset = (sf - d.AddDays(-2)).Days * 24 + (report.SpringAbsentHour - 1) - h;
        if (offset is >= 0 and <= 215) return 215;

        var repeatFrom = ErcotTime.RepeatFromWall(postedWall.Year);
        var dstEnd = ErcotTime.DstEndWall(postedWall.Year);
        var fbPlus2 = ErcotTime.FallBack(postedWall.Year).AddDays(2).AddHours(1);
        if ((repeatFlag && postedWall >= repeatFrom && postedWall < dstEnd) || (postedWall >= dstEnd && postedWall < fbPlus2))
            return 217;
        return 216;
    }

    /// <summary>
    /// The exact labels a WPP / solar posting must hold (§5.9, B6): <paramref name="count"/> labels of the
    /// product's own sequence from (D − 2, HE h + 1), where the sequence skips the product's absent spring
    /// label and HOLDS HE 2 Y after HE 2 N on the fall-back day (it is mandatory when the range covers it).
    /// Measured on the real 2025-11-02 postings: 00:55 holds 216 labels ending 11-08 HE 23 (2 Y in its forward
    /// part), 02:55 holds 217 ending 11-09 HE 02, and the shared 01:55:11 time holds a 216-label CDT posting
    /// plus a 217-label CST one. When the start position is the fall-back day's HE 2 (postings F+2 01:xx), the
    /// backward 48 h begin in the CST hour, so the sequence starts at HE 2 Y.
    /// </summary>
    public static IReadOnlyList<HourLabel> RollingLabels(ErcotReport report, DateTime postedWall, int count)
    {
        var startDate = postedWall.Date.AddDays(-2);
        var startHe = postedWall.Hour + 1;
        var labels = new List<HourLabel>(count);
        var started = false;
        for (var day = startDate; labels.Count < count; day = day.AddDays(1))
            foreach (var l in ErcotTime.DayLabels(day, report.SpringAbsentHour, fallBackRepeat: true))
            {
                if (!started)
                {
                    if (l.HourEnding < startHe) continue;
                    if (ErcotTime.IsFallBack(day) && startHe == 2 && l.HourEnding == 2 && !l.Repeat) continue;
                    started = true;
                }

                labels.Add(l);
                if (labels.Count == count) break;
            }

        return labels;
    }

    /// <summary>
    /// WPP / solar posting: the expected count (<see cref="RollingExpected"/>) AND exactly the expected label
    /// sequence (<see cref="RollingLabels"/>): start, end and every step.
    /// </summary>
    private static ErcotCheck RollingPosting(ErcotReport report, DateTime postedWall, bool repeatFlag, IReadOnlyCollection<ForecastRow> rows)
    {
        var expected = RollingExpected(report, postedWall, repeatFlag);
        if (rows.Count != expected)
            return ErcotCheck.Short(expected, $"{rows.Count} rows, {expected} expected");

        var got = rows.Select(r => r.Label).OrderBy(l => l).ToList();
        var want = RollingLabels(report, postedWall, expected);
        for (var i = 0; i < want.Count; i++)
            if (got[i] != want[i])
                return ErcotCheck.Short(expected,
                    i == 0
                        ? $"the window starts at {got[0]}, not at {want[0]}"
                        : $"label {i + 1} is {got[i]} where {want[i]} was expected (a hole, a repeat or a shifted window)");

        return ErcotCheck.Ok(expected);
    }

    // ---- DAM days ----------------------------------------------------------------------------------

    /// <summary>
    /// DAM SPP / LMP day: rows = the probe's <c>totalRecords</c> (when probed) = the read's; every point has
    /// <c>slots(D)</c> distinct labels; the point count within ±5% of the trailing complete-day median
    /// (when known).
    /// </summary>
    public static ErcotCheck DamDay(DateTime day, long rows, long? probeTotal, IReadOnlyDictionary<int, int> labelsPerPoint, int points,
        double? medianPoints, double tolerancePct = 5)
    {
        var slots = ErcotTime.Slots(day);
        var expected = (int)Math.Min(int.MaxValue, (long)points * slots);
        if (rows == 0)
            return ErcotCheck.Short(0, "0 rows: the day is not published (or not yet)");
        if (probeTotal is { } p && p != rows)
            return ErcotCheck.Short((int)p, $"{rows} rows read, the enumeration probe counted {p} (the day changed or was partially ingested)");
        if (rows != expected)
            return ErcotCheck.Short(expected, $"{rows} rows for {points} points × {slots} slots");

        var ragged = labelsPerPoint.Count(kv => kv.Value != slots);
        if (ragged > 0)
            return ErcotCheck.Short(expected, $"{ragged} point(s) without exactly {slots} slots");

        if (medianPoints is { } median && median > 0 && Math.Abs(points - median) > median * tolerancePct / 100.0)
            return ErcotCheck.Short(expected,
                $"{points} points against a trailing median of {median:N0} (beyond ±{tolerancePct}%: a partially ingested day?)");

        return ErcotCheck.Ok(expected);
    }

    // ---- SCED days ---------------------------------------------------------------------------------

    /// <summary>
    /// One gap between consecutive SCED instants (or from the day's 00:00 to the first run, or from the
    /// last run to 24:00): where it starts (the wall-clock of the run before it, or 00:00) and its size.
    /// </summary>
    internal sealed record ScedGap(DateTime FromWall, double Minutes)
    {
        public override string ToString() => $"{Minutes:N1} min from {FromWall:HH:mm:ss}";
    }

    /// <summary>The per-day SCED statistics a completeness check needs (§5.9).</summary>
    internal sealed record ScedDayStats(int Runs, int ModalPoints, int OffModal, IReadOnlyList<ScedGap> Gaps)
    {
        public double WorstGapMinutes => Gaps.Count == 0 ? 0 : Gaps.Max(g => g.Minutes);
    }

    public static ScedDayStats ScedStats(DateTime day, IReadOnlyDictionary<(DateTime Wall, bool Repeat), int> pointsPerRun, double tolerancePct = 1)
    {
        if (pointsPerRun.Count == 0) return new ScedDayStats(0, 0, 0, new[] { new ScedGap(day.Date, 24 * 60) });

        var modal = pointsPerRun.Values.GroupBy(v => v).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().Key;
        var off = pointsPerRun.Values.Count(v => Math.Abs(v - modal) > modal * tolerancePct / 100.0);

        // Ordered by INSTANT: the fall-back repeated hour interleaves by flag, not by wall-clock.
        var runs = pointsPerRun.Keys.Select(k => (k.Wall, At: ErcotTime.Instant(k.Wall, k.Repeat))).OrderBy(x => x.At).ToList();
        var gaps = new List<ScedGap> { new(day.Date, (runs[0].At - ErcotTime.Instant(day.Date, false)).TotalMinutes) };
        for (var i = 1; i < runs.Count; i++)
            gaps.Add(new ScedGap(runs[i - 1].Wall, (runs[i].At - runs[i - 1].At).TotalMinutes));
        gaps.Add(new ScedGap(runs[^1].Wall, (ErcotTime.Instant(day.Date.AddDays(1), false) - runs[^1].At).TotalMinutes));
        return new ScedDayStats(pointsPerRun.Count, modal, off, gaps);
    }

    /// <summary>
    /// SCED day: each run's point count within ±1% of the day's modal count (never an exact match); no gap
    /// over <paramref name="maxGapMinutes"/> between consecutive INSTANTS; the first run within that of
    /// 00:00 and the last within it of 24:00. No rule on the run count (278–321 seen). A gap passes only
    /// when a <c>KnownVendorGaps</c> entry matches its POSITION (<c>GapStart</c>, to the minute) and its
    /// SIZE (<c>MaxGapMinutes</c> within a minute); every other gap that day still fails (B4).
    /// </summary>
    public static ErcotCheck ScedDay(ScedDayStats stats, int maxGapMinutes, IReadOnlyCollection<ErcotKnownVendorGap> listed,
        out IReadOnlyList<string> passedAsKnown)
    {
        var passed = new List<string>();
        passedAsKnown = passed;
        if (stats.Runs == 0) return ErcotCheck.Short(0, "0 SCED runs");
        if (stats.OffModal > 0)
            return ErcotCheck.Short(stats.Runs, $"{stats.OffModal} SCED run(s) with a point count beyond ±1% of the modal {stats.ModalPoints}");

        var unmatched = new List<ScedGap>();
        foreach (var gap in stats.Gaps.Where(g => g.Minutes > maxGapMinutes))
        {
            var entry = listed.FirstOrDefault(e =>
                e.GapStart is { } gs && TruncateToMinute(gs) == TruncateToMinute(gap.FromWall) &&
                e.MaxGapMinutes is { } m && Math.Abs((double)m - gap.Minutes) <= 1.0);
            if (entry is null) unmatched.Add(gap);
            else passed.Add($"a gap of {gap} passed as a listed vendor gap: {entry.Reason}");
        }

        if (unmatched.Count == 0) return ErcotCheck.Ok(stats.Runs);
        passed.Clear();
        return ErcotCheck.Short(stats.Runs,
            $"{unmatched.Count} gap(s) over ScedMaxGapMinutes {maxGapMinutes} not listed in KnownVendorGaps: {string.Join("; ", unmatched.Take(5))}");
    }

    private static DateTime TruncateToMinute(DateTime d) => new(d.Year, d.Month, d.Day, d.Hour, d.Minute, 0);
}
