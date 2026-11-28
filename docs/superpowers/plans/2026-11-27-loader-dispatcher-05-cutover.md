# Loader Dispatcher, Plan 5: Cutover Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Everything the owner needs to move the 23 loaders from their `\DLP\` Task Scheduler triggers to the dispatcher, safely and reversibly: a run deadline for every loader, the `\DLP\Dispatcher` task definition, `Switch-LoadersToDispatcher.ps1` (flip-then-disable, rollback, per-loader), a daily check query, and the runbook.

**Architecture:** No new runtime code. Config (`Platform:RunDeadlineMinutes`), one task XML, one owner-run PowerShell script with a `-SelfTest` that runs its real functions against fakes, one read-only SQL check, and docs. Every PROD write is run by the owner, never by an agent.

**Tech Stack:** Windows PowerShell 5.1, `schtasks.exe`, `System.Data.SqlClient`, .NET 8 xUnit (for config/XML pins), ScriptDom parse-check.

**Spec:** `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md` — A.3 (flip-then-disable), A.8 (restart on failure), B §6 (cutover), B §7 (server setup), B §8 test 17.

---

## Rules for every task

- Branch `feature/loader-dispatcher`. 🔒 Never write to `ARMH-OPSDB01`: no SQL other than SELECT, no `schtasks /change` / `/create` / `/delete`, no `Register-ScheduledTask`, nothing under `\\armh-opsdb01\` or `C:\ETL_Tools\DataLoaderPlatform\`. Reading (SELECT, `schtasks /query`) is allowed. The script's `-DryRun` only reads, so it may be run against PROD; `-Apply` / `-Rollback` never.
- 🔒 Never name a PowerShell helper after an alias (`R`, `Rd`, `ls`, `cat`, `gc`, `sc`, `select`, `where`, `sort`, …). Prefix every helper with a verb-noun name (`Get-SwitchPlan`, not `Plan`).
- Edit with Edit/Write, never `sed -i`. Every `.sql` starts with `USE DataLoaderPlatform;` then `GO`.
- Commit after each task, message ending with a blank line and the `Co-Authored-By` line the controller gives you.

## Facts read from PROD (2026-11-27, read-only)

- All 23 `\DLP\` loader tasks have exactly ONE action, `cmd.exe /C "%DataLoaderPlatform%\<Loader>.cmd"`, except `\DLP\Storm Vista`, whose action also redirects to `%DataLoaderPlatform%\task_output.log`. The dispatcher will not write that file; `StormVista.cmd` already logs to `Log\StormVista.log`, so this is harmless and the loader is NOT held back. ICE's former extra actions are in `core.AdditionalProcesses` (owner, 2026-11-27); IHS's merge already was.
- Task time limits today: default 72 h for most; ICE `P7D`, IHSPointLogic `P1D`, NGX `PT1H` with `StopExisting`. All `IgnoreNew` except NGX.
- `\DLP\Watchdog`: principal = the `ARM\sqltask_svc` SID, `LogonType Password`, `RunLevel HighestAvailable`, `IgnoreNew`, `P1D`, hourly `TimeTrigger`.
- Task names that are not `\DLP\<Loader>`: `\DLP\Energy Aspects`, `\DLP\Evolution Markets`, `\DLP\IHS PointLogic`, `\DLP\Modern Commodities`, `\DLP\Storm Vista` (seeded correctly in `011`).
- A release does NOT regenerate launchers: `Dispatcher.cmd` must be created on the server with `scripts\Generate-Launchers.ps1` (owner).
- 90-day successful run durations (start → end of AdditionalProcesses), used for the deadlines below.

## Decisions

| Topic | Decision |
|---|---|
| Deadline rule | `max(30, ceil-to-15(2 × slowest successful run in 90 days))`; IHSPointLogic keeps its deliberate 50 (2026-11-21). The kill follows at deadline + `KillGraceMinutes` (15). |
| Deadline vs slot gap | B §6 says stay under the shortest gap between slots. Not followed: with the dispatcher a still-running loader makes its next slot Skipped "already running" (the user's NGX decision), and Criterion (hourly, 74 min max) and ICE (30-min slots, 56 min max) already exceed their gaps today. The deadline only has to catch hung runs. |
| Deadlines apply to every run | `Platform:RunDeadlineMinutes` is enforced by the host for Task Scheduler and manual runs too, from the release that ships it. A long manual backfill (EIA, OilX, NUCORE) is lifted with `set DATALOADER_Platform__RunDeadlineMinutes__<Loader>=0` in that console (the host reads `DATALOADER_`-prefixed environment variables; ≤ 0 = no deadline). |
| Flip order | `-Apply`: flip `ScheduleSourceId` 1 → 2 FIRST, then disable the task (A.3). `-Rollback`: enable the task FIRST, then flip 2 → 1. Both orders prefer a possible double start (the loader lock makes the second exit 0) to a missed slot. |
| Held back | A loader whose task is missing, has more than one action, or whose action does not run `<Loader>.cmd` is held back (stays on source 1) and listed. |
| Apply preflight | Refuse `-Apply` unless `\DLP\Dispatcher` exists and is enabled AND `core.DispatcherPass` has a pass completed in the last 15 minutes. `-Force` overrides (printed loudly). |
| Confirmation | `-Apply` / `-Rollback` print the plan and require typing `APPLY` / `ROLLBACK`, unless `-Force`. |
| Failure | Stop at the first failed step, print every step done so far and the failed one, exit 1. A loader flipped but not disabled is safe (lock) and is named. |
| Idempotent | Re-running `-Apply` skips loaders already on source 2 with their task disabled; a loader on source 2 whose task is still enabled only gets the disable. Same for `-Rollback`. |
| Never `LoaderId` in SET | The audit trigger refuses it (51013). The script's UPDATEs set only `ScheduleSourceId`, keyed `WHERE LoaderId = @LoaderId AND ScheduleSourceId = @From`. |
| Canary | One low-risk loader first on PROD as `ARM\sqltask_svc`: **OPIS** (weekdays 17:05 and 19:35, 30-second runs). `-Apply -Loader OPIS`, watch two slots, then the full `-Apply`. |
| Task creation | `Register-ScheduledTask -Xml` from `scripts\templates\Dispatcher.task.xml` with the owner's credential prompt (no XML encoding pitfalls, no stored secret). |
| Folded/skipped slots | Runbook states that a folded or "already running" slot does not run hour-gated work (IHS endpoints of earlier hours, an ICE full check folded into a later slot) — same as Task Scheduler today. |

### Run deadlines (minutes)

| Loader | Slowest OK (90 d) | Deadline | | Loader | Slowest OK (90 d) | Deadline |
|---|---|---|---|---|---|---|
| AGSI | 17.5 | 45 | | IIR | 7.8 | 30 |
| Argus | 3.1 | 30 | | Marex | 1.4 | 30 |
| CME | 3.5 | 30 | | ModernCommodities | 1.2 | 30 |
| Criterion | 74.2 | 150 | | NGI | 1.6 | 30 |
| CWG | 5.9 | 30 | | NGX | 4.3 | 30 |
| EIA | 67.5 | 135 | | NUCORE | 85.9 | 180 |
| EnergyAspects | 96.3 | 195 | | OilX | 235.4 | 480 |
| EOX | 7.1 | 30 | | OPIS | 0.5 | 30 |
| EvolutionMarkets | 2.6 | 30 | | Platts | 24.3 | 60 |
| Genscape | 1.4 | 30 | | StormVista | 20.4 | 45 |
| ICE | 55.9 | 120 | | Vulcan | 0.5 | 30 |
| IHSPointLogic | 36.2 | 50 (kept) | | | | |

## File structure

| File | Responsibility |
|---|---|
| `src/DataLoader.Host/appsettings.json` | `Platform:RunDeadlineMinutes` for all 23 |
| `tests/DataLoader.Host.Tests/RunDeadlineConfigTests.cs` (create) | Pins the table and its rules |
| `scripts/templates/Dispatcher.task.xml` (create) | `\DLP\Dispatcher` definition |
| `tests/DataLoader.Host.Tests/DispatcherTaskXmlTests.cs` (create) | Pins the XML and the pass-time budget |
| `scripts/Switch-LoadersToDispatcher.ps1` (create) | Owner script: `-DryRun` / `-Apply` / `-Rollback` / `-Loader` / `-SelfTest` |
| `sql/Core/checks/dispatcher_slots_last_24h.sql` (create) | Read-only daily check |
| `docs/runbooks/loader-dispatcher.md` (create) | Operator runbook |
| `docs/design/dbaagent-dispatcher-interface.md` (create) | What the DbaAgent repo must change |
| `CLAUDE.md`, `docs/runbooks/deployment.md`, plan index | Pointers and the new world |

---

### Task 1: Run deadlines for all 23 loaders

**Files:** `src/DataLoader.Host/appsettings.json`; create `tests/DataLoader.Host.Tests/RunDeadlineConfigTests.cs`.

- [ ] **Step 1: Failing test**

```csharp
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DataLoader.Host.Tests;

/// <summary>Pins Platform:RunDeadlineMinutes for every scheduled loader (Plan 5 table).</summary>
public class RunDeadlineConfigTests
{
    private static readonly Dictionary<string, double> Expected = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AGSI"] = 45, ["Argus"] = 30, ["CME"] = 30, ["Criterion"] = 150, ["CWG"] = 30, ["EIA"] = 135,
        ["EnergyAspects"] = 195, ["EOX"] = 30, ["EvolutionMarkets"] = 30, ["Genscape"] = 30, ["ICE"] = 120,
        ["IHSPointLogic"] = 50, ["IIR"] = 30, ["Marex"] = 30, ["ModernCommodities"] = 30, ["NGI"] = 30,
        ["NGX"] = 30, ["NUCORE"] = 180, ["OilX"] = 480, ["OPIS"] = 30, ["Platts"] = 60, ["StormVista"] = 45,
        ["Vulcan"] = 30
    };

    private static DataLoader.Core.Configuration.PlatformSettings Shipped()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "DataLoader.Host", "appsettings.json"));
        var config = new ConfigurationBuilder().AddJsonFile(path, optional: false).Build();
        var settings = new DataLoader.Core.Configuration.PlatformSettings();
        config.GetSection("Platform").Bind(settings);
        return settings;
    }

    [Fact]
    public void EveryScheduledLoader_HasItsDeadline()
    {
        var shipped = Shipped();
        foreach (var (loader, minutes) in Expected)
            Assert.Equal(TimeSpan.FromMinutes(minutes), shipped.RunDeadlineFor(loader));
    }

    [Fact]
    public void Deadlines_AreUsableByTheDispatcher()
    {
        // usp_DispatcherGetLaunched lookback and the dispatcher ignore values that are non-finite, <= 0 or > 10080.
        foreach (var (_, minutes) in Shipped().RunDeadlineMinutes)
            Assert.InRange(minutes, 30, 10080);
    }

    [Fact]
    public void ExactlyTheTwentyThreeScheduledLoaders_AreListed() =>
        Assert.Equal(Expected.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase),
            Shipped().RunDeadlineMinutes.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
}
```

Before writing, check whether `LoaderNameContractTests` (Host.Tests) already exposes the 23 seed names; if so, assert `Expected.Keys` equals that list too instead of keeping a second copy.

- [ ] **Step 2: Run, see it fail** — `dotnet test tests/DataLoader.Host.Tests/DataLoader.Host.Tests.csproj -c Release --filter RunDeadlineConfigTests`.

- [ ] **Step 3: Implement** — replace the `RunDeadlineMinutes` block in `appsettings.json` with the 23 entries above, alphabetical, keeping `IHSPointLogic: 50`. JSON has no comments, so extend the `RunDeadlineMinutes` doc comment in `src/DataLoader.Core/Configuration/PlatformSettings.cs` with: the Plan 5 rule (`max(30, ceil-to-15(2 × slowest successful run in 90 days))`), that it applies to every run including manual ones, and the `DATALOADER_Platform__RunDeadlineMinutes__<Loader>=0` override for a manual backfill.

- [ ] **Step 4: Run** the filter → PASS; run `dotnet test tests/DataLoader.Host.Tests/DataLoader.Host.Tests.csproj -c Release` → PASS.

- [ ] **Step 5: Commit** — `git commit -m "Config: run deadlines for all 23 scheduled loaders (2 x slowest 90-day run)"`

---

### Task 2: `\DLP\Dispatcher` task XML

**Files:** create `scripts/templates/Dispatcher.task.xml`, `tests/DataLoader.Host.Tests/DispatcherTaskXmlTests.cs`.

- [ ] **Step 1: Failing test**

```csharp
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DataLoader.Host.Tests;

public class DispatcherTaskXmlTests
{
    private static readonly XNamespace T = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static string Repo(params string[] parts) => Path.GetFullPath(Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", "..", ".." }.Concat(parts).ToArray()));

    private static XDocument Xml() => XDocument.Load(Repo("scripts", "templates", "Dispatcher.task.xml"));

    [Fact]
    public void Settings_MatchSpec()
    {
        var s = Xml().Root!.Element(T + "Settings")!;
        Assert.Equal("IgnoreNew", s.Element(T + "MultipleInstancesPolicy")!.Value);
        Assert.Equal("PT10M", s.Element(T + "ExecutionTimeLimit")!.Value);
        Assert.Equal("PT1M", s.Element(T + "RestartOnFailure")!.Element(T + "Interval")!.Value);
        Assert.Equal("3", s.Element(T + "RestartOnFailure")!.Element(T + "Count")!.Value);
        Assert.Equal("false", s.Element(T + "DisallowStartIfOnBatteries")!.Value);
        Assert.Equal("false", s.Element(T + "StopIfGoingOnBatteries")!.Value);
        Assert.Equal("true", s.Element(T + "Enabled")!.Value);
    }

    [Fact]
    public void Trigger_IsEveryFiveMinutes_Indefinitely()
    {
        var trigger = Xml().Root!.Element(T + "Triggers")!.Element(T + "TimeTrigger")!;
        var repetition = trigger.Element(T + "Repetition")!;
        Assert.Equal("PT5M", repetition.Element(T + "Interval")!.Value);
        Assert.Null(repetition.Element(T + "Duration"));   // no Duration = indefinitely
        Assert.Null(trigger.Element(T + "ExecutionTimeLimit")); // the task-level PT10M applies
    }

    [Fact]
    public void Action_RunsDispatcherCmd_AndPrincipalCopiesWatchdog()
    {
        var root = Xml().Root!;
        var exec = root.Element(T + "Actions")!.Element(T + "Exec")!;
        Assert.Equal("cmd.exe", exec.Element(T + "Command")!.Value);
        Assert.Equal("/C \"%DataLoaderPlatform%\\Dispatcher.cmd\"", exec.Element(T + "Arguments")!.Value);
        Assert.Single(root.Element(T + "Actions")!.Elements(T + "Exec"));

        var p = root.Element(T + "Principals")!.Element(T + "Principal")!;
        Assert.Equal("Password", p.Element(T + "LogonType")!.Value);
        Assert.Equal("HighestAvailable", p.Element(T + "RunLevel")!.Value);
        Assert.Equal(@"ARM\sqltask_svc", p.Element(T + "UserId")!.Value);
        Assert.Equal(@"\DLP\Dispatcher", root.Element(T + "RegistrationInfo")!.Element(T + "URI")!.Value);
    }

    [Fact]
    public void WorstCasePass_FitsWellInsideTheTimeLimit()
    {
        // Each start may wait TaskStartConfirmSeconds for a \DLP\ task to show it started (source 1).
        var config = new ConfigurationBuilder()
            .AddJsonFile(Repo("src", "DataLoader.Host", "appsettings.json"), optional: false).Build();
        var d = new DataLoader.Core.Dispatcher.DispatcherSettings();
        config.GetSection(DataLoader.Core.Dispatcher.DispatcherSettings.SectionName).Bind(d);
        Assert.True(d.MaxStartsPerPass * d.TaskStartConfirmSeconds <= 300,
            $"{d.MaxStartsPerPass} x {d.TaskStartConfirmSeconds}s exceeds half of the task's PT10M limit");
    }
}
```

- [ ] **Step 2: See it fail.**

- [ ] **Step 3: Create `scripts/templates/Dispatcher.task.xml`** (UTF-8; `Register-ScheduledTask -Xml` takes a string, so no UTF-16 file is needed):

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!-- \DLP\Dispatcher: runs DataLoader.Host.exe --dispatch every 5 minutes (spec B §7, A.8).
     Create it with the command in docs/runbooks/loader-dispatcher.md ("Create the task"); the
     credential prompt supplies ARM\sqltask_svc's password, which is never stored in the repo. -->
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Author>ARM</Author>
    <Description>Loader dispatcher: starts loaders from core.LoaderSchedule / core.LoaderRunRequest. See docs/runbooks/loader-dispatcher.md.</Description>
    <URI>\DLP\Dispatcher</URI>
  </RegistrationInfo>
  <Principals>
    <Principal id="Author">
      <UserId>ARM\sqltask_svc</UserId>
      <LogonType>Password</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <Enabled>true</Enabled>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT10M</ExecutionTimeLimit>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RestartOnFailure>
      <Interval>PT1M</Interval>
      <Count>3</Count>
    </RestartOnFailure>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
  </Settings>
  <Triggers>
    <TimeTrigger>
      <StartBoundary>2026-11-27T00:00:00-06:00</StartBoundary>
      <Enabled>true</Enabled>
      <Repetition>
        <Interval>PT5M</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </TimeTrigger>
  </Triggers>
  <Actions Context="Author">
    <Exec>
      <Command>cmd.exe</Command>
      <Arguments>/C "%DataLoaderPlatform%\Dispatcher.cmd"</Arguments>
    </Exec>
  </Actions>
</Task>
```

`StartBoundary` is deliberately in the past, so the task starts at the next 5-minute mark after it is registered and nobody has to edit the file; add that sentence to the XML comment.

- [ ] **Step 4: Run** `dotnet test tests/DataLoader.Host.Tests/DataLoader.Host.Tests.csproj -c Release --filter DispatcherTaskXmlTests` → PASS.

- [ ] **Step 5: Commit** — `git commit -m "Scripts: \\DLP\\Dispatcher task definition (every 5 min, IgnoreNew, PT10M, restart on failure)"`

---

### Task 3: `Switch-LoadersToDispatcher.ps1`

**Files:** create `scripts/Switch-LoadersToDispatcher.ps1`.

Follow the house style of `scripts/Rotate-Logs.ps1` and `scripts/Release.ps1` (read both first): comment-based help, Windows PowerShell 5.1 (no `&&`, `||`, ternary or `??`), `Set-StrictMode -Version Latest`, `$ErrorActionPreference = 'Stop'`, coloured `Write-Ok` / `Write-Warn2` / `Fail` helpers, a `-SelfTest` that calls the SAME functions a real run uses, against fakes, in a temp state, and prints PASS/FAIL per case with a non-zero exit on any failure.

**Parameters**

```powershell
[CmdletBinding()]
param(
    [switch] $DryRun,                       # the default when neither -Apply nor -Rollback is given
    [switch] $Apply,
    [switch] $Rollback,
    [string] $Loader,                       # limit to one loader (core.LoaderInfo.Name)
    [string] $SqlServer = 'ARMH-OPSDB01',
    [string] $Database  = 'DataLoaderPlatform',
    [string] $TaskHost  = 'ARMH-OPSDB01',   # schtasks /s target
    [switch] $Force,                        # skip the typed confirmation and the Apply preflight
    [switch] $SelfTest
)
```

`-Apply` with `-Rollback` → error. `-DryRun` with either → error.

**Seams (the only places that touch the outside world; `-SelfTest` replaces them):**

```powershell
# Each returns plain objects; -SelfTest swaps these script-scope scriptblocks for in-memory fakes.
$script:InvokeSqlQuery = {   # returns an array of PSCustomObject rows
    param([string] $Sql, [hashtable] $Parameters)
    $cs = "Server=$SqlServer;Database=$Database;Integrated Security=SSPI;Connect Timeout=15;Application Name=Switch-LoadersToDispatcher"
    $conn = New-Object System.Data.SqlClient.SqlConnection $cs
    try {
        $conn.Open()
        $cmd = $conn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 30
        foreach ($k in $Parameters.Keys) { [void]$cmd.Parameters.AddWithValue($k, $Parameters[$k]) }
        $reader = $cmd.ExecuteReader()
        $rows = New-Object System.Collections.Generic.List[object]
        while ($reader.Read()) {
            $row = [ordered]@{}
            for ($i = 0; $i -lt $reader.FieldCount; $i++) { $row[$reader.GetName($i)] = $(if ($reader.IsDBNull($i)) { $null } else { $reader.GetValue($i) }) }
            $rows.Add([pscustomobject]$row)
        }
        return ,$rows.ToArray()
    } finally { $conn.Dispose() }
}
$script:InvokeSqlNonQuery = {   # returns rows affected
    param([string] $Sql, [hashtable] $Parameters)
    # same connection pattern; ExecuteNonQuery(); NO explicit transaction (spec A.14)
}
$script:InvokeSchtasks = {      # returns @{ ExitCode = <int>; Output = <string> }
    param([string[]] $Arguments)
    $out = & schtasks.exe @Arguments 2>&1 | Out-String
    @{ ExitCode = $LASTEXITCODE; Output = $out }
}
```

**Functions (all verb-noun; none named after an alias):**

1. `Get-LoaderScheduleRows` — `SELECT li.Name AS LoaderName, s.LoaderId, s.ScheduleSourceId, s.TaskName, s.IsEnabled FROM core.LoaderSchedule AS s JOIN core.LoaderInfo AS li ON li.Id = s.LoaderId ORDER BY li.Name;` Filter by `-Loader` (case-insensitive; unknown name → `Fail`).
2. `Get-TaskState -TaskName` — `schtasks /query /s $TaskHost /tn "<name>" /xml`; exit ≠ 0 → `@{ Exists = $false }`; else parse XML (`Settings/Enabled`, absent = true; every `Actions/Exec` as `"<Command> <Arguments>"`) → `@{ Exists; Enabled; Actions }`.
3. `Get-HoldBackReason -LoaderName -TaskState` — `"task not found"`, `"N actions (only <Loader>.cmd can move)"`, or `"action does not run <Loader>.cmd: <action>"` (match `\<LoaderName>.cmd` case-insensitively in the arguments); `$null` when eligible. A redirect after the `.cmd` (StormVista) is eligible; return a separate note `"action also redirects output (<text>); the dispatcher does not reproduce it"` via `Get-ActionNote`.
4. `Get-SwitchPlan -Mode Apply|Rollback -Rows -TaskStates` → `@{ Steps = [...]; HeldBack = [...]; Notes = [...] }`. Each step: `@{ Loader; Kind = 'Flip'|'Disable'|'Enable'|'Unflip'; Description; Sql/Arguments }`.
   - Apply, per eligible loader: if `ScheduleSourceId = 1` → `Flip` (UPDATE 1→2); then if the task is enabled → `Disable`. Already 2 and disabled → no steps (listed as "already switched").
   - Rollback, per loader with a task: if the task is disabled → `Enable`; then if `ScheduleSourceId = 2` → `Unflip` (UPDATE 2→1). Held-back rules do not apply to rollback (it restores what Apply changed); a missing task is reported, its source still flipped back.
   - SQL, exactly (the only writes; never `LoaderId` in SET):
     ```sql
     UPDATE core.LoaderSchedule SET ScheduleSourceId = @To WHERE LoaderId = @LoaderId AND ScheduleSourceId = @From;
     ```
   - schtasks: `/change /s <TaskHost> /tn "<TaskName>" /disable` and `/enable`.
5. `Test-ApplyPreflight` — `\DLP\Dispatcher` exists and enabled (via `Get-TaskState`), and `SELECT MAX(CompletedAt) AS LastCompleted FROM core.DispatcherPass` is within 15 minutes of `SYSDATETIMEOFFSET()` (compute in SQL: `SELECT CASE WHEN MAX(CompletedAt) >= DATEADD(MINUTE, -15, SYSDATETIMEOFFSET()) THEN 1 ELSE 0 END AS Recent FROM core.DispatcherPass`). Returns a list of problems.
6. `Show-SwitchPlan` — prints every step (for SQL: the statement with the literal ids substituted, for copy/paste review), held-back loaders with reasons, notes.
7. `Invoke-SwitchPlan -Steps` — runs steps in order. SQL step: rows affected must be exactly 1, else fail ("changed elsewhere?"). schtasks step: exit 0, then re-read `Get-TaskState` and check the new Enabled state. On the first failure: print "Done so far:" (each completed step), "FAILED:" (the step + error), and for a loader flipped but not disabled: "<Loader> is on the dispatcher AND its task is still enabled; both may start it, the loader lock prevents a double run. Re-run -Apply to finish, or -Rollback -Loader <Loader>." Exit 1.
8. Main: DryRun → read and print the **Apply** plan (`-DryRun -Rollback` is rejected; to preview a rollback, the plan printed by `-Rollback` before its confirmation prompt is the preview). Apply/Rollback → preflight (Apply only, unless `-Force`), show plan, typed confirmation (`APPLY` / `ROLLBACK`) unless `-Force`, invoke, then re-read and print the final source/task state per loader. Never touches `\DLP\Watchdog` or `\DLP\Dispatcher` (they have no schedule row; assert in `Get-SwitchPlan` that no step targets them).

**`-SelfTest` cases** (fake SQL table of schedule rows and fake task states; the fakes record every call in order):

1. DryRun on 3 eligible loaders + 1 two-action task + 1 missing task: prints Flip then Disable for each eligible loader in that order, lists 2 held back with reasons, and the fakes record ZERO writes.
2. Apply: for each eligible loader the recorded call order is UPDATE(1→2) then `/disable`; final fake state: source 2, task disabled; held-back loaders untouched.
3. Apply twice: the second run plans no steps and makes no writes.
4. Apply with `/disable` failing for the 2nd loader: exit code 1 (or the function's failure result), steps for loader 1 complete, loader 2 flipped but task enabled, loader 3 untouched, and the message names loader 2 as "on the dispatcher AND its task is still enabled".
5. Rollback after Apply: call order per loader is `/enable` then UPDATE(2→1); the final fake state equals the initial state exactly.
6. `-Loader X`: only X's steps; unknown name fails.
7. Preflight: no recent pass → Apply refused with the reason; `-Force` proceeds.
8. An UPDATE that affects 0 rows fails the step.
9. Every SQL text the plan can generate matches `^UPDATE core\.LoaderSchedule SET ScheduleSourceId = @To WHERE LoaderId = @LoaderId AND ScheduleSourceId = @From;$` — `LoaderId` never in SET.
10. A StormVista-style action (`... StormVista.cmd" > "...task_output.log" 2>&1`) is eligible and produces the redirect note.
11. No step ever targets `\DLP\Watchdog` or `\DLP\Dispatcher`, even if a schedule row (fake) names one.

- [ ] **Step 1:** Write the script with `-SelfTest` first; run `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Switch-LoadersToDispatcher.ps1 -SelfTest` and watch the cases fail as you add them (write each case, see it fail, implement).
- [ ] **Step 2:** All 11 cases PASS, exit 0.
- [ ] **Step 3: Read-only check against PROD** (allowed: `-DryRun` only SELECTs and `schtasks /query`s): `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Switch-LoadersToDispatcher.ps1 -DryRun`. Expected: 23 loaders planned Flip+Disable, 0 held back, one note (StormVista redirect). Paste the summary in your report. Do NOT run `-Apply` or `-Rollback`.
- [ ] **Step 4: Commit** — `git commit -m "Scripts: Switch-LoadersToDispatcher.ps1 (flip-then-disable, rollback, per loader, self-test)"`

---

### Task 4: Daily check query

**Files:** create `sql/Core/checks/dispatcher_slots_last_24h.sql`.

- [ ] **Step 1: Write it.** Read-only, five result sets, each with a comment saying what a healthy result looks like:

```sql
USE DataLoaderPlatform;
GO
-- Read-only. Run daily for the first week after the cutover (docs/runbooks/loader-dispatcher.md).
-- All times Central. LoaderRun_Summary.StartTime is a Central datetime without offset.
SET NOCOUNT ON;
DECLARE @Now   DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time';
DECLARE @Since DATETIMEOFFSET(0) = DATEADD(HOUR, -24, @Now);

-- 1. Requests per loader in the last 24 h. Healthy: every source-2 loader that has a slot in the
--    last 24 h shows Started rows; Skipped rows have a reason in set 3.
SELECT li.Name AS LoaderName, s.ScheduleSourceId, t.Code AS RequestType, st.Code AS Status, COUNT(*) AS Requests,
       MAX(r.StartedAt) AS LastAt
  FROM core.LoaderRunRequest AS r
  JOIN core.LoaderInfo AS li ON li.Id = r.LoaderId
  JOIN core.LoaderSchedule AS s ON s.LoaderId = r.LoaderId
  JOIN core.RunRequestType AS t ON t.RunRequestTypeId = r.RunRequestTypeId
  JOIN core.RunRequestStatus AS st ON st.RunRequestStatusId = r.RunRequestStatusId
 WHERE r.RequestedAt >= @Since
 GROUP BY li.Name, s.ScheduleSourceId, t.Code, st.Code
 ORDER BY li.Name, t.Code, st.Code;

-- 2. Source-2 loaders with NO request at all in the last 24 h. Healthy: only loaders whose cron
--    has no slot in the window (e.g. weekday-only loaders on a Sunday). Compare with set 5.
SELECT li.Name AS LoaderName, s.IsEnabled
  FROM core.LoaderSchedule AS s
  JOIN core.LoaderInfo AS li ON li.Id = s.LoaderId
 WHERE s.ScheduleSourceId = 2
   AND NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest AS r WHERE r.LoaderId = s.LoaderId AND r.RequestedAt >= @Since)
 ORDER BY li.Name;

-- 3. Everything not Started cleanly: Skipped, Failed, killed, launch not recorded. Healthy: Skipped
--    "already running" / "superseded" / "covered by request" only.
SELECT r.RequestId, li.Name AS LoaderName, t.Code AS RequestType, st.Code AS Status, r.DueAt, r.StartedAt,
       r.KilledAt, r.LaunchRecordedAt, r.Detail
  FROM core.LoaderRunRequest AS r
  JOIN core.LoaderInfo AS li ON li.Id = r.LoaderId
  JOIN core.RunRequestType AS t ON t.RunRequestTypeId = r.RunRequestTypeId
  JOIN core.RunRequestStatus AS st ON st.RunRequestStatusId = r.RunRequestStatusId
 WHERE r.RequestedAt >= @Since
   AND (r.RunRequestStatusId IN (3, 4) OR r.KilledAt IS NOT NULL
        OR (r.RunRequestStatusId = 2 AND r.LaunchRecordedAt IS NULL))
 ORDER BY r.RequestId;

-- 4. Started requests with no core.LoaderRun_Summary row for that loader starting within 20 minutes.
--    Healthy: empty. (A run that never begins a work unit writes no summary row, so a loader with
--    nothing to do can appear here: check its Log\<Loader>.log before calling it a failure.)
SELECT r.RequestId, li.Name AS LoaderName, r.StartedAt
  FROM core.LoaderRunRequest AS r
  JOIN core.LoaderInfo AS li ON li.Id = r.LoaderId
 WHERE r.RequestedAt >= @Since AND r.RunRequestStatusId = 2 AND r.LaunchRecordedAt IS NOT NULL
   AND r.StartedAt <= DATEADD(MINUTE, -20, @Now)
   AND NOT EXISTS (SELECT 1 FROM core.LoaderRun_Summary AS rs
                    WHERE rs.LoaderName = li.Name
                      AND rs.StartTime >= CAST(r.StartedAt AS DATETIME2(0))
                      AND rs.StartTime <  DATEADD(MINUTE, 20, CAST(r.StartedAt AS DATETIME2(0))))
 ORDER BY r.RequestId;

-- 5. Dispatcher pass gaps over 10 minutes, and passes with errors. Healthy: empty (a gap means slots
--    in it were caught up, or missed if longer than the loader's CatchUpMinutes).
WITH p AS (
    SELECT PassId, StartedAt, CompletedAt, ErrorText,
           LAG(StartedAt) OVER (ORDER BY StartedAt) AS PrevStartedAt
      FROM core.DispatcherPass
     WHERE StartedAt >= DATEADD(MINUTE, -15, @Since)
)
SELECT PassId, PrevStartedAt, StartedAt, DATEDIFF(MINUTE, PrevStartedAt, StartedAt) AS GapMinutes,
       CompletedAt, ErrorText
  FROM p
 WHERE StartedAt >= @Since
   AND (DATEDIFF(MINUTE, PrevStartedAt, StartedAt) > 10 OR CompletedAt IS NULL OR ErrorText IS NOT NULL)
 ORDER BY StartedAt;
```

- [ ] **Step 2: Parse-check** — `.\scripts\Test-SqlParses.ps1 -Path sql\Core\checks` (if the folder holds exactly one `.sql`, the script throws a known `Count` error; run the full `.\scripts\Test-SqlParses.ps1` instead). Expected: 0 failed, 138 files in the full run.
- [ ] **Step 3: Read-only run against PROD** (SELECT only — allowed): run it in PowerShell with `System.Data.SqlClient` (or `Invoke-Sqlcmd` if present) and confirm it executes: today it must return empty sets 1-5 (no dispatcher yet). Report the row counts.
- [ ] **Step 4: Commit** — `git commit -m "SQL: read-only daily dispatcher check (sql/Core/checks)"`

---

### Task 5: Runbook, DbaAgent note, CLAUDE.md

**Files:** create `docs/runbooks/loader-dispatcher.md`, `docs/design/dbaagent-dispatcher-interface.md`; modify `CLAUDE.md`, `docs/runbooks/deployment.md`, the plan index.

- [ ] **Step 1: `docs/runbooks/loader-dispatcher.md`**, sections in this order (commands exact; every SQL block starts `USE DataLoaderPlatform;` + `GO`; every PROD-changing command marked "owner only"):
  1. **What it is** — `\DLP\Dispatcher` every 5 min runs `DataLoader.Host.exe --dispatch`; reads `core.LoaderSchedule` (`ScheduleSourceId` 1 = Task Scheduler, 2 = dispatcher), `core.LoaderScheduleCron` (fixed Central wall clock), `core.LoaderRunRequest`; starts each loader as its own process with `DLP_SCHEDULED_AT` / `DLP_REQUEST_ID`; kills a run at its `KillAfterAt` (deadline + 15 min); never loads data, never takes a loader lock. Exit codes 0/1/2.
  2. **Deploy order (owner)** — (1) SQL `007`, `010`, `011` — DONE on PROD 2026-11-27; (2) release `scripts\Release.ps1` containing the dispatcher (`-DryRun` first); (3) on the server, `scripts\Generate-Launchers.ps1` to create `Dispatcher.cmd` (a release does not regenerate launchers) and check `C:\ETL_Tools\DataLoaderPlatform\Dispatcher.cmd` exists; (4) create the task (section 3); (5) verify the first passes (section 4).
  3. **Create the task (owner, on ARMH-OPSDB01, elevated PowerShell)**:
     ```powershell
     $cred = Get-Credential 'ARM\sqltask_svc'
     $xml  = Get-Content -Raw '<repo>\scripts\templates\Dispatcher.task.xml'
     Register-ScheduledTask -TaskName 'Dispatcher' -TaskPath '\DLP\' -Xml $xml `
         -User $cred.UserName -Password $cred.GetNetworkCredential().Password
     ```
     Explain: same account and run level as `\DLP\Watchdog`; restart on failure (1 min × 3) covers a failed start, not a non-zero exit; the DbaAgent heartbeat is the first line of defence, `DISPATCHER_SILENT` the second.
  4. **Verify** — read-only SQL: last passes (`SELECT TOP (10) * FROM core.DispatcherPass ORDER BY PassId DESC`), `Log\Dispatcher.log`; with every source still 1 the dispatcher only serves OnDemand requests; test one with `EXEC core.usp_RequestLoaderRun @LoaderName = N'OPIS', @Reason = N'dispatcher smoke test';` (owner only — it starts the loader) and confirm the request is Started and a `core.LoaderRun_Summary` row follows. At least one clean day before the canary.
  5. **Canary (owner)** — `.\scripts\Switch-LoadersToDispatcher.ps1 -DryRun -Loader OPIS`, then `-Apply -Loader OPIS`; after its next two slots (weekdays 17:05, 19:35 Central): requests Started with `LaunchRecordedAt`, `Log\OPIS.log` shows "for request …, slot … Central", a `core.LoaderRun_Summary` row each. Rollback for it: `-Rollback -Loader OPIS`.
  6. **Cutover (owner)** — quiet window (not before the morning loads, e.g. 22:00 Central on a weekday after IHS's odd hour); `-DryRun`, review (23 flips, 0 held back, the StormVista note), `-Apply`; watch the next passes; then section 7 daily for a week. Explain flip-then-disable (A.3) in two lines.
  7. **Daily check** — `sql/Core/checks/dispatcher_slots_last_24h.sql`, what each set means.
  8. **Rollback** — `-Rollback` (all) or `-Rollback -Loader X`; enable-then-unflip; Queued requests left behind are harmless (a source-1 loader's Queued slot requests are not generated; an OnDemand request is still started by the dispatcher); to stop the dispatcher entirely: disable `\DLP\Dispatcher` AFTER `-Rollback`, or set `Platform:Dispatcher:Enabled=false` in the release config.
  9. **Changing a schedule (owner, SQL)** — add/change/remove a cron line in `core.LoaderScheduleCron`; disable a loader (`UPDATE core.LoaderSchedule SET IsEnabled = 0 WHERE LoaderId = …`); never put `LoaderId` in a SET list (trigger 51013); cron is a fixed Central wall clock; DST rules (A.7) in four lines, including the EvolutionMarkets/IHSPointLogic double fire on the fall-back day.
  10. **Requesting a run** — `core.usp_RequestLoaderRun @LoaderName, @Reason, @ProposalId` (errors 51001-51005 in one line each); at most one Queued request per loader.
  11. **Run deadlines** — the table rule, where they live, that they apply to manual runs too, and the `DATALOADER_Platform__RunDeadlineMinutes__<Loader>=0` override for a manual backfill.
  12. **What the dispatcher does not do** — folded or "already running"-skipped slots do not run hour-gated work (IHS endpoints of the earlier hours, an ICE full check folded into a later slot); same as Task Scheduler today. StormVista's `task_output.log` stops being written.
  13. **Failure playbook** — dispatcher silent (task disabled? `Log\Dispatcher.log`, last pass, `DISPATCHER_SILENT`); a loader not starting (request rows, `Detail`, `DISPATCH_FAILED` kinds → link to `docs/runbooks/watchdog-findings.md`); a loader killed (`KilledAt`, its deadline, raise it in config).
  14. **After two clean weeks** — follow-up change drops `LoaderSchedule.TaskName` and its CHECKs; owner deletes the old `\DLP\<Loader>` tasks.
- [ ] **Step 2: `docs/design/dbaagent-dispatcher-interface.md`** — for the DbaAgent repo owner: `RERUN_LOADER` → `EXEC core.usp_RequestLoaderRun @LoaderName = …, @Reason = …, @ProposalId = …` (errors 51001-51005, one OnDemand request per loader at a time); heartbeat check `SELECT MAX(StartedAt) FROM core.DispatcherPass` every 5-10 min, alert if older than 15 min; new watchdog signals `DISPATCHER_SILENT` (key `DISPATCHER_SILENT`) and `DISPATCH_FAILED` (keys `DISPATCH_FAILED|<RequestId>`, `DISPATCH_FAILED|pass:<PassId>`, `DetailJson.kind`); every new time column is Central `datetimeoffset` with no `Utc` suffix (`RequestedAt`, `StartedAt`, `DueAt`, …) while `core.WatchdogFinding`'s keep `…Utc`; the request status lifecycle (Queued → Started/Skipped/Failed).
- [ ] **Step 3: CLAUDE.md** — in "Deploying to production", after the scheduled-tasks paragraph, add ≤ 10 lines: the dispatcher, `ScheduleSourceId` 1/2, until the cutover every loader is still on source 1 and `\DLP\<Loader>` tasks start it; after the cutover `\DLP\Dispatcher` starts loaders and the `\DLP\<Loader>` tasks are disabled; `Switch-LoadersToDispatcher.ps1` (and that `-Apply`/`-Rollback` are PROD writes under the standing rule, `-DryRun` is a read); the runbook link. Add `Switch-LoadersToDispatcher.ps1` (except `-DryRun`/`-SelfTest`) and `Register-ScheduledTask` to the 🔒 "Writing includes" list at the top.
- [ ] **Step 4: `docs/runbooks/deployment.md`** — one paragraph pointing to the dispatcher runbook: a release now carries `Platform:RunDeadlineMinutes` for all 23 loaders (they apply immediately, to Task Scheduler runs too) and `Generate-Launchers.ps1` must be re-run once for `Dispatcher.cmd`.
- [ ] **Step 5: Plan index** — Plan 5 → `Done 2026-11-27 (reviewed)`; rollout section: replace step 3-5 text with the runbook's deploy/canary/cutover order.
- [ ] **Step 6: Commit** — `git commit -m "Docs: loader dispatcher runbook, DbaAgent interface note, CLAUDE.md"`

---

### Task 6: Full verification

- [ ] `dotnet build DataLoaderPlatform.sln -c Release` → 0 errors (only the pre-existing CS0649 warning).
- [ ] `dotnet test DataLoaderPlatform.sln -c Release` → every project passes.
- [ ] `.\scripts\Test-SqlParses.ps1` → `138 file(s) checked, 0 failed`.
- [ ] `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Switch-LoadersToDispatcher.ps1 -SelfTest` → all PASS, exit 0.
- [ ] `scripts\Deploy-Release.ps1 -SelfTest` and `scripts\Release.ps1 -SelfTest` still pass (they touch launchers/templates; they run against temp state only).
- [ ] Commit any fix; report the summary lines.

---

## Spec coverage

| Spec | Where |
|---|---|
| B §6 item 1: every task's extra actions | Facts section (read 2026-11-27); `Get-HoldBackReason` re-checks at cutover time |
| B §6 item 2: a deadline for every loader | Task 1 (rule changed, see Decisions) |
| B §6 item 3: cron lines checked | Done in Plan 1 (`011`, Platts per the owner) |
| B §6 item 4 / A.3: the switch script, flip-then-disable | Task 3 |
| B §6 window, after-window check query | Tasks 4, 5 |
| B §7 / A.8: `\DLP\Dispatcher` XML, restart on failure | Task 2, runbook §3 |
| Test 17: DryRun/Apply/Rollback/simulated failure | Task 3 `-SelfTest` cases 1-5 |
| Canary as `ARM\sqltask_svc` (Plan 2 acceptance test gap) | Runbook §5 |
| DbaAgent interface (column renames, heartbeat) | Task 5 Step 2 |
