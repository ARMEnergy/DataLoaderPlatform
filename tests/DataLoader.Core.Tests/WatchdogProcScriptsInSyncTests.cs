using System.Text.RegularExpressions;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// sql/Core/007 and 008 both define core.usp_RecordWatchdogPass. Until 2026-11-27 they
/// differed, so re-running 007 after 008 silently reverted the proc. They now carry the SAME
/// body; these tests keep it that way and pin the dispatcher signals (spec Part A.9).
/// </summary>
public sealed class WatchdogProcScriptsInSyncTests
{
    private static string RepoFile(params string[] parts) =>
        Path.Combine(new[] { AppContext.BaseDirectory, "..", "..", "..", "..", ".." }.Concat(parts).ToArray());

    private static string Sql(string file) =>
        File.ReadAllText(RepoFile("sql", "Core", file)).Replace("\r\n", "\n");

    private static string ProcBatch(string file)
    {
        var m = Regex.Match(Sql(file),
            @"CREATE OR ALTER PROCEDURE core\.usp_RecordWatchdogPass\b.*?\nGO\b", RegexOptions.Singleline);
        Assert.True(m.Success, $"core.usp_RecordWatchdogPass not found in {file}");
        return m.Value;
    }

    [Fact]
    public void Sql007And008_DefineTheSameRecordWatchdogPass()
    {
        Assert.Equal(ProcBatch("008_WatchdogDataVolume.sql"), ProcBatch("007_CreateWatchdogFindings.sql"));
    }

    [Fact]
    public void RecordWatchdogPass_ClosesDispatchFailedLikeFailed()
    {
        Assert.Matches(new Regex(
            @"WHEN\s+w\.Signal\s+IN\s*\(\s*'FAILED'\s*,\s*'DISPATCH_FAILED'\s*\)\s+THEN\s+CASE\s+WHEN\s+h\.ResolutionReason\s+IN\s*\(\s*'SelfHealed'\s*,\s*'AgedOutUnresolved'\s*\)",
            RegexOptions.IgnoreCase), ProcBatch("008_WatchdogDataVolume.sql"));
    }

    [Fact]
    public void Sql007_AllowsTheDispatcherSignals_InTheTableAndInTheReapplyBlock()
    {
        var lists = Regex.Matches(Sql("007_CreateWatchdogFindings.sql"),
            @"CK_WatchdogFinding_Signal\s+CHECK\s*\(\s*Signal\s+IN\s*\((?<l>[^)]*)\)", RegexOptions.IgnoreCase);

        Assert.Equal(2, lists.Count);   // CREATE TABLE + the re-apply block
        foreach (Match m in lists)
        {
            Assert.Contains("'DISPATCHER_SILENT'", m.Groups["l"].Value);
            Assert.Contains("'DISPATCH_FAILED'", m.Groups["l"].Value);
            Assert.Contains("'DATA_VOLUME'", m.Groups["l"].Value);
        }
    }
}
