using DataLoader.Core.Abstractions;
using DataLoader.Core.Notifications;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// The failure-streak rule as a pure function (design 2026-12-21 NUCORE intraday §2.6): when a
/// 10-minute loader's failure e-mail goes out, when it is held back, and when "it recovered" is
/// sent. No database, no clock.
/// </summary>
public class FailureStreakPolicyTests
{
    private static readonly FailureStreakRule Rule = new(3, 6, true);

    /// <summary>13:10 Central on 2026-12-21; runs every 10 minutes from here.</summary>
    private static readonly DateTime T0 = new(2026, 12, 21, 13, 10, 0);

    private static DateTime At(int tenMinuteSlot) => T0.AddMinutes(10 * tenMinuteSlot);

    private static StreakHistoryRun F(DateTime t) => new(t, false, true);
    private static StreakHistoryRun S(DateTime t) => new(t, true, false);
    private static StreakHistoryRun Neutral(DateTime t) => new(t, true, true);
    private static StreakHistoryRun Unclosed(DateTime t) => new(t, null, null);

    /// <summary>A success at slot -1, then failures at slots 0..lastSlot, newest first.</summary>
    private static List<StreakHistoryRun> FailuresSince(int lastSlot)
    {
        var rows = new List<StreakHistoryRun>();
        for (var i = lastSlot; i >= 0; i--) rows.Add(F(At(i)));
        rows.Add(S(At(-1)));
        return rows;
    }

    private static FailureStreakDecision Fail(DateTime now, IReadOnlyList<StreakHistoryRun> history, FailureStreakRule? rule = null) =>
        FailureStreakPolicy.Decide(StreakRunOutcome.Failure, now, history, rule ?? Rule);

    // -------------------------------------------------------------- the alert itself

    [Fact]
    public void TheNthConsecutiveFailure_Sends()
    {
        var d = Fail(At(2), FailuresSince(1));

        Assert.Equal(FailureStreakAction.Send, d.Action);
        Assert.Equal(3, d.ConsecutiveFailures);
        Assert.Equal(At(0), d.FirstFailureStartCentral);
        Assert.Equal(At(2), d.LastFailureStartCentral);
        Assert.True(d.StreakStartKnown);
    }

    [Fact]
    public void TheFailureBeforeTheNth_IsSuppressed()
    {
        var d = Fail(At(1), FailuresSince(0));

        Assert.Equal(FailureStreakAction.Suppress, d.Action);
        Assert.Equal(2, d.ConsecutiveFailures);
    }

    [Fact]
    public void TheFirstFailureAfterASuccess_IsSuppressed()
    {
        var d = Fail(At(0), new[] { S(At(-1)), F(At(-2)), F(At(-3)), F(At(-4)) });

        Assert.Equal(FailureStreakAction.Suppress, d.Action);
        Assert.Equal(1, d.ConsecutiveFailures);   // the success ended the older streak
    }

    [Fact]
    public void TheFailureAfterTheNth_IsSuppressed()
    {
        var d = Fail(At(3), FailuresSince(2));

        Assert.Equal(FailureStreakAction.Suppress, d.Action);
        Assert.Equal(4, d.ConsecutiveFailures);
    }

    [Fact]
    public void WithNOfOne_EveryNewStreakAlertsOnItsFirstFailure()
    {
        var d = Fail(At(0), new[] { S(At(-1)) }, new FailureStreakRule(1, 6, true));

        Assert.Equal(FailureStreakAction.Send, d.Action);
    }

    // -------------------------------------------------------------- reminders

    [Fact]
    public void AReminderGoesOutExactlyAtTheRepeatCrossing_AndNotOnTheNextRun()
    {
        // tN = the 3rd failure = slot 2 (13:30). R = 6 h, so the first reminder is the first
        // failure at or after 19:30 = slot 38.
        var atCrossing = Fail(At(38), FailuresSince(37));
        Assert.Equal(FailureStreakAction.SendReminder, atCrossing.Action);
        Assert.Equal(39, atCrossing.ConsecutiveFailures);
        Assert.Equal(At(0), atCrossing.FirstFailureStartCentral);

        var justBefore = Fail(At(37), FailuresSince(36));
        Assert.Equal(FailureStreakAction.Suppress, justBefore.Action);

        var nextRun = Fail(At(39), FailuresSince(38));
        Assert.Equal(FailureStreakAction.Suppress, nextRun.Action);
    }

    [Fact]
    public void AReminderIsTheFirstFailurePastTheBoundary_WhenNoRunLandsExactlyOnIt()
    {
        // Failures at 13:10, 13:20, 13:30 (tN), then a gap: the next failures are at 19:25 and 19:35.
        var history = new List<StreakHistoryRun>
        {
            F(T0.AddHours(6).AddMinutes(15)),   // 19:25, before tN + 6 h (19:30)
            F(At(2)), F(At(1)), F(At(0)), S(At(-1))
        };

        Assert.Equal(FailureStreakAction.SendReminder, Fail(T0.AddHours(6).AddMinutes(25), history).Action);
    }

    [Fact]
    public void TheSecondReminderComesOneRepeatAfterTheFirst()
    {
        // tN + 12 h = 01:30 the next day = slot 74.
        Assert.Equal(FailureStreakAction.SendReminder, Fail(At(74), FailuresSince(73)).Action);
        Assert.Equal(FailureStreakAction.Suppress, Fail(At(73), FailuresSince(72)).Action);
        Assert.Equal(FailureStreakAction.Suppress, Fail(At(75), FailuresSince(74)).Action);
    }

    [Fact]
    public void RepeatAfterHoursZero_MeansNoReminders()
    {
        var rule = new FailureStreakRule(3, 0, true);

        Assert.Equal(FailureStreakAction.Send, Fail(At(2), FailuresSince(1), rule).Action);
        Assert.Equal(FailureStreakAction.Suppress, Fail(At(38), FailuresSince(37), rule).Action);
        Assert.Equal(FailureStreakAction.Suppress, Fail(At(74), FailuresSince(73), rule).Action);
    }

    // -------------------------------------------------------------- recovery

    [Fact]
    public void ASuccessAfterAnAlertedStreak_SendsARecoveryNotice()
    {
        var d = FailureStreakPolicy.Decide(StreakRunOutcome.Success, At(7), FailuresSince(6), Rule);

        Assert.Equal(FailureStreakAction.SendRecovery, d.Action);
        Assert.Equal(7, d.ConsecutiveFailures);
        Assert.Equal(At(0), d.FirstFailureStartCentral);
        Assert.Equal(At(6), d.LastFailureStartCentral);
    }

    [Fact]
    public void ASuccessAfterExactlyNFailures_SendsARecoveryNotice()
    {
        var d = FailureStreakPolicy.Decide(StreakRunOutcome.Success, At(3), FailuresSince(2), Rule);

        Assert.Equal(FailureStreakAction.SendRecovery, d.Action);
        Assert.Equal(3, d.ConsecutiveFailures);
    }

    [Fact]
    public void ASuccessAfterAShortStreakThatNeverAlerted_SendsNothing()
    {
        var d = FailureStreakPolicy.Decide(StreakRunOutcome.Success, At(2), FailuresSince(1), Rule);

        Assert.Equal(FailureStreakAction.None, d.Action);
        Assert.Equal(2, d.ConsecutiveFailures);
    }

    [Fact]
    public void ASuccessAfterASuccess_SendsNothing()
    {
        var d = FailureStreakPolicy.Decide(StreakRunOutcome.Success, At(1), new[] { S(At(0)), F(At(-1)) }, Rule);

        Assert.Equal(FailureStreakAction.None, d.Action);
        Assert.Equal(0, d.ConsecutiveFailures);
    }

    [Fact]
    public void NotifyRecoveryOff_SendsNoRecoveryNotice()
    {
        var d = FailureStreakPolicy.Decide(
            StreakRunOutcome.Success, At(7), FailuresSince(6), new FailureStreakRule(3, 6, false));

        Assert.Equal(FailureStreakAction.None, d.Action);
    }

    [Fact]
    public void ANeutralCurrentRun_SendsNothing_WhateverTheHistory()
    {
        var d = FailureStreakPolicy.Decide(StreakRunOutcome.Neutral, At(7), FailuresSince(6), Rule);

        Assert.Equal(FailureStreakAction.None, d.Action);
    }

    // -------------------------------------------------------------- neutral and unclosed rows

    [Fact]
    public void NeutralRunsBetweenFailures_NeitherBreakNorExtendTheStreak()
    {
        // F, neutral, F, then the current F: 3 failures. A neutral that broke the streak would
        // give 2; one that extended it would give 4.
        var history = new[] { F(At(3)), Neutral(At(2)), F(At(1)), S(At(0)) };

        var d = Fail(At(4), history);

        Assert.Equal(FailureStreakAction.Send, d.Action);
        Assert.Equal(3, d.ConsecutiveFailures);
        Assert.Equal(At(1), d.FirstFailureStartCentral);
    }

    [Fact]
    public void OnlyNeutralsBeforeTheSuccess_DoNotCountAsFailures()
    {
        var history = new[] { Neutral(At(3)), Neutral(At(2)), F(At(1)), S(At(0)) };

        var d = Fail(At(4), history);

        Assert.Equal(FailureStreakAction.Suppress, d.Action);
        Assert.Equal(2, d.ConsecutiveFailures);
    }

    [Fact]
    public void AnUnclosedHistoryRow_SuccessNull_CountsAsAFailure()
    {
        var history = new[] { Unclosed(At(2)), F(At(1)), S(At(0)) };

        var d = Fail(At(3), history);

        Assert.Equal(FailureStreakAction.Send, d.Action);
        Assert.Equal(3, d.ConsecutiveFailures);
    }

    [Theory]
    [InlineData(null, null, StreakRunOutcome.Failure)]
    [InlineData(null, false, StreakRunOutcome.Failure)]
    [InlineData(false, false, StreakRunOutcome.Failure)]
    [InlineData(false, true, StreakRunOutcome.Failure)]
    [InlineData(true, false, StreakRunOutcome.Success)]
    [InlineData(true, true, StreakRunOutcome.Neutral)]
    [InlineData(true, null, StreakRunOutcome.Neutral)]
    public void HistoryRowsAreClassifiedFromSuccessAndHasErrors(bool? success, bool? hasErrors, StreakRunOutcome expected)
    {
        Assert.Equal(expected, FailureStreakPolicy.Classify(new StreakHistoryRun(T0, success, hasErrors)));
    }

    [Fact]
    public void TheCurrentRunIsClassifiedFromItsResult()
    {
        Assert.Equal(StreakRunOutcome.Failure,
            FailureStreakPolicy.Classify(LoaderRunResult.Failed("X", "boom", TimeSpan.Zero)));
        Assert.Equal(StreakRunOutcome.Success,
            FailureStreakPolicy.Classify(new LoaderRunResult { LoaderId = "X", Success = true, WorkUnitsTotal = 5, WorkUnitsSucceeded = 5 }));

        // The overlap guard's skip: Success with an explanatory message.
        Assert.Equal(StreakRunOutcome.Neutral,
            FailureStreakPolicy.Classify(new LoaderRunResult
            {
                LoaderId = "X", Success = true, ErrorMessage = "Skipped — another instance already running"
            }));

        // A run that yielded part-way but reported success.
        Assert.Equal(StreakRunOutcome.Neutral,
            FailureStreakPolicy.Classify(new LoaderRunResult { LoaderId = "X", Success = true, WorkUnitsFailed = 1 }));
    }

    // -------------------------------------------------------------- window exhausted

    [Fact]
    public void WhenTheWindowHoldsNoSuccess_TheOldestFailureInItIsTheStreakStart()
    {
        var history = new[] { F(At(1)), F(At(0)) };   // no success anywhere in the read

        var d = Fail(At(2), history);

        Assert.Equal(FailureStreakAction.Send, d.Action);
        Assert.Equal(3, d.ConsecutiveFailures);
        Assert.Equal(At(0), d.FirstFailureStartCentral);
        Assert.False(d.StreakStartKnown);
    }

    [Fact]
    public void WhenTheWindowHoldsNoSuccess_AShortStreakIsStillSuppressed()
    {
        var d = Fail(At(1), new[] { Neutral(At(0)), F(At(-1)) });

        Assert.Equal(FailureStreakAction.Suppress, d.Action);
        Assert.Equal(2, d.ConsecutiveFailures);
    }

    [Fact]
    public void AnOutageLongerThanTheWindow_KeepsSendingRemindersEveryRepeat_AndAlertsOnce()
    {
        // 10 days of failures every 10 minutes after one success, each run seeing only the last
        // 7 days (the history read's window). Once the success leaves the window the streak
        // start is unknown; anchoring reminders on the window's oldest failure would then slide
        // with the window and reminders would stop for good.
        var success = new DateTime(2026, 12, 1, 0, 0, 0);
        var runs = new List<StreakHistoryRun> { S(success) };   // oldest first
        var emails = new List<(DateTime At, FailureStreakAction Action)>();

        for (var t = success.AddMinutes(10); t < success.AddDays(10); t = t.AddMinutes(10))
        {
            var windowStart = t.AddDays(-7);
            var history = runs.Where(r => r.StartCentral >= windowStart).Reverse().ToList();
            var d = Fail(t, history);
            if (d.Action is FailureStreakAction.Send or FailureStreakAction.SendReminder)
                emails.Add((t, d.Action));
            runs.Add(F(t));
        }

        Assert.Equal(1, emails.Count(e => e.Action == FailureStreakAction.Send));
        Assert.Equal(FailureStreakAction.Send, emails[0].Action);

        // Reminders keep coming after the success has left the window (day 8 onwards)...
        Assert.True(emails.Count(e => e.At >= success.AddDays(8)) >= 7);
        // ...never more than twice a repeat apart, and never bunched up.
        for (var i = 1; i < emails.Count; i++)
        {
            var gap = emails[i].At - emails[i - 1].At;
            Assert.InRange(gap, TimeSpan.FromHours(5), TimeSpan.FromHours(12));
        }
    }

    [Fact]
    public void ABrandNewLoaderFailingFromItsFirstRun_GetsItsFirstReminderNoSoonerThanOneRepeatAfterTheAlert()
    {
        // No success in the history at all. Alert at 11:50; the fixed reminder grid has a
        // boundary at 12:00, which must not produce a reminder ten minutes after the alert.
        var first = new DateTime(2026, 12, 21, 11, 30, 0);
        var runs = new List<StreakHistoryRun>();
        var emails = new List<(DateTime At, FailureStreakAction Action)>();

        for (var t = first; t < first.AddHours(13); t = t.AddMinutes(10))
        {
            var d = Fail(t, runs.AsEnumerable().Reverse().ToList());
            if (d.Action is FailureStreakAction.Send or FailureStreakAction.SendReminder)
                emails.Add((t, d.Action));
            runs.Add(F(t));
        }

        Assert.Equal((first.AddMinutes(20), FailureStreakAction.Send), emails[0]);
        Assert.Equal(FailureStreakAction.SendReminder, emails[1].Action);
        Assert.True(emails[1].At - emails[0].At >= TimeSpan.FromHours(6));
    }

    // -------------------------------------------------------------- footnotes

    [Fact]
    public void TheAlertFootnote_SaysWhyNowAndWhatComesNext()
    {
        var d = Fail(At(2), FailuresSince(1));

        var line = FailureStreakPolicy.Footnote(d, Rule, At(2));

        Assert.Equal(
            "Alerting after 3 consecutive failed runs (first at 13:10 Central). " +
            "While it keeps failing you get one reminder every 6 h, and a notice when it recovers.", line);
    }

    [Fact]
    public void TheAlertFootnote_ReflectsNoRemindersAndNoRecovery()
    {
        var rule = new FailureStreakRule(3, 0, false);
        var d = Fail(At(2), FailuresSince(1), rule);

        var line = FailureStreakPolicy.Footnote(d, rule, At(2));

        Assert.Contains("you get no reminders, and no notice when it recovers.", line);
    }

    [Fact]
    public void TheReminderFootnote_CountsTheStreak()
    {
        var d = Fail(At(38), FailuresSince(37));

        var line = FailureStreakPolicy.Footnote(d, Rule, At(38));

        Assert.StartsWith("Still failing: 39 consecutive failed runs since 13:10 Central.", line);
    }

    [Fact]
    public void AFootnoteNamesTheDate_WhenTheStreakBeganOnAnEarlierDay()
    {
        var d = Fail(At(74), FailuresSince(73));   // 01:30 on 12-22

        var line = FailureStreakPolicy.Footnote(d, Rule, At(74));

        Assert.Contains("since 2026-12-21 13:10 Central", line);
    }

    [Fact]
    public void ThereIsNoFootnote_ForSuppressOrRecovery()
    {
        Assert.Null(FailureStreakPolicy.Footnote(Fail(At(1), FailuresSince(0)), Rule, At(1)));
        Assert.Null(FailureStreakPolicy.Footnote(
            FailureStreakPolicy.Decide(StreakRunOutcome.Success, At(7), FailuresSince(6), Rule), Rule, At(7)));
    }
}
