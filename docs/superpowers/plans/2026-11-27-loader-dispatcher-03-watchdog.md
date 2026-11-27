# Loader Dispatcher, Plan 3: Watchdog signals Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The hourly watchdog reports a stopped dispatcher (`DISPATCHER_SILENT`) and every dispatch that went wrong (`DISPATCH_FAILED`), persists both through the existing findings sink, emails them, and changes nothing while the dispatcher is off or has never run.

**Architecture:** A new read-only repository (`IDispatcherWatchRepository`, inline SELECTs over `core.DispatcherPass` / `core.LoaderRunRequest`) returns one snapshot per pass. A pure evaluator turns it into one silence finding and a list of dispatch events, each already marked "healed" when a later launch of the same loader (or a later clean pass) succeeded. The runner, mapper, report and sink gain the two signals the same way `DATA_VOLUME` was added: opt-in, never in `WatchdogSignals.All`, so a pass with the dispatcher off is byte-for-byte unchanged.

**Tech Stack:** .NET 8, C#, xUnit, Microsoft.Data.SqlClient. No new SQL objects: `sql/Core/007`/`008` already allow both signals and close them (Plan 1).

**Spec:** `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md` — B §5 (signals), A.8 (heartbeat), A.9 (closing rules), B §8 tests 15 and 16.

---

## Rules for every task

- Branch `feature/loader-dispatcher`. Never write to `ARMH-OPSDB01`; ignore the DEV database. Nothing in this plan needs a database.
- 🔒 Do NOT name a PowerShell or bash helper after an alias (`R`, `Rd`, `ls`, `cat`, …). It has destroyed files in this repo before.
- Tests: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter <Name>`; Task 9 runs the whole solution (Core and Host changed).
- Commit after each task with the message shown, ending with the `Co-Authored-By` line the controller gives you.
- Keep CRLF line endings (the repo's files are CRLF). Edit with the Edit tool, never `sed -i`.

## Decisions this plan makes (from the spec, made concrete)

| Topic | Decision |
|---|---|
| Gate | Signals are active only when `Platform:Dispatcher:Enabled` is true **and** `core.DispatcherPass` has at least one row. If the tables or the `LaunchRecordedAt` column do not exist yet, the gate reads "no passes" (SQL ships before the release, but this keeps a missed step quiet instead of degrading every pass). |
| Not active | No query beyond the existence check, neither signal in `SignalsChecked`/`SignalsDegraded`, nothing emailed: test 16. |
| `DISPATCHER_SILENT` | One finding, key `DISPATCHER_SILENT`, Warning (spec). Raised when no pass has ever completed, the last completed pass is more than `SilentAfterMinutes` (15) old, or the oldest Queued request is more than `QueuedTooLongMinutes` (15) old. Closes `NotDetected` (007 already does). |
| `DISPATCH_FAILED` | One finding per request, key `DISPATCH_FAILED|<RequestId>`, or per pass, key `DISPATCH_FAILED|pass:<PassId>`. `RunId` NULL. Seven kinds, all in the last `ReportWindowHours` (2): **Killed** (`KilledAt` set), **RequestFailed** (status 4), **SlotMissed** (status 3 with the "missed, outside the grace window" Detail), **LaunchLost** (status 2, `LaunchRecordedAt` NULL, claimed more than `LaunchLostAfterMinutes` (10) ago), **NoProcessStartTime** (launched with a pid but no `ProcessStartedAt`, so the run-deadline kill cannot act), **PassUnfinished** (`CompletedAt` NULL, started more than `SilentAfterMinutes` ago), **PassError** (completed with `ErrorText`). |
| Healed | A request event is healed when a LATER request for the same loader was Started with its launch recorded, not killed, and (if it has a pid) with a process start time. A pass event is healed when a later pass completed without `ErrorText`. Healed events are persisted as suppressed (Info, inserted already `SelfHealed`, or closing an open one as `SelfHealed`, exactly like FAILED) and are not emailed. |
| Leaving the window | The sink asks the repository, with no window, whether each open `DISPATCH_FAILED` finding that was not re-detected healed: hint `SelfHealed`, else `AgedOutUnresolved`. If that read fails, `DISPATCH_FAILED` is degraded for the pass (`DEGRADED|DISPATCH_RESOLUTION`) and nothing closes, as for FAILED. |
| Switched off | `Platform:Dispatcher:Enabled = false` with dispatcher findings still open: the sink declares both signals checked for that pass so they close (`DISPATCHER_SILENT` → `NotDetected`, `DISPATCH_FAILED` → hint as above). Zero passes is NOT "switched off": it only happens before the dispatcher ever ran. |
| Query failure | `DEGRADED|DISPATCHER_QUERY`, both signals degraded, emailed under COULD NOT CHECK (the dispatcher signals are emailed; there is no `Notify` switch). |
| Email | A `DISPATCHER` section after OVERDUE; subject parts `dispatcher silent` and `N dispatch failure(s)`. |
| Settings | `Platform:Watchdog:Dispatcher` (`SilentAfterMinutes` 15, `QueuedTooLongMinutes` 15, `LaunchLostAfterMinutes` 10, `ReportWindowHours` 2), clamped rather than validated: a typo can widen or narrow a threshold but never switch the signal off. |

## File structure

| File | Responsibility |
|---|---|
| `src/DataLoader.Core/Watchdog/WatchdogModels.cs` (modify) | Signal constants, degraded codes, `WatchdogPassRecord.DispatcherSwitchedOff` |
| `src/DataLoader.Core/Watchdog/WatchdogSettings.cs` (modify) | `WatchdogDispatcherSettings` |
| `src/DataLoader.Core/Watchdog/WatchdogDispatcherModels.cs` (create) | Snapshot, event, silence, result, resolution records |
| `src/DataLoader.Core/Watchdog/WatchdogDispatcherEvaluator.cs` (create) | Pure: snapshot → result |
| `src/DataLoader.Core/Watchdog/WatchdogFindingMapper.cs` (modify) | Keys, rows, `ComputeSignals` overload, hints |
| `src/DataLoader.Core/Watchdog/WatchdogReport.cs` (modify) | Email section, subject, `ShouldNotify`, `WithDispatcher` |
| `src/DataLoader.Core/Watchdog/IDispatcherWatchRepository.cs` (create) | Read interface |
| `src/DataLoader.Core/Watchdog/SqlDispatcherWatchRepository.cs` (create) | Inline SELECTs |
| `src/DataLoader.Core/Watchdog/WatchdogRunner.cs` (modify) | Gate, read, evaluate, email, persist |
| `src/DataLoader.Core/Watchdog/WatchdogFindingSink.cs` (modify) | Resolution hints, switched-off leftovers, carry-forward |
| `src/DataLoader.Host/Program.cs`, `appsettings.json` (modify) | DI and config |
| Tests (create) | `WatchdogDispatcherEvaluatorTests`, `WatchdogDispatcherMapperTests`, `WatchdogDispatcherReportTests`, `SqlDispatcherWatchRepositoryContractTests`, `WatchdogDispatcherRunnerTests`, `WatchdogDispatcherSinkTests` in `tests/DataLoader.Core.Tests/`; one test in `tests/DataLoader.Host.Tests/BuildServiceProviderTests.cs` |
| Docs (modify) | `docs/runbooks/watchdog-findings.md`, `CLAUDE.md`, plan index |

---

### Task 1: Contract — signals, codes, settings, models

**Files:**
- Modify: `src/DataLoader.Core/Watchdog/WatchdogModels.cs`
- Modify: `src/DataLoader.Core/Watchdog/WatchdogSettings.cs`
- Create: `src/DataLoader.Core/Watchdog/WatchdogDispatcherModels.cs`
- Test: `tests/DataLoader.Core.Tests/WatchdogDispatcherMapperTests.cs` (created here, grown in Task 3)

- [ ] **Step 1: Write the failing tests**

```csharp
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
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter WatchdogDispatcherMapperTests`
Expected: build FAIL (`DispatcherSilent`, `WatchdogDispatcherSettings` not defined).

- [ ] **Step 3: Implement**

In `WatchdogModels.cs`, inside `WatchdogSignals`, after `DataVolume` (leave `All` unchanged):

```csharp
    /// <summary>
    /// The loader dispatcher (<c>--dispatch</c>) stopped: no completed <c>core.DispatcherPass</c> recently,
    /// or a Queued request waiting too long. One finding at a time (key = the signal). Closes NotDetected.
    /// </summary>
    public const string DispatcherSilent = "DISPATCHER_SILENT";

    /// <summary>
    /// One dispatch that went wrong (failed, killed, lost, missed, unprotected, or a pass that failed).
    /// Keyed per request or per pass; closes like FAILED (SelfHealed / AgedOutUnresolved).
    /// </summary>
    public const string DispatchFailed = "DISPATCH_FAILED";

    /// <summary>
    /// The dispatcher signals. ⚠ NOT in <see cref="All"/>: active only when <c>Platform:Dispatcher:Enabled</c>
    /// and at least one <c>core.DispatcherPass</c> row exists, so with the dispatcher off a pass is
    /// byte-for-byte what it was before they existed. Opted in through
    /// <see cref="WatchdogFindingMapper.ComputeSignals(IEnumerable{string}, bool, bool)"/>.
    /// </summary>
    public static readonly IReadOnlyList<string> Dispatcher = new[] { DispatcherSilent, DispatchFailed };
```

In `WatchdogDegradedCodes`, after `FailureResolution`:

```csharp
    /// <summary>The dispatcher snapshot read (or its evaluation) failed. Blinds both dispatcher signals.</summary>
    public const string DispatcherQuery = "DISPATCHER_QUERY";

    /// <summary>
    /// Persistence-only: the sink could not tell whether an open DISPATCH_FAILED finding that left the window
    /// healed. DISPATCH_FAILED is degraded for the pass, so nothing closes on a guess.
    /// </summary>
    public const string DispatchResolution = "DISPATCH_RESOLUTION";
```

Replace the `SignalsBlindedBy` switch body:

```csharp
    public static IReadOnlyList<string> SignalsBlindedBy(string code) => code switch
    {
        HistoryQuery => WatchdogSignals.All
            .Append(WatchdogSignals.DataVolume)
            .Concat(WatchdogSignals.Dispatcher)
            .ToArray(),
        NoLoadersConfigured => new[] { WatchdogSignals.Overdue, WatchdogSignals.Misconfigured, WatchdogSignals.DataVolume },
        StuckQuery => new[] { WatchdogSignals.Stuck },
        FailuresQuery or FailureResolution => new[] { WatchdogSignals.Failed },
        VolumeQuery => new[] { WatchdogSignals.DataVolume },
        DispatcherQuery => WatchdogSignals.Dispatcher.ToArray(),
        DispatchResolution => new[] { WatchdogSignals.DispatchFailed },
        _ => Array.Empty<string>()
    };
```

Add one line to the `SignalsBlindedBy` doc comment: `NO_LOADERS_CONFIGURED does not blind the dispatcher signals: they read core.DispatcherPass, not Platform:Watchdog:Loaders.`

In `WatchdogPassRecord`, after `Volume`:

```csharp
    /// <summary>
    /// True when <c>Platform:Dispatcher:Enabled</c> is false (and the runner was given dispatcher settings).
    /// The sink then closes any dispatcher finding still open. False when the dispatcher is merely not
    /// running yet (no passes) — nothing closes then. Never persisted itself.
    /// </summary>
    public bool DispatcherSwitchedOff { get; init; }
```

In `WatchdogSettings.cs`, add to `WatchdogSettings` after `DataVolume`:

```csharp
    /// <summary>
    /// Thresholds for <c>DISPATCHER_SILENT</c> / <c>DISPATCH_FAILED</c> (<c>Platform:Watchdog:Dispatcher</c>).
    /// Whether the signals run at all is decided by <c>Platform:Dispatcher:Enabled</c> and the existence of a
    /// dispatcher pass, not here.
    /// </summary>
    public WatchdogDispatcherSettings Dispatcher { get; set; } = new();
```

and at the end of the file:

```csharp
/// <summary>
/// <c>Platform:Watchdog:Dispatcher</c>. Out-of-range values are CLAMPED, never rejected: a typo may move a
/// threshold, but it must not switch the dispatcher alerts off.
/// </summary>
public sealed class WatchdogDispatcherSettings
{
    /// <summary>
    /// <c>DISPATCHER_SILENT</c> when the last completed pass is older than this (clamped 10-1440). Also the age at
    /// which a pass that never completed counts as dead (the task's PT10M limit ends any real pass first).
    /// </summary>
    public int SilentAfterMinutes { get; set; } = 15;

    /// <summary><c>DISPATCHER_SILENT</c> when the oldest Queued request is older than this (clamped 10-1440).</summary>
    public int QueuedTooLongMinutes { get; set; } = 15;

    /// <summary>A claimed request with no recorded launch after this long is LaunchLost (clamped 5-240).</summary>
    public int LaunchLostAfterMinutes { get; set; } = 10;

    /// <summary>How far back dispatch events are reported, like ReportRecentFailureHours (clamped 1-48).</summary>
    public int ReportWindowHours { get; set; } = 2;

    internal int EffectiveSilentAfterMinutes => Math.Clamp(SilentAfterMinutes, 10, 1440);
    internal int EffectiveQueuedTooLongMinutes => Math.Clamp(QueuedTooLongMinutes, 10, 1440);
    internal int EffectiveLaunchLostAfterMinutes => Math.Clamp(LaunchLostAfterMinutes, 5, 240);
    internal int EffectiveReportWindowHours => Math.Clamp(ReportWindowHours, 1, 48);
}
```

Create `WatchdogDispatcherModels.cs`:

```csharp
namespace DataLoader.Core.Watchdog;

/// <summary>
/// What went wrong with one dispatch. The persisted <c>DetailJson.kind</c> is the enum name, so never rename one.
/// </summary>
public enum DispatchEventKind
{
    /// <summary>The dispatcher killed the loader at its run deadline (<c>KilledAt</c> set).</summary>
    Killed,

    /// <summary>Status Failed: no schedule row, a bad or busy task, or a launch that failed.</summary>
    RequestFailed,

    /// <summary>A Scheduled/CatchUp slot Skipped as "missed, outside the grace window".</summary>
    SlotMissed,

    /// <summary>Claimed (Started 'launching') but the launch was never recorded. It is never retried.</summary>
    LaunchLost,

    /// <summary>Launched with a pid but no process start time, so the run-deadline kill cannot act on it.</summary>
    NoProcessStartTime,

    /// <summary>A dispatcher pass that never completed (killed or crashed).</summary>
    PassUnfinished,

    /// <summary>A dispatcher pass that completed with <c>ErrorText</c>.</summary>
    PassError
}

/// <summary>
/// One dispatch event. Request events carry <see cref="RequestId"/>, pass events <see cref="PassId"/>.
/// <see cref="At"/> is Central (<c>datetimeoffset</c>): <c>KilledAt</c>, else <c>StartedAt</c> for requests;
/// <c>CompletedAt</c>, else <c>StartedAt</c> for passes. <see cref="Healed"/>: a later launch of the same loader
/// (or a later clean pass) succeeded.
/// </summary>
public sealed record DispatchEvent(
    DispatchEventKind Kind,
    long? RequestId,
    long? PassId,
    string? LoaderName,
    string? RequestType,
    DateTimeOffset At,
    string? Detail,
    bool Healed);

/// <summary>The oldest Queued request and how many are queued.</summary>
public sealed record OldestQueuedRequest(
    long RequestId, string LoaderName, string RequestType, DateTimeOffset RequestedAt, int QueuedCount);

/// <summary>
/// One read of the dispatcher tables. <see cref="DbNow"/> is the database's Central clock, so every age is
/// measured on the clock that wrote the rows. <see cref="HasPasses"/> false = the signals are not active.
/// </summary>
public sealed record DispatcherSnapshot(
    bool HasPasses,
    DateTimeOffset DbNow,
    DateTimeOffset? LastCompletedPassAt,
    DateTimeOffset? LastPassStartedAt,
    OldestQueuedRequest? OldestQueued,
    IReadOnlyList<DispatchEvent> Events)
{
    public static DispatcherSnapshot NoPasses(DateTimeOffset dbNow) =>
        new(false, dbNow, null, null, null, Array.Empty<DispatchEvent>());
}

/// <summary>The <c>DISPATCHER_SILENT</c> finding: <see cref="Line"/> is both the email line and the Summary.</summary>
public sealed record DispatcherSilence(
    string Line,
    DateTimeOffset DbNow,
    DateTimeOffset? LastCompletedPassAt,
    DateTimeOffset? LastPassStartedAt,
    OldestQueuedRequest? OldestQueued,
    int SilentAfterMinutes,
    int QueuedTooLongMinutes);

/// <summary>
/// <see cref="WatchdogDispatcherEvaluator"/>'s output. <see cref="Failures"/> are reported and emailed;
/// <see cref="Healed"/> are persisted as suppressed only.
/// </summary>
public sealed record WatchdogDispatcherResult(
    DispatcherSilence? Silent,
    IReadOnlyList<DispatchEvent> Failures,
    IReadOnlyList<DispatchEvent> Healed);

/// <summary>Which of the asked-about requests and passes have healed since (no time window).</summary>
public sealed record DispatchResolution(IReadOnlySet<long> HealedRequestIds, IReadOnlySet<long> HealedPassIds);
```

- [ ] **Step 4: Run tests; fix any existing test that pinned the old `HistoryQuery` list**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "Watchdog"`
Expected: all PASS. `WatchdogFindingMapperTests.HistoryQueryFailure_ChecksNothing_SoNothingCanClose` must still pass unchanged (the one-argument `ComputeSignals` only considers `All`). If another test asserts the exact `HistoryQuery` blinded list, add the two dispatcher signals to its expectation; do not change any other expectation.

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Core/Watchdog/WatchdogModels.cs src/DataLoader.Core/Watchdog/WatchdogSettings.cs src/DataLoader.Core/Watchdog/WatchdogDispatcherModels.cs tests/DataLoader.Core.Tests/WatchdogDispatcherMapperTests.cs
git commit -m "Watchdog: dispatcher signal constants, degraded codes, settings and models"
```

---

### Task 2: Evaluator (pure)

**Files:**
- Create: `src/DataLoader.Core/Watchdog/WatchdogDispatcherEvaluator.cs`
- Test: `tests/DataLoader.Core.Tests/WatchdogDispatcherEvaluatorTests.cs`

- [ ] **Step 1: Write the failing tests**

```csharp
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
        var r = WatchdogDispatcherEvaluator.Evaluate(Snap(null, Now.AddMinutes(-2)), Settings);
        Assert.Contains("no dispatcher pass has ever completed (last pass started 2026-11-27 09:58 Central)", r.Silent!.Line);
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
    }

    [Fact]
    public void ClampedThreshold_IsWhatTheSilenceRecords()
    {
        var r = WatchdogDispatcherEvaluator.Evaluate(
            Snap(Now.AddMinutes(-11)), new WatchdogDispatcherSettings { SilentAfterMinutes = 1 });
        Assert.Equal(10, r.Silent!.SilentAfterMinutes);
    }
}
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter WatchdogDispatcherEvaluatorTests`
Expected: build FAIL (`WatchdogDispatcherEvaluator` not defined).

- [ ] **Step 3: Implement**

```csharp
using System.Globalization;

namespace DataLoader.Core.Watchdog;

/// <summary>
/// Turns one <see cref="DispatcherSnapshot"/> into the <c>DISPATCHER_SILENT</c> finding (if any) and the
/// dispatch events to report. Pure: every age is measured against <see cref="DispatcherSnapshot.DbNow"/>.
/// </summary>
public static class WatchdogDispatcherEvaluator
{
    public static WatchdogDispatcherResult Evaluate(DispatcherSnapshot snapshot, WatchdogDispatcherSettings settings)
    {
        if (!snapshot.HasPasses)
            return new WatchdogDispatcherResult(null, Array.Empty<DispatchEvent>(), Array.Empty<DispatchEvent>());

        var silentAfter = settings.EffectiveSilentAfterMinutes;
        var queuedTooLong = settings.EffectiveQueuedTooLongMinutes;
        var reasons = new List<string>();

        if (snapshot.LastCompletedPassAt is not { } lastDone)
        {
            reasons.Add(snapshot.LastPassStartedAt is { } started
                ? $"no dispatcher pass has ever completed (last pass started {Central(started)})"
                : "no dispatcher pass has ever completed");
        }
        else if (snapshot.DbNow - lastDone > TimeSpan.FromMinutes(silentAfter))
        {
            reasons.Add($"no dispatcher pass has completed for {Minutes(snapshot.DbNow - lastDone)} min " +
                        $"(last completed {Central(lastDone)}; threshold {silentAfter} min)");
        }

        if (snapshot.OldestQueued is { } q && snapshot.DbNow - q.RequestedAt > TimeSpan.FromMinutes(queuedTooLong))
        {
            reasons.Add($"request {q.RequestId} ({q.LoaderName}, {q.RequestType}) has been queued for " +
                        $"{Minutes(snapshot.DbNow - q.RequestedAt)} min; {q.QueuedCount} request(s) queued " +
                        $"(threshold {queuedTooLong} min)");
        }

        var silence = reasons.Count == 0
            ? null
            : new DispatcherSilence(
                "Dispatcher: " + string.Join("; ", reasons),
                snapshot.DbNow, snapshot.LastCompletedPassAt, snapshot.LastPassStartedAt, snapshot.OldestQueued,
                silentAfter, queuedTooLong);

        var ordered = snapshot.Events
            .OrderBy(e => e.At)
            .ThenBy(e => e.RequestId ?? 0)
            .ThenBy(e => e.PassId ?? 0)
            .ToList();

        return new WatchdogDispatcherResult(
            silence,
            ordered.Where(e => !e.Healed).ToList(),
            ordered.Where(e => e.Healed).ToList());
    }

    /// <summary><c>2026-11-27 09:44 Central</c> — the value's own (Central) wall clock.</summary>
    internal static string Central(DateTimeOffset value) =>
        value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " Central";

    private static int Minutes(TimeSpan span) => (int)Math.Floor(span.TotalMinutes);
}
```

- [ ] **Step 4: Run tests**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter WatchdogDispatcherEvaluatorTests`
Expected: PASS (9 tests).

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Core/Watchdog/WatchdogDispatcherEvaluator.cs tests/DataLoader.Core.Tests/WatchdogDispatcherEvaluatorTests.cs
git commit -m "Watchdog: evaluate the dispatcher snapshot into DISPATCHER_SILENT and dispatch events"
```

---

### Task 3: Mapper — keys, rows, signal sets, hints

**Files:**
- Modify: `src/DataLoader.Core/Watchdog/WatchdogFindingMapper.cs`
- Modify: `src/DataLoader.Core/Watchdog/WatchdogReport.cs` (only the `DispatchLine` helper here; the email section is Task 4)
- Test: `tests/DataLoader.Core.Tests/WatchdogDispatcherMapperTests.cs`

- [ ] **Step 1: Write the failing tests** (append to the class from Task 1)

```csharp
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
        Assert.Equal(42, request!.Value.RequestId);
        Assert.Null(request.Value.PassId);
        var pass = WatchdogFindingMapper.ParseDispatchFailedKey("dispatch_failed|PASS:7");
        Assert.Null(pass!.Value.RequestId);
        Assert.Equal(7, pass.Value.PassId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("FAILED|42")]
    [InlineData("DISPATCH_FAILED|")]
    [InlineData("DISPATCH_FAILED|x")]
    [InlineData("DISPATCH_FAILED|-1")]
    [InlineData("DISPATCH_FAILED|0")]
    [InlineData("DISPATCH_FAILED|pass:")]
    public void UnparseableKeys_AreNull(string? key) =>
        Assert.Null(WatchdogFindingMapper.ParseDispatchFailedKey(key));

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

        Assert.Equal(new[] { "DISPATCHER_SILENT", "DISPATCH_FAILED|42", "DISPATCH_FAILED|pass:7" }, rows.Select(r => r.FindingKey));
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

        var (requests, passes) = WatchdogFindingMapper.DispatchFailedToResolve(open, current);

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
    public void Hints_WithNoResolution_AreAllAgedOut()
    {
        var hints = WatchdogFindingMapper.BuildDispatchHints(
            new[] { Open("DISPATCH_FAILED|42") }, Array.Empty<WatchdogFindingRow>(), null);
        Assert.Equal("AgedOutUnresolved", Assert.Single(hints).ResolutionReason);
    }
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter WatchdogDispatcherMapperTests`
Expected: build FAIL (`DispatchFailedKey`, `DispatchLine` … not defined).

- [ ] **Step 3: Implement**

In `WatchdogReport.cs`, next to the other `*Line` helpers:

```csharp
    /// <summary>One dispatch event — the persisted Summary and the email line.</summary>
    internal static string DispatchLine(DispatchEvent e)
    {
        var at = WatchdogDispatcherEvaluator.Central(e.At);
        var who = e.LoaderName ?? "Unknown loader";
        var type = e.RequestType ?? "request";
        var detail = string.IsNullOrWhiteSpace(e.Detail) ? string.Empty : $": {e.Detail}";
        return e.Kind switch
        {
            DispatchEventKind.Killed =>
                $"{who}: request {e.RequestId} was killed at {at} after overrunning its run deadline",
            DispatchEventKind.RequestFailed =>
                $"{who}: {type} request {e.RequestId} failed at {at}{detail}",
            DispatchEventKind.SlotMissed =>
                $"{who}: {type} slot (request {e.RequestId}) was not run{detail}",
            DispatchEventKind.LaunchLost =>
                $"{who}: {type} request {e.RequestId} was claimed at {at} but its launch was never recorded; " +
                @"it will not be retried (see Log\Dispatcher.log)",
            DispatchEventKind.NoProcessStartTime =>
                $"{who}: request {e.RequestId} started at {at}, but its process start time was not recorded, " +
                "so the run-deadline kill cannot stop it",
            DispatchEventKind.PassUnfinished =>
                $"Dispatcher pass {e.PassId} started at {at} and never completed (killed or crashed)",
            DispatchEventKind.PassError =>
                $"Dispatcher pass {e.PassId} at {at} recorded errors{detail}",
            _ => $"{who}: dispatch event {e.Kind} at {at}{detail}"
        };
    }
```

In `WatchdogFindingMapper.cs`:

1. Give `BuildFindings` a last optional parameter and add the rows just before the degraded rows:

```csharp
    public static IReadOnlyList<WatchdogFindingRow> BuildFindings(
        WatchdogReport report,
        IReadOnlyList<RecentFailure> suppressed,
        IReadOnlyList<DegradedCheck> degradedChecks,
        WatchdogSettings settings,
        IReadOnlyList<VolumeAnomaly>? volumeAnomalies = null,
        WatchdogDispatcherResult? dispatcher = null)
```

```csharp
        // Dispatcher signals: passed separately, like volume anomalies, so persistence never depends on the email.
        if (dispatcher?.Silent is { } silence)
            rows.Add(DispatcherSilentRow(silence));
        foreach (var e in dispatcher?.Failures ?? Array.Empty<DispatchEvent>())
            rows.Add(DispatchFailedRow(e, settings));
        foreach (var e in dispatcher?.Healed ?? Array.Empty<DispatchEvent>())
            rows.Add(DispatchFailedRow(e, settings));
```

Add to the `<para>` docs of `BuildFindings`: `<paramref name="dispatcher"/> is null when the dispatcher signals were not active this pass.`

2. Add the three-argument `ComputeSignals` after the two-argument one:

```csharp
    /// <summary>
    /// The two-argument result plus, when <paramref name="includeDispatcher"/> (the dispatcher signals were
    /// active this pass), <c>DISPATCHER_SILENT</c> and <c>DISPATCH_FAILED</c> each appended to Checked, or to
    /// Degraded when a code blinds it (<c>DISPATCHER_QUERY</c>, <c>HISTORY_QUERY</c>). With it false the result
    /// is identical to the two-argument overload.
    /// </summary>
    public static (IReadOnlyList<string> Checked, IReadOnlyList<string> Degraded) ComputeSignals(
        IEnumerable<string> degradedCodes, bool includeDataVolume, bool includeDispatcher)
    {
        var codes = degradedCodes.ToList();
        var (chk, deg) = ComputeSignals(codes, includeDataVolume);
        if (!includeDispatcher) return (chk, deg);

        var blinded = new HashSet<string>(codes.SelectMany(WatchdogDegradedCodes.SignalsBlindedBy), StringComparer.Ordinal);
        var checkedList = chk.ToList();
        var degradedList = deg.ToList();
        foreach (var signal in WatchdogSignals.Dispatcher)
            (blinded.Contains(signal) ? degradedList : checkedList).Add(signal);
        return (checkedList, degradedList);
    }
```

3. Add the dispatcher members (keys, rows, resolution, hints) near `VolumeFindingKey`:

```csharp
    /// <summary><c>DetailJson.detail</c> of a dispatch finding; the source columns are NVARCHAR(2000).</summary>
    public const int MaxDispatchDetailChars = 1000;

    /// <summary>One <c>DISPATCHER_SILENT</c> finding at a time, so its key is the signal itself.</summary>
    public const string DispatcherSilentKey = WatchdogSignals.DispatcherSilent;

    private const string DispatchFailedPrefix = WatchdogSignals.DispatchFailed + "|";
    private const string PassKeyMarker = "pass:";

    /// <summary><c>DISPATCH_FAILED|&lt;RequestId&gt;</c>, or <c>DISPATCH_FAILED|pass:&lt;PassId&gt;</c> for a pass event.</summary>
    public static string DispatchFailedKey(DispatchEvent e) =>
        e.PassId is { } passId
            ? DispatchFailedPrefix + PassKeyMarker + passId.ToString(CultureInfo.InvariantCulture)
            : DispatchFailedPrefix + e.RequestId!.Value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The request or pass id in a <c>DISPATCH_FAILED</c> key; null when it does not parse.</summary>
    public static (long? RequestId, long? PassId)? ParseDispatchFailedKey(string? key)
    {
        if (key is null || !key.StartsWith(DispatchFailedPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = key[DispatchFailedPrefix.Length..];

        if (rest.StartsWith(PassKeyMarker, StringComparison.OrdinalIgnoreCase))
            return long.TryParse(rest[PassKeyMarker.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 0
                ? (null, p)
                : null;

        return long.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var r) && r > 0
            ? (r, null)
            : null;
    }

    public static WatchdogFindingRow DispatcherSilentRow(DispatcherSilence s) => new(
        DispatcherSilentKey,
        WatchdogSignals.DispatcherSilent,
        null,
        null,
        SeverityWarning,
        Summary(s.Line),
        Detail(new Dictionary<string, object?>
        {
            ["dbNowCentral"] = OffsetText(s.DbNow),
            ["lastCompletedPassAtCentral"] = OffsetText(s.LastCompletedPassAt),
            ["lastPassStartedAtCentral"] = OffsetText(s.LastPassStartedAt),
            ["oldestQueuedRequestId"] = s.OldestQueued?.RequestId,
            ["oldestQueuedLoader"] = s.OldestQueued?.LoaderName,
            ["oldestQueuedAtCentral"] = OffsetText(s.OldestQueued?.RequestedAt),
            ["queuedCount"] = s.OldestQueued?.QueuedCount ?? 0,
            ["silentAfterMinutes"] = s.SilentAfterMinutes,
            ["queuedTooLongMinutes"] = s.QueuedTooLongMinutes
        }),
        false);

    /// <summary>
    /// One <c>DISPATCH_FAILED</c> finding. Healed → Info and suppressed (the proc records it already
    /// <c>SelfHealed</c>, or closes the open one as <c>SelfHealed</c>), exactly like FAILED.
    /// </summary>
    public static WatchdogFindingRow DispatchFailedRow(DispatchEvent e, WatchdogSettings settings)
    {
        string? name = null;
        if (!string.IsNullOrWhiteSpace(e.LoaderName))
        {
            name = CanonicalLoaderName(e.LoaderName, settings);
            if (name.Length > MaxLoaderNameChars) name = name[..MaxLoaderNameChars];
        }

        var shown = name == e.LoaderName ? e : e with { LoaderName = name };
        return new WatchdogFindingRow(
            DispatchFailedKey(e),
            WatchdogSignals.DispatchFailed,
            name,
            null,
            e.Healed ? SeverityInfo : SeverityWarning,
            Summary(WatchdogReport.DispatchLine(shown)),
            Detail(new Dictionary<string, object?>
            {
                ["kind"] = e.Kind.ToString(),
                ["requestId"] = e.RequestId,
                ["passId"] = e.PassId,
                ["requestType"] = e.RequestType,
                ["atCentral"] = OffsetText(e.At),
                ["detail"] = e.Detail is null ? null : ErrorTextRedactor.Clean(e.Detail, MaxDispatchDetailChars),
                ["healed"] = e.Healed
            }),
            e.Healed);
    }

    /// <summary>
    /// Request and pass ids of open <c>DISPATCH_FAILED</c> findings NOT detected this pass — the ones about to
    /// close, whose reason needs <see cref="IDispatcherWatchRepository.ResolveAsync"/>. Unparseable keys are left
    /// out (they close <c>AgedOutUnresolved</c>).
    /// </summary>
    public static (IReadOnlyList<long> RequestIds, IReadOnlyList<long> PassIds) DispatchFailedToResolve(
        IReadOnlyList<OpenWatchdogFinding> open, IReadOnlyList<WatchdogFindingRow> current)
    {
        var currentKeys = new HashSet<string>(current.Select(c => c.FindingKey), StringComparer.OrdinalIgnoreCase);
        var requests = new List<long>();
        var passes = new List<long>();
        foreach (var o in open)
        {
            if (o.Signal != WatchdogSignals.DispatchFailed || currentKeys.Contains(o.FindingKey)) continue;
            switch (ParseDispatchFailedKey(o.FindingKey))
            {
                case { RequestId: { } r }: requests.Add(r); break;
                case { PassId: { } p }: passes.Add(p); break;
            }
        }
        return (requests.Distinct().ToList(), passes.Distinct().ToList());
    }

    /// <summary>
    /// Closing reasons for open <c>DISPATCH_FAILED</c> findings not detected this pass: <c>SelfHealed</c> when
    /// <paramref name="resolution"/> confirms a later success, otherwise <c>AgedOutUnresolved</c> (stated
    /// explicitly, never left to the proc's default). <c>DISPATCHER_SILENT</c> needs no hint.
    /// </summary>
    public static IReadOnlyList<WatchdogResolutionHint> BuildDispatchHints(
        IReadOnlyList<OpenWatchdogFinding> open, IReadOnlyList<WatchdogFindingRow> current, DispatchResolution? resolution)
    {
        var currentKeys = new HashSet<string>(current.Select(c => c.FindingKey), StringComparer.OrdinalIgnoreCase);
        var hints = new List<WatchdogResolutionHint>();
        foreach (var o in open)
        {
            if (o.Signal != WatchdogSignals.DispatchFailed || currentKeys.Contains(o.FindingKey)) continue;

            var healed = ParseDispatchFailedKey(o.FindingKey) switch
            {
                { RequestId: { } r } => resolution?.HealedRequestIds.Contains(r) == true,
                { PassId: { } p } => resolution?.HealedPassIds.Contains(p) == true,
                _ => false
            };
            hints.Add(new(o.FindingKey, healed ? WatchdogResolutionReasons.SelfHealed : WatchdogResolutionReasons.AgedOutUnresolved));
        }
        return hints;
    }
```

4. Add the time helper next to `UtcText`:

```csharp
    /// <summary>Central <c>datetimeoffset</c> with its offset: <c>2026-11-27T09:30:00-06:00</c>.</summary>
    private static string? OffsetText(DateTimeOffset? value) =>
        value?.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
```

`IDispatcherWatchRepository` is created in Task 5; until then write the `<see cref>` as plain `<c>IDispatcherWatchRepository.ResolveAsync</c>` and switch it to a `<see cref>` in Task 5.

- [ ] **Step 4: Run tests**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "Watchdog"`
Expected: PASS, including every pre-existing watchdog test.

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Core/Watchdog/WatchdogFindingMapper.cs src/DataLoader.Core/Watchdog/WatchdogReport.cs tests/DataLoader.Core.Tests/WatchdogDispatcherMapperTests.cs
git commit -m "Watchdog: DISPATCHER_SILENT / DISPATCH_FAILED rows, keys, signal sets and closing hints"
```

---

### Task 4: Report — email section

**Files:**
- Modify: `src/DataLoader.Core/Watchdog/WatchdogReport.cs`
- Test: `tests/DataLoader.Core.Tests/WatchdogDispatcherReportTests.cs`

- [ ] **Step 1: Write the failing tests**

```csharp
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
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter WatchdogDispatcherReportTests`
Expected: build FAIL (`WithDispatcher` not defined).

- [ ] **Step 3: Implement**

Add members after `VolumeAnomalies`:

```csharp
    /// <summary>
    /// <c>DISPATCHER_SILENT</c> to email; null when the dispatcher signals were not active or nothing is wrong.
    /// The dispatcher signals are always emailed when active (there is no Notify switch): a silent dispatcher
    /// means no loader starts at all.
    /// </summary>
    public DispatcherSilence? DispatcherSilent { get; init; }

    /// <summary>Unhealed dispatch events to email. Healed ones are persisted only.</summary>
    public IReadOnlyList<DispatchEvent> DispatchFailures { get; init; } = Array.Empty<DispatchEvent>();
```

`ShouldNotify` becomes:

```csharp
    public bool ShouldNotify =>
        Overdue.Count > 0 || Stuck.Count > 0 || RecentFailures.Count > 0 ||
        Misconfigured.Count > 0 || Degraded.Count > 0 || VolumeAnomalies.Count > 0 ||
        DispatcherSilent is not null || DispatchFailures.Count > 0;
```

In `BuildSubject`, right after the Overdue part:

```csharp
        if (DispatcherSilent is not null) parts.Add("dispatcher silent");
        if (DispatchFailures.Count > 0)
            parts.Add($"{DispatchFailures.Count} dispatch failure{(DispatchFailures.Count == 1 ? "" : "s")}");
```

In `BuildBody`, right after the OVERDUE block:

```csharp
        if (DispatcherSilent is not null || DispatchFailures.Count > 0)
        {
            sb.AppendLine(@"DISPATCHER — loaders are started by DataLoader.Host.exe --dispatch (\DLP\Dispatcher)");
            sb.AppendLine(new string('-', 60));
            if (DispatcherSilent is not null)
                sb.AppendLine($"  {DispatcherSilent.Line}");
            foreach (var e in DispatchFailures.OrderBy(e => e.At))
                sb.AppendLine($"  {DispatchLine(e)}");
            sb.AppendLine();
        }
```

Replace the `With*` methods and `Copy`:

```csharp
    public WatchdogReport WithPersistenceWarning(string? warning) =>
        Copy(warning, VolumeAnomalies, DispatcherSilent, DispatchFailures);

    public WatchdogReport WithVolumeAnomalies(IReadOnlyList<VolumeAnomaly> anomalies) =>
        Copy(PersistenceWarning, anomalies, DispatcherSilent, DispatchFailures);

    /// <summary>
    /// A copy carrying the dispatcher's silence and unhealed events. The dispatcher check runs beside
    /// <see cref="WatchdogEvaluator.Evaluate"/>, not inside it, so its signature stays as it was.
    /// </summary>
    public WatchdogReport WithDispatcher(WatchdogDispatcherResult result) =>
        Copy(PersistenceWarning, VolumeAnomalies, result.Silent, result.Failures);

    // ⚠ Every init-only member must be listed here, or one With* call silently drops it.
    private WatchdogReport Copy(
        string? persistenceWarning,
        IReadOnlyList<VolumeAnomaly> volumeAnomalies,
        DispatcherSilence? dispatcherSilent,
        IReadOnlyList<DispatchEvent> dispatchFailures) => new()
    {
        HostName = HostName,
        GeneratedAtCentral = GeneratedAtCentral,
        Overdue = Overdue,
        Stuck = Stuck,
        RecentFailures = RecentFailures,
        Misconfigured = Misconfigured,
        Degraded = Degraded,
        PersistenceWarning = persistenceWarning,
        VolumeAnomalies = volumeAnomalies,
        DispatcherSilent = dispatcherSilent,
        DispatchFailures = dispatchFailures
    };
```

Keep the existing doc comments on `WithPersistenceWarning` and `WithVolumeAnomalies`.

- [ ] **Step 4: Run tests**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "Watchdog"`
Expected: PASS, including every pre-existing report test (their subjects and bodies are unchanged).

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Core/Watchdog/WatchdogReport.cs tests/DataLoader.Core.Tests/WatchdogDispatcherReportTests.cs
git commit -m "Watchdog: email a DISPATCHER section for a silent dispatcher and dispatch failures"
```

---

### Task 5: Repository — inline SELECTs

**Files:**
- Create: `src/DataLoader.Core/Watchdog/IDispatcherWatchRepository.cs`
- Create: `src/DataLoader.Core/Watchdog/SqlDispatcherWatchRepository.cs`
- Modify: `src/DataLoader.Core/Watchdog/WatchdogFindingMapper.cs` (the `<see cref>` from Task 3)
- Test: `tests/DataLoader.Core.Tests/SqlDispatcherWatchRepositoryContractTests.cs`

- [ ] **Step 1: Write the failing tests**

```csharp
using System.Text.RegularExpressions;
using DataLoader.Core.Dispatcher;
using DataLoader.Core.Watchdog;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>Pins the watchdog's dispatcher SQL against sql/Core/010 and the dispatcher's own constants.</summary>
public class SqlDispatcherWatchRepositoryContractTests
{
    private static readonly string[] AllSql =
    {
        SqlDispatcherWatchRepository.ExistsSql,
        SqlDispatcherWatchRepository.SnapshotSql,
        SqlDispatcherWatchRepository.BuildResolveSql(2, 2),
        SqlDispatcherWatchRepository.BuildResolveSql(0, 0)
    };

    [Fact]
    public void EverythingIsReadOnly()
    {
        foreach (var sql in AllSql)
            Assert.DoesNotMatch(new Regex(@"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE)\b",
                RegexOptions.IgnoreCase), sql);
    }

    [Fact]
    public void ExistsCheck_CoversBothTables_AndTheNewestColumn()
    {
        Assert.Contains("OBJECT_ID(N'core.DispatcherPass', N'U')", SqlDispatcherWatchRepository.ExistsSql);
        Assert.Contains("OBJECT_ID(N'core.LoaderRunRequest', N'U')", SqlDispatcherWatchRepository.ExistsSql);
        Assert.Contains("COL_LENGTH(N'core.LoaderRunRequest', N'LaunchRecordedAt')", SqlDispatcherWatchRepository.ExistsSql);
    }

    [Theory]
    [InlineData("@ReportWindowHours")]
    [InlineData("@LaunchLostAfterMinutes")]
    [InlineData("@SilentAfterMinutes")]
    [InlineData("@MissedPrefix")]
    [InlineData("AT TIME ZONE 'Central Standard Time'")]
    [InlineData("r.RunRequestStatusId = 4")]
    [InlineData("r.RunRequestStatusId = 3")]
    [InlineData("r.RunRequestStatusId = 2")]
    [InlineData("WHERE r.RunRequestStatusId = 1")]
    [InlineData("t.Code AS RequestType")]
    [InlineData("li.Name AS LoaderName")]
    public void Snapshot_UsesTheExpectedNamesAndIds(string fragment) =>
        Assert.Contains(fragment, SqlDispatcherWatchRepository.SnapshotSql);

    [Fact]
    public void EveryKindTheSqlEmits_IsAnEnumMember()
    {
        foreach (Match m in Regex.Matches(SqlDispatcherWatchRepository.SnapshotSql, @"THEN '(\w+)'|ELSE '(\w+)'"))
        {
            var kind = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            Assert.True(Enum.TryParse<DispatchEventKind>(kind, out _), kind);
        }
        foreach (var kind in Enum.GetNames<DispatchEventKind>())
            Assert.Contains($"'{kind}'", SqlDispatcherWatchRepository.SnapshotSql);
    }

    [Fact]
    public void HealedRule_IsTheSameText_InTheSnapshotAndTheResolve()
    {
        Assert.Contains(SqlDispatcherWatchRepository.RequestHealedExists("e"), SqlDispatcherWatchRepository.SnapshotSql);
        Assert.Contains(SqlDispatcherWatchRepository.PassHealedExists("e"), SqlDispatcherWatchRepository.SnapshotSql);
        var resolve = SqlDispatcherWatchRepository.BuildResolveSql(1, 1);
        Assert.Contains(SqlDispatcherWatchRepository.RequestHealedExists("r"), resolve);
        Assert.Contains(SqlDispatcherWatchRepository.PassHealedExists("p"), resolve);
    }

    [Fact]
    public void Resolve_HasOneParameterPerId_AndAlwaysTwoResultSets()
    {
        var sql = SqlDispatcherWatchRepository.BuildResolveSql(3, 2);
        Assert.Contains("@q0, @q1, @q2", sql);
        Assert.Contains("@p0, @p1", sql);
        var empty = SqlDispatcherWatchRepository.BuildResolveSql(0, 0);
        Assert.Equal(2, Regex.Matches(empty, @"\bSELECT\b").Count);
        Assert.DoesNotContain("@q0", empty);
    }

    [Fact]
    public void MissedPrefix_IsTheDispatchersOwnText() =>
        Assert.Equal(SlotPlanner.MissedDetail, SqlDispatcherWatchRepository.MissedPrefix);

    [Fact]
    public void Sql010_StillHasTheColumnsThisReads()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sql", "Core", "010_CreateLoaderDispatcher.sql");
        var ddl = File.ReadAllText(path);
        foreach (var column in new[] { "LaunchRecordedAt", "KilledAt", "ProcessStartedAt", "ProcessId", "ErrorText", "CompletedAt", "RequestedAt", "Code" })
            Assert.Contains(column, ddl);
    }
}
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter SqlDispatcherWatchRepositoryContractTests`
Expected: build FAIL (`SqlDispatcherWatchRepository` not defined).

- [ ] **Step 3: Implement**

`IDispatcherWatchRepository.cs`:

```csharp
namespace DataLoader.Core.Watchdog;

/// <summary>
/// The watchdog's read-only view of the dispatcher tables (<c>sql/Core/010</c>). A separate interface from
/// <see cref="IWatchdogRepository"/>, so existing fakes and callers are untouched.
/// </summary>
public interface IDispatcherWatchRepository
{
    /// <summary>
    /// Heartbeat, queue and the dispatch events of the last <see cref="WatchdogDispatcherSettings.ReportWindowHours"/>.
    /// Returns <see cref="DispatcherSnapshot.NoPasses"/> when the tables (or <c>LaunchRecordedAt</c>) do not exist.
    /// </summary>
    Task<DispatcherSnapshot> GetSnapshotAsync(WatchdogDispatcherSettings settings, CancellationToken cancellationToken);

    /// <summary>Which of these requests and passes have healed since, with no time window.</summary>
    Task<DispatchResolution> ResolveAsync(
        IReadOnlyCollection<long> requestIds, IReadOnlyCollection<long> passIds, CancellationToken cancellationToken);
}
```

`SqlDispatcherWatchRepository.cs`:

```csharp
using DataLoader.Core.Configuration;
using DataLoader.Core.Dispatcher;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using System.Data;

namespace DataLoader.Core.Watchdog;

/// <summary>
/// Inline, parameterised SELECTs over <c>core.DispatcherPass</c> and <c>core.LoaderRunRequest</c>, like
/// <see cref="SqlWatchdogRepository"/>: the watchdog's read side adds no SQL objects. Read-only by construction
/// (a contract test rejects any write keyword).
///
/// <para>Every time here is Central <c>datetimeoffset</c>, compared with the database's own
/// <c>SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'</c>, the clock that wrote the rows.</para>
/// </summary>
public sealed class SqlDispatcherWatchRepository : IDispatcherWatchRepository
{
    /// <summary>Open findings are bounded by the report window; this only guards the 2,100-parameter limit.</summary>
    internal const int MaxIdsPerResolve = 500;

    internal const string MissedPrefix = SlotPlanner.MissedDetail;

    internal const string ExistsSql = @"
SELECT CASE WHEN OBJECT_ID(N'core.DispatcherPass', N'U') IS NOT NULL
             AND OBJECT_ID(N'core.LoaderRunRequest', N'U') IS NOT NULL
             AND COL_LENGTH(N'core.LoaderRunRequest', N'LaunchRecordedAt') IS NOT NULL
            THEN 1 ELSE 0 END;";

    /// <summary>
    /// A request event healed: a LATER request for the same loader started, its launch recorded, not killed,
    /// and (when it has a pid) with a process start time. <paramref name="outer"/> is the alias carrying
    /// <c>LoaderId</c> and <c>RequestId</c>.
    /// </summary>
    internal static string RequestHealedExists(string outer) =>
        "EXISTS (SELECT 1 FROM core.LoaderRunRequest AS r2" +
        $" WHERE r2.LoaderId = {outer}.LoaderId AND r2.RequestId > {outer}.RequestId" +
        " AND r2.RunRequestStatusId = 2 AND r2.LaunchRecordedAt IS NOT NULL AND r2.KilledAt IS NULL" +
        " AND (r2.ProcessId IS NULL OR r2.ProcessStartedAt IS NOT NULL))";

    /// <summary>A pass event healed: a LATER pass completed without errors.</summary>
    internal static string PassHealedExists(string outer) =>
        "EXISTS (SELECT 1 FROM core.DispatcherPass AS p2" +
        $" WHERE p2.PassId > {outer}.PassId AND p2.CompletedAt IS NOT NULL AND p2.ErrorText IS NULL)";

    // Three result sets: heartbeat, oldest queued, events. The request kinds are disjoint by construction
    // (killed first; the rest require KilledAt IS NULL), so one request is at most one event.
    internal static readonly string SnapshotSql = @"
DECLARE @Now DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time';
DECLARE @WindowStart DATETIMEOFFSET(0) = DATEADD(HOUR, -@ReportWindowHours, @Now);

SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM core.DispatcherPass) THEN 1 ELSE 0 END AS BIT) AS HasPasses,
       @Now AS DbNow,
       (SELECT MAX(CompletedAt) FROM core.DispatcherPass) AS LastCompletedAt,
       (SELECT MAX(StartedAt)   FROM core.DispatcherPass) AS LastStartedAt;

SELECT TOP (1) r.RequestId, li.Name AS LoaderName, t.Code AS RequestType, r.RequestedAt,
       (SELECT COUNT(*) FROM core.LoaderRunRequest AS q WHERE q.RunRequestStatusId = 1) AS QueuedCount
  FROM core.LoaderRunRequest AS r
  JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
  JOIN core.RunRequestType   AS t  ON t.RunRequestTypeId = r.RunRequestTypeId
 WHERE r.RunRequestStatusId = 1
 ORDER BY r.RequestedAt, r.RequestId;

SELECT e.Kind, e.RequestId, e.PassId, e.LoaderName, e.RequestType, e.At, e.Detail,
       CAST(CASE WHEN e.RequestId IS NOT NULL AND " + RequestHealedExists("e") + @" THEN 1
                 WHEN e.PassId    IS NOT NULL AND " + PassHealedExists("e") + @" THEN 1
                 ELSE 0 END AS BIT) AS Healed
  FROM (
        SELECT CASE WHEN r.KilledAt IS NOT NULL       THEN 'Killed'
                    WHEN r.RunRequestStatusId = 4     THEN 'RequestFailed'
                    WHEN r.RunRequestStatusId = 3     THEN 'SlotMissed'
                    WHEN r.LaunchRecordedAt IS NULL   THEN 'LaunchLost'
                    ELSE 'NoProcessStartTime' END AS Kind,
               r.RequestId, CAST(NULL AS BIGINT) AS PassId, r.LoaderId,
               CAST(li.Name AS NVARCHAR(150)) AS LoaderName, CAST(t.Code AS NVARCHAR(20)) AS RequestType,
               COALESCE(r.KilledAt, r.StartedAt) AS At, r.Detail
          FROM core.LoaderRunRequest AS r
          JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
          JOIN core.RunRequestType   AS t  ON t.RunRequestTypeId = r.RunRequestTypeId
         WHERE r.KilledAt >= @WindowStart
            OR (r.KilledAt IS NULL AND r.StartedAt >= @WindowStart AND (
                    r.RunRequestStatusId = 4
                 OR (r.RunRequestStatusId = 3 AND LEFT(r.Detail, LEN(@MissedPrefix)) = @MissedPrefix)
                 OR (r.RunRequestStatusId = 2 AND r.LaunchRecordedAt IS NULL
                     AND r.StartedAt < DATEADD(MINUTE, -@LaunchLostAfterMinutes, @Now))
                 OR (r.RunRequestStatusId = 2 AND r.LaunchRecordedAt IS NOT NULL
                     AND r.ProcessId IS NOT NULL AND r.ProcessStartedAt IS NULL)))
        UNION ALL
        SELECT CASE WHEN p.CompletedAt IS NULL THEN 'PassUnfinished' ELSE 'PassError' END,
               CAST(NULL AS BIGINT), p.PassId, CAST(NULL AS INT),
               CAST(NULL AS NVARCHAR(150)), CAST(NULL AS NVARCHAR(20)),
               COALESCE(p.CompletedAt, p.StartedAt), p.ErrorText
          FROM core.DispatcherPass AS p
         WHERE (p.CompletedAt IS NULL AND p.StartedAt >= @WindowStart
                AND p.StartedAt < DATEADD(MINUTE, -@SilentAfterMinutes, @Now))
            OR (p.CompletedAt IS NOT NULL AND p.ErrorText IS NOT NULL AND p.CompletedAt >= @WindowStart)
       ) AS e
 ORDER BY e.At, e.RequestId, e.PassId;";

    /// <summary>Two result sets, always (an empty list becomes a SELECT that returns no rows).</summary>
    internal static string BuildResolveSql(int requestCount, int passCount)
    {
        var requests = requestCount == 0
            ? "SELECT CAST(NULL AS BIGINT) AS RequestId WHERE 1 = 0;"
            : "SELECT r.RequestId FROM core.LoaderRunRequest AS r WHERE r.RequestId IN (" +
              string.Join(", ", Enumerable.Range(0, requestCount).Select(i => $"@q{i}")) +
              ") AND " + RequestHealedExists("r") + ";";

        var passes = passCount == 0
            ? "SELECT CAST(NULL AS BIGINT) AS PassId WHERE 1 = 0;"
            : "SELECT p.PassId FROM core.DispatcherPass AS p WHERE p.PassId IN (" +
              string.Join(", ", Enumerable.Range(0, passCount).Select(i => $"@p{i}")) +
              ") AND " + PassHealedExists("p") + ";";

        return requests + Environment.NewLine + passes;
    }

    private readonly PlatformSettings _settings;

    public SqlDispatcherWatchRepository(IOptions<PlatformSettings> settings) => _settings = settings.Value;

    private SqlCommand Command(SqlConnection conn, string sql)
    {
        var cmd = new SqlCommand(sql, conn);
        if (_settings.LoadLogCommandTimeoutSeconds > 0)
            cmd.CommandTimeout = _settings.LoadLogCommandTimeoutSeconds;
        return cmd;
    }

    public async Task<DispatcherSnapshot> GetSnapshotAsync(
        WatchdogDispatcherSettings settings, CancellationToken cancellationToken)
    {
        // Bind before opening, as in SqlWatchdogRepository, so a failed open cannot leak the connection.
        await using var conn = new SqlConnection(_settings.LoadLogConnectionString);
        await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);

        await using (var exists = Command(conn, ExistsSql))
        {
            var present = Convert.ToInt32(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (present == 0)
                return DispatcherSnapshot.NoPasses(DateTimeOffset.Now);
        }

        await using var cmd = Command(conn, SnapshotSql);
        cmd.Parameters.Add("@ReportWindowHours", SqlDbType.Int).Value = settings.EffectiveReportWindowHours;
        cmd.Parameters.Add("@LaunchLostAfterMinutes", SqlDbType.Int).Value = settings.EffectiveLaunchLostAfterMinutes;
        cmd.Parameters.Add("@SilentAfterMinutes", SqlDbType.Int).Value = settings.EffectiveSilentAfterMinutes;
        cmd.Parameters.Add("@MissedPrefix", SqlDbType.NVarChar, 100).Value = MissedPrefix;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var hasPasses = reader.GetBoolean(0);
        var dbNow = reader.GetDateTimeOffset(1);
        DateTimeOffset? lastCompleted = reader.IsDBNull(2) ? null : reader.GetDateTimeOffset(2);
        DateTimeOffset? lastStarted = reader.IsDBNull(3) ? null : reader.GetDateTimeOffset(3);
        if (!hasPasses)
            return DispatcherSnapshot.NoPasses(dbNow);

        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        OldestQueuedRequest? oldest = null;
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            oldest = new OldestQueuedRequest(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetDateTimeOffset(3), reader.GetInt32(4));

        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var events = new List<DispatchEvent>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(new DispatchEvent(
                Enum.Parse<DispatchEventKind>(reader.GetString(0)),
                reader.IsDBNull(1) ? null : reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetDateTimeOffset(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetBoolean(7)));
        }

        return new DispatcherSnapshot(true, dbNow, lastCompleted, lastStarted, oldest, events);
    }

    public async Task<DispatchResolution> ResolveAsync(
        IReadOnlyCollection<long> requestIds, IReadOnlyCollection<long> passIds, CancellationToken cancellationToken)
    {
        var requests = requestIds.Distinct().Take(MaxIdsPerResolve).ToList();
        var passes = passIds.Distinct().Take(MaxIdsPerResolve).ToList();
        var healedRequests = new HashSet<long>();
        var healedPasses = new HashSet<long>();
        if (requests.Count == 0 && passes.Count == 0)
            return new DispatchResolution(healedRequests, healedPasses);

        await using var conn = new SqlConnection(_settings.LoadLogConnectionString);
        await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, BuildResolveSql(requests.Count, passes.Count));
        for (var i = 0; i < requests.Count; i++)
            cmd.Parameters.Add($"@q{i}", SqlDbType.BigInt).Value = requests[i];
        for (var i = 0; i < passes.Count; i++)
            cmd.Parameters.Add($"@p{i}", SqlDbType.BigInt).Value = passes[i];

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            healedRequests.Add(reader.GetInt64(0));
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            healedPasses.Add(reader.GetInt64(0));

        return new DispatchResolution(healedRequests, healedPasses);
    }
}
```

Before writing the code, confirm against the repo (and adjust this plan's SQL if either is wrong, reporting it):
- `core.LoaderInfo` has `Id` and `Name` (it does in `sql/Core/009`), and `core.RunRequestType.Code` exists (`sql/Core/010`).
- `SlotPlanner.MissedDetail` is `internal const` in `DataLoader.Core` (the same assembly), so `MissedPrefix` compiles.
- `ErrorText` on a pass is `pass.Errors` joined (see `DispatcherRunner.PassState.ErrorText`). A request that was merely decided Failed is counted in `Failed`, not added to `Errors` — so a Failed request is reported once (RequestFailed), not twice (also as PassError). If you find a path that adds BOTH, report it rather than changing the runner.

In `WatchdogFindingMapper.DispatchFailedToResolve`'s doc comment, turn `<c>IDispatcherWatchRepository.ResolveAsync</c>` into `<see cref="IDispatcherWatchRepository.ResolveAsync"/>`.

- [ ] **Step 4: Run tests and parse-check the SQL**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter SqlDispatcherWatchRepositoryContractTests`
Expected: PASS.

Parse-check (build/test do not compile SQL). Write a throwaway test-free dump with PowerShell, then run the repo's checker on it:

```powershell
$dir = Join-Path $env:TEMP 'dlp-watch-sql'; New-Item -ItemType Directory -Force $dir | Out-Null
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path 'src\DataLoader.Core\bin\Release\net8.0\DataLoader.Core.dll'))
$t = $asm.GetType('DataLoader.Core.Watchdog.SqlDispatcherWatchRepository')
$flags = [Reflection.BindingFlags]'NonPublic,Public,Static'
$snapshot = $t.GetField('SnapshotSql', $flags).GetValue($null)
$exists = $t.GetField('ExistsSql', $flags).GetValue($null)
$resolve = $t.GetMethod('BuildResolveSql', $flags).Invoke($null, @(2, 2))
$header = "USE DataLoaderPlatform;`r`nGO`r`nDECLARE @ReportWindowHours INT = 2, @LaunchLostAfterMinutes INT = 10, @SilentAfterMinutes INT = 15, @MissedPrefix NVARCHAR(100) = N'x', @q0 BIGINT = 1, @q1 BIGINT = 2, @p0 BIGINT = 1, @p1 BIGINT = 2;`r`n"
Set-Content -Encoding utf8 (Join-Path $dir 'watch.sql') ($header + $exists + "`r`n" + $snapshot + "`r`n" + $resolve)
.\scripts\Test-SqlParses.ps1 -Path $dir
Remove-Item -Recurse -Force $dir
```

Expected: `1 file(s) checked, 0 failed`. If `Assembly.LoadFrom` cannot load the net8.0 assembly into Windows PowerShell 5.1, run the same steps from `pwsh`; if neither works, paste the three SQL texts into one file by hand with the same header and parse that. Report which way you checked.

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Core/Watchdog/IDispatcherWatchRepository.cs src/DataLoader.Core/Watchdog/SqlDispatcherWatchRepository.cs src/DataLoader.Core/Watchdog/WatchdogFindingMapper.cs tests/DataLoader.Core.Tests/SqlDispatcherWatchRepositoryContractTests.cs
git commit -m "Watchdog: read-only dispatcher snapshot and resolution queries"
```

---

### Task 6: Runner — gate, read, email, persist

**Files:**
- Modify: `src/DataLoader.Core/Watchdog/WatchdogRunner.cs`
- Test: `tests/DataLoader.Core.Tests/WatchdogDispatcherRunnerTests.cs`

- [ ] **Step 1: Write the failing tests**

```csharp
using DataLoader.Core.Dispatcher;
using DataLoader.Core.Notifications;
using DataLoader.Core.Watchdog;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

public class WatchdogDispatcherRunnerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.FromHours(-6));

    private sealed class Repo : IWatchdogRepository
    {
        public Task<IReadOnlyList<LoaderLastRun>> GetLastRunsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LoaderLastRun>>(new[] { new LoaderLastRun("NGX", DateTime.Now) });
        public Task<IReadOnlyList<StuckRun>> GetStuckRunsAsync(int h, int d, string? host, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StuckRun>>(Array.Empty<StuckRun>());
        public Task<RecentFailuresResult> GetRecentFailuresAsync(int h, DateTime n, bool s, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>()));
        public Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>()));
        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DailyVolume>>(Array.Empty<DailyVolume>());
        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<VolumeLoaderDay>>(Array.Empty<VolumeLoaderDay>());
    }

    private sealed class DispatcherRepo : IDispatcherWatchRepository
    {
        public DispatcherSnapshot Snapshot = DispatcherSnapshot.NoPasses(Now);
        public Exception? Throw;
        public int SnapshotCalls;

        public Task<DispatcherSnapshot> GetSnapshotAsync(WatchdogDispatcherSettings s, CancellationToken ct)
        {
            SnapshotCalls++;
            if (Throw is not null) throw Throw;
            return Task.FromResult(Snapshot);
        }

        public Task<DispatchResolution> ResolveAsync(IReadOnlyCollection<long> r, IReadOnlyCollection<long> p, CancellationToken ct) =>
            Task.FromResult(new DispatchResolution(new HashSet<long>(), new HashSet<long>()));
    }

    private sealed class Sink : IWatchdogFindingSink
    {
        public WatchdogPassRecord? Pass;
        public Task<WatchdogPersistResult> RecordPassAsync(WatchdogPassRecord pass, CancellationToken ct)
        {
            Pass = pass;
            return Task.FromResult(new WatchdogPersistResult(1, null));
        }
    }

    private sealed class Notifier : IFailureNotifier
    {
        public WatchdogReport? Report;
        public Task<NotificationOutcome> NotifyAsync(INotificationPayload payload, CancellationToken ct)
        {
            Report = payload as WatchdogReport;
            return Task.FromResult(payload.ShouldNotify ? NotificationOutcome.Sent : NotificationOutcome.NothingToReport);
        }
    }

    private static WatchdogSettings Settings() => new()
    {
        Loaders = new(StringComparer.OrdinalIgnoreCase) { ["NGX"] = new WatchdogLoaderSettings { MaxGapHours = 100000 } }
    };

    private static (WatchdogRunner Runner, Sink Sink, Notifier Notifier) Build(
        DispatcherRepo? dispatcherRepo, bool? dispatcherEnabled)
    {
        var sink = new Sink();
        var notifier = new Notifier();
        var runner = dispatcherEnabled is null
            ? new WatchdogRunner(new Repo(), notifier, sink, Options.Create(Settings()), NullLogger<WatchdogRunner>.Instance)
            : new WatchdogRunner(new Repo(), notifier, sink, Options.Create(Settings()), dispatcherRepo,
                Options.Create(new DispatcherSettings { Enabled = dispatcherEnabled.Value }), NullLogger<WatchdogRunner>.Instance);
        return (runner, sink, notifier);
    }

    private static DispatcherSnapshot Healthy(params DispatchEvent[] events) =>
        new(true, Now, Now.AddMinutes(-3), Now.AddMinutes(-3), null, events);

    [Fact]
    public async Task OldConstructor_ChecksNoDispatcherSignal()
    {
        var (runner, sink, _) = Build(null, null);
        Assert.Equal(0, await runner.RunAsync(default));
        Assert.DoesNotContain("DISPATCHER_SILENT", sink.Pass!.SignalsChecked);
        Assert.DoesNotContain("DISPATCH_FAILED", sink.Pass.SignalsDegraded);
        Assert.False(sink.Pass.DispatcherSwitchedOff);
    }

    [Fact]
    public async Task Disabled_DoesNotQuery_AndIsMarkedSwitchedOff()
    {
        var repo = new DispatcherRepo();
        var (runner, sink, _) = Build(repo, false);
        await runner.RunAsync(default);
        Assert.Equal(0, repo.SnapshotCalls);
        Assert.DoesNotContain("DISPATCHER_SILENT", sink.Pass!.SignalsChecked);
        Assert.True(sink.Pass.DispatcherSwitchedOff);
    }

    [Fact]
    public async Task NoPassesYet_IsNotActive_AndNotSwitchedOff()
    {
        var repo = new DispatcherRepo { Snapshot = DispatcherSnapshot.NoPasses(Now) };
        var (runner, sink, notifier) = Build(repo, true);
        Assert.Equal(0, await runner.RunAsync(default));
        Assert.Equal(1, repo.SnapshotCalls);
        Assert.DoesNotContain("DISPATCHER_SILENT", sink.Pass!.SignalsChecked);
        Assert.False(sink.Pass.DispatcherSwitchedOff);
        Assert.False(notifier.Report!.ShouldNotify);
    }

    [Fact]
    public async Task Healthy_ChecksBothSignals_AndReportsNothing()
    {
        var (runner, sink, notifier) = Build(new DispatcherRepo { Snapshot = Healthy() }, true);
        await runner.RunAsync(default);
        Assert.Contains("DISPATCHER_SILENT", sink.Pass!.SignalsChecked);
        Assert.Contains("DISPATCH_FAILED", sink.Pass.SignalsChecked);
        Assert.Equal(WatchdogPassStatus.Complete, sink.Pass.Status);
        Assert.DoesNotContain(sink.Pass.Findings, f => f.Signal.StartsWith("DISPATCH"));
        Assert.False(notifier.Report!.ShouldNotify);
    }

    [Fact]
    public async Task Silent_IsPersisted_AndEmailed()
    {
        var snapshot = new DispatcherSnapshot(true, Now, Now.AddMinutes(-40), Now.AddMinutes(-40), null, Array.Empty<DispatchEvent>());
        var (runner, sink, notifier) = Build(new DispatcherRepo { Snapshot = snapshot }, true);
        await runner.RunAsync(default);
        Assert.Contains(sink.Pass!.Findings, f => f.FindingKey == "DISPATCHER_SILENT");
        Assert.NotNull(notifier.Report!.DispatcherSilent);
        Assert.Contains("dispatcher silent", notifier.Report.BuildMessage().Subject);
    }

    [Fact]
    public async Task FailedAndHealedEvents_FailedIsEmailed_HealedIsSuppressedOnly()
    {
        var failed = new DispatchEvent(DispatchEventKind.RequestFailed, 5, null, "NGX", "Scheduled", Now.AddMinutes(-20), "x", false);
        var healed = new DispatchEvent(DispatchEventKind.Killed, 4, null, "NGX", "Scheduled", Now.AddMinutes(-50), null, true);
        var (runner, sink, notifier) = Build(new DispatcherRepo { Snapshot = Healthy(failed, healed) }, true);

        await runner.RunAsync(default);

        Assert.Contains(sink.Pass!.Findings, f => f.FindingKey == "DISPATCH_FAILED|5" && !f.IsSuppressed);
        Assert.Contains(sink.Pass.Findings, f => f.FindingKey == "DISPATCH_FAILED|4" && f.IsSuppressed);
        Assert.Equal(new long?[] { 5 }, notifier.Report!.DispatchFailures.Select(e => e.RequestId));
    }

    [Fact]
    public async Task QueryFailure_DegradesBoth_IsEmailed_ExitZero()
    {
        var (runner, sink, notifier) = Build(new DispatcherRepo { Throw = new InvalidOperationException("boom") }, true);
        Assert.Equal(0, await runner.RunAsync(default));
        Assert.Equal(WatchdogPassStatus.Degraded, sink.Pass!.Status);
        Assert.Contains("DISPATCHER_SILENT", sink.Pass.SignalsDegraded);
        Assert.Contains("DISPATCH_FAILED", sink.Pass.SignalsDegraded);
        Assert.Contains(sink.Pass.Findings, f => f.FindingKey == "DEGRADED|DISPATCHER_QUERY");
        Assert.Contains(notifier.Report!.Degraded, d => d.StartsWith("dispatcher ("));
    }
}
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter WatchdogDispatcherRunnerTests`
Expected: build FAIL (no 7-argument constructor).

- [ ] **Step 3: Implement**

Add `using DataLoader.Core.Dispatcher;`. Fields and constructors:

```csharp
    private readonly IDispatcherWatchRepository? _dispatcherRepository;
    private readonly DispatcherSettings? _dispatcherSettings;

    /// <summary>Without the dispatcher signals (they need both dispatcher arguments of the other constructor).</summary>
    public WatchdogRunner(
        IWatchdogRepository repository,
        IFailureNotifier notifier,
        IWatchdogFindingSink findingSink,
        IOptions<WatchdogSettings> settings,
        ILogger<WatchdogRunner> logger)
        : this(repository, notifier, findingSink, settings, null, null, logger)
    {
    }

    /// <summary>
    /// The one DI uses (the longest it can satisfy). With either dispatcher argument null the dispatcher signals
    /// are never active, exactly as with the five-argument constructor.
    /// </summary>
    public WatchdogRunner(
        IWatchdogRepository repository,
        IFailureNotifier notifier,
        IWatchdogFindingSink findingSink,
        IOptions<WatchdogSettings> settings,
        IDispatcherWatchRepository? dispatcherRepository,
        IOptions<DispatcherSettings>? dispatcherSettings,
        ILogger<WatchdogRunner> logger)
    {
        _repository = repository;
        _notifier = notifier;
        _findingSink = findingSink;
        _settings = settings.Value;
        _dispatcherRepository = dispatcherRepository;
        _dispatcherSettings = dispatcherSettings?.Value;
        _logger = logger;
    }
```

The check, next to `CheckDataVolumeAsync`:

```csharp
    /// <summary>Whether the dispatcher signals ran this pass, and what they found.</summary>
    private readonly record struct DispatcherCheck(bool InScope, bool SwitchedOff, WatchdogDispatcherResult? Result)
    {
        public static readonly DispatcherCheck Inactive = new(false, false, null);
        public static readonly DispatcherCheck Off = new(false, true, null);
    }

    /// <summary>
    /// The dispatcher signals (spec B §5). Active only with <c>Platform:Dispatcher:Enabled</c> AND at least one
    /// <c>core.DispatcherPass</c> row: the release ships before <c>\DLP\Dispatcher</c> exists, and creating the
    /// task is what switches the signals on.
    /// <list type="bullet">
    /// <item>No dispatcher wiring → inactive, no query.</item>
    /// <item>Enabled = false → inactive, no query, <c>SwitchedOff</c> (the sink closes leftovers).</item>
    /// <item>No passes yet (or no tables) → inactive; nothing opens, nothing closes.</item>
    /// <item>A read or the evaluation throws → <c>DISPATCHER_QUERY</c>, both signals degraded.</item>
    /// </list>
    /// </summary>
    private async Task<DispatcherCheck> CheckDispatcherAsync(List<DegradedCheck> degraded, CancellationToken cancellationToken)
    {
        if (_dispatcherRepository is null || _dispatcherSettings is null) return DispatcherCheck.Inactive;
        if (!_dispatcherSettings.Enabled) return DispatcherCheck.Off;

        var settings = _settings.Dispatcher ?? new WatchdogDispatcherSettings();
        try
        {
            var snapshot = await _dispatcherRepository.GetSnapshotAsync(settings, cancellationToken).ConfigureAwait(false);
            if (!snapshot.HasPasses)
            {
                _logger.LogInformation(
                    "Watchdog: no dispatcher pass recorded yet; DISPATCHER_SILENT and DISPATCH_FAILED are not active");
                return DispatcherCheck.Inactive;
            }

            // Inside the catch, like the volume check: an evaluation bug degrades only these two signals.
            var result = WatchdogDispatcherEvaluator.Evaluate(snapshot, settings);

            foreach (var h in result.Healed)
                _logger.LogInformation("Watchdog: dispatch event already healed — {Line}", WatchdogReport.DispatchLine(h));

            _logger.LogInformation(
                "Watchdog: dispatcher {Silent}, {Failures} dispatch failure(s), {Healed} healed",
                result.Silent is null ? "healthy" : "SILENT", result.Failures.Count, result.Healed.Count);

            return new DispatcherCheck(true, false, result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Watchdog could not check the dispatcher; continuing with the rest of the pass");
            degraded.Add(DegradedReason(WatchdogDegradedCodes.DispatcherQuery, "dispatcher", ex));
            return new DispatcherCheck(true, false, null);
        }
    }
```

In `RunAsync`, directly after the `CheckDataVolumeAsync` call (before `emailDegraded` is built, so a `DISPATCHER_QUERY` line is emailed):

```csharp
        var dispatcher = await CheckDispatcherAsync(degraded, cancellationToken).ConfigureAwait(false);
```

After the `WithVolumeAnomalies` line:

```csharp
        if (dispatcher.Result is { } dispatched && (dispatched.Silent is not null || dispatched.Failures.Count > 0))
            report = report.WithDispatcher(dispatched);
```

In the persistence lambda, replace the `ComputeSignals` and `BuildFindings` calls and set the new member:

```csharp
                var (signalsChecked, signalsDegraded) =
                    WatchdogFindingMapper.ComputeSignals(degraded.Select(d => d.Code), volumeInScope, dispatcher.InScope);
                return new WatchdogPassRecord(
                    startedAtUtc,
                    Environment.MachineName,
                    degraded.Count > 0 ? WatchdogPassStatus.Degraded : WatchdogPassStatus.Complete,
                    signalsChecked,
                    signalsDegraded,
                    WatchdogFindingMapper.BuildFindings(
                        reportForPersistence, failuresResult.Suppressed, degraded, _settings, volume?.Anomalies,
                        dispatcher.Result),
                    WatchdogFindingMapper.AppVersionFromBaseDirectory(AppContext.BaseDirectory))
                {
                    Volume = volume,
                    DispatcherSwitchedOff = dispatcher.SwitchedOff
                };
```

Leave the history-failure path alone: with `HISTORY_QUERY` the pass checks nothing and returns before the dispatcher check, which is correct (the database is probably down).

- [ ] **Step 4: Run tests**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "Watchdog"`
Expected: PASS, every pre-existing runner test unchanged (they use the five-argument constructor).

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Core/Watchdog/WatchdogRunner.cs tests/DataLoader.Core.Tests/WatchdogDispatcherRunnerTests.cs
git commit -m "Watchdog: run the dispatcher check, gated on Enabled and at least one pass"
```

---

### Task 7: Sink — hints, switched-off leftovers, carry-forward

**Files:**
- Modify: `src/DataLoader.Core/Watchdog/WatchdogFindingSink.cs`
- Test: `tests/DataLoader.Core.Tests/WatchdogDispatcherSinkTests.cs`

- [ ] **Step 1: Write the failing tests**

```csharp
using DataLoader.Core.Watchdog;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

public class WatchdogDispatcherSinkTests
{
    private sealed class Store : IWatchdogFindingStore
    {
        public List<OpenWatchdogFinding> Open = new();
        public WatchdogPassRecord? Recorded;
        public IReadOnlyList<WatchdogResolutionHint> Hints = Array.Empty<WatchdogResolutionHint>();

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

    private sealed class Repo : IWatchdogRepository
    {
        public Task<IReadOnlyList<LoaderLastRun>> GetLastRunsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<StuckRun>> GetStuckRunsAsync(int h, int d, string? host, CancellationToken ct) => throw new NotSupportedException();
        public Task<RecentFailuresResult> GetRecentFailuresAsync(int h, DateTime n, bool s, CancellationToken ct) => throw new NotSupportedException();
        public Task<RecentFailuresResult> ResolveFailuresByRunIdAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            Task.FromResult(new RecentFailuresResult(Array.Empty<RecentFailure>(), Array.Empty<RecentFailure>()));
        public Task<IReadOnlyList<DailyVolume>> GetDailyVolumesAsync(DateOnly f, DateOnly t, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<VolumeLoaderDay>> GetVolumeExcludedDaysAsync(DateOnly f, DateOnly t, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class DispatcherRepo : IDispatcherWatchRepository
    {
        public DispatchResolution Resolution = new(new HashSet<long>(), new HashSet<long>());
        public Exception? Throw;
        public (IReadOnlyCollection<long> Requests, IReadOnlyCollection<long> Passes)? Asked;

        public Task<DispatcherSnapshot> GetSnapshotAsync(WatchdogDispatcherSettings s, CancellationToken ct) => throw new NotSupportedException();

        public Task<DispatchResolution> ResolveAsync(IReadOnlyCollection<long> r, IReadOnlyCollection<long> p, CancellationToken ct)
        {
            Asked = (r, p);
            if (Throw is not null) throw Throw;
            return Task.FromResult(Resolution);
        }
    }

    private static WatchdogSettings Settings() => new()
    {
        Loaders = new(StringComparer.OrdinalIgnoreCase) { ["NGX"] = new WatchdogLoaderSettings { MaxGapHours = 2 } }
    };

    private static WatchdogPassRecord Pass(bool dispatcherInScope, bool switchedOff = false, params string[] codes)
    {
        var (chk, deg) = WatchdogFindingMapper.ComputeSignals(codes, false, dispatcherInScope);
        return new WatchdogPassRecord(DateTime.UtcNow, "H",
            codes.Length > 0 ? WatchdogPassStatus.Degraded : WatchdogPassStatus.Complete,
            chk, deg, Array.Empty<WatchdogFindingRow>(), null) { DispatcherSwitchedOff = switchedOff };
    }

    private static WatchdogFindingSink Sink(Store store, DispatcherRepo? repo) =>
        new(store, new Repo(), Options.Create(Settings()), repo, NullLogger<WatchdogFindingSink>.Instance);

    private static OpenWatchdogFinding Open(string key, string signal = "DISPATCH_FAILED") => new(key, signal, null, null);

    [Fact]
    public async Task LeftTheWindow_HealedIsSelfHealed_OthersAgedOut()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42"), Open("DISPATCH_FAILED|43"), Open("DISPATCH_FAILED|pass:7") } };
        var repo = new DispatcherRepo { Resolution = new(new HashSet<long> { 42 }, new HashSet<long>()) };

        await Sink(store, repo).RecordPassAsync(Pass(true), default);

        Assert.Equal(new long[] { 42, 43 }, repo.Asked!.Value.Requests);
        Assert.Equal(new long[] { 7 }, repo.Asked.Value.Passes);
        var hints = store.Hints.ToDictionary(h => h.FindingKey, h => h.ResolutionReason);
        Assert.Equal("SelfHealed", hints["DISPATCH_FAILED|42"]);
        Assert.Equal("AgedOutUnresolved", hints["DISPATCH_FAILED|43"]);
        Assert.Equal("AgedOutUnresolved", hints["DISPATCH_FAILED|pass:7"]);
    }

    [Fact]
    public async Task ResolutionFails_DegradesDispatchFailed_AndClosesNothing()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42") } };
        var repo = new DispatcherRepo { Throw = new InvalidOperationException("db") };

        await Sink(store, repo).RecordPassAsync(Pass(true), default);

        Assert.DoesNotContain("DISPATCH_FAILED", store.Recorded!.SignalsChecked);
        Assert.Contains("DISPATCH_FAILED", store.Recorded.SignalsDegraded);
        Assert.Contains("DISPATCHER_SILENT", store.Recorded.SignalsChecked);
        Assert.Equal(WatchdogPassStatus.Degraded, store.Recorded.Status);
        Assert.Contains(store.Recorded.Findings, f => f.FindingKey == "DEGRADED|DISPATCH_RESOLUTION");
        Assert.DoesNotContain(store.Hints, h => h.FindingKey.StartsWith("DISPATCH_FAILED"));
    }

    [Fact]
    public async Task NotInScope_NotSwitchedOff_LeavesLeftoversAlone()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42"), Open("DISPATCHER_SILENT", "DISPATCHER_SILENT") } };
        var repo = new DispatcherRepo();

        await Sink(store, repo).RecordPassAsync(Pass(false), default);

        Assert.Null(repo.Asked);
        Assert.DoesNotContain("DISPATCHER_SILENT", store.Recorded!.SignalsChecked);
        Assert.DoesNotContain("DISPATCH_FAILED", store.Recorded.SignalsChecked);
    }

    [Fact]
    public async Task SwitchedOff_WithLeftovers_ChecksBoth_SoTheyClose()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42"), Open("DISPATCHER_SILENT", "DISPATCHER_SILENT") } };
        var repo = new DispatcherRepo();

        await Sink(store, repo).RecordPassAsync(Pass(false, switchedOff: true), default);

        Assert.Contains("DISPATCHER_SILENT", store.Recorded!.SignalsChecked);
        Assert.Contains("DISPATCH_FAILED", store.Recorded.SignalsChecked);
        Assert.Equal("AgedOutUnresolved", Assert.Single(store.Hints, h => h.FindingKey == "DISPATCH_FAILED|42").ResolutionReason);
    }

    [Fact]
    public async Task SwitchedOff_NothingOpen_IsUnchanged()
    {
        var store = new Store();
        await Sink(store, new DispatcherRepo()).RecordPassAsync(Pass(false, switchedOff: true), default);
        Assert.DoesNotContain("DISPATCHER_SILENT", store.Recorded!.SignalsChecked);
    }

    [Fact]
    public async Task DegradedByQuery_CarriesAnOpenResolutionDegradation_Forward()
    {
        var store = new Store { Open = { Open("DEGRADED|DISPATCH_RESOLUTION", "DEGRADED") } };
        await Sink(store, new DispatcherRepo()).RecordPassAsync(Pass(true, false, WatchdogDegradedCodes.DispatcherQuery), default);
        Assert.Contains(store.Recorded!.Findings, f => f.FindingKey == "DEGRADED|DISPATCH_RESOLUTION");
    }

    [Fact]
    public async Task NoDispatcherRepository_StillHintsAgedOut()
    {
        var store = new Store { Open = { Open("DISPATCH_FAILED|42") } };
        await Sink(store, null).RecordPassAsync(Pass(true), default);
        Assert.Equal("AgedOutUnresolved", Assert.Single(store.Hints).ResolutionReason);
    }
}
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter WatchdogDispatcherSinkTests`
Expected: build FAIL (no constructor taking `IDispatcherWatchRepository`).

- [ ] **Step 3: Implement**

Constructors (keep the four-argument one for the existing tests):

```csharp
    private readonly IDispatcherWatchRepository? _dispatcherRepository;

    public WatchdogFindingSink(
        IWatchdogFindingStore store,
        IWatchdogRepository repository,
        IOptions<WatchdogSettings> settings,
        ILogger<WatchdogFindingSink> logger)
        : this(store, repository, settings, null, logger)
    {
    }

    /// <summary>The one DI uses. A null <paramref name="dispatcherRepository"/> hints every closing DISPATCH_FAILED AgedOutUnresolved.</summary>
    public WatchdogFindingSink(
        IWatchdogFindingStore store,
        IWatchdogRepository repository,
        IOptions<WatchdogSettings> settings,
        IDispatcherWatchRepository? dispatcherRepository,
        ILogger<WatchdogFindingSink> logger)
    {
        _store = store;
        _repository = repository;
        _settings = settings.Value;
        _dispatcherRepository = dispatcherRepository;
        _logger = logger;
    }
```

In `RecordPassAsync`, inside `if (signalsChecked.Count > 0)`, directly after `var open = …`:

```csharp
            // The dispatcher was switched off (Platform:Dispatcher:Enabled = false) while some of its findings
            // are still open: declare both signals checked so they close (SILENT → NotDetected, DISPATCH_FAILED →
            // the hints below). Not when it simply has not run yet: that never leaves anything open.
            if (pass.DispatcherSwitchedOff &&
                !WatchdogSignals.Dispatcher.Any(s => signalsChecked.Contains(s) || signalsDegraded.Contains(s)) &&
                open.Any(o => WatchdogSignals.Dispatcher.Contains(o.Signal)))
                signalsChecked.AddRange(WatchdogSignals.Dispatcher);

            DispatchResolution? dispatchResolution = null;
            if (signalsChecked.Contains(WatchdogSignals.DispatchFailed) && _dispatcherRepository is not null)
            {
                var (requestIds, passIds) = WatchdogFindingMapper.DispatchFailedToResolve(open, findings);
                if (requestIds.Count + passIds.Count > 0)
                {
                    // Own sub-budget, as for FAILED: a slow read must degrade DISPATCH_FAILED, not lose the pass.
                    using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    resolveCts.CancelAfter(ResolutionBudget);
                    try
                    {
                        dispatchResolution = await _dispatcherRepository
                            .ResolveAsync(requestIds, passIds, resolveCts.Token)
                            .WaitAsync(ResolutionBudget, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex,
                            "Watchdog could not resolve {Count} open DISPATCH_FAILED finding(s); DISPATCH_FAILED is " +
                            "treated as degraded for this pass and none will be closed", requestIds.Count + passIds.Count);

                        var reason = ex is TimeoutException or OperationCanceledException
                            ? $"timed out after {ResolutionBudget.TotalSeconds:F0}s"
                            : $"{ex.GetType().Name}: {ErrorTextRedactor.Clean(ex.Message, WatchdogFindingMapper.MaxReasonChars)}";
                        findings.Add(WatchdogFindingMapper.DegradedRow(new DegradedCheck(
                            WatchdogDegradedCodes.DispatchResolution, $"dispatch resolution ({reason})", reason)));
                        Degrade(WatchdogSignals.DispatchFailed);
                    }
                }
            }
            else if (signalsDegraded.Contains(WatchdogSignals.DispatchFailed))
            {
                // DISPATCH_FAILED could not be checked, so DISPATCH_RESOLUTION had no chance to succeed: keep it open.
                const string key = WatchdogSignals.Degraded + "|" + WatchdogDegradedCodes.DispatchResolution;
                if (open.Any(o => string.Equals(o.FindingKey, key, StringComparison.OrdinalIgnoreCase)) &&
                    !findings.Any(f => string.Equals(f.FindingKey, key, StringComparison.OrdinalIgnoreCase)))
                {
                    const string carried = "not re-attempted: DISPATCH_FAILED could not be checked this pass";
                    findings.Add(WatchdogFindingMapper.DegradedRow(new DegradedCheck(
                        WatchdogDegradedCodes.DispatchResolution, $"dispatch resolution ({carried})", carried)));
                }
            }
```

After `hints = WatchdogFindingMapper.BuildHints(open, findings, _settings, resolution);`:

```csharp
            if (signalsChecked.Contains(WatchdogSignals.DispatchFailed))
                hints = hints.Concat(WatchdogFindingMapper.BuildDispatchHints(open, findings, dispatchResolution)).ToList();
```

Replace `DegradeFailed()` with a general local function and update its one existing call to `Degrade(WatchdogSignals.Failed)`:

```csharp
        void Degrade(string signal)
        {
            signalsChecked.Remove(signal);
            if (!signalsDegraded.Contains(signal))
                signalsDegraded.Add(signal);
            if (status == WatchdogPassStatus.Complete)
                status = WatchdogPassStatus.Degraded;
        }
```

Extend the class doc comment with one paragraph: `DISPATCH_FAILED is resolved the same way through IDispatcherWatchRepository.ResolveAsync (DEGRADED|DISPATCH_RESOLUTION on failure); with Platform:Dispatcher:Enabled = false the sink closes any dispatcher finding still open.`

- [ ] **Step 4: Run tests**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "Watchdog"`
Expected: PASS, every pre-existing sink test unchanged.

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Core/Watchdog/WatchdogFindingSink.cs tests/DataLoader.Core.Tests/WatchdogDispatcherSinkTests.cs
git commit -m "Watchdog: close DISPATCH_FAILED like FAILED; close dispatcher leftovers when it is switched off"
```

---

### Task 8: Host wiring and config

**Files:**
- Modify: `src/DataLoader.Host/Program.cs` (the watchdog registrations, ~line 394-401)
- Modify: `src/DataLoader.Host/appsettings.json` (`Platform:Watchdog`)
- Test: `tests/DataLoader.Host.Tests/BuildServiceProviderTests.cs`

- [ ] **Step 1: Write the failing tests** (in `BuildServiceProviderTests`, next to the existing `DispatcherRunner` resolution test; `Config(...)` is that class's helper)

```csharp
    [Fact]
    public void WatchdogRunner_AndSink_AreBuiltWithTheDispatcherReads()
    {
        var configuration = Config(
            ("Platform:LoadLogConnectionString", "Server=.;Database=x;Integrated Security=true"),
            ("Platform:Notifications:Enabled", "false"));

        using var services = Program.BuildServiceProvider(
            configuration,
            Array.Empty<ILoaderModule>(),
            Array.Empty<string>(),
            NullLogger.Instance);

        var runner = services.GetRequiredService<DataLoader.Core.Watchdog.WatchdogRunner>();
        var sink = services.GetRequiredService<DataLoader.Core.Watchdog.IWatchdogFindingSink>();

        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var runnerType = typeof(DataLoader.Core.Watchdog.WatchdogRunner);
        Assert.NotNull(runnerType.GetField("_dispatcherRepository", flags)!.GetValue(runner));
        Assert.NotNull(runnerType.GetField("_dispatcherSettings", flags)!.GetValue(runner));
        Assert.NotNull(sink.GetType().GetField("_dispatcherRepository", flags)!.GetValue(sink));
    }

    [Fact]
    public void ShippedAppsettings_BindsWatchdogDispatcherThresholds()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "DataLoader.Host", "appsettings.json");
        var config = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(path), optional: false).Build();
        var settings = new DataLoader.Core.Watchdog.WatchdogSettings();
        config.GetSection(DataLoader.Core.Watchdog.WatchdogSettings.SectionName).Bind(settings);

        Assert.Equal(15, settings.Dispatcher.SilentAfterMinutes);
        Assert.Equal(15, settings.Dispatcher.QueuedTooLongMinutes);
        Assert.Equal(10, settings.Dispatcher.LaunchLostAfterMinutes);
        Assert.Equal(2, settings.Dispatcher.ReportWindowHours);
    }
```

`AddJsonFile` and `Bind` need `Microsoft.Extensions.Configuration.Json` and `.Binder`; the Host test project gets both through its reference to `DataLoader.Host`. If the build says otherwise, add the missing `using` (not a package) and report it. The second test passes even before Step 3 because the defaults equal the shipped values; it pins the shipped file once the section exists. Make it fail first by temporarily asserting `16`, see it fail, then restore `15`.

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/DataLoader.Host.Tests/DataLoader.Host.Tests.csproj -c Release --filter BuildServiceProviderTests`
Expected: `WatchdogRunner_AndSink_AreBuiltWithTheDispatcherReads` FAILS (`_dispatcherRepository` is null: `IDispatcherWatchRepository` is not registered, so DI picks the shorter constructors).

- [ ] **Step 3: Implement**

`Program.cs`, after `services.AddSingleton<IWatchdogRepository, SqlWatchdogRepository>();`:

```csharp
        // Dispatcher signals (DISPATCHER_SILENT / DISPATCH_FAILED). Registering this is what makes DI pick the
        // WatchdogRunner / WatchdogFindingSink constructors that take it; Platform:Dispatcher:Enabled and the
        // first core.DispatcherPass row decide at run time whether the signals are active.
        services.AddSingleton<IDispatcherWatchRepository, SqlDispatcherWatchRepository>();
```

Confirm `services.Configure<DispatcherSettings>(…)` (line ~405) is registered in every mode, not only under `--dispatch`; if it is mode-specific, move it so the watchdog gets `IOptions<DispatcherSettings>` too, and say so in your report.

`appsettings.json`, inside `Platform:Watchdog`, after `"PersistTimeoutSeconds": 60,`:

```json
      "Dispatcher": {
        "SilentAfterMinutes": 15,
        "QueuedTooLongMinutes": 15,
        "LaunchLostAfterMinutes": 10,
        "ReportWindowHours": 2
      },
```

- [ ] **Step 4: Run tests**

Run: `dotnet test tests/DataLoader.Host.Tests/DataLoader.Host.Tests.csproj -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Host/Program.cs src/DataLoader.Host/appsettings.json tests/DataLoader.Host.Tests/BuildServiceProviderTests.cs
git commit -m "Host: wire the watchdog's dispatcher reads; Platform:Watchdog:Dispatcher thresholds"
```

---

### Task 9: Docs and full verification

**Files:**
- Modify: `docs/runbooks/watchdog-findings.md`
- Modify: `CLAUDE.md` (the "Failure notifications and the watchdog" section)
- Modify: `docs/superpowers/plans/2026-11-27-loader-dispatcher-00-index.md`

- [ ] **Step 1: Runbook.** Add a section `## DISPATCHER_SILENT and DISPATCH_FAILED` after the `DATA_VOLUME` section, in the same style, covering:
  - when they are active (Enabled AND ≥ 1 `core.DispatcherPass` row; creating `\DLP\Dispatcher` switches them on, no release needed);
  - `DISPATCHER_SILENT`: the three reasons, key, Warning, closes NotDetected; the DbaAgent heartbeat (`MAX(core.DispatcherPass.StartedAt)`) is the first line of defence, this is the second (spec A.8);
  - `DISPATCH_FAILED`: the seven kinds in one table (kind → what it means → what to do), keys per request / per pass, healed → suppressed SelfHealed, leaving the window → SelfHealed / AgedOutUnresolved, `DEGRADED|DISPATCH_RESOLUTION`;
  - `DEGRADED|DISPATCHER_QUERY`;
  - switching off (`Platform:Dispatcher:Enabled = false`) closes leftovers;
  - the settings table (`Platform:Watchdog:Dispatcher`, defaults, clamps);
  - two read-only queries for the operator: open dispatcher findings (`SELECT … FROM core.vw_WatchdogFinding_Open WHERE Signal IN ('DISPATCHER_SILENT','DISPATCH_FAILED')`) and the last 2 hours of non-Started requests (`SELECT TOP (50) r.RequestId, li.Name, r.RunRequestStatusId, r.StartedAt, r.KilledAt, r.LaunchRecordedAt, r.Detail FROM core.LoaderRunRequest r JOIN core.LoaderInfo li ON li.Id = r.LoaderId ORDER BY r.RequestId DESC`). Put a `USE DataLoaderPlatform;` line before each query block.

- [ ] **Step 2: CLAUDE.md.** In "Failure notifications and the watchdog", after the `DATA_VOLUME` paragraph, add one paragraph (≤ 12 lines): the two signals, active only with `Platform:Dispatcher:Enabled` AND a pass row; read through `SqlDispatcherWatchRepository` (inline SELECTs, read-only); a healed event is suppressed like FAILED; the four silent traps — (1) zero passes is NOT "switched off", so nothing closes before the dispatcher's first pass; (2) a LaunchLost request is never retried, by design, so the finding is the only signal; (3) `SlotMissed` is matched on `SlotPlanner.MissedDetail`, so changing that text without the contract test breaks detection; (4) `NoProcessStartTime` means the run-deadline kill is off for that run.

- [ ] **Step 3: Plan index.** Set Plan 3's status to `Done 2026-11-27 (reviewed)` and add, under "SQL ↔ C# contract", one bullet: `Watchdog (Plan 3) reads core.DispatcherPass / core.LoaderRunRequest with inline SELECTs (SqlDispatcherWatchRepository): status ids 1-4, RunRequestType.Code, LoaderInfo.Name, SlotPlanner.MissedDetail as a parameter. A rename in 010 must update SqlDispatcherWatchRepositoryContractTests.`

- [ ] **Step 4: Full verification**

Run, and paste the summary lines into your report:

```bash
dotnet build DataLoaderPlatform.sln -c Release
dotnet test DataLoaderPlatform.sln -c Release
```

```powershell
.\scripts\Test-SqlParses.ps1
```

Expected: build 0 errors (the one pre-existing warning may remain); every test project passes; `137 file(s) checked, 0 failed` (no SQL file changed in this plan).

- [ ] **Step 5: Commit**

```bash
git add docs/runbooks/watchdog-findings.md CLAUDE.md docs/superpowers/plans/2026-11-27-loader-dispatcher-00-index.md
git commit -m "Docs: watchdog dispatcher signals (runbook, CLAUDE.md, plan index)"
```

---

## Spec coverage

| Spec item | Where |
|---|---|
| B §5: constants next to `DataVolume` | Task 1 |
| B §5 / test 15: gate Enabled AND ≥ 1 pass; none raised with no passes | Tasks 5 (exists + HasPasses), 6 (`NoPassesYet_IsNotActive…`) |
| B §5: SILENT on no completed pass in 15 min / oldest Queued > 15 min; one finding | Tasks 2, 3 |
| B §5: DISPATCH_FAILED per RequestId; Summary names loader, type, Detail | Tasks 3 (`DispatchLine`, key), 5 |
| B §5: persisted through the existing sink | Tasks 3, 6, 7 |
| A.9: DISPATCH_FAILED closes like FAILED; SILENT closes NotDetected | Task 7 (hints); 007 already closes both (Plan 1) |
| Test 16: unchanged with Enabled = false | Task 6 (`Disabled_DoesNotQuery…`, `OldConstructor_…`) |
| Plan 2 follow-ups: stuck "launching", unfinished passes, killed runs | `LaunchLost`, `PassUnfinished`, `Killed` kinds (Task 5) |
| A.8 heartbeat (DbaAgent) | Documented in the runbook (Task 9); DbaAgent repo owns it |

Not in this plan: "a Started request with no `core.LoaderRun` soon after" (a launched process that died at once). `OVERDUE` already catches a loader that stops running, and correlating requests with runs needs the run-id plumbing Plan 4 adds (`DLP_SCHEDULED_AT`); revisit after Plan 4.
