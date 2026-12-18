using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>§4.1, §4.2: the status matrix, the outage circuit breaker, 429 handling, auth, the token and secrets.</summary>
public class ErcotHttpTests
{
    private static readonly ErcotRequest AslDay =
        ErcotRequest.Range(ErcotReports.Asl.ApiPath, "operatingDay", "DATE", new DateTime(2026, 12, 14), new DateTime(2026, 12, 14));

    private static string AslOk(SentRequest r) =>
        Envelope.Build(Envelope.Fields(ErcotReports.Asl), Array.Empty<object?[]>(), Envelope.EchoOf(r));

    private static Task<ErcotEnvelope> Get(Make.ApiRig rig) =>
        rig.Client.GetDataAsync(AslDay, ErcotReports.Asl.Fields, Array.Empty<string>(), "asl test", CancellationToken.None);

    [Theory]
    [InlineData(499, "")]
    [InlineData(504, "GatewayTimeout")]
    [InlineData(500, "")]
    [InlineData(502, "")]
    [InlineData(503, "")]
    [InlineData(408, "")]
    public async Task OutageAnswersAreRetried(int status, string body)
    {
        var rig = Make.Api((r, n) => n == 1 ? Http.Status(status, body) : Http.Json(AslOk(r)));
        await Get(rig);
        Assert.Equal(2, rig.Stub.Requests.Count);
        Assert.False(rig.Circuit.IsOpen);
    }

    [Fact]
    public async Task TwoConsecutiveSlowFailures_OpenTheCircuit_AndStopRetrying()
    {
        Make.ApiRig? rig = null;
        rig = Make.Api((_, _) => Http.Status(504, "GatewayTimeout"));
        rig.Stub.BeforeAnswer = _ => rig.Time.Advance(TimeSpan.FromSeconds(240));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => Get(rig));
        Assert.True(rig.Circuit.IsOpen);
        Assert.Equal(2, rig.Stub.Requests.Count); // the retry stopped at the second slow failure
        Assert.Contains("retries stopped because the api.ercot.com circuit opened", ex.Message);
        Assert.DoesNotContain("attempt(s)", ex.Message);

        // No further request leaves the process.
        await Assert.ThrowsAsync<ErcotCircuitOpenException>(() => Get(rig));
        Assert.Equal(2, rig.Stub.Requests.Count);
    }

    [Fact]
    public async Task AFast500IsNeutral_SlowFastSlowStillOpensTheCircuit()
    {
        // §4.2: a fast 5xx neither counts nor resets, so a degraded gateway mixing fast 503s with slow 504s trips it.
        Make.ApiRig? rig = null;
        rig = Make.Api((r, n) => Http.Status(n == 2 ? 503 : 504));
        rig.Stub.BeforeAnswer = _ => rig.Time.Advance(TimeSpan.FromSeconds(rig.Stub.Requests.Count == 2 ? 5 : 240));
        await Assert.ThrowsAsync<ErcotUnitException>(() => Get(rig));
        Assert.True(rig.Circuit.IsOpen);
        Assert.Equal(3, rig.Stub.Requests.Count);
    }

    [Fact]
    public async Task OnlyANon5xxAnswerResetsTheStreak()
    {
        Make.ApiRig? rig = null;
        rig = Make.Api((r, n) => n == 1 ? Http.Status(500) : Http.Json(AslOk(r)));
        rig.Stub.BeforeAnswer = _ => rig.Time.Advance(TimeSpan.FromSeconds(134));
        await Get(rig);
        Assert.False(rig.Circuit.IsOpen);
        Assert.Equal(0, rig.Circuit.ConsecutiveSlowFailures);

        var circuit = new ErcotApiCircuit(60);
        Assert.Equal(CircuitOutcome.Neutral, circuit.Classify(System.Net.HttpStatusCode.InternalServerError, TimeSpan.FromSeconds(5)));
        Assert.Equal(CircuitOutcome.Slow, circuit.Classify((System.Net.HttpStatusCode)499, TimeSpan.FromSeconds(240)));
        Assert.Equal(CircuitOutcome.Reset, circuit.Classify(System.Net.HttpStatusCode.BadRequest, TimeSpan.FromSeconds(240)));
        Assert.Equal(CircuitOutcome.Reset, circuit.Classify(System.Net.HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(1)));
        Assert.False(circuit.Record(CircuitOutcome.Slow, "slow"));
        Assert.False(circuit.Record(CircuitOutcome.Neutral, "fast 500"));
        Assert.Equal(1, circuit.ConsecutiveSlowFailures);
        Assert.False(circuit.Record(CircuitOutcome.Reset, "200"));
        Assert.Equal(0, circuit.ConsecutiveSlowFailures);
        Assert.False(circuit.Record(CircuitOutcome.Slow, "slow"));
        Assert.True(circuit.Record(CircuitOutcome.Slow, "slow"));
    }

    [Fact]
    public async Task APerAttemptTimeoutCountsAsASlowFailure()
    {
        Make.ApiRig? rig = null;
        var s = Make.Settings(x => { x.HttpTimeoutSeconds = 1; x.SlowFailureSeconds = 60; });
        var stub = new StubHandler(async (_, _, ct) =>
        {
            rig!.Time.Advance(TimeSpan.FromSeconds(61));
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        rig = Make.Api(stub, new FakeTokens(), s);
        await Assert.ThrowsAnyAsync<Exception>(() => Get(rig));
        Assert.True(rig.Circuit.IsOpen);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task AHungTokenHostStopsTheRun_AndLeavesTheCircuitAlone()
    {
        // A1: the mint runs OUTSIDE the per-attempt timeout and the slow-failure clock (auth is outermost).
        var s = Make.Settings(x => x.HttpTimeoutSeconds = 1);
        var tokenStub = new StubHandler(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var tokenClient = new HttpClient(tokenStub) { Timeout = Timeout.InfiniteTimeSpan };
        var tokens = new ErcotTokenProvider(() => tokenClient, s, TimeProvider.System, new ListLogger());
        var api = new StubHandler((_, _) => Http.Status(200));
        var rig = Make.Api(api, tokens, s);

        var ex = await Assert.ThrowsAsync<ErcotRunStopException>(() => Get(rig));
        Assert.Contains("token request failed", ex.Message);
        Assert.Equal(ErcotTokenProvider.Attempts, tokenStub.Requests.Count);
        Assert.Empty(api.Requests);
        Assert.False(rig.Circuit.IsOpen);
        Assert.Equal(0, rig.Circuit.ConsecutiveSlowFailures);
        Assert.Equal(0, rig.Meter.ApiRequests);
    }

    [Fact]
    public async Task A400IsNotRetried()
    {
        var rig = Make.Api((_, _) => Http.Status(400, RepoPaths.Fixture("api/sm_typo_param.json")));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => Get(rig));
        Assert.Contains("HTTP 400", ex.Message);
        Assert.Single(rig.Stub.Requests);
    }

    [Fact]
    public async Task A404StopsTheReport_A403StopsTheRun()
    {
        var notFound = Make.Api((_, _) => Http.Status(404, RepoPaths.Fixture("api/sm_unknown_report.json")));
        await Assert.ThrowsAsync<ErcotReportStopException>(() => Get(notFound));
        var forbidden = Make.Api((_, _) => Http.Status(403));
        await Assert.ThrowsAsync<ErcotRunStopException>(() => Get(forbidden));
    }

    [Fact]
    public async Task A401RefreshesOnce_ASecond401StopsTheRun()
    {
        var once = Make.Api((r, n) => n == 1 ? Http.Status(401) : Http.Json(AslOk(r)));
        await Get(once);
        Assert.Equal(1, once.Tokens.Refreshes);
        // The resend went back through the chain: paced, metered and seen by the circuit.
        Assert.Equal(2, once.Meter.ApiRequests);
        Assert.Equal("Bearer tok-AAAA-1111", once.Stub.Requests[0].Authorization);
        Assert.Equal("Bearer tok-BBBB-2222", once.Stub.Requests[1].Authorization);
        Assert.Equal(Make.SecretKey, once.Stub.Requests[1].SubscriptionKey);

        var twice = Make.Api((_, _) => Http.Status(401));
        var ex = await Assert.ThrowsAsync<ErcotRunStopException>(() => Get(twice));
        Assert.Equal(2, twice.Stub.Requests.Count);
        Assert.DoesNotContain("tok-", ex.Message);
    }

    [Fact]
    public async Task A429WaitsRetryAfterOnTheSharedLimiter_AndTooManyStopTheRun()
    {
        var rig = Make.Api((r, n) => n == 1 ? Http.TooMany(retryAfterSeconds: 1) : Http.Json(AslOk(r)));
        await Get(rig);
        Assert.Equal(1, rig.Meter.Api429);
        Assert.Equal(2, rig.Stub.Requests.Count);

        var storm = Make.Api((_, _) => Http.TooMany(), Make.Settings(s => s.Max429PerRun = 2));
        await Assert.ThrowsAsync<ErcotRunStopException>(() => Get(storm));
        Assert.True(storm.Guard.IsTripped);
        Assert.Equal(3, storm.Stub.Requests.Count);
        Assert.Contains("429", storm.Guard.Reason);
    }

    [Fact]
    public void RetryAfter_DeltaElseTheDefault_CappedAtAMinute()
    {
        var r = Http.TooMany(7);
        Assert.Equal(TimeSpan.FromSeconds(7), ErcotHttp.RetryAfter(r, 2000));
        Assert.Equal(TimeSpan.FromSeconds(2), ErcotHttp.RetryAfter(Http.TooMany(), 2000));
        Assert.Equal(TimeSpan.FromSeconds(60), ErcotHttp.RetryAfter(Http.TooMany(600), 2000));
    }

    [Fact]
    public async Task AnEmptyOrHtml200IsReRequested_ThenFails()
    {
        var rig = Make.Api((r, n) => n == 1 ? Http.Json("") : Http.Json(AslOk(r)));
        await Get(rig);
        Assert.Equal(2, rig.Stub.Requests.Count);

        var always = Make.Api((_, _) => Http.Json("<html>"));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => Get(always));
        Assert.Contains("truncated", ex.Message);
        Assert.Equal(4, always.Stub.Requests.Count);
    }

    [Fact]
    public void TimeoutCoupling_ShippedValues()
    {
        // (RetryCount+1) × HttpTimeoutSeconds + backoff + ApplyCommandTimeoutSeconds < WorkUnitTimeoutSeconds (§11.1, the EIA lesson).
        var s = new ErcotSettings();
        Assert.Equal(4 * 300 + 35, ErcotHttp.WorstCaseRequestSeconds(s), 3);
        Assert.Equal(2135, ErcotHttp.WorstCaseUnitSeconds(s), 3);
        Assert.True(ErcotHttp.WorstCaseUnitSeconds(s) < s.WorkUnitTimeoutSeconds);
        Assert.True(s.HttpTimeoutSeconds > 240, "the per-attempt timeout must exceed the gateway's 240 s cut");
        Assert.True(s.SlowFailureSeconds < 133, "a slow 500 (~134 s) must count as a slow failure");
    }

    // ---- token -------------------------------------------------------------------------------------

    private static string Jwt(DateTimeOffset exp)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("{\"alg\":\"none\"}")}.{B64($"{{\"exp\":{exp.ToUnixTimeSeconds()},\"name\":\"svc\"}}")}.sig";
    }

    private static (ErcotTokenProvider Provider, StubHandler Stub, ManualTime Time, ListLogger Log) Token(Func<SentRequest, int, HttpResponseMessage> respond)
    {
        var stub = new StubHandler(respond);
        var time = new ManualTime();
        var log = new ListLogger();
        var client = new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan };
        return (new ErcotTokenProvider(() => client, Make.Settings(), time, log), stub, time, log);
    }

    [Fact]
    public async Task Token_CachedUntilExpMinusFiveMinutes_ThenReminted()
    {
        (ErcotTokenProvider Provider, StubHandler Stub, ManualTime Time, ListLogger Log) t = default;
        t = Token((_, _) => Http.Json($"{{\"id_token\":\"{Jwt(t.Time!.GetUtcNow().AddHours(1))}\",\"token_type\":\"Bearer\"}}"));
        var first = await t.Provider.GetTokenAsync(CancellationToken.None);
        Assert.Equal(first, await t.Provider.GetTokenAsync(CancellationToken.None));
        Assert.Single(t.Stub.Requests);
        Assert.Equal(HttpMethod.Post, t.Stub.Requests[0].Method);

        t.Time.Advance(TimeSpan.FromMinutes(54));
        await t.Provider.GetTokenAsync(CancellationToken.None);
        Assert.Single(t.Stub.Requests);
        t.Time.Advance(TimeSpan.FromMinutes(2));
        await t.Provider.GetTokenAsync(CancellationToken.None);
        Assert.Equal(2, t.Stub.Requests.Count);
    }

    [Fact]
    public async Task Token_SingleFlightRefresh_ReusesAFreshToken()
    {
        var n = 0;
        var t = Token((_, _) => Http.Json($"{{\"id_token\":\"t{Interlocked.Increment(ref n)}.x.y\"}}"));
        var stale = await t.Provider.GetTokenAsync(CancellationToken.None);
        var fresh = await t.Provider.RefreshAsync(stale, CancellationToken.None);
        var again = await t.Provider.RefreshAsync(stale, CancellationToken.None);
        Assert.NotEqual(stale, fresh);
        Assert.Equal(fresh, again);
        Assert.Equal(2, t.Stub.Requests.Count);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Token_RefusedStatusesStopTheRun_WithoutRetry(int status)
    {
        var t = Token((_, _) => Http.Status(status, "{\"error\":\"invalid_grant\",\"error_description\":\"password=P@ss-SECRET-987\"}"));
        var ex = await Assert.ThrowsAsync<ErcotRunStopException>(() => t.Provider.GetTokenAsync(CancellationToken.None));
        Assert.Single(t.Stub.Requests);
        Assert.DoesNotContain("SECRET", ex.Message);
        Assert.DoesNotContain("b2clogin", ex.Message);
    }

    [Fact]
    public async Task Token_200WithoutIdTokenStopsTheRun_TransientsRetryThreeTimes()
    {
        var t = Token((_, _) => Http.Json("{\"access_token\":\"x\"}"));
        await Assert.ThrowsAsync<ErcotRunStopException>(() => t.Provider.GetTokenAsync(CancellationToken.None));

        var flaky = Token((_, n) => n < 3 ? Http.Status(503) : Http.Json("{\"id_token\":\"a.b.c\"}"));
        Assert.Equal("a.b.c", await flaky.Provider.GetTokenAsync(CancellationToken.None));
        Assert.Equal(3, flaky.Stub.Requests.Count);

        var down = Token((_, _) => Http.Status(500));
        await Assert.ThrowsAsync<ErcotRunStopException>(() => down.Provider.GetTokenAsync(CancellationToken.None));
        Assert.Equal(ErcotTokenProvider.Attempts, down.Stub.Requests.Count);
    }

    [Fact]
    public void Token_ExpIsReadFromTheJwt_55MinutesWithoutIt()
    {
        var exp = new DateTimeOffset(2026, 12, 17, 19, 0, 0, TimeSpan.Zero);
        Assert.Equal(exp, ErcotTokenProvider.ReadExp(Jwt(exp)));
        Assert.Null(ErcotTokenProvider.ReadExp("not-a-jwt"));
        Assert.Equal(TimeSpan.FromMinutes(55), ErcotTokenProvider.LifetimeWithoutExp);
    }

    // ---- secrets -----------------------------------------------------------------------------------

    [Fact]
    public async Task Secrets_NeverInLogsOrExceptionMessages_EvenWhenTheVendorEchoesThem()
    {
        var echo = $"{{\"message\":\"bad key {Make.SecretKey} for {Make.SecretTokenUrl} bearer tok-AAAA-1111\"}}";
        var rig = Make.Api((_, _) => Http.Status(400, echo));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => Get(rig));
        foreach (var secret in new[] { Make.SecretKey, "P%40ss-SECRET-987", "cid-SECRET", "tok-AAAA-1111" })
        {
            Assert.DoesNotContain(secret, ex.Message);
            Assert.DoesNotContain(secret, rig.Log.All);
        }
    }

    [Fact]
    public void Redact_StripsTheTokenUrlTheKeyAndTheBearer()
    {
        var s = Make.Settings();
        var text = $"url {Make.SecretTokenUrl} key {Make.SecretKey} token tok-ZZZZ-9999";
        var red = ErcotHttp.Redact(text, s, "tok-ZZZZ-9999");
        Assert.DoesNotContain("SECRET", red);
        Assert.DoesNotContain("tok-ZZZZ-9999", red);
    }

    [Fact]
    public void EveryHttpClientRemovesItsLoggers_AndNoneFollowsARedirect()
    {
        var module = File.ReadAllText(Path.Combine(RepoPaths.ModuleSource, "ErcotModule.cs"));
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(module, @"\.RemoveAllLoggers\(\)").Count);
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(module, @"AllowAutoRedirect = false").Count);
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(module, @"Timeout = Timeout\.InfiniteTimeSpan").Count);
    }

    [Fact]
    public void TheChainOrders_AuthOutermostOnTheApi_SerialMis_DashboardNever429()
    {
        var deps = new ErcotHttpDeps(Make.Settings(), new FakeTokens(), new ErcotRateLimiter(60), ErcotRateLimiter.FromIntervalMs(0),
            new ErcotApiCircuit(60), new ErcotRunGuard(), new ErcotRequestMeter(), TimeProvider.System, new ListLogger(), new SemaphoreSlim(1, 1));
        Assert.Equal(new[] { "ErcotAuthHandler", "PolicyHttpMessageHandler", "ErcotPacingHandler", "ErcotApiAttemptHandler", "ErcotBufferingHandler" },
            ErcotHttp.ApiHandlers.Select(f => f(deps).GetType().Name));
        Assert.Equal(new[] { "ErcotSerialHandler", "PolicyHttpMessageHandler", "ErcotPacingHandler", "ErcotBufferingHandler" },
            ErcotHttp.MisHandlers.Select(f => f(deps).GetType().Name));
    }

    [Fact]
    public async Task TheDashboard_A429IsNotRetried_ItStopsTheFuelMixPipeline()
    {
        var stub = new StubHandler((_, _) => Http.TooMany(1));
        var http = Make.Plain(stub, Make.Settings(), ErcotHttp.DashboardHandlers);
        await Assert.ThrowsAsync<ErcotReportStopException>(() => ErcotFuelMix.FetchAsync(http, Make.Settings(), CancellationToken.None));
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task Mis_IsSerial_EvenForTwoConcurrentDownloads()
    {
        var stub = new StubHandler(async (_, _, ct) =>
        {
            await Task.Delay(50, ct);
            return Http.Zip(Make.ZipOf("a.xlsx", "x"));
        });
        var s = Make.Settings();
        var mis = new ErcotMisClient(Make.Plain(stub, s, ErcotHttp.MisHandlers), s, new ListLogger());
        var doc = new MisDocument(1, "RTMLZHBSPP_2025", "c", "p", null, 2025, new DateTime(2026, 1, 1));
        await Task.WhenAll(mis.DownloadAsync(doc, "a", CancellationToken.None), mis.DownloadAsync(doc with { DocId = 2 }, "b", CancellationToken.None));
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal(1, stub.MaxInFlight);
    }

    [Fact]
    public async Task Mis_ADocListTimeoutSkipsTheReport_AfterOneRetry()
    {
        var stub = new StubHandler((_, _) => throw new Polly.Timeout.TimeoutRejectedException("timed out"));
        var s = Make.Settings();
        var mis = new ErcotMisClient(Make.Plain(stub, s, ErcotHttp.MisHandlers), s, new ListLogger());
        var ex = await Assert.ThrowsAsync<ErcotMisUnavailableException>(() =>
            mis.GetAnnualDocumentsAsync(ErcotReports.RtmHubZone, new DateTime(2026, 12, 17), CancellationToken.None));
        Assert.Contains("no answer within 60s", ex.Message);
        Assert.Equal(ErcotHttp.DocListRetryCount + 1, stub.Requests.Count);
        Assert.Equal(60, ErcotHttp.DocListTimeoutSeconds);
        Assert.True(ErcotHttp.IsMisDocList(new HttpRequestMessage(HttpMethod.Get, "https://www.ercot.com/misapp/servlets/IceDocListJsonWS?reportTypeId=13061")));
        Assert.False(ErcotHttp.IsMisDocList(new HttpRequestMessage(HttpMethod.Get, "https://www.ercot.com/misdownload/servlets/mirDownload?doclookupId=1")));
    }

    [Fact]
    public async Task AnArchiveDownload404FailsTheUnitOnly_AListOrDataPath404StopsTheReport()
    {
        var rig = Make.Api((_, _) => Http.Status(404, RepoPaths.Fixture("api/sm_unknown_report.json")));
        var doc = new ErcotArchiveDocument(1, "X_csv", "2026-10-31T05:50:00.000", new DateTime(2026, 10, 31, 5, 50, 0));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => rig.Client.DownloadArchiveCsvAsync("NP6-346-CD", doc, "t", CancellationToken.None));
        Assert.IsNotType<ErcotReportStopException>(ex);
        await Assert.ThrowsAsync<ErcotReportStopException>(() =>
            rig.Client.ListArchiveAsync("NP6-346-CD", new DateTime(2026, 10, 31), new DateTime(2026, 10, 31, 23, 59, 59), "t", CancellationToken.None));
    }
}
