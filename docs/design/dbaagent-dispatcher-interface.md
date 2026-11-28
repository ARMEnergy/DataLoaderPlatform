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
starts it on its next pass (within about 5 minutes), for loaders on source 1 or 2.

Request status lifecycle (`core.LoaderRunRequest.RunRequestStatusId`): 1 Queued, then 2 Started (a launch is recorded
in `LaunchRecordedAt`), or 3 Skipped, or 4 Failed. `Detail` says why for Skipped and Failed.

## 2. Heartbeat check

Every 5-10 minutes from DbaAgent's own schedule:

```sql
USE DataLoaderPlatform;
GO
SELECT MAX(StartedAt) FROM core.DispatcherPass;
```

Alert if it is older than 15 minutes (or NULL). The dispatcher runs every 5 minutes. This is the first line of defence;
the watchdog's `DISPATCHER_SILENT` is the second (spec A.8).

## 3. New watchdog signals

Rows in `core.WatchdogFinding` (also `core.vw_WatchdogFinding_Open`) with these `Signal` values:

| Signal | Key | Notes |
|---|---|---|
| `DISPATCHER_SILENT` | `DISPATCHER_SILENT` | One finding. No completed pass, last completed pass over 15 min old, or oldest Queued request over 15 min old. Closes `NotDetected`. |
| `DISPATCH_FAILED` | `DISPATCH_FAILED\|<RequestId>` or `DISPATCH_FAILED\|pass:<PassId>` | `DetailJson.kind` is one of `Killed`, `RequestFailed`, `SlotMissed`, `LaunchLost`, `NoProcessStartTime`, `PassUnfinished`, `PassError`. Closes `SelfHealed` or `AgedOutUnresolved`. |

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
