using System.Text.RegularExpressions;
using Cronos;
using DataLoader.Core.Dispatcher;
using DataLoader.Core.Time;
using Microsoft.Data.SqlClient;
using Xunit;

namespace DataLoader.SoCalGas.Tests;

/// <summary>
/// Windows, keys and tiers (design §3.2–§3.3, §5, §12): every key byte for byte, both clocks, the tiers never
/// overlapping, the fills oldest first and absent without history or a floor, <c>lp=unknown</c> always running, and the
/// shipped dispatcher cron capturing the ~20:20 PT final on every day of 2026–2027.
/// </summary>
public class SoCalGasWorkUnitTests
{
    private static readonly DateTime Wed1307 = new(2026, 12, 16, 13, 7, 0);   // Central; T = 2026-12-16
    private static readonly DateTime Sun1307 = new(2026, 12, 20, 13, 7, 0);
    private static readonly DateTime Floor = Kit.D("2023-11-01");
    private const string RunN = "11111111222233334444555555555555";

    private static SoCalGasWorkUnitProvider Provider(SoCalGasSettings s) => new(s);

    private static LedgerProbeResult Fetched(DateTime today, string lastPublished = "12/14/2026 12:21 PM PCT") =>
        new(LedgerProbeOutcome.Fetched, LedgerScope.Create(today, today), Res.Response(new byte[] { 1 }, "ISO-8859-4"),
            SoCalGasTime.ParsePct(lastPublished, "Last Published Date"), null);

    private static LedgerProbeResult Failed(DateTime today) =>
        new(LedgerProbeOutcome.Failed, LedgerScope.Create(today, today), null, null, "HTTP 502");

    private static IReadOnlyList<SoCalGasWorkUnit> Build(
        SoCalGasSettings s, DateTime startCentral, SoCalGasLoadHistorySnapshot? history = null, DateTime? floor = null,
        LedgerProbeResult? probe = null, DateTime? slotCentral = null)
    {
        var w = Kit.Windows(s, startCentral, slotCentral);
        return Provider(s).Build(w, Kit.RunId, history ?? FakeLoadHistory.Of(), floor, probe);
    }

    // ---- the two clocks ------------------------------------------------------------------------------------

    [Fact]
    public void T_is_the_Pacific_date_of_the_start_and_the_slot_is_Central()
    {
        var s = Kit.Settings();
        var w = Kit.Windows(s, Wed1307);
        Assert.Equal(Kit.D("2026-12-16"), w.Today);
        Assert.Equal(Wed1307, w.Slot);
        Assert.True(w.CorrectionDue);
        Assert.False(w.AuditDue);
        Assert.True(w.ProbeHour);

        // An on-demand run at 00:30 CT is 22:30 PT the day before: T is the EARLIER date.
        var late = Kit.Windows(s, new DateTime(2026, 12, 17, 0, 30, 0));
        Assert.Equal(Kit.D("2026-12-16"), late.Today);
        Assert.False(late.ProbeHour);
        Assert.Equal(new DateTime(2026, 12, 17, 0, 30, 0), late.Slot);

        // The slot decides keys and gates; the start decides T.
        var slotted = Kit.Windows(s, new DateTime(2026, 12, 16, 13, 9, 30), new DateTime(2026, 12, 16, 12, 52, 0));
        Assert.Equal(new DateTime(2026, 12, 16, 12, 52, 0), slotted.Slot);
        Assert.False(slotted.CorrectionDue);
    }

    [Fact]
    public void The_windows_for_the_shipped_horizon()
    {
        var w = Kit.Windows(Kit.Settings(), Wed1307);

        Assert.Equal((10, 10, 10), (w.OpsDaysBack, w.OpsSettledAfterDays, w.MaintSettledAfterDays));
        Assert.Equal((Kit.D("2026-12-07"), Kit.D("2026-12-15")), (w.OpsHotFrom, w.OpsHotTo));          // 9 pages
        Assert.Equal((Kit.D("2026-12-06"), Kit.D("2026-12-06")), (w.OpsSettledFrom, w.OpsSettledTo));  // 1 page
        Assert.Equal(Kit.D("2026-12-05"), w.OpsFillTo);
        Assert.Equal(Kit.D("2026-12-01"), w.MaintHotFrom);
        Assert.Equal(Kit.D("2026-11-01"), w.SettledMonth);
        Assert.Equal((Kit.D("2026-12-16"), Kit.D("2027-03-15")), (w.WindowFrom, w.WindowTo));             // 90 days
        Assert.Equal((Kit.D("2026-12-01"), Kit.D("2026-12-15")), (w.PastHot!.From, w.PastHot.To));
        Assert.Equal(Kit.D("2015-01-01"), w.HistoryStartMonth);
        Assert.Equal(Kit.Utc(new DateTime(2026, 12, 16)), w.TodayStartUtc);
        Assert.Equal(Kit.Utc(new DateTime(2026, 12, 16, 13, 0, 0)), w.HourStartUtc);
        Assert.Equal(Kit.Utc(new DateTime(2026, 12, 16, 13, 0, 0)), w.CorrectionInstantUtc);
    }

    [Theory]
    [InlineData(1, 1, 2, 2, 10)]     // below every floor: the floors apply
    [InlineData(10, 10, 10, 10, 10)]
    [InlineData(5, 3, 5, 3, 10)]
    [InlineData(3, 12, 12, 12, 12)]  // DaysBack below SettledAfterDays: the settled band keeps a day
    public void Descriptor_floors_only_widen(int daysBack, int settled, int opsBack, int opsSettled, int maintSettled)
    {
        var w = Kit.Windows(Kit.Settings(s => { s.DaysBack = daysBack; s.SettledAfterDays = settled; }), Wed1307);
        Assert.Equal((opsBack, opsSettled, maintSettled), (w.OpsDaysBack, w.OpsSettledAfterDays, w.MaintSettledAfterDays));
        Assert.True(w.OpsSettledFrom <= w.OpsSettledTo);
    }

    [Theory]
    [InlineData("2026-12-16", 10, "2026-12-01")]
    [InlineData("2026-12-09", 10, "2026-11-01")]
    [InlineData("2026-12-10", 10, "2026-12-01")]   // Nov 30 <= Nov 30: November is eligible from today
    [InlineData("2026-12-11", 10, "2026-12-01")]
    [InlineData("2026-03-10", 10, "2026-03-01")]   // Feb 28 <= Feb 28
    [InlineData("2028-03-10", 10, "2028-03-01")]   // Feb 29 <= Feb 29
    [InlineData("2028-03-09", 10, "2028-02-01")]
    [InlineData("2027-01-05", 10, "2026-12-01")]
    public void HotFrom_is_the_first_day_of_the_oldest_month_not_yet_settled_eligible(string today, int settled, string hotFrom)
    {
        Assert.Equal(Kit.D(hotFrom), SoCalGasTime.HotFrom(Kit.D(today), settled));
    }

    // ---- keys, byte for byte -------------------------------------------------------------------------------

    [Fact]
    public void Every_key_format_of_a_Wednesday_correction_run()
    {
        var units = Build(Kit.Settings(), Wed1307, floor: Floor, probe: Fetched(Kit.D("2026-12-16")));
        var keys = units.Select(u => u.Key).ToList();

        Assert.Equal("ops;day=20261216;slot=202612161307", keys[0]);
        Assert.Equal("maint;win;from=20261216;lp=202612141221", keys[1]);
        Assert.Equal("maint;day=20261216;slot=2026121613", keys[2]);
        Assert.Equal(Enumerable.Range(1, 9).Select(i => $"ops;day={Kit.D("2026-12-16").AddDays(-i):yyyyMMdd};run=20261216"), keys.Skip(3).Take(9));
        Assert.Equal("maint;past;run=20261216", keys[12]);
        Assert.Equal("ops;day=20261206", keys[13]);
        Assert.Equal("maint;m=202611", keys[14]);
        Assert.Equal(Enumerable.Range(0, 20).Select(i => $"ops;day={Floor.AddDays(i):yyyyMMdd}"), keys.Skip(15).Take(20));
        Assert.Equal(new[] { "maint;m=201501", "maint;m=201502" }, keys.Skip(35));
        Assert.Equal(37, keys.Count);

        Assert.Equal(new[] { 'L' }, units.Where(u => u.Kind == SoCalGasUnitKind.OpsLive).Select(u => u.SeenBy));
        Assert.All(units.Where(u => u.Kind == SoCalGasUnitKind.OpsHot), u => Assert.Equal('C', u.SeenBy));
        Assert.All(units.Where(u => u.Kind is SoCalGasUnitKind.OpsSettled or SoCalGasUnitKind.OpsFill), u => Assert.Equal('F', u.SeenBy));
        Assert.Equal(new[] { 'W', 'P', 'H', 'S', 'S', 'S' }, units.Where(u => !u.IsOps).Select(u => u.ReadKind));
        Assert.Equal((Kit.D("2026-12-16"), Kit.D("2027-03-15")), (units[1].Scope!.From, units[1].Scope!.To));
        Assert.Equal((Kit.D("2026-11-01"), Kit.D("2026-11-30")), (units[14].Scope!.From, units[14].Scope!.To));
    }

    [Fact]
    public void The_key_helpers_render_exactly()
    {
        Assert.Equal("ops;day=20261216", SoCalGasWorkUnitProvider.OpsSettledKey(Kit.D("2026-12-16")));
        Assert.Equal("ops;day=20261216;slot=202612170007", SoCalGasWorkUnitProvider.LiveKey(Kit.D("2026-12-16"), new DateTime(2026, 12, 17, 0, 7, 0)));
        Assert.Equal("maint;m=201501", SoCalGasWorkUnitProvider.MonthKey(new DateTime(2015, 1, 1)));
        Assert.Equal("maint;day=20261216;slot=2026121606", SoCalGasWorkUnitProvider.ProbeKey(Kit.D("2026-12-16"), new DateTime(2026, 12, 16, 6, 7, 0)));
        Assert.Equal("maint;win;from=20261216;lp=202612141221",
            SoCalGasWorkUnitProvider.WindowKey(Kit.D("2026-12-16"), new DateTime(2026, 12, 14, 12, 21, 0), Kit.RunId));
        Assert.Equal($"maint;win;from=20261216;lp=unknown;run={RunN}", SoCalGasWorkUnitProvider.WindowKey(Kit.D("2026-12-16"), null, Kit.RunId));
        Assert.Equal("2026-W51", SoCalGasTime.IsoWeek(Kit.D("2026-12-20")));
        Assert.Equal("2026-W53", SoCalGasTime.IsoWeek(Kit.D("2027-01-01")));   // the ISO year, not the calendar year
    }

    [Fact]
    public void A_failed_probe_or_an_unparsable_token_keys_the_window_lp_unknown_unique_per_run_and_builds_no_probe_apply()
    {
        var today = Kit.D("2026-12-16");
        foreach (var probe in new[] { Failed(today), Fetched(today, "garbage") })
        {
            var units = Build(Kit.Settings(), Wed1307, probe: probe);
            var window = Assert.Single(units, u => u.Kind == SoCalGasUnitKind.MaintWindow);
            Assert.Equal($"maint;win;from=20261216;lp=unknown;run={RunN}", window.Key);
            Assert.DoesNotContain(units, u => u.Kind == SoCalGasUnitKind.MaintProbe);
        }

        var other = Provider(Kit.Settings()).Build(Kit.Windows(Kit.Settings(), Wed1307), Guid.NewGuid(), FakeLoadHistory.Of(), null, Failed(today));
        Assert.NotEqual($"maint;win;from=20261216;lp=unknown;run={RunN}", other.Single(u => u.Kind == SoCalGasUnitKind.MaintWindow).Key);
    }

    [Fact]
    public void No_probe_means_no_window_unit()
    {
        var units = Build(Kit.Settings(), Wed1307, probe: null);
        Assert.DoesNotContain(units, u => u.Kind is SoCalGasUnitKind.MaintWindow or SoCalGasUnitKind.MaintProbe);
    }

    [Fact]
    public void Before_the_correction_hour_there_is_no_hot_pass_and_no_past_hot_read()
    {
        var units = Build(Kit.Settings(), new DateTime(2026, 12, 16, 12, 52, 0), floor: Floor);
        Assert.DoesNotContain(units, u => u.Kind is SoCalGasUnitKind.OpsHot or SoCalGasUnitKind.MaintPastHot);
        Assert.Contains(units, u => u.Kind == SoCalGasUnitKind.OpsSettled);   // the settled key is once-only, any hour
        Assert.Contains(units, u => u.Kind == SoCalGasUnitKind.MaintSettled);
    }

    [Fact]
    public void The_Sunday_audit_reads_the_90_days_before_the_settled_month_in_31_day_parts()
    {
        var units = Build(Kit.Settings(), Sun1307);
        var audit = units.Where(u => u.Kind == SoCalGasUnitKind.MaintAudit).ToList();

        Assert.Equal(new[] { "maint;audit;week=2026-W51;part=1", "maint;audit;week=2026-W51;part=2" }, audit.Select(u => u.Key));
        Assert.Equal((Kit.D("2026-09-21"), Kit.D("2026-10-21")), (audit[0].Scope!.From, audit[0].Scope!.To));
        Assert.Equal((Kit.D("2026-10-22"), Kit.D("2026-10-31")), (audit[1].Scope!.From, audit[1].Scope!.To));   // stops before the settled month
        Assert.All(audit, u => Assert.Equal('A', u.ReadKind));
        Assert.All(audit, u => Assert.True(u.Scope!.Days <= 31));

        // With November already settled, the audit runs up to HotFrom - 1.
        var done = Build(Kit.Settings(), Sun1307, FakeLoadHistory.Of(new[] { "maint;m=202611" }));
        var parts = done.Where(u => u.Kind == SoCalGasUnitKind.MaintAudit).ToList();
        Assert.Equal(3, parts.Count);
        Assert.Equal(Kit.D("2026-11-30"), parts[^1].Scope!.To);
        Assert.DoesNotContain(done, u => u.Kind == SoCalGasUnitKind.MaintSettled);
    }

    [Fact]
    public void MaintAuditDays_0_disables_the_audit()
    {
        var units = Build(Kit.Settings(s => s.MaintAuditDays = 0), Sun1307);
        Assert.DoesNotContain(units, u => u.Kind == SoCalGasUnitKind.MaintAudit);
    }

    // ---- fills (P4) ----------------------------------------------------------------------------------------

    [Fact]
    public void The_Daily_Operations_fill_runs_oldest_first_from_the_floor_and_skips_done_and_failed_today_pages()
    {
        var history = FakeLoadHistory.Of(
            completed: new[] { "ops;day=20231101", "ops;day=20231103" },
            failedToday: new[] { "ops;day=20231102" });
        var fill = Build(Kit.Settings(), Wed1307, history, Floor).Where(u => u.Kind == SoCalGasUnitKind.OpsFill).ToList();

        Assert.Equal(20, fill.Count);
        Assert.Equal(Kit.D("2023-11-04"), fill[0].EstimateDate);
        Assert.Equal(fill.Select(u => u.EstimateDate).OrderBy(d => d), fill.Select(u => u.EstimateDate));
        Assert.Equal(fill.Select(u => SoCalGasWorkUnitProvider.OpsSettledKey(u.EstimateDate!.Value)), fill.Select(u => u.Key));   // the settled key
    }

    [Fact]
    public void The_fill_never_reaches_into_the_settled_band()
    {
        var floor = Kit.D("2026-11-30");
        var fill = Build(Kit.Settings(), Wed1307, FakeLoadHistory.Of(), floor).Where(u => u.Kind == SoCalGasUnitKind.OpsFill).ToList();
        Assert.Equal(Kit.D("2026-12-05"), fill[^1].EstimateDate);
        Assert.Equal(6, fill.Count);
    }

    [Theory]
    [InlineData("history unavailable")]
    [InlineData("no floor")]
    [InlineData("FillSettledZone off")]
    [InlineData("cap 0")]
    public void Without_history_a_floor_or_the_switch_there_is_no_Daily_Operations_fill(string why)
    {
        var s = Kit.Settings(x =>
        {
            if (why == "FillSettledZone off") x.FillSettledZone = false;
            if (why == "cap 0") x.OpsFillMaxUnitsPerRun = 0;
        });
        var history = why == "history unavailable" ? SoCalGasLoadHistorySnapshot.Unavailable : FakeLoadHistory.Of();
        var units = Build(s, Wed1307, history, why == "no floor" ? null : Floor);
        Assert.DoesNotContain(units, u => u.Kind == SoCalGasUnitKind.OpsFill);
        if (why is "history unavailable" or "FillSettledZone off")
            Assert.DoesNotContain(units, u => u.Kind == SoCalGasUnitKind.MaintFill);
    }

    [Fact]
    public void The_maintenance_fill_runs_months_oldest_first_and_waits_for_a_month_the_audit_reads()
    {
        var fill = Build(Kit.Settings(s => s.MaintFillMaxUnitsPerRun = 3), Wed1307, FakeLoadHistory.Of(new[] { "maint;m=201501" }, new[] { "maint;m=201502" }))
            .Where(u => u.Kind == SoCalGasUnitKind.MaintFill).ToList();
        Assert.Equal(new[] { "maint;m=201503", "maint;m=201504", "maint;m=201505" }, fill.Select(u => u.Key));
        Assert.All(fill, u => Assert.Equal('S', u.ReadKind));

        // History almost complete: on Sunday the audit covers 2026-09-21..10-31, so September and October wait.
        var done = Enumerable.Range(0, 140).Select(i => SoCalGasWorkUnitProvider.MonthKey(new DateTime(2015, 1, 1).AddMonths(i))).ToList();
        var sunday = Build(Kit.Settings(s => s.MaintFillMaxUnitsPerRun = 5), Sun1307, FakeLoadHistory.Of(done))
            .Where(u => u.Kind == SoCalGasUnitKind.MaintFill).Select(u => u.Key).ToList();
        Assert.Empty(sunday);
        Assert.DoesNotContain("maint;m=202609", sunday);
        Assert.DoesNotContain("maint;m=202610", sunday);
        Assert.DoesNotContain("maint;m=202611", sunday);   // the settled tier's month, never the fill's
    }

    // ---- tiers never overlap ----------------------------------------------------------------------------------

    [Fact]
    public void Over_a_year_of_slots_no_two_units_share_a_key_or_a_page_and_the_tiers_are_disjoint()
    {
        var s = Kit.Settings();
        var cron = CronExpression.Parse(ShippedCron);
        var from = Kit.Utc(new DateTime(2026, 1, 1));
        var slots = cron.GetOccurrences(from, from.AddDays(366), CentralTime.Zone).Where((_, i) => i % 7 == 0).ToList();
        Assert.True(slots.Count > 3000);

        foreach (var slotUtc in slots)
        {
            var slotCentral = TimeZoneInfo.ConvertTimeFromUtc(slotUtc, CentralTime.Zone);
            var w = Kit.Windows(s, slotCentral, slotCentral);
            var units = Provider(s).Build(w, Kit.RunId, FakeLoadHistory.Of(), Floor, Fetched(w.Today));   // throws on any overlap

            var pages = units.Where(u => u.IsOps).ToLookup(u => u.Kind, u => u.EstimateDate!.Value);
            Assert.Equal(new[] { w.Today }, pages[SoCalGasUnitKind.OpsLive]);
            Assert.All(pages[SoCalGasUnitKind.OpsHot], d => Assert.InRange(d, w.Today.AddDays(-9), w.Today.AddDays(-1)));
            Assert.All(pages[SoCalGasUnitKind.OpsSettled], d => Assert.Equal(w.Today.AddDays(-10), d));
            Assert.All(pages[SoCalGasUnitKind.OpsFill], d => Assert.True(d < w.Today.AddDays(-10)));

            var maintDays = units.Where(u => !u.IsOps && u.Kind != SoCalGasUnitKind.MaintProbe && u.Kind != SoCalGasUnitKind.MaintWindow)
                .SelectMany(u => u.Scope!.Dates).ToList();
            Assert.Equal(maintDays.Count, maintDays.Distinct().Count());   // past hot, settled, audit and fill never overlap
            Assert.All(units.Where(u => u.Scope is not null), u => Assert.True(u.Scope!.Days is >= 1 and <= 122));
        }
    }

    [Fact]
    public void The_live_unit_alone_is_what_BuildLive_returns_and_Build_can_leave_it_out()
    {
        var s = Kit.Settings();
        var w = Kit.Windows(s, Wed1307);
        var live = Provider(s).BuildLive(w)!;
        Assert.Equal("ops;day=20261216;slot=202612161307", live.Key);
        Assert.DoesNotContain(Provider(s).Build(w, Kit.RunId, FakeLoadHistory.Of(), null, null, includeLive: false), u => u.Kind == SoCalGasUnitKind.OpsLive);
        Assert.Null(Provider(Kit.Settings(x => x.EnabledEndpoints = new List<string> { "maintenance" })).BuildLive(w));
    }

    [Fact]
    public void A_disabled_page_builds_no_units()
    {
        var opsOnly = Build(Kit.Settings(x => x.EnabledEndpoints = new List<string> { "daily-operations" }), Wed1307, floor: Floor, probe: Fetched(Kit.D("2026-12-16")));
        Assert.All(opsOnly, u => Assert.True(u.IsOps));

        var maintOnly = Build(Kit.Settings(x => x.EnabledEndpoints = new List<string> { "maintenance" }), Wed1307, floor: Floor, probe: Fetched(Kit.D("2026-12-16")));
        Assert.All(maintOnly, u => Assert.False(u.IsOps));
    }

    // ---- the hourly probe gate ----------------------------------------------------------------------------------

    [Fact]
    public void The_ledger_probe_is_sent_once_per_probe_hour()
    {
        var s = Kit.Settings();
        var p = Provider(s);
        var w = Kit.Windows(s, Wed1307);

        Assert.True(p.LedgerProbeDue(w, FakeLoadHistory.Of()));
        Assert.True(p.LedgerProbeDue(w, SoCalGasLoadHistorySnapshot.Unavailable));   // unknown history: probe (≈7 KB)
        Assert.False(p.LedgerProbeDue(w, FakeLoadHistory.Of(thisHour: new[] { "maint;day=20261216;slot=2026121613" })));
        Assert.False(p.LedgerProbeDue(w, FakeLoadHistory.Of(thisHour: new[] { "maint;win;from=20261216;lp=202612141221" })));
        Assert.True(p.LedgerProbeDue(w, FakeLoadHistory.Of(thisHour: new[] { "maint;win;from=20261215;lp=202612141221" })));
        Assert.False(p.LedgerProbeDue(Kit.Windows(s, new DateTime(2026, 12, 17, 0, 22, 0)), FakeLoadHistory.Of()));   // not a probe hour
        Assert.False(Provider(Kit.Settings(x => x.EnabledEndpoints = new List<string> { "daily-operations" })).LedgerProbeDue(w, FakeLoadHistory.Of()));
    }

    // ---- the post-run validator uses the provider's windows (skill check 5) ---------------------------------------

    [Fact]
    public void The_validator_command_takes_its_windows_from_the_provider_and_a_120_s_timeout()
    {
        var s = Kit.Settings();
        var validator = new SoCalGasLoadValidator(s, new ListLogger());
        using var cmd = validator.CreateCommand(new SqlConnection(), Kit.Windows(s, Wed1307));

        Assert.Equal("arm.usp_ValidateLoad", cmd.CommandText);
        Assert.Equal(120, cmd.CommandTimeout);
        Assert.Equal(Kit.D("2026-12-16"), cmd.Parameters["@Today"].Value);
        Assert.Equal(9, cmd.Parameters["@CheckDays"].Value);    // the correction pass's 9 pages
        Assert.Equal(90, cmd.Parameters["@WindowDays"].Value);
        Assert.Equal(24, cmd.Parameters["@StaleStageHours"].Value);

        using var low = new SoCalGasLoadValidator(Kit.Settings(x => x.ValidationCommandTimeoutSeconds = 30), new ListLogger())
            .CreateCommand(new SqlConnection(), Kit.Windows(s, Wed1307));
        Assert.Equal(120, low.CommandTimeout);   // never ADO.NET's 30 s
    }

    // ---- the shipped schedule (design §5.1; sql/Core/hotfixes/2026-12-16_AddSoCalGas.sql) ----------------------

    private static string ShippedCron
    {
        get
        {
            var sql = File.ReadAllText(Path.Combine(Kit.RepoRoot, "sql", "Core", "hotfixes", "2026-12-16_AddSoCalGas.sql"));
            var m = Regex.Match(sql, @"INSERT\s+INTO\s+@Cron\s*\(\s*CronExpression\s*\)\s*VALUES\s*\(\s*'([^']+)'\s*\)", RegexOptions.IgnoreCase);
            Assert.True(m.Success, "the hotfix seeds one cron line");
            return m.Groups[1].Value;
        }
    }

    [Fact]
    public void The_hotfix_ships_the_design_cron()
    {
        Assert.Equal("7,22,37,52 6-23 * * *", ShippedCron);
    }

    [Theory]
    [InlineData(2026)]
    [InlineData(2027)]
    public void Every_day_the_final_published_20_15_to_20_22_PT_is_read_live_within_15_minutes_for_its_own_page(int year)
    {
        var cron = CronExpression.Parse(ShippedCron);
        var s = Kit.Settings();

        for (var day = new DateTime(year, 1, 1); day.Year == year; day = day.AddDays(1))
        {
            foreach (var minute in new[] { 15, 18, 20, 22 })
            {
                var finalUtc = UsPacificTime.FromLocal(day.AddHours(20).AddMinutes(minute)).Instant!.Value.UtcDateTime;
                var slots = cron.GetOccurrences(finalUtc, finalUtc.AddMinutes(15), CentralTime.Zone, fromInclusive: true, toInclusive: true).ToList();
                Assert.True(slots.Count >= 1, $"{day:yyyy-MM-dd} 20:{minute} PT: no slot within 15 minutes");

                var slotCentral = TimeZoneInfo.ConvertTimeFromUtc(slots[0], CentralTime.Zone);
                var w = Kit.Windows(s, slotCentral, slotCentral);
                Assert.Equal(day, w.Today);                                               // the live unit reads page E = that day
                Assert.Equal(SoCalGasWorkUnitProvider.LiveKey(day, slotCentral), Provider(s).BuildLive(w)!.Key);
            }

            // :22 and :37 straddle the final, :52 confirms it, and the last slot is still the same Pacific day.
            var last = cron.GetOccurrences(Kit.Utc(day.AddHours(23)), Kit.Utc(day.AddDays(1)), CentralTime.Zone).Last();
            Assert.Equal(day, UsPacificTime.DateOf(last));
        }
    }

    [Fact]
    public void The_cron_makes_72_slots_a_day_on_DST_days_too_and_none_inside_the_11_UTC_host_stall()
    {
        var cron = CronExpression.Parse(ShippedCron);
        foreach (var day in new[] { "2026-03-08", "2026-11-01", "2026-12-16", "2026-07-01" }.Select(Kit.D))
        {
            var slots = cron.GetOccurrences(Kit.Utc(day), Kit.Utc(day.AddDays(1)), CentralTime.Zone).ToList();
            Assert.Equal(72, slots.Count);
            Assert.Equal(72, slots.Select(u => SoCalGasWorkUnitProvider.LiveKey(UsPacificTime.DateOf(u), TimeZoneInfo.ConvertTimeFromUtc(u, CentralTime.Zone))).Distinct().Count());
            Assert.DoesNotContain(slots, u => u.TimeOfDay >= TimeSpan.FromHours(11) && u.TimeOfDay <= new TimeSpan(11, 4, 30));
        }
    }
}
