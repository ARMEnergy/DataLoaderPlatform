using System.Text.RegularExpressions;
using DataLoader.Core.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Host.Tests;

/// <summary>
/// Every loader seeded by <c>sql/Core/011_SeedLoaderSchedules.sql</c> must be a module's <c>LoaderId</c>,
/// ORDINAL (case-sensitive). The dispatcher asks <c>core.usp_IsLoaderRunning</c> about app lock
/// <c>DataLoader:&lt;seed name&gt;</c>, the loader takes <c>DataLoader:&lt;LoaderId&gt;</c>, and APPLOCK_TEST
/// compares resource names in binary: a case difference would make a running loader look idle, and the
/// launcher (<c>&lt;seed name&gt;.cmd</c>) would pass a name the host may not resolve.
/// Modules are discovered the way Program does it.
/// </summary>
public class LoaderNameContractTests
{
    private static IReadOnlyList<string> SeedNames()
    {
        var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "sql", "Core", "011_SeedLoaderSchedules.sql"));
        return Regex.Matches(sql, @"\('(?<n>\w+)',\s*N'\\DLP\\[^']+'\)").Select(m => m.Groups["n"].Value).ToList();
    }

    [Fact]
    public void SeedFile_Has24Loaders() => Assert.Equal(24, SeedNames().Count);

    [Fact]
    public void EverySeededLoader_IsADiscoveredModule_ExactCase()
    {
        var discovered = ModuleDiscovery.Discover(NullLogger.Instance).Select(m => m.LoaderId).ToHashSet(StringComparer.Ordinal);

        var missing = SeedNames().Where(n => !discovered.Contains(n)).ToList();

        Assert.True(missing.Count == 0,
            $"seeded but not a module LoaderId (ordinal): {string.Join(", ", missing)}. " +
            $"Discovered {discovered.Count}: {string.Join(", ", discovered.OrderBy(x => x, StringComparer.Ordinal))}");
    }
}
