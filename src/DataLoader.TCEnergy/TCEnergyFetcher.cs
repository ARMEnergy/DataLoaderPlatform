using System.Collections.Concurrent;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.TCEnergy;

/// <summary>What one unit did. "Not yet published" is a 0-row SUCCESS with nothing staged (design §7.2 step 5).</summary>
internal sealed class TCEnergyUnitOutcome
{
    public StagedScopeApplyResult Applied { get; private init; }
    public int RowsStaged { get; private init; }
    public bool NotYet { get; private init; }
    public required string Note { get; init; }

    public static TCEnergyUnitOutcome AppliedRows(StagedScopeApplyResult applied, int rowsStaged, string note) =>
        new() { Applied = applied, RowsStaged = rowsStaged, Note = note };

    public static TCEnergyUnitOutcome NotYetPublished(string note) => new() { NotYet = true, Note = note };
}

/// <summary>Per-run state the readers share: the run id, the windows, and warn-once-per-run bookkeeping.</summary>
internal sealed class TCEnergyRunState
{
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);

    public TCEnergyRunState(Guid runId, TCEnergyWindows windows)
    {
        RunId = runId;
        Windows = windows;
    }

    public Guid RunId { get; }
    public TCEnergyWindows Windows { get; }

    /// <summary>Logs <paramref name="message"/> as a warning the first time <paramref name="key"/> is seen this run.</summary>
    public void WarnOnce(string key, ILogger logger, string message)
    {
        if (_warned.TryAdd(key, 0))
            logger.LogWarning("TCEnergy: {Message}", message);
    }
}

/// <summary>
/// One logical GET under its own deadline (the Eurostat pattern): the request with all its retries must
/// finish within <see cref="TCEnergySettings.FetchBudgetSeconds"/> (the unit budget minus the stage
/// allowance and the apply). When the deadline fires, the unit fails NAMING the last problem the retry
/// policy saw, instead of ending as a generic "work unit timed out". Transport failures that outlasted the
/// policy, and an over-cap body, become ordinary unit failures with the cause in the message.
/// </summary>
internal sealed class TCEnergyFetcher
{
    private readonly TCEnergySettings _settings;
    private readonly TimeSpan? _budget;

    /// <param name="budget">Overrides <see cref="TCEnergySettings.FetchBudgetSeconds"/> (a test seam); null = the setting.</param>
    public TCEnergyFetcher(TCEnergyApiClient api, TCEnergySettings settings, TimeSpan? budget = null)
    {
        Api = api;
        _settings = settings;
        _budget = budget ?? (settings.FetchBudgetSeconds > 0 ? TimeSpan.FromSeconds(settings.FetchBudgetSeconds) : null);
    }

    public TCEnergyApiClient Api { get; }

    public async Task<TCEnergyResponse> FetchAsync(
        TCEnergyEndpoint endpoint, string uri, bool noRetryOn502, string? ifNoneMatch, string what, CancellationToken ct)
    {
        var trail = new TCEnergyRetryTrail();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_budget is { } budget) deadline.CancelAfter(budget);

        try
        {
            return await Api.GetAsync(endpoint.Host, uri,
                new TCEnergyRequest(_settings.MaxBytesFor(endpoint), ifNoneMatch, noRetryOn502, trail), deadline.Token)
                            .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TCEnergyUnitException(
                $"{what}: not finished within its {_budget!.Value.TotalSeconds:N0}s fetch budget (WorkUnitTimeoutSeconds minus " +
                $"the stage allowance and ApplyCommandTimeoutSeconds) after {trail.Retries} retr(ies). Last problem: " +
                $"{trail.LastProblem ?? "the request in flight had not answered"}. Nothing was staged; the next run retries.", ex);
        }
        catch (TCEnergyBodyTooLargeException ex)
        {
            throw new TCEnergyUnitException($"{what}: {ex.Message}. Not retried; raise MaxResponseBytes only after checking the body.", ex);
        }
        catch (Exception ex) when (TCEnergyHttp.IsTransport(ex) && !ct.IsCancellationRequested)
        {
            throw new TCEnergyUnitException(
                $"{what}: {TCEnergyHttp.Quote(ex.GetType().Name + ": " + ex.Message)} after {trail.Retries} retr(ies). " +
                "Transient; the next run retries.", ex);
        }
    }
}

/// <summary>
/// Stage in batches, apply ONCE, discard on failure (P1, through Core's <see cref="IStagedScopeWriter"/>,
/// unchanged). A 51603 guard trip KEEPS its stage for diagnosis (the writer decides); every other failure,
/// 51605 "older version" included, discards it. Refusals become unit failures with an actionable message.
/// </summary>
internal sealed class TCEnergyStager
{
    /// <summary>The GDSR apply's "older version" error (not one of the writer's classified kinds).</summary>
    public const int OlderVersionErrorNumber = 51605;

    private readonly IReadOnlyDictionary<string, IStagedScopeWriter> _writers;
    private readonly int _batchRows;

    public TCEnergyStager(IEnumerable<IStagedScopeWriter> writers, int batchRows)
    {
        _writers = writers.ToDictionary(w => w.Table.Name, StringComparer.OrdinalIgnoreCase);
        _batchRows = Math.Max(1, batchRows);
    }

    public async Task<StagedScopeApplyResult> StageAndApplyAsync(
        StagedScopeTable table, IEnumerable<object?[]> rows, StagedScopeApplyRequest request, string what, CancellationToken ct)
    {
        if (!_writers.TryGetValue(table.Name, out var writer))
            throw new InvalidOperationException($"TCEnergy: no staged-scope writer for {table.Name} (a wiring fault).");

        var session = writer.BeginSession();
        try
        {
            var batch = new List<object?[]>(_batchRows);
            foreach (var row in rows)
            {
                batch.Add(row);
                if (batch.Count < _batchRows) continue;
                await session.StageAsync(batch, ct).ConfigureAwait(false);
                batch = new List<object?[]>(_batchRows);
            }

            if (batch.Count > 0)
                await session.StageAsync(batch, ct).ConfigureAwait(false);

            if (session.StagedRows == 0)
                throw new TCEnergyUnitException($"{what}: nothing to stage; nothing applied.");

            return await session.ApplyAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await session.TryDiscardAsync(ex).ConfigureAwait(false);

            switch (ex)
            {
                case StagedScopeApplyException apply:
                    throw new TCEnergyUnitException(DescribeApplyFailure(apply, what, session.LoadToken), apply);

                case SqlException { Number: OlderVersionErrorNumber } older:
                    throw new TCEnergyUnitException(
                        $"{what}: OLDER VERSION refused (51605): {TCEnergyHttp.Quote(older.Message)} Not expected (no CloudFront " +
                        "caching was observed); the next read retries. If it persists, check X-Cache in Log\\TCEnergy.log " +
                        "(docs/runbooks/tcenergy.md). The stage was discarded.", older);
            }

            throw;
        }
    }

    private static string DescribeApplyFailure(StagedScopeApplyException ex, string what, Guid token)
    {
        var detail = TCEnergyHttp.Quote(ex.Message);
        return ex.Kind switch
        {
            StagedScopeFailureKind.ShrinkGuard =>
                $"{what}: GUARD TRIPPED (51603), nothing changed: {detail} Stage token {token} is KEPT for diagnosis " +
                "(arm.StageHold). See docs/runbooks/tcenergy.md (chart horizon guard: ChartAllowHorizonShrink for one release).",
            StagedScopeFailureKind.ApplyLockTimeout =>
                $"{what}: the apply lock was not granted in 120 s (51604); nothing changed. The next run retries. {detail}",
            _ => $"{what}: the apply refused the staged scope ({ex.Kind}, {ex.SqlErrorNumber}); nothing changed and the stage " +
                 $"was discarded. A builder/contract fault, not data: {detail}"
        };
    }
}
