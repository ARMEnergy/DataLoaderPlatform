using System.Globalization;
using DataLoader.Core.Abstractions;

namespace DataLoader.Core.Notifications;

/// <summary>
/// One loader's validated failure-streak rule (see <see cref="LoaderNotificationSettings"/>).
/// Only <see cref="NotificationSettings.FailureStreakRuleFor"/> builds it, and only for a valid
/// entry with N ≥ 1, so <see cref="FailureStreakPolicy.Decide"/> never sees N ≤ 0 or a negative
/// repeat.
/// </summary>
public sealed record FailureStreakRule(int AlertAfterConsecutiveFailures, double RepeatAfterHours, bool NotifyRecovery);

/// <summary>How one run counts towards a failure streak.</summary>
public enum StreakRunOutcome
{
    /// <summary>Neither breaks nor extends a streak (an overlap skip, a run that yielded part-way).</summary>
    Neutral,

    /// <summary>Extends the streak.</summary>
    Failure,

    /// <summary>Ends the streak.</summary>
    Success
}

/// <summary>
/// One earlier run of the loader, as <c>core.LoaderRun_Summary</c> records it.
/// <paramref name="StartCentral"/> is US CENTRAL wall-clock time, as that table stores it.
/// </summary>
public readonly record struct StreakHistoryRun(DateTime StartCentral, bool? Success, bool? HasErrors);

/// <summary>What the failure-streak rule wants done with this run's e-mail.</summary>
public enum FailureStreakAction
{
    /// <summary>The rule has nothing to say; the report goes out (or not) exactly as today.</summary>
    None,

    /// <summary>The streak just reached N: send the failure e-mail, saying so.</summary>
    Send,

    /// <summary>A failure inside the streak that is not the N-th and not a reminder: send nothing.</summary>
    Suppress,

    /// <summary>The streak continues and this run is the first one past a reminder boundary.</summary>
    SendReminder,

    /// <summary>A clean success right after a streak that reached N.</summary>
    SendRecovery
}

/// <summary>
/// The rule's verdict plus the streak facts behind it.
/// <list type="bullet">
/// <item>For a failed run, <see cref="ConsecutiveFailures"/> INCLUDES the current run, and
/// <see cref="LastFailureStartCentral"/> is the current run's start.</item>
/// <item>For a successful run they describe the streak that ended just before it.</item>
/// <item><see cref="StreakStartKnown"/> is false when the history read held no success before the
/// streak, so the streak may be longer than the history shows.</item>
/// </list>
/// </summary>
public sealed record FailureStreakDecision(
    FailureStreakAction Action,
    int ConsecutiveFailures,
    DateTime? FirstFailureStartCentral,
    DateTime? LastFailureStartCentral,
    bool StreakStartKnown);

/// <summary>
/// The failure-streak rule as pure functions: no database, no clock, no logger. Everything about
/// when a 10-minute loader's failure e-mail goes out is decided here and unit-tested here.
///
/// <para><b>Classification.</b> A run is a FAILURE, a SUCCESS, or NEUTRAL (ignored: it neither
/// breaks nor extends a streak). See the two <see cref="Classify(LoaderRunResult)"/> overloads.</para>
///
/// <para><b>Streak.</b> Consecutive failures counted newest first, including the current run when
/// it failed, skipping neutrals, stopping at the first success.</para>
///
/// <para><b>Decision.</b>
/// <list type="bullet">
/// <item>Current run failed: send when the streak equals N. Past N, with
/// <c>RepeatAfterHours</c> R &gt; 0, send a reminder when this run is the first failure at or after
/// tN + k×R (k ≥ 1), where tN is the start of the N-th failure counted from the OLDEST of the
/// streak: floor((this − tN)/R) &gt; floor((previous failure − tN)/R). Otherwise suppress.</item>
/// <item>Current run succeeded: a recovery notice when the streak just before it reached N and
/// <c>NotifyRecovery</c> is on. Otherwise nothing.</item>
/// <item>Current run neutral: nothing.</item>
/// </list></para>
///
/// <para>⚠ <b>When the history holds no success before the streak</b> (the read is bounded to 7
/// days and 2,000 rows), the oldest failure in the history is taken as the streak start, as
/// specified. tN is then NOT used as the reminder anchor, because it would slide forward with the
/// window: after a week of failures every 10 minutes, this − tN would stay constant from one run
/// to the next and reminders would stop for good. Reminders then fall on a fixed grid of R-hour
/// boundaries in Central time (from <see cref="ReminderGridOrigin"/>; R = 6 gives 00:00, 06:00,
/// 12:00, 18:00) and never sooner than R after that tN, so a brand-new loader that fails from its
/// first run still gets its first reminder at least R after the alert.</para>
///
/// <para>⚠ Times are Central wall-clock, as <c>core.LoaderRun_Summary.StartTime</c> stores them.
/// The history is ORDERED by run id (see <see cref="SqlFailureStreakHistory"/>), so the repeated
/// hour on the fall-back day cannot reorder the streak; only the reminder arithmetic can be off by
/// that hour, once a year, which at worst moves one reminder by up to an hour.</para>
/// </summary>
public static class FailureStreakPolicy
{
    /// <summary>The origin of the fixed reminder grid used when the streak start is unknown.</summary>
    public static readonly DateTime ReminderGridOrigin = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    /// <summary>Upper clamp on <c>RepeatAfterHours</c> (100 years), so a typo cannot overflow.</summary>
    private const double MaxRepeatAfterHours = 24d * 366 * 100;

    /// <summary>
    /// The current run, from what the loader returned.
    /// <list type="bullet">
    /// <item>FAILURE: <c>!Success</c>.</item>
    /// <item>SUCCESS: <c>Success</c> with no failed unit and no error message.</item>
    /// <item>NEUTRAL: anything else. That is the overlap skip (<c>Success</c> with "Skipped —
    /// another instance already running") and a run that stopped part-way but still reported
    /// success (a yield, with an explanatory message or failed units).</item>
    /// </list>
    /// </summary>
    public static StreakRunOutcome Classify(LoaderRunResult result)
    {
        if (!result.Success) return StreakRunOutcome.Failure;
        return result.WorkUnitsFailed == 0 && string.IsNullOrEmpty(result.ErrorMessage)
            ? StreakRunOutcome.Success
            : StreakRunOutcome.Neutral;
    }

    /// <summary>
    /// An earlier run, from <c>core.LoaderRun_Summary</c>.
    /// <list type="bullet">
    /// <item>FAILURE: <c>Success = 0</c>, or <c>Success</c> NULL (a killed or crashed run that
    /// never closed its row).</item>
    /// <item>SUCCESS: <c>Success = 1 AND HasErrors = 0</c>.</item>
    /// <item>NEUTRAL: anything else, e.g. <c>Success = 1</c> with errors (a run that yielded
    /// part-way).</item>
    /// </list>
    /// </summary>
    public static StreakRunOutcome Classify(StreakHistoryRun run) => run.Success switch
    {
        null or false => StreakRunOutcome.Failure,
        true when run.HasErrors == false => StreakRunOutcome.Success,
        _ => StreakRunOutcome.Neutral
    };

    /// <summary>
    /// Decides what the rule wants for the current run. See the class remarks for the rules.
    /// </summary>
    /// <param name="current">The current run, classified by <see cref="Classify(LoaderRunResult)"/>.</param>
    /// <param name="currentStartCentral">The current run's start, Central wall-clock.</param>
    /// <param name="historyNewestFirst">Earlier runs of this loader, NEWEST FIRST, excluding the
    /// current run.</param>
    /// <param name="rule">The loader's rule (N ≥ 1).</param>
    public static FailureStreakDecision Decide(
        StreakRunOutcome current,
        DateTime currentStartCentral,
        IReadOnlyList<StreakHistoryRun> historyNewestFirst,
        FailureStreakRule rule)
    {
        ArgumentNullException.ThrowIfNull(historyNewestFirst);
        ArgumentNullException.ThrowIfNull(rule);
        var n = Math.Max(1, rule.AlertAfterConsecutiveFailures);

        // Earlier failures of the streak, newest first; startKnown once a success ends it.
        var prior = new List<DateTime>();
        var startKnown = false;
        foreach (var run in historyNewestFirst)
        {
            var outcome = Classify(run);
            if (outcome == StreakRunOutcome.Success) { startKnown = true; break; }
            if (outcome == StreakRunOutcome.Failure) prior.Add(run.StartCentral);
        }

        switch (current)
        {
            case StreakRunOutcome.Success:
            {
                var facts = prior.Count == 0
                    ? new FailureStreakDecision(FailureStreakAction.None, 0, null, null, startKnown)
                    : new FailureStreakDecision(FailureStreakAction.None, prior.Count, prior[^1], prior[0], startKnown);
                return rule.NotifyRecovery && prior.Count >= n
                    ? facts with { Action = FailureStreakAction.SendRecovery }
                    : facts;
            }

            case StreakRunOutcome.Failure:
            {
                // Oldest first, ending with the current run.
                var streak = new List<DateTime>(prior.Count + 1);
                for (var i = prior.Count - 1; i >= 0; i--) streak.Add(prior[i]);
                streak.Add(currentStartCentral);

                var facts = new FailureStreakDecision(
                    FailureStreakAction.Suppress, streak.Count, streak[0], currentStartCentral, startKnown);

                if (streak.Count < n) return facts;
                if (streak.Count == n) return facts with { Action = FailureStreakAction.Send };
                if (rule.RepeatAfterHours <= 0) return facts;

                // Clamped both ways: TimeSpan.FromHours throws on a huge value, and a sub-tick
                // period would divide by zero below. 100 years is "never" for a reminder.
                var period = TimeSpan.FromTicks(Math.Max(1L,
                    TimeSpan.FromHours(Math.Min(rule.RepeatAfterHours, MaxRepeatAfterHours)).Ticks));
                var tN = streak[n - 1];
                var previous = streak[^2];
                var anchor = startKnown ? tN : ReminderGridOrigin;

                var crossed = PeriodIndex(currentStartCentral - anchor, period) > PeriodIndex(previous - anchor, period);
                var farEnough = currentStartCentral - tN >= period;
                return crossed && farEnough ? facts with { Action = FailureStreakAction.SendReminder } : facts;
            }

            default:
                return new FailureStreakDecision(FailureStreakAction.None, 0, null, null, startKnown);
        }
    }

    /// <summary>floor(<paramref name="elapsed"/> / <paramref name="period"/>), correct for negatives.</summary>
    private static long PeriodIndex(TimeSpan elapsed, TimeSpan period)
    {
        var q = Math.DivRem(elapsed.Ticks, period.Ticks, out var r);
        return r < 0 ? q - 1 : q;
    }

    /// <summary>
    /// The one line the failure e-mail carries (<see cref="RunFailureReport.Footnote"/>) so its
    /// reader knows why this e-mail came now and what comes next. Null for any action other than
    /// <see cref="FailureStreakAction.Send"/> and <see cref="FailureStreakAction.SendReminder"/>.
    /// </summary>
    public static string? Footnote(FailureStreakDecision decision, FailureStreakRule rule, DateTime currentStartCentral)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(rule);
        var first = decision.FirstFailureStartCentral is { } f ? When(f, currentStartCentral) : "?";
        var hours = rule.RepeatAfterHours.ToString("0.##", CultureInfo.InvariantCulture);

        switch (decision.Action)
        {
            case FailureStreakAction.Send:
            {
                var reminders = rule.RepeatAfterHours > 0
                    ? $"one reminder every {hours} h"
                    : "no reminders";
                var recovery = rule.NotifyRecovery
                    ? "a notice when it recovers"
                    : "no notice when it recovers";
                return $"Alerting after {decision.ConsecutiveFailures} consecutive failed runs (first at {first} Central). " +
                       $"While it keeps failing you get {reminders}, and {recovery}.";
            }

            case FailureStreakAction.SendReminder:
                return decision.StreakStartKnown
                    ? $"Still failing: {decision.ConsecutiveFailures} consecutive failed runs since {first} Central. " +
                      $"Reminders every {hours} h while it keeps failing."
                    : $"Still failing: at least {decision.ConsecutiveFailures} consecutive failed runs, since before {first} Central " +
                      $"(the oldest run in the 7-day history read). Reminders every {hours} h while it keeps failing.";

            default:
                return null;
        }
    }

    /// <summary>HH:mm on the current run's Central date, otherwise yyyy-MM-dd HH:mm.</summary>
    private static string When(DateTime value, DateTime currentStartCentral) =>
        value.Date == currentStartCentral.Date
            ? value.ToString("HH:mm", CultureInfo.InvariantCulture)
            : value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
