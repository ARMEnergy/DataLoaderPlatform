using System.Data;
using DataLoader.Core.Configuration;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace DataLoader.Core.Dispatcher;

/// <summary>
/// The dispatcher's database side: the procedures in <c>sql/Core/010</c>, plus the existing
/// <c>usp_TryAcquireLoaderLock</c> for the single-instance lock. Every command is built by an
/// internal static <c>Build*</c> method so <c>DispatcherStoreContractTests</c> can compare it with
/// the SQL text. Parameter lengths and types follow the plan index's "SQL ↔ C# contract".
/// </summary>
public sealed class SqlDispatcherStore : IDispatcherStore
{
    /// <summary><c>usp_TryAcquireLoaderLock</c> prefixes <c>DataLoader:</c>; no loader is named this.</summary>
    internal const string LockName = "Dispatcher";

    private readonly PlatformSettings _settings;

    public SqlDispatcherStore(IOptions<PlatformSettings> settings) => _settings = settings.Value;

    public async Task<IDispatcherSession?> TryOpenSessionAsync(CancellationToken cancellationToken)
    {
        var conn = new SqlConnection(_settings.LoadLogConnectionString);
        try
        {
            await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = BuildTryAcquireLock(conn);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (cmd.Parameters["@Acquired"].Value is true)
                return new Session(conn, _settings.LoadLogCommandTimeoutSeconds);

            await conn.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // ------------------------------------------------------------------ builders

    private static SqlCommand Proc(SqlConnection? conn, string name) =>
        new(name, conn) { CommandType = CommandType.StoredProcedure };

    private static object Text(string? value, int max) =>
        value is null ? DBNull.Value : value.Length > max ? value[..max] : value;

    private static SqlParameter Output(string name, SqlDbType type, int size = 0) =>
        new(name, type, size) { Direction = ParameterDirection.Output };

    internal static SqlCommand BuildTryAcquireLock(SqlConnection? conn)
    {
        var cmd = Proc(conn, "core.usp_TryAcquireLoaderLock");
        cmd.Parameters.Add("@LoaderId", SqlDbType.NVarChar, 100).Value = LockName;
        cmd.Parameters.Add("@TimeoutMillis", SqlDbType.Int).Value = 0;
        cmd.Parameters.Add(Output("@Acquired", SqlDbType.Bit));
        return cmd;
    }

    internal static SqlCommand BuildReleaseLock(SqlConnection? conn)
    {
        var cmd = Proc(conn, "core.usp_ReleaseLoaderLock");
        cmd.Parameters.Add("@LoaderId", SqlDbType.NVarChar, 100).Value = LockName;
        return cmd;
    }

    internal static SqlCommand BuildBeginPass(SqlConnection? conn, string hostName, string? appVersion)
    {
        var cmd = Proc(conn, "core.usp_DispatcherBeginPass");
        cmd.Parameters.Add("@HostName", SqlDbType.NVarChar, 128).Value = Text(hostName, 128);
        cmd.Parameters.Add("@AppVersion", SqlDbType.VarChar, 50).Value = Text(appVersion, 50);
        cmd.Parameters.Add(Output("@PassId", SqlDbType.BigInt));
        return cmd;
    }

    internal static SqlCommand BuildGetSchedules(SqlConnection? conn) => Proc(conn, "core.usp_DispatcherGetSchedules");

    internal static SqlCommand BuildRecordSlot(SqlConnection? conn, SlotDecision slot)
    {
        var cmd = Proc(conn, "core.usp_DispatcherRecordSlot");
        cmd.Parameters.Add("@LoaderId", SqlDbType.Int).Value = slot.LoaderId;
        cmd.Parameters.Add(new SqlParameter("@DueAt", SqlDbType.DateTimeOffset) { Scale = 0, Value = slot.DueAt });
        cmd.Parameters.Add("@RunRequestTypeId", SqlDbType.TinyInt).Value = (byte)slot.Type;
        cmd.Parameters.Add("@Skip", SqlDbType.Bit).Value = slot.Skip;
        cmd.Parameters.Add("@Detail", SqlDbType.NVarChar, 2000).Value = Text(slot.Detail, 2000);
        cmd.Parameters.Add(Output("@RequestId", SqlDbType.BigInt));
        cmd.Parameters.Add(Output("@Outcome", SqlDbType.VarChar, 20));
        return cmd;
    }

    internal static SqlCommand BuildGetQueued(SqlConnection? conn, int maxRows)
    {
        var cmd = Proc(conn, "core.usp_DispatcherGetQueued");
        cmd.Parameters.Add("@MaxRows", SqlDbType.Int).Value = maxRows;
        return cmd;
    }

    internal static SqlCommand BuildIsLoaderRunning(SqlConnection? conn, string loaderName)
    {
        var cmd = Proc(conn, "core.usp_IsLoaderRunning");
        cmd.Parameters.Add("@LoaderName", SqlDbType.VarChar, 150).Value = loaderName;
        cmd.Parameters.Add(Output("@IsRunning", SqlDbType.Bit));
        return cmd;
    }

    /// <summary>Skipped or Failed only (51011 otherwise): only the claim can make a request Started.</summary>
    internal static SqlCommand BuildCompleteRequest(
        SqlConnection? conn, long requestId, RunRequestStatus status, string? detail)
    {
        if (status is not (RunRequestStatus.Skipped or RunRequestStatus.Failed))
            throw new ArgumentOutOfRangeException(nameof(status), status,
                "CompleteRequest records Skipped or Failed; only ClaimRequest starts a request");

        var cmd = Proc(conn, "core.usp_DispatcherCompleteRequest");
        cmd.Parameters.Add("@RequestId", SqlDbType.BigInt).Value = requestId;
        cmd.Parameters.Add("@RunRequestStatusId", SqlDbType.TinyInt).Value = (byte)status;
        cmd.Parameters.Add("@Detail", SqlDbType.NVarChar, 1000).Value = Text(detail, 1000);
        return cmd;
    }

    internal static SqlCommand BuildClaimRequest(SqlConnection? conn, long requestId)
    {
        var cmd = Proc(conn, "core.usp_DispatcherClaimRequest");
        cmd.Parameters.Add("@RequestId", SqlDbType.BigInt).Value = requestId;
        cmd.Parameters.Add(Output("@Claimed", SqlDbType.Bit));
        return cmd;
    }

    internal static SqlCommand BuildRecordLaunch(
        SqlConnection? conn, long requestId, bool succeeded, string? detail, int? processId,
        DateTimeOffset? processStartedAt, DateTimeOffset? killAfterAt)
    {
        var cmd = Proc(conn, "core.usp_DispatcherRecordLaunch");
        cmd.Parameters.Add("@RequestId", SqlDbType.BigInt).Value = requestId;
        cmd.Parameters.Add("@Succeeded", SqlDbType.Bit).Value = succeeded;
        cmd.Parameters.Add("@Detail", SqlDbType.NVarChar, 1000).Value = Text(detail, 1000);
        cmd.Parameters.Add("@ProcessId", SqlDbType.Int).Value = (object?)processId ?? DBNull.Value;
        cmd.Parameters.Add(new SqlParameter("@ProcessStartedAt", SqlDbType.DateTimeOffset)
            { Scale = 7, Value = (object?)processStartedAt ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@KillAfterAt", SqlDbType.DateTimeOffset)
            { Scale = 0, Value = (object?)killAfterAt ?? DBNull.Value });
        return cmd;
    }

    internal static SqlCommand BuildGetLaunched(SqlConnection? conn, int lookbackHours)
    {
        var cmd = Proc(conn, "core.usp_DispatcherGetLaunched");
        cmd.Parameters.Add("@LookbackHours", SqlDbType.Int).Value = lookbackHours;
        return cmd;
    }

    internal static SqlCommand BuildMarkKilled(SqlConnection? conn, long requestId, string detail)
    {
        var cmd = Proc(conn, "core.usp_DispatcherMarkKilled");
        cmd.Parameters.Add("@RequestId", SqlDbType.BigInt).Value = requestId;
        cmd.Parameters.Add("@Detail", SqlDbType.NVarChar, 1000).Value = Text(detail, 1000);
        cmd.Parameters.Add(Output("@Updated", SqlDbType.Int));
        return cmd;
    }

    internal static SqlCommand BuildCompletePass(
        SqlConnection? conn, long passId, PassTotals totals, string? errorText, int retentionDays)
    {
        var cmd = Proc(conn, "core.usp_DispatcherCompletePass");
        cmd.Parameters.Add("@PassId", SqlDbType.BigInt).Value = passId;
        cmd.Parameters.Add("@RequestsCreated", SqlDbType.Int).Value = totals.RequestsCreated;
        cmd.Parameters.Add("@Started", SqlDbType.Int).Value = totals.Started;
        cmd.Parameters.Add("@Skipped", SqlDbType.Int).Value = totals.Skipped;
        cmd.Parameters.Add("@Failed", SqlDbType.Int).Value = totals.Failed;
        cmd.Parameters.Add("@Killed", SqlDbType.Int).Value = totals.Killed;
        cmd.Parameters.Add("@ErrorText", SqlDbType.NVarChar, 2000).Value = Text(errorText, 2000);
        cmd.Parameters.Add("@RetentionDays", SqlDbType.Int).Value = retentionDays;
        return cmd;
    }

    // ------------------------------------------------------------------ session

    private sealed class Session : IDispatcherSession
    {
        private readonly SqlConnection _conn;
        private readonly int _timeoutSeconds;
        private int _disposed;

        public Session(SqlConnection conn, int timeoutSeconds)
        {
            _conn = conn;
            _timeoutSeconds = timeoutSeconds;
        }

        private SqlCommand On(SqlCommand cmd)
        {
            cmd.Connection = _conn;
            if (_timeoutSeconds > 0) cmd.CommandTimeout = _timeoutSeconds;
            return cmd;
        }

        public async Task<long> BeginPassAsync(string hostName, string? appVersion, CancellationToken ct)
        {
            await using var cmd = On(BuildBeginPass(null, hostName, appVersion));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return (long)cmd.Parameters["@PassId"].Value;
        }

        public async Task<(IReadOnlyList<LoaderScheduleRow> Schedules, IReadOnlyList<CronLine> CronLines)> GetSchedulesAsync(
            CancellationToken ct)
        {
            var schedules = new List<LoaderScheduleRow>();
            var cron = new List<CronLine>();
            await using var cmd = On(BuildGetSchedules(null));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                schedules.Add(new LoaderScheduleRow(
                    r.GetInt32(r.GetOrdinal("LoaderId")),
                    r.GetString(r.GetOrdinal("LoaderName")),
                    (ScheduleSource)r.GetByte(r.GetOrdinal("ScheduleSourceId")),
                    NullableString(r, "TaskName"),
                    r.GetInt32(r.GetOrdinal("CatchUpMinutes")),
                    r.GetDateTimeOffset(r.GetOrdinal("ScheduleSourceChangedAt")),
                    NullableDto(r, "LastDueAt"),
                    r.IsDBNull(r.GetOrdinal("QueuedRequestId")) ? null : r.GetInt64(r.GetOrdinal("QueuedRequestId"))));
            }

            await r.NextResultAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                cron.Add(new CronLine(
                    r.GetInt32(r.GetOrdinal("LoaderScheduleCronId")),
                    r.GetInt32(r.GetOrdinal("LoaderId")),
                    r.GetString(r.GetOrdinal("CronExpression"))));
            }

            return (schedules, cron);
        }

        public async Task<SlotOutcome> RecordSlotAsync(SlotDecision slot, CancellationToken ct)
        {
            await using var cmd = On(BuildRecordSlot(null, slot));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            var outcome = cmd.Parameters["@Outcome"].Value as string;
            return outcome switch
            {
                "Queued" => SlotOutcome.Queued,
                "Skipped" => SlotOutcome.Skipped,
                "AlreadyHandled" => SlotOutcome.AlreadyHandled,
                "Retry" => SlotOutcome.Retry,
                _ => throw new InvalidOperationException($"usp_DispatcherRecordSlot returned an unknown outcome '{outcome}'")
            };
        }

        public async Task<IReadOnlyList<QueuedRequest>> GetQueuedAsync(int maxRows, CancellationToken ct)
        {
            var list = new List<QueuedRequest>();
            await using var cmd = On(BuildGetQueued(null, maxRows));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var sourceOrdinal = r.GetOrdinal("ScheduleSourceId");
                var enabledOrdinal = r.GetOrdinal("IsEnabled");
                var catchUpOrdinal = r.GetOrdinal("CatchUpMinutes");
                list.Add(new QueuedRequest(
                    r.GetInt64(r.GetOrdinal("RequestId")),
                    r.GetInt32(r.GetOrdinal("LoaderId")),
                    r.GetString(r.GetOrdinal("LoaderName")),
                    (RunRequestType)r.GetByte(r.GetOrdinal("RunRequestTypeId")),
                    NullableDto(r, "DueAt"),
                    r.GetDateTimeOffset(r.GetOrdinal("RequestedAt")),
                    r.IsDBNull(sourceOrdinal) ? null : (ScheduleSource)r.GetByte(sourceOrdinal),
                    NullableString(r, "TaskName"),
                    r.IsDBNull(enabledOrdinal) ? null : r.GetBoolean(enabledOrdinal),
                    r.IsDBNull(catchUpOrdinal) ? null : r.GetInt32(catchUpOrdinal)));
            }
            return list;
        }

        public async Task<bool> IsLoaderRunningAsync(string loaderName, CancellationToken ct)
        {
            await using var cmd = On(BuildIsLoaderRunning(null, loaderName));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return cmd.Parameters["@IsRunning"].Value is true;
        }

        public async Task CompleteRequestAsync(long requestId, RunRequestStatus status, string? detail, CancellationToken ct)
        {
            await using var cmd = On(BuildCompleteRequest(null, requestId, status, detail));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task<bool> ClaimRequestAsync(long requestId, CancellationToken ct)
        {
            await using var cmd = On(BuildClaimRequest(null, requestId));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return cmd.Parameters["@Claimed"].Value is true;
        }

        public async Task RecordLaunchAsync(
            long requestId, bool succeeded, string? detail, int? processId, DateTimeOffset? processStartedAt,
            DateTimeOffset? killAfterAt, CancellationToken ct)
        {
            await using var cmd = On(BuildRecordLaunch(null, requestId, succeeded, detail, processId, processStartedAt, killAfterAt));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<LaunchedRequest>> GetLaunchedAsync(int lookbackHours, CancellationToken ct)
        {
            var list = new List<LaunchedRequest>();
            await using var cmd = On(BuildGetLaunched(null, lookbackHours));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(new LaunchedRequest(
                    r.GetInt64(r.GetOrdinal("RequestId")),
                    r.GetString(r.GetOrdinal("LoaderName")),
                    r.GetInt32(r.GetOrdinal("ProcessId")),
                    NullableDto(r, "ProcessStartedAt"),
                    r.GetDateTimeOffset(r.GetOrdinal("StartedAt")),
                    NullableDto(r, "KillAfterAt")));
            }
            return list;
        }

        public async Task<bool> MarkKilledAsync(long requestId, string detail, CancellationToken ct)
        {
            await using var cmd = On(BuildMarkKilled(null, requestId, detail));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return cmd.Parameters["@Updated"].Value is int n && n > 0;
        }

        public async Task CompletePassAsync(
            long passId, PassTotals totals, string? errorText, int retentionDays, CancellationToken ct)
        {
            await using var cmd = On(BuildCompletePass(null, passId, totals, errorText, retentionDays));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                await using var cmd = On(BuildReleaseLock(null));
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            catch
            {
                // The session-scoped lock is released when the connection closes anyway.
            }
            await _conn.DisposeAsync().ConfigureAwait(false);
        }

        private static string? NullableString(SqlDataReader r, string column)
        {
            var o = r.GetOrdinal(column);
            return r.IsDBNull(o) ? null : r.GetString(o);
        }

        private static DateTimeOffset? NullableDto(SqlDataReader r, string column)
        {
            var o = r.GetOrdinal(column);
            return r.IsDBNull(o) ? null : r.GetDateTimeOffset(o);
        }
    }
}
