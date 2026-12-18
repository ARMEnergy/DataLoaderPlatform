using DataLoader.Core.Abstractions;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.Eurostat.Tests;

/// <summary>
/// Keys, the audit gate and the run (design §5, §7.2; resume-key skill checks 1-4a): keys change only when
/// Eurostat publishes, the epoch is bumped or the weekly audit runs; the audit follows the SLOT clock in
/// Central and never runs on demand; probes, then units, one at a time in run order; skips before any
/// download; probe-failed units download nothing; run stops leave later units unopened.
/// </summary>
public class EurostatUnitAndPipelineTests
{
    private static readonly string[] RunOrder = { "nrg_chdd_m", "nrg_cb_gasm", "nrg_cb_pem", "nrg_ti_gasm", "nrg_te_gasm" };

    private static IReadOnlyList<EurostatProbeResult> RealProbes() =>
        RunOrder.Select(c => EurostatDataflowParser.Parse(c, TestSupport.Fixture($"dataflow/{c}.xml"))).ToList();

    private static EurostatRunClock Clock(DateTime slotCentral, bool onDemand = false, Guid? run = null) =>
        new(run ?? PipelineRig.RunId, PipelineRig.Utc(slotCentral), onDemand);

    private static string Key(string code, JsonStat body, int epoch = 1) => EurostatWorkUnitProvider.ReleaseKey(code, body.Token, epoch);

    // ---- provider (pure) -----------------------------------------------------------------------------

    [Fact]
    public void Keys_come_from_the_probes_only_whatever_the_run_and_its_clock()
    {
        var provider = new EurostatWorkUnitProvider(TestSupport.Settings());
        var a = provider.Build(RealProbes(), Clock(new DateTime(2026, 12, 16, 4, 20, 0), run: Guid.NewGuid()), null);
        var b = provider.Build(RealProbes(), Clock(new DateTime(2026, 12, 17, 18, 20, 0), run: Guid.NewGuid()), null);

        Assert.Equal(a.Select(u => u.Key), b.Select(u => u.Key));
        Assert.Equal(RunOrder, a.Select(u => u.Dataset.Code));
        Assert.Equal(new[]
        {
            "nrg_chdd_m;data=20260508090000;struct=20260420210000;epoch=1",
            "nrg_cb_gasm;data=20261216100000;struct=20261215220000;epoch=1",
            "nrg_cb_pem;data=20261211100000;struct=20261204220000;epoch=1",
            "nrg_ti_gasm;data=20261216100000;struct=20261215220000;epoch=1",
            "nrg_te_gasm;data=20261216100000;struct=20261215220000;epoch=1"
        }, a.Select(u => u.Key));
    }

    [Fact]
    public void Raising_ReloadEpoch_changes_every_key_and_nothing_else()
    {
        var one = new EurostatWorkUnitProvider(TestSupport.Settings()).Build(RealProbes(), Clock(PipelineRig.Weekday), null);
        var two = new EurostatWorkUnitProvider(TestSupport.Settings(s => s.ReloadEpoch = 2)).Build(RealProbes(), Clock(PipelineRig.Weekday), null);

        Assert.All(one.Zip(two), p =>
        {
            Assert.NotEqual(p.First.Key, p.Second.Key);
            Assert.Equal(p.First.Key.Replace(";epoch=1", ";epoch=2"), p.Second.Key);
        });
    }

    [Theory]
    [InlineData(2026, 12, 19, 6, 20, false, true)]    // Saturday 06:20 CST: the shipped audit slot
    [InlineData(2026, 12, 19, 6, 20, true, false)]    // on demand: never
    [InlineData(2026, 12, 19, 5, 20, false, false)]   // Saturday 05:20
    [InlineData(2026, 12, 19, 16, 20, false, false)]  // Saturday 16:20
    [InlineData(2026, 12, 18, 6, 20, false, false)]   // Friday 06:20
    [InlineData(2026, 12, 20, 6, 20, false, false)]   // Sunday 06:20
    [InlineData(2026, 7, 18, 6, 20, false, true)]     // Saturday 06:20 CDT (11:20 UTC, not 12:20)
    public void Audit_gate_is_the_slot_in_Central(int y, int m, int d, int h, int min, bool onDemand, bool audit)
    {
        var provider = new EurostatWorkUnitProvider(TestSupport.Settings());
        var date = provider.AuditDate(Clock(new DateTime(y, m, d, h, min, 0), onDemand));
        Assert.Equal(audit, date is not null);
        if (audit) Assert.Equal(new DateTime(y, m, d), date);
    }

    [Fact]
    public void In_summer_the_UTC_hour_of_the_winter_slot_is_not_the_audit()
    {
        var provider = new EurostatWorkUnitProvider(TestSupport.Settings());
        var clock = new EurostatRunClock(Guid.NewGuid(), new DateTime(2026, 7, 18, 12, 20, 0, DateTimeKind.Utc), false);   // 07:20 CDT
        Assert.Null(provider.AuditDate(clock));
    }

    [Fact]
    public void The_audit_date_is_the_slots_Central_date_not_its_UTC_date()
    {
        var provider = new EurostatWorkUnitProvider(TestSupport.Settings(s => s.AuditHourCentral = 23));
        var slot = new DateTime(2026, 12, 19, 23, 20, 0);   // Saturday 23:20 CST = Sunday 05:20 UTC
        Assert.Equal(DayOfWeek.Sunday, PipelineRig.Utc(slot).DayOfWeek);

        var units = provider.Build(RealProbes(), Clock(slot), null);

        Assert.All(units, u => Assert.EndsWith(";audit=20261219", u.Key));
        Assert.All(units, u => Assert.Equal(EurostatUnitKind.Audit, u.Kind));
        Assert.All(units, u => Assert.Equal("Audit", u.LoadKind));
    }

    [Fact]
    public void Audit_off_never_builds_an_audit_key()
    {
        var provider = new EurostatWorkUnitProvider(TestSupport.Settings(s => s.AuditDayOfWeek = null));
        Assert.All(provider.Build(RealProbes(), Clock(PipelineRig.AuditSlot), null), u => Assert.Equal(EurostatUnitKind.Release, u.Kind));
    }

    [Fact]
    public void On_demand_builds_exactly_the_scheduled_release_keys()
    {
        var provider = new EurostatWorkUnitProvider(TestSupport.Settings());
        var scheduled = provider.Build(RealProbes(), Clock(PipelineRig.Weekday), null).Select(u => u.Key);
        var onDemandInAuditSlot = provider.Build(RealProbes(), Clock(PipelineRig.AuditSlot, onDemand: true), null).Select(u => u.Key);
        Assert.Equal(scheduled, onDemandInAuditSlot);
    }

    [Fact]
    public void A_probe_failed_unit_is_keyed_on_the_run_so_it_never_skips()
    {
        var provider = new EurostatWorkUnitProvider(TestSupport.Settings());
        var probes = new[] { EurostatProbeResult.Failed("nrg_ti_gasm", "both failed") };
        var first = provider.Build(probes, Clock(PipelineRig.AuditSlot, run: Guid.NewGuid()), null).Single();
        var second = provider.Build(probes, Clock(PipelineRig.AuditSlot, run: Guid.NewGuid()), null).Single();

        Assert.Equal(EurostatUnitKind.ProbeFailed, first.Kind);                // even in the audit slot
        Assert.Matches("^nrg_ti_gasm;probe=failed;run=[0-9a-f]{32}$", first.Key);
        Assert.NotEqual(first.Key, second.Key);
    }

    [Fact]
    public void LoadKind_is_Reload_only_when_arm_Dataset_already_holds_the_exact_token()
    {
        var probes = RealProbes();
        var loaded = new Dictionary<string, EurostatReleaseToken>(StringComparer.OrdinalIgnoreCase)
        {
            ["nrg_chdd_m"] = probes[0].Token!,                                                         // same
            ["nrg_cb_gasm"] = probes[1].Token! with { UpdateData = probes[1].Token!.UpdateData.AddDays(-2) }, // older
            ["nrg_cb_pem"] = new(probes[2].Token!.UpdateData.ToOffset(TimeSpan.Zero), probes[2].Token!.UpdateStructure!.Value.ToOffset(TimeSpan.Zero))
        };

        var units = new EurostatWorkUnitProvider(TestSupport.Settings()).Build(probes, Clock(PipelineRig.Weekday), loaded);

        Assert.Equal(new[] { "Reload", "Release", "Reload", "Release", "Release" }, units.Select(u => u.LoadKind));
        Assert.All(new EurostatWorkUnitProvider(TestSupport.Settings()).Build(probes, Clock(PipelineRig.Weekday), null),
            u => Assert.Equal("Release", u.LoadKind));
    }

    [Fact]
    public void AllowOlderReleaseFor_applies_to_the_named_dataset_only()
    {
        var units = new EurostatWorkUnitProvider(TestSupport.Settings(s => s.AllowOlderReleaseFor = new List<string> { " NRG_CB_PEM " }))
            .Build(RealProbes(), Clock(PipelineRig.Weekday), null);
        Assert.Equal(new[] { false, false, true, false, false }, units.Select(u => u.AllowOlderRelease));
    }

    [Fact]
    public void Units_never_overlap_a_dataset_probed_twice_is_refused()
    {
        var probes = RealProbes().Append(RealProbes()[1]).ToList();
        Assert.Throws<InvalidOperationException>(() =>
            new EurostatWorkUnitProvider(TestSupport.Settings()).Build(probes, Clock(PipelineRig.Weekday), null));
    }

    // ---- the run ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Probes_first_then_one_unit_at_a_time_in_run_order()
    {
        var rig = new PipelineRig(s =>
        {
            s.EnabledDatasets = Enumerable.Reverse(RunOrder).ToList();   // config order never decides the run order
            s.MaxConcurrentWorkUnits = 4;                      // and units stay serial anyway
        }).ServeAll();

        var result = await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        var expected = RunOrder.Select(c => $"GET dataflow {c}").ToList();
        foreach (var c in RunOrder)
        {
            var key = Key(c, rig.Bodies[c]);
            expected.AddRange(new[]
            {
                $"begin-log {key}", $"GET data {c}", $"begin arm.{c}", $"stage arm.{c} 4", $"apply arm.{c}", $"ok {key}"
            });
        }

        Assert.Equal(expected, rig.Events);
        Assert.True(result.Success);
        Assert.Equal(5, result.WorkUnitsSucceeded);
        Assert.Empty(rig.Http.Unrouted);
    }

    [Fact]
    public async Task A_loaded_release_skips_before_any_download()
    {
        var rig = new PipelineRig().ServeAll();
        foreach (var c in RunOrder) rig.LoadLog.Completed.Add(Key(c, rig.Bodies[c]));

        var result = await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.Empty(rig.DataGets);
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
        Assert.Equal(5, rig.Http.Requests.Count);   // the five probes only
        Assert.True(result.Success);
        Assert.Equal(5, result.WorkUnitsSkipped);
        Assert.Equal(0, result.RecordsProcessed);
    }

    [Fact]
    public async Task A_new_release_of_one_dataset_downloads_that_dataset_only()
    {
        var rig = new PipelineRig().ServeAll();
        foreach (var c in RunOrder) rig.LoadLog.Completed.Add(Key(c, rig.Bodies[c]));

        var gasm = new JsonStat(EurostatDescriptors.CbGasm) { Updated = "2026-12-17T23:00:00+0100" };
        rig.Serve(gasm);

        await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.Equal(new[] { Urls.Data("nrg_cb_gasm") }, rig.DataGets);
        Assert.Contains(("nrg_cb_gasm;data=20261217220000;struct=20261215220000;epoch=1", 4), rig.LoadLog.Succeeded);
    }

    [Fact]
    public async Task A_bumped_epoch_reloads_every_dataset_once_as_a_Reload()
    {
        var rig = new PipelineRig(s => s.ReloadEpoch = 2).ServeAll();
        foreach (var c in RunOrder)
        {
            rig.LoadLog.Completed.Add(Key(c, rig.Bodies[c], epoch: 1));
            rig.State.Loaded![c] = rig.Bodies[c].Token;
        }

        await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.Equal(RunOrder.Select(Urls.Data), rig.DataGets);
        Assert.All(RunOrder, c => Assert.Equal("Reload", rig.Writers.For(EurostatDescriptors.Find(c)!).Session.Parameter("@LoadKind")));
        Assert.All(rig.LoadLog.Succeeded, s => Assert.EndsWith(";epoch=2", s.Key));
    }

    [Fact]
    public async Task Both_probes_failing_fails_that_unit_at_once_and_downloads_nothing_for_it()
    {
        var rig = new PipelineRig().ServeAll();
        rig.Http.Reroute(Urls.Dataflow("nrg_ti_gasm"), () => R.Body(503, "busy", "text/plain"));
        rig.Http.Reroute(Urls.Fallback("nrg_ti_gasm"), () => R.Html());

        var result = await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.DoesNotContain(Urls.Data("nrg_ti_gasm"), rig.Http.Requests);
        Assert.Empty(rig.Writers.For(EurostatDescriptors.TiGasm).Sessions);
        var key = $"nrg_ti_gasm;probe=failed;run={PipelineRig.RunId:N}";
        Assert.Contains(key, rig.LoadLog.Begun);
        var failure = Assert.Single(rig.LoadLog.Failed);
        Assert.Equal(key, failure.Key);
        Assert.Contains("both release probes failed; nothing was downloaded", failure.Message);

        Assert.False(result.Success);
        Assert.Equal(4, result.WorkUnitsSucceeded);
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Equal(key, Assert.Single(result.FailedUnits).Key);
        Assert.Contains("nrg_ti_gasm", result.ErrorMessage);
        Assert.Equal(4, rig.DataGets.Count);
    }

    [Fact]
    public async Task A_dataflow_404_fails_that_unit_without_the_fallback_or_a_download()
    {
        var rig = new PipelineRig().ServeAll();
        rig.Http.Reroute(Urls.Dataflow("nrg_cb_pem"), () => R.Bytes(404, TestSupport.Fixture("errors/sdmx_fault_404.xml"), "application/xml"));

        var result = await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.DoesNotContain(Urls.Fallback("nrg_cb_pem"), rig.Http.Requests);
        Assert.DoesNotContain(Urls.Data("nrg_cb_pem"), rig.Http.Requests);
        Assert.Contains("fault 100", Assert.Single(rig.LoadLog.Failed).Message);
        Assert.Equal(4, result.WorkUnitsSucceeded);
    }

    [Fact]
    public async Task A_probe_refusal_stops_the_run_before_any_unit_opens()
    {
        var rig = new PipelineRig().ServeAll();
        rig.Http.Reroute(Urls.Dataflow("nrg_cb_gasm"), () => R.Body(403, "Forbidden", "text/plain"));

        var pipeline = rig.Build();
        var result = await pipeline.ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.Equal(new[] { Urls.Dataflow("nrg_chdd_m"), Urls.Dataflow("nrg_cb_gasm") }, rig.Http.Requests);
        Assert.Empty(rig.LoadLog.Begun);   // not even chdd, whose probe succeeded
        Assert.False(result.Success);
        Assert.Contains("Run STOPPED", result.ErrorMessage);
        Assert.Contains("Not attempted", result.ErrorMessage);
        Assert.NotNull(pipeline.StopReason);
    }

    [Theory]
    [InlineData("429")]
    [InlineData("407")]
    [InlineData("maintenance")]
    public async Task A_download_refusal_stops_the_run_and_later_units_open_no_load_log_row(string answer)
    {
        var rig = new PipelineRig(s => s.RetryCount = 1).ServeAll();
        rig.Http.Reroute(Urls.Data("nrg_cb_gasm"), answer switch
        {
            "429" => () => R.Error(429, 429, "fair use"),
            "407" => () => R.Body(407, "Proxy Authentication Required", "text/plain"),
            _ => () => R.Html()
        });

        var result = await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.Equal(new[] { Urls.Data("nrg_chdd_m"), Urls.Data("nrg_cb_gasm") }, rig.DataGets.Distinct());
        Assert.Equal(new[] { Key("nrg_chdd_m", rig.Bodies["nrg_chdd_m"]), Key("nrg_cb_gasm", rig.Bodies["nrg_cb_gasm"]) }, rig.LoadLog.Begun);
        Assert.Single(rig.LoadLog.Succeeded);
        Assert.Single(rig.LoadLog.Failed);
        Assert.False(result.Success);
        Assert.Contains("Not attempted: nrg_cb_pem, nrg_ti_gasm, nrg_te_gasm", result.ErrorMessage);
    }

    [Fact]
    public async Task A_transient_failure_fails_only_its_own_dataset_and_leaves_its_key_open()
    {
        var rig = new PipelineRig().ServeAll();
        rig.Http.Reroute(Urls.Data("nrg_cb_pem"), () => R.Body(503, "Service Unavailable", "text/plain"));

        var result = await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        var pemKey = Key("nrg_cb_pem", rig.Bodies["nrg_cb_pem"]);
        Assert.Equal(pemKey, Assert.Single(rig.LoadLog.Failed).Key);
        Assert.DoesNotContain(pemKey, rig.LoadLog.Completed);
        Assert.Equal(RunOrder.Select(Urls.Data), rig.DataGets);   // ti and te still ran
        Assert.Equal(4, result.WorkUnitsSucceeded);
        Assert.Equal("Failed dataset(s): nrg_cb_pem", result.ErrorMessage);
    }

    [Fact]
    public async Task An_async_timeout_on_ti_fails_ti_only_and_te_still_runs()
    {
        var rig = new PipelineRig().ServeAll();
        rig.Http.Reroute(Urls.Data("nrg_ti_gasm"), () => R.Async());

        var pipeline = rig.Build();
        var result = await pipeline.ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.Equal(21, rig.Http.Count(Urls.Data("nrg_ti_gasm")));
        Assert.Equal(20, rig.Delays.Waits.Count(w => w == TimeSpan.FromSeconds(45)));
        Assert.Equal(1, rig.Http.Count(Urls.Data("nrg_te_gasm")));
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Null(pipeline.StopReason);   // an async timeout is transient, never a run stop
    }

    [Fact]
    public async Task A_unit_over_its_budget_is_cancelled_and_the_next_dataset_still_runs()
    {
        var rig = new PipelineRig(s => s.WorkUnitTimeoutSeconds = 1).ServeAll();
        rig.Http.BeforeAnswer = (url, ct) => url == Urls.Data("nrg_ti_gasm") ? Task.Delay(TimeSpan.FromSeconds(30), ct) : Task.CompletedTask;

        var result = await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.Contains("timed out after 1s", Assert.Single(rig.LoadLog.Failed).Message);
        Assert.Equal(1, rig.Http.Count(Urls.Data("nrg_te_gasm")));
        Assert.Equal(4, result.WorkUnitsSucceeded);
    }

    [Fact]
    public async Task RecordsProcessed_counts_changes_only()
    {
        var rig = new PipelineRig().ServeAll();
        rig.Writers.Configure = w => w.Apply = (_, _) => w.Table.Name switch
        {
            "arm.nrg_chdd_m" => new StagedScopeApplyResult(3, 2, 1),
            "arm.nrg_cb_gasm" => new StagedScopeApplyResult(0, 7, 0),
            _ => new StagedScopeApplyResult(0, 0, 0)          // a no-op token bump writes nothing
        };

        var result = await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.True(result.Success);
        Assert.Equal(13, result.RecordsProcessed);
        Assert.Equal(new[] { 6, 7, 0, 0, 0 }, rig.LoadLog.Succeeded.Select(s => s.Records));
    }

    [Fact]
    public async Task DateFrom_and_DateTo_change_nothing()
    {
        var plain = new PipelineRig().ServeAll();
        await plain.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        var windowed = new PipelineRig().ServeAll();
        await windowed.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday,
            dateFrom: new DateTime(2026, 1, 1), dateTo: new DateTime(2026, 1, 31)));

        Assert.Equal(plain.Http.Requests, windowed.Http.Requests);
        Assert.Equal(plain.LoadLog.Begun, windowed.LoadLog.Begun);
        Assert.All(windowed.Http.Requests, u => Assert.DoesNotContain("2026-01", u));
        Assert.Contains(windowed.Log.At(LogLevel.Information), m => m.Contains("DateFrom/DateTo are ignored"));
    }

    // ---- the audit, through the run context ------------------------------------------------------------

    [Theory]
    [InlineData("slot 06:20, started 06:23", true)]
    [InlineData("no slot, started 06:20", true)]              // Task Scheduler: the start IS the clock
    [InlineData("slot 05:20, started 06:20", false)]          // a late start never makes the 05:20 slot an audit
    [InlineData("slot 06:20, on demand", false)]
    public async Task The_weekly_audit_follows_ScheduleClockUtc(string when, bool audit)
    {
        var sat = PipelineRig.AuditSlot.Date;
        var context = when switch
        {
            "slot 06:20, started 06:23" => PipelineRig.Context(sat.AddHours(6).AddMinutes(23), sat.AddHours(6).AddMinutes(20)),
            "no slot, started 06:20" => PipelineRig.Context(sat.AddHours(6).AddMinutes(20)),
            "slot 05:20, started 06:20" => PipelineRig.Context(sat.AddHours(6).AddMinutes(20), sat.AddHours(5).AddMinutes(20)),
            _ => PipelineRig.Context(sat.AddHours(6).AddMinutes(20), onDemand: true)
        };
        var rig = new PipelineRig().ServeAll();

        await rig.Build().ExecuteAsync(context);

        Assert.Equal(5, rig.LoadLog.Begun.Count);
        Assert.All(rig.LoadLog.Begun, k => Assert.Equal(audit, k.EndsWith(";audit=20261219", StringComparison.Ordinal)));
        Assert.All(RunOrder, c => Assert.Equal(audit ? "Audit" : "Release",
            rig.Writers.For(EurostatDescriptors.Find(c)!).Session.Parameter("@LoadKind")));
    }

    [Fact]
    public async Task The_audit_re_reads_a_loaded_release_and_warns_when_it_finds_changes()
    {
        var rig = new PipelineRig().ServeAll();
        foreach (var c in RunOrder)
        {
            rig.LoadLog.Completed.Add(Key(c, rig.Bodies[c]));
            rig.State.Loaded![c] = rig.Bodies[c].Token;
        }
        rig.Writers.Configure = w => w.Apply = (_, _) => w.Table.Name == "arm.nrg_cb_gasm"
            ? new StagedScopeApplyResult(0, 2, 0)
            : new StagedScopeApplyResult(0, 0, 0);

        var sat = PipelineRig.AuditSlot;
        await rig.Build().ExecuteAsync(PipelineRig.Context(sat, sat));

        Assert.Equal(RunOrder.Select(Urls.Data), rig.DataGets);                     // every dataset re-read
        Assert.Single(rig.Log.At(LogLevel.Warning), w => w.Contains("audit found 2 change(s) under an unchanged token"));
    }

    [Fact]
    public async Task An_unreadable_arm_Dataset_degrades_to_Release_and_the_run_goes_on()
    {
        var rig = new PipelineRig().ServeAll();
        rig.State.Loaded = null;

        var result = await rig.Build().ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.True(result.Success);
        Assert.Equal(1, rig.State.Reads);
        Assert.All(RunOrder, c => Assert.Equal("Release", rig.Writers.For(EurostatDescriptors.Find(c)!).Session.Parameter("@LoadKind")));
    }

    [Fact]
    public async Task LastProbes_feed_the_validator_in_run_order()
    {
        var rig = new PipelineRig().ServeAll();
        var pipeline = rig.Build();
        await pipeline.ExecuteAsync(PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));

        Assert.Equal(RunOrder, pipeline.LastProbes.Select(p => p.DatasetCode));
        var lag = EurostatLoadValidator.TokenLagFindings(pipeline.LastProbes, new Dictionary<string, EurostatReleaseToken>(),
            rig.Bodies["nrg_cb_gasm"].Token.UpdateData.UtcDateTime.AddHours(31), 30);
        Assert.Equal(5, lag.Count);   // nothing loaded, all published more than 30 h ago
    }
}
