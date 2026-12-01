namespace DataLoader.Core.Watchdog;

/// <summary>
/// <c>ADDPROC_FAILED</c>: turns the look-back's <c>core.AdditionalProcesses_Log</c> attempts
/// into one <see cref="AddProcFailure"/> per post-run step that failed. Pure, with no
/// database and no clock.
///
/// <para>The rule mirrors FAILED's "unless it later succeeded". A step is reported when it
/// has a failed or aborted attempt in the window. It is <see cref="AddProcFailure.Healed"/>
/// when an attempt that STARTED LATER succeeded. Only the newest failure counts: a step that
/// failed, recovered, then failed again is unresolved.</para>
///
/// <para>Steps are keyed by their <c>core.AdditionalProcesses.Id</c>, not by name. The same
/// proc registered for two loaders (<c>Mako.paragon.process_product_curves_loader</c> is
/// steps 11, 23 and 29) is three steps that fail and heal independently.</para>
/// </summary>
public static class WatchdogAddProcEvaluator
{
    public static IReadOnlyList<AddProcFailure> Evaluate(IEnumerable<AddProcAttempt> attempts) =>
        attempts
            .GroupBy(a => a.StepId)
            .Select(g =>
            {
                var failures = g.Where(a => a.Outcome != AddProcOutcome.Succeeded).ToList();
                if (failures.Count == 0) return null;

                // Ties on StartTime are ordered by outcome so the choice is deterministic.
                var lastFailure = failures.OrderBy(a => a.StartTimeCentral).ThenBy(a => a.Outcome).Last();
                var newest = g.OrderBy(a => a.StartTimeCentral).Last();
                DateTime? lastSuccess = g.Where(a => a.Outcome == AddProcOutcome.Succeeded)
                    .Select(a => (DateTime?)a.StartTimeCentral)
                    .Max();

                return new AddProcFailure(
                    g.Key,
                    newest.LoaderName,
                    newest.ProcessText,
                    failures.Count,
                    lastFailure.StartTimeCentral,
                    lastFailure.Outcome,
                    lastFailure.ErrorMessage,
                    lastFailure.RunId,
                    lastSuccess);
            })
            .Where(f => f is not null)
            .Select(f => f!)
            .OrderBy(f => f.LoaderName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.StepId)
            .ToList();
}
