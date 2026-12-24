using System.Text.Json;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using DataLoader.Misc.Vaisala;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>Design §9 settings, the timeout coupling, the shipped config (enabled, watched, deadlined), and §10 wiring.</summary>
public sealed class SettingsAndWiringTests
{
    private static JsonElement AppSettings() => JsonDocument.Parse(File.ReadAllText(RepoPaths.AppSettings)).RootElement;

    private static Vaisala3TierSettings ThreeTier(Action<Vaisala3TierSettings>? configure = null)
    {
        var s = new Vaisala3TierSettings { ApiUser = Samples.User, ApiKey = Samples.Key, ConnectionString = "Server=x;Database=Misc;" };
        configure?.Invoke(s);
        return s;
    }

    private static readonly DateOnly Today = VaisalaHarness.Today;

    [Theory]
    [InlineData("Vaisala3Tier", "https://energy.vaisala.com/api/v2")]
    [InlineData("VaisalaXweather", "https://api.weatherdesk.xweather.com/services/renewables/v2")]
    public void The_shipped_blocks_set_every_setting_explicitly(string loader, string baseUrl)
    {
        var block = AppSettings().GetProperty("Loaders").GetProperty(loader);
        var expected = new Dictionary<string, string>
        {
            ["ConnectionString"] = "Server=ARMH-OPSDB01;Database=Misc;Integrated Security=SSPI;TrustServerCertificate=True;",
            ["BaseUrl"] = baseUrl,
            ["StartDate"] = "2025-01-01",
            ["DaysBack"] = "10",
            ["SettledAfterDays"] = "10",
            ["HttpTimeoutSeconds"] = "60",
            ["RetryCount"] = "3",
            ["RetryDelayMs"] = "2000",
            ["RequestsPerMinute"] = "120",
            ["MaxConcurrentWorkUnits"] = "4",
            ["WorkUnitTimeoutSeconds"] = "600",
        };
        foreach (var (key, value) in expected)
            Assert.Equal(value, block.GetProperty(key).ValueKind == JsonValueKind.Number ? block.GetProperty(key).GetRawText() : block.GetProperty(key).GetString());
        Assert.Equal(0, block.GetProperty("Projects").GetArrayLength());

        // 🔒 Credentials are SEE_DB in the repo, never a value.
        var credentials = loader == "Vaisala3Tier" ? new[] { "ApiUser", "ApiKey" } : new[] { "ApiToken" };
        foreach (var c in credentials) Assert.Equal("SEE_DB", block.GetProperty(c).GetString());
        Assert.False(block.TryGetProperty(loader == "Vaisala3Tier" ? "ApiToken" : "ApiKey", out _));
    }

    [Fact]
    public void The_shipped_config_binds_and_validates_once_the_credentials_resolve()
    {
        var config = new ConfigurationBuilder().AddJsonFile(RepoPaths.AppSettings).Build();

        var t = config.GetSection("Loaders:Vaisala3Tier").Get<Vaisala3TierSettings>()!;
        Assert.Equal(("SEE_DB", "SEE_DB"), (t.ApiUser, t.ApiKey));
        Assert.Empty(t.Projects);
        Assert.Equal(Samples.D(2025, 1, 1), t.StartDate);
        Assert.Contains(t.Validate(Today), e => e.Contains("ApiUser is not configured"));
        t.ApiUser = Samples.User;
        t.ApiKey = Samples.Key;
        Assert.Empty(t.Validate(Today));

        var x = config.GetSection("Loaders:VaisalaXweather").Get<VaisalaXweatherSettings>()!;
        Assert.Equal("SEE_DB", x.ApiToken);
        x.ApiToken = Samples.Token;
        Assert.Empty(x.Validate(Today));
    }

    /// <summary>
    /// Shipped live (.claude/skills/new-loader-config): enabled, watched at 3 h, run deadline 50 min. Both run
    /// hourly (:50 / :55), so 3 h means one missed run is tolerated and a silent loader alerts.
    /// </summary>
    [Theory]
    [InlineData("Vaisala3Tier")]
    [InlineData("VaisalaXweather")]
    public void Both_loaders_ship_enabled_watched_and_deadlined(string loader)
    {
        var platform = AppSettings().GetProperty("Platform");

        Assert.Contains(loader, platform.GetProperty("EnabledLoaders").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(50, platform.GetProperty("RunDeadlineMinutes").GetProperty(loader).GetDouble());

        var watch = platform.GetProperty("Watchdog").GetProperty("Loaders").GetProperty(loader);
        Assert.Equal(3, watch.GetProperty("MaxGapHours").GetDouble());
        Assert.False(watch.TryGetProperty("Enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False);
    }

    [Fact]
    public void Projects_binding_replaces_the_empty_default()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Loaders:VaisalaXweather:Projects:0"] = "Lockett Wind",
        }).Build();
        Assert.Equal(new[] { "Lockett Wind" }, config.GetSection("Loaders:VaisalaXweather").Get<VaisalaXweatherSettings>()!.Projects);
    }

    [Fact]
    public void The_default_request_budget_fits_inside_the_unit_budget()
    {
        // (RetryCount+1) × (HttpTimeoutSeconds + limiter wait) + Σ max(backoff, Retry-After cap) < WorkUnitTimeoutSeconds.
        var s = ThreeTier();
        Assert.True(s.WorstCaseRequestSeconds() < s.WorkUnitTimeoutSeconds, $"{s.WorstCaseRequestSeconds()} >= {s.WorkUnitTimeoutSeconds}");
        // It implies the design's literal form.
        var literal = (s.RetryCount + 1) * s.HttpTimeoutSeconds + Enumerable.Range(1, s.RetryCount).Sum(i => VaisalaHttpPolicy.Backoff(i, s.RetryDelayMs).TotalSeconds);
        Assert.True(literal <= s.WorstCaseRequestSeconds());
    }

    public static IEnumerable<object[]> Invalid() => new (Action<Vaisala3TierSettings> Mutate, string Fragment)[]
    {
        (s => s.BaseUrl = "http://energy.vaisala.com/api/v2", "absolute https URL"),
        (s => s.BaseUrl = "api/v2", "absolute https URL"),
        (s => s.ApiKey = "SEE_DB", "ApiKey is not configured"),
        (s => s.ApiUser = "", "ApiUser is not configured"),
        (s => s.ApiUser = "a:b", "must not contain ':'"),
        (s => s.ConnectionString = "", "ConnectionString"),
        (s => s.DaysBack = 0, "DaysBack must be at least 1"),
        (s => s.SettledAfterDays = 0, "SettledAfterDays must be at least 1"),
        (s => s.HttpTimeoutSeconds = 0, "HttpTimeoutSeconds must be at least 1"),
        (s => s.RequestsPerMinute = 0, "RequestsPerMinute must be at least 1"),
        (s => s.MaxConcurrentWorkUnits = 0, "MaxConcurrentWorkUnits must be at least 1"),
        (s => s.WorkUnitTimeoutSeconds = 0, "WorkUnitTimeoutSeconds must be at least 1"),
        (s => s.RetryCount = -1, "RetryCount must be 0 or more"),
        (s => s.StartDate = Today.AddDays(1), "must not be in the future"),
        (s => s.Projects.Add(" "), "blank entry"),
        (s => s.HttpTimeoutSeconds = 200, "must exceed the worst-case request"),
    }.Select(x => new object[] { x.Mutate, x.Fragment });

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Validation_names_each_violated_rule(Action<Vaisala3TierSettings> mutate, string fragment)
    {
        var errors = ThreeTier(mutate).Validate(Today);
        Assert.Contains(errors, e => e.Contains(fragment) && e.StartsWith("Loaders:Vaisala3Tier:", StringComparison.Ordinal));
        Secrets.AssertAbsent(errors, Samples.Key);
    }

    [Fact]
    public void Xweather_requires_its_token_and_never_quotes_it()
    {
        Assert.Contains(new VaisalaXweatherSettings { ConnectionString = "x" }.Validate(Today), e => e.Contains("Loaders:VaisalaXweather:ApiToken is not configured"));
        var withNewline = new VaisalaXweatherSettings { ConnectionString = "x", ApiToken = "abc\ndef-SENTINEL" };
        Assert.Equal("abc\ndef-SENTINEL", withNewline.ApiToken);
        Assert.Contains(withNewline.Validate(Today), e => e.Contains("control characters"));
        Secrets.AssertAbsent(withNewline.Validate(Today), "def-SENTINEL");
        Assert.Equal("tok", new VaisalaXweatherSettings { ApiToken = "  tok\r\n" }.ApiToken);   // trimmed on assignment
    }

    [Fact]
    public void Both_modules_are_discoverable_with_the_exact_loader_ids()
    {
        var modules = ModuleDiscovery.Discover(NullLogger.Instance, new[] { typeof(Vaisala3TierModule).Assembly });
        Assert.Equal(new[] { "Vaisala3Tier", "VaisalaXweather" }, modules.Select(m => m.LoaderId).OrderBy(x => x, StringComparer.Ordinal));
        Assert.All(modules, m => Assert.True(m is ILoaderModule));
    }

    [Fact]
    public void Host_and_solution_reference_the_projects_and_the_launchers_warn_first()
    {
        var host = File.ReadAllText(Path.Combine(RepoPaths.Root, "src", "DataLoader.Host", "DataLoader.Host.csproj"));
        Assert.Contains(@"..\DataLoader.Misc\DataLoader.Misc.csproj", host);
        var sln = File.ReadAllText(Path.Combine(RepoPaths.Root, "DataLoaderPlatform.sln"));
        Assert.Contains(@"src\DataLoader.Misc\DataLoader.Misc.csproj", sln);
        Assert.Contains(@"tests\DataLoader.Misc.Tests\DataLoader.Misc.Tests.csproj", sln);

        foreach (var id in new[] { VaisalaApis.ThreeTierId, VaisalaApis.XweatherId })
        {
            var lines = File.ReadAllLines(Path.Combine(RepoPaths.Root, id + ".cmd"));
            var warn = Array.FindIndex(lines, l => l.Contains("WARNING"));
            var run = Array.FindIndex(lines, l => l.Trim() == $"DataLoader.Host.exe {id}");
            Assert.InRange(warn, 0, run - 1);
            var text = string.Join("\n", lines);
            Assert.Contains("ARMH-OPSDB01", text);
            Assert.Contains($"DATALOADER_Loaders__{id}__ConnectionString", text);
            Assert.Contains("DATALOADER_Platform__LoadLogConnectionString", text);
            Assert.Contains("pause", lines.Skip(warn).Take(run - warn).Select(l => l.Trim()));
        }
    }

    [Fact]
    public void Both_modules_in_one_container_hold_separate_guards_limiters_and_sinks()
    {
        // One host process may register (and, without argv, run) every module.
        var services = new ServiceCollection();
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(new CapturingLoggerFactory());
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(Microsoft.Extensions.Logging.Logger<>));
        services.AddSingleton<DataLoader.Core.Configuration.ISeeDbParamStore>(new FakeParamStore((_, p) => p switch
        {
            "ApiUser" => Samples.User, "ApiKey" => Samples.Key, "ApiToken" => Samples.Token, _ => null,
        }));
        var config = new ConfigurationBuilder().AddJsonFile(RepoPaths.AppSettings).Build();
        new Vaisala3TierModule().RegisterServices(services, config);
        new VaisalaXweatherModule().RegisterServices(services, config);
        using var sp = services.BuildServiceProvider();

        var g3 = sp.GetRequiredKeyedService<VaisalaRunGuard>(VaisalaApis.ThreeTierId);
        var gx = sp.GetRequiredKeyedService<VaisalaRunGuard>(VaisalaApis.XweatherId);
        Assert.NotSame(g3, gx);
        g3.Trip("test");
        Assert.False(gx.IsTripped);

        Assert.NotSame(sp.GetRequiredKeyedService<VaisalaRateLimiter>(VaisalaApis.ThreeTierId), sp.GetRequiredKeyedService<VaisalaRateLimiter>(VaisalaApis.XweatherId));
        Assert.IsType<Vaisala3TierBlendSqlSink>(sp.GetRequiredKeyedService<ISink<VaisalaForecastRow>>(VaisalaApis.ThreeTierId));
        Assert.IsType<VaisalaXweatherSqlSink>(sp.GetRequiredKeyedService<ISink<VaisalaForecastRow>>(VaisalaApis.XweatherId));
    }
}
