using System.Text.Json;
using System.Text.Json.Nodes;
using DataLoader.Misc.Vaisala;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>Design §5.1 discovery (fails the run) and §5.2 page/run validation (fails the unit).</summary>
public sealed class DiscoveryAndValidationTests
{
    // ---- §5.1 discovery -----------------------------------------------------------------------

    [Fact]
    public async Task Live_listings_discover_every_variable_of_both_loaders()
    {
        using var t = VaisalaHarness.ThreeTier(Samples.ThreeTierServer());
        var aktina = Assert.Single(await t.Discovery().DiscoverAsync(default));
        Assert.Equal(("Aktina Solar", "Aktina Solar", (Guid?)null), (aktina.Name, aktina.Key, aktina.Id));
        Assert.Equal(VaisalaApis.ThreeTier.Variables, aktina.Requested);

        using var x = VaisalaHarness.Xweather(Samples.XweatherServer(Array.Empty<string>()));
        var projects = await x.Discovery().DiscoverAsync(default);
        Assert.Equal(new[] { "Lockett Wind", "Logans Gap Wind" }, projects.Select(p => p.Name));
        Assert.Equal(new Guid?[] { Samples.Lockett, Samples.Logans }, projects.Select(p => p.Id));
        Assert.All(projects, p => Assert.Equal(VaisalaApis.Xweather.Variables, p.Requested));
        Assert.Equal(3, x.Server.Count);   // /projects + one source listing per project
    }

    [Fact]
    public async Task Groups_and_regions_are_skipped_with_a_warning()
    {
        var server = Samples.XweatherServer(Array.Empty<string>());
        var projects = JsonNode.Parse(server.ProjectsJson)!;
        projects["projects"]![1]!["is_group"] = true;
        server.ProjectsJson = projects.ToJsonString();
        using var h = VaisalaHarness.Xweather(server);

        Assert.Equal("Lockett Wind", Assert.Single(await h.Discovery().DiscoverAsync(default)).Name);
        Assert.Contains(h.Logs.OfLevel(LogLevel.Warning), e => e.Message.Contains("Logans Gap Wind") && e.Message.Contains("group"));
    }

    [Theory]
    [InlineData("Lockett Wind")]
    [InlineData("e05fd2b8-5345-4f53-8a88-eeafd56770a8")]
    [InlineData("E05FD2B8-5345-4F53-8A88-EEAFD56770A8")]
    public async Task Xweather_Projects_match_by_exact_name_or_id(string configured)
    {
        using var h = VaisalaHarness.Xweather(Samples.XweatherServer(Array.Empty<string>()), new() { ["Projects:0"] = configured });
        Assert.Equal(Samples.Lockett, Assert.Single(await h.Discovery().DiscoverAsync(default)).Id);
    }

    [Theory]
    [InlineData("aktina solar")]   // names are case-sensitive at the vendor
    [InlineData("Nowhere Solar")]
    public async Task A_configured_project_that_matches_nothing_fails_the_run(string configured)
    {
        using var h = VaisalaHarness.ThreeTier(Samples.ThreeTierServer(), new() { ["Projects:0"] = configured });
        var ex = await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default));
        Assert.Contains("matches no visible project", ex.Message);

        var result = await h.RunAsync();
        Assert.False(result.Success);
        Assert.Empty(h.LoadLog.BegunKeys);
    }

    [Fact]
    public async Task A_missing_source_fails_the_run()
    {
        var server = Samples.ThreeTierServer();
        server.Projects["Aktina Solar"].SourcesJson = server.Projects["Aktina Solar"].SourcesJson.Replace("\"3TIER Blend\"", "\"3TIER Blend v2\"");
        using var h = VaisalaHarness.ThreeTier(server);
        Assert.Contains("'3TIER Blend' is not listed", (await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default))).Message);
    }

    [Fact]
    public async Task A_source_without_power_fails_the_run()
    {
        var server = Samples.XweatherServer(Array.Empty<string>());
        foreach (var p in server.Projects.Values)
            p.SourcesJson = RemoveVariable(p.SourcesJson, "XWEATHER", "power");
        using var h = VaisalaHarness.Xweather(server);
        Assert.Contains("does not offer 'power'", (await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default))).Message);
    }

    [Fact]
    public async Task A_variable_the_source_stops_offering_is_not_requested_and_stored_NULL()
    {
        var server = Samples.XweatherServer(new[] { "pages/x_lockett_2026-07-21/page002.json" });
        var lockett = server.Projects[Samples.Lockett.ToString("D")];
        lockett.SourcesJson = RemoveVariable(lockett.SourcesJson, "XWEATHER", "precipitation_type");
        using var h = VaisalaHarness.Xweather(server, new() { ["Projects:0"] = "Lockett Wind" });

        var project = Assert.Single(await h.Discovery().DiscoverAsync(default));
        Assert.False(project.IsRequested("precipitation_type"));
        Assert.Contains(h.Logs.OfLevel(LogLevel.Warning), e => e.Message.Contains("precipitation_type"));

        var rows = await h.Reader().ReadAsync(Samples.Unit(VaisalaApis.Xweather, project, Samples.D(2026, 7, 21)), default);
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Null(r.Values[VaisalaApis.Xweather.IndexOf("precipitation_type")]));
        Assert.DoesNotContain("precipitation_type", h.Server.PageRequests[0].Query["variables"]);
    }

    [Fact]
    public async Task A_listed_variable_with_no_column_is_logged_at_Information()
    {
        var server = Samples.ThreeTierServer();
        server.Projects["Aktina Solar"].SourcesJson = AddVariable(server.Projects["Aktina Solar"].SourcesJson, "3TIER Blend", "snow_depth");
        using var h = VaisalaHarness.ThreeTier(server);
        await h.Discovery().DiscoverAsync(default);
        Assert.Contains(h.Logs.OfLevel(LogLevel.Information), e => e.Message.Contains("snow_depth"));
    }

    private static FakeVaisalaServer XweatherWithExtraEntries(params JsonObject[] entries)
    {
        var server = Samples.XweatherServer(Array.Empty<string>());
        var listing = JsonNode.Parse(server.ProjectsJson)!;
        foreach (var e in entries) listing["projects"]!.AsArray().Add(e);
        server.ProjectsJson = listing.ToJsonString();
        return server;
    }

    private static JsonObject Entry(string? name, string? id, bool? isGroup, bool? isRegion)
    {
        var o = new JsonObject();
        if (name is not null) o["name"] = name;
        if (id is not null) o["id"] = id;
        if (isGroup is { } g) o["is_group"] = g;
        if (isRegion is { } r) o["is_region"] = r;
        return o;
    }

    [Fact]
    public async Task Groups_and_regions_are_skipped_before_any_other_shape_check()
    {
        var server = XweatherWithExtraEntries(
            Entry(null, null, isGroup: true, isRegion: false),                                 // no name, no id
            Entry("ARM Energy", "ARM Energy", isGroup: false, isRegion: true),                 // not a UUID
            Entry("Lockett group", Samples.Lockett.ToString("D"), isGroup: true, isRegion: false),   // duplicates a kept id
            Entry(new string('x', 150), Guid.NewGuid().ToString("D"), isGroup: true, isRegion: false)); // over-long name
        using var h = VaisalaHarness.Xweather(server);

        var projects = await h.Discovery().DiscoverAsync(default);

        Assert.Equal(new[] { "Lockett Wind", "Logans Gap Wind" }, projects.Select(p => p.Name));
        Assert.Equal(4, h.Logs.OfLevel(LogLevel.Warning).Count(e => e.Message.Contains("is skipped")));
        Assert.Contains(h.Logs.OfLevel(LogLevel.Warning), e => e.Message.Contains("'ARM Energy' is a region"));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(null, false)]
    [InlineData(false, null)]
    public async Task A_missing_group_or_region_flag_still_fails_the_run(bool? isGroup, bool? isRegion)
    {
        using var h = VaisalaHarness.Xweather(XweatherWithExtraEntries(Entry("Mystery", Guid.NewGuid().ToString("D"), isGroup, isRegion)));
        var ex = await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default));
        Assert.Contains("is missing or not a boolean", ex.Message);
    }

    [Theory]
    [InlineData("not-a-uuid")]
    [InlineData(null)]
    public async Task A_kept_Xweather_entry_without_a_uuid_fails_the_run(string? id)
    {
        using var h = VaisalaHarness.Xweather(XweatherWithExtraEntries(Entry("Broken Wind", id, false, false)));
        Assert.Contains("has no UUID 'id'", (await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default))).Message);
    }

    [Fact]
    public async Task A_kept_entry_without_a_name_fails_the_run()
    {
        using var h = VaisalaHarness.Xweather(XweatherWithExtraEntries(Entry(null, Guid.NewGuid().ToString("D"), false, false)));
        Assert.Contains("has no 'name'", (await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default))).Message);
    }

    [Fact]
    public async Task A_duplicate_key_among_kept_entries_fails_the_run()
    {
        using var h = VaisalaHarness.Xweather(XweatherWithExtraEntries(Entry("Lockett Wind again", Samples.Lockett.ToString("D"), false, false)));
        Assert.Contains("is listed 2 times", (await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default))).Message);
    }

    [Fact]
    public async Task An_over_long_name_fails_the_run_only_when_that_project_is_selected()
    {
        var longName = new string('L', VaisalaSettingsBase.MaxProjectNameLength + 1);
        var server = Samples.ThreeTierServer();
        var listing = JsonNode.Parse(server.ProjectsJson)!;
        listing["projects"]!.AsArray().Add(Entry(longName, null, false, false));
        server.ProjectsJson = listing.ToJsonString();

        // Not selected: ignored.
        using (var narrowed = VaisalaHarness.ThreeTier(server, new() { ["Projects:0"] = "Aktina Solar" }))
            Assert.Equal("Aktina Solar", Assert.Single(await narrowed.Discovery().DiscoverAsync(default)).Name);

        // Selected (empty Projects = all): fails before any source listing is requested for it.
        using var all = VaisalaHarness.ThreeTier(server);
        var ex = await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => all.Discovery().DiscoverAsync(default));
        Assert.Contains($"{longName.Length}-character name", ex.Message);

        // A name of exactly 100 characters is fine.
        Assert.Null(Record.Exception(() => VaisalaDiscovery.EnsureNamesFit(
            new[] { new VaisalaListedProject(new string('L', VaisalaSettingsBase.MaxProjectNameLength), null) }, VaisalaApis.ThreeTier)));
    }

    // ---- vendor gap warning (reader) ----------------------------------------------------------

    private const string Lockett1 = "pages/x_lockett_2026-07-21/page001.json";
    private const string Lockett2 = "pages/x_lockett_2026-07-21/page002.json";

    [Fact]
    public async Task A_day_without_runs_after_earlier_history_warns_once_as_a_vendor_gap()
    {
        var server = Samples.XweatherServer(new[] { Lockett1, Lockett2 });
        using var h = VaisalaHarness.Xweather(server);
        var unit = Samples.Unit(VaisalaApis.Xweather, await h.ProjectAsync("Lockett Wind"), Samples.D(2026, 7, 23), age: 5);

        Assert.Empty(await h.Reader().ReadAsync(unit, default));
        Assert.Single(server.PageRequests);
        var warning = Assert.Single(h.Logs.OfLevel(LogLevel.Warning), e => e.Message.Contains("vendor gap"));
        Assert.Contains("VaisalaXweather", warning.Message);
        Assert.Contains("Lockett Wind", warning.Message);
        Assert.Contains("no runs created on 2026-07-23", warning.Message);
    }

    [Theory]
    [InlineData(2026, 7, 20, 5)]   // before history start: page 1 is []
    [InlineData(2026, 7, 23, 0)]   // today's unit: the day is not over
    public async Task No_vendor_gap_warning_before_history_or_for_today(int y, int m, int d, int age)
    {
        var server = Samples.XweatherServer(new[] { Lockett1, Lockett2 });
        using var h = VaisalaHarness.Xweather(server);
        var unit = Samples.Unit(VaisalaApis.Xweather, await h.ProjectAsync("Lockett Wind"), Samples.D(y, m, d), age);

        Assert.Empty(await h.Reader().ReadAsync(unit, default));
        Assert.DoesNotContain(h.Logs.OfLevel(LogLevel.Warning), e => e.Message.Contains("vendor gap"));
    }

    private static string RemoveVariable(string json, string source, string name)
    {
        var array = JsonNode.Parse(json)!.AsArray();
        var vars = array.Single(s => (string)s!["source"]! == source)!["variables"]!.AsArray();
        vars.Remove(vars.Single(v => (string)v!["name"]! == name));
        return array.ToJsonString();
    }

    private static string AddVariable(string json, string source, string name)
    {
        var array = JsonNode.Parse(json)!.AsArray();
        array.Single(s => (string)s!["source"]! == source)!["variables"]!.AsArray().Add(new JsonObject { ["name"] = name });
        return array.ToJsonString();
    }

    // ---- §5.2 page / run validation -----------------------------------------------------------

    private static readonly VaisalaProject Lockett = Samples.LockettProject();
    private static readonly DateTimeOffset Bound = Samples.T("2026-12-24T00:00:00-06:00");

    private static JsonObject GoodRun() =>
        Samples.Run(Samples.T("2026-12-23T12:58:45-06:00"), Samples.T("2026-12-23T15:00:00-06:00"), 3, VaisalaApis.Xweather.Variables);

    private static JsonObject Envelope(params JsonObject[] runs) => new()
    {
        ["project"] = "Lockett Wind",
        ["timezone"] = "US/Central",
        ["source"] = "XWEATHER",
        ["forecasts"] = new JsonArray(runs.Select(r => (JsonNode)r).ToArray()),
    };

    private static IReadOnlyList<VaisalaRun> Parse(JsonObject envelope) =>
        VaisalaForecastReader.ParsePage(JsonDocument.Parse(envelope.ToJsonString()).RootElement, VaisalaApis.Xweather, Lockett, Bound, "t").Runs;

    [Fact]
    public void The_live_all_variables_run_validates()
    {
        using var doc = JsonDocument.Parse(Samples.Fixture("x_allvars.json"));
        var run = Assert.Single(VaisalaForecastReader.ParsePage(doc.RootElement, VaisalaApis.Xweather, Lockett, Bound, "t").Runs);
        Assert.Equal(376, run.Length);
        Assert.All(run.Values, v => Assert.Equal(376, v!.Length));

        using var v3 = JsonDocument.Parse(Samples.Fixture("v_allvars.json"));
        Assert.Single(VaisalaForecastReader.ParsePage(v3.RootElement, VaisalaApis.ThreeTier, Samples.Aktina(), Bound, "t").Runs);
    }

    public static IEnumerable<object[]> BrokenRuns() => new (string Name, Action<JsonObject> Break, string Fragment)[]
    {
        ("unit changed", r => r["variables"]!["power"]!["unit"] = "kW", "unit is 'kW'"),
        ("values short", r => r["variables"]!["power"]!["values"]!.AsArray().RemoveAt(0), "value(s) but length is 3"),
        ("length zero", r => r["length"] = 0, "length is 0"),
        ("string value", r => r["variables"]!["power"]!["values"]![1] = "12.5", "is a String"),
        ("bool value", r => r["variables"]!["wind_speed"]!["values"]![0] = true, "is a True"),
        ("array value", r => r["variables"]!["wind_speed"]!["values"]![0] = new JsonArray(), "is a Array"),
        ("category fraction", r => r["variables"]!["precipitation_type"]!["values"]![0] = 2.5, "must be an integer 0..255"),
        ("category negative", r => r["variables"]!["precipitation_type"]!["values"]![0] = -1, "must be an integer 0..255"),
        ("category too big", r => r["variables"]!["precipitation_type"]!["values"]![0] = 256, "must be an integer 0..255"),
        ("requested missing", r => r["variables"]!.AsObject().Remove("air_pressure"), "'air_pressure' was requested but is missing"),
        ("no offset", r => r["creation_time"] = "2026-12-23T12:58:45", "creation_time"),
        ("no sample period", r => r.Remove("sample_period"), "'sample_period' is missing"),
    }.Select(x => new object[] { x.Name, x.Break, x.Fragment });

    [Theory]
    [MemberData(nameof(BrokenRuns))]
    public void A_broken_run_fails_the_unit(string name, Action<JsonObject> breakIt, string fragment)
    {
        var run = GoodRun();
        breakIt(run);
        var ex = Assert.Throws<VaisalaDataException>(() => Parse(Envelope(run)));
        Assert.True(ex.Message.Contains(fragment, StringComparison.Ordinal), $"{name}: {ex.Message}");
    }

    [Theory]
    [InlineData("1e400")]
    [InlineData("-1e400")]
    public void A_number_that_is_not_a_finite_double_says_so(string raw)
    {
        var json = Envelope(GoodRun()).ToJsonString();
        var marker = "\"power\":{\"values\":[0.5,";
        Assert.Contains(marker, json);
        json = json.Replace(marker, $"\"power\":{{\"values\":[{raw},");

        using var doc = JsonDocument.Parse(json);
        var ex = Assert.Throws<VaisalaDataException>(() =>
            VaisalaForecastReader.ParsePage(doc.RootElement, VaisalaApis.Xweather, Lockett, Bound, "t"));
        Assert.Contains($"is {raw}, which is not a finite double", ex.Message);
        Assert.DoesNotContain("expected a number or null", ex.Message);
    }

    [Fact]
    public void Nulls_are_NULL_and_integers_are_numbers()
    {
        var run = GoodRun();
        run["variables"]!["power"]!["values"]![0] = null;
        run["variables"]!["power"]!["values"]![1] = 184;
        var parsed = Assert.Single(Parse(Envelope(run)));
        var power = parsed.Values[VaisalaApis.Xweather.IndexOf("power")]!;
        Assert.Null(power[0]);
        Assert.Equal(184d, power[1]);
    }

    [Theory]
    [InlineData("project", "Logans Gap Wind", "envelope project")]
    [InlineData("source", "xweather", "envelope source")]
    public void An_envelope_that_does_not_echo_the_request_fails(string field, string value, string fragment)
    {
        var envelope = Envelope(GoodRun());
        envelope[field] = value;
        Assert.Contains(fragment, Assert.Throws<VaisalaDataException>(() => Parse(envelope)).Message);
    }

    [Fact]
    public void Runs_must_be_newest_first_and_before_the_bound()
    {
        var older = Samples.Run(Samples.T("2026-12-23T11:00:00-06:00"), Samples.T("2026-12-23T14:00:00-06:00"), 3, VaisalaApis.Xweather.Variables);
        Assert.Contains("not newest-first", Assert.Throws<VaisalaDataException>(() => Parse(Envelope(older, GoodRun()))).Message);

        var future = Samples.Run(Bound, Samples.T("2026-12-24T03:00:00-06:00"), 3, VaisalaApis.Xweather.Variables);
        Assert.Contains("is not before max_creation_time", Assert.Throws<VaisalaDataException>(() => Parse(Envelope(future))).Message);
    }

    [Fact]
    public void Identical_copies_collapse_but_still_count_as_vendor_runs()
    {
        using var doc = JsonDocument.Parse(Envelope(GoodRun(), GoodRun()).ToJsonString());
        var page = VaisalaForecastReader.ParsePage(doc.RootElement, VaisalaApis.Xweather, Lockett, Bound, "t");

        Assert.Single(page.Runs);
        Assert.Equal(2, page.VendorCount);   // the short-page stop tests this, not Runs.Count
        var copy = Assert.Single(page.Collapsed);
        Assert.Equal(page.Runs[0].CreationTime, copy.CreationTime);
        Assert.Empty(copy.DifferingVariables);
    }

    [Fact]
    public void Xweather_has_no_quantile_series_so_any_differing_copy_fails()
    {
        var copy = GoodRun();
        copy["variables"]!["precipitation_type"]!["values"]![0] = 6;
        var ex = Assert.Throws<VaisalaDataException>(() => Parse(Envelope(GoodRun(), copy)));
        Assert.Contains("'precipitation_type' differs", ex.Message);
    }

    [Fact]
    public void Only_the_five_3TIER_power_percentiles_are_quantile_series()
    {
        Assert.Equal(new[] { "power_P5", "power_P10", "power_P50", "power_P90", "power_P95" },
            VaisalaApis.ThreeTier.Variables.Where(v => v.IsQuantile).Select(v => v.ApiName));
        Assert.DoesNotContain(VaisalaApis.Xweather.Variables, v => v.IsQuantile);
    }

    [Fact]
    public void More_runs_than_the_limit_fail_the_page()
    {
        var runs = Enumerable.Range(0, 11).Select(i =>
            Samples.Run(Samples.T("2026-12-23T12:00:00-06:00").AddMinutes(-i), Samples.T("2026-12-23T15:00:00-06:00"), 1, VaisalaApis.Xweather.Variables)).ToArray();
        Assert.Contains("ignored the limit", Assert.Throws<VaisalaDataException>(() => Parse(Envelope(runs))).Message);
    }

    [Fact]
    public void A_variable_not_requested_is_ignored_even_if_present()
    {
        var p = Samples.LockettProject(new[] { VaisalaApis.Xweather.Variable("power")! });
        using var doc = JsonDocument.Parse(Envelope(GoodRun()).ToJsonString());
        var run = Assert.Single(VaisalaForecastReader.ParsePage(doc.RootElement, VaisalaApis.Xweather, p, Bound, "t").Runs);
        Assert.NotNull(run.Values[0]);
        Assert.All(run.Values.Skip(1), Assert.Null);
    }
}
