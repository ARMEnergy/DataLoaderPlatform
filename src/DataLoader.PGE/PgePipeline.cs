using System.Collections.Concurrent;
using System.Diagnostics;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Notifications;
using Microsoft.Extensions.Logging;

namespace DataLoader.PGE;

/// <summary>
/// The PGE run (design §5, §7.2): the load history (database read), then the pure provider's units in run order
/// (forecasts → recent → hot → settled → audit → fill), STRICTLY ONE AT A TIME (§5.6; the HTTP client also paces
/// every request start ≥ 2 s apart). Idempotency through <see cref="ILoadLogRepository"/>: a completed key skips
/// before any request. 403, 429 or 503 + <c>Retry-After</c> (and 401/407) stop the RUN; units not yet started
/// open no load-log row. Any other failure fails only its own unit.
/// </summary>
internal sealed class PgePipeline : ILoaderPipeline
{
    private readonly PgeWorkUnitProvider _provider;
    private readonly IPgeUnitReader _reader;
    private readonly IPgeLoadHistory _history;
    private readonly ILoadLogRepository _loadLog;
    private readonly PgeSettings _settings;
    private readonly ILogger _logger;

    private string? _stopReason;

    public PgePipeline(
        PgeWorkUnitProvider provider, IPgeUnitReader reader, IPgeLoadHistory history, ILoadLogRepository loadLog,
        PgeSettings settings, ILogger logger)
    {
        _provider = provider;
        _reader = reader;
        _history = history;
        _loadLog = loadLog;
        _settings = settings;
        _logger = logger;
    }

    public string? StopReason => Volatile.Read(ref _stopReason);

    /// <summary>The last run's windows (the validator's input, so provider and validator agree).</summary>
    public PgeWindows? LastWindows { get; private set; }

    public async Task<LoaderRunResult> ExecuteAsync(LoaderRunContext context)
    {
        var sw = Stopwatch.StartNew();
        var ct = context.CancellationToken;
        var counters = new Counters();
        _stopReason = null;

        if (context.DateFrom is not null || context.DateTo is not null)
            _logger.LogInformation("PGE: DateFrom/DateTo are ignored; windows come from the run start and slot (design §3)");
        if (_settings.MaxConcurrentWorkUnits != 1)
            _logger.LogWarning("PGE: MaxConcurrentWorkUnits={Concurrency} is ignored; units run one at a time (design §5.6)",
                _settings.MaxConcurrentWorkUnits);

        var windows = new PgeWindows(_settings, context);
        LastWindows = windows;
        var run = new PgeRunState(context.RunId, windows);

        // The month keys (settled skip, fill): only runs that build actual units need them (not the late window).
        var history = windows.ActualTiersDue
            ? await _history.ReadAsync(windows.TodayStartUtc, ct).ConfigureAwait(false)
            : PgeLoadHistorySnapshot.Unavailable;

        IReadOnlyList<PgeWorkUnit> units;
        try
        {
            units = _provider.Build(windows, history);
        }
        catch (Exception ex) when (ex is InvalidOperationException or PgeUnitException)
        {
            _logger.LogError("PGE: failed to build work units: {Message}", ex.Message);
            return LoaderRunResult.Failed(PgeModule.Id, $"Failed to build work units: {ex.Message}", sw.Elapsed);
        }

        _logger.LogInformation(
            "PGE: {Count} unit(s) ({Kinds}); T {Today} (Pacific), slot {Slot:yyyy-MM-dd HH:mm} Central; actual tiers {Actual}; fill {Fill}",
            units.Count, string.Join(", ", units.GroupBy(u => u.Kind).Select(g => $"{g.Key} {g.Count()}")),
            PgeTime.Iso(windows.Today), windows.Slot, windows.ActualTiersDue ? "on" : "off (late window)",
            history.Available ? "on" : "off (no load history)");

        foreach (var unit in units)
        {
            ct.ThrowIfCancellationRequested();
            if (StopReason is not null)
            {
                counters.NotStart();
                continue;
            }

            await ProcessOneAsync(unit, run, context, counters, ct).ConfigureAwait(false);
        }

        if (counters.NotStarted > 0)
            _logger.LogError("PGE: {NotStarted} unit(s) not started (run STOPPED: {Reason})", counters.NotStarted, StopReason);

        _logger.LogInformation(
            "PGE: {Total} unit(s) - {OK} ok ({Empty} plan not yet posted / empty), {Skip} already done, {Fail} failed, {NotStarted} not " +
            "started; {Changed:N0} change(s) (+{Inserted:N0} ~{Updated:N0} -{Tombstoned:N0}); {Elapsed}",
            units.Count, counters.Succeeded, counters.Empty, counters.Skipped, counters.Failed, counters.NotStarted,
            counters.Changed, counters.Inserted, counters.Updated, counters.Tombstoned, sw.Elapsed);

        var parts = new List<string>();
        if (counters.FailedEndpoints.Count > 0)
            parts.Add($"Failed: {string.Join(", ", counters.FailedEndpoints.Distinct())}");
        if (StopReason is not null)
            parts.Add($"Run STOPPED: {StopReason}");
        if (counters.NotStarted > 0)
            parts.Add($"{counters.NotStarted} unit(s) not started");

        return new LoaderRunResult
        {
            LoaderId = PgeModule.Id,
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
        if (Interlocked.CompareExchange(ref _stopReason, ErrorTextRedactor.Redact(reason), null) is null)
            _logger.LogError("PGE: run STOPPED: {Reason}", PgeHttp.Quote(reason));
    }

    private async Task ProcessOneAsync(PgeWorkUnit unit, PgeRunState run, LoaderRunContext context, Counters counters, CancellationToken ct)
    {
        using var unitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_settings.WorkUnitTimeoutSeconds > 0)
            unitCts.CancelAfter(TimeSpan.FromSeconds(_settings.WorkUnitTimeoutSeconds));
        var unitCt = unitCts.Token;

        LoadLogHandle? handle;
        try
        {
            handle = await _loadLog.BeginAsync(PgeModule.Id, context.RunId, unit.Key, unit.DisplayName, unitCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, Redact(ex.Message), Redact(ex.ToString())));
            _logger.LogError(ex, "PGE {Unit}: failed to open the load log", unit.DisplayName);
            return;
        }

        if (handle is null)
        {
            counters.Skip();
            _logger.LogDebug("PGE {Unit}: already done; nothing requested", unit.DisplayName);
            return;
        }

        try
        {
            var outcome = await _reader.ReadAsync(unit, run, unitCt).ConfigureAwait(false);
            await _loadLog.CompleteSuccessAsync(handle, outcome.Applied.Changed, CancellationToken.None).ConfigureAwait(false);
            counters.Success(outcome);

            if (outcome.NotYet)
                _logger.LogInformation("PGE {Unit}: {Note}", unit.DisplayName, outcome.Note);
            else
                _logger.LogInformation("PGE {Unit}: {Note}; +{Inserted} ~{Updated} -{Tombstoned}", unit.DisplayName, outcome.Note,
                    outcome.Applied.Inserted, outcome.Applied.Updated, outcome.Applied.Tombstoned);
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
            _logger.LogWarning("PGE {Unit}: {Reason}", unit.DisplayName, reason);
        }
        catch (Exception ex)
        {
            var message = Redact(ex.Message);
            counters.Failure(unit, new FailedWorkUnit(unit.Key, unit.DisplayName, message, Redact(ex.ToString())));
            await TryFailAsync(handle, message).ConfigureAwait(false);
            _logger.LogError("PGE {Unit} failed: {Message}", unit.DisplayName, PgeHttp.Quote(ex.Message));

            if (ex is PgeRunStopException)
                Stop(message);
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
            _logger.LogError(ex, "PGE: failed to close load log {Id} as failure", handle.LoadLogId);
        }
    }

    private sealed class Counters
    {
        private int _succeeded, _empty, _skipped, _failed, _notStarted, _captured;
        private long _inserted, _updated, _tombstoned;
        private readonly ConcurrentQueue<FailedWorkUnit> _failedUnits = new();
        private readonly ConcurrentQueue<string> _failedEndpoints = new();

        public int Succeeded => Volatile.Read(ref _succeeded);
        public int Empty => Volatile.Read(ref _empty);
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

        public void Success(PgeUnitOutcome outcome)
        {
            Interlocked.Increment(ref _succeeded);
            if (outcome.NotYet) Interlocked.Increment(ref _empty);
            Interlocked.Add(ref _inserted, outcome.Applied.Inserted);
            Interlocked.Add(ref _updated, outcome.Applied.Updated);
            Interlocked.Add(ref _tombstoned, outcome.Applied.Tombstoned);
        }

        public void Failure(PgeWorkUnit unit, FailedWorkUnit detail)
        {
            Interlocked.Increment(ref _failed);
            _failedEndpoints.Enqueue($"{unit.Endpoint.Name} {unit.Kind}");
            if (Interlocked.Increment(ref _captured) <= LoaderRunResult.MaxFailedUnitsRetained)
                _failedUnits.Enqueue(detail);
        }
    }
}
