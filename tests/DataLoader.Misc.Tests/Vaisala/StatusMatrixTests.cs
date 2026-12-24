using System.Net;
using System.Net.Http.Headers;
using DataLoader.Core.Abstractions;
using DataLoader.Misc.Vaisala;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>
/// Design §7 / API doc §8 status matrix through the REAL named HttpClient (retry → limiter → per-attempt
/// timeout → buffering) over the fake vendor, plus the run guard and the 🔒 error-text rules.
/// </summary>
public sealed class StatusMatrixTests
{
    private static readonly DateOnly Day = Samples.D(2026, 12, 22);

    private static VaisalaWorkUnit AktinaUnit() => Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day);

    private static bool IsPage(HttpRequestMessage r) => r.RequestUri!.AbsolutePath.Contains("/forecasts/", StringComparison.Ordinal);

    private static (VaisalaHarness H, FakeVaisalaServer S) ThreeTierAnswering(HttpStatusCode status, string body)
    {
        var server = Samples.ThreeTierServer();
        server.Intercept = (r, _) => IsPage(r) ? FakeVaisalaServer.Json(status, body) : null;
        return (VaisalaHarness.ThreeTier(server), server);
    }

    [Fact]
    public async Task Empty_forecasts_is_a_zero_row_success()
    {
        var server = Samples.ThreeTierServer();
        using var h = VaisalaHarness.ThreeTier(server);
        Assert.Empty(await h.Reader().ReadAsync(AktinaUnit(), default));
        Assert.Single(server.PageRequests);
        Assert.False(h.Guard.IsTripped);
    }

    [Theory]
    [InlineData("{\"message\":\"request/query/limit must be <= 10\"}", "limit must be <= 10")]
    [InlineData("{\"errors\":[{\"code\":400,\"message\":\"Bad Request. (max_creation_time must use iso8601 format).\"}]}", "iso8601")]
    public async Task A_400_fails_the_unit_without_retry_and_quotes_the_vendor_reason(string body, string expected)
    {
        var (h, server) = ThreeTierAnswering(HttpStatusCode.BadRequest, body);
        using (h)
        {
            var ex = await Assert.ThrowsAsync<VaisalaRequestException>(() => h.Reader().ReadAsync(AktinaUnit(), default));
            Assert.Equal(400, ex.HttpStatus);
            Assert.Contains(expected, ex.Message);
            Assert.Single(server.PageRequests);
            Assert.False(h.Guard.IsTripped);
        }
    }

    [Fact]
    public async Task The_fake_vendor_itself_answers_400_for_a_limit_above_10()
    {
        // Guards the fake's semantics the paging tests rely on.
        var server = Samples.ThreeTierServer();
        using var h = VaisalaHarness.ThreeTier(server);
        var response = await h.Services.GetRequiredService<IHttpClientFactory>().CreateClient(VaisalaApis.ThreeTierId)
            .SendAsync(new HttpRequestMessage(HttpMethod.Get, Samples.BaseUrl3Tier + "/projects/Aktina%20Solar/forecasts/3TIER%20Blend?limit=11")
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Basic", Samples.BasicFor(Samples.User, Samples.Key)) },
            });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_404_fails_the_unit_without_retry()
    {
        var server = Samples.ThreeTierServer();
        using var h = VaisalaHarness.ThreeTier(server);
        var unit = Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina() with { Name = "aktina solar", Key = "aktina solar", PathValue = "aktina solar" }, Day);

        var ex = await Assert.ThrowsAsync<VaisalaRequestException>(() => h.Reader().ReadAsync(unit, default));
        Assert.Equal(404, ex.HttpStatus);
        Assert.Single(server.PageRequests);   // case-sensitive project name: 404, never retried
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task Transient_statuses_are_retried_RetryCount_times_then_fail(int status)
    {
        var (h, server) = ThreeTierAnswering((HttpStatusCode)status, "{\"message\":\"busy\"}");
        using (h)
        {
            var ex = await Assert.ThrowsAsync<VaisalaRequestException>(() => h.Reader().ReadAsync(AktinaUnit(), default));
            Assert.Equal(status, ex.HttpStatus);
            Assert.Equal(h.Settings.RetryCount + 1, server.PageRequests.Count);
            Assert.False(h.Guard.IsTripped);
        }
    }

    [Fact]
    public async Task A_transient_failure_then_success_reads_the_page()
    {
        var server = Samples.ThreeTierServer();
        server.Projects["Aktina Solar"].Runs.Add(Samples.Run(Samples.T("2026-12-22T12:34:40-06:00"), Samples.T("2026-12-22T15:00:00-06:00"), 4, VaisalaApis.ThreeTier.Variables));
        var pageCalls = 0;
        server.Intercept = (r, _) => IsPage(r) && Interlocked.Increment(ref pageCalls) == 1
            ? FakeVaisalaServer.Json(HttpStatusCode.ServiceUnavailable, "{}")
            : null;
        using var h = VaisalaHarness.ThreeTier(server);

        Assert.Equal(4, (await h.Reader().ReadAsync(AktinaUnit(), default)).Count);
        Assert.Equal(2, server.PageRequests.Count);
    }

    [Fact]
    public async Task A_transport_failure_is_retried()
    {
        var server = Samples.ThreeTierServer();
        var pageCalls = 0;
        server.Intercept = (r, _) => IsPage(r) && Interlocked.Increment(ref pageCalls) == 1
            ? throw new HttpRequestException("connection reset")
            : null;
        using var h = VaisalaHarness.ThreeTier(server);
        Assert.Empty(await h.Reader().ReadAsync(AktinaUnit(), default));
        Assert.Equal(2, pageCalls);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    public async Task A_redirect_is_never_followed(HttpStatusCode status)
    {
        var server = Samples.ThreeTierServer();
        server.Intercept = (r, _) =>
        {
            if (!IsPage(r)) return null;
            var resp = new HttpResponseMessage(status);
            resp.Headers.Location = new Uri("https://elsewhere.test/");
            return resp;
        };
        using var h = VaisalaHarness.ThreeTier(server);
        var ex = await Assert.ThrowsAsync<VaisalaContractException>(() => h.Reader().ReadAsync(AktinaUnit(), default));
        Assert.Contains("redirect", ex.Message);
        Assert.Single(server.PageRequests);
    }

    [Fact]
    public async Task A_200_that_is_not_JSON_fails_the_unit()
    {
        var (h, _) = ThreeTierAnswering(HttpStatusCode.OK, "<html>portal login</html>");
        using (h)
            Assert.IsType<VaisalaContractException>(await Assert.ThrowsAnyAsync<VaisalaRequestException>(() => h.Reader().ReadAsync(AktinaUnit(), default)));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_401_or_403_trips_the_run_guard_without_retry(HttpStatusCode status)
    {
        var (h, server) = ThreeTierAnswering(status, $"Unauthorized {Samples.User}:{Samples.Key}");
        using (h)
        {
            // The request that RECEIVED the refusal records its own message.
            var rejected = await Assert.ThrowsAsync<VaisalaCredentialRejectedException>(() => h.Reader().ReadAsync(AktinaUnit(), default));
            Assert.Equal((int)status, rejected.HttpStatus);
            Assert.Contains($"HTTP {(int)status} from fake-3tier.test: credential rejected; run halted", rejected.Message);
            Assert.Single(server.PageRequests);
            Assert.True(h.Guard.IsTripped);
            Assert.Contains($"HTTP {(int)status}", h.Guard.Reason);

            // Nothing is sent after the trip; later units get the "halted before this request" message.
            var halted = await Assert.ThrowsAsync<VaisalaRunHaltedException>(() => h.Reader().ReadAsync(AktinaUnit(), default));
            Assert.StartsWith("Run halted before this request:", halted.Message);
            Assert.Single(server.PageRequests);

            var basic = Samples.BasicFor(Samples.User, Samples.Key);
            Secrets.AssertAbsent(Secrets.ExceptionText(rejected).Concat(Secrets.ExceptionText(halted)).Append(h.Guard.Reason).Concat(h.Logs.AllText()),
                Samples.User, Samples.Key, basic);
        }
    }

    [Fact]
    public async Task A_wrong_3TIER_key_stops_the_run_during_discovery_with_one_aggregate_failure()
    {
        var server = Samples.ThreeTierServer();
        server.ExpectedBasic = Samples.BasicFor(Samples.User, "another-key");
        using var h = VaisalaHarness.ThreeTier(server);

        var result = await h.RunAsync();

        Assert.False(result.Success);
        Assert.Equal(1, server.Count);   // GET /projects, refused, nothing after it
        Assert.Contains("run guard tripped", result.ErrorMessage);
        Assert.Contains("HTTP 401", result.ErrorMessage);
        Assert.Empty(h.LoadLog.BegunKeys);   // discovery failed before any unit began
        Assert.Empty(h.Sink.Writes);
        Secrets.AssertAbsent(h.AllRunText(result), Samples.Key, Samples.User, Samples.BasicFor(Samples.User, Samples.Key));
    }

    [Fact]
    public async Task A_401_mid_run_stops_every_later_unit()
    {
        var server = Samples.ThreeTierServer();
        server.Intercept = (r, _) => IsPage(r) ? FakeVaisalaServer.Json(HttpStatusCode.Unauthorized, "Unauthorized") : null;
        using var h = VaisalaHarness.ThreeTier(server, new() { ["DaysBack"] = "10" });

        var result = await h.RunAsync();

        Assert.False(result.Success);
        Assert.Single(server.PageRequests);
        Assert.Single(h.LoadLog.BegunKeys);   // 11 units; only the one that met the 401 recorded a row
        Assert.Contains("HTTP 401 from fake-3tier.test: credential rejected; run halted", Assert.Single(h.LoadLog.Failures).Error);
        Assert.Contains("run guard tripped", result.ErrorMessage);
        Secrets.AssertAbsent(h.AllRunText(result), Samples.Key, Samples.BasicFor(Samples.User, Samples.Key));
    }

    [Fact]
    public async Task Xweather_401_echoing_the_token_never_reaches_any_text()
    {
        // 🔒 The live vendor puts the presented token in the 401 body (API doc §1). Here the vendor
        // expects another token, so it echoes the SENTINEL we sent.
        var server = Samples.XweatherServer(Array.Empty<string>());
        server.ExpectedToken = "a-different-valid-token-123";
        using var h = VaisalaHarness.Xweather(server);

        var result = await h.RunAsync();

        Assert.False(result.Success);
        Assert.Equal(1, server.Count);
        Assert.Equal(Samples.Token, server.Requests.Single().Token);   // the token did travel, in its header only
        Assert.True(h.Guard.IsTripped);
        Secrets.AssertAbsent(h.AllRunText(result), Samples.Token);
        Assert.DoesNotContain("API Token is not valid", result.ErrorMessage);   // the 401 body is never read into text
    }

    [Fact]
    public async Task Xweather_401_on_a_page_never_puts_the_token_into_the_exception()
    {
        var server = Samples.XweatherServer(Array.Empty<string>());
        server.Intercept = (r, _) => IsPage(r)
            ? FakeVaisalaServer.Json(HttpStatusCode.Unauthorized, "{\"errors\":[{\"code\":401,\"message\":\"Not Authorized. (API Token is not valid " + Samples.Token + ").\"}]}")
            : null;
        using var h = VaisalaHarness.Xweather(server);
        var unit = Samples.Unit(VaisalaApis.Xweather, Samples.LockettProject(), Day);

        var ex = await Assert.ThrowsAsync<VaisalaCredentialRejectedException>(() => h.Reader().ReadAsync(unit, default));
        Assert.Contains("HTTP 401 from fake-xweather.test: credential rejected; run halted", ex.Message);
        var later = await Assert.ThrowsAsync<VaisalaRunHaltedException>(() => h.Reader().ReadAsync(unit, default));
        Secrets.AssertAbsent(Secrets.ExceptionText(ex).Concat(Secrets.ExceptionText(later)).Append(h.Guard.Reason).Concat(h.Logs.AllText()), Samples.Token);
        Assert.DoesNotContain("API Token is not valid", ex.Message);
    }

    [Fact]
    public async Task Any_other_body_excerpt_has_the_configured_secrets_removed_literally()
    {
        var server = Samples.XweatherServer(Array.Empty<string>());
        server.Intercept = (r, _) => IsPage(r)
            ? FakeVaisalaServer.Json(HttpStatusCode.BadRequest, "{\"errors\":[{\"code\":400,\"message\":\"Bad Request. (token " + Samples.Token + " cannot use this project).\"}]}")
            : null;
        using var h = VaisalaHarness.Xweather(server);
        var unit = Samples.Unit(VaisalaApis.Xweather, Samples.LockettProject(), Day);

        var ex = await Assert.ThrowsAsync<VaisalaRequestException>(() => h.Reader().ReadAsync(unit, default));
        Assert.Contains("cannot use this project", ex.Message);
        Assert.Contains("***", ex.Message);
        Secrets.AssertAbsent(Secrets.ExceptionText(ex).Concat(h.Logs.AllText()), Samples.Token);
    }

    [Fact]
    public async Task A_3TIER_400_excerpt_has_the_user_key_and_basic_pair_removed()
    {
        var basic = Samples.BasicFor(Samples.User, Samples.Key);
        var (h, _) = ThreeTierAnswering(HttpStatusCode.BadRequest,
            $"{{\"message\":\"user {Samples.User} key {Samples.Key} header Basic {basic}\"}}");
        using (h)
        {
            var ex = await Assert.ThrowsAsync<VaisalaRequestException>(() => h.Reader().ReadAsync(AktinaUnit(), default));
            Secrets.AssertAbsent(Secrets.ExceptionText(ex), Samples.User, Samples.Key, basic);
        }
    }

    [Fact]
    public async Task Credentials_travel_per_request_in_their_header_only()
    {
        var server = Samples.ThreeTierServer();
        using var h = VaisalaHarness.ThreeTier(server);
        var result = await h.RunAsync();

        Assert.True(result.Success, result.ErrorMessage);
        Assert.All(server.Requests, r =>
        {
            Assert.Equal($"Basic {Samples.BasicFor(Samples.User, Samples.Key)}", r.Authorization);
            Assert.Null(r.Token);
            Assert.DoesNotContain(Samples.Key, r.Uri.ToString());
        });
        Secrets.AssertAbsent(h.AllRunText(result), Samples.Key, Samples.BasicFor(Samples.User, Samples.Key));
        Assert.Contains(h.Store.Asked, a => a == ("Vaisala3Tier", "ApiKey"));
    }

    [Fact]
    public async Task A_missing_core_Param_row_fails_the_run_without_a_request()
    {
        var server = Samples.XweatherServer(Array.Empty<string>());
        using var h = VaisalaHarness.Xweather(server, store: new FakeParamStore((_, _) => null));
        var result = await h.RunAsync();

        Assert.False(result.Success);
        Assert.Contains("settings could not be resolved", result.ErrorMessage);
        Assert.Contains("ApiToken", result.ErrorMessage);
        Assert.Equal(0, server.Count);
    }

    [Fact]
    public void Retry_After_stretches_the_backoff_up_to_the_cap()
    {
        var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), VaisalaHttpPolicy.ComputeDelay(1, 2000, new Polly.DelegateResult<HttpResponseMessage>(r)));
        r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(600));
        Assert.Equal(VaisalaHttpPolicy.MaxRetryAfter, VaisalaHttpPolicy.ComputeDelay(1, 2000, new Polly.DelegateResult<HttpResponseMessage>(r)));
        Assert.Equal(TimeSpan.FromSeconds(8), VaisalaHttpPolicy.ComputeDelay(3, 2000, new Polly.DelegateResult<HttpResponseMessage>(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
    }
}
