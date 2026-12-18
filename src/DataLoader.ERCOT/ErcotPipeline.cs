using System.Collections.Concurrent;
using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace DataLoader.ERCOT;

/// <summary>The probes and doc lists the enumeration performs; a seam so the pipeline is testable without HTTP.</summary>
internal interface IErcotEnumerationSource
{
    /// <summary><c>size=1</c> probe of an API report's day (DATE filter); returns <c>totalRecords</c>.</summary>
    Task<long> ProbeDayAsync(ErcotReport report, DateTime day, CancellationToken ct);

    Task<IReadOnlyList<MisDocument>> DocListAsync(ErcotReport report, DateTime today, CancellationToken ct);
}

/// <summary>The production enumeration source over the API and MIS clients.</summary>
internal sealed class ErcotEnumerationSource : IErcotEnumerationSource
{
    private readonly ErcotApiClient _api;
    private readonly ErcotMisClient _mis;
    private readonly ErcotSettings _settings;

    public ErcotEnumerationSource(ErcotApiClient api, ErcotMisClient mis, ErcotSettings settings)
    {
        _api = api;
        _mis = mis;
        _settings = settings;
    }

    public Task<long> ProbeDayAsync(ErcotReport report, DateTime day, CancellationToken ct) =>
        _api.ProbeTotalAsync(ErcotRequest.Range(report.ApiPath, report.FilterField, report.FilterDataType, day, day, size: 1),
            report.Fields, _settings.ExtraFieldsFor(report), $"{report.Name} {day:yyyy-MM-dd} probe", ct);

    public Task<IReadOnlyList<MisDocument>> DocListAsync(ErcotReport report, DateTime today, CancellationToken ct) =>
        _mis.GetAnnualDocumentsAsync(report, today, ct);
}

/// <summary>A unit's reader seam: the production <see cref="ErcotUnitReader"/>, or a test double.</summary>
internal interface IErcotUnitRunner
{
    Task<ErcotUnitOutcome> ReadAsync(ErcotWorkUnit unit, ErcotWindows w, CancellationToken ct);
}

internal sealed class ErcotUnitRunner : IErcotUnitRunner
{
    private readonly ErcotUnitReader _reader;

    public ErcotUnitRunner(ErcotUnitReader reader) => _reader = reader;

    public Task<ErcotUnitOutcome> ReadAsync(ErcotWorkUnit unit, ErcotWindows w, CancellationToken ct) => _reader.ReadAsync(unit, w, ct);
}

/// <summary>
/// The streaming ERCOT pipeline (design §5.12, §7.1; the Gaslytics/TCEnergy precedent): one pass that
/// enumerates every enabled report (probes, MIS doc lists, load history), orders all units by tier
/// (§5.1: time-critical first), and runs them with bounded concurrency.
///
/// <list type="bullet">
///   <item><b>Isolation.</b> A report's failure does not stop the others; a 404 stops its own report.</item>
///   <item><b>Run stop</b> (token refused, 401 after refresh, 403, &gt; <c>Max429PerRun</c>): no further
///     unit starts, in-flight units are cancelled.</item>
///   <item><b>Circuit breaker</b> (§4.2): once api.ercot.com trips it, no further API unit starts (no
///     load-log row, as deferral), MIS and the dashboard carry on, and the run records ONE
///     <c>ercot;api-circuit-open;run=…</c> failure.</item>
///   <item><b>Deferral.</b> A deferrable (fill, audit, older fall-back) unit is not started past
///     <c>RunSoftCapMinutes</c> or in a <c>FillBlackoutHoursCentral</c> slot; it opens no load-log row. A
///     unit that started always finishes.</item>
/// </list>
/// </summary>
internal sealed class ErcotPipeline
{
    private readonly ErcotSettings _s;
    private readonly ErcotWorkUnitProvider _provider;
    private readonly IErcotUnitRunner _runner;
    private readonly IErcotEnumerationSource _source;
    private readonly IErcotLoadHistory _history;
    private readonly IErcotAnnualState _annual;
    private readonly ILoadLogRepository _loadLog;
    private readonly ErcotRunGuard _guard;
    private readonly ErcotApiCircuit _circuit;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    public ErcotPipeline(
        ErcotSettings settings, ErcotWorkUnitProvider provider, IErcotUnitRunner runner, IErcotEnumerationSource source,
        IErcotLoadHistory history, IErcotAnnualState annual, ILoadLogRepository loadLog, ErcotRunGuard guard, ErcotApiCircuit circuit,
        TimeProvider time, ILogger logger)
    {
        _s = settings;
        _provider = provider;
        _runner = runner;
        _source = source;
        _history = history;
        _annual = annual;
        _loadLog = loadLog;
        _guard = guard;
        _circuit = circuit;
        _time = time;
        _logger = logger;
    }

    /// <summary>Units deferred, not started (run stop / circuit / report stop), per report (tests and logs).</summary>
    public ConcurrentDictionary<string, int> Deferred { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, int> NotStarted { get; } = new(StringComparer.Ordinal);

    /// <summary>Every unit the last run enumerated, in start order (tests).</summary>
    public IReadOnlyList<ErcotWorkUnit> LastUnits { get; private set; } = Array.Empty<ErcotWorkUnit>();

    public async Task<LoaderRunResult> ExecuteAsync(LoaderRunContext context, ErcotWindows? windows = null)
    {
        var started = _time.GetTimestamp();
        var w = windows ?? new ErcotWindows(_s, context);
        var ct = context.CancellationToken;
        var enabled = ErcotReports.All.Where(_s.IsEnabled).ToList();
        var counters = enabled.ToDictionary(r => r.Name, _ => new Counters(), StringComparer.Ordinal);
        var extra = new Counters();
        var reportStops = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        _logger.LogInformation(
            "ERCOT: run start {Start:yyyy-MM-dd HH:mm:ss} Central, slot {Slot:yyyy-MM-dd HH:mm}{OnDemand}; reports {Reports}; " +
            "concurrency {Concurrency}, {Rpm} api requests/min",
            w.StartCentral, w.Slot, w.OnDemand ? " (on demand)" : string.Empty, string.Join(", ", enabled.Select(r => r.Name)),
            _s.MaxConcurrentWorkUnits, _s.RequestsPerMinute);

        // ---- enumeration --------------------------------------------------------------------------
        var failedSinceUtc = ErcotTime.Instant(w.Today, false).UtcDateTime;
        var history = await _history.ReadAsync(failedSinceUtc, ct).ConfigureAwait(false);
        var inputs = await GatherInputsAsync(enabled, w, history, ct).ConfigureAwait(false);

        var units = new List<ErcotWorkUnit>();
        foreach (var report in enabled)
        {
            try
            {
                var build = _provider.Build(report, w, inputs);
                foreach (var note in build.Notes) _logger.LogInformation("ERCOT {Report}: {Note}", report.Name, note);
                foreach (var warning in build.Warnings) _logger.LogWarning("ERCOT {Report}: {Warning}", report.Name, warning);
                units.AddRange(build.Units);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var message = Redact(ex.Message);
                counters[report.Name].Failure(new FailedWorkUnit($"{report.Name};enumerate", $"{report.Name} enumeration", message, null));
                _logger.LogError("ERCOT {Report}: failed to build work units: {Message}", report.Name, message);
            }
        }

        // Tier order first (§5.1), then each report's own order (oldest first within a fill).
        var ordered = units.Select((u, i) => (u, i)).OrderBy(x => x.u.Tier).ThenBy(x => x.i).Select(x => x.u).ToList();
        LastUnits = ordered;
        _logger.LogInformation("ERCOT: {Count} unit(s): {Tiers}", ordered.Count,
            string.Join(", ", ordered.GroupBy(u => u.Tier).Select(g => $"{g.Key} {g.Count()}")));

        // ---- execution ----------------------------------------------------------------------------
        using var gate = new SemaphoreSlim(Math.Max(1, _s.MaxConcurrentWorkUnits));
        var running = new List<Task>();
        try
        {
            foreach (var unit in ordered)
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                running.Add(RunOneGatedAsync(unit, w, context, counters[unit.Report.Name], reportStops, started, gate));
            }
        }
        finally
        {
            await Task.WhenAll(running).ConfigureAwait(false);
        }

        // ---- the run-level failures ---------------------------------------------------------------
        if (_circuit.IsOpen)
            await RecordRunFailureAsync(ErcotKeys.CircuitOpen(context.RunId), "api.ercot.com circuit open",
                $"api.ercot.com circuit OPEN: {_circuit.Reason}. MIS and the dashboard still loaded; the next run tries again.",
                context, extra).ConfigureAwait(false);

        var elapsed = _time.GetElapsedTime(started);
        var parts = enabled.Select(r => counters[r.Name].Result(elapsed)).Append(extra.Result(TimeSpan.Zero)).ToList();
        var failedReports = enabled.Where(r => counters[r.Name].Failed > 0 || reportStops.Keys.Any(k => k == r.Name || k.StartsWith(r.Name + "/", StringComparison.Ordinal)))
            .Select(r => r.Name).ToList();

        var errors = new List<string>();
        if (failedReports.Count > 0) errors.Add($"Failed report(s): {string.Join(", ", failedReports)}");
        foreach (var (name, reason) in reportStops) errors.Add($"{name} stopped: {reason}");
        if (_circuit.IsOpen) errors.Add($"API circuit open: {_circuit.Reason}");
        if (_guard.IsTripped) errors.Add($"Run STOPPED: {_guard.Reason}");

        var aggregate = LoaderRunResult.Aggregate(ErcotModule.Id, parts, elapsed, errors.Count > 0 ? string.Join(" | ", errors) : null);
        if (aggregate.Success && (_guard.IsTripped || !reportStops.IsEmpty))
            aggregate = LoaderRunResult.Aggregate(ErcotModule.Id,
                parts.Append(LoaderRunResult.Failed(ErcotModule.Id, string.Join(" | ", errors), TimeSpan.Zero)), elapsed, string.Join(" | ", errors));

        _logger.LogInformation(
            "ERCOT run complete: {Succeeded} succeeded, {Skipped} skipped, {Failed} failed, {Deferred} deferred, {NotStarted} not started; " +
            "{Records} row(s) changed",
            aggregate.WorkUnitsSucceeded, aggregate.WorkUnitsSkipped, aggregate.WorkUnitsFailed, Deferred.Values.Sum(), NotStarted.Values.Sum(),
            aggregate.RecordsProcessed);
        return aggregate;
    }

    private async Task<ErcotProviderInputs> GatherInputsAsync(IReadOnlyList<ErcotReport> enabled, ErcotWindows w, ErcotHistory history, CancellationToken ct)
    {
        long? aslTotal = null;
        var damTotals = new Dictionary<string, long?>(StringComparer.Ordinal);
        var docLists = new Dictionary<string, ErcotDocList>(StringComparer.Ordinal);
        var applied = ErcotAppliedAnnual.Unavailable;

        foreach (var report in enabled)
        {
            if (_guard.IsTripped) break;
            try
            {
                switch (report.Kind)
                {
                    case ErcotReportKind.Asl when _provider.AslProbeDay(w, history) is { } d && !_circuit.IsOpen:
                        aslTotal = await _source.ProbeDayAsync(report, d, ct).ConfigureAwait(false);
                        break;
                    case ErcotReportKind.DamSpp or ErcotReportKind.DamLmp when _provider.DamProbeDay(report, w, history) is { } d && !_circuit.IsOpen:
                        damTotals[report.Name] = await _source.ProbeDayAsync(report, d, ct).ConfigureAwait(false);
                        break;
                    case ErcotReportKind.RtmHubZone or ErcotReportKind.DamHubZone:
                        try
                        {
                            docLists[report.Name] = ErcotDocList.Ok(await _source.DocListAsync(report, w.Today, ct).ConfigureAwait(false));
                        }
                        catch (ErcotMisUnavailableException ex)
                        {
                            docLists[report.Name] = ErcotDocList.Down(ex.Message);
                        }
                        catch (ErcotUnitException ex)
                        {
                            docLists[report.Name] = ErcotDocList.Failed(Redact(ex.Message));
                        }

                        break;
                }
            }
            catch (ErcotRunStopException ex)
            {
                _guard.Trip(Redact(ex.Message));
                _logger.LogError("ERCOT {Report}: enumeration probe stopped the run: {Message}", report.Name, Redact(ex.Message));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A probe that fails builds no fresh unit before the deadline; after it the unit runs anyway.
                _logger.LogWarning("ERCOT {Report}: enumeration probe failed ({Message})", report.Name, Redact(ex.Message));
                if (report.Kind is ErcotReportKind.DamSpp or ErcotReportKind.DamLmp) damTotals[report.Name] = null;
            }
        }

        if (enabled.Any(r => r.Kind is ErcotReportKind.RtmHubZone or ErcotReportKind.DamHubZone) && docLists.Values.Any(l => l.Documents is not null))
            applied = await _annual.ReadAsync(ct).ConfigureAwait(false);

        return new ErcotProviderInputs(history, applied, aslTotal, damTotals, docLists);
    }

    private async Task RunOneGatedAsync(
        ErcotWorkUnit unit, ErcotWindows w, LoaderRunContext context, Counters counters, ConcurrentDictionary<string, string> reportStops,
        long started, SemaphoreSlim gate)
    {
        try
        {
            await RunOneAsync(unit, w, context, counters, reportStops, started).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            // The run itself was cancelled; the unit's load-log row is already closed.
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RunOneAsync(
        ErcotWorkUnit unit, ErcotWindows w, LoaderRunContext context, Counters counters, ConcurrentDictionary<string, string> reportStops,
        long started)
    {
        var report = unit.Report.Name;

        // 1. Units that must not start open NO load-log row (§4.2, §5.12): their keys stay open.
        if (_guard.IsTripped || (unit.UsesApi && _circuit.IsOpen) || reportStops.ContainsKey(StopKey(unit)))
        {
            NotStarted.AddOrUpdate(report, 1, (_, n) => n + 1);
            return;
        }

        if (unit.Deferrable && (w.Blackout || _time.GetElapsedTime(started) >= TimeSpan.FromMinutes(Math.Max(0, _s.RunSoftCapMinutes))))
        {
            Deferred.AddOrUpdate(report, 1, (_, n) => n + 1);
            _logger.LogDebug("ERCOT {Unit}: deferred ({Why})", unit.DisplayName, w.Blackout ? "blackout hour" : "run soft cap");
            return;
        }

        if (unit.Kind == ErcotUnitKind.ListFailed)
        {
            await RecordRunFailureAsync(unit.Key, unit.DisplayName, unit.FailureMessage ?? "the doc list failed", context, counters).ConfigureAwait(false);
            return;
        }

        using var unitCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, _guard.Token);
        if (_s.WorkUnitTimeoutSeconds > 0) unitCts.CancelAfter(TimeSpan.FromSeconds(_s.WorkUnitTimeoutSeconds));
        var ct = unitCts.Token;

        // 2. Idempotency: a completed key returns null and costs no request.
        LoadLogHandle? handle;
        try
        {
            handle = await _loadLog.BeginAsync(ErcotModule.Id, context.RunId, unit.Key, unit.DisplayName, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            counters.Failure(new FailedWorkUnit(unit.Key, unit.DisplayName, Redact(ex.Message), null));
            _logger.LogError("ERCOT {Unit}: failed to open the load log: {Message}", unit.DisplayName, Redact(ex.Message));
            return;
        }

        if (handle is null)
        {
            counters.Skip();
            return;
        }

        // 3. Read, verify, stage, apply once.
        try
        {
            var outcome = await _runner.ReadAsync(unit, w, ct).ConfigureAwait(false);
            await _loadLog.CompleteSuccessAsync(handle, outcome.Applied.Changed, CancellationToken.None).ConfigureAwait(false);
            counters.Success(outcome);
            foreach (var warning in outcome.Warnings)
                _logger.LogWarning("ERCOT {Unit}: {Warning}", unit.DisplayName, Redact(warning));
            _logger.LogInformation("ERCOT {Unit}: {Rows:N0} row(s) read; +{Inserted} ~{Updated} -{Tombstoned}", unit.DisplayName,
                outcome.RowsRead, outcome.Applied.Inserted, outcome.Applied.Updated, outcome.Applied.Tombstoned);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            var reason = context.RunDeadlineToken.IsCancellationRequested
                ? "Run deadline reached (Platform:RunDeadlineMinutes); unit cancelled"
                : "Run cancelled";
            await TryFailAsync(handle, reason).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException ex) when (_guard.IsTripped)
        {
            var reason = $"Stopped before completion: {_guard.Reason}";
            counters.Failure(new FailedWorkUnit(unit.Key, unit.DisplayName, reason, Redact(ex.ToString())));
            await TryFailAsync(handle, reason).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            var reason = unitCts.IsCancellationRequested
                ? $"Work unit timed out after {_s.WorkUnitTimeoutSeconds}s (WorkUnitTimeoutSeconds)"
                : "Cancelled before completion";
            counters.Failure(new FailedWorkUnit(unit.Key, unit.DisplayName, reason, Redact(ex.ToString())));
            await TryFailAsync(handle, reason).ConfigureAwait(false);
            _logger.LogWarning("ERCOT {Unit}: {Reason}", unit.DisplayName, reason);
        }
        catch (Exception ex)
        {
            var message = Redact(ex.Message);
            counters.Failure(new FailedWorkUnit(unit.Key, unit.DisplayName, message, Redact(ex.ToString())));
            await TryFailAsync(handle, message).ConfigureAwait(false);
            _logger.LogError("ERCOT {Unit} failed: {Message}", unit.DisplayName, message);

            switch (ex)
            {
                case ErcotRunStopException:
                    _guard.Trip(message);
                    break;
                case ErcotReportStopException:
                    reportStops.TryAdd(StopKey(unit), message);
                    break;
            }
        }
    }

    /// <summary>A failure that is not a unit's own (doc list failed, circuit open): one load-log row, closed failed.</summary>
    private async Task RecordRunFailureAsync(string key, string display, string message, LoaderRunContext context, Counters counters)
    {
        message = Redact(message);
        counters.Failure(new FailedWorkUnit(key, display, message, null));
        _logger.LogError("ERCOT {Unit}: {Message}", display, message);
        try
        {
            var handle = await _loadLog.BeginAsync(ErcotModule.Id, context.RunId, key, display, CancellationToken.None).ConfigureAwait(false);
            if (handle is not null) await TryFailAsync(handle, message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError("ERCOT {Unit}: could not record the failure in the load log: {Error}", display, Redact(ex.Message));
        }
    }

    private async Task TryFailAsync(LoadLogHandle handle, string message)
    {
        try
        {
            await _loadLog.CompleteFailureAsync(handle, message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError("ERCOT: failed to close load log {Id} as failure: {Error}", handle.LoadLogId, Redact(ex.Message));
        }
    }

    private string Redact(string? text) => ErcotHttp.Redact(text, _s);

    /// <summary>
    /// What a report stop (a 404, a dashboard 403/429) blocks: the report, or for the corrections report
    /// one ENDPOINT (<c>corrections/rtm_price_corrections_splmp</c>), so an unverified <c>_eblmp</c>/<c>_splmp</c>
    /// path can never block the confirmed <c>_spp</c> ones.
    /// </summary>
    internal static string StopKey(ErcotWorkUnit unit) =>
        unit.Endpoint is { } e ? $"{unit.Report.Name}/{e.Name}" : unit.Report.Name;

    private sealed class Counters
    {
        private int _succeeded, _skipped, _failed, _captured;
        private long _rows, _changed;
        private readonly ConcurrentQueue<FailedWorkUnit> _failedUnits = new();

        public int Failed => Volatile.Read(ref _failed);

        public void Skip() => Interlocked.Increment(ref _skipped);

        public void Success(ErcotUnitOutcome outcome)
        {
            Interlocked.Increment(ref _succeeded);
            Interlocked.Add(ref _rows, outcome.RowsRead);
            Interlocked.Add(ref _changed, outcome.Applied.Changed);
        }

        public void Failure(FailedWorkUnit detail)
        {
            Interlocked.Increment(ref _failed);
            if (Interlocked.Increment(ref _captured) <= LoaderRunResult.MaxFailedUnitsRetained)
                _failedUnits.Enqueue(detail);
        }

        public LoaderRunResult Result(TimeSpan elapsed) => new()
        {
            LoaderId = ErcotModule.Id,
            Success = Failed == 0,
            WorkUnitsTotal = _succeeded + _skipped + _failed,
            WorkUnitsSucceeded = _succeeded,
            WorkUnitsSkipped = _skipped,
            WorkUnitsFailed = _failed,
            RecordsProcessed = (int)Math.Min(int.MaxValue, Interlocked.Read(ref _changed)),
            FailedUnits = _failedUnits.ToArray(),
            Duration = elapsed
        };
    }
}
