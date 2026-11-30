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

    private static readonly DateTimeOffset At = new(2026, 11, 27, 9, 30, 0, TimeSpan.FromHours(-6));

    private static DispatchEvent RequestEvent(long id, bool healed = false,
        DispatchEventKind kind = DispatchEventKind.RequestFailed, string loader = "ngx") =>
        new(kind, id, null, loader, "Scheduled", At, "task \\DLP\\NGX is disabled", healed);

    private static DispatchEvent PassEvent(long id, bool healed = false) =>
        new(DispatchEventKind.PassError, null, id, null, null, At, "Vulcan: could not record slot", healed);

    private static WatchdogSettings SettingsWithNgx() => new()
    {
        Loaders = new(StringComparer.OrdinalIgnoreCase) { ["NGX"] = new WatchdogLoaderSettings { MaxGapHours = 2 } }
    };

    [Fact]
    public void Keys_PerRequest_AndPerPass_RoundTrip()
    {
        Assert.Equal("DISPATCH_FAILED|42", WatchdogFindingMapper.DispatchFailedKey(RequestEvent(42)));
        Assert.Equal("DISPATCH_FAILED|pass:7", WatchdogFindingMapper.DispatchFailedKey(PassEvent(7)));
        var request = WatchdogFindingMapper.ParseDispatchFailedKey("DISPATCH_FAILED|42");
        Assert.Equal(DispatchFailedKeyKind.Request, request!.Kind);
        Assert.Equal(42, request.RequestId);
        Assert.Null(request.PassId);
        var pass = WatchdogFindingMapper.ParseDispatchFailedKey("dispatch_failed|PASS:7");
        Assert.Equal(DispatchFailedKeyKind.Pass, pass!.Kind);
        Assert.Null(pass.RequestId);
        Assert.Equal(7, pass.PassId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("FAILED|42")]
    [InlineData("DISPATCH_FAILED|")]
    [InlineData("DISPATCH_FAILED|x")]
    [InlineData("DISPATCH_FAILED|-1")]
    [InlineData("DISPATCH_FAILED|0")]
    [InlineData("DISPATCH_FAILED|pass:")]
    [InlineData("DISPATCH_FAILED| 42")]
    [InlineData("DISPATCH_FAILED|+42")]
    [InlineData("DISPATCH_FAILED|9223372036854775808")]
    [InlineData("DISPATCH_FAILED|pass:0")]
    [InlineData("DISPATCH_FAILED|pass:-1")]
    [InlineData("DISPATCH_FAILED|pass: 7")]
    public void UnparseableKeys_AreNull(string? key) =>
        Assert.Null(WatchdogFindingMapper.ParseDispatchFailedKey(key));

    [Fact]
    public void RequestFailedDetail_IsRedacted_InEmailLineAndPersistedRow()
    {
        var e = new DispatchEvent(DispatchEventKind.RequestFailed, 42, null, "NGX", "Scheduled",
            new DateTimeOffset(2026, 11, 27, 9, 30, 0, TimeSpan.FromHours(-6)), "call failed: api_key=SECRET123 end", false);
        var row = WatchdogFindingMapper.DispatchFailedRow(e, new WatchdogSettings());
        Assert.DoesNotContain("SECRET123", WatchdogReport.DispatchLine(e));
        Assert.DoesNotContain("SECRET123", row.DetailJson);
        Assert.DoesNotContain("SECRET123", row.Summary);
    }

    [Fact]
    public void FailureRow_IsWarning_Canonical_NoRunId_NotSuppressed()
    {
        var row = WatchdogFindingMapper.DispatchFailedRow(RequestEvent(42), SettingsWithNgx());
        Assert.Equal("DISPATCH_FAILED|42", row.FindingKey);
        Assert.Equal("DISPATCH_FAILED", row.Signal);
        Assert.Equal("NGX", row.LoaderName);
        Assert.Null(row.RunId);
        Assert.Equal("Warning", row.Severity);
        Assert.False(row.IsSuppressed);
        Assert.Contains("NGX: Scheduled request 42 failed at 2026-11-27 09:30 Central", row.Summary);
        Assert.Contains("\"kind\":\"RequestFailed\"", row.DetailJson);
        Assert.Contains("\"requestId\":42", row.DetailJson);
        Assert.Contains("\"atCentral\":\"2026-11-27T09:30:00-06:00\"", row.DetailJson);
    }

    [Fact]
    public void HealedRow_IsInfo_AndSuppressed()
    {
        var row = WatchdogFindingMapper.DispatchFailedRow(RequestEvent(42, healed: true), SettingsWithNgx());
        Assert.Equal("Info", row.Severity);
        Assert.True(row.IsSuppressed);
    }

    [Fact]
    public void PassRow_HasNoLoader()
    {
        var row = WatchdogFindingMapper.DispatchFailedRow(PassEvent(7), new WatchdogSettings());
        Assert.Equal("DISPATCH_FAILED|pass:7", row.FindingKey);
        Assert.Null(row.LoaderName);
        Assert.Contains("Dispatcher pass 7 at 2026-11-27 09:30 Central recorded errors", row.Summary);
    }

    [Fact]
    public void SilentRow_IsOneFinding_Warning()
    {
        var silence = new DispatcherSilence("Dispatcher: no dispatcher pass has ever completed", At, null, At, null, 15, 15);
        var row = WatchdogFindingMapper.DispatcherSilentRow(silence);
        Assert.Equal("DISPATCHER_SILENT", row.FindingKey);
        Assert.Equal("DISPATCHER_SILENT", row.Signal);
        Assert.Null(row.LoaderName);
        Assert.Equal("Warning", row.Severity);
        Assert.Contains("\"lastPassStartedAtCentral\":\"2026-11-27T09:30:00-06:00\"", row.DetailJson);
        Assert.Contains("\"queuedCount\":0", row.DetailJson);
    }

    [Fact]
    public void BuildFindings_WithoutDispatcher_IsUnchanged()
    {
        var report = new WatchdogReport();
        var without = WatchdogFindingMapper.BuildFindings(report, Array.Empty<RecentFailure>(), Array.Empty<DegradedCheck>(), new WatchdogSettings());
        Assert.Empty(without);
    }

    [Fact]
    public void BuildFindings_AddsSilent_Failures_AndHealed()
    {
        var result = new WatchdogDispatcherResult(
            new DispatcherSilence("Dispatcher: x", At, null, null, null, 15, 15),
            new[] { RequestEvent(42) },
            new[] { PassEvent(7, healed: true) });

        var rows = WatchdogFindingMapper.BuildFindings(
            new WatchdogReport(), Array.Empty<RecentFailure>(), Array.Empty<DegradedCheck>(), new WatchdogSettings(),
            volumeAnomalies: null, dispatcher: result);

        // A PassError is persisted per distinct error text, not per pass.
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "DISPATCHER_SILENT", "DISPATCH_FAILED|42" }, rows.Take(2).Select(r => r.FindingKey));
        Assert.StartsWith("DISPATCH_FAILED|passerror:", rows[2].FindingKey);
        Assert.True(rows[2].IsSuppressed);
    }

    [Fact]
    public void ComputeSignals_WithoutDispatcher_IsTheTwoArgumentResult()
    {
        var two = WatchdogFindingMapper.ComputeSignals(Array.Empty<string>(), includeDataVolume: false);
        var three = WatchdogFindingMapper.ComputeSignals(Array.Empty<string>(), includeDataVolume: false, includeDispatcher: false);
        Assert.Equal(two.Checked, three.Checked);
        Assert.Equal(two.Degraded, three.Degraded);
    }

    [Fact]
    public void ComputeSignals_OneArgument_IgnoresDispatcherQuery()
    {
        var (chk, deg) = WatchdogFindingMapper.ComputeSignals(new[] { WatchdogDegradedCodes.DispatcherQuery });
        Assert.Equal(WatchdogSignals.All, chk);
        Assert.Empty(deg);
    }

    [Fact]
    public void ComputeSignals_WithDispatcher_ChecksBoth_OrDegradesThemOnAQueryFailure()
    {
        var ok = WatchdogFindingMapper.ComputeSignals(Array.Empty<string>(), false, includeDispatcher: true);
        Assert.Contains("DISPATCHER_SILENT", ok.Checked);
        Assert.Contains("DISPATCH_FAILED", ok.Checked);

        var bad = WatchdogFindingMapper.ComputeSignals(new[] { WatchdogDegradedCodes.DispatcherQuery }, false, true);
        Assert.Equal(new[] { "DISPATCHER_SILENT", "DISPATCH_FAILED" }, bad.Degraded);
        Assert.DoesNotContain("DISPATCH_FAILED", bad.Checked);
        Assert.Contains("DEGRADED", bad.Checked);

        var noLoaders = WatchdogFindingMapper.ComputeSignals(new[] { WatchdogDegradedCodes.NoLoadersConfigured }, false, true);
        Assert.Contains("DISPATCHER_SILENT", noLoaders.Checked);
    }

    private static OpenWatchdogFinding Open(string key, string signal = "DISPATCH_FAILED") => new(key, signal, null, null);

    [Fact]
    public void ToResolve_IsOpenDispatchFailed_NotReDetected_Parsed()
    {
        var open = new[]
        {
            Open("DISPATCH_FAILED|42"), Open("DISPATCH_FAILED|43"), Open("DISPATCH_FAILED|pass:7"),
            Open("DISPATCH_FAILED|garbage"), Open("FAILED|abc", "FAILED"), Open("DISPATCHER_SILENT", "DISPATCHER_SILENT")
        };
        var current = new[] { WatchdogFindingMapper.DispatchFailedRow(RequestEvent(43), new WatchdogSettings()) };

        var (requests, passes, hashes) = WatchdogFindingMapper.DispatchFailedToResolve(open, current);
        Assert.Empty(hashes);

        Assert.Equal(new long[] { 42 }, requests);
        Assert.Equal(new long[] { 7 }, passes);
    }

    [Fact]
    public void Hints_HealedIsSelfHealed_EverythingElseAgedOut()
    {
        var open = new[]
        {
            Open("DISPATCH_FAILED|42"), Open("DISPATCH_FAILED|44"), Open("DISPATCH_FAILED|pass:7"),
            Open("DISPATCH_FAILED|garbage"), Open("DISPATCHER_SILENT", "DISPATCHER_SILENT")
        };
        var resolution = new DispatchResolution(new HashSet<long> { 42 }, new HashSet<long> { 7 });

        var hints = WatchdogFindingMapper.BuildDispatchHints(open, Array.Empty<WatchdogFindingRow>(), resolution)
            .ToDictionary(h => h.FindingKey, h => h.ResolutionReason);

        Assert.Equal("SelfHealed", hints["DISPATCH_FAILED|42"]);
        Assert.Equal("AgedOutUnresolved", hints["DISPATCH_FAILED|44"]);
        Assert.Equal("SelfHealed", hints["DISPATCH_FAILED|pass:7"]);
        Assert.Equal("AgedOutUnresolved", hints["DISPATCH_FAILED|garbage"]);
        Assert.False(hints.ContainsKey("DISPATCHER_SILENT"));
    }

    [Fact]
    public void Hints_HealedSuppressedRowInCurrent_StillMeansNoHint()
    {
        var healed = WatchdogFindingMapper.DispatchFailedRow(RequestEvent(42, healed: true), new WatchdogSettings());
        Assert.True(healed.IsSuppressed);
        var hints = WatchdogFindingMapper.BuildDispatchHints(
            new[] { Open("DISPATCH_FAILED|42") }, new[] { healed }, null);
        Assert.Empty(hints);
    }

    [Fact]
    public void FailureRow_UtcInput_IsStoredAsCentralWallClock()
    {
        var utc = new DateTimeOffset(2026, 11, 27, 15, 30, 0, TimeSpan.Zero);
        var e = new DispatchEvent(DispatchEventKind.RequestFailed, 42, null, "ngx", "Scheduled", utc, "x", false);
        var row = WatchdogFindingMapper.DispatchFailedRow(e, SettingsWithNgx());
        Assert.Contains("\"atCentral\":\"2026-11-27T09:30:00-06:00\"", row.DetailJson);
    }

    [Fact]
    public void Hints_WithNoResolution_AreAllAgedOut()
    {
        var hints = WatchdogFindingMapper.BuildDispatchHints(
            new[] { Open("DISPATCH_FAILED|42") }, Array.Empty<WatchdogFindingRow>(), null);
        Assert.Equal("AgedOutUnresolved", Assert.Single(hints).ResolutionReason);
    }
}
