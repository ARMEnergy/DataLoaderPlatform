using System.Collections.Concurrent;
using System.Diagnostics;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Notifications;
using Microsoft.Extensions.Logging;

namespace DataLoader.SoCalGas;

/// <summary>
/// The SoCalGas run (design §5, §7.2): the load history and the stored vendor floor (database reads), then the
/// LIVE page (the version capture never waits), then the enumeration GETs (the daily vendor floor probe, the
/// hourly ledger probe), then the rest of the pure provider's units in run order (maintenance window/probe →
/// correction pass → past hot → settled → audit → fills), STRICTLY ONE AT A TIME (§5.6: serial requests
/// against a public utility bulletin board; the HTTP client also paces every request start ≥ 2 s apart).
///
/// <para><b>Why not <c>LoaderPipelineBase</c></b>: the applies need per-unit scope parameters (the fetch
/// instant, the content hash, the page stamps), the probe-apply unit carries a body fetched during
/// enumeration and runs only when the window unit was skipped as done, and "not yet published" / "below the
/// floor" are 0-row successes, not writes. The structure is the base's: idempotency through
/// <see cref="ILoadLogRepository"/>, a per-unit timeout, counters.</para>
///
/// <para><b>Stops (§5.6).</b> 403, 429, or 503 with <c>Retry-After</c> (and 401/407) stop the RUN: units not
/// yet started open no load-log row. Any other failure fails only its own unit; its key stays open.</para>
/// </summary>
internal sealed class SoCalGasPipeline : ILoaderPipeline
{
    private readonly SoCalGasWorkUnitProvider _provider;
    private readonly ISoCalGasUnitReader _reader;
    private readonly LedgerTokenProbe? _ledgerProbe;
    private readonly VendorFloorProbe? _floorProbe;
    private readonly IVendorFloorStore _floorStore;
    private readonly ISoCalGasLoadHistory _history;
    private readonly ILoadLogRepository _loadLog;
    private readonly SoCalGasSettings _settings;
    private readonly ILogger _logger;

    private string? _stopReason;

    public SoCalGasPipeline(
        SoCalGasWorkUnitProvider provider,
        ISoCalGasUnitReader reader,
        LedgerTokenProbe? ledgerProbe,
        VendorFloorProbe? floorProbe,
        IVendorFloorStore floorStore,
        ISoCalGasLoadHistory history,
        ILoadLogRepository loadLog,
        SoCalGasSettings settings,
        ILogger logger)
    {
        _provider = provider;
        _reader = reader;
        _ledgerProbe = ledgerProbe;
        _floorProbe = floorProbe;
        _floorStore = floorStore;
        _history = history;
        _loadLog = loadLog;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Why the last run stopped; null when it did not.</summary>
    public string? StopReason => Volatile.Read(ref _stopReason);

    /// <summary>The last run's windows (the validator's input, so provider and validator agree).</summary>
    public SoCalGasWindows? LastWindows { get; private set; }

    public async Task<LoaderRunResult> ExecuteAsync(LoaderRunContext context)
    {
        var sw = Stopwatch.StartNew();
        var ct = context.CancellationToken;
        var counters = new Counters();
        _stopReason = null;

        if (context.DateFrom is not null || context.DateTo is not null)
            _logger.LogInformation("SoCalGas: DateFrom/DateTo are ignored; windows come from the run start and slot (design §3.3)");
        if (_settings.MaxConcurrentWorkUnits != 1)
            _logger.LogWarning("SoCalGas: MaxConcurrentWorkUnits={Concurrency} is ignored; units run one at a time (design §5.6)",
                _settings.MaxConcurrentWorkUnits);

        var windows = new SoCalGasWindows(_settings, context);
        LastWindows = windows;
        var run = new SoCalGasRunState(context.RunId, windows);
        var ops = _settings.IsEnabled(SoCalGasDescriptors.DailyOperations);
        var maint = _settings.IsEnabled(SoCalGasDescriptors.Maintenance);

        // 1. Load history (fills, probe gate) and the stored vendor floor: database reads, no vendor request.
        var history = await _history.ReadAsync(windows.TodayStartUtc, windows.HourStartUtc, ct).ConfigureAwait(false);
        var floor = ops ? await _floorStore.ReadAsync(ct).ConfigureAwait(false) : VendorFloorState.Unavailable;
        var floorDate = floor.FloorDate;

        // 2. The live page FIRST: the version capture never waits for an enumeration GET (§5.6).
        var unitCount = 0;
        var windowSkipped = false;
        if (_provider.BuildLive(windows) is { } live)
        {
            unitCount++;
            await ProcessOneAsync(live, run, context, counters, ct).ConfigureAwait(false);
        }

        // 3. The vendor floor probe: once a day after the correction hour, and in any run while none is stored.
        if (StopReason is null && ops && _floorProbe is not null && floor.Available &&
            (floor.FloorDate is null || (windows.CorrectionDue && (floor.ProbedAt is null || floor.ProbedAt.Value.UtcDateTime < windows.CorrectionInstantUtc))))
        {
            var probed = await _floorProbe.ProbeAsync(windows.Today, ct).ConfigureAwait(false);
            if (probed.IsRunStop)
                Stop($"daily-operations floor probe: {probed.Error}");
            else if (probed.FloorDate is { } newFloor)
            {
                try
                {
                    await _floorStore.WriteAsync(newFloor, SoCalGasTime.ToCentralSecond(probed.ProbedAtUtc), ct).ConfigureAwait(false);
                    floorDate = newFloor;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.LogWarning("SoCalGas: could not store the vendor floor {Floor} ({Error}); this run's fill uses it anyway",
                        SoCalGasTime.Iso(newFloor), SoCalGasHttp.Quote(ex.Message));
                    floorDate = newFloor;
                }
            }
            else
                _logger.LogWarning("SoCalGas: the vendor floor probe failed ({Error}); {Fallback}", SoCalGasHttp.Quote(probed.Error),
                    floorDate is { } stored ? $"the stored floor {SoCalGasTime.Iso(stored)} is used" : "no floor is stored, so no Daily Operations fill this run");
        }

        // 4. The hourly ledger probe (one-day GET, the R1 token).
        LedgerProbeResult? probe = null;
        if (StopReason is null && maint && _ledgerProbe is not null && _provider.LedgerProbeDue(windows, history))
        {
            probe = await _ledgerProbe.ProbeAsync(windows.Today, ct).ConfigureAwait(false);
            if (probe.IsRunStop)
            {
                Stop($"maintenance probe: {probe.Error}");
                probe = null;
            }
        }

        if (StopReason is not null)
            return Finish(counters, unitCount, sw);

        // 5. The remaining units (pure).
        IReadOnlyList<SoCalGasWorkUnit> units;
        try
        {
            units = _provider.Build(windows, context.RunId, history, floorDate, probe, includeLive: false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or SoCalGasUnitException)
        {
            _logger.LogError("SoCalGas: failed to build work units: {Message}", ex.Message);
            return LoaderRunResult.Failed(SoCalGasModule.Id, $"Failed to build work units: {ex.Message}", sw.Elapsed);
        }

        unitCount += units.Count;
        _logger.LogInformation(
            "SoCalGas: {Count} more unit(s) ({Kinds}); T {Today} (Pacific), slot {Slot:yyyy-MM-dd HH:mm} Central; ops hot {HotFrom}..{HotTo}, " +
            "settled {SettledFrom}..{SettledTo}, fill {Fill}; maintenance past hot from {MaintHot}, settled month {Month}, probe {Probe}",
            units.Count, string.Join(", ", units.GroupBy(u => u.Kind).Select(g => $"{g.Key} {g.Count()}")),
            SoCalGasTime.Iso(windows.Today), windows.Slot, SoCalGasTime.Iso(windows.OpsHotFrom), SoCalGasTime.Iso(windows.OpsHotTo),
            SoCalGasTime.Iso(windows.OpsSettledFrom), SoCalGasTime.Iso(windows.OpsSettledTo),
            history.Available && floorDate is not null ? $"{SoCalGasTime.Iso(floorDate.Value)}..{SoCalGasTime.Iso(windows.OpsFillTo)}" : "off",
            SoCalGasTime.Iso(windows.MaintHotFrom), SoCalGasTime.CompactMonth(windows.SettledMonth),
            probe is null ? "none" : probe.Outcome == LedgerProbeOutcome.Fetched ? $"Last Published {probe.LastPublished?.Text ?? "(unknown)"}" : "FAILED");

        // 6. Units, one at a time, in run order.
        foreach (var unit in units)
        {
            ct.ThrowIfCancellationRequested();

            if (StopReason is not null)
            {
                counters.NotStart();
                continue;
            }

            if (unit.Kind == SoCalGasUnitKind.MaintProbe && !windowSkipped)
            {
                _logger.LogDebug("SoCalGas {Unit}: the window read ran this run; the probe body is not applied", unit.DisplayName);
                continue;
            }

            var skipped = await ProcessOneAsync(unit, run, context, counters, ct).ConfigureAwait(false);
            if (unit.Kind == SoCalGasUnitKind.MaintWindow)
                windowSkipped = skipped;
        }

        return Finish(counters, unitCount, sw);
    }

    private LoaderRunResult Finish(Counters counters, int unitCount, Stopwatch sw)
    {
        if (counters.NotStarted > 0)
            _logger.LogError("SoCalGas: {NotStarted} unit(s) not started (run STOPPED: {Reason})", counters.NotStarted, StopReason);

        _logger.LogInformation(
            "SoCalGas: {Total} unit(s) - {OK} ok ({Empty} empty: not yet / below floor), {Skip} already done, {Fail} failed, " +
            "{NotStarted} not started; {Changed:N0} change(s) (+{Inserted:N0} ~{Updated:N0}); {Elapsed}",
            unitCount, counters.Succeeded, counters.Empty, counters.Skipped, counters.Failed, counters.NotStarted,
            counters.Changed, counters.Inserted, counters.Updated, sw.Elapsed);

        var parts = new List<string>();
        if (counters.FailedKinds.Count > 0)
            parts.Add($"Failed unit kind(s): {string.Join(", ", counters.FailedKinds.Distinct())}");
        if (StopReason is not null)
            parts.Add($"Run STOPPED: {StopReason}");
        if (counters.NotStarted > 0)
            parts.Add($"{counters.NotStarted} unit(s) not started");

        return new LoaderRunResult
        {
            LoaderId = SoCalGasModule.Id,
            Success = counters.Failed == 0 && StopReason is null,
            WorkUnitsTotal = counters.Succeeded + counters.Skipped + counters.Failed,
            WorkUnitsSucceeded = counters.Succeeded,
            WorkUnitsSkipped = counters.Skipped,
            WorkUnitsFailed = counters.Failed,
            RecordsProcessed = counters.Changed,
            FailedUnits = counters.FailedUnits,
            ErrorMessage = parts.Count > 0 ? string.Join(" | ", parts) : null,
            Duration = sw.Elapsed
        };
    }

    private void Stop(string reason)
    {
        if (Interlocked.CompareExchange(ref _stopReason, Redact(reason), null) is null)
            _logger.LogError("SoCalGas: run STOPPED: {Reason}", SoCalGasHttp.Quote(reason));
    }

    /// <summary>Processes one unit; returns true when it was skipped as already done (no request).</summary>
    private async Task<bool> ProcessOneAsync(
        SoCalGasWorkUnit unit, SoCalGasRunState run, LoaderRunContext context, Counters counters, CancellationToken ct)
    {
        using var unitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_settings.WorkUnitTimeoutSeconds > 0)
            unitCts.CancelAfter(TimeSpan.FromSeconds(_settings.WorkUnitTimeoutSeconds));
        var unitCt = unitCts.Token;

        // Idempotency: a completed key returns null and costs no request.
        LoadLogHandle? handle;
        try
        {
            handle = await _loadLog.BeginAsync(SoCalGasModule.Id, context.RunId, unit.Key, unit.DisplayName, unitCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, Redact(ex.Message), Redact(ex.ToString())));
            _logger.LogError(ex, "SoCalGas {Unit}: failed to open the load log", unit.DisplayName);
            return false;
        }

        if (handle is null)
        {
            counters.Skip();
            _logger.LogDebug("SoCalGas {Unit}: already done; nothing requested", unit.DisplayName);
            return true;
        }

        try
        {
            var outcome = await _reader.ReadAsync(unit, run, unitCt).ConfigureAwait(false);

            // RecordsProcessed = CHANGES only: a healthy re-read reports 0.
            await _loadLog.CompleteSuccessAsync(handle, outcome.Applied.Changed, CancellationToken.None).ConfigureAwait(false);
            counters.Success(outcome);

            if (outcome.NotYet)
                _logger.LogInformation("SoCalGas {Unit}: {Note}", unit.DisplayName, outcome.Note);
            else
                _logger.LogInformation("SoCalGas {Unit}: {Note}; +{Inserted} ~{Updated}", unit.DisplayName, outcome.Note,
                    outcome.Applied.Inserted, outcome.Applied.Updated);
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
            _logger.LogWarning("SoCalGas {Unit}: {Reason}", unit.DisplayName, reason);
        }
        catch (Exception ex)
        {
            var message = Redact(ex.Message);
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, message, Redact(ex.ToString())));
            await TryFailAsync(handle, message).ConfigureAwait(false);
            _logger.LogError("SoCalGas {Unit} failed: {Message}", unit.DisplayName, SoCalGasHttp.Quote(ex.Message));

            if (ex is SoCalGasRunStopException)
                Stop(message);
        }

        return false;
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
            _logger.LogError(ex, "SoCalGas: failed to close load log {Id} as failure", handle.LoadLogId);
        }
    }

    private sealed class Counters
    {
        private int _succeeded, _empty, _skipped, _failed, _notStarted, _captured;
        private long _inserted, _updated, _tombstoned;
        private readonly ConcurrentQueue<FailedWorkUnit> _failedUnits = new();
        private readonly ConcurrentQueue<string> _failedKinds = new();

        public int Succeeded => Volatile.Read(ref _succeeded);
        public int Empty => Volatile.Read(ref _empty);
        public int Skipped => Volatile.Read(ref _skipped);
        public int Failed => Volatile.Read(ref _failed);
        public int NotStarted => Volatile.Read(ref _notStarted);
        public long Inserted => Interlocked.Read(ref _inserted);
        public long Updated => Interlocked.Read(ref _updated);
        public int Changed => (int)Math.Min(int.MaxValue, Inserted + Updated + Interlocked.Read(ref _tombstoned));
        public IReadOnlyList<FailedWorkUnit> FailedUnits => _failedUnits.ToArray();
        public IReadOnlyList<string> FailedKinds => _failedKinds.ToArray();

        public void Skip() => Interlocked.Increment(ref _skipped);
        public void NotStart() => Interlocked.Increment(ref _notStarted);

        public void Success(SoCalGasUnitOutcome outcome)
        {
            Interlocked.Increment(ref _succeeded);
            if (outcome.NotYet) Interlocked.Increment(ref _empty);
            Interlocked.Add(ref _inserted, outcome.Applied.Inserted);
            Interlocked.Add(ref _updated, outcome.Applied.Updated);
            Interlocked.Add(ref _tombstoned, outcome.Applied.Tombstoned);
        }

        public void Failure(SoCalGasWorkUnit unit, FailedWorkUnit detail)
        {
            Interlocked.Increment(ref _failed);
            _failedKinds.Enqueue(unit.Kind.ToString());
            if (Interlocked.Increment(ref _captured) <= LoaderRunResult.MaxFailedUnitsRetained)
                _failedUnits.Enqueue(detail);
        }
    }
}
