namespace DataLoader.GridStatusIO;

/// <summary>
/// Spaces request STARTS at least <c>RequestDelayMs</c> apart across the whole loader (every
/// dataset shares one API key). The legacy loader slept 1s between requests and the vendor's
/// rate limits are undocumented, so this keeps the new loader no more aggressive than the old.
/// Retries inside the Polly policy are not throttled here; they have their own backoff.
/// </summary>
internal sealed class GridStatusIORequestThrottle
{
    private readonly TimeSpan _spacing;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset? _last;

    public GridStatusIORequestThrottle(int delayMs, TimeProvider clock)
    {
        _spacing = TimeSpan.FromMilliseconds(Math.Max(0, delayMs));
        _clock = clock;
    }

    public async Task WaitAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_last is not null && _spacing > TimeSpan.Zero)
            {
                var wait = _last.Value + _spacing - _clock.GetUtcNow();
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, _clock, ct).ConfigureAwait(false);
            }

            _last = _clock.GetUtcNow();
        }
        finally
        {
            _gate.Release();
        }
    }
}
