using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.TCEnergy.Tests;

/// <summary>
/// The run (design §5.7, §7.2): the real pipeline, readers, retry policy, probe and provider over fakes.
/// Idempotency (a completed key costs no request), "not yet" as a 0-row success, the run and endpoint stops
/// (units not started open no load-log row), the fetch-failed unit, the unit timeout, RecordsProcessed =
/// changes only.
/// </summary>
public class TCEnergyPipelineTests
{
    private static readonly DateTime At1105 = new(2026, 12, 16, 11, 5, 0);   // Central; today 12-16
    private static readonly DateTime Fresh = Kit.D("2026-12-15");

    private static readonly DateTime[] Unfilled = { Kit.D("2023-06-01"), Kit.D("2024-02-29"), Kit.D("2026-12-05") };

    /// <summary>A rig whose history leaves exactly three settled days to fill.</summary>
    private static Rig Healthy(Action<TCEnergySettings>? tweak = null)
    {
        var rig = new Rig(tweak).ServeHealthy();
        rig.History.Snapshot = FakeLoadHistory.Completed(Kit.D("2021-09-10"), Kit.D("2026-12-05"), Unfilled);
        return rig;
    }

    private static Task<LoaderRunResult> Run(Rig rig, DateTime? start = null, DateTime? slot = null, DateTime? dateFrom = null) =>
        rig.Pipeline().ExecuteAsync(Kit.Context(start ?? At1105, slot ?? start ?? At1105, dateFrom: dateFrom, dateTo: dateFrom));

    [Fact]
    public async Task A_healthy_11_05_run_loads_every_unit_once_and_reports_changes_only()
    {
        var rig = Healthy();

        var result = await Run(rig);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(16, result.WorkUnitsSucceeded);   // dop + fresh + 8 hot + settled + 3 fill + chart + history
        Assert.Equal((16, 0, 0), (result.WorkUnitsTotal, result.WorkUnitsSkipped, result.WorkUnitsFailed));
        Assert.Equal(13 * 24 + 24 + 65_064 + 867, result.RecordsProcessed);   // the fake apply "inserts" every staged row
        Assert.Null(result.ErrorMessage);
        Assert.Equal("TCEnergy", result.LoaderId);

        Assert.Equal(Urls.Dop, rig.Http.Requests[0]);   // the probe runs before anything else
        Assert.Equal(16, rig.Http.Requests.Count);
        Assert.Empty(rig.Http.Unrouted);
        var gdsrDays = rig.Http.Requests.Where(u => u.Contains("gdsr?date=")).Select(u => Kit.D(u[^10..])).OrderBy(d => d).ToList();
        Assert.Equal(Unfilled.Concat(Enumerable.Range(1, 10).Select(i => Kit.D("2026-12-16").AddDays(-i))).OrderBy(d => d), gdsrDays);

        Assert.Equal(16, rig.LoadLog.Succeeded.Count);
        Assert.Empty(rig.LoadLog.Failed);
        Assert.Equal((1, 1), (rig.History.Reads, rig.Etags.Reads));
        Assert.Equal(13, rig.Writers.Gdsr.Sessions.Count);
        Assert.Equal(2, rig.Writers.Dop.Sessions.Count);   // JSON + history file
        Assert.Single(rig.Writers.Chart.Sessions);
        Assert.All(rig.Writers.Gdsr.Sessions.Concat(rig.Writers.Dop.Sessions).Concat(rig.Writers.Chart.Sessions), s => Assert.Equal(1, s.ApplyCalls));
    }

    [Fact]
    public async Task A_second_run_in_the_same_slot_skips_every_completed_key_before_any_request()
    {
        var rig = Healthy();
        await Run(rig);
        var before = rig.Http.Requests.Count;

        var again = await Run(rig);

        Assert.True(again.Success, again.ErrorMessage);
        Assert.Equal((0, 16, 0), (again.WorkUnitsSucceeded, again.WorkUnitsSkipped, again.WorkUnitsFailed));
        Assert.Equal(0, again.RecordsProcessed);
        Assert.Equal(new[] { Urls.Dop }, rig.Http.Requests.Skip(before));   // the probe only (the key is already done)
    }

    [Fact]
    public async Task The_next_hour_rereads_only_the_fresh_day()
    {
        var rig = Healthy();
        await Run(rig);
        var before = rig.Http.Requests.Count;

        var next = await Run(rig, At1105.AddHours(1));

        Assert.True(next.Success, next.ErrorMessage);
        Assert.Equal(new[] { Urls.Dop, Urls.Gdsr(Fresh) }, rig.Http.Requests.Skip(before));
        Assert.Equal(1, next.WorkUnitsSucceeded);
        Assert.Contains(rig.LoadLog.Succeeded, s => s.Key == "gdsr;day=20261215;run=2026121612");
    }

    [Fact]
    public async Task Not_yet_published_completes_the_fresh_key_with_zero_records_and_nothing_staged()
    {
        var rig = Healthy();
        rig.Http.Route(Urls.Gdsr(Fresh), Res.NotEnoughData);

        var result = await Run(rig);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(("gdsr;day=20261215;run=2026121611", 0), rig.LoadLog.Succeeded);
        Assert.DoesNotContain(rig.Writers.Gdsr.Sessions, s => s.Rows.Any(r => (DateTime)r[0]! == Fresh));
        Assert.Contains(rig.Log.At(LogLevel.Information), m => m.Contains("1 not yet published"));
    }

    [Fact]
    public async Task A_hot_day_still_unpublished_fails_only_its_unit_and_alerts()
    {
        var rig = Healthy();
        rig.Http.Route(Urls.Gdsr(Kit.D("2026-12-13")), Res.NotEnoughData);

        var result = await Run(rig);

        Assert.False(result.Success);
        Assert.Equal((15, 1), (result.WorkUnitsSucceeded, result.WorkUnitsFailed));
        var failed = Assert.Single(result.FailedUnits);
        Assert.Equal("gdsr;day=20261213;run=20261216", failed.Key);
        Assert.Contains("HTTP 500", failed.ErrorText);
        Assert.Contains("Failed endpoint(s): gdsr", result.ErrorMessage);
        Assert.Contains("HTTP 500", rig.LoadLog.FailureOf("gdsr;day=20261213;run=20261216"));
    }

    [Theory]
    [InlineData(429)]
    [InlineData(403)]
    public async Task A_refusal_stops_the_run_and_units_not_started_open_no_load_log_row(int status)
    {
        var rig = Healthy(s => s.MaxConcurrentWorkUnits = 1);
        rig.Http.Route(Urls.Gdsr(Fresh), () => Res.Text(status, "denied"));

        var result = await Run(rig);

        Assert.False(result.Success);
        Assert.Equal(new[] { "dop;lm=20261216142529", "gdsr;day=20261215;run=2026121611" }, rig.LoadLog.Begun);
        Assert.Equal(1, rig.Http.Count(Urls.Gdsr(Fresh)));   // never retried
        Assert.Equal(new[] { Urls.Dop, Urls.Gdsr(Fresh) }, rig.Http.Requests);
        Assert.Contains("Run STOPPED", result.ErrorMessage);
        Assert.Contains("14 unit(s) not started", result.ErrorMessage);
        Assert.Equal((1, 1), (result.WorkUnitsSucceeded, result.WorkUnitsFailed));
    }

    [Fact]
    public async Task A_404_stops_its_endpoint_and_the_other_endpoints_still_run()
    {
        var rig = Healthy(s => s.MaxConcurrentWorkUnits = 1);
        rig.Http.Route(Urls.Gdsr(Fresh), () => Res.Text(404, "Not Found"));

        var result = await Run(rig);

        Assert.False(result.Success);
        Assert.DoesNotContain(rig.LoadLog.Begun, k => k.StartsWith("gdsr;", StringComparison.Ordinal) && k != "gdsr;day=20261215;run=2026121611");
        Assert.Contains("chart;slot=20261216-07", rig.LoadLog.Completed);
        Assert.Contains("dop-history;run=20261216", rig.LoadLog.Completed);
        Assert.Contains("Endpoint gdsr STOPPED", result.ErrorMessage);
        Assert.Contains("12 unit(s) not started", result.ErrorMessage);
        Assert.DoesNotContain("Run STOPPED", result.ErrorMessage);
    }

    [Fact]
    public async Task A_refused_probe_records_its_fetch_failed_unit_and_stops_the_run()
    {
        var rig = Healthy();
        rig.Http.Reroute(Urls.Dop, () => Res.Text(401, "Unauthorized"));

        var result = await Run(rig);

        Assert.False(result.Success);
        Assert.Equal(new[] { Urls.Dop }, rig.Http.Requests);
        Assert.Equal(new[] { "dop;fetch-failed;run=11111111222233334444555555555555" }, rig.LoadLog.Begun);
        Assert.Contains("HTTP 401", rig.LoadLog.FailureOf("dop;fetch-failed;run=11111111222233334444555555555555"));
        Assert.Contains("Run STOPPED", result.ErrorMessage);
        Assert.Equal(0, rig.History.Reads);   // the stop comes before the history read
    }

    [Fact]
    public async Task A_probe_that_throws_becomes_a_fetch_failed_unit_and_the_run_goes_on()
    {
        var rig = Healthy();
        rig.Etags.Throw = new InvalidOperationException("unexpected");

        var result = await Run(rig);

        Assert.False(result.Success);
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Contains("unexpected", rig.LoadLog.FailureOf("dop;fetch-failed;run=11111111222233334444555555555555"));
        Assert.DoesNotContain(Urls.Dop, rig.Http.Requests);
        Assert.Equal(15, result.WorkUnitsSucceeded);
    }

    [Fact]
    public async Task A_304_builds_no_DOP_unit_and_sends_arms_ETag()
    {
        var rig = Healthy();
        rig.Etags.ETag = Res.DopETag;
        rig.Http.Reroute(Urls.Dop, Res.NotModified);

        var result = await Run(rig);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(Res.DopETag, rig.Http.Sent.Single(s => s.Url == Urls.Dop).IfNoneMatch);
        Assert.DoesNotContain(rig.LoadLog.Begun, k => k.StartsWith("dop;", StringComparison.Ordinal));
        Assert.Equal(15, result.WorkUnitsSucceeded);
    }

    [Fact]
    public async Task The_load_history_is_read_only_when_a_fill_could_be_built()
    {
        var off = Healthy(s => s.FillMaxUnitsPerRun = 0);
        await Run(off);
        Assert.Equal(0, off.History.Reads);

        var noGdsr = Healthy(s => s.EnabledEndpoints.Remove("gdsr"));
        await Run(noGdsr);
        Assert.Equal(0, noGdsr.History.Reads);
        Assert.DoesNotContain(noGdsr.Http.Requests, u => u.Contains("gdsr?date="));

        var unavailable = Healthy();
        unavailable.History.Snapshot = TCEnergyLoadHistorySnapshot.Unavailable;
        var result = await Run(unavailable);
        Assert.Equal(13, result.WorkUnitsSucceeded);   // no fill
        Assert.Contains(unavailable.Log.At(LogLevel.Information), m => m.Contains("fill off (no load history)"));
    }

    [Fact]
    public async Task DateFrom_and_DateTo_are_ignored()
    {
        var plain = Healthy();
        await Run(plain);
        var ranged = Healthy();
        await Run(ranged, dateFrom: Kit.D("2022-01-01"));

        Assert.Equal(plain.LoadLog.Begun.OrderBy(k => k), ranged.LoadLog.Begun.OrderBy(k => k));
        Assert.Contains(ranged.Log.At(LogLevel.Information), m => m.Contains("DateFrom/DateTo are ignored"));
    }

    [Fact]
    public async Task A_non_JSON_200_fails_its_unit_with_nothing_staged()
    {
        var rig = Healthy();
        rig.Http.Route(Urls.Gdsr(Kit.D("2026-12-14")), () => Res.Html());
        rig.Http.Reroute(Urls.Dop, () => Res.Dop(System.Text.Encoding.UTF8.GetBytes("<html/>")));

        var result = await Run(rig);

        Assert.Equal(2, result.WorkUnitsFailed);
        Assert.Contains("not JSON", rig.LoadLog.FailureOf("gdsr;day=20261214;run=20261216"));
        Assert.Contains("not JSON", rig.LoadLog.FailureOf("dop;lm=20261216142529"));
        Assert.DoesNotContain(rig.Writers.Dop.Sessions, s => s.ApplyRequest?.ScopeParameters.Any(p => p.Name == "@Source" && (string?)p.Value == "J") == true);
    }

    [Fact]
    public async Task A_unit_that_outlives_WorkUnitTimeoutSeconds_fails_by_itself()
    {
        // Only the chart runs, so no other unit can be slowed past a 1 s budget by a busy machine.
        var rig = Healthy(s => { s.WorkUnitTimeoutSeconds = 1; s.EnabledEndpoints = new List<string> { "chart" }; });
        rig.Http.BeforeAnswer = (url, ct) => url == Urls.Chart ? Task.Delay(TimeSpan.FromSeconds(30), ct) : Task.CompletedTask;

        var started = DateTime.UtcNow;
        var result = await Run(rig);

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20), "the unit budget, not the 30 s hang, must end the unit");
        Assert.Equal((0, 1), (result.WorkUnitsSucceeded, result.WorkUnitsFailed));
        Assert.Contains("Work unit timed out after 1s", rig.LoadLog.FailureOf("chart;slot=20261216-07"));
        Assert.Single(rig.Http.Requests);   // a cancelled attempt is not retried
    }

    [Fact]
    public async Task The_fetch_budget_names_the_last_problem_instead_of_a_generic_timeout()
    {
        var rig = new Rig();
        var hot = Kit.D("2026-12-14");
        rig.Http.Route(Urls.Gdsr(hot), Res.Gdsr502);
        rig.Http.BeforeAnswer = async (url, ct) =>
        {
            if (rig.Http.Count(url) > 1) await Task.Delay(TimeSpan.FromSeconds(30), ct);   // the retry hangs
        };
        var reader = new GdsrReader(rig.Fetcher(TimeSpan.FromMilliseconds(500)), rig.Stager(), rig.Log);

        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() =>
            reader.ReadAsync(Rig.GdsrUnit(TCEnergyUnitKind.GdsrHot, hot), rig.Run(At1105), CancellationToken.None));

        Assert.Contains("fetch budget", ex.Message);
        Assert.Contains("Last problem: HTTP 502", ex.Message);
    }

    [Fact]
    public async Task At_most_MaxConcurrentWorkUnits_requests_are_in_flight()
    {
        var rig = Healthy();
        var inFlight = 0;
        var peak = 0;
        rig.Http.BeforeAnswer = async (_, ct) =>
        {
            var now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref peak, now);
            await Task.Delay(100, ct);   // long enough to overlap two units on a busy machine
            Interlocked.Decrement(ref inFlight);
        };

        var result = await Run(rig);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, peak);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }

    [Fact]
    public async Task An_apply_refusal_fails_its_unit_and_the_message_reaches_the_load_log()
    {
        var rig = Healthy();
        var pipeline = rig.Pipeline();
        rig.Writers.Chart.Apply = (_, _) => throw new DataLoader.Core.Sinks.StagedScopeApplyException("arm.ChartDay",
            DataLoader.Core.Sinks.StagedScopeFailureKind.OutOfScope, 51602, "day missing", SqlErrors.Make(51602, "day missing"));

        var result = await pipeline.ExecuteAsync(Kit.Context(At1105, At1105));

        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Contains("OutOfScope", rig.LoadLog.FailureOf("chart;slot=20261216-07"));
        Assert.True(rig.Writers.Chart.Session.Discarded);
    }

    [Fact]
    public async Task A_failed_unit_keeps_its_key_open_and_the_next_run_retries_it_under_the_same_key()
    {
        var rig = Healthy();
        rig.Http.Reroute(Urls.Chart, () => Res.Text(503, "busy"), () => Res.Text(503, "busy"), () => Res.Text(503, "busy"),
            () => Res.Text(503, "busy"), () => Res.Chart());

        var first = await Run(rig);
        var second = await Run(rig, At1105.AddMinutes(15));

        Assert.Equal(1, first.WorkUnitsFailed);
        Assert.True(second.Success, second.ErrorMessage);
        Assert.Equal(1, second.WorkUnitsSucceeded);   // only the chart: every other key completed in the first run
        Assert.Equal(2, rig.LoadLog.Begun.Count(k => k == "chart;slot=20261216-07"));
        Assert.Contains("chart;slot=20261216-07", rig.LoadLog.Completed);
        Assert.Equal(5, rig.Http.Count(Urls.Chart));
    }

    [Fact]
    public async Task An_unknown_DOP_key_is_warned_once_per_run()
    {
        var rig = Healthy();
        var body = System.Text.Encoding.UTF8.GetString(Kit.Fixture("dop/dop_norn.json")).Replace("\"usjrNGD\":\" \"", "\"usjrNGD\":\" \",\"osdaCGD\":\"1\"");
        rig.Http.Reroute(Urls.Dop, () => Res.Dop(System.Text.Encoding.UTF8.GetBytes(body)));

        var result = await Run(rig);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(rig.Log.At(LogLevel.Warning), w => w.Contains("new key 'osdaCGD'"));
    }
}
