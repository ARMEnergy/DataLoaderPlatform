# Loader Dispatcher — plan index

**Spec:** `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md` (Part A, the changes agreed on 2026-11-27, overrides Part B).
**Branch:** `feature/loader-dispatcher` (from `master`). One PR delivers all five plans (owner decision); each plan leaves the build green and its tests passing on its own.
**Lane:** full (schema + host flow + watchdog contract). Reviewer and tester gates after each plan.

| # | Plan | Delivers | Depends on | Status |
|---|---|---|---|---|
| 1 | `2026-11-27-loader-dispatcher-01-sql.md` | 009 prod baseline, 005 guard, 007/008 signals, 010 dispatcher objects + rollback-only tests, 011 seed, C# SQL pins | — | Written |
| 2 | `2026-11-27-loader-dispatcher-02-dispatcher.md` | `--dispatch` mode: settings, Cronos slot planner (DST rules A.7), SQL store, process launcher (`DLP_SCHEDULED_AT`), Task Scheduler source (A.6), run-deadline kill (A.4), `Dispatcher.cmd` template branch, `Generate-Launchers.ps1`, acceptance test 1 procedure | 1 | To write |
| 3 | `2026-11-27-loader-dispatcher-03-watchdog.md` | `DISPATCHER_SILENT` / `DISPATCH_FAILED`: repository reads, evaluator, mapper keys + `SelfHealed`/`AgedOutUnresolved` hints, opt-in gating (Enabled AND ≥1 pass), degraded code | 1 | To write |
| 4 | `2026-11-27-loader-dispatcher-04-scheduled-time.md` | Host reads `DLP_SCHEDULED_AT` into `LoaderRunContext`; ICE `FullVersionCheckHoursCentral`, IHS `RunHoursCST` and `RunHour` hot keys use it (A.5) | 2 | To write |
| 5 | `2026-11-27-loader-dispatcher-05-cutover.md` | `Platform:RunDeadlineMinutes` for all 23 loaders (from 90-day run history, read-only), `Switch-LoadersToDispatcher.ps1` (flip-then-disable, A.3) with `-SelfTest`, `\DLP\Dispatcher` task XML (restart-on-failure, A.8), `sql/Core/checks/dispatcher_slots_last_24h.sql`, `docs/runbooks/loader-dispatcher.md`, CLAUDE.md updates, DbaAgent interface note (column renames, heartbeat check) | 1-4 | To write |

Plans 2-5 are written in full (same format as Plan 1) before each is executed, against the code as it stands after the previous plan.

## Rollout (owner)
1. SQL on DEV, tests pass; SQL on PROD (Plan 1, Task 9).
2. Release with `--dispatch`, the watchdog signals, scheduled time, and run deadlines (`scripts\Release.ps1`).
3. Create `\DLP\Dispatcher` from the repo XML. It handles OnDemand requests only while every source is 1.
4. At least one clean day, then the cutover window: `Switch-LoadersToDispatcher.ps1 -DryRun`, review, `-Apply`.
5. DbaAgent switches `RERUN_LOADER` to `core.usp_RequestLoaderRun`.

## Follow-ups found during Plan 1 (not in this PR)

- `sql/Core/002` uses `IF EXISTS DROP` + `CREATE` for `core.usp_BeginLoaderRun` / `usp_BeginLoadLog` / `usp_CompleteLoaderRun`, but production's versions differ (they write `core.LoaderRun_Summary`). Re-running 002 on prod would replace them and blind the watchdog with nothing failing. Capture prod's bodies (read-only) and guard 002 the way 005 is now guarded.
