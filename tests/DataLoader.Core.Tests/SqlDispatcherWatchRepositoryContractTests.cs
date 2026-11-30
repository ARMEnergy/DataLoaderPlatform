using System.Text.RegularExpressions;
using DataLoader.Core.Dispatcher;
using DataLoader.Core.Watchdog;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>Pins the watchdog's dispatcher SQL against sql/Core/010 and the dispatcher's own constants.</summary>
public class SqlDispatcherWatchRepositoryContractTests
{
    private static readonly string[] AllSql =
    {
        SqlDispatcherWatchRepository.ExistsSql,
        SqlDispatcherWatchRepository.SnapshotSql,
        SqlDispatcherWatchRepository.BuildResolveSql(2, 2),
        SqlDispatcherWatchRepository.BuildResolveSql(0, 0),
        SqlDispatcherWatchRepository.CleanPassInWindowSql
    };

    [Fact]
    public void EverythingIsReadOnly()
    {
        foreach (var sql in AllSql)
            Assert.DoesNotMatch(new Regex(@"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE)\b",
                RegexOptions.IgnoreCase), sql);
    }

    [Fact]
    public void ExistsCheck_CoversBothTables_AndTheNewestColumn()
    {
        Assert.Contains("OBJECT_ID(N'core.DispatcherPass', N'U')", SqlDispatcherWatchRepository.ExistsSql);
        Assert.Contains("OBJECT_ID(N'core.LoaderRunRequest', N'U')", SqlDispatcherWatchRepository.ExistsSql);
        Assert.Contains("OBJECT_ID(N'core.RunRequestType', N'U')", SqlDispatcherWatchRepository.ExistsSql);
        Assert.Contains("COL_LENGTH(N'core.LoaderRunRequest', N'LaunchRecordedAt')", SqlDispatcherWatchRepository.ExistsSql);
    }

    [Theory]
    [InlineData("@ReportWindowHours")]
    [InlineData("@LaunchLostAfterMinutes")]
    [InlineData("@SilentAfterMinutes")]
    [InlineData("@MissedPrefix")]
    [InlineData("AT TIME ZONE 'Central Standard Time'")]
    [InlineData("r.RunRequestStatusId = 4")]
    [InlineData("r.RunRequestStatusId = 3")]
    [InlineData("r.RunRequestStatusId = 2")]
    [InlineData("WHERE r.RunRequestStatusId = 1")]
    [InlineData("t.Code AS RequestType")]
    [InlineData("li.Name AS LoaderName")]
    public void Snapshot_UsesTheExpectedNamesAndIds(string fragment) =>
        Assert.Contains(fragment, SqlDispatcherWatchRepository.SnapshotSql);

    [Fact]
    public void Snapshot_MissedTest_FindsThePrefixAnywhere_NotOnlyAtTheStart()
    {
        // sql/Core/010 APPENDS to an existing Detail (a CatchUp fold note), so the prefix is not at position 1.
        Assert.Contains("CHARINDEX(@MissedPrefix, r.Detail) > 0", SqlDispatcherWatchRepository.SnapshotSql);
        Assert.DoesNotContain("LEFT(r.Detail", SqlDispatcherWatchRepository.SnapshotSql);
    }

    [Fact]
    public void Chunks_SplitsIntoBatchesOfTheGivenSize()
    {
        var ids = Enumerable.Range(1, 1001).Select(i => (long)i).ToList();
        var chunks = SqlDispatcherWatchRepository.Chunks(ids, 500).ToList();
        Assert.Equal(new[] { 500, 500, 1 }, chunks.Select(c => c.Count).ToArray());
        Assert.Equal(ids, chunks.SelectMany(c => c).ToList());
        Assert.Empty(SqlDispatcherWatchRepository.Chunks(new List<long>(), 500));
    }

    [Fact]
    public void Snapshot_RequestKindsAreMutuallyExclusive_SoOneRequestIsOneEvent()
    {
        var sql = SqlDispatcherWatchRepository.SnapshotSql;
        var killedCase = sql.IndexOf("WHEN r.KilledAt IS NOT NULL", StringComparison.Ordinal);
        var failedCase = sql.IndexOf("WHEN r.RunRequestStatusId = 4", StringComparison.Ordinal);
        Assert.True(killedCase >= 0, "killed branch missing from the CASE");
        Assert.True(failedCase > killedCase, "the killed branch must come first in the CASE");

        var where = sql.IndexOf("WHERE r.KilledAt >= @WindowStart", StringComparison.Ordinal);
        Assert.True(where >= 0, "killed branch missing from the WHERE");
        var rest = sql.Substring(where);
        var orIndex = rest.IndexOf("OR (", StringComparison.Ordinal);
        Assert.True(orIndex >= 0);
        Assert.StartsWith("OR (r.KilledAt IS NULL", rest.Substring(orIndex));
    }

    [Fact]
    public void EveryKindTheSqlEmits_IsAnEnumMember()
    {
        foreach (Match m in Regex.Matches(SqlDispatcherWatchRepository.SnapshotSql, @"THEN '(\w+)'|ELSE '(\w+)'"))
        {
            var kind = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            Assert.True(Enum.TryParse<DispatchEventKind>(kind, out _), kind);
        }
        foreach (var kind in Enum.GetNames<DispatchEventKind>())
            Assert.Contains($"'{kind}'", SqlDispatcherWatchRepository.SnapshotSql);
    }

    [Fact]
    public void HealedRule_IsTheSameText_InTheSnapshotAndTheResolve()
    {
        Assert.Contains(SqlDispatcherWatchRepository.RequestHealedExists("e"), SqlDispatcherWatchRepository.SnapshotSql);
        Assert.Contains(SqlDispatcherWatchRepository.PassHealedExists("e"), SqlDispatcherWatchRepository.SnapshotSql);
        var resolve = SqlDispatcherWatchRepository.BuildResolveSql(1, 1);
        Assert.Contains(SqlDispatcherWatchRepository.RequestHealedExists("r"), resolve);
        Assert.Contains(SqlDispatcherWatchRepository.PassHealedExists("p"), resolve);
    }

    [Fact]
    public void RequestHealedExists_DoesNotRequireTheLaterRequestToBeUnkilled()
    {
        // A later kill is its own Killed event; requiring KilledAt IS NULL let a healed event un-heal in the window.
        Assert.DoesNotContain("KilledAt", SqlDispatcherWatchRepository.RequestHealedExists("e"));
    }

    [Fact]
    public void Resolve_HasOneParameterPerId_AndAlwaysTwoResultSets()
    {
        var sql = SqlDispatcherWatchRepository.BuildResolveSql(3, 2);
        Assert.Contains("@q0, @q1, @q2", sql);
        Assert.Contains("@p0, @p1", sql);
        var empty = SqlDispatcherWatchRepository.BuildResolveSql(0, 0);
        Assert.Equal(2, Regex.Matches(empty, @"\bSELECT\b").Count);
        Assert.DoesNotContain("@q0", empty);
    }

    [Fact]
    public void MissedPrefix_IsTheDispatchersOwnText() =>
        Assert.Equal(SlotPlanner.MissedDetail, SqlDispatcherWatchRepository.MissedPrefix);

    [Fact]
    public void Sql010_StillHasTheColumnsThisReads()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sql", "Core", "010_CreateLoaderDispatcher.sql");
        var ddl = File.ReadAllText(path);
        foreach (var column in new[] { "LaunchRecordedAt", "KilledAt", "ProcessStartedAt", "ProcessId", "ErrorText", "CompletedAt", "RequestedAt", "Code" })
            Assert.Contains(column, ddl);
    }
}
