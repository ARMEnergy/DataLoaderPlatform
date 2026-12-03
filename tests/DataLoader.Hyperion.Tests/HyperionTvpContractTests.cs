using Xunit;

namespace DataLoader.Hyperion.Tests;

/// <summary>
/// The TVP contract: NAME + ORDER + TYPE of every registry column against the REAL
/// sql/Hyperion/002, the table shapes in 001, and one merge proc per table in 003. The registry
/// and the SQL come from one generator; these tests catch a hand-edit of either side.
/// </summary>
public class HyperionTvpContractTests
{
    private static readonly string Tvps = File.ReadAllText(RepoPaths.TvpScript);
    private static readonly string Tables = File.ReadAllText(RepoPaths.TablesScript);
    private static readonly string Procs = File.ReadAllText(RepoPaths.ProceduresScript);

    public static IEnumerable<object[]> AllTables() => HyperionColumns.All.Select(t => new object[] { t.Table });

    private static HyperionTable Table(string name) => HyperionColumns.All.Single(t => t.Table == name);

    [Theory]
    [MemberData(nameof(AllTables))]
    public void TvpColumnsMatchTheRegistryByNameOrderTypeAndNullability(string name)
    {
        var table = Table(name);
        var tvp = SqlText.ParseType(Tvps, $"{name}_Type");
        Assert.NotNull(tvp);

        Assert.Equal(table.Columns.Select(c => c.SqlName), tvp!.Columns.Select(c => c.Name));
        Assert.Equal(table.Columns.Select(c => c.SqlTypeText), tvp.Columns.Select(c => c.SqlType));
        Assert.Equal(table.Columns.Select(c => c.IsKey), tvp.Columns.Select(c => c.NotNull));
    }

    [Theory]
    [MemberData(nameof(AllTables))]
    public void TheTvpIsTheArmRowExactly(string name)
    {
        var tvp = SqlText.ParseType(Tvps, $"{name}_Type")!;
        var arm = SqlText.ParseTable(Tables, name)!;
        var armRow = arm.Columns.Where(c => c.Name is not ("Id" or "RecordDate" or "ModifiedAtUtc")).ToList();
        Assert.Equal(armRow, tvp.Columns);
        Assert.Equal(arm.PrimaryKey, tvp.PrimaryKey);
    }

    [Theory]
    [MemberData(nameof(AllTables))]
    public void TvpPrimaryKeyIsTheRegistryKey(string name)
    {
        var table = Table(name);
        var tvp = SqlText.ParseType(Tvps, $"{name}_Type")!;
        Assert.Equal(
            table.Columns.Where(c => c.IsKey).Select(c => c.SqlName).OrderBy(f => f, StringComparer.Ordinal),
            tvp.PrimaryKey.OrderBy(f => f, StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(AllTables))]
    public void ArmTableHasIdModifiedAtUtcAndANotNullClusteredKey(string name)
    {
        var body = SqlText.ParseTable(Tables, name);
        Assert.NotNull(body);

        Assert.Equal("Id", body!.Columns[0].Name);
        Assert.Equal("ModifiedAtUtc", body.Columns[^1].Name);
        Assert.NotEmpty(body.PrimaryKey);
        Assert.DoesNotContain("Id", body.PrimaryKey);

        // Owner decision 2026-12-02: key columns NOT NULL, everything else nullable, so a
        // vendor NULL can never fail or drop a row.
        foreach (var c in body.Columns.Where(c => c.Name is not ("Id" or "ModifiedAtUtc")))
            Assert.True(body.PrimaryKey.Contains(c.Name) == c.NotNull,
                $"arm.{name}.{c.Name}: NOT NULL must equal 'is a key column'.");

        // The TVP key and the table key have the same number of columns (one vendor field each).
        Assert.Equal(Table(name).Columns.Count(c => c.IsKey), body.PrimaryKey.Count);
    }

    [Fact]
    public void EveryTableHasExactlyOneMergeProcAndNothingElse()
    {
        Assert.Equal(
            HyperionColumns.All.Select(t => $"usp_Merge_{t.Table}").OrderBy(n => n),
            SqlText.AlteredProcedures(Procs).OrderBy(n => n));
    }

    [Fact]
    public void TheShortTermForecastKeyLeadsWithTheVintageSoTheVintageCountIsASeek()
    {
        var body = SqlText.ParseTable(Tables, "ShortTermForecast")!;
        Assert.Equal(new[] { "Forecast_Run_Date", "date", "api" }, body.PrimaryKey);
        Assert.Equal(new[] { "date", "County", "Operator", "Region", "State", "SubRegion" },
            SqlText.ParseTable(Tables, "DucsByOperator")!.PrimaryKey);
    }

    [Fact]
    public void DimensionsAreStoredAsNamesUnderTheViewsColumnNames()
    {
        var fc = HyperionColumns.FracCrews.Columns.ToDictionary(c => c.Field, c => c.SqlName);
        Assert.Equal("ServiceCompany", fc["service_company"]);
        Assert.Equal("Class", fc["frac_class"]);
        Assert.Equal("County", HyperionColumns.ShortTermForecast.Columns.Single(c => c.Field == "county_name").SqlName);
        Assert.DoesNotContain(HyperionColumns.All.SelectMany(t => t.Columns),
            c => c.SqlName.EndsWith("Id", StringComparison.Ordinal) && c.SqlName != "Wellpad_Id");
    }

    [Fact]
    public void TheBigTablesArePageCompressed()
    {
        foreach (var name in new[] { "ProductionByWell", "ShortTermForecast", "DucsByOperator" })
            Assert.Matches(new System.Text.RegularExpressions.Regex(
                $@"CONSTRAINT \[PK_arm_{name}\] PRIMARY KEY CLUSTERED \([^)]*\) WITH \(DATA_COMPRESSION = PAGE\)"), Tables);
    }

    [Fact]
    public void DucsByOperatorStoresANullOperatorAsTheLegacyNaMember()
    {
        var op = HyperionColumns.DucsByOperator.Columns.Single(c => c.Field == "operator_name");
        Assert.True(op.IsKey);
        Assert.Equal("N/A", op.NullAs);
        Assert.All(HyperionColumns.All.SelectMany(t => t.Columns).Where(c => c != op), c => Assert.Null(c.NullAs));
    }

    [Fact]
    public void DescriptorsCoverTheRegistryExactlyOnce()
    {
        HyperionDescriptors.Validate();
        Assert.Equal(HyperionColumns.All.Count, HyperionDescriptors.All.Count);
        Assert.Equal(10, HyperionDescriptors.All.Count);
    }

    [Fact]
    public void SinkBuildsADataTableInRegistryOrder()
    {
        var table = HyperionColumns.DailyFrackedFeet;
        var sink = new ExposedSink(table);
        var row = new HyperionRow(new object[] { new DateTime(2026, 11, 20), 12.5, "Permian", "Delaware" });

        var dt = sink.Build(new[] { row });

        Assert.Equal(new[] { "date", "Fracked_Feet", "Region", "SubRegion" },
            dt.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName));
        Assert.Equal(150, dt.Columns["Region"]!.MaxLength);
        Assert.Equal("arm.DailyFrackedFeet_Type", table.TvpType);
        Assert.Equal("arm.usp_Merge_DailyFrackedFeet", table.MergeProc);
    }

    private sealed class ExposedSink : HyperionTableSink
    {
        public ExposedSink(HyperionTable table)
            : base(table, "Server=unused", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { }

        public System.Data.DataTable Build(IReadOnlyList<HyperionRow> rows) => BuildTable(rows);
    }
}
