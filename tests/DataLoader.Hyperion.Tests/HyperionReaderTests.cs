using System.Net;
using Xunit;

namespace DataLoader.Hyperion.Tests;

/// <summary>
/// The reader against stubbed vendor responses, one test per behaviour verified live on
/// 2026-12-02 (docs/apis/Hyperion.md) and per rule in docs/design/Hyperion.md §3–4.
/// </summary>
public class HyperionReaderTests
{
    private static readonly DateTime Nov20 = new(2026, 11, 20);
    private static readonly DateTime Nov21 = new(2026, 11, 21);

    private static List<object> FracFeetRows(int count, DateTime day) =>
        Enumerable.Range(0, count).Select(i => (object)Vendor.FracFeet(HyperionTime.IsoDate(day), sub: $"Sub{i}")).ToList();

    [Fact]
    public async Task SendsADatedPostWithTheKeyInAHeaderAndAnInclusiveEndDate()
    {
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(FracFeetRows(2, Nov20), 0, 2)));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http);
        var writer = new RecordingWriter();

        var result = await reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov21), writer.WriteAsync, CancellationToken.None);

        var sent = Assert.Single(http.Requests);
        Assert.Equal("https://hyperion.api.synmax.com/v3/dailyfrackedfeet", sent.Uri.ToString());
        Assert.Equal(Make.Key, sent.AccessKey);
        Assert.Equal("2026-11-20", sent.Field("start_date"));
        Assert.Equal("2026-11-21", sent.Field("end_date"));
        Assert.Equal(0, sent.Start);
        Assert.DoesNotContain(Make.Key, sent.Body + sent.Uri);
        Assert.Equal(2, result.RowsRead);
        Assert.Equal(2, writer.Rows);
    }

    [Fact]
    public async Task AnEndpointWithoutDatesSendsOnlyThePagination()
    {
        var rows = new List<object> { new Dictionary<string, object?>
            { ["date"] = "2027-01-01", ["gas_daily"] = 1.0, ["oil_daily"] = 2.0, ["region"] = "Permian", ["sub_region"] = "Delaware" } };
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(rows, 0, 1)));
        var (reader, _, _) = Make.Reader("longtermforecast", http);

        await reader.ReadAsync(Make.Unit("longtermforecast", null, null), new RecordingWriter().WriteAsync, CancellationToken.None);

        Assert.Equal("{\"pagination\":{\"start\":0}}", Assert.Single(http.Requests).Body);
    }

    [Fact]
    public async Task PagesByOffsetAndTrustsTotalCountOnlyFromTheFirstPage()
    {
        // Live 2026-12-02: the same query asked at start=20000 answered total_count: 1.
        var all = FracFeetRows(25_000, Nov20);
        var http = new StubHandler((req, _) =>
        {
            var start = req.Start;
            var page = all.Skip(start).Take(10_000).ToList();
            return (HttpStatusCode.OK, Vendor.Page(page, start, start == 0 ? 25_000 : 1));
        });
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http);
        var writer = new RecordingWriter();

        var result = await reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), writer.WriteAsync, CancellationToken.None);

        Assert.Equal(new[] { 0, 10_000, 20_000 }, http.Requests.Select(r => r.Start));
        Assert.Equal(25_000, result.RowsRead);
        Assert.Equal(25_000, writer.Rows);
    }

    [Fact]
    public async Task StreamsToTheSinkInBatchSizeChunks()
    {
        var all = FracFeetRows(25_000, Nov20);
        var http = new StubHandler((req, _) =>
            (HttpStatusCode.OK, Vendor.Page(all.Skip(req.Start).Take(10_000).ToList(), req.Start, 25_000)));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http, Make.Settings(s => s.BatchSize = 8_000));
        var writer = new RecordingWriter();

        await reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), writer.WriteAsync, CancellationToken.None);

        Assert.Equal(new[] { 8_000, 8_000, 8_000, 1_000 }, writer.Batches.Select(b => b.Count));
    }

    [Fact]
    public async Task AMalformedRequestAnsweredWith200IsNotAnEmptyWindow()
    {
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Malformed));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http);

        var ex = await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20, emptyFails: false), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.Contains("total_count", ex.Message);
    }

    [Fact]
    public async Task AnEmptyWindowFailsOnlyWhereTheUnitRequiresRows()
    {
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(Array.Empty<object>(), 0, 0)));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http);

        await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20, emptyFails: true), new RecordingWriter().WriteAsync, CancellationToken.None));

        var ok = await reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20, emptyFails: false), new RecordingWriter().WriteAsync, CancellationToken.None);
        Assert.True(ok.EmptyRead);
    }

    [Fact]
    public async Task AKeyRepeatedOnALaterPageFailsTheUnit()
    {
        var page1 = FracFeetRows(10_000, Nov20);
        var page2 = new List<object> { Vendor.FracFeet("2026-11-20", sub: "SUB5 ") };   // = "Sub5" as SQL compares
        var http = new StubHandler((req, _) =>
            (HttpStatusCode.OK, req.Start == 0 ? Vendor.Page(page1, 0, 10_001) : Vendor.Page(page2, req.Start, 1)));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http);

        var ex = await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.Contains("already returned", ex.Message);
    }

    [Fact]
    public async Task AnEmptyPageBeforeTheTotalIsReachedFailsTheUnitOnceRetriesAreSpent()
    {
        var http = new StubHandler((req, _) =>
            (HttpStatusCode.OK, req.Start == 0 ? Vendor.Page(FracFeetRows(10_000, Nov20), 0, 15_000) : Vendor.Page(Array.Empty<object>(), req.Start, 1)));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http, Make.Settings(s => s.RetryCount = 2));

        var ex = await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.Contains("empty page at start=10,000", ex.Message);
        Assert.Contains("gave up after 3 attempt(s)", ex.Message);
        Assert.Equal(new[] { 0, 10_000, 10_000, 10_000 }, http.Requests.Select(r => r.Start));
    }

    [Fact]
    public async Task AnIntermittentBlankPageMidUnitIsRetriedAndTheUnitCompletes()
    {
        // Live 2026-12-03: ShortTermForecast 2026-12 (758,301 rows) answered start=40,000 with
        // 200 {"data":[],"pagination":{}}; the same page asked again returned 10,000 rows.
        var all = FracFeetRows(25_000, Nov20);
        var blanked = false;
        var http = new StubHandler((req, _) =>
        {
            if (req.Start == 20_000 && !blanked) { blanked = true; return (HttpStatusCode.OK, Vendor.Malformed); }
            return (HttpStatusCode.OK, Vendor.Page(all.Skip(req.Start).Take(10_000).ToList(), req.Start, req.Start == 0 ? 25_000 : 1));
        });
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http, Make.Settings(s => s.RetryCount = 1));
        var writer = new RecordingWriter();

        var result = await reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), writer.WriteAsync, CancellationToken.None);

        Assert.Equal(new[] { 0, 10_000, 20_000, 20_000 }, http.Requests.Select(r => r.Start));
        Assert.Equal(25_000, result.RowsRead);
        Assert.Equal(25_000, writer.Rows);
    }

    [Fact]
    public async Task ABlankFirstPageIsRetriedButARealEmptyWindowIsNot()
    {
        var blank = new StubHandler((req, n) => n == 1
            ? (HttpStatusCode.OK, Vendor.Malformed)
            : (HttpStatusCode.OK, Vendor.Page(FracFeetRows(2, Nov20), 0, 2)));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", blank, Make.Settings(s => s.RetryCount = 1));
        var result = await reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None);
        Assert.Equal(2, blank.Requests.Count);
        Assert.Equal(2, result.RowsRead);

        // total_count 0 is the vendor's real "nothing in this window": one request, no retry.
        var empty = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(Array.Empty<object>(), 0, 0)));
        var (reader2, _, _) = Make.Reader("dailyfrackedfeet", empty, Make.Settings(s => s.RetryCount = 3));
        var ok = await reader2.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20, emptyFails: false), new RecordingWriter().WriteAsync, CancellationToken.None);
        Assert.True(ok.EmptyRead);
        Assert.Single(empty.Requests);
    }

    [Fact]
    public async Task MoreRowsThanTheTotalFailsTheUnit()
    {
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(FracFeetRows(3, Nov20), 0, 2)));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http);

        await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
    }

    [Fact]
    public async Task ARowOutsideTheRequestedWindowFailsTheUnit()
    {
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(FracFeetRows(1, Nov21), 0, 1)));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http);

        var ex = await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.Contains("outside the requested window", ex.Message);
    }

    [Fact]
    public async Task AnUnknownFieldFailsTheUnit()
    {
        var row = Vendor.FracFeet("2026-11-20");
        row["new_vendor_field"] = 1;
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(new List<object> { row }, 0, 1)));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http);

        var ex = await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.Contains("new_vendor_field", ex.Message);
    }

    [Fact]
    public async Task AFieldAbsentFromEveryRowFailsRatherThanNullingStoredValues()
    {
        var row = Vendor.FracFeet("2026-11-20");
        row.Remove("fracked_feet");
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(new List<object> { row }, 0, 1)));
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http);

        var ex = await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.Contains("fracked_feet", ex.Message);
    }

    [Fact]
    public async Task ANullDimensionIsKeptNotDropped()
    {
        // Since ~2026-05 the vendor sends service_company = NULL on every frac crew; the legacy
        // proc's INNER JOIN dropped all of them.
        var row = new Dictionary<string, object?>
        {
            ["county"] = "Reeves", ["date"] = "2026-11-20", ["frac_class"] = null, ["lat"] = 31.9, ["long"] = -103.5,
            ["operator_name"] = null, ["region"] = "Permian", ["service_company"] = null, ["state_ab"] = "TX",
            ["sub_region"] = "Delaware", ["wellpad_id"] = "WP-1"
        };
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(new List<object> { row }, 0, 1)));
        var (reader, _, _) = Make.Reader("fraccrews", http);
        var writer = new RecordingWriter();

        await reader.ReadAsync(Make.Unit("fraccrews", Nov20, Nov20), writer.WriteAsync, CancellationToken.None);

        var values = Assert.Single(Assert.Single(writer.Batches)).Values;
        var cols = HyperionColumns.FracCrews.Columns;
        Assert.Equal(DBNull.Value, values[Array.FindIndex(cols, c => c.Field == "service_company")]);
        Assert.Equal("WP-1", values[Array.FindIndex(cols, c => c.Field == "wellpad_id")]);
    }

    [Fact]
    public async Task ADucWithoutAnOperatorIsKeyedOnTheLegacyNaMember()
    {
        var http = new StubHandler((req, _) =>
            (HttpStatusCode.OK, Vendor.Page(new List<object> { Vendor.Duc("2026-11-20", null), Vendor.Duc("2026-11-20", "ACME") }, 0, 2)));
        var (reader, _, _) = Make.Reader("ducsbyoperator", http);
        var writer = new RecordingWriter();

        await reader.ReadAsync(Make.Unit("ducsbyoperator", Nov20, Nov20), writer.WriteAsync, CancellationToken.None);

        var op = Array.FindIndex(HyperionColumns.DucsByOperator.Columns, c => c.Field == "operator_name");
        Assert.Equal(new object[] { "N/A", "ACME" }, writer.Batches.Single().Select(r => r.Values[op]));
    }

    [Fact]
    public async Task ANullAndALiteralNaOperatorCollideAsTheyWouldInSql()
    {
        var http = new StubHandler((req, _) =>
            (HttpStatusCode.OK, Vendor.Page(new List<object> { Vendor.Duc("2026-11-20", null), Vendor.Duc("2026-11-20", "n/a") }, 0, 2)));
        var (reader, _, _) = Make.Reader("ducsbyoperator", http);

        await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("ducsbyoperator", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
    }

    [Theory]
    [InlineData("12.5")]          // the legacy CAST(... AS INT) failed on it too
    [InlineData("70000")]         // over SMALLINT
    public async Task AnIntegerThatCannotBeStoredFaithfullyFailsTheUnit(string count)
    {
        var row = Vendor.Duc("2026-11-20", "ACME");
        row["count"] = double.Parse(count, System.Globalization.CultureInfo.InvariantCulture);
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(new List<object> { row }, 0, 1)));
        var (reader, _, _) = Make.Reader("ducsbyoperator", http);

        await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("ducsbyoperator", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
    }

    [Fact]
    public async Task ANameLongerThanDimsNameFailsRatherThanTruncating()
    {
        var http = new StubHandler((req, _) =>
            (HttpStatusCode.OK, Vendor.Page(new List<object> { Vendor.Duc("2026-11-20", new string('x', 151)) }, 0, 1)));
        var (reader, _, _) = Make.Reader("ducsbyoperator", http);

        var ex = await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("ducsbyoperator", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.Contains("VARCHAR(150)", ex.Message);
    }

    [Fact]
    public async Task A401StopsTheRunAndNeverEchoesTheKey()
    {
        var http = new StubHandler((req, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent($"access_key={Make.Key} rejected")
        });
        var (reader, _, guard) = Make.Reader("dailyfrackedfeet", http);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));

        Assert.True(guard.IsTripped);
        Assert.Contains("401", ex.Message);
        Assert.DoesNotContain(Make.Key, ex.Message);
        Assert.DoesNotContain(Make.Key, guard.Reason!);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task OtherDeterministicStatusesFailTheUnitButNotTheRun(HttpStatusCode status)
    {
        var http = new StubHandler((req, _) => (status, "<html>Not Found</html>"));
        var (reader, _, guard) = Make.Reader("dailyfrackedfeet", http);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.False(guard.IsTripped);
    }

    [Fact]
    public async Task ARedirectIsNotFollowed()
    {
        var http = new StubHandler((req, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://elsewhere.example.com/login?next=x");
            return r;
        });
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.Contains("NOT followed", ex.Message);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task ATruncatedBodyIsRetried()
    {
        var http = new StubHandler((req, n) => n == 1
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new BrokenContent("{\"data\":[{\"date\":") }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Vendor.Page(FracFeetRows(1, Nov20), 0, 1)) });
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", http, Make.Settings(s => s.RetryCount = 1));

        var result = await reader.ReadAsync(Make.Unit("dailyfrackedfeet", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None);

        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(1, result.RowsRead);
    }

    // ---------------------------------------------------------------- ShortTermForecast vintages

    private static readonly DateTime Dec1 = new(2026, 12, 1);

    private static StubHandler StfVendor(string vintage, int total) => new((req, _) =>
    {
        var rows = Enumerable.Range(req.Start, Math.Min(10_000, total - req.Start))
            .Select(i => (object)Vendor.Stf(4_200_000_000 + i, "2026-12-01", vintage)).ToList();
        return (HttpStatusCode.OK, Vendor.Page(rows, req.Start, req.Start == 0 ? total : 1));
    });

    [Fact]
    public async Task ANewVintageIsReadInFull()
    {
        var vintages = new FakeVintages(0);
        var (reader, http, _) = Make.Reader("shorttermforecast", StfVendor("2026-11-30", 25_000), vintages: vintages);
        var writer = new RecordingWriter();

        var result = await reader.ReadAsync(Make.Unit("shorttermforecast", Dec1, Dec1), writer.WriteAsync, CancellationToken.None);

        Assert.Equal(3, http.Requests.Count);
        Assert.Equal(25_000, writer.Rows);
        Assert.Equal((Dec1, new DateTime(2026, 11, 30)), Assert.Single(vintages.Asked));
        Assert.Equal(25_000, result.RowsRead);
    }

    [Fact]
    public async Task ACompleteVintageStopsAfterTheFirstPage()
    {
        var (reader, http, _) = Make.Reader("shorttermforecast", StfVendor("2026-11-30", 25_000), vintages: new FakeVintages(25_000));
        var writer = new RecordingWriter();

        var result = await reader.ReadAsync(Make.Unit("shorttermforecast", Dec1, Dec1), writer.WriteAsync, CancellationToken.None);

        Assert.Single(http.Requests);
        Assert.Equal(0, writer.Rows);
        Assert.Contains("already complete", result.Note);
    }

    [Fact]
    public async Task AVintagePublishedForTheNextMonthIsNotLoadedIntoThisOne()
    {
        // On 12-31 the vendor may already serve vintage 12-31 for December: that is January's
        // vintage published early (past the mid-month cutoff), so December keeps what it has.
        var vintages = new FakeVintages(0);
        var (reader, http, _) = Make.Reader("shorttermforecast", StfVendor("2026-12-31", 25_000), vintages: vintages);
        var writer = new RecordingWriter();

        var result = await reader.ReadAsync(Make.Unit("shorttermforecast", Dec1, Dec1), writer.WriteAsync, CancellationToken.None);

        Assert.Single(http.Requests);
        Assert.Equal(0, writer.Rows);
        Assert.Empty(vintages.Asked);
        Assert.False(result.EmptyRead);
        Assert.Contains("NEXT month", result.Note);
    }

    [Theory]
    [InlineData("2026-12-01")]   // dbo holds vintages stamped on the 1st (2026-09-01, 2026-04-01, 2025-08-01)
    [InlineData("2026-12-02")]   // a late one
    [InlineData("2026-12-15")]   // last day before the default 15-day cutoff
    public async Task AVintageStampedEarlyInTheMonthBelongsToThatMonth(string vintage)
    {
        var (reader, http, _) = Make.Reader("shorttermforecast", StfVendor(vintage, 25_000), vintages: new FakeVintages(0));
        var writer = new RecordingWriter();

        await reader.ReadAsync(Make.Unit("shorttermforecast", Dec1, Dec1), writer.WriteAsync, CancellationToken.None);

        Assert.Equal(3, http.Requests.Count);
        Assert.Equal(25_000, writer.Rows);
    }

    [Fact]
    public async Task APartlyLoadedVintageIsReadAgainInFull()
    {
        var (reader, http, _) = Make.Reader("shorttermforecast", StfVendor("2026-11-30", 25_000), vintages: new FakeVintages(12_000));
        var writer = new RecordingWriter();

        await reader.ReadAsync(Make.Unit("shorttermforecast", Dec1, Dec1), writer.WriteAsync, CancellationToken.None);

        Assert.Equal(3, http.Requests.Count);
        Assert.Equal(25_000, writer.Rows);
    }

    [Fact]
    public void TheVendorsLiveValuesForWidenedColumnsAreStoredFaithfully()
    {
        // Live 2026-12-03 - each failed the unit while arm copied dbo's INT:
        //   rigs.wellpad_id 'C14924' (dbo.Rigs stopped at 2026-11-14 on the legacy CAST AS INT);
        //   productionbywell.oil_daily 6.966666666666667 = oil_monthly 209 / 30 days.
        var rig = new HyperionRowBuilder(HyperionColumns.Rigs).Build(System.Text.Json.JsonDocument.Parse(
            "{\"county\":\"REEVES\",\"date\":\"2026-11-14\",\"lat\":31.4,\"long\":-103.5,\"operator_name\":\"X\"," +
            "\"region\":\"permian\",\"rig_class\":\"oil\",\"state_ab\":\"TX\",\"sub_region\":\"Delaware\",\"wellpad_id\":\"C14924\"}").RootElement,
            true, new HashSet<string>(), "test");
        Assert.Equal("C14924", rig.Values[Array.FindIndex(HyperionColumns.Rigs.Columns, c => c.Field == "wellpad_id")]);

        var pbw = new HyperionRowBuilder(HyperionColumns.ProductionByWell).Build(System.Text.Json.JsonDocument.Parse(
            "{\"api\":300310034,\"date\":\"2025-06-01\",\"oil_daily\":6.966666666666667,\"oil_monthly\":209," +
            "\"gas_daily\":0.0,\"section\":\"10.0\",\"water_daily\":null}").RootElement,
            true, new HashSet<string>(), "test");
        double Pbw(string f) => (double)pbw.Values[Array.FindIndex(HyperionColumns.ProductionByWell.Columns, c => c.Field == f)];
        Assert.Equal(6.966666666666667, Pbw("oil_daily"));
        Assert.Equal(0.0, Pbw("gas_daily"));
        Assert.Equal(DBNull.Value, pbw.Values[Array.FindIndex(HyperionColumns.ProductionByWell.Columns, c => c.Field == "water_daily")]);
        Assert.Equal((short)10, pbw.Values[Array.FindIndex(HyperionColumns.ProductionByWell.Columns, c => c.Field == "section")]);
    }

    [Fact]
    public void TheVendorsNanStringIsNullForNumberAndNameColumnsAlike()
    {
        // Live 2026-12-03: productionbywell 2026-06..09 failed on section 'nan'; range and
        // township carry 'nan' on the same rows. dbo stores NULL for all three.
        var t = HyperionColumns.ProductionByWell;
        var row = new HyperionRowBuilder(t).Build(System.Text.Json.JsonDocument.Parse(
            "{\"api\":4200000001,\"date\":\"2026-06-01\",\"section\":\"nan\",\"range\":\"nan\",\"township\":\"NaN \"," +
            "\"oil_daily\":\"nan\",\"county\":\"REEVES\"}").RootElement,
            true, new HashSet<string>(), "test");
        object V(string f) => row.Values[Array.FindIndex(t.Columns, c => c.Field == f)];

        Assert.All(new[] { "section", "range", "township", "oil_daily" }, f => Assert.Equal(DBNull.Value, V(f)));
        Assert.Equal("REEVES", V("county"));

        // A key field arriving as "nan" is a NULL key: the unit fails rather than inventing one.
        var ex = Assert.Throws<HyperionContractException>(() => new HyperionRowBuilder(t).Build(
            System.Text.Json.JsonDocument.Parse("{\"api\":\"nan\",\"date\":\"2026-06-01\"}").RootElement,
            true, new HashSet<string>(), "test"));
        Assert.Contains("key field 'api'", ex.Message);
    }

    [Theory]
    [InlineData("Société Générale", true)]     // é is in code page 1252
    [InlineData("Ünited Wells €", true)]       // € is 0x80 in 1252
    [InlineData("Oil Co ✓", false)]            // not storable in VARCHAR: SQL would store '?'
    [InlineData("Ελληνική", false)]
    public void OnlyNamesVarcharCanStoreFaithfullyAreAccepted(string name, bool ok) =>
        Assert.Equal(ok, HyperionRowBuilder.RoundTripsCp1252(name));

    [Fact]
    public async Task ANameVarcharCannotStoreFailsTheUnit()
    {
        var http = new StubHandler((req, _) =>
            (HttpStatusCode.OK, Vendor.Page(new List<object> { Vendor.Duc("2026-11-20", "Oil Co ✓") }, 0, 1)));
        var (reader, _, _) = Make.Reader("ducsbyoperator", http);

        var ex = await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("ducsbyoperator", Nov20, Nov20), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.Contains("1252", ex.Message);
    }

    [Fact]
    public async Task TwoVintagesInOneMonthFailTheUnit()
    {
        var http = new StubHandler((req, _) => (HttpStatusCode.OK, Vendor.Page(new List<object>
        {
            Vendor.Stf(1, "2026-12-01", "2026-11-30"),
            Vendor.Stf(2, "2026-12-01", "2026-10-31")
        }, 0, 2)));
        var (reader, _, _) = Make.Reader("shorttermforecast", http, vintages: new FakeVintages(0));

        var ex = await Assert.ThrowsAsync<HyperionContractException>(() =>
            reader.ReadAsync(Make.Unit("shorttermforecast", Dec1, Dec1), new RecordingWriter().WriteAsync, CancellationToken.None));
        Assert.Contains("two vintages", ex.Message);
    }

    [Fact]
    public void AReversedWindowIsNeverSent()
    {
        var (reader, _, _) = Make.Reader("dailyfrackedfeet", new StubHandler((req, _) => (HttpStatusCode.OK, "")));
        Assert.Throws<InvalidOperationException>(() => reader.BuildRequestBody(Make.Unit("dailyfrackedfeet", Nov21, Nov20), 0));
    }
}
