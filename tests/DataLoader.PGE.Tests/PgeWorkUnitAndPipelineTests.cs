using System.Text.RegularExpressions;
using Cronos;
using DataLoader.Core.Dispatcher;
using DataLoader.Core.Time;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.PGE.Tests;

/// <summary>
/// Windows, keys and tiers (design §3, §5, §12) and the run (§5.6, §7.2): every key byte for byte, the late window
/// (00:12–01:57 CT reads issue day T = the previous Central date and builds no actual unit), the tiers never overlapping,
/// the fill oldest first and absent without history, and the shipped cron.
/// </summary>
public class PgeWorkUnitAndPipelineTests
{
    private static readonly DateTime Wed1312 = new(2026, 12, 16, 13, 12, 0);   // Central; T = 2026-12-16
    private static readonly DateTime Sun1312 = new(2026, 12, 20, 13, 12, 0);
    private static readonly DateTime T = Kit.D("2026-12-16");

    private static IReadOnlyList<PgeWorkUnit> Build(PgeSettings s, DateTime startCentral, PgeLoadHistorySnapshot? history = null, DateTime? slot = null) =>
        new PgeWorkUnitProvider(s).Build(Kit.Windows(s, startCentral, slot), history ?? FakeLoadHistory.Of());

    // ---- windows -------------------------------------------------------------------------------------------

    [Fact]
    public void The_windows_for_the_shipped_horizon()
    {
        var w = Kit.Windows(Kit.Settings(), Wed1312);
        Assert.Equal(T, w.Today);
        Assert.Equal(T.AddDays(3), w.ForecastTo);
        Assert.True(w.ActualTiersDue && w.RecentDue && w.CorrectionDue);
        Assert.False(w.AuditDue);
        Assert.Equal(T.AddDays(-120), w.AuditFrom);
        Assert.Equal(Kit.D("2015-01-01"), w.HistoryStartMonth);

        foreach (var e in PgeDescriptors.All)
        {
            var ew = w.For(e);
            Assert.Equal((10, 10), (ew.SettledAfterDays, ew.DaysBack));
            Assert.Equal((Kit.D("2026-12-13"), Kit.D("2026-12-15")), (ew.RecentFrom, ew.RecentTo));
            Assert.Equal((Kit.D("2026-12-01"), Kit.D("2026-12-12")), (ew.HotFrom, ew.HotTo));
            Assert.Equal(Kit.D("2026-11-01"), ew.SettledMonth);
        }
    }

    [Fact]
    public void Descriptor_floors_differ_per_endpoint_and_the_recent_tier_is_clipped_to_never_overlap_a_settled_month()
    {
        var s = Kit.Settings(x => { x.DaysBack = 2; x.SettledAfterDays = 2; });
        var w = Kit.Windows(s, new DateTime(2026, 12, 3, 13, 12, 0));

        var storage = w.For(PgeDescriptors.Storage);
        Assert.Equal((10, 10), (storage.SettledAfterDays, storage.DaysBack));
        Assert.Equal(Kit.D("2026-11-01"), storage.HotFrom);
        Assert.Equal(Kit.D("2026-10-01"), storage.SettledMonth);

        var sd = w.For(PgeDescriptors.SupplyDemand);
        Assert.Equal((2, 2), (sd.SettledAfterDays, sd.DaysBack));
        Assert.Equal(Kit.D("2026-12-01"), sd.HotFrom);
        Assert.Equal(Kit.D("2026-11-01"), sd.SettledMonth);
        Assert.Equal((Kit.D("2026-12-01"), Kit.D("2026-12-02")), (sd.RecentFrom, sd.RecentTo));   // T-3 = 11-30 is in the settled month
        Assert.True(sd.HotTo < sd.HotFrom);

        var units = new PgeWorkUnitProvider(s).Build(w, FakeLoadHistory.Of());
        Assert.DoesNotContain(units, u => u.Kind == PgeUnitKind.Hot && u.Endpoint == PgeDescriptors.SupplyDemand);
    }

    // ---- keys -----------------------------------------------------------------------------------------------

    [Fact]
    public void Every_key_format_of_a_Wednesday_correction_run()
    {
        var units = Build(Kit.Settings(), Wed1312);
        Assert.Equal(new[]
        {
            "fc;ep=storage;issue=20261216;slot=202612161312",
            "fc;ep=supplydemand;issue=20261216;slot=202612161312",
            "act;ep=storage;recent;run=2026121613",
            "act;ep=supplydemand;recent;run=2026121613",
            "act;ep=storage;hot;run=20261216",
            "act;ep=supplydemand;hot;run=20261216",
            "act;ep=storage;m=202611",
            "act;ep=supplydemand;m=202611",
            "act;ep=storage;m=201501",
            "act;ep=supplydemand;m=201501",
            "act;ep=storage;m=201502",
            "act;ep=supplydemand;m=201502"
        }, units.Select(u => u.Key));

        Assert.Equal((T, T.AddDays(3)), (units[0].Scope.From, units[0].Scope.To));
        Assert.Equal(T, units[0].IssueDate);
        Assert.Equal((Kit.D("2026-12-13"), Kit.D("2026-12-15")), (units[2].Scope.From, units[2].Scope.To));
        Assert.Equal((Kit.D("2026-12-01"), Kit.D("2026-12-12")), (units[4].Scope.From, units[4].Scope.To));
        Assert.Equal((Kit.D("2026-11-01"), Kit.D("2026-11-30")), (units[6].Scope.From, units[6].Scope.To));
        Assert.Equal((Kit.D("2015-01-01"), Kit.D("2015-01-31")), (units[8].Scope.From, units[8].Scope.To));
        Assert.Equal("act;ep=supplydemand;m=202402", PgeWorkUnitProvider.MonthKey(PgeDescriptors.SupplyDemand, new DateTime(2024, 2, 1)));
    }

    [Fact]
    public void Every_request_puts_the_later_date_in_start_date()
    {
        var api = new PgeApiClient(new HttpClient(), Kit.Settings(), new ListLogger());
        foreach (var u in Build(Kit.Settings(), Sun1312))
        {
            var p = Urls.Parse(api.ArchiveUri(u.Scope))!.Value;
            Assert.True(p.Start >= p.End, u.Key);
            Assert.Equal((u.Scope.To, u.Scope.From), (p.Start, p.End));
        }
    }

    [Fact]
    public void A_run_at_00_12_CT_reads_issue_day_T_as_the_previous_Central_date_and_builds_no_actual_units()
    {
        var at = new DateTime(2026, 12, 17, 0, 12, 0);
        var w = Kit.Windows(Kit.Settings(), at, at);
        Assert.Equal(T, w.Today);
        Assert.False(w.ActualTiersDue);

        var units = Build(Kit.Settings(), at, slot: at);
        Assert.Equal(new[] { "fc;ep=storage;issue=20261216;slot=202612170012", "fc;ep=supplydemand;issue=20261216;slot=202612170012" }, units.Select(u => u.Key));
        Assert.All(units, u => Assert.Equal((T, T.AddDays(3)), (u.Scope.From, u.Scope.To)));

        var last = new DateTime(2026, 12, 17, 1, 57, 0);   // 23:57 PT
        Assert.All(Build(Kit.Settings(), last, slot: last), u => Assert.Equal(PgeUnitKind.Forecast, u.Kind));
        Assert.Equal(T, Kit.Windows(Kit.Settings(), last, last).Today);
    }

    [Fact]
    public void The_recent_tier_runs_only_in_its_hours_and_the_hot_tier_only_from_the_correction_hour()
    {
        var morning = Build(Kit.Settings(), new DateTime(2026, 12, 16, 7, 12, 0));
        Assert.Contains(morning, u => u.Kind == PgeUnitKind.Recent);
        Assert.DoesNotContain(morning, u => u.Kind == PgeUnitKind.Hot);

        var noRecent = Build(Kit.Settings(s => s.RecentActualHoursCentral = new List<int> { 9 }), Wed1312);
        Assert.DoesNotContain(noRecent, u => u.Kind == PgeUnitKind.Recent);
        Assert.Contains(noRecent, u => u.Kind == PgeUnitKind.Hot);
    }

    [Fact]
    public void The_Sunday_audit_reads_120_days_before_the_settled_month_in_61_day_parts()
    {
        var units = Build(Kit.Settings(), Sun1312);
        var audit = units.Where(u => u.Kind == PgeUnitKind.Audit && u.Endpoint == PgeDescriptors.Storage).ToList();
        Assert.Equal(new[] { "act;ep=storage;audit;week=2026-W51;part=1", "act;ep=storage;audit;week=2026-W51;part=2" }, audit.Select(u => u.Key));
        Assert.Equal((Kit.D("2026-08-22"), Kit.D("2026-10-21")), (audit[0].Scope.From, audit[0].Scope.To));
        Assert.Equal((Kit.D("2026-10-22"), Kit.D("2026-10-31")), (audit[1].Scope.From, audit[1].Scope.To));
        Assert.All(audit, u => Assert.True(u.Scope.Days <= 61));
        Assert.DoesNotContain(Build(Kit.Settings(s => s.AuditDays = 0), Sun1312), u => u.Kind == PgeUnitKind.Audit);
    }

    // ---- fill (P4, S4) --------------------------------------------------------------------------------------

    [Fact]
    public void The_fill_runs_months_oldest_first_both_endpoints_in_step_and_skips_done_and_failed_today()
    {
        var history = FakeLoadHistory.Of(new[] { "act;ep=storage;m=201501" }, new[] { "act;ep=supplydemand;m=201502" });
        var fill = Build(Kit.Settings(s => s.FillMaxUnitsPerRun = 5), Wed1312, history).Where(u => u.Kind == PgeUnitKind.Fill).Select(u => u.Key);
        Assert.Equal(new[] { "act;ep=supplydemand;m=201501", "act;ep=storage;m=201502", "act;ep=storage;m=201503", "act;ep=supplydemand;m=201503", "act;ep=storage;m=201504" }, fill);
    }

    [Theory]
    [InlineData("history unavailable")]
    [InlineData("switch off")]
    [InlineData("cap 0")]
    public void Without_history_or_with_the_fill_off_there_is_no_fill(string why)
    {
        var s = Kit.Settings(x =>
        {
            if (why == "switch off") x.FillSettledZone = false;
            if (why == "cap 0") x.FillMaxUnitsPerRun = 0;
        });
        Assert.DoesNotContain(Build(s, Wed1312, why == "history unavailable" ? PgeLoadHistorySnapshot.Unavailable : null), u => u.Kind == PgeUnitKind.Fill);
    }

    [Fact]
    public void A_completed_settled_month_is_not_built_again()
    {
        var units = Build(Kit.Settings(), Wed1312, FakeLoadHistory.Of(new[] { "act;ep=storage;m=202611" }));
        Assert.DoesNotContain(units, u => u.Key == "act;ep=storage;m=202611");
        Assert.Contains(units, u => u.Key == "act;ep=supplydemand;m=202611");
    }

    [Fact]
    public void Over_a_year_of_slots_the_tiers_never_overlap_and_the_late_window_has_only_forecasts()
    {
        var s = Kit.Settings();
        var cron = CronExpression.Parse(ShippedCron);
        var from = Kit.Utc(new DateTime(2026, 1, 1));
        var slots = cron.GetOccurrences(from, from.AddDays(366), CentralTime.Zone).Where((_, i) => i % 5 == 0).ToList();
        Assert.True(slots.Count > 5000);

        foreach (var slotUtc in slots)
        {
            var central = TimeZoneInfo.ConvertTimeFromUtc(slotUtc, CentralTime.Zone);
            var w = new PgeWindows(s, slotUtc, slotUtc);   // from the instant: a Central wall clock is ambiguous on the fall-back night
            var units = new PgeWorkUnitProvider(s).Build(w, FakeLoadHistory.Of());   // throws on any overlap

            Assert.Equal(w.Today, UsPacificTime.DateOf(slotUtc));
            Assert.Equal(2, units.Count(u => u.Kind == PgeUnitKind.Forecast));
            if (central.Hour < 7) Assert.All(units, u => Assert.Equal(PgeUnitKind.Forecast, u.Kind));
            Assert.All(units.Where(u => u.Kind != PgeUnitKind.Forecast), u => Assert.True(u.Scope.To < w.Today, u.Key));   // actuals end by T-1
        }
    }

    // ---- the validator uses the provider's windows (skill check 5) ---------------------------------------------

    [Fact]
    public void The_validator_command_takes_T_and_the_storage_horizon_with_a_120_s_timeout()
    {
        var s = Kit.Settings();
        using var cmd = new PgeLoadValidator(s, new ListLogger()).CreateCommand(new SqlConnection(), Kit.Windows(s, Wed1312));
        Assert.Equal("arm.usp_ValidateLoad", cmd.CommandText);
        Assert.Equal(120, cmd.CommandTimeout);
        Assert.Equal(T, cmd.Parameters["@Today"].Value);
        Assert.Equal(10, cmd.Parameters["@CheckFromDays"].Value);
        Assert.Equal(24, cmd.Parameters["@StaleStageHours"].Value);
    }

    // ---- the shipped schedule (design §5.1, PG11; sql/Core/hotfixes/2026-12-16_AddPGE.sql) ---------------------

    private static string ShippedCron
    {
        get
        {
            var sql = File.ReadAllText(Path.Combine(Kit.RepoRoot, "sql", "Core", "hotfixes", "2026-12-16_AddPGE.sql"));
            var m = Regex.Match(sql, @"INSERT\s+INTO\s+@Cron\s*\(\s*CronExpression\s*\)\s*VALUES\s*\(\s*'([^']+)'\s*\)", RegexOptions.IgnoreCase);
            Assert.True(m.Success);
            return m.Groups[1].Value;
        }
    }

    [Fact]
    public void The_hotfix_ships_the_late_window_cron_76_runs_a_day()
    {
        Assert.Equal("12,27,42,57 0-1,7-23 * * *", ShippedCron);
        var cron = CronExpression.Parse(ShippedCron);
        foreach (var day in new[] { "2026-12-16", "2026-07-01", "2026-03-08" }.Select(Kit.D))
            Assert.Equal(76, cron.GetOccurrences(Kit.Utc(day), Kit.Utc(day.AddDays(1)), CentralTime.Zone).Count());
    }

    [Theory]
    [InlineData(2026)]
    [InlineData(2027)]
    public void Every_night_the_announced_11_PM_PT_plan_is_read_within_15_minutes_for_its_own_issue_day(int year)
    {
        var cron = CronExpression.Parse(ShippedCron);
        var s = Kit.Settings();
        for (var day = new DateTime(year, 1, 1); day.Year == year; day = day.AddDays(1))
        {
            var postedUtc = UsPacificTime.FromLocal(day.AddHours(23)).Instant!.Value.UtcDateTime;
            var slot = cron.GetOccurrences(postedUtc, postedUtc.AddMinutes(15), CentralTime.Zone, fromInclusive: true, toInclusive: true).FirstOrDefault();
            Assert.True(slot != default, $"{day:yyyy-MM-dd}: no slot within 15 minutes of 23:00 PT");

            var central = TimeZoneInfo.ConvertTimeFromUtc(slot, CentralTime.Zone);
            var units = new PgeWorkUnitProvider(s).Build(new PgeWindows(s, slot, slot), PgeLoadHistorySnapshot.Unavailable);
            Assert.All(units, u => Assert.Equal(day, u.IssueDate));
            Assert.Equal(day.AddDays(1), central.Date);   // the next Central date, the same Pacific issue day
        }
    }

    [Fact]
    public void On_the_Central_fall_back_night_the_repeated_01_xx_hour_reads_the_next_issue_day_under_new_keys()
    {
        // Design §5.1 says the repeated hour "reuses its slot= keys, so the second pass is skipped". The slot token does
        // repeat (01:12 both times), but T is the Pacific date of the instant: 23:12 PDT 10-31 the first time, 00:12 PDT
        // 11-01 the second, so the issue token differs and nothing is skipped (the second pass reads T = 11-01 early).
        var s = Kit.Settings();
        var cron = CronExpression.Parse(ShippedCron);
        var slots = cron.GetOccurrences(new DateTime(2026, 11, 1, 5, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc), CentralTime.Zone).ToList();
        var keys = slots.SelectMany(u => new PgeWorkUnitProvider(s).Build(new PgeWindows(s, u, u), PgeLoadHistorySnapshot.Unavailable)).Select(x => x.Key).ToList();

        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.Equal(16, keys.Count(k => k.Contains("issue=20261031;", StringComparison.Ordinal)));   // 00:12..01:57 CDT, both endpoints
        var secondPass = slots.Count(u => u.Hour == 7);                                               // 01:12..01:57 CST
        Assert.Equal(4, secondPass);
        Assert.Equal(new[] { "fc;ep=storage;issue=20261101;slot=202611010112", "fc;ep=supplydemand;issue=20261101;slot=202611010112" },
            keys.Where(k => k.Contains("issue=20261101;", StringComparison.Ordinal)).Take(2));
        Assert.Contains("fc;ep=storage;issue=20261031;slot=202611010112", keys);   // the same slot token, the other issue day
    }

    // ---- the pipeline ---------------------------------------------------------------------------------------

    private static Rig Healthy(Action<PgeSettings>? tweak = null)
    {
        var rig = new Rig(tweak).ServeHealthy();
        rig.History.Snapshot = FakeLoadHistory.Of();
        return rig;
    }

    [Fact]
    public async Task A_healthy_run_reads_forecasts_first_then_every_tier_in_order_one_at_a_time()
    {
        var rig = Healthy();
        var pipeline = rig.Pipeline();

        var result = await pipeline.ExecuteAsync(Kit.Context(Wed1312, Wed1312));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[]
        {
            "storage 2026-12-16..2026-12-19", "supplydemand 2026-12-16..2026-12-19",
            "storage 2026-12-13..2026-12-15", "supplydemand 2026-12-13..2026-12-15",
            "storage 2026-12-01..2026-12-12", "supplydemand 2026-12-01..2026-12-12",
            "storage 2026-11-01..2026-11-30", "supplydemand 2026-11-01..2026-11-30",
            "storage 2015-01-01..2015-01-31", "supplydemand 2015-01-01..2015-01-31",
            "storage 2015-02-01..2015-02-28", "supplydemand 2015-02-01..2015-02-28"
        }, rig.Http.Requests.Select(Urls.Describe));
        Assert.Equal(12, result.WorkUnitsSucceeded);
        Assert.Equal(1, rig.History.Reads);
        Assert.Equal(Kit.Utc(new DateTime(2026, 12, 16)), rig.History.FailedSinceUtc);
        Assert.Equal(T, pipeline.LastWindows!.Today);
        Assert.All(rig.Http.Sent, r => Assert.Equal(1, rig.Http.Count(r.Url)));
    }

    [Fact]
    public async Task A_late_window_run_reads_no_load_history_and_only_the_two_forecasts()
    {
        var rig = Healthy();
        var at = new DateTime(2026, 12, 17, 1, 12, 0);

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(at, at));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(0, rig.History.Reads);
        Assert.Equal(new[] { "storage 2026-12-16..2026-12-19", "supplydemand 2026-12-16..2026-12-19" }, rig.Http.Requests.Select(Urls.Describe));
    }

    [Fact]
    public async Task Plan_not_yet_posted_is_a_successful_run_that_stores_nothing()
    {
        var rig = Healthy();
        rig.Http.Fallback = url => Urls.Parse(url) is { } p
            ? Res.Archive(p.Start == T.AddDays(3) ? Body.For(p.Endpoint, T, T.AddDays(2)) : Body.For(p.Endpoint, p.End, p.Start))
            : null;
        var early = new DateTime(2026, 12, 16, 7, 12, 0);

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(early, early));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(("fc;ep=storage;issue=20261216;slot=202612160712", 0), rig.LoadLog.Succeeded);
        Assert.Empty(rig.Versions.Versions);
        Assert.Contains(rig.Log.At(LogLevel.Information), l => l.Contains("plan not yet posted"));
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    public async Task A_refusal_stops_the_run_and_later_units_open_no_load_log_row(int status)
    {
        var rig = Healthy();
        rig.Http.Route(Urls.Storage(T, T.AddDays(3)), () => Res.Status(status, "Access Denied"));

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1312, Wed1312));

        Assert.False(result.Success);
        Assert.Contains("Run STOPPED", result.ErrorMessage);
        Assert.Contains("11 unit(s) not started", result.ErrorMessage);
        Assert.Single(rig.Http.Requests);
        Assert.Equal(new[] { "fc;ep=storage;issue=20261216;slot=202612161312" }, rig.LoadLog.Begun);
    }

    [Fact]
    public async Task An_ordinary_failure_fails_only_its_unit()
    {
        var rig = Healthy();
        rig.Http.Route(Urls.Supply(Kit.D("2026-12-13"), Kit.D("2026-12-15")), () => Res.Bytes(200, Array.Empty<byte>()));

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1312, Wed1312));

        Assert.False(result.Success);
        Assert.Equal((11, 1), (result.WorkUnitsSucceeded, result.WorkUnitsFailed));
        Assert.Contains("Failed: supplydemand Recent", result.ErrorMessage);
        Assert.Contains("0-byte body", rig.LoadLog.FailureOf("act;ep=supplydemand;recent;run=2026121613"));
    }

    [Fact]
    public async Task Completed_keys_are_skipped_before_any_request_and_DateFrom_is_ignored()
    {
        var rig = Healthy();
        rig.LoadLog.Completed.Add("act;ep=storage;hot;run=20261216");
        rig.LoadLog.Completed.Add("act;ep=storage;recent;run=2026121613");

        var result = await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1312, Wed1312, dateFrom: Kit.D("2020-01-01")));

        Assert.Equal(2, result.WorkUnitsSkipped);
        Assert.Equal(0, rig.Http.Count(Urls.Storage(Kit.D("2026-12-01"), Kit.D("2026-12-12"))));
        Assert.Contains(rig.Log.At(LogLevel.Information), l => l.Contains("DateFrom/DateTo are ignored"));
    }

    [Fact]
    public async Task Without_load_history_the_run_builds_no_fill()
    {
        var rig = Healthy();
        rig.History.Snapshot = PgeLoadHistorySnapshot.Unavailable;

        await rig.Pipeline().ExecuteAsync(Kit.Context(Wed1312, Wed1312));

        Assert.DoesNotContain(rig.LoadLog.Begun, k => k.Contains(";m=2015", StringComparison.Ordinal));
        Assert.Equal(8, rig.Http.Requests.Count);
    }

    [Fact]
    public async Task Forecast_polls_through_the_day_store_one_version_per_distinct_plan()
    {
        var rig = Healthy(s => s.EnabledEndpoints = new List<string> { "storage" });
        var plan1 = Body.For(PgeDescriptors.Storage, T, T.AddDays(3));
        var plan3 = Body.For(PgeDescriptors.Storage, T, T.AddDays(3), (d, s) => s.Ordinal == 2 ? "999" : Body.DefaultToken(d, s));
        var current = plan1;
        rig.Http.Fallback = url => Urls.Parse(url) is { } p
            ? Res.Archive(p.Start == T.AddDays(3) ? current : Body.For(p.Endpoint, p.End, p.Start))
            : null;

        foreach (var (slot, body) in new[] { (new DateTime(2026, 12, 16, 9, 42, 0), plan1), (new DateTime(2026, 12, 16, 9, 57, 0), plan1),
                     (new DateTime(2026, 12, 16, 18, 27, 0), plan3), (new DateTime(2026, 12, 17, 1, 12, 0), plan3) })
        {
            current = body;
            Assert.True((await rig.Pipeline().ExecuteAsync(Kit.Context(slot, slot))).Success);
        }

        Assert.Equal(2, rig.Versions.Versions[("storage", T)].Count);
    }
}
