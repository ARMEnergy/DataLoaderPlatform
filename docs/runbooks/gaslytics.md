# Runbook: Gaslytics

Gaslytics loads S&P Global's North American gas analytics (pipeline flows, market balances and
the 14-day modeled demand forecast) into the `Gaslytics` database, and feeds Mako's
`vendor.Gaslytics_*` tables through `Mako.DLP.merge_gaslytics`. It replaces `API_Loader` rows
63, 64 and 65. Design: [`docs/design/Gaslytics.md`](../design/Gaslytics.md). Vendor behaviour:
[`docs/apis/Gaslytics.md`](../apis/Gaslytics.md).

⚠ **Status 2026-12-16: built, not deployed.** The `Gaslytics` database does not exist yet, the
loader is not in `Platform:EnabledLoaders`, and it has no watchdog entry. The cutover steps are
in design §9; they are owner/IT/DBA writes, never run by Claude.

## README

| | |
|---|---|
| Owner | Yaroslav Chekhuta (DataLoaderPlatform) |
| Code | `src/DataLoader.Gaslytics/` (module), `src/DataLoader.Core/Sinks/StagedScopeWriter.cs` (shared write path) |
| SQL | `sql/Gaslytics/001`–`004`, `999`; Mako merge proc `sql/Gaslytics/005` (run at the cutover); Mako hotfixes in `sql/Gaslytics/hotfixes/`; `sql/Core/hotfixes/2026-12-16_AddGaslytics.sql` |
| Environments | DEV: a developer machine against a DEV copy of `Gaslytics` (never `ARMH-OPSDB01`). PROD: `ARMH-OPSDB01`, deployed only by `scripts\Release.ps1` after the SQL (see `docs/runbooks/deployment.md`) |
| Runs | Dispatcher cron `10 5-23 * * *` Central (19 runs a day), `ScheduleSourceId` 2 |
| Log | `C:\ETL_Tools\DataLoaderPlatform\Log\Gaslytics.log` (the only place stack traces exist) |
| Per-unit record | `core.LoadLog` (LoaderId `Gaslytics`); `RecordsProcessed` counts CHANGES only, so 0 is healthy |
| Config | `Loaders:Gaslytics` in the release's `appsettings.json`; the credential in `core.Param(LoaderName='Gaslytics', ParamName='BasicCredential')` |
| Auth | HTTP Basic, the raw `user:password` shared with the legacy loader. 🔒 Never logged, never selected in a session |
| Quota | 20,000 requests/day per credential, shared with the legacy loader until cutover; our own ledger `arm.ApiRequestBudget` (UTC day) caps us at `DailyRequestBudget` |

**Data.** Three `arm` tables, each a mirror of what the vendor serves: a scope's rows are inserted,
updated only on a real content change, and **tombstoned** (`IsDeleted = 1`) when the vendor stops
serving them. `ModifiedAtUtc` changes only on a content change; it is the merge's watermark.

| arm table | Grain | Feeds (Mako) |
|---|---|---|
| `arm.PipelineFlows` | (FlowDate, DateFrequency, NominationCycle, PipelineId, ComponentPointId, LocationTypeCode) | `vendor.Gaslytics_Pipeline_Flows` (V1, rebuilt at cutover) |
| `arm.MarketBalances` | (FlowDate, DateFrequency, GeographyPovId, Concept, Category, RowOrderRanking) | `vendor.Gaslytics_Market_Balances` (Daily only) |
| `arm.DemandForecast` | (ForecastDate, FlowDate, ModelId) | `vendor.Gaslytics_14_Day_Ahead` (full vintage; the view shows 14 rows) |

**Diagram.**

```
S&P API (Basic auth, 10/s, 20k/day)
   |  every send: pace 5/s -> reserve 1 request in arm.ApiRequestBudget (fails closed)
   v
Gaslytics loader (one run per dispatcher slot)
   forecast -> pipeline-flows -> market-balances
   per unit: page 1 (ceiling check) .. page N  --stage-->  arm.<T>_Stage (LoadToken)
             all pages verified  --apply once-->  arm.<T>  (insert / update-on-change / tombstone,
                                                           shrink guard)
   after the run: arm.usp_ValidateLoad (observational)
   v
core.AdditionalProcesses step  Mako.DLP.merge_gaslytics  (Enabled = 0 until the switch)
   v
Mako vendor.Gaslytics_* tables and views
```

## Day-to-day

**"Did it run?"** `Log\Gaslytics.log` ends each run with `Gaslytics run complete: N succeeded,
… request(s) sent (ledger L today)`. Each endpoint logs its unit counts per tier and how many units
were **deferred** (not a failure: the soft cap or the fill stop held them for a later slot).

**A failed unit.** Its `core.LoadLog` row names the unit (for example
`pipeline-flows day 2026-12-09 (hot, 20261216)`) and the reason. Common reasons:
- `metadata.count … exceeds this unit's ceiling`: the vendor ignored the filter (a 200 with the
  whole dataset). Nothing was applied. If it persists, the filter grammar changed; check
  `docs/apis/Gaslytics.md` §2.3.
- `a row outside the unit's scope`: the same, caught row by row.
- `0 rows for …, a scope that always has rows`: the vendor answered empty for a day that always
  has data. The next run retries under the same key.
- `metadata.count changed … the vendor is publishing`: the unit restarted once and failed again.
  Common around the :01/:31 postings; the next run retries.
- `today's vintage not published by 10:00 CT`: the forecast is late. The vintage the vendor still
  serves WAS applied; a vintage never captured on its day is lost for good (API §3.3).
- `SHRINK GUARD`: see below.

**The run stopped.** `Run STOPPED: …` in the run's error message means a 401, a credential 403, a
quota 429, the ledger cap, or an unreadable ledger. Units not yet started opened no load-log row and
resume on the next run. Check the credential row, then the ledger:
`SELECT * FROM Gaslytics.arm.ApiRequestBudget ORDER BY BudgetDay DESC;`

**Validation findings** are logged as `Gaslytics validation WARN …` after each run (forecast
vintage present and sized, flows Daily counts against their 28-day median, balances 720 ± 5 per
day, stale stage tokens, shrink-guard trips). Full-history checks:
`EXEC Gaslytics.arm.usp_ValidateIntegrity;` (off-peak, long timeout; it scans ~200M rows).

## Shrink-guard trip (design §9)

The apply refuses (error 51603), changes nothing, records `arm.StageHold`, and the loader KEEPS
that token's stage rows for 24 h.
1. The failed unit's message gives S (live rows), N (staged) and Del (would be tombstoned).
   `SELECT * FROM Gaslytics.arm.StageHold ORDER BY HeldAtUtc DESC;`
2. Compare `arm.<T>_Stage WHERE LoadToken = '<token>'` with the live scope in `arm.<T>`.
3. If the vendor really removed the rows, raise `Loaders:Gaslytics:MaxDeleteFraction` for one
   release (or one on-demand run), then restore `0.01`.
4. If it was a vendor glitch, do nothing: the next run re-reads the scope.

## Backfill, outages and reloads

There is no backfill setting. Each run reads the completed settled keys from `core.LoadLog` and
builds a settled unit for every vendor-served Daily day (and cold aggregate period) without one,
oldest first, paced by `RunRequestSoftCap` (450 a run) and stopped at `BackfillStopAtRequests` on
the ledger. The first deploy therefore backfills itself in about three days, and any outage heals
itself. `FillSettledZone: false` turns it off. Market balances backfill through the first weekly
refresh (Saturday from 10:00 Central).

**Reload a settled flows day.** There is no reload tool (see the parked force-reload proposal). The
audit tier re-reads every settled day older than 90 days once per `AuditCycleDays` (182).

## Cutover, catch-up and swap

These are owner/DBA steps in design §9 and are only summarised here. Every script is parse-checked,
compile-checked on DEV under `SET NOEXEC ON`, and reviewed by a person before it runs.
1. Deploy `sql/Gaslytics/001`–`004` (IT/DBA), then store the `BasicCredential` row (owner).
2. Commit `Platform:EnabledLoaders`, `Watchdog:Loaders:Gaslytics { "MaxGapHours": 8 }` and
   `RunDeadlineMinutes:Gaslytics 90`, release, generate the launcher, run the Core hotfix. The merge
   step is registered with `Enabled = 0`.
3. Shadow for at least 7 days against the legacy loader with `arm.usp_CompareArmToMako`.
4. The switch (H1–H5):
   - stop the legacy rows with `sql/Gaslytics/hotfixes/2026-12-18_MakoGaslyticsSwitchLegacyOff.sql`;
   - build and swap V1 (`_New` → V1, re-grant `ARM\svc_WCSBDshBrd-Dev`/`-Prd` in the same transaction);
   - create the merge proc and re-point the views;
   - run `…_MakoGaslyticsSwitchDlpOn.sql`: it enables the step and runs the overnight catch-up until it
     reports "caught up" (if the budget runs out first, re-run it the next night);
   - then run the ghost sweep.
5. Raise `DailyRequestBudget` to 18,000 and `BackfillStopAtRequests` to 15,000.

**Rollback:** `sql/Gaslytics/hotfixes/2026-12-18_MakoGaslyticsSwitchBack.sql` disables the
`core.AdditionalProcesses` step, then re-activates `API_Info` 63/64/65. The patched legacy procs write
the new key shapes, so nothing else is reverted (design §8.7). The legacy shares the credential's
20,000 requests a day again, so if step 5 is live, return the two settings to 15,000 / 12,000.
