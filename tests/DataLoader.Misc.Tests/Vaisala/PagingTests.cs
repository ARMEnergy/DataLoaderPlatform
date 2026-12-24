using System.Globalization;
using System.Text.Json.Nodes;
using DataLoader.Misc.Vaisala;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>
/// Design §4 paging, run through the REAL reader and the real named HttpClient against the fake vendor
/// (exclusive <c>max_creation_time</c>, ignored <c>min_creation_time</c>, newest first, limit ≤ 10) with
/// live fixture runs. Expected results are recomputed from the fixtures here, not taken from the reader.
/// </summary>
public sealed class PagingTests
{
    private const string Fallback1 = "pages/v_2025-11-02_fallback/page001.json";
    private const string Fallback9 = "pages/v_2025-11-02_fallback/page009.json";
    private const string Lockett1 = "pages/x_lockett_2026-07-21/page001.json";
    private const string Lockett2 = "pages/x_lockett_2026-07-21/page002.json";
    private const string Logans1 = "pages/x_logans_2026-12-22/page001.json";

    private static DateTimeOffset Creation(JsonObject run) => Samples.T((string)run["creation_time"]!);

    /// <summary>The fixture runs created in the unit's window, independently of the reader.</summary>
    private static List<JsonObject> InWindow(VaisalaWorkUnit unit, params string[] pages) =>
        Samples.RunsOf(pages).Where(r => Creation(r) >= unit.WindowStart && Creation(r) < unit.WindowEnd).ToList();

    [Fact]
    public async Task Fallback_day_reads_every_run_of_the_25_hour_window_across_the_overlap()
    {
        var server = Samples.ThreeTierServer(Fallback1, Fallback9);
        using var h = VaisalaHarness.ThreeTier(server);
        var project = await h.ProjectAsync("Aktina Solar");
        var unit = Samples.Unit(VaisalaApis.ThreeTier, project, Samples.D(2025, 11, 2), age: 400);

        Assert.Equal(TimeSpan.FromHours(25), unit.WindowEnd - unit.WindowStart);   // fall-back day

        var rows = await h.Reader().ReadAsync(unit, default);

        var expected = InWindow(unit, Fallback1, Fallback9);
        Assert.Equal(16, expected.Count);   // all 10 of page001 + the 6 of page009 created on 2025-11-02
        Assert.Equal(expected.Select(Creation).OrderBy(x => x), rows.Select(r => r.CreationTime).Distinct().OrderBy(x => x));
        Assert.Equal(expected.Sum(r => (int)r["length"]!), rows.Count);

        // No key repeats although the overlap run came back on page 2.
        Assert.Equal(rows.Count, rows.Select(r => (r.CreationTime, r.HourEndingAt)).Distinct().Count());

        // Two page requests: the second bound is the first page's oldest creation_time + 1 s.
        var pages = server.PageRequests;
        Assert.Equal(2, pages.Count);
        Assert.Equal("2025-11-03T06:00:00Z", pages[0].Query["max_creation_time"]);   // Central midnight 11-03 (CST) in UTC
        var firstPageOldest = Samples.RunsOf(Fallback1).Select(Creation).Min();
        Assert.Equal(VaisalaTime.FormatBound(firstPageOldest.AddSeconds(1)), pages[1].Query["max_creation_time"]);
    }

    [Fact]
    public async Task Rows_are_hour_ending_on_the_instant_and_expressed_in_Central()
    {
        var server = Samples.ThreeTierServer(Fallback1, Fallback9);
        using var h = VaisalaHarness.ThreeTier(server);
        var unit = Samples.Unit(VaisalaApis.ThreeTier, await h.ProjectAsync("Aktina Solar"), Samples.D(2025, 11, 2), age: 400);
        var rows = await h.Reader().ReadAsync(unit, default);

        foreach (var run in InWindow(unit, Fallback1, Fallback9))
        {
            var start = Samples.T((string)run["start_time"]!);
            var mine = rows.Where(r => r.CreationTime == Creation(run)).OrderBy(r => r.HourEndingAt).ToList();
            Assert.Equal((int)run["length"]!, mine.Count);
            for (var i = 0; i < mine.Count; i++)
            {
                Assert.Equal(start.UtcDateTime.AddHours(i), mine[i].HourEndingAt.UtcDateTime);
                Assert.Equal(VaisalaTime.ToCentral(mine[i].HourEndingAt).Offset, mine[i].HourEndingAt.Offset);
            }
            Assert.Equal(Creation(run).UtcDateTime, mine[0].CreationTime.UtcDateTime);
            // The vendor prints US/Central offsets, so Central conversion reproduces them: -05:00 before the
            // fall-back (01:58:56-05:00) and -06:00 after it.
            Assert.Equal(Creation(run).Offset, mine[0].CreationTime.Offset);
        }
    }

    [Fact]
    public async Task Values_land_under_their_descriptor_index_and_power_is_exact()
    {
        var server = Samples.ThreeTierServer(Fallback1);
        using var h = VaisalaHarness.ThreeTier(server);
        var unit = Samples.Unit(VaisalaApis.ThreeTier, await h.ProjectAsync("Aktina Solar"), Samples.D(2025, 11, 2), age: 400);
        var rows = await h.Reader().ReadAsync(unit, default);

        var run = Samples.RunsOf(Fallback1)[0];
        var mine = rows.Where(r => r.CreationTime == Creation(run)).OrderBy(r => r.HourEndingAt).ToList();
        foreach (var v in VaisalaApis.ThreeTier.Variables)
        {
            var values = (JsonArray)run["variables"]![v.ApiName]!["values"]!;
            var index = VaisalaApis.ThreeTier.IndexOf(v.ApiName);
            for (var i = 0; i < values.Count; i++)
                Assert.Equal(values[i]!.GetValue<double>(), mine[i].Values[index]);
        }
    }

    [Fact]
    public async Task First_day_of_history_ends_on_a_short_page()
    {
        var server = Samples.XweatherServer(new[] { Lockett1, Lockett2 });
        using var h = VaisalaHarness.Xweather(server);
        var project = await h.ProjectAsync("Lockett Wind");
        var unit = Samples.Unit(VaisalaApis.Xweather, project, Samples.D(2026, 7, 21), age: 150);

        var rows = await h.Reader().ReadAsync(unit, default);

        var expected = InWindow(unit, Lockett1, Lockett2);
        Assert.Equal(14, expected.Count);
        Assert.Equal(expected.Sum(r => (int)r["length"]!), rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal(Samples.Lockett, r.ProjectId);
            Assert.Equal("Lockett Wind", r.ProjectName);
            var category = r.Values[VaisalaApis.Xweather.IndexOf("precipitation_type")];
            Assert.NotNull(category);
            Assert.Equal(Math.Floor(category!.Value), category.Value);
        });

        var pages = server.PageRequests;
        Assert.Equal(2, pages.Count);
        Assert.Equal("2026-07-22T05:00:00Z", pages[0].Query["max_creation_time"]);   // Central midnight 07-22 (CDT) in UTC
    }

    [Fact]
    public async Task An_empty_day_is_a_zero_row_read_with_one_request()
    {
        var server = Samples.XweatherServer(new[] { Lockett1, Lockett2 });
        using var h = VaisalaHarness.Xweather(server);
        var unit = Samples.Unit(VaisalaApis.Xweather, await h.ProjectAsync("Lockett Wind"), Samples.D(2026, 7, 20), age: 150);

        Assert.Empty(await h.Reader().ReadAsync(unit, default));
        Assert.Single(server.PageRequests);
    }

    [Fact]
    public async Task The_page_request_has_the_verified_shape()
    {
        var server = Samples.ThreeTierServer(Fallback1);
        using var h = VaisalaHarness.ThreeTier(server);
        var unit = Samples.Unit(VaisalaApis.ThreeTier, await h.ProjectAsync("Aktina Solar"), Samples.D(2025, 11, 2), age: 400);
        await h.Reader().ReadAsync(unit, default);

        var uri = server.PageRequests[0].Uri;
        Assert.Equal("/api/v2/projects/Aktina%20Solar/forecasts/3TIER%20Blend", uri.AbsolutePath);
        Assert.StartsWith("?limit=10&variables=power,power_P5,power_P10,", uri.Query);
        Assert.Contains("&max_creation_time=2025-11-03T06%3A00%3A00Z", uri.Query);
        Assert.Equal(string.Join(",", VaisalaApis.ThreeTier.Variables.Select(v => v.ApiName)), server.PageRequests[0].Query["variables"]);
        Assert.DoesNotContain("min_creation_time", uri.Query);
    }

    [Fact]
    public async Task Xweather_addresses_the_project_by_its_lower_case_uuid()
    {
        var server = Samples.XweatherServer(Array.Empty<string>(), new[] { Logans1 });
        using var h = VaisalaHarness.Xweather(server);
        var project = await h.ProjectAsync("Logans Gap Wind");
        Assert.Equal(Samples.Logans.ToString("D"), project.Key);
        Assert.Equal(project.Key.ToLowerInvariant(), project.Key);

        var rows = await h.Reader().ReadAsync(Samples.Unit(VaisalaApis.Xweather, project, Samples.D(2026, 12, 22)), default);
        Assert.Equal(Samples.RunsOf(Logans1).Sum(r => (int)r["length"]!), rows.Count);   // all 10 fixture runs were created on 12-22
        Assert.All(rows, r => Assert.Equal(("Logans Gap Wind", (Guid?)Samples.Logans), (r.ProjectName, r.ProjectId)));
        Assert.Equal($"/services/renewables/v2/projects/{Samples.Logans:D}/forecasts/XWEATHER", server.PageRequests[0].Uri.AbsolutePath);
    }

    // ---- synthetic runs: the +1 s overlap and two runs in one second -------------------------

    private static readonly DateOnly Day = Samples.D(2026, 12, 22);

    /// <summary><paramref name="count"/> runs one hour apart from 23:30 Central backwards on <see cref="Day"/>.</summary>
    private static List<DateTimeOffset> Hourly(int count) =>
        Enumerable.Range(0, count).Select(i => Samples.T("2026-12-22T23:30:00-06:00").AddHours(-i)).ToList();

    private static FakeVaisalaServer ServerWith(IEnumerable<DateTimeOffset> creations)
    {
        var server = Samples.ThreeTierServer();
        foreach (var c in creations)
            server.Projects["Aktina Solar"].Runs.Add(Samples.Run(c, Samples.T("2026-12-23T02:00:00-06:00"), 3, VaisalaApis.ThreeTier.Variables));
        return server;
    }

    [Fact]
    public async Task Exactly_ten_runs_then_older_ones_page_with_the_overlap_and_keep_only_the_window()
    {
        // 26 runs: 24 on the day (23:30 … 00:30), 2 on the day before. Pages: 10, then overlap + 9,
        // then overlap + 7 = 8 (short, and its oldest is before the window).
        var creations = Hourly(26);
        var server = ServerWith(creations);
        using var h = VaisalaHarness.ThreeTier(server);
        var rows = await h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default);

        var expected = creations.Where(c => c >= VaisalaTime.CentralMidnight(Day)).ToList();
        Assert.Equal(expected.OrderBy(x => x), rows.Select(r => r.CreationTime).Distinct().OrderBy(x => x));
        Assert.Equal(expected.Count * 3, rows.Count);
        Assert.Equal(3, server.PageRequests.Count);
    }

    [Fact]
    public async Task Two_runs_in_one_second_across_a_page_boundary_fail_the_unit_instead_of_losing_one()
    {
        // The 10th and 11th runs share a second: the +1 s bound brings both back on page 2.
        var creations = Hourly(10).Append(Hourly(10)[^1]).Concat(Hourly(13).Skip(10)).ToList();
        var server = ServerWith(creations);
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDataException>(() =>
            h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default));
        Assert.Contains("share creation_time", ex.Message);
        Assert.Equal(2, server.PageRequests.Count);
    }

    [Fact]
    public async Task Two_runs_in_one_second_on_one_page_fail_the_unit()
    {
        var creations = Hourly(4).Append(Hourly(4)[1]).ToList();
        var server = ServerWith(creations);
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDataException>(() =>
            h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default));
        Assert.Contains("share creation_time", ex.Message);
    }

    [Fact]
    public async Task A_vendor_that_ignores_max_creation_time_fails_the_unit()
    {
        var server = ServerWith(Hourly(15));
        using var h = VaisalaHarness.ThreeTier(server);
        var first = (string?)null;
        server.Intercept = (req, _) =>
        {
            // Answer every page request with the first page's body.
            if (!req.RequestUri!.AbsolutePath.Contains("/forecasts/", StringComparison.Ordinal)) return null;
            if (first is not null) return FakeVaisalaServer.Json(System.Net.HttpStatusCode.OK, first);
            return null;
        };
        var reader = h.Reader();
        var unit = Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day);

        // Capture page 1's body by asking once without interception.
        using (var doc = await h.Client().GetForecastPageAsync(unit.Project, unit.WindowEnd, "probe", default))
            first = doc.RootElement.GetRawText();

        var ex = await Assert.ThrowsAsync<VaisalaDataException>(() => reader.ReadAsync(unit, default));
        Assert.Contains("is not before max_creation_time", ex.Message);
    }

    [Fact]
    public async Task Today_unit_reads_the_newest_runs_with_a_future_bound()
    {
        var creations = Hourly(5);
        var server = ServerWith(creations);
        using var h = VaisalaHarness.ThreeTier(server);
        var unit = Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day, age: 0);

        var rows = await h.Reader().ReadAsync(unit, default);
        Assert.Equal(15, rows.Count);
        Assert.Single(server.PageRequests);
        Assert.Equal(VaisalaTime.FormatBound(VaisalaTime.CentralMidnight(Day.AddDays(1))), server.PageRequests[0].Query["max_creation_time"]);
    }

    [Fact]
    public void The_fixture_creation_times_parse_strictly()
    {
        foreach (var run in Samples.RunsOf(Fallback1, Fallback9, Lockett1, Lockett2, Logans1))
            foreach (var name in new[] { "creation_time", "initialization_time", "start_time" })
                Assert.True(VaisalaTime.TryParseVendor((string)run[name]!, out _), (string)run[name]!);
        Assert.Equal("2025-11-02", Samples.T("2025-11-02T23:34:15-06:00").ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }
}
