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

    private static DispatchEvent Failed(long id) =>
        new(DispatchEventKind.RequestFailed, id, null, "NGX", "Scheduled", At, "task is disabled", false);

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
        var r = new WatchdogReport().WithDispatcher(Result(false, Failed(5), Failed(6)));
        var m = r.BuildMessage();
        Assert.Equal("WATCHDOG: 2 dispatch failures", m.Subject);
        Assert.Contains("  NGX: Scheduled request 5 failed at 2026-11-27 09:30 Central: task is disabled", m.Body);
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
