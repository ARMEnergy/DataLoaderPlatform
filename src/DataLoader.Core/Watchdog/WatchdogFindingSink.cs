using DataLoader.Core.Notifications;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.Core.Watchdog;

/// <summary>
/// Builds the closing hints for one pass, then records it through
/// <see cref="IWatchdogFindingStore"/>.
///
/// <para>Hints carry the facts the proc cannot see: whether a loader was disabled or
/// removed from config (OVERDUE / MISCONFIGURED), and whether a FAILED run that left the
/// look-back window self-healed. The FAILED decision runs the SAME
/// <see cref="WatchdogFailureResolver"/> the email uses, without the window, so the
/// resolution algorithm is never duplicated in T-SQL.</para>
///
/// <para>⚠ If that resolution cannot run, FAILED is treated as DEGRADED for this pass
/// (a <c>DEGRADED|FAILURE_RESOLUTION</c> finding, FAILED moved out of the checked
/// set) so no FAILED finding closes on a guess. The proc would otherwise default to
/// AgedOutUnresolved, which is safe, but would still be a closure nobody confirmed.</para>
///
/// <para><c>DATA_VOLUME</c> hints come from <see cref="WatchdogFindingMapper.BuildVolumeHints"/>
/// using the outcome the runner attached as <see cref="WatchdogPassRecord.Volume"/>. The one
/// volume decision made HERE is design §A4 (master switch off with findings still open),
/// because only the sink reads the open view.</para>
///
/// <para>DISPATCH_FAILED is resolved the same way through IDispatcherWatchRepository.ResolveAsync
/// (DEGRADED|DISPATCH_RESOLUTION on failure); with Platform:Dispatcher:Enabled = false the sink closes
/// any dispatcher finding still open.</para>
///
/// <para>LoadedLater (2026-12-16): FAILED findings already closed <c>AgedOutUnresolved</c> within
/// <see cref="WatchdogSettings.RecheckAgedOutFailedDays"/> are run through the same resolver again;
/// each whose every failed unit has succeeded since gets a <c>LoadedLater</c> hint, and the proc
/// re-closes it. Unlike the resolutions above this one never degrades anything: if it cannot run,
/// those rows simply stay AgedOutUnresolved, which already says "not fixed".</para>
///
/// <para><see cref="WatchdogLoaderSettings.ReportFailedRuns"/> = false is applied by the runner
/// before the pass reaches here, so <see cref="WatchdogPassRecord.Findings"/> carries no FAILED
/// row for such a loader. Nothing in this sink adds one: both FAILED resolutions above produce
/// closing HINTS for findings that already exist, never findings, and the proc inserts FAILED
/// rows only from the findings TVP. An already-open FAILED finding of such a loader therefore
/// closes through the ordinary rules.</para>
/// </summary>
public sealed class WatchdogFindingSink : IWatchdogFindingSink
{
    private readonly IWatchdogFindingStore _store;
    private readonly IWatchdogRepository _repository;
    private readonly WatchdogSettings _settings;
    private readonly ILogger<WatchdogFindingSink> _logger;
    private readonly IDispatcherWatchRepository? _dispatcherRepository;

    public WatchdogFindingSink(
        IWatchdogFindingStore store,
        IWatchdogRepository repository,
        IOptions<WatchdogSettings> settings,
        ILogger<WatchdogFindingSink> logger)
        : this(store, repository, settings, null, logger)
    {
    }

    /// <summary>The one DI uses. A null <paramref name="dispatcherRepository"/> hints every closing DISPATCH_FAILED AgedOutUnresolved.</summary>
    public WatchdogFindingSink(
        IWatchdogFindingStore store,
        IWatchdogRepository repository,
        IOptions<WatchdogSettings> settings,
        IDispatcherWatchRepository? dispatcherRepository,
        ILogger<WatchdogFindingSink> logger)
    {
        _store = store;
        _repository = repository;
        _settings = settings.Value;
        _dispatcherRepository = dispatcherRepository;
        _logger = logger;
    }

    private const string ExhaustedReason = "timed out: the shared resolution budget was used up";

    /// <summary>Half the pass budget, shared by every resolution in the pass, so slow reads leave time to record the pass.</summary>
    private TimeSpan ResolutionBudget =>
        TimeSpan.FromSeconds(Math.Max(1, _settings.PersistTimeoutSeconds / 2.0));

    public async Task<WatchdogPersistResult> RecordPassAsync(WatchdogPassRecord pass, CancellationToken cancellationToken)
    {
        var sinkStarted = System.Diagnostics.Stopwatch.GetTimestamp(); // the runner's PersistTimeoutSeconds clock starts about here
        long? deadlineTimestamp = null; // shared resolution deadline (Stopwatch ticks), set by the first resolution
        var findings = pass.Findings.ToList();
        var signalsChecked = pass.SignalsChecked.ToList();
        var signalsDegraded = pass.SignalsDegraded.ToList();
        var status = pass.Status;
        IReadOnlyList<WatchdogResolutionHint> hints = Array.Empty<WatchdogResolutionHint>();

        // Nothing checked (a Failed pass) means nothing can close, so there is nothing to
        // hint about — and the database the view lives in is probably the thing that is down.
        if (signalsChecked.Count > 0)
        {
            var open = await _store.ReadOpenFindingsAsync(cancellationToken).ConfigureAwait(false);

            // The dispatcher was switched off (Platform:Dispatcher:Enabled = false) while some of its findings
            // are still open: declare both signals checked so they close (SILENT → NotDetected, DISPATCH_FAILED →
            // the hints below). Not when it simply has not run yet: that never leaves anything open.
            if (pass.DispatcherSwitchedOff &&
                !WatchdogSignals.Dispatcher.Any(s => signalsChecked.Contains(s) || signalsDegraded.Contains(s)) &&
                open.Any(o => WatchdogSignals.Dispatcher.Contains(o.Signal)))
                signalsChecked.AddRange(WatchdogSignals.Dispatcher);

            DispatchResolution? dispatchResolution = null;
            if (signalsChecked.Contains(WatchdogSignals.DispatchFailed) && _dispatcherRepository is not null)
            {
                var (requestIds, passIds, errorHashes) = WatchdogFindingMapper.DispatchFailedToResolve(open, findings);
                // A closing passerror: finding needs one extra read: was any pass clean inside the report window?
                int? cleanPassWindowHours = errorHashes.Count > 0 ? _settings.Dispatcher.EffectiveReportWindowHours : null;
                if (requestIds.Count + passIds.Count + errorHashes.Count > 0)
                {
                    // Shares ONE deadline with the FAILED resolution: a slow read must degrade DISPATCH_FAILED, not lose the pass.
                    var budget = RemainingBudget();
                    if (budget is null)
                    {
                        AddDegraded(WatchdogDegradedCodes.DispatchResolution, "dispatch resolution", ExhaustedReason);
                        Degrade(WatchdogSignals.DispatchFailed);
                    }
                    else
                    {
                        using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        resolveCts.CancelAfter(budget.Value);
                        try
                        {
                            dispatchResolution = await _dispatcherRepository
                                .ResolveAsync(requestIds, passIds, cleanPassWindowHours, resolveCts.Token)
                                .WaitAsync(budget.Value, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogWarning(ex,
                                "Watchdog could not resolve {Count} open DISPATCH_FAILED finding(s); DISPATCH_FAILED is " +
                                "treated as degraded for this pass and none will be closed", requestIds.Count + passIds.Count + errorHashes.Count);

                            var reason = ex is TimeoutException or OperationCanceledException
                                ? $"timed out after {budget.Value.TotalSeconds:F0}s"
                                : $"{ex.GetType().Name}: {ErrorTextRedactor.Clean(ex.Message, WatchdogFindingMapper.MaxReasonChars)}";
                            AddDegraded(WatchdogDegradedCodes.DispatchResolution, "dispatch resolution", reason);
                            Degrade(WatchdogSignals.DispatchFailed);
                        }
                    }
                }
            }
            else
            {
                // DISPATCH_FAILED was not resolved this pass (degraded, or the dispatcher not checked at all), so
                // DISPATCH_RESOLUTION had no chance to succeed: keep it open while a DISPATCH_FAILED finding is open
                // (that guard stops it being carried forever).
                var dispatchFailedDegraded = signalsDegraded.Contains(WatchdogSignals.DispatchFailed);
                if (!signalsChecked.Contains(WatchdogSignals.DispatchFailed) &&
                    (dispatchFailedDegraded || open.Any(o => o.Signal == WatchdogSignals.DispatchFailed)) &&
                    !pass.DispatcherSwitchedOff)
                    CarryDegraded(open, findings, WatchdogDegradedCodes.DispatchResolution, "dispatch resolution",
                        dispatchFailedDegraded
                            ? "not re-attempted: DISPATCH_FAILED could not be checked this pass"
                            : "not re-attempted: the dispatcher could not be checked this pass");

                // Neither dispatcher signal checked nor degraded while enabled (no passes yet / tables invisible) and
                // something dispatcher-related is open: the DEGRADED code must not close "fixed" by not trying.
                if (!pass.DispatcherSwitchedOff &&
                    !WatchdogSignals.Dispatcher.Any(s => signalsChecked.Contains(s) || signalsDegraded.Contains(s)) &&
                    open.Any(o => o.Signal is WatchdogSignals.DispatcherSilent or WatchdogSignals.DispatchFailed))
                {
                    const string carried = "not re-attempted: the dispatcher could not be checked this pass";
                    CarryDegraded(open, findings, WatchdogDegradedCodes.DispatcherQuery, "dispatcher query", carried);
                    CarryDegraded(open, findings, WatchdogDegradedCodes.DispatchResolution, "dispatch resolution", carried);
                }
            }

            RecentFailuresResult? resolution = null;
            if (signalsChecked.Contains(WatchdogSignals.Failed))
            {
                var runIds = WatchdogFindingMapper.FailedRunIdsToResolve(open, findings);
                if (runIds.Count > 0)
                {
                    // ⚠ Time-boxed by the SHARED resolution deadline, shorter than the whole pass's:
                    // this read has no time window and can be slow, and if it ran into the pass budget
                    // the cancellation would lose the ENTIRE pass (no heartbeat row) instead of
                    // degrading just FAILED.
                    var budget = RemainingBudget();
                    if (budget is null)
                    {
                        AddDegraded(WatchdogDegradedCodes.FailureResolution, "failure resolution", ExhaustedReason);
                        Degrade(WatchdogSignals.Failed);
                    }
                    else
                    {
                        using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        resolveCts.CancelAfter(budget.Value);
                        try
                        {
                            resolution = await _repository
                                .ResolveFailuresByRunIdAsync(runIds, resolveCts.Token)
                                .WaitAsync(budget.Value, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogWarning(ex,
                                "Watchdog could not resolve {Count} open FAILED finding(s); FAILED is treated as " +
                                "degraded for this pass and nothing FAILED will be closed", runIds.Count);

                            var reason = ex is TimeoutException or OperationCanceledException
                                ? $"timed out after {budget.Value.TotalSeconds:F0}s"
                                : $"{ex.GetType().Name}: {ErrorTextRedactor.Clean(ex.Message, WatchdogFindingMapper.MaxReasonChars)}";
                            AddDegraded(WatchdogDegradedCodes.FailureResolution, "failure resolution", reason);
                            Degrade(WatchdogSignals.Failed);
                        }
                    }
                }
            }
            else
            {
                // FAILED could not be checked at all this pass, so FAILURE_RESOLUTION did not
                // get a chance to succeed either. Its absence would otherwise read as "the
                // check ran" (DEGRADED is checked) and close it NotDetected — silence
                // mistaken for health. Carry it forward until a resolution actually runs.
                const string key = WatchdogSignals.Degraded + "|" + WatchdogDegradedCodes.FailureResolution;
                if (open.Any(o => string.Equals(o.FindingKey, key, StringComparison.OrdinalIgnoreCase)) &&
                    !findings.Any(f => string.Equals(f.FindingKey, key, StringComparison.OrdinalIgnoreCase)))
                {
                    const string carried = "not re-attempted: FAILED could not be checked this pass";
                    findings.Add(WatchdogFindingMapper.DegradedRow(new DegradedCheck(
                        WatchdogDegradedCodes.FailureResolution, $"failure resolution ({carried})", carried)));
                }
            }

            // Same idea for DEGRADED|VOLUME_QUERY: on a pass where the volume reads never ran
            // (invalid section, empty Loaders section) the code is simply absent, which would
            // close it NotDetected while DEGRADED is checked — "fixed" by not trying. Carry it
            // forward until a pass actually reads successfully (pass.Volume set) or fails
            // again (the runner adds a fresh one). The one exception is the master switch
            // turned OFF: nobody is asking for this check any more, so let it close.
            if (pass.Volume is null &&
                _settings.DataVolume is { Enabled: true } &&
                !signalsDegraded.Contains(WatchdogSignals.DataVolume))
            {
                const string key = WatchdogSignals.Degraded + "|" + WatchdogDegradedCodes.VolumeQuery;
                if (open.Any(o => string.Equals(o.FindingKey, key, StringComparison.OrdinalIgnoreCase)) &&
                    !findings.Any(f => string.Equals(f.FindingKey, key, StringComparison.OrdinalIgnoreCase)))
                {
                    const string carried = "not re-attempted: the row-volume check did not run this pass";
                    findings.Add(WatchdogFindingMapper.DegradedRow(new DegradedCheck(
                        WatchdogDegradedCodes.VolumeQuery, $"row volume ({carried})", carried)));
                }
            }

            // LoadedLater (2026-12-16): ask again, for FAILED findings ALREADY closed AgedOutUnresolved,
            // whether every failed unit has loaded since. Last of the resolutions, on what is left of the
            // shared budget. It never degrades anything: a re-check that cannot run leaves those rows
            // AgedOutUnresolved ("not fixed"), which is the conservative state, and FAILED itself was
            // already decided above.
            IReadOnlyList<WatchdogResolutionHint> loadedLaterHints = Array.Empty<WatchdogResolutionHint>();
            if (signalsChecked.Contains(WatchdogSignals.Failed) && _settings.EffectiveRecheckAgedOutFailedDays > 0)
                loadedLaterHints = await RecheckAgedOutFailedAsync(findings).ConfigureAwait(false);

            hints = WatchdogFindingMapper.BuildHints(open, findings, _settings, resolution);
            if (signalsChecked.Contains(WatchdogSignals.DispatchFailed))
                hints = hints.Concat(WatchdogFindingMapper.BuildDispatchHints(open, findings, dispatchResolution)).ToList();

            // DATA_VOLUME (design §A3/§A4). The runner put it in SignalsChecked only if the
            // check ran and its reads succeeded, and attached the outcome as pass.Volume.
            var masterSwitchOff = MasterSwitchOffWithLeftovers(open, signalsChecked);
            if (masterSwitchOff)
                signalsChecked.Add(WatchdogSignals.DataVolume);

            if (signalsChecked.Contains(WatchdogSignals.DataVolume))
            {
                var volumeHints = WatchdogFindingMapper.BuildVolumeHints(
                    open, findings, _settings, pass.Volume, masterSwitchOff);
                if (volumeHints.Count > 0)
                    hints = hints.Concat(volumeHints).ToList();
            }

            // LAST: the hints table keeps the first hint per key, so a hint for an OPEN finding
            // always wins over this one (the two cannot share a key in practice anyway).
            if (loadedLaterHints.Count > 0)
                hints = hints.Concat(loadedLaterHints).ToList();
        }

        // §A4: the master switch is off but findings it opened are still open. Close them as
        // LoaderDisabled by declaring DATA_VOLUME checked for this pass. When none are open
        // this is false and the pass is byte-for-byte what it was before the signal existed.
        //
        // ⚠ Not when the Loaders section is empty: that is the same binding failure
        // NO_LOADERS_CONFIGURED reports, and a section that failed to bind leaves
        // DataVolume.Enabled at its default (false) too — so "switched off" cannot be told
        // apart from "config did not load", and nothing closes on a guess.
        bool MasterSwitchOffWithLeftovers(IReadOnlyList<OpenWatchdogFinding> open, List<string> checkedSoFar) =>
            _settings.DataVolume is not { Enabled: true } &&
            _settings.Loaders is { Count: > 0 } &&
            !checkedSoFar.Contains(WatchdogSignals.DataVolume) &&
            !signalsDegraded.Contains(WatchdogSignals.DataVolume) &&
            open.Any(o => o.Signal == WatchdogSignals.DataVolume);

        // One deadline for every resolution in the pass, started when the first one asks.
        TimeSpan? RemainingBudget()
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            deadlineTimestamp ??= now + (long)(ResolutionBudget.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
            var remaining = TimeSpan.FromSeconds((deadlineTimestamp.Value - now) / (double)System.Diagnostics.Stopwatch.Frequency);
            if (remaining <= TimeSpan.Zero) return null;
            return remaining < ResolutionBudget ? remaining : ResolutionBudget;
        }

        // The LoadedLater re-check's own budget, tighter than the shared one. It runs on nearly every
        // pass (any FAILED finding aged out in the last 30 days), so unlike the other resolutions it
        // must never be what squeezes the proc call out of the runner's PersistTimeoutSeconds:
        //  - it ends by HALF of PersistTimeoutSeconds after the sink started, so a slow
        //    ReadOpenFindingsAsync (which runs before the shared deadline starts) cannot push it later;
        //  - it gets at most a QUARTER of PersistTimeoutSeconds (15s at the default 60);
        //  - and never more than what is left of the shared resolution deadline.
        // Null when nothing is left.
        TimeSpan? RecheckBudget()
        {
            var shared = RemainingBudget();
            if (shared is null) return null;

            var untilHalfway = TimeSpan.FromSeconds(_settings.PersistTimeoutSeconds / 2.0)
                               - System.Diagnostics.Stopwatch.GetElapsedTime(sinkStarted);
            var cap = TimeSpan.FromSeconds(Math.Max(1, _settings.PersistTimeoutSeconds / 4.0));
            var budget = new[] { shared.Value, untilHalfway, cap }.Min();
            return budget > TimeSpan.Zero ? budget : null;
        }

        // FAILED findings closed AgedOutUnresolved within RecheckAgedOutFailedDays whose every failed
        // unit has a later success, by the same resolver as the open ones. Bounded by RecheckBudget;
        // on any failure or timeout it logs and returns nothing, so nothing is re-closed.
        async Task<IReadOnlyList<WatchdogResolutionHint>> RecheckAgedOutFailedAsync(IReadOnlyList<WatchdogFindingRow> current)
        {
            var budget = RecheckBudget();
            if (budget is null)
            {
                _logger.LogWarning(
                    "Watchdog skipped the LoadedLater re-check of AgedOutUnresolved FAILED findings: no time left " +
                    "in the pass's budget. They stay AgedOutUnresolved until a later pass re-checks them");
                return Array.Empty<WatchdogResolutionHint>();
            }

            using var recheckCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            recheckCts.CancelAfter(budget.Value);
            try
            {
                return await RecheckCoreAsync(current, recheckCts.Token)
                    .WaitAsync(budget.Value, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // WaitAsync can give up a moment before CancelAfter fires, and disposing the source
                // does not cancel it: cancel explicitly so an abandoned LoadLog read does not keep
                // running beside the proc call until its command timeout.
                recheckCts.Cancel();

                var reason = ex is TimeoutException or OperationCanceledException
                    ? $"timed out after {budget.Value.TotalSeconds:F1}s"
                    : $"{ex.GetType().Name}: {ErrorTextRedactor.Clean(ex.Message, WatchdogFindingMapper.MaxReasonChars)}";
                _logger.LogWarning(
                    "Watchdog could not re-check AgedOutUnresolved FAILED findings ({Reason}); none is re-closed " +
                    "LoadedLater this pass, and nothing else is affected", reason);
                return Array.Empty<WatchdogResolutionHint>();
            }
        }

        async Task<IReadOnlyList<WatchdogResolutionHint>> RecheckCoreAsync(
            IReadOnlyList<WatchdogFindingRow> current, CancellationToken token)
        {
            var agedOut = await _store
                .ReadAgedOutFailedFindingsAsync(_settings.EffectiveRecheckAgedOutFailedDays, token)
                .ConfigureAwait(false);
            if (agedOut.Count == 0) return Array.Empty<WatchdogResolutionHint>();

            var runIds = agedOut.Select(a => a.RunId).Distinct().ToList();
            var resolution = await _repository.ResolveFailuresByRunIdAsync(runIds, token).ConfigureAwait(false);
            var found = WatchdogFindingMapper.BuildLoadedLaterHints(agedOut, current, resolution);
            if (found.Count > 0)
                _logger.LogInformation(
                    "Watchdog: {Count} FAILED finding(s) closed AgedOutUnresolved have had every failed unit load " +
                    "since; re-closing as LoadedLater: {Keys}", found.Count, string.Join(", ", found.Select(h => h.FindingKey)));
            return found;
        }

        void AddDegraded(string code, string label, string reason) =>
            findings.Add(WatchdogFindingMapper.DegradedRow(new DegradedCheck(code, $"{label} ({reason})", reason)));

        static void CarryDegraded(
            IReadOnlyList<OpenWatchdogFinding> open, List<WatchdogFindingRow> current, string code, string label, string reason)
        {
            var key = WatchdogSignals.Degraded + "|" + code;
            if (open.Any(o => string.Equals(o.FindingKey, key, StringComparison.OrdinalIgnoreCase)) &&
                !current.Any(f => string.Equals(f.FindingKey, key, StringComparison.OrdinalIgnoreCase)))
                current.Add(WatchdogFindingMapper.DegradedRow(new DegradedCheck(code, $"{label} ({reason})", reason)));
        }

        void Degrade(string signal)
        {
            signalsChecked.Remove(signal);
            if (!signalsDegraded.Contains(signal))
                signalsDegraded.Add(signal);
            if (status == WatchdogPassStatus.Complete)
                status = WatchdogPassStatus.Degraded;
        }

        var record = pass with
        {
            Status = status,
            SignalsChecked = signalsChecked,
            SignalsDegraded = signalsDegraded,
            Findings = findings
        };

        return await _store.RecordPassAsync(record, hints, cancellationToken).ConfigureAwait(false);
    }
}
