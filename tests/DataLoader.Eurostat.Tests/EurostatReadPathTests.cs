using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Eurostat.Tests;

/// <summary>
/// CODER sanity checks of the read path against the saved live bodies (design §13a) and small
/// synthetic ones: probe parsing, the fallback, decoding, the 413 loop and the run stops.
/// </summary>
public class EurostatReadPathTests
{
    private const string Base = "https://ec.europa.eu/eurostat/api/dissemination/";

    [Theory]
    [InlineData("nrg_cb_gasm", "20261216100000", "20261215220000", 130492)]
    [InlineData("nrg_cb_pem", "20261211100000", "20261204220000", 213137)]
    [InlineData("nrg_chdd_m", "20260508090000", "20260420210000", 34224)]   // annotations in another order
    [InlineData("nrg_ti_gasm", "20261216100000", "20261215220000", 2652971)]
    [InlineData("nrg_te_gasm", "20261216100000", "20261215220000", 2465343)]
    public void Dataflow_annotations_are_read_by_type(string code, string data, string structure, long obsCount)
    {
        var result = EurostatDataflowParser.Parse(code, TestSupport.Fixture($"dataflow/{code}.xml"));
        Assert.Equal(data, result.Token!.DataToken);
        Assert.Equal(structure, result.Token.StructureToken);
        Assert.Equal(obsCount, result.ObsCount);
        Assert.Equal(EurostatProbeSource.Dataflow, result.Source);
    }

    [Theory]
    [InlineData("nrg_cb_gasm", "20261216220000", "20261215220000")]
    [InlineData("nrg_chdd_m", "20260508090000", "20260420210000")]
    [InlineData("nrg_ti_gasm", "20261216220000", "20261215220000")]
    public void Fallback_body_gives_a_token_without_obs_count(string code, string data, string structure)
    {
        var result = EurostatDataflowParser.ParseFallback(code, TestSupport.Fixture($"fallback/{code}.json"), out var error);
        Assert.Null(error);
        Assert.Equal(data, result.Token!.DataToken);
        Assert.Equal(structure, result.Token.StructureToken);
        Assert.Null(result.ObsCount);
    }

    [Fact]
    public async Task Probe_falls_back_after_an_html_page_and_refuses_a_404_without_fallback()
    {
        var settings = TestSupport.Settings(s => s.RetryCount = 1);
        var html = new StubHandler()
            .On($"{Base}sdmx/2.1/dataflow/ESTAT/nrg_chdd_m", HttpStatusCode.OK, "<html><body>maintenance</body></html>", "text/html")
            .On($"{Base}statistics/1.0/data/nrg_chdd_m?lang=EN&lastTimePeriod=1", HttpStatusCode.OK, TestSupport.Fixture("fallback/nrg_chdd_m.json"));
        var probe = new EurostatReleaseProbe(TestSupport.Api(html, settings), settings, NullLogger.Instance, TestSupport.NoDelay);

        var result = await probe.ProbeAsync(EurostatDescriptors.ChddM, CancellationToken.None);
        Assert.Equal(EurostatProbeSource.Fallback, result.Source);
        Assert.Equal(3, html.Requests.Count); // 2 dataflow attempts, then the fallback

        var notFound = new StubHandler()
            .On($"{Base}sdmx/2.1/dataflow/ESTAT/nrg_chdd_m", HttpStatusCode.NotFound, TestSupport.Fixture("errors/sdmx_fault_404.xml"), "application/xml");
        probe = new EurostatReleaseProbe(TestSupport.Api(notFound, settings), settings, NullLogger.Instance, TestSupport.NoDelay);
        result = await probe.ProbeAsync(EurostatDescriptors.ChddM, CancellationToken.None);
        Assert.False(result.Succeeded);
        Assert.Contains("fault 100", result.Error);
        Assert.Single(notFound.Requests);
    }

    [Fact]
    public async Task Probe_403_stops_the_run()
    {
        var settings = TestSupport.Settings();
        var handler = new StubHandler().On($"{Base}sdmx/2.1/dataflow/ESTAT/nrg_chdd_m", HttpStatusCode.Forbidden, "denied", "text/plain");
        var probe = new EurostatReleaseProbe(TestSupport.Api(handler, settings), settings, NullLogger.Instance, TestSupport.NoDelay);
        await Assert.ThrowsAsync<EurostatRunStopException>(() => probe.ProbeAsync(EurostatDescriptors.ChddM, CancellationToken.None));
    }

    [Fact]
    public async Task Full_chdd_body_stages_every_value_and_applies_once_after_two_async_resends()
    {
        var settings = TestSupport.Settings();
        var dataUrl = $"{Base}statistics/1.0/data/nrg_chdd_m?lang=EN";
        var handler = new StubHandler()
            .On(dataUrl, (HttpStatusCode)413, TestSupport.Fixture("errors/async_413.json"))
            .On(dataUrl, (HttpStatusCode)413, TestSupport.Fixture("errors/async_413.json"))
            .On(dataUrl, HttpStatusCode.OK, TestSupport.Fixture("full_nrg_chdd_m.json"));
        var writer = new RecordingWriter(EurostatDescriptors.ChddM);
        var reader = new EurostatSourceReader(EurostatDescriptors.ChddM, TestSupport.Api(handler, settings), writer, settings,
            NullLogger.Instance, TestSupport.NoDelay);

        var probe = EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));
        var unit = Unit(EurostatDescriptors.ChddM, probe);
        var outcome = await reader.ReadAsync(unit, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(new[] { dataUrl, dataUrl, dataUrl }, handler.Requests); // the identical URL, resent
        Assert.Equal(2, outcome.AsyncResends);
        Assert.Equal(34_224, outcome.ValuedRows);
        Assert.Equal(0, outcome.StatusOnlyRows);
        Assert.Equal(34_224, writer.Rows.Count);
        Assert.Equal(35, outcome.Codes); // freq 1 + unit 1 + indic_nrg 2 + geo 31
        Assert.Equal(34_224, writer.Parameter("@ExpectedValues"));
        Assert.Equal(new DateTime(1980, 1, 1), writer.Parameter("@PeriodOldest"));
        Assert.Equal(new DateTime(2025, 12, 1), writer.Parameter("@PeriodLatest"));
        Assert.Equal(probe.Token!.UpdateData, writer.Parameter("@UpdateData"));
        Assert.Equal("27.0", writer.Parameter("@DsdVersion"));
        Assert.Equal(0.01m, writer.Applied!.MaxDeleteFraction);
        Assert.False(writer.Applied.ShrinkExempt);
        Assert.All(writer.Rows, r => Assert.Equal(8, r.Length));
    }

    [Fact]
    public async Task Synthetic_body_decodes_every_dimension_status_only_cells_and_flag_splits()
    {
        // freq has TWO codes here, so the first dimension really is decoded (the legacy forced it to 0).
        var dataset = new EurostatDatasetDescriptor
        {
            Code = "nrg_chdd_m",
            DimensionIds = new[] { "freq", "unit", "indic_nrg", "geo", "time" },
            DimensionColumns = new[] { "Freq", "Unit", "IndicNrg", "Geo" },
            AllowedFreq = new[] { "M", "Q" }
        };
        var body = Synthetic(valueArray: true);
        var settings = TestSupport.Settings(s => s.StageBatchRows = 5);
        var handler = new StubHandler().On($"{Base}statistics/1.0/data/nrg_chdd_m?lang=EN", HttpStatusCode.OK, body);
        var writer = new RecordingWriter(dataset);
        var reader = new EurostatSourceReader(dataset, TestSupport.Api(handler, settings), writer, settings,
            NullLogger.Instance, TestSupport.NoDelay);

        var outcome = await reader.ReadAsync(Unit(dataset, SyntheticProbe()), Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(14, outcome.ValuedRows);
        Assert.Equal(2, outcome.StatusOnlyRows);
        Assert.Equal(4, writer.StageCalls); // 16 rows in batches of 5

        // index 9 -> Q, NR, HDD, AT, 2026-02 = 8
        Assert.Contains(writer.Rows, r => Same(r, "Q", "NR", "HDD", "AT", new DateTime(2026, 2, 1), 8m, null, null));
        // index 2 -> M, NR, HDD, BE, 2026-01 = 2, flag bp
        Assert.Contains(writer.Rows, r => Same(r, "M", "NR", "HDD", "BE", new DateTime(2026, 1, 1), 2m, "bp", null));
        // index 1 -> status-only |C
        Assert.Contains(writer.Rows, r => Same(r, "M", "NR", "HDD", "AT", new DateTime(2026, 2, 1), null, null, "C"));
        // index 15 -> status-only m
        Assert.Contains(writer.Rows, r => Same(r, "Q", "NR", "CDD", "BE", new DateTime(2026, 2, 1), null, "m", null));
        // the value keeps its JSON text's decimals, never via double
        Assert.Contains(writer.Rows, r => r[5] is decimal d && d == 0.000m && d.Scale == 3);
    }

    [Fact]
    public async Task Object_form_value_decodes_the_same_rows()
    {
        var dataset = new EurostatDatasetDescriptor
        {
            Code = "nrg_chdd_m",
            DimensionIds = new[] { "freq", "unit", "indic_nrg", "geo", "time" },
            DimensionColumns = new[] { "Freq", "Unit", "IndicNrg", "Geo" },
            AllowedFreq = new[] { "M", "Q" }
        };
        var rows = new List<List<object?[]>>();
        foreach (var array in new[] { true, false })
        {
            var settings = TestSupport.Settings();
            var handler = new StubHandler().On($"{Base}statistics/1.0/data/nrg_chdd_m?lang=EN", HttpStatusCode.OK, Synthetic(array));
            var writer = new RecordingWriter(dataset);
            await new EurostatSourceReader(dataset, TestSupport.Api(handler, settings), writer, settings, NullLogger.Instance,
                TestSupport.NoDelay).ReadAsync(Unit(dataset, SyntheticProbe()), Guid.NewGuid(), CancellationToken.None);
            rows.Add(writer.Rows);
        }

        static string Render(object?[] r) => string.Join("|", r.Select(v => v?.ToString() ?? "null"));
        Assert.Equal(rows[0].Select(Render).OrderBy(x => x), rows[1].Select(Render).OrderBy(x => x));
    }

    [Fact]
    public async Task A_token_mismatch_fails_before_anything_is_staged()
    {
        var settings = TestSupport.Settings();
        var handler = new StubHandler().On($"{Base}statistics/1.0/data/nrg_chdd_m?lang=EN", HttpStatusCode.OK,
            TestSupport.Fixture("full_nrg_chdd_m.json"));
        var writer = new RecordingWriter(EurostatDescriptors.ChddM);
        var reader = new EurostatSourceReader(EurostatDescriptors.ChddM, TestSupport.Api(handler, settings), writer, settings,
            NullLogger.Instance, TestSupport.NoDelay);

        var probe = EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));
        var newer = new EurostatProbeResult
        {
            DatasetCode = probe.DatasetCode, ObsCount = probe.ObsCount, Source = probe.Source,
            Token = probe.Token! with { UpdateData = probe.Token!.UpdateData.AddHours(12) }
        };

        var ex = await Assert.ThrowsAsync<EurostatUnitException>(() =>
            reader.ReadAsync(Unit(EurostatDescriptors.ChddM, newer), Guid.NewGuid(), CancellationToken.None));
        Assert.Contains("stale cache node", ex.Message);
        Assert.Empty(writer.Rows);
        Assert.Null(writer.Applied);
    }

    [Fact]
    public async Task An_obs_count_mismatch_discards_the_stage()
    {
        var settings = TestSupport.Settings();
        var body = Encoding.UTF8.GetString(TestSupport.Fixture("full_nrg_chdd_m.json"))
            .Replace("{\"type\":\"OBS_COUNT\",\"title\":\"34224\"}", "{\"type\":\"OBS_COUNT\",\"title\":\"34225\"}");
        var handler = new StubHandler().On($"{Base}statistics/1.0/data/nrg_chdd_m?lang=EN", HttpStatusCode.OK, body);
        var writer = new RecordingWriter(EurostatDescriptors.ChddM);
        var reader = new EurostatSourceReader(EurostatDescriptors.ChddM, TestSupport.Api(handler, settings), writer, settings,
            NullLogger.Instance, TestSupport.NoDelay);

        var probe = EurostatDataflowParser.ParseFallback("nrg_chdd_m", TestSupport.Fixture("fallback/nrg_chdd_m.json"), out _);
        var ex = await Assert.ThrowsAsync<EurostatUnitException>(() =>
            reader.ReadAsync(Unit(EurostatDescriptors.ChddM, probe), Guid.NewGuid(), CancellationToken.None));
        Assert.Contains("OBS_COUNT is 34,225", ex.Message);
        Assert.True(writer.Discarded);
        Assert.Null(writer.Applied);
    }

    [Theory]
    [InlineData(200, "<!DOCTYPE html><html>down for maintenance</html>", typeof(EurostatRunStopException), 4)]
    [InlineData(429, "{\"error\":[{\"status\":429,\"id\":429,\"label\":\"fair use\"}]}", typeof(EurostatRunStopException), 1)]
    [InlineData(404, "{\"error\":[{\"status\":404,\"id\":100,\"label\":\"ERR_NOT_FOUND_4\"}]}", typeof(EurostatUnitException), 1)]
    [InlineData(413, "{\"error\":[{\"status\":413,\"id\":413,\"label\":\"EXTRACTION_TOO_BIG: too many cells\"}]}", typeof(EurostatUnitException), 1)]
    [InlineData(200, "{\"error\":[{\"status\":403,\"id\":403,\"label\":\"denied\"}]}", typeof(EurostatRunStopException), 1)]
    [InlineData(302, "", typeof(EurostatUnitException), 1)]
    public async Task Status_matrix_rows(int status, string body, Type expected, int requests)
    {
        var settings = TestSupport.Settings(); // RetryCount 3
        var handler = new StubHandler().On($"{Base}statistics/1.0/data/nrg_chdd_m?lang=EN", (HttpStatusCode)status, body);
        var writer = new RecordingWriter(EurostatDescriptors.ChddM);
        var reader = new EurostatSourceReader(EurostatDescriptors.ChddM, TestSupport.Api(handler, settings), writer, settings,
            NullLogger.Instance, TestSupport.NoDelay);
        var probe = EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            reader.ReadAsync(Unit(EurostatDescriptors.ChddM, probe), Guid.NewGuid(), CancellationToken.None));
        Assert.IsType(expected, ex);
        Assert.Equal(requests, handler.Requests.Count);
        Assert.Null(writer.Applied);
    }

    [Fact]
    public async Task Async_wait_gives_up_after_its_budget()
    {
        var settings = TestSupport.Settings(s => { s.AsyncRetryDelaySeconds = 45; s.AsyncMaxWaitSeconds = 135; });
        var handler = new StubHandler().On($"{Base}statistics/1.0/data/nrg_chdd_m?lang=EN", (HttpStatusCode)413,
            TestSupport.Fixture("errors/async_413.json"));
        var reader = new EurostatSourceReader(EurostatDescriptors.ChddM, TestSupport.Api(handler, settings),
            new RecordingWriter(EurostatDescriptors.ChddM), settings, NullLogger.Instance, TestSupport.NoDelay);
        var probe = EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));

        var ex = await Assert.ThrowsAsync<EurostatUnitException>(() =>
            reader.ReadAsync(Unit(EurostatDescriptors.ChddM, probe), Guid.NewGuid(), CancellationToken.None));
        Assert.Contains("still asynchronous", ex.Message);
        Assert.Equal(4, handler.Requests.Count); // the first try + 3 resends (135 / 45)
    }

    [Fact]
    public void Token_lag_is_reported_only_past_the_warning_horizon()
    {
        var probe = EurostatDataflowParser.Parse("nrg_cb_gasm", TestSupport.Fixture("dataflow/nrg_cb_gasm.xml"));
        var older = new EurostatReleaseToken(probe.Token!.UpdateData.AddDays(-5), probe.Token.UpdateStructure);
        var loaded = new Dictionary<string, EurostatReleaseToken> { ["nrg_cb_gasm"] = older };
        var published = probe.Token.UpdateData.UtcDateTime;

        Assert.Empty(EurostatLoadValidator.TokenLagFindings(new[] { probe }, loaded, published.AddHours(29), 30));
        Assert.Single(EurostatLoadValidator.TokenLagFindings(new[] { probe }, loaded, published.AddHours(31), 30));
        loaded["nrg_cb_gasm"] = probe.Token;
        Assert.Empty(EurostatLoadValidator.TokenLagFindings(new[] { probe }, loaded, published.AddHours(300), 30));
    }

    // ---- helpers ----------------------------------------------------------------------------

    private static EurostatWorkUnit Unit(EurostatDatasetDescriptor dataset, EurostatProbeResult probe) => new()
    {
        Dataset = dataset,
        Kind = EurostatUnitKind.Release,
        Key = EurostatWorkUnitProvider.ReleaseKey(dataset.Code, probe.Token!, 1),
        DisplayName = dataset.Code,
        Probe = probe
    };

    private static EurostatProbeResult SyntheticProbe() => new()
    {
        DatasetCode = "nrg_chdd_m",
        Token = new EurostatReleaseToken(DateTimeOffset.Parse("2026-12-16T11:00:00+01:00"), DateTimeOffset.Parse("2026-12-15T23:00:00+01:00")),
        ObsCount = 14,
        Source = EurostatProbeSource.Dataflow
    };

    /// <summary>
    /// size [2,1,2,2,2] = 16 cells, row-major with time fastest. Nulls at 1 and 15 (14 values);
    /// status: 1 "|C" and 15 "m" (status-only), 2 "bp" (with a value). freq uses the array index form.
    /// </summary>
    private static string Synthetic(bool valueArray)
    {
        var values = new decimal?[] { 1.5m, null, 2m, 0.000m, 3.25m, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, null };
        string Num(decimal v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var value = valueArray
            ? "[" + string.Join(",", values.Select(v => v is { } d ? Num(d) : "null")) + "]"
            : "{" + string.Join(",", values.Select((v, i) => (v, i)).Where(x => x.v is not null)
                  .Reverse().Select(x => $"\"{x.i}\":{Num(x.v!.Value)}")) + "}";

        return "{\"version\":\"2.0\",\"class\":\"dataset\",\"label\":\"Synthetic\",\"source\":\"ESTAT\"," +
               "\"updated\":\"2026-12-16T11:00:00+0100\",\"value\":" + value + "," +
               "\"status\":{\"1\":\"|C\",\"2\":\"bp\",\"15\":\"m\"}," +
               "\"id\":[\"freq\",\"unit\",\"indic_nrg\",\"geo\",\"time\"],\"size\":[2,1,2,2,2]," +
               "\"dimension\":{" +
               "\"freq\":{\"category\":{\"index\":[\"M\",\"Q\"],\"label\":{\"M\":\"Monthly\",\"Q\":\"Quarterly\"}}}," +
               "\"unit\":{\"category\":{\"index\":{\"NR\":0},\"label\":{\"NR\":\"Number\"}}}," +
               "\"indic_nrg\":{\"category\":{\"index\":{\"HDD\":0,\"CDD\":1},\"label\":{\"HDD\":\"Heating\",\"CDD\":\"Cooling\"}}}," +
               "\"geo\":{\"category\":{\"index\":{\"AT\":0,\"BE\":1},\"label\":{\"AT\":\"Austria\",\"BE\":\"Belgium\"}}}," +
               "\"time\":{\"category\":{\"index\":{\"2026-01\":0,\"2026-02\":1},\"label\":{\"2026-01\":\"2026-01\",\"2026-02\":\"2026-02\"}}}}," +
               "\"extension\":{\"id\":\"NRG_CHDD_M\",\"datastructure\":{\"version\":\"27.0\"}," +
               "\"annotation\":[{\"type\":\"OBS_COUNT\",\"title\":\"14\"},{\"type\":\"UPDATE_DATA\",\"date\":\"2026-12-16T11:00:00+0100\"}," +
               "{\"type\":\"UPDATE_STRUCTURE\",\"date\":\"2026-12-15T23:00:00+0100\"}]," +
               "\"status\":{\"label\":{\"bp\":\"break, provisional\",\"m\":\"missing\",\"|C\":\"|confidential\"}}}}";
    }

    private static bool Same(object?[] row, string freq, string unit, string indic, string geo, DateTime period,
        decimal? value, string? flag, string? conf) =>
        (string?)row[0] == freq && (string?)row[1] == unit && (string?)row[2] == indic && (string?)row[3] == geo &&
        (DateTime)row[4]! == period && (decimal?)row[5] == value && (string?)row[6] == flag && (string?)row[7] == conf;
}
