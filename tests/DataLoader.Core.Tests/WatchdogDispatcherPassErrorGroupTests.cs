using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DataLoader.Core.Watchdog;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// DISPATCH_FAILED PassError events are persisted as ONE finding per distinct (cleaned) error text, keyed
/// <c>DISPATCH_FAILED|passerror:&lt;12 hex of SHA-256&gt;</c>, instead of one finding per pass.
/// </summary>
public class WatchdogDispatcherPassErrorGroupTests
{
    private static readonly TimeSpan Cst = TimeSpan.FromHours(-6);
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, Cst);

    private static DispatchEvent PassError(long passId, int minutesAgo, string detail, bool healed = false) =>
        new(DispatchEventKind.PassError, null, passId, null, null, Now.AddMinutes(-minutesAgo), detail, healed);

    private static DispatcherSnapshot Snap(params DispatchEvent[] events) =>
        new(true, Now, Now.AddMinutes(-1), Now.AddMinutes(-1), null, events);

    private static WatchdogDispatcherResult Evaluate(params DispatchEvent[] events) =>
        WatchdogDispatcherEvaluator.Evaluate(Snap(events), new WatchdogDispatcherSettings());

    private static IReadOnlyList<WatchdogFindingRow> Rows(WatchdogDispatcherResult result) =>
        WatchdogFindingMapper.BuildFindings(
            new WatchdogReport(), Array.Empty<RecentFailure>(), Array.Empty<DegradedCheck>(), new WatchdogSettings(),
            volumeAnomalies: null, dispatcher: result);

    private static string ExpectedHash(string cleaned) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cleaned)))[..12].ToLowerInvariant();

    [Fact]
    public void ThreeIdentical_AndOneDifferent_AreTwoFindings()
    {
        var r = Evaluate(
            PassError(1, 30, "Vulcan: invalid cron"), PassError(2, 25, "Vulcan: invalid cron"),
            PassError(3, 20, "Vulcan: invalid cron"), PassError(4, 15, "other error"));

        Assert.Equal(2, r.PassErrorGroups.Count);
        var rows = Rows(r).Where(x => x.Signal == "DISPATCH_FAILED").ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, x => Assert.StartsWith("DISPATCH_FAILED|passerror:", x.FindingKey));
        Assert.DoesNotContain(rows, x => x.FindingKey.Contains("pass:", StringComparison.Ordinal) &&
                                         !x.FindingKey.Contains("passerror:", StringComparison.Ordinal));

        var cron = Assert.Single(rows, x => x.Summary.Contains("invalid cron"));
        Assert.Contains("Dispatcher passes 1-3 (3 passes,", cron.Summary);
        Assert.Contains("\"count\":3", cron.DetailJson);
        Assert.Contains("\"passIds\":[3,2,1]", cron.DetailJson);
        Assert.Contains("\"firstAtCentral\":\"2026-11-27T09:30:00-06:00\"", cron.DetailJson);
        Assert.Contains("\"lastAtCentral\":\"2026-11-27T09:40:00-06:00\"", cron.DetailJson);
        Assert.Contains("\"detail\":\"Vulcan: invalid cron\"", cron.DetailJson);
        Assert.Contains("\"kind\":\"PassError\"", cron.DetailJson);
        Assert.Null(cron.LoaderName);
        Assert.Null(cron.RunId);
        Assert.Equal("Warning", cron.Severity);
        Assert.False(cron.IsSuppressed);

        var other = Assert.Single(rows, x => x.Summary.Contains("other error"));
        Assert.Contains("Dispatcher pass 4 at 2026-11-27 09:45 Central recorded errors: other error", other.Summary);
        Assert.Contains("\"count\":1", other.DetailJson);
    }

    [Fact]
    public void Key_IsStableAcrossPasses_AndDiffersByText()
    {
        var a = Rows(Evaluate(PassError(1, 30, "boom"))).Single().FindingKey;
        var b = Rows(Evaluate(PassError(99, 5, "boom"), PassError(100, 1, "boom"))).Single().FindingKey;
        var c = Rows(Evaluate(PassError(1, 30, "bang"))).Single().FindingKey;

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.Equal("DISPATCH_FAILED|passerror:" + ExpectedHash("boom"), a);
        Assert.Matches(new Regex("^DISPATCH_FAILED\\|passerror:[0-9a-f]{12}$"), a);
    }

    [Fact]
    public void Key_UsesTheCleanedText_SoLineBreaksAndSecretsDoNotSplitTheGroup()
    {
        var r = Evaluate(PassError(1, 30, "a\r\nb api_key=ONE"), PassError(2, 20, "a\nb api_key=TWO"));
        var row = Assert.Single(Rows(r));
        Assert.DoesNotContain("ONE", row.Summary + row.DetailJson);
        Assert.DoesNotContain("TWO", row.Summary + row.DetailJson);
        Assert.Contains("\"count\":2", row.DetailJson);
    }

    [Fact]
    public void PassIds_AreCappedAt20_NewestFirst()
    {
        var events = Enumerable.Range(1, 25).Select(i => PassError(i, 100 - i, "same")).ToArray();
        var row = Assert.Single(Rows(Evaluate(events)));
        Assert.Contains("\"passIds\":[25,24,23,22,21,20,19,18,17,16,15,14,13,12,11,10,9,8,7,6]", row.DetailJson);
        Assert.Contains("\"count\":25", row.DetailJson);
    }

    [Fact]
    public void Group_IsHealed_OnlyWhenItsNewestPassIsHealed()
    {
        // An older pass healed (a clean pass in between), the newest not: the error is back, so it is open.
        var reopened = Assert.Single(Rows(Evaluate(PassError(1, 30, "boom", healed: true), PassError(2, 20, "boom"))));
        Assert.False(reopened.IsSuppressed);
        Assert.Equal("Warning", reopened.Severity);

        var healed = Assert.Single(Rows(Evaluate(PassError(1, 30, "boom", healed: true), PassError(2, 20, "boom", healed: true))));
        Assert.True(healed.IsSuppressed);
        Assert.Equal("Info", healed.Severity);
        Assert.Contains("\"healed\":true", healed.DetailJson);
    }


    // The dispatcher appends " … (+N more)" and ErrorTextRedactor appends "… [truncated, N chars total]"; both
    // vary run to run for the same underlying error, so neither may change the key.
    [Fact]
    public void ErrorsDifferingOnlyInTheVolatileSuffix_ShareOneGroupAndKey()
    {
        var r = Evaluate(
            PassError(1, 30, "OilX: could not kill pid 5 | NGX: boom … (+2 more)"),
            PassError(2, 25, "OilX: could not kill pid 5 | NGX: boom … (+3 more)"),
            PassError(3, 20, "OilX: could not kill pid 5 | NGX: boom"));

        var g = Assert.Single(r.PassErrorGroups);
        Assert.Equal(3, g.Events.Count);
        Assert.Equal(ExpectedHash("OilX: could not kill pid 5 | NGX: boom"), g.ErrorHash);
        Assert.Single(Rows(r));
    }

    [Fact]
    public void TruncationMarker_IsStrippedBeforeHashing()
    {
        var a = WatchdogDispatcherEvaluator.CleanDetail(new string('x', 3000));
        Assert.Contains("[truncated, 3000 chars total]", a);
        var b = a.Replace("3000", "3500");
        Assert.Equal(
            WatchdogDispatcherEvaluator.ErrorHash(WatchdogDispatcherEvaluator.StripVolatileSuffixes(a)),
            WatchdogDispatcherEvaluator.ErrorHash(WatchdogDispatcherEvaluator.StripVolatileSuffixes(b)));
    }
    [Fact]
    public void PassUnfinished_KeepsThePerPassKey()
    {
        var e = new DispatchEvent(DispatchEventKind.PassUnfinished, null, 8, null, null, Now.AddMinutes(-40), null, false);
        var row = Assert.Single(Rows(Evaluate(e)));
        Assert.Equal("DISPATCH_FAILED|pass:8", row.FindingKey);
    }

    [Fact]
    public void EmailLine_IsTheSameText_AsTheGroupSummary()
    {
        var r = Evaluate(PassError(1, 30, "boom\r\nline2"), PassError(2, 25, "boom\nline2"), PassError(3, 20, "boom line2"));
        var row = Assert.Single(Rows(r));
        var body = new WatchdogReport().WithDispatcher(r).BuildMessage().Body;
        var lines = body.Replace("\r\n", "\n").Split('\n').Where(l => l.Contains("Dispatcher pass")).ToList();
        Assert.Equal("  " + row.Summary, Assert.Single(lines));
        Assert.Contains("Dispatcher passes 1-3 (3 passes,", row.Summary);
    }

    [Theory]
    [InlineData("DISPATCH_FAILED|passerror:0123456789ab", "0123456789ab")]
    [InlineData("dispatch_failed|PASSERROR:0123456789AB", "0123456789ab")]
    public void Parse_RecognisesThePassErrorKey(string key, string hash)
    {
        var p = WatchdogFindingMapper.ParseDispatchFailedKey(key);
        Assert.NotNull(p);
        Assert.Equal(DispatchFailedKeyKind.PassError, p!.Kind);
        Assert.Equal(hash, p.ErrorHash);
        Assert.Null(p.RequestId);
        Assert.Null(p.PassId);
    }

    [Theory]
    [InlineData("DISPATCH_FAILED|passerror:")]
    [InlineData("DISPATCH_FAILED|passerror:0123456789a")]
    [InlineData("DISPATCH_FAILED|passerror:0123456789abc")]
    [InlineData("DISPATCH_FAILED|passerror:0123456789ag")]
    [InlineData("DISPATCH_FAILED|passerror: 123456789ab")]
    [InlineData("DISPATCH_FAILED|passerror:7")]
    public void Parse_RejectsMalformedPassErrorKeys(string key) =>
        Assert.Null(WatchdogFindingMapper.ParseDispatchFailedKey(key));

    private static OpenWatchdogFinding Open(string key) => new(key, "DISPATCH_FAILED", null, null);

    [Fact]
    public void ToResolve_ReturnsTheErrorHashes()
    {
        var open = new[] { Open("DISPATCH_FAILED|42"), Open("DISPATCH_FAILED|pass:7"), Open("DISPATCH_FAILED|passerror:0123456789ab") };
        var (requests, passes, hashes) = WatchdogFindingMapper.DispatchFailedToResolve(open, Array.Empty<WatchdogFindingRow>());
        Assert.Equal(new long[] { 42 }, requests);
        Assert.Equal(new long[] { 7 }, passes);
        Assert.Equal(new[] { "0123456789ab" }, hashes);
    }

    [Theory]
    [InlineData(true, "SelfHealed")]
    [InlineData(false, "AgedOutUnresolved")]
    public void Hints_PassErrorKey_FollowsCleanPassInWindow(bool clean, string expected)
    {
        var resolution = new DispatchResolution(new HashSet<long>(), new HashSet<long>()) { CleanPassInWindow = clean };
        var hint = Assert.Single(WatchdogFindingMapper.BuildDispatchHints(
            new[] { Open("DISPATCH_FAILED|passerror:0123456789ab") }, Array.Empty<WatchdogFindingRow>(), resolution));
        Assert.Equal(expected, hint.ResolutionReason);
    }

    [Fact]
    public void Hints_PassErrorKey_WithNoResolution_IsAgedOut()
    {
        var hint = Assert.Single(WatchdogFindingMapper.BuildDispatchHints(
            new[] { Open("DISPATCH_FAILED|passerror:0123456789ab") }, Array.Empty<WatchdogFindingRow>(), null));
        Assert.Equal("AgedOutUnresolved", hint.ResolutionReason);
    }

    [Fact]
    public void CleanPassSql_IsReadOnly_AndLooksForACompletedPassWithoutErrors_InTheWindow()
    {
        var sql = SqlDispatcherWatchRepository.CleanPassInWindowSql;
        Assert.DoesNotMatch(new Regex(@"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE)\b",
            RegexOptions.IgnoreCase), sql);
        Assert.Contains("FROM core.DispatcherPass", sql);
        Assert.Contains("CompletedAt IS NOT NULL", sql);
        Assert.Contains("ErrorText IS NULL", sql);
        Assert.Contains("@ReportWindowHours", sql);
        Assert.Contains("AT TIME ZONE 'Central Standard Time'", sql);
    }

    // ---- sink wiring -------------------------------------------------------------------------------

    private sealed class Store : IWatchdogFindingStore
    {
        public List<OpenWatchdogFinding> Open { get; } = new();
        public IReadOnlyList<WatchdogResolutionHint> Hints = Array.Empty<WatchdogResolutionHint>();
        public Task<IReadOnlyList<OpenWatchdogFinding>> ReadOpenFindingsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OpenWatchdogFinding>>(Open);
        public Task<WatchdogPersistResult> RecordPassAsync(WatchdogPassRecord pass, IReadOnlyList<WatchdogResolutionHint> hints, CancellationToken ct)
        {
            Hints = hints;
            return Task.FromResult(new WatchdogPersistResult(1, null));
        }
    }

    private sealed class DispatcherRepo : IDispatcherWatchRepository
    {
        public bool Clean;
        public int? AskedWindow = -1;
        public Task<DispatcherSnapshot> GetSnapshotAsync(WatchdogDispatcherSettings s, CancellationToken ct) => throw new NotSupportedException();
        public Task<DispatchResolution> ResolveAsync(IReadOnlyCollection<long> r, IReadOnlyCollection<long> p, int? cleanPassWindowHours, CancellationToken ct)
        {
            AskedWindow = cleanPassWindowHours;
            return Task.FromResult(new DispatchResolution(new HashSet<long>(), new HashSet<long>())
            { CleanPassInWindow = cleanPassWindowHours is not null && Clean });
        }
    }

    private static WatchdogPassRecord Pass()
    {
        var (chk, deg) = WatchdogFindingMapper.ComputeSignals(Array.Empty<string>(), false, true);
        return new WatchdogPassRecord(DateTime.UtcNow, "H", WatchdogPassStatus.Complete,
            chk, deg, Array.Empty<WatchdogFindingRow>(), null);
    }

    private static WatchdogFindingSink Sink(Store store, DispatcherRepo repo) =>
        new(store, new NoRepo(), Options.Create(new WatchdogSettings()), repo, NullLogger<WatchdogFindingSink>.Instance);

    private sealed class NoRepo : IWatchdogRepository
    {
        public Task<IReadOnlyList<LoaderLastRun>> GetLastRunsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<StuckRun>> GetStuckRunsAsync(int h, int d, string? host, CancellationToken ct) => throw new NotSupportedException();
        public Task<RecentFailuresResult> GetRecentFailuresAsync(int h, DateTime n, bool s, CancellationToken ct) => throw new NotSupportedException();
        public Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>()));
        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true, "SelfHealed")]
    [InlineData(false, "AgedOutUnresolved")]
    public async Task Sink_AsksForACleanPass_InTheReportWindow_ForAPassErrorKey(bool clean, string expected)
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|passerror:0123456789ab") } };
        var repo = new DispatcherRepo { Clean = clean };

        await Sink(store, repo).RecordPassAsync(Pass(), default);

        Assert.Equal(new WatchdogSettings().Dispatcher.EffectiveReportWindowHours, repo.AskedWindow);
        Assert.Equal(expected, Assert.Single(store.Hints, h => h.FindingKey.StartsWith("DISPATCH_FAILED")).ResolutionReason);
    }

    [Fact]
    public async Task Sink_DoesNotAskForACleanPass_WithoutPassErrorKeys()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42") } };
        var repo = new DispatcherRepo();

        await Sink(store, repo).RecordPassAsync(Pass(), default);

        Assert.Null(repo.AskedWindow);
    }
}
