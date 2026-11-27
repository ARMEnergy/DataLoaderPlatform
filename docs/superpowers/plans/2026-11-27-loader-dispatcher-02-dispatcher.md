# Loader Dispatcher — Plan 2: the `--dispatch` mode

> **Implementation note (2026-11-27):** review fixes changed the store, runner, inspector and 010 after this plan was written; the code in the repo, not the code blocks below, is authoritative.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `DataLoader.Host.exe --dispatch` runs one dispatcher pass: kill loaders it started that overran their deadline, turn due cron slots into requests, start Queued requests as separate processes (or through their `\DLP\` task), and record the pass.

**Architecture:** New namespace `DataLoader.Core.Dispatcher`. A pure `SlotPlanner` (Cronos, Central time) decides which slots to record. `DispatcherRunner` orchestrates one pass over four seams: `IDispatcherStore` (the `sql/Core/010` procs, one connection holding the `DataLoader:Dispatcher` app lock), `ILoaderProcessLauncher` (Win32 `CreateProcess`, no inherited handles, breakaway from the task's job), `ITaskSchedulerClient` (Task Scheduler COM API for source-1 loaders) and `IProcessInspector` (start time + tree kill). The host gains a `--dispatch` flag and `Dispatcher.cmd` launcher.

**Tech Stack:** .NET 8, Cronos 0.8.4, Microsoft.Data.SqlClient, `TimeProvider`, xUnit, Windows Task Scheduler COM (`Schedule.Service`), kernel32 P/Invoke.

**Spec:** `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md` (Part A overrides Part B). **SQL contract:** `sql/Core/010_CreateLoaderDispatcher.sql` as committed, and the "SQL ↔ C# contract" section of `docs/superpowers/plans/2026-11-27-loader-dispatcher-00-index.md`.

**Rules for every task (from CLAUDE.md):**
- 🔒 Never write to `ARMH-OPSDB01` (no SQL, no files, no tasks). No task here needs a server. Ignore DEV databases entirely (owner instruction 2026-11-27).
- Never run `scripts\Deploy-Release.ps1`, `Release.ps1` (except `-DryRun`/`-SelfTest`), `Generate-Launchers.ps1` against a real platform root, or anything under `C:\ETL_Tools\`.
- Tests: `src/DataLoader.Core/**` and `src/DataLoader.Host/**` change, so the final gate is solution-wide (`dotnet test DataLoaderPlatform.sln -c Release`). Per task, run the named test classes.
- Commit messages end with a blank line then `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
- Times: everything the dispatcher stores or passes is US Central `DateTimeOffset` (spec A.1).

---

## File structure

| File | Action | Responsibility |
|---|---|---|
| `src/DataLoader.Core/DataLoader.Core.csproj` | Modify | Add `Cronos` 0.8.4 |
| `src/DataLoader.Core/Dispatcher/DispatcherSettings.cs` | Create | `Platform:Dispatcher` settings |
| `src/DataLoader.Core/Dispatcher/DispatcherIds.cs` | Create | Lookup ids from 010 as enums |
| `src/DataLoader.Core/Dispatcher/DispatcherModels.cs` | Create | Records passed between store, planner and runner |
| `src/DataLoader.Core/Dispatcher/CentralTime.cs` | Create | The one Central time zone + conversions |
| `src/DataLoader.Core/Dispatcher/SlotPlanner.cs` | Create | Pure: schedules + cron + now → slot decisions + errors |
| `src/DataLoader.Core/Dispatcher/IDispatcherStore.cs` | Create | Store/session interfaces |
| `src/DataLoader.Core/Dispatcher/SqlDispatcherStore.cs` | Create | Calls the 010 procs; holds the dispatcher app lock |
| `src/DataLoader.Core/Dispatcher/ProcessInspector.cs` | Create | Process start time (Central) and tree kill |
| `src/DataLoader.Core/Dispatcher/LoaderProcessLauncher.cs` | Create | Starts `<PlatformRoot>\<Name>.cmd` via `CreateProcess` |
| `src/DataLoader.Core/Dispatcher/TaskSchedulerClient.cs` | Create | Task state / run via COM; `TaskNameRule` |
| `src/DataLoader.Core/Dispatcher/DispatcherRunner.cs` | Create | One pass |
| `src/DataLoader.Host/HostArguments.cs` | Modify | `--dispatch` |
| `src/DataLoader.Host/Program.cs` | Modify | Wire the dispatcher mode and services |
| `src/DataLoader.Host/appsettings.json` | Modify | `Platform:Dispatcher` keys |
| `scripts/templates/Launcher.cmd.template` | Modify | `Dispatcher.cmd` passes `--dispatch` |
| `scripts/lib/LauncherGeneration.ps1` | Modify | Always generate `Dispatcher.cmd` |
| `scripts/Generate-Launchers.ps1`, `scripts/Deploy-Release.ps1` | Modify | Help text / self-test assertion |
| `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md` | Modify | Add A.15 (how a loader is started) |
| `tests/DataLoader.Core.Tests/Dispatcher*Tests.cs`, `SlotPlannerTests.cs`, `LoaderProcessLauncherTests.cs`, `ProcessInspectorTests.cs`, `TaskNameRuleTests.cs` | Create | Tests |
| `tests/DataLoader.Host.Tests/HostArgumentsTests.cs`, `BuildServiceProviderTests.cs` | Modify | `--dispatch` parsing; DI resolves the runner |

---

### Task 1: Package, settings, ids, models, Central time, spec A.15

**Files:**
- Modify: `src/DataLoader.Core/DataLoader.Core.csproj`
- Create: `src/DataLoader.Core/Dispatcher/DispatcherSettings.cs`, `DispatcherIds.cs`, `DispatcherModels.cs`, `CentralTime.cs`
- Modify: `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md`
- Test: `tests/DataLoader.Core.Tests/DispatcherIdsTests.cs`

- [ ] **Step 1: Add Cronos**

Run: `dotnet add src/DataLoader.Core/DataLoader.Core.csproj package Cronos --version 0.8.4`
Expected: `PackageReference for package 'Cronos' version '0.8.4' added`. If restore fails (no feed access), STOP and report BLOCKED — do not pick another library.

- [ ] **Step 2: Write the failing test**

Create `tests/DataLoader.Core.Tests/DispatcherIdsTests.cs`:

```csharp
using System.Text.RegularExpressions;
using DataLoader.Core.Dispatcher;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>The enums must match the ids seeded by sql/Core/010 exactly.</summary>
public sealed class DispatcherIdsTests
{
    private static readonly string Sql010 = File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sql", "Core", "010_CreateLoaderDispatcher.sql"));

    private static void AssertSeeded<TEnum>() where TEnum : struct, Enum
    {
        foreach (var value in Enum.GetValues<TEnum>())
        {
            var id = Convert.ToByte(value);
            Assert.Matches(new Regex(@"\(" + id + @",\s*'" + value + "'"), Sql010);
        }
    }

    [Fact] public void RunRequestType_MatchesSql010() => AssertSeeded<RunRequestType>();
    [Fact] public void RunRequestStatus_MatchesSql010() => AssertSeeded<RunRequestStatus>();
    [Fact] public void ScheduleSource_MatchesSql010() => AssertSeeded<ScheduleSource>();

    [Fact]
    public void CentralTime_ConvertsToTheCentralOffset()
    {
        var utc = new DateTimeOffset(2026, 7, 1, 17, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromHours(-5), CentralTime.ToCentral(utc).Offset);    // CDT
        var winter = new DateTimeOffset(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.FromHours(-6)), CentralTime.ToCentral(winter));
    }
}
```

- [ ] **Step 3: Run it to see it fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~DispatcherIdsTests"`
Expected: build error, `DataLoader.Core.Dispatcher` does not exist.

- [ ] **Step 4: Create the four source files**

`src/DataLoader.Core/Dispatcher/DispatcherIds.cs`:
```csharp
namespace DataLoader.Core.Dispatcher;

// Ids are fixed by sql/Core/010's lookup seeds (DispatcherIdsTests pins them). Never renumber.

public enum RunRequestType : byte { Scheduled = 1, CatchUp = 2, OnDemand = 3 }

public enum RunRequestStatus : byte { Queued = 1, Started = 2, Skipped = 3, Failed = 4 }

public enum ScheduleSource : byte { TaskScheduler = 1, Dispatcher = 2 }
```

`src/DataLoader.Core/Dispatcher/CentralTime.cs`:
```csharp
namespace DataLoader.Core.Dispatcher;

/// <summary>
/// US Central, the one time zone the dispatcher works in (spec A.1, A.2). Fixed in code, not a
/// setting. A <see cref="DateTimeOffset"/> carries its offset, so the repeated 01:00-02:00 hour
/// on the fall-back day stays unambiguous.
/// </summary>
public static class CentralTime
{
    public const string ZoneId = "Central Standard Time";

    public static TimeZoneInfo Zone { get; } = TimeZoneInfo.FindSystemTimeZoneById(ZoneId);

    public static DateTimeOffset ToCentral(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, Zone);

    public static DateTimeOffset Now(TimeProvider time) => ToCentral(time.GetUtcNow());
}
```

`src/DataLoader.Core/Dispatcher/DispatcherSettings.cs`:
```csharp
namespace DataLoader.Core.Dispatcher;

/// <summary><c>Platform:Dispatcher</c>. Defaults here; keys also listed in appsettings.json.</summary>
public sealed class DispatcherSettings
{
    public const string SectionName = "Platform:Dispatcher";

    /// <summary>False: <c>--dispatch</c> logs one line and exits 0 without touching the database.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>A slot this many minutes old or less is <c>Scheduled</c>; older is <c>CatchUp</c>.</summary>
    public int OnTimeToleranceMinutes { get; set; } = 10;

    /// <summary>Queued requests started per pass, oldest first; the rest wait for the next pass.</summary>
    public int MaxStartsPerPass { get; set; } = 10;

    /// <summary><c>core.DispatcherPass</c> rows older than this are purged (bounded) each pass.</summary>
    public int PassRetentionDays { get; set; } = 30;

    /// <summary>
    /// A loader the dispatcher started is killed once it has run longer than its
    /// <c>Platform:RunDeadlineMinutes</c> plus this grace (spec A.4). The deadline lets the loader
    /// close its own run first; the kill is the backstop for one that cannot.
    /// </summary>
    public int KillGraceMinutes { get; set; } = 15;

    /// <summary>How long to wait for a <c>\DLP\</c> task to show it started (spec A.6).</summary>
    public int TaskStartConfirmSeconds { get; set; } = 30;

    /// <summary>
    /// Folder holding <c>&lt;Loader&gt;.cmd</c>. Empty: the <c>DataLoaderPlatform</c> environment
    /// variable, else two levels above the running exe when it runs from <c>Releases\&lt;ts&gt;\</c>.
    /// </summary>
    public string? PlatformRoot { get; set; }
}
```

`src/DataLoader.Core/Dispatcher/DispatcherModels.cs`:
```csharp
namespace DataLoader.Core.Dispatcher;

/// <summary>One enabled <c>core.LoaderSchedule</c> row (<c>usp_DispatcherGetSchedules</c> set 1).</summary>
public sealed record LoaderScheduleRow(
    int LoaderId,
    string LoaderName,
    ScheduleSource Source,
    string? TaskName,
    int CatchUpMinutes,
    DateTimeOffset ScheduleSourceChangedAt,
    DateTimeOffset? LastDueAt,
    long? QueuedRequestId);

/// <summary>One cron line of a Dispatcher-source loader (set 2).</summary>
public sealed record CronLine(int LoaderScheduleCronId, int LoaderId, string Expression);

/// <summary>A slot the planner wants recorded. <see cref="Skip"/>: missed outside the grace window.</summary>
public sealed record SlotDecision(
    int LoaderId,
    string LoaderName,
    DateTimeOffset DueAt,
    RunRequestType Type,
    bool Skip,
    string? Detail);

/// <summary><c>usp_DispatcherRecordSlot</c>'s <c>@Outcome</c>.</summary>
public enum SlotOutcome { Queued, Skipped, AlreadyHandled, Retry }

public sealed record PlanResult(IReadOnlyList<SlotDecision> Decisions, IReadOnlyList<string> Errors);

/// <summary>One Queued request (<c>usp_DispatcherGetQueued</c>). The schedule columns are NULL
/// when the loader has no schedule row.</summary>
public sealed record QueuedRequest(
    long RequestId,
    int LoaderId,
    string LoaderName,
    RunRequestType Type,
    DateTimeOffset? DueAt,
    DateTimeOffset RequestedAt,
    ScheduleSource? Source,
    string? TaskName,
    bool? IsEnabled);

/// <summary>A process the dispatcher started and has not killed (<c>usp_DispatcherGetLaunched</c>).</summary>
public sealed record LaunchedRequest(
    long RequestId,
    string LoaderName,
    int ProcessId,
    DateTimeOffset? ProcessStartedAt,
    DateTimeOffset StartedAt);

public sealed record PassTotals(int RequestsCreated, int Started, int Skipped, int Failed, int Killed);
```

- [ ] **Step 5: Run the test to see it pass**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~DispatcherIdsTests"`
Expected: 4 PASS.

- [ ] **Step 6: Add spec A.15**

In `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md`, directly after the A.14 section, add:

```markdown
### A.15 How the dispatcher starts a loader (replaces Part B §4.3's first bullet)
`Process.Start` with `UseShellExecute = false` makes the child inherit the dispatcher's standard handles, which are
`Log\Dispatcher.log` (the launcher's `>>` redirect). A loader runs for minutes to hours, so `Dispatcher.log` would
stay open almost permanently and `Rotate-Logs.ps1` could never rotate it. The dispatcher therefore calls Win32
`CreateProcessW` directly: `cmd.exe /c "<PlatformRoot>\<Name>.cmd"`, **no inherited handles**, `CREATE_NO_WINDOW`,
its own environment block (adds `DLP_SCHEDULED_AT`), and `CREATE_BREAKAWAY_FROM_JOB` so the loader leaves the
`\DLP\Dispatcher` task's job object (falls back without it when the job forbids breakaway; Detail records which).
The process's creation time is read from its handle before the handle is closed (spec A.4 kill check).
Acceptance test 1 (child survives) still runs, now as a confirmation.
```

- [ ] **Step 7: Commit**

```bash
git add src/DataLoader.Core/DataLoader.Core.csproj src/DataLoader.Core/Dispatcher tests/DataLoader.Core.Tests/DispatcherIdsTests.cs docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md
git commit -m "Add dispatcher settings, ids, models and Central time; add Cronos"
```

---

### Task 2: `SlotPlanner`

**Files:**
- Create: `src/DataLoader.Core/Dispatcher/SlotPlanner.cs`
- Test: `tests/DataLoader.Core.Tests/SlotPlannerTests.cs`

Rules implemented (spec B §4.2 step 2, A.2, A.7, B §8 tests 7-11, 14):
- Only `Source == Dispatcher` loaders produce slots.
- `since` = the later of `LastDueAt` and `ScheduleSourceChangedAt`; slots are occurrences strictly after `since` and at or before `now`. Enumeration is floored at `now - 7 days` (only the latest slot and a fold count matter).
- No slots: nothing. Else latest slot `L`, `folded` = count before it. `now - L ≤ OnTimeTolerance` → Scheduled; `≤ CatchUpMinutes` → CatchUp; else CatchUp with `Skip = true` and Detail `missed, outside the grace window`. A fold count above 0 adds `N earlier slot(s) folded into this one`.
- Several cron lines are merged; the same instant from two lines is one slot.
- An invalid line is reported in `Errors` (the other lines and loaders continue). A Dispatcher-source loader with no valid line is also an error (it would never run).

- [ ] **Step 1: Write the failing tests**

Create `tests/DataLoader.Core.Tests/SlotPlannerTests.cs`:

```csharp
using DataLoader.Core.Dispatcher;
using Xunit;

namespace DataLoader.Core.Tests;

public sealed class SlotPlannerTests
{
    private const int Tolerance = 10;

    /// <summary>Central wall clock with an explicit offset (-6 CST, -5 CDT).</summary>
    private static DateTimeOffset C(int y, int mo, int d, int h, int mi, int offsetHours = -6, int s = 0) =>
        new(y, mo, d, h, mi, s, TimeSpan.FromHours(offsetHours));

    private static LoaderScheduleRow Sched(
        int id, DateTimeOffset changedAt, DateTimeOffset? lastDue = null,
        ScheduleSource source = ScheduleSource.Dispatcher, int catchUp = 120) =>
        new(id, "L" + id, source, source == ScheduleSource.TaskScheduler ? @"\DLP\L" + id : null,
            catchUp, changedAt, lastDue, null);

    private static CronLine Cron(int loaderId, string expr, int lineId = 1) => new(lineId, loaderId, expr);

    private static PlanResult Plan(LoaderScheduleRow s, DateTimeOffset now, params string[] lines) =>
        SlotPlanner.Plan(new[] { s }, lines.Select((l, i) => Cron(s.LoaderId, l, i + 1)).ToList(), now, Tolerance);

    // B §8 test 7
    [Fact]
    public void OnTimeSlot_IsScheduled_WithTheSlotAsDueAt()
    {
        var r = Plan(Sched(1, C(2026, 11, 26, 7, 0)), C(2026, 11, 27, 6, 3), "0 6 * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 27, 6, 0), d.DueAt);
        Assert.Equal(RunRequestType.Scheduled, d.Type);
        Assert.False(d.Skip);
        Assert.Null(d.Detail);
        Assert.Empty(r.Errors);
    }

    [Fact]
    public void SecondPassInTheSameWindow_AddsNothing()
    {
        var r = Plan(Sched(1, C(2026, 11, 26, 7, 0), lastDue: C(2026, 11, 27, 6, 0)), C(2026, 11, 27, 6, 8), "0 6 * * *");
        Assert.Empty(r.Decisions);
    }

    // B §8 test 8 (first half)
    [Fact]
    public void LateSlotWithinCatchUp_IsCatchUp_AndNotesTheFoldedSlots()
    {
        var r = Plan(Sched(1, C(2026, 11, 26, 0, 0), lastDue: C(2026, 11, 27, 4, 0)), C(2026, 11, 27, 5, 45), "*/30 * * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 27, 5, 30), d.DueAt);
        Assert.Equal(RunRequestType.CatchUp, d.Type);
        Assert.False(d.Skip);
        Assert.Equal("2 earlier slot(s) folded into this one", d.Detail);
    }

    // B §8 test 8 (second half)
    [Fact]
    public void SlotOlderThanCatchUp_IsRecordedSkipped()
    {
        var r = Plan(Sched(1, C(2026, 11, 26, 7, 0)), C(2026, 11, 27, 9, 0), "0 6 * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 27, 6, 0), d.DueAt);
        Assert.True(d.Skip);
        Assert.Equal("missed, outside the grace window", d.Detail);
    }

    // B §8 test 9
    [Fact]
    public void SlotsAtOrBeforeTheSourceSwitch_AreNeverCaughtUp()
    {
        Assert.Empty(Plan(Sched(1, C(2026, 11, 27, 6, 30)), C(2026, 11, 27, 6, 40), "0 6 * * *").Decisions);
        Assert.Empty(Plan(Sched(1, C(2026, 11, 27, 6, 0)), C(2026, 11, 27, 6, 5), "0 6 * * *").Decisions);
    }

    [Fact]
    public void ASlotOneMillisecondAfterTheSwitch_Counts()
    {
        var changed = C(2026, 11, 27, 5, 59, s: 59).AddMilliseconds(999);
        Assert.Single(Plan(Sched(1, changed), C(2026, 11, 27, 6, 2), "0 6 * * *").Decisions);
    }

    // B §8 test 10 + spec A.7: spring forward (2026-03-08), 02:30 does not exist -> runs at 03:00 CDT
    [Fact]
    public void SpringForward_SkippedTimeRunsOnceAtTheTransition()
    {
        var r = Plan(Sched(1, C(2026, 3, 7, 3, 0)), C(2026, 3, 8, 3, 5, offsetHours: -5), "30 2 * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 3, 8, 3, 0, offsetHours: -5), d.DueAt);
        Assert.Null(d.Detail);
    }

    // spec A.7: fall back (2026-11-01), non-interval 01:30 runs once, at the first 01:30 (CDT)
    [Fact]
    public void FallBack_NonIntervalLineRunsOnce()
    {
        // now = 02:05 CST: after BOTH 01:30s, but the first is only 95 min old (within CatchUp 120)
        var r = Plan(Sched(1, C(2026, 10, 31, 2, 0, offsetHours: -5)), C(2026, 11, 1, 2, 5), "30 1 * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 1, 1, 30, offsetHours: -5), d.DueAt);
        Assert.Null(d.Detail);   // no second 01:30 folded in
    }

    // spec A.7: fall back, an interval line fires in both copies of the repeated hour
    [Fact]
    public void FallBack_IntervalLineFiresInBothCopiesOfTheHour()
    {
        var r = Plan(
            Sched(1, C(2026, 1, 1, 0, 0), lastDue: C(2026, 11, 1, 0, 45, offsetHours: -5)),
            C(2026, 11, 1, 2, 5), "*/30 * * * *");

        var d = Assert.Single(r.Decisions);
        Assert.Equal(C(2026, 11, 1, 2, 0), d.DueAt);
        // 01:00 CDT, 01:30 CDT, 01:00 CST, 01:30 CST before 02:00 CST
        Assert.Equal("4 earlier slot(s) folded into this one", d.Detail);
    }

    // B §8 test 11
    [Fact]
    public void SeveralCronLines_EachSlotHandledOnce()
    {
        var s = Sched(1, C(2026, 11, 27, 5, 0));
        var morning = Plan(s, C(2026, 11, 27, 6, 2), "0 6 * * 1-5", "0 18 * * 1-5");
        Assert.Equal(C(2026, 11, 27, 6, 0), Assert.Single(morning.Decisions).DueAt);

        var evening = Plan(s with { LastDueAt = C(2026, 11, 27, 6, 0) }, C(2026, 11, 27, 18, 3), "0 6 * * 1-5", "0 18 * * 1-5");
        var d = Assert.Single(evening.Decisions);
        Assert.Equal(C(2026, 11, 27, 18, 0), d.DueAt);
        Assert.Null(d.Detail);
    }

    [Fact]
    public void TheSameInstantFromTwoLines_IsOneSlot()
    {
        var d = Assert.Single(Plan(Sched(1, C(2026, 11, 27, 5, 0)), C(2026, 11, 27, 6, 2), "0 6 * * *", "0 6 * * 1-5").Decisions);
        Assert.Null(d.Detail);
    }

    // B §8 test 14 (planner half)
    [Fact]
    public void InvalidLine_IsReported_AndOtherLoadersStillPlanned()
    {
        var bad = Sched(1, C(2026, 11, 27, 5, 0));
        var good = Sched(2, C(2026, 11, 27, 5, 0));
        var r = SlotPlanner.Plan(new[] { bad, good },
            new[] { Cron(1, "not a cron", 11), Cron(2, "0 6 * * *", 21) }, C(2026, 11, 27, 6, 2), Tolerance);

        Assert.Equal(2, Assert.Single(r.Decisions).LoaderId);
        Assert.Contains(r.Errors, e => e.Contains("L1") && e.Contains("not a cron") && e.Contains("11"));
        Assert.Contains(r.Errors, e => e.Contains("L1") && e.Contains("no valid cron line"));
    }

    [Fact]
    public void TaskSchedulerSourceLoaders_AreNotPlanned()
    {
        Assert.Empty(Plan(Sched(1, C(2026, 11, 26, 0, 0), source: ScheduleSource.TaskScheduler), C(2026, 11, 27, 6, 2), "0 6 * * *").Decisions);
    }

    [Fact]
    public void DispatcherSourceWithoutCronLines_IsAnError()
    {
        var r = SlotPlanner.Plan(new[] { Sched(1, C(2026, 11, 26, 0, 0)) }, Array.Empty<CronLine>(), C(2026, 11, 27, 6, 2), Tolerance);
        Assert.Empty(r.Decisions);
        Assert.Contains(r.Errors, e => e.Contains("L1") && e.Contains("no valid cron line"));
    }

    [Fact]
    public void AVeryOldSince_IsFlooredAtSevenDays()
    {
        var r = Plan(Sched(1, C(2026, 1, 1, 0, 0)), C(2026, 11, 27, 9, 0), "0 6 * * *");
        var d = Assert.Single(r.Decisions);
        Assert.True(d.Skip);
        Assert.Contains("6 earlier slot(s) folded into this one", d.Detail);
        Assert.Contains("missed, outside the grace window", d.Detail);
    }
}
```

- [ ] **Step 2: Run to see them fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~SlotPlannerTests"`
Expected: build error, `SlotPlanner` does not exist.

- [ ] **Step 3: Implement**

Create `src/DataLoader.Core/Dispatcher/SlotPlanner.cs`:

```csharp
using Cronos;

namespace DataLoader.Core.Dispatcher;

/// <summary>
/// Pure: which cron slots to record this pass (spec B §4.2 step 2, A.2, A.7). No I/O, no clock.
/// </summary>
public static class SlotPlanner
{
    /// <summary>Only the latest slot and a fold count matter, so enumeration never goes further back.</summary>
    internal static readonly TimeSpan MaxLookback = TimeSpan.FromDays(7);

    internal const string MissedDetail = "missed, outside the grace window";

    public static PlanResult Plan(
        IReadOnlyList<LoaderScheduleRow> schedules,
        IReadOnlyList<CronLine> cronLines,
        DateTimeOffset now,
        int onTimeToleranceMinutes)
    {
        var decisions = new List<SlotDecision>();
        var errors = new List<string>();
        var linesByLoader = cronLines.ToLookup(c => c.LoaderId);

        foreach (var s in schedules)
        {
            if (s.Source != ScheduleSource.Dispatcher) continue;

            var expressions = new List<CronExpression>();
            foreach (var line in linesByLoader[s.LoaderId])
            {
                var parsed = TryParse(line.Expression);
                if (parsed is null)
                    errors.Add($"{s.LoaderName}: invalid cron line '{line.Expression}' (LoaderScheduleCronId {line.LoaderScheduleCronId}) skipped");
                else
                    expressions.Add(parsed);
            }

            if (expressions.Count == 0)
            {
                errors.Add($"{s.LoaderName}: is on the Dispatcher source but has no valid cron line, so it never runs");
                continue;
            }

            var since = s.LastDueAt is { } last && last > s.ScheduleSourceChangedAt ? last : s.ScheduleSourceChangedAt;
            var floor = now - MaxLookback;
            var from = since > floor ? since : floor;
            if (from >= now) continue;

            var slots = expressions
                .SelectMany(e => e.GetOccurrences(from, now, CentralTime.Zone, fromInclusive: false, toInclusive: true))
                .Select(CentralTime.ToCentral)
                .Distinct()
                .OrderBy(o => o)
                .ToList();
            if (slots.Count == 0) continue;

            var latest = slots[^1];
            var folded = slots.Count - 1;
            var age = now - latest;
            var foldNote = folded > 0 ? $"{folded} earlier slot(s) folded into this one" : null;

            if (age <= TimeSpan.FromMinutes(onTimeToleranceMinutes))
                decisions.Add(new SlotDecision(s.LoaderId, s.LoaderName, latest, RunRequestType.Scheduled, false, foldNote));
            else if (age <= TimeSpan.FromMinutes(s.CatchUpMinutes))
                decisions.Add(new SlotDecision(s.LoaderId, s.LoaderName, latest, RunRequestType.CatchUp, false, foldNote));
            else
                decisions.Add(new SlotDecision(s.LoaderId, s.LoaderName, latest, RunRequestType.CatchUp, true,
                    foldNote is null ? MissedDetail : $"{MissedDetail}; {foldNote}"));
        }

        return new PlanResult(decisions, errors);
    }

    private static CronExpression? TryParse(string expression)
    {
        try
        {
            return CronExpression.Parse(expression, CronFormat.Standard);
        }
        catch (CronFormatException)
        {
            return null;
        }
    }
}
```

If the `GetOccurrences(DateTimeOffset, DateTimeOffset, TimeZoneInfo, bool, bool)` overload does not exist in Cronos 0.8.4, use the UTC `DateTime` overload instead: `e.GetOccurrences(from.UtcDateTime, now.UtcDateTime, CentralTime.Zone, false, true)` and map each result with `CentralTime.ToCentral(new DateTimeOffset(o, TimeSpan.Zero))`. Do not change the tests.

- [ ] **Step 4: Run to see them pass**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~SlotPlannerTests"`
Expected: 15 PASS. If a DST test fails, the expectation comes from the spec (A.7) — report the actual Cronos behaviour (NEEDS_CONTEXT) rather than editing the test.

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Core/Dispatcher/SlotPlanner.cs tests/DataLoader.Core.Tests/SlotPlannerTests.cs
git commit -m "Add the dispatcher slot planner (Cronos, Central time, DST rules)"
```

---

### Task 3: `IDispatcherStore` and `SqlDispatcherStore`

**Files:**
- Create: `src/DataLoader.Core/Dispatcher/IDispatcherStore.cs`, `src/DataLoader.Core/Dispatcher/SqlDispatcherStore.cs`
- Test: `tests/DataLoader.Core.Tests/DispatcherStoreContractTests.cs`

The store cannot be run without a server, so its tests pin it to the SQL text: every command the store builds must use exactly the parameters the proc declares, `OUTPUT` where the proc says `OUTPUT`, and every result column it reads must appear in the proc.

- [ ] **Step 1: Write the failing tests**

Create `tests/DataLoader.Core.Tests/DispatcherStoreContractTests.cs`:

```csharp
using System.Data;
using System.Text.RegularExpressions;
using DataLoader.Core.Dispatcher;
using Microsoft.Data.SqlClient;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>Pins SqlDispatcherStore to sql/Core/003 and 010 (no SQL Server in the test run).</summary>
public sealed class DispatcherStoreContractTests
{
    private static string Sql(string file) => File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sql", "Core", file)).Replace("\r\n", "\n");

    private static readonly string Sql010 = Sql("010_CreateLoaderDispatcher.sql");
    private static readonly string Sql003 = Sql("003_CreateOverlapGuard.sql");

    private static (string Header, string Body) Proc(string sql, string name)
    {
        var m = Regex.Match(sql,
            @"CREATE (OR ALTER )?PROCEDURE " + Regex.Escape(name) + @"\b(?<h>.*?)\nAS\n(?<b>.*?)\nGO\b",
            RegexOptions.Singleline);
        Assert.True(m.Success, $"{name} not found");
        return (m.Groups["h"].Value, m.Groups["b"].Value);
    }

    private static void AssertMatchesProc(SqlCommand cmd, string sql)
    {
        Assert.Equal(CommandType.StoredProcedure, cmd.CommandType);
        var (header, _) = Proc(sql, cmd.CommandText);
        var declared = Regex.Matches(header, @"@\w+").Select(x => x.Value).Distinct().OrderBy(x => x).ToList();
        var sent = cmd.Parameters.Cast<SqlParameter>().Select(p => p.ParameterName).OrderBy(x => x).ToList();
        Assert.Equal(declared, sent);

        foreach (SqlParameter p in cmd.Parameters)
        {
            var isOutput = Regex.IsMatch(header, Regex.Escape(p.ParameterName) + @"\b[^,\n]*\bOUTPUT\b");
            Assert.Equal(isOutput, p.Direction == ParameterDirection.Output);
        }
    }

    private static readonly SlotDecision Slot = new(7, "OilX", new DateTimeOffset(2026, 11, 27, 5, 10, 0, TimeSpan.FromHours(-6)),
        RunRequestType.Scheduled, false, "x");

    [Fact] public void TryAcquireLock() => AssertMatchesProc(SqlDispatcherStore.BuildTryAcquireLock(null), Sql003);
    [Fact] public void ReleaseLock() => AssertMatchesProc(SqlDispatcherStore.BuildReleaseLock(null), Sql003);
    [Fact] public void BeginPass() => AssertMatchesProc(SqlDispatcherStore.BuildBeginPass(null, "H", "v"), Sql010);
    [Fact] public void GetSchedules() => AssertMatchesProc(SqlDispatcherStore.BuildGetSchedules(null), Sql010);
    [Fact] public void RecordSlot() => AssertMatchesProc(SqlDispatcherStore.BuildRecordSlot(null, Slot), Sql010);
    [Fact] public void GetQueued() => AssertMatchesProc(SqlDispatcherStore.BuildGetQueued(null, 10), Sql010);
    [Fact] public void IsLoaderRunning() => AssertMatchesProc(SqlDispatcherStore.BuildIsLoaderRunning(null, "OilX"), Sql010);
    [Fact] public void CompleteRequest() => AssertMatchesProc(SqlDispatcherStore.BuildCompleteRequest(null, 1, RunRequestStatus.Started, "d", 1, DateTimeOffset.Now), Sql010);
    [Fact] public void GetLaunched() => AssertMatchesProc(SqlDispatcherStore.BuildGetLaunched(null, 3), Sql010);
    [Fact] public void MarkKilled() => AssertMatchesProc(SqlDispatcherStore.BuildMarkKilled(null, 1, "d"), Sql010);
    [Fact] public void CompletePass() => AssertMatchesProc(SqlDispatcherStore.BuildCompletePass(null, 1, new PassTotals(1, 2, 3, 4, 5), null, 30), Sql010);

    [Fact]
    public void LockName_BuildsTheDispatcherResource()
    {
        Assert.Equal("Dispatcher", SqlDispatcherStore.LockName);
        Assert.Contains("N'DataLoader:' + @LoaderId", Sql003);
    }

    [Fact]
    public void ProcessStartedAt_IsSentAtFullPrecision()
    {
        var cmd = SqlDispatcherStore.BuildCompleteRequest(null, 1, RunRequestStatus.Started, null, 1, DateTimeOffset.Now);
        var p = cmd.Parameters["@ProcessStartedAt"];
        Assert.Equal(SqlDbType.DateTimeOffset, p.SqlDbType);
        Assert.Equal(7, p.Scale);
    }

    [Fact]
    public void Detail_IsTruncatedToTheProcLimits()
    {
        var longText = new string('x', 5000);
        Assert.Equal(2000, ((string)SqlDispatcherStore.BuildRecordSlot(null, Slot with { Detail = longText }).Parameters["@Detail"].Value).Length);
        Assert.Equal(1000, ((string)SqlDispatcherStore.BuildCompleteRequest(null, 1, RunRequestStatus.Failed, longText, null, null).Parameters["@Detail"].Value).Length);
        Assert.Equal(1000, ((string)SqlDispatcherStore.BuildMarkKilled(null, 1, longText).Parameters["@Detail"].Value).Length);
        Assert.Equal(2000, ((string)SqlDispatcherStore.BuildCompletePass(null, 1, new PassTotals(0, 0, 0, 0, 0), longText, 30).Parameters["@ErrorText"].Value).Length);
    }

    [Theory]
    [InlineData("core.usp_DispatcherGetSchedules", "LoaderId,LoaderName,ScheduleSourceId,TaskName,CatchUpMinutes,ScheduleSourceChangedAt,LastDueAt,QueuedRequestId,LoaderScheduleCronId,CronExpression")]
    [InlineData("core.usp_DispatcherGetQueued", "RequestId,LoaderId,LoaderName,RunRequestTypeId,DueAt,RequestedAt,ScheduleSourceId,TaskName,IsEnabled")]
    [InlineData("core.usp_DispatcherGetLaunched", "RequestId,LoaderName,ProcessId,ProcessStartedAt,StartedAt")]
    public void ColumnsTheStoreReads_AreReturnedByTheProc(string proc, string columns)
    {
        var (_, body) = Proc(Sql010, proc);
        foreach (var c in columns.Split(','))
            Assert.Contains(c, body);
    }
}
```

- [ ] **Step 2: Run to see them fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~DispatcherStoreContractTests"`
Expected: build error, `SqlDispatcherStore` does not exist.

- [ ] **Step 3: Write the interfaces**

Create `src/DataLoader.Core/Dispatcher/IDispatcherStore.cs`:

```csharp
namespace DataLoader.Core.Dispatcher;

public interface IDispatcherStore
{
    /// <summary>
    /// Opens the pass's connection and takes app lock <c>DataLoader:Dispatcher</c> (Session, no wait).
    /// Null when another pass holds it. Disposing the session releases the lock.
    /// </summary>
    Task<IDispatcherSession?> TryOpenSessionAsync(CancellationToken cancellationToken);
}

/// <summary>
/// One pass's calls, all on the connection that holds the dispatcher lock.
/// ⚠ Never call these inside a transaction (spec A.14).
/// </summary>
public interface IDispatcherSession : IAsyncDisposable
{
    Task<long> BeginPassAsync(string hostName, string? appVersion, CancellationToken cancellationToken);

    Task<(IReadOnlyList<LoaderScheduleRow> Schedules, IReadOnlyList<CronLine> CronLines)> GetSchedulesAsync(
        CancellationToken cancellationToken);

    Task<SlotOutcome> RecordSlotAsync(SlotDecision slot, CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedRequest>> GetQueuedAsync(int maxRows, CancellationToken cancellationToken);

    /// <summary>APPLOCK_TEST on <c>DataLoader:&lt;name&gt;</c> without acquiring it.</summary>
    Task<bool> IsLoaderRunningAsync(string loaderName, CancellationToken cancellationToken);

    Task CompleteRequestAsync(
        long requestId, RunRequestStatus status, string? detail, int? processId, DateTimeOffset? processStartedAt,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<LaunchedRequest>> GetLaunchedAsync(int lookbackHours, CancellationToken cancellationToken);

    /// <summary>True when the request was marked (false: unknown or already killed).</summary>
    Task<bool> MarkKilledAsync(long requestId, string detail, CancellationToken cancellationToken);

    Task CompletePassAsync(
        long passId, PassTotals totals, string? errorText, int retentionDays, CancellationToken cancellationToken);
}
```

- [ ] **Step 4: Write the SQL store**

Create `src/DataLoader.Core/Dispatcher/SqlDispatcherStore.cs`:

```csharp
using System.Data;
using DataLoader.Core.Configuration;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace DataLoader.Core.Dispatcher;

/// <summary>
/// The dispatcher's database side: the procedures in <c>sql/Core/010</c>, plus the existing
/// <c>usp_TryAcquireLoaderLock</c> for the single-instance lock. Every command is built by an
/// internal static <c>Build*</c> method so <c>DispatcherStoreContractTests</c> can compare it with
/// the SQL text. Parameter lengths and types follow the plan index's "SQL ↔ C# contract".
/// </summary>
public sealed class SqlDispatcherStore : IDispatcherStore
{
    /// <summary><c>usp_TryAcquireLoaderLock</c> prefixes <c>DataLoader:</c>; no loader is named this.</summary>
    internal const string LockName = "Dispatcher";

    private readonly PlatformSettings _settings;

    public SqlDispatcherStore(IOptions<PlatformSettings> settings) => _settings = settings.Value;

    public async Task<IDispatcherSession?> TryOpenSessionAsync(CancellationToken cancellationToken)
    {
        var conn = new SqlConnection(_settings.LoadLogConnectionString);
        try
        {
            await conn.OpenWithRetryAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = BuildTryAcquireLock(conn);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (cmd.Parameters["@Acquired"].Value is true)
                return new Session(conn, _settings.LoadLogCommandTimeoutSeconds);

            await conn.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // ------------------------------------------------------------------ builders

    private static SqlCommand Proc(SqlConnection? conn, string name) =>
        new(name, conn) { CommandType = CommandType.StoredProcedure };

    private static object Text(string? value, int max) =>
        value is null ? DBNull.Value : value.Length > max ? value[..max] : value;

    private static SqlParameter Output(string name, SqlDbType type, int size = 0) =>
        new(name, type, size) { Direction = ParameterDirection.Output };

    internal static SqlCommand BuildTryAcquireLock(SqlConnection? conn)
    {
        var cmd = Proc(conn, "core.usp_TryAcquireLoaderLock");
        cmd.Parameters.Add("@LoaderId", SqlDbType.NVarChar, 100).Value = LockName;
        cmd.Parameters.Add("@TimeoutMillis", SqlDbType.Int).Value = 0;
        cmd.Parameters.Add(Output("@Acquired", SqlDbType.Bit));
        return cmd;
    }

    internal static SqlCommand BuildReleaseLock(SqlConnection? conn)
    {
        var cmd = Proc(conn, "core.usp_ReleaseLoaderLock");
        cmd.Parameters.Add("@LoaderId", SqlDbType.NVarChar, 100).Value = LockName;
        return cmd;
    }

    internal static SqlCommand BuildBeginPass(SqlConnection? conn, string hostName, string? appVersion)
    {
        var cmd = Proc(conn, "core.usp_DispatcherBeginPass");
        cmd.Parameters.Add("@HostName", SqlDbType.NVarChar, 128).Value = Text(hostName, 128);
        cmd.Parameters.Add("@AppVersion", SqlDbType.VarChar, 50).Value = Text(appVersion, 50);
        cmd.Parameters.Add(Output("@PassId", SqlDbType.BigInt));
        return cmd;
    }

    internal static SqlCommand BuildGetSchedules(SqlConnection? conn) => Proc(conn, "core.usp_DispatcherGetSchedules");

    internal static SqlCommand BuildRecordSlot(SqlConnection? conn, SlotDecision slot)
    {
        var cmd = Proc(conn, "core.usp_DispatcherRecordSlot");
        cmd.Parameters.Add("@LoaderId", SqlDbType.Int).Value = slot.LoaderId;
        cmd.Parameters.Add(new SqlParameter("@DueAt", SqlDbType.DateTimeOffset) { Scale = 0, Value = slot.DueAt });
        cmd.Parameters.Add("@RunRequestTypeId", SqlDbType.TinyInt).Value = (byte)slot.Type;
        cmd.Parameters.Add("@Skip", SqlDbType.Bit).Value = slot.Skip;
        cmd.Parameters.Add("@Detail", SqlDbType.NVarChar, 2000).Value = Text(slot.Detail, 2000);
        cmd.Parameters.Add(Output("@RequestId", SqlDbType.BigInt));
        cmd.Parameters.Add(Output("@Outcome", SqlDbType.VarChar, 20));
        return cmd;
    }

    internal static SqlCommand BuildGetQueued(SqlConnection? conn, int maxRows)
    {
        var cmd = Proc(conn, "core.usp_DispatcherGetQueued");
        cmd.Parameters.Add("@MaxRows", SqlDbType.Int).Value = maxRows;
        return cmd;
    }

    internal static SqlCommand BuildIsLoaderRunning(SqlConnection? conn, string loaderName)
    {
        var cmd = Proc(conn, "core.usp_IsLoaderRunning");
        cmd.Parameters.Add("@LoaderName", SqlDbType.VarChar, 150).Value = loaderName;
        cmd.Parameters.Add(Output("@IsRunning", SqlDbType.Bit));
        return cmd;
    }

    internal static SqlCommand BuildCompleteRequest(
        SqlConnection? conn, long requestId, RunRequestStatus status, string? detail, int? processId,
        DateTimeOffset? processStartedAt)
    {
        var cmd = Proc(conn, "core.usp_DispatcherCompleteRequest");
        cmd.Parameters.Add("@RequestId", SqlDbType.BigInt).Value = requestId;
        cmd.Parameters.Add("@RunRequestStatusId", SqlDbType.TinyInt).Value = (byte)status;
        cmd.Parameters.Add("@Detail", SqlDbType.NVarChar, 1000).Value = Text(detail, 1000);
        cmd.Parameters.Add("@ProcessId", SqlDbType.Int).Value = (object?)processId ?? DBNull.Value;
        cmd.Parameters.Add(new SqlParameter("@ProcessStartedAt", SqlDbType.DateTimeOffset)
            { Scale = 7, Value = (object?)processStartedAt ?? DBNull.Value });
        return cmd;
    }

    internal static SqlCommand BuildGetLaunched(SqlConnection? conn, int lookbackHours)
    {
        var cmd = Proc(conn, "core.usp_DispatcherGetLaunched");
        cmd.Parameters.Add("@LookbackHours", SqlDbType.Int).Value = lookbackHours;
        return cmd;
    }

    internal static SqlCommand BuildMarkKilled(SqlConnection? conn, long requestId, string detail)
    {
        var cmd = Proc(conn, "core.usp_DispatcherMarkKilled");
        cmd.Parameters.Add("@RequestId", SqlDbType.BigInt).Value = requestId;
        cmd.Parameters.Add("@Detail", SqlDbType.NVarChar, 1000).Value = Text(detail, 1000);
        cmd.Parameters.Add(Output("@Updated", SqlDbType.Int));
        return cmd;
    }

    internal static SqlCommand BuildCompletePass(
        SqlConnection? conn, long passId, PassTotals totals, string? errorText, int retentionDays)
    {
        var cmd = Proc(conn, "core.usp_DispatcherCompletePass");
        cmd.Parameters.Add("@PassId", SqlDbType.BigInt).Value = passId;
        cmd.Parameters.Add("@RequestsCreated", SqlDbType.Int).Value = totals.RequestsCreated;
        cmd.Parameters.Add("@Started", SqlDbType.Int).Value = totals.Started;
        cmd.Parameters.Add("@Skipped", SqlDbType.Int).Value = totals.Skipped;
        cmd.Parameters.Add("@Failed", SqlDbType.Int).Value = totals.Failed;
        cmd.Parameters.Add("@Killed", SqlDbType.Int).Value = totals.Killed;
        cmd.Parameters.Add("@ErrorText", SqlDbType.NVarChar, 2000).Value = Text(errorText, 2000);
        cmd.Parameters.Add("@RetentionDays", SqlDbType.Int).Value = retentionDays;
        return cmd;
    }

    // ------------------------------------------------------------------ session

    private sealed class Session : IDispatcherSession
    {
        private readonly SqlConnection _conn;
        private readonly int _timeoutSeconds;
        private int _disposed;

        public Session(SqlConnection conn, int timeoutSeconds)
        {
            _conn = conn;
            _timeoutSeconds = timeoutSeconds;
        }

        private SqlCommand On(SqlCommand cmd)
        {
            cmd.Connection = _conn;
            if (_timeoutSeconds > 0) cmd.CommandTimeout = _timeoutSeconds;
            return cmd;
        }

        public async Task<long> BeginPassAsync(string hostName, string? appVersion, CancellationToken ct)
        {
            await using var cmd = On(BuildBeginPass(null, hostName, appVersion));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return (long)cmd.Parameters["@PassId"].Value;
        }

        public async Task<(IReadOnlyList<LoaderScheduleRow> Schedules, IReadOnlyList<CronLine> CronLines)> GetSchedulesAsync(
            CancellationToken ct)
        {
            var schedules = new List<LoaderScheduleRow>();
            var cron = new List<CronLine>();
            await using var cmd = On(BuildGetSchedules(null));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                schedules.Add(new LoaderScheduleRow(
                    r.GetInt32(r.GetOrdinal("LoaderId")),
                    r.GetString(r.GetOrdinal("LoaderName")),
                    (ScheduleSource)r.GetByte(r.GetOrdinal("ScheduleSourceId")),
                    NullableString(r, "TaskName"),
                    r.GetInt32(r.GetOrdinal("CatchUpMinutes")),
                    r.GetDateTimeOffset(r.GetOrdinal("ScheduleSourceChangedAt")),
                    NullableDto(r, "LastDueAt"),
                    r.IsDBNull(r.GetOrdinal("QueuedRequestId")) ? null : r.GetInt64(r.GetOrdinal("QueuedRequestId"))));
            }

            await r.NextResultAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                cron.Add(new CronLine(
                    r.GetInt32(r.GetOrdinal("LoaderScheduleCronId")),
                    r.GetInt32(r.GetOrdinal("LoaderId")),
                    r.GetString(r.GetOrdinal("CronExpression"))));
            }

            return (schedules, cron);
        }

        public async Task<SlotOutcome> RecordSlotAsync(SlotDecision slot, CancellationToken ct)
        {
            await using var cmd = On(BuildRecordSlot(null, slot));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            var outcome = cmd.Parameters["@Outcome"].Value as string;
            return outcome switch
            {
                "Queued" => SlotOutcome.Queued,
                "Skipped" => SlotOutcome.Skipped,
                "AlreadyHandled" => SlotOutcome.AlreadyHandled,
                "Retry" => SlotOutcome.Retry,
                _ => throw new InvalidOperationException($"usp_DispatcherRecordSlot returned an unknown outcome '{outcome}'")
            };
        }

        public async Task<IReadOnlyList<QueuedRequest>> GetQueuedAsync(int maxRows, CancellationToken ct)
        {
            var list = new List<QueuedRequest>();
            await using var cmd = On(BuildGetQueued(null, maxRows));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var sourceOrdinal = r.GetOrdinal("ScheduleSourceId");
                var enabledOrdinal = r.GetOrdinal("IsEnabled");
                list.Add(new QueuedRequest(
                    r.GetInt64(r.GetOrdinal("RequestId")),
                    r.GetInt32(r.GetOrdinal("LoaderId")),
                    r.GetString(r.GetOrdinal("LoaderName")),
                    (RunRequestType)r.GetByte(r.GetOrdinal("RunRequestTypeId")),
                    NullableDto(r, "DueAt"),
                    r.GetDateTimeOffset(r.GetOrdinal("RequestedAt")),
                    r.IsDBNull(sourceOrdinal) ? null : (ScheduleSource)r.GetByte(sourceOrdinal),
                    NullableString(r, "TaskName"),
                    r.IsDBNull(enabledOrdinal) ? null : r.GetBoolean(enabledOrdinal)));
            }
            return list;
        }

        public async Task<bool> IsLoaderRunningAsync(string loaderName, CancellationToken ct)
        {
            await using var cmd = On(BuildIsLoaderRunning(null, loaderName));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return cmd.Parameters["@IsRunning"].Value is true;
        }

        public async Task CompleteRequestAsync(
            long requestId, RunRequestStatus status, string? detail, int? processId, DateTimeOffset? processStartedAt,
            CancellationToken ct)
        {
            await using var cmd = On(BuildCompleteRequest(null, requestId, status, detail, processId, processStartedAt));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<LaunchedRequest>> GetLaunchedAsync(int lookbackHours, CancellationToken ct)
        {
            var list = new List<LaunchedRequest>();
            await using var cmd = On(BuildGetLaunched(null, lookbackHours));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(new LaunchedRequest(
                    r.GetInt64(r.GetOrdinal("RequestId")),
                    r.GetString(r.GetOrdinal("LoaderName")),
                    r.GetInt32(r.GetOrdinal("ProcessId")),
                    NullableDto(r, "ProcessStartedAt"),
                    r.GetDateTimeOffset(r.GetOrdinal("StartedAt"))));
            }
            return list;
        }

        public async Task<bool> MarkKilledAsync(long requestId, string detail, CancellationToken ct)
        {
            await using var cmd = On(BuildMarkKilled(null, requestId, detail));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return cmd.Parameters["@Updated"].Value is int n && n > 0;
        }

        public async Task CompletePassAsync(
            long passId, PassTotals totals, string? errorText, int retentionDays, CancellationToken ct)
        {
            await using var cmd = On(BuildCompletePass(null, passId, totals, errorText, retentionDays));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                await using var cmd = On(BuildReleaseLock(null));
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            catch
            {
                // The session-scoped lock is released when the connection closes anyway.
            }
            await _conn.DisposeAsync().ConfigureAwait(false);
        }

        private static string? NullableString(SqlDataReader r, string column)
        {
            var o = r.GetOrdinal(column);
            return r.IsDBNull(o) ? null : r.GetString(o);
        }

        private static DateTimeOffset? NullableDto(SqlDataReader r, string column)
        {
            var o = r.GetOrdinal(column);
            return r.IsDBNull(o) ? null : r.GetDateTimeOffset(o);
        }
    }
}
```

- [ ] **Step 5: Run to see them pass**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~DispatcherStoreContractTests"`
Expected: all PASS. A failure means the store and `010`/`003` disagree: fix the store, never the SQL (Plan 1 is done) — unless the SQL is clearly wrong, then report NEEDS_CONTEXT.

- [ ] **Step 6: Commit**

```bash
git add src/DataLoader.Core/Dispatcher/IDispatcherStore.cs src/DataLoader.Core/Dispatcher/SqlDispatcherStore.cs tests/DataLoader.Core.Tests/DispatcherStoreContractTests.cs
git commit -m "Add the dispatcher SQL store, pinned to sql/Core/003 and 010"
```

---

### Task 4: `ProcessInspector` and `LoaderProcessLauncher`

**Files:**
- Create: `src/DataLoader.Core/Dispatcher/ProcessInspector.cs`, `src/DataLoader.Core/Dispatcher/LoaderProcessLauncher.cs`
- Test: `tests/DataLoader.Core.Tests/ProcessInspectorTests.cs`, `tests/DataLoader.Core.Tests/LoaderProcessLauncherTests.cs`

These tests start real (harmless, local) processes: `cmd.exe` and `ping 127.0.0.1`. Windows only — the platform is Windows-only.

- [ ] **Step 1: Write the failing tests**

`tests/DataLoader.Core.Tests/ProcessInspectorTests.cs`:
```csharp
using System.Diagnostics;
using DataLoader.Core.Dispatcher;
using Xunit;

namespace DataLoader.Core.Tests;

public sealed class ProcessInspectorTests
{
    [Fact]
    public void StartTime_IsTheProcessCreationTime_InCentral_AndKillTreeEndsIt()
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
            { UseShellExecute = false, CreateNoWindow = true })!;
        var inspector = new ProcessInspector();

        var start = inspector.TryGetStartTime(p.Id);
        Assert.NotNull(start);
        Assert.Equal(new DateTimeOffset(p.StartTime).UtcDateTime, start!.Value.UtcDateTime);
        Assert.Equal(CentralTime.Zone.GetUtcOffset(start.Value.UtcDateTime), start.Value.Offset);

        inspector.KillTree(p.Id);
        Assert.True(p.WaitForExit(10_000));
        Assert.Null(inspector.TryGetStartTime(p.Id));
    }

    [Fact]
    public void UnknownProcess_HasNoStartTime() =>
        Assert.Null(new ProcessInspector().TryGetStartTime(int.MaxValue - 7));
}
```

`tests/DataLoader.Core.Tests/LoaderProcessLauncherTests.cs`:
```csharp
using DataLoader.Core.Dispatcher;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

public sealed class LoaderProcessLauncherTests
{
    [Fact]
    public void CommandLine_RunsTheLauncherThroughCmd()
    {
        var line = LoaderProcessLauncher.BuildCommandLine(@"C:\Windows\System32\cmd.exe", @"C:\ETL_Tools\DataLoaderPlatform\OilX.cmd");
        Assert.Equal(@"""C:\Windows\System32\cmd.exe"" /c """"C:\ETL_Tools\DataLoaderPlatform\OilX.cmd""""", line);
    }

    [Theory]
    [InlineData("OilX")]
    [InlineData("Energy_Aspects2")]
    public void SafeNames_AreAccepted(string name) => Assert.True(LoaderProcessLauncher.IsSafeLoaderName(name));

    [Theory]
    [InlineData("")]
    [InlineData("Oil X")]
    [InlineData(@"..\x")]
    [InlineData("a&b")]
    [InlineData("a\"b")]
    public void UnsafeNames_AreRefused(string name) => Assert.False(LoaderProcessLauncher.IsSafeLoaderName(name));

    [Fact]
    public void Environment_AddsScheduledAtInCentral_OrRemovesIt()
    {
        var parent = new Dictionary<string, string> { ["PATH"] = "x", [LoaderProcessLauncher.ScheduledAtVariable] = "stale" };
        var at = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        var with = LoaderProcessLauncher.BuildEnvironment(parent, at);
        Assert.Equal("2026-11-27T06:00:00-06:00", with[LoaderProcessLauncher.ScheduledAtVariable]);
        Assert.Equal("x", with["PATH"]);

        var without = LoaderProcessLauncher.BuildEnvironment(parent, null);
        Assert.False(without.ContainsKey(LoaderProcessLauncher.ScheduledAtVariable));
    }

    [Fact]
    public void EnvironmentBlock_IsSortedAndDoubleNullTerminated()
    {
        var block = LoaderProcessLauncher.BuildEnvironmentBlock(new Dictionary<string, string> { ["b"] = "2", ["A"] = "1" });
        Assert.Equal("A=1\0b=2\0\0", block);
    }

    [Theory]
    [InlineData(@"D:\cfg", @"E:\env", @"C:\P\Releases\2026_11_27\", @"D:\cfg")]
    [InlineData(null, @"E:\env", @"C:\P\Releases\2026_11_27\", @"E:\env")]
    [InlineData(null, null, @"C:\P\Releases\2026_11_27\", @"C:\P")]
    public void PlatformRoot_Resolution(string? configured, string? env, string baseDir, string expected) =>
        Assert.Equal(expected, LoaderProcessLauncher.ResolvePlatformRoot(configured, env, baseDir));

    [Fact]
    public void PlatformRoot_Unresolvable_Throws() =>
        Assert.Throws<InvalidOperationException>(() => LoaderProcessLauncher.ResolvePlatformRoot(null, null, @"C:\dev\bin\Release\net8.0\"));

    [Fact]
    public async Task Launch_StartsTheCmd_WithScheduledAt_AndReportsPidAndStartTime()
    {
        var root = Path.Combine(Path.GetTempPath(), "dlp-launch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var outFile = Path.Combine(root, "out.txt");
            await File.WriteAllTextAsync(Path.Combine(root, "ZzTest.cmd"),
                "@echo off\r\n> \"%~dp0out.tmp\" echo %DLP_SCHEDULED_AT%\r\nmove /y \"%~dp0out.tmp\" \"%~dp0out.txt\" >nul\r\n");
            var launcher = new LoaderProcessLauncher(Options.Create(new DispatcherSettings { PlatformRoot = root }));
            var at = new DateTimeOffset(2026, 11, 27, 6, 0, 0, TimeSpan.FromHours(-6));

            var launched = launcher.Launch("ZzTest", at);

            Assert.True(launched.ProcessId > 0);
            Assert.InRange(launched.StartedAt, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
            for (var i = 0; i < 100 && !File.Exists(outFile); i++) await Task.Delay(100);
            Assert.Equal("2026-11-27T06:00:00-06:00", (await File.ReadAllTextAsync(outFile)).Trim());
        }
        finally
        {
            for (var i = 0; i < 20; i++)
            {
                try { Directory.Delete(root, true); break; } catch (IOException) { await Task.Delay(100); }
            }
        }
    }

    [Fact]
    public void Launch_MissingCmd_Throws()
    {
        var launcher = new LoaderProcessLauncher(Options.Create(new DispatcherSettings { PlatformRoot = Path.GetTempPath() }));
        Assert.Throws<FileNotFoundException>(() => launcher.Launch("ZzDoesNotExist" + Guid.NewGuid().ToString("N"), null));
    }
}
```

- [ ] **Step 2: Run to see them fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~ProcessInspectorTests|FullyQualifiedName~LoaderProcessLauncherTests"`
Expected: build error (types missing).

- [ ] **Step 3: Implement `ProcessInspector`**

`src/DataLoader.Core/Dispatcher/ProcessInspector.cs`:
```csharp
using System.ComponentModel;
using System.Diagnostics;

namespace DataLoader.Core.Dispatcher;

public interface IProcessInspector
{
    /// <summary>The process's creation time in Central, or null when it no longer exists.</summary>
    DateTimeOffset? TryGetStartTime(int processId);

    /// <summary>Kills the process and every process it started.</summary>
    void KillTree(int processId);
}

public sealed class ProcessInspector : IProcessInspector
{
    public DateTimeOffset? TryGetStartTime(int processId)
    {
        try
        {
            using var p = Process.GetProcessById(processId);
            if (p.HasExited) return null;
            return CentralTime.ToCentral(new DateTimeOffset(p.StartTime));
        }
        catch (ArgumentException) { return null; }          // no such process
        catch (InvalidOperationException) { return null; }  // exited meanwhile
        catch (Win32Exception) { return null; }             // gone or not ours
    }

    public void KillTree(int processId)
    {
        using var p = Process.GetProcessById(processId);
        p.Kill(entireProcessTree: true);
    }
}
```

- [ ] **Step 4: Implement `LoaderProcessLauncher`**

`src/DataLoader.Core/Dispatcher/LoaderProcessLauncher.cs`:
```csharp
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace DataLoader.Core.Dispatcher;

public sealed record LaunchedProcess(int ProcessId, DateTimeOffset StartedAt, bool BrokeAwayFromJob);

public interface ILoaderProcessLauncher
{
    /// <summary>Starts <c>&lt;PlatformRoot&gt;\&lt;loaderName&gt;.cmd</c> and returns immediately.</summary>
    LaunchedProcess Launch(string loaderName, DateTimeOffset? scheduledAt);
}

/// <summary>
/// Starts a loader's launcher as its own process that outlives the dispatcher (spec A.15).
/// <c>CreateProcessW</c> rather than <see cref="System.Diagnostics.Process.Start(System.Diagnostics.ProcessStartInfo)"/>:
/// no handles are inherited (so the loader never holds <c>Log\Dispatcher.log</c> open), and the
/// child can break away from the <c>\DLP\Dispatcher</c> task's job object.
/// </summary>
public sealed class LoaderProcessLauncher : ILoaderProcessLauncher
{
    /// <summary>Central ISO 8601 with offset; read by the host (Plan 4).</summary>
    public const string ScheduledAtVariable = "DLP_SCHEDULED_AT";

    private static readonly Regex SafeName = new("^[A-Za-z0-9_]+$", RegexOptions.CultureInvariant);

    private readonly DispatcherSettings _settings;

    public LoaderProcessLauncher(IOptions<DispatcherSettings> settings) => _settings = settings.Value;

    public LaunchedProcess Launch(string loaderName, DateTimeOffset? scheduledAt)
    {
        if (!IsSafeLoaderName(loaderName))
            throw new ArgumentException($"'{loaderName}' is not a safe loader name", nameof(loaderName));

        var root = ResolvePlatformRoot(
            _settings.PlatformRoot, Environment.GetEnvironmentVariable("DataLoaderPlatform"), AppContext.BaseDirectory);
        var cmdPath = Path.Combine(root, loaderName + ".cmd");
        if (!File.Exists(cmdPath)) throw new FileNotFoundException($"launcher not found: {cmdPath}", cmdPath);

        var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var parentEnv = Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "", StringComparer.OrdinalIgnoreCase);
        var block = BuildEnvironmentBlock(BuildEnvironment(parentEnv, scheduledAt));

        var (pid, createdUtc, brokeAway) = Native.Start(cmdExe, BuildCommandLine(cmdExe, cmdPath), root, block);
        return new LaunchedProcess(pid, CentralTime.ToCentral(createdUtc), brokeAway);
    }

    internal static bool IsSafeLoaderName(string name) => SafeName.IsMatch(name);

    /// <summary><c>cmd /c ""path""</c>: cmd strips the outer pair, so a path with spaces still works.</summary>
    internal static string BuildCommandLine(string cmdExe, string cmdPath) => $"\"{cmdExe}\" /c \"\"{cmdPath}\"\"";

    internal static Dictionary<string, string> BuildEnvironment(
        IReadOnlyDictionary<string, string> parent, DateTimeOffset? scheduledAt)
    {
        var env = new Dictionary<string, string>(parent, StringComparer.OrdinalIgnoreCase);
        env.Remove(ScheduledAtVariable);
        if (scheduledAt is { } at)
            env[ScheduledAtVariable] = CentralTime.ToCentral(at).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        return env;
    }

    /// <summary>Win32 environment block: <c>name=value\0</c> sorted case-insensitively, then <c>\0</c>.</summary>
    internal static string BuildEnvironmentBlock(IReadOnlyDictionary<string, string> env)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in env.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(k).Append('=').Append(v).Append('\0');
        return sb.Append('\0').ToString();
    }

    internal static string ResolvePlatformRoot(string? configured, string? environmentVariable, string baseDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.TrimEnd('\\', '/');
        if (!string.IsNullOrWhiteSpace(environmentVariable)) return environmentVariable.TrimEnd('\\', '/');

        var release = new DirectoryInfo(baseDirectory.TrimEnd('\\', '/'));
        if (release.Parent is { } releases &&
            string.Equals(releases.Name, "Releases", StringComparison.OrdinalIgnoreCase) &&
            releases.Parent is { } root)
            return root.FullName.TrimEnd('\\', '/');

        throw new InvalidOperationException(
            "Cannot find the platform root: set Platform:Dispatcher:PlatformRoot or the DataLoaderPlatform " +
            $"environment variable, or run from <root>\\Releases\\<release>\\ (running from {baseDirectory}).");
    }

    private static class Native
    {
        private const uint CreateNoWindow = 0x08000000;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint CreateNewProcessGroup = 0x00000200;
        private const uint CreateBreakawayFromJob = 0x01000000;
        private const int ErrorAccessDenied = 5;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string? lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess, hThread;
            public int dwProcessId, dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessW")]
        private static extern bool CreateProcess(
            string lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
            bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
            ref StartupInfo lpStartupInfo, out ProcessInformation lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr hProcess, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        public static (int Pid, DateTimeOffset CreatedUtc, bool BrokeAway) Start(
            string applicationPath, string commandLine, string workingDirectory, string environmentBlock)
        {
            var env = Marshal.StringToHGlobalUni(environmentBlock);   // keeps the embedded \0s
            try
            {
                foreach (var breakaway in new[] { true, false })
                {
                    var flags = CreateNoWindow | CreateUnicodeEnvironment | CreateNewProcessGroup |
                                (breakaway ? CreateBreakawayFromJob : 0);
                    var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
                    if (CreateProcess(applicationPath, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero,
                            bInheritHandles: false, flags, env, workingDirectory, ref si, out var pi))
                    {
                        try
                        {
                            if (!GetProcessTimes(pi.hProcess, out var created, out _, out _, out _))
                                throw new Win32Exception(Marshal.GetLastWin32Error());
                            return (pi.dwProcessId, new DateTimeOffset(DateTime.FromFileTimeUtc(created), TimeSpan.Zero), breakaway);
                        }
                        finally
                        {
                            CloseHandle(pi.hThread);
                            CloseHandle(pi.hProcess);
                        }
                    }

                    var error = Marshal.GetLastWin32Error();
                    if (!(breakaway && error == ErrorAccessDenied)) throw new Win32Exception(error);
                    // The job forbids breakaway: start inside it instead.
                }

                throw new InvalidOperationException("unreachable");
            }
            finally
            {
                Marshal.FreeHGlobal(env);
            }
        }
    }
}
```

- [ ] **Step 5: Run to see them pass**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~ProcessInspectorTests|FullyQualifiedName~LoaderProcessLauncherTests"`
Expected: all PASS. The launch test proves the env var arrives and the pid/start time come back.

- [ ] **Step 6: Commit**

```bash
git add src/DataLoader.Core/Dispatcher/ProcessInspector.cs src/DataLoader.Core/Dispatcher/LoaderProcessLauncher.cs tests/DataLoader.Core.Tests/ProcessInspectorTests.cs tests/DataLoader.Core.Tests/LoaderProcessLauncherTests.cs
git commit -m "Add the loader process launcher (CreateProcess, no inherited handles) and process inspector"
```

---

### Task 5: Task Scheduler client and task-name rule

**Files:**
- Create: `src/DataLoader.Core/Dispatcher/TaskSchedulerClient.cs`
- Test: `tests/DataLoader.Core.Tests/TaskSchedulerClientTests.cs`

- [ ] **Step 1: Write the failing tests**

```csharp
using DataLoader.Core.Dispatcher;
using Xunit;

namespace DataLoader.Core.Tests;

public sealed class TaskSchedulerClientTests
{
    [Theory]
    [InlineData(@"\DLP\ICE")]
    [InlineData(@"\DLP\IHS PointLogic")]
    [InlineData(@"\DLP\Energy_Aspects-2")]
    public void ValidTaskNames(string name) => Assert.True(TaskNameRule.IsValid(name));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"\DLP\")]
    [InlineData(@"\dlp\ICE")]
    [InlineData(@"\DLP\a\b")]
    [InlineData(@"\DLP\a;b")]
    [InlineData(@"\DLP\Café")]
    [InlineData(@"\Other\ICE")]
    [InlineData("\\DLP\\ICE\n")]
    public void InvalidTaskNames(string? name) => Assert.False(TaskNameRule.IsValid(name));

    [Fact]
    public void MissingTask_IsReportedAsNotExisting()
    {
        var state = new TaskSchedulerClient().GetState(@"\DLP-Test-" + Guid.NewGuid().ToString("N") + @"\Nope");
        Assert.False(state.Exists);
    }
}
```

- [ ] **Step 2: Run to see them fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~TaskSchedulerClientTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`src/DataLoader.Core/Dispatcher/TaskSchedulerClient.cs`:
```csharp
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DataLoader.Core.Dispatcher;

/// <summary><c>\DLP\</c> then 1+ letters, digits, space, <c>_</c>, <c>-</c>; case-sensitive (spec B §4.2 step 3).</summary>
public static class TaskNameRule
{
    private static readonly Regex Pattern = new(@"^\\DLP\\[A-Za-z0-9 _-]+\z", RegexOptions.CultureInvariant);

    public static bool IsValid(string? taskName) => taskName is not null && Pattern.IsMatch(taskName);
}

public sealed record TaskState(bool Exists, bool IsEnabled, bool IsRunning, DateTime LastRunTime);

public interface ITaskSchedulerClient
{
    TaskState GetState(string taskPath);

    void Run(string taskPath);
}

/// <summary>
/// Task Scheduler 2.0 COM API (<c>Schedule.Service</c>), late-bound. Used only for loaders still on
/// source 1 (spec A.6): read the task's state, run it, confirm it started.
/// </summary>
public sealed class TaskSchedulerClient : ITaskSchedulerClient
{
    private const int StateDisabled = 1;
    private const int StateRunning = 4;
    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);

    public TaskState GetState(string taskPath)
    {
        dynamic? task = GetTask(taskPath);
        if (task is null) return new TaskState(false, false, false, DateTime.MinValue);

        int state = task.State;
        DateTime lastRun = task.LastRunTime;
        return new TaskState(true, state != StateDisabled, state == StateRunning, lastRun);
    }

    public void Run(string taskPath)
    {
        dynamic? task = GetTask(taskPath) ?? throw new InvalidOperationException($"task {taskPath} does not exist");
        task.Run(null);
    }

    private static dynamic? GetTask(string taskPath)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        try
        {
            return service.GetFolder(@"\").GetTask(taskPath);
        }
        catch (COMException ex) when (ex.HResult is HResultFileNotFound or HResultPathNotFound)
        {
            return null;
        }
    }
}
```

- [ ] **Step 4: Run to see them pass**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~TaskSchedulerClientTests"`
Expected: all PASS. If `MissingTask_IsReportedAsNotExisting` fails with a different HRESULT, add that HRESULT to the `when` filter (report which one).

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Core/Dispatcher/TaskSchedulerClient.cs tests/DataLoader.Core.Tests/TaskSchedulerClientTests.cs
git commit -m "Add the Task Scheduler client and the \\DLP\\ task-name rule"
```

---

### Task 6: `DispatcherRunner`

**Files:**
- Create: `src/DataLoader.Core/Dispatcher/DispatcherRunner.cs`
- Test: `tests/DataLoader.Core.Tests/DispatcherRunnerTests.cs`

One pass (spec B §4.2, A.4, A.6): settings off → exit 0; lock busy → exit 0, no pass row; else begin pass → kill overruns → record due slots → start Queued requests (≤ `MaxStartsPerPass`) → close pass. Exit 1 if anything failed or errored, 2 if cancelled, else 0.

- [ ] **Step 1: Write the failing tests**

Create `tests/DataLoader.Core.Tests/DispatcherRunnerTests.cs`:

```csharp
using DataLoader.Core.Configuration;
using DataLoader.Core.Dispatcher;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

public sealed class DispatcherRunnerTests
{
    private static DateTimeOffset C(int d, int h, int mi) => new(2026, 11, d, h, mi, 0, TimeSpan.FromHours(-6));

    // ------------------------------------------------------------------ fakes

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    private sealed class Req
    {
        public long Id;
        public int LoaderId;
        public string LoaderName = "";
        public RunRequestType Type;
        public RunRequestStatus Status = RunRequestStatus.Queued;
        public DateTimeOffset? DueAt;
        public string? Detail;
        public int? ProcessId;
        public DateTimeOffset? ProcessStartedAt;
    }

    private sealed class FakeSession : IDispatcherSession
    {
        public readonly List<LoaderScheduleRow> Schedules = new();
        public readonly List<CronLine> Cron = new();
        public readonly List<Req> Requests = new();
        public readonly HashSet<string> Running = new();
        public readonly List<LaunchedRequest> Launched = new();
        public readonly List<(long Id, string Detail)> Killed = new();
        public SlotOutcome? ForceOutcome;
        public int Began;
        public int? MaxRowsAsked;
        public PassTotals? Totals;
        public string? ErrorText;
        public bool Disposed;
        private long _next = 100;

        public Req AddOnDemand(int loaderId, string name)
        {
            var r = new Req { Id = _next++, LoaderId = loaderId, LoaderName = name, Type = RunRequestType.OnDemand };
            Requests.Add(r);
            return r;
        }

        public Task<long> BeginPassAsync(string h, string? v, CancellationToken ct) { Began++; return Task.FromResult(1L); }

        public Task<(IReadOnlyList<LoaderScheduleRow>, IReadOnlyList<CronLine>)> GetSchedulesAsync(CancellationToken ct) =>
            Task.FromResult<(IReadOnlyList<LoaderScheduleRow>, IReadOnlyList<CronLine>)>((Schedules, Cron));

        public Task<SlotOutcome> RecordSlotAsync(SlotDecision d, CancellationToken ct)
        {
            if (ForceOutcome is { } forced) return Task.FromResult(forced);
            if (Requests.Any(r => r.LoaderId == d.LoaderId && r.DueAt >= d.DueAt)) return Task.FromResult(SlotOutcome.AlreadyHandled);
            var queued = Requests.FirstOrDefault(r => r.LoaderId == d.LoaderId && r.Status == RunRequestStatus.Queued);
            var skip = d.Skip || queued is not null;
            Requests.Add(new Req
            {
                Id = _next++, LoaderId = d.LoaderId, LoaderName = d.LoaderName, Type = d.Type, DueAt = d.DueAt,
                Status = skip ? RunRequestStatus.Skipped : RunRequestStatus.Queued,
                Detail = queued is not null ? $"covered by request {queued.Id}" : d.Detail
            });
            return Task.FromResult(skip ? SlotOutcome.Skipped : SlotOutcome.Queued);
        }

        public Task<IReadOnlyList<QueuedRequest>> GetQueuedAsync(int maxRows, CancellationToken ct)
        {
            MaxRowsAsked = maxRows;
            IReadOnlyList<QueuedRequest> list = Requests.Where(r => r.Status == RunRequestStatus.Queued).OrderBy(r => r.Id).Take(maxRows)
                .Select(r =>
                {
                    var s = Schedules.FirstOrDefault(x => x.LoaderId == r.LoaderId);
                    return new QueuedRequest(r.Id, r.LoaderId, r.LoaderName, r.Type, r.DueAt, C(27, 0, 0),
                        s?.Source, s?.TaskName, s is null ? null : true);
                }).ToList();
            return Task.FromResult(list);
        }

        public Task<bool> IsLoaderRunningAsync(string name, CancellationToken ct) => Task.FromResult(Running.Contains(name));

        public Task CompleteRequestAsync(long id, RunRequestStatus status, string? detail, int? pid, DateTimeOffset? ps, CancellationToken ct)
        {
            var r = Requests.Single(x => x.Id == id);
            Assert.Equal(RunRequestStatus.Queued, r.Status);
            r.Status = status;
            r.Detail = detail;
            r.ProcessId = pid;
            r.ProcessStartedAt = ps;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<LaunchedRequest>> GetLaunchedAsync(int lookbackHours, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LaunchedRequest>>(Launched);

        public Task<bool> MarkKilledAsync(long id, string detail, CancellationToken ct) { Killed.Add((id, detail)); return Task.FromResult(true); }

        public Task CompletePassAsync(long passId, PassTotals totals, string? errorText, int retention, CancellationToken ct)
        {
            Totals = totals;
            ErrorText = errorText;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class FakeStore : IDispatcherStore
    {
        public FakeSession? Session = new();
        public int Opened;
        public Task<IDispatcherSession?> TryOpenSessionAsync(CancellationToken ct) { Opened++; return Task.FromResult<IDispatcherSession?>(Session); }
    }

    private sealed class FakeLauncher : ILoaderProcessLauncher
    {
        public readonly List<(string Name, DateTimeOffset? At)> Calls = new();
        public Exception? Throw;
        public static readonly DateTimeOffset Started = new(2026, 11, 27, 6, 5, 0, TimeSpan.FromHours(-6));
        public LaunchedProcess Launch(string name, DateTimeOffset? at)
        {
            Calls.Add((name, at));
            if (Throw is not null) throw Throw;
            return new LaunchedProcess(4242, Started, true);
        }
    }

    private sealed class FakeTasks : ITaskSchedulerClient
    {
        public TaskState State = new(true, true, false, new DateTime(2026, 11, 26, 6, 0, 0));
        public bool AcceptRun = true;
        public readonly List<string> Runs = new();
        public TaskState GetState(string path) => State;
        public void Run(string path)
        {
            Runs.Add(path);
            if (AcceptRun) State = State with { LastRunTime = State.LastRunTime.AddDays(1) };
        }
    }

    private sealed class FakeProcesses : IProcessInspector
    {
        public readonly Dictionary<int, DateTimeOffset> Alive = new();
        public readonly List<int> Killed = new();
        public DateTimeOffset? TryGetStartTime(int pid) => Alive.TryGetValue(pid, out var t) ? t : null;
        public void KillTree(int pid) { Killed.Add(pid); Alive.Remove(pid); }
    }

    private sealed class Rig
    {
        public readonly FakeStore Store = new();
        public readonly FakeLauncher Launcher = new();
        public readonly FakeTasks Tasks = new();
        public readonly FakeProcesses Processes = new();
        public readonly FakeTime Time = new() { Now = C(27, 6, 2) };
        public readonly DispatcherSettings Settings = new();
        public readonly PlatformSettings Platform = new();
        public FakeSession Session => Store.Session!;

        public DispatcherRunner Runner() => new(Store, Launcher, Tasks, Processes, Options.Create(Settings),
            Options.Create(Platform), Time, NullLogger<DispatcherRunner>.Instance) { Delay = (_, _) => Task.CompletedTask };

        public Task<int> RunAsync() => Runner().RunAsync(CancellationToken.None);

        public void Dispatcher(int id, string name, params string[] cron)
        {
            Session.Schedules.Add(new LoaderScheduleRow(id, name, ScheduleSource.Dispatcher, null, 120, C(26, 0, 0), null, null));
            foreach (var c in cron) Session.Cron.Add(new CronLine(Session.Cron.Count + 1, id, c));
        }

        public void TaskSource(int id, string name, string? taskName) =>
            Session.Schedules.Add(new LoaderScheduleRow(id, name, ScheduleSource.TaskScheduler, taskName, 120, C(26, 0, 0), null, null));
    }

    // ------------------------------------------------------------------ tests

    [Fact]
    public async Task Disabled_DoesNothing()
    {
        var rig = new Rig();
        rig.Settings.Enabled = false;
        Assert.Equal(0, await rig.RunAsync());
        Assert.Equal(0, rig.Store.Opened);
    }

    // B §8 test 13
    [Fact]
    public async Task LockHeld_ExitsZero_WithoutAPass()
    {
        var rig = new Rig();
        rig.Store.Session = null;
        Assert.Equal(0, await rig.RunAsync());
    }

    // B §8 test 7 + launch: a due slot is queued, then started as a process with the slot as DLP_SCHEDULED_AT
    [Fact]
    public async Task DueSlot_IsQueuedThenStarted()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 6 * * *");

        Assert.Equal(0, await rig.RunAsync());

        var r = Assert.Single(rig.Session.Requests);
        Assert.Equal(RunRequestStatus.Started, r.Status);
        Assert.Equal(4242, r.ProcessId);
        Assert.Equal(FakeLauncher.Started, r.ProcessStartedAt);
        Assert.Equal(("OilX", (DateTimeOffset?)C(27, 6, 0)), Assert.Single(rig.Launcher.Calls));
        Assert.Equal(new PassTotals(1, 1, 0, 0, 0), rig.Session.Totals);
        Assert.Null(rig.Session.ErrorText);
        Assert.True(rig.Session.Disposed);
    }

    [Fact]
    public async Task OnDemandForADispatcherLoader_StartsWithoutScheduledAt()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        rig.Session.AddOnDemand(1, "OilX");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(("OilX", (DateTimeOffset?)null), Assert.Single(rig.Launcher.Calls));
    }

    // B §8 test 3
    [Fact]
    public async Task RunningLoader_IsSkipped_AndNothingStarts()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        var r = rig.Session.AddOnDemand(1, "OilX");
        rig.Session.Running.Add("OilX");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Skipped, r.Status);
        Assert.Equal("already running", r.Detail);
        Assert.Empty(rig.Launcher.Calls);
    }

    // B §8 test 12
    [Fact]
    public async Task SlotWhileAnOnDemandIsQueued_IsSkippedAsCovered_AndOneStart()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 6 * * *");
        var onDemand = rig.Session.AddOnDemand(1, "OilX");

        Assert.Equal(0, await rig.RunAsync());

        var slot = rig.Session.Requests.Single(x => x.DueAt is not null);
        Assert.Equal(RunRequestStatus.Skipped, slot.Status);
        Assert.Equal($"covered by request {onDemand.Id}", slot.Detail);
        Assert.Single(rig.Launcher.Calls);
    }

    // B §8 test 2
    [Fact]
    public async Task TaskSchedulerLoader_RunsItsTask_AndIsStarted()
    {
        var rig = new Rig();
        rig.TaskSource(1, "IHSPointLogic", @"\DLP\IHS PointLogic");
        var r = rig.Session.AddOnDemand(1, "IHSPointLogic");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(@"\DLP\IHS PointLogic", Assert.Single(rig.Tasks.Runs));
        Assert.Equal(RunRequestStatus.Started, r.Status);
        Assert.Contains(@"\DLP\IHS PointLogic", r.Detail);
        Assert.Empty(rig.Launcher.Calls);
    }

    // B §8 test 2 (second half)
    [Fact]
    public async Task InvalidTaskName_Fails_AndRunsNothing()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE;del");
        var r = rig.Session.AddOnDemand(1, "ICE");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Empty(rig.Tasks.Runs);
    }

    // spec A.6
    [Fact]
    public async Task BusyTask_IsSkipped()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        rig.Tasks.State = rig.Tasks.State with { IsRunning = true };
        var r = rig.Session.AddOnDemand(1, "ICE");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Skipped, r.Status);
        Assert.Contains("busy", r.Detail);
        Assert.Empty(rig.Tasks.Runs);
    }

    [Fact]
    public async Task TaskThatDoesNotStart_IsFailed()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        rig.Tasks.AcceptRun = false;
        var r = rig.Session.AddOnDemand(1, "ICE");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Contains("did not start", r.Detail);
    }

    [Fact]
    public async Task DisabledOrMissingTask_IsFailed()
    {
        var rig = new Rig();
        rig.TaskSource(1, "ICE", @"\DLP\ICE");
        rig.Tasks.State = rig.Tasks.State with { IsEnabled = false };
        var r = rig.Session.AddOnDemand(1, "ICE");

        Assert.Equal(1, await rig.RunAsync());
        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Contains("disabled", r.Detail);
    }

    [Fact]
    public async Task QueuedRequestWithoutASchedule_IsFailed()
    {
        var rig = new Rig();
        var r = rig.Session.AddOnDemand(9, "MISO");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Contains("no enabled core.LoaderSchedule row", r.Detail);
    }

    [Fact]
    public async Task LaunchFailure_IsFailed_WithTheMessage()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 23 * * *");
        var r = rig.Session.AddOnDemand(1, "OilX");
        rig.Launcher.Throw = new FileNotFoundException("launcher not found: X");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Equal(RunRequestStatus.Failed, r.Status);
        Assert.Contains("launcher not found", r.Detail);
        Assert.Equal(1, rig.Session.Totals!.Failed);
    }

    // B §8 test 19
    [Fact]
    public async Task ManyDue_StartsAtMostMaxStartsPerPass()
    {
        var rig = new Rig();
        rig.Settings.MaxStartsPerPass = 4;
        for (var i = 1; i <= 6; i++) rig.Dispatcher(i, "L" + i, "0 6 * * *");

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(4, rig.Session.MaxRowsAsked);
        Assert.Equal(4, rig.Launcher.Calls.Count);
        Assert.Equal(2, rig.Session.Requests.Count(x => x.Status == RunRequestStatus.Queued));

        rig.Time.Now = C(27, 6, 7);
        Assert.Equal(0, await rig.RunAsync());
        Assert.Equal(6, rig.Launcher.Calls.Count);
    }

    // B §8 test 14
    [Fact]
    public async Task InvalidCron_PassCompletes_OthersHandled_ExitOne()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "Bad", "nope");
        rig.Dispatcher(2, "OilX", "0 6 * * *");

        Assert.Equal(1, await rig.RunAsync());

        Assert.Single(rig.Launcher.Calls);
        Assert.Contains("nope", rig.Session.ErrorText);
        Assert.NotNull(rig.Session.Totals);
    }

    [Fact]
    public async Task RetryOutcome_IsAPassError()
    {
        var rig = new Rig();
        rig.Dispatcher(1, "OilX", "0 6 * * *");
        rig.Session.ForceOutcome = SlotOutcome.Retry;

        Assert.Equal(1, await rig.RunAsync());
        Assert.Contains("OilX", rig.Session.ErrorText);
    }

    // spec A.4
    [Fact]
    public async Task OverrunningLoaderItStarted_IsKilled()
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["OilX"] = 60;
        var started = C(27, 4, 0);
        rig.Session.Launched.Add(new LaunchedRequest(55, "OilX", 777, started.AddSeconds(1), started));
        rig.Processes.Alive[777] = started.AddSeconds(1);
        rig.Time.Now = C(27, 5, 16);   // 76 min > 60 + 15

        Assert.Equal(0, await rig.RunAsync());

        Assert.Equal(777, Assert.Single(rig.Processes.Killed));
        Assert.Equal(55, Assert.Single(rig.Session.Killed).Id);
        Assert.Equal(1, rig.Session.Totals!.Killed);
    }

    [Theory]
    [InlineData(74, true, true)]    // within deadline + grace
    [InlineData(80, false, true)]   // process id reused (start time differs)
    [InlineData(80, true, false)]   // process already gone
    public async Task NoKill_WhenWithinDeadline_OrPidReused_OrGone(int minutesElapsed, bool sameStart, bool alive)
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["OilX"] = 60;
        var started = C(27, 4, 0);
        rig.Session.Launched.Add(new LaunchedRequest(55, "OilX", 777, started.AddSeconds(1), started));
        if (alive) rig.Processes.Alive[777] = sameStart ? started.AddSeconds(1) : started.AddSeconds(2);
        rig.Time.Now = started.AddMinutes(minutesElapsed);

        Assert.Equal(0, await rig.RunAsync());

        Assert.Empty(rig.Processes.Killed);
        Assert.Empty(rig.Session.Killed);
    }

    [Fact]
    public async Task LoaderWithoutADeadline_IsNeverKilled()
    {
        var rig = new Rig();
        rig.Platform.RunDeadlineMinutes["ICE"] = 60;
        var started = C(25, 4, 0);
        rig.Session.Launched.Add(new LaunchedRequest(55, "OilX", 777, started, started));
        rig.Processes.Alive[777] = started;

        Assert.Equal(0, await rig.RunAsync());
        Assert.Empty(rig.Processes.Killed);
    }
}
```

- [ ] **Step 2: Run to see them fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~DispatcherRunnerTests"`
Expected: build error, `DispatcherRunner` does not exist.

- [ ] **Step 3: Implement**

Create `src/DataLoader.Core/Dispatcher/DispatcherRunner.cs`:

```csharp
using DataLoader.Core.Configuration;
using DataLoader.Core.Watchdog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.Core.Dispatcher;

/// <summary>
/// One dispatcher pass (<c>DataLoader.Host.exe --dispatch</c>, every 5 minutes from <c>\DLP\Dispatcher</c>).
/// It starts loaders as their own processes and exits within seconds; it never loads data and never takes a
/// loader lock (spec B §4.1). Exit codes: 0 clean (also: disabled, or another pass holds the lock),
/// 1 a request failed or the pass had an error, 2 cancelled.
/// </summary>
public sealed class DispatcherRunner
{
    internal const string AlreadyRunning = "already running";

    private readonly IDispatcherStore _store;
    private readonly ILoaderProcessLauncher _launcher;
    private readonly ITaskSchedulerClient _tasks;
    private readonly IProcessInspector _processes;
    private readonly DispatcherSettings _settings;
    private readonly PlatformSettings _platform;
    private readonly TimeProvider _time;
    private readonly ILogger<DispatcherRunner> _logger;

    public DispatcherRunner(
        IDispatcherStore store,
        ILoaderProcessLauncher launcher,
        ITaskSchedulerClient tasks,
        IProcessInspector processes,
        IOptions<DispatcherSettings> settings,
        IOptions<PlatformSettings> platform,
        TimeProvider time,
        ILogger<DispatcherRunner> logger)
    {
        _store = store;
        _launcher = launcher;
        _tasks = tasks;
        _processes = processes;
        _settings = settings.Value;
        _platform = platform.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>Test seam for the task-start confirmation wait.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (d, ct) => Task.Delay(d, ct);

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (!_settings.Enabled)
        {
            _logger.LogInformation("Dispatcher disabled (Platform:Dispatcher:Enabled = false); nothing to do");
            return 0;
        }

        await using var session = await _store.TryOpenSessionAsync(cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            _logger.LogInformation("Another dispatcher pass holds DataLoader:Dispatcher; exiting without a pass");
            return 0;
        }

        var appVersion = WatchdogFindingMapper.AppVersionFromBaseDirectory(AppContext.BaseDirectory);
        var passId = await session.BeginPassAsync(Environment.MachineName, appVersion, cancellationToken).ConfigureAwait(false);
        var pass = new PassState();
        var cancelled = false;

        try
        {
            await KillOverrunsAsync(session, pass, cancellationToken).ConfigureAwait(false);
            await RecordDueSlotsAsync(session, pass, cancellationToken).ConfigureAwait(false);
            await StartQueuedAsync(session, pass, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
            pass.Errors.Add("pass cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Dispatcher pass {PassId} aborted", passId);
            pass.Errors.Add($"pass aborted: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            await session.CompletePassAsync(passId, pass.Totals(), pass.ErrorText(), _settings.PassRetentionDays,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not close dispatcher pass {PassId}", passId);
            pass.Errors.Add("could not close the pass");
        }

        _logger.LogInformation(
            "Dispatcher pass {PassId}: {Created} request(s) created, {Started} started, {Skipped} skipped, {Failed} failed, {Killed} killed, {Errors} error(s)",
            passId, pass.Created, pass.Started, pass.Skipped, pass.Failed, pass.Killed, pass.Errors.Count);

        if (cancelled) return 2;
        return pass.Errors.Count == 0 && pass.Failed == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ kill (spec A.4)

    private async Task KillOverrunsAsync(IDispatcherSession session, PassState pass, CancellationToken ct)
    {
        var deadlines = _platform.RunDeadlineMinutes.Values.Where(v => v > 0).ToList();
        if (deadlines.Count == 0) return;

        var lookbackHours = (int)Math.Ceiling((deadlines.Max() + _settings.KillGraceMinutes) / 60.0) + 1;
        var now = _time.GetUtcNow();
        var grace = TimeSpan.FromMinutes(_settings.KillGraceMinutes);

        foreach (var r in await session.GetLaunchedAsync(lookbackHours, ct).ConfigureAwait(false))
        {
            var deadline = _platform.RunDeadlineFor(r.LoaderName);
            if (deadline is null) continue;
            if (now - r.StartedAt < deadline.Value + grace) continue;

            try
            {
                var live = _processes.TryGetStartTime(r.ProcessId);
                if (live is null || r.ProcessStartedAt is null || live.Value != r.ProcessStartedAt.Value) continue;

                _processes.KillTree(r.ProcessId);
                var minutes = (int)(now - r.StartedAt).TotalMinutes;
                var detail = $"killed after {minutes} min: run deadline {deadline.Value.TotalMinutes:0} + grace {_settings.KillGraceMinutes} min";
                _logger.LogWarning("Killed {Loader} (pid {Pid}, request {RequestId}): {Detail}", r.LoaderName, r.ProcessId, r.RequestId, detail);
                if (await session.MarkKilledAsync(r.RequestId, detail, ct).ConfigureAwait(false)) pass.Killed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors.Add($"{r.LoaderName}: could not kill pid {r.ProcessId}: {ex.Message}");
            }
        }
    }

    // ------------------------------------------------------------------ slots (spec B §4.2 step 2)

    private async Task RecordDueSlotsAsync(IDispatcherSession session, PassState pass, CancellationToken ct)
    {
        var (schedules, cron) = await session.GetSchedulesAsync(ct).ConfigureAwait(false);
        var plan = SlotPlanner.Plan(schedules, cron, CentralTime.Now(_time), _settings.OnTimeToleranceMinutes);
        pass.Errors.AddRange(plan.Errors);

        foreach (var d in plan.Decisions)
        {
            try
            {
                switch (await session.RecordSlotAsync(d, ct).ConfigureAwait(false))
                {
                    case SlotOutcome.Queued:
                        pass.Created++;
                        break;
                    case SlotOutcome.Skipped:
                        pass.Created++;
                        pass.Skipped++;
                        break;
                    case SlotOutcome.Retry:
                        pass.Errors.Add($"{d.LoaderName}: slot {d.DueAt:yyyy-MM-dd HH:mm zzz} collided twice; the next pass retries it");
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors.Add($"{d.LoaderName}: could not record slot {d.DueAt:yyyy-MM-dd HH:mm zzz}: {ex.Message}");
            }
        }
    }

    // ------------------------------------------------------------------ starts (spec B §4.2 step 3, A.6)

    private sealed record StartResult(RunRequestStatus Status, string Detail, int? ProcessId = null, DateTimeOffset? ProcessStartedAt = null);

    private async Task StartQueuedAsync(IDispatcherSession session, PassState pass, CancellationToken ct)
    {
        foreach (var q in await session.GetQueuedAsync(_settings.MaxStartsPerPass, ct).ConfigureAwait(false))
        {
            StartResult result;
            try
            {
                result = await StartOneAsync(session, q, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = new StartResult(RunRequestStatus.Failed, $"{ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                await session.CompleteRequestAsync(q.RequestId, result.Status, result.Detail, result.ProcessId,
                    result.ProcessStartedAt, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors.Add($"{q.LoaderName}: could not record request {q.RequestId} as {result.Status}: {ex.Message}");
                continue;
            }

            switch (result.Status)
            {
                case RunRequestStatus.Started: pass.Started++; break;
                case RunRequestStatus.Skipped: pass.Skipped++; break;
                case RunRequestStatus.Failed:
                    pass.Failed++;
                    _logger.LogWarning("Request {RequestId} for {Loader} failed: {Detail}", q.RequestId, q.LoaderName, result.Detail);
                    break;
            }
        }
    }

    private async Task<StartResult> StartOneAsync(IDispatcherSession session, QueuedRequest q, CancellationToken ct)
    {
        if (q.Source is null || q.IsEnabled != true)
            return new StartResult(RunRequestStatus.Failed, "the loader has no enabled core.LoaderSchedule row");

        if (await session.IsLoaderRunningAsync(q.LoaderName, ct).ConfigureAwait(false))
            return new StartResult(RunRequestStatus.Skipped, AlreadyRunning);

        if (q.Source == ScheduleSource.TaskScheduler)
            return await StartTaskAsync(q, ct).ConfigureAwait(false);

        var launched = _launcher.Launch(q.LoaderName, q.DueAt);
        var job = launched.BrokeAwayFromJob ? "outside the dispatcher's job" : "inside the dispatcher's job";
        return new StartResult(RunRequestStatus.Started, $"pid {launched.ProcessId} ({job})", launched.ProcessId, launched.StartedAt);
    }

    private async Task<StartResult> StartTaskAsync(QueuedRequest q, CancellationToken ct)
    {
        if (!TaskNameRule.IsValid(q.TaskName))
            return new StartResult(RunRequestStatus.Failed, $"invalid TaskName '{q.TaskName}'");

        var name = q.TaskName!;
        var before = _tasks.GetState(name);
        if (!before.Exists) return new StartResult(RunRequestStatus.Failed, $"task {name} does not exist");
        if (!before.IsEnabled) return new StartResult(RunRequestStatus.Failed, $"task {name} is disabled");
        if (before.IsRunning) return new StartResult(RunRequestStatus.Skipped, $"task {name} is busy");

        _tasks.Run(name);

        var attempts = Math.Max(1, _settings.TaskStartConfirmSeconds / 2);
        for (var i = 0; i < attempts; i++)
        {
            var after = _tasks.GetState(name);
            if (after.IsRunning || after.LastRunTime > before.LastRunTime)
                return new StartResult(RunRequestStatus.Started, $"task accepted: {name}");
            await Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }

        return new StartResult(RunRequestStatus.Failed,
            $"task {name} did not start within {_settings.TaskStartConfirmSeconds}s");
    }

    // ------------------------------------------------------------------ pass bookkeeping

    private sealed class PassState
    {
        public int Created, Started, Skipped, Failed, Killed;
        public List<string> Errors { get; } = new();

        public PassTotals Totals() => new(Created, Started, Skipped, Failed, Killed);

        public string? ErrorText() => Errors.Count == 0 ? null : string.Join(" | ", Errors);
    }
}
```

- [ ] **Step 4: Run to see them pass**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~DispatcherRunnerTests"`
Expected: all PASS.

- [ ] **Step 5: Commit**

```bash
git add src/DataLoader.Core/Dispatcher/DispatcherRunner.cs tests/DataLoader.Core.Tests/DispatcherRunnerTests.cs
git commit -m "Add the dispatcher pass: kill overruns, record due slots, start queued requests"
```

---

### Task 7: Host wiring (`--dispatch`)

**Files:**
- Modify: `src/DataLoader.Host/HostArguments.cs`, `src/DataLoader.Host/Program.cs`, `src/DataLoader.Host/appsettings.json`
- Test: `tests/DataLoader.Host.Tests/HostArgumentsTests.cs`, `tests/DataLoader.Host.Tests/BuildServiceProviderTests.cs`

- [ ] **Step 1: Write the failing tests**

Append to the class in `tests/DataLoader.Host.Tests/HostArgumentsTests.cs`:
```csharp
    [Theory]
    [InlineData("--dispatch")]
    [InlineData("/dispatch")]
    [InlineData("--DISPATCH")]
    public void DispatchFlag_SelectsDispatchMode(string flag)
    {
        var parsed = HostArguments.Parse(new[] { flag }, Known);

        Assert.True(parsed.IsValid);
        Assert.True(parsed.DispatchMode);
        Assert.False(parsed.WatchdogMode);
        Assert.Empty(parsed.Loaders);
    }

    [Fact]
    public void DispatchFlag_WithALoader_IsRejected()
    {
        var parsed = HostArguments.Parse(new[] { "--dispatch", "Platts" }, Known);
        Assert.False(parsed.IsValid);
        Assert.Contains("--dispatch", parsed.Error);
    }

    [Fact]
    public void DispatchAndWatchdogTogether_AreRejected()
    {
        var parsed = HostArguments.Parse(new[] { "--dispatch", "--watchdog" }, Known);
        Assert.False(parsed.IsValid);
        Assert.Contains("cannot be combined", parsed.Error);
    }
```

Read `tests/DataLoader.Host.Tests/BuildServiceProviderTests.cs` first, then add one test that builds the container the same way the existing tests do (reuse that file's configuration helper; if there is none, use the in-memory configuration below) and resolves the runner:
```csharp
    [Fact]
    public void Container_ResolvesTheDispatcherRunner()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platform:LoadLogConnectionString"] = "Server=.;Database=x;Integrated Security=true",
                ["Platform:Notifications:Enabled"] = "false"
            })
            .Build();

        using var services = Program.BuildServiceProvider(
            configuration, Array.Empty<ILoaderModule>(), Array.Empty<string>(), NullLogger.Instance);

        Assert.NotNull(services.GetRequiredService<DataLoader.Core.Dispatcher.DispatcherRunner>());
    }
```
(Add any `using` the file lacks: `Microsoft.Extensions.Configuration`, `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Logging.Abstractions`, `DataLoader.Core.Abstractions`.)

- [ ] **Step 2: Run to see them fail**

Run: `dotnet test tests/DataLoader.Host.Tests/DataLoader.Host.Tests.csproj -c Release`
Expected: build error (`DispatchMode` missing).

- [ ] **Step 3: Update `HostArguments`**

Replace the body of `src/DataLoader.Host/HostArguments.cs`'s class with:
```csharp
    public bool WatchdogMode { get; private init; }
    public bool DispatchMode { get; private init; }
    public IReadOnlyList<string> Loaders { get; private init; } = Array.Empty<string>();
    public string? Error { get; private init; }
    public bool IsValid => Error is null;

    private static bool IsFlag(string arg, string name) =>
        arg.Equals("--" + name, StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("/" + name, StringComparison.OrdinalIgnoreCase);

    public static HostArguments Parse(string[] args, IReadOnlyList<string> knownLoaders)
    {
        if (args.Length == 0) return new HostArguments();

        var watchdog = args.Any(a => IsFlag(a, "watchdog"));
        var dispatch = args.Any(a => IsFlag(a, "dispatch"));

        if (watchdog && dispatch)
            return new HostArguments { Error = $"--watchdog and --dispatch cannot be combined; got: {string.Join(" ", args)}" };

        if (watchdog || dispatch)
        {
            if (args.Length > 1)
            {
                return new HostArguments
                {
                    Error = watchdog
                        ? "--watchdog runs the absence watchdog and takes no other arguments; " + $"got: {string.Join(" ", args)}"
                        : "--dispatch runs one loader-dispatcher pass and takes no other arguments; " + $"got: {string.Join(" ", args)}"
                };
            }
            return new HostArguments { WatchdogMode = watchdog, DispatchMode = dispatch };
        }

        var known = knownLoaders.ToDictionary(n => n, StringComparer.OrdinalIgnoreCase);
        var resolved = new List<string>();
        var unknown = new List<string>();

        foreach (var arg in args)
        {
            if (known.TryGetValue(arg, out var canonical)) resolved.Add(canonical);
            else unknown.Add(arg);
        }

        if (unknown.Count > 0)
        {
            return new HostArguments
            {
                Error = $"Unknown loader(s): {string.Join(", ", unknown)}. " +
                        $"Known: {string.Join(", ", knownLoaders)}"
            };
        }

        return new HostArguments { Loaders = resolved };
    }
```
Update the class `<summary>` to mention `--dispatch` next to `--watchdog`.

- [ ] **Step 4: Update `Program.cs`**

1. Add `using DataLoader.Core.Dispatcher;` and `using Microsoft.Extensions.DependencyInjection.Extensions;`.
2. In the `<summary>` mode list, add `DataLoader.Host.exe --dispatch → run one loader-dispatcher pass instead of any loader`.
3. Inside the `RunWithSafeDisposalAsync` body, directly after the `if (parsed.WatchdogMode) { … }` block, add:
```csharp
                if (parsed.DispatchMode)
                {
                    var dispatcher = services.GetRequiredService<DispatcherRunner>();
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
                    return await dispatcher.RunAsync(cts.Token);
                }
```
4. In `BuildServiceProvider`, directly after the watchdog registrations (`services.AddSingleton<WatchdogRunner>();`), add:
```csharp
        // Loader dispatcher (--dispatch). Resolving these touches nothing: the platform root is
        // resolved, and the database opened, only when a pass runs.
        services.Configure<DispatcherSettings>(configuration.GetSection(DispatcherSettings.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IDispatcherStore, SqlDispatcherStore>();
        services.AddSingleton<ILoaderProcessLauncher, LoaderProcessLauncher>();
        services.AddSingleton<ITaskSchedulerClient, TaskSchedulerClient>();
        services.AddSingleton<IProcessInspector, ProcessInspector>();
        services.AddSingleton<DispatcherRunner>();
```

- [ ] **Step 5: Add the settings keys**

In `src/DataLoader.Host/appsettings.json`, inside `"Platform"`, directly after the `"Watchdog": { … }` object (keep valid JSON — add the comma), add:
```json
    "Dispatcher": {
      "Enabled": true,
      "OnTimeToleranceMinutes": 10,
      "MaxStartsPerPass": 10,
      "PassRetentionDays": 30,
      "KillGraceMinutes": 15,
      "TaskStartConfirmSeconds": 30
    }
```
`PlatformRoot` is deliberately absent: production sets the `DataLoaderPlatform` environment variable.

- [ ] **Step 6: Run the host tests**

Run: `dotnet test tests/DataLoader.Host.Tests/DataLoader.Host.Tests.csproj -c Release`
Expected: all PASS (existing watchdog-flag tests unchanged).

- [ ] **Step 7: Commit**

```bash
git add src/DataLoader.Host tests/DataLoader.Host.Tests
git commit -m "Add the --dispatch host mode and Platform:Dispatcher settings"
```

---

### Task 8: `Dispatcher.cmd` launcher

**Files:**
- Modify: `scripts/templates/Launcher.cmd.template`, `scripts/lib/LauncherGeneration.ps1`, `scripts/Generate-Launchers.ps1` (help text), `scripts/Deploy-Release.ps1` (self-test assertion only)

- [ ] **Step 1: Template branch**

In `scripts/templates/Launcher.cmd.template` replace:
```bat
rem Watchdog.cmd is this SAME file under a different name: it hardcodes
rem "--watchdog" where every other loader passes its own filename through.
if /I "%LOADER_NAME%"=="Watchdog" (
    set "LOADER_ARG=--watchdog"
) else (
    set "LOADER_ARG=%LOADER_NAME%"
)
```
with:
```bat
rem Watchdog.cmd and Dispatcher.cmd are this SAME file under other names: they
rem hardcode "--watchdog" / "--dispatch" where every other loader passes its
rem own filename through. A loader started by the dispatcher also inherits
rem DLP_SCHEDULED_AT from it; nothing here needs to pass that on.
if /I "%LOADER_NAME%"=="Watchdog" (
    set "LOADER_ARG=--watchdog"
) else if /I "%LOADER_NAME%"=="Dispatcher" (
    set "LOADER_ARG=--dispatch"
) else (
    set "LOADER_ARG=%LOADER_NAME%"
)
```
And in the header comment change `to EVERY "<Loader>.cmd" AND to` / `"Watchdog.cmd"` wording so it names `Watchdog.cmd` and `Dispatcher.cmd`, and `one template still produces all 23 destination files` to `one template produces every launcher`.

- [ ] **Step 2: Always generate it**

In `scripts/lib/LauncherGeneration.ps1`, change:
```powershell
    if ($Names -notcontains 'Watchdog') { $Names = @($Names) + @('Watchdog') }
```
to:
```powershell
    foreach ($always in @('Watchdog', 'Dispatcher')) {
        if ($Names -notcontains $always) { $Names = @($Names) + @($always) }
    }
```
and update the comment above it (`"Watchdog" is always force-included` → `"Watchdog" and "Dispatcher" are always force-included`). In `scripts/Generate-Launchers.ps1` update the help text the same way (two places mention Watchdog being always included).

In `scripts/Deploy-Release.ps1`'s self-test case `launcher: generated launcher runs from the right release folder and logs correctly`, after the `Watchdog.cmd was not generated alongside it` check, add:
```powershell
            if (-not (Test-Path -LiteralPath (Join-Path $root 'Dispatcher.cmd'))) { throw 'Dispatcher.cmd was not generated alongside it' }
```

- [ ] **Step 3: Verify locally against a temp folder (never a real platform root)**

```powershell
$t = Join-Path $env:TEMP ("dlp-gen-" + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $t | Out-Null
. .\scripts\lib\LauncherGeneration.ps1
$r = Invoke-GenerateLaunchers -PlatformRoot $t -TemplatePath .\scripts\templates\Launcher.cmd.template -Names @('OilX')
$r | Format-Table Name, Written
(Get-FileHash "$t\Dispatcher.cmd").Hash -eq (Get-FileHash .\scripts\templates\Launcher.cmd.template).Hash
Select-String -Path "$t\Dispatcher.cmd" -Pattern 'LOADER_ARG=--dispatch'
```
Expected: three rows (OilX, Watchdog, Dispatcher) all `Written True`; `True`; one match. Then delete `$t`.
Do **not** run `Deploy-Release.ps1` (not even `-SelfTest`); the owner runs `.\scripts\Release.ps1 -SelfTest` later.

- [ ] **Step 4: Commit**

```bash
git add scripts/templates/Launcher.cmd.template scripts/lib/LauncherGeneration.ps1 scripts/Generate-Launchers.ps1 scripts/Deploy-Release.ps1
git commit -m "Generate Dispatcher.cmd (passes --dispatch) alongside Watchdog.cmd"
```

---

### Task 9: Acceptance test 1 — a started loader outlives the dispatcher task (owner-confirmed, local only)

This creates and deletes a scheduled task **on the developer's own workstation**, never on `ARMH-OPSDB01`. Ask the owner before running it.

- [ ] **Step 1: Build a test child and a harness**

```powershell
$dir = Join-Path $env:TEMP 'dlp-child-test'; New-Item -ItemType Directory -Force $dir | Out-Null
Set-Content "$dir\Child.cmd" "@echo off`r`nping -n 300 127.0.0.1 >nul`r`n"
```
`LoaderProcessLauncher` targets .NET 8, which Windows PowerShell 5.1 cannot load, so drive it from a throwaway console app (outside the repo):
```powershell
dotnet new console -o "$dir\harness" --force
dotnet add "$dir\harness" reference src/DataLoader.Core/DataLoader.Core.csproj
Set-Content "$dir\harness\Program.cs" @'
using DataLoader.Core.Dispatcher;
using Microsoft.Extensions.Options;
var root = args[0];
var p = new LoaderProcessLauncher(Options.Create(new DispatcherSettings { PlatformRoot = root })).Launch("Child", null);
File.WriteAllText(Path.Combine(root, "pid.txt"), $"{p.ProcessId} {p.BrokeAwayFromJob}");
if (args.Length > 1) Thread.Sleep(TimeSpan.FromMinutes(10));   // "hang" so the time limit ends the task
'@
dotnet build "$dir\harness" -c Release
```

- [ ] **Step 2: Case A — the dispatcher task exits normally**

```powershell
$exe = (Get-ChildItem "$dir\harness\bin\Release" -Recurse -Filter harness.exe | Select-Object -First 1).FullName
$a = New-ScheduledTaskAction -Execute $exe -Argument "`"$dir`""
$s = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskPath '\DLP-Test\' -TaskName 'ChildSurvives' -Action $a -Settings $s -Force | Out-Null
Start-ScheduledTask -TaskPath '\DLP-Test\' -TaskName 'ChildSurvives'; Start-Sleep 20
$pid0 = [int](Get-Content "$dir\pid.txt").Split(' ')[0]; Get-Content "$dir\pid.txt"
Get-Process -Id $pid0 -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, StartTime
```
Expected: the task is finished, and the `cmd` process `$pid0` is still running.

- [ ] **Step 3: Case B — the dispatcher task is ended by its time limit**

```powershell
$a = New-ScheduledTaskAction -Execute $exe -Argument "`"$dir`" hang"
Set-ScheduledTask -TaskPath '\DLP-Test\' -TaskName 'ChildSurvives' -Action $a | Out-Null
Start-ScheduledTask -TaskPath '\DLP-Test\' -TaskName 'ChildSurvives'; Start-Sleep 90
(Get-ScheduledTaskInfo -TaskPath '\DLP-Test\' -TaskName 'ChildSurvives').LastTaskResult
$pid1 = [int](Get-Content "$dir\pid.txt").Split(' ')[0]
Get-Process -Id $pid1 -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, StartTime
```
Expected: `LastTaskResult` shows the task was terminated (e.g. `0x41306`), and `cmd` `$pid1` is still running.

- [ ] **Step 4: Clean up and record**

```powershell
Stop-Process -Id $pid0, $pid1 -ErrorAction SilentlyContinue
Get-Process ping -ErrorAction SilentlyContinue | Stop-Process
Unregister-ScheduledTask -TaskPath '\DLP-Test\' -TaskName 'ChildSurvives' -Confirm:$false
Remove-Item -Recurse -Force $dir
```
Record both results, and whether `BrokeAwayFromJob` was True, in `docs/superpowers/plans/2026-11-27-loader-dispatcher-00-index.md` under a new heading `## Acceptance test 1 result`. Note there that this ran as the interactive user; production runs as `ARM\sqltask_svc` with a stored password, so Plan 5 adds a one-loader canary on production before the full cutover. If a child died in either case, STOP and report: the launcher needs a different start method (spec B §4.3: CIM `Win32_Process.Create`).

- [ ] **Step 5: Commit**

```bash
git add docs/superpowers/plans/2026-11-27-loader-dispatcher-00-index.md
git commit -m "Record acceptance test 1 (child outlives the dispatcher task)"
```

---

### Task 10: Full verification

- [ ] **Step 1: Solution-wide tests** (Core and Host changed)

Run: `dotnet test DataLoaderPlatform.sln -c Release`
Expected: 0 failed.

- [ ] **Step 2: Build**

Run: `dotnet build DataLoaderPlatform.sln -c Release`
Expected: `0 Error(s)`; no new warnings in the files this plan created.

- [ ] **Step 3: Local smoke of the CLI shape (no database)**

```powershell
$env:DATALOADER_Platform__Dispatcher__Enabled = 'false'
dotnet run --project src/DataLoader.Host -c Release -- --dispatch; "exit $LASTEXITCODE"
Remove-Item Env:DATALOADER_Platform__Dispatcher__Enabled
dotnet run --project src/DataLoader.Host -c Release -- --dispatch Platts; "exit $LASTEXITCODE"
```
Expected: first prints `Dispatcher disabled …` and `exit 0`; second prints the `--dispatch … takes no other arguments` error and `exit 1`. (The env-var prefix `DATALOADER_` comes from `Program.BuildConfiguration`.)
