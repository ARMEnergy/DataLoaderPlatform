namespace DataLoader.Core.Notifications;

/// <summary>
/// Per-loader notification options, bound from
/// <c>Platform:Notifications:Loaders:&lt;LoaderName&gt;</c>. Today it carries only the opt-in
/// failure-streak rule (<see cref="FailureStreakPolicy"/>), built for loaders that run every few
/// minutes: one e-mail per failed run would be up to 144 a day for a 10-minute loader.
///
/// <para>⚠ Opt-in and per loader. A loader with no entry, or with
/// <see cref="AlertAfterConsecutiveFailures"/> ≤ 0, keeps exactly today's behaviour (one e-mail
/// per failed run). A NEGATIVE value is a mistake, not a choice: it switches the rule off for that
/// loader with a warning in its log (<see cref="NotificationSettings.FailureStreakRuleFor"/>) and
/// never stops a loader. Turning the rule off means MORE e-mail, never less, so that is the safe
/// direction to fail in.</para>
/// </summary>
public sealed class LoaderNotificationSettings
{
    /// <summary>
    /// N: a failure e-mail is sent when the streak of consecutive failed runs reaches N (the N-th
    /// failure), not on failures 1..N-1. ≤ 0 (the default) = the rule is off for this loader.
    /// </summary>
    public int AlertAfterConsecutiveFailures { get; set; }

    /// <summary>
    /// While the streak continues past N, one reminder every this many hours, counted from the
    /// N-th failure of the streak. 0 (the default) = no reminders.
    /// </summary>
    public double RepeatAfterHours { get; set; }

    /// <summary>
    /// Send one recovery notice on the first clean success after a streak that reached N.
    /// Defaults to true.
    /// </summary>
    public bool NotifyRecovery { get; set; } = true;
}
