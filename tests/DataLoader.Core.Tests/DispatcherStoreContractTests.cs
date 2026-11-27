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
    [Fact] public void CompleteRequest() => AssertMatchesProc(SqlDispatcherStore.BuildCompleteRequest(null, 1, RunRequestStatus.Started, "d", 1, DateTimeOffset.Now), Sql010);
    [Fact] public void ClaimRequest() => AssertMatchesProc(SqlDispatcherStore.BuildClaimRequest(null, 1), Sql010);
    [Fact] public void RecordLaunch() => AssertMatchesProc(SqlDispatcherStore.BuildRecordLaunch(null, 1, true, "d", 1, DateTimeOffset.Now), Sql010);
    [Fact] public void GetLaunched() => AssertMatchesProc(SqlDispatcherStore.BuildGetLaunched(null, 3), Sql010);
    [Fact] public void MarkKilled() => AssertMatchesProc(SqlDispatcherStore.BuildMarkKilled(null, 1, "d"), Sql010);
    [Fact] public void CompletePass() => AssertMatchesProc(SqlDispatcherStore.BuildCompletePass(null, 1, new PassTotals(1, 2, 3, 4, 5), null, 30), Sql010);

    [Fact]
    public void LockName_BuildsTheDispatcherResource()
    {
        Assert.Equal("Dispatcher", SqlDispatcherStore.LockName);
        Assert.Contains("N'DataLoader:' + @LoaderId", Sql003);
    }

    [Fact]
    public void ProcessStartedAt_IsSentAtFullPrecision()
    {
        var cmd = SqlDispatcherStore.BuildCompleteRequest(null, 1, RunRequestStatus.Started, null, 1, DateTimeOffset.Now);
        var p = cmd.Parameters["@ProcessStartedAt"];
        Assert.Equal(SqlDbType.DateTimeOffset, p.SqlDbType);
        Assert.Equal(7, p.Scale);
    }

    [Fact]
    public void RecordLaunch_SendsStartTimeAtFullPrecision_AndNullsWhenAbsent()
    {
        var cmd = SqlDispatcherStore.BuildRecordLaunch(null, 1, true, null, 1, DateTimeOffset.Now);
        var p = cmd.Parameters["@ProcessStartedAt"];
        Assert.Equal(SqlDbType.DateTimeOffset, p.SqlDbType);
        Assert.Equal(7, p.Scale);

        var failed = SqlDispatcherStore.BuildRecordLaunch(null, 1, false, "boom", null, null);
        Assert.Equal(false, failed.Parameters["@Succeeded"].Value);
        Assert.Equal(DBNull.Value, failed.Parameters["@ProcessId"].Value);
        Assert.Equal(DBNull.Value, failed.Parameters["@ProcessStartedAt"].Value);
    }

    [Fact]
    public void Detail_IsTruncatedToTheProcLimits()
    {
        var longText = new string('x', 5000);
        Assert.Equal(2000, ((string)SqlDispatcherStore.BuildRecordSlot(null, Slot with { Detail = longText }).Parameters["@Detail"].Value).Length);
        Assert.Equal(1000, ((string)SqlDispatcherStore.BuildCompleteRequest(null, 1, RunRequestStatus.Failed, longText, null, null).Parameters["@Detail"].Value).Length);
        Assert.Equal(1000, ((string)SqlDispatcherStore.BuildMarkKilled(null, 1, longText).Parameters["@Detail"].Value).Length);
        Assert.Equal(1000, ((string)SqlDispatcherStore.BuildRecordLaunch(null, 1, false, longText, null, null).Parameters["@Detail"].Value).Length);
        Assert.Equal(2000, ((string)SqlDispatcherStore.BuildCompletePass(null, 1, new PassTotals(0, 0, 0, 0, 0), longText, 30).Parameters["@ErrorText"].Value).Length);
    }

    [Theory]
    [InlineData("core.usp_DispatcherGetSchedules", "LoaderId,LoaderName,ScheduleSourceId,TaskName,CatchUpMinutes,ScheduleSourceChangedAt,LastDueAt,QueuedRequestId,LoaderScheduleCronId,CronExpression")]
    [InlineData("core.usp_DispatcherGetQueued", "RequestId,LoaderId,LoaderName,RunRequestTypeId,DueAt,RequestedAt,ScheduleSourceId,TaskName,IsEnabled")]
    [InlineData("core.usp_DispatcherGetLaunched", "RequestId,LoaderName,ProcessId,ProcessStartedAt,StartedAt")]
    public void ColumnsTheStoreReads_AreReturnedByTheProc(string proc, string columns)
    {
        var (_, body) = Proc(Sql010, proc);
        foreach (var c in columns.Split(','))
            Assert.Contains(c, body);
    }
}
