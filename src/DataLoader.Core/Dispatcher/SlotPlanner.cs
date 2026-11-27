using Cronos;

namespace DataLoader.Core.Dispatcher;

/// <summary>
/// Pure: which cron slots to record this pass (spec B §4.2 step 2, A.2, A.7). No I/O, no clock.
/// </summary>
public static class SlotPlanner
{
    /// <summary>Only the latest slot and a fold count matter, so enumeration never goes further back.</summary>
    internal static readonly TimeSpan MaxLookback = TimeSpan.FromDays(7);

    internal const string MissedDetail = "missed, outside the grace window";

    /// <summary>A slot within OnTimeToleranceMinutes is always Scheduled, even when CatchUpMinutes is smaller.</summary>
    public static PlanResult Plan(
        IReadOnlyList<LoaderScheduleRow> schedules,
        IReadOnlyList<CronLine> cronLines,
        DateTimeOffset now,
        int onTimeToleranceMinutes)
    {
        var decisions = new List<SlotDecision>();
        var errors = new List<string>();
        var linesByLoader = cronLines.ToLookup(c => c.LoaderId);

        foreach (var s in schedules)
        {
            if (s.Source != ScheduleSource.Dispatcher) continue;

            try
            {
                var expressions = new List<CronExpression>();
                foreach (var line in linesByLoader[s.LoaderId])
                {
                    var parsed = TryParse(line.Expression);
                    if (parsed is null)
                        errors.Add($"{s.LoaderName}: invalid cron line '{line.Expression}' (LoaderScheduleCronId {line.LoaderScheduleCronId}) skipped");
                    else
                        expressions.Add(parsed);
                }

                if (expressions.Count == 0)
                {
                    errors.Add($"{s.LoaderName}: is on the Dispatcher source but has no valid cron line, so it never runs");
                    continue;
                }

                var since = s.LastDueAt is { } last && last > s.ScheduleSourceChangedAt ? last : s.ScheduleSourceChangedAt;
                if (since > now.AddMinutes(1))
                {
                    errors.Add($"{s.LoaderName}: its last slot or source change ({since:yyyy-MM-dd HH:mm:ss zzz}) is in the future; no slots until then");
                    continue;
                }

                var floor = now - MaxLookback;
                var floored = since < floor;
                var from = floored ? floor : since;
                if (from >= now) continue;

                var slots = expressions
                    .SelectMany(e => e.GetOccurrences(from, now, CentralTime.Zone, fromInclusive: false, toInclusive: true))
                    .Select(CentralTime.ToCentral)
                    .Distinct()
                    .OrderBy(o => o)
                    .ToList();
                if (slots.Count == 0) continue;

                var latest = slots[^1];
                var folded = slots.Count - 1;
                var age = now - latest;
                var foldNote = folded <= 0 ? null
                    : floored ? $"at least {folded} earlier slot(s) folded into this one (enumeration capped at 7 days)"
                    : $"{folded} earlier slot(s) folded into this one";

                if (age <= TimeSpan.FromMinutes(onTimeToleranceMinutes))
                    decisions.Add(new SlotDecision(s.LoaderId, s.LoaderName, latest, RunRequestType.Scheduled, false, foldNote));
                else if (age <= TimeSpan.FromMinutes(s.CatchUpMinutes))
                    decisions.Add(new SlotDecision(s.LoaderId, s.LoaderName, latest, RunRequestType.CatchUp, false, foldNote));
                else
                    decisions.Add(new SlotDecision(s.LoaderId, s.LoaderName, latest, RunRequestType.CatchUp, true,
                        foldNote is null ? MissedDetail : $"{MissedDetail}; {foldNote}"));
            }
            catch (Exception ex)
            {
                errors.Add($"{s.LoaderName}: could not plan: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return new PlanResult(decisions, errors);
    }

    private static CronExpression? TryParse(string expression)
    {
        try
        {
            return CronExpression.Parse(expression, CronFormat.Standard);
        }
        catch (CronFormatException)
        {
            return null;
        }
    }
}
