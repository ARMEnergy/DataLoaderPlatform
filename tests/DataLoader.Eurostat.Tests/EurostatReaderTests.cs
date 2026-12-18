using System.Text;
using DataLoader.Core.Sinks;
using Xunit;

namespace DataLoader.Eurostat.Tests;

/// <summary>
/// One unit's read (design §3.4, §3.5, §4.2, §7.2, §7.5): the data status matrix, the 413 resend loop,
/// every payload check that must fire BEFORE anything is applied, and the writer interaction (one apply
/// per dataset; a withdrawal-guard trip keeps the stage, everything else discards it).
/// </summary>
public class EurostatReaderTests
{
    private static readonly EurostatDatasetDescriptor Gasm = EurostatDescriptors.CbGasm;

    private static async Task<Exception> Fails(ReaderRig rig) =>
        await Assert.ThrowsAnyAsync<Exception>(() => rig.ReadAsync());

    private static void NothingApplied(ReaderRig rig) => Assert.False(rig.Applied, "nothing may be applied");

    // ---- §4.2 status matrix ---------------------------------------------------------------------

    [Theory]
    [InlineData(400, typeof(EurostatUnitException), "not retried")]
    [InlineData(404, typeof(EurostatUnitException), "not retried")]
    [InlineData(301, typeof(EurostatUnitException), "redirect, not followed")]
    [InlineData(307, typeof(EurostatUnitException), "redirect, not followed")]
    [InlineData(401, typeof(EurostatRunStopException), "run is stopped")]
    [InlineData(403, typeof(EurostatRunStopException), "run is stopped")]
    [InlineData(407, typeof(EurostatRunStopException), "run is stopped")]
    [InlineData(429, typeof(EurostatRunStopException), "run is stopped")]
    [InlineData(408, typeof(EurostatUnitException), "Transient")]
    [InlineData(500, typeof(EurostatUnitException), "Transient")]
    [InlineData(502, typeof(EurostatUnitException), "Transient")]
    [InlineData(503, typeof(EurostatUnitException), "Transient")]
    [InlineData(504, typeof(EurostatUnitException), "Transient")]
    public async Task Each_final_status_fails_as_the_matrix_says_with_one_request_and_nothing_staged(int status, Type expected, string says)
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe());
        rig.Http.Route(rig.DataUrl, () => R.Error(status, status == 404 ? 100 : status, "refused"));

        var ex = await Fails(rig);

        Assert.IsType(expected, ex);
        Assert.Contains(says, ex.Message);
        Assert.Single(rig.Http.Requests);   // the reader never re-asks; transient retries belong to the client policy
        Assert.Empty(rig.Writer.Sessions);
        Assert.Empty(rig.Delays.Waits);
    }

    [Fact]
    public async Task Extraction_too_big_fails_without_retry_and_points_at_the_slicing_contingency()
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe());
        rig.Http.Route(rig.DataUrl, () => R.Error(413, 413, "EXTRACTION_TOO_BIG: The requested extraction is too big"));

        var ex = await Fails(rig);

        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains("slicing contingency", ex.Message);
        Assert.Single(rig.Http.Requests);
        Assert.Empty(rig.Delays.Waits);
    }

    [Fact]
    public async Task A_maintenance_page_is_re_requested_with_backoff_then_stops_the_run()
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe(), s => { s.RetryCount = 3; s.RetryDelayMs = 500; });
        rig.Http.Route(rig.DataUrl, () => R.Html());

        var ex = await Fails(rig);

        Assert.IsType<EurostatRunStopException>(ex);
        Assert.Equal(4, rig.Http.Requests.Count);
        Assert.Equal(new[] { 0.5, 1.0, 2.0 }, rig.Delays.Waits.Select(w => w.TotalSeconds));
        Assert.Empty(rig.Writer.Sessions);
    }

    [Fact]
    public async Task A_maintenance_page_that_clears_within_the_retries_loads_normally()
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe());
        var json = body.Build();
        rig.Http.Route(rig.DataUrl, () => R.Html(), () => R.Json(json));

        var outcome = await rig.ReadAsync();

        Assert.Equal(2, rig.Http.Requests.Count);
        Assert.Equal(body.Values.Count, outcome.ValuedRows);
        Assert.True(rig.Applied);
    }

    [Fact]
    public async Task The_SDMX_async_envelope_on_the_data_path_is_not_JSON_and_is_treated_as_a_maintenance_page()
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe(), s => s.RetryCount = 1);
        rig.Http.Route(rig.DataUrl, () => R.Bytes(200, TestSupport.Fixture("errors/sdmx_async_200.xml"), "application/xml"));

        var ex = await Fails(rig);

        Assert.IsType<EurostatRunStopException>(ex);
        Assert.Contains("application/xml", ex.Message);
        Assert.Equal(2, rig.Http.Requests.Count);
        Assert.Empty(rig.Writer.Sessions);
    }

    [Theory]
    [InlineData(404, 100, typeof(EurostatUnitException))]
    [InlineData(400, 150, typeof(EurostatUnitException))]
    [InlineData(429, 429, typeof(EurostatRunStopException))]
    [InlineData(500, 500, typeof(EurostatUnitException))]
    public async Task An_error_under_HTTP_200_is_classified_by_its_inner_status(int inner, int id, Type expected)
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe());
        rig.Http.Route(rig.DataUrl, () => R.Json(R.ErrorBody(inner, id, "inner")));

        var ex = await Fails(rig);

        Assert.IsType(expected, ex);
        Assert.Single(rig.Http.Requests);
        Assert.Empty(rig.Writer.Sessions);
    }

    [Fact]
    public async Task A_413_under_HTTP_200_is_an_async_resend_too()
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe());
        var json = body.Build();
        rig.Http.Route(rig.DataUrl, () => R.Json(R.ErrorBody(413, 413, R.AsyncLabel)), () => R.Json(json));

        var outcome = await rig.ReadAsync();

        Assert.Equal(1, outcome.AsyncResends);
        Assert.Equal(new[] { TimeSpan.FromSeconds(45) }, rig.Delays.Waits);
        Assert.True(rig.Applied);
    }

    [Fact]
    public async Task A_transport_fault_after_the_policy_fails_the_unit_as_transient_not_as_a_run_stop()
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe());
        rig.Http.Route(rig.DataUrl, () => throw new HttpRequestException("Error while copying content to a stream."));

        var ex = await Fails(rig);

        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains("Transient", ex.Message);
        Assert.Empty(rig.Writer.Sessions);
    }

    [Fact]
    public async Task A_body_dropped_mid_copy_surfaces_as_a_retryable_transport_fault()
    {
        var body = new JsonStat(Gasm);
        var bytes = Encoding.UTF8.GetBytes(body.Build());
        var rig = ReaderRig.Empty(Gasm, body.Probe());
        rig.Http.Route(rig.DataUrl, () => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ShortContent(bytes[..(bytes.Length / 2)], bytes.Length)
        });
        var buffered = new EurostatBufferingHandler(rig.Settings.MaxBodyBytes) { InnerHandler = rig.Http };

        // The buffering handler turns the short read into HttpRequestException, which the client policy
        // retries and the reader reports as transient.
        Assert.True(EurostatHttp.IsTransport(new HttpRequestException("x")));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => rig.ReadAsync(buffered));

        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains("Transient", ex.Message);
        Assert.IsType<HttpRequestException>(ex.InnerException);
        Assert.Empty(rig.Writer.Sessions);
    }

    [Fact]
    public async Task A_body_over_MaxBodyMegabytes_fails_and_is_never_re_downloaded()
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe(), s => s.MaxBodyMegabytes = 1);
        var big = new byte[(1024 * 1024) + 10];
        Array.Fill(big, (byte)' ');
        rig.Http.Route(rig.DataUrl, () => R.Bytes(200, big));
        var buffered = new EurostatBufferingHandler(rig.Settings.MaxBodyBytes) { InnerHandler = rig.Http };

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => rig.ReadAsync(buffered));

        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains("MaxBodyMegabytes", ex.Message);
        Assert.Single(rig.Http.Requests);
        Assert.False(EurostatHttp.IsTransport(new EurostatBodyTooLargeException("x")));
    }

    // ---- §3.4 the 413 loop -------------------------------------------------------------------------

    [Fact]
    public async Task Asynchronous_413_resends_the_identical_url_every_45s_for_up_to_900s_then_fails_as_transient()
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe());   // shipped cadence: 45 s / 900 s
        rig.Http.Route(rig.DataUrl, () => R.Async());

        var ex = await Fails(rig);

        Assert.IsType<EurostatUnitException>(ex);          // never a run stop
        Assert.Contains("still asynchronous", ex.Message);
        Assert.Contains("Transient", ex.Message);
        Assert.Equal(21, rig.Http.Requests.Count);          // the first answer + 20 resends (900 / 45)
        Assert.All(rig.Http.Requests, u => Assert.Equal(rig.DataUrl, u));
        Assert.Equal(20, rig.Delays.Waits.Count);
        Assert.All(rig.Delays.Waits, w => Assert.Equal(TimeSpan.FromSeconds(45), w));
        Assert.Equal(900, rig.Delays.Waits.Sum(w => w.TotalSeconds));
        Assert.Empty(rig.Writer.Sessions);
    }

    [Theory]
    [InlineData("")]                                       // a bare 413
    [InlineData("{\"error\":[{\"status\":413,\"id\":413,\"label\":\"Something else\"}]}")]
    [InlineData("<html>busy</html>")]
    public async Task Any_413_other_than_EXTRACTION_TOO_BIG_is_resent(string error)
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe());
        var json = body.Build();
        rig.Http.Route(rig.DataUrl, () => R.Body(413, error), () => R.Json(json));

        var outcome = await rig.ReadAsync();

        Assert.Equal(1, outcome.AsyncResends);
        Assert.Equal(2, rig.Http.Requests.Count);
    }

    [Fact]
    public async Task The_async_wait_follows_its_settings()
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.Empty(Gasm, body.Probe(), s => { s.AsyncRetryDelaySeconds = 60; s.AsyncMaxWaitSeconds = 300; });
        var json = body.Build();
        rig.Http.Route(rig.DataUrl, () => R.Async(), () => R.Async(), () => R.Async(), () => R.Json(json));

        var outcome = await rig.ReadAsync();

        Assert.Equal(3, outcome.AsyncResends);
        Assert.Equal(new[] { 60.0, 60.0, 60.0 }, rig.Delays.Waits.Select(w => w.TotalSeconds));
        Assert.True(rig.Applied);

        var never = ReaderRig.Empty(Gasm, body.Probe(), s => { s.AsyncRetryDelaySeconds = 60; s.AsyncMaxWaitSeconds = 0; });
        never.Http.Route(never.DataUrl, () => R.Async());
        await Fails(never);
        Assert.Single(never.Http.Requests);   // AsyncMaxWaitSeconds 0: no resend at all
    }

    // ---- §3.5 payload validation: nothing staged or applied ------------------------------------------

    [Fact]
    public async Task UPDATE_STRUCTURE_mismatch_fails_before_staging()
    {
        var body = new JsonStat(Gasm);
        var probe = body.Probe();
        body.UpdateStructure = "2026-12-16T23:00:00+0100";   // a release landed between probe and download
        var rig = ReaderRig.For(body, probe: probe);

        var ex = await Fails(rig);

        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains("stale cache node", ex.Message);
        Assert.Empty(rig.Writer.Sessions);
        Assert.Single(rig.Http.Requests);   // no retry in this run: the next slot re-probes
    }

    [Fact]
    public async Task A_payload_without_UPDATE_STRUCTURE_mismatches_a_probe_that_had_one()
    {
        var body = new JsonStat(Gasm);
        var probe = body.Probe();
        body.UpdateStructure = null;
        var rig = ReaderRig.For(body, probe: probe);

        Assert.Contains("struct=none", (await Fails(rig)).Message);
        Assert.Empty(rig.Writer.Sessions);
    }

    [Fact]
    public async Task The_same_instants_in_another_offset_are_not_a_mismatch()
    {
        var body = new JsonStat(Gasm);
        var probe = body.Probe();
        body.Updated = "2026-12-16T10:00:00+0000";
        body.UpdateStructure = "2026-12-16T00:00:00+0200";
        var rig = ReaderRig.For(body, probe: probe);

        await rig.ReadAsync();

        Assert.True(rig.Applied);
    }

    [Fact]
    public async Task A_probe_without_UPDATE_STRUCTURE_accepts_the_payloads()
    {
        var body = new JsonStat(Gasm);
        var probe = body.Probe();
        var noStructure = new EurostatProbeResult
        {
            DatasetCode = probe.DatasetCode, ObsCount = probe.ObsCount, Source = probe.Source,
            Token = probe.Token! with { UpdateStructure = null }
        };
        var rig = ReaderRig.For(body, probe: noStructure);

        var outcome = await rig.ReadAsync();

        Assert.Equal(body.Token.UpdateStructure, outcome.Token.UpdateStructure);
        Assert.Equal(body.Token.UpdateStructure, rig.Writer.Session.Parameter("@UpdateStructure"));
    }

    [Fact]
    public async Task The_payloads_OBS_COUNT_must_equal_the_dataflows_before_anything_is_staged()
    {
        var body = new JsonStat(Gasm);
        var probe = body.Probe();
        body.ObsCount = (body.Values.Count + 1).ToString();
        var rig = ReaderRig.For(body, probe: probe);

        var ex = await Fails(rig);

        Assert.Contains("the dataflow's is", ex.Message);
        Assert.Empty(rig.Writer.Sessions);
    }

    [Fact]
    public async Task Fewer_values_than_OBS_COUNT_discards_the_stage_and_applies_nothing()
    {
        var body = new JsonStat(Gasm);
        var probe = body.Probe();          // OBS_COUNT 4 in the dataflow
        body.ObsCount = "4";
        body.Values.Remove(2);              // a short body: 3 values, both counts still say 4
        var rig = ReaderRig.For(body, probe: probe);

        var ex = await Fails(rig);

        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains("3 value(s) but its OBS_COUNT is 4", ex.Message);
        Assert.True(rig.Discarded);
        NothingApplied(rig);
    }

    [Fact]
    public async Task A_lastTimePeriod_slice_served_as_the_full_dataset_fails_completeness()
    {
        // The real fallback body is the cb_gasm cube cut to one month: 265 values under OBS_COUNT 130,516.
        var bytes = TestSupport.Fixture("fallback/nrg_cb_gasm.json");
        var probe = EurostatDataflowParser.ParseFallback("nrg_cb_gasm", bytes, out _);
        var rig = ReaderRig.Empty(Gasm, probe);
        rig.Http.Route(rig.DataUrl, () => R.Bytes(200, bytes));

        var ex = await Fails(rig);

        Assert.Contains("265 value(s) but its OBS_COUNT is 130,516", ex.Message);
        Assert.True(rig.Discarded);
        NothingApplied(rig);
    }

    [Fact]
    public async Task A_syntactically_truncated_body_is_re_requested_and_never_staged()
    {
        var body = new JsonStat(Gasm);
        var json = body.Build();
        var cut = json[..(json.Length * 2 / 3)];
        var rig = ReaderRig.Empty(Gasm, body.Probe(), s => s.RetryCount = 2);
        rig.Http.Route(rig.DataUrl, () => R.Json(cut));

        var ex = await Fails(rig);

        // Design §4.2: truncation fails the UNIT (other datasets still run); only HTML stops the run.
        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains("truncated or corrupt", ex.Message);
        Assert.Equal(3, rig.Http.Requests.Count);
        Assert.Empty(rig.Writer.Sessions);

        var healed = ReaderRig.Empty(Gasm, body.Probe());
        healed.Http.Route(healed.DataUrl, () => R.Json(cut), () => R.Json(json));
        await healed.ReadAsync();
        Assert.True(healed.Applied);
    }

    [Theory]
    [InlineData("geo", 0)]
    [InlineData("time", 0)]
    public async Task The_200_empty_bad_filter_shape_fails_and_is_never_an_empty_success(string dimension, int size)
    {
        // API §6.1: an unknown code (or a period beyond the data) in a filter answers 200 with value:{}
        // and that dimension's size 0. No filter is sent, so it is vendor drift.
        var body = new JsonStat(Gasm);
        var probe = body.Probe();
        body.Codes[dimension] = new List<string>();
        body.Values.Clear();
        body.ObsCount = probe.ObsCount!.ToString();
        var rig = ReaderRig.For(body, probe: probe);

        var ex = await Fails(rig);

        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains($"has size {size}", ex.Message);
        Assert.Contains("never an empty success", ex.Message);
        Assert.Empty(rig.Writer.Sessions);
    }

    [Fact]
    public async Task Zero_values_with_a_full_cube_fails_and_is_never_an_empty_success()
    {
        var body = new JsonStat(Gasm);
        var probe = body.Probe();
        body.Values.Clear();
        body.ObsCount = probe.ObsCount!.ToString();
        var rig = ReaderRig.For(body, probe: probe);

        var ex = await Fails(rig);

        Assert.Contains("never an empty success", ex.Message);
        NothingApplied(rig);
    }

    [Fact]
    public async Task An_OBS_COUNT_of_zero_or_none_cannot_prove_completeness()
    {
        foreach (var variant in new[] { "zero", "none" })
        {
            var body = new JsonStat(Gasm);
            var probe = new EurostatProbeResult { DatasetCode = Gasm.Code, Token = body.Token, Source = EurostatProbeSource.Fallback };
            if (variant == "zero") body.ObsCount = "0"; else body.OmitObsCount = true;
            var rig = ReaderRig.For(body, probe: probe);

            var ex = await Fails(rig);

            Assert.IsType<EurostatUnitException>(ex);
            Assert.Empty(rig.Writer.Sessions);
        }
    }

    [Fact]
    public async Task A_stage_that_loses_rows_is_caught_before_the_apply()
    {
        var body = new JsonStat(Gasm);
        var rig = ReaderRig.For(body);
        rig.Writer.LostRowsPerBatch = 1;

        var ex = await Fails(rig);

        Assert.Contains("staged for", ex.Message);
        Assert.True(rig.Discarded);
        NothingApplied(rig);
    }

    // ---- §7.2 / §7.4 / §7.5 the writer -----------------------------------------------------------------

    [Fact]
    public async Task One_unit_stages_in_batches_and_applies_exactly_once_after_the_last_batch()
    {
        var body = new JsonStat(Gasm);
        body.Codes["geo"] = new List<string> { "AT", "BE", "DE", "FR", "IT" };
        body.Codes["time"] = new List<string> { "2026-01", "2026-02", "2026-03", "2026-04" };
        body.Dense();
        var rig = ReaderRig.For(body, s => s.StageBatchRows = 6);

        await rig.ReadAsync();

        var session = rig.Writer.Session;
        Assert.Equal(new[] { 6, 6, 6, 2 }, session.BatchSizes);
        Assert.Equal(1, session.ApplyCalls);
        Assert.Equal(20, session.StagedRowsAtApply);
        Assert.Equal($"apply {Gasm.TableName}", rig.Events.Last());
        Assert.Equal(4, rig.Events.Count(e => e.StartsWith("stage ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_apply_carries_the_release_the_caps_and_ShrinkExempt_0()
    {
        var body = new JsonStat(Gasm);
        body.Status[3] = "p";
        var rig = ReaderRig.For(body, s => { s.MaxCellWithdrawFraction = 0.02m; s.MaxStructuralWithdrawFraction = 0.25m; });
        rig.AllowOlderRelease = true;

        await rig.ReadAsync();

        var s = rig.Writer.Session;
        var request = s.ApplyRequest!;
        Assert.Equal(0.02m, request.MaxDeleteFraction);                 // the CELL cap travels as @MaxDeleteFraction
        Assert.False(request.ShrinkExempt);
        Assert.Equal(0.25m, s.Parameter("@MaxStructuralWithdrawFraction"));
        Assert.DoesNotContain(request.ScopeParameters, p => p.Name == "@MaxCellWithdrawFraction");
        Assert.Equal(true, s.Parameter("@AllowOlderRelease"));
        Assert.Equal(body.Values.Count, s.Parameter("@ExpectedValues"));
        Assert.Equal(body.Token.UpdateData, s.Parameter("@UpdateData"));
        Assert.Equal(body.Token.UpdateStructure, s.Parameter("@UpdateStructure"));
        Assert.Equal(new DateTime(2026, 1, 1), s.Parameter("@PeriodOldest"));
        Assert.Equal(new DateTime(2026, 2, 1), s.Parameter("@PeriodLatest"));
        Assert.Equal("211.0", s.Parameter("@DsdVersion"));
        Assert.Equal("Synthetic dataset", s.Parameter("@TitleEn"));
        Assert.Equal("Release", s.Parameter("@LoadKind"));
        Assert.Equal(PipelineRig.RunId, s.Parameter("@RunId"));

        var codes = (System.Data.DataTable)s.Parameter("@Codes")!;
        Assert.Equal(6, codes.Rows.Count);   // freq M, nrg_bal IPRD, siec G3000, unit MIO_M3, geo AT + BE; never time
        Assert.DoesNotContain(codes.Rows.Cast<System.Data.DataRow>(), r => (string)r["DimensionId"] == "time");
        var statusLabels = (System.Data.DataTable)s.Parameter("@StatusLabels")!;
        Assert.Contains(statusLabels.Rows.Cast<System.Data.DataRow>(), r => (string)r["Status"] == "|C" && (string)r["LabelEn"] == "|confidential");
    }

    [Theory]
    [InlineData("Audit", false, "Audit")]
    [InlineData("Audit", true, "Audit")]
    [InlineData("Release", true, "Reload")]
    [InlineData("Release", false, "Release")]
    public async Task LoadKind_is_audit_reload_or_release(string kind, bool alreadyLoaded, string loadKind)
    {
        var rig = ReaderRig.For(new JsonStat(Gasm));
        rig.Kind = Enum.Parse<EurostatUnitKind>(kind);
        rig.TokenAlreadyLoaded = alreadyLoaded;

        await rig.ReadAsync();

        Assert.Equal(loadKind, rig.Writer.Session.Parameter("@LoadKind"));
    }

    [Fact]
    public async Task A_withdrawal_guard_trip_keeps_the_stage_for_diagnosis()
    {
        var rig = ReaderRig.For(new JsonStat(Gasm));
        rig.Writer.Apply = (_, _) => throw new StagedScopeApplyException(
            Gasm.TableName, StagedScopeFailureKind.ShrinkGuard, 51603, "Cell withdrawals 3 of 100 exceed the cap.", new Exception("51603"));

        var ex = await Fails(rig);

        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains("WITHDRAWAL GUARD", ex.Message);
        Assert.Contains("KEPT", ex.Message);
        Assert.False(rig.Discarded);
        Assert.Single(rig.Writer.Session.DiscardCauses);
        Assert.Equal(1, rig.Writer.Session.ApplyCalls);
    }

    [Theory]
    [InlineData(StagedScopeFailureKind.InvalidParameters, 51600)]
    [InlineData(StagedScopeFailureKind.ExpectedRowsMismatch, 51601)]
    [InlineData(StagedScopeFailureKind.OutOfScope, 51602)]
    [InlineData(StagedScopeFailureKind.ApplyLockTimeout, 51604)]
    public async Task Any_other_apply_refusal_discards_the_stage(StagedScopeFailureKind kind, int number)
    {
        var rig = ReaderRig.For(new JsonStat(Gasm));
        rig.Writer.Apply = (_, _) => throw new StagedScopeApplyException(Gasm.TableName, kind, number, "refused", new Exception());

        var ex = await Fails(rig);

        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains("discarded", ex.Message);
        Assert.True(rig.Discarded);
    }

    [Fact]
    public async Task An_older_release_51605_discards_the_stage_and_names_AllowOlderReleaseFor()
    {
        var rig = ReaderRig.For(new JsonStat(Gasm));
        var older = SqlErrors.Make(51605, "arm.usp_Apply_nrg_cb_gasm: the release is older than the loaded one.");
        Assert.Equal(51605, older.Number);
        rig.Writer.Apply = (_, _) => throw older;

        var ex = await Fails(rig);

        Assert.IsType<EurostatUnitException>(ex);
        Assert.Contains("AllowOlderReleaseFor", ex.Message);
        Assert.Contains("nrg_cb_gasm", ex.Message);
        Assert.True(rig.Discarded);
    }

    [Fact]
    public async Task An_unexpected_apply_failure_discards_the_stage_and_propagates()
    {
        var rig = ReaderRig.For(new JsonStat(Gasm));
        rig.Writer.Apply = (_, _) => throw new InvalidOperationException("returned no result row");

        var ex = await Fails(rig);

        Assert.IsType<InvalidOperationException>(ex);
        Assert.True(rig.Discarded);
    }

    [Fact]
    public async Task A_probe_failed_unit_is_refused_by_the_reader()
    {
        var rig = ReaderRig.Empty(Gasm, new JsonStat(Gasm).Probe());
        var unit = new EurostatWorkUnit
        {
            Dataset = Gasm,
            Kind = EurostatUnitKind.ProbeFailed,
            Key = EurostatWorkUnitProvider.ProbeFailedKey(Gasm.Code, Guid.NewGuid()),
            DisplayName = "x",
            Probe = EurostatProbeResult.Failed(Gasm.Code, "both failed")
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Reader().ReadAsync(unit, Guid.NewGuid(), CancellationToken.None));
        Assert.Empty(rig.Http.Requests);
    }

    [Fact]
    public async Task Changes_only_are_reported()
    {
        var rig = ReaderRig.For(new JsonStat(Gasm));
        rig.Writer.Apply = (_, _) => new StagedScopeApplyResult(0, 0, 0);   // a no-op token bump writes nothing

        var outcome = await rig.ReadAsync();

        Assert.Equal(0, outcome.Applied.Changed);
        Assert.Equal(4, outcome.ValuedRows);
    }
}
