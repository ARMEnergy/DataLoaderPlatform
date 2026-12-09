# Force reload of already-loaded work units (PROPOSAL — PARKED)

Status: **parked 2026-12-05, not approved, nothing built.** Pick up from §6 (open questions).

## 1. The scenario

Analysts question data a loader populated. The source has not changed, but we suspect our load went wrong (a
parse bug, a partial write, a merge that kept the wrong row). We want to re-run the loader and make it load the
latest set of data again, even though the platform considers that data already loaded.

## 2. Why a re-run does nothing today

Every unit goes through `core.usp_BeginLoadLog` (called from `LoaderPipelineBase.ProcessOneAsync`,
`src/DataLoader.Core/Pipeline/LoaderPipelineBase.cs`). The live proc on `ARMH-OPSDB01` (read 2026-12-05) short-circuits:

```sql
IF EXISTS (SELECT 1 FROM core.LoadLog
            WHERE LoaderId = @LoaderId AND WorkUnitKey = @WorkUnitKey AND IsComplete = 1)
BEGIN SET @LoadLogId = -1; RETURN; END
```

`-1` becomes a null handle and the pipeline counts the unit as **skipped**. Nothing on the command line, in config, or
on `core.LoaderRunRequest` can bypass it. Observed: the 2026-12-05 OPIS smoke test (request 1) listed 24 files and
skipped all 24 in 4.8 s.

Cases that already reload without help (no feature needed):

- **Vendor republished the data.** Keys that embed a source version get a new key: OPIS
  `opis:<file>:<LastModified>:<Size>`, ICE `:lm=<Last-Modified>`.
- **Data is still in the hot zone.** Units inside `SettledAfterDays` carry a `RunHour`/`RunDate` token and are
  re-read every run anyway.

The gap is a **settled unit whose source is unchanged**.

## 3. Workaround available today (owner only — PROD write)

Mark the units as not complete, then queue a run:

```sql
USE DataLoaderPlatform;
GO
-- 1. Look first (read):
SELECT LoadLogId, WorkUnitKey, StartedAtUtc, RecordsProcessed
  FROM core.LoadLog
 WHERE LoaderId = N'OPIS' AND WorkUnitKey LIKE N'opis:20261204LP.csv:%' AND IsComplete = 1;

-- 2. Reopen them (write):
UPDATE core.LoadLog SET IsComplete = 0
 WHERE LoaderId = N'OPIS' AND WorkUnitKey LIKE N'opis:20261204LP.csv:%' AND IsComplete = 1;

-- 3. Run it (write — starts the loader):
EXEC core.usp_RequestLoaderRun @LoaderName = N'OPIS', @Reason = N'reload 2026-12-04 at analyst request';
```

Drawbacks: it rewrites load history (the original success no longer reads as complete), the key pattern differs per
loader, and `IsComplete = 0` is also how an ordinary failure is stored, so the reopened row is indistinguishable from
one (see memory note on LoadLog orphan rows). Acceptable for a one-off, not as a procedure.

## 4. Proposed design

1. **SQL — `core.usp_BeginLoadLog @Force BIT = 0`.** With `@Force = 1` skip the short-circuit and insert a new
   `LoadLog` row; old rows stay untouched, so history shows both the original load and the reload. Default 0 keeps
   every existing caller byte-for-byte unchanged. Deploy before the release.
2. **Host — `--force-reload`.** Parsed in `Program.cs`, carried on `LoaderRunContext` (e.g. `ForceReload`), passed by
   `ILoadLogRepository.BeginAsync` to the proc. Single-loader runs only (`DataLoader.Host.exe OPIS --force-reload`);
   refuse it with no loader or several.
3. **Dispatcher — `core.usp_RequestLoaderRun @ForceReload BIT = 0`.** Stored on a new
   `core.LoaderRunRequest.ForceReload` column; the dispatcher sets `DLP_FORCE_RELOAD=1` in the child environment, read
   the same way as `DLP_REQUEST_TYPE` (honoured only with a valid `DLP_REQUEST_ID`, OnDemand, one loader).
   **Source-1 loaders cannot carry it** (the task path passes no variables), so the proc must refuse
   `@ForceReload = 1` for a `ScheduleSourceId = 1` loader with its own error number rather than run an ordinary load.
   DbaAgent would get this as a `RERUN_LOADER` option — see `docs/design/dbaagent-dispatcher-interface.md`.
4. **Scope = what the run enumerates.** "The latest set of data" is whatever the loader's provider yields for that run
   (its `DaysBack` / window settings). `WorkUnit` has no common date, so no generic date filter. To widen or narrow
   for one console run, use the existing env override, e.g. `DATALOADER_Loaders__OPIS__DaysBack`. A per-loader
   `--reload-from/--reload-to` is a possible later step.
5. **Opt-in per loader.** A module declares it supports force reload (e.g. a capability flag on `ILoaderModule` or its
   settings); the host refuses `--force-reload` for any loader that has not, so an unaudited loader can never be forced.
6. **Reporting.** Log `FORCE RELOAD` at Warning at run start; the run summary should state it was forced, so a
   `DATA_VOLUME` High finding or a spike in `RecordsProcessed` has an explanation.

Lane: **full** (core contract + SQL proc + dispatcher table change). Solution-wide tests. SQL parse-check and
NOEXEC compile on the server; `USE DataLoaderPlatform;` on every script.

## 5. Per-loader audit required before enabling a loader

| Risk | What to check | Examples |
|---|---|---|
| Append-only sink | Reload must MERGE or REPLACE, never append, or rows duplicate | Check every sink/merge proc |
| Separate watermarks | Force does not reset state outside `LoadLog`; reload will not reach behind it | NUCORE `PositionDetails` (target-table watermark), Vulcan `dbo.LoadWatermark`, IHS `arm.PointMetadata.MaxDateQueued` |
| Local file caches | A forced unit may re-parse a cached copy instead of re-downloading | ICE file cache (`.version` sidecar); decide whether force bypasses it |
| Hash merges | `RecordsProcessed = 0` on a reload means stored data already matched source — the useful answer, not a failure | CWG (`RecordHash`) |
| Rate / quota limits | A forced full window may cost real requests | ICE 30 req/min, GridStatusIO monthly quota, OilX ~6.5 GB per 31 days |
| Run deadline | A forced wide window may exceed `Platform:RunDeadlineMinutes` and be killed when dispatcher-started | EIA, OilX, NUCORE |
| Post-run chain | `core.usp_RunAdditionalProcesses` runs after a forced run too; confirm downstream Mako merges tolerate a re-push | Criterion, EOX, Platts |

## 6. Open questions (decide before building)

1. Force **all** enumerated units, or only settled ones (hot units reload anyway)?
2. Console-only first (steps 1, 2, 5), dispatcher later — or both together?
3. Who may force via the dispatcher: owner only, or analysts/DbaAgent too? Should `@Reason` be mandatory?
4. ICE cache: force = re-parse, or force = re-download?
5. Is a per-loader date range needed in v1, or is the `DaysBack` override enough?
6. Should a forced run be excluded from `DATA_VOLUME` baselines?
