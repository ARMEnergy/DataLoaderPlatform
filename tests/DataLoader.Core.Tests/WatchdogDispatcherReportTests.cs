using DataLoader.Core.Watchdog;
using Xunit;

namespace DataLoader.Core.Tests;

public class WatchdogDispatcherReportTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 27, 9, 30, 0, TimeSpan.FromHours(-6));

    private static WatchdogDispatcherResult Result(bool silent, params DispatchEvent[] failures) => new(
        silent ? new DispatcherSilence("Dispatcher: no dispatcher pass has completed for 40 min", At, At, At, null, 15, 15) : null,
        failures,
        Array.Empty<DispatchEvent>());

    private static DispatchEvent Failed(long id, DateTimeOffset? at = null) =>
        new(DispatchEventKind.RequestFailed, id, null, "NGX", "Scheduled", at ?? At, "task is disabled", false);

    private static string BodyOf(DispatchEvent e) =>
        new WatchdogReport().WithDispatcher(Result(false, e)).BuildMessage().Body;

    [Fact]
    public void EmptyReport_StillHasNothingToSay()
    {
        var r = new WatchdogReport().WithDispatcher(Result(false));
        Assert.False(r.ShouldNotify);
    }

    [Fact]
    public void Silence_Notifies_AndHeadsTheBodySection()
    {
        var r = new WatchdogReport { HostName = "H", GeneratedAtCentral = new DateTime(2026, 11, 27, 10, 0, 0) }
            .WithDispatcher(Result(true));

        Assert.True(r.ShouldNotify);
        var m = r.BuildMessage();
        Assert.Equal("WATCHDOG: dispatcher silent", m.Subject);
        Assert.Contains("DISPATCHER", m.Body);
        Assert.Contains("  Dispatcher: no dispatcher pass has completed for 40 min", m.Body);
    }

    [Fact]
    public void Failures_CountInTheSubject_AndListOldestFirst()
    {
        var r = new WatchdogReport().WithDispatcher(
            Result(false, Failed(6, At.AddMinutes(10)), Failed(5, At)));
        var m = r.BuildMessage();
        Assert.Equal("WATCHDOG: 2 dispatch failures", m.Subject);
        Assert.Contains("  NGX: Scheduled request 5 failed at 2026-11-27 09:30 Central: task is disabled", m.Body);
        Assert.True(m.Body.IndexOf("request 5 failed", StringComparison.Ordinal) <
                    m.Body.IndexOf("request 6 failed", StringComparison.Ordinal));
    }

    [Fact]
    public void DispatchLine_CollapsesNewlines()
    {
        var e = new DispatchEvent(DispatchEventKind.PassError, null, 7, null, null, At, "a\r\nb\nc", false);
        var line = WatchdogReport.DispatchLine(e);
        Assert.DoesNotContain("\n", line);
        Assert.DoesNotContain("\r", line);
        Assert.Contains("a b c", line);
        Assert.Single(BodyOf(e).Replace("\r\n", "\n").Split('\n'), l => l.Contains("recorded errors"));
        Assert.DoesNotContain("\n  b", BodyOf(e).Replace("\r\n", "\n"));
    }

    [Fact]
    public void DispatchLine_CutsALongDetail()
    {
        var e = new DispatchEvent(DispatchEventKind.RequestFailed, 1, null, "NGX", "Scheduled", At, new string('z', 3000), false);
        Assert.True(WatchdogReport.DispatchLine(e).Length < 1300);
    }

    [Fact]
    public void SlotMissed_NamesItsTime()
    {
        var e = new DispatchEvent(DispatchEventKind.SlotMissed, 9, null, "NGX", "Scheduled", At, null, false);
        Assert.Contains("was not run at 2026-11-27 09:30 Central", WatchdogReport.DispatchLine(e));
    }

    [Fact]
    public void IdenticalPassErrors_AreOneLine_SubjectCountsGroups()
    {
        DispatchEvent Pass(long id, int min, string detail) =>
            new(DispatchEventKind.PassError, null, id, null, null, At.AddMinutes(min), detail, false);
        var r = new WatchdogReport().WithDispatcher(Result(false,
            Pass(1, 0, "boom"), Pass(2, 10, "boom"), Pass(3, 20, "boom"), Pass(4, 30, "other")));
        var m = r.BuildMessage();
        Assert.Equal("WATCHDOG: 2 dispatch failures", m.Subject);
        var lines = m.Body.Replace("\r\n", "\n").Split('\n').Where(l => l.Contains("Dispatcher pass")).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Contains(lines, l => l.Contains("Dispatcher passes 1-3 (3 passes, 2026-11-27 09:30 Central to 2026-11-27 09:50 Central) recorded the same errors: boom"));
        Assert.Contains(lines, l => l.Contains("Dispatcher pass 4 at") && l.Contains("other"));
    }


    // The email lists whole groups that are NOT healed (newest pass healed = the group is healed), exactly the lines
    // that are persisted; an older unhealed pass of a healed group is not emailed.
    [Fact]
    public void HealedPassErrorGroup_IsNotEmailed_EvenWithAnOlderUnhealedPass()
    {
        DispatchEvent Pass(long id, int min, bool healed) =>
            new(DispatchEventKind.PassError, null, id, null, null, At.AddMinutes(min), "boom", healed);
        var result = new WatchdogDispatcherResult(null,
            new[] { Pass(1, 0, false) }, new[] { Pass(2, 10, true) });

        var r = new WatchdogReport().WithDispatcher(result);

        Assert.False(r.ShouldNotify);
        Assert.Empty(r.DispatchFailures);
    }

    [Fact]
    public void UnhealedPassErrorGroup_EmailsTheWholeGroup_IncludingItsHealedPasses()
    {
        DispatchEvent Pass(long id, int min, bool healed) =>
            new(DispatchEventKind.PassError, null, id, null, null, At.AddMinutes(min), "boom", healed);
        var result = new WatchdogDispatcherResult(null,
            new[] { Pass(2, 10, false) }, new[] { Pass(1, 0, true) });

        var m = new WatchdogReport().WithDispatcher(result).BuildMessage();

        Assert.Equal("WATCHDOG: 1 dispatch failure", m.Subject);
        Assert.Contains("Dispatcher passes 1-2 (2 passes,", m.Body);
    }
    [Fact]
    public void NonConsecutivePassErrors_ListTheIds()
    {
        DispatchEvent Pass(long id, int min) =>
            new(DispatchEventKind.PassError, null, id, null, null, At.AddMinutes(min), "boom", false);
        var m = new WatchdogReport().WithDispatcher(Result(false, Pass(10, 0), Pass(12, 10), Pass(50, 20))).BuildMessage();
        Assert.Contains("Dispatcher passes 10, 12, 50 (3 passes,", m.Body);
        Assert.DoesNotContain("passes 10-50", m.Body);
    }

    [Fact]
    public void OneFailure_IsSingular()
    {
        var m = new WatchdogReport().WithDispatcher(Result(false, Failed(5))).BuildMessage();
        Assert.Equal("WATCHDOG: 1 dispatch failure", m.Subject);
    }

    [Fact]
    public void WithPersistenceWarning_AndWithVolumeAnomalies_KeepTheDispatcherFields()
    {
        var r = new WatchdogReport().WithDispatcher(Result(true, Failed(5)))
            .WithPersistenceWarning("Findings were NOT persisted: x")
            .WithVolumeAnomalies(Array.Empty<VolumeAnomaly>());
        Assert.NotNull(r.DispatcherSilent);
        Assert.Single(r.DispatchFailures);
        Assert.Equal("Findings were NOT persisted: x", r.PersistenceWarning);
    }

    [Fact]
    public void WithDispatcher_KeepsEverythingElse()
    {
        var r = new WatchdogReport { Misconfigured = new[] { "X" } }
            .WithPersistenceWarning("w")
            .WithDispatcher(Result(false, Failed(5)));
        Assert.Equal(new[] { "X" }, r.Misconfigured);
        Assert.Equal("w", r.PersistenceWarning);
    }
}
