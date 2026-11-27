using System.Data;
using System.Text.RegularExpressions;
using DataLoader.Core.Dispatcher;
using Microsoft.Data.SqlClient;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>Pins SqlDispatcherStore to sql/Core/003 and 010 (no SQL Server in the test run).</summary>
public sealed class DispatcherStoreContractTests
{
    private static string Sql(string file) => File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sql", "Core", file)).Replace("\r\n", "\n");

    private static readonly string Sql010 = Sql("010_CreateLoaderDispatcher.sql");
    private static readonly string Sql003 = Sql("003_CreateOverlapGuard.sql");

    private static (string Header, string Body) Proc(string sql, string name)
    {
        var m = Regex.Match(sql,
            @"CREATE (OR ALTER )?PROCEDURE " + Regex.Escape(name) + @"\b(?<h>.*?)\nAS\n(?<b>.*?)\nGO\b",
            RegexOptions.Singleline);
        Assert.True(m.Success, $"{name} not found");
        return (m.Groups["h"].Value, m.Groups["b"].Value);
    }

    private static void AssertMatchesProc(SqlCommand cmd, string sql)
    {
        Assert.Equal(CommandType.StoredProcedure, cmd.CommandType);
        var (header, _) = Proc(sql, cmd.CommandText);
        var declared = Regex.Matches(header, @"@\w+").Select(x => x.Value).Distinct().OrderBy(x => x).ToList();
        var sent = cmd.Parameters.Cast<SqlParameter>().Select(p => p.ParameterName).OrderBy(x => x).ToList();
        Assert.Equal(declared, sent);

        foreach (SqlParameter p in cmd.Parameters)
        {
            var isOutput = Regex.IsMatch(header, Regex.Escape(p.ParameterName) + @"\b[^,\n]*\bOUTPUT\b");
            Assert.Equal(isOutput, p.Direction == ParameterDirection.Output);
        }
    }

    private static readonly SlotDecision Slot = new(7, "OilX", new DateTimeOffset(2026, 11, 27, 5, 10, 0, TimeSpan.FromHours(-6)),
        RunRequestType.Scheduled, false, "x");

    [Fact] public void TryAcquireLock() => AssertMatchesProc(SqlDispatcherStore.BuildTryAcquireLock(null), Sql003);
    [Fact] public void ReleaseLock() => AssertMatchesProc(SqlDispatcherStore.BuildReleaseLock(null), Sql003);
    [Fact] public void BeginPass() => AssertMatchesProc(SqlDispatcherStore.BuildBeginPass(null, "H", "v"), Sql010);
    [Fact] public void GetSchedules() => AssertMatchesProc(SqlDispatcherStore.BuildGetSchedules(null), Sql010);
    [Fact] public void RecordSlot() => AssertMatchesProc(SqlDispatcherStore.BuildRecordSlot(null, Slot), Sql010);
    [Fact] public void GetQueued() => AssertMatchesProc(SqlDispatcherStore.BuildGetQueued(null, 10), Sql010);
    [Fact] public void IsLoaderRunning() => AssertMatchesProc(SqlDispatcherStore.BuildIsLoaderRunning(null, "OilX"), Sql010);
    [Fact] public void CompleteRequest() => AssertMatchesProc(SqlDispatcherStore.BuildCompleteRequest(null, 1, RunRequestStatus.Skipped, "d"), Sql010);

    // Fix H: only the claim can start a request; CompleteRequest records Skipped or Failed.
    [Theory]
    [InlineData(RunRequestStatus.Queued)]
    [InlineData(RunRequestStatus.Started)]
    public void CompleteRequest_RefusesAnythingButSkippedOrFailed(RunRequestStatus status) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlDispatcherStore.BuildCompleteRequest(null, 1, status, "d"));

    [Fact]
    public void CompleteRequest_SqlAllowsOnlySkippedOrFailed()
    {
        var (_, body) = Proc(Sql010, "core.usp_DispatcherCompleteRequest");
        Assert.Contains("@RunRequestStatusId NOT IN (3, 4)", body);
    }
    [Fact] public void ClaimRequest() => AssertMatchesProc(SqlDispatcherStore.BuildClaimRequest(null, 1), Sql010);
    [Fact] public void RecordLaunch() => AssertMatchesProc(SqlDispatcherStore.BuildRecordLaunch(null, 1, true, "d", 1, DateTimeOffset.Now, DateTimeOffset.Now), Sql010);
    [Fact] public void GetLaunched() => AssertMatchesProc(SqlDispatcherStore.BuildGetLaunched(null, 3), Sql010);
    [Fact] public void MarkKilled() => AssertMatchesProc(SqlDispatcherStore.BuildMarkKilled(null, 1, "d"), Sql010);
    [Fact] public void CompletePass() => AssertMatchesProc(SqlDispatcherStore.BuildCompletePass(null, 1, new PassTotals(1, 2, 3, 4, 5), null, 30), Sql010);

    // Fix B.1: a newer slot supersedes a Queued slot; an OnDemand Queued request still covers it.
    [Fact]
    public void RecordSlot_SupersedesAQueuedSlot_BeforeInsertingTheNewOne()
    {
        var (_, body) = Proc(Sql010, "core.usp_DispatcherRecordSlot");
        Assert.Contains("superseded by slot ", body);
        Assert.Contains("covered by request ", body);
        var supersede = body.IndexOf("UPDATE core.LoaderRunRequest", StringComparison.Ordinal);
        var insert = body.IndexOf("INSERT core.LoaderRunRequest", StringComparison.Ordinal);
        Assert.True(supersede >= 0 && supersede < insert,
            "the old Queued slot must leave Queued before the new one is inserted (UX_LoaderRunRequest_OneQueued)");
    }

    [Fact]
    public void LockName_BuildsTheDispatcherResource()
    {
        Assert.Equal("Dispatcher", SqlDispatcherStore.LockName);
        Assert.Contains("N'DataLoader:' + @LoaderId", Sql003);
    }

    [Fact]
    public void RecordLaunch_SendsStartTimeAtFullPrecision_AndNullsWhenAbsent()
    {
        var killAfter = new DateTimeOffset(2026, 11, 27, 7, 15, 0, TimeSpan.FromHours(-6));
        var cmd = SqlDispatcherStore.BuildRecordLaunch(null, 1, true, null, 1, DateTimeOffset.Now, killAfter);
        var p = cmd.Parameters["@ProcessStartedAt"];
        Assert.Equal(SqlDbType.DateTimeOffset, p.SqlDbType);
        Assert.Equal(7, p.Scale);
        var k = cmd.Parameters["@KillAfterAt"];
        Assert.Equal(SqlDbType.DateTimeOffset, k.SqlDbType);
        Assert.Equal(0, k.Scale);
        Assert.Equal(killAfter, k.Value);

        var failed = SqlDispatcherStore.BuildRecordLaunch(null, 1, false, "boom", null, null, null);
        Assert.Equal(false, failed.Parameters["@Succeeded"].Value);
        Assert.Equal(DBNull.Value, failed.Parameters["@ProcessId"].Value);
        Assert.Equal(DBNull.Value, failed.Parameters["@ProcessStartedAt"].Value);
        Assert.Equal(DBNull.Value, failed.Parameters["@KillAfterAt"].Value);
    }

    // Fix D: a launch is recorded exactly once, task starts included (they have no pid), by LaunchRecordedAt.
    [Fact]
    public void RecordLaunch_GuardsOnLaunchRecordedAt_NotOnProcessId()
    {
        var (_, body) = Proc(Sql010, "core.usp_DispatcherRecordLaunch");
        Assert.Contains("r.LaunchRecordedAt IS NULL", body);
        Assert.Contains("LaunchRecordedAt   = @Now", body);
        Assert.DoesNotContain("r.ProcessId IS NULL", body);

        var (_, launched) = Proc(Sql010, "core.usp_DispatcherGetLaunched");
        Assert.Contains("r.LaunchRecordedAt IS NOT NULL", launched);

        // Added after the table's first version: each column also has a guarded ALTER for an existing table.
        foreach (var column in new[] { "LaunchRecordedAt", "KillAfterAt" })
            Assert.Contains($"IF COL_LENGTH('core.LoaderRunRequest', '{column}') IS NULL\n    ALTER TABLE core.LoaderRunRequest ADD {column} DATETIMEOFFSET(0) NULL;", Sql010);
    }

    // Fix C: the SQL backstop for PassRetentionDays.
    [Fact]
    public void CompletePass_ClampsRetentionDays()
    {
        var (_, body) = Proc(Sql010, "core.usp_DispatcherCompletePass");
        Assert.Contains("@RetentionDays < 1 SET @RetentionDays = 1", body);
        Assert.Contains("@RetentionDays > 3650 SET @RetentionDays = 3650", body);
    }

    [Fact]
    public void Detail_IsTruncatedToTheProcLimits()
    {
        var longText = new string('x', 5000);
        Assert.Equal(2000, ((string)SqlDispatcherStore.BuildRecordSlot(null, Slot with { Detail = longText }).Parameters["@Detail"].Value).Length);
        Assert.Equal(1000, ((string)SqlDispatcherStore.BuildCompleteRequest(null, 1, RunRequestStatus.Failed, longText).Parameters["@Detail"].Value).Length);
        Assert.Equal(1000, ((string)SqlDispatcherStore.BuildMarkKilled(null, 1, longText).Parameters["@Detail"].Value).Length);
        Assert.Equal(1000, ((string)SqlDispatcherStore.BuildRecordLaunch(null, 1, false, longText, null, null, null).Parameters["@Detail"].Value).Length);
        Assert.Equal(2000, ((string)SqlDispatcherStore.BuildCompletePass(null, 1, new PassTotals(0, 0, 0, 0, 0), longText, 30).Parameters["@ErrorText"].Value).Length);
    }

    [Theory]
    [InlineData("core.usp_DispatcherGetSchedules", "LoaderId,LoaderName,ScheduleSourceId,TaskName,CatchUpMinutes,ScheduleSourceChangedAt,LastDueAt,QueuedRequestId,LoaderScheduleCronId,CronExpression")]
    [InlineData("core.usp_DispatcherGetQueued", "RequestId,LoaderId,LoaderName,RunRequestTypeId,DueAt,RequestedAt,ScheduleSourceId,TaskName,IsEnabled,CatchUpMinutes")]
    [InlineData("core.usp_DispatcherGetLaunched", "RequestId,LoaderName,ProcessId,ProcessStartedAt,StartedAt,KillAfterAt")]
    public void ColumnsTheStoreReads_AreReturnedByTheProc(string proc, string columns)
    {
        var (_, body) = Proc(Sql010, proc);
        var lists = SelectLists(body);
        foreach (var c in columns.Split(','))
            Assert.True(lists.Any(l => Regex.IsMatch(l, @"\b" + Regex.Escape(c) + @"\b")),
                $"{proc}: no SELECT list returns {c}");
    }

    /// <summary>
    /// The text between each SELECT and its own FROM (same parenthesis depth), so a column that appears only in
    /// a WHERE/JOIN, or only as part of a longer name, does not count. A subquery's list is returned too, and
    /// the outer list keeps the subquery's alias (<c>(SELECT ...) AS LastDueAt</c>).
    /// </summary>
    private static List<string> SelectLists(string body)
    {
        static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '@';
        var lists = new List<string>();
        foreach (Match m in Regex.Matches(body, @"\bSELECT\b", RegexOptions.IgnoreCase))
        {
            var start = m.Index + m.Length;
            var depth = 0;
            var i = start;
            for (; i < body.Length; i++)
            {
                var c = body[i];
                if (c == '(') depth++;
                else if (c == ')')
                {
                    if (depth == 0) break;   // end of the subquery this SELECT is in
                    depth--;
                }
                else if (depth == 0 && string.Compare(body, i, "FROM", 0, 4, StringComparison.OrdinalIgnoreCase) == 0
                         && (i == 0 || !IsWordChar(body[i - 1])) && (i + 4 >= body.Length || !IsWordChar(body[i + 4])))
                    break;
            }
            lists.Add(WithoutSubqueries(body[start..i]));
        }
        return lists;
    }

    /// <summary>Drops each <c>(SELECT ...)</c> (its own list is collected separately); keeps <c>MAX(x)</c>, <c>TOP (n)</c>.</summary>
    private static string WithoutSubqueries(string list)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] == '(' && Regex.IsMatch(list[(i + 1)..], @"^\s*SELECT\b", RegexOptions.IgnoreCase))
            {
                var depth = 0;
                for (; i < list.Length; i++)
                {
                    if (list[i] == '(') depth++;
                    else if (list[i] == ')' && --depth == 0) break;
                }
                sb.Append("(…)");
                continue;
            }
            sb.Append(list[i]);
        }
        return sb.ToString();
    }

    [Fact]
    public void SelectLists_IgnoreWhereOnlyAndSubstringMatches()
    {
        var lists = SelectLists("SELECT a.Id, (SELECT MAX(x) FROM t2 WHERE y = 1) AS Latest FROM t WHERE b.Hidden = 1");
        Assert.Contains(lists, l => Regex.IsMatch(l, @"\bLatest\b"));
        Assert.Contains(lists, l => Regex.IsMatch(l, @"\bx\b"));
        Assert.DoesNotContain(lists, l => Regex.IsMatch(l, @"\bHidden\b"));
        Assert.DoesNotContain(lists, l => Regex.IsMatch(l, @"\by\b"));
        Assert.DoesNotContain(lists, l => Regex.IsMatch(l, @"\bI\b"));
    }
}
