using System.Data;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.NUCORE;

/// <summary>
/// The single write path for every NUCORE endpoint. One class parameterised by the
/// descriptor, rather than five near-identical sinks over 436 columns.
///
/// <para>
/// <b>The TVP contract.</b> A table-valued parameter binds BY POSITION, so the DataTable's
/// column order must match <c>sql/NUCORE/002</c> exactly. Here that is structural rather
/// than clerical: <see cref="BuildTable"/> iterates <see cref="NucoreEndpoint.Columns"/>,
/// and <see cref="NucoreRowBuilder"/> filled <see cref="NucoreRow.Values"/> from the same
/// list in the same order, so those two cannot drift. What COULD drift is the descriptor
/// against the <c>.sql</c> - and both are emitted by the same generator, with
/// <c>NucoreTvpContractTests</c> parsing the real <c>.sql</c> and asserting name + order +
/// type + nullability, so a one-sided edit fails the build.
/// </para>
/// <para>
/// <c>FileLogId</c> and <c>ModifiedAtUtc</c> are set by the procedure and are never TVP
/// columns, matching every other loader in the repo.
/// </para>
/// <para>
/// The base's <see cref="Core.Concurrency.SqlWriteGate"/> keys on the proc name, so the
/// several units of ONE endpoint serialise on that endpoint's merge while the other four
/// endpoints proceed in parallel. That is what keeps five concurrent bulk merges from
/// deadlocking against each other.
/// </para>
/// </summary>
/// <remarks>
/// Not sealed: the sink tests subclass it to reach the protected <see cref="BuildTable"/>
/// and assert the DataTable half of the contract without opening a connection.
/// </remarks>
internal class NucoreTableSink : SqlSinkBase<NucoreRow>
{
    private readonly NucoreEndpoint _endpoint;
    private readonly string _connectionString;
    private readonly NucoreWriteLockPolicy? _writeLock;

    /// <param name="writeLock">
    /// The cross-process write lock (see <see cref="NucoreWriteLockPolicy"/>). Null writes without
    /// it, exactly as before it existed; only tests pass null.
    /// </param>
    public NucoreTableSink(
        NucoreEndpoint endpoint, string connectionString, ILogger logger, NucoreWriteLockPolicy? writeLock = null)
        : base(logger)
    {
        _endpoint = endpoint;
        _connectionString = connectionString;
        _writeLock = writeLock;
    }

    protected override string GetConnectionString() => _connectionString;
    protected override string StoredProcedureName => _endpoint.MergeProc;
    protected override string TableValuedParameterType => _endpoint.TvpType;

    /// <summary>
    /// Runs the merge procedure inside a transaction that first takes the table's write lock.
    ///
    /// <para>The procedures open their own transaction (<c>SET XACT_ABORT ON; BEGIN TRANSACTION</c>),
    /// which nests inside this one, so the delete-then-insert stays atomic and the lock is released
    /// only when it commits or rolls back. An error inside the procedure rolls everything back, the
    /// lock included.</para>
    /// </summary>
    protected override async Task<T> ExecuteWriteAsync<T>(
        SqlConnection connection, SqlCommand command, Func<CancellationToken, Task<T>> execute,
        CancellationToken cancellationToken)
    {
        if (_writeLock is null)
            return await execute(cancellationToken).ConfigureAwait(false);

        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        command.Transaction = transaction;

        var resource = NucoreWriteLockPolicy.ResourceFor(_endpoint.MergeProc);
        var code = await NucoreWriteLock
            .AcquireAsync(connection, transaction, resource, _writeLock.TimeoutMs, cancellationToken)
            .ConfigureAwait(false);

        // Intraday asks about the daily run once it holds the lock: from then on the daily cannot
        // write this table until this transaction ends, so the answer cannot go stale before the
        // write that depends on it. It also asks when the lock was busy (-1), so that a busy lock is
        // treated as a yield only when the daily run really is going.
        var dailyRunning = (code >= 0 || code == -1) && _writeLock.YieldGate is { } gate &&
                           await gate.ShouldYieldAsync(cancellationToken).ConfigureAwait(false);

        switch (NucoreWriteLock.Decide(code, _writeLock.YieldsToDaily, dailyRunning))
        {
            case NucoreWriteLockDecision.Yield:
                _writeLock.YieldGate?.MarkYielded();
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw new NucoreYieldException(
                    $"the daily NUCORE run started, so this {_endpoint.Name} batch was not written (the two " +
                    "runs never write one table at the same time). For a merge endpoint, batches written " +
                    "before it stay merged; the daily run re-reads the day.");

            case NucoreWriteLockDecision.Fail:
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw new InvalidOperationException(_writeLock.YieldsToDaily
                    ? $"NUCORE {_endpoint.Name}: write lock '{resource}' is held (sp_getapplock returned {code}) " +
                      "but the daily NUCORE run is not running. Only the two NUCORE loaders take this lock, so " +
                      "another session is holding it - look for a stuck transaction on the NUCORE database."
                    : $"NUCORE {_endpoint.Name}: could not take write lock '{resource}' (sp_getapplock " +
                      $"returned {code}) within {_writeLock.TimeoutMs / 1000}s (WriteLockTimeoutSeconds). " +
                      "Only an intraday write holds it, and one write takes seconds, so a long wait " +
                      "means something is stuck on the NUCORE database.");
        }

        var result = await execute(cancellationToken).ConfigureAwait(false);

        // Not the unit's token: the procedure has already finished, and a token that fires now would
        // only roll back a complete, correct write.
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    protected override DataTable BuildTable(IReadOnlyList<NucoreRow> rows)
    {
        var table = new DataTable();

        foreach (var column in _endpoint.Columns)
            table.Columns.Add(column.Name, column.ClrType);

        foreach (var row in rows)
        {
            // Defensive: a length mismatch means the row builder and the descriptor
            // disagree, which is a bug that must not reach the server as silently shifted
            // columns.
            if (row.Values.Length != _endpoint.Columns.Count)
                throw new InvalidOperationException(
                    $"NUCORE {_endpoint.Name}: row has {row.Values.Length} value(s) but the " +
                    $"descriptor declares {_endpoint.Columns.Count} column(s).");

            table.Rows.Add(row.Values);
        }

        return table;
    }
}
