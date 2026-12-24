using System.Text.Json.Nodes;
using DataLoader.Misc.Vaisala;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>
/// Design §5.1 discovery shapes not covered by <see cref="DiscoveryAndValidationTests"/> (which already pins
/// the missing flag, missing UUID, missing name, over-long name and duplicate Xweather id): the listing body
/// itself, a non-object entry, a duplicate 3TIER NAME (3TIER's key), an Xweather name shared by two ids, and
/// the source listing's shape. Every one fails the RUN before any forecast page is requested.
/// </summary>
public sealed class DiscoveryShapeGapTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"projects\":{}}")]
    [InlineData("{\"projects\":null}")]
    [InlineData("[]")]
    public async Task A_listing_without_a_projects_array_fails_the_run_before_any_page(string body)
    {
        var server = Samples.ThreeTierServer();
        server.ProjectsJson = body;
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default));
        Assert.Contains("the body has no 'projects' array", ex.Message);

        var result = await h.RunAsync();
        Assert.False(result.Success);
        Assert.Empty(h.LoadLog.BegunKeys);
        Assert.Empty(server.PageRequests);
    }

    [Fact]
    public async Task A_listing_entry_that_is_not_an_object_fails_the_run()
    {
        var server = Samples.XweatherServer(Array.Empty<string>());
        var listing = JsonNode.Parse(server.ProjectsJson)!;
        listing["projects"]!.AsArray().Add("Lockett Wind");
        server.ProjectsJson = listing.ToJsonString();
        using var h = VaisalaHarness.Xweather(server);

        var ex = await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default));
        Assert.Contains("entry 2 is not an object", ex.Message);
    }

    [Fact]
    public async Task A_3TIER_name_listed_twice_fails_the_run_because_the_name_is_the_key()
    {
        var server = Samples.ThreeTierServer();
        var listing = JsonNode.Parse(server.ProjectsJson)!;
        var copy = listing["projects"]![0]!.DeepClone();
        copy["latitude"] = 30.0;   // a different site under the same name: the URL could address only one of them
        listing["projects"]!.AsArray().Add(copy);
        server.ProjectsJson = listing.ToJsonString();
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default));
        Assert.Contains("project key 'Aktina Solar' is listed 2 times", ex.Message);
        Assert.Equal(1, server.Count);   // no source listing was requested
    }

    private static FakeVaisalaServer XweatherWithASecondLockettWind(Guid otherId)
    {
        var server = Samples.XweatherServer(Array.Empty<string>());
        var listing = JsonNode.Parse(server.ProjectsJson)!;
        var copy = listing["projects"]![0]!.DeepClone();
        Assert.Equal("Lockett Wind", (string)copy["name"]!);
        copy["id"] = otherId.ToString("D");
        listing["projects"]!.AsArray().Add(copy);
        server.ProjectsJson = listing.ToJsonString();
        return server;
    }

    [Fact]
    public async Task An_Xweather_name_shared_by_two_ids_must_be_configured_by_id()
    {
        var other = Guid.Parse("0f0e0d0c-0b0a-4908-8706-050403020100");

        // Distinct ids are distinct keys, so the listing itself is valid ...
        using (var byName = VaisalaHarness.Xweather(XweatherWithASecondLockettWind(other), new() { ["Projects:0"] = "Lockett Wind" }))
        {
            // ... but the name alone cannot say which one is meant.
            var ex = await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => byName.Discovery().DiscoverAsync(default));
            Assert.Contains("Loaders:VaisalaXweather:Projects entry 'Lockett Wind' matches 2 projects; use the id", ex.Message);
        }

        using var byId = VaisalaHarness.Xweather(XweatherWithASecondLockettWind(other), new() { ["Projects:0"] = Samples.Lockett.ToString("D") });
        var project = Assert.Single(await byId.Discovery().DiscoverAsync(default));
        Assert.Equal((Samples.Lockett, "Lockett Wind"), (project.Id!.Value, project.Name));
    }

    public static IEnumerable<object[]> BrokenSourceListings() => new (string Name, Func<string, string> Break, string Fragment)[]
    {
        ("object body", _ => "{\"sources\":[]}", "the body is not an array of sources"),
        ("no variables", json => Mutate(json, s => s.Remove("variables")), "source '3TIER Blend' has no 'variables' array"),
        ("variables not an array", json => Mutate(json, s => s["variables"] = new JsonObject()), "source '3TIER Blend' has no 'variables' array"),
        ("nameless variable", json => Mutate(json, s => s["variables"]!.AsArray().Add(new JsonObject { ["unit"] = "MW" })), "a variable entry of '3TIER Blend' has no 'name'"),
        ("empty variable name", json => Mutate(json, s => s["variables"]!.AsArray().Add(new JsonObject { ["name"] = "" })), "a variable entry of '3TIER Blend' has no 'name'"),
    }.Select(x => new object[] { x.Name, x.Break, x.Fragment });

    /// <summary>Applies <paramref name="change"/> to the <c>3TIER Blend</c> entry of a source listing.</summary>
    private static string Mutate(string json, Action<JsonObject> change)
    {
        var array = JsonNode.Parse(json)!.AsArray();
        change((JsonObject)array.Single(s => (string)s!["source"]! == "3TIER Blend")!);
        return array.ToJsonString();
    }

    [Theory]
    [MemberData(nameof(BrokenSourceListings))]
    public async Task A_malformed_source_listing_fails_the_run(string name, Func<string, string> breakIt, string fragment)
    {
        var server = Samples.ThreeTierServer();
        var aktina = server.Projects["Aktina Solar"];
        aktina.SourcesJson = breakIt(aktina.SourcesJson);
        using var h = VaisalaHarness.ThreeTier(server);

        var ex = await Assert.ThrowsAsync<VaisalaDiscoveryException>(() => h.Discovery().DiscoverAsync(default));
        Assert.True(ex.Message.Contains(fragment, StringComparison.Ordinal), $"{name}: {ex.Message}");
        Assert.Empty(server.PageRequests);
    }
}
