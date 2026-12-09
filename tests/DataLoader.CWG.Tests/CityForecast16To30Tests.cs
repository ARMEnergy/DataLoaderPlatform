using System.Data;
using System.Reflection;
using System.Text.RegularExpressions;
using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.CWG.Tests;

/// <summary>
/// CityForecast16To30 (<c>city16-30dfcst_{region}_{date}_{units}.csv</c>, added 2026-12-08).
/// It reuses CityForecast's parser, row factory and TVP builder and writes its own table,
/// so these tests pin three things: the real file parses (fractional HDD/CDD included), the
/// work units ask for the right file per geography, and the two TVPs that share one C#
/// builder cannot drift apart. Samples are the first 45 data rows of the live 2026-12-07 files.
/// </summary>
public class CityForecast16To30Tests
{
    private static readonly ShapeAParser Parser = new();
    private static readonly CwgEndpointDescriptor D = CwgDescriptors.CityForecast16To30;

    private static CwgWorkUnit Unit(string region, string units, string filename) => new()
    {
        EndpointId = D.EndpointId,
        Region = region,
        Units = units,
        RepresentativeDate = new DateOnly(2026, 12, 7),
        Filename = filename,
        KeyValue = "k"
    };

    private static List<CityForecastRow> Parse(string file, string region, string units)
    {
        var unit = Unit(region, units, file);
        return Parser.Parse(D, unit, SampleData.Read(file), NullLogger.Instance)
            .Select(r => CityForecastRow.From(r, unit))
            .Where(r => r is not null).Cast<CityForecastRow>().ToList();
    }

    // ---------------------------------------------------------------- descriptor

    [Fact]
    public void Descriptor_MirrorsCityForecast_ButTargetsItsOwnTable()
    {
        Assert.Equal("city16-30dfcst_{region}_{date}_{units}.csv", D.FilenameTemplate);
        Assert.Equal(CwgParseShape.A, D.ParseShape);
        Assert.True(D.Dated);
        Assert.Equal(CwgDateToken.Ymd, D.DateToken);
        Assert.Equal(0, D.DateOffsetDays);
        Assert.Equal(10, D.ExpectedColumns);
        Assert.Equal(CwgDescriptors.CityForecast.Regions, D.Regions);
        Assert.Equal(CwgDescriptors.CityForecast.RegionUnits, D.RegionUnits);
        Assert.True(D.RegionMergedTarget);

        Assert.Equal("arm.CityForecast16To30", D.TargetTable);
        Assert.Equal("arm.CityForecast16To30Tvp", D.TargetTvp);
        Assert.Equal("arm.usp_BulkMergeCityForecast16To30", D.TargetProc);
        Assert.Contains("CityForecast16To30", CwgDescriptors.AllIds);
    }

    // ---------------------------------------------------------------- parse (real files)

    [Fact]
    public void NorthAmerica_F_RealCsv_Parses_Days16To30_FractionalHdd()
    {
        var rows = Parse("city16-30dfcst_northamerica_20261207_F.csv", "northamerica", "F");

        Assert.Equal(45, rows.Count);                         // nothing dropped
        var first = rows[0];                                  // 12/7/26,12/22/26,KABR,18,39,28.5,5.9,26.3,36.5,0
        Assert.Equal(new DateOnly(2026, 12, 7), first.ProductionDate);
        Assert.Equal(new DateOnly(2026, 12, 22), first.Date); // day 16 = ProductionDate + 15
        Assert.Equal("KABR", first.Station);
        Assert.Equal(18m, first.ForecastMin);
        Assert.Equal(39m, first.ForecastMax);
        Assert.Equal(28.5m, first.ForecastAvg);
        Assert.Equal(5.9m, first.NormMin);
        Assert.Equal(26.3m, first.NormMax);
        Assert.Equal(36.5m, first.HDD);                       // FRACTIONAL here, unlike the 15-day file
        Assert.Equal(0m, first.CDD);

        // Every station covers exactly days +15 .. +29, so it never overlaps the 15-day file,
        // and the dates cross the year boundary (1/5/27) correctly.
        foreach (var g in rows.GroupBy(r => r.Station))
        {
            var offsets = g.Select(r => r.Date.DayNumber - r.ProductionDate.DayNumber).OrderBy(x => x).ToArray();
            Assert.Equal(Enumerable.Range(15, 15), offsets);
        }
        Assert.Contains(rows, r => r.Date == new DateOnly(2027, 1, 5));
    }

    [Fact]
    public void Europe_C_RealCsv_Parses_NegativeCelsius()
    {
        var rows = Parse("city16-30dfcst_europe_20261207_C.csv", "europe", "C");

        Assert.Equal(45, rows.Count);
        var first = rows[0];                                  // 12/7/26,12/22/26,BIAR,-5,3,-1.0,-4.9,2.7,19.0,0
        Assert.Equal("BIAR", first.Station);
        Assert.Equal(-5m, first.ForecastMin);
        Assert.Equal(-1.0m, first.ForecastAvg);
        Assert.Equal(-4.9m, first.NormMin);
        Assert.Equal(19.0m, first.HDD);
    }

    // ---------------------------------------------------------------- work units

    [Fact]
    public async Task WorkUnits_FetchNorthAmericaInF_EuropeInC_WithOwnKeys()
    {
        var settings = new CwgSettings
        {
            DaysBack = 1, SettledAfterDays = 7, HotZoneKeyStrategy = HotKeyStrategy.RunDate,
            Geographies = new[] { "northamerica", "europe" }
        };
        var context = new LoaderRunContext
        {
            RunId = Guid.NewGuid(),
            StartedAtUtc = new DateTime(2026, 12, 8, 16, 0, 0, DateTimeKind.Utc),   // Eastern 2026-12-08
            CancellationToken = CancellationToken.None
        };

        var units = await new CwgWorkUnitProvider(D, settings, NullLogger.Instance).GetWorkUnitsAsync(context);

        Assert.Equal(2, units.Count);
        var na = units.Single(u => u.Region == "northamerica");
        var eu = units.Single(u => u.Region == "europe");
        Assert.Equal("city16-30dfcst_northamerica_20261208_F.csv", na.Filename);
        Assert.Equal("city16-30dfcst_europe_20261208_C.csv", eu.Filename);
        Assert.Equal("F", na.Units);
        Assert.Equal("C", eu.Units);
        // Its own key namespace, so it never shares a resume key with the 15-day CityForecast.
        Assert.StartsWith("cwg:CityForecast16To30:northamerica:F:20261208", na.KeyValue);
    }

    // ---------------------------------------------------------------- sink / TVP contract

    [Fact]
    public void Sink_TargetsOwnProcAndTvp_WithCityForecastColumnContract()
    {
        var sink = new CityForecast16To30SqlSink(
            Options.Create(new CwgSettings { ConnectionString = "unused" }),
            NullLogger<CityForecast16To30SqlSink>.Instance);

        string Prop(string name) => (string)sink.GetType()
            .GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sink)!;
        Assert.Equal("arm.usp_BulkMergeCityForecast16To30", Prop("StoredProcedureName"));
        Assert.Equal("arm.CityForecast16To30Tvp", Prop("TableValuedParameterType"));

        var row = new CityForecastRow
        {
            ProductionDate = new DateOnly(2026, 12, 7), Date = new DateOnly(2026, 12, 22), Station = "KABR",
            ForecastMin = 18m, ForecastMax = 39m, ForecastAvg = 28.5m, NormMin = 5.9m, NormMax = 26.3m,
            HDD = 36.5m, CDD = 0m
        };
        var build = sink.GetType().GetMethod("BuildTable", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var t = (DataTable)build.Invoke(sink, new object[] { new List<CityForecastRow> { row, row } })!;

        Assert.Equal(new[]
        {
            "ProductionDate", "Date", "Station",
            "ForecastMin", "ForecastMax", "ForecastAvg", "NormMin", "NormMax", "HDD", "CDD"
        }, t.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        Assert.Equal(1, t.Rows.Count);                        // de-duped on the merge key
        Assert.Equal(36.5m, t.Rows[0]["HDD"]);
    }

    [Fact]
    public void SqlTvps_CityForecastAndCityForecast16To30_HaveIdenticalColumns()
    {
        // One C# builder (CityForecastSqlSink.Build) feeds BOTH TVPs, so a change to one type
        // without the other would break the second sink at run time. Compare the DDL in 002.
        var sql = File.ReadAllText(Path.Combine(RepoRoot(), "sql", "CWG", "002_CreateCwgTvpTypes.sql"));

        static string Body(string sql, string type)
        {
            var m = Regex.Match(sql, @"CREATE TYPE arm\." + type + @" AS TABLE\s*\((?<b>[^;]*?)\);",
                RegexOptions.Singleline);
            Assert.True(m.Success, $"arm.{type} not found in 002");
            return Regex.Replace(m.Groups["b"].Value, @"\s+", " ").Trim();
        }

        Assert.Equal(Body(sql, "CityForecastTvp"), Body(sql, "CityForecast16To30Tvp"));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DataLoaderPlatform.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root (DataLoaderPlatform.sln) not found.");
    }
}
