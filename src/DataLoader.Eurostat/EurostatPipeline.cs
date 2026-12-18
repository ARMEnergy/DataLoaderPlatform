using System.Diagnostics;
using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace DataLoader.Eurostat;

/// <summary>
/// The Eurostat run (design §5, §7.2): probe every enabled dataset, build at most one unit per
/// dataset, then process the units ONE AT A TIME in run order.
///
/// <para><b>Why not <c>LoaderPipelineBase</c>.</b> It reads a whole unit and then writes once; one
/// unit here is up to ~2.7M rows. A unit streams its cells into the stage in batches and applies once
/// (P1), so memory stays at one body plus one batch. The structure is the base's: idempotency
/// through <see cref="ILoadLogRepository"/>, a per-unit timeout, counters.</para>
///
/// <para><b>Serial.</b> Eurostat asks for one extraction at a time (API §1). Probes and units run in
/// sequence; <c>MaxConcurrentWorkUnits</c> is not used to parallelise (the module warns if it is not 1).</para>
///
/// <para><b>Run stop (§5.7).</b> 401/403/407, 429, or a maintenance page that persists after retries,
/// whether met by a probe or a download: units not yet started open NO load-log row and the run
/// fails. Any other failure fails only its own dataset, and its key stays open for the next slot.</para>
/// </summary>
internal sealed class EurostatPipeline : ILoaderPipeline
{
    private readonly IReadOnlyList<EurostatDatasetDescriptor> _datasets;
    private readonly EurostatReleaseProbe _probe;
    private readonly EurostatWorkUnitProvider _provider;
    private readonly IReadOnlyDictionary<string, EurostatSourceReader> _readers;
    private readonly IEurostatDatasetState _state;
    private readonly ILoadLogRepository _loadLog;
    private readonly EurostatSettings _settings;
    private readonly ILogger _logger;

    public EurostatPipeline(
        IReadOnlyList<EurostatDatasetDescriptor> datasets,
        EurostatReleaseProbe probe,
        EurostatWorkUnitProvider provider,
        IReadOnlyDictionary<string, EurostatSourceReader> readers,
        IEurostatDatasetState state,
        ILoadLogRepository loadLog,
        EurostatSettings settings,
        ILogger logger)
    {
        _datasets = datasets;
        _probe = probe;
        _provider = provider;
        _readers = readers;
        _state = state;
        _loadLog = loadLog;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>The probe results of the last run, in run order (the validator's token-lag input).</summary>
    public IReadOnlyList<EurostatProbeResult> LastProbes { get; private set; } = Array.Empty<EurostatProbeResult>();

    /// <summary>Why the last run stopped; null when it did not.</summary>
    public string? StopReason { get; private set; }

    public async Task<LoaderRunResult> ExecuteAsync(LoaderRunContext context)
    {
        var sw = Stopwatch.StartNew();
        var ct = context.CancellationToken;
        var counters = new Counters();
        StopReason = null;

        if (context.DateFrom is not null || context.DateTo is not null)
            _logger.LogInformation("Eurostat: DateFrom/DateTo are ignored; every changed release re-reads the whole dataset (design §5.5)");

        // 1. What is loaded (best effort; only labels LoadKind and the audit warning), and which releases
        //    already tripped the withdrawal guard (best effort; empty = download as usual).
        var loaded = await _state.ReadAsync(ct).ConfigureAwait(false);
        var holds = await _state.ReadHoldsAsync(ct).ConfigureAwait(false);

        // 2. Probes, serially, in run order. A run stop here leaves later datasets unprobed and unit-less.
        var probes = new List<EurostatProbeResult>(_datasets.Count);
        var notAttempted = new List<string>();
        foreach (var dataset in _datasets)
        {
            if (StopReason is not null)
            {
                notAttempted.Add(dataset.Code);
                continue;
            }

            try
            {
                probes.Add(await _probe.ProbeAsync(dataset, ct).ConfigureAwait(false));
            }
            catch (EurostatRunStopException ex)
            {
                StopReason = ex.Message;
                notAttempted.Add(dataset.Code);
                _logger.LogError("Eurostat {Dataset}: run STOPPED by its probe: {Reason}", dataset.Code, ex.Message);
            }
        }

        LastProbes = probes;

        // 3. Units (pure).
        var clock = new EurostatRunClock(context.RunId, context.ScheduleClockUtc, context.IsOnDemandRequest);
        var units = _provider.Build(probes, clock, loaded);
        if (_provider.AuditDate(clock) is { } auditDate)
            _logger.LogInformation("Eurostat: weekly audit slot ({Date:yyyy-MM-dd} Central): every dataset is re-read under its audit key",
                auditDate);

        _logger.LogInformation("Eurostat: {Count} unit(s): {Keys}", units.Count, string.Join(" | ", units.Select(u => u.Key)));

        // 4. Units, serially. Units not started after a run stop open no load-log row.
        foreach (var unit in units)
        {
            ct.ThrowIfCancellationRequested();

            if (StopReason is not null)
            {
                notAttempted.Add(unit.Dataset.Code);
                continue;
            }

            await ProcessOneAsync(unit, context, counters, holds).ConfigureAwait(false);
        }

        if (notAttempted.Count > 0)
            _logger.LogError("Eurostat: run STOPPED ({Reason}); not attempted: {Datasets}", StopReason, string.Join(", ", notAttempted));

        _logger.LogInformation(
            "Eurostat: {Total} unit(s) - {OK} loaded, {Skip} already loaded, {Fail} failed, {NotAttempted} not attempted; " +
            "{Changed:N0} row(s) changed (+{Inserted:N0} ~{Updated:N0} -{Tombstoned:N0}); {Elapsed}",
            units.Count, counters.Succeeded, counters.Skipped, counters.Failed, notAttempted.Count, counters.Changed,
            counters.Inserted, counters.Updated, counters.Tombstoned, sw.Elapsed);

        var result = new LoaderRunResult
        {
            LoaderId = EurostatModule.Id,
            Success = counters.Failed == 0 && StopReason is null,
            WorkUnitsTotal = counters.Succeeded + counters.Skipped + counters.Failed,
            WorkUnitsSucceeded = counters.Succeeded,
            WorkUnitsSkipped = counters.Skipped,
            WorkUnitsFailed = counters.Failed,
            RecordsProcessed = counters.Changed,
            FailedUnits = counters.FailedUnits,
            ErrorMessage = BuildError(counters, notAttempted),
            Duration = sw.Elapsed
        };
        return result;
    }

    private string? BuildError(Counters counters, IReadOnlyList<string> notAttempted)
    {
        var parts = new List<string>();
        if (counters.FailedDatasets.Count > 0)
            parts.Add($"Failed dataset(s): {string.Join(", ", counters.FailedDatasets)}");
        if (StopReason is not null)
        {
            parts.Add($"Run STOPPED: {StopReason}");
            if (notAttempted.Count > 0) parts.Add($"Not attempted: {string.Join(", ", notAttempted)}");
        }
        return parts.Count > 0 ? string.Join(" | ", parts) : null;
    }

    private async Task ProcessOneAsync(
        EurostatWorkUnit unit, LoaderRunContext context, Counters counters, IReadOnlyList<EurostatStageHold> holds)
    {
        var ct = context.CancellationToken;
        using var unitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_settings.WorkUnitTimeoutSeconds > 0)
            unitCts.CancelAfter(TimeSpan.FromSeconds(_settings.WorkUnitTimeoutSeconds));
        var unitCt = unitCts.Token;

        // Idempotency: a completed key returns null and costs no request.
        LoadLogHandle? handle;
        try
        {
            handle = await _loadLog.BeginAsync(EurostatModule.Id, context.RunId, unit.Key, unit.DisplayName, unitCt)
                                   .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, ex.Message, ex.ToString()));
            _logger.LogError(ex, "Eurostat {Unit}: failed to open the load log", unit.DisplayName);
            return;
        }

        if (handle is null)
        {
            counters.Skip();
            _logger.LogInformation("Eurostat {Unit}: already loaded; nothing downloaded", unit.DisplayName);
            return;
        }

        // A probe-failed unit fails at once with the probe's error, and downloads nothing (§3.2).
        if (unit.Kind == EurostatUnitKind.ProbeFailed)
        {
            var message = ErrorTextRedact(
                $"{unit.Dataset.Code}: both release probes failed; nothing was downloaded. The next slot re-probes. " +
                unit.Probe.Error);
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, message, null));
            await TryFailAsync(handle, message).ConfigureAwait(false);
            return;
        }

        // A release that already tripped the withdrawal guard under the SAME caps can only trip again:
        // fail fast with the held finding instead of re-downloading it (42 MB for ti/te) and re-staging
        // ~2.7M rows at every slot. Raising a cap (the owner's override) no longer matches, so the release
        // is downloaded and applied; an on-demand run re-stages it for diagnosis; a new release has a new
        // token. The key stays open either way.
        if (!context.IsOnDemandRequest && FindHold(unit, holds) is { } hold)
        {
            var message = ErrorTextRedact(
                $"{unit.Dataset.Code}: WITHDRAWAL GUARD (already held). Release {unit.Probe.Token} tripped the guard under " +
                $"these same caps: {hold.Describe(context.StartedAtUtc, _settings.StaleStageHours)}. Not re-downloaded: it " +
                "would trip again. To apply it, raise " +
                "MaxCellWithdrawFraction / MaxStructuralWithdrawFraction for one release; to re-stage it for diagnosis, " +
                "request an on-demand run; otherwise Eurostat's next release replaces it (docs/runbooks/eurostat.md).");
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, message, null));
            await TryFailAsync(handle, message).ConfigureAwait(false);
            _logger.LogError("Eurostat {Unit} failed: {Message}", unit.DisplayName, message);
            return;
        }

        if (!_readers.TryGetValue(unit.Dataset.Code, out var reader))
        {
            var message = $"{unit.Dataset.Code}: no reader is registered (a wiring fault)";
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, message, null));
            await TryFailAsync(handle, message).ConfigureAwait(false);
            return;
        }

        try
        {
            var outcome = await reader.ReadAsync(unit, context.RunId, unitCt).ConfigureAwait(false);

            // RecordsProcessed = CHANGES only (Inserted + Updated + Tombstoned; Updated includes Revived).
            // A run that reports 0 is healthy.
            await _loadLog.CompleteSuccessAsync(handle, outcome.Applied.Changed, CancellationToken.None).ConfigureAwait(false);
            counters.Success(outcome);

            _logger.LogInformation(
                "Eurostat {Unit}: {Kind} applied - {Valued:N0} value(s) + {StatusOnly:N0} status-only, {Codes:N0} code(s), " +
                "{Bytes:N0} bytes, {Resends} async resend(s) ({Wait:N0}s); +{Inserted:N0} ~{Updated:N0} -{Tombstoned:N0}",
                unit.DisplayName, unit.LoadKind, outcome.ValuedRows, outcome.StatusOnlyRows, outcome.Codes, outcome.BodyBytes,
                outcome.AsyncResends, outcome.AsyncWait.TotalSeconds, outcome.Applied.Inserted, outcome.Applied.Updated,
                outcome.Applied.Tombstoned);

            if (unit.Kind == EurostatUnitKind.Audit && outcome.Applied.Changed > 0)
            {
                if (unit.TokenAlreadyLoaded)
                    _logger.LogWarning(
                        "Eurostat {Dataset}: audit found {Changed:N0} change(s) under an unchanged token ({Token}). Eurostat " +
                        "changed data without moving UPDATE_DATA or UPDATE_STRUCTURE; this is the evidence for keeping the " +
                        "weekly audit (design §5.4)", unit.Dataset.Code, outcome.Applied.Changed, outcome.Token);
                else
                    _logger.LogInformation(
                        "Eurostat {Dataset}: the audit loaded a release not loaded before ({Changed:N0} change(s)); the next " +
                        "ordinary slot downloads it once more under its release key", unit.Dataset.Code, outcome.Applied.Changed);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var reason = context.RunDeadlineToken.IsCancellationRequested
                ? "Run deadline reached (Platform:RunDeadlineMinutes); unit cancelled"
                : "Run cancelled";
            await TryFailAsync(handle, reason).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException ex)
        {
            var reason = unitCts.IsCancellationRequested
                ? $"Work unit timed out after {_settings.WorkUnitTimeoutSeconds}s (WorkUnitTimeoutSeconds)"
                : "Cancelled before completion (not the work unit budget)";
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, reason, ex.ToString()));
            await TryFailAsync(handle, reason).ConfigureAwait(false);
            _logger.LogWarning("Eurostat {Unit}: {Reason}", unit.DisplayName, reason);
        }
        catch (Exception ex)
        {
            var message = EurostatHttp.Quote(ex.Message);
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, ErrorTextRedact(ex.Message), ErrorTextRedact(ex.ToString())));
            await TryFailAsync(handle, ErrorTextRedact(ex.Message)).ConfigureAwait(false);
            _logger.LogError("Eurostat {Unit} failed: {Message}", unit.DisplayName, message);

            if (ex is EurostatRunStopException)
                StopReason = ex.Message;
        }
    }

    /// <summary>
    /// The newest hold for this unit's release under the current caps that no later load superseded.
    /// A hold whose release was applied after the trip (a cap raise loaded it, then the cap was restored)
    /// is ignored, so the weekly audit and an epoch reload of that loaded release proceed; they change
    /// nothing. Without this, the stale hold would fail them until Eurostat published again.
    /// </summary>
    private EurostatStageHold? FindHold(EurostatWorkUnit unit, IReadOnlyList<EurostatStageHold> holds) =>
        unit.Probe.Token is { } token
            ? holds.FirstOrDefault(h =>
                h.Matches(unit.Dataset.Code, token, _settings.MaxCellWithdrawFraction, _settings.MaxStructuralWithdrawFraction) &&
                !h.SupersededByLoad(unit.TokenAlreadyLoaded))
            : null;

    private static string ErrorTextRedact(string? text) => DataLoader.Core.Notifications.ErrorTextRedactor.Redact(text);

    private async Task TryFailAsync(LoadLogHandle handle, string message)
    {
        try
        {
            await _loadLog.CompleteFailureAsync(handle, message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Eurostat: failed to close load log {Id} as failure", handle.LoadLogId);
        }
    }

    private sealed class Counters
    {
        private readonly List<FailedWorkUnit> _failedUnits = new();

        public int Succeeded { get; private set; }
        public int Skipped { get; private set; }
        public int Failed { get; private set; }
        public long Inserted { get; private set; }
        public long Updated { get; private set; }
        public long Tombstoned { get; private set; }
        public int Changed => (int)Math.Min(int.MaxValue, Inserted + Updated + Tombstoned);
        public List<string> FailedDatasets { get; } = new();
        public IReadOnlyList<FailedWorkUnit> FailedUnits => _failedUnits.ToArray();

        public void Skip() => Skipped++;

        public void Success(EurostatUnitOutcome outcome)
        {
            Succeeded++;
            Inserted += outcome.Applied.Inserted;
            Updated += outcome.Applied.Updated;
            Tombstoned += outcome.Applied.Tombstoned;
        }

        public void Failure(EurostatWorkUnit unit, FailedWorkUnit detail)
        {
            Failed++;
            FailedDatasets.Add(unit.Dataset.Code);
            if (_failedUnits.Count < LoaderRunResult.MaxFailedUnitsRetained)
                _failedUnits.Add(detail);
        }
    }
}
