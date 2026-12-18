using System.Reflection;
using System.Text.RegularExpressions;
using DataLoader.Core.Watchdog;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// LoadedLater (2026-12-16): a FAILED finding already closed <c>AgedOutUnresolved</c> is re-closed
/// as <c>LoadedLater</c> once every failed unit has succeeded since. The case that prompted it:
/// StormVista's four failures of 2026-12-05..09 (FindingIds 26/29/34/39) closed AgedOutUnresolved
/// because the data really was missing then, loaded on 12-09 after a reseed, and nothing looked
/// again. The proc's half is in <c>sql/Core/tests/007_WatchdogFindings.Tests.sql</c> (23-27).
/// </summary>
public class WatchdogLoadedLaterTests
{
    // ------------------------------------------------------------------ fakes ------

    private sealed class FakeStore : IWatchdogFindingStore
    {
        public List<OpenWatchdogFinding> Open = new();
        public TimeSpan OpenDelay;
        public List<AgedOutFailedFinding> AgedOut = new();
        public Exception? ThrowOnAgedOut;
        public int? AgedOutDays;
        public int AgedOutReads;
        public WatchdogPassRecord? Recorded;
        public IReadOnlyList<WatchdogResolutionHint>? Hints;

        public async Task<IReadOnlyList<OpenWatchdogFinding>> ReadOpenFindingsAsync(CancellationToken ct)
        {
            if (OpenDelay > TimeSpan.Zero) await Task.Delay(OpenDelay, CancellationToken.None);
            return Open;
        }

        public Task<IReadOnlyList<AgedOutFailedFinding>> ReadAgedOutFailedFindingsAsync(int days, CancellationToken ct)
        {
            AgedOutReads++;
            AgedOutDays = days;
            if (ThrowOnAgedOut is not null) throw ThrowOnAgedOut;
            return Task.FromResult<IReadOnlyList<AgedOutFailedFinding>>(AgedOut);
        }

        public Task<WatchdogPersistResult> RecordPassAsync(
            WatchdogPassRecord pass, IReadOnlyList<WatchdogResolutionHint> hints, CancellationToken ct)
        {
            Recorded = pass;
            Hints = hints;
            return Task.FromResult(new WatchdogPersistResult(42, null));
        }
    }

    /// <summary>Healed runs go to Suppressed, everything else asked for to Failures.</summary>
    private sealed class FakeRepository : IWatchdogRepository
    {
        public HashSet<Guid> Healed = new();
        public List<IReadOnlyCollection<Guid>> Calls = new();
        public Func<IReadOnlyCollection<Guid>, bool> ThrowWhen = _ => false;
        public Func<IReadOnlyCollection<Guid>, TimeSpan> DelayFor = _ => TimeSpan.Zero;

        public Task<IReadOnlyList<LoaderLastRun>> GetLastRunsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<StuckRun>> GetStuckRunsAsync(int h, int d, string? host, CancellationToken ct) => throw new NotSupportedException();
        public Task<RecentFailuresResult> GetRecentFailuresAsync(int h, DateTime n, bool s, CancellationToken ct) => throw new NotSupportedException();

        public async Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
        {
            Calls.Add(runIds);
            var delay = DelayFor(runIds);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, CancellationToken.None);   // ignores its token
            if (ThrowWhen(runIds)) throw new InvalidOperationException("password=hunter2hunter2 boom");

            RecentFailure F(Guid id, int unresolved) => new(id, "StormVista", DateTime.Now, 5, 10, unresolved);
            return new RecentFailuresResult(
                runIds.Where(id => !Healed.Contains(id)).Select(id => F(id, 3)).ToList(),
                runIds.Where(Healed.Contains).Select(id => F(id, 0)).ToList());
        }

        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DailyVolume>>(Array.Empty<DailyVolume>());

        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<VolumeLoaderDay>>(Array.Empty<VolumeLoaderDay>());
    }

    private static WatchdogFindingSink Sink(FakeStore store, FakeRepository repo, WatchdogSettings? settings = null) =>
        new(store, repo, Options.Create(settings ?? new WatchdogSettings()), NullLogger<WatchdogFindingSink>.Instance);

    private static WatchdogPassRecord Pass(IReadOnlyList<string>? degradedCodes = null,
        IReadOnlyList<WatchdogFindingRow>? findings = null)
    {
        var codes = degradedCodes ?? Array.Empty<string>();
        var (chk, deg) = WatchdogFindingMapper.ComputeSignals(codes);
        var status = codes.Contains(WatchdogDegradedCodes.HistoryQuery) ? WatchdogPassStatus.Failed
            : codes.Count > 0 ? WatchdogPassStatus.Degraded
            : WatchdogPassStatus.Complete;
        return new WatchdogPassRecord(DateTime.UtcNow, "ARMH-OPSDB01", status, chk, deg,
            findings ?? Array.Empty<WatchdogFindingRow>(), null);
    }

    private static AgedOutFailedFinding Aged(Guid runId) => new($"FAILED|{runId}", runId);

    // ------------------------------------------------------------------ sink ------

    [Fact]
    public async Task AgedOutFinding_WhoseUnitsAllLoadedSince_IsHintedLoadedLater_AndNothingDegrades()
    {
        var healed = Guid.NewGuid();
        var broken = Guid.NewGuid();
        var store = new FakeStore { AgedOut = { Aged(healed), Aged(broken) } };
        var repo = new FakeRepository { Healed = { healed } };

        await Sink(store, repo).RecordPassAsync(Pass(), default);

        var hint = Assert.Single(store.Hints!);
        Assert.Equal($"FAILED|{healed}", hint.FindingKey);
        Assert.Equal(WatchdogResolutionReasons.LoadedLater, hint.ResolutionReason);
        Assert.Equal(new[] { healed, broken }.OrderBy(g => g), Assert.Single(repo.Calls).OrderBy(g => g));
        Assert.Equal(30, store.AgedOutDays);
        Assert.Equal(WatchdogPassStatus.Complete, store.Recorded!.Status);
        Assert.Contains(WatchdogSignals.Failed, store.Recorded.SignalsChecked);
    }

    [Fact]
    public async Task NothingAgedOut_DoesNotCallTheResolver()
    {
        var store = new FakeStore();
        var repo = new FakeRepository();

        await Sink(store, repo).RecordPassAsync(Pass(), default);

        Assert.Equal(1, store.AgedOutReads);
        Assert.Empty(repo.Calls);
        Assert.Empty(store.Hints!);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task RecheckSwitchedOff_NeverReadsAgedOutFindings(int days)
    {
        var store = new FakeStore { AgedOut = { Aged(Guid.NewGuid()) } };
        var repo = new FakeRepository();

        await Sink(store, repo, new WatchdogSettings { RecheckAgedOutFailedDays = days }).RecordPassAsync(Pass(), default);

        Assert.Equal(0, store.AgedOutReads);
        Assert.Empty(repo.Calls);
    }

    [Fact]
    public async Task RecheckDays_AreClampedToTheRetention()
    {
        var store = new FakeStore();

        await Sink(store, new FakeRepository(), new WatchdogSettings { RecheckAgedOutFailedDays = 500 })
            .RecordPassAsync(Pass(), default);

        Assert.Equal(180, store.AgedOutDays);
    }

    [Fact]
    public async Task FailedDegraded_NeverRechecks()
    {
        // A degraded signal resolves nothing, and that includes re-closing old findings.
        var store = new FakeStore { AgedOut = { Aged(Guid.NewGuid()) } };
        var repo = new FakeRepository();

        await Sink(store, repo).RecordPassAsync(Pass(new[] { WatchdogDegradedCodes.FailuresQuery }), default);

        Assert.Equal(0, store.AgedOutReads);
        Assert.Empty(store.Hints!);
    }

    [Fact]
    public async Task FailedPass_NeverRechecks()
    {
        var store = new FakeStore { AgedOut = { Aged(Guid.NewGuid()) } };

        await Sink(store, new FakeRepository()).RecordPassAsync(Pass(new[] { WatchdogDegradedCodes.HistoryQuery }), default);

        Assert.Equal(0, store.AgedOutReads);
    }

    [Fact]
    public async Task OpenFailedResolutionFails_FailedIsDegraded_AndTheRecheckDoesNotRun()
    {
        var openRun = Guid.NewGuid();
        var store = new FakeStore
        {
            Open = { new OpenWatchdogFinding($"FAILED|{openRun}", "FAILED", "StormVista", openRun) },
            AgedOut = { Aged(Guid.NewGuid()) }
        };
        var repo = new FakeRepository { ThrowWhen = ids => ids.Contains(openRun) };

        await Sink(store, repo).RecordPassAsync(Pass(), default);

        Assert.Contains(WatchdogSignals.Failed, store.Recorded!.SignalsDegraded);
        Assert.Equal(0, store.AgedOutReads);
        Assert.Empty(store.Hints!);
    }

    [Fact]
    public async Task RecheckReadFails_IsLoggedOnly_ThePassIsUntouched()
    {
        var store = new FakeStore { ThrowOnAgedOut = new InvalidOperationException("db gone") };

        await Sink(store, new FakeRepository()).RecordPassAsync(Pass(), default);

        var recorded = store.Recorded!;
        Assert.Equal(WatchdogPassStatus.Complete, recorded.Status);
        Assert.Contains(WatchdogSignals.Failed, recorded.SignalsChecked);
        Assert.Empty(recorded.SignalsDegraded);
        Assert.DoesNotContain(recorded.Findings, f => f.Signal == WatchdogSignals.Degraded);
        Assert.Empty(store.Hints!);
    }

    [Fact]
    public async Task RecheckResolveFails_IsLoggedOnly_ThePassIsUntouched()
    {
        var store = new FakeStore { AgedOut = { Aged(Guid.NewGuid()) } };
        var repo = new FakeRepository { ThrowWhen = _ => true };

        await Sink(store, repo).RecordPassAsync(Pass(), default);

        Assert.Equal(WatchdogPassStatus.Complete, store.Recorded!.Status);
        Assert.Contains(WatchdogSignals.Failed, store.Recorded.SignalsChecked);
        Assert.DoesNotContain(store.Recorded.Findings, f => f.Signal == WatchdogSignals.Degraded);
        Assert.Empty(store.Hints!);
    }

    [Fact]
    public async Task SlowRecheck_IsBoundedByTheResolutionBudget_AndThePassIsStillRecorded()
    {
        var aged = Guid.NewGuid();
        var store = new FakeStore { AgedOut = { Aged(aged) } };
        var repo = new FakeRepository { Healed = { aged }, DelayFor = _ => TimeSpan.FromSeconds(30) };
        var settings = new WatchdogSettings { PersistTimeoutSeconds = 2 };   // → 1s resolution budget

        var started = DateTime.UtcNow;
        await Sink(store, repo, settings).RecordPassAsync(Pass(), default);

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Equal(WatchdogPassStatus.Complete, store.Recorded!.Status);
        Assert.DoesNotContain(store.Recorded.Findings, f => f.Signal == WatchdogSignals.Degraded);
        Assert.Empty(store.Hints!);
    }

    [Fact]
    public async Task SlowOpenFindingsRead_PushesTheRecheckNoLaterThanHalfThePassBudget()
    {
        // The shared resolution deadline starts at the first resolution, AFTER the open-findings
        // read. The re-check runs on nearly every pass, so it must still end by half of
        // PersistTimeoutSeconds after the sink started, leaving the other half for the proc call.
        // 8s budget: open read takes 3s, so only ~1s remains before the halfway point (4s).
        var aged = Guid.NewGuid();
        var store = new FakeStore { OpenDelay = TimeSpan.FromSeconds(3), AgedOut = { Aged(aged) } };
        var repo = new FakeRepository { Healed = { aged }, DelayFor = _ => TimeSpan.FromSeconds(30) };

        var started = DateTime.UtcNow;
        await Sink(store, repo, new WatchdogSettings { PersistTimeoutSeconds = 8 }).RecordPassAsync(Pass(), default);
        var elapsed = DateTime.UtcNow - started;

        Assert.True(elapsed < TimeSpan.FromSeconds(5.5), $"took {elapsed.TotalSeconds:F1}s; the re-check ran past halfway");
        Assert.Equal(WatchdogPassStatus.Complete, store.Recorded!.Status);
        Assert.Empty(store.Hints!);
    }

    [Fact]
    public async Task Recheck_GetsAtMostAQuarterOfThePassBudget()
    {
        // 8s budget: the shared resolution budget is 4s, but the re-check alone is capped at 2s.
        var aged = Guid.NewGuid();
        var store = new FakeStore { AgedOut = { Aged(aged) } };
        var repo = new FakeRepository { Healed = { aged }, DelayFor = _ => TimeSpan.FromSeconds(30) };

        var started = DateTime.UtcNow;
        await Sink(store, repo, new WatchdogSettings { PersistTimeoutSeconds = 8 }).RecordPassAsync(Pass(), default);
        var elapsed = DateTime.UtcNow - started;

        Assert.True(elapsed < TimeSpan.FromSeconds(3.5), $"took {elapsed.TotalSeconds:F1}s; expected the 2s cap");
        Assert.Equal(WatchdogPassStatus.Complete, store.Recorded!.Status);
    }

    [Fact]
    public async Task OpenAndAgedOut_AreResolvedSeparately_OpenFirst_AndBothHinted()
    {
        var openRun = Guid.NewGuid();
        var agedRun = Guid.NewGuid();
        var store = new FakeStore
        {
            Open = { new OpenWatchdogFinding($"FAILED|{openRun}", "FAILED", "StormVista", openRun) },
            AgedOut = { Aged(agedRun) }
        };
        var repo = new FakeRepository { Healed = { openRun, agedRun } };

        await Sink(store, repo).RecordPassAsync(Pass(), default);

        Assert.Equal(2, repo.Calls.Count);
        Assert.Equal(new[] { openRun }, repo.Calls[0]);
        Assert.Equal(new[] { agedRun }, repo.Calls[1]);
        Assert.Equal(WatchdogResolutionReasons.SelfHealed,
            Assert.Single(store.Hints!, h => h.FindingKey == $"FAILED|{openRun}").ResolutionReason);
        Assert.Equal(WatchdogResolutionReasons.LoadedLater,
            Assert.Single(store.Hints!, h => h.FindingKey == $"FAILED|{agedRun}").ResolutionReason);
        Assert.Equal($"FAILED|{agedRun}", store.Hints!.Last().FindingKey);   // LoadedLater goes last
    }

    // ---------------------------------------------------------------- mapper ------

    private static RecentFailuresResult Resolution(IEnumerable<Guid> failures, IEnumerable<Guid> healed) => new(
        failures.Select(id => new RecentFailure(id, "L", DateTime.Now, 1, 1, 1)).ToList(),
        healed.Select(id => new RecentFailure(id, "L", DateTime.Now, 1, 1, 0)).ToList());

    [Fact]
    public void Mapper_HintsOnlyHealedRuns()
    {
        var healed = Guid.NewGuid();
        var broken = Guid.NewGuid();
        var unknown = Guid.NewGuid();   // the resolver did not return it at all

        var hints = WatchdogFindingMapper.BuildLoadedLaterHints(
            new[] { Aged(healed), Aged(broken), Aged(unknown) },
            Array.Empty<WatchdogFindingRow>(),
            Resolution(new[] { broken }, new[] { healed }));

        var hint = Assert.Single(hints);
        Assert.Equal($"FAILED|{healed}", hint.FindingKey);
        Assert.Equal("LoadedLater", hint.ResolutionReason);
    }

    [Fact]
    public void Mapper_NoResolution_NoHints()
    {
        Assert.Empty(WatchdogFindingMapper.BuildLoadedLaterHints(
            new[] { Aged(Guid.NewGuid()) }, Array.Empty<WatchdogFindingRow>(), null));
    }

    [Fact]
    public void Mapper_RunInBothLists_StillBrokenWins()
    {
        var id = Guid.NewGuid();
        Assert.Empty(WatchdogFindingMapper.BuildLoadedLaterHints(
            new[] { Aged(id) }, Array.Empty<WatchdogFindingRow>(), Resolution(new[] { id }, new[] { id })));
    }

    [Fact]
    public void Mapper_KeyDetectedThisPass_IsNotHinted()
    {
        var id = Guid.NewGuid();
        var current = new[] { new WatchdogFindingRow($"failed|{id}".ToUpperInvariant(), "FAILED", "L", id, "Warning", "s", "{}", false) };

        Assert.Empty(WatchdogFindingMapper.BuildLoadedLaterHints(
            new[] { Aged(id) }, current, Resolution(Array.Empty<Guid>(), new[] { id })));
    }

    [Fact]
    public void Mapper_DuplicateKeys_OneHint()
    {
        var id = Guid.NewGuid();
        var hints = WatchdogFindingMapper.BuildLoadedLaterHints(
            new[] { Aged(id), new AgedOutFailedFinding($"FAILED|{id}".ToUpperInvariant(), id) },
            Array.Empty<WatchdogFindingRow>(),
            Resolution(Array.Empty<Guid>(), new[] { id }));

        Assert.Single(hints);
    }

    [Fact]
    public void Resolver_AcceptsOneAggregatedSuccessPerDisplay_WithNoKey()
    {
        // The repository now returns the LATEST success per display with WorkUnitKey empty.
        var run = Guid.NewGuid();
        var failedAt = new DateTime(2026, 12, 5, 12, 24, 53, DateTimeKind.Utc);
        var candidate = new FailedRunCandidate(run, "StormVista", failedAt, 2, 4);
        var failed = new[]
        {
            new FailedWorkUnit(run, "StormVista", "sv:a:run=845a", "Regional a 20261204 12z pw_cdd regiso", failedAt),
            new FailedWorkUnit(run, "StormVista", "sv:b:run=845a", "Regional b 20261204 12z pw_cdd regiso", failedAt)
        };
        var later = new DateTime(2026, 12, 9, 22, 27, 20, DateTimeKind.Utc);

        var bothLoaded = WatchdogFailureResolver.Resolve(new[] { candidate }, failed, new[]
        {
            new SuccessfulWorkUnit("StormVista", string.Empty, "Regional a 20261204 12z pw_cdd regiso", later),
            new SuccessfulWorkUnit("StormVista", string.Empty, "Regional b 20261204 12z pw_cdd regiso", later)
        });
        var oneLoaded = WatchdogFailureResolver.Resolve(new[] { candidate }, failed, new[]
        {
            new SuccessfulWorkUnit("StormVista", string.Empty, "Regional a 20261204 12z pw_cdd regiso", later)
        });

        Assert.Equal(run, Assert.Single(bothLoaded.Suppressed).RunId);
        Assert.Equal(1, Assert.Single(oneLoaded.Failures).UnresolvedUnits);
    }

    // ------------------------------------------------------------------- SQL ------

    [Fact]
    public void AgedOutSql_ReadsOnlyFailedAgedOutRowsWithARun_InTheWindow()
    {
        var sql = SqlWatchdogFindingStore.AgedOutFailedSql;
        // Capped, newest first: each run id becomes one SQL parameter downstream (limit ~2,100).
        Assert.Contains($"SELECT TOP ({SqlWatchdogFindingStore.MaxAgedOutFailedRechecked}) FindingKey, RunId", sql);
        Assert.InRange(SqlWatchdogFindingStore.MaxAgedOutFailedRechecked, 1, 1000);
        Assert.Contains("ORDER BY ResolvedAtUtc DESC", sql);
        Assert.Contains("FROM core.WatchdogFinding", sql);
        Assert.Contains("Signal = 'FAILED'", sql);
        Assert.Contains("ResolutionReason = 'AgedOutUnresolved'", sql);
        Assert.Contains("RunId IS NOT NULL", sql);
        Assert.Contains("ResolvedAtUtc >= DATEADD(DAY, -@Days, SYSUTCDATETIME())", sql);
    }

    [Fact]
    public void LaterSuccessesSql_IsBoundedByLoadLogId_RestrictedToFailedDisplays_AndAggregated()
    {
        var sql = SqlWatchdogRepository.LaterSuccessesSql(3);

        Assert.Contains("WHERE RunId IN (@r0, @r1, @r2)", sql);
        Assert.Contains("s.LoadLogId > @MinLoadLogId", sql);
        Assert.Contains("s.StartedAtUtc > @EarliestFailure", sql);
        Assert.Contains("s.IsComplete = 1", sql);
        Assert.Contains("f.IsComplete = 0", sql);
        Assert.Contains("f.WorkUnitDisplay = s.WorkUnitDisplay", sql);
        // Exact spellings stay apart (the CI collation would merge 'X' and 'X '), and blank or
        // NULL displays never come back, so a NULL-display failure can never be resolved.
        Assert.Contains("GROUP BY s.LoaderId, s.WorkUnitDisplay COLLATE Latin1_General_BIN2", sql);
        Assert.Contains("s.WorkUnitDisplay COLLATE Latin1_General_BIN2 AS WorkUnitDisplay", sql);
        Assert.Contains("s.WorkUnitDisplay <> N''", sql);
        Assert.DoesNotContain("WorkUnitKey", sql);   // resolution never matches on the key
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlWatchdogRepository.LaterSuccessesSql(0));
    }

    // ------------------------------------------------------- 007 / 008 contract ------

    private static string RepoFile(params string[] parts) =>
        Path.Combine(new[] { AppContext.BaseDirectory, "..", "..", "..", "..", ".." }.Concat(parts).ToArray());

    private static string Sql(string file) =>
        File.ReadAllText(RepoFile("sql", "Core", file)).Replace("\r\n", "\n");

    [Fact]
    public void Sql007_ReasonCheck_AllowsExactlyTheKnownReasons_InTheTableAndInTheReapplyBlock()
    {
        var expected = new SortedSet<string>(
            typeof(WatchdogResolutionReasons).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsLiteral)
                .Select(f => (string)f.GetRawConstantValue()!),
            StringComparer.Ordinal);
        Assert.Contains("LoadedLater", expected);

        var lists = Regex.Matches(Sql("007_CreateWatchdogFindings.sql"),
            @"CK_WatchdogFinding_ResolutionReason\s+CHECK\s*\(\s*ResolutionReason\s+IS\s+NULL\s+OR\s+ResolutionReason\s+IN\s*\((?<l>[^)]*)\)",
            RegexOptions.IgnoreCase);

        Assert.Equal(2, lists.Count);   // CREATE TABLE + the re-apply block
        foreach (Match m in lists)
        {
            var reasons = new SortedSet<string>(
                Regex.Matches(m.Groups["l"].Value, "'([^']+)'").Select(c => c.Groups[1].Value),
                StringComparer.Ordinal);
            Assert.Equal(expected, reasons);
        }

        // Every reason fits VARCHAR(20) (the column and the hint TVP).
        Assert.All(expected, r => Assert.True(r.Length <= 20, $"{r} is longer than VARCHAR(20)"));
    }

    [Theory]
    [InlineData("007_CreateWatchdogFindings.sql")]
    [InlineData("008_WatchdogDataVolume.sql")]
    public void Proc_Step2e_ReclosesOnlyAgedOutFailed_WhenFailedWasChecked_BeforeStep3to5(string file)
    {
        var sql = Sql(file);
        var step = Regex.Match(sql,
            @"UPDATE w\s+SET ResolvedAtUtc\s*=\s*@Now,\s*ResolvedPassId\s*=\s*@PassId,\s*ResolutionReason\s*=\s*'LoadedLater'.*?;",
            RegexOptions.Singleline);
        Assert.True(step.Success, $"step 2e not found in {file}");

        var text = step.Value;
        Assert.Contains("JOIN @ResolvedHints AS h ON h.FindingKey = w.FindingKey", text);
        Assert.Contains("JOIN @Checked AS c ON c.Signal = w.Signal", text);
        Assert.Contains("w.Signal = 'FAILED'", text);
        Assert.Contains("w.ResolvedAtUtc IS NOT NULL", text);
        Assert.Contains("w.ResolutionReason = 'AgedOutUnresolved'", text);
        Assert.Contains("h.ResolutionReason = 'LoadedLater'", text);
        Assert.Contains("FROM @Findings AS f", text);
        Assert.Contains("'$.agedOutAtUtc'", text);
        Assert.Contains("'$.agedOutPassId', w.ResolvedPassId", text);

        // Before 3-5, so a row closed THIS pass is still open when 2e runs.
        Assert.True(step.Index < sql.IndexOf("-- 3-5. Close open findings", StringComparison.Ordinal));

        // Guarded on the CHECK already allowing LoadedLater, directly in front of the UPDATE:
        // without it, this proc on the old CHECK would fail every pass's transaction.
        var guard = Regex.Match(sql,
            @"IF \(EXISTS \(\s*SELECT 1\s+FROM sys\.check_constraints\s+WHERE parent_object_id = OBJECT_ID\(N'core\.WatchdogFinding'\)\s+AND name = N'CK_WatchdogFinding_ResolutionReason'\s+AND definition LIKE N'%LoadedLater%'\s*\)\)\s*BEGIN\s*UPDATE w\b",
            RegexOptions.Singleline);
        Assert.True(guard.Success, $"step 2e's CHECK guard not found in {file}");
        Assert.True(guard.Index < step.Index && step.Index < guard.Index + guard.Length);
    }

    [Theory]
    [InlineData("007_CreateWatchdogFindings.sql")]
    [InlineData("008_WatchdogDataVolume.sql")]
    [InlineData("tests/007_WatchdogFindings.Tests.sql")]
    public void Script_StartsWithItsUseStatement(string file)
    {
        var lines = Sql(file).TrimStart('﻿').Split('\n');
        Assert.Equal("USE [DataLoaderPlatform];", lines[0]);
        Assert.Equal("GO", lines[1]);
    }
}
