# Loader dispatcher runbook

How the loader dispatcher works, how the owner moves the 23 loaders onto it, and what to do when it misbehaves.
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
- starts each loader as its own process (`DataLoader.Host.exe <Loader>`, through the loader's own launcher), with
  `DLP_SCHEDULED_AT` (the slot) and `DLP_REQUEST_ID` in its environment;
- kills a run at its `KillAfterAt`, which is the run deadline plus `Platform:Dispatcher:KillGraceMinutes` (15);
- records itself in `core.DispatcherPass` (the heartbeat).

It never loads data and never takes a loader lock: the loader's own SQL app lock still prevents two runs of one
loader. Exit codes: 0 pass completed, 1 error, 2 cancelled. Settings: `Platform:Dispatcher` in `appsettings.json`
(`Enabled`, `OnTimeToleranceMinutes` 10, `MaxStartsPerPass` 10, `PassRetentionDays` 30, `KillGraceMinutes` 15,
`TaskStartConfirmSeconds` 30).

Until the cutover every loader is on source 1, so `\DLP\<Loader>` tasks start them and the dispatcher serves only
OnDemand requests. After the cutover the dispatcher starts the loaders and the `\DLP\<Loader>` tasks are disabled.

## 2. Deploy order (owner)

1. SQL `sql/Core/007`, `010`, `011`: **DONE on PROD 2026-11-27 (verified).**
2. Release with the dispatcher: `.\scripts\Release.ps1 -DryRun`, then `.\scripts\Release.ps1` (owner only).
3. On the server (owner only): `.\scripts\Generate-Launchers.ps1 -PlatformRoot C:\ETL_Tools\DataLoaderPlatform`. A
   release does NOT regenerate launchers, so this is the only way `Dispatcher.cmd` appears. Then check that
   `C:\ETL_Tools\DataLoaderPlatform\Dispatcher.cmd` exists (a read).
4. Create the task (section 3), only after steps 2 and 3.
5. Verify the first passes (section 4).

## 3. Create the task (owner only, on ARMH-OPSDB01, elevated Windows PowerShell 5.1)

```powershell
$cred = Get-Credential 'ARM\sqltask_svc'
$xml  = Get-Content -Raw -Encoding UTF8 '<repo>\scripts\templates\Dispatcher.task.xml'
Register-ScheduledTask -TaskName 'Dispatcher' -TaskPath '\DLP\' -Xml $xml `
    -User $cred.UserName -Password $cred.GetNetworkCredential().Password
```

- `-Encoding UTF8` is required: Windows PowerShell 5.1 reads a BOM-less UTF-8 file as ANSI otherwise.
- **Register ONLY after the release and `Dispatcher.cmd` exist.** The XML's `StartBoundary` is in the past
  (2026-11-27) and `StartWhenAvailable` is on, so the first run happens right after registration, not at the next
  5-minute mark.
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

Within one pass the request is Started with `LaunchRecordedAt` set, and a `core.LoaderRun_Summary` row follows for
OPIS. Allow at least one clean day of passes before the canary.

## 5. Canary (owner only)

One low-risk loader first, on PROD, as `ARM\sqltask_svc`: OPIS (weekdays 17:05 and 19:35 Central, runs of about 30
seconds). This also proves the two things a developer workstation could not: that a child process survives the
dispatcher's task under the service account, and that `schtasks /change /disable` works on a password-logon task
without the password (it is expected to; if it does not, the script fails on that step and the fallback is
`Disable-ScheduledTask -TaskName 'OPIS' -TaskPath '\DLP\' -CimSession ARMH-OPSDB01`, by hand).

```powershell
.\scripts\Switch-LoadersToDispatcher.ps1 -DryRun -Loader OPIS      # read-only, safe anywhere
.\scripts\Switch-LoadersToDispatcher.ps1 -Apply  -Loader OPIS      # owner only
```

`-DryRun` (the default) prints the plan, the held-back loaders and whether the `-Apply` preflight would pass.
`-Apply` first runs that preflight and refuses unless `\DLP\Dispatcher` exists and is enabled AND a
`core.DispatcherPass` completed in the last 15 minutes (`-Force` overrides, loudly). It then prints the plan and
requires the word `APPLY` typed exactly (`-Force` skips this too).

After the next two OPIS slots, confirm: the requests are Started with `LaunchRecordedAt`; `Log\OPIS.log` shows the
run was started "for request ..., slot ... Central"; each run has a `core.LoaderRun_Summary` row. To undo:
`.\scripts\Switch-LoadersToDispatcher.ps1 -Rollback -Loader OPIS` (owner only).

## 6. Cutover (owner only)

Pick a quiet window: not before the morning loads, for example 22:00 Central on a weekday, after IHSPointLogic's odd
hour.

1. `.\scripts\Switch-LoadersToDispatcher.ps1 -DryRun` and read it: expect 23 loaders flipped (OPIS already switched
   if the canary stayed), none held back, and a note for `\DLP\Storm Vista` (its action also redirects output to
   `task_output.log`; the dispatcher does not write that file, and `StormVista.cmd` already logs to
   `Log\StormVista.log`, so it is not held back). Anything held back is listed with its reason (rules below).
2. `.\scripts\Switch-LoadersToDispatcher.ps1 -Apply` (owner only), type `APPLY`.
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
   minutes**. Healthy: Skipped as "already running", "superseded" or "covered by request" only.
4. Started requests with no `core.LoaderRun_Summary` row starting within 20 minutes. The summary row is written
   when a run begins its FIRST work unit, so a still-running loader is not flagged, but a run that has nothing to do
   writes none: check `Log\<Loader>.log` before calling it a failure. Killed runs are in set 3.
5. Dispatcher pass gaps over 10 minutes, passes with errors or never completed, **and a stopped dispatcher**: a final
   row "no dispatcher pass since <time>" (or "no dispatcher pass recorded"). Healthy: empty.

## 8. Rollback (owner only)

```powershell
.\scripts\Switch-LoadersToDispatcher.ps1 -Rollback               # every loader on the dispatcher
.\scripts\Switch-LoadersToDispatcher.ps1 -Rollback -Loader OPIS  # one loader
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

Requests left Queued are harmless: a source-1 loader gets no new slot requests, and an OnDemand request is still
started by the dispatcher. To stop the dispatcher entirely (owner only): disable `\DLP\Dispatcher` AFTER `-Rollback`,
or set `Platform:Dispatcher:Enabled=false` in the release config. Disabling it first leaves source-2 loaders with
nothing to start them.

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

Owner only (it starts a loader). At most one Queued request per loader. Errors: 51001 pass exactly one of
`@LoaderName`/`@LoaderId`; 51002 unknown loader; 51003 the loader has no schedule row; 51004 its schedule is disabled;
51005 it already has a Queued request. The request lifecycle is Queued, then Started (launching, then launch recorded),
Skipped or Failed.

## 11. Run deadlines

- Rule: `max(30, ceil-to-15(2 x the slowest successful run in 90 days))` minutes; IHSPointLogic keeps its deliberate 50.
  Shipped in `src/DataLoader.Host/appsettings.json` under `Platform:RunDeadlineMinutes` for all 23 loaders.
- The deadline is measured from the start of the host run and cancels the loader itself (an ordinary closed failure,
  with the failure email). A dispatcher-started run is also killed at deadline + 15 minutes, fixed when it launches
  (`core.LoaderRunRequest.KillAfterAt`); a config change does not affect a run in flight.
- It applies to EVERY run of the host from the release that ships it, Task Scheduler and manual runs included. For a
  long manual backfill (EIA, OilX, NUCORE) lift it in that console only:
  `set DATALOADER_Platform__RunDeadlineMinutes__<Loader>=0` (0 or less = no deadline).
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
  last result?), `Log\Dispatcher.log`, and `SELECT TOP (10) * FROM core.DispatcherPass ORDER BY PassId DESC`. Slots
  missed during an outage are caught up within each loader's `CatchUpMinutes`, otherwise recorded as Skipped "missed".
- **A loader did not start.** Look at its `core.LoaderRunRequest` rows (`Status`, `Detail`, `LaunchRecordedAt`) and for
  `DISPATCH_FAILED` findings; the kinds (`Killed`, `RequestFailed`, `SlotMissed`, `LaunchLost`, `NoProcessStartTime`,
  `PassUnfinished`, `PassError`) and what to do for each are in `docs/runbooks/watchdog-findings.md`. A `LaunchLost`
  request is never retried: check whether the loader ran and run it by hand if not.
- **A loader was killed.** `KilledAt` on its request, its deadline in `Platform:RunDeadlineMinutes`, and
  `Log\<Loader>.log`. Raise the deadline only if the run is legitimately that long.

## 14. After two clean weeks

A follow-up change drops `core.LoaderSchedule.TaskName` and its CHECKs, and the owner deletes the old
`\DLP\<Loader>` tasks. Until then they are the rollback path: do not delete them.
