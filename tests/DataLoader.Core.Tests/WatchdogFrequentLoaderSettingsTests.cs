using System.Text.Json;
using DataLoader.Core.Notifications;
using DataLoader.Core.Watchdog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// The two per-loader watchdog settings added for a loader that runs every 10 minutes
/// (<c>NUCORE_Intraday</c>, design 2026-12-21 §2.7):
/// <see cref="WatchdogLoaderSettings.GapFromLastSuccess"/> (OVERDUE measured from the last
/// SUCCESSFUL start) and <see cref="WatchdogLoaderSettings.ReportFailedRuns"/> (drop that
/// loader's per-run FAILED). Both default to the original behaviour, which is pinned here too.
/// </summary>
public class WatchdogFrequentLoaderSettingsTests
{
    private const string Intraday = "NUCORE_Intraday";

    // Monday 2026-12-21 14:30 Central.
    private static readonly DateTime NowCentral = new(2026, 12, 21, 14, 30, 0, DateTimeKind.Unspecified);

    private static WatchdogSettings Settings(Action<WatchdogLoaderSettings>? configureIntraday = null)
    {
        var s = new WatchdogSettings();
        var intraday = new WatchdogLoaderSettings { MaxGapHours = 1 };
        configureIntraday?.Invoke(intraday);
        s.Loaders[Intraday] = intraday;
        s.Loaders["Platts"] = new WatchdogLoaderSettings { MaxGapHours = 31 };
        return s;
    }

    private static WatchdogSettings IntradaySettings() =>
        Settings(l => { l.GapFromLastSuccess = true; l.ReportFailedRuns = false; });

    private static WatchdogReport Evaluate(WatchdogSettings settings, DateTime now, params LoaderLastRun[] lastRuns) =>
        WatchdogEvaluator.Evaluate(
            lastRuns, Array.Empty<StuckRun>(), Array.Empty<RecentFailure>(), settings, "TestHost", now, Array.Empty<string>());

    private static IEnumerable<OverdueLoader> IntradayOverdue(WatchdogReport report) =>
        report.Overdue.Where(o => o.LoaderName == Intraday);

    // ================================================================ GapFromLastSuccess

    [Fact]
    public void GapFromLastSuccess_RecentRunButOldSuccess_IsOverdue_WithTheSuccessBasedText()
    {
        Assert.Equal(DayOfWeek.Monday, NowCentral.DayOfWeek);
        var report = Evaluate(IntradaySettings(), NowCentral,
            new LoaderLastRun(Intraday, NowCentral.AddMinutes(-10), NowCentral.AddMinutes(-84)),
            new LoaderLastRun("Platts", NowCentral.AddHours(-1)));

        var o = Assert.Single(report.Overdue);
        Assert.Equal(Intraday, o.LoaderName);
        Assert.True(o.GapFromLastSuccess);
        Assert.Equal(NowCentral.AddMinutes(-10), o.LastStartCentral);
        Assert.Equal(NowCentral.AddMinutes(-84), o.LastSuccessCentral);
        Assert.Equal(1.4, o.HoursSinceLastRun, 6);
        Assert.Equal(
            "NUCORE_Intraday: no successful run for 1.4h (last success 2026-12-21 13:06 Central, " +
            "last run 2026-12-21 14:20 Central, threshold 1h)",
            WatchdogReport.OverdueLine(o));
    }

    [Fact]
    public void GapFromLastSuccess_RecentSuccess_IsNotOverdue()
    {
        var report = Evaluate(IntradaySettings(), NowCentral,
            new LoaderLastRun(Intraday, NowCentral.AddMinutes(-10), NowCentral.AddMinutes(-20)));

        Assert.Empty(IntradayOverdue(report));
    }

    [Fact]
    public void GapFromLastSuccess_ExactlyAtTheThreshold_IsNotOverdue()
    {
        // Strictly greater-than, as for the start-based gap.
        var report = Evaluate(IntradaySettings(), NowCentral,
            new LoaderLastRun(Intraday, NowCentral.AddMinutes(-10), NowCentral.AddHours(-1)));

        Assert.Empty(IntradayOverdue(report));
    }

    [Fact]
    public void GapFromLastSuccess_RunsButNoSuccessOnRecord_IsOverdue_LikeNeverRun()
    {
        var report = Evaluate(IntradaySettings(), NowCentral,
            new LoaderLastRun(Intraday, NowCentral.AddMinutes(-10), null));

        var o = Assert.Single(IntradayOverdue(report));
        Assert.True(o.GapFromLastSuccess);
        Assert.Equal(NowCentral.AddMinutes(-10), o.LastStartCentral);
        Assert.Null(o.LastSuccessCentral);
        Assert.True(double.IsPositiveInfinity(o.HoursSinceLastRun));
        Assert.Equal(
            "NUCORE_Intraday: no successful run on record (last run 2026-12-21 14:20 Central, threshold 1h)",
            WatchdogReport.OverdueLine(o));
    }

    [Fact]
    public void GapFromLastSuccess_NeverRunAtAll_StillReadsHasNeverRun()
    {
        var report = Evaluate(IntradaySettings(), NowCentral, new LoaderLastRun("Platts", NowCentral.AddHours(-1)));

        var o = Assert.Single(IntradayOverdue(report));
        Assert.Null(o.LastStartCentral);
        Assert.True(double.IsPositiveInfinity(o.HoursSinceLastRun));
        Assert.Equal("NUCORE_Intraday: has NEVER run (threshold 1h)", WatchdogReport.OverdueLine(o));
    }

    [Fact]
    public void GapFromLastSuccess_UsesTheLatestSuccessAcrossRowsOfOneLoader_CaseInsensitively()
    {
        // One row per spelling can come back from the GROUP BY; a NULL success on one row
        // must not hide the other row's success.
        var report = Evaluate(IntradaySettings(), NowCentral,
            new LoaderLastRun(Intraday, NowCentral.AddMinutes(-10), null),
            new LoaderLastRun("nucore_intraday", NowCentral.AddMinutes(-30), NowCentral.AddMinutes(-30)));

        Assert.Empty(IntradayOverdue(report));
    }

    [Fact]
    public void GapFromLastSuccess_Off_IgnoresTheSuccessColumn_AndKeepsTheOriginalShapeAndText()
    {
        // Same history as the first test: with the flag off, a run 10 minutes ago is on time.
        var quiet = Evaluate(Settings(), NowCentral,
            new LoaderLastRun(Intraday, NowCentral.AddMinutes(-10), NowCentral.AddDays(-30)));
        Assert.Empty(IntradayOverdue(quiet));

        // And when it is overdue, it is the exact pre-change record and line.
        var lastStart = NowCentral.AddMinutes(-90);
        var late = Evaluate(Settings(), NowCentral, new LoaderLastRun(Intraday, lastStart, NowCentral.AddDays(-30)));
        var o = Assert.Single(IntradayOverdue(late));
        Assert.Equal(new OverdueLoader(Intraday, lastStart, (NowCentral - lastStart).TotalHours, 1), o);
        Assert.Equal(
            "NUCORE_Intraday: last started 2026-12-21 13:00 Central, 1.5h ago (threshold 1h)",
            WatchdogReport.OverdueLine(o));
    }

    [Fact]
    public void GapFromLastSuccess_WithSkipWeekends_CountsWeekdayHoursSinceTheLastSuccess()
    {
        // Last success Friday 18:00, failing all weekend and this morning, checked Monday 09:00:
        // 6h on Friday + 9h on Monday = 15 weekday hours (63h of wall clock).
        var lastSuccess = new DateTime(2026, 12, 18, 18, 0, 0);
        var lastRun = new DateTime(2026, 12, 21, 8, 50, 0);
        var now = new DateTime(2026, 12, 21, 9, 0, 0);
        Assert.Equal(DayOfWeek.Friday, lastSuccess.DayOfWeek);
        Assert.Equal(DayOfWeek.Monday, now.DayOfWeek);

        WatchdogSettings With(int gap, bool skipWeekends) => Settings(l =>
        {
            l.MaxGapHours = gap;
            l.GapFromLastSuccess = true;
            l.SkipWeekends = skipWeekends;
        });

        var overdue = Assert.Single(IntradayOverdue(
            Evaluate(With(12, skipWeekends: true), now, new LoaderLastRun(Intraday, lastRun, lastSuccess))));
        Assert.Equal(15, overdue.HoursSinceLastRun, 6);
        Assert.Equal(lastSuccess, overdue.LastSuccessCentral);

        Assert.Empty(IntradayOverdue(
            Evaluate(With(16, skipWeekends: true), now, new LoaderLastRun(Intraday, lastRun, lastSuccess))));

        // Without SkipWeekends the same 16h threshold sees all 63 wall-clock hours.
        var wallClock = Assert.Single(IntradayOverdue(
            Evaluate(With(16, skipWeekends: false), now, new LoaderLastRun(Intraday, lastRun, lastSuccess))));
        Assert.Equal(63, wallClock.HoursSinceLastRun, 6);
    }

    [Fact]
    public void GapFromLastSuccess_IsIgnoredForADisabledLoader()
    {
        var settings = Settings(l => { l.GapFromLastSuccess = true; l.Enabled = false; });

        var report = Evaluate(settings, NowCentral, new LoaderLastRun(Intraday, NowCentral.AddMinutes(-10), null));

        Assert.Empty(IntradayOverdue(report));
    }

    // ---------------------------------------------------------------- OVERDUE persistence

    private static JsonElement Json(WatchdogFindingRow row) => JsonDocument.Parse(row.DetailJson).RootElement;

    private static WatchdogReport ReportWith(params OverdueLoader[] overdue) =>
        new() { HostName = "TestHost", GeneratedAtCentral = NowCentral, Overdue = overdue };

    [Fact]
    public void Mapper_GapFromLastSuccess_KeepsTheKey_AndAddsTheSuccessFieldsToDetailJson()
    {
        var o = new OverdueLoader(Intraday, NowCentral.AddMinutes(-10), 1.4, 1, true, NowCentral.AddMinutes(-84));

        var row = Assert.Single(WatchdogFindingMapper.BuildFindings(ReportWith(o), [], [], IntradaySettings()));

        Assert.Equal("OVERDUE|NUCORE_Intraday", row.FindingKey);
        Assert.Equal(WatchdogReport.OverdueLine(o), row.Summary);
        Assert.Equal(
            "{\"lastStartCentral\":\"2026-12-21T14:20:00\",\"hoursSinceLastRun\":1.4,\"maxGapHours\":1," +
            "\"skipWeekends\":false,\"neverRun\":false,\"gapFromLastSuccess\":true," +
            "\"lastSuccessCentral\":\"2026-12-21T13:06:00\",\"neverSucceeded\":false}",
            row.DetailJson);
    }

    [Fact]
    public void Mapper_NeverSucceeded_SerialisesInfinityAsNull_AndIsNotNeverRun()
    {
        var o = new OverdueLoader(Intraday, NowCentral.AddMinutes(-10), double.PositiveInfinity, 1, true, null);

        var json = Json(Assert.Single(WatchdogFindingMapper.BuildFindings(ReportWith(o), [], [], IntradaySettings())));

        Assert.Equal(JsonValueKind.Null, json.GetProperty("hoursSinceLastRun").ValueKind);
        Assert.False(json.GetProperty("neverRun").GetBoolean());
        Assert.True(json.GetProperty("neverSucceeded").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("lastSuccessCentral").ValueKind);
        Assert.Equal("2026-12-21T14:20:00", json.GetProperty("lastStartCentral").GetString());
    }

    [Fact]
    public void Mapper_FlagOff_DetailJsonIsByteForByteThePreChangeShape()
    {
        var o = new OverdueLoader("Platts", new DateTime(2026, 11, 11, 17, 5, 0), 40, 31);

        var row = Assert.Single(WatchdogFindingMapper.BuildFindings(ReportWith(o), [], [], Settings()));

        Assert.Equal(
            "{\"lastStartCentral\":\"2026-11-11T17:05:00\",\"hoursSinceLastRun\":40,\"maxGapHours\":31," +
            "\"skipWeekends\":false,\"neverRun\":false}",
            row.DetailJson);
    }

    [Fact]
    public void OpenOverdue_GapFromLastSuccess_ClosesNotDetected_WhenASuccessArrives()
    {
        // A sustained outage is ONE finding; once a run succeeds it is not re-detected and
        // gets no hint, which the proc turns into NotDetected.
        var open = new[] { new OpenWatchdogFinding("OVERDUE|NUCORE_Intraday", WatchdogSignals.Overdue, Intraday, null) };

        var hints = WatchdogFindingMapper.BuildHints(open, Array.Empty<WatchdogFindingRow>(), IntradaySettings(), null);

        Assert.Empty(hints);
    }

    // ---------------------------------------------------------------- repository SQL

    [Fact]
    public void LastRunsSql_AddsTheLastSuccessfulStart_AndStaysOneReadOnlyGroupedSelect()
    {
        var sql = SqlWatchdogRepository.LastRunsSql;

        Assert.StartsWith("SELECT", sql.TrimStart());
        Assert.Contains("MAX(StartTime) AS LastStart", sql);
        Assert.Contains("MAX(CASE WHEN Success = 1 THEN StartTime END) AS LastSuccessStart", sql);
        Assert.Contains("FROM core.LoaderRun_Summary", sql);
        Assert.Contains("WHERE LoaderName IS NOT NULL AND LTRIM(RTRIM(LoaderName)) <> ''", sql);
        Assert.Contains("StartTime IS NOT NULL", sql);
        Assert.Contains("GROUP BY LoaderName;", sql);

        // Columns are read by ordinal: name, last start, last successful start.
        var select = sql[..sql.IndexOf("FROM", StringComparison.Ordinal)];
        Assert.True(select.IndexOf("LoaderName", StringComparison.Ordinal) < select.IndexOf("LastStart", StringComparison.Ordinal));
        Assert.True(select.IndexOf("AS LastStart", StringComparison.Ordinal) < select.IndexOf("AS LastSuccessStart", StringComparison.Ordinal));

        foreach (var write in new[] { "INSERT", "UPDATE", "DELETE", "MERGE", "EXEC", "INTO", "DROP", "ALTER", "CREATE", "TRUNCATE" })
            Assert.DoesNotContain(write, sql.ToUpperInvariant());
        // One statement: its only ';' is the terminator.
        Assert.Equal(sql.TrimEnd().Length - 1, sql.IndexOf(';'));
    }

    // ================================================================ ReportFailedRuns

    private static RecentFailure Failure(string loader, int minutesAgo) =>
        new(Guid.NewGuid(), loader, NowCentral.AddMinutes(-minutesAgo), 2, 9, 2);

    [Fact]
    public void ExcludeUnreportedFailures_DropsTheMutedLoaderFromBothLists_AndKeepsEveryoneElse()
    {
        var mutedFailure = Failure(Intraday, 10);
        var mutedSuppressed = Failure("nucore_intraday ", 20);   // spelling and blanks do not matter
        var platts = Failure("Platts", 30);
        var plattsHealed = Failure("Platts", 40);
        var unlisted = Failure("Argus", 50);                   // not under Loaders: reported as always
        var input = new RecentFailuresResult(new[] { mutedFailure, platts, unlisted }, new[] { mutedSuppressed, plattsHealed });

        var result = WatchdogEvaluator.ExcludeUnreportedFailures(input, IntradaySettings(), out var dropped);

        Assert.Equal(new[] { platts, unlisted }, result.Failures);
        Assert.Equal(new[] { plattsHealed }, result.Suppressed);
        Assert.Equal(new[] { mutedFailure, mutedSuppressed }, dropped);
    }

    [Fact]
    public void ExcludeUnreportedFailures_ByDefault_ReturnsTheSameResultObject()
    {
        var input = new RecentFailuresResult(new[] { Failure(Intraday, 10), Failure("Platts", 20) }, new[] { Failure(Intraday, 30) });

        var result = WatchdogEvaluator.ExcludeUnreportedFailures(input, Settings(), out var dropped);

        Assert.Same(input, result);
        Assert.Empty(dropped);
        Assert.True(new WatchdogLoaderSettings().ReportFailedRuns);
        Assert.False(new WatchdogLoaderSettings().GapFromLastSuccess);
    }

    [Fact]
    public void ExcludeUnreportedFailures_IsHonouredForADisabledLoaderToo_AndToleratesANullLoadersSection()
    {
        var input = new RecentFailuresResult(new[] { Failure(Intraday, 10) }, Array.Empty<RecentFailure>());

        var disabled = Settings(l => { l.ReportFailedRuns = false; l.Enabled = false; });
        Assert.Empty(WatchdogEvaluator.ExcludeUnreportedFailures(input, disabled, out _).Failures);

        var noSection = new WatchdogSettings { Loaders = null! };
        Assert.Same(input, WatchdogEvaluator.ExcludeUnreportedFailures(input, noSection, out _));
    }

    [Fact]
    public void BothSettings_BindFromConfiguration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platform:Watchdog:Loaders:NUCORE_Intraday:MaxGapHours"] = "1",
                ["Platform:Watchdog:Loaders:NUCORE_Intraday:GapFromLastSuccess"] = "true",
                ["Platform:Watchdog:Loaders:NUCORE_Intraday:ReportFailedRuns"] = "false",
                ["Platform:Watchdog:Loaders:Platts:MaxGapHours"] = "31"
            })
            .Build();

        var settings = config.GetSection(WatchdogSettings.SectionName).Get<WatchdogSettings>()!;

        var intraday = settings.FindLoader(Intraday)!;
        Assert.Equal(1, intraday.MaxGapHours);
        Assert.True(intraday.GapFromLastSuccess);
        Assert.False(intraday.ReportFailedRuns);

        var platts = settings.FindLoader("PLATTS")!;
        Assert.False(platts.GapFromLastSuccess);
        Assert.True(platts.ReportFailedRuns);
    }

    // ---------------------------------------------------------------- end to end, through the runner

    private sealed class Repo : IWatchdogRepository
    {
        public List<LoaderLastRun> LastRuns = new();
        public List<RecentFailure> Failures = new();
        public List<RecentFailure> Suppressed = new();

        public Task<IReadOnlyList<LoaderLastRun>> GetLastRunsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LoaderLastRun>>(LastRuns);

        public Task<IReadOnlyList<StuckRun>> GetStuckRunsAsync(int h, int d, string? host, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StuckRun>>(Array.Empty<StuckRun>());

        public Task<RecentFailuresResult> GetRecentFailuresAsync(int h, DateTime n, bool s, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Failures, Suppressed));

        public Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>()));

        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DailyVolume>>(Array.Empty<DailyVolume>());

        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<VolumeLoaderDay>>(Array.Empty<VolumeLoaderDay>());
    }

    private sealed class CapturingSink : IWatchdogFindingSink
    {
        public readonly List<WatchdogPassRecord> Passes = new();

        public Task<WatchdogPersistResult> RecordPassAsync(WatchdogPassRecord pass, CancellationToken ct)
        {
            Passes.Add(pass);
            return Task.FromResult(new WatchdogPersistResult(1, null));
        }
    }

    private sealed class Notifier : IFailureNotifier
    {
        public readonly List<INotificationPayload> Payloads = new();

        public Task<NotificationOutcome> NotifyAsync(INotificationPayload payload, CancellationToken ct)
        {
            Payloads.Add(payload);
            return Task.FromResult(payload.ShouldNotify ? NotificationOutcome.Sent : NotificationOutcome.NothingToReport);
        }
    }

    private sealed class CapturingLogger : ILogger<WatchdogRunner>
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    private static async Task<(WatchdogReport Report, WatchdogPassRecord Pass, CapturingLogger Log)> RunAsync(
        Repo repo, WatchdogSettings settings)
    {
        var notifier = new Notifier();
        var sink = new CapturingSink();
        var log = new CapturingLogger();
        var runner = new WatchdogRunner(repo, notifier, sink, Options.Create(settings), log)
        {
            CentralClock = () => NowCentral
        };

        var exit = await runner.RunAsync(default);

        Assert.Equal(0, exit);
        return (Assert.IsType<WatchdogReport>(Assert.Single(notifier.Payloads)), Assert.Single(sink.Passes), log);
    }

    private static Repo OutageRepo() => new()
    {
        // NUCORE_Intraday runs every 10 minutes and has failed since 13:06.
        LastRuns =
        {
            new LoaderLastRun(Intraday, NowCentral.AddMinutes(-10), NowCentral.AddMinutes(-84)),
            new LoaderLastRun("Platts", NowCentral.AddHours(-2), NowCentral.AddHours(-2))
        },
        Failures =
        {
            Failure(Intraday, 10), Failure(Intraday, 20), Failure(Intraday, 30),
            Failure("Platts", 120)
        },
        Suppressed = { Failure(Intraday, 70), Failure("Platts", 110) }
    };

    [Fact]
    public async Task Runner_IntradayOutage_IsOneOverdueFinding_AndItsFailedRunsAppearNowhere()
    {
        var repo = OutageRepo();
        var plattsFailure = repo.Failures.Single(f => f.LoaderName == "Platts");
        var plattsHealed = repo.Suppressed.Single(f => f.LoaderName == "Platts");

        var (report, pass, log) = await RunAsync(repo, IntradaySettings());

        // Report: the outage is one OVERDUE line; only the other loader's failure is listed.
        var overdue = Assert.Single(report.Overdue);
        Assert.Equal(Intraday, overdue.LoaderName);
        Assert.Equal(plattsFailure, Assert.Single(report.RecentFailures));

        // Email: the success-based line, the other loader's failure, nothing else about intraday.
        var message = report.BuildMessage();
        Assert.Equal("WATCHDOG: 1 loader overdue, 1 recent failure", message.Subject);
        Assert.Contains($"  {WatchdogReport.OverdueLine(overdue)}{Environment.NewLine}", message.Body);
        Assert.Contains("NUCORE_Intraday: no successful run for 1.4h (last success 2026-12-21 13:06 Central", message.Body);
        Assert.Contains($"  {WatchdogReport.FailureLine(plattsFailure)}", message.Body);
        Assert.Single(message.Body.Split(Environment.NewLine), l => l.Contains(Intraday, StringComparison.OrdinalIgnoreCase));

        // Findings: one OVERDUE for intraday; FAILED rows only for the other loader (open and healed).
        Assert.Equal(WatchdogPassStatus.Complete, pass.Status);
        Assert.Contains(WatchdogSignals.Failed, pass.SignalsChecked);
        var intradayRows = pass.Findings.Where(f => string.Equals(f.LoaderName, Intraday, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal("OVERDUE|NUCORE_Intraday", Assert.Single(intradayRows).FindingKey);
        var failedRows = pass.Findings.Where(f => f.Signal == WatchdogSignals.Failed).ToList();
        Assert.Equal(
            new[] { $"FAILED|{plattsFailure.RunId}", $"FAILED|{plattsHealed.RunId}" }.OrderBy(k => k),
            failedRows.Select(f => f.FindingKey).OrderBy(k => k));
        Assert.All(failedRows, f => Assert.Equal("Platts", f.LoaderName));

        // Not counted as recent failures; one line says what was dropped.
        Assert.Contains("Watchdog: 1 overdue, 0 stuck, 1 recent failures, 1 suppressed as resolved", string.Join("\n", log.Lines));
        Assert.Contains("Watchdog: 4 failed run(s) not reported, because ReportFailedRuns is false for NUCORE_Intraday", log.Lines);
    }

    [Fact]
    public async Task Runner_IntradayHealthyAgain_ReportsNothing_SoTheOpenOverdueCanClose()
    {
        var repo = OutageRepo();
        repo.LastRuns[0] = new LoaderLastRun(Intraday, NowCentral.AddMinutes(-10), NowCentral.AddMinutes(-10));
        repo.Failures.RemoveAll(f => f.LoaderName == "Platts");
        repo.Suppressed.RemoveAll(f => f.LoaderName == "Platts");

        var (report, pass, _) = await RunAsync(repo, IntradaySettings());

        Assert.False(report.ShouldNotify);
        Assert.Empty(pass.Findings);
        Assert.Contains(WatchdogSignals.Overdue, pass.SignalsChecked);
    }

    [Fact]
    public async Task Runner_Defaults_ReportEveryFailedRun_AndMeasureOverdueFromTheLastStart()
    {
        // The same history with neither setting: the pre-change behaviour.
        var repo = OutageRepo();

        var (report, pass, log) = await RunAsync(repo, Settings());

        Assert.Empty(report.Overdue);   // ran 10 minutes ago
        Assert.Equal(4, report.RecentFailures.Count);
        Assert.Equal(6, pass.Findings.Count(f => f.Signal == WatchdogSignals.Failed));
        Assert.Equal(4, pass.Findings.Count(f => f.Signal == WatchdogSignals.Failed && f.LoaderName == Intraday));
        Assert.DoesNotContain(log.Lines, l => l.Contains("ReportFailedRuns", StringComparison.Ordinal));
        Assert.Equal("WATCHDOG: 4 recent failures", report.BuildMessage().Subject);
    }

    // ---------------------------------------------------------------- the sink adds nothing back

    private sealed class Store : IWatchdogFindingStore
    {
        public List<OpenWatchdogFinding> Open = new();
        public WatchdogPassRecord? Recorded;
        public IReadOnlyList<WatchdogResolutionHint>? Hints;

        public Task<IReadOnlyList<OpenWatchdogFinding>> ReadOpenFindingsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OpenWatchdogFinding>>(Open);

        public Task<WatchdogPersistResult> RecordPassAsync(
            WatchdogPassRecord pass, IReadOnlyList<WatchdogResolutionHint> hints, CancellationToken ct)
        {
            Recorded = pass;
            Hints = hints;
            return Task.FromResult(new WatchdogPersistResult(1, null));
        }
    }

    private sealed class ResolvingRepo : IWatchdogRepository
    {
        public RecentFailuresResult Resolution = new(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>());

        public Task<IReadOnlyList<LoaderLastRun>> GetLastRunsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<StuckRun>> GetStuckRunsAsync(int h, int d, string? host, CancellationToken ct) => throw new NotSupportedException();
        public Task<RecentFailuresResult> GetRecentFailuresAsync(int h, DateTime n, bool s, CancellationToken ct) => throw new NotSupportedException();

        public Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
            Task.FromResult(Resolution);

        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DailyVolume>>(Array.Empty<DailyVolume>());

        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<VolumeLoaderDay>>(Array.Empty<VolumeLoaderDay>());
    }

    [Fact]
    public async Task Sink_AnAlreadyOpenFailedOfAMutedLoader_ClosesByTheUsualRules_AndNoFailedRowIsAdded()
    {
        // Only possible if the setting was switched off after FAILED findings were opened.
        var runId = Guid.NewGuid();
        var store = new Store { Open = { new OpenWatchdogFinding($"FAILED|{runId}", WatchdogSignals.Failed, Intraday, runId) } };
        var repo = new ResolvingRepo
        {
            Resolution = new(new[] { new RecentFailure(runId, Intraday, NowCentral.AddHours(-3), 2, 9, 2) }, Array.Empty<RecentFailure>())
        };
        var (chk, deg) = WatchdogFindingMapper.ComputeSignals(Array.Empty<string>());
        var pass = new WatchdogPassRecord(DateTime.UtcNow, "TestHost", WatchdogPassStatus.Complete, chk, deg,
            Array.Empty<WatchdogFindingRow>(), null);

        var sink = new WatchdogFindingSink(store, repo, Options.Create(IntradaySettings()), NullLogger<WatchdogFindingSink>.Instance);
        await sink.RecordPassAsync(pass, default);

        Assert.DoesNotContain(store.Recorded!.Findings, f => f.Signal == WatchdogSignals.Failed);
        var hint = Assert.Single(store.Hints!);
        Assert.Equal($"FAILED|{runId}", hint.FindingKey);
        Assert.Equal(WatchdogResolutionReasons.AgedOutUnresolved, hint.ResolutionReason);
    }
}
