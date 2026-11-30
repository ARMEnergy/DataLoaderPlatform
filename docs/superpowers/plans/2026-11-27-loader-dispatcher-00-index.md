# Loader Dispatcher — plan index

**Spec:** `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md` (Part A, the changes agreed on 2026-11-27, overrides Part B).
**Branch:** `feature/loader-dispatcher` (from `master`). One PR delivers all five plans (owner decision); each plan leaves the build green and its tests passing on its own.
**Lane:** full (schema + host flow + watchdog contract). Reviewer and tester gates after each plan.

| # | Plan | Delivers | Depends on | Status |
|---|---|---|---|---|
| 1 | `2026-11-27-loader-dispatcher-01-sql.md` | 009 prod baseline, 005 guard, 007/008 signals, 010 dispatcher objects + rollback-only tests, 011 seed, C# SQL pins | — | Done 2026-11-27 (reviewed; deployed to PROD 2026-11-27 (007, 010, 011)) |
| 2 | `2026-11-27-loader-dispatcher-02-dispatcher.md` | `--dispatch` mode: settings, Cronos slot planner (DST rules A.7), SQL store, process launcher (`DLP_SCHEDULED_AT`), Task Scheduler source (A.6), run-deadline kill (A.4), `Dispatcher.cmd` template branch, `Generate-Launchers.ps1`, acceptance test 1 procedure | 1 | Done 2026-11-27 (reviewed; final-review fixes A-K applied) |
| 3 | `2026-11-27-loader-dispatcher-03-watchdog.md` | `DISPATCHER_SILENT` / `DISPATCH_FAILED`: repository reads, evaluator, mapper keys + `SelfHealed`/`AgedOutUnresolved` hints, opt-in gating (Enabled AND ≥1 pass), degraded code | 1 | Done 2026-11-27 (reviewed) |
| 4 | `2026-11-27-loader-dispatcher-04-scheduled-time.md` | Host reads `DLP_SCHEDULED_AT` into `LoaderRunContext` (ignored unless `DLP_REQUEST_ID` is also set, and at most 26 h old); the slot clock drives the ICE full version check, IHS `RunHoursCST`, and every loader's `RunHour`/`RunDate` hot token (A.5) | 2 | Done 2026-11-27 (reviewed) |
| 5 | `2026-11-27-loader-dispatcher-05-cutover.md` | `Platform:RunDeadlineMinutes` for all 23 loaders (from 90-day run history, read-only), `Switch-LoadersToDispatcher.ps1` (flip-then-disable, A.3) with `-SelfTest`, `\DLP\Dispatcher` task XML (restart-on-failure, A.8), `sql/Core/checks/dispatcher_slots_last_24h.sql`, `docs/runbooks/loader-dispatcher.md`, CLAUDE.md updates, DbaAgent interface note (column renames, heartbeat check); runbook must state that folded or "already running"-skipped slots do not run hour-gated work (IHS endpoints of the earlier hours, an ICE full check folded into a later slot), same as Task Scheduler today | 1-4 | Done 2026-11-27 (reviewed) |

Plans 2-5 are written in full (same format as Plan 1) before each is executed, against the code as it stands after the previous plan.

## Rollout (owner)
1. SQL on DEV, tests pass; SQL on PROD (Plan 1, Task 9).
   (007/010/011 are DONE on PROD 2026-11-27.) Then follow `docs/runbooks/loader-dispatcher.md`:
2. Release with `--dispatch`, the watchdog signals, scheduled time, and run deadlines (`scripts\Release.ps1`), then
   `Generate-Launchers.ps1` on the server for `Dispatcher.cmd`.
3. Register `\DLP\Dispatcher` from the repo XML (only after step 2); verify the first passes. It handles OnDemand
   requests only while every source is 1.
4. At least one clean day, then the OPIS canary (`-DryRun`, `-Apply -Loader OPIS`, two slots), then the cutover window
   (`-DryRun`, review, `-Apply`) and the daily check for a week.
5. DbaAgent switches `RERUN_LOADER` to `core.usp_RequestLoaderRun` (`docs/design/dbaagent-dispatcher-interface.md`).

## Acceptance test 1 result (2026-11-27, developer workstation)
A throwaway harness called the real `LoaderProcessLauncher` from a scheduled task (`\DLP-Test\ChildSurvives`,
`ExecutionTimeLimit PT1M`, interactive user), starting a `.cmd` that runs `ping -n 300`.
- **Case A, the task exits normally:** the task returns to `Ready`, and the loader's `cmd` keeps running.
- **Case B, the time limit ends the task:** `LastTaskResult 0x41306` (terminated). The harness is killed, and the
  loader's `cmd` keeps running.
- **Breakaway:** both cases report `brokeAway=False dispatcherInJob=True`. Task Scheduler's job forbids breakaway,
  yet the job does not kill its remaining processes when the task ends. So "inside the dispatcher's job" is the
  normal case. It is recorded in the request's Detail only, not as a pass error.
- **Not covered:** this ran as the interactive user. Production runs as `ARM\sqltask_svc` with a stored password,
  so Plan 5 switches one low-risk loader to the dispatcher on production (a canary) before the full cutover.
- **Cleanup:** the test task, its folder and the processes were removed afterwards.

## SQL ↔ C# contract Plan 2 must pin (from Plan 1's final review)
- Ids: lookup ids `tinyint` (`byte`), `LoaderId` `int`, `RequestId`/`PassId` `bigint`.
- `DueAt` is `datetimeoffset(0)`: send whole-minute Central slots. A slot counts only if strictly after `ScheduleSourceChangedAt` (`datetimeoffset(3)`) and after `LastDueAt` (may be NULL).
- `ProcessStartedAt` is `datetimeoffset(7)`: send `Process.StartTime` converted to Central with `SqlDbType.DateTimeOffset`, Scale 7; compare exactly on read-back (process-id reuse check, spec A.4).
- `@Outcome` `VARCHAR(20)` OUTPUT (Size ≥ 14): `Queued` | `Skipped` | `AlreadyHandled` | `Retry` (count `Retry` as a pass error). `@RequestId` is NULL for the last two.
- RecordSlot, when the loader already has a Queued request: an OnDemand one (DueAt NULL) **covers** the new slot (Skipped "covered by request N"); a Queued **slot** is **superseded** by a newer slot that is not a skip — the old one becomes Skipped with "superseded by slot <new DueAt yyyy-MM-dd HH:mm zzz>" appended, then the new slot is Queued (old row updated before the insert, for `UX_LoaderRunRequest_OneQueued`).
- Truncate in C# before SQL does: `@Detail` 2000 (RecordSlot), 1000 (CompleteRequest, RecordLaunch, MarkKilled); `@ErrorText` 2000.
- `usp_DispatcherGetSchedules`: set 1 includes source-1 loaders; only source 2 generates slots, and set 2 lists cron lines for source 2 only.
- `usp_DispatcherGetQueued`: `ScheduleSourceId`/`TaskName`/`IsEnabled`/`CatchUpMinutes` are NULL when there is no schedule row. No schedule row → Failed; a disabled schedule → Skipped "schedule disabled". A Queued **slot** (DueAt not NULL) whose `DueAt + max(CatchUpMinutes, OnTimeToleranceMinutes)` has passed → Skipped "missed, outside the grace window (queued since <RequestedAt>)"; OnDemand requests are never skipped this way. `@MaxRows` NULL → 10, below 1 → no rows.
- Two kinds of request write: `usp_DispatcherCompleteRequest` records a decision made before any side effect and accepts **3 (Skipped) or 4 (Failed) only** (51011 otherwise); only `usp_DispatcherClaimRequest` starts a request (Queued → Started 'launching', `@Claimed` OUTPUT), and `usp_DispatcherRecordLaunch` then records what was started, exactly once.
- `core.LoaderRunRequest.LaunchRecordedAt` (`datetimeoffset(0)`): set by RecordLaunch on success AND failure. RecordLaunch requires `RunRequestStatusId = 2 AND LaunchRecordedAt IS NULL AND KilledAt IS NULL` (a task start has no pid, so `ProcessId` cannot be the guard). Started with `LaunchRecordedAt` NULL = claimed, then lost before recording; never launched again.
- `core.LoaderRunRequest.KillAfterAt` (`datetimeoffset(0)`): RecordLaunch's `@KillAfterAt`, computed at launch as StartedAt (or now) + run deadline + `Platform:AdditionalProcessesTimeoutSeconds` (≤ 0 as 0; the post-run chain runs after the deadline, added 2026-11-29) + `KillGraceMinutes`, only when a deadline exists. The kill uses it; NULL = never killed. A config change after launch does not affect a run in flight.
- `usp_DispatcherGetLaunched` returns `KillAfterAt` and lists only rows with `LaunchRecordedAt IS NOT NULL` and a pid. `@LookbackHours` = max(48, ceil((max usable RunDeadlineMinutes + AdditionalProcessesTimeoutSeconds / 60 + KillGraceMinutes) / 60) + 1), or an overrunning loader is never killed. Unusable deadlines (non-finite, ≤ 0, > 10080) are ignored with a warning.
- `usp_DispatcherCompletePass` clamps `@RetentionDays` to 1-3650; C# rejects `Platform:Dispatcher` values out of range before the pass (`DispatcherSettings.Validate`).
- `usp_IsLoaderRunning @LoaderName`: app-lock names compare binary — pass exactly the string the host gives `usp_TryAcquireLoaderLock` and check it equals `LoaderInfo.Name` for all 23. It reports 0 for a lock held by the CALLING session, so the dispatcher must never take a loader lock.
- Errors: 51001-51005 `usp_RequestLoaderRun`; 51010 RecordSlot type; 51011/51012 CompleteRequest; 51013 trigger (dooms the caller's transaction); 51014 RecordLaunch on a row that is not claimed-and-unrecorded (not claimed, already recorded, or killed); 51015 RecordLaunch with `@Succeeded` NULL; 51090 seed.
- No caller transaction around RecordSlot / RequestLoaderRun (spec A.14). Never put `LoaderId` in an UPDATE's SET list on `core.LoaderSchedule` (trigger refuses it) — matters for Plan 5's switch script.
- Watchdog (Plan 3) reads core.DispatcherPass / core.LoaderRunRequest with inline SELECTs (SqlDispatcherWatchRepository): status ids 1-4, RunRequestType.Code, LoaderInfo.Name, SlotPlanner.MissedDetail as a parameter. A rename in 010 must update SqlDispatcherWatchRepositoryContractTests.

## Follow-ups (not in this PR)

- `sql/Core/002` uses `IF EXISTS DROP` + `CREATE` for `core.usp_BeginLoaderRun` / `usp_BeginLoadLog` / `usp_CompleteLoaderRun`, but production's versions differ (they write `core.LoaderRun_Summary`). Re-running 002 on prod would replace them and blind the watchdog with nothing failing. Capture prod's bodies (read-only) and guard 002 the way 005 is now guarded.
- `scripts\Test-SqlParses.ps1 -Path <folder>` throws ("property 'Count' cannot be found") when the folder holds exactly one .sql file (strict mode, single object); wrap the file list in @().
- core.LoaderRunRequest is never purged and the watchdog's snapshot query scans it each pass (no unfiltered index on StartedAt/KilledAt); fine at ~40k rows/year, add an index or a retention purge later.
