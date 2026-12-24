using DataLoader.Misc.Vaisala;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>Design §6: window, ordering, zones and resume keys (resume-key-and-status-matrix-check).</summary>
public sealed class WorkUnitTests
{
    /// <summary>2026-12-23 12:07 Central.</summary>
    private static readonly DateTime Started = VaisalaHarness.Started;

    private static Vaisala3TierSettings Settings(Action<Vaisala3TierSettings>? configure = null)
    {
        var s = new Vaisala3TierSettings { ApiUser = Samples.User, ApiKey = Samples.Key, ConnectionString = "x" };
        configure?.Invoke(s);
        return s;
    }

    private static readonly VaisalaProject[] OneProject = { Samples.Aktina() };

    [Fact]
    public void Defaults_are_DaysBack_10_SettledAfterDays_10_and_backfill_from_2025_01_01()
    {
        foreach (VaisalaSettingsBase s in new VaisalaSettingsBase[] { new Vaisala3TierSettings(), new VaisalaXweatherSettings() })
        {
            Assert.Equal(10, s.DaysBack);
            Assert.Equal(10, s.SettledAfterDays);
            Assert.Equal(Samples.D(2025, 1, 1), s.StartDate);
            Assert.Empty(s.Projects);
        }
    }

    [Fact]
    public void The_window_runs_from_StartDate_to_today_inclusive_newest_first()
    {
        var units = VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId, Settings(), OneProject, Started);

        var today = VaisalaHarness.Today;
        Assert.Equal(today.DayNumber - Samples.D(2025, 1, 1).DayNumber + 1, units.Count);
        Assert.Equal(today, units[0].Day);
        Assert.Equal(Samples.D(2025, 1, 1), units[^1].Day);
        Assert.Equal(units.Select(u => u.Day).OrderByDescending(d => d), units.Select(u => u.Day));
    }

    [Fact]
    public void DaysBack_widens_a_recent_StartDate()
    {
        var units = VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId, Settings(s => s.StartDate = VaisalaHarness.Today), OneProject, Started);
        Assert.Equal(11, units.Count);   // today + 10 days back
        Assert.Equal(VaisalaHarness.Today.AddDays(-10), units[^1].Day);
    }

    [Fact]
    public void Every_project_gets_each_day_freshest_day_first()
    {
        var projects = new[] { Samples.LockettProject(), Samples.LockettProject() with { Name = "Logans Gap Wind", Id = Samples.Logans, Key = Samples.Logans.ToString("D"), PathValue = Samples.Logans.ToString("D") } };
        var units = VaisalaWorkUnitProvider.Build(VaisalaApis.XweatherId, new VaisalaXweatherSettings { StartDate = VaisalaHarness.Today }, projects, Started);
        Assert.Equal(22, units.Count);
        Assert.Equal(new[] { "Lockett Wind", "Logans Gap Wind" }, units.Take(2).Select(u => u.Project.Name));
        Assert.All(units.Take(2), u => Assert.Equal(VaisalaHarness.Today, u.Day));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(10, 10)]
    [InlineData(3, 7)]
    [InlineData(15, 2)]
    public void No_settled_key_can_be_produced_for_a_day_younger_than_or_equal_to_SettledAfterDays(int daysBack, int settledAfterDays)
    {
        var units = VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId,
            Settings(s => { s.StartDate = VaisalaHarness.Today.AddDays(-40); s.DaysBack = daysBack; s.SettledAfterDays = settledAfterDays; }),
            OneProject, Started);

        foreach (var u in units)
        {
            if (u.Age <= settledAfterDays)
            {
                Assert.NotEqual(VaisalaZone.Settled, u.Zone);
                Assert.Contains("|run=", u.Key);
            }
            else
            {
                Assert.Equal(VaisalaZone.Settled, u.Zone);
                Assert.DoesNotContain("|run=", u.Key);
            }
        }
    }

    [Fact]
    public void Keys_follow_the_design_per_zone_and_use_the_slot_clock()
    {
        // Slot 11:50 Central; the run itself started at 12:07 Central.
        var slot = new DateTime(2026, 12, 23, 17, 50, 0, DateTimeKind.Utc);
        var units = VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId, Settings(s => s.StartDate = VaisalaHarness.Today.AddDays(-12)), OneProject, Started, slot);
        var byDay = units.ToDictionary(u => u.Day);

        Assert.Equal("Vaisala3Tier|Aktina Solar|2026-12-23|run=2026-12-23T11-06:00", byDay[Samples.D(2026, 12, 23)].Key);   // today: hourly
        Assert.Equal(VaisalaZone.Today, byDay[Samples.D(2026, 12, 23)].Zone);
        Assert.Equal("Vaisala3Tier|Aktina Solar|2026-12-22|run=2026-12-23", byDay[Samples.D(2026, 12, 22)].Key);      // hot: daily
        Assert.Equal("Vaisala3Tier|Aktina Solar|2026-12-13|run=2026-12-23", byDay[Samples.D(2026, 12, 13)].Key);      // age 10: still hot
        Assert.Equal("Vaisala3Tier|Aktina Solar|2026-12-12", byDay[Samples.D(2026, 12, 12)].Key);                     // age 11: settled
        Assert.Equal(VaisalaZone.Settled, byDay[Samples.D(2026, 12, 12)].Zone);
    }

    [Fact]
    public void Today_and_the_window_come_from_the_start_while_the_tokens_come_from_the_slot()
    {
        // Slot 23:50 CST on 12-22, started 00:05 CST on 12-23 (a late dispatcher launch).
        var slot = new DateTime(2026, 12, 23, 5, 50, 0, DateTimeKind.Utc);
        var started = new DateTime(2026, 12, 23, 6, 5, 0, DateTimeKind.Utc);
        var units = VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId, Settings(s => s.StartDate = VaisalaHarness.Today), OneProject, started, slot);

        Assert.Equal(Samples.D(2026, 12, 23), units[0].Day);
        Assert.Equal("Vaisala3Tier|Aktina Solar|2026-12-23|run=2026-12-22T23-06:00", units[0].Key);
        Assert.Equal("Vaisala3Tier|Aktina Solar|2026-12-22|run=2026-12-22", units[1].Key);
    }

    [Fact]
    public void Two_runs_in_one_hour_share_todays_key_and_runs_in_different_hours_do_not()
    {
        var s = Settings(x => x.StartDate = VaisalaHarness.Today);
        string Today(int hourUtc, int minute) =>
            VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId, s, OneProject, new DateTime(2026, 12, 23, hourUtc, minute, 0, DateTimeKind.Utc))[0].Key;
        string Hot(int hourUtc) =>
            VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId, s, OneProject, new DateTime(2026, 12, 23, hourUtc, 0, 0, DateTimeKind.Utc))[1].Key;

        Assert.Equal(Today(17, 50), Today(17, 55));
        Assert.NotEqual(Today(17, 50), Today(18, 50));
        Assert.Equal(Hot(17), Hot(20));   // the correction pass happens once per Central day
    }

    [Fact]
    public void The_repeated_fall_back_hour_gets_its_own_today_key()
    {
        // 2026-11-01: 06:50Z is 01:50 CDT, 07:50Z is 01:50 CST (the same wall-clock hour, twice).
        var s = Settings(x => x.StartDate = Samples.D(2026, 11, 1));
        VaisalaWorkUnit At(int hourUtc, int minute)
        {
            var clock = new DateTime(2026, 11, 1, hourUtc, minute, 0, DateTimeKind.Utc);
            return VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId, s, OneProject, clock).Single(u => u.Zone == VaisalaZone.Today);
        }

        Assert.Equal("Vaisala3Tier|Aktina Solar|2026-11-01|run=2026-11-01T01-05:00", At(6, 50).Key);
        Assert.Equal("Vaisala3Tier|Aktina Solar|2026-11-01|run=2026-11-01T01-06:00", At(7, 50).Key);
        Assert.NotEqual(At(6, 50).Key, At(7, 50).Key);
        Assert.Equal(At(6, 50).Key, At(6, 55).Key);

        // Daily token and settled key are unchanged by the offset.
        var hot = VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId, s, OneProject, new DateTime(2026, 11, 1, 7, 50, 0, DateTimeKind.Utc))
            .Single(u => u.Day == Samples.D(2026, 10, 31));
        Assert.Equal("Vaisala3Tier|Aktina Solar|2026-10-31|run=2026-11-01", hot.Key);
        var settled = VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId, Settings(x => x.StartDate = Samples.D(2026, 10, 1)), OneProject,
            new DateTime(2026, 11, 1, 7, 50, 0, DateTimeKind.Utc)).Single(u => u.Day == Samples.D(2026, 10, 1));
        Assert.Equal("Vaisala3Tier|Aktina Solar|2026-10-01", settled.Key);
    }

    [Fact]
    public void Xweather_keys_carry_the_lower_case_uuid_and_never_a_credential()
    {
        var units = VaisalaWorkUnitProvider.Build(VaisalaApis.XweatherId,
            new VaisalaXweatherSettings { ApiToken = Samples.Token, StartDate = VaisalaHarness.Today.AddDays(-20) },
            new[] { Samples.LockettProject() }, Started);

        Assert.All(units, u =>
        {
            Assert.StartsWith("VaisalaXweather|e05fd2b8-5345-4f53-8a88-eeafd56770a8|", u.Key);
            Assert.DoesNotContain("http", u.Key, StringComparison.OrdinalIgnoreCase);
        });
        Secrets.AssertAbsent(units.SelectMany(u => new[] { u.Key, u.DisplayName }), Samples.Token);
    }

    [Fact]
    public void Each_unit_window_is_its_Central_day()
    {
        var units = VaisalaWorkUnitProvider.Build(VaisalaApis.ThreeTierId, Settings(s => s.StartDate = Samples.D(2025, 11, 1)), OneProject, Started);
        var fallBack = units.Single(u => u.Day == Samples.D(2025, 11, 2));
        Assert.Equal("2025-11-02T00:00:00-05:00", Samples.V(fallBack.WindowStart));
        Assert.Equal("2025-11-03T00:00:00-06:00", Samples.V(fallBack.WindowEnd));
    }

    [Fact]
    public async Task DateFrom_and_DateTo_are_ignored_and_logged_once()
    {
        var server = Samples.ThreeTierServer();
        using var h = VaisalaHarness.ThreeTier(server);
        var result = await h.RunAsync(dateFrom: Started.AddDays(-1));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(3, result.WorkUnitsTotal);   // today + DaysBack 2, not the one day DateFrom/DateTo would give
        Assert.Single(h.Logs.OfLevel(LogLevel.Information), e => e.Message.Contains("DateFrom/DateTo are ignored"));
    }
}
