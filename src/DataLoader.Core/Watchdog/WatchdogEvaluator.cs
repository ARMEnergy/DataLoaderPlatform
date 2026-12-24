namespace DataLoader.Core.Watchdog;

/// <summary>
/// Turns run history into a report. A pure function with no database, no clock
/// and no I/O, so every rule here is unit-testable.
/// </summary>
public static class WatchdogEvaluator
{
    /// <summary>
    /// ⚠ <paramref name="nowCentral"/> must be US CENTRAL, matching
    /// <c>core.LoaderRun_Summary.StartTime</c>, which production stores already
    /// converted. Passing a UTC clock adds ~5 hours to every gap and reports
    /// the whole platform overdue — a test pins this.
    ///
    /// <para><paramref name="stuckRuns"/> is already filtered by the query that
    /// produced it, because <c>core.LoaderRun.StartedAtUtc</c> is UTC and the
    /// comparison belongs next to the column, not here where the clock is
    /// Central.</para>
    ///
    /// <para><paramref name="hostName"/> and <paramref name="nowCentral"/> are
    /// stamped onto the report rather than read inside it, so
    /// <see cref="WatchdogReport"/> stays pure per
    /// <see cref="Notifications.INotificationPayload"/> — testable without a
    /// clock or a machine name.</para>
    ///
    /// <para><paramref name="degraded"/> is computed by the CALLER, not here —
    /// deciding that a secondary query failed means catching an exception,
    /// which does not belong in a function that has to stay pure. This method
    /// only carries the list through onto the report.</para>
    /// </summary>
    public static WatchdogReport Evaluate(
        IReadOnlyList<LoaderLastRun> lastRuns,
        IReadOnlyList<StuckRun> stuckRuns,
        IReadOnlyList<RecentFailure> recentFailures,
        WatchdogSettings settings,
        string hostName,
        DateTime nowCentral,
        IReadOnlyList<string> degraded)
    {
        // LastSuccess is null when no row of the group has one (Max over a nullable
        // selector skips nulls and returns null for an all-null group).
        var seen = lastRuns
            .GroupBy(r => r.LoaderName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (LastStart: g.Max(r => r.LastStartCentral), LastSuccess: g.Max(r => r.LastSuccessStartCentral)),
                StringComparer.OrdinalIgnoreCase);

        var overdue = new List<OverdueLoader>();
        var misconfigured = new List<string>();

        // Driven by CONFIG, not by the table. A loader nobody configured is
        // never reported — build-only loaders run by hand once would otherwise
        // alert forever. The flip side: a configured loader missing from the
        // table has never run, which is itself overdue.
        //
        // `?? new()` defends the actual trigger of a past bug: "Loaders": null
        // in config threw NullReferenceException here, and the caller's catch
        // around the repository calls mislabelled it as "Watchdog could not
        // read run history" — a config mistake wearing a database error's
        // headline. WatchdogRunner no longer wraps this call in that catch at
        // all; this guard is what keeps a null section from throwing in the
        // first place.
        foreach (var (loaderName, loaderSettings) in settings.Loaders ?? new())
        {
            // Checked first: a disabled loader was deliberately muted, so a
            // missing/zero threshold underneath it is not a misconfiguration —
            // it is simply irrelevant.
            if (!loaderSettings.Enabled) continue;

            if (loaderSettings.MaxGapHours <= 0)
            {
                // Reported, not skipped — MaxGapHours defaults to 0 while
                // Enabled defaults to true, so a copy/paste slip like
                // "Platts": {} would otherwise vanish from the one system
                // whose job is noticing a loader has gone quiet.
                misconfigured.Add(loaderName);
                continue;
            }

            var fromSuccess = loaderSettings.GapFromLastSuccess;

            if (!seen.TryGetValue(loaderName, out var last))
            {
                overdue.Add(new OverdueLoader(
                    loaderName, null, double.PositiveInfinity, loaderSettings.MaxGapHours, fromSuccess));
                continue;
            }

            // GapFromLastSuccess: a loader that runs every 10 minutes and fails every time
            // is never late by its last START, so the gap is measured from its last
            // SUCCESSFUL start instead. One that has run but never succeeded has nothing to
            // measure from, and is as overdue as one that never ran.
            DateTime measuredFrom;
            if (fromSuccess)
            {
                if (last.LastSuccess is not { } lastSuccess)
                {
                    overdue.Add(new OverdueLoader(
                        loaderName, last.LastStart, double.PositiveInfinity, loaderSettings.MaxGapHours, true, null));
                    continue;
                }
                measuredFrom = lastSuccess;
            }
            else
            {
                measuredFrom = last.LastStart;
            }

            var hours = loaderSettings.SkipWeekends
                ? ElapsedHoursExcludingWeekends(measuredFrom, nowCentral)
                : (nowCentral - measuredFrom).TotalHours;

            // Strictly greater-than: a loader on a 24h cadence with a 24h
            // threshold must not alert on ordinary scheduling jitter.
            if (hours > loaderSettings.MaxGapHours)
            {
                overdue.Add(fromSuccess
                    ? new OverdueLoader(loaderName, last.LastStart, hours, loaderSettings.MaxGapHours, true, measuredFrom)
                    : new OverdueLoader(loaderName, last.LastStart, hours, loaderSettings.MaxGapHours));
            }
        }

        return new WatchdogReport
        {
            HostName = hostName,
            GeneratedAtCentral = nowCentral,
            Overdue = overdue,
            Stuck = stuckRuns,
            RecentFailures = recentFailures,
            Misconfigured = misconfigured,
            Degraded = degraded
        };
    }

    /// <summary>
    /// <paramref name="result"/> without the runs of loaders listed in
    /// <c>Platform:Watchdog:Loaders</c> with <see cref="WatchdogLoaderSettings.ReportFailedRuns"/>
    /// false, from BOTH lists: <see cref="RecentFailuresResult.Failures"/> (email and open
    /// FAILED findings) and <see cref="RecentFailuresResult.Suppressed"/> (the already-resolved
    /// FAILED rows the sink records for trend history). A loader that is not listed is kept,
    /// as FAILED has always reported any loader's failed run.
    ///
    /// <para><c>WatchdogRunner</c> applies this once, straight after the read, so every later
    /// use (the log lines, <see cref="Evaluate"/>, <see cref="WatchdogFindingMapper.BuildFindings"/>)
    /// sees the filtered result. Returns <paramref name="result"/> itself when nothing is
    /// dropped, so a pass with no such loader is exactly what it was before the setting
    /// existed. <paramref name="dropped"/> lists what was removed, for the log.</para>
    ///
    /// <para>Filtering after resolution rather than in SQL costs only the resolution reads for
    /// those runs (bounded by the 2-hour window), and keeps <see cref="IWatchdogRepository"/>
    /// unchanged. Resolution is per run, so it changes nothing for the runs kept.</para>
    /// </summary>
    public static RecentFailuresResult ExcludeUnreportedFailures(
        RecentFailuresResult result, WatchdogSettings settings, out IReadOnlyList<RecentFailure> dropped)
    {
        bool Reported(RecentFailure f) => settings.FindLoader(f.LoaderName)?.ReportFailedRuns ?? true;

        var removed = result.Failures.Concat(result.Suppressed).Where(f => !Reported(f)).ToList();
        dropped = removed;
        if (removed.Count == 0) return result;

        return new RecentFailuresResult(
            result.Failures.Where(Reported).ToList(),
            result.Suppressed.Where(Reported).ToList());
    }

    /// <summary>
    /// Hours between <paramref name="from"/> and <paramref name="to"/>, with
    /// every Saturday and Sunday calendar day counted as zero elapsed time.
    ///
    /// <para>Walks the gap one calendar day at a time rather than subtracting a
    /// whole-weekend count, so a gap that only partially touches a weekend
    /// (e.g. a run late Friday night) is handled the same way as one that
    /// spans several — and so it never needs <c>DateTime.Now</c>: both
    /// endpoints are supplied by the caller, keeping this pure and testable.</para>
    ///
    /// <para>⚠ This changes what <see cref="OverdueLoader.HoursSinceLastRun"/>
    /// means for a <see cref="WatchdogLoaderSettings.SkipWeekends"/> loader: it
    /// is the weekday-only elapsed time that was actually compared against
    /// <c>MaxGapHours</c>, not the raw wall-clock gap — a Friday 18:00 run
    /// checked on Monday 09:00 reports roughly 15h, not 63h.</para>
    /// </summary>
    private static double ElapsedHoursExcludingWeekends(DateTime from, DateTime to)
    {
        if (to <= from) return 0;

        var hours = 0.0;
        var cursor = from;
        while (cursor < to)
        {
            var endOfDay = cursor.Date.AddDays(1);
            var segmentEnd = endOfDay < to ? endOfDay : to;

            if (cursor.DayOfWeek != DayOfWeek.Saturday && cursor.DayOfWeek != DayOfWeek.Sunday)
                hours += (segmentEnd - cursor).TotalHours;

            cursor = segmentEnd;
        }

        return hours;
    }
}
