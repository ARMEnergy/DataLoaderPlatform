using System.Net;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.GridStatusIO.Tests;

/// <summary>The hard daily request cap (docs/design/GridStatusIO.md §4.1a, sql/GridStatusIO/005).</summary>
public class GridStatusIOBudgetTests
{
    private sealed class FakeBudget : IGridStatusIORequestBudget
    {
        private readonly int _limit;
        private readonly Exception? _throw;
        public int Used { get; private set; }
        public int Calls { get; private set; }

        public FakeBudget(int limit, int used = 0, Exception? throws = null)
        {
            _limit = limit;
            Used = used;
            _throw = throws;
        }

        public Task<GridStatusIOBudgetReservation> ReserveAsync(CancellationToken ct)
        {
            Calls++;
            if (_throw is not null) throw _throw;
            var granted = Used < _limit;
            if (granted) Used++;
            return Task.FromResult(new GridStatusIOBudgetReservation(granted, Used, _limit, new DateTime(2026, 12, 1)));
        }
    }

    private static (HttpClient Client, StubHandler Stub, GridStatusIOQuotaGuard Guard) Client(
        FakeBudget budget, Func<HttpRequestMessage, int, (HttpStatusCode, string)> respond, int retries = 0)
    {
        var stub = new StubHandler(respond);
        var guard = new GridStatusIOQuotaGuard();
        var budgetHandler = new GridStatusIOBudgetHandler(budget, guard, NullLogger.Instance) { InnerHandler = stub };
        // Same order as the module: the policy OUTSIDE, the budget handler INSIDE it.
        var policy = new PolicyHttpMessageHandler(
            GridStatusIOHttp.Build(retries, 0, 30, NullLogger.Instance)) { InnerHandler = budgetHandler };
        return (new HttpClient(policy), stub, guard);
    }

    [Fact]
    public async Task UnderTheCapTheRequestIsSentAndCounted()
    {
        var budget = new FakeBudget(limit: 100);
        var (client, stub, guard) = Client(budget, (_, _) => (HttpStatusCode.OK, "{}"));

        var response = await client.GetAsync("https://api.gridstatus.io/v1/x");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(stub.Requests);
        Assert.Equal(1, budget.Used);
        Assert.False(guard.IsTripped);
    }

    [Fact]
    public async Task AtTheCapNothingIsSentAndTheRunIsStopped()
    {
        var budget = new FakeBudget(limit: 100, used: 100);
        var (client, stub, guard) = Client(budget, (_, _) => (HttpStatusCode.OK, "{}"));

        var ex = await Assert.ThrowsAsync<GridStatusIOBudgetException>(() => client.GetAsync("https://api.gridstatus.io/v1/x"));

        Assert.Empty(stub.Requests);
        Assert.True(guard.IsTripped);
        Assert.Contains("DAILY REQUEST BUDGET", ex.Message);
        Assert.Contains("100/100", guard.Reason);
    }

    [Fact]
    public async Task EveryRetryIsCountedAndTheCapAppliesMidRetry()
    {
        // 503, 503, 200 with 3 retries allowed: three sends, three reservations.
        var budget = new FakeBudget(limit: 100);
        var (client, stub, _) = Client(budget, (_, n) => n < 3 ? (HttpStatusCode.ServiceUnavailable, "") : (HttpStatusCode.OK, "{}"), retries: 3);
        await client.GetAsync("https://api.gridstatus.io/v1/x");
        Assert.Equal(3, stub.Requests.Count);
        Assert.Equal(3, budget.Used);

        // Only 2 left: the third attempt is refused instead of sent, and is NOT retried.
        var tight = new FakeBudget(limit: 2);
        var (client2, stub2, guard2) = Client(tight, (_, _) => (HttpStatusCode.ServiceUnavailable, ""), retries: 3);
        await Assert.ThrowsAsync<GridStatusIOBudgetException>(() => client2.GetAsync("https://api.gridstatus.io/v1/x"));
        Assert.Equal(2, stub2.Requests.Count);
        Assert.Equal(3, tight.Calls);
        Assert.True(guard2.IsTripped);
    }

    [Fact]
    public async Task IfTheBudgetCannotBeCheckedNothingIsSent()
    {
        // FAIL CLOSED: e.g. sql/GridStatusIO/005 not deployed yet.
        var budget = new FakeBudget(limit: 100, throws: new InvalidOperationException("Could not find stored procedure 'arm.usp_ReserveApiRequest'."));
        var (client, stub, guard) = Client(budget, (_, _) => (HttpStatusCode.OK, "{}"));

        var ex = await Assert.ThrowsAsync<GridStatusIOBudgetException>(() => client.GetAsync("https://api.gridstatus.io/v1/x"));

        Assert.Empty(stub.Requests);
        Assert.True(guard.IsTripped);
        Assert.Contains("005", ex.Message);
    }

    [Fact]
    public void TheModuleWiresTheBudgetInsideThePolicy()
    {
        // A static check on the registration order: AddHttpMessageHandler after AddPolicyHandler
        // makes the budget handler the INNER one, so retries are counted (see test above).
        var source = File.ReadAllText(Path.Combine(RepoPaths.RepoRoot, "src", "DataLoader.GridStatusIO", "GridStatusIOModule.cs"));
        var policy = source.IndexOf(".AddPolicyHandler(", StringComparison.Ordinal);
        var budget = source.IndexOf(".AddHttpMessageHandler(sp => new GridStatusIOBudgetHandler(", StringComparison.Ordinal);
        Assert.True(policy > 0 && budget > policy);
    }
}
