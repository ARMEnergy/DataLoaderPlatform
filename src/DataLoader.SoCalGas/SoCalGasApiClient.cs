using System.Globalization;
using Microsoft.Extensions.Logging;
using Polly;

namespace DataLoader.SoCalGas;

/// <summary>A final answer (after the retry policy): status, the decoded-transfer body and what the loader reads from the headers.</summary>
/// <param name="CharSet">The <c>Content-Type</c> charset, or null (the body is then decoded by the page's usual charset).</param>
/// <param name="HasRetryAfter">True when a <c>Retry-After</c> header came with it (503 + Retry-After stops the run).</param>
/// <param name="Location">The <c>Location</c> of a 3xx (redirects are not followed), or null.</param>
/// <param name="FetchedAtUtc">When the response headers arrived: the read instant (<c>@SeenAt</c>, <c>@ReadAt</c>).</param>
internal sealed record SoCalGasResponse(
    int StatusCode,
    ReadOnlyMemory<byte> Body,
    string? MediaType,
    string? CharSet,
    bool HasRetryAfter,
    string? Location,
    DateTimeOffset FetchedAtUtc);

/// <summary>
/// The two Envoy requests and the one GET behind them. Classification is the caller's: every outcome is
/// HTTP 200 and the body decides (design §4). The URLs carry no secret (the site is anonymous), so they may
/// be logged.
/// </summary>
internal sealed class SoCalGasApiClient
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public SoCalGasApiClient(HttpClient http, SoCalGasSettings settings, ILogger logger)
    {
        _http = http;
        _logger = logger;
        var root = string.IsNullOrWhiteSpace(settings.BaseUrl) ? string.Empty : settings.BaseUrl.Trim();
        BaseUrl = root.EndsWith('/') ? root : root + "/";
    }

    public string BaseUrl { get; }

    /// <summary><c>…getDailyOperation?estimateDate=MM/dd/yyyy</c>. The date is ALWAYS sent: the no-date page lags (API §1.6).</summary>
    public string DailyOpsUri(DateTime estimateDate) =>
        $"{BaseUrl}{SoCalGasDescriptors.DailyOperations.Path}?estimateDate={estimateDate.ToString("MM/dd/yyyy", Inv)}";

    /// <summary>
    /// <c>…getMaintenanceImpactLedger?fromDate=MM/dd/yyyy&amp;toDate=MM/dd/yyyy</c> (inclusive both ends).
    /// Callers validate the range BEFORE building it (<see cref="LedgerScope.Create"/>): a bad <c>fromDate</c>
    /// draws a 223 MB all-zero page, a reversed range an empty one.
    /// </summary>
    public string LedgerUri(DateTime from, DateTime to) =>
        $"{BaseUrl}{SoCalGasDescriptors.Maintenance.Path}?fromDate={from.ToString("MM/dd/yyyy", Inv)}&toDate={to.ToString("MM/dd/yyyy", Inv)}";

    public async Task<SoCalGasResponse> GetAsync(string uri, long maxBytes, SoCalGasRetryTrail? trail, CancellationToken ct)
    {
        _logger.LogDebug("SoCalGas GET {Uri}", uri);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Options.Set(SoCalGasHttp.MaxBytesOption, maxBytes);
        if (trail is not null)
            request.SetPolicyExecutionContext(new Context { [SoCalGasHttp.TrailContextKey] = trail });

        // ResponseHeadersRead: SoCalGasBufferingHandler has already read the body INSIDE the retry attempt.
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        ReadOnlyMemory<byte> body;
        DateTimeOffset fetchedAt;
        if (response.Content is SoCalGasBufferedContent buffered)
        {
            body = buffered.Body;
            fetchedAt = buffered.HeadersAtUtc;
        }
        else
        {
            fetchedAt = DateTimeOffset.UtcNow;
            body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }

        return new SoCalGasResponse(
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
/// One logical GET under its own deadline (the TCEnergy/Eurostat pattern): the request with all its retries
/// must finish within <see cref="SoCalGasSettings.FetchBudgetSeconds"/>. When the deadline fires, the unit
/// fails NAMING the last problem the retry policy saw. Transport failures that outlasted the policy, and an
/// over-cap body, become ordinary unit failures with the cause in the message; a run-stop status is thrown
/// as <see cref="SoCalGasRunStopException"/> here, so no caller can miss it.
/// </summary>
internal sealed class SoCalGasFetcher
{
    private readonly SoCalGasSettings _settings;
    private readonly TimeSpan? _budget;

    /// <param name="budget">Overrides <see cref="SoCalGasSettings.FetchBudgetSeconds"/> (a test seam); null = the setting.</param>
    public SoCalGasFetcher(SoCalGasApiClient api, SoCalGasSettings settings, TimeSpan? budget = null)
    {
        Api = api;
        _settings = settings;
        _budget = budget ?? (settings.FetchBudgetSeconds > 0 ? TimeSpan.FromSeconds(settings.FetchBudgetSeconds) : null);
    }

    public SoCalGasApiClient Api { get; }

    /// <summary>GETs <paramref name="uri"/>; returns only a 200. Any other final status throws (run stop or unit failure).</summary>
    public async Task<SoCalGasResponse> FetchOkAsync(SoCalGasEndpoint endpoint, string uri, string what, CancellationToken ct)
    {
        var trail = new SoCalGasRetryTrail();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_budget is { } budget) deadline.CancelAfter(budget);

        SoCalGasResponse response;
        try
        {
            response = await Api.GetAsync(uri, _settings.MaxBytesFor(endpoint), trail, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new SoCalGasUnitException(
                $"{what}: not finished within its {_budget!.Value.TotalSeconds:N0}s fetch budget (WorkUnitTimeoutSeconds minus " +
                $"the stage allowance and ApplyCommandTimeoutSeconds) after {trail.Retries} retr(ies). Last problem: " +
                $"{trail.LastProblem ?? "the request in flight had not answered"}. Nothing was staged; the next run retries.", ex);
        }
        catch (SoCalGasBodyTooLargeException ex)
        {
            throw new SoCalGasUnitException(
                $"{what}: {ex.Message}. Not an Envoy page of the expected kind (the 223 MB all-zero ledger shape is one); " +
                "not retried. Raise MaxResponseBytes only after checking the body.", ex);
        }
        catch (Exception ex) when (SoCalGasHttp.IsTransport(ex) && !ct.IsCancellationRequested)
        {
            throw new SoCalGasUnitException(
                $"{what}: {SoCalGasHttp.Quote(ex.GetType().Name + ": " + ex.Message)} after {trail.Retries} retr(ies). " +
                "Transient (connection, DNS or TLS, as the legacy saw); the next run retries.", ex);
        }

        if (response.StatusCode != 200)
            throw SoCalGasHttp.StatusFailure(what, response);

        return response;
    }
}
