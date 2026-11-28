using DataLoader.Core.Watchdog;
using Xunit;

namespace DataLoader.Core.Tests;

public class WatchdogDispatcherEvaluatorTests
{
    private static readonly TimeSpan Cst = TimeSpan.FromHours(-6);
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, Cst);
    private static readonly WatchdogDispatcherSettings Settings = new();

    private static DispatcherSnapshot Snap(
        DateTimeOffset? lastCompleted, DateTimeOffset? lastStarted = null,
        OldestQueuedRequest? queued = null, params DispatchEvent[] events) =>
        new(true, Now, lastCompleted, lastStarted ?? lastCompleted, queued, events);

    private static DispatchEvent Ev(DispatchEventKind kind, long? requestId, bool healed, int minutesAgo = 30) =>
        new(kind, requestId, requestId is null ? 7 : null, requestId is null ? null : "NGX",
            requestId is null ? null : "Scheduled", Now.AddMinutes(-minutesAgo), "detail", healed);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EventWithNeitherOrBothIds_Throws(bool both)
    {
        var bad = new DispatchEvent(DispatchEventKind.Killed, both ? 1 : null, both ? 2 : null, "NGX", "Scheduled", Now, null, false);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            WatchdogDispatcherEvaluator.Evaluate(Snap(Now.AddMinutes(-1), events: bad), Settings));
        Assert.Contains("Killed", ex.Message);
    }

    [Fact]
    public void RecentPass_EmptyQueue_NoEvents_IsQuiet()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(Now.AddMinutes(-4)), Settings);
        Assert.Null(r.Silent);
        Assert.Empty(r.Failures);
        Assert.Empty(r.Healed);
    }

    [Fact]
    public void ExactlyAtTheThreshold_IsNotSilent()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(Now.AddMinutes(-15)), Settings);
        Assert.Null(r.Silent);
    }

    [Fact]
    public void LastCompletedPassTooOld_IsSilent_AndSaysWhen()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(Now.AddMinutes(-16)), Settings);
        Assert.NotNull(r.Silent);
        Assert.Contains("no dispatcher pass has completed for 16 min", r.Silent!.Line);
        Assert.Contains("2026-11-27 09:44 Central", r.Silent.Line);
        Assert.StartsWith("Dispatcher: ", r.Silent.Line);
    }

    [Fact]
    public void NoPassEverCompleted_IsSilent()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(null, Now.AddMinutes(-20)), Settings);
        Assert.Contains("no dispatcher pass has ever completed (last pass started 2026-11-27 09:40 Central)", r.Silent!.Line);
    }

    [Fact]
    public void FirstPassStillRunning_IsNotSilent()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(null, Now.AddMinutes(-2)), Settings);
        Assert.Null(r.Silent);
    }

    [Fact]
    public void OldQueuedRequest_IsSilent_EvenWithRecentPasses()
    {
        var queued = new OldestQueuedRequest(41, "Platts", "OnDemand", Now.AddMinutes(-20), 3);
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(Now.AddMinutes(-3), queued: queued), Settings);
        Assert.Contains("request 41 (Platts, OnDemand) has been queued for 20 min; 3 request(s) queued", r.Silent!.Line);
        Assert.DoesNotContain("has completed", r.Silent.Line);
    }

    [Fact]
    public void BothReasons_AreJoined()
    {
        var queued = new OldestQueuedRequest(41, "Platts", "OnDemand", Now.AddMinutes(-20), 1);
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(Now.AddMinutes(-30), queued: queued), Settings);
        Assert.Contains("; request 41", r.Silent!.Line);
    }

    [Fact]
    public void Events_AreSplitByHealed_OldestFirst()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(Now.AddMinutes(-3), events: new[]
        {
            Ev(DispatchEventKind.RequestFailed, 12, healed: false, minutesAgo: 10),
            Ev(DispatchEventKind.Killed, 11, healed: false, minutesAgo: 50),
            Ev(DispatchEventKind.PassError, null, healed: true)
        }), Settings);

        Assert.Equal(new long?[] { 11, 12 }, r.Failures.Select(f => f.RequestId));
        Assert.Single(r.Healed);
        Assert.Equal(7, r.Healed[0].PassId);
    }

    [Fact]
    public void NoPasses_ReportsNothing()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(DispatcherSnapshot.NoPasses(Now), Settings);
        Assert.Null(r.Silent);
        Assert.Empty(r.Failures);
        Assert.Empty(r.Healed);
    }

    [Fact]
    public void LastCompleted_GivenInUtc_IsLabelledWithTheCentralWallClock()
    {
        var utc = Now.AddMinutes(-20).ToOffset(TimeSpan.Zero);
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(utc), Settings);
        Assert.Contains("09:40 Central", r.Silent!.Line);
        Assert.Contains("for 20 min", r.Silent.Line);
    }

    [Fact]
    public void LastCompleted_FifteenMinutesThirtySecondsAgo_IsNotSilent()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(Now.AddMinutes(-15).AddSeconds(-30)), Settings);
        Assert.Null(r.Silent);
    }

    [Fact]
    public void QueuedRequest_ExactlyAtTheThreshold_IsNotSilent()
    {
        var queued = new OldestQueuedRequest(41, "Platts", "OnDemand", Now.AddMinutes(-15), 1);
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(Now.AddMinutes(-3), queued: queued), Settings);
        Assert.Null(r.Silent);
    }

    [Fact]
    public void NoCompletedPassAndNoStartedPass_SaysSoWithoutALastStarted()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(
            new DispatcherSnapshot(true, Now, null, null, null, Array.Empty<DispatchEvent>()), Settings);
        Assert.Contains("no dispatcher pass has ever completed", r.Silent!.Line);
        Assert.DoesNotContain("(last pass started", r.Silent.Line);
    }

    [Fact]
    public void ClampedThreshold_IsWhatTheSilenceRecords()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(
            Snap(Now.AddMinutes(-11)), new WatchdogDispatcherSettings { SilentAfterMinutes = 1 });
        Assert.Equal(10, r.Silent!.SilentAfterMinutes);
    }
}
