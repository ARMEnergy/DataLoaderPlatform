using System.Diagnostics;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Concurrency;
using Microsoft.Extensions.Logging;

namespace DataLoader.Hyperion;

/// <summary>Marker so the module can enumerate its per-endpoint pipelines in the shared container.</summary>
internal interface IHyperionPipeline : ILoaderPipeline
{
    string EndpointName { get; }
}

/// <summary>
/// One endpoint's ETL loop.
///
/// <para>
/// <b>Why not <c>LoaderPipelineBase</c>.</b> That base reads a whole unit, then writes it once.
/// A ProductionByWell month is up to ~1M rows and a ShortTermForecast vintage month ~760k, so
/// this loop (modelled on NUCORE's) keeps the same structure - idempotency through
/// <see cref="ILoadLogRepository"/>, bounded concurrency through <see cref="ParallelRunner"/>,
/// a per-unit timeout, counters - but streams each unit to the sink in batches.
/// </para>
/// </summary>
internal sealed class HyperionPipeline : IHyperionPipeline
{
    private readonly HyperionEndpoint _endpoint;
    private readonly IWorkUnitProvider<HyperionWorkUnit> _units;
    private readonly HyperionSourceReader _reader;
    private readonly Core.Abstractions.ISink<HyperionRow> _sink;
    private readonly ILoadLogRepository _loadLog;
    private readonly HyperionSettings _settings;
    private readonly ILogger _logger;

    public HyperionPipeline(
        HyperionEndpoint endpoint,
        IWorkUnitProvider<HyperionWorkUnit> units,
        HyperionSourceReader reader,
        Core.Abstractions.ISink<HyperionRow> sink,
        ILoadLogRepository loadLog,
        HyperionSettings settings,
        ILogger logger)
    {
        _endpoint = endpoint;
        _units = units;
        _reader = reader;
        _sink = sink;
        _loadLog = loadLog;
        _settings = settings;
        _logger = logger;
    }

    public string EndpointName => _endpoint.Name;

    public async Task<LoaderRunResult> ExecuteAsync(LoaderRunContext context)
    {
        var sw = Stopwatch.StartNew();

        IReadOnlyList<HyperionWorkUnit> units;
        try
        {
            units = await _units.GetWorkUnitsAsync(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var message = HyperionHttp.Redact(ex.Message, _settings.AccessKey);
            _logger.LogError("Hyperion {Endpoint}: failed to enumerate work units: {Message}", _endpoint.Name, message);
            return LoaderRunResult.Failed(HyperionModule.Id, $"{_endpoint.Name}: {message}", sw.Elapsed);
        }

        if (units.Count == 0)
        {
            // Normal outside the endpoint's hours (before EarliestHourCentral, or after the
            // intraday window) - logged, not a failure.
            _logger.LogInformation("Hyperion {Endpoint}: no work units this run", _endpoint.Name);
            return new LoaderRunResult { LoaderId = HyperionModule.Id, Success = true, Duration = sw.Elapsed };
        }

        var counters = new Counters();

        await ParallelRunner.RunAsync(
            units,
            Math.Max(1, _settings.MaxConcurrentWorkUnits),
            (unit, ct) => ProcessOneAsync(unit, context, counters, ct),
            context.CancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Hyperion {Endpoint}: {Total} unit(s) - {OK} ok, {Skip} skipped, {Fail} failed; " +
            "{Read} row(s) read, {Changed} changed, {Empty} empty read(s) in {Elapsed}",
            _endpoint.Name, units.Count, counters.Succeeded, counters.Skipped, counters.Failed,
            counters.RowsRead, counters.RowsChanged, counters.EmptyReads, sw.Elapsed);

        return new LoaderRunResult
        {
            LoaderId = HyperionModule.Id,
            Success = counters.Failed == 0,
            WorkUnitsTotal = units.Count,
            WorkUnitsSucceeded = counters.Succeeded,
            WorkUnitsSkipped = counters.Skipped,
            WorkUnitsFailed = counters.Failed,
            RecordsProcessed = counters.RowsChanged,
            FailedUnits = counters.FailedUnits,
            Duration = sw.Elapsed
        };
    }

    private async Task ProcessOneAsync(
        HyperionWorkUnit unit, LoaderRunContext context, Counters counters, CancellationToken ct)
    {
        using var unitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_settings.WorkUnitTimeoutSeconds > 0)
            unitCts.CancelAfter(TimeSpan.FromSeconds(_settings.WorkUnitTimeoutSeconds));
        var unitCt = unitCts.Token;

        // 1. Idempotency: a unit whose key is already recorded done costs nothing - no request.
        LoadLogHandle? handle;
        try
        {
            handle = await _loadLog
                .BeginAsync(HyperionModule.Id, context.RunId, unit.Key, unit.DisplayName, unitCt)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            counters.IncrementFailed(new FailedWorkUnit(unit.Key, unit.DisplayName, ex.Message, ex.ToString()));
            _logger.LogError(ex, "Hyperion {Endpoint}: failed to open load log for {Unit}", _endpoint.Name, unit.DisplayName);
            return;
        }

        if (handle is null)
        {
            counters.IncrementSkipped();
            _logger.LogDebug("Hyperion {Endpoint}: skipping {Unit} - already loaded", _endpoint.Name, unit.DisplayName);
            return;
        }

        try
        {
            // 2. Read -> validate -> merge, in batches.
            var result = await _reader.ReadAsync(unit, _sink.WriteAsync, unitCt).ConfigureAwait(false);

            if (result.EmptyRead)
                _logger.LogDebug("Hyperion {Endpoint}: {Unit} returned no rows (allowed for this unit)",
                    _endpoint.Name, unit.DisplayName);

            // RecordsProcessed is rows CHANGED (the merge procs' @@ROWCOUNT); 0 is a healthy re-read.
            await _loadLog.CompleteSuccessAsync(handle, result.RowsChanged, unitCt).ConfigureAwait(false);
            counters.IncrementSucceeded(result);
        }
        catch (OperationCanceledException ex) when (!context.CancellationToken.IsCancellationRequested)
        {
            var reason = unitCts.IsCancellationRequested
                ? $"Work unit timed out after {_settings.WorkUnitTimeoutSeconds}s (WorkUnitTimeoutSeconds)"
                : ex.InnerException is TimeoutException
                    ? "HTTP attempt timed out (HttpTimeoutSeconds); the work unit budget was not reached"
                    : "Cancelled before completion (not the work unit budget)";
            counters.IncrementFailed(new FailedWorkUnit(unit.Key, unit.DisplayName, reason, ex.ToString()));
            await TryFailAsync(handle, reason).ConfigureAwait(false);
            _logger.LogWarning("Hyperion {Endpoint}: {Unit}: {Reason}", _endpoint.Name, unit.DisplayName, reason);
        }
        catch (OperationCanceledException)
        {
            var reason = context.RunDeadlineToken.IsCancellationRequested
                ? "Run deadline reached (Platform:RunDeadlineMinutes); unit cancelled"
                : "Run cancelled";
            await TryFailAsync(handle, reason).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            var message = HyperionHttp.Redact(ex.Message, _settings.AccessKey);
            counters.IncrementFailed(new FailedWorkUnit(unit.Key, unit.DisplayName, message,
                HyperionHttp.Redact(ex.ToString(), _settings.AccessKey)));
            await TryFailAsync(handle, message).ConfigureAwait(false);
            _logger.LogError("Hyperion {Endpoint}: {Unit} failed - {Message}", _endpoint.Name, unit.DisplayName, message);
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
            _logger.LogError(ex, "Hyperion {Endpoint}: failed to close load log {Id} as failure",
                _endpoint.Name, handle.LoadLogId);
        }
    }

    private sealed class Counters
    {
        private int _succeeded, _skipped, _failed, _rowsRead, _rowsChanged, _emptyReads;
        private readonly System.Collections.Concurrent.ConcurrentQueue<FailedWorkUnit> _failedUnits = new();

        public int Succeeded => _succeeded;
        public int Skipped => _skipped;
        public int Failed => _failed;
        public int RowsRead => _rowsRead;
        public int RowsChanged => _rowsChanged;
        public int EmptyReads => _emptyReads;
        public IReadOnlyList<FailedWorkUnit> FailedUnits => _failedUnits.ToArray();

        public void IncrementSucceeded(HyperionReadResult result)
        {
            Interlocked.Increment(ref _succeeded);
            Interlocked.Add(ref _rowsRead, result.RowsRead);
            Interlocked.Add(ref _rowsChanged, result.RowsChanged);
            if (result.EmptyRead) Interlocked.Increment(ref _emptyReads);
        }

        public void IncrementSkipped() => Interlocked.Increment(ref _skipped);

        public void IncrementFailed(FailedWorkUnit unit)
        {
            Interlocked.Increment(ref _failed);
            if (_failedUnits.Count < LoaderRunResult.MaxFailedUnitsRetained) _failedUnits.Enqueue(unit);
        }
    }
}
