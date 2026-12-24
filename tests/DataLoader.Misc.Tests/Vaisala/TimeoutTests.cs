using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using DataLoader.Misc.Vaisala;
using Microsoft.Extensions.Logging;
using Polly.Timeout;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>
/// Design §8 per-attempt timeout through the REAL named HttpClient (retry → limiter → per-attempt timeout →
/// buffering → fake primary). A request that never answers must be retried <c>RetryCount</c> times, each
/// attempt with its OWN budget, then surface as the loader's <see cref="VaisalaRequestException"/> — never
/// as a client-level <see cref="TaskCanceledException"/> (the EIA/IHSPointLogic defect) — with no
/// credential in its text. Budgets are 1 s, so each case takes (RetryCount + 1) seconds.
/// </summary>
public sealed class TimeoutTests
{
    private static readonly DateOnly Day = Samples.D(2026, 12, 22);

    private static bool IsPage(HttpRequestMessage r) => r.RequestUri!.AbsolutePath.Contains("/forecasts/", StringComparison.Ordinal);

    /// <summary>Never answers; only the attempt's own token (the per-attempt timeout) ends the wait.</summary>
    private static async Task<HttpResponseMessage?> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return null;
    }

    private static void AssertTimedOutAfterEveryAttempt(VaisalaRequestException ex, VaisalaHarness h, int retryCount, TimeSpan elapsed)
    {
        // Assert.ThrowsAsync<T> matches the EXACT type, so a TaskCanceledException (or a contract/credential
        // subtype) escaping instead would already have failed the test.
        Assert.Null(ex.HttpStatus);
        Assert.IsType<TimeoutRejectedException>(ex.InnerException);
        Assert.Contains($"no response within 1s on any of {retryCount + 1} attempt(s)", ex.Message);
        Assert.Equal(retryCount + 1, h.Server.PageRequests.Count);

        // Each attempt waited its full own second: the budget restarts per attempt rather than being shared.
        Assert.True(elapsed >= TimeSpan.FromSeconds((retryCount + 1) * 0.9), $"elapsed {elapsed.TotalSeconds:0.00}s");

        var retries = h.Logs.OfLevel(LogLevel.Warning).Where(e => e.Message.Contains("HTTP retry", StringComparison.Ordinal)).ToList();
        Assert.Equal(retryCount, retries.Count);
        Assert.All(retries, e => Assert.Contains("no response within 1s (per-attempt budget)", e.Message));
        Assert.False(h.Guard.IsTripped);   // a timeout says nothing about the credential
    }

    [Fact]
    public async Task A_3TIER_page_that_never_answers_is_retried_RetryCount_times_then_fails_as_a_request_exception()
    {
        var server = Samples.ThreeTierServer();
        server.InterceptAsync = (r, _, ct) => IsPage(r) ? Hang(ct) : Task.FromResult<HttpResponseMessage?>(null);
        using var h = VaisalaHarness.ThreeTier(server, new() { ["HttpTimeoutSeconds"] = "1", ["RetryCount"] = "2" });
        var unit = Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<VaisalaRequestException>(() => h.Reader().ReadAsync(unit, default));
        sw.Stop();

        AssertTimedOutAfterEveryAttempt(ex, h, retryCount: 2, sw.Elapsed);
        Assert.All(server.PageRequests, r => Assert.Equal($"Basic {Samples.BasicFor(Samples.User, Samples.Key)}", r.Authorization));
        Secrets.AssertAbsent(Secrets.ExceptionText(ex).Concat(h.Logs.AllText()),
            Samples.User, Samples.Key, Samples.BasicFor(Samples.User, Samples.Key));
    }

    [Fact]
    public async Task An_Xweather_page_that_never_answers_fails_the_same_way_without_the_token_in_any_text()
    {
        var server = Samples.XweatherServer(Array.Empty<string>());
        server.InterceptAsync = (r, _, ct) => IsPage(r) ? Hang(ct) : Task.FromResult<HttpResponseMessage?>(null);
        using var h = VaisalaHarness.Xweather(server, new() { ["HttpTimeoutSeconds"] = "1", ["RetryCount"] = "1" });
        var unit = Samples.Unit(VaisalaApis.Xweather, Samples.LockettProject(), Day);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<VaisalaRequestException>(() => h.Reader().ReadAsync(unit, default));
        sw.Stop();

        AssertTimedOutAfterEveryAttempt(ex, h, retryCount: 1, sw.Elapsed);
        Assert.All(server.PageRequests, r => Assert.Equal(Samples.Token, r.Token));
        Secrets.AssertAbsent(Secrets.ExceptionText(ex).Concat(h.Logs.AllText()), Samples.Token);
    }

    [Fact]
    public async Task A_body_that_stalls_after_the_headers_is_cut_off_by_the_per_attempt_budget_and_retried()
    {
        // Headers arrive at once (200), the body never completes: the buffering handler sits INSIDE the
        // per-attempt timeout, so the stall is bounded per attempt instead of by the work-unit budget.
        var server = Samples.ThreeTierServer();
        server.InterceptAsync = (r, _, _) => Task.FromResult(IsPage(r) ? StalledBody() : null);
        using var h = VaisalaHarness.ThreeTier(server, new() { ["HttpTimeoutSeconds"] = "1", ["RetryCount"] = "1" });
        var unit = Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<VaisalaRequestException>(() => h.Reader().ReadAsync(unit, default));
        sw.Stop();

        AssertTimedOutAfterEveryAttempt(ex, h, retryCount: 1, sw.Elapsed);
        Secrets.AssertAbsent(Secrets.ExceptionText(ex).Concat(h.Logs.AllText()),
            Samples.User, Samples.Key, Samples.BasicFor(Samples.User, Samples.Key));
    }

    private static HttpResponseMessage? StalledBody()
    {
        var content = new StreamContent(new StallingStream());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>A readable stream whose reads wait until cancelled.</summary>
    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("async reads only");
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
