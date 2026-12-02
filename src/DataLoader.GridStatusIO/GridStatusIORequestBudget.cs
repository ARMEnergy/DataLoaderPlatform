using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.GridStatusIO;

/// <summary>The outcome of one reservation against the daily request budget.</summary>
internal readonly record struct GridStatusIOBudgetReservation(bool Granted, int Used, int Limit, DateTime BudgetDay);

/// <summary>Reserves one API request against the daily cap. One call per HTTP send.</summary>
internal interface IGridStatusIORequestBudget
{
    Task<GridStatusIOBudgetReservation> ReserveAsync(CancellationToken ct);
}

/// <summary>
/// The daily cap, kept in <c>arm.ApiRequestBudget</c> through <c>arm.usp_ReserveApiRequest</c>
/// (<c>sql/GridStatusIO/005</c>), so it is exact across processes and machines. The day is the
/// Central calendar day.
/// </summary>
internal sealed class SqlGridStatusIORequestBudget : IGridStatusIORequestBudget
{
    private readonly string _connectionString;
    private readonly int _limit;
    private readonly TimeProvider _clock;

    public SqlGridStatusIORequestBudget(string connectionString, int limit, TimeProvider clock)
    {
        _connectionString = connectionString;
        _limit = limit;
        _clock = clock;
    }

    public async Task<GridStatusIOBudgetReservation> ReserveAsync(CancellationToken ct)
    {
        var day = GridStatusIOTime.CentralDate(_clock.GetUtcNow().UtcDateTime);

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand("arm.usp_ReserveApiRequest", conn)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 30
        };
        cmd.Parameters.Add("@BudgetDay", SqlDbType.Date).Value = day;
        cmd.Parameters.Add("@DailyLimit", SqlDbType.Int).Value = _limit;
        var granted = cmd.Parameters.Add("@Granted", SqlDbType.Bit);
        granted.Direction = ParameterDirection.Output;
        var used = cmd.Parameters.Add("@Used", SqlDbType.Int);
        used.Direction = ParameterDirection.Output;

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        return new GridStatusIOBudgetReservation(
            granted.Value is bool b && b, used.Value is int u ? u : 0, _limit, day);
    }
}

/// <summary>Thrown INSTEAD of sending a request the budget refused (or could not check).</summary>
internal sealed class GridStatusIOBudgetException : Exception
{
    public GridStatusIOBudgetException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Sits INSIDE the Polly policy (registered after <c>AddPolicyHandler</c>, so it is the inner
/// handler), which means every actual send — each page and each retry — reserves one request
/// before it leaves. At the cap it trips <see cref="GridStatusIOQuotaGuard"/>, so the run stops
/// exactly as on a vendor 429: the remaining units make no request and open no load-log row,
/// and resume on the next run.
/// <para>
/// ⚠ FAILS CLOSED: if the budget cannot be checked (table not deployed, database down), no
/// request is sent and the run stops. An unchecked request could push the shared key past its
/// limit, and the vendor blocks a key until the 1st of the next month.
/// </para>
/// <para>
/// <see cref="GridStatusIOBudgetException"/> is not an <c>HttpRequestException</c>, so the retry
/// policy does not retry it.
/// </para>
/// </summary>
internal sealed class GridStatusIOBudgetHandler : DelegatingHandler
{
    private readonly IGridStatusIORequestBudget _budget;
    private readonly GridStatusIOQuotaGuard _guard;
    private readonly ILogger _logger;

    public GridStatusIOBudgetHandler(IGridStatusIORequestBudget budget, GridStatusIOQuotaGuard guard, ILogger logger)
    {
        _budget = budget;
        _guard = guard;
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        GridStatusIOBudgetReservation r;
        try
        {
            r = await _budget.ReserveAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The message carries no secret: SqlException text names the proc/table, never the key.
            var message = "GridStatusIO: the daily request budget could not be checked " +
                          $"({ex.GetType().Name}: {ex.Message}); no request was sent and the run is stopped. " +
                          "Is sql/GridStatusIO/005 deployed?";
            _guard.Trip(message);
            _logger.LogError("{Message}", message);
            throw new GridStatusIOBudgetException(message, ex);
        }

        if (!r.Granted)
        {
            var message = $"GridStatusIO DAILY REQUEST BUDGET reached: {r.Used}/{r.Limit} requests on " +
                          $"{GridStatusIOTime.IsoDate(r.BudgetDay)} (Central); the run is stopped and the " +
                          "remaining units resume on the next run after Central midnight.";
            _guard.Trip(message);
            _logger.LogWarning("{Message}", message);
            throw new GridStatusIOBudgetException(message);
        }

        if (r.Used >= r.Limit - 10)
            _logger.LogWarning("GridStatusIO: {Used}/{Limit} daily requests used ({Day} Central)",
                r.Used, r.Limit, GridStatusIOTime.IsoDate(r.BudgetDay));

        return await base.SendAsync(request, ct).ConfigureAwait(false);
    }
}
