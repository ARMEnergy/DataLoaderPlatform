using System.Diagnostics;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Concurrency;
using Microsoft.Extensions.Logging;

namespace DataLoader.NUCORE;

/// <summary>
/// Marker so <see cref="NucoreModule.RunAsync"/> can enumerate the per-endpoint pipelines
/// without their generics colliding with another loader's registrations in the shared DI
/// container.
/// </summary>
internal interface INucorePipeline : ILoaderPipeline
{
    /// <summary>The endpoint name, matched case-insensitively against <c>EnabledEndpoints</c>.</summary>
    string EndpointName { get; }
}

/// <summary>
/// One endpoint's ETL loop.
///
/// <para>
/// <b>Why this does not use <c>LoaderPipelineBase</c>.</b> That base implements read-all →
/// transform-all → write-once, which is the right shape for most loaders here and the wrong
/// one for this vendor: a single <c>Volatilities</c> day is 147,908 rows, and
/// <c>PositionDetails</c> is 2,468,453 rows across its trade months. Materialising a unit's
/// rows before writing would mean millions of row objects in memory, times
/// <c>MaxConcurrentWorkUnits</c>. So the loop is written out here with the same structure -
/// idempotency via <see cref="ILoadLogRepository"/>, bounded concurrency via
/// <see cref="ParallelRunner"/>, per-unit timeout, counters - but the body streams and
/// merges in batches.
/// </para>
/// </summary>
internal sealed class NucorePipeline : INucorePipeline
{
    private readonly NucoreEndpoint _endpoint;
    private readonly NucoreWorkUnitProvider _units;
    private readonly NucoreSourceReader _reader;
    private readonly NucoreTableSink _sink;
    private readonly NucoreWatermarkStore _watermarks;
    private readonly ILoadLogRepository _loadLog;
    private readonly NucoreSettings _settings;
    private readonly ILogger _logger;
    private readonly string _loaderId;
    private readonly NucoreYieldGate? _yieldGate;

    /// <param name="loaderId">
    /// The loader the load-log rows are recorded under: <see cref="NucoreModule.Id"/> for the daily
    /// run, <see cref="NucoreIntradayModule.Id"/> for the intraday one. ⚠ Load-bearing:
    /// <c>core.usp_BeginLoadLog</c> decides "already loaded" on (loader, key), so this is what keeps
    /// an intraday success from making the daily run skip a unit.
    /// </param>
    /// <param name="yieldGate">
    /// Intraday only: asked before every unit, so the run stops as soon as the daily run starts.
    /// Null for the daily run, which never yields.
    /// </param>
    public NucorePipeline(
        NucoreEndpoint endpoint,
        NucoreWorkUnitProvider units,
        NucoreSourceReader reader,
        NucoreTableSink sink,
        NucoreWatermarkStore watermarks,
        ILoadLogRepository loadLog,
        NucoreSettings settings,
        ILogger logger,
        string loaderId = NucoreModule.Id,
        NucoreYieldGate? yieldGate = null)
    {
        _endpoint = endpoint;
        _units = units;
        _reader = reader;
        _sink = sink;
        _watermarks = watermarks;
        _loadLog = loadLog;
        _settings = settings;
        _logger = logger;
        _loaderId = loaderId;
        _yieldGate = yieldGate;
    }

    public string EndpointName => _endpoint.Name;

    /// <summary>The endpoint's reader, which the intraday loader also uses to probe for the System Date.</summary>
    internal NucoreSourceReader Reader => _reader;

    public async Task<LoaderRunResult> ExecuteAsync(LoaderRunContext context)
    {
        var sw = Stopwatch.StartNew();

        IReadOnlyList<NucoreWorkUnit> units;
        try
        {
            // ⚠ A failed probe fails the endpoint. Falling back to a fixed horizon would
            // silently stop loading every flow date past it.
            DateTime? horizon = null;
            if (_endpoint.ForwardHorizonFromVendor && !NucoreWorkUnitProvider.HasExplicitWindow(context))
            {
                horizon = await _reader.ProbeLatestDateAsync(NucoreTime.Today(), context.CancellationToken)
                                       .ConfigureAwait(false);
                _logger.LogInformation(
                    "NUCORE {Endpoint}: vendor's latest {DateColumn} is {Horizon}",
                    _endpoint.Name, _endpoint.DateColumn,
                    horizon?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "(none after today)");
            }

            units = await _units.GetWorkUnitsAsync(context, horizon).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NUCORE {Endpoint}: failed to enumerate work units", _endpoint.Name);
            return LoaderRunResult.Failed(_loaderId, NucoreHttp.Redact(ex.Message), sw.Elapsed);
        }

        return await ExecuteUnitsAsync(units, context, sw).ConfigureAwait(false);
    }

    /// <summary>
    /// Processes units that were enumerated elsewhere: by <see cref="ExecuteAsync"/> for the daily
    /// run, and by <see cref="NucoreIntradayModule"/> from the detected System Date for the intraday one.
    /// </summary>
    internal async Task<LoaderRunResult> ExecuteUnitsAsync(
        IReadOnlyList<NucoreWorkUnit> units, LoaderRunContext context, Stopwatch? stopwatch = null)
    {
        var sw = stopwatch ?? Stopwatch.StartNew();

        if (units.Count == 0)
        {
            _logger.LogWarning("NUCORE {Endpoint}: no work units to process", _endpoint.Name);
            return new LoaderRunResult { LoaderId = _loaderId, Success = true, Duration = sw.Elapsed };
        }

        var counters = new Counters();

        await ParallelRunner.RunAsync(
            units,
            _settings.MaxConcurrentWorkUnits,
            (unit, ct) => ProcessOneAsync(unit, context, counters, ct),
            context.CancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "NUCORE {Endpoint}: {Total} unit(s) - {OK} ok, {Skip} skipped, {Fail} failed, {Yielded} not loaded " +
            "because the daily run started; {Read} row(s) read, {Changed} changed, {Empty} empty read(s) in {Elapsed}",
            _endpoint.Name, units.Count, counters.Succeeded, counters.Skipped, counters.Failed, counters.Yielded,
            counters.RowsRead, counters.RowsChanged, counters.EmptyReads, sw.Elapsed);

        return new LoaderRunResult
        {
            LoaderId = _loaderId,
            Success = counters.Failed == 0,
            WorkUnitsTotal = units.Count,
            WorkUnitsSucceeded = counters.Succeeded,
            WorkUnitsSkipped = counters.Skipped + counters.Yielded,
            WorkUnitsFailed = counters.Failed,
            RecordsProcessed = counters.RowsChanged,
            // A yield is not a failure, but the run did less than asked, so it says so. A success
            // with a message is what the failure-streak rule treats as neutral.
            ErrorMessage = counters.Yielded > 0
                ? $"{_endpoint.Name}: stopped early, the daily NUCORE run started ({counters.Yielded} unit(s) not loaded)"
                : null,
            Duration = sw.Elapsed
        };
    }

    private async Task ProcessOneAsync(
        NucoreWorkUnit unit, LoaderRunContext context, Counters counters, CancellationToken ct)
    {
        using var unitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_settings.WorkUnitTimeoutSeconds > 0)
            unitCts.CancelAfter(TimeSpan.FromSeconds(_settings.WorkUnitTimeoutSeconds));
        var unitCt = unitCts.Token;

        // 0. Intraday only: stop as soon as the daily run is seen. Asked before the load-log row
        //    opens, so a unit that never started leaves no row behind.
        if (_yieldGate is not null)
        {
            bool yield;
            try
            {
                yield = await _yieldGate.ShouldYieldAsync(unitCt).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                counters.IncrementFailed();
                _logger.LogError(ex, "NUCORE {Endpoint}: could not check whether the daily run is going; " +
                                     "{Unit} not attempted", _endpoint.Name, unit.DisplayName);
                return;
            }

            if (yield)
            {
                counters.IncrementYielded();
                return;
            }
        }

        // 1. Idempotency. A SETTLED unit whose key is already recorded returns null here and
        //    costs nothing further - no request at all. That is the whole mechanism behind
        //    not re-reading a full-history backfill every run.
        LoadLogHandle? handle;
        try
        {
            handle = await _loadLog
                .BeginAsync(_loaderId, context.RunId, unit.Key, unit.DisplayName, unitCt)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            counters.IncrementFailed();
            _logger.LogError(ex, "NUCORE {Endpoint}: failed to open load log for {Unit}",
                _endpoint.Name, unit.DisplayName);
            return;
        }

        if (handle is null)
        {
            counters.IncrementSkipped();
            _logger.LogDebug("NUCORE {Endpoint}: skipping {Unit} - already loaded",
                _endpoint.Name, unit.DisplayName);
            return;
        }

        try
        {
            // 2. The watermark, for the endpoint that cannot be asked for a date.
            DateTime? watermark = null;
            if (_endpoint.Partition == NucorePartition.TradeMonth && unit.TradeMonth is not null)
            {
                watermark = await _watermarks
                    .GetAsync(_endpoint, unit.TradeMonth, unitCt)
                    .ConfigureAwait(false);

                if (watermark is not null)
                    _logger.LogDebug(
                        "NUCORE {Endpoint}: {Unit} resuming after {Watermark:yyyy-MM-dd}",
                        _endpoint.Name, unit.DisplayName, watermark.Value);
            }

            // 3. Read → convert → merge, in batches.
            var result = await _reader
                .ReadAsync(unit, watermark, WriteBatchAsync, unitCt)
                .ConfigureAwait(false);

            if (result.EmptyRead)
                // A weekend, a holiday, a pre-history date, or a trade month with no
                // positions. The vendor signals all of these with HTTP 200 and zero rows,
                // and they are normal history - not failures.
                _logger.LogDebug("NUCORE {Endpoint}: {Unit} returned no rows (legitimate empty read)",
                    _endpoint.Name, unit.DisplayName);

            // RecordsProcessed is rows CHANGED, matching the merge procs' @@ROWCOUNT. Zero
            // is a healthy success on a re-merge where nothing moved.
            await _loadLog.CompleteSuccessAsync(handle, result.RowsChanged, unitCt).ConfigureAwait(false);
            counters.IncrementSucceeded(result);
        }
        catch (OperationCanceledException ex) when (!context.CancellationToken.IsCancellationRequested)
        {
            counters.IncrementFailed();

            // Two different failures arrive as the same exception type, and reporting both
            // as "timed out" sends the investigation to the wrong setting.
            var reason = unitCts.IsCancellationRequested
                ? $"Work unit timed out after {_settings.WorkUnitTimeoutSeconds}s (WorkUnitTimeoutSeconds)"
                : ex.InnerException is TimeoutException
                    ? "HTTP attempt timed out (HttpTimeoutSeconds); the work unit budget was not reached"
                    : "Cancelled before completion (not the work unit budget)";

            await TryFailAsync(handle, reason).ConfigureAwait(false);
            _logger.LogWarning("NUCORE {Endpoint}: {Unit}: {Reason}",
                _endpoint.Name, unit.DisplayName, reason);
        }
        catch (OperationCanceledException)
        {
            await TryFailAsync(handle, "Run cancelled").ConfigureAwait(false);
            throw;
        }
        catch (NucoreYieldException ex)
        {
            // Intraday only, and not a failure: a write was refused because the daily run has
            // started. The unit did not complete (a merge endpoint may have written earlier batches),
            // so the row is closed IsComplete = 0 and nothing reads the unit as loaded.
            counters.IncrementYielded();
            await TryFailAsync(handle, $"Not completed: {ex.Message}").ConfigureAwait(false);
            _logger.LogInformation("NUCORE {Endpoint}: {Unit} not completed - {Message}",
                _endpoint.Name, unit.DisplayName, ex.Message);
        }
        catch (Exception ex)
        {
            counters.IncrementFailed();
            var message = NucoreHttp.Redact(ex.Message);
            await TryFailAsync(handle, message).ConfigureAwait(false);
            _logger.LogError(ex, "NUCORE {Endpoint}: {Unit} failed - {Message}",
                _endpoint.Name, unit.DisplayName, message);
        }
    }

    private Task<int> WriteBatchAsync(IReadOnlyList<NucoreRow> batch, CancellationToken ct) =>
        WriteOverride is { } write ? write(batch, ct) : _sink.WriteAsync(batch, ct);

    /// <summary>
    /// Test seam: replaces the sink's write, so a test can drive what a write does (for example,
    /// refuse it with <see cref="NucoreYieldException"/>) without a database. Never set in production.
    /// </summary>
    internal Func<IReadOnlyList<NucoreRow>, CancellationToken, Task<int>>? WriteOverride { get; init; }

    private async Task TryFailAsync(LoadLogHandle handle, string message)
    {
        try
        {
            await _loadLog.CompleteFailureAsync(handle, message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NUCORE {Endpoint}: failed to close load log {Id} as failure",
                _endpoint.Name, handle.LoadLogId);
        }
    }

    private sealed class Counters
    {
        private int _succeeded;
        private int _skipped;
        private int _failed;
        private int _rowsRead;
        private int _rowsChanged;
        private int _emptyReads;
        private int _yielded;

        public int Succeeded => _succeeded;
        public int Skipped => _skipped;
        public int Failed => _failed;
        public int Yielded => _yielded;
        public int RowsRead => _rowsRead;
        public int RowsChanged => _rowsChanged;
        public int EmptyReads => _emptyReads;

        public void IncrementSucceeded(NucoreReadResult result)
        {
            Interlocked.Increment(ref _succeeded);
            Interlocked.Add(ref _rowsRead, result.RowsRead);
            Interlocked.Add(ref _rowsChanged, result.RowsChanged);
            if (result.EmptyRead) Interlocked.Increment(ref _emptyReads);
        }

        public void IncrementSkipped() => Interlocked.Increment(ref _skipped);
        public void IncrementFailed() => Interlocked.Increment(ref _failed);
        public void IncrementYielded() => Interlocked.Increment(ref _yielded);
    }
}
