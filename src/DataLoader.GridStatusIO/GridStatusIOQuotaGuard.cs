namespace DataLoader.GridStatusIO;

/// <summary>
/// Stops the WHOLE run once the vendor says the API key is out of requests.
///
/// <para>
/// Every dataset shares one key, so a rate-limit (HTTP 429 "Limit: 1200 per 1 hour") or a
/// request-quota refusal (HTTP 403 "API requests limit reached") on one unit means every later
/// request will be refused too. Carrying on turns each remaining unit into a failed
/// <c>core.LoadLog</c> row AND spends more of the key that the legacy loader shares. On
/// 2026-11-19 that is exactly what happened: 453 units failed over 1h45m and the legacy
/// production loader lost its 20:00 and 21:00 Central runs.
/// </para>
///
/// <para>
/// The reader trips the guard and throws (that unit is recorded as failed with the vendor's
/// message); <see cref="GridStatusIOModule"/> runs each pipeline under <see cref="Token"/>, so
/// the remaining units are never started — no request, no load-log row — and the remaining
/// datasets are not attempted. They resume on the next run: nothing was recorded done.
/// </para>
/// </summary>
internal sealed class GridStatusIOQuotaGuard : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private string? _reason;

    /// <summary>Cancelled once <see cref="Trip"/> has been called.</summary>
    public CancellationToken Token => _cts.Token;

    public bool IsTripped => _reason is not null;

    /// <summary>Why the run was stopped (already redacted by the caller); null if not tripped.</summary>
    public string? Reason => _reason;

    /// <summary>Records the first reason and cancels <see cref="Token"/>. Later calls are no-ops.</summary>
    public void Trip(string reason)
    {
        if (Interlocked.CompareExchange(ref _reason, reason, null) is null)
            _cts.Cancel();
    }

    public void Dispose() => _cts.Dispose();
}
