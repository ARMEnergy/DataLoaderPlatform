using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Polly.Timeout;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// The status matrix (design §3) with fake HTTP handlers: how each answer is classified (unit,
/// endpoint or run stop), what the Polly policy retries, how long it waits, and that every send
/// passes the budget and auth handlers. No network.
/// </summary>
public class GaslyticsStatusMatrixTests
{
    private const string What = "pipeline-flows day 2026-12-13 page 1";
    private const string Uri = "https://api.ci.spglobal.com/analytics/gas/na-gas/v1/pipeline-flows?page=1";

    private static async Task<Exception> Classify(HttpResponseMessage response, GaslyticsSettings? s = null)
    {
        var http = new StubHandler((_, _) => response);
        var api = Make.Api(http, s ?? Make.Settings());
        var ex = await Record.ExceptionAsync(() => api.GetJsonAsync(Uri, What, CancellationToken.None));
        Assert.NotNull(ex);
        Assert.Single(http.Requests);   // the client never re-sends a final status itself
        return ex!;
    }

    // ---- final statuses (after the policy) -> the action -----------------------------------------

    [Fact]
    public async Task Http401StopsTheRun()
    {
        var ex = await Classify(Http.Status(401, "{\"status\":401,\"error\":\"Unauthorized\"}"));
        Assert.IsType<GaslyticsRunStopException>(ex);
        Assert.Contains("HTTP 401", ex.Message);
    }

    [Fact]
    public async Task Http403WithAnEntitlementWarningStopsOnlyThisEndpoint()
    {
        var ex = await Classify(Http.Status(403, "{\"metadata\":{\"warning\":\"You are not entitled to this dataset\"}}"));
        Assert.IsType<GaslyticsEndpointStopException>(ex);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"status\":403,\"error\":\"Forbidden\"}")]
    [InlineData("{\"metadata\":{\"warning\":null}}")]
    [InlineData("<html>forbidden</html>")]
    public async Task Http403WithoutAnEntitlementWarningStopsTheRun(string body)
    {
        var ex = await Classify(Http.Status(403, body));
        Assert.IsType<GaslyticsRunStopException>(ex);
    }

    [Fact]
    public async Task Http404StopsTheEndpoint()
    {
        var ex = await Classify(Http.Status(404));
        Assert.IsType<GaslyticsEndpointStopException>(ex);
    }

    [Fact]
    public async Task Http422FailsTheUnitOnlyAndQuotesTheCause()
    {
        var ex = await Classify(Http.Status(422,
            "{\"timestamp\":\"2026-12-16T10:00:00\",\"status\":422,\"error\":\"Unprocessable Entity\"," +
            "\"path\":\"/pipeline-flows\",\"cause\":\"sorting is not allowed on these fields: geographyPovId\",\"Request-ID\":\"abc\"}"));

        Assert.IsType<GaslyticsUnitException>(ex);   // exactly: not a run or endpoint stop
        Assert.Contains("HTTP 422", ex.Message);
        Assert.Contains("sorting is not allowed on these fields: geographyPovId", ex.Message);
    }

    [Fact]
    public async Task A429WithTheDailyQuotaSpentStopsTheRun()
    {
        var ex = await Classify(Http.Status(429, "", (GaslyticsHttp.RemainingDayHeader, "0")));
        Assert.IsType<GaslyticsRunStopException>(ex);
        Assert.Contains("DAILY quota", ex.Message);
    }

    [Fact]
    public async Task A429ThatOutlivedEveryRetryStopsTheRun()
    {
        var ex = await Classify(Http.Status(429, "", (GaslyticsHttp.RemainingDayHeader, "1234")));
        Assert.IsType<GaslyticsRunStopException>(ex);
        Assert.Contains("persisted through every retry", ex.Message);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    public async Task ARedirectIsNotFollowedAndFailsTheUnit(int status)
    {
        var ex = await Classify(Http.Status(status, "", ("Location", "https://elsewhere.example.com/login")));
        Assert.IsType<GaslyticsUnitException>(ex);
        Assert.Contains("not followed", ex.Message);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task ATransientStatusThatOutlivedTheRetriesFailsTheUnit(int status)
    {
        var ex = await Classify(Http.Status(status, "upstream timed out"));
        Assert.IsType<GaslyticsUnitException>(ex);
        Assert.Contains($"HTTP {status}", ex.Message);
    }

    // ---- 200 shapes -----------------------------------------------------------------------------

    [Fact]
    public async Task A200CarryingTheErrorEnvelopeFailsTheUnit()
    {
        var ex = await Classify(Http.Ok(
            "{\"timestamp\":\"2026-12-16T10:00:00\",\"status\":500,\"error\":\"Internal Server Error\",\"cause\":\"backend unavailable\"}"));
        Assert.IsType<GaslyticsUnitException>(ex);
        Assert.Contains("error envelope", ex.Message);
        Assert.Contains("backend unavailable", ex.Message);
    }

    [Theory]
    [InlineData("{\"metadata\":{\"count\":0},\"results\":[],\"status\":\"OK\"}")]
    [InlineData("{\"metadata\":{\"count\":0},\"results\":null,\"aggResultValue\":[]}")]
    [InlineData("{\"results\":null,\"aggResultValue\":[{\"flowDate\":\"2021-12-16T00:00:00\"}]}")]
    public async Task A200WithDataIsReturnedEvenIfItAlsoCarriesAStatusField(string body)
    {
        var api = Make.Api(new StubHandler((_, _) => Http.Ok(body)), Make.Settings());
        using var doc = await api.GetJsonAsync(Uri, What, CancellationToken.None);
        Assert.Equal(System.Text.Json.JsonValueKind.Object, doc.RootElement.ValueKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n")]
    [InlineData("<html>gateway</html>")]
    [InlineData("{\"metadata\":{\"count\":5")]
    public async Task AnEmptyOrNonJson200IsTransientAndReRequested(string body)
    {
        var s = Make.Settings(x => x.RetryCount = 2);
        var http = new StubHandler((_, _) => Http.Ok(body));
        var api = Make.Api(http, s);

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => api.GetJsonAsync(Uri, What, CancellationToken.None));
        Assert.Contains("truncated response", ex.Message);
        Assert.Equal(3, http.Requests.Count);

        // ... and recovers when a later answer is whole.
        var good = new StubHandler((_, n) => Http.Ok(n == 1 ? body : "{\"metadata\":{\"count\":0},\"results\":[]}"));
        using var doc = await Make.Api(good, s).GetJsonAsync(Uri, What, CancellationToken.None);
        Assert.Equal(2, good.Requests.Count);
    }

    // ---- the Polly policy (inside the client pipeline) ------------------------------------------

    [Theory]
    [InlineData(408, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(504, true)]
    [InlineData(200, false)]
    [InlineData(302, false)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(422, false)]
    public void TheRetryPredicateMatchesTheMatrix(int status, bool retried) =>
        Assert.Equal(retried, GaslyticsHttp.IsRetryable(new HttpResponseMessage((HttpStatusCode)status)));

    [Fact]
    public void A429IsRetriedUnlessItIsTheDailyQuota()
    {
        Assert.True(GaslyticsHttp.IsRetryable(Http.Status(429)));
        Assert.True(GaslyticsHttp.IsRetryable(Http.Status(429, "", (GaslyticsHttp.RemainingDayHeader, "17"))));
        Assert.False(GaslyticsHttp.IsRetryable(Http.Status(429, "", (GaslyticsHttp.RemainingDayHeader, "0"))));
        Assert.True(GaslyticsHttp.IsDailyQuota(Http.Status(429, "", (GaslyticsHttp.RemainingDayHeader, "0"))));
        Assert.False(GaslyticsHttp.IsDailyQuota(Http.Status(503, "", (GaslyticsHttp.RemainingDayHeader, "0"))));
    }

    [Fact]
    public void A429WaitsRetryAfterThenRateLimitResetThenOneSecondCappedAtAMinute()
    {
        var delta = Http.Status(429);
        delta.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
        Assert.Equal(TimeSpan.FromSeconds(7), GaslyticsHttp.Delay(1, 5000, delta));

        var huge = Http.Status(429);
        huge.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(600));
        Assert.Equal(TimeSpan.FromSeconds(60), GaslyticsHttp.Delay(1, 5000, huge));

        var date = Http.Status(429);
        date.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(30));
        Assert.InRange(GaslyticsHttp.Delay(1, 5000, date), TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(31));

        Assert.Equal(TimeSpan.FromSeconds(3), GaslyticsHttp.Delay(1, 5000, Http.Status(429, "", (GaslyticsHttp.RateLimitResetHeader, "3"))));
        Assert.Equal(TimeSpan.FromSeconds(1), GaslyticsHttp.Delay(3, 5000, Http.Status(429)));
    }

    [Fact]
    public void OtherRetriesBackOffExponentially()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), GaslyticsHttp.Delay(1, 5000, Http.Status(503)));
        Assert.Equal(TimeSpan.FromSeconds(10), GaslyticsHttp.Delay(2, 5000, Http.Status(503)));
        Assert.Equal(TimeSpan.FromSeconds(20), GaslyticsHttp.Delay(3, 5000, null));
    }

    private static HttpClient PolicyClient(StubHandler inner, int retryCount = 3, int timeoutSeconds = 10, ListLogger? log = null,
        string credential = Make.Credential) =>
        new(new PolicyHttpMessageHandler(GaslyticsHttp.Build(retryCount, 1, timeoutSeconds, (Microsoft.Extensions.Logging.ILogger?)log ?? NullLogger.Instance, () => credential))
        {
            InnerHandler = inner
        })
        { Timeout = Timeout.InfiniteTimeSpan };

    [Fact]
    public async Task TransientStatusesAreRetriedUntilSuccess()
    {
        var http = new StubHandler((_, n) => n < 3 ? Http.Status(503) : Http.Ok("{}"));
        using var response = await PolicyClient(http).GetAsync(Uri);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, http.Requests.Count);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(422)]
    [InlineData(302)]
    public async Task DeterministicStatusesAreNeverRetried(int status)
    {
        var http = new StubHandler((_, _) => Http.Status(status));
        using var response = await PolicyClient(http).GetAsync(Uri);
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task TheDailyQuota429IsNeverRetried()
    {
        var http = new StubHandler((_, _) => Http.Status(429, "", (GaslyticsHttp.RemainingDayHeader, "0")));
        using var response = await PolicyClient(http).GetAsync(Uri);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task APerSecond429IsRetriedAfterItsWait()
    {
        var http = new StubHandler((_, n) => n == 1 ? Http.Status(429, "", (GaslyticsHttp.RemainingDayHeader, "500")) : Http.Ok("{}"));
        var started = DateTime.UtcNow;
        using var response = await PolicyClient(http).GetAsync(Uri);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, http.Requests.Count);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(900), "No Retry-After: the wait is 1 s, not the 1 ms backoff.");
    }

    /// <summary>The per-attempt timeout lives INSIDE the retry (the EIA lesson): a hung attempt is retried.</summary>
    [Fact]
    public async Task AHungAttemptTimesOutAndIsRetried()
    {
        var http = new StubHandler(async (_, n, ct) =>
        {
            if (n == 1) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Http.Ok("{}");
        });

        using var response = await PolicyClient(http, retryCount: 1, timeoutSeconds: 1).GetAsync(Uri);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task ATimeoutThatOutlivesTheRetriesSurfacesAsATimeoutNotAClientCancellation()
    {
        var http = new StubHandler(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Http.Ok("{}");
        });

        await Assert.ThrowsAsync<TimeoutRejectedException>(() => PolicyClient(http, retryCount: 0, timeoutSeconds: 1).GetAsync(Uri));
    }

    [Fact]
    public async Task AConnectionResetIsRetried()
    {
        var http = new StubHandler((_, n) => n == 1 ? throw new HttpRequestException("connection reset by peer") : Http.Ok("{}"));
        using var response = await PolicyClient(http).GetAsync(Uri);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public void TheShippedRetryBudgetIsAbout395SecondsPerRequest()
    {
        var s = new GaslyticsSettings { RetryCount = 3, HttpTimeoutSeconds = 90, RetryDelayMs = 5000 };
        Assert.Equal(395, GaslyticsHttp.WorstCaseSeconds(s), precision: 0);
    }

    // ---- budget and auth handlers ---------------------------------------------------------------

    private static (HttpClient Client, GaslyticsRequestMeter Meter, GaslyticsRunGuard Guard) Budgeted(
        IGaslyticsRequestLedger ledger, StubHandler inner, bool withPolicy = false)
    {
        var meter = new GaslyticsRequestMeter();
        var guard = new GaslyticsRunGuard();
        HttpMessageHandler handler = new GaslyticsBudgetHandler(ledger, meter, guard, NullLogger.Instance) { InnerHandler = inner };
        if (withPolicy)
            handler = new PolicyHttpMessageHandler(GaslyticsHttp.Build(3, 1, 10, NullLogger.Instance, () => Make.Credential))
            {
                InnerHandler = handler
            };
        return (new HttpClient(handler), meter, guard);
    }

    [Fact]
    public async Task EverySendReservesOneRequestIncludingEachRetry()
    {
        var ledger = FakeLedger.Granting();
        var http = new StubHandler((_, n) => n < 3 ? Http.Status(503) : Http.Ok("{}"));
        var (client, meter, guard) = Budgeted(ledger, http, withPolicy: true);

        using var response = await client.GetAsync(Uri);

        Assert.Equal(3, ledger.Calls);
        Assert.Equal(3, meter.RequestsThisRun);
        Assert.Equal(3, meter.LedgerUsed);
        Assert.False(guard.IsTripped);
    }

    [Fact]
    public async Task TheLedgerCapStopsTheRunAndSendsNothing()
    {
        var ledger = new FakeLedger(_ => new GaslyticsBudgetReservation(false, 15_000, 15_000, new DateTime(2026, 12, 16)));
        var http = new StubHandler((_, _) => Http.Ok("{}"));
        var (client, meter, guard) = Budgeted(ledger, http, withPolicy: true);

        var ex = await Assert.ThrowsAsync<GaslyticsRunStopException>(() => client.GetAsync(Uri));

        Assert.Contains("DAILY REQUEST BUDGET", ex.Message);
        Assert.Empty(http.Requests);
        Assert.Equal(1, ledger.Calls);        // a run stop is not retried
        Assert.True(guard.IsTripped);
        Assert.Equal(0, meter.RequestsThisRun);
    }

    [Fact]
    public async Task AnUnreadableLedgerFailsClosed()
    {
        var ledger = new FakeLedger(_ => throw new InvalidOperationException("Could not find stored procedure 'arm.usp_ReserveApiRequest'."));
        var http = new StubHandler((_, _) => Http.Ok("{}"));
        var (client, _, guard) = Budgeted(ledger, http);

        await Assert.ThrowsAsync<GaslyticsRunStopException>(() => client.GetAsync(Uri));
        Assert.Empty(http.Requests);
        Assert.True(guard.IsTripped);
        Assert.Contains("could not be checked", guard.Reason);
    }

    [Fact]
    public async Task EverySendCarriesTheBasicHeader()
    {
        var http = new StubHandler((_, n) => n == 1 ? Http.Status(503) : Http.Ok("{}"));
        var auth = new GaslyticsBasicAuthHandler(Options.Create(Make.Settings())) { InnerHandler = http };
        var client = new HttpClient(new PolicyHttpMessageHandler(GaslyticsHttp.Build(3, 1, 10, NullLogger.Instance, () => Make.Credential))
        {
            InnerHandler = auth
        });

        using var response = await client.GetAsync(Uri);

        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Equal($"Basic {Make.Base64}", r.Authorization));
        Assert.Equal(Make.Credential, System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(Make.Base64)));
    }

    [Theory]
    [InlineData("SEE_DB")]
    [InlineData("")]
    public async Task AnUnresolvedCredentialSendsNothingAndStopsTheRun(string credential)
    {
        var http = new StubHandler((_, _) => Http.Ok("{}"));
        var auth = new GaslyticsBasicAuthHandler(Options.Create(Make.Settings(s => s.BasicCredential = credential))) { InnerHandler = http };

        await Assert.ThrowsAsync<GaslyticsRunStopException>(() => new HttpClient(auth).GetAsync(Uri));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task ThePaceLimiterSpacesRequestStartsAndZeroMeansUnpaced()
    {
        var limiter = new GaslyticsRateLimiter(5);   // 200 ms apart
        var http = new StubHandler((_, _) => Http.Ok("{}"));
        var client = new HttpClient(new GaslyticsRateLimitingHandler(limiter) { InnerHandler = http });

        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 4; i++) (await client.GetAsync(Uri)).Dispose();
        Assert.True(watch.ElapsedMilliseconds >= 550, $"4 starts at 5/s took only {watch.ElapsedMilliseconds} ms.");
        Assert.Equal(4, http.Requests.Count);

        var unpaced = new GaslyticsRateLimiter(0);
        watch.Restart();
        for (var i = 0; i < 20; i++) await unpaced.WaitAsync(CancellationToken.None);
        Assert.True(watch.ElapsedMilliseconds < 500);
    }

    // ---- probes (§4.1) --------------------------------------------------------------------------

    [Fact]
    public async Task VendorMinIsTheEarliestDailyDayFromOneGroupByRequest()
    {
        var http = new StubHandler((_, _) => Http.Ok(Vendor.GroupBy(new[] { new DateTime(2022, 1, 3), new DateTime(2021, 12, 16), new DateTime(2022, 2, 1) })));
        var probe = new GaslyticsProbe(Make.Api(http, Make.Settings()), NullLogger.Instance);

        Assert.Equal(new DateTime(2021, 12, 16), await probe.VendorMinAsync(Make.Today, CancellationToken.None));

        var r = Assert.Single(http.Requests);
        Assert.Equal("dateFrequency = \"Daily\" AND flowDate <= \"2022-02-14\"", r.Query("filter"));   // today-5y+60d
        Assert.Equal("flowDate", r.Query("GroupBy"));
        Assert.EndsWith("/pipeline-flows", r.Uri.AbsolutePath);
    }

    [Fact]
    public async Task VendorMinIsNullWhenNothingMatches()
    {
        var http = new StubHandler((_, _) => Http.Ok(Vendor.GroupBy(Array.Empty<DateTime>())));
        Assert.Null(await new GaslyticsProbe(Make.Api(http, Make.Settings()), NullLogger.Instance).VendorMinAsync(Make.Today, default));
    }

    [Fact]
    public async Task AggregateDiscoveryReturnsDistinctSortedPeriods()
    {
        var http = new StubHandler((_, _) => Http.Ok(Vendor.GroupBy(new[] { new DateTime(2026, 12, 10), new DateTime(2026, 12, 3), new DateTime(2026, 12, 10) })));
        var periods = await new GaslyticsProbe(Make.Api(http, Make.Settings()), NullLogger.Instance)
            .DiscoverAggregatesAsync("Weekly", CancellationToken.None);

        Assert.Equal(new[] { new DateTime(2026, 12, 3), new DateTime(2026, 12, 10) }, periods);
        Assert.Equal("dateFrequency = \"Weekly\"", http.Requests[0].Query("filter"));
    }

    [Theory]
    [InlineData("{\"metadata\":{\"count\":0},\"results\":[]}")]
    [InlineData("{\"metadata\":{\"count\":0},\"aggResultValue\":[{\"flowDate\":\"2026-12-10T06:00:00\"}]}")]
    [InlineData("{\"metadata\":{\"count\":0},\"aggResultValue\":[{\"other\":1}]}")]
    public async Task AMalformedProbeAnswerFails(string body)
    {
        var http = new StubHandler((_, _) => Http.Ok(body));
        await Assert.ThrowsAsync<GaslyticsUnitException>(() =>
            new GaslyticsProbe(Make.Api(http, Make.Settings()), NullLogger.Instance).DiscoverAggregatesAsync("Weekly", default));
    }
}
