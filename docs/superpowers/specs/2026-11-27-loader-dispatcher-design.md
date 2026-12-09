# Loader dispatcher: reruns and schedules from the database

Date: 2026-11-27. Requested by the DbaAgent owner. Reviewed with the DLP owner on 2026-11-27.
AI-drafted; a person reviews the code before anyone relies on it.

This file is the requirements document as received (Part B, unchanged), preceded by the changes agreed during review
(Part A). **Where Part A and Part B disagree, Part A wins.**

---

## Part A: changes agreed on 2026-11-27

### A.1 Times are US Central everywhere
- Every new column, setting, environment variable and document uses US Central time.
- Columns are `datetimeoffset(0)` holding the Central offset (`-06:00` CST, `-05:00` CDT), set with
  `SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'`. The offset keeps the repeated 01:00-02:00 hour on the
  fall-back day unambiguous; SQL Server compares and indexes `datetimeoffset` by the instant, so ordering is correct.
- Names lose the `Utc` suffix: `DueAt`, `RequestedAt`, `StartedAt`, `ScheduleSourceChangedAt`, `ModifiedAt`,
  `DispatcherPass.StartedAt` / `CompletedAt`.
- Existing tables (`core.LoaderRun`, `core.LoadLog`, `core.WatchdogPass`, `core.WatchdogFinding`) keep their current
  conventions. Converting them is a separate change.
- DbaAgent's precondition queries must use the new column names (section 9 of Part B).

### A.2 Cron lines mean a fixed Central wall clock
`30 21 * * 1-5` means 21:30 Central all year. Twelve `\DLP\` tasks stored their triggers with a fixed `-06:00` offset
and so fired one hour later (Central) during daylight saving time; that drift ends at the cutover. Example: ICE's
21:30 run fired at 22:30 CDT in summer and missed its 21:00-hour full version check.

### A.3 Cutover order: flip first, then disable
`Switch-LoadersToDispatcher.ps1 -Apply` sets `ScheduleSourceId = 2` **first** and disables the task **second**. The
reverse order lost a slot: the trigger stamps `ScheduleSourceChangedAt` at the flip, and slots before it are never
caught up. With flip-first, a slot between the two steps may be started by both; the loader lock makes the second one
exit 0 (overlap skip).

### A.4 The dispatcher force-stops overrunning loaders it started
Task Scheduler's time limit no longer applies to a loader the dispatcher starts, and `Platform:RunDeadlineMinutes`
only asks the loader to stop. The dispatcher records the started process id and its creation time on the request.
Each pass, a loader that is still running past its run deadline plus `Platform:AdditionalProcessesTimeoutSeconds`
(the post-run chain `core.usp_RunAdditionalProcesses`, which runs AFTER the deadline on the operator token; default
1800 s, ≤ 0 counts as 0) plus `Platform:Dispatcher:KillGraceMinutes` (default 15) is killed with its whole process
tree. That kill time is fixed at launch (`core.LoaderRunRequest.KillAfterAt`). The creation time is compared first,
so a reused process id is never killed. A loader with no run deadline is never killed. A run that could not be
killed within 2 hours of its kill time (`DispatcherRunner.KillRetryWindow`) is no longer re-checked; the watchdog's
STUCK check reports it.

### A.5 Scheduled time is passed to the loader
The dispatcher sets `DLP_SCHEDULED_AT` (Central, ISO 8601 with offset) on the child process. The launcher passes it
through unchanged. The host exposes it as the run's scheduled time, falling back to "now" when it is not set
(manual run, Task Scheduler, on-demand request). Loaders that decide from the clock use it: ICE
(`FullVersionCheckHoursCentral`), IHSPointLogic (`RunHoursCST`) and the `RunHour` hot-key strategy. A catch-up run
therefore does the work of the slot it replaces.

Every launch also carries `DLP_REQUEST_ID`; a launch with no slot (an OnDemand request) carries
`DLP_REQUEST_TYPE=OnDemand` instead of `DLP_SCHEDULED_AT` (added 2026-11-29). The host sets
`LoaderRunContext.IsOnDemandRequest` only when the type is exactly `OnDemand`, the request id is a positive number,
no slot is set and the run has one loader; anything else is ignored with a warning, so a leaked variable cannot
switch ordinary runs to the on-demand behaviour. Loaders use it to do the full work a rerun asks for (owner
decision: an on-demand IHSPointLogic run is to run every enabled endpoint, and ICE the full version check).

### A.6 Task Scheduler source checks the task's state
For a loader still on source 1, the dispatcher reads the task's state through the Task Scheduler API before
starting it: `Running` → Skipped "task busy". After `Run`, it confirms the task's last run time moved within 30
seconds: yes → Started "task accepted", no → Failed "not accepted".

### A.7 Daylight saving rules (Cronos defaults)
- Fall-back day, non-interval line in the repeated hour (`30 1 * * *`): runs once, at the first 01:30.
- Fall-back day, interval line (`*/30 * * * *`): runs in both copies of the hour.
- Spring-forward day, a time in the skipped hour (`30 2 * * *`): runs once, at 03:00.

Acceptance test 10 is extended with the 01:30 fall-back case and the interval case.

Verified with Cronos 0.8.4 (2026-11-27): an hour field with a **range or step** behaves like an interval line, so it
fires in both copies of the repeated hour. Two seeded loaders are affected on the fall-back day: EvolutionMarkets
(`0 0-2 * * *`) and IHSPointLogic (`0 1-23/2 * * *`) each run at 01:00 CDT **and** 01:00 CST, an hour apart. That
is one extra run each, once a year. It is harmless, because the loader lock prevents overlap, and the two slots fold
into one run if both are due in the same pass. Lines that list single hours (`0 5,17,19,20 * * 1-5`) or name one
hour (`30 1 * * *`) run once. Pinned by `SlotPlannerTests.FallBack_*`.

### A.8 Alerting on a stopped dispatcher
- DbaAgent checks the dispatcher heartbeat (`MAX(core.DispatcherPass.StartedAt)`) every 5-10 minutes from its own
  schedule (DbaAgent repo).
- `DISPATCHER_SILENT` stays as the second line of defence.
- `\DLP\Dispatcher` gets "restart on failure" (every 1 minute, 3 attempts).

### A.9 Watchdog signals: 007 is changed
- `CK_WatchdogFinding_Signal` gains `DISPATCHER_SILENT` and `DISPATCH_FAILED`, in 007's `CREATE TABLE` and in a
  re-runnable block in 007 that re-applies the constraint on an existing table.
- `DISPATCH_FAILED` closes like `FAILED`: `SelfHealed` when a later request for the same loader was Started (hint from
  the caller), otherwise `AgedOutUnresolved`. `DISPATCHER_SILENT` closes `NotDetected`.
- 007 and 008 carry the **same** `core.usp_RecordWatchdogPass` body, so running either script, in any order, leaves the
  same procedure. A test keeps them identical.

### A.10 Prod-only objects are captured in the repo
`core.LoaderInfo`, `core.AdditionalProcesses`, `core.AdditionalProcesses_Log`, `core.LoaderRun_Summary`,
`core.LoaderRun.LoaderRunId` and the real `core.usp_RunAdditionalProcesses` exist in production but were never in the
repo. `sql/Core/009_CaptureProdBaseline.sql` creates them when missing (a no-op on production). `005` is changed to
create a stub only when the procedure is missing, so re-running it can never replace production's real body.
The dispatcher migration is therefore `010`, the seed `011`.

### A.11 Facts established from production (read-only, 2026-11-27)
- All 23 `\DLP\` loader tasks and `\DLP\Watchdog` run as the same account (`ARM\sqltask_svc`, stored password,
  highest privileges). `\DLP\Dispatcher` copies `\DLP\Watchdog`'s principal and settings.
- The only task with extra actions was ICE (seven `sqlcmd` steps). The owner moved them to
  `core.AdditionalProcesses` (Ids 26-32, LoaderId 8) and removed them from the task on 2026-11-27.
  `\DLP\IHS PointLogic` never had a second action: its merge was already in `core.AdditionalProcesses` (Id 14).
- No task has "run as soon as possible after a missed start"; catch-up is new behaviour.
- Most tasks use the default 72-hour time limit. ICE 7 days; IHS 1 day (1 hour on its trigger); NGX 1 hour with
  `StopExisting` (4 hours on its 05:06 trigger). NGX's "stop the old run" becomes "skip while running" (owner approved).
- Repeating triggers include their end time (Criterion's last run is 20:00).
- StormVista's task also redirected output to `task_output.log`; nothing uses it and the dispatcher drops it.

### A.12 Cron lines (Central) for the seed

| Loader | Task | Cron lines |
|---|---|---|
| AGSI | `\DLP\AGSI` | `0 12 * * *`, `30 15 * * *` |
| Argus | `\DLP\Argus` | `5 16 * * 1-5`, `30 19 * * 1-5` |
| CME | `\DLP\CME` | `23 0 * * *` |
| Criterion | `\DLP\Criterion` | `0 5-20 * * *` |
| CWG | `\DLP\CWG` | `10 5 * * 0-5`, `0 7 * * 0-5`, `1 12 * * 0-5` |
| EIA | `\DLP\EIA` | `30 22 * * *` |
| EnergyAspects | `\DLP\Energy Aspects` | `0 6 * * *` |
| EOX | `\DLP\EOX` | `10 10,12,14,16,20 * * 1-5` |
| EvolutionMarkets | `\DLP\Evolution Markets` | `0 14-23 * * *`, `0 0-2 * * *` |
| Genscape | `\DLP\Genscape` | `10 8 * * *` |
| ICE | `\DLP\ICE` | `3,33 15-19 * * 1-5`, `3 20 * * 1-5`, `30 21 * * 1-5` |
| IHSPointLogic | `\DLP\IHS PointLogic` | `0 1-23/2 * * *` |
| IIR | `\DLP\IIR` | `0 18 * * *` |
| Marex | `\DLP\Marex` | `0 21 * * *` |
| ModernCommodities | `\DLP\Modern Commodities` | `0 20 * * *` |
| NGI | `\DLP\NGI` | `15 19 * * *`, `0 17 1-5 * *` |
| NGX | `\DLP\NGX` | `6 5 * * 1-5`, `0 19 * * 1-5` |
| NUCORE | `\DLP\NUCORE` | `3 6 * * *` |
| OilX | `\DLP\OilX` | `10 5 * * *` |
| OPIS | `\DLP\OPIS` | `5 17 * * 1-5`, `35 19 * * 1-5` |
| Platts | `\DLP\Platts` | `0 5,17,19,20 * * 1-5` (owner decision; replaces the old 04/19/20 and days-1-5 17:00 triggers) |
| StormVista | `\DLP\Storm Vista` | `10 6 * * *` |
| Vulcan | `\DLP\Vulcan` | `5 6 * * *` |

### A.13 Error numbers
`THROW` numbers 51000-51099 belong to the dispatcher objects (`sql/Core/010`, `011`). 51900-51999 are reserved
for its rollback-only test script.

### A.14 No caller transaction around a slot or a request
Part B §4.2 step 2 says "do the read and the insert for one loader in one transaction". Instead, the unique indexes
are the arbiter: `core.usp_DispatcherRecordSlot` and `core.usp_RequestLoaderRun` each retry once on a duplicate key
and must be called **outside** a transaction (never under SNAPSHOT isolation; both set `XACT_ABORT OFF` for their own
scope). The dispatcher is single-instance (app lock), so its own read-then-record cannot race itself; a concurrent
on-demand request is caught by `UX_LoaderRunRequest_OneQueued` and the slot is recorded as "covered". DbaAgent's
executor must not wrap `usp_RequestLoaderRun` in a transaction either.

### A.15 How the dispatcher starts a loader (replaces Part B §4.3's first bullet)
`Process.Start` with `UseShellExecute = false` makes the child inherit the dispatcher's standard handles, which are
`Log\Dispatcher.log` (the launcher's `>>` redirect). A loader runs for minutes to hours, so `Dispatcher.log` would
stay open almost permanently and `Rotate-Logs.ps1` could never rotate it. The dispatcher therefore calls Win32
`CreateProcessW` directly: `cmd.exe /c "<PlatformRoot>\<Name>.cmd"`, **no inherited handles**, `CREATE_NO_WINDOW`,
its own environment block (adds `DLP_SCHEDULED_AT`), and `CREATE_BREAKAWAY_FROM_JOB` so the loader leaves the
`\DLP\Dispatcher` task's job object (falls back without it when the job forbids breakaway; Detail records which).
The process's creation time is read from its handle before the handle is closed (spec A.4 kill check).
Acceptance test 1 (child survives) still runs, now as a confirmation.
Result (2026-11-27): Task Scheduler's job forbids breakaway, so the loader starts inside it. It still survives both
the task's normal exit and its time-limit termination, and the task returns to `Ready` while the loader runs. So
"inside the dispatcher's job" is normal: it is noted in Detail and is not an error. See the plan index for details;
production confirms it with a one-loader canary (Plan 5).
Production (2026-12-05 to 2026-12-08): on `ARMH-OPSDB01` the `\DLP\Dispatcher` task's process is in **no job
object**, so every launch records Detail `pid <n> (no job)` and the loader is simply its own process. The OPIS
canary and the next ten scheduled runs (OPIS, ModernCommodities, Marex, GridStatusIO, Vulcan, Genscape) all ran
to completion under `ARM\sqltask_svc`. "no job" is normal too.

---

## Part B: requirements as received

# DLP task: a database-driven loader dispatcher (reruns and schedules, one cutover)

Date: 2026-11-27. Target repo: DataLoaderPlatform. Requested by the DbaAgent owner.
Status: approved design, to implement in DLP. AI-drafted; a person reviews the code before anyone relies on it.
Follow DLP's CLAUDE.md throughout. In particular, never write to `ARMH-OPSDB01`. When a step needs PROD (a migration, a
grant, a scheduled task, a read of task triggers that needs elevation), stop and give the owner the exact command.

## 1. Why

- **Reruns today.** DbaAgent's `RERUN_LOADER` action was going to run `schtasks /run` from a SQL Agent CmdExec job under a
  proxy. A proxy needs a Windows credential with its password stored in SQL Server. The action jobs are now owned by the
  SQL login `DBExecutor`, which cannot be a proxy credential, and the owner doesn't want a stored Windows password.
- **The idea.** DbaAgent only *records* that a loader should run. A DLP process that already runs under DLP's own Windows
  account picks the request up and starts the loader.
- **Schedules too.** The same process also takes over the normal schedules, replacing the `\DLP\` Task Scheduler triggers
  for all 23 loaders in one cutover. Schedules then live in a table: visible in SSMS, changed without a deploy, readable by
  the Watchdog and DbaAgent.

## 2. Decisions already made (don't re-open without the owner)

| Topic | Decision |
| --- | --- |
| Scope | Both at once (owner decision, 2026-11-27): one PR delivers on-demand runs **and** schedules, and all 23 loaders move off Task Scheduler together in one owner change window (section 6). Source `TaskScheduler` stays in the design only as the rollback path and for any loader the owner holds back. |
| Where | All new tables and procedures in `DataLoaderPlatform`, schema `core`. |
| Loader key | `LoaderId int`, foreign key to `core.LoaderInfo.Id`. (`LoaderInfo.Name` is unique since 2026-11-27, constraint `UK_LoaderInfo_Name`.) Note: DLP's code and logs call the loader's *name* string "LoaderId" (`core.LoadLog.LoaderId`, `DataLoader:<name>` lock). In the new tables `LoaderId` is the int. Name things so the two can't be confused in code. |
| Normalization | Lookup tables for request type, request status and schedule source; one row per cron line; nothing stored that can be derived (no NextDue / LastDispatched columns). |
| Every start is a request | Scheduled, catch-up and on-demand starts all become rows in `core.LoaderRunRequest`. The dispatcher only ever starts `Queued` requests. |
| Launch | The dispatcher starts each loader as its **own process** and exits within seconds. It never loads data itself. |
| What it starts | Source `Dispatcher` (every loader after the cutover): `<PlatformRoot>\<Name>.cmd`. Source `TaskScheduler` (before the cutover, after a rollback, or a held-back loader): `schtasks /run /tn <TaskName>`, so the whole task runs, including extra actions such as the IHS merge. |
| Schedule format | Standard 5-field cron, evaluated in US Central time (`Central Standard Time`), with the Cronos library. A loader can have several cron lines. |
| Missed starts | If a slot was missed (dispatcher down, server reboot): run **once** if the latest missed slot is within the loader's `CatchUpMinutes` (default 120); otherwise record it as skipped. Several missed slots still mean one run. |
| Parallelism | Unchanged: DLP's lock `DataLoader:<name>` is per loader, so different loaders run in parallel and the same loader never runs twice at once. |

## 3. Database objects (new migration, next number in `sql/Core/`, e.g. `009_CreateLoaderDispatcher.sql`)

Additive and re-runnable, like 005-008. `USE DataLoaderPlatform;` then `GO` first. Don't change 001-008.

### 3.1 Lookup tables (seeded by the migration; ids are fixed and referenced by code)

```
core.RunRequestType    (RunRequestTypeId tinyint PK, Code varchar(20) NOT NULL UNIQUE, Description varchar(200) NOT NULL)
    1 Scheduled   a cron slot came due on time
    2 CatchUp     a missed slot run late, within CatchUpMinutes
    3 OnDemand    requested through core.usp_RequestLoaderRun (DbaAgent RERUN_LOADER, or a person)

core.RunRequestStatus  (RunRequestStatusId tinyint PK, Code varchar(20) NOT NULL UNIQUE, Description varchar(200) NOT NULL)
    1 Queued      waiting for the dispatcher
    2 Started     the dispatcher started it (process or task); NOT a statement that the load worked
    3 Skipped     not started, with the reason in Detail (already running, covered by another request, missed outside the grace window)
    4 Failed      the dispatcher tried to start it and could not

core.ScheduleSource    (ScheduleSourceId tinyint PK, Code varchar(20) NOT NULL UNIQUE, Description varchar(200) NOT NULL)
    1 TaskScheduler   the \DLP\ task's own trigger runs it; the dispatcher only handles OnDemand requests, via schtasks /run
    2 Dispatcher      the dispatcher runs it from core.LoaderScheduleCron, via <Name>.cmd
```

### 3.2 `core.LoaderSchedule` (one row per schedulable loader)

| Column | Type | Notes |
| --- | --- | --- |
| `LoaderId` | int NOT NULL, PK, FK `core.LoaderInfo(Id)` | |
| `ScheduleSourceId` | tinyint NOT NULL, FK `core.ScheduleSource` | default 1 |
| `ScheduleSourceChangedAtUtc` | datetime2(0) NOT NULL | default `SYSUTCDATETIME()`; an AFTER UPDATE trigger sets it whenever `ScheduleSourceId` changes, however the update is made. The dispatcher never catches up slots before it (prevents a backlog the first time a loader moves) |
| `TaskName` | nvarchar(260) NULL | `\DLP\...`; required while `ScheduleSourceId = 1`. CHECK: `LIKE N'\DLP\%'` and only letters, digits, space, `_`, `-` after the prefix. Kept as the rollback path; dropped two clean weeks after the cutover (section 6). |
| `CatchUpMinutes` | int NOT NULL | default 120, CHECK 0-1440 |
| `IsEnabled` | bit NOT NULL | default 1. 0 = the dispatcher ignores the loader and `usp_RequestLoaderRun` refuses it |
| `ModifiedBy` | sysname NOT NULL | default `SUSER_SNAME()` |
| `ModifiedAtUtc` | datetime2(0) NOT NULL | default `SYSUTCDATETIME()` |

CHECK: `ScheduleSourceId <> 1 OR TaskName IS NOT NULL`.

### 3.3 `core.LoaderScheduleCron` (one row per cron line)

| Column | Type | Notes |
| --- | --- | --- |
| `LoaderScheduleCronId` | int IDENTITY PK | |
| `LoaderId` | int NOT NULL, FK `core.LoaderSchedule(LoaderId)` | |
| `CronExpression` | varchar(100) NOT NULL | 5-field cron, Central time. Validated by the dispatcher (an invalid line is a `MISCONFIGURED`-style finding, never a crash) |

UNIQUE (`LoaderId`, `CronExpression`).

### 3.4 `core.LoaderRunRequest` (every start, whatever the reason)

| Column | Type | Notes |
| --- | --- | --- |
| `RequestId` | bigint IDENTITY PK | |
| `LoaderId` | int NOT NULL, FK `core.LoaderInfo(Id)` | |
| `RunRequestTypeId` | tinyint NOT NULL, FK | |
| `RunRequestStatusId` | tinyint NOT NULL, FK | default 1 |
| `DueAtUtc` | datetime2(0) NULL | the cron slot for Scheduled / CatchUp (and the Skipped "missed" rows); NULL for OnDemand |
| `Reason` | nvarchar(1000) NULL | free text from the requester |
| `RequestedBy` | sysname NOT NULL | `SUSER_SNAME()` for OnDemand (e.g. `DBExecutor`); `N'Dispatcher'` for rows the dispatcher creates |
| `RequestedAtUtc` | datetime2(0) NOT NULL | default `SYSUTCDATETIME()` |
| `ProposalId` | bigint NULL | DbaAgent's `DBAdmin.action.Proposal.ProposalId`; no FK (other database) |
| `StartedAtUtc` | datetime2(0) NULL | when it was started, skipped or failed |
| `Detail` | nvarchar(2000) NULL | process id or `schtasks` output; the skip or failure reason |

Indexes:
- UNIQUE filtered (`LoaderId`, `DueAtUtc`) WHERE `DueAtUtc IS NOT NULL`: a slot is handled at most once, even if the
  dispatcher crashes and retries.
- UNIQUE filtered (`LoaderId`) WHERE `RunRequestStatusId = 1`: at most one Queued request per loader.
- (`RunRequestStatusId`, `RequestedAtUtc`) for the dispatcher's queue read; (`LoaderId`, `RequestedAtUtc` DESC) for history.

### 3.5 `core.DispatcherPass` (heartbeat, one row per dispatcher run)

`PassId` bigint IDENTITY PK, `StartedAtUtc`, `CompletedAtUtc` NULL, `HostName`, `AppVersion` (the release folder, like
`core.WatchdogPass`), `RequestsCreated` int, `Started` int, `Skipped` int, `Failed` int, `ErrorText` nvarchar(2000) NULL.
Purge rows older than 30 days in the dispatcher itself (one DELETE per pass, bounded with TOP).

### 3.6 `core.usp_RequestLoaderRun` (the only way in for other systems)

```
core.usp_RequestLoaderRun
    @LoaderName nvarchar(150) = NULL,   -- exact name (binary compare, same length), as DbaAgent proposes it
    @LoaderId   int           = NULL,   -- or the id; exactly one of the two
    @Reason     nvarchar(1000) = NULL,
    @ProposalId bigint        = NULL    -- if NULL, read CAST(SESSION_CONTEXT(N'DbaAgent.ProposalId') AS bigint)
```
- Resolve the loader; refuse (THROW, DLP's error-number range) if it's unknown, has no `LoaderSchedule` row, or the row is
  disabled.
- Refuse if the loader already has a Queued request (catch the filtered-unique violation and raise a clear error).
- Insert `RunRequestTypeId = 3`, Queued, `RequestedBy = SUSER_SNAME()`. Return the new row (one result set).
- Does **not** check whether the loader is running (the dispatcher does, and DbaAgent's precondition does).
- Grants are not in this migration. DbaAgent's `action/90_permissions.sql` grants EXECUTE on it to `DBExecutor`.
  `DBAgent` reads the tables through its existing `db_datareader`.

### 3.7 Seed data (separate script, insert-if-missing, owner reviews before PROD)

- `core.LoaderSchedule` for the 23 production loaders, all `ScheduleSourceId = 1`, with `TaskName` from this list
  (checked against `schtasks` on 2026-11-13; five names contain a space):
  AGSI `\DLP\AGSI`, Argus `\DLP\Argus`, CME `\DLP\CME`, Criterion `\DLP\Criterion`, CWG `\DLP\CWG`, EIA `\DLP\EIA`,
  EnergyAspects `\DLP\Energy Aspects`, EOX `\DLP\EOX`, EvolutionMarkets `\DLP\Evolution Markets`, Genscape `\DLP\Genscape`,
  ICE `\DLP\ICE`, IHSPointLogic `\DLP\IHS PointLogic`, IIR `\DLP\IIR`, Marex `\DLP\Marex`,
  ModernCommodities `\DLP\Modern Commodities`, NGI `\DLP\NGI`, NGX `\DLP\NGX`, NUCORE `\DLP\NUCORE`, OilX `\DLP\OilX`,
  OPIS `\DLP\OPIS`, Platts `\DLP\Platts`, StormVista `\DLP\Storm Vista`, Vulcan `\DLP\Vulcan`.
  Look up `LoaderId` from `core.LoaderInfo` by name. No rows for GridStatusIO, PJM or MISO (R&D / build-only).
- `core.LoaderScheduleCron`: translate each task's current triggers (`schtasks /query /tn "<task>" /xml`, read-only) into
  cron lines, Central time. Put the trigger-to-cron table in the PR description so the owner can check each one. They are
  stored by the seed and used from the cutover on (section 6).

## 4. The dispatcher (`DataLoader.Host.exe --dispatch`)

### 4.1 Wiring
- New mode in `HostArguments` / `Program.cs`, alongside `--watchdog`. It never runs loaders in-process and never takes a
  loader lock.
- `Dispatcher.cmd` generated from `scripts\templates\Launcher.cmd.template` like `Watchdog.cmd` (it reads `current.txt`, logs
  to `Log\Dispatcher.log`). Update `Generate-Launchers.ps1` accordingly.
- Add the Cronos package (pin a current stable version) to `DataLoader.Core`.
- Settings under `Platform:Dispatcher` (defaults in code, keys in `appsettings.json`): `Enabled` (true),
  `OnTimeToleranceMinutes` (10), `MaxStartsPerPass` (10), `PassRetentionDays` (30). `TimeZoneId` is fixed to
  `Central Standard Time` in code (not a setting).

### 4.2 Each pass
1. **One at a time.** Take app lock `DataLoader:Dispatcher` (Session, timeout 0) on the platform connection. If it's taken,
   log one line and exit 0 without writing a pass. Insert the `core.DispatcherPass` row.
2. **Turn due cron slots into requests**, for each `LoaderSchedule` row with `IsEnabled = 1` and `ScheduleSourceId = 2`:
   - `since` = the latest `DueAtUtc` among this loader's requests, or `ScheduleSourceChangedAtUtc` if later or if none.
   - Slots = every occurrence of every cron line in (`since`, now], computed in Central time and converted to UTC.
   - No slots: nothing. Otherwise take the **latest** slot `L`, and `missed` = the number of slots before it:
     - now - `L` <= `OnTimeToleranceMinutes`: insert **Scheduled**, `DueAtUtc = L`, Queued.
     - else now - `L` <= `CatchUpMinutes`: insert **CatchUp**, `DueAtUtc = L`, Queued.
     - else: insert a **Skipped** row, `DueAtUtc = L`, Detail "missed, outside the grace window".
     - Put `missed` in Detail when it's above 0 ("2 earlier slots folded into this one").
   - If the loader already has a Queued request (e.g. an OnDemand one), don't queue a second: insert the slot as **Skipped**,
     Detail "covered by request <id>".
   - Do the read and the insert for one loader in one transaction. The unique (`LoaderId`, `DueAtUtc`) index makes a retry
     harmless: treat its violation as "already handled".
   - An invalid cron line: skip that line, count it in the pass `ErrorText`, keep going.
3. **Start Queued requests**, oldest first, at most `MaxStartsPerPass`:
   - The loader is running (`APPLOCK_TEST('public', 'DataLoader:<name>', 'Exclusive', 'Session')` = 0, never acquiring it,
     the same check DbaAgent's `usp_ProbeLoaderLock` uses): mark **Skipped**, Detail "already running".
   - `ScheduleSourceId = 1`: validate `TaskName` again (`^\\DLP\\[A-Za-z0-9 _-]+\z`, case-sensitive), run
     `schtasks.exe /run /tn "<TaskName>"`, capture exit code and output. Exit 0 = **Started**, else **Failed**.
   - `ScheduleSourceId = 2`: start `<PlatformRoot>\<Name>.cmd` as a separate process that outlives the dispatcher (see 4.3).
     **Started** with the process id in Detail, or **Failed** with the exception message.
   - Set `StartedAtUtc` either way. Never retry a Failed request automatically.
4. **Close the pass**: counts, `ErrorText`, `CompletedAtUtc`; purge old passes. Exit 1 if the pass had errors (failed starts,
   invalid cron, a DB error), else 0.

### 4.3 Starting a process that outlives the dispatcher (verify first)
- Don't redirect the child's stdout/stderr (the launcher writes its own log), `UseShellExecute = false`, `CreateNoWindow = true`,
  don't wait for it.
- **Risk to test before anything else:** Task Scheduler may place a task's processes in a job object and end children when
  the task ends or hits its time limit. The first acceptance test (section 8) proves that a loader started by the
  dispatcher keeps running after `\DLP\Dispatcher` finishes, and after it is ended by its time limit. If children die, start
  loaders outside the task's process tree instead (for example `Win32_Process.Create` through CIM) and document why.

## 5. Watchdog changes
- Two new signals (constants next to `DataVolume` in `WatchdogModels.cs`), active only when `Platform:Dispatcher:Enabled`
  **and** at least one `core.DispatcherPass` row exists. Config goes live with each release, and the release ships before
  `\DLP\Dispatcher` is created, so without the second condition `DISPATCHER_SILENT` would fire from the first Watchdog pass
  after the release until the task exists. Creating the task is what switches the signals on; no second release needed.
  - **`DISPATCHER_SILENT`** (Warning): no completed `core.DispatcherPass` in the last 15 minutes, or the oldest Queued
    request is older than 15 minutes. Key: one finding at a time; resolves when passes resume and the queue drains.
  - **`DISPATCH_FAILED`** (Warning): a request with status Failed in the reporting window. Key per RequestId. Summary names
    the loader, the request type and the Detail.
- Persist them through the existing findings sink, so DbaAgent's WATCHDOG rule and brief see them.
- The existing `OVERDUE` check keeps working unchanged (it reads runs, not schedules). Deriving `MaxGapHours` /
  `SkipWeekends` from the cron lines is a follow-up after the cutover, not part of this task.

## 6. The cutover: all 23 loaders off Task Scheduler at once
Everything below is delivered in this PR. The owner runs the cutover on PROD in one change window.

**Before the window (part of the PR, each item listed in the PR description for the owner to check):**
1. **Every task's extra actions.** Read every `\DLP\` loader task's actions (`schtasks /query /xml`, read-only) and list any
   action besides `<Loader>.cmd`. Move each into DLP's post-run hook (`core.AdditionalProcesses` /
   `core.usp_RunAdditionalProcesses`). Known case: `\DLP\IHS PointLogic` action 2, `sqlcmd ... exec
   [Mako].[dlp].[merge_ihs_pointlogic]`. The hook runs before the run row closes and logs and swallows its errors: state for
   each moved action whether that's acceptable, or make its failure visible (for example a row the Watchdog can read).
   A loader whose extras can't move safely is **held back**: it stays on source 1 and the cutover skips it.
2. **A run deadline for every loader.** Task Scheduler's time limit no longer applies once the dispatcher starts a loader.
   Set `Platform:RunDeadlineMinutes` per loader from its slowest successful run in the last 90 days plus a margin (the
   method used for IHSPointLogic's 50 min), and stay under its shortest gap between slots. Put the table in the PR.
3. **Cron lines for every loader**, checked against the triggers (section 3.7). Odd minutes such as 03:03 or 16:05 are kept
   as they are; the dispatcher starts them in the 5-minute pass that follows.
4. **Owner script `scripts\Switch-LoadersToDispatcher.ps1`:**
   - `-DryRun` (default): prints, for every loader with a schedule row, the `schtasks /change /tn "<task>" /disable` command
     and the SQL that sets `ScheduleSourceId = 2`, plus the held-back loaders and why. Writes nothing.
   - `-Apply`: for each loader, disable its task, then flip its source (a slot that falls between the two is picked up as
     CatchUp). Stops at the first error and prints what it changed so far. Leaves `\DLP\Watchdog` and `\DLP\Dispatcher` alone.
   - `-Rollback`: re-enables every disabled loader task and sets every source back to 1. `-Loader <Name>` limits any mode to
     one loader (rollback of a single loader).
   - It never runs against PROD unless the owner runs it without `-DryRun`.

**The window (owner):**
- Pick a quiet time (not before the morning loads). Confirm `\DLP\Dispatcher` has run cleanly for at least a day handling
  OnDemand requests, then run `-DryRun`, review, run `-Apply`.

**After the window:**
- Check query in the repo (`sql/Core/checks/dispatcher_slots_last_24h.sql`, read-only): every cron slot of every source-2
  loader in the last 24 h has a Started (or explained Skipped) request, and every Started request has a `core.LoaderRun`
  for that loader soon after. The owner runs it daily for the first week.
- After two clean weeks: a follow-up change drops `LoaderSchedule.TaskName` and its CHECKs, and the owner deletes the old
  `\DLP\` loader tasks. Until then `-Rollback` can put everything back in minutes.

**What changes in risk:** after the cutover the dispatcher is the only thing starting loaders. If `\DLP\Dispatcher` stops,
nothing loads: `DISPATCHER_SILENT` must work before the window (test 15), and catch-up covers outages up to
`CatchUpMinutes`.

## 7. Server setup (the owner does this; give exact commands)
- Task `\DLP\Dispatcher`: action `cmd.exe /C "%DataLoaderPlatform%\Dispatcher.cmd"`, trigger every 5 minutes indefinitely,
  `MultipleInstancesPolicy IgnoreNew`, `ExecutionTimeLimit PT10M`, same run-as account and options as `\DLP\Watchdog`.
  Provide the XML (`schtasks /create /xml`) in the repo.
- Turn it on only after the migration, the seed and a release containing `--dispatch` are live.

## 8. Acceptance tests
Run per DLP's test policy (in-memory and integration tests on DEV / local SQL; never against PROD).
1. **Child survives**: a loader started by a dispatcher running as a scheduled task keeps running after the dispatcher exits,
   and after the dispatcher task is ended by its time limit (manual test on a non-PROD machine; record the result).
2. OnDemand request for a `TaskScheduler` loader: one `schtasks /run` with the mapped name, request Started, Detail has the
   output. Wrong task name in the table: Failed, nothing run.
3. Request for a running loader (lock held): Skipped "already running"; nothing started.
4. Second OnDemand request while one is Queued: `usp_RequestLoaderRun` raises its clear error; one Queued row remains.
5. Unknown, unscheduled (no `LoaderSchedule` row, e.g. MISO) or disabled loader: refused.
6. `ProposalId` taken from the parameter, and from `SESSION_CONTEXT(N'DbaAgent.ProposalId')` when the parameter is NULL.
7. Cron slot on time: one Scheduled request with `DueAtUtc` = the slot; a second pass in the same window adds nothing.
8. Dispatcher down for 90 min with `CatchUpMinutes = 120` and slots every 30 min: one CatchUp request for the latest slot,
   Detail notes the folded slots. Down for 3 h: one Skipped "missed" row, no start.
9. Just after switching a loader to source 2: no catch-up for slots before `ScheduleSourceChangedAtUtc`.
10. Daylight saving: a daily 02:30 Central slot runs once on the spring-forward day and once on the fall-back day.
11. Several cron lines on one loader (e.g. `0 6 * * 1-5` and `0 18 * * 1-5`): each slot handled once.
12. OnDemand request Queued when a Scheduled slot comes due: slot recorded Skipped "covered by request <id>"; one start.
13. Two dispatchers at once: the second exits without writing a pass.
14. Invalid cron line: pass completes, other loaders handled, error in `ErrorText`, exit 1.
15. `DISPATCHER_SILENT` raised when no pass for 15 minutes and when a Queued request is older than 15 minutes; resolves after.
    `DISPATCH_FAILED` raised for a Failed request, with the loader name. With no `core.DispatcherPass` rows at all (release
    live, task not created yet), neither signal is raised.
16. Existing behaviour unchanged with `Platform:Dispatcher:Enabled = false`: no new signals, `--watchdog` emails and exit
    codes identical.
17. `Switch-LoadersToDispatcher.ps1 -DryRun` against a test copy of the tables and a fake `schtasks` lists one disable and
    one flip per scheduled loader and names held-back loaders; it changes nothing. `-Apply` then `-Rollback` leaves the
    tables and tasks exactly as before; `-Apply` stops at a simulated failure and reports what it changed.
18. A loader started from source 2 runs its moved post-run action (e.g. the IHS merge) and is stopped at its run deadline.
19. Many loaders due in the same pass (e.g. six at 06:00): all started in that pass, up to `MaxStartsPerPass`; the rest in
    the next pass, none lost.

## 9. Interface contract with DbaAgent (DbaAgent changes are done in the DbaAgent repo, not here)
- DbaAgent's `RERUN_LOADER` template becomes a call to `core.usp_RequestLoaderRun @LoaderName = {{Loader}}` through a
  DBAdmin synonym. DbaAgent's executor sets `SESSION_CONTEXT(N'DbaAgent.ProposalId')` before running the action (its
  templates can only fill proposal parameters, so the id comes this way).
- DbaAgent's precondition reads `core.LoaderInfo`, `core.LoaderSchedule` and `core.LoaderRunRequest` (enabled schedule row,
  no Queued request, no open run in the last 24 h, lock free). Keep these names and columns stable, or tell the DbaAgent
  owner before changing them.
- DbaAgent removes its own rerun job, proxy, `Invoke-LoaderRerun.ps1`, `action.LoaderTask` and `action.LoaderRerunRequest`.

## 10. Not in scope
- The `\ETL Tools\` tasks (Paragon, Hyperion and the rest) stay in Task Scheduler.
- Running the cutover on PROD (the owner does it with `Switch-LoadersToDispatcher.ps1`).
- Concurrency limits across loader processes (none today; revisit only if needed).
- Linking a request to the `core.LoaderRun` it caused (possible later by passing the RequestId to the host).

## 11. Rollout and rollback
- Order: migration 009 and the seed on PROD (owner) → release with `--dispatch`, the moved post-run actions, the run
  deadlines and the Watchdog signals → create `\DLP\Dispatcher` (it handles OnDemand only while every source is 1) → at
  least one clean day → cutover window (section 6) → DbaAgent switches `RERUN_LOADER` over.
- Rollback before the cutover: disable `\DLP\Dispatcher`. Task Scheduler still runs every loader; Queued requests wait (and
  `DISPATCHER_SILENT` reports them). The tables are additive and can stay.
- Rollback after the cutover: `Switch-LoadersToDispatcher.ps1 -Rollback` (all) or `-Rollback -Loader <Name>` (one), then the
  task triggers run them again. Do this before disabling `\DLP\Dispatcher`, or nothing runs.
- Moved post-run actions (e.g. the IHS merge) now also run after a rollback, from DLP's hook. Remove the duplicate action from
  the task, or the merge runs twice after a rollback; say in the PR which one the owner should keep.
