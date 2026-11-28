using System.Globalization;

namespace DataLoader.Core.Watchdog;

/// <summary>
/// Turns one <see cref="DispatcherSnapshot"/> into the <c>DISPATCHER_SILENT</c> finding (if any) and the
/// dispatch events to report. Pure: every age is measured against <see cref="DispatcherSnapshot.DbNow"/>.
/// </summary>
public static class WatchdogDispatcherEvaluator
{
    public static WatchdogDispatcherResult Evaluate(DispatcherSnapshot snapshot, WatchdogDispatcherSettings settings)
    {
        if (!snapshot.HasPasses)
            return new WatchdogDispatcherResult(null, Array.Empty<DispatchEvent>(), Array.Empty<DispatchEvent>());

        // Exactly one of RequestId / PassId identifies an event (it becomes the finding key). The runner catches
        // this and degrades the dispatcher signals rather than losing the whole pass's persistence.
        foreach (var e in snapshot.Events)
            if ((e.RequestId is null) == (e.PassId is null))
                throw new InvalidOperationException(
                    $"Dispatch event {e.Kind} must carry exactly one of RequestId and PassId " +
                    $"(RequestId={e.RequestId?.ToString() ?? "null"}, PassId={e.PassId?.ToString() ?? "null"}).");

        var silentAfter = settings.EffectiveSilentAfterMinutes;
        var queuedTooLong = settings.EffectiveQueuedTooLongMinutes;
        var reasons = new List<string>();

        if (snapshot.LastCompletedPassAt is not { } lastDone)
        {
            // The very first pass may still be running: only report once it has been going past the threshold.
            if (snapshot.LastPassStartedAt is { } started)
            {
                if (Minutes(snapshot.DbNow - started) > silentAfter)
                    reasons.Add($"no dispatcher pass has ever completed (last pass started {Central(started)})");
            }
            else
                reasons.Add("no dispatcher pass has ever completed");
        }
        else if (Minutes(snapshot.DbNow - lastDone) > silentAfter)
        {
            reasons.Add($"no dispatcher pass has completed for {Minutes(snapshot.DbNow - lastDone)} min " +
                        $"(last completed {Central(lastDone)}; threshold {silentAfter} min)");
        }

        if (snapshot.OldestQueued is { } q && Minutes(snapshot.DbNow - q.RequestedAt) > queuedTooLong)
        {
            reasons.Add($"request {q.RequestId} ({q.LoaderName}, {q.RequestType}) has been queued for " +
                        $"{Minutes(snapshot.DbNow - q.RequestedAt)} min; {q.QueuedCount} request(s) queued " +
                        $"(threshold {queuedTooLong} min)");
        }

        var silence = reasons.Count == 0
            ? null
            : new DispatcherSilence(
                "Dispatcher: " + string.Join("; ", reasons),
                snapshot.DbNow, snapshot.LastCompletedPassAt, snapshot.LastPassStartedAt, snapshot.OldestQueued,
                silentAfter, queuedTooLong);

        var ordered = snapshot.Events
            .OrderBy(e => e.At)
            .ThenBy(e => e.RequestId ?? 0)
            .ThenBy(e => e.PassId ?? 0)
            .ToList();

        return new WatchdogDispatcherResult(
            silence,
            ordered.Where(e => !e.Healed).ToList(),
            ordered.Where(e => e.Healed).ToList());
    }

    /// <summary><c>2026-11-27 09:44 Central</c> — the instant converted to the Central wall clock.</summary>
    internal static string Central(DateTimeOffset value) =>
        DataLoader.Core.Dispatcher.CentralTime.ToCentral(value).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " Central";

    private static int Minutes(TimeSpan span) => (int)Math.Floor(span.TotalMinutes);
}
