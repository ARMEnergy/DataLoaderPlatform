using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Eurostat.Tests;

/// <summary>
/// Pins the review fixes of 2026-12-16: a held withdrawal-guard release is not re-downloaded (review #1),
/// the download has its own deadline that names the real cause (#2), status-label keys are checked
/// case-insensitively (#6), and a truncated JSON body fails the unit, not the run (tester finding).
/// </summary>
public class EurostatReviewFixTests
{
    // ---- review #1: a release that already tripped the guard -----------------------------------

    private sealed class HoldingState : IEurostatDatasetState
    {
        public List<EurostatStageHold> Holds { get; } = new();

        /// <summary>arm.Dataset's tokens (drives TokenAlreadyLoaded).</summary>
        public Dictionary<string, EurostatReleaseToken> Loaded { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyDictionary<string, EurostatReleaseToken>?> ReadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, EurostatReleaseToken>?>(Loaded);

        public Task<IReadOnlyList<EurostatStageHold>> ReadHoldsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<EurostatStageHold>>(Holds);
    }

    private static EurostatStageHold Hold(EurostatReleaseToken token, decimal cell = 0.01m, decimal structural = 0.10m) => new(
        "nrg_cb_gasm", Guid.Parse("11111111-2222-3333-4444-555555555555"),
        token.UpdateData.ToOffset(TimeSpan.FromHours(-6)), token.UpdateStructure?.ToOffset(TimeSpan.FromHours(-6)),
        130_000, 120_000, 9_000, 0, 0, cell, structural, new DateTime(2026, 12, 16, 10, 25, 0, DateTimeKind.Utc));

    private static (EurostatPipeline Pipeline, PipelineRig Rig) Build(HoldingState state, Action<EurostatSettings>? tweak = null)
    {
        var rig = new PipelineRig(s =>
        {
            s.EnabledDatasets = new List<string> { "nrg_cb_gasm" };
            tweak?.Invoke(s);
        }).ServeAll();

        var api = new EurostatApiClient(new HttpClient(rig.Http), new HttpClient(rig.Http), rig.Settings, rig.Log);
        var d = EurostatDescriptors.CbGasm;
        var writer = rig.Writers.Create(d.StagedTable, rig.Settings.ConnectionString, EurostatModule.WriterOptions(rig.Settings, d));
        var readers = new Dictionary<string, EurostatSourceReader>(StringComparer.OrdinalIgnoreCase)
        {
            [d.Code] = new EurostatSourceReader(d, api, writer, rig.Settings, rig.Log, rig.Delays.Delay)
        };
        var pipeline = new EurostatPipeline(new[] { d }, new EurostatReleaseProbe(api, rig.Settings, rig.Log, rig.Delays.Delay),
            new EurostatWorkUnitProvider(rig.Settings), readers, state, rig.LoadLog, rig.Settings, rig.Log);
        return (pipeline, rig);
    }

    [Fact]
    public async Task A_held_release_under_the_same_caps_fails_fast_without_a_download()
    {
        var state = new HoldingState();
        var (pipeline, rig) = Build(state);
        state.Holds.Add(Hold(rig.Bodies["nrg_cb_gasm"].Token));

        var result = await pipeline.ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.False(result.Success);
        Assert.Empty(rig.DataGets);                                  // no 42 MB re-download, no re-stage
        var failure = Assert.Single(rig.LoadLog.Failed);
        Assert.Contains("WITHDRAWAL GUARD (already held)", failure.Message);
        Assert.Contains("11111111-2222-3333-4444-555555555555", failure.Message);
        Assert.DoesNotContain("nrg_cb_gasm", rig.LoadLog.Completed.Select(k => k.Split(';')[0]));
    }

    [Theory]
    [InlineData(0.05, 0.10, false)]   // the owner raised the cell cap: downloaded and applied
    [InlineData(0.01, 0.20, false)]   // ... or the structural cap
    [InlineData(0.01, 0.10, true)]    // an on-demand run re-stages it for diagnosis
    public async Task A_raised_cap_or_an_on_demand_run_downloads_the_held_release_again(double cell, double structural, bool onDemand)
    {
        var state = new HoldingState();
        var (pipeline, rig) = Build(state, s =>
        {
            s.MaxCellWithdrawFraction = (decimal)cell;
            s.MaxStructuralWithdrawFraction = (decimal)structural;
        });
        state.Holds.Add(Hold(rig.Bodies["nrg_cb_gasm"].Token));

        var context = onDemand
            ? PipelineRig.Context(PipelineRig.Weekday, onDemand: true)
            : PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday);
        var result = await pipeline.ExecuteAsync(context);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(rig.DataGets);
        Assert.Single(rig.LoadLog.Succeeded);
    }

    [Fact]
    public async Task A_hold_for_another_release_does_not_block_the_new_one()
    {
        var state = new HoldingState();
        var (pipeline, rig) = Build(state);
        var token = rig.Bodies["nrg_cb_gasm"].Token;
        state.Holds.Add(Hold(token with { UpdateData = token.UpdateData.AddDays(-2) }));

        var result = await pipeline.ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(rig.DataGets);
    }

    /// <summary>The hold trips at 10:25 UTC on 12-16; the release was then loaded at 11:00 (a cap raise), caps restored.</summary>
    private static readonly DateTime LoadedAfterTrip = new(2026, 12, 16, 11, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("audit")]   // Saturday 06:20 Central: the audit unit of the loaded release
    [InlineData("epoch")]   // ReloadEpoch bumped: a reload of the loaded release
    public async Task A_hold_superseded_by_a_later_load_is_ignored(string kind)
    {
        var state = new HoldingState();
        var (pipeline, rig) = Build(state, s => { if (kind == "epoch") s.ReloadEpoch = 2; });
        var token = rig.Bodies["nrg_cb_gasm"].Token;
        state.Loaded["nrg_cb_gasm"] = token;
        state.Holds.Add(Hold(token) with { ReleaseLoadedAtUtc = LoadedAfterTrip });

        var slot = kind == "audit" ? PipelineRig.AuditSlot : PipelineRig.Weekday;
        var result = await pipeline.ExecuteAsync(PipelineRig.Context(slot, slot));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(rig.DataGets);
        var key = Assert.Single(rig.LoadLog.Succeeded).Key;
        Assert.Contains(kind == "audit" ? ";audit=20261219" : ";epoch=2", key);
    }

    [Fact]
    public async Task Without_a_load_time_a_loaded_token_still_supersedes_the_hold()
    {
        var state = new HoldingState();
        var (pipeline, rig) = Build(state, s => s.ReloadEpoch = 2);
        var token = rig.Bodies["nrg_cb_gasm"].Token;
        state.Loaded["nrg_cb_gasm"] = token;     // TokenAlreadyLoaded; the hold carries no ReleaseLoadedAtUtc
        state.Holds.Add(Hold(token));

        var result = await pipeline.ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(rig.DataGets);
    }

    [Fact]
    public async Task A_hold_newer_than_the_load_is_still_honoured()
    {
        // The release was loaded at 09:00, then an audit/reload tripped the guard at 10:25: the exact
        // load time wins over "the token is loaded", and re-applying would trip again.
        var state = new HoldingState();
        var (pipeline, rig) = Build(state, s => s.ReloadEpoch = 2);
        var token = rig.Bodies["nrg_cb_gasm"].Token;
        state.Loaded["nrg_cb_gasm"] = token;
        state.Holds.Add(Hold(token) with { ReleaseLoadedAtUtc = new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc) });

        var result = await pipeline.ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.False(result.Success);
        Assert.Empty(rig.DataGets);
        Assert.Contains("WITHDRAWAL GUARD (already held)", Assert.Single(rig.LoadLog.Failed).Message);
    }

    [Fact]
    public async Task An_expired_stage_is_not_named()
    {
        var state = new HoldingState();
        var (pipeline, rig) = Build(state);
        state.Holds.Add(Hold(rig.Bodies["nrg_cb_gasm"].Token) with
        {
            HeldAtUtc = new DateTime(2026, 12, 13, 10, 25, 0, DateTimeKind.Utc)   // 3 days before the run
        });

        await pipeline.ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        var message = Assert.Single(rig.LoadLog.Failed).Message;
        Assert.Contains("its stage has expired", message);
        Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", message);
        Assert.Empty(rig.DataGets);
    }

    [Fact]
    public void Hold_matching_compares_instants_and_caps_rounded_to_the_stored_scale()
    {
        var token = new EurostatReleaseToken(
            DateTimeOffset.Parse("2026-12-16T11:00:00+01:00"), DateTimeOffset.Parse("2026-12-15T23:00:00+01:00"));
        var hold = Hold(token);

        Assert.True(hold.Matches("NRG_CB_GASM", token, 0.0100000m, 0.1m));
        Assert.False(hold.Matches("nrg_ti_gasm", token, 0.01m, 0.10m));
        Assert.False(hold.Matches("nrg_cb_gasm", token with { UpdateStructure = null }, 0.01m, 0.10m));
        Assert.False((hold with { UpdateData = null }).Matches("nrg_cb_gasm", token, 0.01m, 0.10m));
    }

    // ---- review #2: the download's own deadline --------------------------------------------------

    [Fact]
    public async Task A_download_that_outlives_its_budget_fails_naming_the_last_answer()
    {
        var settings = TestSupport.Settings(s => s.AsyncMaxWaitSeconds = 10_000);
        var handler = new StubHandler().On(
            "https://ec.europa.eu/eurostat/api/dissemination/statistics/1.0/data/nrg_chdd_m?lang=EN",
            (HttpStatusCode)413, TestSupport.Fixture("errors/async_413.json"));
        var reader = new EurostatSourceReader(EurostatDescriptors.ChddM, TestSupport.Api(handler, settings),
            new RecordingWriter(EurostatDescriptors.ChddM), settings, NullLogger.Instance,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct),
            downloadBudget: TimeSpan.FromMilliseconds(200));
        var probe = EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));
        var unit = new EurostatWorkUnit
        {
            Dataset = EurostatDescriptors.ChddM, Kind = EurostatUnitKind.Release, Key = "k", DisplayName = "chdd", Probe = probe
        };

        var ex = await Assert.ThrowsAsync<EurostatUnitException>(() => reader.ReadAsync(unit, Guid.NewGuid(), CancellationToken.None));

        Assert.Contains("not finished within its", ex.Message);
        Assert.Contains("ASYNCHRONOUS_RESPONSE", ex.Message);  // the real cause, not "work unit timed out"
    }

    [Fact]
    public void Shipped_download_budget_leaves_room_for_staging_and_the_apply()
    {
        var s = new EurostatSettings();
        Assert.Equal(2400, s.DownloadBudgetSeconds);
        Assert.True(s.DownloadBudgetSeconds + EurostatSettings.StageAllowanceSeconds + s.ApplyCommandTimeoutSeconds
                    <= s.WorkUnitTimeoutSeconds);
        Assert.True(s.AsyncMaxWaitSeconds + EurostatHttp.WorstCaseSeconds(s.RetryCount, s.HttpTimeoutSeconds, s.RetryDelayMs)
                    < s.DownloadBudgetSeconds);              // the designed async wait + one download still fit
        Assert.Equal(0, new EurostatSettings { WorkUnitTimeoutSeconds = 0 }.DownloadBudgetSeconds);
    }

    // ---- review #6: status-label keys are case-insensitive in SQL --------------------------------

    [Fact]
    public async Task Status_label_keys_that_collide_case_insensitively_fail_the_unit()
    {
        var body = new JsonStat(EurostatDescriptors.CbGasm);
        body.StatusLabels["p"] = "provisional";
        body.StatusLabels["P"] = "Provisional";
        var rig = ReaderRig.For(body);

        var ex = await Assert.ThrowsAsync<EurostatUnitException>(() => rig.ReadAsync());

        Assert.Contains("collide case-insensitively", ex.Message);
        Assert.Empty(rig.Writer.Sessions);
    }

    // ---- tester finding: truncation fails the unit; HTML still stops the run ----------------------

    [Fact]
    public async Task Html_after_a_truncated_body_still_stops_the_run()
    {
        var body = new JsonStat(EurostatDescriptors.CbGasm);
        var json = body.Build();
        var rig = ReaderRig.Empty(EurostatDescriptors.CbGasm, body.Probe(), s => s.RetryCount = 1);
        rig.Http.Route(rig.DataUrl, () => R.Json(json[..(json.Length / 2)]), () => R.Body(200, "<html>maintenance</html>", "text/html"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => rig.ReadAsync());

        Assert.IsType<EurostatRunStopException>(ex);
    }
}
