using DataLoader.Core.Abstractions;
using DataLoader.Core.Notifications;
using DataLoader.Core.Persistence;
using DataLoader.Core.Watchdog;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// Post-run chain failures (core.usp_RunAdditionalProcesses), reported like other failures
/// (2026-12-01). Until then a failed chain reached nobody. Criterion's Mako merge failed on
/// every run from 2026-11-27, and so did EOX's step 1, and neither the failure email nor
/// the watchdog said so.
/// </summary>
public class AdditionalProcessFailureTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0);

    private static AddProcAttempt Attempt(int step, int minutes, AddProcOutcome outcome, string loader = "Criterion",
        string proc = "Mako.dlp.merge_criterion_financial", string? error = null) =>
        new(step, loader, proc, T0.AddMinutes(minutes), outcome, error, Guid.NewGuid());

    // ============================================================ evaluator

    [Fact]
    public void AStepWithOnlySuccesses_IsNotReported()
    {
        var result = WatchdogAddProcEvaluator.Evaluate(new[]
        {
            Attempt(1, 0, AddProcOutcome.Succeeded), Attempt(1, 60, AddProcOutcome.Succeeded)
        });

        Assert.Empty(result);
    }

    [Fact]
    public void AFailureWithNoLaterSuccess_IsUnresolved_AndCountsEveryFailedAttempt()
    {
        var result = WatchdogAddProcEvaluator.Evaluate(new[]
        {
            Attempt(19, 0, AddProcOutcome.Failed, "EOX", "EOX.arm.wti_1st_line_code", "Msg 2627: PK_ARM_CrudeOil"),
            Attempt(19, 60, AddProcOutcome.Failed, "EOX", "EOX.arm.wti_1st_line_code", "Msg 2627: newest")
        });

        var f = Assert.Single(result);
        Assert.False(f.Healed);
        Assert.Equal(2, f.FailedAttempts);
        Assert.Equal(T0.AddMinutes(60), f.LastFailedCentral);
        Assert.Equal("Msg 2627: newest", f.LastError);
    }

    [Fact]
    public void ALaterSuccess_HealsIt()
    {
        var f = Assert.Single(WatchdogAddProcEvaluator.Evaluate(new[]
        {
            Attempt(23, 0, AddProcOutcome.Aborted), Attempt(23, 60, AddProcOutcome.Succeeded)
        }));

        Assert.True(f.Healed);
        Assert.Equal(T0.AddMinutes(60), f.LastSucceededCentral);
    }

    [Fact]
    public void FailingAgainAfterHealing_IsUnresolved()
    {
        // Only the NEWEST failure counts: an earlier recovery does not excuse a new break.
        var f = Assert.Single(WatchdogAddProcEvaluator.Evaluate(new[]
        {
            Attempt(1, 0, AddProcOutcome.Failed),
            Attempt(1, 60, AddProcOutcome.Succeeded),
            Attempt(1, 120, AddProcOutcome.Failed)
        }));

        Assert.False(f.Healed);
    }

    [Fact]
    public void AnAbortedAttempt_CountsAsAFailure()
    {
        // Every Criterion run under the pre-2026-12-01 proc: no outcome recorded at all.
        var f = Assert.Single(WatchdogAddProcEvaluator.Evaluate(new[] { Attempt(12, 0, AddProcOutcome.Aborted) }));

        Assert.Equal(AddProcOutcome.Aborted, f.LastOutcome);
        Assert.False(f.Healed);
    }

    [Fact]
    public void TheSameProcUnderTwoLoaders_IsTwoIndependentSteps()
    {
        // Mako.paragon.process_product_curves_loader is steps 11 (CME), 23 (EvolutionMarkets), 29 (ICE).
        const string proc = "Mako.paragon.process_product_curves_loader";
        var result = WatchdogAddProcEvaluator.Evaluate(new[]
        {
            Attempt(11, 0, AddProcOutcome.Failed, "CME", proc),
            Attempt(29, 0, AddProcOutcome.Failed, "ICE", proc),
            Attempt(29, 60, AddProcOutcome.Succeeded, "ICE", proc)
        });

        Assert.Equal(2, result.Count);
        Assert.False(result.Single(r => r.StepId == 11).Healed);
        Assert.True(result.Single(r => r.StepId == 29).Healed);
    }

    // ============================================================ report + mapper

    private static AddProcFailure Unhealed(string error = "Msg 547, Line 300, Procedure DLP.merge_criterion_financial: FK violation") =>
        new(12, "Criterion", "Mako.dlp.merge_criterion_financial", 66, T0, AddProcOutcome.Failed, error, Guid.NewGuid(), null);

    private static AddProcFailure HealedOne() =>
        new(23, "EvolutionMarkets", "Mako.paragon.process_product_curves_loader", 1, T0, AddProcOutcome.Aborted, null,
            Guid.NewGuid(), T0.AddHours(1));

    [Fact]
    public void Report_EmailsOnlyUnhealedSteps()
    {
        var report = new WatchdogReport { HostName = "H", GeneratedAtCentral = T0 }
            .WithAddProcFailures(new[] { Unhealed(), HealedOne() });

        Assert.True(report.ShouldNotify);
        var f = Assert.Single(report.AddProcFailures);
        Assert.Equal(12, f.StepId);

        var msg = report.BuildMessage();
        Assert.Contains("1 post-run step failing", msg.Subject);
        Assert.Contains("POST-RUN STEPS FAILING", msg.Body);
        Assert.Contains("Criterion step 12 (Mako.dlp.merge_criterion_financial): 66 failed attempts", msg.Body);
        Assert.Contains("Msg 547", msg.Body);
        Assert.DoesNotContain("EvolutionMarkets", msg.Body);
    }

    [Fact]
    public void Report_OnlyHealedSteps_SendsNothing()
    {
        var report = new WatchdogReport { HostName = "H" }.WithAddProcFailures(new[] { HealedOne() });

        Assert.False(report.ShouldNotify);
    }

    [Fact]
    public void Report_OtherWithCopies_KeepTheAddProcFailures()
    {
        // WatchdogReport.Copy must list every init-only member, or a later With* drops it.
        var report = new WatchdogReport { HostName = "H" }
            .WithAddProcFailures(new[] { Unhealed() })
            .WithPersistenceWarning("Findings were NOT persisted: x")
            .WithVolumeAnomalies(Array.Empty<VolumeAnomaly>());

        Assert.Single(report.AddProcFailures);
    }

    [Fact]
    public void AddProcLine_AnAbortIsNamedAsSuch_AndTheErrorIsRedactedAndCut()
    {
        var aborted = Unhealed() with { LastOutcome = AddProcOutcome.Aborted, LastError = null };
        Assert.Contains("aborted without recording an error", WatchdogReport.AddProcLine(aborted));

        var leaky = Unhealed("password=hunter2 " + new string('x', 500));
        var line = WatchdogReport.AddProcLine(leaky);
        Assert.DoesNotContain("hunter2", line);
        Assert.True(line.Length < 450, $"line was {line.Length} chars");
    }

    [Fact]
    public void Mapper_OneFindingPerStep_UnhealedIsWarning_HealedIsSuppressedInfo()
    {
        var settings = new WatchdogSettings();
        settings.Loaders["criterion"] = new WatchdogLoaderSettings { MaxGapHours = 2 };   // config spelling wins

        var rows = WatchdogFindingMapper.BuildFindings(
            new WatchdogReport(), Array.Empty<RecentFailure>(), Array.Empty<DegradedCheck>(), settings,
            addProcFailures: new[] { Unhealed(), HealedOne() });

        var open = rows.Single(r => r.FindingKey == "ADDPROC_FAILED|criterion|12");
        Assert.Equal(WatchdogSignals.AddProcFailed, open.Signal);
        Assert.Equal("criterion", open.LoaderName);
        Assert.Equal(WatchdogFindingMapper.SeverityWarning, open.Severity);
        Assert.False(open.IsSuppressed);
        Assert.NotNull(open.RunId);
        Assert.Contains("\"stepId\":12", open.DetailJson);

        var healed = rows.Single(r => r.FindingKey == "ADDPROC_FAILED|EvolutionMarkets|23");
        Assert.True(healed.IsSuppressed);
        Assert.Equal(WatchdogFindingMapper.SeverityInfo, healed.Severity);
    }

    [Fact]
    public void RepositorySql_ClassifiesAnAbortOnlyWhenTheRunHasClosed()
    {
        // The only place the outcome rules are written down; pinned so nobody "simplifies" an
        // open run's in-progress step into an abort.
        var sql = SqlWatchdogRepository.AddProcAttemptsSql;
        Assert.Contains("l.EndTime IS NULL AND lr.CompletedAtUtc IS NOT NULL", sql);
        Assert.Contains("DATEADD(hour, -@LookbackHours, @NowCentral)", sql);
    }

    // ============================================================ runner

    private sealed class Repo : IWatchdogRepository
    {
        public List<AddProcAttempt> Attempts = new();
        public Exception? ThrowOnAddProc;

        public Task<IReadOnlyList<LoaderLastRun>> GetLastRunsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LoaderLastRun>>(new[] { new LoaderLastRun("Platts", DateTime.Now.AddHours(-1)) });
        public Task<IReadOnlyList<StuckRun>> GetStuckRunsAsync(int h, int d, string? host, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StuckRun>>(Array.Empty<StuckRun>());
        public Task<RecentFailuresResult> GetRecentFailuresAsync(int h, DateTime n, bool s, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>()));
        public Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>()));
        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DailyVolume>>(Array.Empty<DailyVolume>());
        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<VolumeLoaderDay>>(Array.Empty<VolumeLoaderDay>());

        public Task<IReadOnlyList<AddProcAttempt>> GetAddProcAttemptsAsync(int lookbackHours, DateTime nowCentral, CancellationToken ct) =>
            ThrowOnAddProc is not null
                ? Task.FromException<IReadOnlyList<AddProcAttempt>>(ThrowOnAddProc)
                : Task.FromResult<IReadOnlyList<AddProcAttempt>>(Attempts);
    }

    private sealed class Sink : IWatchdogFindingSink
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

    /// <summary>Attempts are at T0..T0+60min; the pass runs at T0+90min Central unless told otherwise.</summary>
    private static WatchdogRunner Runner(Repo repo, Notifier notifier, Sink sink, DateTime? nowCentral = null)
    {
        var settings = new WatchdogSettings();
        settings.Loaders["Platts"] = new WatchdogLoaderSettings { MaxGapHours = 31 };
        return new WatchdogRunner(repo, notifier, sink, Options.Create(settings), NullLogger<WatchdogRunner>.Instance)
        {
            CentralClock = () => nowCentral ?? T0.AddMinutes(90)
        };
    }

    [Fact]
    public async Task Runner_AStaleUnhealedStep_StaysOpenButIsNotEmailedAgain()
    {
        // A DAILY loader's step failed 20h ago and its next run has not happened yet. The
        // finding must stay open (persisted, not suppressed) so it neither ages out nor
        // reopens tomorrow, but it is not re-mailed every hour: the email follows
        // ReportRecentFailureHours, like FAILED.
        var repo = new Repo { Attempts = { Attempt(19, 0, AddProcOutcome.Failed, "EOX", "EOX.arm.wti_1st_line_code") } };
        var notifier = new Notifier();
        var sink = new Sink();

        await Runner(repo, notifier, sink, nowCentral: T0.AddHours(20)).RunAsync(default);

        Assert.False(Assert.Single(notifier.Payloads).ShouldNotify);
        Assert.Contains(Assert.Single(sink.Passes).Findings,
            f => f.FindingKey == "ADDPROC_FAILED|EOX|19" && !f.IsSuppressed);
    }

    [Fact]
    public async Task Runner_AFailingStep_IsEmailedAndPersisted_AndExitsZero()
    {
        var repo = new Repo { Attempts = { Attempt(12, 0, AddProcOutcome.Aborted), Attempt(12, 60, AddProcOutcome.Aborted) } };
        var notifier = new Notifier();
        var sink = new Sink();

        var exit = await Runner(repo, notifier, sink).RunAsync(default);

        Assert.Equal(0, exit);   // finding a problem is the job working
        var report = Assert.IsType<WatchdogReport>(Assert.Single(notifier.Payloads));
        Assert.True(report.ShouldNotify);
        Assert.Single(report.AddProcFailures);

        var pass = Assert.Single(sink.Passes);
        Assert.Contains(WatchdogSignals.AddProcFailed, pass.SignalsChecked);
        Assert.Contains(pass.Findings, f => f.FindingKey == "ADDPROC_FAILED|Criterion|12" && !f.IsSuppressed);
    }

    [Fact]
    public async Task Runner_AHealedStep_IsPersistedSuppressed_AndNotEmailed()
    {
        var repo = new Repo { Attempts = { Attempt(12, 0, AddProcOutcome.Failed), Attempt(12, 60, AddProcOutcome.Succeeded) } };
        var notifier = new Notifier();
        var sink = new Sink();

        await Runner(repo, notifier, sink).RunAsync(default);

        Assert.False(Assert.Single(notifier.Payloads).ShouldNotify);
        Assert.Contains(Assert.Single(sink.Passes).Findings,
            f => f.FindingKey == "ADDPROC_FAILED|Criterion|12" && f.IsSuppressed);
    }

    [Fact]
    public async Task Runner_AFailedRead_DegradesOnlyAddProcFailed()
    {
        // A degraded signal never closes anything: open ADDPROC_FAILED findings must survive a
        // pass that could not read the log.
        var repo = new Repo { ThrowOnAddProc = new InvalidOperationException("Invalid object name 'core.AdditionalProcesses_Log'") };
        var notifier = new Notifier();
        var sink = new Sink();

        var exit = await Runner(repo, notifier, sink).RunAsync(default);

        Assert.Equal(0, exit);
        var pass = Assert.Single(sink.Passes);
        Assert.Equal(new[] { WatchdogSignals.AddProcFailed }, pass.SignalsDegraded);
        Assert.DoesNotContain(WatchdogSignals.AddProcFailed, pass.SignalsChecked);
        Assert.Contains(WatchdogSignals.Failed, pass.SignalsChecked);
        Assert.Contains(pass.Findings, f => f.FindingKey == "DEGRADED|ADDPROC_QUERY");
        Assert.True(Assert.Single(notifier.Payloads).ShouldNotify);   // COULD NOT CHECK is emailed
    }

    // ============================================================ in-process failure email

    private static RunFailureReport HostReport(IReadOnlyList<LoaderRunResult> results, params AdditionalProcessFailure[] postRun) => new()
    {
        HostName = "ARMH-OPSDB01",
        RunId = Guid.NewGuid(),
        StartedAtUtc = T0,
        CompletedAtUtc = T0.AddMinutes(2),
        Results = results,
        PostRunFailures = postRun
    };

    private static AdditionalProcessFailure ChainFailure(string loader = "Criterion") =>
        new(loader, $"core.usp_RunAdditionalProcesses: 1 of 2 post-run step(s) failed for {loader}. " +
                    "First: Mako.dlp.merge_criterion_financial: Msg 547, Line 300: FK violation",
            TimeSpan.FromSeconds(46));

    [Fact]
    public void FailureEmail_ChainOnly_NamesThePostRunFailureInTheSubjectAndBody()
    {
        var report = HostReport(new[] { new LoaderRunResult { LoaderId = "Criterion", Success = true } }, ChainFailure());

        Assert.True(report.ShouldNotify);
        var msg = report.BuildMessage();
        Assert.StartsWith("FAILED: post-run processing for Criterion on ARMH-OPSDB01 — core.usp_RunAdditionalProcesses: 1 of 2",
            msg.Subject);
        Assert.Contains("Post-run processing (core.usp_RunAdditionalProcesses)", msg.Body);
        Assert.Contains("FAIL Criterion after 00:00:46", msg.Body);
        Assert.Contains("Msg 547", msg.Body);
        Assert.Contains(@"Log\Criterion.log", msg.Body);   // one loader involved → its own log
    }

    [Fact]
    public void FailureEmail_LoadFailureKeepsItsSubject_AndTheChainFailureIsInTheBody()
    {
        var report = HostReport(new[] { LoaderRunResult.Failed("EOX", "boom", TimeSpan.Zero) }, ChainFailure("EOX"));

        var msg = report.BuildMessage();
        Assert.StartsWith("FAILED: EOX on ARMH-OPSDB01", msg.Subject);
        Assert.Contains("Post-run processing", msg.Body);
    }

    [Fact]
    public void FailureEmail_SeveralChains_CountsThem()
    {
        var report = HostReport(Array.Empty<LoaderRunResult>(), ChainFailure("Criterion"), ChainFailure("EOX"));

        Assert.Equal("FAILED: post-run processing for 2 loaders on ARMH-OPSDB01", report.BuildMessage().Subject);
    }

    [Fact]
    public void FailureEmail_NoChainFailure_IsUnchanged()
    {
        var report = HostReport(new[] { new LoaderRunResult { LoaderId = "Criterion", Success = true } });

        Assert.False(report.ShouldNotify);
    }
}
