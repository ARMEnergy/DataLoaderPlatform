using System.Text.RegularExpressions;
using Xunit;

namespace DataLoader.Hyperion.Tests;

/// <summary>
/// Safety properties of the generated SQL. dbo in the SAME database holds ~84M live rows in
/// tables with identical names, and dims.* is shared with the legacy loader, so what each script
/// may touch is pinned here.
/// </summary>
public class HyperionSqlScriptTests
{
    public static IEnumerable<object[]> AllScripts() =>
        Directory.GetFiles(RepoPaths.SqlDirectory, "*.sql", SearchOption.AllDirectories)
                 .Select(p => new object[] { Path.GetRelativePath(RepoPaths.SqlDirectory, p) });

    private static string Code(string path) => SqlText.StripComments(File.ReadAllText(path));

    [Theory]
    [MemberData(nameof(AllScripts))]
    public void EveryScriptFirstSwitchesToTheHyperionDatabase(string relative)
    {
        var code = Code(Path.Combine(RepoPaths.SqlDirectory, relative));
        Assert.Matches(new Regex(@"^\s*USE\s+\[Hyperion\]\s*;\s*GO\b", RegexOptions.IgnoreCase), code);
    }

    [Fact]
    public void TheDropScriptDropsOnlyArmObjects()
    {
        var code = Code(RepoPaths.DropScript);
        var drops = Regex.Matches(code, @"\bDROP\s+(?<kind>\w+)\s+(?:IF\s+EXISTS\s+)?(?<name>\S+?)\s*;", RegexOptions.IgnoreCase);

        Assert.Equal(HyperionColumns.All.Count * 3, drops.Count);
        Assert.All(drops, m => Assert.StartsWith("[arm].", m.Groups["name"].Value));
        Assert.DoesNotMatch(new Regex(@"\b(dbo|dims|raw)\.", RegexOptions.IgnoreCase), code);
        Assert.DoesNotMatch(new Regex(@"\b(DELETE|TRUNCATE|UPDATE|INSERT|MERGE)\b", RegexOptions.IgnoreCase), code);
    }

    [Theory]
    [InlineData("001_CreateHyperionArmTables.sql")]
    [InlineData("002_CreateHyperionTvpTypes.sql")]
    [InlineData("003_CreateHyperionProcedures.sql")]
    public void DeployScriptsNeverWriteToDbo(string file)
    {
        var code = Code(Path.Combine(RepoPaths.SqlDirectory, file));
        Assert.DoesNotMatch(new Regex(@"\b(INSERT|UPDATE|DELETE|MERGE|TRUNCATE|DROP|ALTER\s+TABLE)\s+(INTO\s+)?(\[?dbo\]?|\[?raw\]?)\.",
            RegexOptions.IgnoreCase), code);
        Assert.DoesNotMatch(new Regex(@"\bDELETE\b|\bTRUNCATE\b", RegexOptions.IgnoreCase), code);
    }

    [Theory]
    [InlineData("001_CreateHyperionArmTables.sql")]
    [InlineData("002_CreateHyperionTvpTypes.sql")]
    [InlineData("003_CreateHyperionProcedures.sql")]
    [InlineData("cutover/02_RepointDboViewsToArm.sql")]
    public void ArmIsDenormalisedAndNeverTouchesDims(string file)
    {
        // Owner decision 2026-12-02: arm stores names; dims belongs to the legacy loader.
        var code = Code(Path.Combine(RepoPaths.SqlDirectory, file));
        Assert.DoesNotMatch(new Regex(@"\[?\bdims\]?\.", RegexOptions.IgnoreCase), code);
        Assert.DoesNotMatch(new Regex(@"\bJOIN\b", RegexOptions.IgnoreCase), code);
    }

    public static IEnumerable<object[]> Hotfixes() =>
        Directory.GetFiles(Path.Combine(RepoPaths.SqlDirectory, "hotfixes"), "*.sql")
                 .Select(p => new object[] { Path.GetFileName(p) });

    [Theory]
    [MemberData(nameof(Hotfixes))]
    public void HotfixesOnlyChangeArmObjects(string file)
    {
        var code = Code(Path.Combine(RepoPaths.SqlDirectory, "hotfixes", file));
        var targets = Regex.Matches(code,
            @"\b(?:ALTER\s+TABLE|DROP\s+(?:PROCEDURE|TYPE|TABLE|VIEW)(?:\s+IF\s+EXISTS)?|CREATE\s+(?:TABLE|TYPE|PROCEDURE|VIEW))\s+(?<t>\S+)",
            RegexOptions.IgnoreCase).Select(m => m.Groups["t"].Value).ToList();
        Assert.NotEmpty(targets);
        Assert.All(targets, t => Assert.StartsWith("[arm].", t));
        Assert.DoesNotMatch(new Regex(@"\b(INSERT|UPDATE|DELETE|MERGE|TRUNCATE)\b", RegexOptions.IgnoreCase), code);
        Assert.DoesNotMatch(new Regex(@"\b(dbo|dims|raw)\.", RegexOptions.IgnoreCase), code);
    }

    [Fact]
    public void TheWideningHotfixMatchesTheGeneratedTypes()
    {
        // The hotfix brings an already-deployed database to what 001/002 now create.
        Assert.Equal(HyperionSqlType.Varchar, HyperionColumns.Rigs.Columns.Single(c => c.SqlName == "Wellpad_Id").SqlType);
        Assert.Equal(HyperionSqlType.Varchar, HyperionColumns.Completions.Columns.Single(c => c.SqlName == "Wellpad_Id").SqlType);
        Assert.All(new[] { "Gas_Daily", "Oil_Daily", "Water_Daily" }, n =>
            Assert.Equal(HyperionSqlType.Float, HyperionColumns.ProductionByWell.Columns.Single(c => c.SqlName == n).SqlType));
        var tables = File.ReadAllText(RepoPaths.TablesScript);
        Assert.Matches(new Regex(@"\[Wellpad_Id\] VARCHAR\(50\) NOT NULL,\s+\[ModifiedAtUtc\][^\n]*\n\s+CONSTRAINT \[PK_arm_Rigs\]"), tables);
    }

    [Fact]
    public void TheHistoryCopyOnlyReadsDims()
    {
        var code = Code(RepoPaths.CopyScript);
        Assert.Matches(new Regex(@"LEFT JOIN dims\.\[County\]"), code);
        Assert.DoesNotMatch(new Regex(@"\b(INSERT|UPDATE|DELETE|MERGE)\s+(INTO\s+)?\[?dims\]?\.", RegexOptions.IgnoreCase), code);
        Assert.DoesNotMatch(new Regex(@"\b(INNER\s+)?(?<!LEFT\s)JOIN\s+dims\.", RegexOptions.IgnoreCase), code);
    }

    [Fact]
    public void RepointedViewsAreAPlainSelectFromArm()
    {
        var code = Code(RepoPaths.RepointScript);
        var views = Regex.Matches(code, @"CREATE\s+OR\s+ALTER\s+VIEW\s+\[dbo\]\.\[(?<v>v_\w+)\]", RegexOptions.IgnoreCase)
                         .Select(m => m.Groups["v"].Value).ToList();

        Assert.Equal(HyperionColumns.All.Select(t => $"v_{t.Table}").OrderBy(v => v), views.OrderBy(v => v));
        foreach (var t in HyperionColumns.All)
            Assert.Matches(new Regex($@"FROM\s+\[arm\]\.\[{t.Table}\]\s*;", RegexOptions.IgnoreCase), code);
        Assert.DoesNotMatch(new Regex(@"\bFROM\s+\[?dbo\]?\.", RegexOptions.IgnoreCase), code);
    }

    [Fact]
    public void RepointedViewsKeepTheLiveViewsColumnLists()
    {
        // The live definitions (cutover/99) alias each dims name to the column arm now stores.
        var repoint = Code(RepoPaths.RepointScript);
        var cols = Regex.Match(repoint, @"VIEW\s+\[dbo\]\.\[v_FracCrews\]\s+AS\s+SELECT\s+(?<c>[^\r\n]+)\s+FROM").Groups["c"].Value;
        Assert.Equal("[Id], [County], [date], [Class], [Lat], [Long], [Operator], [Region], [ServiceCompany], [State], [SubRegion], [Wellpad_Id]", cols);
    }

    [Fact]
    public void TheRevertScriptPointsEveryViewBackAtDbo()
    {
        var code = Code(RepoPaths.RevertScript);
        foreach (var t in HyperionColumns.All)
            Assert.Matches(new Regex($@"CREATE\s+OR\s+ALTER\s+VIEW\s+(\[?dbo\]?\.)?\[?v_{t.Table}\]?[\s\S]*?\bdbo\.{t.Table}\b",
                RegexOptions.IgnoreCase), code);
        Assert.DoesNotMatch(new Regex(@"\barm\.", RegexOptions.IgnoreCase), code);
    }

    [Fact]
    public void TheHistoryCopyOnlyInsertsIntoArmAndNeverPrintsASubquery()
    {
        var code = Code(RepoPaths.CopyScript);
        var inserts = Regex.Matches(code, @"\bINSERT\s+(?<t>\S+)", RegexOptions.IgnoreCase).Select(m => m.Groups["t"].Value).ToList();
        Assert.Equal(HyperionColumns.All.Count, inserts.Count);
        Assert.All(inserts, t => Assert.StartsWith("[arm].", t));
        Assert.DoesNotMatch(new Regex(@"\b(UPDATE|DELETE|MERGE|TRUNCATE)\b", RegexOptions.IgnoreCase), code);
        // The only DROPs are of its own #batch temp table.
        Assert.All(Regex.Matches(code, @"\bDROP\s+TABLE\s+(IF\s+EXISTS\s+)?(?<t>\S+?)\s*;", RegexOptions.IgnoreCase),
            m => Assert.Equal("#batch", m.Groups["t"].Value));
        Assert.DoesNotMatch(new Regex(@"\bDROP\s+(?!TABLE\b)\w+", RegexOptions.IgnoreCase), code);
        // Msg 1046 at COMPILE time kills the whole batch (the GridStatusIO cutover/01 lesson).
        Assert.DoesNotMatch(new Regex(@"PRINT[^;]*\(\s*SELECT\b", RegexOptions.IgnoreCase), code);
        // Only copies a key arm does not have yet: re-runnable, and DLP rows win.
        Assert.Equal(HyperionColumns.All.Count, Regex.Matches(code, @"AND NOT EXISTS \(SELECT 1 FROM \[arm\]\.").Count);
    }
}
