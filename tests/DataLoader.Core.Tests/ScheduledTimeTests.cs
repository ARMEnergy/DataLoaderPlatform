using DataLoader.Core.Abstractions;
using DataLoader.Core.Dispatcher;
using System.Runtime.Versioning;
using Xunit;

namespace DataLoader.Core.Tests;

// The DST round-trip tests build the variable with the (Windows-only) LoaderProcessLauncher.
[SupportedOSPlatform("windows")]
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
        Assert.Null(ScheduledTime.Resolve(null, null, Start, 1, out var warning));
        Assert.Null(warning);
        Assert.Null(ScheduledTime.Resolve("  ", null, Start, 1, out warning));
        Assert.Null(warning);
    }

    [Fact]
    public void ValidLateSlot_IsReturned_WithItsOffset()
    {
        var at = ScheduledTime.Resolve("2026-11-27T21:30:00-06:00", "1", Start, 1, out var warning);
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
        Assert.Null(ScheduledTime.Resolve(raw, "1", Start, 1, out var warning));
        Assert.Contains("not a valid", warning);
    }

    [Fact]
    public void FutureSlot_IsIgnored()
    {
        Assert.Null(ScheduledTime.Resolve("2026-11-27T22:11:00-06:00", "1", Start, 1, out var warning));
        Assert.Contains("after the run start", warning);
        Assert.NotNull(ScheduledTime.Resolve("2026-11-27T22:10:00-06:00", "1", Start, 1, out _));
    }

    [Fact]
    public void SlotAge_26HourBound()
    {
        // Start = 2026-11-27 22:05 CST
        Assert.NotNull(ScheduledTime.Resolve("2026-11-26T21:05:00-06:00", "1", Start, 1, out var w1)); // 25h old
        Assert.Null(w1);
        Assert.Null(ScheduledTime.Resolve("2026-11-26T19:05:00-06:00", "1", Start, 1, out var w2));   // 27h old
        Assert.Contains("more than 26 hours", w2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-3")]
    public void SlotWithoutValidRequestId_IsIgnored(string? requestId)
    {
        Assert.Null(ScheduledTime.Resolve("2026-11-27T21:30:00-06:00", requestId, Start, 1, out var warning));
        Assert.Contains("is set without DLP_REQUEST_ID", warning);
        Assert.Contains("ignored", warning);
    }

    [Fact]
    public void SlotWithRequestId_IsUsed()
    {
        Assert.NotNull(ScheduledTime.Resolve("2026-11-27T21:30:00-06:00", "12345", Start, 1, out var warning));
        Assert.Null(warning);
    }

    [Fact]
    public void RequestIdVariableName_IsWhatTheLauncherSets() => Assert.Equal("DLP_REQUEST_ID", ScheduledTime.RequestIdVariableName);

    [Fact]
    public void SeveralLoaders_IsIgnored()
    {
        Assert.Null(ScheduledTime.Resolve("2026-11-27T21:30:00-06:00", "1", Start, 2, out var warning));
        Assert.Contains("2 loaders", warning);
    }

    [Fact]
    public void LauncherValue_SummerSlot_RoundTripsToTheSameInstant()
    {
        var slotUtc = new DateTimeOffset(2026, 7, 16, 2, 30, 0, TimeSpan.Zero); // 21:30 CDT
        var env = LoaderProcessLauncher.BuildEnvironment(new Dictionary<string, string>(), 1, slotUtc);
        var raw = env[LoaderProcessLauncher.ScheduledAtVariable];
        Assert.EndsWith("-05:00", raw);
        Assert.Equal("2026-07-15T21:30:00-05:00", raw);

        var at = ScheduledTime.Resolve(raw, "1", new DateTime(2026, 7, 16, 2, 40, 0, DateTimeKind.Utc), 1, out var warning);
        Assert.Null(warning);
        Assert.Equal(slotUtc.UtcDateTime, at!.Value.UtcDateTime);
    }

    [Fact]
    public void LauncherValue_FallBackDay_TwoOneThirtiesAreAnHourApart()
    {
        var first = new DateTimeOffset(2026, 11, 1, 6, 30, 0, TimeSpan.Zero);  // 01:30 CDT -05:00
        var second = new DateTimeOffset(2026, 11, 1, 7, 30, 0, TimeSpan.Zero); // 01:30 CST -06:00
        var start = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);

        var r1 = LoaderProcessLauncher.BuildEnvironment(new Dictionary<string, string>(), 1, first)[LoaderProcessLauncher.ScheduledAtVariable];
        var r2 = LoaderProcessLauncher.BuildEnvironment(new Dictionary<string, string>(), 1, second)[LoaderProcessLauncher.ScheduledAtVariable];
        Assert.Equal("2026-11-01T01:30:00-05:00", r1);
        Assert.Equal("2026-11-01T01:30:00-06:00", r2);

        var a = ScheduledTime.Resolve(r1, "1", start, 1, out _)!.Value;
        var b = ScheduledTime.Resolve(r2, "1", start, 1, out _)!.Value;
        Assert.Equal(TimeSpan.FromHours(1), b.UtcDateTime - a.UtcDateTime);
    }

    [Fact]
    public void Warning_ShowsTheRawValueTruncatedAndWithoutControlCharacters()
    {
        var raw = "bad\r\nvalue" + new string('x', 200);
        Assert.Null(ScheduledTime.Resolve(raw, "1", Start, 1, out var warning));
        Assert.DoesNotContain("\r", warning);
        Assert.DoesNotContain("\n", warning);
        Assert.Contains("bad??value", warning);
        Assert.DoesNotContain(new string('x', 56), warning); // 64 chars shown, 10 used by "bad??value"

    }

    [Fact]
    public void Warning_ReplacesUnicodeLineAndParagraphSeparators()
    {
        // LINE SEPARATOR (U+2028) and PARAGRAPH SEPARATOR (U+2029): not char.IsControl.
        var ls = char.ConvertFromUtf32(0x2028);
        var ps = char.ConvertFromUtf32(0x2029);
        var raw = "a" + ls + "b" + ps + "c";
        Assert.Null(ScheduledTime.Resolve(raw, "1", Start, 1, out var warning));
        Assert.DoesNotContain(ls, warning);
        Assert.DoesNotContain(ps, warning);
        Assert.Contains("a?b?c", warning);
    }

    [Fact]
    public void TwoLoaderWarning_ShowsTheValidValueItWasGiven()
    {
        // A VALID slot, so the run reaches the "loaders" branch rather than the format check.
        const string valid = "2026-11-27T21:30:00-06:00";
        Assert.Null(ScheduledTime.Resolve(valid, "1", Start, 2, out var warning));
        Assert.Contains("2 loaders", warning);
        Assert.Contains(valid, warning);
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
