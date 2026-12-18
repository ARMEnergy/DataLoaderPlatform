using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.ERCOT;

/// <summary>The loader's stable keys from <c>core.LoadLog</c>; a seam so the pipeline is testable without a database.</summary>
internal interface IErcotLoadHistory
{
    Task<ErcotHistory> ReadAsync(DateTime failedSinceUtc, CancellationToken ct);
}

/// <summary>
/// One read per run of the loader's completed STABLE keys (the <c>EiaLoadHistory</c> / TCEnergy precedent,
/// §5.11): every key without a <c>;run=</c> or <c>;audit=</c> token (<c>day=</c>, <c>postday=</c>,
/// <c>fallback=</c>, <c>cmonth=</c>, <c>doc=…;pub=</c>, <c>fresh</c>), plus those that FAILED since midnight
/// Central, so the fill skips them until tomorrow. Read-only, against the PLATFORM database. Any failure
/// returns <see cref="ErcotHistory.Unavailable"/>: then no fill unit is built (the fail-safe direction).
/// </summary>
internal sealed class SqlErcotLoadHistory : IErcotLoadHistory
{
    internal const string Query =
        "SELECT WorkUnitKey, " +
        "MAX(CASE WHEN IsComplete = 1 THEN 1 ELSE 0 END) AS Done, " +
        "MAX(CASE WHEN IsComplete = 0 AND CompletedAtUtc >= @FailedSinceUtc THEN 1 ELSE 0 END) AS FailedSince " +
        "FROM core.LoadLog " +
        "WHERE LoaderId = @LoaderId " +
        "AND WorkUnitKey NOT LIKE '%;run=%' " +
        "AND WorkUnitKey NOT LIKE '%;audit=%' " +
        "AND (IsComplete = 1 OR CompletedAtUtc >= @FailedSinceUtc) " +
        "GROUP BY WorkUnitKey";

    private readonly string? _connectionString;
    private readonly ILogger _logger;

    public SqlErcotLoadHistory(string? loadLogConnectionString, ILogger logger)
    {
        _connectionString = loadLogConnectionString;
        _logger = logger;
    }

    public async Task<ErcotHistory> ReadAsync(DateTime failedSinceUtc, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            _logger.LogWarning("ERCOT: no Platform:LoadLogConnectionString, so no load history; the fill is off for this run");
            return ErcotHistory.Unavailable;
        }

        var done = new HashSet<string>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            await using var cmd = new SqlCommand(Query, conn) { CommandTimeout = 120 };
            cmd.Parameters.Add("@LoaderId", SqlDbType.NVarChar, 100).Value = ErcotModule.Id;
            cmd.Parameters.Add("@FailedSinceUtc", SqlDbType.DateTime2).Value = DateTime.SpecifyKind(failedSinceUtc, DateTimeKind.Unspecified);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = reader.GetString(0);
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
            _logger.LogWarning("ERCOT: could not read the load history ({Error}); the fill is off for this run", ex.Message);
            return ErcotHistory.Unavailable;
        }

        _logger.LogInformation("ERCOT: load history holds {Done} completed stable key(s); {Failed} failed earlier today", done.Count, failed.Count);
        return new ErcotHistory(true, done, failed);
    }
}

/// <summary>The applied annual DocIDs; a seam for tests.</summary>
internal interface IErcotAnnualState
{
    Task<ErcotAppliedAnnual> ReadAsync(CancellationToken ct);
}

/// <summary>
/// The highest DocID applied per (report type, year), read once per run from <c>arm.AnnualDocument</c>
/// (orchestrator rule from the SQL review: no unit for a listed DocID ≤ the applied one, so a lower
/// listing never fails 51605 on every run). Read-only; a failure returns
/// <see cref="ErcotAppliedAnnual.Unavailable"/> and no annual unit is built that run.
/// </summary>
internal sealed class SqlErcotAnnualState : IErcotAnnualState
{
    internal const string Query =
        "SELECT ReportTypeId, [Year], MAX(DocId) AS DocId FROM arm.AnnualDocument GROUP BY ReportTypeId, [Year]";

    private readonly string _connectionString;
    private readonly ILogger _logger;

    public SqlErcotAnnualState(string connectionString, ILogger logger)
    {
        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task<ErcotAppliedAnnual> ReadAsync(CancellationToken ct)
    {
        var map = new Dictionary<(int, int), long>();
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            await using var cmd = new SqlCommand(Query, conn) { CommandTimeout = 60 };
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                map[(reader.GetInt32(0), Convert.ToInt32(reader.GetValue(1)))] = reader.GetInt64(2);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("ERCOT: could not read arm.AnnualDocument ({Error}); no annual hub/zone unit this run", ex.Message);
            return ErcotAppliedAnnual.Unavailable;
        }

        return new ErcotAppliedAnnual(true, map);
    }
}

/// <summary>
/// The trailing complete-day point-count median for a DAM day (§5.9): the point count of each of the last
/// 7 stored days before <c>day</c> (rows at HE 1 N, a seek on the clustered key), median. Read-only; null on
/// failure or no history (the ±5% guard is then skipped with a warning).
/// </summary>
internal sealed class SqlErcotPointHistory : IErcotPointHistory
{
    public const int MedianDays = 7;

    private readonly string _connectionString;
    private readonly ILogger _logger;

    public SqlErcotPointHistory(string connectionString, ILogger logger)
    {
        _connectionString = connectionString;
        _logger = logger;
    }

    internal static string QueryFor(ErcotReport report) =>
        $"SELECT TOP ({MedianDays}) t.DeliveryDate, COUNT(*) AS Points " +
        $"FROM {(report.Kind == ErcotReportKind.DamLmp ? "arm.DamHourlyLmp" : "arm.DamSettlementPointPrice")} AS t " +
        "WHERE t.DeliveryDate < @Day AND t.DeliveryDate >= DATEADD(DAY, -45, @Day) AND t.HourEnding = 1 AND t.DSTFlag = 0 AND t.IsDeleted = 0 " +
        "GROUP BY t.DeliveryDate ORDER BY t.DeliveryDate DESC";

    public async Task<double?> MedianPointsAsync(ErcotReport report, DateTime day, CancellationToken ct)
    {
        var counts = new List<int>();
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            await using var cmd = new SqlCommand(QueryFor(report), conn) { CommandTimeout = 60 };
            cmd.Parameters.Add("@Day", SqlDbType.Date).Value = day.Date;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                counts.Add(reader.GetInt32(1));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("ERCOT {Report}: could not read the trailing point counts ({Error})", report.Name, ex.Message);
            return null;
        }

        return Median(counts);
    }

    public static double? Median(IReadOnlyCollection<int> counts)
    {
        if (counts.Count == 0) return null;
        var sorted = counts.OrderBy(x => x).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }
}

/// <summary>
/// Calls the bounded <c>arm.usp_ValidateLoad</c> after the run (§8.7, the Criterion rule). OBSERVATIONAL:
/// findings are logged and never fail the run, and a failure of the validator itself is logged too. Its
/// windows come from <see cref="ErcotWindows"/>, the provider's own helper (skill check 5).
/// </summary>
internal sealed class ErcotLoadValidator
{
    private readonly ErcotSettings _settings;
    private readonly ILogger _logger;

    public ErcotLoadValidator(ErcotSettings settings, ILogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task ValidateAsync(ErcotWindows windows, CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(_settings.ConnectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            await using var cmd = CreateCommand(conn, windows);

            var findings = 0;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                findings++;
                var severity = reader["Severity"] as string ?? "?";
                var check = reader["Check"] as string ?? "?";
                var detail = reader["Detail"] as string ?? string.Empty;
                if (string.Equals(severity, "INFO", StringComparison.OrdinalIgnoreCase))
                    _logger.LogInformation("ERCOT validation {Severity} {Check}: {Detail}", severity, check, detail);
                else
                    _logger.LogWarning("ERCOT validation {Severity} {Check}: {Detail}", severity, check, detail);
            }

            if (findings == 0) _logger.LogInformation("ERCOT validation: no findings");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("ERCOT validation could not run ({Error}); arm.usp_ValidateLoad findings for this run are unknown", ex.Message);
        }
    }

    /// <summary>The command, without opening a connection (a test seam for the timeout and windows).</summary>
    internal SqlCommand CreateCommand(SqlConnection connection, ErcotWindows w)
    {
        var cmd = new SqlCommand("arm.usp_ValidateLoad", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = Math.Max(30, _settings.ValidationCommandTimeoutSeconds)
        };

        cmd.Parameters.Add("@Today", SqlDbType.Date).Value = w.Today;
        cmd.Parameters.Add("@NowUtc", SqlDbType.DateTime2).Value = DateTime.SpecifyKind(w.StartedUtc, DateTimeKind.Unspecified);
        cmd.Parameters.Add("@AslFrom", SqlDbType.Date).Value = w.ValidatorAslFrom;
        cmd.Parameters.Add("@AslTo", SqlDbType.Date).Value = w.ValidatorAslTo;
        cmd.Parameters.Add("@ForecastFrom", SqlDbType.Date).Value = w.ValidatorForecastFrom;
        cmd.Parameters.Add("@ForecastTo", SqlDbType.Date).Value = w.ValidatorForecastTo;
        cmd.Parameters.Add("@DamSppFrom", SqlDbType.Date).Value = w.ValidatorDamFrom;
        cmd.Parameters.Add("@DamLmpFrom", SqlDbType.Date).Value = w.ValidatorDamFrom;
        cmd.Parameters.Add("@DamDeadlineHourCentral", SqlDbType.Int).Value = _settings.DamDeadlineHourCentral;
        cmd.Parameters.Add("@DamDeadlinePassed", SqlDbType.Bit).Value = w.DamDeadlinePassed;
        cmd.Parameters.Add("@ScedFrom", SqlDbType.Date).Value = w.ValidatorScedFrom;
        cmd.Parameters.Add("@ScedTo", SqlDbType.Date).Value = w.ValidatorScedTo;
        cmd.Parameters.Add("@ScedMaxGapMinutes", SqlDbType.Int).Value = _settings.ScedMaxGapMinutes;
        cmd.Parameters.Add("@CorrectionsEndpoints", SqlDbType.NVarChar, 400).Value =
            string.Join(",", (_settings.CorrectionsEndpoints ?? new List<string>()).Select(e => e.Trim()));
        cmd.Parameters.Add("@StaleStageHours", SqlDbType.Int).Value = Math.Max(1, _settings.StaleStageHours);
        return cmd;
    }
}
