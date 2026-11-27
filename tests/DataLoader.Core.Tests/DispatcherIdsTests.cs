using System.Text.RegularExpressions;
using DataLoader.Core.Dispatcher;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>The enums must match the ids seeded by sql/Core/010 exactly.</summary>
public sealed class DispatcherIdsTests
{
    private static readonly string Sql010 = File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sql", "Core", "010_CreateLoaderDispatcher.sql"));

    private static void AssertSeeded<TEnum>() where TEnum : struct, Enum
    {
        foreach (var value in Enum.GetValues<TEnum>())
        {
            var id = Convert.ToByte(value);
            Assert.Matches(new Regex(@"\(" + id + @",\s*'" + value + "'"), Sql010);
        }
    }

    /// <summary>Rows in the lookup's MERGE ... USING (VALUES ...) block: no seeded id may lack an enum member.</summary>
    private static void AssertSeededCount<TEnum>(string table) where TEnum : struct, Enum
    {
        var m = Regex.Match(Sql010, @"MERGE core\." + table + @"\b.*?USING \(VALUES(?<v>.*?)\)\s*AS s", RegexOptions.Singleline);
        Assert.True(m.Success, $"MERGE for {table} not found");
        Assert.Equal(Enum.GetValues<TEnum>().Length, Regex.Matches(m.Groups["v"].Value, @"\(\d+,\s*'").Count);
    }

    [Fact] public void RunRequestType_MatchesSql010() { AssertSeeded<RunRequestType>(); AssertSeededCount<RunRequestType>("RunRequestType"); }
    [Fact] public void RunRequestStatus_MatchesSql010() { AssertSeeded<RunRequestStatus>(); AssertSeededCount<RunRequestStatus>("RunRequestStatus"); }
    [Fact] public void ScheduleSource_MatchesSql010() { AssertSeeded<ScheduleSource>(); AssertSeededCount<ScheduleSource>("ScheduleSource"); }

    [Fact]
    public void CentralTime_ConvertsToTheCentralOffset()
    {
        var utc = new DateTimeOffset(2026, 7, 1, 17, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromHours(-5), CentralTime.ToCentral(utc).Offset);    // CDT
        var winter = new DateTimeOffset(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.FromHours(-6)), CentralTime.ToCentral(winter));
    }
}
