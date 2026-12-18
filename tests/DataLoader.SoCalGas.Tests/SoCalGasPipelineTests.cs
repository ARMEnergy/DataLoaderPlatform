using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.SoCalGas.Tests;

/// <summary>
/// The run (design §5.6, §7.2): live page first, then the floor and ledger probes, then the provider's units strictly
/// one at a time; idempotency through the load log; the probe body applied only when the window was skipped; the run
/// stop on 403/429/503+Retry-After; and the ~20:20 PT final captured as its own version by the 15-minute polls.
/// </summary>
public class SoCalGasPipelineTests
{
    private static readonly DateTime Wed1307 = new(2026, 12, 16, 13, 7, 0);
    private static readonly DateTime Today = Kit.D("2026-12-16");
    private static readonly DateTime Floor = Kit.D("2023-11-01");

    private static Rig HealthyRig(Action<SoCalGasSettings>? tweak = null)
    {
        var rig = new Rig(tweak).ServeHealthy();
        rig.History.Snapshot = FakeLoadHistory.Of();
        rig.Floor.State = new VendorFloorState(true, Floor, new DateTimeOffset(2026, 12, 15, 13, 7, 0, TimeSpan.FromHours(-6)));
        return rig;
    }

    [Fact]
    public async Task A_healthy_correction_run_reads_live_first_then_probes_then_every_unit_in_order()
    {
        var rig = HealthyRig();

        var pipeline = rig.Pipeline();
        var result = await pipeline.ExecuteAsync(Kit.Context(Wed1307, Wed1307));

        Assert.True(result.Success, result.ErrorMessage);
        var requests = rig.Http.Requests.Select(Urls.Describe).ToList();
        Assert.Equal("ops 2026-12-16", requests[0]);                       // the version capture never waits
        Assert.Equal("ops 2000-01-01", requests[1]);                       // the daily floor probe (last probed yesterday)
        Assert.Equal("maint 2026-12-16..2026-12-16", requests[2]);         // the hourly ledger probe
        Assert.Equal("maint 2026-12-16..2027-03-15", requests[3]);         // the 90-day window (R1)
        Assert.Equal(Enumerable.Range(1, 9).Select(i => $"ops {Today.AddDays(-i):yyyy-MM-dd}"), requests.Skip(4).Take(9));
        Assert.Equal("maint 2026-12-01..2026-12-15", requests[13]);        // past hot
        Assert.Equal("ops 2026-12-06", requests[14]);                      // settled
        Assert.Equal("maint 2026-11-01..2026-11-30", requests[15]);        // settled month
        Assert.Equal(Enumerable.Range(0, 20).Select(i => $"ops {Floor.AddDays(i):yyyy-MM-dd}"), requests.Skip(16).Take(20));
        Assert.Equal(new[] { "maint 2015-01-01..2015-01-31", "maint 2015-02-01..2015-02-28" }, requests.Skip(36));
        Assert.Equal(38, requests.Count);
        Assert.Empty(rig.Http.Unrouted);

        Assert.Equal(36, result.WorkUnitsSucceeded);                       // every unit but the probe apply (the window ran)
        Assert.Equal(0, result.WorkUnitsFailed);
        Assert.DoesNotContain(rig.LoadLog.Begun, k => k.StartsWith("maint;day=", StringComparison.Ordinal));
        Assert.Equal(Floor, Assert.Single(rig.Floor.Writes).Floor);
        Assert.Equal(1, rig.History.Reads);
        Assert.Equal(Kit.Utc(new DateTime(2026, 12, 16)), rig.History.FailedSinceUtc);
        Assert.Equal(Kit.Utc(new DateTime(2026, 12, 16, 13, 0, 0)), rig.History.HourStartUtc);
        Assert.Equal(Today, pipeline.LastWindows!.Today);   // the validator gets the provider's windows
        Assert.Null(pipeline.StopReason);
    }

    [Fact]
    public async Task The_probe_body_is_applied_without_a_second_request_when_the_window_key_is_already_done()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "maintenance" });
        rig.LoadLog.Completed.Add("maint;win;from=20261216;lp=202612141221");
        var hour = new DateTime(2026, 12, 16, 9, 7, 0);   // before the correction hour: window + probe + settled + fills only

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(hour, hour));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, rig.Http.Count(Urls.Ledger(Today, Today)));                  // the probe GET, once
        Assert.Equal(0, rig.Http.Count(Urls.Ledger(Today, Today.AddDays(89))));      // the window skipped as done
        Assert.Contains("maint;day=20261216;slot=2026121609", rig.LoadLog.Completed);
        var probeApply = rig.Writers.Ledger.Sessions.Single(s => (string)s.Parameter("@ReadKind")! == "P");
        Assert.Equal(Today, probeApply.Parameter("@From"));
        Assert.Equal(Today, probeApply.Parameter("@To"));
    }

    [Fact]
    public async Task A_failed_ledger_probe_makes_the_window_run_under_lp_unknown_and_no_probe_apply()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "maintenance" });
        rig.Http.Route(Urls.Ledger(Today, Today), () => Res.Status(502, "bad gateway"));
        var hour = new DateTime(2026, 12, 16, 9, 7, 0);

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(hour, hour));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(4, rig.Http.Count(Urls.Ledger(Today, Today)));   // retried, then the probe gave up quietly
        Assert.Contains($"maint;win;from=20261216;lp=unknown;run={Kit.RunId:N}", rig.LoadLog.Completed);
        Assert.DoesNotContain(rig.LoadLog.Begun, k => k.StartsWith("maint;day=", StringComparison.Ordinal));
        Assert.Contains(rig.Log.At(LogLevel.Warning), w => w.Contains("falls back to lp=unknown"));
    }

    [Fact]
    public async Task A_probe_done_this_hour_is_not_sent_again_and_no_window_is_built()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "maintenance" });
        rig.History.Snapshot = FakeLoadHistory.Of(thisHour: new[] { "maint;day=20261216;slot=2026121609" });
        var hour = new DateTime(2026, 12, 16, 9, 22, 0);

        await rig.Pipeline().ExecuteAsync(Kit.Context(hour, hour));

        Assert.Equal(0, rig.Http.Count(Urls.Ledger(Today, Today)));
        Assert.DoesNotContain(rig.LoadLog.Begun, k => k.StartsWith("maint;win;", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(403, false)]
    [InlineData(429, false)]
    [InlineData(503, true)]
    public async Task A_refusal_on_the_live_page_stops_the_run_before_any_other_request_or_load_log_row(int status, bool retryAfter)
    {
        var rig = HealthyRig();
        rig.Http.Route(Urls.Ops(Today), () => Res.Status(status, "Request blocked", retryAfter));

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1307, Wed1307));

        Assert.False(result.Success);
        Assert.Contains("Run STOPPED", result.ErrorMessage);
        Assert.Equal(new[] { Urls.Ops(Today) }, rig.Http.Requests);
        Assert.Equal(new[] { "ops;day=20261216;slot=202612161307" }, rig.LoadLog.Begun);
        Assert.Equal(1, result.WorkUnitsFailed);
    }

    [Fact]
    public async Task A_refusal_mid_run_stops_every_later_unit_without_opening_its_load_log_row()
    {
        var rig = HealthyRig();
        rig.Http.Route(Urls.Ops(Today.AddDays(-3)), () => Res.Status(429, "slow down"));

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1307, Wed1307));

        Assert.False(result.Success);
        Assert.Contains("Run STOPPED", result.ErrorMessage);
        Assert.Contains("unit(s) not started", result.ErrorMessage);
        Assert.Equal("ops 2026-12-13", Urls.Describe(rig.Http.Requests[^1]));
        Assert.DoesNotContain(rig.LoadLog.Begun, k => k == "ops;day=20261212;run=20261216" || k.StartsWith("maint;m=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refusal_on_the_floor_probe_stops_the_run_after_the_live_page()
    {
        var rig = HealthyRig();
        rig.Http.Route(Urls.Floor, () => Res.Status(403, "blocked"));

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1307, Wed1307));

        Assert.False(result.Success);
        Assert.Contains("daily-operations floor probe", result.ErrorMessage);
        Assert.Equal(new[] { "ops 2026-12-16", "ops 2000-01-01" }, rig.Http.Requests.Select(Urls.Describe));
        Assert.Equal(new[] { "ops;day=20261216;slot=202612161307" }, rig.LoadLog.Begun);
    }

    [Fact]
    public async Task An_ordinary_failure_fails_only_its_own_unit()
    {
        var rig = HealthyRig();
        rig.Http.Route(Urls.Ops(Today.AddDays(-3)), Res.Malformed);

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1307, Wed1307));

        Assert.False(result.Success);
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Contains("OpsHot", result.ErrorMessage);
        Assert.Contains("msg:6007", rig.LoadLog.FailureOf("ops;day=20261213;run=20261216"));
        Assert.Equal(38, rig.Http.Requests.Count);
    }

    [Fact]
    public async Task Completed_keys_are_skipped_before_any_request()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "daily-operations" });
        for (var i = 1; i <= 9; i++) rig.LoadLog.Completed.Add($"ops;day={Today.AddDays(-i):yyyyMMdd};run=20261216");
        rig.LoadLog.Completed.Add("ops;day=20261206");

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1307, Wed1307));

        Assert.Equal(10, result.WorkUnitsSkipped);
        Assert.DoesNotContain(rig.Http.Requests, u => Urls.OpsDay(u) is { } d && d >= Today.AddDays(-10) && d < Today);
    }

    [Fact]
    public async Task With_no_stored_floor_the_floor_is_probed_in_any_run_and_the_fill_starts_from_it()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "daily-operations" });
        rig.Floor.State = new VendorFloorState(true, null, null);
        var early = new DateTime(2026, 12, 16, 8, 7, 0);   // before the correction hour

        await rig.Pipeline().ExecuteAsync(Kit.Context(early, early));

        Assert.Equal(1, rig.Http.Count(Urls.Floor));
        Assert.Equal(Floor, rig.Floor.Writes.Single().Floor);
        Assert.Contains(rig.LoadLog.Begun, k => k == "ops;day=20231101");
    }

    [Fact]
    public async Task A_floor_already_probed_today_after_the_correction_hour_is_not_probed_again()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "daily-operations" });
        rig.Floor.State = new VendorFloorState(true, Floor, new DateTimeOffset(2026, 12, 16, 13, 7, 30, TimeSpan.FromHours(-6)));
        var later = new DateTime(2026, 12, 16, 13, 22, 0);

        await rig.Pipeline().ExecuteAsync(Kit.Context(later, later));

        Assert.Equal(0, rig.Http.Count(Urls.Floor));
        Assert.Contains(rig.LoadLog.Begun, k => k == "ops;day=20231101");
    }

    [Fact]
    public async Task An_unreadable_floor_store_or_a_failed_floor_probe_without_a_stored_floor_means_no_fill()
    {
        var unreadable = HealthyRig(s => s.EnabledEndpoints = new List<string> { "daily-operations" });
        unreadable.Floor.State = VendorFloorState.Unavailable;
        await unreadable.Pipeline().ExecuteAsync(Kit.Context(Wed1307, Wed1307));
        Assert.Equal(0, unreadable.Http.Count(Urls.Floor));
        Assert.DoesNotContain(unreadable.LoadLog.Begun, k => k.StartsWith("ops;day=2023", StringComparison.Ordinal));

        var failed = HealthyRig(s => s.EnabledEndpoints = new List<string> { "daily-operations" });
        failed.Floor.State = new VendorFloorState(true, null, null);
        failed.Http.Route(Urls.Floor, Res.Malformed);
        var result = await failed.Pipeline().ExecuteAsync(Kit.Context(Wed1307, Wed1307));
        Assert.True(result.Success, result.ErrorMessage);   // the probe is enumeration, not a unit
        Assert.DoesNotContain(failed.LoadLog.Begun, k => k.StartsWith("ops;day=2023", StringComparison.Ordinal));
        Assert.Contains(failed.Log.At(LogLevel.Warning), w => w.Contains("no floor is stored, so no Daily Operations fill"));
    }

    [Fact]
    public async Task A_floor_that_cannot_be_stored_is_still_used_for_this_run()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "daily-operations" });
        rig.Floor.State = new VendorFloorState(true, null, null);
        rig.Floor.ThrowOnWrite = true;

        await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1307, Wed1307));

        Assert.Contains(rig.LoadLog.Begun, k => k == "ops;day=20231101");
        Assert.Contains(rig.Log.At(LogLevel.Warning), w => w.Contains("could not store the vendor floor 2023-11-01"));
    }

    [Fact]
    public async Task Without_load_history_there_is_no_fill_and_the_probe_is_sent()
    {
        var rig = HealthyRig();
        rig.History.Snapshot = SoCalGasLoadHistorySnapshot.Unavailable;

        await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1307, Wed1307));

        Assert.DoesNotContain(rig.LoadLog.Begun, k => k.StartsWith("ops;day=2023", StringComparison.Ordinal) || k.StartsWith("maint;m=2015", StringComparison.Ordinal));
        Assert.Equal(1, rig.Http.Count(Urls.Ledger(Today, Today)));
    }

    [Fact]
    public async Task The_live_msg_6006_answer_is_a_0_row_success_of_the_run()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "daily-operations" });
        rig.Http.Route(Urls.Ops(Today), Res.NotPublished);
        var early = new DateTime(2026, 12, 16, 6, 7, 0);

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(early, early));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(("ops;day=20261216;slot=202612160607", 0), rig.LoadLog.Succeeded);
        Assert.Contains(rig.Log.At(LogLevel.Information), l => l.Contains("not yet published"));
    }

    [Fact]
    public async Task DateFrom_and_DateTo_are_ignored_and_said_so()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "daily-operations" });
        await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1307, Wed1307, dateFrom: Kit.D("2020-01-01")));
        Assert.Contains(rig.Log.At(LogLevel.Information), l => l.Contains("DateFrom/DateTo are ignored"));
        Assert.DoesNotContain(rig.Http.Requests, u => Urls.OpsDay(u) is { Year: 2020 });
    }

    /// <summary>S2: the 15-minute polls on 2026-12-15 around the final (20:15–20:22 PT = 22:15–22:22 CT).</summary>
    [Fact]
    public async Task The_final_page_of_the_day_is_captured_live_as_its_own_version_and_later_polls_change_nothing()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "daily-operations" });
        rig.Floor.State = VendorFloorState.Unavailable;
        var day = Kit.D("2026-12-15");
        var final = Ops.For(day);
        var earlier = Ops.SetRealValue(final, "cumulative_customer_imbalance", "daf", "5183612")
            .Replace("Last updated: 12/15/2026 08:19 PM PCT", "Last updated: 12/15/2026 04:05 PM PCT", StringComparison.Ordinal);

        var published = earlier;
        rig.Http.Fallback = url => Urls.OpsDay(url) is { } e ? Res.OpsPage(e == day ? published : Ops.For(e)) : null;

        foreach (var (slot, page) in new[] { (new DateTime(2026, 12, 15, 22, 7, 0), earlier), (new DateTime(2026, 12, 15, 22, 22, 0), final),
                     (new DateTime(2026, 12, 15, 22, 37, 0), final), (new DateTime(2026, 12, 15, 22, 52, 0), final) })
        {
            published = page;
            var result = await rig.Pipeline().ExecuteAsync(Kit.Context(slot, slot));
            Assert.True(result.Success, result.ErrorMessage);
        }

        var versions = rig.Versions.Pages[day];
        Assert.Equal(2, versions.Count);
        Assert.All(versions, v => Assert.Equal('L', v.SeenBy));
        Assert.Equal(DailyOpsParser.Parse(final, day).ContentHash, versions[1].Hash);
        Assert.Equal(new[] { 140, 140, 0, 0 },
            new[] { "202612152207", "202612152222", "202612152237", "202612152252" }
                .Select(slot => rig.LoadLog.Succeeded.Single(s => s.Key == $"ops;day=20261215;slot={slot}").Records));

        // The correction pass ran once that day (run=20261215), not once per poll.
        Assert.Equal(1, rig.Http.Count(Urls.Ops(day.AddDays(-1))));
    }

    [Fact]
    public async Task The_next_day_correction_pass_stores_a_missed_final_with_FirstSeenBy_C()
    {
        var rig = HealthyRig(s => s.EnabledEndpoints = new List<string> { "daily-operations" });
        rig.Floor.State = VendorFloorState.Unavailable;
        var day = Kit.D("2026-12-15");
        var earlier = Ops.SetRealValue(Ops.For(day), "cumulative_customer_imbalance", "daf", "5183612");
        var published = earlier;
        rig.Http.Fallback = url => Urls.OpsDay(url) is { } e ? Res.OpsPage(e == day ? published : Ops.For(e)) : null;

        var evening = new DateTime(2026, 12, 15, 21, 52, 0);
        await rig.Pipeline().ExecuteAsync(Kit.Context(evening, evening));   // the last poll before the final; then the runner was down
        published = Ops.For(day);
        var nextNoon = new DateTime(2026, 12, 16, 13, 7, 0);
        await rig.Pipeline().ExecuteAsync(Kit.Context(nextNoon, nextNoon));

        var versions = rig.Versions.Pages[day];
        Assert.Equal(new[] { 'L', 'C' }, versions.Select(v => v.SeenBy));
    }
}
