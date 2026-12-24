using System.Globalization;
using System.Text.Json.Nodes;
using DataLoader.Misc.Vaisala;
using Microsoft.Extensions.Logging;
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

    // ---- rule 5: vendor copies of one run (design §5.2) --------------------------------------

    private static readonly DateTimeOffset Start = Samples.T("2026-12-23T02:00:00-06:00");

    private static IEnumerable<CapturingLoggerFactory.Entry> Warnings(VaisalaHarness h) => h.Logs.OfLevel(LogLevel.Warning);

    [Fact]
    public async Task Two_identical_runs_in_one_second_across_a_page_boundary_collapse_to_one()
    {
        // The 10th and 11th runs share a second: the +1 s bound brings both back on page 2.
        var creations = Hourly(10).Append(Hourly(10)[^1]).Concat(Hourly(13).Skip(10)).ToList();
        var server = ServerWith(creations);
        using var h = VaisalaHarness.ThreeTier(server);

        var rows = await h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default);

        Assert.Equal(Hourly(13).OrderBy(x => x), rows.Select(r => r.CreationTime).Distinct().OrderBy(x => x));
        Assert.Equal(13 * 3, rows.Count);
        Assert.Equal(2, server.PageRequests.Count);
        var warning = Assert.Single(Warnings(h));
        Assert.Contains("none, identical", warning.Message);
    }

    [Fact]
    public async Task A_pair_in_the_last_two_places_of_a_full_page_does_not_end_paging_early()
    {
        // Places 9 and 10 of page 1 are two copies of one run, so the page holds 9 distinct runs. The vendor
        // still sent 10: stopping on the collapsed count would silently lose the day's 11 older runs.
        var distinct = Hourly(20);
        var creations = distinct.Take(9).Append(distinct[8]).Concat(distinct.Skip(9)).ToList();
        var server = ServerWith(creations);
        using var h = VaisalaHarness.ThreeTier(server);

        var rows = await h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default);

        Assert.Equal(distinct.OrderBy(x => x), rows.Select(r => r.CreationTime).Distinct().OrderBy(x => x));
        Assert.Equal(20 * 3, rows.Count);
        Assert.Equal(3, server.PageRequests.Count);
        Assert.Equal(VaisalaTime.FormatBound(distinct[8].AddSeconds(1)), server.PageRequests[1].Query["max_creation_time"]);
    }

    [Fact]
    public async Task Copies_that_differ_only_in_quantile_series_keep_the_vendor_s_first_copy()
    {
        var at = Hourly(4)[1];
        var server = ServerWith(Hourly(4));
        // Added after the first copy, so the fake vendor (stable sort) serves it second, as the real one does.
        server.Projects["Aktina Solar"].Runs.Add(Samples.Run(at, Start, 3, VaisalaApis.ThreeTier.Variables,
            valueAt: (name, i) => JsonValue.Create(name is "power_P50" or "power_P95" ? i + 100.25 : i + 0.5)));
        using var h = VaisalaHarness.ThreeTier(server);

        var rows = await h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default);

        Assert.Equal(4 * 3, rows.Count);
        var p50 = VaisalaApis.ThreeTier.IndexOf("power_P50");
        Assert.Equal(new double?[] { 0.5, 1.5, 2.5 },
            rows.Where(r => r.CreationTime == at).OrderBy(r => r.HourEndingAt).Select(r => r.Values[p50]));
        var warning = Assert.Single(Warnings(h));
        Assert.Contains("power_P50, power_P95", warning.Message);
        Assert.Contains(VaisalaTime.Format(at), warning.Message);
    }

    [Theory]
    [InlineData("power")]
    [InlineData("power_capacity")]
    [InlineData("air_temperature")]
    public async Task Copies_that_differ_in_a_deterministic_series_fail_the_unit(string variable)
    {
        var at = Hourly(4)[1];
        var server = ServerWith(Hourly(4));
        server.Projects["Aktina Solar"].Runs.Add(Samples.Run(at, Start, 3, VaisalaApis.ThreeTier.Variables,
            valueAt: (name, i) => JsonValue.Create(name == variable && i == 2 ? 99.0 : i + 0.5)));
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDataException>(() =>
            h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default));
        Assert.Contains($"two different runs share creation_time {VaisalaTime.Format(at)}", ex.Message);
        Assert.Contains($"'{variable}' differs", ex.Message);
    }

    [Fact]
    public async Task Copies_with_different_metadata_fail_the_unit()
    {
        var at = Hourly(4)[1];
        var server = ServerWith(Hourly(4));
        server.Projects["Aktina Solar"].Runs.Add(Samples.Run(at, Start, 3, VaisalaApis.ThreeTier.Variables, init: at.AddHours(-5)));
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDataException>(() =>
            h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default));
        Assert.Contains("(initialization_time, start_time or length differ)", ex.Message);
    }

    private static JsonObject QuantileCopy(DateTimeOffset at, params string[] differing) =>
        Samples.Run(at, Start, 3, VaisalaApis.ThreeTier.Variables,
            valueAt: (name, i) => JsonValue.Create(differing.Contains(name) ? i + 100.25 : i + 0.5));

    [Fact]
    public async Task A_first_copy_that_changes_between_pages_keeps_the_earlier_page_s_copy_and_warns()
    {
        // The pair straddles the boundary: page 1 ends on the first copy; page 2 (+1 s) serves both, but the
        // vendor swapped their order, so page 2's "first" is the other copy.
        var hourly = Hourly(13);
        var server = ServerWith(hourly.Take(10));
        server.Projects["Aktina Solar"].Runs.Add(QuantileCopy(hourly[9], "power_P50"));
        foreach (var c in hourly.Skip(10))
            server.Projects["Aktina Solar"].Runs.Add(Samples.Run(c, Start, 3, VaisalaApis.ThreeTier.Variables));
        server.MutatePage = (query, envelope) =>
        {
            if (query["max_creation_time"] != VaisalaTime.FormatBound(hourly[9].AddSeconds(1))) return;
            var runs = envelope["forecasts"]!.AsArray();
            var first = runs[0]!;
            runs.RemoveAt(0);
            runs.Insert(1, first);
        };
        using var h = VaisalaHarness.ThreeTier(server);

        var rows = await h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default);

        Assert.Equal(13 * 3, rows.Count);
        var p50 = VaisalaApis.ThreeTier.IndexOf("power_P50");
        Assert.Equal(new double?[] { 0.5, 1.5, 2.5 },   // page 1's copy, not the 100.25… one
            rows.Where(r => r.CreationTime == hourly[9]).OrderBy(r => r.HourEndingAt).Select(r => r.Values[p50]));
        Assert.Single(Warnings(h), w => w.Message.Contains("changed between two requests", StringComparison.Ordinal)
                                         && w.Message.Contains("power_P50", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Copies_created_on_the_day_before_are_not_reported_by_this_day_s_unit()
    {
        var onDay = Hourly(3);
        var before = VaisalaTime.CentralMidnight(Day).AddMinutes(-30);
        var server = ServerWith(onDay.Append(before).Append(before).Append(before.AddHours(-1)));
        using var h = VaisalaHarness.ThreeTier(server);

        var rows = await h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default);

        Assert.Equal(onDay.OrderBy(x => x), rows.Select(r => r.CreationTime).Distinct().OrderBy(x => x));
        Assert.Empty(Warnings(h));
    }

    [Fact]
    public async Task Three_copies_give_one_warning_with_the_count_and_every_differing_series()
    {
        var at = Hourly(4)[1];
        var server = ServerWith(Hourly(4));
        server.Projects["Aktina Solar"].Runs.Add(QuantileCopy(at, "power_P50"));
        server.Projects["Aktina Solar"].Runs.Add(QuantileCopy(at, "power_P95"));
        using var h = VaisalaHarness.ThreeTier(server);

        var rows = await h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default);

        Assert.Equal(4 * 3, rows.Count);
        var p95 = VaisalaApis.ThreeTier.IndexOf("power_P95");
        Assert.Equal(new double?[] { 0.5, 1.5, 2.5 },
            rows.Where(r => r.CreationTime == at).OrderBy(r => r.HourEndingAt).Select(r => r.Values[p95]));
        var warning = Assert.Single(Warnings(h));
        Assert.Contains("returned 3 runs created", warning.Message);
        Assert.Contains("power_P50, power_P95", warning.Message);
    }

    [Fact]
    public async Task More_copies_of_one_run_than_a_page_holds_fail_the_unit_instead_of_paging_forever()
    {
        var at = Hourly(1)[0];
        var server = ServerWith(Enumerable.Repeat(at, VaisalaApiClient.PageLimit + 1));
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDataException>(() =>
            h.Reader().ReadAsync(Samples.Unit(VaisalaApis.ThreeTier, Samples.Aktina(), Day), default));

        Assert.Contains("cannot get past more than 10 runs in one second", ex.Message);
        Assert.Contains("page 2", ex.Message);
        Assert.Equal(2, server.PageRequests.Count);
    }

    [Fact]
    public async Task The_live_pair_of_2025_07_12_keeps_the_first_copy_and_names_only_the_quantile_series()
    {
        // Real vendor page (max_creation_time 2025-07-12T12:46:22Z, limit 3): two runs created 07:46:21 CDT with
        // identical deterministic series and different power_P5…P95, then the 07:39:59 run.
        const string page = "pages/v_2025-07-12_copies/page001.json";
        var fixture = Samples.RunsOf(page);
        Assert.Equal(3, fixture.Count);
        Assert.Equal((string)fixture[0]["creation_time"]!, (string)fixture[1]["creation_time"]!);

        var server = Samples.ThreeTierServer(page);
        using var h = VaisalaHarness.ThreeTier(server);
        var unit = Samples.Unit(VaisalaApis.ThreeTier, await h.ProjectAsync("Aktina Solar"), Samples.D(2025, 7, 12), age: 530);

        var rows = await h.Reader().ReadAsync(unit, default);

        var copy = Creation(fixture[0]);
        Assert.Equal((int)fixture[0]["length"]! + (int)fixture[2]["length"]!, rows.Count);
        var mine = rows.Where(r => r.CreationTime == copy).OrderBy(r => r.HourEndingAt).ToList();
        foreach (var v in VaisalaApis.ThreeTier.Variables)
        {
            var first = (JsonArray)fixture[0]["variables"]![v.ApiName]!["values"]!;
            var index = VaisalaApis.ThreeTier.IndexOf(v.ApiName);
            for (var i = 0; i < first.Count; i++)
                Assert.Equal(first[i]!.GetValue<double>(), mine[i].Values[index]);
        }

        var warning = Assert.Single(Warnings(h));
        Assert.Contains("power_P5, power_P10, power_P50, power_P90, power_P95", warning.Message);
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
