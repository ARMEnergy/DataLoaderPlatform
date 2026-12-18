# Runbook: SoCalGas

SoCalGas loads two public pages of SoCalGas's **Envoy** bulletin board into the `SoCalGas` database:
**Daily Operations** (every distinct intra-day version of each gas day's page, including the ~20:20 PT
final) and the **Maintenance Impact ledger** (firm capacity, available capacity and every maintenance
event, with change history). It feeds Mako's shared `vendor.Operations_Forecast` (sources 1, 4 and 5)
through one merge step, and replaces `API_Loader` rows 3, 6 and 7. Design:
[`docs/design/SoCalGas.md`](../design/SoCalGas.md). Vendor behaviour: [`docs/apis/SoCalGas.md`](../apis/SoCalGas.md).
The shared Mako contract with PG&E is SoCalGas design §9.1–§9.6; PG&E's runbook is [`pge.md`](pge.md).

⚠ **Status 2026-12-17: built, not deployed.** The `SoCalGas` database does not exist yet. The loader is
not in `Platform:EnabledLoaders`, has no watchdog entry and no `RunDeadlineMinutes` entry; all three are
added at cutover, with the release ("Cutover" below). Every cutover step is an owner/IT/DBA write to
`ARMH-OPSDB01`, and Claude runs none of them. The code is AI-generated and must be reviewed by a person
before anyone relies on it.

## README

| | |
|---|---|
| Owner | Yaroslav Chekhuta (DataLoaderPlatform) |
| Code | `src/DataLoader.SoCalGas/` (module); `src/DataLoader.Core/Time/UsPacificTime.cs` (Pacific rule table, shared with PGE); `src/DataLoader.Core/Sinks/StagedScopeWriter.cs` (shared write path, unchanged) |
| Tests | `tests/DataLoader.SoCalGas.Tests/` (owned by CODE_TESTER; fixtures are the saved bodies in `scratchpad\probes\SoCalGas\`) |
| SQL | `sql/SoCalGas/001`–`004`, `999`; Mako merge proc `sql/SoCalGas/005` (SC-H2, run at the cutover); Mako hotfixes in `sql/SoCalGas/hotfixes/` (shared SH1–SH3, SC-H1, SC-H3, DropLegacy); `sql/Core/hotfixes/2026-12-16_AddSoCalGas.sql` |
| Environments | DEV: a developer machine against a DEV copy of `SoCalGas` (never `ARMH-OPSDB01`). PROD: `ARMH-OPSDB01`, deployed only by `scripts\Release.ps1` after the SQL (see `docs/runbooks/deployment.md`) |
| Runs | Dispatcher cron `7,22,37,52 6-23 * * *` Central (72 runs a day), `ScheduleSourceId` 2. A typical run is two requests and takes seconds |
| Log | `C:\ETL_Tools\DataLoaderPlatform\Log\SoCalGas.log` (the only place stack traces exist) |
| Per-unit record | `core.LoadLog` (LoaderId `SoCalGas`). `RecordsProcessed` counts CHANGES only, so 0 is healthy |
| Config | `Loaders:SoCalGas` in the release's `appsettings.json` |
| Auth | None to the vendor (anonymous public site). The database uses integrated Windows authentication of the service account. There is no `core.Param` row and no secret |
| Etiquette | About 105 requests a day (< 1 MB on the wire, gzip), serial, at least 2 s apart, `User-Agent: ARM-DataLoaderPlatform`, no cookies kept. One-off backfill: ~1,140 Daily Operations pages (20 a run) and ~143 maintenance months (2 a run). 403, 429 or a 503 with `Retry-After` stops the run |

**Data.** Vendor and observation instants are US Central `DATETIMEOFFSET(0)`; audit stamps are UTC.
`ModifiedAtUtc` is stamped only on a change Mako carries, and is what the merge walks.

| arm table | Natural key | Content | Mako (via the `arm.vw_Mako_*` view) |
|---|---|---|---|
| `arm.DailyOpsVersion` | EstimateDate, VersionSeq | One row per DISTINCT version of page E (content hash over 140 cells; A → B → A is three versions). `FirstSeenAt`/`LastSeenAt`/`SeenCount`, `FirstSeenBy` (L live, C correction, F fill/settled), `Last updated` text and instant | Source 1 = the latest version per page (`vw_Mako_DailyOpsLatest`); source 4 = every version (`vw_Mako_DailyOpsVersions`) |
| `arm.DailyOpsValue` | EstimateDate, VersionSeq, RowId, ColumnRole | 140 cells per version (28 rows × daf/dof/dbf/dbf1/dbf2 = E−1..E+3), `Value` from `td@realValue`, display text as published | (as above) |
| `arm.LedgerCapacity` | FlowDate, PointNo, ValidFrom | Per flow day and point: firm capacity (script only), available capacity, total reduction, event count; a validity interval (`ValidTo` NULL = current). `IsClamped` = reductions exceed firm (the vendor shows Available 0: valid data) | Source 5 (`vw_Mako_MaintenanceVintage`): one vintage per Pacific report day |
| `arm.LedgerEvent` | FlowDate, PointNo, EventId, ValidFrom | Per-event reduction and description, validity intervals | none (arm only, SC4) |
| `arm.LedgerRead` | ReadAt | One row per applied ledger read (W window, P probe, H past hot, S settled/fill, A audit), `Last Published` text and instant | The source-5 vintage anchor |

Reference tables seeded by `001`: `arm.DailyOpsRow` (28 rows; `Unit` records the real unit, e.g. MCF and
°F, while Mako keeps the legacy `(Dth)` category names, SC7), `arm.MaintenancePoint` (27 points; 1 and
25 are headers), `arm.ColumnRole`. Support: `arm.VendorFloor` (the Daily Operations archive floor),
`arm.StageHold` (event-guard trips), the two `_Stage` tables.

Things consumers must know:
- **No column is final at first read**, not even Actual (`daf`): only the final page (~20:15–20:22 PT,
  rarely an E+1 morning republish) is final. Mako source 1 updates in place during the day.
- **Source 4 is one row set per distinct version**, not per fixed slot: `ReportHour` is the Central hour
  the version was first seen, and `VintageAt` is appended.
- **Maintenance history before the current window is the CURRENT view** of past flow days (the vendor
  overwrites them), not as published; it stays in `arm` (SC5).

**Diagram.**

```
SoCalGas Envoy (public, anonymous; every outcome is HTTP 200, the body decides)
  Public/ViewExternalDailyOperations.getDailyOperation?estimateDate=MM/dd/yyyy          (UTF-8, ~57 KB)
  Public/ViewExternalSystemMaintenance.getMaintenanceImpactLedger?fromDate=..&toDate=..  (ISO-8859-4, ~26 KB/day)
        |
        v
SoCalGas loader (dispatcher :07/:22/:37/:52, 06-23 Central; serial, >= 2 s between requests), in order:
  1. live page T            ops;day=T;slot=yyyyMMddHHmm        every run (msg:6006 = not yet, 0 rows)
  2. floor probe            estimateDate=01/01/2000 -> msg:24526 date -> arm.usp_SetVendorFloor  (daily, after 13:00)
  3. ledger probe [T,T]     first run of each hour 06-23; Last Published = the R1 token
       window [T,T+89]      maint;win;from=T;lp=yyyyMMddHHmm   (new day or new token; lp=unknown;run=<id> if unknown)
       probe apply [T,T]    maint;day=T;slot=yyyyMMddHH        (only when the window key was already done)
  4. correction pass        ops;day=E;run=yyyyMMdd, E = T-9..T-1     maint;past;run=yyyyMMdd [HotFrom, T-1]   (from 13:00)
  5. settled                ops;day=T-10                              maint;m=yyyyMM (newest eligible month)
  6. audit (Sunday >= 13:00) maint;audit;week=yyyy-Www;part=n  [T-90, before the settled month], <= 31-day parts
  7. fills (oldest first)   ops;day=E from the vendor floor (20/run)  maint;m=yyyyMM from 2015-01 (2/run)
  each unit: validate everything -> stage (arm.<T>_Stage, LoadToken) -> apply ONCE (arm.usp_Apply_DailyOpsValue / _LedgerCell)
  after the run: arm.usp_ValidateLoad (bounded, observational)
        |
        v
arm.DailyOpsVersion/DailyOpsValue      arm.LedgerCapacity/LedgerEvent/LedgerRead
        |                                        |
        v   R4: every arm->Mako rule lives once, in a view
arm.vw_Mako_DailyOpsLatest (src 1)  arm.vw_Mako_DailyOpsVersions (src 4)  arm.vw_Mako_MaintenanceVintage (src 5)
        |
        v   core.AdditionalProcesses step 1: Mako.DLP.merge_socalgas (Enabled = 0 until the switch)
Mako.vendor.Operations_Forecast  (shared with PG&E; sources 1, 4, 5 only)
        |
        v
vendor.v_Operations_Forecast_SoCalGas_DailyOperations, ..._DailyOperations_Hourly,
vendor.v_Operations_Forecast_SoCalGas_MaintenanceImpact, vendor.v_Operations_Forecast
```

## Day-to-day

**"Did it run?"** `Log\SoCalGas.log` ends each run with
`SoCalGas run complete: N succeeded, M already done, F failed, R change(s)`. Before it the pipeline lists
the run's units and windows (`T … (Pacific), slot … Central; ops hot …, settled …, fill …; maintenance
past hot from …, settled month …, probe …`), and each unit logs `NEW VERSION` or `unchanged` (Daily
Operations) or `versions opened/closed` (ledger).

**What a normal day looks like.**
- Every run reads today's page T. Until the page first appears it answers msg:6006 (`not yet published`,
  a success with 0 rows). After that, most reads are `unchanged`; 3–4 a day store a NEW VERSION, the last
  one at about 22:15–22:22 Central (20:15–20:22 PT).
- The first run of each hour 06–23 probes the ledger for today (one small GET). On a new day, or when
  `Last Published Date` moved, the 90-day window is read (≈ 2.4 MB decoded); otherwise the probe body
  itself is applied for today's column.
- At 13:07 the correction pass re-reads pages T−9..T−1 (a late republish becomes a new version), the
  ledger's past days since HotFrom, the settled page T−10, and once a day the vendor floor.
- Sunday 13:07: the maintenance audit (≈ 3 requests).

**The first days after the deploy** run the fills: ~1,140 Daily Operations pages from the vendor floor
(20 a run, about a day) and ~143 maintenance months from 2015-01 (2 a run, about a day).

**Times.** "Vendor today" T is the PACIFIC date of the run start. Pacific stamps (`PCT` in PST and PDT
alike) are converted by Core's `UsPacificTime` rule table (the US 2007 rule in code, never an OS lookup):
a stamp in the spring-forward gap or before 2007 is kept as text with no instant and a warning; one in
the fall-back hour takes the earlier (PDT) instant with a warning. A stamp never fails a unit.

**Validation findings** are logged after each run as `SoCalGas validation WARN …`: pages in [T−9, T−1]
without a version or whose latest version predates 20:00 PT ("final possibly missed"), page T without a
version after 10:00 CT, no window read today after 07:00 CT or a capacity gap in [T, T+89], stale stage
tokens, unknown rows or label drift, and (INFO only) clamped cells by point. Full checks, on demand,
off-peak: `EXEC SoCalGas.arm.usp_ValidateIntegrity;`.

## Support runbook (design §10)

| Symptom (in the unit's `core.LoadLog` message or the log) | What to do |
|---|---|
| **The live unit fails on layout** (`seed row(s) missing`, `value cell(s), not 5`, `groupType`, `realValue … is not a number`, `always-published seed cells are blank`, `table#ledger_table not found`) | Compare a saved body with API §1.4/§1.5. **Versions are being lost while it fails: fix fast.** A renamed row needs `arm.DailyOpsRow` (seed in `001`) and `SoCalGasDescriptors.Rows` changed together |
| **`hiddenEstimateDate is … but … was requested: a clamp or drift`** | The vendor served another day. Nothing applied; the next poll retries. If it persists, compare with API §1.3 |
| **Validator "final possibly missed"** | Check the 22:xx runs in `Log\SoCalGas.log`. The next correction pass (13:07) stores the final anyway (`FirstSeenBy = 'C'`) |
| **`EVENT GUARD TRIPPED (51603)`** (stage KEPT) | A ≥ 30-day ledger read returned no events while events are open. Look at the page (`SELECT * FROM SoCalGas.arm.StageHold ORDER BY HeldAtUtc DESC;`). If the vendor really cleared every event, set `AllowEmptyLedger: true` for one release, run once on demand, then set it back |
| **`msg:24526 inside the normal window`** | The vendor floor moved past `DaysBack`. Raise it with the owner; nothing to retry |
| **`msg:6006 … for a PAST page`** | The vendor no longer serves a page it published. Check the page in a browser; tell the owner |
| **`below the vendor floor`** (fill warning) | A page rolled below the floor before the fill read it. It is lost to `arm` (Mako source 1 keeps its legacy vintage). Recorded done; nothing to do |
| **`unknown vendor row '…' is stored … but not mapped`** (warning) | A new row. Add it to `arm.DailyOpsRow` and `SoCalGasDescriptors.Rows`; for Mako, its lookup names come from an owner seed hotfix, never from the merge |
| **Ledger invariant failure** (`Available … <> max(0, firm − reductions)`, `displayed reduction … <> sum`, `sentinel`, `event … appears on points`) | Layout change or truncation. Nothing applied. Compare with API §2.5–§2.6 |
| **`point … reductions exceed firm capacity … Available is clamped at 0`** (warning) | Valid data (the vendor clamps Available at 0), stored with `IsClamped = 1`. Seen on the storage points 26/27 and on point 13 in 03/2024; the validator lists clamps as INFO only. Nothing to fix unless the vendor confirms an error |
| **`event …'s description is … characters, more than NVARCHAR(2000)`** | Widen `Description` (an owner DDL change to `001`/`002`/`003`) before that page can load |
| **`refused without a request`** (range reversed or > 122 days) | A code or settings fault (`MaintenanceWindowDays` ≤ 122). The guard exists because a bad `fromDate` returns 223 MB of zeros |
| **`OLDER READ refused (51605)`** | Not expected (runs are serialised). The next run re-reads. If it persists, look for two hosts running the loader |
| **`Run STOPPED`** (403/429/503 + Retry-After) | A WAF or throttling refused the client. Units not yet started opened no load-log row. Lower the cadence (SC3: 30 minutes) before retrying, and tell the owner |
| **`not finished within its …s fetch budget`** | The request and its retries outlived the deadline; the message names the last problem. The next run retries |
| **An `ADDPROC_FAILED`** for `merge_socalgas` | The load worked; the Mako merge did not. See `docs/runbooks/watchdog-findings.md` § ADDPROC_FAILED; rollback below |

## Settings worth knowing (`Loaders:SoCalGas`)

| Setting | Shipped | Note |
|---|---|---|
| `EnabledEndpoints` | `daily-operations`, `maintenance` | Run order is fixed in code |
| `DaysBack` / `SettledAfterDays` | 10 / 10 | The platform default, explicit. Floors: Daily Operations 2/2, maintenance past days 10 |
| `CorrectionHourCentral` | 13 | Correction pass, past hot, floor probe, audit hour |
| `OpsFillMaxUnitsPerRun` / `MaintFillMaxUnitsPerRun` / `FillSettledZone` | 20 / 2 / true | `0` turns a backfill off |
| `MaintenanceWindowDays` | 90 | The vendor default; at most 122 |
| `MaintenanceProbeHoursCentral` | 6..23 | Required when maintenance is enabled |
| `MaintenanceHistoryStart` | 2015-01-01 | SC5; the ledger serves earlier years too |
| `MaintAuditDays` / `AuditDay` | 90 / Sunday | `0` turns the audit off |
| `AllowEmptyLedger` | false | Support only (event guard), one release |
| `UserAgent` | `ARM-DataLoaderPlatform` | |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | 90 / 3 / 5000 | Per attempt, inside the retry policy. Retried: 408, 502, 503 without Retry-After, 504, timeouts, resets, DNS, TLS. Never: 200s (the body decides), 3xx, 403, 429 |
| `MinRequestIntervalMs` / `MaxConcurrentWorkUnits` | 2000 / 1 | Units always run one at a time |
| `MaxResponseBytes` | daily-operations 1 MB, maintenance 8 MB | Decoded bytes; the stream is aborted at the cap |
| `WorkUnitTimeoutSeconds` | 600 | Must exceed 4 × 90 + 35 backoff + 120 apply = 515 s; the module warns if it does not |
| `ApplyCommandTimeoutSeconds` / `StaleStageHours` | 120 / 24 | |
| `ValidateAfterRun` / `ValidationCommandTimeoutSeconds` | true / 120 | Observational; never fails the run |

`DateFrom`/`DateTo` are ignored; on-demand runs build exactly the same keys and gates as scheduled runs.

## Cutover (design §10; owner/IT/DBA only)

Every script is parse-checked with `scripts\Test-SqlParses.ps1`, compile-checked on DEV under
`SET NOEXEC ON` with a positive control, and reviewed by a person before it runs.
1. **Prepare (read-only):** design §13 (item 7's DBA timings are still open). Re-check the baseline hashes
   in `scratchpad\opsforecast-baseline-exact\` against `sys.sql_modules` on the day of step 6.
2. **Deploy `SoCalGas`** (IT/DBA): `sql/SoCalGas/001` (starts `USE [master];`) → `002` → `003` → `004`.
   Add the database to the backup plan.
3. **Secrets:** none.
4. **Release and register** (owner): commit and push `Platform:EnabledLoaders` + `SoCalGas`,
   `Platform:Watchdog:Loaders:SoCalGas { "MaxGapHours": 8 }` and `Platform:RunDeadlineMinutes:SoCalGas: 30` (the platform minimum; also add SoCalGas to `RunDeadlineConfigTests.Expected`);
   `scripts\Release.ps1`; `scripts\Generate-Launchers.ps1` for `SoCalGas.cmd`; then
   `sql/Core/hotfixes/2026-12-16_AddSoCalGas.sql` (the merge step registers with `Enabled = 0`).
5. **Shadow ≥ 7 days.** Daily, read-only:
   `EXEC SoCalGas.arm.usp_CompareArmToMako @TablePair = N'DailyOpsLatest';` (also `DailyOpsVersions`,
   `MaintenanceVintage`). Gates G1 (version capture), G2 (final captured), G3 (source-1 mapping and
   capture), G4 (maintenance) per design §10 step 5; no unit failing 3 runs running; validator clean.
6. **Shared Mako schema** (only if marker `DLP_OF_SH3` is absent; 00:15–04:15 CT): SH1, SH2, SH3 from
   `sql/SoCalGas/hotfixes/`. Confirm the next legacy ticks of rows 3, 6–11 succeed with `IsDLP = 0`.
7. **SoCalGas Mako objects:** SC-H1 (`…_MakoSoCalGasLegacyPatch.sql`), SC-H2 (`sql/SoCalGas/005_MergeSoCalGasToMako.sql`).
8. **Switch** (an evening after 22:40 CT), in this order:
   - `sql/SoCalGas/hotfixes/2026-12-18_MakoSoCalGasSwitchLegacyOff.sql`: `vendor.API_Info` 3, 6, 7 →
     `IsActive = 0`;
   - SC-H3 (`…_MakoSoCalGasArchiveAdopted.sql`);
   - take the PG&E checksum for step 9;
   - `…_MakoSoCalGasSwitchDlpOn.sql`: step `Enabled = 1`, then the catch-up until it reports
     `caught up`. If the budget runs out first, re-run it.
9. **Verify:** classified residue only; the daily view shows finals from the floor; the hourly view shows
   the switch day's final as a new vintage; PG&E rows (sources 2, 3, 6–9) byte-identical to a checksum
   taken before the catch-up; no `ADDPROC_FAILED`; a consumer spot-check.
10. **30 days later:** S1 usage check (Query Store / index usage); then `…_MakoSoCalGasDropLegacy.sql`
    and drop `arm.usp_CompareArmToMako`.

**Rollback** (design §9.11; does not affect PGE): `sql/SoCalGas/hotfixes/2026-12-18_MakoSoCalGasSwitchBack.sql`.
It sets the step for `Mako.DLP.merge_socalgas` to `Enabled = 0`, then `vendor.API_Info` 3, 6, 7 →
`IsActive = 1`. DLP rows stay; the SH1-patched legacy proc replaces a source-1 page or source-5 day it
writes. **Re-enabling:** SwitchLegacyOff, SC-H3 (it skips), SwitchDlpOn, then (owner) run
`EXEC SoCalGas.arm.usp_RestampForMako @From = …, @To = …;` over the rollback period so the merge re-sends
the finals the legacy rewrote.
