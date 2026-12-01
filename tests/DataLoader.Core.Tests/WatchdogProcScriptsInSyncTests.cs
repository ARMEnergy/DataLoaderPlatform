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

    // Line endings are normalised on purpose: git autocrlf makes the working copy CRLF or LF.
    private static string Sql(string file) =>
        File.ReadAllText(RepoFile("sql", "Core", file)).Replace("\r\n", "\n");

    private static string ProcBatch(string file)
    {
        var m = Regex.Match(Sql(file),
            @"CREATE OR ALTER PROCEDURE core\.usp_RecordWatchdogPass\b.*?\nGO\b", RegexOptions.Singleline);
        Assert.True(m.Success, $"core.usp_RecordWatchdogPass not found in {file}");
        Assert.Single(Regex.Matches(Sql(file), @"CREATE OR ALTER PROCEDURE core\.usp_RecordWatchdogPass\b"));
        return m.Value;
    }

    [Fact]
    public void Sql007And008_DefineTheSameRecordWatchdogPass()
    {
        Assert.Equal(ProcBatch("008_WatchdogDataVolume.sql"), ProcBatch("007_CreateWatchdogFindings.sql"));
    }

    [Fact]
    public void RecordWatchdogPass_ClosesDispatchFailedAndAddProcFailedLikeFailed()
    {
        Assert.Matches(new Regex(
            @"ResolutionReason\s*=\s*CASE\s+WHEN\s+w\.Signal\s+IN\s*\(\s*'FAILED'\s*,\s*'DISPATCH_FAILED'\s*,\s*'ADDPROC_FAILED'\s*\)\s+THEN\s+CASE\s+WHEN\s+h\.ResolutionReason\s+IN\s*\(\s*'SelfHealed'\s*,\s*'AgedOutUnresolved'\s*\)",
            RegexOptions.IgnoreCase), ProcBatch("008_WatchdogDataVolume.sql"));
    }

    [Fact]
    public void Sql007_SignalCheck_AllowsExactlyTheKnownCodes_InTheTableAndInTheReapplyBlock()
    {
        var expected = new SortedSet<string>(StringComparer.Ordinal)
        {
            "OVERDUE", "STUCK", "FAILED", "MISCONFIGURED", "DEGRADED", "DATA_VOLUME", "DATA_STALE",
            "DISPATCHER_SILENT", "DISPATCH_FAILED", "ADDPROC_FAILED",
        };

        var lists = Regex.Matches(Sql("007_CreateWatchdogFindings.sql"),
            @"CK_WatchdogFinding_Signal\s+CHECK\s*\(\s*Signal\s+IN\s*\((?<l>[^)]*)\)", RegexOptions.IgnoreCase);

        Assert.Equal(2, lists.Count);   // CREATE TABLE + the re-apply block
        foreach (Match m in lists)
        {
            var codes = new SortedSet<string>(
                Regex.Matches(m.Groups["l"].Value, "'([^']+)'").Select(c => c.Groups[1].Value),
                StringComparer.Ordinal);
            Assert.Equal(expected, codes);
        }
    }
}
