# Loader Dispatcher, Plan 4: Scheduled time Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A loader started by the dispatcher for a slot does that slot's work even when it starts late: the host reads `DLP_SCHEDULED_AT`, and every decision that depends on the run's clock hour or date (ICE's full version check, IHSPointLogic's `RunHoursCST`, and the `RunHour`/`RunDate` hot keys) uses the scheduled time instead of the start time.

**Architecture:** One pure parser (`ScheduledTime`) validates the variable. `PlatformHost` reads it once per run and puts it on `LoaderRunContext.ScheduledAt`; `LoaderRunContext.ScheduleClockUtc` is "scheduled time, else start time". The loaders switch exactly the calls listed below from `StartedAtUtc` to `ScheduleClockUtc`. Everything else (date windows, "today", validators, data stamps) keeps the real start time.

**Tech Stack:** .NET 8, C#, xUnit. No SQL, no config.

**Spec:** `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md` A.5.

**Implementation note (2026-11-27):** review fixes changed details after this plan was written, so the repo code is authoritative where the two differ. In particular: `ScheduledTime.Resolve` also takes `DLP_REQUEST_ID`, which the launcher sets with every slot, and it ignores a slot without it; the window is 26 hours, not 7 days; `ILoaderProcessLauncher.Launch` takes the request id; and the host logs `Run {RunId} for request {RequestId}, slot … Central, started {Late} min after the slot`.

---

## Rules for every task

- Branch `feature/loader-dispatcher`. Never write to `ARMH-OPSDB01` or any database.
- 🔒 Never name a shell helper after an alias (`R`, `Rd`, `ls`, `cat`, …). Edit with the Edit/Write tools, never `sed -i`.
- Write each test first and watch it fail, then implement.
- Commit after each task with the message shown, ending with a blank line and the `Co-Authored-By` line the controller gives you.
- Tests: the loader's own test project per task; Task 6 runs the whole solution (Core changed).

## Decisions

| Topic | Decision |
|---|---|
| Format | `DLP_SCHEDULED_AT` is what `LoaderProcessLauncher` writes: Central, `yyyy-MM-ddTHH:mm:sszzz` (e.g. `2026-11-27T21:30:00-06:00`). Parsed exactly, InvariantCulture. |
| Not set | Task Scheduler runs, manual runs and OnDemand requests (the launcher removes the variable when there is no slot). `ScheduledAt` is null and every loader behaves exactly as today. |
| Ignored with a Warning | Unparseable; more than 5 minutes after the run start (a slot in the future is a bug); more than 26 hours before the run start (`CatchUpMinutes` is at most 1440, plus slack; a leaked variable stops mattering within a day); `DLP_SCHEDULED_AT` without `DLP_REQUEST_ID` (the launcher sets both; without the id it was not set by the dispatcher, e.g. a leftover machine/user variable); a run of more than one loader (the dispatcher always starts one; a slot time for several loaders means someone set the variable by hand). The run proceeds on the start time. |
| What uses it | ICE `FullVersionCheckHoursCentral` (and `VersionCheckDays`, which follows it); IHSPointLogic `RunHoursCST` gate; every `RunHour` hot key; every `RunDate` hot key. |
| `RunDate` too | A.5 names `RunHour`; `RunDate` has the same flaw (a 23:30 slot started at 00:10 would key today, and the real 23:30 slot later today would find its hot units already done), so it is included. |
| What does NOT use it | Date windows (`DaysBack`), "today", settled/hot boundaries, validators, data stamps (IIR `RunDate`, IHS run dates written to rows), EIA `asOfUtc`. Those describe what data exists now, and now is the real start time. |
| Logging | One Information line per run when a scheduled time is used: `Run {RunId} is for the slot {Slot} Central (DLP_SCHEDULED_AT), started {Late} min after the slot` (`{Late}` is signed whole minutes). |
| Scope extended (owner decision 2026-11-27) | The run-clock hot-key tokens of AGSI, NGI, OilX, CWG, EvolutionMarkets, MISO, PJM, StormVista and NUCORE (NUCORE used `DateTime.UtcNow`) also follow the slot. Where the same date fed the window or data stamps (AGSI, NGI, CWG, EvolutionMarkets, PJM, StormVista) only the token moved. Not changed: IIR and Vulcan (the run date is part of the data identity), Platts (its run token is the RunId), PJM's snapshot `pub=` key (the publication slot; start-based by design), IHSPointLogic archetype-B key date segment (the snapshot's data date; the slot is in `run=`), Argus `force=` (manual reprocess marker). |

## File structure

| File | Change |
|---|---|
| `src/DataLoader.Core/Abstractions/ScheduledTime.cs` (create) | Variable name, parser + validation (pure) |
| `src/DataLoader.Core/Abstractions/LoaderRunContext.cs` | `ScheduledAt`, `ScheduleClockUtc` |
| `src/DataLoader.Core/Dispatcher/LoaderProcessLauncher.cs` | `ScheduledAtVariable` → `ScheduledTime.VariableName` |
| `src/DataLoader.Core/Hosting/PlatformHost.cs` | Read, validate, log, set on both contexts |
| `src/DataLoader.ICE/IceModule.cs`, `IceWorkUnit.cs` | Full check + hot key |
| `src/DataLoader.IHSPointLogic/IHSPointLogicModule.cs`, `PlWorkUnit.cs` | Gate + hot key |
| CME, Criterion, EIA, EnergyAspects, EOX, Genscape, Marex, ModernCommodities, NGX, AGSI, NGI, OilX, CWG, EvolutionMarkets, MISO, PJM, StormVista, NUCORE | Hot key token line(s) only |
| Docs | `CLAUDE.md` (dispatcher note), plan index |

---

### Task 1: `ScheduledTime` and the run context

**Files:**
- Create: `src/DataLoader.Core/Abstractions/ScheduledTime.cs`
- Modify: `src/DataLoader.Core/Abstractions/LoaderRunContext.cs`
- Modify: `src/DataLoader.Core/Dispatcher/LoaderProcessLauncher.cs`
- Test: `tests/DataLoader.Core.Tests/ScheduledTimeTests.cs`

- [ ] **Step 1: Failing tests**

```csharp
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
```

- [ ] **Step 2: Run, see it fail** — `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter ScheduledTimeTests` → build FAIL.

- [ ] **Step 3: Implement**

`ScheduledTime.cs`:

```csharp
using System.Globalization;

namespace DataLoader.Core.Abstractions;

/// <summary>
/// <c>DLP_SCHEDULED_AT</c>: the cron slot a dispatcher-started loader is running for (spec A.5). Set by
/// <c>LoaderProcessLauncher</c> as Central ISO 8601 with offset; absent for Task Scheduler, manual and
/// OnDemand runs. A value that cannot be right is ignored with a warning — the run then behaves as today.
/// </summary>
public static class ScheduledTime
{
    public const string VariableName = "DLP_SCHEDULED_AT";

    /// <summary>The exact format the launcher writes.</summary>
    public const string Format = "yyyy-MM-ddTHH:mm:sszzz";

    /// <summary>A slot this far after the run start is a bug (clock skew is seconds, not minutes).</summary>
    public static readonly TimeSpan MaxAheadOfStart = TimeSpan.FromMinutes(5);

    /// <summary>No catch-up reaches back this far (the planner enumerates at most 7 days).</summary>
    public static readonly TimeSpan MaxBehindStart = TimeSpan.FromDays(7);

    /// <summary>
    /// The scheduled slot, or null when <paramref name="raw"/> is absent or unusable (then
    /// <paramref name="warning"/> says why; null when simply absent).
    /// </summary>
    public static DateTimeOffset? Resolve(string? raw, DateTime startedAtUtc, int loaderCount, out string? warning)
    {
        warning = null;
        if (string.IsNullOrWhiteSpace(raw)) return null;

        if (!DateTimeOffset.TryParseExact(raw.Trim(), Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            warning = $"{VariableName}='{raw}' is not a valid {Format} time; ignored";
            return null;
        }

        if (loaderCount != 1)
        {
            warning = $"{VariableName} is set but this run has {loaderCount} loaders (the dispatcher starts one); ignored";
            return null;
        }

        var start = new DateTimeOffset(DateTime.SpecifyKind(startedAtUtc, DateTimeKind.Utc));
        if (at - start > MaxAheadOfStart)
        {
            warning = $"{VariableName}={raw} is after the run start ({start:yyyy-MM-dd HH:mm:ss} UTC); ignored";
            return null;
        }
        if (start - at > MaxBehindStart)
        {
            warning = $"{VariableName}={raw} is more than 7 days before the run start; ignored";
            return null;
        }

        return at;
    }
}
```

`LoaderRunContext.cs`, after `StartedAtUtc`:

```csharp
    /// <summary>
    /// The cron slot this run is for (<c>DLP_SCHEDULED_AT</c>), Central with offset; null when the run was
    /// not started by the dispatcher for a slot (Task Scheduler, manual, OnDemand). See <see cref="ScheduledTime"/>.
    /// </summary>
    public DateTimeOffset? ScheduledAt { get; init; }

    /// <summary>
    /// The clock a run's SLOT-dependent decisions use: <see cref="ScheduledAt"/> in UTC, else
    /// <see cref="StartedAtUtc"/>. Use it ONLY for "which slot is this" decisions (ICE full version check,
    /// IHS RunHoursCST, RunHour/RunDate hot keys); date windows, "today" and data stamps keep
    /// <see cref="StartedAtUtc"/>, because they describe what data exists now.
    /// </summary>
    public DateTime ScheduleClockUtc => ScheduledAt?.UtcDateTime ?? StartedAtUtc;
```

`LoaderProcessLauncher.cs`: replace the constant's value with the shared one and keep the name for its callers:

```csharp
    /// <summary>Central ISO 8601 with offset (<see cref="ScheduledTime.Format"/>); read by the host.</summary>
    public const string ScheduledAtVariable = ScheduledTime.VariableName;
```

and change the format string where the variable is written to `ScheduledTime.Format`. Add `using DataLoader.Core.Abstractions;` if needed.

- [ ] **Step 4: Run** the filter above plus `--filter LoaderProcessLauncherTests` → PASS.

- [ ] **Step 5: Commit** — `git commit -m "Core: ScheduledTime (DLP_SCHEDULED_AT) and LoaderRunContext.ScheduleClockUtc"`

---

### Task 2: Host reads the variable

**Files:**
- Modify: `src/DataLoader.Core/Hosting/PlatformHost.cs`
- Test: `tests/DataLoader.Core.Tests/PlatformHostScheduledTimeTests.cs`

- [ ] **Step 1: Failing tests.** Read `tests/DataLoader.Core.Tests/PlatformHostTests.cs` first and reuse its fakes/helpers for building a `PlatformHost` with recording modules (a module whose `RunAsync` stores the `LoaderRunContext` it was given; add one there if none exists). Set the seam in an object initializer: `new PlatformHost(...) { ReadEnvironment = name => name == ScheduledTime.VariableName ? raw : null }`.

Because `StartedAtUtc` is `DateTime.UtcNow` inside `RunAsync`, build the value at test time:

```csharp
        var slot = DateTimeOffset.UtcNow.AddMinutes(-35).ToOffset(TimeSpan.FromHours(-6));
        var raw = slot.ToString(ScheduledTime.Format, System.Globalization.CultureInfo.InvariantCulture);
```

Tests (one `[Fact]` each):
1. Variable set to a valid slot 35 min ago → the module's context has `ScheduledAt` equal to it (to the second) and `ScheduleClockUtc` equal to its UTC.
2. Variable absent → `ScheduledAt` null, `ScheduleClockUtc == StartedAtUtc`.
3. Variable garbage → `ScheduledAt` null, and the captured logger has one Warning containing `DLP_SCHEDULED_AT`.
4. Two modules enabled, variable valid → both contexts have `ScheduledAt` null, one Warning containing `2 loaders`.

Reuse `PlatformHostTests.cs`'s fakes; do not invent new ones if suitable ones exist there.

- [ ] **Step 2: Run, see it fail.**

- [ ] **Step 3: Implement** in `PlatformHost`:

```csharp
    /// <summary>Test seam: reads an environment variable. Production reads the process environment.</summary>
    internal Func<string, string?> ReadEnvironment { get; init; } = Environment.GetEnvironmentVariable;
```

In `RunAsync`, after `enabled` is known and before `BuildContext`:

```csharp
        var scheduledAt = ScheduledTime.Resolve(
            ReadEnvironment(ScheduledTime.VariableName), startedAt, enabled.Count, out var scheduledWarning);
        if (scheduledWarning is not null)
            _logger.LogWarning("{Warning}", scheduledWarning);
        else if (scheduledAt is { } slot)
            _logger.LogInformation(
                "Run {RunId} is for the slot {Slot:yyyy-MM-dd HH:mm} Central ({Variable}), started {Late:0} min late",
                runId, slot, ScheduledTime.VariableName,
                Math.Max(0, (startedAt - slot.UtcDateTime).TotalMinutes));
```

Pass `scheduledAt` into `BuildContext` (new parameter, set `ScheduledAt = scheduledAt`) and into the per-loader context in `RunModuleAsync` (`ScheduledAt = runContext.ScheduledAt`). Find every other `new LoaderRunContext` in `src/` (`grep -rn "new LoaderRunContext" src`) and decide per site: copy `ScheduledAt` when it derives from the run context (e.g. `MisoModule` passes `StartedAtUtc` through — pass `ScheduledAt` through the same way); report each site you touched or left.

- [ ] **Step 4: Run** `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "PlatformHost"` → PASS.

- [ ] **Step 5: Commit** — `git commit -m "Host: read DLP_SCHEDULED_AT into the run context"`

---

### Task 3: ICE

**Files:** `src/DataLoader.ICE/IceModule.cs` (lines ~188-189), `src/DataLoader.ICE/IceWorkUnit.cs` (~115, ~235-237); tests in `tests/DataLoader.ICE.Tests/`.

- [ ] **Step 1: Failing tests.** Find the existing tests of `IsFullVersionCheck` / `VersionCheckDays` and of the hot-key token (`grep -rn "IsFullVersionCheck\|RunHour" tests/DataLoader.ICE.Tests`). Add, using the same helpers:
  1. A run that STARTS at 22:05 Central with `ScheduledAt` 21:30 Central and `FullVersionCheckHoursCentral = [21]` → the work-unit provider uses the full window (`VersionCheckDays == DaysBack`). Without `ScheduledAt`, the same start → the short window. Drive this through the provider/module the way the existing tests do, so the test proves the CALL SITE passes `ScheduleClockUtc` (a test of the static helper alone proves nothing).
  2. `HotKeyStrategy = RunHour`, start 04:05Z, `ScheduledAt` 03:30Z → token `yyyyMMdd03`; `RunDate` across midnight UTC → the scheduled date.

- [ ] **Step 2: See them fail.**

- [ ] **Step 3: Implement** — replace `context.StartedAtUtc` with `context.ScheduleClockUtc` in exactly these calls: `IsFullVersionCheck(settings, …)` and `VersionCheckDays(settings, …)` in `IceModule.cs`; `VersionCheckDays(_settings, …)` in `IceWorkUnit.cs`; the `RunHour` and default (`RunDate`) arms of the hot-key switch. Leave `IceTime.Today(context.StartedAtUtc)` and the validator alone. Update the comment above `IsFullVersionCheck` ("a run starting at" → "a run for the slot at").

- [ ] **Step 4: Run** `dotnet test tests/DataLoader.ICE.Tests/DataLoader.ICE.Tests.csproj -c Release` → PASS.

- [ ] **Step 5: Commit** — `git commit -m "ICE: full version check and clock hot keys follow the scheduled slot"`

---

### Task 4: IHSPointLogic

**Files:** `src/DataLoader.IHSPointLogic/IHSPointLogicModule.cs` (~262-266), `src/DataLoader.IHSPointLogic/PlWorkUnit.cs` (~71-73); tests in `tests/DataLoader.IHSPointLogic.Tests/`.

- [ ] **Step 1: Failing tests** (reuse the module/schedule test helpers there):
  1. An endpoint with `RunHoursCST = 21`, a run that starts 22:05 Central with `ScheduledAt` 21:00 Central → the endpoint RUNS; the same start without `ScheduledAt` → skipped.
  2. Hot key `RunHour`: start 04:05Z, `ScheduledAt` 03:00Z → `…03`; `RunDate` → scheduled UTC date.

- [ ] **Step 2: See them fail.**

- [ ] **Step 3: Implement** — `schedule.ShouldRunAsync(pipeline.EndpointId, context.ScheduleClockUtc, …)`; the skip log line prints the slot hour: `"IHSPointLogic endpoint {Endpoint} skipped — not scheduled for {Hour:00}Z (schedule is US Central)"` with `context.ScheduleClockUtc.Hour`; both hot-key arms in `PlWorkUnit.cs` use `context.ScheduleClockUtc`. Leave every `runDate` that is written to rows or bounds a window (`PlWorkUnit.cs` ~101, ~216, ~300; the validator) on `StartedAtUtc`.

- [ ] **Step 4: Run** `dotnet test tests/DataLoader.IHSPointLogic.Tests/DataLoader.IHSPointLogic.Tests.csproj -c Release` → PASS.

- [ ] **Step 5: Commit** — `git commit -m "IHSPointLogic: RunHoursCST gate and clock hot keys follow the scheduled slot"`

---

### Task 5: Clock hot keys in the other loaders

**Files (hot-key lines only):**

| Loader | Where | Change |
|---|---|---|
| CME | `CmeWorkUnit.cs` ~392-394 | `RunHour` and default arms |
| Criterion | `WorkUnits.cs` ~212-214 | `RunHour` and default arms |
| EIA | `EiaWorkUnits.cs` ~700 | `BuildHotToken(_settings.HotKeyStrategy, context.ScheduleClockUtc, context.RunId)` (leave `asOfUtc` ~183) |
| EnergyAspects | `EnergyAspectsWorkUnitProvider.cs` ~143-145 | `RunDate` and `RunHour` arms (leave the date window ~60-70) |
| EOX | `EoxWorkUnit.cs` ~216-218 | `RunHour` and default arms |
| Genscape | `GenscapeWorkUnits.cs` ~197-199 | `RunHour` and default arms |
| Marex | `MarexWorkUnits.cs` ~72-74 | `RunDate` and default arms (`context.ScheduleClockUtc.ToUniversalTime()`) |
| ModernCommodities | `ModComTime.cs` ~123-125 | `RunDate` and default arms |
| NGX | `NgxWorkUnits.cs` ~146-148 | `RunHour` and default arms (`NgxTime.Today(context.ScheduleClockUtc)`) |

- [ ] **Step 1: Failing tests.** For EACH loader above, find its existing hot-key test (`grep -rn "RunHour\|HotKey\|ResumeKey" tests/DataLoader.<Loader>.Tests`) and add one case in the same style: start `2026-11-28T04:05Z`, `ScheduledAt` `2026-11-27T21:30-06:00` (= `03:30Z`) → the `RunHour` token ends in `…2026112803`, and the `RunDate` token is `20261128`'s scheduled counterpart (for a start of `2026-11-28T00:10Z` with `ScheduledAt` `2026-11-27T23:30Z`, expect `20261127`). Where a loader has no hot-key test, add one through the smallest public/internal surface that builds the key; report it.

- [ ] **Step 2: See them fail.**

- [ ] **Step 3: Implement** the table's replacements (`context.StartedAtUtc` → `context.ScheduleClockUtc` on those lines only).

- [ ] **Step 4: Check nothing else builds a run-clock key.** Run `grep -rn "StartedAtUtc" src --include=*.cs | grep -v "src/DataLoader.Core/"` and, for every remaining hit, classify it as window / today / validator / data stamp / key. If any is a resume or hot KEY token not listed here (look at AGSI `WorkUnits.cs` ~64, Vulcan `VulcanWorkUnitProvider.cs` ~38, NGI, OilX, Platts, StormVista), do NOT change it: list it in your report with one line on what it is, for the controller to decide.

- [ ] **Step 5: Run** each changed loader's test project → PASS.

- [ ] **Step 6: Commit** — `git commit -m "Loaders: RunHour/RunDate hot keys follow the scheduled slot"`

---

### Task 6: Docs and full verification

- [ ] **Step 1:** `CLAUDE.md`, in the dispatcher/deploy area (near "Deploying to production" or the dispatcher note added by Plan 5 if it exists; else at the end of "Failure notifications and the watchdog"), add ≤ 6 lines: a dispatcher-started run gets `DLP_SCHEDULED_AT`; `LoaderRunContext.ScheduleClockUtc` is the slot time (else the start time) and is used ONLY for slot decisions (ICE full check, IHS `RunHoursCST`, `RunHour`/`RunDate` hot keys); windows, "today" and data stamps stay on `StartedAtUtc`; a bad value is ignored with a Warning.
- [ ] **Step 2:** Plan index: Plan 4 → `Done 2026-11-27 (reviewed)`.
- [ ] **Step 3:** `dotnet build DataLoaderPlatform.sln -c Release`, `dotnet test DataLoaderPlatform.sln -c Release`, `.\scripts\Test-SqlParses.ps1` → 0 errors, every test project passes, `137 file(s) checked, 0 failed`.
- [ ] **Step 4: Commit** — `git commit -m "Docs: scheduled time (DLP_SCHEDULED_AT) for dispatcher-started runs"`

---

## Spec coverage

| A.5 | Where |
|---|---|
| Dispatcher sets the variable (Plan 2) | unchanged; format shared via `ScheduledTime.Format` (Task 1) |
| Host exposes it, falling back to now | Tasks 1-2 |
| ICE `FullVersionCheckHoursCentral` | Task 3 |
| IHSPointLogic `RunHoursCST` | Task 4 |
| `RunHour` hot keys | Tasks 3-5 |
| Beyond A.5: `RunDate` hot keys | Tasks 3-5 (same flaw, see Decisions) |
