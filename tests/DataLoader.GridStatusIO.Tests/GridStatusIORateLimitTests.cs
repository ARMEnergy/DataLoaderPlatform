using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using DataLoader.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.GridStatusIO.Tests;

/// <summary>
/// The vendor's request limit (2026-11-19 incident): HTTP 429 "Limit: 1200 per 1 hour" and
/// HTTP 403 "API requests limit reached" on a key shared with the legacy loader. A refusal of
/// the KEY must stop the whole run, never be retried on a seconds-scale backoff, and never be
/// reported as an entitlement problem; every request — retries included — must be throttled.
/// </summary>
public class GridStatusIORateLimitTests
{
    private const string SecretKey = "gsk_RATE_0a1b2c3d4e5f6789";
    private const string RateLimitBody = "{\"detail\":\"Too Many Requests. Limit: 1200 per 1 hour.\"}";
    private const string QuotaBody =
        "{\"detail\":\"API requests limit reached. Usage: 10,000, Limit: 1,000. Please visit your account settings\"}";
    private const string EmptyPage =
        "{\"status_code\":200,\"data\":[],\"meta\":{\"page\":1,\"hasNextPage\":false},\"dataset_metadata\":{}}";

    private static GridStatusIOSettings Settings(int requestDelayMs = 0) => new()
    {
        BaseUrl = "https://example.invalid/v1",
        ApiKey = SecretKey,
        RequestDelayMs = requestDelayMs,
        RetryCount = 3,
        RetryDelayMs = 1,
        HttpTimeoutSeconds = 30,
        MaxConcurrentWorkUnits = 1,
        WorkUnitTimeoutSeconds = 3600
    };

    private static DateTime Utc(int y, int m, int d, int h = 0) => new(y, m, d, h, 0, 0, DateTimeKind.Utc);

    private static GridStatusIOWorkUnit Unit(string dataset) => new()
    {
        Dataset = GridStatusIODescriptors.Find(dataset)!,
        StartUtc = Utc(2026, 11, 18, 6),
        EndUtc = Utc(2026, 11, 19, 6),
        ReportDay = new DateTime(2026, 11, 19),
        IsHot = true,
        ResumeKey = "k",
        Label = "test"
    };

    private static (GridStatusIOSourceReader Reader, StubHandler Stub) Reader(
        string dataset, GridStatusIOSettings settings, GridStatusIOQuotaGuard guard,
        Func<int, HttpResponseMessage> respond, GridStatusIORequestThrottle? throttle = null)
    {
        throttle ??= new GridStatusIORequestThrottle(settings.RequestDelayMs, TimeProvider.System);
        var stub = new StubHandler((_, n) => respond(n));
        var handler = new PolicyHttpMessageHandler(
            GridStatusIOHttp.Build(settings.RetryCount, settings.RetryDelayMs, settings.HttpTimeoutSeconds,
                NullLogger.Instance, settings.ApiKey, throttle)) { InnerHandler = stub };
        return (new GridStatusIOSourceReader(GridStatusIODescriptors.Find(dataset)!, new HttpClient(handler),
            settings, throttle, NullLogger.Instance, guard), stub);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    // ------------------------------------------------------------------ classification

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "", true)]
    [InlineData(HttpStatusCode.TooManyRequests, "Too Many Requests. Limit: 1200 per 1 hour.", true)]
    [InlineData(HttpStatusCode.Forbidden, "API requests limit reached. Usage: 10,000, Limit: 1,000.", true)]
    [InlineData(HttpStatusCode.Forbidden, "Not authorized to access this dataset", false)]
    [InlineData(HttpStatusCode.Forbidden, "", false)]
    [InlineData(HttpStatusCode.BadRequest, "limit must be <= 100000", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "rate limit", false)]
    public void OnlyARefusalOfTheKeyIsAQuotaRefusal(HttpStatusCode status, string detail, bool expected) =>
        Assert.Equal(expected, GridStatusIOSourceReader.IsQuotaRefusal(status, detail));

    [Fact]
    public void FourTwentyNineIsNoLongerATransientStatus()
    {
        Assert.False(GridStatusIOHttp.IsTransientStatus(HttpStatusCode.TooManyRequests));
        Assert.True(GridStatusIOHttp.IsTransientStatus(HttpStatusCode.ServiceUnavailable));
        Assert.True(GridStatusIOHttp.IsTransientStatus(HttpStatusCode.RequestTimeout));
    }

    // ------------------------------------------------------------------------ reader

    [Fact]
    public async Task A429IsNotRetriedTripsTheGuardAndSaysRateLimit()
    {
        using var guard = new GridStatusIOQuotaGuard();
        var (reader, stub) = Reader("aeso_load", Settings(), guard, _ =>
        {
            var r = Json(HttpStatusCode.TooManyRequests, RateLimitBody);
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1800));
            return r;
        });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));

        Assert.Single(stub.Requests);                       // one request, not 1 + RetryCount
        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Contains("RATE LIMIT", ex.Message);
        Assert.Contains("Retry-After: 1,800s", ex.Message);
        Assert.Contains("1200 per 1 hour", ex.Message);
        Assert.True(guard.IsTripped);
        Assert.True(guard.Token.IsCancellationRequested);
        Assert.Equal(ex.Message, guard.Reason);
    }

    [Fact]
    public async Task AQuota403IsReportedAsAQuotaNotAnEntitlementAndTripsTheGuard()
    {
        using var guard = new GridStatusIOQuotaGuard();
        var (reader, stub) = Reader("aeso_load", Settings(), guard, _ => Json(HttpStatusCode.Forbidden, QuotaBody));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));

        Assert.Single(stub.Requests);
        Assert.Contains("REQUEST QUOTA", ex.Message);
        Assert.DoesNotContain("not entitled", ex.Message);
        Assert.True(guard.IsTripped);
    }

    [Fact]
    public async Task AnEntitlement403FailsOnlyItsDatasetAndLeavesTheGuardAlone()
    {
        using var guard = new GridStatusIOQuotaGuard();
        var (reader, _) = Reader("aeso_load", Settings(), guard,
            _ => Json(HttpStatusCode.Forbidden, "{\"detail\":\"Not authorized to access this dataset\"}"));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));

        Assert.Contains("not entitled", ex.Message);
        Assert.False(guard.IsTripped);
    }

    [Fact]
    public async Task TheGuardKeepsTheFirstReasonAndNeverLeaksTheKey()
    {
        using var guard = new GridStatusIOQuotaGuard();
        var (reader, _) = Reader("aeso_load", Settings(), guard,
            _ => Json(HttpStatusCode.TooManyRequests, $"{{\"detail\":\"Limit: 1200 per 1 hour for {SecretKey}\"}}"));

        await Assert.ThrowsAsync<HttpRequestException>(() => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        guard.Trip("second reason");

        Assert.DoesNotContain(SecretKey, guard.Reason);
        Assert.NotEqual("second reason", guard.Reason);
    }

    [Fact]
    public async Task APollyRetryWaitsForTheSameThrottleAsEveryOtherRequest()
    {
        // 503 then 200. The first request takes the throttle slot; the Polly retry must wait for
        // the NEXT slot (400ms), not just its 1ms backoff — a retry spends the hourly budget too.
        var settings = Settings(requestDelayMs: 400);
        using var guard = new GridStatusIOQuotaGuard();
        var (reader, stub) = Reader("aeso_load", settings, guard, n => n == 1
            ? Json(HttpStatusCode.ServiceUnavailable, "{\"detail\":\"busy\"}")
            : Json(HttpStatusCode.OK, EmptyPage));

        var sw = Stopwatch.StartNew();
        await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None);
        sw.Stop();

        Assert.Equal(2, stub.Requests.Count);
        Assert.True(sw.ElapsedMilliseconds >= 350, $"retry was not throttled: {sw.ElapsedMilliseconds}ms");
    }

    // ------------------------------------------------------------------------ module

    private sealed class RecordingLoadLog : ILoadLogRepository
    {
        public List<string> Begun { get; } = new();
        public List<(string Key, string Error)> Failed { get; } = new();
        public List<string> Succeeded { get; } = new();
        private long _id;

        public Task<LoadLogHandle?> BeginAsync(string loaderId, Guid runId, string workUnitKey, string workUnitDisplay,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Begun.Add(workUnitKey);
            return Task.FromResult<LoadLogHandle?>(new LoadLogHandle
            {
                LoadLogId = ++_id, LoaderId = loaderId, WorkUnitKey = workUnitKey, StartedAtUtc = DateTime.UtcNow
            });
        }

        public Task CompleteSuccessAsync(LoadLogHandle handle, int recordsProcessed, CancellationToken cancellationToken)
        {
            Succeeded.Add(handle.WorkUnitKey);
            return Task.CompletedTask;
        }

        public Task CompleteFailureAsync(LoadLogHandle handle, string errorMessage, CancellationToken cancellationToken)
        {
            Failed.Add((handle.WorkUnitKey, errorMessage));
            return Task.CompletedTask;
        }

        public Task BeginRunAsync(Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task CompleteRunAsync(Guid runId, bool success, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NullSink : ISink<GridStatusIORow>
    {
        public Task<int> WriteAsync(IReadOnlyList<GridStatusIORow> rows, CancellationToken cancellationToken) =>
            Task.FromResult(rows.Count);
    }

    [Fact]
    public async Task ARateLimitStopsTheWholeRunBeforeAnotherRequestOrLoadLogRow()
    {
        // Three hot day units of aeso_load (explicit window, now = 2026-11-19 noon Central), then
        // pjm_load. Unit 1 reads empty (fine: hot), unit 2 gets 429. Unit 3 and every pjm_load
        // unit must make NO request and open NO load-log row; the run must fail and say why.
        var settings = Settings();
        settings.BackfillChunkDays = 1;   // three one-day units, so there is a unit after the 429
        settings.BackfillFrom = new DateTime(2026, 11, 17);
        settings.BackfillTo = new DateTime(2026, 11, 19);
        var guard = new GridStatusIOQuotaGuard();
        var loadLog = new RecordingLoadLog();
        var throttle = new GridStatusIORequestThrottle(0, TimeProvider.System);
        var clock = new FixedClock(Utc(2026, 11, 19, 10));   // 04:00 CST: only the backfill units exist
        var stub = new StubHandler((_, n) => n == 1
            ? (HttpStatusCode.OK, EmptyPage)
            : (HttpStatusCode.TooManyRequests, RateLimitBody));
        var http = new HttpClient(new PolicyHttpMessageHandler(
            GridStatusIOHttp.Build(settings.RetryCount, settings.RetryDelayMs, settings.HttpTimeoutSeconds,
                NullLogger.Instance, settings.ApiKey, throttle)) { InnerHandler = stub });

        IGridStatusIOPipeline Pipeline(string name)
        {
            var d = GridStatusIODescriptors.Find(name)!;
            return new GridStatusIOPipeline(d,
                new GridStatusIOWorkUnitProvider(d, settings, clock, NullLogger.Instance),
                new GridStatusIOSourceReader(d, http, settings, throttle, NullLogger.Instance, guard),
                new NullSink(), loadLog, settings, NullLogger.Instance);
        }

        var services = new ServiceCollection()
            .AddSingleton<IOptions<GridStatusIOSettings>>(Options.Create(settings))
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(guard)
            .AddSingleton<IReadOnlyList<IGridStatusIOPipeline>>(new[] { Pipeline("aeso_load"), Pipeline("pjm_load") })
            .BuildServiceProvider();

        var result = await new GridStatusIOModule().RunAsync(services,
            TestContext.Run());

        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal(new[] { "aeso_load;day=2026-11-17;run=20261119", "aeso_load;day=2026-11-18;run=20261119" },
            loadLog.Begun);
        Assert.Equal(new[] { "aeso_load;day=2026-11-17;run=20261119" }, loadLog.Succeeded);
        var failed = Assert.Single(loadLog.Failed);
        Assert.Contains("RATE LIMIT", failed.Error);

        Assert.False(result.Success);
        Assert.Contains("STOPPED", result.ErrorMessage);
        Assert.Contains("Not attempted (1): pjm_load", result.ErrorMessage);
        Assert.DoesNotContain(SecretKey, result.ErrorMessage);
    }
}
