# DbaAgent: what changes for the loader dispatcher

For the owner of the DbaAgent repo. This repo (DataLoaderPlatform) changes nothing in DbaAgent; this note lists what
DbaAgent must change to use the dispatcher. Operations are in `docs/runbooks/loader-dispatcher.md`.

## 1. `RERUN_LOADER`

Replace whatever starts a loader today with:

```sql
USE DataLoaderPlatform;
GO
EXEC core.usp_RequestLoaderRun @LoaderName = N'<Loader>', @Reason = N'<text>', @ProposalId = <bigint or NULL>;
```

Errors (THROW numbers): 51001 pass exactly one of `@LoaderName`/`@LoaderId`; 51002 unknown loader (name compared
exactly); 51003 the loader has no `core.LoaderSchedule` row; 51004 its schedule is disabled
(`IsEnabled = 0`); 51005 it already has a Queued request. One OnDemand request per loader at a time. The dispatcher
starts it on its next pass (within about 5 minutes), for loaders on source 1 or 2. 51005 also covers "kept colliding
with a queued request; try again".

**Do NOT call `core.usp_RequestLoaderRun` inside a transaction** (`sql/Core/010`: SNAPSHOT isolation or an outer
transaction breaks its duplicate-key retry). When `@ProposalId` is NULL the proc reads
`SESSION_CONTEXT(N'DbaAgent.ProposalId')`, so DbaAgent may set that instead of passing the parameter.

**Precondition reads** before proposing a rerun (spec B section 9), all read-only:

- the schedule row is enabled: `core.LoaderSchedule.IsEnabled = 1` (else 51004);
- no Queued request: no `core.LoaderRunRequest` row for the loader with `RunRequestStatusId = 1` (else 51005);
- no open run: no `core.LoaderRun` row for it still open (`StartedAtUtc` is UTC);
- the lock is free: `DECLARE @r BIT; EXEC core.usp_IsLoaderRunning @LoaderName = '<Loader>', @IsRunning = @r OUTPUT;`
  (`@LoaderName VARCHAR(150)`, `@IsRunning BIT OUTPUT`; 1 = the loader's app lock is held, so it is running).

Request status lifecycle (`core.LoaderRunRequest.RunRequestStatusId`): 1 Queued, then 2 Started (a launch is recorded
in `LaunchRecordedAt`), or 3 Skipped, or 4 Failed. `Detail` says why for Skipped and Failed.

An on-demand request (including `RERUN_LOADER`) of a loader on the dispatcher (`ScheduleSourceId` = 2): IHSPointLogic
runs every enabled endpoint (the `RunHoursCST` gate is bypassed) and ICE does the full 30-day version check (~26 min of
HEADs); other loaders behave as a run at the request's start time.

This applies ONLY to source-2 loaders. For a source-1 loader (every loader until the cutover) the dispatcher runs its
`\DLP\` task, no `DLP_*` variables reach the loader, and the run is an ordinary run of the task at that hour: a
`RERUN_LOADER` of IHSPointLogic at an hour with no endpoints in `RunHoursCST` runs zero endpoints and still reports
success. DbaAgent should not use `RERUN_LOADER` for IHSPointLogic before IHS is on source 2. An on-demand run's hot
keys (`RunHour`/`RunDate`) come from its start time, so a rerun in the same hour or day as a slot run skips the hot
units that run already completed.

## 2. Heartbeat check

Every 5-10 minutes from DbaAgent's own schedule:

```sql
USE DataLoaderPlatform;
GO
SELECT CASE WHEN MAX(StartedAt) IS NULL OR DATEDIFF(MINUTE, MAX(StartedAt), SYSDATETIMEOFFSET()) > 15
            THEN 1 ELSE 0 END AS Alert
  FROM core.DispatcherPass;
```

`Alert = 1` when the newest pass is older than 15 minutes (or there is none). The dispatcher runs every 5 minutes.
This is the first line of defence; the watchdog's `DISPATCHER_SILENT` is the second (spec A.8).
`StartedAt` is a Central `datetimeoffset`: compare it only with `SYSDATETIMEOFFSET()`. `GETDATE()` or a `datetime`
comparison would read it as +00:00 and be 5-6 hours off, so the check would never alert.

## 3. New watchdog signals

Rows in `core.WatchdogFinding` (also `core.vw_WatchdogFinding_Open`) with these `Signal` values:

| Signal | Key | Notes |
|---|---|---|
| `DISPATCHER_SILENT` | `DISPATCHER_SILENT` | One finding. No completed pass, last completed pass over 15 min old, or oldest Queued request over 15 min old. Closes `NotDetected`. |
| `DISPATCH_FAILED` | `DISPATCH_FAILED\|<RequestId>` (request events), `DISPATCH_FAILED\|pass:<PassId>` (`PassUnfinished`), or `DISPATCH_FAILED\|passerror:<hash>` (`PassError`: one finding per distinct error text; `<hash>` is the first 12 lowercase hex chars of SHA-256 over the redacted, capped, single-line `ErrorText`) | `DetailJson.kind` is one of `Killed`, `RequestFailed`, `SlotMissed`, `LaunchLost`, `NoProcessStartTime`, `PassUnfinished`, `PassError`. A `passerror:` row's `DetailJson` also has `passIds` (up to 20, newest first), `count`, `firstAtCentral`, `lastAtCentral` and `errorHash`. Closes `SelfHealed` or `AgedOutUnresolved`. |

They are active only when `Platform:Dispatcher:Enabled` is true and at least one `core.DispatcherPass` row exists.
`CK_WatchdogFinding_Signal` allows them since `sql/Core/007`. Meaning of each kind and the action:
`docs/runbooks/watchdog-findings.md`.

## 4. Time columns

Every new time column in the dispatcher tables is a **US Central `datetimeoffset`** with **no `Utc` suffix**
(`RequestedAt`, `StartedAt`, `DueAt`, `LaunchRecordedAt`, `KillAfterAt`, `KilledAt`, `CompletedAt`, ...). The
`core.WatchdogFinding` columns keep their `...Utc` names and stay UTC. Do not mix them, and do not assume a suffix-free
column is UTC. (`core.LoaderRun_Summary.StartTime` is Central without an offset; `core.LoaderRun.StartedAtUtc` is UTC.)

## 5. Not for DbaAgent

Anything that changes `core.LoaderSchedule`, `core.LoaderScheduleCron` or a `\DLP\` task is an owner change
(production write); DbaAgent stays read-only except for `core.usp_RequestLoaderRun`.
