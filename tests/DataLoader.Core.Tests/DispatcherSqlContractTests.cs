using System.Text.RegularExpressions;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>Pins sql/Core/010 and 011 against what the dispatcher code assumes.</summary>
public sealed class DispatcherSqlContractTests
{
    private static string RepoFile(params string[] parts) =>
        Path.Combine(new[] { AppContext.BaseDirectory, "..", "..", "..", "..", ".." }.Concat(parts).ToArray());

    private static string Sql(string file) => File.ReadAllText(RepoFile("sql", "Core", file));

    private static readonly string[] ProductionLoaders =
    {
        "AGSI", "Argus", "CME", "Criterion", "CWG", "EIA", "EnergyAspects", "EOX", "EvolutionMarkets",
        "Genscape", "GridStatusIO", "Hyperion", "ICE", "IHSPointLogic", "IIR", "Marex", "ModernCommodities", "NGI", "NGX", "NUCORE",
        "OilX", "OPIS", "Platts", "StormVista", "Vulcan"
    };

    [Theory]
    [InlineData("1, 'Scheduled'")]
    [InlineData("2, 'CatchUp'")]
    [InlineData("3, 'OnDemand'")]
    [InlineData("1, 'Queued'")]
    [InlineData("2, 'Started'")]
    [InlineData("3, 'Skipped'")]
    [InlineData("4, 'Failed'")]
    [InlineData("1, 'TaskScheduler'")]
    [InlineData("2, 'Dispatcher'")]
    public void Sql010_SeedsTheFixedLookupIds(string idAndCode) =>
        Assert.Contains("(" + idAndCode, Sql("010_CreateLoaderDispatcher.sql"));

    [Fact]
    public void Sql010_And011_StartWithUseDataLoaderPlatform()
    {
        foreach (var file in new[] { "010_CreateLoaderDispatcher.sql", "011_SeedLoaderSchedules.sql" })
        {
            var code = Regex.Replace(Sql(file), @"/\*.*?\*/|--[^\n]*", "", RegexOptions.Singleline).TrimStart();
            Assert.Matches(new Regex(@"^USE\s+DataLoaderPlatform\s*;\s*GO\b", RegexOptions.IgnoreCase), code);
        }
    }

    [Fact]
    public void Sql011_SeedsExactlyTheProductionLoaders_WithDlpTaskNames()
    {
        var rows = Regex.Matches(Sql("011_SeedLoaderSchedules.sql"), @"\('(?<n>\w+)',\s*N'(?<t>\\DLP\\[^']+)'\)");
        Assert.Equal(ProductionLoaders.OrderBy(x => x), rows.Select(m => m.Groups["n"].Value).OrderBy(x => x));
        Assert.All(rows, m => Assert.Matches(new Regex(@"^\\DLP\\[A-Za-z0-9 _-]+$"), m.Groups["t"].Value));
    }

    [Fact]
    public void Sql011_EveryLoaderHasAtLeastOneFiveFieldCronLine()
    {
        var lines = Regex.Matches(Sql("011_SeedLoaderSchedules.sql"), @"\('(?<n>\w+)',\s*'(?<c>[^']+)'\)")
            .Select(m => (Name: m.Groups["n"].Value, Cron: m.Groups["c"].Value)).ToList();

        Assert.Equal(ProductionLoaders.OrderBy(x => x), lines.Select(l => l.Name).Distinct().OrderBy(x => x));
        Assert.All(lines, l => Assert.Equal(5, l.Cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
    }
}
