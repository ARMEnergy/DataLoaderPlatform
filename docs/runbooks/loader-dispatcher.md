# Loader dispatcher runbook

How the loader dispatcher works, how the owner moves the 25 scheduled loaders onto it, and what to do when it misbehaves.
Spec: `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md`. Watchdog signals:
`docs/runbooks/watchdog-findings.md` ("DISPATCHER_SILENT and DISPATCH_FAILED"). Deploy mechanics:
`docs/runbooks/deployment.md`.

🔒 Every command marked **owner only** changes `ARMH-OPSDB01` (production). Nobody else, and no agent, runs them.
Everything not so marked is a read.

## 1. What it is

`\DLP\Dispatcher` runs every 5 minutes: `cmd.exe /C "%DataLoaderPlatform%\Dispatcher.cmd"`, which runs
`DataLoader.Host.exe --dispatch`. One pass:

- reads `core.LoaderSchedule` (`ScheduleSourceId`: **1 = Task Scheduler**, **2 = dispatcher**), the cron lines in
  `core.LoaderScheduleCron` (a fixed Central wall clock) and the queue in `core.LoaderRunRequest`;
- turns due cron slots of source-2 loaders into requests (types Scheduled and CatchUp) and picks up OnDemand requests
  (`core.usp_RequestLoaderRun`) for loaders of either source;
- starts each **source-2** loader as its own process (`DataLoader.Host.exe <Loader>`, through the loader's own
  launcher), with `DLP_REQUEST_ID` in its environment, plus `DLP_SCHEDULED_AT` (the slot) for a Scheduled/CatchUp
  request or `DLP_REQUEST_TYPE=OnDemand` for an OnDemand one (the host sets `LoaderRunContext.IsOnDemandRequest`
  only when all three agree and the run has one loader);
- kills a source-2 run at its `KillAfterAt`, which is the run deadline plus `Platform:AdditionalProcessesTimeoutSeconds`
  (1800 s, the post-run chain) plus `Platform:Dispatcher:KillGraceMinutes` (15), fixed at launch; a run it could not
  kill within 2 hours of that time is left to the watchdog's STUCK check. The process launch, the `DLP_*` variables, the process id and the kill apply to source 2 ONLY: an OnDemand
  request for a **source-1** loader is started by running its `\DLP\<Loader>` task (`DispatcherRunner.cs`), with no
  variables, no process id and no kill;
- records itself in `core.DispatcherPass` (the heartbeat).

A source-2 launch's request Detail reads `pid <n> (<job>)`. On `ARMH-OPSDB01` it is always `(no job)`: the
dispatcher's task runs in no Windows job object, so the loader is an independent process that outlives the pass.
`(inside the dispatcher's job)` and `(left the dispatcher's job)` are normal too, elsewhere. None of them is an error.

It never loads data and never takes a loader lock: the loader's own SQL app lock still prevents two runs of one
loader. Exit codes: 0 pass completed (also when the dispatcher is disabled or another pass holds the lock), 1 error
(also when any request Failed), 2 cancelled. Settings: `Platform:Dispatcher` in `appsettings.json`
(`Enabled`, `OnTimeToleranceMinutes` 10, `MaxStartsPerPass` 10, `PassRetentionDays` 30, `KillGraceMinutes` 15,
`TaskStartConfirmSeconds` 30).

Until the cutover every loader is on source 1, so `\DLP\<Loader>` tasks start them and the dispatcher serves only
OnDemand requests. After the cutover the dispatcher starts the loaders and the `\DLP\<Loader>` tasks are disabled.

## 2. Deploy order (owner)

1. SQL `sql/Core/007`, `010`, `011`: **DONE on PROD 2026-11-27 (verified).**
2. Release with the dispatcher, from the repo on a dev machine, after the PR (`feature/loader-dispatcher` into
   `integration/all-loaders`) is merged to master and pushed (`Release.ps1` runs only from a pushed master):
   `& C:\<repo>\scripts\Release.ps1 -DryRun`, then `& C:\<repo>\scripts\Release.ps1` (owner only).
3. On the server (owner only), while `\DLP\Watchdog` is not running
   (`(Get-ScheduledTask -TaskPath '\DLP\' -TaskName Watchdog).State -ne 'Running'`):

   ```powershell
   & C:\ETL_Tools\DataLoaderPlatform\scripts\Generate-Launchers.ps1 -PlatformRoot C:\ETL_Tools\DataLoaderPlatform -LoaderNames Dispatcher
   ```

   A release does NOT regenerate launchers, so this is the only way `Dispatcher.cmd` appears. With
   `-LoaderNames Dispatcher` it writes `Dispatcher.cmd` and `Watchdog.cmd` only (`scripts\lib\LauncherGeneration.ps1`
   force-includes both). The loader launchers need no regeneration: their behaviour is unchanged. 🔒 Do NOT run it
   without `-LoaderNames`: that rewrites EVERY `*.cmd`, the template changed in Plan 2 so every launcher's bytes
   change, and `cmd.exe` re-reads a running batch file from its saved byte offset, so a loader running at that
   moment would read the new file at the old offset (a broken fragment, or an unrequested second run). Then check
   that `C:\ETL_Tools\DataLoaderPlatform\Dispatcher.cmd` exists (a read).
4. Create the task (section 3), only after steps 2 and 3.
5. Verify the first passes (section 4).

## 3. Create the task (owner only, on ARMH-OPSDB01, elevated Windows PowerShell 5.1)

```powershell
$cred = Get-Credential 'ARM\sqltask_svc'
$xml  = Get-Content -Raw -Encoding UTF8 'C:\ETL_Tools\DataLoaderPlatform\scripts\templates\Dispatcher.task.xml'
$xml  = $xml -replace 'encoding="UTF-8"', 'encoding="UTF-16"'
Register-ScheduledTask -TaskName 'Dispatcher' -TaskPath '\DLP\' -Xml $xml `
    -User $cred.UserName -Password $cred.GetNetworkCredential().Password
```

- `-Encoding UTF8` is required: Windows PowerShell 5.1 reads a BOM-less UTF-8 file as ANSI otherwise.
- The `-replace` line is required too: `-Xml` hands Task Scheduler a UTF-16 string, and a string that declares
  `encoding="UTF-8"` fails with "The task XML is malformed. (1,40):: ERROR: unable to switch the encoding"
  (seen on PROD 2026-12-02). The file keeps its UTF-8 declaration because it IS UTF-8 on disk.
- **Register ONLY after the release and `Dispatcher.cmd` exist.** The XML's `StartBoundary` is in the past
  (2026-11-27) and `StartWhenAvailable` is on, so the first run happens immediately or at the next 5-minute mark.
  The file is on the server because `Release.ps1` syncs the whole `scripts\` folder, templates included.
- Before PROD, the owner may register the XML once on a non-production box under a throwaway name (for example
  `-TaskName 'DispatcherXmlTest' -TaskPath '\DLP-Test\'`) to prove it registers, then delete it. Do not leave a second
  dispatcher running anywhere that reaches the PROD database.
- Same account and run level as `\DLP\Watchdog` (`ARM\sqltask_svc`, password logon, highest available). The password
  comes from the prompt and is never stored in the repo. `ExecutionTimeLimit` is PT10M and `IgnoreNew` means a pass
  that overruns makes the next trigger a no-op.
- Restart on failure (1 minute, 3 attempts) covers a task that fails to start, not a pass that exits non-zero. The
  first line of defence against a stopped dispatcher is the DbaAgent heartbeat (`MAX(core.DispatcherPass.StartedAt)`),
  the second is the watchdog's `DISPATCHER_SILENT`.
- Creating the task is also what switches on `DISPATCHER_SILENT` and `DISPATCH_FAILED`: they are active once
  `Platform:Dispatcher:Enabled` is true AND `core.DispatcherPass` has a row.

## 4. Verify the first passes

Read-only:

```sql
USE DataLoaderPlatform;
GO
SELECT TOP (10) * FROM core.DispatcherPass ORDER BY PassId DESC;
```

Passes about 5 minutes apart, each with `CompletedAt` set and `ErrorText` NULL; `Log\Dispatcher.log` on the server
shows the same. With every source still 1 the dispatcher only serves OnDemand requests. To prove the whole path,
queue one (owner only: it starts the loader):

```sql
USE DataLoaderPlatform;
GO
EXEC core.usp_RequestLoaderRun @LoaderName = N'OPIS', @Reason = N'dispatcher smoke test';
```

OPIS is still on source 1, so this tests the **task path only**: within one pass the request is Started with
`LaunchRecordedAt` set and Detail "task accepted: \DLP\OPIS" (`ProcessId` and `KillAfterAt` are NULL; "task busy" if
the OPIS task is running at that moment), and a `core.LoaderRun_Summary` row follows. The process launch is first
exercised by the canary. Allow at least one clean day of passes before the canary.

## 5. Canary (owner only)

One low-risk loader first, on PROD, as `ARM\sqltask_svc`: OPIS (weekdays 17:05 and 19:35 Central, runs of about 30
seconds). This also proves the two things a developer workstation could not: that a child process survives the
dispatcher's task under the service account, and that `schtasks /change /disable` works on a password-logon task
without the password (it is expected to; if it does not, the script fails on that step and the fallback is
`Disable-ScheduledTask -TaskName 'OPIS' -TaskPath '\DLP\' -CimSession ARMH-OPSDB01`, by hand).

```powershell
& C:\<repo>\scripts\Switch-LoadersToDispatcher.ps1 -DryRun -Loader OPIS      # read-only, safe anywhere
& C:\<repo>\scripts\Switch-LoadersToDispatcher.ps1 -Apply  -Loader OPIS      # owner only
```

`Switch-LoadersToDispatcher.ps1` runs from any machine with SQL access and `schtasks /s` rights on the server;
`-SqlServer` and `-TaskHost` both default to `ARMH-OPSDB01`. `<repo>` is the path of a checkout (the script also sits
in `C:\ETL_Tools\DataLoaderPlatform\scripts\` on the server).

`-DryRun` (the default) prints the plan, the held-back loaders and whether the `-Apply` preflight would pass.
`-Apply` first runs that preflight and refuses unless `\DLP\Dispatcher` exists and is enabled AND a
`core.DispatcherPass` completed in the last 15 minutes (`-Force` overrides, loudly). It then prints the plan and
requires the word `APPLY` typed exactly (`-Force` skips this too).

After the next two OPIS slots, confirm: the requests are Started with `LaunchRecordedAt`; `Log\OPIS.log` shows the
run was started (search the log for "is for request": `Run <id> is for request <n>, slot <date time> Central
(DLP_SCHEDULED_AT), started <n> min after the slot`); each run has a `core.LoaderRun_Summary` row. To undo:
`& C:\<repo>\scripts\Switch-LoadersToDispatcher.ps1 -Rollback -Loader OPIS` (owner only). A Queued slot request left
for a loader just rolled back, still inside its grace window, is started through its task by the next pass: one
extra run.

## 6. Cutover (owner only)

Pick a quiet window on a weekday, for example 22:05-22:25 Central. Around it EvolutionMarkets (22:00), EIA (22:30),
IHSPointLogic (23:00) and ICE (21:30) may be running; a double start is harmless (the loader lock).

1. `& C:\<repo>\scripts\Switch-LoadersToDispatcher.ps1 -DryRun` and read it: expect 22 loaders flipped (OPIS listed
   under "already switched" after the canary), none held back, and a note for `\DLP\Storm Vista` (its action also redirects output to
   `task_output.log`; the dispatcher does not write that file, and `StormVista.cmd` already logs to
   `Log\StormVista.log`, so it is not held back). Anything held back is listed with its reason (rules below).
2. `& C:\<repo>\scripts\Switch-LoadersToDispatcher.ps1 -Apply` (owner only), type `APPLY`.
3. Watch the next passes and the first slots, then run the daily check (section 7) every day for a week.

**Why flip-then-disable (spec A.3).** For each loader the script first flips `ScheduleSourceId` 1 to 2, then disables
the old task. In between, both could start the loader at one slot, and the loader's SQL app lock makes the second
start exit 0; the opposite order could leave a slot with nobody to start it. A possible double start is preferred
to a missed slot.

**What is held back (Apply).** A held-back loader stays on Task Scheduler and is listed with the reason: its
`core.LoaderSchedule.IsEnabled = 0` (the dispatcher would not run it); its task is missing; its task has more than one
action, a non-command action, or an action that does not run `%DataLoaderPlatform%\<Loader>.cmd`; or it is on source 1
with its task disabled today (flipping it would silently un-pause it). `\DLP\Watchdog` and `\DLP\Dispatcher` are
never touched. A loader already on source 2 with its task disabled is skipped; one on source 2 with its task still
enabled only gets the disable (re-running `-Apply` finishes an interrupted run).

**If it fails midway.** The script stops at the first failed step, prints what was done and the failed step, names
every loader that is on the dispatcher while its task is still enabled (safe: the loader lock prevents a double
run), prints "State now" and exits 1. Re-run `-Apply` to finish, or `-Rollback`. An UPDATE that throws is reported
as outcome unknown: read "State now".

## 7. Daily check

`sql/Core/checks/dispatcher_slots_last_24h.sql` (read-only, five result sets, all times Central). Healthy is noted
in the file's comments; in short:

1. Requests per loader and status in the last 24 h. Every source-2 loader with a slot shows Started rows.
2. Source-2 loaders with no request at all. Healthy only if their cron has no slot in the window (a weekday loader on
   a Sunday); compare with set 5.
3. Everything not Started cleanly: Skipped, Failed, killed, launch not recorded, or **Queued for more than 15
   minutes**. Healthy: Skipped as "already running", "superseded" or "covered by request" only, and Started with
   Detail "task accepted" or "task busy" (a source-1 OnDemand request).
4. Started requests with no `core.LoaderRun_Summary` row starting within 20 minutes. The summary row is written
   when a run begins its FIRST work unit, so a still-running loader is not flagged, but a run that has nothing to do
   writes none: check `Log\<Loader>.log` before calling it a failure. Killed runs are in set 3.
5. Dispatcher pass gaps over 10 minutes, passes with errors or never completed, **and a stopped dispatcher**: a final
   row "no dispatcher pass since <time>" (or "no dispatcher pass recorded"). Healthy: empty.

## 8. Rollback (owner only)

```powershell
& C:\<repo>\scripts\Switch-LoadersToDispatcher.ps1 -Rollback               # every loader on the dispatcher
& C:\<repo>\scripts\Switch-LoadersToDispatcher.ps1 -Rollback -Loader OPIS  # one loader
```

It prints the plan and requires `ROLLBACK` typed exactly (`-Force` skips it). What it does in each state, per loader:

| State | Rollback does |
|---|---|
| Source 2, task exists (enabled or disabled) | Enables the task FIRST (always, whatever it reads as now; the read-back after the step verifies it), then flips `ScheduleSourceId` 2 to 1. |
| Source 2, task missing (or no `TaskName`) | Holds it back: it stays on the dispatcher, because unflipping would leave nothing to start it. Recreate the task, then re-run. |
| Source 1 | Unchanged (nothing to roll back), including a source-1 loader whose task is disabled. |
| `core.LoaderSchedule.IsEnabled = 0` | Still rolled back; the plan notes that the row is disabled. |

Held-back loaders stay where they are, on their current source. Enable-then-unflip means a possible double start
(the loader lock prevents overlap), never a missed slot. A `-Rollback` plan cannot be previewed with `-DryRun`
(which shows the Apply plan): read the plan `-Rollback` prints and answer anything but `ROLLBACK`.

A source-1 loader gets no new slot requests, and an OnDemand request is still started by the dispatcher while it runs.

**Stopping the dispatcher (owner only).** Always `-Rollback` first: disabling it first leaves source-2 loaders with
nothing to start them. Then consider what disabling `\DLP\Dispatcher` alone does while
`Platform:Dispatcher:Enabled` is still true:

- passes exist, so the watchdog signals stay active: `DISPATCHER_SILENT` emails on every watchdog pass, and the
  DbaAgent heartbeat alerts;
- any Queued OnDemand request stays Queued, and later `core.usp_RequestLoaderRun` calls for that loader fail with 51005;
- `Enabled=false` takes a release (commit, merge to master, push, `Release.ps1`).

For a permanent stop, set `Enabled=false` through a release, and pause the DbaAgent heartbeat check. To disable the
task only temporarily, pause the heartbeat check too and expect the `DISPATCHER_SILENT` emails. Whether to clear a
stuck Queued request is an owner SQL decision; find them with a read:

```sql
USE DataLoaderPlatform;
GO
SELECT r.RequestId, li.Name AS LoaderName, r.RequestedAt, r.Reason, r.RequestedBy
  FROM core.LoaderRunRequest AS r
  JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
 WHERE r.RunRequestStatusId = 1
 ORDER BY r.RequestedAt;
```

## 9. Changing a schedule (owner only, SQL)

```sql
USE DataLoaderPlatform;
GO
-- add / change / remove a cron line in core.LoaderScheduleCron (one row per line, cron in Central wall clock);
-- pause a loader on the dispatcher:
UPDATE core.LoaderSchedule SET IsEnabled = 0 WHERE LoaderId = <id>;
```

- **Never put `LoaderId` in a SET list** on `core.LoaderSchedule`: the audit trigger refuses it (error 51013).
- Cron is a **fixed Central wall clock**, not UTC. DST (spec A.7), with Cronos defaults:
  - a single-time line in the repeated fall-back hour (`30 1 * * *`) runs once, at the first 01:30;
  - an interval or range/step line runs in both copies of the hour (`*/30 * * * *`);
  - a time in the skipped spring-forward hour (`30 2 * * *`) runs once, at 03:00;
  - EvolutionMarkets (`0 0-2 * * *`) and IHSPointLogic (`0 1-23/2 * * *`) therefore run at 01:00 CDT AND 01:00 CST on the
    fall-back day: one extra, harmless run once a year (the loader lock prevents overlap).
- A slot counts only if it is after the schedule's last source change and its last due slot.

## 10. Requesting a run

```sql
USE DataLoaderPlatform;
GO
EXEC core.usp_RequestLoaderRun @LoaderName = N'<Loader>', @Reason = N'<why>', @ProposalId = NULL;
```

Owner only (it starts a loader). Do not call it inside a transaction (SNAPSHOT or an outer transaction breaks its
duplicate-key retry). At most one Queued request per loader. Errors: 51001 pass exactly one of
`@LoaderName`/`@LoaderId`; 51002 unknown loader; 51003 the loader has no schedule row; 51004 its schedule is disabled;
51005 it already has a Queued request, or "kept colliding with a queued request; try again". The request lifecycle is Queued, then Started (launching, then launch recorded),
Skipped or Failed.

An on-demand request (including a DbaAgent `RERUN_LOADER`) of a loader **on the dispatcher (`ScheduleSourceId` = 2)**
for IHSPointLogic runs every enabled endpoint (the
`RunHoursCST` gate is bypassed; `EnabledEndpoints` still decides what is enabled), and of ICE does the full 30-day
version check (~26 min of HEADs at 30/min) whatever the hour. Every other loader behaves as a run at the request's start time.

⚠ This applies ONLY to source-2 loaders. For a source-1 loader (every loader until the cutover) the dispatcher runs its
`\DLP\` task, no `DLP_*` variable reaches the loader, and the run behaves like an ordinary run of that task at that
hour. So a `RERUN_LOADER` of IHSPointLogic at an hour with no endpoints in `RunHoursCST` runs zero endpoints and still
reports success. DbaAgent should not use `RERUN_LOADER` for IHSPointLogic before IHS is on source 2.

An on-demand run's hot keys (`RunHour`/`RunDate`) come from its start time (it has no slot). A rerun in the same hour
or day as a slot run therefore skips the hot units that run already completed.

IHS on-demand runs every enabled endpoint in ONE process under IHS's 50-minute run deadline, and that has NOT been
measured. To measure it, the owner can run this read-only check: a day's total unit time against 50 minutes
(`UnitMinutes` is an upper bound when units run in parallel).

```sql
USE DataLoaderPlatform;
GO
SELECT CAST(StartedAtUtc AS date) AS DayUtc, COUNT(DISTINCT RunId) AS Runs, COUNT(*) AS Units,
       CAST(SUM(DATEDIFF(SECOND, StartedAtUtc, CompletedAtUtc))/60.0 AS decimal(9,1)) AS UnitMinutes
FROM core.LoadLog
WHERE LoaderId = 'IHSPointLogic'
  AND StartedAtUtc >= DATEADD(DAY, -14, SYSUTCDATETIME())
  AND CompletedAtUtc IS NOT NULL
GROUP BY CAST(StartedAtUtc AS date)
ORDER BY DayUtc;
```

If a day's `UnitMinutes` exceeds about 45, raise `Platform:RunDeadlineMinutes:IHSPointLogic` before relying on
on-demand reruns.

## 11. Run deadlines

- Rule: `max(30, ceil-to-15(2 x the slowest successful run in 90 days))` minutes; IHSPointLogic keeps its deliberate 50.
  Shipped in `src/DataLoader.Host/appsettings.json` under `Platform:RunDeadlineMinutes` for all 25 loaders.
- The deadline is measured from the start of the host run and cancels the loader itself (an ordinary closed failure,
  with the failure email). A dispatcher-started run is also killed at deadline + `AdditionalProcessesTimeoutSeconds`
  (30 minutes) + 15 minutes, fixed when it launches (`core.LoaderRunRequest.KillAfterAt`); a config change does not
  affect a run in flight.
- It applies to EVERY run of the host from the release that ships it, Task Scheduler and manual runs included. For a
  long manual backfill (EIA, OilX, NUCORE) lift it in that console only:
  `set DATALOADER_Platform__RunDeadlineMinutes__<Loader>=0` (cmd) or, in PowerShell,
  `$env:DATALOADER_Platform__RunDeadlineMinutes__EIA = '0'` (0 or less = no deadline).
- The post-run hook (`core.AdditionalProcesses`) is NOT under the run deadline: `PlatformHost.cs` runs it on the
  operator token, bounded by `Platform:AdditionalProcessesTimeoutSeconds`. A source-2 run's kill time includes that
  budget, so the kill does not land mid-chain.
- That override works only for a console run you start yourself. Dispatcher-started runs (scheduled, CatchUp, OnDemand,
  DbaAgent `RERUN_LOADER`) read the release config, so a large catch-up (OilX, NUCORE, EIA) is cut at its deadline and
  resumes on later slots. To change a deadline for them, change the config and release.
- Deadlines are NOT held under the shortest gap between slots: a still-running loader makes its next slot Skipped
  "already running". The deadline only has to catch hung runs.

## 12. What the dispatcher does not do

- A slot that is folded into a later one, or Skipped as "already running", does not run hour-gated work: the IHS
  endpoints of the earlier hours (`RunHoursCST`), or an ICE full version check folded into a later slot. Task Scheduler
  behaves the same way today.
- Task Scheduler's time limits and `StopExisting` (for example NGX's `PT1H`) are replaced by the run deadline and the
  kill.
- `\DLP\Storm Vista`'s redirect to `task_output.log` is not reproduced; that file stops being written.
  `Log\StormVista.log` is unchanged.

## 13. Failure playbook

- **Dispatcher silent.** `DISPATCHER_SILENT`, or the daily check's set 5. Check the `\DLP\Dispatcher` task (disabled?
  last result?), `Log\Dispatcher.log`, and the latest passes:

  ```sql
  USE DataLoaderPlatform;
  GO
  SELECT TOP (10) * FROM core.DispatcherPass ORDER BY PassId DESC;
  ```

  After an outage only the LATEST missed slot per loader is recorded; earlier ones fold into it
  (`SlotPlanner.cs`). It is a CatchUp run if within the loader's `CatchUpMinutes` (120), otherwise one Skipped
  "missed..." row.
- **A loader did not start.** Look at its `core.LoaderRunRequest` rows (`Status`, `Detail`, `LaunchRecordedAt`) and for
  `DISPATCH_FAILED` findings; the kinds (`Killed`, `RequestFailed`, `SlotMissed`, `LaunchLost`, `NoProcessStartTime`,
  `PassUnfinished`, `PassError`) and what to do for each are in `docs/runbooks/watchdog-findings.md`. A `LaunchLost`
  request is never retried: check whether the loader ran and run it by hand if not.
- **A loader was killed.** `KilledAt` on its request, its deadline in `Platform:RunDeadlineMinutes`, and
  `Log\<Loader>.log`. Raise the deadline only if the run is legitimately that long.

## 14. After two clean weeks

A follow-up change drops `core.LoaderSchedule.TaskName` and its CHECKs, and the owner deletes the old
`\DLP\<Loader>` tasks. Until then they are the rollback path: do not delete them.
