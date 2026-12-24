using System.Text.Json.Nodes;
using DataLoader.Misc.Vaisala;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>
/// Design §4 / §5.2 paging guards, driven through the REAL reader, the real named HttpClient and the fake
/// vendor with injected faults (<see cref="FakeVaisalaServer.MutatePage"/>,
/// <see cref="FakeVaisalaServer.ServeRunsIgnoringLimit"/>). Each fault must FAIL the unit; none may be
/// paged past or silently absorbed.
/// </summary>
public sealed class ReaderPagingFaultTests
{
    private static readonly DateOnly Day = Samples.D(2026, 12, 22);

    /// <summary>The run every later page must repeat in these scenarios: the 10th-newest of <see cref="Hourly"/>.</summary>
    private const string OverlapRun = "2026-12-22T14:30:00-06:00";

    /// <summary><paramref name="count"/> runs one hour apart from 23:30 Central backwards on <see cref="Day"/>.</summary>
    private static List<DateTimeOffset> Hourly(int count) =>
        Enumerable.Range(0, count).Select(i => Samples.T("2026-12-22T23:30:00-06:00").AddHours(-i)).ToList();

    private static FakeVaisalaServer ServerWith(IEnumerable<DateTimeOffset> creations, int length = 3)
    {
        var server = Samples.ThreeTierServer();
        foreach (var c in creations)
            server.Projects["Aktina Solar"].Runs.Add(Samples.Run(c, Samples.T("2026-12-23T02:00:00-06:00"), length, VaisalaApis.ThreeTier.Variables));
        return server;
    }

    private static VaisalaWorkUnit Unit() => Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day);

    /// <summary>
    /// A page after the first: its bound is a run's creation_time + 1 s (here always <c>…:30:01Z</c>), never a
    /// Central midnight (<c>…:00:00Z</c>) as every unit's first bound is.
    /// </summary>
    private static bool IsFollowUp(Dictionary<string, string> query) =>
        !query["max_creation_time"].EndsWith(":00:00Z", StringComparison.Ordinal);

    // ---- the +1 s overlap run must come back -------------------------------------------------

    [Theory]
    [InlineData(false)]   // the overlap run alone is missing (a bound that turned inclusive-minus-a-second, or minute rounding)
    [InlineData(true)]    // the follow-up page is empty although page 1 was full
    public async Task A_later_page_that_does_not_repeat_the_previous_oldest_run_fails_the_unit(bool emptyPage)
    {
        var server = ServerWith(Hourly(26));
        server.MutatePage = (query, envelope) =>
        {
            if (!IsFollowUp(query)) return;
            var runs = envelope["forecasts"]!.AsArray();
            if (emptyPage) runs.Clear();
            else runs.RemoveAt(0);
        };
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDataException>(() => h.Reader().ReadAsync(Unit(), default));

        Assert.Contains($"did not return the run created {OverlapRun} again", ex.Message);
        Assert.Contains("page 2", ex.Message);
        Assert.Equal(2, server.PageRequests.Count);   // failed on page 2; never paged on past the broken bound
    }

    public static IEnumerable<object[]> OverlapAlterations() => new (string Field, Action<JsonObject> Alter)[]
    {
        ("initialization_time", r => r["initialization_time"] = Samples.V(Samples.T((string)r["initialization_time"]!).AddHours(-1))),
        ("start_time", r => r["start_time"] = Samples.V(Samples.T((string)r["start_time"]!).AddHours(1))),
        ("length", r =>
        {
            // Shorter by one hour, values trimmed to match, so the run itself still validates (rule 2).
            r["length"] = (int)r["length"]! - 1;
            foreach (var (_, variable) in r["variables"]!.AsObject())
            {
                var values = variable!["values"]!.AsArray();
                values.RemoveAt(values.Count - 1);
            }
        }),
    }.Select(x => new object[] { x.Field, x.Alter });

    [Theory]
    [MemberData(nameof(OverlapAlterations))]
    public async Task An_overlap_run_that_differs_from_its_first_copy_fails_the_unit(string field, Action<JsonObject> alter)
    {
        var server = ServerWith(Hourly(26));
        server.MutatePage = (query, envelope) =>
        {
            if (!IsFollowUp(query)) return;
            var overlap = (JsonObject)envelope["forecasts"]![0]!;
            Assert.Equal(OverlapRun, (string)overlap["creation_time"]!);   // the fault hits the overlap copy, nothing else
            alter(overlap);
        };
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDataException>(() => h.Reader().ReadAsync(Unit(), default));

        Assert.True(ex.Message.Contains($"two different runs share creation_time {OverlapRun}", StringComparison.Ordinal), $"{field}: {ex.Message}");
        Assert.Equal(2, server.PageRequests.Count);
    }

    // ---- backstops ---------------------------------------------------------------------------

    [Fact]
    public async Task The_max_pages_per_unit_guard_fails_the_unit_after_exactly_that_many_requests()
    {
        // Enough distinct runs, all inside the one Central day, that no page within the guard is short:
        // page 1 brings 10 runs, every later page the overlap + 9 new ones.
        var max = VaisalaForecastReader.MaxPagesPerUnit;
        var count = VaisalaApiClient.PageLimit + (VaisalaApiClient.PageLimit - 1) * max + 10;
        var spacing = Math.Max(1, 86_000 / count);
        var newest = VaisalaTime.CentralMidnight(Day.AddDays(1)).AddSeconds(-1);
        var creations = Enumerable.Range(0, count).Select(i => newest.AddSeconds(-(long)i * spacing)).ToList();
        Assert.True(creations[^1] >= VaisalaTime.CentralMidnight(Day), "the synthetic runs must all fall on the unit's day");

        var server = ServerWith(creations, length: 1);
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDataException>(() => h.Reader().ReadAsync(Unit(), default));

        Assert.Contains($"still paging after {max} pages", ex.Message);
        Assert.Equal(max, server.PageRequests.Count);   // the guard fires before request max + 1 is sent
    }

    [Fact]
    public async Task A_page_with_more_than_ten_runs_fails_the_unit_although_limit_10_was_sent()
    {
        var server = ServerWith(Hourly(15));
        server.ServeRunsIgnoringLimit = VaisalaApiClient.PageLimit + 1;
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDataException>(() => h.Reader().ReadAsync(Unit(), default));

        Assert.Contains("11 runs on a page requested with limit=10; the vendor ignored the limit", ex.Message);
        var page = Assert.Single(server.PageRequests);
        Assert.Equal("10", page.Query["limit"]);
    }

    // ---- through the module: a paging fault writes nothing for its unit ---------------------

    [Fact]
    public async Task A_paging_fault_on_page_2_writes_none_of_page_1_and_the_other_units_still_load()
    {
        // Units (DaysBack 2, today 2026-12-23): 12-23 (today), 12-22, 12-21. The 26 runs span 12-22 23:30 back to
        // 12-21 22:30, so 12-22 needs a second page (where the fault is) and 12-21 holds the two oldest runs.
        var server = ServerWith(Hourly(26));
        server.MutatePage = (query, envelope) =>
        {
            if (IsFollowUp(query)) envelope["forecasts"]!.AsArray().RemoveAt(0);
        };
        using var h = VaisalaHarness.ThreeTier(server);

        var result = await h.RunAsync();

        Assert.False(result.Success);
        var failure = Assert.Single(h.LoadLog.Failures);
        Assert.StartsWith("Vaisala3Tier|Aktina Solar|2026-12-22|", failure.Key);
        Assert.Contains("did not return the run created", failure.Error);
        Assert.Contains(result.FailedUnits, f => f.Key == failure.Key);
        Assert.Equal(2, h.LoadLog.Successes.Count);

        // Page 1 of 12-22 validated fine, yet none of its 10 runs was written: rows are returned only once
        // every page of the unit has validated.
        var written = h.Sink.AllRows.ToList();
        Assert.Equal(2 * 3, written.Count);
        Assert.All(written, r => Assert.True(r.CreationTime < VaisalaTime.CentralMidnight(Day), $"wrote a 12-22 run: {Samples.V(r.CreationTime)}"));
    }
}
