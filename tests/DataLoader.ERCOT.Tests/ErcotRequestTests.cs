using System.Text;
using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>§3.5, §4.2: query strings byte for byte, the echo, the page checks, the field set, the envelope.</summary>
public class ErcotRequestTests
{
    [Theory]
    [InlineData("asl", "2026-12-14", "2026-12-14", "np6-346-cd/act_sys_load_by_fzn?operatingDayFrom=2026-12-14&operatingDayTo=2026-12-14&size=2000000")]
    [InlineData("dam-spp", "2026-12-18", "2026-12-18", "np4-190-cd/dam_stlmnt_pnt_prices?deliveryDateFrom=2026-12-18&deliveryDateTo=2026-12-18&size=2000000")]
    [InlineData("dam-lmp", "2026-12-18", "2026-12-18", "np4-183-cd/dam_hourly_lmp?deliveryDateFrom=2026-12-18&deliveryDateTo=2026-12-18&size=2000000")]
    [InlineData("lf-weather-zone", "2026-12-16T00:00:00", "2026-12-16T23:59:59", "np3-565-cd/lf_by_model_weather_zone?postedDatetimeFrom=2026-12-16T00:00:00&postedDatetimeTo=2026-12-16T23:59:59&size=2000000")]
    [InlineData("lf-study-area", "2026-12-17T06:00:00", "2026-12-17T09:07:30", "np3-566-cd/lf_by_model_study_area?postedDatetimeFrom=2026-12-17T06:00:00&postedDatetimeTo=2026-12-17T09:07:30&size=2000000")]
    [InlineData("wpp", "2026-12-16T00:00:00", "2026-12-16T23:59:59", "np4-742-cd/wpp_hrly_actual_fcast_geo?postedDatetimeFrom=2026-12-16T00:00:00&postedDatetimeTo=2026-12-16T23:59:59&size=2000000")]
    [InlineData("solar", "2026-12-16T00:00:00", "2026-12-16T23:59:59", "np4-745-cd/spp_hrly_actual_fcast_geo?postedDatetimeFrom=2026-12-16T00:00:00&postedDatetimeTo=2026-12-16T23:59:59&size=2000000")]
    [InlineData("sced", "2026-12-16T00:00:00", "2026-12-16T23:59:59", "np6-788-cd/lmp_node_zone_hub?SCEDTimestampFrom=2026-12-16T00:00:00&SCEDTimestampTo=2026-12-16T23:59:59&size=2000000")]
    public void QueryStrings_ByteForByte_DateVsDatetimeBounds_NoSortNoPage(string report, string from, string to, string expected)
    {
        var r = ErcotReports.Find(report)!;
        var request = ErcotRequest.Range(r.ApiPath, r.FilterField, r.FilterDataType, DateTime.Parse(from), DateTime.Parse(to));
        Assert.Equal(expected, request.ToString());
        Assert.DoesNotContain("sort", request.QueryString);
        Assert.DoesNotContain("page=", request.QueryString);
    }

    [Fact]
    public void DatetimeBoundsAreNeverDateOnly()
    {
        var r = ErcotReports.LfStudyArea;
        var q = ErcotRequest.Range(r.ApiPath, r.FilterField, r.FilterDataType, new DateTime(2026, 12, 15), new DateTime(2026, 12, 15, 23, 59, 59)).QueryString;
        Assert.Contains("postedDatetimeFrom=2026-12-15T00:00:00", q);
        Assert.DoesNotContain("postedDatetimeFrom=2026-12-15&", q);
    }

    [Fact]
    public void Corrections_ArchiveAndProbe_QueryStrings()
    {
        var e = ErcotCorrectionEndpoints.RtmSplmp;
        Assert.Equal(
            "np4-197-m/rtm_price_corrections_splmp?priceCorrectionTimeFrom=2026-12-08T00:00:00&priceCorrectionTimeTo=2026-12-18T23:59:59&size=2000000",
            ErcotRequest.Range(e.ApiPath, "priceCorrectionTime", "DATETIME", new DateTime(2026, 12, 8), new DateTime(2026, 12, 18, 23, 59, 59)).ToString());
        Assert.Equal("archive/np3-566-cd?postDatetimeFrom=2026-11-01T01:00:00&postDatetimeTo=2026-11-01T01:59:59&size=1000",
            ErcotRequest.Range("archive/np3-566-cd", "postDatetime", "DATETIME", new DateTime(2026, 11, 1, 1, 0, 0), new DateTime(2026, 11, 1, 1, 59, 59), 1000).ToString());
        Assert.Equal("np4-190-cd/dam_stlmnt_pnt_prices?deliveryDateFrom=2026-12-18&deliveryDateTo=2026-12-18&size=1",
            ErcotRequest.Range(ErcotReports.DamSpp.ApiPath, "deliveryDate", "DATE", new DateTime(2026, 12, 18), new DateTime(2026, 12, 18), 1).ToString());
    }

    [Fact]
    public void AReversedWindowIsRefusedClientSide()
    {
        var ex = Assert.Throws<ErcotUnitException>(() =>
            ErcotRequest.Range("x", "operatingDay", "DATE", new DateTime(2026, 12, 15), new DateTime(2026, 12, 14)));
        Assert.Contains("reversed", ex.Message);
    }

    [Fact]
    public void SizeIsClampedTo2000000()
    {
        Assert.Equal(2_000_000, ErcotRequest.Range("x", "d", "DATE", new DateTime(2026, 1, 1), new DateTime(2026, 1, 1), 5_000_000).Size);
    }

    private static ErcotEnvelope Open(string json) => ErcotEnvelope.Open(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Echo_RealFixture_MatchesTheFiltersOnly()
    {
        var env = Open(RepoPaths.Fixture("api/asl_20261214.json"));
        var request = ErcotRequest.Range(ErcotReports.Asl.ApiPath, "operatingDay", "DATE", new DateTime(2026, 12, 14), new DateTime(2026, 12, 14), 1000);
        ErcotApiClient.AssertEcho(request, env, "t");
        Assert.Equal(24, env.TotalRecords);
    }

    [Fact]
    public void Echo_AnInjectedTodayDefault_FailsWithoutRetry()
    {
        // NP4-183-CD with no filter echoes an injected deliveryDateFrom/To (API §1.5). Our request carries a
        // filter, so the vendor answering another day is caught as a changed echo too.
        var env = Open(RepoPaths.Fixture("api/dam_lmp_injected_today.json"));
        var request = ErcotRequest.Range(ErcotReports.DamLmp.ApiPath, "deliveryDate", "DATE", new DateTime(2026, 12, 15), new DateTime(2026, 12, 15), 2);
        var ex = Assert.Throws<ErcotUnitException>(() => ErcotApiClient.AssertEcho(request, env, "t"));
        Assert.Contains("does not echo", ex.Message);

        var injected = Open(Envelope.Build(Envelope.Fields(ErcotReports.DamLmp), Array.Empty<object?[]>(),
            new Dictionary<string, string> { ["deliveryDateFrom"] = "2026-12-15", ["deliveryDateTo"] = "2026-12-15", ["busName"] = "X" }));
        var request2 = ErcotRequest.Range(ErcotReports.DamLmp.ApiPath, "deliveryDate", "DATE", new DateTime(2026, 12, 15), new DateTime(2026, 12, 15));
        Assert.Contains("injected: [busName]", Assert.Throws<ErcotUnitException>(() => ErcotApiClient.AssertEcho(request2, injected, "t")).Message);
    }

    [Fact]
    public void PageSizeAndCurrentPage_AreCheckedSeparatelyFromTheEcho()
    {
        var r = ErcotReports.DamSpp;
        var echo = new Dictionary<string, string> { ["deliveryDateFrom"] = "2026-12-18", ["deliveryDateTo"] = "2026-12-18" };
        var request = ErcotRequest.Range(r.ApiPath, "deliveryDate", "DATE", new DateTime(2026, 12, 18), new DateTime(2026, 12, 18));
        var row = new object?[] { "2026-12-18", "01:00", "HB_HOUSTON", 36.34, false };

        ErcotApiClient.AssertEcho(request, Open(Envelope.Build(Envelope.Fields(r), new[] { row }, echo)), "t");
        Assert.Contains("pageSize", Assert.Throws<ErcotUnitException>(() =>
            ErcotApiClient.AssertEcho(request, Open(Envelope.Build(Envelope.Fields(r), new[] { row }, echo, pageSize: 1000)), "t")).Message);
        Assert.Contains("totalPages", Assert.Throws<ErcotUnitException>(() =>
            ErcotApiClient.AssertEcho(request, Open(Envelope.Build(Envelope.Fields(r), new[] { row }, echo, totalPages: 2)), "t")).Message);
        // An empty result answers totalPages/currentPage 0: still the first page.
        ErcotApiClient.AssertEcho(request, Open(Envelope.Build(Envelope.Fields(r), Array.Empty<object?[]>(), echo)), "t");
    }

    [Fact]
    public void FieldSet_ReorderedIsFine_MissingOrUnknownFails_AllowedExtraIsAccepted()
    {
        var r = ErcotReports.DamSpp;
        var reordered = Envelope.Fields(r).Reverse().ToList();
        var env = Open(Envelope.Build(reordered, Array.Empty<object?[]>(), new Dictionary<string, string>()));
        ErcotApiClient.AssertFields(r.Fields, Array.Empty<string>(), env, "t");

        var extra = Envelope.Fields(r).Append(("newField", "STRING")).ToList();
        var env2 = Open(Envelope.Build(extra, Array.Empty<object?[]>(), new Dictionary<string, string>()));
        Assert.Contains("unknown: [newField]", Assert.Throws<ErcotUnitException>(() => ErcotApiClient.AssertFields(r.Fields, Array.Empty<string>(), env2, "t")).Message);
        ErcotApiClient.AssertFields(r.Fields, new[] { "newField" }, env2, "t");

        var missing = Envelope.Fields(r).Where(f => f.Item1 != "DSTFlag").ToList();
        var env3 = Open(Envelope.Build(missing, Array.Empty<object?[]>(), new Dictionary<string, string>()));
        Assert.Contains("missing: [DSTFlag]", Assert.Throws<ErcotUnitException>(() => ErcotApiClient.AssertFields(r.Fields, Array.Empty<string>(), env3, "t")).Message);
    }

    [Fact]
    public void Envelope_StreamsRowsInBatches_AndMapsByName()
    {
        var env = Open(RepoPaths.Fixture("api/asl_20261214.json"));
        var map = new ErcotRowMap(env.Fields);
        var batch = new List<ErcotCell[]>();
        var total = 0;
        while (env.ReadRows(5, batch) > 0)
        {
            Assert.True(batch.Count <= 5);
            total += batch.Count;
        }

        Assert.Equal(24, total);
        Assert.Equal(24, env.RowsRead);
        Assert.True(env.Ended);
        Assert.Equal(7, map["DSTFlag"]);
    }

    [Fact]
    public void Envelope_DataBeforeFieldsFails()
    {
        var json = Envelope.Build(Envelope.Fields(ErcotReports.DamSpp), Array.Empty<object?[]>(), new Dictionary<string, string>(), dataBeforeFields: true);
        var ex = Assert.Throws<ErcotEnvelopeException>(() => Open(json));
        Assert.False(ex.Transient);
    }

    [Fact]
    public void Envelope_EmptyOrNonJsonBodyIsTransient()
    {
        Assert.True(Assert.Throws<ErcotEnvelopeException>(() => ErcotEnvelope.Open(Array.Empty<byte>())).Transient);
        Assert.True(Assert.Throws<ErcotEnvelopeException>(() => Open("<html>maintenance</html>")).Transient);
    }

    [Fact]
    public void Envelope_ARowOfTheWrongWidthFails()
    {
        var json = Envelope.Build(Envelope.Fields(ErcotReports.DamSpp), new[] { new object?[] { "2026-12-18", "01:00", "X" } }, new Dictionary<string, string>());
        var env = Open(json);
        Assert.Throws<ErcotEnvelopeException>(() => env.ReadRows(10, new List<ErcotCell[]>()));
    }

    [Fact]
    public void NumbersKeepTheirTextAndNeverPassThroughDouble()
    {
        var json = Envelope.Build(Envelope.Fields(ErcotReports.DamSpp), new[] { new object?[] { "2026-12-18", "01:00", "X", 1, false } },
            new Dictionary<string, string>()).Replace(",1,false]", ",36.340000000000003,false]");
        var env = Open(json);
        var batch = new List<ErcotCell[]>();
        env.ReadRows(10, batch);
        Assert.Equal("36.340000000000003", batch[0][3].Text);
        Assert.Throws<ErcotParseException>(() => ErcotValues.ParsePrice(batch[0][3].Text, "t"));
    }
}
