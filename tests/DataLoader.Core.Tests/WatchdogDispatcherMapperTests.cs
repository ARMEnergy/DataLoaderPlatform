using DataLoader.Core.Watchdog;
using Xunit;

namespace DataLoader.Core.Tests;

public class WatchdogDispatcherMapperTests
{
    [Fact]
    public void Signals_AreSpelledAsThe007Constraint_AndStayOutOfAll()
    {
        Assert.Equal("DISPATCHER_SILENT", WatchdogSignals.DispatcherSilent);
        Assert.Equal("DISPATCH_FAILED", WatchdogSignals.DispatchFailed);
        Assert.Equal(new[] { "DISPATCHER_SILENT", "DISPATCH_FAILED" }, WatchdogSignals.Dispatcher);
        Assert.DoesNotContain(WatchdogSignals.DispatcherSilent, WatchdogSignals.All);
        Assert.DoesNotContain(WatchdogSignals.DispatchFailed, WatchdogSignals.All);
    }

    [Fact]
    public void DegradedCodes_BlindTheRightSignals()
    {
        Assert.Equal(new[] { "DISPATCHER_SILENT", "DISPATCH_FAILED" },
            WatchdogDegradedCodes.SignalsBlindedBy(WatchdogDegradedCodes.DispatcherQuery));
        Assert.Equal(new[] { "DISPATCH_FAILED" },
            WatchdogDegradedCodes.SignalsBlindedBy(WatchdogDegradedCodes.DispatchResolution));
        var history = WatchdogDegradedCodes.SignalsBlindedBy(WatchdogDegradedCodes.HistoryQuery);
        Assert.Contains("DISPATCHER_SILENT", history);
        Assert.Contains("DISPATCH_FAILED", history);
    }

    [Theory]
    [InlineData(15, 15, 10, 2, 15, 15, 10, 2)]
    [InlineData(0, -5, 0, 0, 10, 10, 5, 1)]
    [InlineData(99999, 99999, 99999, 999, 1440, 1440, 240, 48)]
    public void DispatcherSettings_AreClamped_NeverSwitchedOff(
        int silent, int queued, int lost, int window, int eSilent, int eQueued, int eLost, int eWindow)
    {
        var s = new WatchdogDispatcherSettings
        {
            SilentAfterMinutes = silent, QueuedTooLongMinutes = queued,
            LaunchLostAfterMinutes = lost, ReportWindowHours = window
        };
        Assert.Equal(eSilent, s.EffectiveSilentAfterMinutes);
        Assert.Equal(eQueued, s.EffectiveQueuedTooLongMinutes);
        Assert.Equal(eLost, s.EffectiveLaunchLostAfterMinutes);
        Assert.Equal(eWindow, s.EffectiveReportWindowHours);
    }

    [Fact]
    public void WatchdogSettings_HasDispatcherDefaults()
    {
        var s = new WatchdogSettings().Dispatcher;
        Assert.Equal(15, s.SilentAfterMinutes);
        Assert.Equal(15, s.QueuedTooLongMinutes);
        Assert.Equal(10, s.LaunchLostAfterMinutes);
        Assert.Equal(2, s.ReportWindowHours);
    }
}
