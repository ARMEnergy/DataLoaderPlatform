using DataLoader.Core.Dispatcher;
using Microsoft.Extensions.Logging;

namespace DataLoader.Core.Notifications;

/// <summary>
/// Applies the opt-in, per-loader failure-streak rule (<see cref="FailureStreakPolicy"/>) to the
/// report <c>PlatformHost</c> built, and returns what should be handed to the notifier.
///
/// <para>It applies only when the run's results hold exactly ONE loader and that loader has a rule
/// (<c>Platform:Notifications:Loaders:&lt;Name&gt;</c>). Production always runs one loader per
/// invocation. Every other case returns the report unchanged, so no other loader changes
/// behaviour.</para>
///
/// <para>The outcomes:
/// <list type="bullet">
/// <item>The streak reaches N, or crosses a reminder boundary: the report, with a one-line
/// <see cref="RunFailureReport.Footnote"/> saying so.</item>
/// <item>A suppressed failure: nothing. The exception is a report that has OTHER news
/// (<see cref="RunFailureReport.StaleRowsClosed"/>, <see cref="RunFailureReport.PostRunFailures"/>,
/// <see cref="RunFailureReport.Exception"/>), which is sent exactly as today.</item>
/// <item>A clean success after a streak that reached N: the report (as today) plus a
/// <see cref="FailureStreakRecoveryNotice"/>.</item>
/// </list></para>
///
/// <para>⚠ FAIL OPEN. If the history read fails or exceeds <see cref="HistoryReadTimeout"/>, or
/// anything here throws, the report goes out exactly as today, with a warning in the log. A gate
/// that cannot decide must never be the reason nobody heard about a failure. This method never
/// throws.</para>
/// </summary>
public sealed class FailureStreakGate
{
    private readonly NotificationSettings _settings;
    private readonly IFailureStreakHistory _history;
    private readonly ILogger<FailureStreakGate> _logger;
    private readonly TimeProvider _time;

    /// <summary>
    /// Bound on the history read, connection retries included. It runs after the loader has
    /// finished, and a 10-minute loader's dispatcher kill must not catch it waiting on a slow
    /// database. On expiry the report is sent as today.
    /// </summary>
    internal TimeSpan HistoryReadTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public FailureStreakGate(
        NotificationSettings settings,
        IFailureStreakHistory history,
        ILogger<FailureStreakGate> logger,
        TimeProvider? time = null)
    {
        _settings = settings;
        _history = history;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// The payloads to hand to the notifier, in order. Empty only for a suppressed failure.
    /// Never throws.
    /// </summary>
    public async Task<IReadOnlyList<INotificationPayload>> ApplyAsync(
        RunFailureReport report, CancellationToken cancellationToken)
    {
        try
        {
            return await ApplyCoreAsync(report, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SafeLog(() => _logger.LogWarning(ex,
                "The failure-streak rule failed; sending this run's report exactly as without the rule"));
            return new INotificationPayload[] { report };
        }
    }

    private async Task<IReadOnlyList<INotificationPayload>> ApplyCoreAsync(
        RunFailureReport report, CancellationToken cancellationToken)
    {
        var unchanged = new INotificationPayload[] { report };
        if (report.Results.Count != 1) return unchanged;

        var result = report.Results[0];
        var rule = _settings.FailureStreakRuleFor(result.LoaderId, out var warning);
        if (warning is not null)
            SafeLog(() => _logger.LogWarning("{Warning}", warning));
        if (rule is null) return unchanged;

        var current = FailureStreakPolicy.Classify(result);
        if (current == StreakRunOutcome.Neutral) return unchanged;
        // A success only matters for a recovery notice; spare the read when there can be none.
        if (current == StreakRunOutcome.Success && !rule.NotifyRecovery) return unchanged;

        var startCentral = CentralTime.ToCentral(
            new DateTimeOffset(DateTime.SpecifyKind(report.StartedAtUtc, DateTimeKind.Utc))).DateTime;

        IReadOnlyList<StreakHistoryRun> history;
        try
        {
            using var timeout = new CancellationTokenSource(HistoryReadTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            history = await _history.GetRecentRunsAsync(
                result.LoaderId, report.RunId, CentralTime.Now(_time).DateTime, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SafeLog(() => _logger.LogWarning(ex,
                current == StreakRunOutcome.Failure
                    ? "[{Loader}] could not read run history for the failure-streak rule; sending this failure e-mail " +
                      "as if the rule were off (fail open)"
                    : "[{Loader}] could not read run history for the failure-streak rule; no recovery notice this run",
                result.LoaderId));
            return unchanged;
        }

        var decision = FailureStreakPolicy.Decide(current, startCentral, history, rule);
        switch (decision.Action)
        {
            case FailureStreakAction.Send:
            case FailureStreakAction.SendReminder:
            {
                var footnote = FailureStreakPolicy.Footnote(decision, rule, startCentral);
                SafeLog(() => _logger.LogInformation(
                    "[{Loader}] failure-streak rule: {Action} after {Streak} consecutive failed run(s) (alert at {N})",
                    result.LoaderId, decision.Action, decision.ConsecutiveFailures, rule.AlertAfterConsecutiveFailures));
                return new INotificationPayload[] { report.WithFootnote(footnote) };
            }

            case FailureStreakAction.Suppress:
                if (HasOtherNews(report))
                {
                    SafeLog(() => _logger.LogInformation(
                        "[{Loader}] failure-streak rule would suppress this e-mail ({Streak} consecutive failed run(s), " +
                        "alert at {N}), but the report has other news, so it is sent as today",
                        result.LoaderId, decision.ConsecutiveFailures, rule.AlertAfterConsecutiveFailures));
                    return unchanged;
                }
                SafeLog(() => _logger.LogInformation(
                    "[{Loader}] failure e-mail suppressed by the failure-streak rule: {Streak} consecutive failed run(s), " +
                    "alert at {N}, RepeatAfterHours {Hours} (see Platform:Notifications:Loaders)",
                    result.LoaderId, decision.ConsecutiveFailures, rule.AlertAfterConsecutiveFailures,
                    rule.RepeatAfterHours));
                return Array.Empty<INotificationPayload>();

            case FailureStreakAction.SendRecovery:
                SafeLog(() => _logger.LogInformation(
                    "[{Loader}] recovered after {Streak} consecutive failed run(s); sending a recovery notice",
                    result.LoaderId, decision.ConsecutiveFailures));
                return new INotificationPayload[]
                {
                    report,
                    new FailureStreakRecoveryNotice
                    {
                        HostName = report.HostName,
                        LoaderId = result.LoaderId,
                        RunId = report.RunId,
                        RecoveredRunStartCentral = startCentral,
                        FailedRuns = decision.ConsecutiveFailures,
                        FirstFailedRunStartCentral = decision.FirstFailureStartCentral ?? startCentral,
                        LastFailedRunStartCentral = decision.LastFailureStartCentral ?? startCentral,
                        StreakStartKnown = decision.StreakStartKnown,
                        AlertAfterConsecutiveFailures = rule.AlertAfterConsecutiveFailures
                    }
                };

            default:
                return unchanged;
        }
    }

    /// <summary>What today's report would be sent for even if this loader had not failed.</summary>
    private static bool HasOtherNews(RunFailureReport report) =>
        report.StaleRowsClosed > 0 || report.PostRunFailures.Count > 0 || report.Exception is not null;

    /// <summary>A logging provider that throws must not break the never-throw guarantee.</summary>
    private static void SafeLog(Action log)
    {
        try { log(); }
        catch { /* the logger is the thing that failed; nothing useful is left to do */ }
    }
}
