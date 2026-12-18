using System.Text;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.Eurostat.Tests;

/// <summary>
/// The release token and the probe status matrix (design §3.1, §3.2, §4.1; §12 "probe parsing by
/// AnnotationType, whatever the order; the fallback probe; probe-failed units download nothing").
/// </summary>
public class EurostatProbeTests
{
    private static readonly EurostatDatasetDescriptor Chdd = EurostatDescriptors.ChddM;

    private sealed record ProbeRun(EurostatProbeResult? Result, Exception? Error, RoutedHandler Http, DelayRecorder Delays, ListLogger Log);

    private static async Task<ProbeRun> Probe(RoutedHandler http, Action<EurostatSettings>? tweak = null, EurostatDatasetDescriptor? dataset = null)
    {
        var settings = TestSupport.Settings(tweak);
        var delays = new DelayRecorder();
        var log = new ListLogger();
        var api = new EurostatApiClient(new HttpClient(http), new HttpClient(http), settings, log);
        var probe = new EurostatReleaseProbe(api, settings, log, delays.Delay);
        try
        {
            return new ProbeRun(await probe.ProbeAsync(dataset ?? Chdd, CancellationToken.None), null, http, delays, log);
        }
        catch (Exception ex)
        {
            return new ProbeRun(null, ex, http, delays, log);
        }
    }

    private static Func<HttpResponseMessage> Fallback(string code = "nrg_chdd_m") =>
        () => R.Bytes(200, TestSupport.Fixture($"fallback/{code}.json"));

    private static Func<HttpResponseMessage> RealDataflow(string code = "nrg_chdd_m") =>
        () => R.Bytes(200, TestSupport.Fixture($"dataflow/{code}.xml"), "application/xml");

    // ---- the token -----------------------------------------------------------------------------

    [Fact]
    public void Token_is_both_annotations_as_UTC_whatever_their_order()
    {
        var forward = Xml.Dataflow("nrg_cb_gasm", "2026-12-16T11:00:00+0100", "2026-07-15T23:00:00+0200", "130492");
        var reverse = Xml.Dataflow("nrg_cb_gasm", "2026-12-16T11:00:00+0100", "2026-07-15T23:00:00+0200", "130492", reverse: true);

        foreach (var xml in new[] { forward, reverse })
        {
            var result = EurostatDataflowParser.Parse("nrg_cb_gasm", Encoding.UTF8.GetBytes(xml));
            Assert.Equal("20261216100000", result.Token!.DataToken);      // +0100 (CET)
            Assert.Equal("20260715210000", result.Token.StructureToken);  // +0200 (CEST)
            Assert.Equal(130492, result.ObsCount);
            Assert.Equal("211.0", result.DsdVersion);
        }
    }

    [Fact]
    public void Real_chdd_dataflow_lists_UPDATE_STRUCTURE_before_UPDATE_DATA_and_still_parses_by_type()
    {
        var xml = Encoding.UTF8.GetString(TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));
        Assert.True(xml.IndexOf("UPDATE_STRUCTURE", StringComparison.Ordinal) < xml.IndexOf(">UPDATE_DATA<", StringComparison.Ordinal));

        var result = EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));
        Assert.Equal(new DateTimeOffset(2026, 5, 8, 9, 0, 0, TimeSpan.Zero), result.Token!.UpdateData.ToUniversalTime());
        Assert.Equal("1980-01", result.PeriodOldest);
        Assert.Equal("2025-12", result.PeriodLatest);
        Assert.Equal("27.0", result.DsdVersion);
    }

    [Fact]
    public void Dissemination_timestamps_are_not_part_of_the_token()
    {
        var a = Xml.Dataflow("nrg_cb_gasm", "2026-12-16T11:00:00+0100", "2026-12-15T23:00:00+0100", "5",
            extra: new[] { ("DISSEMINATION_TIMESTAMP_GLOBAL", "2026-12-16T23:00:00+0100") });
        var b = Xml.Dataflow("nrg_cb_gasm", "2026-12-16T11:00:00+0100", "2026-12-15T23:00:00+0100", "7",
            extra: new[] { ("DISSEMINATION_TIMESTAMP_GLOBAL", "2026-12-20T23:00:00+0100") });

        var ta = EurostatDataflowParser.Parse("nrg_cb_gasm", Encoding.UTF8.GetBytes(a)).Token!;
        var tb = EurostatDataflowParser.Parse("nrg_cb_gasm", Encoding.UTF8.GetBytes(b)).Token!;

        // Neither DISSEMINATION_TIMESTAMP_* nor OBS_COUNT moves the key.
        Assert.Equal(EurostatWorkUnitProvider.ReleaseKey("nrg_cb_gasm", ta, 1), EurostatWorkUnitProvider.ReleaseKey("nrg_cb_gasm", tb, 1));
    }

    [Fact]
    public void A_data_change_under_UPDATE_STRUCTURE_alone_moves_the_key()
    {
        var before = new EurostatReleaseToken(DateTimeOffset.Parse("2026-05-08T11:00:00+02:00"), DateTimeOffset.Parse("2026-04-20T23:00:00+02:00"));
        var after = before with { UpdateStructure = DateTimeOffset.Parse("2026-05-20T23:00:00+02:00") };
        Assert.NotEqual(EurostatWorkUnitProvider.ReleaseKey("nrg_chdd_m", before, 1), EurostatWorkUnitProvider.ReleaseKey("nrg_chdd_m", after, 1));
    }

    [Fact]
    public void The_same_instant_in_another_offset_is_the_same_token_and_key()
    {
        var cet = new EurostatReleaseToken(DateTimeOffset.Parse("2026-12-16T11:00:00+01:00"), DateTimeOffset.Parse("2026-12-15T23:00:00+01:00"));
        var utc = new EurostatReleaseToken(DateTimeOffset.Parse("2026-12-16T10:00:00Z"), DateTimeOffset.Parse("2026-12-15T22:00:00Z"));
        Assert.True(cet.SameInstantsAs(utc));
        Assert.Equal(EurostatWorkUnitProvider.ReleaseKey("x", cet, 1), EurostatWorkUnitProvider.ReleaseKey("x", utc, 1));
    }

    [Fact]
    public void An_absent_UPDATE_STRUCTURE_renders_struct_none_with_a_warning()
    {
        var warnings = new List<string>();
        var xml = Xml.Dataflow("nrg_cb_pem", "2026-12-11T11:00:00+0100", null, "213137");
        var result = EurostatDataflowParser.Parse("nrg_cb_pem", Encoding.UTF8.GetBytes(xml), warnings);

        Assert.Null(result.Token!.UpdateStructure);
        Assert.Equal("none", result.Token.StructureToken);
        Assert.Equal("nrg_cb_pem;data=20261211100000;struct=none;epoch=1", EurostatWorkUnitProvider.ReleaseKey("nrg_cb_pem", result.Token, 1));
        Assert.Single(warnings, w => w.Contains("struct=none"));
    }

    [Theory]
    [InlineData("2026-12-16T11:00:00+0100", true, "20261216100000")]
    [InlineData("2026-07-16T11:00:00+0200", true, "20260716090000")]
    [InlineData("2026-12-16T00:30:00+0100", true, "20261215233000")]   // crosses midnight into the previous UTC day
    [InlineData("2026-12-16T11:00:00+01:00", false, null)]             // colon in the offset
    [InlineData("2026-12-16T11:00:00Z", false, null)]
    [InlineData("2026-12-16T11:00:00", false, null)]
    [InlineData("2026-12-16 11:00:00+0100", false, null)]
    [InlineData("2026-12-16T11:00+0100", false, null)]
    [InlineData("2026-02-30T11:00:00+0100", false, null)]              // impossible date
    [InlineData("2026-12-16T11:00:00+0160", false, null)]              // impossible offset
    [InlineData("", false, null)]
    public void Vendor_timestamps_are_strict_and_convert_to_UTC(string text, bool ok, string? token)
    {
        Assert.Equal(ok, EurostatTime.TryParseVendorTimestamp(text, out var value));
        if (ok) Assert.Equal(token, EurostatTime.Token(value));
    }

    [Theory]
    [InlineData("2026-12-16T11:00:00+01:00", null, "130492", "UPDATE_DATA")]     // not yyyy-MM-ddTHH:mm:ss±hhmm
    [InlineData(null, "2026-12-15T23:00:00+0100", "130492", "UPDATE_DATA")]       // UPDATE_DATA missing
    [InlineData("2026-12-16T11:00:00+0100", "2026-12-15", "130492", "UPDATE_STRUCTURE")]
    [InlineData("2026-12-16T11:00:00+0100", "2026-12-15T23:00:00+0100", null, "OBS_COUNT")]
    [InlineData("2026-12-16T11:00:00+0100", "2026-12-15T23:00:00+0100", "0", "OBS_COUNT")]
    [InlineData("2026-12-16T11:00:00+0100", "2026-12-15T23:00:00+0100", "12.5", "OBS_COUNT")]
    public void A_dataflow_without_a_parseable_token_or_count_is_unusable(string? data, string? structure, string? count, string named)
    {
        var xml = Xml.Dataflow("nrg_cb_gasm", data, structure, count);
        var ex = Assert.Throws<EurostatProbeUnusableException>(() => EurostatDataflowParser.Parse("nrg_cb_gasm", Encoding.UTF8.GetBytes(xml)));
        Assert.Contains(named, ex.Message);
    }

    [Fact]
    public void A_duplicated_or_foreign_dataflow_is_unusable()
    {
        var duplicated = Xml.Dataflow("nrg_cb_gasm", "2026-12-16T11:00:00+0100", null, "5",
            extra: new[] { ("UPDATE_DATA", "2026-12-17T11:00:00+0100") });
        Assert.Throws<EurostatProbeUnusableException>(() => EurostatDataflowParser.Parse("nrg_cb_gasm", Encoding.UTF8.GetBytes(duplicated)));

        var foreign = Xml.Dataflow("nrg_cb_gasm", "2026-12-16T11:00:00+0100", null, "5", id: "NRG_CB_PEM");
        Assert.Throws<EurostatProbeUnusableException>(() => EurostatDataflowParser.Parse("nrg_cb_gasm", Encoding.UTF8.GetBytes(foreign)));
    }

    [Fact]
    public void Html_and_soap_bodies_are_told_apart()
    {
        Assert.Throws<EurostatProbeNotXmlException>(() =>
            EurostatDataflowParser.Parse("nrg_chdd_m", Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>down</body></html>")));
        Assert.Throws<EurostatProbeNotXmlException>(() =>
            EurostatDataflowParser.Parse("nrg_chdd_m", Encoding.UTF8.GetBytes("<html><body>down</body></html>")));
        Assert.Throws<EurostatProbeNotXmlException>(() => EurostatDataflowParser.Parse("nrg_chdd_m", ReadOnlyMemory<byte>.Empty));

        var soap = Assert.Throws<EurostatProbeUnusableException>(() =>
            EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("errors/sdmx_async_200.xml")));
        Assert.IsNotType<EurostatProbeNotXmlException>(soap);
    }

    [Fact]
    public void Fallback_body_never_supplies_OBS_COUNT_and_checks_the_dataset_id()
    {
        var result = EurostatDataflowParser.ParseFallback("nrg_cb_gasm", TestSupport.Fixture("fallback/nrg_cb_gasm.json"), out var error);
        Assert.Null(error);
        Assert.Null(result.ObsCount);   // the body says 130516, but whether it counts the slice is unverified (§13 item 3)
        Assert.Equal(EurostatProbeSource.Fallback, result.Source);
        Assert.Equal("2026-11", result.PeriodLatest);

        Assert.Throws<EurostatProbeUnusableException>(() =>
            EurostatDataflowParser.ParseFallback("nrg_cb_pem", TestSupport.Fixture("fallback/nrg_cb_gasm.json"), out _));
    }

    // ---- the probe status matrix (§4.1) -----------------------------------------------------------

    [Fact]
    public async Task A_good_dataflow_is_one_request_and_no_fallback()
    {
        var run = await Probe(new RoutedHandler().Route(Urls.Dataflow("nrg_chdd_m"), RealDataflow()));
        Assert.Equal(EurostatProbeSource.Dataflow, run.Result!.Source);
        Assert.Equal(new[] { Urls.Dataflow("nrg_chdd_m") }, run.Http.Requests);
    }

    [Theory]
    [InlineData("no UPDATE_DATA")]
    [InlineData("no OBS_COUNT")]
    [InlineData("bad timestamp")]
    [InlineData("soap envelope")]
    [InlineData("wrong dataflow")]
    public async Task Vendor_drift_in_the_dataflow_falls_back_at_once_without_re_requesting(string drift)
    {
        var body = drift switch
        {
            "no UPDATE_DATA" => Xml.Dataflow("nrg_chdd_m", null, "2026-04-20T23:00:00+0200", "34224"),
            "no OBS_COUNT" => Xml.Dataflow("nrg_chdd_m", "2026-05-08T11:00:00+0200", "2026-04-20T23:00:00+0200", null),
            "bad timestamp" => Xml.Dataflow("nrg_chdd_m", "2026-05-08", "2026-04-20T23:00:00+0200", "34224"),
            "soap envelope" => Encoding.UTF8.GetString(TestSupport.Fixture("errors/sdmx_async_200.xml")),
            _ => Xml.Dataflow("nrg_chdd_m", "2026-05-08T11:00:00+0200", "2026-04-20T23:00:00+0200", "34224", id: "NRG_CB_GASM")
        };
        var http = new RoutedHandler()
            .Route(Urls.Dataflow("nrg_chdd_m"), () => R.Xml(body))
            .Route(Urls.Fallback("nrg_chdd_m"), Fallback());

        var run = await Probe(http);

        Assert.Equal(EurostatProbeSource.Fallback, run.Result!.Source);
        Assert.Equal(new[] { Urls.Dataflow("nrg_chdd_m"), Urls.Fallback("nrg_chdd_m") }, http.Requests);
        Assert.Equal("20260508090000", run.Result.Token!.DataToken);
        Assert.Null(run.Result.ObsCount);
        Assert.Contains(run.Log.At(LogLevel.Warning), w => w.Contains("trying the fallback probe"));
    }

    [Fact]
    public async Task An_html_page_is_re_requested_RetryCount_times_with_backoff_then_the_fallback()
    {
        var http = new RoutedHandler()
            .Route(Urls.Dataflow("nrg_chdd_m"), () => R.Html())
            .Route(Urls.Fallback("nrg_chdd_m"), Fallback());

        var run = await Probe(http, s => { s.RetryCount = 3; s.RetryDelayMs = 1000; });

        Assert.Equal(4, http.Count(Urls.Dataflow("nrg_chdd_m")));
        Assert.Equal(1, http.Count(Urls.Fallback("nrg_chdd_m")));
        Assert.Equal(new[] { 1.0, 2.0, 4.0 }, run.Delays.Waits.Select(w => w.TotalSeconds));
        Assert.Equal(EurostatProbeSource.Fallback, run.Result!.Source);
    }

    [Fact]
    public async Task An_html_page_that_clears_on_the_retry_needs_no_fallback()
    {
        var http = new RoutedHandler()
            .Route(Urls.Dataflow("nrg_chdd_m"), () => R.Html(), RealDataflow());

        var run = await Probe(http);

        Assert.Equal(EurostatProbeSource.Dataflow, run.Result!.Source);
        Assert.Equal(2, http.Requests.Count);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(400)]
    [InlineData(301)]
    [InlineData(302)]
    public async Task A_refused_dataflow_fails_the_probe_with_no_retry_and_no_fallback(int status)
    {
        var body = status == 404 ? Encoding.UTF8.GetString(TestSupport.Fixture("errors/sdmx_fault_404.xml")) : "<x/>";
        var http = new RoutedHandler()
            .Route(Urls.Dataflow("nrg_chdd_m"), () => R.Xml(body, status))
            .Route(Urls.Fallback("nrg_chdd_m"), Fallback());

        var run = await Probe(http);

        Assert.False(run.Result!.Succeeded);
        Assert.Null(run.Result.Token);
        Assert.Equal(new[] { Urls.Dataflow("nrg_chdd_m") }, http.Requests);
        Assert.Contains($"HTTP {status}", run.Result.Error);
        if (status == 404) Assert.Contains("fault 100", run.Result.Error);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(407)]
    [InlineData(429)]
    public async Task A_refusal_of_us_stops_the_run_with_no_retry_and_no_fallback(int status)
    {
        var http = new RoutedHandler()
            .Route(Urls.Dataflow("nrg_chdd_m"), () => R.Body(status, "refused", "text/plain"))
            .Route(Urls.Fallback("nrg_chdd_m"), Fallback());

        var run = await Probe(http);

        Assert.IsType<EurostatRunStopException>(run.Error);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    [InlineData(413)]
    public async Task A_transient_dataflow_answer_falls_back(int status)
    {
        var http = new RoutedHandler()
            .Route(Urls.Dataflow("nrg_chdd_m"), () => R.Body(status, "busy", "text/plain"))
            .Route(Urls.Fallback("nrg_chdd_m"), Fallback());

        var run = await Probe(http);

        Assert.Equal(EurostatProbeSource.Fallback, run.Result!.Source);
        Assert.Equal(new[] { Urls.Dataflow("nrg_chdd_m"), Urls.Fallback("nrg_chdd_m") }, http.Requests);
    }

    [Fact]
    public async Task A_transport_fault_on_the_dataflow_falls_back()
    {
        var http = new RoutedHandler()
            .Route(Urls.Dataflow("nrg_chdd_m"), () => throw new HttpRequestException("No such host is known."))
            .Route(Urls.Fallback("nrg_chdd_m"), Fallback());

        var run = await Probe(http);

        Assert.Equal(EurostatProbeSource.Fallback, run.Result!.Source);
        Assert.Contains(run.Log.At(LogLevel.Warning), w => w.Contains("No such host"));
    }

    [Theory]
    [InlineData("html")]
    [InlineData("503")]
    [InlineData("404 error under 200")]
    [InlineData("transport")]
    [InlineData("not a dataset")]
    public async Task Both_probes_failing_fails_the_probe_naming_both_causes(string fallbackFailure)
    {
        Func<HttpResponseMessage> fallback = fallbackFailure switch
        {
            "html" => () => R.Html(),
            "503" => () => R.Body(503, "busy", "text/plain"),
            "404 error under 200" => () => R.Json(R.ErrorBody(404, 100, "ERR_NOT_FOUND_4")),
            "transport" => () => throw new HttpRequestException("The SSL connection could not be established"),
            _ => () => R.Json("{\"class\":\"collection\"}")
        };
        var http = new RoutedHandler()
            .Route(Urls.Dataflow("nrg_chdd_m"), () => R.Body(503, "busy", "text/plain"))
            .Route(Urls.Fallback("nrg_chdd_m"), fallback);

        var run = await Probe(http);

        Assert.Null(run.Error);
        Assert.False(run.Result!.Succeeded);
        Assert.StartsWith("dataflow probe: ", run.Result.Error);
        Assert.Contains("; fallback probe: ", run.Result.Error);
        Assert.Equal(1, http.Count(Urls.Fallback("nrg_chdd_m")));
    }

    [Theory]
    [InlineData(429)]
    [InlineData(403)]
    public async Task A_refusal_on_the_fallback_also_stops_the_run(int status)
    {
        var http = new RoutedHandler()
            .Route(Urls.Dataflow("nrg_chdd_m"), () => R.Body(503, "busy", "text/plain"))
            .Route(Urls.Fallback("nrg_chdd_m"), () => R.Json(R.ErrorBody(status, status, "refused")));   // under HTTP 200

        var run = await Probe(http);

        Assert.IsType<EurostatRunStopException>(run.Error);
    }

    [Fact]
    public async Task Probe_urls_are_exactly_the_design_urls_even_without_a_trailing_slash_on_BaseUrl()
    {
        var http = new RoutedHandler()
            .Route(Urls.Dataflow("nrg_te_gasm"), () => R.Body(500, "x", "text/plain"))
            .Route(Urls.Fallback("nrg_te_gasm"), Fallback("nrg_te_gasm"));

        await Probe(http, s => s.BaseUrl = Urls.Base.TrimEnd('/'), EurostatDescriptors.TeGasm);

        Assert.Equal(new[]
        {
            "https://ec.europa.eu/eurostat/api/dissemination/sdmx/2.1/dataflow/ESTAT/nrg_te_gasm",
            "https://ec.europa.eu/eurostat/api/dissemination/statistics/1.0/data/nrg_te_gasm?lang=EN&lastTimePeriod=1"
        }, http.Requests);
        Assert.Empty(http.Unrouted);
    }

    [Fact]
    public void Data_url_is_the_legacy_url_with_no_filter()
    {
        var api = TestSupport.Api(new StubHandler());
        Assert.Equal("https://ec.europa.eu/eurostat/api/dissemination/statistics/1.0/data/nrg_ti_gasm?lang=EN", api.DataUri("nrg_ti_gasm"));
    }
}
