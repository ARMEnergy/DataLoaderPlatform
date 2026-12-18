using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.SoCalGas;

/// <summary>
/// The loader's settled keys (<c>ops;day={yyyyMMdd}</c>, <c>maint;m={yyyyMM}</c>) that completed or failed
/// earlier today, and the probe-gate keys (<c>maint;day=…;slot=…</c>, <c>maint;win;…</c>) completed in the
/// current hour; or "unavailable".
/// </summary>
internal sealed class SoCalGasLoadHistorySnapshot
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>(StringComparer.Ordinal);

    public static SoCalGasLoadHistorySnapshot Unavailable { get; } = new(false, None, None, None);

    public SoCalGasLoadHistorySnapshot(
        bool available, IReadOnlySet<string> completedKeys, IReadOnlySet<string>? failedTodayKeys = null,
        IReadOnlySet<string>? completedThisHourKeys = null)
    {
        Available = available;
        CompletedKeys = completedKeys;
        FailedTodayKeys = failedTodayKeys ?? None;
        CompletedThisHourKeys = completedThisHourKeys ?? None;
    }

    /// <summary>False when the read failed: then NO fill units are built (P4), never a guessed set.</summary>
    public bool Available { get; }

    public IReadOnlySet<string> CompletedKeys { get; }

    /// <summary>Settled keys with a closed failure since midnight Central and no success: the fill skips them until tomorrow.</summary>
    public IReadOnlySet<string> FailedTodayKeys { get; }

    /// <summary>Probe-gate keys completed since the start of the slot hour: the ledger probe is sent once an hour.</summary>
    public IReadOnlySet<string> CompletedThisHourKeys { get; }

    public bool IsCompleted(string key) => CompletedKeys.Contains(key);

    public bool FailedEarlierToday(string key) => FailedTodayKeys.Contains(key);
}

/// <summary>Reads the load history; a seam so the pipeline is testable without a database.</summary>
internal interface ISoCalGasLoadHistory
{
    Task<SoCalGasLoadHistorySnapshot> ReadAsync(DateTime failedSinceUtc, DateTime hourStartUtc, CancellationToken ct);
}

/// <summary>
/// One read per run from <c>core.LoadLog</c> (the <c>EiaLoadHistory</c> / <c>TCEnergyLoadHistory</c> precedent).
/// It drives the fills (P4) and the hourly probe gate. ⚠ Reads the PLATFORM database
/// (<c>Platform:LoadLogConnectionString</c>), strictly read-only, and returns
/// <see cref="SoCalGasLoadHistorySnapshot.Unavailable"/> on any failure: the fail-safe direction (no fills;
/// the probe is then sent every run, which costs ~7 KB).
/// </summary>
internal sealed class SqlSoCalGasLoadHistory : ISoCalGasLoadHistory
{
    /// <summary>
    /// One seek on <c>IX_LoadLog_LoaderId_WorkUnitKey</c>. Settled keys (no <c>;</c> after the date): Done / failed
    /// since midnight. Probe-gate keys: completed since the hour start only (they accumulate 18 a day).
    /// </summary>
    internal const string Query =
        "SELECT WorkUnitKey, " +
        "MAX(CASE WHEN IsComplete = 1 THEN 1 ELSE 0 END) AS Done, " +
        "MAX(CASE WHEN IsComplete = 0 AND CompletedAtUtc >= @FailedSinceUtc THEN 1 ELSE 0 END) AS FailedSince, " +
        "MAX(CASE WHEN IsComplete = 1 AND CompletedAtUtc >= @HourStartUtc THEN 1 ELSE 0 END) AS DoneThisHour " +
        "FROM core.LoadLog " +
        "WHERE LoaderId = @LoaderId " +
        "AND (   (WorkUnitKey LIKE 'ops;day=%' AND WorkUnitKey NOT LIKE 'ops;day=%;%') " +
        "     OR (WorkUnitKey LIKE 'maint;m=%') " +
        "     OR ((WorkUnitKey LIKE 'maint;day=%' OR WorkUnitKey LIKE 'maint;win;%') AND CompletedAtUtc >= @HourStartUtc)) " +
        "AND (IsComplete = 1 OR CompletedAtUtc >= @FailedSinceUtc) " +
        "GROUP BY WorkUnitKey";

    private readonly string? _connectionString;
    private readonly ILogger _logger;

    public SqlSoCalGasLoadHistory(string? loadLogConnectionString, ILogger logger)
    {
        _connectionString = loadLogConnectionString;
        _logger = logger;
    }

    public async Task<SoCalGasLoadHistorySnapshot> ReadAsync(DateTime failedSinceUtc, DateTime hourStartUtc, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            _logger.LogWarning("SoCalGas: no Platform:LoadLogConnectionString, so no load history; fills are off and the ledger is probed every run");
            return SoCalGasLoadHistorySnapshot.Unavailable;
        }

        var done = new HashSet<string>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var thisHour = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);

            await using var cmd = new SqlCommand(Query, conn) { CommandTimeout = 120 };
            cmd.Parameters.Add("@LoaderId", SqlDbType.NVarChar, 100).Value = SoCalGasModule.Id;
            cmd.Parameters.Add("@FailedSinceUtc", SqlDbType.DateTime2).Value = DateTime.SpecifyKind(failedSinceUtc, DateTimeKind.Unspecified);
            cmd.Parameters.Add("@HourStartUtc", SqlDbType.DateTime2).Value = DateTime.SpecifyKind(hourStartUtc, DateTimeKind.Unspecified);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = reader.GetString(0);
                if (reader.GetInt32(3) == 1) thisHour.Add(key);
                if (reader.GetInt32(1) == 1) done.Add(key);
                else if (reader.GetInt32(2) == 1) failed.Add(key);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("SoCalGas: could not read the load history ({Error}); fills are off and the ledger is probed this run", ex.Message);
            return SoCalGasLoadHistorySnapshot.Unavailable;
        }

        _logger.LogInformation(
            "SoCalGas: load history holds {Count} completed settled key(s); {Failed} failed earlier today and wait for tomorrow",
            done.Count(k => !k.StartsWith("maint;day=", StringComparison.Ordinal) && !k.StartsWith("maint;win;", StringComparison.Ordinal)),
            failed.Count);
        return new SoCalGasLoadHistorySnapshot(true, done, failed, thisHour);
    }
}

/// <summary>The stored Daily Operations vendor floor (<c>arm.VendorFloor</c>), or "unavailable".</summary>
internal sealed record VendorFloorState(bool Available, DateTime? FloorDate, DateTimeOffset? ProbedAt)
{
    public static VendorFloorState Unavailable { get; } = new(false, null, null);
}

/// <summary>Reads and writes <c>arm.VendorFloor</c> through its procedures; a seam for tests.</summary>
internal interface IVendorFloorStore
{
    /// <summary>The stored floor; <see cref="VendorFloorState.Unavailable"/> when the read failed (then: no fill units).</summary>
    Task<VendorFloorState> ReadAsync(CancellationToken ct);

    /// <summary>Stores a probed floor (<c>arm.usp_SetVendorFloor</c>). Throws on failure.</summary>
    Task WriteAsync(DateTime floorDate, DateTimeOffset probedAtCentral, CancellationToken ct);
}

internal sealed class SqlVendorFloorStore : IVendorFloorStore
{
    private readonly string _connectionString;
    private readonly ILogger _logger;

    public SqlVendorFloorStore(string connectionString, ILogger logger)
    {
        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task<VendorFloorState> ReadAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            await using var cmd = new SqlCommand("arm.usp_GetVendorFloor", conn)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = 60
            };

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                return new VendorFloorState(true, null, null); // never probed: no fill until the probe stores one

            return new VendorFloorState(true,
                reader.GetDateTime(reader.GetOrdinal("FloorDate")),
                reader.GetDateTimeOffset(reader.GetOrdinal("ProbedAt")));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("SoCalGas: could not read arm.usp_GetVendorFloor ({Error}); no Daily Operations fill this run", ex.Message);
            return VendorFloorState.Unavailable;
        }
    }

    public async Task WriteAsync(DateTime floorDate, DateTimeOffset probedAtCentral, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand("arm.usp_SetVendorFloor", conn)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 60
        };
        cmd.Parameters.Add("@FloorDate", SqlDbType.Date).Value = floorDate.Date;
        cmd.Parameters.Add("@ProbedAt", SqlDbType.DateTimeOffset).Value = probedAtCentral;
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) { }
    }
}
