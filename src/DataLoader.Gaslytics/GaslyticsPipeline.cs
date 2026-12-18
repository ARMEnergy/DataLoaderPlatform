using System.Collections.Concurrent;
using System.Diagnostics;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Concurrency;
using Microsoft.Extensions.Logging;

namespace DataLoader.Gaslytics;

/// <summary>Marker so the module can enumerate its per-endpoint pipelines in the shared DI container.</summary>
internal interface IGaslyticsPipeline : ILoaderPipeline
{
    GaslyticsEndpoint Endpoint { get; }
}

/// <summary>
/// One endpoint's streaming ETL loop (design §6.1, §6.2).
///
/// <para><b>Why not <c>LoaderPipelineBase</c>.</b> It reads a whole unit and then writes once; one
/// pipeline-flows day is ~105k rows (~13 MB of JSON per 10k-row page). Here a unit stages page by
/// page and applies once (P1), so memory stays at one page per concurrent unit. The structure is
/// the base's: idempotency through <see cref="ILoadLogRepository"/>, bounded concurrency through
/// <see cref="ParallelRunner"/>, a per-unit timeout, counters.</para>
///
/// <para><b>Deferral (P3, §4.5).</b> A deferrable unit is not started once the run has SENT
/// <c>RunRequestSoftCap</c> requests; a fill unit also not once today's ledger has reached
/// <c>BackfillStopAtRequests</c>. A deferred unit opens no load-log row and is not a failure: its key
/// stays open for a later slot. A unit that has started always finishes.</para>
///
/// <para><b>Stops (§3).</b> A unit that hits a run-stop status trips <see cref="GaslyticsRunGuard"/>;
/// one that hits an endpoint-stop status (404, entitlement 403) cancels this pipeline only. Units not
/// yet started then never start: no request, no load-log row.</para>
/// </summary>
internal sealed class GaslyticsPipeline : IGaslyticsPipeline
{
    private static readonly string[] AggregateFrequencies = GaslyticsDescriptors.FlowAggregateFrequencies.ToArray();

    private readonly GaslyticsWorkUnitProvider _provider;
    private readonly GaslyticsSourceReader _reader;
    private readonly GaslyticsProbe? _probe;
    private readonly GaslyticsLoadHistory? _history;
    private readonly GaslyticsRequestMeter _meter;
    private readonly GaslyticsRunGuard _runGuard;
    private readonly ILoadLogRepository _loadLog;
    private readonly GaslyticsSettings _settings;
    private readonly ILogger _logger;

    public GaslyticsPipeline(
        GaslyticsEndpoint endpoint,
        GaslyticsWorkUnitProvider provider,
        GaslyticsSourceReader reader,
        GaslyticsProbe? probe,
        GaslyticsLoadHistory? history,
        GaslyticsRequestMeter meter,
        GaslyticsRunGuard runGuard,
        ILoadLogRepository loadLog,
        GaslyticsSettings settings,
        ILogger logger)
    {
        Endpoint = endpoint;
        _provider = provider;
        _reader = reader;
        _probe = probe;
        _history = history;
        _meter = meter;
        _runGuard = runGuard;
        _loadLog = loadLog;
        _settings = settings;
        _logger = logger;
    }

    public GaslyticsEndpoint Endpoint { get; }

    public async Task<LoaderRunResult> ExecuteAsync(LoaderRunContext context)
    {
        var sw = Stopwatch.StartNew();
        var counters = new Counters();
        var windows = new GaslyticsWindows(_settings, context);

        // Cancelled by the run (deadline, Ctrl+C), by the run guard (a run stop), or by this
        // endpoint's own stop (404 / entitlement 403).
        using var endpointStop = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.CancellationToken, _runGuard.Token, endpointStop.Token);
        string? endpointStopReason = null;

        List<GaslyticsWorkUnit> units;
        try
        {
            units = await BuildUnitsAsync(windows, counters, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var message = Redact(ex.Message);
            if (ex is GaslyticsRunStopException) _runGuard.Trip(message);
            _logger.LogError("Gaslytics {Endpoint}: failed to build work units: {Message}", Endpoint.Name, message);
            return LoaderRunResult.Failed(GaslyticsModule.Id, $"{Endpoint.Name}: {message}", sw.Elapsed);
        }

        if (units.Count == 0)
        {
            _logger.LogWarning("Gaslytics {Endpoint}: no work units this run", Endpoint.Name);
            return Result(counters, sw.Elapsed);
        }

        _logger.LogInformation(
            "Gaslytics {Endpoint}: {Count} unit(s) ({Tiers}); max concurrency {Concurrency}",
            Endpoint.Name, units.Count,
            string.Join(", ", units.GroupBy(u => u.Tier).Select(g => $"{g.Key} {g.Count()}")),
            _settings.MaxConcurrentWorkUnits);

        try
        {
            await ParallelRunner.RunAsync(
                units,
                Math.Max(1, _settings.MaxConcurrentWorkUnits),
                (unit, ct) => ProcessOneAsync(unit, windows, context, counters, ct, reason =>
                {
                    if (Interlocked.CompareExchange(ref endpointStopReason, reason, null) is null)
                        endpointStop.Cancel();
                }),
                linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            // A run or endpoint stop: units still waiting for a slot never started. Those already
            // running have finished (Task.WhenAll waits for them) and are counted.
        }

        var notStarted = units.Count - counters.Attempted;
        if (endpointStopReason is not null)
            _logger.LogError("Gaslytics {Endpoint}: endpoint STOPPED ({Reason}); {NotStarted} unit(s) not started",
                Endpoint.Name, endpointStopReason, notStarted);
        else if (_runGuard.IsTripped && notStarted > 0)
            _logger.LogError("Gaslytics {Endpoint}: run STOPPED ({Reason}); {NotStarted} unit(s) not started",
                Endpoint.Name, _runGuard.Reason, notStarted);

        _logger.LogInformation(
            "Gaslytics {Endpoint}: {Total} unit(s) - {OK} ok, {Skip} skipped, {Fail} failed, {Deferred} deferred, " +
            "{NotStarted} not started; {Read:N0} row(s) read, {Inserted:N0} inserted, {Updated:N0} updated, " +
            "{Tombstoned:N0} tombstoned; {Requests} request(s) this run so far; {Elapsed}",
            Endpoint.Name, units.Count, counters.Succeeded, counters.Skipped, counters.Failed, counters.Deferred,
            notStarted, counters.RowsRead, counters.Inserted, counters.Updated, counters.Tombstoned,
            _meter.RequestsThisRun, sw.Elapsed);

        var result = Result(counters, sw.Elapsed);
        if (endpointStopReason is null) return result;

        return new LoaderRunResult
        {
            LoaderId = result.LoaderId,
            Success = false,
            WorkUnitsTotal = result.WorkUnitsTotal,
            WorkUnitsSucceeded = result.WorkUnitsSucceeded,
            WorkUnitsSkipped = result.WorkUnitsSkipped,
            WorkUnitsFailed = result.WorkUnitsFailed,
            RecordsProcessed = result.RecordsProcessed,
            FailedUnits = result.FailedUnits,
            ErrorMessage = $"{Endpoint.Name} stopped: {endpointStopReason}",
            Duration = result.Duration
        };
    }

    /// <summary>Probes and history first (flows only), then the pure provider.</summary>
    private async Task<List<GaslyticsWorkUnit>> BuildUnitsAsync(GaslyticsWindows windows, Counters counters, CancellationToken ct)
    {
        switch (Endpoint.Kind)
        {
            case GaslyticsEndpointKind.DemandForecast:
                return _provider.BuildForecast(windows);

            case GaslyticsEndpointKind.MarketBalances:
                return _provider.BuildBalances(windows);

            case GaslyticsEndpointKind.PipelineFlows:
                break;

            default:
                throw new InvalidOperationException($"Unknown endpoint kind {Endpoint.Kind}.");
        }

        var history = _history is not null
            ? await _history.ReadAsync(ct).ConfigureAwait(false)
            : GaslyticsHistory.Unavailable;

        // VendorMin only when Fill or Audit units can be built (§4.1). A failed probe builds neither
        // and is recorded as a FAILED UNIT (like aggregate discovery), so the run's status, the
        // failure email and the watchdog see that the fill and the audit stopped. The tiers that do
        // not depend on VendorMin still run.
        DateTime? vendorMin = null;
        var wantFill = _settings.FillSettledZone && history.Available;
        var wantAudit = windows.DailyPass && _settings.AuditCycleDays > 0;
        if (_probe is not null && (wantFill || wantAudit))
        {
            try
            {
                vendorMin = await _probe.VendorMinAsync(windows.Today, ct).ConfigureAwait(false);
                _logger.LogInformation("Gaslytics {Endpoint}: VendorMin {VendorMin}", Endpoint.Name,
                    vendorMin is { } v ? GaslyticsTime.Iso(v) : "(none)");
            }
            catch (GaslyticsRunStopException) { throw; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var message = Redact(ex.Message);
                counters.Failure(new FailedWorkUnit(
                    $"{GaslyticsDescriptors.FlowsName};vendormin",
                    $"{GaslyticsDescriptors.FlowsName} VendorMin probe", message, null));
                _logger.LogError("Gaslytics {Endpoint}: VendorMin probe failed ({Error}); no Fill or Audit units this run",
                    Endpoint.Name, message);
            }
        }

        // Aggregate discovery in the daily pass. If it fails, the aggregate units fail: there is
        // no fallback to a computed calendar (§4.1). The other tiers still run.
        Dictionary<string, IReadOnlyList<DateTime>>? aggregates = null;
        if (_probe is not null && windows.DailyPass)
        {
            aggregates = new Dictionary<string, IReadOnlyList<DateTime>>(StringComparer.Ordinal);
            foreach (var frequency in AggregateFrequencies)
            {
                try
                {
                    aggregates[frequency] = await _probe.DiscoverAggregatesAsync(frequency, ct).ConfigureAwait(false);
                }
                catch (GaslyticsRunStopException) { throw; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var message = Redact(ex.Message);
                    counters.Failure(new FailedWorkUnit(
                        $"{GaslyticsDescriptors.FlowsName};discovery;freq={frequency}",
                        $"{GaslyticsDescriptors.FlowsName} {frequency} aggregate discovery", message, null));
                    _logger.LogError("Gaslytics {Endpoint}: {Frequency} aggregate discovery failed ({Error}); its " +
                                     "aggregate units fail this run", Endpoint.Name, frequency, message);
                }
            }
        }

        return _provider.BuildFlows(windows, new GaslyticsFlowsInputs(history, vendorMin, aggregates));
    }

    private async Task ProcessOneAsync(
        GaslyticsWorkUnit unit, GaslyticsWindows windows, LoaderRunContext context, Counters counters,
        CancellationToken ct, Action<string> stopEndpoint)
    {
        counters.Attempt();

        // 1. Deferral, before anything is opened (§4.5).
        if (unit.Deferrable && ShouldDefer(unit, out var why))
        {
            counters.Defer();
            _logger.LogDebug("Gaslytics {Unit}: deferred ({Why})", unit.DisplayName, why);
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
            handle = await _loadLog.BeginAsync(GaslyticsModule.Id, context.RunId, unit.Key, unit.DisplayName, unitCt)
                                   .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            counters.Failure(new FailedWorkUnit(unit.Key, unit.DisplayName, ex.Message, ex.ToString()));
            _logger.LogError(ex, "Gaslytics {Unit}: failed to open the load log", unit.DisplayName);
            return;
        }

        if (handle is null)
        {
            counters.Skip();
            return;
        }

        // 3. Read every page into the stage, verify, apply once.
        try
        {
            var outcome = await _reader.ReadAsync(unit, windows, unitCt).ConfigureAwait(false);

            // RecordsProcessed = CHANGES (inserted + updated + tombstoned): a healthy re-read is 0.
            await _loadLog.CompleteSuccessAsync(handle, outcome.Applied.Changed, CancellationToken.None).ConfigureAwait(false);
            counters.Success(outcome);
            _logger.LogDebug(
                "Gaslytics {Unit}: {Rows:N0} row(s) in {Pages} page(s); +{Inserted} ~{Updated} -{Tombstoned}",
                unit.DisplayName, outcome.RowsRead, outcome.Pages, outcome.Applied.Inserted, outcome.Applied.Updated,
                outcome.Applied.Tombstoned);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            var reason = context.RunDeadlineToken.IsCancellationRequested
                ? "Run deadline reached (Platform:RunDeadlineMinutes); unit cancelled"
                : "Run cancelled";
            await TryFailAsync(handle, reason).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // A run or endpoint stop reached this unit mid-read. Nothing was applied.
            var reason = $"Stopped before completion: {_runGuard.Reason ?? "endpoint stopped"}";
            counters.Failure(new FailedWorkUnit(unit.Key, unit.DisplayName, reason, ex.ToString()));
            await TryFailAsync(handle, reason).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            var reason = unitCts.IsCancellationRequested
                ? $"Work unit timed out after {_settings.WorkUnitTimeoutSeconds}s (WorkUnitTimeoutSeconds)"
                : "Cancelled before completion (not the work unit budget)";
            counters.Failure(new FailedWorkUnit(unit.Key, unit.DisplayName, reason, ex.ToString()));
            await TryFailAsync(handle, reason).ConfigureAwait(false);
            _logger.LogWarning("Gaslytics {Unit}: {Reason}", unit.DisplayName, reason);
        }
        catch (Exception ex)
        {
            var message = Redact(ex.Message);
            counters.Failure(new FailedWorkUnit(unit.Key, unit.DisplayName, message, Redact(ex.ToString())));
            await TryFailAsync(handle, message).ConfigureAwait(false);
            _logger.LogError("Gaslytics {Unit} failed: {Message}", unit.DisplayName, message);

            switch (ex)
            {
                case GaslyticsRunStopException:
                    _runGuard.Trip(message);
                    break;
                case GaslyticsEndpointStopException:
                    stopEndpoint(message);
                    break;
            }
        }
    }

    private bool ShouldDefer(GaslyticsWorkUnit unit, out string why)
    {
        var sent = _meter.RequestsThisRun;
        if (sent >= _settings.RunRequestSoftCap)
        {
            why = $"{sent} request(s) sent this run, soft cap {_settings.RunRequestSoftCap}";
            return true;
        }

        var ledger = _meter.LedgerUsed;
        if (unit.IsFill && ledger >= _settings.BackfillStopAtRequests)
        {
            why = $"today's ledger at {ledger}, fill stops at {_settings.BackfillStopAtRequests}";
            return true;
        }

        why = string.Empty;
        return false;
    }

    private async Task TryFailAsync(LoadLogHandle handle, string message)
    {
        try
        {
            await _loadLog.CompleteFailureAsync(handle, message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gaslytics {Endpoint}: failed to close load log {Id} as failure", Endpoint.Name, handle.LoadLogId);
        }
    }

    private string Redact(string? text) => GaslyticsHttp.Redact(text, _settings.BasicCredential);

    private static LoaderRunResult Result(Counters c, TimeSpan elapsed) => new()
    {
        LoaderId = GaslyticsModule.Id,
        Success = c.Failed == 0,
        // Deferred units are neither done nor failed; they are left out of the totals and logged.
        WorkUnitsTotal = c.Succeeded + c.Skipped + c.Failed,
        WorkUnitsSucceeded = c.Succeeded,
        WorkUnitsSkipped = c.Skipped,
        WorkUnitsFailed = c.Failed,
        RecordsProcessed = c.Changed,
        FailedUnits = c.FailedUnits,
        Duration = elapsed
    };

    private sealed class Counters
    {
        private int _attempted, _succeeded, _skipped, _failed, _deferred, _captured;
        private long _rowsRead, _inserted, _updated, _tombstoned;
        private readonly ConcurrentQueue<FailedWorkUnit> _failedUnits = new();

        public int Attempted => Volatile.Read(ref _attempted);
        public int Succeeded => Volatile.Read(ref _succeeded);
        public int Skipped => Volatile.Read(ref _skipped);
        public int Failed => Volatile.Read(ref _failed);
        public int Deferred => Volatile.Read(ref _deferred);
        public long RowsRead => Interlocked.Read(ref _rowsRead);
        public long Inserted => Interlocked.Read(ref _inserted);
        public long Updated => Interlocked.Read(ref _updated);
        public long Tombstoned => Interlocked.Read(ref _tombstoned);
        public int Changed => (int)Math.Min(int.MaxValue, Inserted + Updated + Tombstoned);
        public IReadOnlyList<FailedWorkUnit> FailedUnits => _failedUnits.ToArray();

        public void Attempt() => Interlocked.Increment(ref _attempted);
        public void Skip() => Interlocked.Increment(ref _skipped);
        public void Defer() => Interlocked.Increment(ref _deferred);

        public void Success(GaslyticsUnitOutcome outcome)
        {
            Interlocked.Increment(ref _succeeded);
            Interlocked.Add(ref _rowsRead, outcome.RowsRead);
            Interlocked.Add(ref _inserted, outcome.Applied.Inserted);
            Interlocked.Add(ref _updated, outcome.Applied.Updated);
            Interlocked.Add(ref _tombstoned, outcome.Applied.Tombstoned);
        }

        public void Failure(FailedWorkUnit detail)
        {
            Interlocked.Increment(ref _failed);
            if (Interlocked.Increment(ref _captured) <= LoaderRunResult.MaxFailedUnitsRetained)
                _failedUnits.Enqueue(detail);
        }
    }
}
