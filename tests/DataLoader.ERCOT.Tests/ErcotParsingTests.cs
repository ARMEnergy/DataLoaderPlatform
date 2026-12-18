using System.Text;
using System.Text.Json;
using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>§7.3 row building, the archive CSV headers (§13a item 4) and the correction shapes (§8.6).</summary>
public class ErcotParsingTests
{
    [Theory]
    [InlineData("01:00", "TwoDigit", 1)]
    [InlineData("24:00", "TwoDigit", 24)]
    [InlineData("1:00", "OneDigit", 1)]
    [InlineData("24:00", "OneDigit", 24)]
    [InlineData("11", "Integer", 11)]
    [InlineData("09", "PaddedInteger", 9)]    // NP4-742/745 archive CSV, first live repair 2026-12-18
    [InlineData("01", "PaddedInteger", 1)]
    [InlineData("24", "PaddedInteger", 24)]
    [InlineData("9", "PaddedInteger", 9)]     // an unpadded older file: the same integer
    public void HourEnding_TheThreeForms(string text, string format, int expected) =>
        Assert.Equal(expected, ErcotValues.ParseHourEnding(text, Enum.Parse<ErcotHourFormat>(format), "t"));

    [Theory]
    [InlineData("1:00", "TwoDigit")]
    [InlineData("01:00", "OneDigit")]
    [InlineData("1:00", "Integer")]
    [InlineData("25:00", "TwoDigit")]
    [InlineData("0", "Integer")]
    [InlineData("01:30", "TwoDigit")]
    [InlineData("09", "Integer")]             // the API's JSON integer is never padded
    [InlineData("09:00", "PaddedInteger")]
    [InlineData("010", "PaddedInteger")]
    [InlineData("00", "PaddedInteger")]
    [InlineData("25", "PaddedInteger")]
    public void HourEnding_TheWrongFormFails(string text, string format) =>
        Assert.Throws<ErcotParseException>(() => ErcotValues.ParseHourEnding(text, Enum.Parse<ErcotHourFormat>(format), "t"));

    [Fact]
    public void Prices_TwoDecimalsAtMost_LeadingSpacesTrimmed()
    {
        Assert.Equal(32.2m, ErcotValues.ParsePrice(" 32.2", "t"));
        Assert.Equal(-6.01m, ErcotValues.ParsePrice("       -6.01", "t"));
        Assert.Equal(36.34m, ErcotValues.ParsePrice("36.340", "t"));
        Assert.Throws<ErcotParseException>(() => ErcotValues.ParsePrice("36.345", "t"));
        Assert.Throws<ErcotParseException>(() => ErcotValues.ParsePrice("abc", "t"));
        Assert.Throws<ErcotParseException>(() => ErcotValues.ParsePrice("1E+30", "t"));
    }

    [Fact]
    public void MwValues_MoreThanSixDecimalsAreRounded_AndCounted()
    {
        Assert.Equal(11397.6973m, ErcotValues.ParseMw("11397.6973", "t", out var r1));
        Assert.False(r1);
        Assert.Equal(31337.876129m, ErcotValues.ParseMw("31337.876129150401", "t", out var r2));
        Assert.True(r2);
        Assert.Equal(0.000016m, ErcotValues.ParseMw("1.55E-05", "t", out _));
    }

    [Fact]
    public void Flags_NY_Only()
    {
        Assert.False(ErcotValues.ParseYesNo("N", "t"));
        Assert.True(ErcotValues.ParseYesNo("Y", "t"));
        Assert.Throws<ErcotParseException>(() => ErcotValues.ParseYesNo("false", "t"));
    }

    [Fact]
    public void Strings_OverLengthFailsAndNamesTheColumn()
    {
        var ex = Assert.Throws<ErcotParseException>(() => ErcotValues.Text(new string('x', 51), 50, "SettlementPoint", "t"));
        Assert.Contains("SettlementPoint", ex.Message);
    }

    private static ErcotCsvDocument Csv(string fixture, long docId = 1293329290, string posted = "2026-11-01T01:30:00.000", string friendly = "X_csv")
    {
        var lines = RepoPaths.Fixture("archive/" + fixture).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var doc = new ErcotArchiveDocument(docId, friendly, posted, ErcotValues.ParseArchivePostDatetime(posted, "t"));
        return new ErcotCsvDocument(doc, "x.csv", ErcotValues.SplitCsv(lines[0]), lines.Skip(1).Select(ErcotValues.SplitCsv).ToList());
    }

    [Theory]
    [InlineData("lf-weather-zone", "lfwz_np3565_head.csv")]
    [InlineData("lf-study-area", "lfsa_np3566_head.csv")]
    [InlineData("wpp", "wpp_np4742_head.csv")]
    [InlineData("solar", "solar_np4745_head.csv")]
    public void ArchiveCsvHeaders_TheRealFilesMatchTheDescriptorExactly(string report, string fixture)
    {
        var r = ErcotReports.Find(report)!;
        var csv = Csv(fixture);
        Assert.Equal(r.Forecast!.ArchiveHeaders.OrderBy(x => x, StringComparer.Ordinal), csv.Header.OrderBy(x => x, StringComparer.Ordinal));
        var posting = ErcotUnitReader.ParseForecastCsv(r, csv, false, "t");
        Assert.Equal(2, posting.Rows.Count);
        Assert.All(posting.Rows, row => Assert.Equal('A', row.Source));
        Assert.All(posting.Rows, row => Assert.Equal(1293329290L, row.ArchiveDocId));
    }

    [Fact]
    public void ArchiveCsvHeaders_Np4742IsUpperSnake_Np4745KeepsMixedCaseRegions()
    {
        var wpp = ErcotReports.Wpp.Forecast!.ArchiveHeaders;
        var solar = ErcotReports.Solar.Forecast!.ArchiveHeaders;
        Assert.Contains("GEN_PANHANDLE", wpp);
        Assert.Contains("SYSTEM_WIDE_GEN", wpp);
        Assert.Contains("SYSTEM_WIDE_HSL", wpp);
        Assert.Contains("GEN_CenterWest", solar);
        Assert.Contains("PVGRPP_CenterEast", solar);
        Assert.DoesNotContain("GEN_CENTERWEST", solar);
    }

    [Fact]
    public void ArchiveCsv_AslHeader_ParsesByName()
    {
        var csv = Csv("asl_np6346_head.csv", docId: 1292996185, posted: "2026-10-31T05:50:00.000");
        Assert.Equal(ErcotReports.Asl.ArchiveHeaders, csv.Header);
        var rows = ErcotUnitReader.ParseAslCsv(csv, ErcotReports.Asl, new DateTime(2026, 10, 30), "t");
        Assert.Equal(2, rows.Count);
        Assert.Equal(14578.27m, rows[0].Values[0]);
        Assert.Equal(48580.59m, rows[0].Values[4]);
        Assert.Equal('A', rows[0].Source);
    }

    [Fact]
    public void ArchiveCsv_AChangedHeaderFails()
    {
        var csv = Csv("wpp_np4742_head.csv");
        var changed = csv with { Header = csv.Header.Select(h => h == "GEN_NORTH" ? "GEN_NORTH_NEW" : h).ToList() };
        Assert.Throws<ErcotUnitException>(() => ErcotUnitReader.ParseForecastCsv(ErcotReports.Wpp, changed, false, "t"));
    }

    [Fact]
    public void Lfsa_ARowWithDstFlagIsRefusedBeforeStaging()
    {
        var ex = Assert.Throws<ErcotUnitException>(() => ErcotUnitReader.BuildForecastRow(ErcotReports.LfStudyArea,
            new DateTime(2026, 10, 31, 12, 30, 0), false, 'D', null, new DateTime(2026, 11, 1), "2:00", ErcotHourFormat.OneDigit, true,
            "E", null, new[] { "1.0" }, "t"));
        Assert.Contains("25th hour", ex.Message);

        // LFWZ publishes it.
        ErcotUnitReader.BuildForecastRow(ErcotReports.LfWeatherZone, new DateTime(2026, 10, 31, 12, 30, 0), false, 'D', null,
            new DateTime(2026, 11, 1), "2:00", ErcotHourFormat.OneDigit, true, "E", true, Enumerable.Repeat("1.0", 9).ToArray(), "t");
    }

    [Fact]
    public void ForecastRows_WppNullFutureGenStaysNull_LfNullFails()
    {
        var values = Enumerable.Repeat<string?>("1", ErcotReports.Wpp.Forecast!.Values.Count).ToArray();
        values[0] = null;
        var row = ErcotUnitReader.BuildForecastRow(ErcotReports.Wpp, new DateTime(2026, 12, 15, 10, 55, 12), false, 'D', null,
            new DateTime(2026, 12, 22), "1", ErcotHourFormat.Integer, false, null, null, values, "t");
        Assert.Null(row.Values[0]);

        var lf = Enumerable.Repeat<string?>("1", 9).ToArray();
        lf[3] = null;
        Assert.Throws<ErcotUnitException>(() => ErcotUnitReader.BuildForecastRow(ErcotReports.LfWeatherZone, new DateTime(2026, 12, 15, 10, 30, 0),
            false, 'D', null, new DateTime(2026, 12, 22), "1:00", ErcotHourFormat.OneDigit, false, "E", false, lf, "t"));
    }

    [Theory]
    [InlineData("wpp", "COPHSLPanhandle")]
    [InlineData("wpp", "STWPFSystemWide")]
    [InlineData("solar", "PVGRPPFarEast")]
    public void WppSolar_OnlyGenAndHslMayBeNull_AnyOtherNullFails(string report, string column)
    {
        var r = ErcotReports.Find(report)!;
        var values = Enumerable.Repeat<string?>("1", r.Forecast!.Values.Count).ToArray();
        values[r.Forecast.Values.ToList().FindIndex(v => v.Column == column)] = null;
        var ex = Assert.Throws<ErcotUnitException>(() => ErcotUnitReader.BuildForecastRow(r, new DateTime(2026, 12, 15, 10, 55, 12), false, 'D', null,
            new DateTime(2026, 12, 22), "1", ErcotHourFormat.Integer, false, null, null, values, "t"));
        Assert.Contains(column, ex.Message);
        Assert.Equal(new[] { "GenSystemWide", "GenPanhandle", "GenCoastal", "GenSouth", "GenWest", "GenNorth", "HSLSystemWide" },
            ErcotReports.Wpp.Forecast!.Values.Where(v => v.Nullable).Select(v => v.Column));
    }

    [Fact]
    public void Asl_ANullValueFails_FromTheApiAndFromTheArchive()
    {
        var csv = Csv("asl_np6346_head.csv", docId: 1292996185, posted: "2026-10-31T05:50:00.000");
        var blank = csv with { Rows = csv.Rows.Select((r, i) => i == 0 ? r.Select((c, j) => j == 2 ? string.Empty : c).ToArray() : r).ToList() };
        Assert.Contains("NORTH is empty", Assert.Throws<ErcotUnitException>(() =>
            ErcotUnitReader.ParseAslCsv(blank, ErcotReports.Asl, new DateTime(2026, 10, 30), "t")).Message);
    }

    [Fact]
    public void AJsonBooleanWhereANumberIsExpectedFails_NeverASilentNull()
    {
        var json = Envelope.Build(Envelope.Fields(ErcotReports.DamSpp), new[] { new object?[] { "2026-12-18", "01:00", "X", true, false } },
            new Dictionary<string, string>());
        var env = ErcotEnvelope.Open(Encoding.UTF8.GetBytes(json));
        var batch = new List<ErcotCell[]>();
        env.ReadRows(1, batch);
        Assert.Throws<ErcotParseException>(() => ErcotRowMap.Text(batch[0], 3));
        Assert.Null(ErcotRowMap.Text(new[] { new ErcotCell(System.Text.Json.JsonTokenType.Null, null) }, 0));
    }

    [Fact]
    public void MwRounding_IsCountedPerUnit()
    {
        var stats = new ErcotRowStats();
        var values = Enumerable.Repeat<string?>("1.1234567", 9).ToArray();
        ErcotUnitReader.BuildForecastRow(ErcotReports.LfWeatherZone, new DateTime(2026, 12, 15, 10, 30, 0), false, 'D', null,
            new DateTime(2026, 12, 22), "1:00", ErcotHourFormat.OneDigit, false, "E", true, values, "t", stats);
        Assert.Equal(9, stats.Rounded);
    }

    [Fact]
    public void ForecastRow_ToTvp_MatchesTheTypeWidth_AndPostedAtFollowsTheFlag()
    {
        var spec = ErcotReports.LfStudyArea;
        var cdt = new ForecastRow(new DateTime(2026, 11, 1, 1, 30, 0), false, new DateTime(2026, 11, 1), 1, false, "E", new decimal?[] { 1.5m }, null, 'A', 1);
        var cst = cdt with { PostedRepeatFlag = true, ArchiveDocId = 2 };
        var a = cdt.ToTvp(spec);
        var b = cst.ToTvp(spec);
        Assert.Equal(ErcotTables.LoadForecastStudyAreaColumns.Count, a.Length);
        Assert.Equal(TimeSpan.FromHours(-5), ((DateTimeOffset)a[6]!).Offset);
        Assert.Equal(TimeSpan.FromHours(-6), ((DateTimeOffset)b[6]!).Offset);
        Assert.Equal(ErcotTables.WindPowerForecastColumns.Count,
            new ForecastRow(new DateTime(2026, 12, 15, 10, 55, 12), false, new DateTime(2026, 12, 22), 1, false, null,
                new decimal?[ErcotTables.WindValueColumns.Count], null, 'D', null).ToTvp(ErcotReports.Wpp).Length);
    }

    private static (ErcotRowMap Map, ErcotCell[] Row) FirstRow(string json)
    {
        var env = ErcotEnvelope.Open(Encoding.UTF8.GetBytes(json));
        var batch = new List<ErcotCell[]>();
        env.ReadRows(1, batch);
        return (new ErcotRowMap(env.Fields), batch[0]);
    }

    [Fact]
    public void Corrections_DamSpp_StagesInterval0AndEmptyType()
    {
        var (map, row) = FirstRow(RepoPaths.Fixture("api/damcorr_hou.json"));
        var tvp = ErcotUnitReader.BuildCorrectionRow(ErcotCorrectionEndpoints.DamSpp, map, row, "t", out _);
        Assert.Equal(ErcotTables.PriceCorrectionColumns.Count, tvp.Length);
        Assert.Equal("dam_price_corrections_spp", tvp[0]);
        Assert.Equal((byte)0, tvp[3]);
        Assert.Equal("HB_HOUSTON", tvp[5]);
        Assert.Equal(string.Empty, tvp[6]);
        Assert.Equal(new DateTime(2026, 11, 18, 10, 0, 0), tvp[7]);
        Assert.Equal(45.95m, tvp[8]);
        Assert.Equal(45.96m, tvp[9]);
        Assert.Equal(TimeSpan.FromHours(-6), ((DateTimeOffset)tvp[10]!).Offset);
    }

    [Fact]
    public void Corrections_RtmSpp_StagesIntervalAndType()
    {
        var (map, row) = FirstRow(RepoPaths.Fixture("api/rtmcorr_hou.json"));
        var tvp = ErcotUnitReader.BuildCorrectionRow(ErcotCorrectionEndpoints.RtmSpp, map, row, "t", out _);
        Assert.Equal("rtm_price_corrections_spp", tvp[0]);
        Assert.Equal((byte)10, tvp[2]);
        Assert.Equal((byte)1, tvp[3]);
        Assert.Equal("HU", tvp[6]);
        Assert.Equal(TimeSpan.FromHours(-5), ((DateTimeOffset)tvp[10]!).Offset);
    }

    [Fact]
    public void Corrections_RtmSplmp_IsSedKeyedInItsOwnTable()
    {
        var e = ErcotCorrectionEndpoints.RtmSplmp;
        Assert.Same(ErcotTables.ScedPriceCorrection, e.Table);
        Assert.Same(ErcotTables.PriceCorrection, ErcotCorrectionEndpoints.DamEblmp.Table);
        var json = Envelope.Build(Envelope.Fields(e), new[]
        {
            new object?[] { "2026-01-10T15:25:16", "7RNCHSLR_ALL", -10.07, -10.17, "2026-07-16T16:00:00", false }
        }, new Dictionary<string, string>());
        var (map, row) = FirstRow(json);
        var tvp = ErcotUnitReader.BuildCorrectionRow(e, map, row, "t", out var key);
        Assert.Equal(ErcotTables.ScedPriceCorrectionColumns.Count, tvp.Length);
        Assert.Equal(new DateTime(2026, 1, 10, 15, 25, 16), tvp[0]);
        Assert.Equal(false, tvp[1]);
        Assert.Equal(-10.17m, tvp[5]);
        Assert.Contains("2026-07-16T16:00:00", key);
    }

    [Fact]
    public void Corrections_ACorrectionStampedInTheRepeatedHourHasNoInstant()
    {
        var e = ErcotCorrectionEndpoints.DamSpp;
        var json = Envelope.Build(Envelope.Fields(e), new[]
        {
            new object?[] { "2026-10-30", 1, "HB_HOUSTON", 1.0, 2.0, "2026-11-01T01:30:00", false }
        }, new Dictionary<string, string>());
        var (map, row) = FirstRow(json);
        Assert.Null(ErcotUnitReader.BuildCorrectionRow(e, map, row, "t", out _)[10]);
    }

    [Fact]
    public void CorrectionEndpointNames_EqualTheSqlValidatorsList()
    {
        var sql = File.ReadAllText(RepoPaths.ProceduresScript);
        Assert.Contains("@CorrectionsEndpoints   NVARCHAR(400) = N'dam_price_corrections_spp,dam_price_corrections_eblmp,rtm_price_corrections_spp,rtm_price_corrections_splmp'", sql);
        Assert.Equal(new[] { "dam_price_corrections_spp", "dam_price_corrections_eblmp", "rtm_price_corrections_spp", "rtm_price_corrections_splmp" },
            ErcotCorrectionEndpoints.All.Select(e => e.Name));
    }

    [Fact]
    public void DocsJson_ShapeMatchesUspRecordArchiveDocuments()
    {
        // usp_RecordArchiveDocuments reads $.emil, $.docId, $.friendlyName, $.postDatetime, $.isRepeatPosting, $.usedFor, $.rows.
        var sql = File.ReadAllText(RepoPaths.ProceduresScript);
        foreach (var path in new[] { "$.emil", "$.docId", "$.friendlyName", "$.postDatetime", "$.isRepeatPosting", "$.usedFor", "$.rows" })
            Assert.Contains($"'{path}'", sql);

        var method = typeof(ErcotUnitReader).GetMethod("DocsJson", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var doc = new ErcotArchiveDocument(1293329290, "LFMODSTUDYAREA3566_xhr_csv", "2026-11-01T01:30:00.000", new DateTime(2026, 11, 1, 1, 30, 0));
        var json = (string)method.Invoke(null, new object[] { new[] { (ErcotReports.LfStudyArea, doc, "fallback", 768) } })!;
        using var parsed = JsonDocument.Parse(json);
        var o = parsed.RootElement[0];
        Assert.Equal("NP3-566-CD", o.GetProperty("emil").GetString());
        Assert.Equal(1293329290, o.GetProperty("docId").GetInt64());
        Assert.True(o.GetProperty("isRepeatPosting").GetBoolean());
        Assert.Equal("fallback", o.GetProperty("usedFor").GetString());
        Assert.Equal("2026-11-01T01:30:00.000", o.GetProperty("postDatetime").GetString());
        Assert.Equal(768, o.GetProperty("rows").GetInt32());
    }
}
