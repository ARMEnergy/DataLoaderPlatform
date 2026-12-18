using Microsoft.Extensions.Configuration;
using Xunit;

namespace DataLoader.Host.Tests;

/// <summary>Pins Platform:RunDeadlineMinutes for every scheduled loader (Plan 5 table).</summary>
public class RunDeadlineConfigTests
{
    private static readonly Dictionary<string, double> Expected = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AGSI"] = 45, ["Argus"] = 30, ["CME"] = 30, ["Criterion"] = 150, ["CWG"] = 30, ["EIA"] = 135,
        ["EnergyAspects"] = 195, ["EOX"] = 30, ["ERCOT"] = 50, ["Eurostat"] = 120, ["EvolutionMarkets"] = 30,
        ["FileDownloader"] = 50, ["Gaslytics"] = 90, ["Genscape"] = 30, ["GridStatusIO"] = 45,
        ["Hyperion"] = 180, ["ICE"] = 120,
        ["IHSPointLogic"] = 50, ["IIR"] = 30, ["Marex"] = 30, ["ModernCommodities"] = 30, ["NGI"] = 30,
        ["NGX"] = 30, ["NUCORE"] = 180, ["OilX"] = 480, ["OPIS"] = 30, ["PGE"] = 30, ["Platts"] = 60,
        ["SoCalGas"] = 30, ["StormVista"] = 45, ["TCEnergy"] = 30,
        ["Vulcan"] = 30
    };

    private static DataLoader.Core.Configuration.PlatformSettings Shipped()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "DataLoader.Host", "appsettings.json"));
        var config = new ConfigurationBuilder().AddJsonFile(path, optional: false).Build();
        var settings = new DataLoader.Core.Configuration.PlatformSettings();
        config.GetSection("Platform").Bind(settings);
        return settings;
    }

    [Fact]
    public void EveryScheduledLoader_HasItsDeadline()
    {
        var shipped = Shipped();
        foreach (var (loader, minutes) in Expected)
            Assert.Equal(TimeSpan.FromMinutes(minutes), shipped.RunDeadlineFor(loader));
    }

    [Fact]
    public void Deadlines_AreUsableByTheDispatcher()
    {
        // usp_DispatcherGetLaunched lookback and the dispatcher ignore values that are non-finite, <= 0 or > 10080.
        foreach (var (_, minutes) in Shipped().RunDeadlineMinutes)
            Assert.InRange(minutes, 30, 10080);
    }

    [Fact]
    public void ExactlyTheScheduledLoaders_AreListed() =>
        Assert.Equal(Expected.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase),
            Shipped().RunDeadlineMinutes.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
}
