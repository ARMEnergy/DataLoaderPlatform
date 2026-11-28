using DataLoader.Core.Abstractions;
using DataLoader.Core.Dispatcher;
using Xunit;

namespace DataLoader.Core.Tests;

public class ScheduledTimeTests
{
    // 2026-11-28 04:05 UTC = 2026-11-27 22:05 CST
    private static readonly DateTime Start = new(2026, 11, 28, 4, 5, 0, DateTimeKind.Utc);

    [Fact]
    public void VariableName_IsWhatTheLauncherSets() =>
        Assert.Equal("DLP_SCHEDULED_AT", ScheduledTime.VariableName);

    [Fact]
    public void NotSet_IsNull_NoWarning()
    {
        Assert.Null(ScheduledTime.Resolve(null, Start, 1, out var warning));
        Assert.Null(warning);
        Assert.Null(ScheduledTime.Resolve("  ", Start, 1, out warning));
        Assert.Null(warning);
    }

    [Fact]
    public void ValidLateSlot_IsReturned_WithItsOffset()
    {
        var at = ScheduledTime.Resolve("2026-11-27T21:30:00-06:00", Start, 1, out var warning);
        Assert.Null(warning);
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 21, 30, 0, TimeSpan.FromHours(-6)), at);
    }

    [Theory]
    [InlineData("2026-11-27 21:30")]
    [InlineData("27/11/2026 21:30:00 -06:00")]
    [InlineData("2026-11-27T21:30:00")]
    [InlineData("garbage")]
    public void Unparseable_IsIgnored_WithAWarning(string raw)
    {
        Assert.Null(ScheduledTime.Resolve(raw, Start, 1, out var warning));
        Assert.Contains("not a valid", warning);
    }

    [Fact]
    public void FutureSlot_IsIgnored()
    {
        Assert.Null(ScheduledTime.Resolve("2026-11-27T22:11:00-06:00", Start, 1, out var warning));
        Assert.Contains("after the run start", warning);
        Assert.NotNull(ScheduledTime.Resolve("2026-11-27T22:10:00-06:00", Start, 1, out _));
    }

    [Fact]
    public void AncientSlot_IsIgnored()
    {
        Assert.Null(ScheduledTime.Resolve("2026-11-20T22:04:00-06:00", Start, 1, out var warning));
        Assert.Contains("more than 7 days", warning);
    }

    [Fact]
    public void SeveralLoaders_IsIgnored()
    {
        Assert.Null(ScheduledTime.Resolve("2026-11-27T21:30:00-06:00", Start, 2, out var warning));
        Assert.Contains("2 loaders", warning);
    }

    [Fact]
    public void Context_ScheduleClock_PrefersTheSlot()
    {
        var ctx = new LoaderRunContext { RunId = Guid.NewGuid(), StartedAtUtc = Start, CancellationToken = default };
        Assert.Equal(Start, ctx.ScheduleClockUtc);

        var slot = new DateTimeOffset(2026, 11, 27, 21, 30, 0, TimeSpan.FromHours(-6));
        var scheduled = new LoaderRunContext { RunId = Guid.NewGuid(), StartedAtUtc = Start, CancellationToken = default, ScheduledAt = slot };
        Assert.Equal(new DateTime(2026, 11, 28, 3, 30, 0, DateTimeKind.Utc), scheduled.ScheduleClockUtc);
        Assert.Equal(DateTimeKind.Utc, scheduled.ScheduleClockUtc.Kind);
    }
}
