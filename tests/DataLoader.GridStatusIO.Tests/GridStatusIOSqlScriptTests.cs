using System.Text.RegularExpressions;
using Xunit;

namespace DataLoader.GridStatusIO.Tests;

/// <summary>
/// Guards on the SQL scripts themselves. 🔒 The GridStatusIO database's <c>dbo</c> schema holds
/// ~73M live rows in tables with IDENTICAL names to the arm ones, and these scripts are run by
/// hand in SSMS against a server holding every loader's database side by side.
/// </summary>
public class GridStatusIOSqlScriptTests
{
    public static TheoryData<string> AllScripts()
    {
        var data = new TheoryData<string>();
        foreach (var f in Directory.GetFiles(RepoPaths.SqlDirectory, "*.sql", SearchOption.AllDirectories)
                                   .OrderBy(x => x, StringComparer.Ordinal))
            data.Add(Path.GetRelativePath(RepoPaths.SqlDirectory, f));
        return data;
    }

    public static TheoryData<string> LoaderScripts() => new()
    {
        "001_CreateGridStatusIOArmTables.sql",
        "002_CreateGridStatusIOTvpTypes.sql",
        "003_CreateGridStatusIOProcedures.sql",
        "999_DropGridStatusIOObjects.sql"
    };

    // Anything that reads or writes a database object. CREATE DATABASE and sys.databases are
    // server-level and may legitimately precede the USE (001 creates the database first).
    private static readonly Regex ObjectStatement = new(
        @"\b(TABLE|TYPE|PROC|PROCEDURE|VIEW|SCHEMA|INDEX|FUNCTION|INSERT|UPDATE|DELETE|MERGE|TRUNCATE|EXEC|EXECUTE|OBJECT_ID|TYPE_ID|SCHEMA_ID)\b",
        RegexOptions.IgnoreCase);

    [Fact]
    public void TheSqlDirectoryHoldsTheExpectedScripts()
    {
        var files = Directory.GetFiles(RepoPaths.SqlDirectory, "*.sql", SearchOption.AllDirectories)
                             .Select(f => Path.GetRelativePath(RepoPaths.SqlDirectory, f)).ToList();
        foreach (var s in new[] { "001_CreateGridStatusIOArmTables.sql", "002_CreateGridStatusIOTvpTypes.sql",
                                  "003_CreateGridStatusIOProcedures.sql", "999_DropGridStatusIOObjects.sql" })
            Assert.Contains(s, files);
    }

    [Theory]
    [MemberData(nameof(AllScripts))]
    public void EveryScriptDeclaresUseGridStatusIOAndGoBeforeAnyObjectStatement(string relative)
    {
        var code = SqlText.StripComments(File.ReadAllText(Path.Combine(RepoPaths.SqlDirectory, relative)));

        var use = Regex.Match(code, @"^\s*USE\s+\[GridStatusIO\]\s*;?\s*\r?\n\s*GO\b",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        Assert.True(use.Success, $"{relative}: no `USE [GridStatusIO];` followed by `GO`.");

        // No other USE anywhere — a second one would re-point the rest of the script.
        Assert.Single(Regex.Matches(code, @"^\s*USE\s+", RegexOptions.IgnoreCase | RegexOptions.Multiline));

        var before = code[..use.Index];
        before = Regex.Replace(before, @"CREATE\s+DATABASE\s+\[GridStatusIO\]", " ", RegexOptions.IgnoreCase);
        before = Regex.Replace(before, @"\bsys\.databases\b", " ", RegexOptions.IgnoreCase);
        var hit = ObjectStatement.Match(before);
        Assert.False(hit.Success, $"{relative}: '{hit.Value}' appears before the USE.");
    }

    [Fact]
    public void EveryDropInTheDropScriptIsArmQualified()
    {
        var code = SqlText.StripComments(File.ReadAllText(RepoPaths.DropScript));
        var drops = Regex.Matches(code, @"\bDROP\s+(?<kind>\w+)\s+(?<target>[^\s;]+)", RegexOptions.IgnoreCase);

        Assert.NotEmpty(drops);
        foreach (Match d in drops)
        {
            var target = d.Groups["target"].Value;
            Assert.True(
                target.StartsWith("[arm].", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("arm.", StringComparison.OrdinalIgnoreCase),
                $"999: DROP {d.Groups["kind"].Value} {target} is not arm-qualified.");
        }

        // Every arm object the loader owns is dropped: 44 procs, 44 types, 44 tables.
        Assert.Equal(GridStatusIOColumns.All.Count * 3, drops.Count);
    }

    [Theory]
    [MemberData(nameof(LoaderScripts))]
    public void NoLoaderScriptTouchesADboObject(string relative)
    {
        var code = SqlText.StripComments(File.ReadAllText(Path.Combine(RepoPaths.SqlDirectory, relative)));
        var dbo = Regex.Match(code, @"\[?dbo\]?\s*\.\s*\[?\w+", RegexOptions.IgnoreCase);
        Assert.False(dbo.Success, $"{relative}: references '{dbo.Value}'. Only cutover scripts may touch dbo.");
    }

    [Theory]
    [MemberData(nameof(LoaderScripts))]
    public void EveryTwoPartObjectNameInALoaderScriptIsArmOrSys(string relative)
    {
        var code = SqlText.StripComments(File.ReadAllText(Path.Combine(RepoPaths.SqlDirectory, relative)));

        // Bracketed schema-qualified names, e.g. [arm].[pjm_load]. Aliases (t.[x], s.[x]) are not
        // bracketed on the left, so they are not matched.
        foreach (Match m in Regex.Matches(code, @"\[(?<schema>[^\]]+)\]\s*\.\s*\["))
            Assert.True(
                m.Groups["schema"].Value is "arm" or "sys",
                $"{relative}: object in schema [{m.Groups["schema"].Value}].");
    }
}
