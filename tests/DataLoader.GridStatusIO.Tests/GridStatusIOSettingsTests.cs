using System.Text.Json;
using DataLoader.Core.Configuration;
using DataLoader.Core.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.GridStatusIO.Tests;

/// <summary>
/// Settings: the EIA budget coupling against BOTH the class defaults and the shipped
/// appsettings.json, the binding of that section, and the build-only posture.
/// </summary>
public class GridStatusIOSettingsTests
{
    /// <summary>Binds the REAL src/DataLoader.Host/appsettings.json through AddLoaderSettings.</summary>
    private static GridStatusIOSettings Shipped()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(RepoPaths.AppSettings, optional: false, reloadOnChange: false)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        // Registered first so AddLoaderSettings' TryAdd keeps it: ApiKey is SEE_DB, and the
        // real store would reach for the database.
        services.AddSingleton<ISeeDbParamStore>(new FakeParams());
        services.AddLoaderSettings<GridStatusIOSettings>(configuration, GridStatusIOModule.Id);

        return services.BuildServiceProvider().GetRequiredService<IOptions<GridStatusIOSettings>>().Value;
    }

    private sealed class FakeParams : ISeeDbParamStore
    {
        public string? GetParam(string loaderName, string paramName) =>
            loaderName == "GridStatusIO" && paramName == "ApiKey" ? "resolved-from-core-param" : null;
    }

    private static void AssertBudget(GridStatusIOSettings s, string source)
    {
        var worst = GridStatusIOHttp.WorstCaseSeconds(s);
        Assert.True(worst < s.WorkUnitTimeoutSeconds,
            $"{source}: one request can take {worst:N0}s across {s.RetryCount + 1} attempt(s) " +
            $"((RetryCount+1) x HttpTimeoutSeconds {s.HttpTimeoutSeconds} + backoff), but " +
            $"WorkUnitTimeoutSeconds is {s.WorkUnitTimeoutSeconds}s.");
    }

    [Fact]
    public void ClassDefaultsKeepTheRetryBudgetInsideTheWorkUnitBudget() =>
        AssertBudget(new GridStatusIOSettings(), "class defaults");

    [Fact]
    public void ShippedAppSettingsKeepTheRetryBudgetInsideTheWorkUnitBudget() =>
        AssertBudget(Shipped(), "appsettings.json");

    [Fact]
    public void WorstCaseCoversBothRetryLayersForOnePage()
    {
        var s = new GridStatusIOSettings { RetryCount = 3, HttpTimeoutSeconds = 120, RetryDelayMs = 2000, RequestDelayMs = 4000 };

        // Polly, to headers: 4 attempts x 120s + (2+4+8)s backoff + 3 retries x 4s throttle = 506s.
        // Each page attempt adds a 120s body read and the 4s throttle: 630s.
        // 4 page attempts + (2+4+8)s page backoff = 2,534s.
        const double headers = 4 * 120 + 2 + 4 + 8 + 3 * 4;
        Assert.Equal(4 * (headers + 120 + 4) + 2 + 4 + 8, GridStatusIOHttp.WorstCaseSeconds(s));
        Assert.Equal(2534, GridStatusIOHttp.WorstCaseSeconds(s));
    }

    [Fact]
    public void ShippedWorkUnitBudgetIsAnHour()
    {
        Assert.Equal(3600, new GridStatusIOSettings().WorkUnitTimeoutSeconds);
        Assert.Equal(3600, Shipped().WorkUnitTimeoutSeconds);
    }

    [Fact]
    public void ShippedAppSettingsBindAsTheDesignSays()
    {
        var s = Shipped();

        // AddLoaderSettings normalises the string (SqlConnectionResilience.ApplyDefaults), so
        // read it back through the builder rather than comparing text.
        var cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(s.ConnectionString);
        Assert.Equal("GridStatusIO", cs.InitialCatalog);
        Assert.Equal("ARMH-OPSDB01", cs.DataSource);
        Assert.True(cs.IntegratedSecurity);
        Assert.True(string.IsNullOrEmpty(cs.Password));
        Assert.Equal("resolved-from-core-param", s.ApiKey);   // SEE_DB went through core.Param
        Assert.Equal("https://api.gridstatus.io/v1", s.BaseUrl);
        Assert.Equal(100_000, s.PageSize);
        Assert.Equal(50, s.MaxPages);
        Assert.Equal(1, s.MaxConcurrentWorkUnits);
        Assert.Equal(5, s.EarliestHourCentral);
        Assert.Equal(10, s.DaysBack);
        Assert.Equal(11, s.SettledAfterDays);   // DaysBack + 1: the window is one request, each day read 10 times
        Assert.Equal(3, s.RecentEveryHours);
        Assert.Equal(100, s.DailyRequestLimit);
        Assert.Equal(3, s.RecentHours);
        Assert.Equal(4000, s.RequestDelayMs);

        // The class defaults are the platform's correction default too, so a missing key in
        // appsettings cannot silently shrink the horizon.
        var defaults = new GridStatusIOSettings();
        Assert.Equal(10, defaults.DaysBack);
        Assert.Equal(11, defaults.SettledAfterDays);
        Assert.Equal(3, defaults.RecentEveryHours);
        Assert.Equal(100, defaults.DailyRequestLimit);
        Assert.True(s.FailOnUnknownColumns);
        Assert.Equal(20_000, s.BatchSize);

        var enabled = GridStatusIODescriptors.All.Where(s.IsEnabled).Select(d => d.Name).ToList();
        Assert.Equal(42, enabled.Count);
        Assert.DoesNotContain("aeso_solar_forecast_7_day", enabled);
        Assert.DoesNotContain("aeso_wind_forecast_7_day", enabled);
    }

    [Fact]
    public void ApiKeyShipsAsTheSeeDbSentinelNeverARealKey()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(RepoPaths.AppSettings));
        var section = doc.RootElement.GetProperty("Loaders").GetProperty("GridStatusIO");
        Assert.Equal("SEE_DB", section.GetProperty("ApiKey").GetString());
    }

    [Fact]
    public void TheLoaderShipsScheduledAndWatched()
    {
        // Go-live 2026-12-02: scheduled at :10 on Central hours 0,3,6,9,12,14,15,18,21 (its own
        // task/dispatcher row passes the loader name, so it stays out of EnabledLoaders). Gaps
        // between runs reach 3 hours, so the watchdog allows 7 (two missed runs). 45-minute
        // deadline (heaviest observed run, a backfill, took 10 minutes).
        using var doc = JsonDocument.Parse(File.ReadAllText(RepoPaths.AppSettings));
        var platform = doc.RootElement.GetProperty("Platform");

        var enabledLoaders = platform.GetProperty("EnabledLoaders").EnumerateArray().Select(e => e.GetString());
        Assert.DoesNotContain("GridStatusIO", enabledLoaders);

        var watched = platform.GetProperty("Watchdog").GetProperty("Loaders").GetProperty("GridStatusIO");
        Assert.Equal(7, watched.GetProperty("MaxGapHours").GetInt32());

        Assert.Equal(45, platform.GetProperty("RunDeadlineMinutes").GetProperty("GridStatusIO").GetInt32());
    }

    [Fact]
    public void DatasetEnabledOverridesTheDescriptorDefaultInBothDirections()
    {
        var s = new GridStatusIOSettings();
        s.DatasetEnabled["AESO_SOLAR_FORECAST_7_DAY"] = true;   // case-insensitive
        s.DatasetEnabled["pjm_load"] = false;

        Assert.True(s.IsEnabled(GridStatusIODescriptors.Find("aeso_solar_forecast_7_day")!));
        Assert.False(s.IsEnabled(GridStatusIODescriptors.Find("pjm_load")!));
        Assert.True(s.IsEnabled(GridStatusIODescriptors.Find("miso_load")!));
        Assert.False(s.IsEnabled(GridStatusIODescriptors.Find("aeso_wind_forecast_7_day")!));
    }

    [Fact]
    public void TheWarningPassToleratesEveryDegenerateSetting()
    {
        var s = new GridStatusIOSettings
        {
            PageSize = 0,
            BatchSize = 0,
            HttpTimeoutSeconds = 1000,
            WorkUnitTimeoutSeconds = 1,
            EarliestHourCentral = 99,
            ApiKey = "SEE_DB",
            ConnectionString = string.Empty
        };
        s.DatasetEnabled["no_such_dataset"] = true;

        GridStatusIOModule.WarnAboutConfiguration(s, NullLogger.Instance);
        Assert.Equal(1, s.EffectivePageSize);
    }

    [Fact]
    public void RegisterServicesWiresTheModuleWithoutTouchingTheNetworkOrDatabase()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(RepoPaths.AppSettings).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddSingleton<ISeeDbParamStore>(new FakeParams());

        new GridStatusIOModule().RegisterServices(services, configuration);
        using var sp = services.BuildServiceProvider();

        var factory = sp.GetRequiredService<IHttpClientFactory>();
        var client = factory.CreateClient(GridStatusIOModule.HttpClientName);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
        Assert.False(client.DefaultRequestHeaders.Contains("x-api-key"));
    }
}
