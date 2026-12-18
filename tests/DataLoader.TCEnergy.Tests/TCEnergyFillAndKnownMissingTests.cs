using Xunit;

namespace DataLoader.TCEnergy.Tests;

/// <summary>
/// Review fixes (2026-12-16):
/// <list type="bullet">
///   <item>The fill skips a settled key that already FAILED today (Central), so days that always fail cannot
///     occupy the whole <c>FillMaxUnitsPerRun</c> cap run after run; each is still tried once per day.</item>
///   <item><c>GdsrKnownMissingDays</c> is skipped in EVERY GDSR tier (fresh, hot, settled, fill), not only the fill.</item>
/// </list>
/// </summary>
public class TCEnergyFillAndKnownMissingTests
{
    private static readonly DateTime At1105 = new(2026, 12, 16, 11, 5, 0);   // Central; today 12-16

    private static IReadOnlyList<TCEnergyWorkUnit> Build(TCEnergySettings s, DateTime startCentral, TCEnergyLoadHistorySnapshot history) =>
        new TCEnergyWorkUnitProvider(s).Build(new TCEnergyWindows(s, Kit.Context(startCentral, startCentral)), Kit.RunId, null, history);

    private static HashSet<string> SettledKeys(DateTime from, int count) =>
        Enumerable.Range(0, count).Select(i => TCEnergyWorkUnitProvider.GdsrSettledKey(from.AddDays(i))).ToHashSet(StringComparer.Ordinal);

    // ---- the fill and days that always fail --------------------------------------------------------------

    [Fact]
    public void The_fill_skips_days_that_already_failed_today_and_advances_past_them()
    {
        // 150 of the oldest days fail every time (a vendor hole, a stamp AlbertaTime refuses): more than the cap.
        var failedToday = SettledKeys(Kit.D("2021-09-10"), 150);
        var history = new TCEnergyLoadHistorySnapshot(true, new HashSet<string>(StringComparer.Ordinal), failedToday);

        var fill = Build(Kit.Settings(), At1105, history).Where(u => u.Kind == TCEnergyUnitKind.GdsrFill).ToList();

        Assert.Equal(100, fill.Count);
        Assert.Equal(Kit.D("2021-09-10").AddDays(150), fill[0].GasDay);   // the first never-failed day, oldest first
        Assert.DoesNotContain(fill, u => failedToday.Contains(u.Key));
    }

    [Fact]
    public void A_day_that_failed_on_an_earlier_day_is_tried_again_today()
    {
        // Nothing failed TODAY: the always-failing days are retried once per Central day, so they keep alerting.
        var history = new TCEnergyLoadHistorySnapshot(true, new HashSet<string>(StringComparer.Ordinal));

        var fill = Build(Kit.Settings(), At1105, history).Where(u => u.Kind == TCEnergyUnitKind.GdsrFill).ToList();

        Assert.Equal(Kit.D("2021-09-10"), fill[0].GasDay);
        Assert.Equal(100, fill.Count);
    }

    [Fact]
    public void A_failed_today_key_never_suppresses_the_settled_or_hot_tiers()
    {
        // Only the fill backs off; the settled day (today − 10) and the hot pass still run and alert.
        var history = new TCEnergyLoadHistorySnapshot(true, new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal) { "gdsr;day=20261206", "gdsr;day=20261210" });

        var units = Build(Kit.Settings(), At1105, history);

        Assert.Contains(units, u => u.Key == "gdsr;day=20261206" && u.Kind == TCEnergyUnitKind.GdsrSettled);
        Assert.Contains(units, u => u.Key == "gdsr;day=20261210;run=20261216" && u.Kind == TCEnergyUnitKind.GdsrHot);
    }

    [Fact]
    public void A_snapshot_built_without_failures_reports_none()
    {
        var snapshot = new TCEnergyLoadHistorySnapshot(true, new HashSet<string> { "gdsr;day=20210910" });
        Assert.Empty(snapshot.FailedTodayKeys);
        Assert.False(snapshot.FailedEarlierToday("gdsr;day=20210910"));
        Assert.Empty(TCEnergyLoadHistorySnapshot.Unavailable.FailedTodayKeys);
    }

    [Theory]
    [InlineData("2026-12-16", 6)]   // CST: midnight Central = 06:00 UTC
    [InlineData("2026-07-15", 5)]   // CDT: midnight Central = 05:00 UTC
    public void TodayStartUtc_is_midnight_Central_in_UTC(string day, int utcHour)
    {
        var w = Kit.Windows(Kit.Settings(), Kit.D(day).AddHours(11).AddMinutes(5));
        Assert.Equal(Kit.D(day).AddHours(utcHour), w.TodayStartUtc);
    }

    [Fact]
    public void TodayStartUtc_follows_the_run_start_not_the_slot()
    {
        // Started 00:30 on 12-16 for the 23:50 slot of 12-15: "today" is the START's date (the platform rule).
        var w = Kit.Windows(Kit.Settings(), new DateTime(2026, 12, 16, 0, 30, 0), new DateTime(2026, 12, 15, 23, 50, 0));
        Assert.Equal(new DateTime(2026, 12, 16, 6, 0, 0), w.TodayStartUtc);
    }

    [Fact]
    public async Task The_pipeline_asks_the_history_for_failures_since_midnight_Central()
    {
        var rig = new Rig().ServeHealthy();
        rig.History.Snapshot = FakeLoadHistory.Completed(Kit.D("2021-09-10"), Kit.D("2026-12-05"));

        await rig.Pipeline().ExecuteAsync(Kit.Context(At1105, At1105));

        Assert.Equal(1, rig.History.Reads);
        Assert.Equal(new DateTime(2026, 12, 16, 6, 0, 0), rig.History.FailedSinceUtc);
    }

    [Fact]
    public void The_history_query_counts_only_closed_failures_of_settled_keys()
    {
        var q = SqlTCEnergyLoadHistory.Query;
        Assert.Contains("IsComplete = 0 AND CompletedAtUtc >= @FailedSinceUtc", q, StringComparison.Ordinal);   // an open row is not a failure
        Assert.Contains("WorkUnitKey LIKE 'gdsr;day=%'", q, StringComparison.Ordinal);
        Assert.Contains("WorkUnitKey NOT LIKE '%;run=%'", q, StringComparison.Ordinal);
        Assert.Contains("GROUP BY WorkUnitKey", q, StringComparison.Ordinal);
    }

    // ---- GdsrKnownMissingDays in every tier -----------------------------------------------------------------

    [Fact]
    public void Known_missing_days_are_skipped_in_the_fresh_hot_and_settled_tiers_too()
    {
        var s = Kit.Settings(x => x.GdsrKnownMissingDays = new List<DateTime>
        {
            Kit.D("2026-12-15"),   // fresh
            Kit.D("2026-12-10"),   // hot
            Kit.D("2026-12-06")    // settled
        });

        var gdsr = Build(s, At1105, TCEnergyLoadHistorySnapshot.Unavailable).Where(u => u.GasDay is not null).ToList();

        Assert.DoesNotContain(gdsr, u => s.GdsrKnownMissingDays.Contains(u.GasDay!.Value));
        Assert.DoesNotContain(gdsr, u => u.Kind is TCEnergyUnitKind.GdsrFresh or TCEnergyUnitKind.GdsrSettled);
        Assert.Equal(7, gdsr.Count(u => u.Kind == TCEnergyUnitKind.GdsrHot));   // 8 hot days minus 12-10
    }

    [Fact]
    public void Known_missing_days_change_nothing_else()
    {
        var plain = Build(Kit.Settings(), At1105, TCEnergyLoadHistorySnapshot.Unavailable).Select(u => u.Key).ToList();
        var listedElsewhere = Build(Kit.Settings(x => x.GdsrKnownMissingDays = new List<DateTime> { Kit.D("2023-06-01") }),
            At1105, TCEnergyLoadHistorySnapshot.Unavailable).Select(u => u.Key).ToList();

        Assert.Equal(plain, listedElsewhere);
    }
}
