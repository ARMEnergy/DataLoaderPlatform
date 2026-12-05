using System.Text.Json;
using DataLoader.Core.Configuration;
using DataLoader.Core.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Hyperion.Tests;

/// <summary>
/// Settings: the shipped appsettings.json binds as designed, the retry budget fits the unit
/// budget (the EIA lesson), and the loader ships build-only.
/// </summary>
public class HyperionSettingsTests
{
    private static HyperionSettings Shipped()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(RepoPaths.AppSettings, optional: false, reloadOnChange: false)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        // Registered first so AddLoaderSettings' TryAdd keeps it: AccessKey is SEE_DB, and the
        // real store would reach for the database.
        services.AddSingleton<ISeeDbParamStore>(new FakeParams());
        services.AddLoaderSettings<HyperionSettings>(configuration, HyperionModule.Id);

        return services.BuildServiceProvider().GetRequiredService<IOptions<HyperionSettings>>().Value;
    }

    private sealed class FakeParams : ISeeDbParamStore
    {
        public string? GetParam(string loaderName, string paramName) =>
            loaderName == "Hyperion" && paramName == "AccessKey" ? "resolved-from-core-param" : null;
    }

    private static void AssertBudget(HyperionSettings s, string source)
    {
        var worst = HyperionHttp.WorstCaseSeconds(s);
        Assert.True(worst < s.WorkUnitTimeoutSeconds,
            $"{source}: one page can take {worst:N0}s across both retry layers, but WorkUnitTimeoutSeconds is " +
            $"{s.WorkUnitTimeoutSeconds}s.");

        // A settled ProductionByWell month is ~100 pages at up to ~40 s each (live, 2026-12-02).
        Assert.True(s.WorkUnitTimeoutSeconds >= 100 * 40, $"{source}: a ProductionByWell month would time out.");
        Assert.True(s.MaxPages * HyperionSettings.VendorPageSize >= 1_100_000,
            $"{source}: MaxPages cannot cover a 1.02M-row production month (2025-11).");
    }

    [Fact]
    public void ClassDefaultsKeepTheRetryBudgetInsideTheWorkUnitBudget() =>
        AssertBudget(new HyperionSettings(), "class defaults");

    [Fact]
    public void ShippedAppSettingsKeepTheRetryBudgetInsideTheWorkUnitBudget() =>
        AssertBudget(Shipped(), "appsettings.json");

    [Fact]
    public void ShippedAppSettingsBindAsDesigned()
    {
        var s = Shipped();
        Assert.Equal("https://hyperion.api.synmax.com/v3", s.BaseUrl);
        Assert.Equal("resolved-from-core-param", s.AccessKey);   // SEE_DB resolved, never a literal key
        Assert.Equal("Hyperion", new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(s.ConnectionString).InitialCatalog);
        Assert.Equal(1, s.MaxConcurrentWorkUnits);
        Assert.Equal(10, s.DaysBack);
        Assert.Equal(15, s.IntradayDaysBack);
        Assert.Equal(6, s.ProductionHotMonths);
        Assert.Equal(DayOfWeek.Saturday, s.ProductionRefreshDay);
        Assert.Null(s.BackfillFrom);
        Assert.Null(s.BackfillTo);
        Assert.Empty(s.BackfillEndpoints);
        Assert.True(s.FailOnUnknownColumns);
    }

    [Fact]
    public void TheAccessKeyIsNeverALiteralInAppSettings()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(RepoPaths.AppSettings),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        var section = doc.RootElement.GetProperty("Loaders").GetProperty("Hyperion");
        Assert.Equal("SEE_DB", section.GetProperty("AccessKey").GetString());
    }

    [Fact]
    public void TheLoaderShipsScheduledAndWatched()
    {
        // Go-live 2026-12-04: scheduled at :15, Central 05-20. Its own task/dispatcher row passes the
        // loader name, so it stays out of EnabledLoaders. Watched with an 11-hour gap: the overnight
        // 20:15 -> 05:15 gap is 9 h, plus two missed runs. 180-minute deadline: the Saturday
        // ProductionByWell refresh re-reads 6 months (~15 min each) plus ShortTermForecast.
        using var doc = JsonDocument.Parse(File.ReadAllText(RepoPaths.AppSettings),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        var platform = doc.RootElement.GetProperty("Platform");
        var enabled = platform.GetProperty("EnabledLoaders").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.DoesNotContain("Hyperion", enabled);

        var watched = platform.GetProperty("Watchdog").GetProperty("Loaders").GetProperty("Hyperion");
        Assert.Equal(11, watched.GetProperty("MaxGapHours").GetInt32());

        Assert.Equal(180, platform.GetProperty("RunDeadlineMinutes").GetProperty("Hyperion").GetInt32());
    }

    [Fact]
    public void EndpointSwitchesAcceptTheEndpointOrTheTableName()
    {
        var rigs = HyperionDescriptors.Find("rigs")!;
        Assert.True(new HyperionSettings().IsEnabled(rigs));
        Assert.False(new HyperionSettings { EndpointEnabled = new(StringComparer.OrdinalIgnoreCase) { ["Rigs"] = false } }.IsEnabled(rigs));
        Assert.False(new HyperionSettings { EndpointEnabled = new(StringComparer.OrdinalIgnoreCase) { ["rigs"] = false } }.IsEnabled(rigs));
    }

    [Fact]
    public void TheRetryPolicyRetriesTransientStatusesOnly()
    {
        Assert.True(HyperionHttp.IsTransientStatus(System.Net.HttpStatusCode.TooManyRequests));
        Assert.True(HyperionHttp.IsTransientStatus(System.Net.HttpStatusCode.BadGateway));
        Assert.True(HyperionHttp.IsTransientStatus(System.Net.HttpStatusCode.RequestTimeout));
        Assert.False(HyperionHttp.IsTransientStatus(System.Net.HttpStatusCode.Unauthorized));
        Assert.False(HyperionHttp.IsTransientStatus(System.Net.HttpStatusCode.NotFound));
        Assert.False(HyperionHttp.IsTransientStatus(System.Net.HttpStatusCode.BadRequest));
    }

    [Fact]
    public void RedactionRemovesTheLiteralKey() =>
        Assert.DoesNotContain("abcd-secret-key", HyperionHttp.Redact("header access_key abcd-secret-key failed", "abcd-secret-key"));
}
