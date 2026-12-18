using System.Globalization;
using Microsoft.Extensions.Logging;
using Polly;

namespace DataLoader.PGE;

/// <summary>A final answer (after the retry policy).</summary>
/// <param name="FetchedAtUtc">When the response headers arrived: the forecast's <c>@SeenAt</c>.</param>
internal sealed record PgeResponse(
    int StatusCode,
    ReadOnlyMemory<byte> Body,
    string? MediaType,
    string? CharSet,
    bool HasRetryAfter,
    string? Location,
    DateTimeOffset FetchedAtUtc);

/// <summary>
/// One archive read: gas days A..B of one endpoint (P2). ⚠ The archive counts BACKWARD from <c>start_date</c>:
/// N = |end − start| + 1 days ending at <c>start_date</c>, whatever <c>end_date</c> is. So to read A..B this sends
/// <c>start_date=B&amp;end_date=A</c> and expects exactly {A..B} back (the forecast scope accepts the clipped
/// horizon too, design §4).
/// </summary>
internal sealed record ArchiveScope(PgeEndpoint Endpoint, DateTime From, DateTime To)
{
    public int Days => (To - From).Days + 1;

    /// <summary>The expected column dates, DESCENDING as the archive publishes them.</summary>
    public IReadOnlyList<DateTime> ExpectedDescending =>
        Enumerable.Range(0, Days).Select(i => To.AddDays(-i)).ToList();

    public static ArchiveScope Create(PgeEndpoint endpoint, DateTime from, DateTime to)
    {
        var f = from.Date;
        var t = to.Date;
        if (f > t)
            throw new PgeUnitException($"{endpoint.Name}: range {PgeTime.Iso(f)}..{PgeTime.Iso(t)} is reversed; refused without a request");
        if ((t - f).Days + 1 > PgeDescriptors.MaxActualDays)
            throw new PgeUnitException($"{endpoint.Name}: range {PgeTime.Iso(f)}..{PgeTime.Iso(t)} is longer than {PgeDescriptors.MaxActualDays} days");
        return new ArchiveScope(endpoint, f, t);
    }

    public override string ToString() => $"{Endpoint.Name} {PgeTime.Iso(From)}..{PgeTime.Iso(To)}";
}

/// <summary>The archive request and the one GET behind it. The URLs carry no secret, so they may be logged.</summary>
internal sealed class PgeApiClient
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public PgeApiClient(HttpClient http, PgeSettings settings, ILogger logger)
    {
        _http = http;
        _logger = logger;
        var root = string.IsNullOrWhiteSpace(settings.BaseUrl) ? string.Empty : settings.BaseUrl.Trim();
        BaseUrl = root.EndsWith('/') ? root : root + "/";
    }

    public string BaseUrl { get; }

    /// <summary><c>…archive?start_date={LATER}&amp;end_date={EARLIER}</c>: the later date ALWAYS goes in <c>start_date</c>.</summary>
    public string ArchiveUri(ArchiveScope scope) =>
        $"{BaseUrl}{scope.Endpoint.Path}?start_date={scope.To.ToString("yyyy-MM-dd", Inv)}&end_date={scope.From.ToString("yyyy-MM-dd", Inv)}";

    public async Task<PgeResponse> GetAsync(string uri, long maxBytes, PgeRetryTrail? trail, CancellationToken ct)
    {
        _logger.LogDebug("PGE GET {Uri}", uri);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Options.Set(PgeHttp.MaxBytesOption, maxBytes);
        if (trail is not null)
            request.SetPolicyExecutionContext(new Context { [PgeHttp.TrailContextKey] = trail });

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        ReadOnlyMemory<byte> body;
        DateTimeOffset fetchedAt;
        if (response.Content is PgeBufferedContent buffered)
        {
            body = buffered.Body;
            fetchedAt = buffered.HeadersAtUtc;
        }
        else
        {
            fetchedAt = DateTimeOffset.UtcNow;
            body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }

        return new PgeResponse(
            (int)response.StatusCode,
            body,
            response.Content.Headers.ContentType?.MediaType,
            response.Content.Headers.ContentType?.CharSet,
            response.Headers.RetryAfter is not null,
            response.Headers.Location?.ToString(),
            fetchedAt);
    }
}

/// <summary>
/// One logical GET under its own deadline (the TCEnergy/SoCalGas pattern); a deadline names the last problem,
/// transport failures and an over-cap body become unit failures, and every non-200 final status throws here
/// (run stop, the storage 301, or an ordinary failure). The 0-byte 200 is the reader's to classify.
/// </summary>
internal sealed class PgeFetcher
{
    private readonly PgeSettings _settings;
    private readonly TimeSpan? _budget;

    public PgeFetcher(PgeApiClient api, PgeSettings settings, TimeSpan? budget = null)
    {
        Api = api;
        _settings = settings;
        _budget = budget ?? (settings.FetchBudgetSeconds > 0 ? TimeSpan.FromSeconds(settings.FetchBudgetSeconds) : null);
    }

    public PgeApiClient Api { get; }

    public async Task<PgeResponse> FetchOkAsync(ArchiveScope scope, string what, CancellationToken ct)
    {
        var trail = new PgeRetryTrail();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_budget is { } budget) deadline.CancelAfter(budget);

        PgeResponse response;
        try
        {
            response = await Api.GetAsync(Api.ArchiveUri(scope), _settings.MaxResponseBytes, trail, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new PgeUnitException(
                $"{what}: not finished within its {_budget!.Value.TotalSeconds:N0}s fetch budget after {trail.Retries} retr(ies). " +
                $"Last problem: {trail.LastProblem ?? "the request in flight had not answered"}. Nothing was staged; the next run retries.", ex);
        }
        catch (PgeBodyTooLargeException ex)
        {
            throw new PgeUnitException($"{what}: {ex.Message}. Not an archive body; not retried.", ex);
        }
        catch (Exception ex) when (PgeHttp.IsTransport(ex) && !ct.IsCancellationRequested)
        {
            throw new PgeUnitException(
                $"{what}: {PgeHttp.Quote(ex.GetType().Name + ": " + ex.Message)} after {trail.Retries} retr(ies). Transient; the next run retries.", ex);
        }

        if (response.StatusCode != 200)
            throw PgeHttp.StatusFailure(what, response, scope.Endpoint);

        return response;
    }
}
