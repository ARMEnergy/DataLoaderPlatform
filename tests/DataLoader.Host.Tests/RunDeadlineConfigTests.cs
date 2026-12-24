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
        ["NGX"] = 30, ["NUCORE"] = 180, ["NUCORE_Intraday"] = 8, ["OilX"] = 480, ["OPIS"] = 30, ["PGE"] = 30, ["Platts"] = 60,
        ["SoCalGas"] = 30, ["StormVista"] = 45, ["TCEnergy"] = 30,
        ["Vaisala3Tier"] = 50, ["VaisalaXweather"] = 50, ["Vulcan"] = 30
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

    /// <summary>
    /// Loaders that run every few minutes. Their deadline must stay below their slot spacing, so the
    /// house minimum of 30 does not apply: a 30-minute deadline on NUCORE_Intraday (every 10 min,
    /// ~1 min per run) would let one slow run make the dispatcher skip the next two slots.
    /// </summary>
    private static readonly HashSet<string> HighFrequency = new(StringComparer.OrdinalIgnoreCase) { "NUCORE_Intraday" };

    [Fact]
    public void Deadlines_AreUsableByTheDispatcher()
    {
        // usp_DispatcherGetLaunched lookback and the dispatcher ignore values that are non-finite, <= 0 or > 10080.
        // Above that, 30 minutes is the house minimum (2x the slowest 90-day run, at least 30) for
        // everything except the high-frequency loaders.
        foreach (var (loader, minutes) in Shipped().RunDeadlineMinutes)
            Assert.InRange(minutes, HighFrequency.Contains(loader) ? 1 : 30, 10080);
    }

    [Fact]
    public void HighFrequencyDeadlines_StayInsideTheirSlot() =>
        Assert.InRange(Shipped().RunDeadlineFor("NUCORE_Intraday")!.Value.TotalMinutes, 2, 9);

    [Fact]
    public void ExactlyTheScheduledLoaders_AreListed() =>
        Assert.Equal(Expected.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase),
            Shipped().RunDeadlineMinutes.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
}
