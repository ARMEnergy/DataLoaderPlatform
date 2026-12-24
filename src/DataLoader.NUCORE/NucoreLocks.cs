using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;

namespace DataLoader.NUCORE;

/// <summary>
/// Thrown when the intraday loader stops because the daily NUCORE run has started. It is not a
/// failure: the daily run is about to (re)load everything intraday would have written.
/// </summary>
internal sealed class NucoreYieldException : Exception
{
    public NucoreYieldException(string message) : base(message) { }
}

/// <summary>Is the daily NUCORE run in progress right now?</summary>
internal interface INucoreDailyRunProbe
{
    Task<bool> IsDailyRunningAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Asks <c>core.usp_IsLoaderRunning</c> whether the daily loader's lock <c>DataLoader:NUCORE</c> is
/// held. That proc is an <c>APPLOCK_TEST</c>: it never acquires the lock, so asking can never delay
/// or skip the daily run. It is the same check the dispatcher makes before starting a loader.
///
/// <para>App locks belong to one database, and the loader locks live in DataLoaderPlatform, so this
/// runs on the platform connection, not the NUCORE one.</para>
/// </summary>
internal sealed class SqlNucoreDailyRunProbe : INucoreDailyRunProbe
{
    private readonly string _platformConnectionString;

    public SqlNucoreDailyRunProbe(string platformConnectionString) =>
        _platformConnectionString = platformConnectionString;

    public async Task<bool> IsDailyRunningAsync(CancellationToken cancellationToken)
    {
        await using var conn = new SqlConnection(_platformConnectionString);
        await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = BuildCommand(conn);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return cmd.Parameters["@IsRunning"].Value is true;
    }

    /// <summary>
    /// The command, built without a server so a test can pin it. ⚠ It must ask about the DAILY
    /// loader (<see cref="NucoreModule.Id"/>): asking about <c>NUCORE_Intraday</c> would test the
    /// intraday run's own lock, which it always holds, and it would never run at all.
    /// </summary>
    internal static SqlCommand BuildCommand(SqlConnection? connection)
    {
        var cmd = new SqlCommand("core.usp_IsLoaderRunning", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 30
        };
        cmd.Parameters.Add("@LoaderName", SqlDbType.VarChar, 150).Value = NucoreModule.Id;
        cmd.Parameters.Add(new SqlParameter("@IsRunning", SqlDbType.Bit) { Direction = ParameterDirection.Output });
        return cmd;
    }
}

/// <summary>
/// The intraday loader's "may I go on?" check. Once the daily run has been seen, the answer stays
/// "no" for the rest of this run: intraday never resumes after yielding, so it cannot slip back in
/// between two of the daily's writes.
/// </summary>
internal sealed class NucoreYieldGate
{
    private readonly INucoreDailyRunProbe _probe;
    private int _yielded;

    public NucoreYieldGate(INucoreDailyRunProbe probe) => _probe = probe;

    public bool HasYielded => Volatile.Read(ref _yielded) == 1;

    public void MarkYielded() => Interlocked.Exchange(ref _yielded, 1);

    public async Task<bool> ShouldYieldAsync(CancellationToken cancellationToken)
    {
        if (HasYielded) return true;
        if (!await _probe.IsDailyRunningAsync(cancellationToken).ConfigureAwait(false)) return false;
        MarkYielded();
        return true;
    }
}

/// <summary>
/// How the sink takes the cross-process write lock for one table.
///
/// <para>⚠ <see cref="Core.Concurrency.SqlWriteGate"/> serialises writes INSIDE one process only.
/// The daily and intraday loaders are two processes writing the same NUCORE tables, so each write
/// also takes <c>sp_getapplock 'NUCORE:Write:&lt;proc&gt;'</c>, owned by the write's transaction, in
/// the NUCORE database:</para>
/// <list type="bullet">
///   <item>the <b>daily</b> run waits for it, at most <see cref="TimeoutMs"/>. Only an intraday write
///   already in progress can hold it, so the wait is one batch at most;</item>
///   <item>the <b>intraday</b> run never waits (<see cref="TimeoutMs"/> 0) and, while holding it,
///   asks whether the daily run has started (<see cref="YieldGate"/>). If the lock is busy or the
///   daily run is going, it rolls back and stops.</item>
/// </list>
/// </summary>
internal sealed record NucoreWriteLockPolicy(int TimeoutMs, NucoreYieldGate? YieldGate)
{
    public static NucoreWriteLockPolicy Daily(int timeoutSeconds) =>
        new(Math.Max(0, timeoutSeconds) * 1000, null);

    public static NucoreWriteLockPolicy Intraday(NucoreYieldGate gate) => new(0, gate);

    public bool YieldsToDaily => YieldGate is not null;

    /// <summary>The app lock resource for one target procedure.</summary>
    public static string ResourceFor(string mergeProc) => $"NUCORE:Write:{mergeProc}";
}

internal enum NucoreWriteLockDecision
{
    /// <summary>Lock held, nothing in the way: write.</summary>
    Proceed,

    /// <summary>Intraday only: the daily run is writing or running. Roll back and stop.</summary>
    Yield,

    /// <summary>Daily only: the lock was not granted in time. Fail the unit loudly.</summary>
    Fail
}

internal static class NucoreWriteLock
{
    /// <summary>
    /// What to do with <c>sp_getapplock</c>'s return code. Pure, so both sides are unit-tested.
    /// </summary>
    /// <param name="getAppLockResult">0 or 1 = granted; -1 timed out; -2 cancelled; -3 deadlock victim; -999 error.</param>
    /// <param name="yieldsToDaily">True for the intraday loader.</param>
    /// <param name="dailyRunning">
    /// Intraday only: the answer to "is the daily running?". Asked while holding the lock when it was
    /// granted, and after a busy lock (-1) so a busy lock alone is never taken for the daily run.
    /// </param>
    public static NucoreWriteLockDecision Decide(int getAppLockResult, bool yieldsToDaily, bool dailyRunning)
    {
        var granted = getAppLockResult >= 0;

        if (!yieldsToDaily)
            return granted ? NucoreWriteLockDecision.Proceed : NucoreWriteLockDecision.Fail;

        // Intraday asks with a zero timeout. A busy lock (-1) normally means the daily run is
        // writing, but it is a YIELD only if the daily run really is going: anything else holding it
        // (a stuck session) must fail loudly, not pass silently as "stopped for the daily run" run
        // after run. Any other negative code is a real error.
        if (!granted)
            return getAppLockResult == -1 && dailyRunning ? NucoreWriteLockDecision.Yield : NucoreWriteLockDecision.Fail;

        return dailyRunning ? NucoreWriteLockDecision.Yield : NucoreWriteLockDecision.Proceed;
    }

    /// <summary>Takes the lock inside <paramref name="transaction"/> and returns sp_getapplock's code.</summary>
    public static async Task<int> AcquireAsync(
        SqlConnection connection, SqlTransaction transaction, string resource, int timeoutMs,
        CancellationToken cancellationToken)
    {
        await using var cmd = new SqlCommand(
            "DECLARE @r INT; " +
            "EXEC @r = sys.sp_getapplock @Resource = @Resource, @LockMode = N'Exclusive', " +
            "@LockOwner = N'Transaction', @LockTimeout = @TimeoutMs, @DbPrincipal = N'public'; " +
            "SELECT @r;",
            connection, transaction)
        {
            // The client must outwait the server-side lock timeout, or a legitimate wait would
            // surface as a client timeout and hide sp_getapplock's own answer.
            CommandTimeout = timeoutMs / 1000 + 30
        };
        cmd.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource;
        cmd.Parameters.Add("@TimeoutMs", SqlDbType.Int).Value = timeoutMs;

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is int code ? code : -999;
    }
}
