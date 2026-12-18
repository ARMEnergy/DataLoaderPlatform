using System.Collections.Concurrent;
using System.Diagnostics;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Concurrency;
using DataLoader.Core.Notifications;
using Microsoft.Extensions.Logging;

namespace DataLoader.TCEnergy;

/// <summary>Reads one unit of a given kind; the seam between the pipeline and the three readers.</summary>
internal interface ITCEnergyUnitReader
{
    Task<TCEnergyUnitOutcome> ReadAsync(TCEnergyWorkUnit unit, TCEnergyRunState run, CancellationToken ct);
}

/// <summary>Routes a unit to its reader (GDSR, DOP JSON, DOP history, chart).</summary>
internal sealed class TCEnergyUnitReader : ITCEnergyUnitReader
{
    private readonly GdsrReader _gdsr;
    private readonly DopReader _dop;
    private readonly ChartReader _chart;

    public TCEnergyUnitReader(GdsrReader gdsr, DopReader dop, ChartReader chart)
    {
        _gdsr = gdsr;
        _dop = dop;
        _chart = chart;
    }

    public Task<TCEnergyUnitOutcome> ReadAsync(TCEnergyWorkUnit unit, TCEnergyRunState run, CancellationToken ct) => unit.Kind switch
    {
        TCEnergyUnitKind.GdsrFresh or TCEnergyUnitKind.GdsrHot or TCEnergyUnitKind.GdsrSettled or TCEnergyUnitKind.GdsrFill
            => _gdsr.ReadAsync(unit, run, ct),
        TCEnergyUnitKind.Dop => _dop.ReadJsonAsync(unit, run, ct),
        TCEnergyUnitKind.DopHistory => _dop.ReadHistoryAsync(unit, run, ct),
        TCEnergyUnitKind.Chart => _chart.ReadAsync(unit, run, ct),
        _ => throw new InvalidOperationException($"{unit.Key}: no reader for unit kind {unit.Kind}.")
    };
}

/// <summary>
/// The TCEnergy run (design §5, §7.2): the DOP probe and the load history first, then the pure provider's
/// units in run order (DOP → GDSR fresh/hot/settled/fill → chart → DOP history) with
/// <c>MaxConcurrentWorkUnits</c> (2) in flight.
///
/// <para><b>Why not <c>LoaderPipelineBase</c></b> (design §0): the apply needs per-unit scope parameters
/// (header values that are not rows), a DOP unit carries a body fetched during enumeration, and "not yet
/// published" is a 0-row success, not a write. The structure is the base's: idempotency through
/// <see cref="ILoadLogRepository"/>, bounded concurrency through <see cref="ParallelRunner"/>, a per-unit
/// timeout, counters.</para>
///
/// <para><b>Stops (§5.7).</b> 401/403/407 or 429 from either host stops the RUN: units not yet started
/// open no load-log row. A 404 stops its ENDPOINT the same way. Any other failure fails only its own
/// unit, and its key stays open for the next run. Units already running finish (they are small).</para>
/// </summary>
internal sealed class TCEnergyPipeline : ILoaderPipeline
{
    private readonly TCEnergyWorkUnitProvider _provider;
    private readonly ITCEnergyUnitReader _reader;
    private readonly DopProbe? _dopProbe;
    private readonly ITCEnergyLoadHistory _history;
    private readonly ILoadLogRepository _loadLog;
    private readonly TCEnergySettings _settings;
    private readonly ILogger _logger;

    private readonly ConcurrentDictionary<string, string> _stoppedEndpoints = new(StringComparer.OrdinalIgnoreCase);
    private string? _stopReason;

    public TCEnergyPipeline(
        TCEnergyWorkUnitProvider provider,
        ITCEnergyUnitReader reader,
        DopProbe? dopProbe,
        ITCEnergyLoadHistory history,
        ILoadLogRepository loadLog,
        TCEnergySettings settings,
        ILogger logger)
    {
        _provider = provider;
        _reader = reader;
        _dopProbe = dopProbe;
        _history = history;
        _loadLog = loadLog;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Why the last run stopped; null when it did not.</summary>
    public string? StopReason => Volatile.Read(ref _stopReason);

    /// <summary>The last run's windows (the validator's input, so provider and validator agree).</summary>
    public TCEnergyWindows? LastWindows { get; private set; }

    public async Task<LoaderRunResult> ExecuteAsync(LoaderRunContext context)
    {
        var sw = Stopwatch.StartNew();
        var ct = context.CancellationToken;
        var counters = new Counters();
        _stopReason = null;
        _stoppedEndpoints.Clear();

        if (context.DateFrom is not null || context.DateTo is not null)
            _logger.LogInformation("TCEnergy: DateFrom/DateTo are ignored; windows come from the run start and slot (design §5.1)");

        var windows = new TCEnergyWindows(_settings, context);
        LastWindows = windows;
        var run = new TCEnergyRunState(context.RunId, windows);

        // 1. The DOP conditional GET (§5.3). A run-stop answer stops the run before any other request.
        DopProbeResult? probe = null;
        if (_dopProbe is not null && _settings.IsEnabled(TCEnergyEndpoints.Dop.Name))
        {
            try
            {
                probe = await _dopProbe.ProbeAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Anything the probe did not classify becomes a fetch-failed unit, so it is recorded and alerts.
                var message = Redact(ex.Message);
                _logger.LogError("TCEnergy dop: the probe threw: {Message}", TCEnergyHttp.Quote(message));
                probe = new DopProbeResult(DopProbeOutcome.Failed, null, message, null);
            }
        }

        if (probe is { IsRunStop: true })
            Stop($"dop probe: {probe.Error}");
        if (probe is { IsEndpointStop: true })
            _stoppedEndpoints.TryAdd(TCEnergyEndpoints.Dop.Name, probe.Error ?? "404");

        // 2. The completed settled GDSR keys (P4), only when a fill could be built.
        var history = TCEnergyLoadHistorySnapshot.Unavailable;
        if (StopReason is null && _settings.IsEnabled(TCEnergyEndpoints.Gdsr.Name) &&
            _settings.FillSettledZone && _settings.FillMaxUnitsPerRun > 0)
            history = await _history.ReadAsync(windows.TodayStartUtc, ct).ConfigureAwait(false);

        if (history.FailedTodayKeys.Count > 0)
            _logger.LogInformation(
                "TCEnergy: {Count} settled GDSR day(s) already failed today; the fill skips them until tomorrow",
                history.FailedTodayKeys.Count);

        // 3. Units (pure).
        IReadOnlyList<TCEnergyWorkUnit> units;
        try
        {
            units = _provider.Build(windows, context.RunId, probe, history);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError("TCEnergy: failed to build work units: {Message}", ex.Message);
            return LoaderRunResult.Failed(TCEnergyModule.Id, $"Failed to build work units: {ex.Message}", sw.Elapsed);
        }

        _logger.LogInformation(
            "TCEnergy: {Count} unit(s) ({Kinds}); today {Today} Central, slot {Slot:yyyy-MM-dd HH:mm} Central; GDSR fresh {Fresh}, " +
            "hot {HotFrom}..{HotTo}, settled {SettledFrom}..{SettledTo}, fill {Fill}; max concurrency {Concurrency}",
            units.Count, string.Join(", ", units.GroupBy(u => u.Kind).Select(g => $"{g.Key} {g.Count()}")),
            TCEnergyTime.Iso(windows.Today), windows.Slot, TCEnergyTime.Iso(windows.FreshDay), TCEnergyTime.Iso(windows.HotFrom),
            TCEnergyTime.Iso(windows.HotTo), TCEnergyTime.Iso(windows.SettledFrom), TCEnergyTime.Iso(windows.SettledTo),
            history.Available ? $"<= {TCEnergyTime.Iso(windows.FillTo)}" : "off (no load history)",
            Math.Max(1, _settings.MaxConcurrentWorkUnits));

        // 4. Units, bounded concurrency, in run order.
        await ParallelRunner.RunAsync(
            units,
            Math.Max(1, _settings.MaxConcurrentWorkUnits),
            (unit, token) => ProcessOneAsync(unit, run, context, counters, token),
            ct).ConfigureAwait(false);

        if (counters.NotStarted > 0)
            _logger.LogError("TCEnergy: {NotStarted} unit(s) not started ({Reason})", counters.NotStarted,
                StopReason is not null ? $"run STOPPED: {StopReason}" : $"endpoint(s) stopped: {string.Join(", ", _stoppedEndpoints.Keys)}");

        _logger.LogInformation(
            "TCEnergy: {Total} unit(s) - {OK} ok ({NotYet} not yet published), {Skip} already done, {Fail} failed, {NotStarted} " +
            "not started; {Changed:N0} change(s) (+{Inserted:N0} ~{Updated:N0} -{Tombstoned:N0}); {Elapsed}",
            units.Count, counters.Succeeded, counters.NotYet, counters.Skipped, counters.Failed, counters.NotStarted,
            counters.Changed, counters.Inserted, counters.Updated, counters.Tombstoned, sw.Elapsed);

        var stopped = StopReason is not null || !_stoppedEndpoints.IsEmpty;
        return new LoaderRunResult
        {
            LoaderId = TCEnergyModule.Id,
            Success = counters.Failed == 0 && !stopped,
            WorkUnitsTotal = counters.Succeeded + counters.Skipped + counters.Failed,
            WorkUnitsSucceeded = counters.Succeeded,
            WorkUnitsSkipped = counters.Skipped,
            WorkUnitsFailed = counters.Failed,
            RecordsProcessed = counters.Changed,
            FailedUnits = counters.FailedUnits,
            ErrorMessage = BuildError(counters),
            Duration = sw.Elapsed
        };
    }

    private string? BuildError(Counters counters)
    {
        var parts = new List<string>();
        if (counters.FailedEndpoints.Count > 0)
            parts.Add($"Failed endpoint(s): {string.Join(", ", counters.FailedEndpoints.Distinct(StringComparer.OrdinalIgnoreCase))}");
        foreach (var (endpoint, reason) in _stoppedEndpoints)
            parts.Add($"Endpoint {endpoint} STOPPED: {reason}");
        if (StopReason is not null)
            parts.Add($"Run STOPPED: {StopReason}");
        if (counters.NotStarted > 0)
            parts.Add($"{counters.NotStarted} unit(s) not started");
        return parts.Count > 0 ? string.Join(" | ", parts) : null;
    }

    private void Stop(string reason)
    {
        if (Interlocked.CompareExchange(ref _stopReason, Redact(reason), null) is null)
            _logger.LogError("TCEnergy: run STOPPED: {Reason}", reason);
    }

    private async Task ProcessOneAsync(
        TCEnergyWorkUnit unit, TCEnergyRunState run, LoaderRunContext context, Counters counters, CancellationToken ct)
    {
        // 1. Stops, before anything is opened: a unit not started opens no load-log row. The DOP
        //    fetch-failed unit makes no request, so it still records the probe's failure.
        if (unit.Kind != TCEnergyUnitKind.DopFetchFailed &&
            (StopReason is not null || _stoppedEndpoints.ContainsKey(unit.Endpoint.Name)))
        {
            counters.NotStart();
            return;
        }

        using var unitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_settings.WorkUnitTimeoutSeconds > 0)
            unitCts.CancelAfter(TimeSpan.FromSeconds(_settings.WorkUnitTimeoutSeconds));
        var unitCt = unitCts.Token;

        // 2. Idempotency: a completed key returns null and costs no request.
        LoadLogHandle? handle;
        try
        {
            handle = await _loadLog.BeginAsync(TCEnergyModule.Id, context.RunId, unit.Key, unit.DisplayName, unitCt)
                                   .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, Redact(ex.Message), Redact(ex.ToString())));
            _logger.LogError(ex, "TCEnergy {Unit}: failed to open the load log", unit.DisplayName);
            return;
        }

        if (handle is null)
        {
            counters.Skip();
            _logger.LogDebug("TCEnergy {Unit}: already done; nothing requested", unit.DisplayName);
            return;
        }

        // 3. A fetch-failed DOP unit fails at once with the probe's error (Eurostat's probe-failed precedent).
        if (unit.Kind == TCEnergyUnitKind.DopFetchFailed)
        {
            var message = Redact(
                $"dop: the conditional GET failed; nothing was applied. The next run re-probes. {unit.Probe?.Error ?? "(no detail)"}");
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, message, null));
            await TryFailAsync(handle, message).ConfigureAwait(false);
            _logger.LogError("TCEnergy {Unit} failed: {Message}", unit.DisplayName, message);
            return;
        }

        // 4. Fetch, validate everything, stage, apply once.
        try
        {
            var outcome = await _reader.ReadAsync(unit, run, unitCt).ConfigureAwait(false);

            // RecordsProcessed = CHANGES only (Inserted + Updated + Tombstoned): a healthy re-read reports 0.
            await _loadLog.CompleteSuccessAsync(handle, outcome.Applied.Changed, CancellationToken.None).ConfigureAwait(false);
            counters.Success(outcome);

            if (outcome.NotYet)
                _logger.LogInformation("TCEnergy {Unit}: {Note}", unit.DisplayName, outcome.Note);
            else
                _logger.LogInformation("TCEnergy {Unit}: {Note}; +{Inserted} ~{Updated} -{Tombstoned}", unit.DisplayName,
                    outcome.Note, outcome.Applied.Inserted, outcome.Applied.Updated, outcome.Applied.Tombstoned);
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
            _logger.LogWarning("TCEnergy {Unit}: {Reason}", unit.DisplayName, reason);
        }
        catch (Exception ex)
        {
            var message = Redact(ex.Message);
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, message, Redact(ex.ToString())));
            await TryFailAsync(handle, message).ConfigureAwait(false);
            _logger.LogError("TCEnergy {Unit} failed: {Message}", unit.DisplayName, TCEnergyHttp.Quote(ex.Message));

            switch (ex)
            {
                case TCEnergyRunStopException:
                    Stop(message);
                    break;
                case TCEnergyEndpointStopException:
                    if (_stoppedEndpoints.TryAdd(unit.Endpoint.Name, message))
                        _logger.LogError("TCEnergy: endpoint {Endpoint} STOPPED for the rest of the run: {Reason}",
                            unit.Endpoint.Name, message);
                    break;
            }
        }
    }

    private static string Redact(string? text) => ErrorTextRedactor.Redact(text);

    private async Task TryFailAsync(LoadLogHandle handle, string message)
    {
        try
        {
            await _loadLog.CompleteFailureAsync(handle, message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "TCEnergy: failed to close load log {Id} as failure", handle.LoadLogId);
        }
    }

    private sealed class Counters
    {
        private int _succeeded, _notYet, _skipped, _failed, _notStarted, _captured;
        private long _inserted, _updated, _tombstoned;
        private readonly ConcurrentQueue<FailedWorkUnit> _failedUnits = new();
        private readonly ConcurrentQueue<string> _failedEndpoints = new();

        public int Succeeded => Volatile.Read(ref _succeeded);
        public int NotYet => Volatile.Read(ref _notYet);
        public int Skipped => Volatile.Read(ref _skipped);
        public int Failed => Volatile.Read(ref _failed);
        public int NotStarted => Volatile.Read(ref _notStarted);
        public long Inserted => Interlocked.Read(ref _inserted);
        public long Updated => Interlocked.Read(ref _updated);
        public long Tombstoned => Interlocked.Read(ref _tombstoned);
        public int Changed => (int)Math.Min(int.MaxValue, Inserted + Updated + Tombstoned);
        public IReadOnlyList<FailedWorkUnit> FailedUnits => _failedUnits.ToArray();
        public IReadOnlyList<string> FailedEndpoints => _failedEndpoints.ToArray();

        public void Skip() => Interlocked.Increment(ref _skipped);
        public void NotStart() => Interlocked.Increment(ref _notStarted);

        public void Success(TCEnergyUnitOutcome outcome)
        {
            Interlocked.Increment(ref _succeeded);
            if (outcome.NotYet) Interlocked.Increment(ref _notYet);
            Interlocked.Add(ref _inserted, outcome.Applied.Inserted);
            Interlocked.Add(ref _updated, outcome.Applied.Updated);
            Interlocked.Add(ref _tombstoned, outcome.Applied.Tombstoned);
        }

        public void Failure(TCEnergyWorkUnit unit, FailedWorkUnit detail)
        {
            Interlocked.Increment(ref _failed);
            _failedEndpoints.Enqueue(unit.Endpoint.Name);
            if (Interlocked.Increment(ref _captured) <= LoaderRunResult.MaxFailedUnitsRetained)
                _failedUnits.Enqueue(detail);
        }
    }
}
