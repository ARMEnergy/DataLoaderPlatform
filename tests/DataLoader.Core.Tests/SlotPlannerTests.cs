using DataLoader.Core.Dispatcher;
using Xunit;

namespace DataLoader.Core.Tests;

public sealed class SlotPlannerTests
{
    private const int Tolerance = 10;

    /// <summary>Central wall clock with an explicit offset (-6 CST, -5 CDT).</summary>
    private static DateTimeOffset C(int y, int mo, int d, int h, int mi, int offsetHours = -6, int s = 0) =>
        new(y, mo, d, h, mi, s, TimeSpan.FromHours(offsetHours));

    private static LoaderScheduleRow Sched(
        int id, DateTimeOffset changedAt, DateTimeOffset? lastDue = null,
        ScheduleSource source = ScheduleSource.Dispatcher, int catchUp = 120) =>
        new(id, "L" + id, source, source == ScheduleSource.TaskScheduler ? @"\DLP\L" + id : null,
            catchUp, changedAt, lastDue, null);

    private static CronLine Cron(int loaderId, string expr, int lineId = 1) => new(lineId, loaderId, expr);

    private static PlanResult Plan(LoaderScheduleRow s, DateTimeOffset now, params string[] lines) =>
        SlotPlanner.Plan(new[] { s }, lines.Select((l, i) => Cron(s.LoaderId, l, i + 1)).ToList(), now, Tolerance);

    // B §8 test 7
    [Fact]
    public void OnTimeSlot_IsScheduled_WithTheSlotAsDueAt()
    {
        var r = Plan(Sched(1, C(2026, 11, 26, 7, 0)), C(2026, 11, 27, 6, 3), "0 6 * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 27, 6, 0), d.DueAt);
        Assert.Equal(RunRequestType.Scheduled, d.Type);
        Assert.False(d.Skip);
        Assert.Null(d.Detail);
        Assert.Empty(r.Errors);
    }

    [Fact]
    public void SecondPassInTheSameWindow_AddsNothing()
    {
        var r = Plan(Sched(1, C(2026, 11, 26, 7, 0), lastDue: C(2026, 11, 27, 6, 0)), C(2026, 11, 27, 6, 8), "0 6 * * *");
        Assert.Empty(r.Decisions);
    }

    // B §8 test 8 (first half)
    [Fact]
    public void LateSlotWithinCatchUp_IsCatchUp_AndNotesTheFoldedSlots()
    {
        var r = Plan(Sched(1, C(2026, 11, 26, 0, 0), lastDue: C(2026, 11, 27, 4, 0)), C(2026, 11, 27, 5, 45), "*/30 * * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 27, 5, 30), d.DueAt);
        Assert.Equal(RunRequestType.CatchUp, d.Type);
        Assert.False(d.Skip);
        Assert.Equal("2 earlier slot(s) folded into this one", d.Detail);
    }

    // B §8 test 8 (second half)
    [Fact]
    public void SlotOlderThanCatchUp_IsRecordedSkipped()
    {
        var r = Plan(Sched(1, C(2026, 11, 26, 7, 0)), C(2026, 11, 27, 9, 0), "0 6 * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 27, 6, 0), d.DueAt);
        Assert.Equal(RunRequestType.CatchUp, d.Type);
        Assert.True(d.Skip);
        Assert.Equal("missed, outside the grace window", d.Detail);
    }

    // B §8 test 9
    [Fact]
    public void SlotsAtOrBeforeTheSourceSwitch_AreNeverCaughtUp()
    {
        Assert.Empty(Plan(Sched(1, C(2026, 11, 27, 6, 30)), C(2026, 11, 27, 6, 40), "0 6 * * *").Decisions);
        Assert.Empty(Plan(Sched(1, C(2026, 11, 27, 6, 0)), C(2026, 11, 27, 6, 5), "0 6 * * *").Decisions);
    }

    [Fact]
    public void ASlotOneMillisecondAfterTheSwitch_Counts()
    {
        var changed = C(2026, 11, 27, 5, 59, s: 59).AddMilliseconds(999);
        Assert.Single(Plan(Sched(1, changed), C(2026, 11, 27, 6, 2), "0 6 * * *").Decisions);
    }

    // B §8 test 10 + spec A.7: spring forward (2026-03-08), 02:30 does not exist -> runs at 03:00 CDT
    [Fact]
    public void SpringForward_SkippedTimeRunsOnceAtTheTransition()
    {
        var r = Plan(Sched(1, C(2026, 3, 7, 3, 0)), C(2026, 3, 8, 3, 5, offsetHours: -5), "30 2 * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 3, 8, 3, 0, offsetHours: -5), d.DueAt);
        Assert.Null(d.Detail);
    }

    // spec A.7: fall back (2026-11-01), non-interval 01:30 runs once, at the first 01:30 (CDT)
    [Fact]
    public void FallBack_NonIntervalLineRunsOnce()
    {
        // now = 02:05 CST: after BOTH 01:30s, but the first is only 95 min old (within CatchUp 120)
        var r = Plan(Sched(1, C(2026, 10, 31, 2, 0, offsetHours: -5)), C(2026, 11, 1, 2, 5), "30 1 * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 1, 1, 30, offsetHours: -5), d.DueAt);
        Assert.Null(d.Detail);   // no second 01:30 folded in
    }

    // spec A.7: fall back, an interval line fires in both copies of the repeated hour
    [Fact]
    public void FallBack_IntervalLineFiresInBothCopiesOfTheHour()
    {
        var r = Plan(
            Sched(1, C(2026, 1, 1, 0, 0), lastDue: C(2026, 11, 1, 0, 45, offsetHours: -5)),
            C(2026, 11, 1, 2, 5), "*/30 * * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 1, 2, 0), d.DueAt);
        // 01:00 CDT, 01:30 CDT, 01:00 CST, 01:30 CST before 02:00 CST
        Assert.Equal("4 earlier slot(s) folded into this one", d.Detail);
    }

    // B §8 test 11
    [Fact]
    public void SeveralCronLines_EachSlotHandledOnce()
    {
        var s = Sched(1, C(2026, 11, 27, 5, 0));
        var morning = Plan(s, C(2026, 11, 27, 6, 2), "0 6 * * 1-5", "0 18 * * 1-5");
        Assert.Equal(C(2026, 11, 27, 6, 0), Assert.Single(morning.Decisions).DueAt);

        var evening = Plan(s with { LastDueAt = C(2026, 11, 27, 6, 0) }, C(2026, 11, 27, 18, 3), "0 6 * * 1-5", "0 18 * * 1-5");
        var d = Assert.Single(evening.Decisions);
        Assert.Equal(C(2026, 11, 27, 18, 0), d.DueAt);
        Assert.Null(d.Detail);
    }

    [Fact]
    public void TheSameInstantFromTwoLines_IsOneSlot()
    {
        var d = Assert.Single(Plan(Sched(1, C(2026, 11, 27, 5, 0)), C(2026, 11, 27, 6, 2), "0 6 * * *", "0 6 * * 1-5").Decisions);
        Assert.Null(d.Detail);
    }

    // B §8 test 14 (planner half)
    [Fact]
    public void InvalidLine_IsReported_AndOtherLoadersStillPlanned()
    {
        var bad = Sched(1, C(2026, 11, 27, 5, 0));
        var good = Sched(2, C(2026, 11, 27, 5, 0));
        var r = SlotPlanner.Plan(new[] { bad, good },
            new[] { Cron(1, "not a cron", 11), Cron(2, "0 6 * * *", 21) }, C(2026, 11, 27, 6, 2), Tolerance);

        Assert.Equal(2, Assert.Single(r.Decisions).LoaderId);
        Assert.Contains(r.Errors, e => e.Contains("L1") && e.Contains("not a cron") && e.Contains("11"));
        Assert.Contains(r.Errors, e => e.Contains("L1") && e.Contains("no valid cron line"));
    }

    [Fact]
    public void TaskSchedulerSourceLoaders_AreNotPlanned()
    {
        Assert.Empty(Plan(Sched(1, C(2026, 11, 26, 0, 0), source: ScheduleSource.TaskScheduler), C(2026, 11, 27, 6, 2), "0 6 * * *").Decisions);
    }

    [Fact]
    public void DispatcherSourceWithoutCronLines_IsAnError()
    {
        var r = SlotPlanner.Plan(new[] { Sched(1, C(2026, 11, 26, 0, 0)) }, Array.Empty<CronLine>(), C(2026, 11, 27, 6, 2), Tolerance);
        Assert.Empty(r.Decisions);
        Assert.Contains(r.Errors, e => e.Contains("L1") && e.Contains("no valid cron line"));
    }

    [Fact]
    public void AVeryOldSince_IsFlooredAtSevenDays()
    {
        var r = Plan(Sched(1, C(2026, 1, 1, 0, 0)), C(2026, 11, 27, 9, 0), "0 6 * * *");
        var d = Assert.Single(r.Decisions);
        Assert.True(d.Skip);
        Assert.Contains("at least 6 earlier slot(s) folded into this one (enumeration capped at 7 days)", d.Detail);
        Assert.Contains("missed, outside the grace window", d.Detail);
    }

    // mirror of the one-millisecond-after test: a switch at 06:00:00.001 is after the 06:00 slot
    [Fact]
    public void ASwitchOneMillisecondPastTheSlot_MeansNoSlot()
    {
        var changed = C(2026, 11, 27, 6, 0).AddMilliseconds(1);
        Assert.Empty(Plan(Sched(1, changed), C(2026, 11, 27, 6, 2), "0 6 * * *").Decisions);
    }

    [Fact]
    public void SinceInTheFuture_IsReported_AndOtherLoadersStillPlanned()
    {
        var future = Sched(1, C(2026, 11, 27, 9, 0));
        var good = Sched(2, C(2026, 11, 27, 5, 0));
        var r = SlotPlanner.Plan(new[] { future, good },
            new[] { Cron(1, "0 6 * * *", 11), Cron(2, "0 6 * * *", 21) }, C(2026, 11, 27, 6, 2), Tolerance);

        Assert.Equal(2, Assert.Single(r.Decisions).LoaderId);
        Assert.Contains(r.Errors, e => e.StartsWith("L1:") && e.Contains("is in the future; no slots until then")
                                       && e.Contains("2026-11-27 09:00:00 -06:00"));
    }

    [Fact]
    public void SinceWithinOneMinuteAhead_IsNotAnError()
    {
        var r = Plan(Sched(1, C(2026, 11, 27, 6, 2).AddSeconds(30)), C(2026, 11, 27, 6, 2), "0 6 * * *");
        Assert.Empty(r.Errors);
    }

    // A slot within OnTimeToleranceMinutes is always Scheduled, even when CatchUpMinutes is smaller.
    [Fact]
    public void CatchUpZero_OnTimeStillScheduled_ButOlderIsSkipped()
    {
        var onTime = Assert.Single(Plan(Sched(1, C(2026, 11, 27, 5, 0), catchUp: 0), C(2026, 11, 27, 6, 8), "0 6 * * *").Decisions);
        Assert.Equal(RunRequestType.Scheduled, onTime.Type);
        Assert.False(onTime.Skip);

        var late = Assert.Single(Plan(Sched(1, C(2026, 11, 27, 5, 0), catchUp: 0), C(2026, 11, 27, 6, 11), "0 6 * * *").Decisions);
        Assert.True(late.Skip);
    }

    // NOTE FOR THE OWNER: seeded hour-range lines (hour lists and steps such as 1-23/2 or 0-2) are NOT
    // "non-interval" to Cronos. Verified: on the 2026-11-01 fall-back day each fires in BOTH copies of the
    // repeated 01:00 hour (01:00 CDT and 01:00 CST), unlike "30 1 * * *", which runs once (A.7). So such a
    // loader runs twice that hour; with both slots due in one pass they fold into the later one (one run).
    [Fact]
    public void FallBack_OddHourStepLine_FiresInBothCopiesOfTheRepeatedHour()
    {
        var r = Plan(Sched(1, C(2026, 11, 1, 0, 30, offsetHours: -5)), C(2026, 11, 1, 1, 10), "0 1-23/2 * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 1, 1, 0), d.DueAt);                                   // 01:00 CST, the later copy
        Assert.Equal("1 earlier slot(s) folded into this one", d.Detail);               // 01:00 CDT
    }

    [Fact]
    public void FallBack_HourRangeLine_FiresInBothCopiesOfTheRepeatedHour()
    {
        var r = Plan(Sched(1, C(2026, 11, 1, 0, 30, offsetHours: -5)), C(2026, 11, 1, 1, 10), "0 0-2 * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 1, 1, 0), d.DueAt);
        Assert.Equal("1 earlier slot(s) folded into this one", d.Detail);
    }
}
