using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Polly.Timeout;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// <see cref="GaslyticsBufferingHandler"/> reads the whole body INSIDE the retry policy's attempt,
/// so the per-attempt timeout covers the ~13 MB download (not only the headers) and a connection
/// dropped mid-body is retried. Fake transports and streams only; no network.
/// </summary>
public class GaslyticsBodyTimeoutTests
{
    private const string Uri = "https://api.ci.spglobal.com/analytics/gas/na-gas/v1/pipeline-flows?page=1";
    private const string GoodBody = "{\"metadata\":{\"count\":0,\"page\":1,\"pageSize\":10000},\"results\":[]}";

    /// <summary>The production nesting: retry + per-attempt timeout, then (optionally) the buffering handler, then the transport.</summary>
    private static HttpClient Client(StubHandler transport, int retryCount, int attemptTimeoutSeconds, bool buffering = true)
    {
        HttpMessageHandler inner = buffering ? new GaslyticsBufferingHandler { InnerHandler = transport } : transport;
        return new HttpClient(new PolicyHttpMessageHandler(
            GaslyticsHttp.Build(retryCount, 1, attemptTimeoutSeconds, NullLogger.Instance, () => Make.Credential))
        {
            InnerHandler = inner
        })
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };

    [Fact]
    public async Task ABodyThatStallsPastThePerAttemptTimeoutIsRetried()
    {
        var transport = new StubHandler((_, n) => n == 1 ? Ok(new StallingContent()) : Http.Ok(GoodBody));
        var watch = Stopwatch.StartNew();

        using var response = await Client(transport, retryCount: 2, attemptTimeoutSeconds: 1).GetAsync(Uri);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(GoodBody, await response.Content.ReadAsStringAsync());   // the retried body, already buffered
        Assert.Equal(2, transport.Requests.Count);
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(10));
    }

    /// <summary>Stalling on every attempt fails as a timeout, within (RetryCount+1) x HttpTimeoutSeconds + backoff.</summary>
    [Fact]
    public async Task ABodyThatAlwaysStallsFailsAsATimeoutWithinTheRetryBudget()
    {
        var transport = new StubHandler((_, _) => Ok(new StallingContent()));
        var budget = GaslyticsHttp.WorstCaseSeconds(new GaslyticsSettings { RetryCount = 2, HttpTimeoutSeconds = 1, RetryDelayMs = 1 });
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutRejectedException>(() => Client(transport, retryCount: 2, attemptTimeoutSeconds: 1).GetAsync(Uri));

        Assert.Equal(3, transport.Requests.Count);
        Assert.InRange(watch.Elapsed.TotalSeconds, 2.5, budget + 3);   // 3 attempts x 1 s, never the 30 s stall
    }

    [Fact]
    public async Task AConnectionResetMidBodyIsRetried()
    {
        var transport = new StubHandler((_, n) => n == 1 ? Ok(new ResettingContent()) : Http.Ok(GoodBody));

        using var response = await Client(transport, retryCount: 2, attemptTimeoutSeconds: 10).GetAsync(Uri);

        Assert.Equal(GoodBody, await response.Content.ReadAsStringAsync());
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task AResetThatPersistsSurfacesAsAnHttpRequestExceptionAfterTheRetries()
    {
        var transport = new StubHandler((_, _) => Ok(new ResettingContent()));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Client(transport, retryCount: 1, attemptTimeoutSeconds: 10).GetAsync(Uri));

        Assert.Equal(2, transport.Requests.Count);
        Assert.IsType<IOException>(ex.InnerException);
    }

    /// <summary>
    /// The contrast the handler exists for: without it, HttpClient buffers the body AFTER the policy
    /// has returned, so a reset mid-body is never retried.
    /// </summary>
    [Fact]
    public async Task WithoutTheBufferingHandlerAResetMidBodyIsNotRetried()
    {
        var transport = new StubHandler((_, n) => n == 1 ? Ok(new ResettingContent()) : Http.Ok(GoodBody));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Client(transport, retryCount: 2, attemptTimeoutSeconds: 10, buffering: false).GetAsync(Uri));

        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task TheApiClientGetsTheRetriedBodyAsJson()
    {
        var transport = new StubHandler((_, n) => n == 1 ? Ok(new StallingContent()) : Http.Ok(GoodBody));
        var api = new GaslyticsApiClient(Client(transport, retryCount: 1, attemptTimeoutSeconds: 1), Make.Settings(), NullLogger.Instance);

        using var doc = await api.GetJsonAsync(Uri, "pipeline-flows page 1", CancellationToken.None);

        Assert.Equal(0, doc.RootElement.GetProperty("metadata").GetProperty("count").GetInt32());
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task ACallersCancellationIsNotTurnedIntoARetry()
    {
        var transport = new StubHandler((_, _) => Ok(new StallingContent()));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var ex = await Record.ExceptionAsync(() => Client(transport, retryCount: 3, attemptTimeoutSeconds: 10).GetAsync(Uri, cts.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.Single(transport.Requests);
    }
}
