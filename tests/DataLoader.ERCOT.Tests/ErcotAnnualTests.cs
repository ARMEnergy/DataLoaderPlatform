using System.Globalization;
using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>
/// §5.6 the annual workbooks (sheet variants as one stream, trailer row, float noise, header, sparse cells and
/// shared strings) and their year completeness (§5.9), plus the MIS document list and download rules (§4.4).
/// </summary>
public class ErcotAnnualTests
{
    private static readonly string[] Points = { "HB_HOUSTON", "HB_NORTH", "LZ_HOUSTON" };

    private static object?[] RtmRow(DateTime d, int hour, int interval, bool flag, string point, string type, object price) =>
        new object?[] { d.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture), hour, interval, flag ? "Y" : "N", point, type, price };

    /// <summary>Every label of a day for each (point, type), RTM shape.</summary>
    private static IEnumerable<object?[]> RtmDay(DateTime d, IEnumerable<(string, string)> pointTypes, Func<int, int, bool, bool>? skip = null)
    {
        foreach (var l in ErcotTime.DayLabels(d, 3, true))
            for (var i = 1; i <= 4; i++)
                foreach (var (p, t) in pointTypes)
                    if (skip is null || !skip(l.HourEnding, i, l.Repeat))
                        yield return RtmRow(d, l.HourEnding, i, l.Repeat, p, t, 25.5m);
    }

    private static XlsxBuilder RtmSheet(XlsxBuilder b, string name) => b.Sheet(name).Row(ErcotAnnualReader.RtmHeader.Cast<object?>().ToArray());

    private static async Task<(AnnualParseResult Parsed, AnnualCompleteness Completeness, List<object?[]> Rows)> Read(
        byte[] xlsx, ErcotReport r, int year, IEnumerable<ErcotKnownVendorGap>? gaps = null)
    {
        var rows = new List<object?[]>();
        var completeness = new AnnualCompleteness(r, gaps ?? Array.Empty<ErcotKnownVendorGap>());
        var parsed = await ErcotAnnualReader.ReadAsync(new MemoryStream(xlsx), r, year, completeness,
            (row, _) => { rows.Add(row); return Task.CompletedTask; }, "t", CancellationToken.None);
        return (parsed, completeness, rows);
    }

    [Fact]
    public async Task Dec1Only_TheSingleSheetOf2010_SparseCellsAndSharedStrings()
    {
        var b = new XlsxBuilder().Sheet("Dec_1").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray());
        b.Row("12/01/2010", "01:00", "N", "HB_BUSAVG", new XlsxBuilder.RawNumber("34.700000000000003"));
        var (parsed, _, rows) = await Read(b.Build(), ErcotReports.DamHubZone, 2010);
        Assert.Single(rows);
        Assert.Equal(new object?[] { new DateTime(2010, 12, 1), (byte)1, false, "HB_BUSAVG", 34.70m }, rows[0]);
        Assert.Equal(1, parsed.FloatNoiseRounded);
        Assert.Equal(new[] { "Dec_1" }, parsed.Sheets);
    }

    [Fact]
    public async Task ARealThreeDecimalPriceFails()
    {
        var b = new XlsxBuilder().Sheet("Jan").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray());
        b.Row("01/01/2025", "01:00", "N", "HB_HOUSTON", new XlsxBuilder.RawNumber("34.705"));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => Read(b.Build(), ErcotReports.DamHubZone, 2025));
        Assert.Contains("not float noise", ex.Message);
    }

    [Fact]
    public async Task SplitMonthSheets_AreOneRowStream_EvenMidDayAndMidInterval()
    {
        // RTM 2013: Jan_1 / Jan_2 split a month at a row limit, mid-day and mid-interval (§13a item 12).
        var pts = Points.Select(p => (p, p.StartsWith("LZ", StringComparison.Ordinal) ? "LZ" : "HU")).ToList();
        var day = RtmDay(new DateTime(2013, 1, 1), pts).ToList();
        var b = RtmSheet(new XlsxBuilder(), "Jan_1");
        foreach (var row in day.Take(100)) b.Row(row);
        RtmSheet(b, "Jan_2");
        foreach (var row in day.Skip(100)) b.Row(row);
        var (parsed, completeness, rows) = await Read(b.Build(), ErcotReports.RtmHubZone, 2013);
        Assert.Equal(day.Count, rows.Count);
        Assert.Equal(new[] { "Jan_1", "Jan_2" }, parsed.Sheets);
        var check = completeness.Check(2013, new DateTime(2013, 1, 5), final: false);
        Assert.True(check.Complete, check.Reason);
    }

    [Theory]
    [InlineData("Jan")]
    [InlineData("Dec_1")]
    [InlineData("Oct_16")]
    public void SheetNames_TheVariantsMatch(string name) => Assert.Matches(ErcotAnnualReader.SheetName, name);

    [Theory]
    [InlineData("Sheet1")]
    [InlineData("January")]
    [InlineData("Jan-1")]
    public async Task AnyOtherSheetNameFails(string name)
    {
        var b = new XlsxBuilder().Sheet(name).Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray());
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => Read(b.Build(), ErcotReports.DamHubZone, 2025));
        Assert.Contains("not a month sheet", ex.Message);
    }

    [Fact]
    public async Task ARowFromAnotherMonthThanItsSheetFails()
    {
        var b = new XlsxBuilder().Sheet("Feb").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray());
        b.Row("01/31/2025", "01:00", "N", "HB_HOUSTON", 10m);
        await Assert.ThrowsAsync<ErcotUnitException>(() => Read(b.Build(), ErcotReports.DamHubZone, 2025));
    }

    [Fact]
    public async Task AHeaderThatDiffersFails()
    {
        var b = new XlsxBuilder().Sheet("Jan").Row("Delivery Date", "Hour Ending", "DST Flag", "Settlement Point", "Settlement Point Price");
        await Assert.ThrowsAsync<ErcotUnitException>(() => Read(b.Build(), ErcotReports.DamHubZone, 2025));
    }

    [Fact]
    public async Task TheStrayTrailerRowIsSkipped_AnyOtherMalformedRowFails()
    {
        // Cut from RTM 2013's Oct_16 sheet: an Excel serial date, 16 in D, a time fraction in F, nothing else.
        const string trailer = "<row r=\"{r}\" spans=\"1:6\" ><c r=\"A{r}\" s=\"6\"><v>41640</v></c><c r=\"D{r}\" s=\"7\"><v>16</v></c><c r=\"F{r}\" s=\"8\"><v>0.33356481</v></c></row>";
        var b = RtmSheet(new XlsxBuilder(), "Oct_16");
        b.Row(RtmRow(new DateTime(2013, 10, 31), 24, 4, false, "HB_HOUSTON", "HU", 24.33m));
        b.RawRow(trailer);
        var (parsed, _, rows) = await Read(b.Build(), ErcotReports.RtmHubZone, 2013);
        Assert.Single(rows);
        Assert.Equal(1, parsed.TrailerRowsSkipped);

        // The same serial date but WITH a point name is a malformed row, not a trailer.
        var bad = RtmSheet(new XlsxBuilder(), "Oct_16");
        bad.Row(41640, 24, 4, "N", "HB_HOUSTON", "HU", 24.33m);
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => Read(bad.Build(), ErcotReports.RtmHubZone, 2013));
        Assert.Contains("not MM/dd/yyyy text", ex.Message);
    }

    [Fact]
    public async Task ARowOutsideTheYearFails()
    {
        var b = new XlsxBuilder().Sheet("Jan").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray());
        b.Row("01/01/2024", "01:00", "N", "HB_HOUSTON", 10m);
        await Assert.ThrowsAsync<ErcotUnitException>(() => Read(b.Build(), ErcotReports.DamHubZone, 2025));
    }

    [Fact]
    public async Task PointSetGrowingMidYearPasses_AShrinkingOneFails()
    {
        // LZEW from 2012-02-24 (§13a item 12): the set may only GROW.
        var before = new[] { ("LZ_HOUSTON", "LZ") };
        var after = new[] { ("LZ_HOUSTON", "LZ"), ("LZ_HOUSTON", "LZEW") };
        var b = RtmSheet(new XlsxBuilder(), "Feb");
        foreach (var row in RtmDay(new DateTime(2012, 2, 23), before)) b.Row(row);
        foreach (var row in RtmDay(new DateTime(2012, 2, 24), after)) b.Row(row);
        var (_, c, _) = await Read(b.Build(), ErcotReports.RtmHubZone, 2012);
        Assert.True(c.Check(2012, new DateTime(2012, 2, 26), false).Complete);

        var shrink = RtmSheet(new XlsxBuilder(), "Feb");
        foreach (var row in RtmDay(new DateTime(2012, 2, 23), after)) shrink.Row(row);
        foreach (var row in RtmDay(new DateTime(2012, 2, 24), before)) shrink.Row(row);
        var (_, c2, _) = await Read(shrink.Build(), ErcotReports.RtmHubZone, 2012);
        Assert.Contains("disappeared", c2.Check(2012, new DateTime(2012, 2, 26), false).Reason);
    }

    [Fact]
    public async Task TheListedRtmVendorGap_2013_11_03_He2Int1N_PassesWithAWarning()
    {
        var d = new DateTime(2013, 11, 3);
        var pts = new[] { ("HB_HOUSTON", "HU"), ("LZ_HOUSTON", "LZ") };
        var b = RtmSheet(new XlsxBuilder(), "Nov");
        foreach (var row in RtmDay(d, pts, (h, i, y) => h == 2 && i == 1 && !y)) b.Row(row);

        var (_, unlisted, _) = await Read(b.Build(), ErcotReports.RtmHubZone, 2013);
        Assert.False(unlisted.Check(2013, new DateTime(2013, 11, 5), false).Complete);

        var gap = new ErcotKnownVendorGap { Report = "rtm-hubzone", Date = d, Hour = 2, Interval = 1, RepeatedHourFlag = false, Reason = "absent at the source" };
        var (_, listed, _) = await Read(b.Build(), ErcotReports.RtmHubZone, 2013, new[] { gap });
        var check = listed.Check(2013, new DateTime(2013, 11, 5), false);
        Assert.True(check.Complete, check.Reason);
        Assert.Single(listed.Warnings);
    }

    [Fact]
    public async Task AListedGap_MustBeExactlyThatLabelAbsentForEveryPoint()
    {
        var d = new DateTime(2013, 11, 3);
        var pts = new[] { ("HB_HOUSTON", "HU"), ("LZ_HOUSTON", "LZ") };
        var gap = new ErcotKnownVendorGap { Report = "rtm-hubzone", Date = d, Hour = 2, Interval = 1, RepeatedHourFlag = false, Reason = "absent at the source" };

        // Present for one point: the listed label is NOT absent for all point/types.
        var partial = RtmSheet(new XlsxBuilder(), "Nov");
        foreach (var row in RtmDay(d, pts, (h, i, y) => h == 2 && i == 1 && !y))
            partial.Row(row);
        partial.Row(RtmRow(d, 2, 1, false, "HB_HOUSTON", "HU", 25.5m));
        var (_, c1, _) = await Read(partial.Build(), ErcotReports.RtmHubZone, 2013, new[] { gap });
        Assert.Contains("is present for", c1.Check(2013, new DateTime(2013, 11, 5), false).Reason);

        // A DIFFERENT label missing (HE 2 int 2) with the same count: the listed gap does not describe it.
        var other = RtmSheet(new XlsxBuilder(), "Nov");
        foreach (var row in RtmDay(d, pts, (h, i, y) => h == 2 && i == 2 && !y)) other.Row(row);
        var (_, c2, _) = await Read(other.Build(), ErcotReports.RtmHubZone, 2013, new[] { gap });
        Assert.False(c2.Check(2013, new DateTime(2013, 11, 5), false).Complete);

        // The exact gap: passes, and the warning says what it checked.
        var exact = RtmSheet(new XlsxBuilder(), "Nov");
        foreach (var row in RtmDay(d, pts, (h, i, y) => h == 2 && i == 1 && !y)) exact.Row(row);
        var (_, c3, _) = await Read(exact.Build(), ErcotReports.RtmHubZone, 2013, new[] { gap });
        Assert.True(c3.Check(2013, new DateTime(2013, 11, 5), false).Complete);
        Assert.Contains("HE 2 int 1 N is absent for all 2 point/types", Assert.Single(c3.Warnings));
    }

    [Fact]
    public async Task AnAppendedColumnFails_InTheHeaderOrAnyDataRow()
    {
        var header = new XlsxBuilder().Sheet("Jan").Row(ErcotAnnualReader.DamHeader.Cast<object?>().Append("New Column").ToArray());
        Assert.Contains("beyond the expected 5 columns", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            Read(header.Build(), ErcotReports.DamHubZone, 2025))).Message);

        var data = new XlsxBuilder().Sheet("Jan").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray());
        data.Row("01/01/2025", "01:00", "N", "HB_HOUSTON", 10m, "extra");
        Assert.Contains("beyond the expected 5 columns", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            Read(data.Build(), ErcotReports.DamHubZone, 2025))).Message);
    }

    [Fact]
    public async Task AMonthSheetWithNoHeaderRowFails()
    {
        var b = new XlsxBuilder().Sheet("Jan").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray()).Sheet("Feb");
        Assert.Contains("no header row", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            Read(b.Build(), ErcotReports.DamHubZone, 2025))).Message);
    }

    [Fact]
    public async Task AFinalMustEndDec31_ACurrentYearFileWithinEightDays()
    {
        var b = new XlsxBuilder().Sheet("Dec").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray());
        foreach (var l in ErcotTime.DayLabels(new DateTime(2025, 12, 30), 3, true))
            b.Row("12/30/2025", $"{l.HourEnding:00}:00", "N", "HB_HOUSTON", 30m);
        var (_, c, _) = await Read(b.Build(), ErcotReports.DamHubZone, 2025);
        Assert.False(c.Check(2025, new DateTime(2026, 1, 1, 8, 44, 9), final: true).Complete);
        Assert.True(c.Check(2025, new DateTime(2026, 1, 4), final: false).Complete);
        Assert.False(c.Check(2025, new DateTime(2026, 1, 9), final: false).Complete);
    }

    [Fact]
    public async Task ADuplicateNaturalKeyFails()
    {
        var b = new XlsxBuilder().Sheet("Jan").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray());
        b.Row("01/01/2025", "01:00", "N", "HB_HOUSTON", 10m);
        b.Row("01/01/2025", "01:00", "N", "HB_HOUSTON", 11m);
        Assert.Contains("duplicate", (await Assert.ThrowsAsync<ErcotUnitException>(() => Read(b.Build(), ErcotReports.DamHubZone, 2025))).Message);
    }

    [Fact]
    public void XlsxColumnIndex_FromTheCellReference()
    {
        Assert.Equal(0, ErcotXlsxReader.ColumnIndex("A1"));
        Assert.Equal(4, ErcotXlsxReader.ColumnIndex("E12"));
        Assert.Equal(26, ErcotXlsxReader.ColumnIndex("AA3"));
        Assert.Equal(-1, ErcotXlsxReader.ColumnIndex(null));
    }

    [Fact]
    public void OpenWorkbook_TheZipMustHoldExactlyOneXlsx()
    {
        var xlsx = new XlsxBuilder().Sheet("Jan").Row("x").Build();
        using (ErcotAnnualReader.OpenWorkbook(Make.ZipOf("rpt.00013060.0000000000000000.DAMLZHBSPP_2025.xlsx", xlsx), "t")) { }
        Assert.Throws<ErcotUnitException>(() => ErcotAnnualReader.OpenWorkbook(Make.ZipOf("x.csv", "a,b"), "t"));
        Assert.Throws<ErcotUnitException>(() => ErcotAnnualReader.OpenWorkbook(new byte[] { (byte)'P', (byte)'K', 1, 2 }, "t"));
    }

    // ---- MIS --------------------------------------------------------------------------------------

    [Fact]
    public void DocList_TheRealListParses_17Years_ConstructedNameTimes()
    {
        var docs = ErcotMisClient.ParseAnnualList(RepoPaths.FixtureBytes("mis/doclist_13061.json"), ErcotReports.RtmHubZone, new DateTime(2026, 12, 17));
        Assert.Equal(17, docs.Count);
        Assert.Equal(Enumerable.Range(2010, 17), docs.Select(d => d.Year));
        var d2026 = docs.Single(d => d.Year == 2026);
        Assert.Equal(1309975345, d2026.DocId);
        Assert.Equal(new DateTime(2026, 12, 13, 8, 15, 39, 758), d2026.PublishedWall);
        Assert.Equal("2026-12-13T08:15:37-06:00", d2026.PublishDateText);
        Assert.Equal(12986736, d2026.ContentSize);
    }

    [Fact]
    public void PublishDate_IsNeverParsedAsAnInstant_The2013Rtm2010Example()
    {
        // The list shows RTMLZHBSPP_2010 as 2013-06-14T14:07:18-06:00 today, but it was published at 14:07:18 CDT:
        // the offset is TODAY's (API §2.4). Only the wall-clock part is compared; the version time is the ConstructedName's.
        var doc = new MisDocument(1, "RTMLZHBSPP_2010", "rpt.00013061.0000000000000000.20130614.140720123.RTMLZHBSPP_2010.zip",
            "2013-06-14T14:07:18-06:00", null, 2010,
            ErcotMisClient.ParseConstructedName("rpt.00013061.0000000000000000.20130614.140720123.RTMLZHBSPP_2010.zip", 13061, "RTMLZHBSPP_2010", "t"));
        Assert.Equal(new DateTime(2013, 6, 14, 14, 7, 20, 123), doc.PublishedWall);
        Assert.Equal("20130614140720123", doc.PubToken);
        Assert.Null(ErcotMisClient.PublishDateWarning(doc));

        var drifted = doc with { PublishDateText = "2013-06-14T15:07:18-06:00" };
        Assert.NotNull(ErcotMisClient.PublishDateWarning(drifted));
    }

    [Fact]
    public void ConstructedName_AMismatchFails()
    {
        Assert.Throws<ErcotUnitException>(() => ErcotMisClient.ParseConstructedName("rpt.00013060.0000000000000000.20130614.140720123.RTMLZHBSPP_2010.zip", 13061, "RTMLZHBSPP_2010", "t"));
        Assert.Throws<ErcotUnitException>(() => ErcotMisClient.ParseConstructedName("rpt.00013061.0000000000000000.20130614.140720123.RTMLZHBSPP_2011.zip", 13061, "RTMLZHBSPP_2010", "t"));
        Assert.Throws<ErcotUnitException>(() => ErcotMisClient.ParseConstructedName("garbage.zip", 13061, "RTMLZHBSPP_2010", "t"));
    }

    [Theory]
    [InlineData("mis/list_no_rt.bin", "ResponseFaultList")]
    [InlineData("mis/list_text_rt.bin", "ResponseFaultList")]
    [InlineData("mis/list_bad_rt.bin", "EMPTY list")]
    public void DocList_FaultsAndAnEmptyListFailTheReport(string fixture, string expected)
    {
        var ex = Assert.Throws<ErcotUnitException>(() =>
            ErcotMisClient.ParseAnnualList(RepoPaths.FixtureBytes(fixture), ErcotReports.RtmHubZone, new DateTime(2026, 12, 17)));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void DocList_AnHtmlMaintenancePageSkipsTheReport()
    {
        Assert.Throws<ErcotMisUnavailableException>(() =>
            ErcotMisClient.ParseAnnualList("<html><body>Maintenance</body></html>"u8.ToArray(), ErcotReports.RtmHubZone, new DateTime(2026, 12, 17)));
    }

    [Theory]
    [InlineData("mis/dl_bogus.bin")]
    [InlineData("mis/dl_expired.bin")]
    [InlineData("mis/dl_text.bin")]
    public void Download_The105ByteXmlAndOtherNonZipBodiesFail_NeverMissingForGood(string fixture)
    {
        var doc = new MisDocument(1280863285, "RTMLZHBSPP_2025", "c", "p", null, 2025, new DateTime(2026, 1, 1));
        var body = RepoPaths.FixtureBytes(fixture);
        var ex = Assert.Throws<ErcotUnitException>(() => ErcotMisClient.CheckDownload(body, hasContentDisposition: false, doc, "t"));
        Assert.Contains("never recorded as missing", ex.Message);
        Assert.Throws<ErcotUnitException>(() => ErcotMisClient.CheckDownload(body, hasContentDisposition: true, doc, "t"));
    }

    [Fact]
    public void Download_AZipWithDispositionAndTheListedSizeIsGood()
    {
        var zip = Make.ZipOf("a.xlsx", "x");
        var doc = new MisDocument(1, "RTMLZHBSPP_2025", "c", "p", zip.Length, 2025, new DateTime(2026, 1, 1));
        ErcotMisClient.CheckDownload(zip, true, doc, "t");
        Assert.Throws<ErcotUnitException>(() => ErcotMisClient.CheckDownload(zip, true, doc with { ContentSize = zip.Length + 1 }, "t"));
    }
}
