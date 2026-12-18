using System.Data;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.Gaslytics;

/// <summary>The outcome of one reservation against the daily ledger.</summary>
internal readonly record struct GaslyticsBudgetReservation(bool Granted, int Used, int Limit, DateTime BudgetDay);

/// <summary>Reserves ONE request against the hard daily cap. Called once per HTTP send.</summary>
internal interface IGaslyticsRequestLedger
{
    Task<GaslyticsBudgetReservation> ReserveAsync(CancellationToken ct);
}

/// <summary>
/// The request ledger (P3): <c>arm.ApiRequestBudget</c> through <c>arm.usp_ReserveApiRequest</c>,
/// exact across processes. The ledger day is the UTC date (design §5, §12 item 6).
/// </summary>
internal sealed class SqlGaslyticsRequestLedger : IGaslyticsRequestLedger
{
    private readonly string _connectionString;
    private readonly int _limit;
    private readonly TimeProvider _clock;

    public SqlGaslyticsRequestLedger(string connectionString, int limit, TimeProvider clock)
    {
        _connectionString = connectionString;
        _limit = limit;
        _clock = clock;
    }

    public async Task<GaslyticsBudgetReservation> ReserveAsync(CancellationToken ct)
    {
        var day = _clock.GetUtcNow().UtcDateTime.Date;

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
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

        return new GaslyticsBudgetReservation(
            granted.Value is bool b && b, used.Value is int u ? u : 0, _limit, day);
    }
}

/// <summary>
/// What this run has spent: requests SENT by this process (the soft cap, §4.5) and the ledger's
/// last reported daily total (the fill stop). One run per process, so one meter.
/// </summary>
internal sealed class GaslyticsRequestMeter
{
    private int _requestsThisRun;
    private int _ledgerUsed;

    public int RequestsThisRun => Volatile.Read(ref _requestsThisRun);

    /// <summary>Today's ledger total as of the last reservation (0 before the first).</summary>
    public int LedgerUsed => Volatile.Read(ref _ledgerUsed);

    public void Record(GaslyticsBudgetReservation reservation)
    {
        Interlocked.Increment(ref _requestsThisRun);
        Volatile.Write(ref _ledgerUsed, reservation.Used);
    }
}

/// <summary>
/// Stops the WHOLE run (design §3: 401, a non-entitlement 403, a quota 429, the ledger cap, or a
/// ledger that cannot be read). Units not yet started then make no request and open no load-log
/// row; they resume on the next run, because nothing was recorded done. One run per process, so
/// one guard (the GridStatusIO precedent).
/// </summary>
internal sealed class GaslyticsRunGuard : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private string? _reason;

    public CancellationToken Token => _cts.Token;
    public bool IsTripped => Volatile.Read(ref _reason) is not null;

    /// <summary>Why the run was stopped (already redacted); null if it was not.</summary>
    public string? Reason => Volatile.Read(ref _reason);

    /// <summary>Records the first reason and cancels <see cref="Token"/>. Later calls are no-ops.</summary>
    public void Trip(string reason)
    {
        if (Interlocked.CompareExchange(ref _reason, reason, null) is null)
            _cts.Cancel();
    }

    public void Dispose() => _cts.Dispose();
}

/// <summary>
/// Sits INSIDE the retry policy, so every actual send (each page, each probe, each retry)
/// reserves one request before it leaves. At the cap, or when the ledger cannot be checked, it
/// trips <see cref="GaslyticsRunGuard"/> and sends nothing: it FAILS CLOSED, because the quota is
/// shared with the legacy loader until cutover and the vendor's own remaining-day header is not
/// monotonic (API §2.1). <see cref="GaslyticsRunStopException"/> is not retryable.
/// </summary>
internal sealed class GaslyticsBudgetHandler : DelegatingHandler
{
    private readonly IGaslyticsRequestLedger _ledger;
    private readonly GaslyticsRequestMeter _meter;
    private readonly GaslyticsRunGuard _guard;
    private readonly ILogger _logger;

    public GaslyticsBudgetHandler(
        IGaslyticsRequestLedger ledger, GaslyticsRequestMeter meter, GaslyticsRunGuard guard, ILogger logger)
    {
        _ledger = ledger;
        _meter = meter;
        _guard = guard;
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        GaslyticsBudgetReservation r;
        try
        {
            r = await _ledger.ReserveAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // SqlException text names the proc/table, never the credential.
            var message = "Gaslytics: the daily request ledger could not be checked " +
                          $"({ex.GetType().Name}: {ex.Message}); no request was sent and the run is stopped. " +
                          "Is sql/Gaslytics/003 (arm.usp_ReserveApiRequest) deployed?";
            _guard.Trip(message);
            _logger.LogError("{Message}", message);
            throw new GaslyticsRunStopException(message, ex);
        }

        if (!r.Granted)
        {
            var message = $"Gaslytics DAILY REQUEST BUDGET reached: {r.Used}/{r.Limit} requests on " +
                          $"{GaslyticsTime.Iso(r.BudgetDay)} (UTC ledger day); the run is stopped and the " +
                          "remaining units resume after 00:00 UTC.";
            _guard.Trip(message);
            _logger.LogWarning("{Message}", message);
            throw new GaslyticsRunStopException(message);
        }

        _meter.Record(r);

        if (r.Used >= r.Limit - 50)
            _logger.LogWarning("Gaslytics: {Used}/{Limit} daily requests used ({Day} UTC)",
                r.Used, r.Limit, GaslyticsTime.Iso(r.BudgetDay));

        return await base.SendAsync(request, ct).ConfigureAwait(false);
    }
}
