using System.Text.Json;
using DataLoader.Core.Configuration;
using DataLoader.Core.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// Settings (design §10): the shipped appsettings.json binds as designed, the credential comes from
/// <c>core.Param</c> through <c>SEE_DB</c>, the retry budget fits the unit budget (the EIA lesson),
/// the loader ships build-only and unwatched, and the HTTP client is wired as §6.1 requires.
/// </summary>
public class GaslyticsSettingsTests
{
    private sealed class FakeParams : ISeeDbParamStore
    {
        private readonly string? _value;
        public FakeParams(string? value) => _value = value;
        public List<(string Loader, string Param)> Asked { get; } = new();

        public string? GetParam(string loaderName, string paramName)
        {
            Asked.Add((loaderName, paramName));
            return loaderName == "Gaslytics" && paramName == "BasicCredential" ? _value : null;
        }
    }

    private static (GaslyticsSettings Settings, FakeParams Params) Shipped(string? resolved = "gasuser:from-core-param")
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(RepoPaths.AppSettings, optional: false, reloadOnChange: false)
            .Build();

        var store = new FakeParams(resolved);
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        // Registered first so AddLoaderSettings' TryAdd keeps it: the real store would query core.Param.
        services.AddSingleton<ISeeDbParamStore>(store);
        services.AddLoaderSettings<GaslyticsSettings>(configuration, GaslyticsModule.Id);

        return (services.BuildServiceProvider().GetRequiredService<IOptions<GaslyticsSettings>>().Value, store);
    }

    private static JsonElement AppSettingsRoot()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(RepoPaths.AppSettings),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return doc.RootElement.Clone();
    }

    [Fact]
    public void TheShippedSectionBindsAsDesigned()
    {
        var (s, store) = Shipped();

        Assert.Equal("gasuser:from-core-param", s.BasicCredential);
        Assert.Equal(new[] { ("Gaslytics", "BasicCredential") }, store.Asked);
        Assert.Equal("Gaslytics", new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(s.ConnectionString).InitialCatalog);
        Assert.Equal("https://api.ci.spglobal.com/analytics/gas/na-gas/v1/", s.BaseUrl);

        // The binder APPENDS to a pre-populated list: these must be exactly the shipped values, not doubled.
        Assert.Equal(new[] { "modeled-demand-forecast", "pipeline-flows", "market-balances-data" }, s.EnabledEndpoints);
        Assert.Equal(new[] { "Daily", "Weekly", "Monthly", "Seasonal", "Annual" }, s.BalancesFrequencies);
        Assert.Equal(new[] { 8, 17 }, s.BalancesReadHoursCentral);

        Assert.Equal(10_000, s.PageSize);
        Assert.Equal(90, s.HttpTimeoutSeconds);
        Assert.Equal(3, s.RetryCount);
        Assert.Equal(5_000, s.RetryDelayMs);
        Assert.Equal(3, s.MaxConcurrentWorkUnits);
        Assert.Equal(1_800, s.WorkUnitTimeoutSeconds);
        Assert.Equal(5, s.MaxRequestsPerSecond);
        Assert.Equal(10, s.DaysBack);
        Assert.Equal(10, s.SettledAfterDays);
        Assert.Equal(3, s.RecentDaysBack);
        Assert.Equal(2, s.ForwardDays);
        Assert.Equal(9, s.CorrectionHourCentral);
        Assert.Equal(90, s.ThrHotDays);
        Assert.Equal(182, s.AuditCycleDays);
        Assert.Equal(30, s.VendorHistoryMarginDays);
        Assert.True(s.FillSettledZone);
        Assert.Equal(400, s.BalancesRecentDays);
        Assert.Equal(new DateTime(2005, 1, 1), s.BalancesHistoryStart);
        Assert.Equal(DayOfWeek.Saturday, s.FullRefreshDay);
        Assert.Equal(10, s.FullRefreshHourCentral);
        Assert.Equal(10, s.ForecastDeadlineHourCentral);
        Assert.Equal(0.01m, s.MaxDeleteFraction);
        Assert.Equal(24, s.StaleStageHours);
        Assert.Equal(15_000, s.DailyRequestBudget);
        Assert.Equal(12_000, s.BackfillStopAtRequests);
        Assert.Equal(450, s.RunRequestSoftCap);

        Assert.Empty(s.Validate());
    }

    [Fact]
    public void TheCredentialIsTheSeeDbSentinelInAppSettingsNeverALiteral()
    {
        var section = AppSettingsRoot().GetProperty("Loaders").GetProperty("Gaslytics");
        Assert.Equal("SEE_DB", section.GetProperty("BasicCredential").GetString());
    }

    [Fact]
    public void AnUnresolvedSeeDbFailsAtStartupWithoutNamingAValue()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Shipped(resolved: null));
        Assert.Contains("BasicCredential", ex.Message);
        Assert.Contains("SEE_DB", ex.Message);
    }

    /// <summary>Deployed 2026-12-18 (design §10): enabled, watched at 8 h, run deadline 90 min.</summary>
    [Fact]
    public void GaslyticsShipsInEnabledLoaders_WithItsWatchdogGapAndDeadline()
    {
        var platform = AppSettingsRoot().GetProperty("Platform");

        var enabled = platform.GetProperty("EnabledLoaders").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("Gaslytics", enabled, StringComparer.OrdinalIgnoreCase);

        var watched = platform.GetProperty("Watchdog").GetProperty("Loaders").GetProperty("Gaslytics");
        Assert.Equal(8, watched.GetProperty("MaxGapHours").GetInt32());
        Assert.Equal(90, platform.GetProperty("RunDeadlineMinutes").GetProperty("Gaslytics").GetInt32());
    }

    [Fact]
    public void ClassDefaultListsAreEmptyBecauseTheBinderAppends()
    {
        var s = new GaslyticsSettings();
        Assert.Empty(s.EnabledEndpoints);
        Assert.Empty(s.BalancesFrequencies);
        Assert.Empty(s.BalancesReadHoursCentral);
        Assert.Equal("SEE_DB", s.BasicCredential);
    }

    [Fact]
    public void ValidationRejectsWhatCannotWork()
    {
        var errors = new GaslyticsSettings { EnabledEndpoints = { "market-balances-data", "no-such-endpoint" } }.Validate();
        var text = string.Join(" | ", errors);

        Assert.Contains("unknown endpoint 'no-such-endpoint'", text);
        Assert.Contains("BalancesFrequencies is empty", text);
        Assert.Contains("BalancesReadHoursCentral is empty", text);
        Assert.Contains("unresolved SEE_DB sentinel", text);
        Assert.Contains("ConnectionString is empty", text);

        Assert.Contains("EnabledEndpoints is empty", string.Join(" | ", new GaslyticsSettings().Validate()));
        Assert.Contains("not an absolute https URL", string.Join(" | ", Make.Settings(x => x.BaseUrl = "http://x/").Validate()));
        Assert.Contains("outside 0-23", string.Join(" | ", Make.Settings(x => x.BalancesReadHoursCentral.Add(24)).Validate()));
        Assert.Contains("outside [0, 1]", string.Join(" | ", Make.Settings(x => x.MaxDeleteFraction = 1.5m).Validate()));
    }

    [Fact]
    public void PageSizeIsClampedToTheVendorMaximum()
    {
        Assert.Equal(10_000, new GaslyticsSettings { PageSize = 50_000 }.EffectivePageSize);
        Assert.Equal(1, new GaslyticsSettings { PageSize = 0 }.EffectivePageSize);
        Assert.Equal(2_500, new GaslyticsSettings { PageSize = 2_500 }.EffectivePageSize);
    }

    // ---- budget coupling (the EIA lesson; design §10) --------------------------------------------

    private static void AssertBudget(GaslyticsSettings s, string source)
    {
        var worst = GaslyticsHttp.WorstCaseSeconds(s);
        Assert.True(worst < s.WorkUnitTimeoutSeconds,
            $"{source}: one request can take {worst:N0}s across its retries, but WorkUnitTimeoutSeconds is {s.WorkUnitTimeoutSeconds}s.");
        Assert.True(s.ApplyCommandTimeoutSeconds < s.WorkUnitTimeoutSeconds,
            $"{source}: the apply's command timeout must stay below the unit budget.");
        Assert.True(s.ValidationCommandTimeoutSeconds >= 300, $"{source}: the validator must not run on a 30 s default.");
    }

    [Fact]
    public void ClassDefaultsKeepTheRetryBudgetInsideTheWorkUnitBudget() => AssertBudget(new GaslyticsSettings(), "class defaults");

    [Fact]
    public void ShippedSettingsKeepTheRetryBudgetInsideTheWorkUnitBudget() => AssertBudget(Shipped().Settings, "appsettings.json");

    // ---- module wiring (§6.1) ---------------------------------------------------------------------

    private sealed class TestBuilder : HttpMessageHandlerBuilder
    {
        private readonly IServiceProvider _services;
        public TestBuilder(IServiceProvider services) => _services = services;
        public override string? Name { get; set; } = GaslyticsModule.HttpClientName;
        public override HttpMessageHandler PrimaryHandler { get; set; } = new HttpClientHandler();
        public override IList<DelegatingHandler> AdditionalHandlers { get; } = new List<DelegatingHandler>();
        public override IServiceProvider Services => _services;
        public override HttpMessageHandler Build() => CreateHandlerPipeline(PrimaryHandler, AdditionalHandlers);
    }

    /// <summary>
    /// 🔒 Redirects are never followed (the Basic header must never reach another host), the client
    /// has no overall timeout (the per-attempt one lives in the policy), and the handlers run outer to
    /// inner: retry policy, body buffering (so the per-attempt timeout covers the whole body and a
    /// dropped stream is retried), pace limiter, budget (each retry reserves), Basic auth.
    /// </summary>
    [Fact]
    public void TheHttpClientIsWiredAsDesigned()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Loaders:Gaslytics:BasicCredential"] = Make.Credential,
            ["Loaders:Gaslytics:ConnectionString"] = "Server=never-opened;Database=Gaslytics",
            ["Loaders:Gaslytics:EnabledEndpoints:0"] = "pipeline-flows"
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddSingleton<ISeeDbParamStore>(new FakeParams(null));
        new GaslyticsModule().RegisterServices(services, configuration);
        using var sp = services.BuildServiceProvider();

        var options = sp.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(GaslyticsModule.HttpClientName);
        var builder = new TestBuilder(sp);
        foreach (var action in options.HttpMessageHandlerBuilderActions) action(builder);

        var primary = Assert.IsType<HttpClientHandler>(builder.PrimaryHandler);
        Assert.False(primary.AllowAutoRedirect);
        Assert.Collection(builder.AdditionalHandlers,
            h => Assert.IsType<PolicyHttpMessageHandler>(h),
            h => Assert.IsType<GaslyticsBufferingHandler>(h),
            h => Assert.IsType<GaslyticsRateLimitingHandler>(h),
            h => Assert.IsType<GaslyticsBudgetHandler>(h),
            h => Assert.IsType<GaslyticsBasicAuthHandler>(h));

        using var client = new HttpClient(new HttpClientHandler());
        foreach (var action in options.HttpClientActions) action(client);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }
}
