using System.Text.RegularExpressions;
using Cronos;
using DataLoader.Core.Dispatcher;
using DataLoader.Misc.Vaisala;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>
/// Text-level checks of <c>sql/Core/hotfixes/2026-12-23_AddVaisala.sql</c> (design §10, §12), in the style of
/// <see cref="SqlContractTests"/>. The script is a production write the owner runs by hand, so what it may
/// and may not do is pinned here: the USE header, exactly the two loader names with their crons, the
/// schedule registered DISABLED on the dispatcher, and nothing else (no AdditionalProcesses, no core.Param,
/// no UPDATE/DELETE). Checks on statements run against the comment-stripped text, because the header and
/// the commented ENABLE block mention the very things the executable part must not do.
/// </summary>
public sealed class CoreHotfixTests
{
    private static string Raw() =>
        File.ReadAllText(Path.Combine(RepoPaths.Root, "sql", "Core", "hotfixes", "2026-12-23_AddVaisala.sql")).TrimStart('﻿');

    /// <summary>The executable text: comments removed, whitespace collapsed.</summary>
    private static string Code() => Regex.Replace(TvpParser.StripComments(Raw()), @"\s+", " ");

    private static readonly (string Name, string Cron)[] Expected =
    {
        (VaisalaApis.ThreeTierId, "50 * * * *"),
        (VaisalaApis.XweatherId, "55 * * * *"),
    };

    /// <summary>The <c>(Name, Description, CronExpression)</c> tuples inserted into <c>@Loaders</c>.</summary>
    private static List<(string Name, string Description, string Cron)> Loaders()
    {
        var insert = Regex.Match(Code(),
            @"INSERT INTO @Loaders \( ?Name ?, ?Description ?, ?CronExpression ?\) VALUES (?<rows>.*?);", RegexOptions.IgnoreCase);
        Assert.True(insert.Success, "INSERT INTO @Loaders (Name, Description, CronExpression) VALUES ... not found");
        const string literal = @"'(?<{0}>(?:[^']|'')*)'";
        var tuple = new Regex(@"\( ?" + string.Format(literal, "name") + " ?, ?" + string.Format(literal, "desc") + " ?, ?" + string.Format(literal, "cron") + @" ?\)");
        return tuple.Matches(insert.Groups["rows"].Value)
            .Select(m => (m.Groups["name"].Value, m.Groups["desc"].Value.Replace("''", "'"), m.Groups["cron"].Value))
            .ToList();
    }

    [Fact]
    public void The_script_starts_with_USE_DataLoaderPlatform_then_GO()
    {
        // Raw text: nothing may precede the USE, not even the header comment.
        Assert.Matches(new Regex(@"^USE \[DataLoaderPlatform\];\r?\nGO\r?\n"), Raw());

        // Every executable USE names the same database (the ENABLE block's own USE is commented out).
        var uses = Regex.Matches(Code(), @"\bUSE\s+(?<db>\[?[A-Za-z0-9_]+\]?)\s*;", RegexOptions.IgnoreCase).Select(m => m.Groups["db"].Value).ToList();
        Assert.Equal(new[] { "[DataLoaderPlatform]" }, uses);
    }

    [Fact]
    public void It_registers_exactly_the_two_loader_names_with_their_hourly_crons()
    {
        var loaders = Loaders();
        Assert.Equal(Expected, loaders.Select(l => (l.Name, l.Cron)));

        // core.LoaderInfo.Description is VARCHAR(1500): ASCII only, and it must fit.
        Assert.All(loaders, l =>
        {
            Assert.InRange(l.Description.Length, 1, 1500);
            Assert.True(l.Description.All(c => c < 128), $"{l.Name}: Description is not ASCII");
        });

        // The read-back SELECT reports the same two names.
        Assert.Contains("WHERE li.Name IN ('Vaisala3Tier', 'VaisalaXweather')", Code());
    }

    [Theory]
    [InlineData("2026-12-23")]   // CST
    [InlineData("2026-07-15")]   // CDT
    public void Each_cron_fires_once_an_hour_at_its_minute_in_Central(string day)
    {
        var from = VaisalaTime.CentralMidnight(DateOnly.Parse(day)).UtcDateTime;
        foreach (var (name, cron) in Loaders().Select(l => (l.Name, l.Cron)))
        {
            var minute = int.Parse(cron.Split(' ')[0]);
            var slots = CronExpression.Parse(cron, CronFormat.Standard)
                .GetOccurrences(from, from.AddDays(1), CentralTime.Zone, fromInclusive: true, toInclusive: false)
                .Select(u => VaisalaTime.ToCentral(new DateTimeOffset(u, TimeSpan.Zero)))
                .ToList();
            Assert.Equal(24, slots.Count);
            Assert.All(slots, s => Assert.Equal((minute, 0), (s.Minute, s.Second)));
            Assert.Equal(Enumerable.Range(0, 24), slots.Select(s => s.Hour));
            Assert.True(name is VaisalaApis.ThreeTierId ? minute == 50 : minute == 55, $"{name}: {cron}");
        }
    }

    [Fact]
    public void The_schedule_is_inserted_DISABLED_on_the_dispatcher_with_no_task_name()
    {
        var code = Code();
        var inserts = Regex.Matches(code, @"INSERT INTO core\.LoaderSchedule\b", RegexOptions.IgnoreCase);
        Assert.Single(inserts);
        Assert.Matches(new Regex(
            @"INSERT INTO core\.LoaderSchedule \( ?LoaderId ?, ?ScheduleSourceId ?, ?TaskName ?, ?IsEnabled ?\) SELECT li\.Id ?, ?2 ?, ?NULL ?, ?0 FROM @Loaders",
            RegexOptions.IgnoreCase), code);

        // Nothing executable turns it on: the ENABLE step exists only as a comment.
        Assert.DoesNotMatch(new Regex(@"IsEnabled\s*=\s*1", RegexOptions.IgnoreCase), code);
        Assert.Matches(new Regex(@"(?m)^--\s+SET IsEnabled = 1\s*$"), Raw());
    }

    [Fact]
    public void It_inserts_only_the_registration_rows_and_never_updates_or_deletes()
    {
        var code = Code();

        var targets = Regex.Matches(code, @"\bINSERT\s+INTO\s+(?<t>[@\w\.\[\]]+)", RegexOptions.IgnoreCase)
            .Select(m => m.Groups["t"].Value.Replace("[", "").Replace("]", ""))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new[] { "@Loaders", "core.LoaderInfo", "core.LoaderSchedule", "core.LoaderScheduleCron" }.ToHashSet(StringComparer.OrdinalIgnoreCase), targets);

        // No core.AdditionalProcesses row (new feed: no Mako table, no Mako merge), no credential row.
        Assert.DoesNotContain("AdditionalProcesses", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("core.Param", code, StringComparison.OrdinalIgnoreCase);

        // Insert-only, so a re-run cannot undo a later ENABLE or remove history.
        Assert.DoesNotMatch(new Regex(@"\b(UPDATE|DELETE|MERGE|TRUNCATE|DROP|ALTER)\b", RegexOptions.IgnoreCase), code);
    }
}
