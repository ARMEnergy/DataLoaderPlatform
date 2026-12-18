# Runbook: PGE

PGE loads PG&E Gas Transmission's public Pipe Ranger archives, **Storage Activity** and **Supply &
Demand**, into the `PGE` database: actuals from 2015 (mirrored, corrected in place as PG&E revises them)
and every distinct **forecast version** captured live once the day's plan is posted. It feeds Mako's
shared `vendor.Operations_Forecast` (sources 6–9) through one merge step, and replaces `API_Loader` rows
8–11. Design: [`docs/design/PGE.md`](../design/PGE.md). Vendor behaviour: [`docs/apis/PGE.md`](../apis/PGE.md).
The shared Mako contract with SoCalGas is SoCalGas design §9.1–§9.6; its runbook is [`socalgas.md`](socalgas.md).

⚠ **Status 2026-12-17: built, not deployed.** The `PGE` database does not exist yet. The loader is not in
`Platform:EnabledLoaders`, has no watchdog entry and no `RunDeadlineMinutes` entry; all three are added at
cutover, with the release ("Cutover" below). Every cutover step is an owner/IT/DBA write to
`ARMH-OPSDB01`, and Claude runs none of them. The code is AI-generated and must be reviewed by a person
before anyone relies on it.

## README

| | |
|---|---|
| Owner | Yaroslav Chekhuta (DataLoaderPlatform) |
| Code | `src/DataLoader.PGE/` (module); `src/DataLoader.Core/Time/UsPacificTime.cs` (Pacific rule table, shared with SoCalGas); `src/DataLoader.Core/Sinks/StagedScopeWriter.cs` (shared write path, unchanged) |
| Tests | `tests/DataLoader.PGE.Tests/` (owned by CODE_TESTER; fixtures are the saved bodies in `scratchpad\probes\PGE\`) |
| SQL | `sql/PGE/001`–`004`, `999`; Mako merge proc `sql/PGE/005` (PG-H2, run at the cutover); Mako hotfixes in `sql/PGE/hotfixes/` (PG-H1, PG-H3, DropLegacy, the shared legacy drop); shared SH1–SH3 in `sql/SoCalGas/hotfixes/`; `sql/Core/hotfixes/2026-12-16_AddPGE.sql` |
| Environments | DEV: a developer machine against a DEV copy of `PGE` (never `ARMH-OPSDB01`). PROD: `ARMH-OPSDB01`, deployed only by `scripts\Release.ps1` after the SQL (see `docs/runbooks/deployment.md`) |
| Runs | Dispatcher cron `12,27,42,57 0-1,7-23 * * *` Central (76 runs a day), `ScheduleSourceId` 2. The 00:12–01:57 runs (22:12–23:57 PT) read forecasts only, to catch the announced 11:00 PM PT plan for its own issue day |
| Log | `C:\ETL_Tools\DataLoaderPlatform\Log\PGE.log` (the only place stack traces exist) |
| Per-unit record | `core.LoadLog` (LoaderId `PGE`). `RecordsProcessed` counts CHANGES only, so 0 is healthy |
| Config | `Loaders:PGE` in the release's `appsettings.json` |
| Auth | None to the vendor (anonymous public archive). The database uses integrated Windows authentication of the service account. There is no `core.Param` row and no secret |
| Etiquette | About 190 tiny requests a day (≈ 0.2 MB), serial, at least 2 s apart, `User-Agent: ARM-DataLoaderPlatform`, no cookies kept, gzip. One-off backfill: 286 month requests (4 a run, about a day). 403, 429 or a 503 with `Retry-After` stops the run |

**Data.** Instants are US Central `DATETIMEOFFSET(0)`. `ModifiedAtUtc` is stamped only on a change and is
what the merge walks.

| arm table | Natural key | Content | Mako (via the `arm.vw_Mako_*` view) |
|---|---|---|---|
| `arm.ActualValue` | Endpoint, GasDay, RowOrdinal | The archive's CURRENT value per gas day and row: `Value` (NULL for `N/A`), `RawToken` as published (`1,309`, `-0`, `N/A`), `IsPlaceholder`, `IsDeleted` | Sources 7 (storage) and 9 (S&D), adopted: one vintage per gas day (`vw_Mako_Actual`), gas days ≤ Pacific today − 2 only (PG6) |
| `arm.ForecastVersion` | Endpoint, IssueDate, VersionSeq | One row per DISTINCT forecast version of issue day T (content hash, placeholder zeros included); `FirstSeenAt`/`LastSeenAt`/`SeenCount`, `Horizon`, `ValueSource` `A`; `PlanNum`/`PlanTimestamp` NULL in archive mode | Sources 6 (storage) and 8 (S&D), live-only: the day's latest version (`vw_Mako_Forecast`) |
| `arm.ForecastValue` | Endpoint, IssueDate, VersionSeq, GasDay, RowOrdinal | 4 gas days (T..T+3) × 16 or 31 rows per version | (as above) |

Reference table seeded by `001`: `arm.PgeRow` (47 rows by position: the vendor's labels, including storage
row 12's mislabel, sections, the `N/A`/decimal/placeholder rules and the stored Mako names). Support:
`arm.StageHold` (shrink-guard trips), the two `_Stage` tables.

**Placeholders** (design §5.4). PG&E publishes `0` where a value is not released yet. Such cells are stored
as published with `IsPlaceholder = 1` and never reach Mako:
- actuals, storage: a column whose every row but Base is 0 (all cells flagged); `Working = 0` (Working and Total flagged);
- actuals, S&D: a column whose 31 values are all 0/−0;
- forecasts: storage `Imbalance Gas in Storage`, `PG&E Working Gas in Storage` and `PG&E Total Gas in Storage`
  when 0 on any of T..T+3 (the plan does not forecast inventory). Base and every flow are as published.
A later read with the real value replaces the cell and clears the flag.

Things consumers must know:
- **A forecast vintage is the issue day's LATEST plan**, updated in place during the day (PG1), and is never
  yesterday's plan: a read whose horizon stops at T+2 stores nothing ("plan not yet posted").
- **New storage-forecast vintages have no Imbalance row and no Working/Total row where the plan shows 0.**
- **Storage history follows the 2026-09-14 template** (Working, Base, Total under Inventory) for all of it;
  `Total` always means Working + Base.

**Diagram.**

```
PG&E Pipe Ranger (public, anonymous, CDN; tab-separated text)
  bin/pipeline/storageactivityarchive?start_date=LATER&end_date=EARLIER   (counts BACKWARD from start_date)
  bin/pipeline/supplydemandarchive?start_date=LATER&end_date=EARLIER
        |
        v
PGE loader (dispatcher :12/:27/:42/:57, 00-01 and 07-23 Central; serial, >= 2 s between requests), in order:
  1. forecasts  fc;ep=E;issue=T;slot=yyyyMMddHHmm   T..T+3, every run   (T..T+2 back = plan not yet posted, 0 rows)
     -- the 00:12-01:57 runs stop here (T = the Pacific date, i.e. the previous Central date) --
  2. recent     act;ep=E;recent;run=yyyyMMddHH      [T-3, T-1]  first run of each hour 07-23
  3. hot        act;ep=E;hot;run=yyyyMMdd           [HotFrom, T-4]  first run at or after 13:00
  4. settled    act;ep=E;m=yyyyMM                   the newest month whose last day <= T-10, once
  5. audit      act;ep=E;audit;week=yyyy-Www;part=n [T-120, before the settled month]  Sunday >= 13:00, <= 61-day parts
  6. fill       act;ep=E;m=yyyyMM                   2015-01 onward, oldest first, 4 a run (both endpoints)
  each unit: assert the returned date line = the requested set -> parse every token -> set placeholders ->
             stage (arm.<T>_Stage, LoadToken) -> apply ONCE (arm.usp_Apply_ActualValue / _ForecastValue)
  after the run: arm.usp_ValidateLoad (bounded, observational)
        |
        v
arm.ActualValue                arm.ForecastVersion/ForecastValue
        |                               |
        v   R4: every arm->Mako rule lives once, in a view
arm.vw_Mako_Actual (src 7, 9)   arm.vw_Mako_Forecast (src 6, 8)
        |
        v   core.AdditionalProcesses step 1: Mako.DLP.merge_pge (Enabled = 0 until the switch)
Mako.vendor.Operations_Forecast  (shared with SoCalGas; sources 6-9 only)
        |
        v
vendor.v_Operations_Forecast_PGE_Storage_Actual, ..._Storage_Forecast,
vendor.v_Operations_Forecast_PGE_Supply_Demand_Actual, ..._Supply_Demand_Forecast
```

## Day-to-day

**"Did it run?"** `Log\PGE.log` ends each run with
`PGE run complete: N succeeded, M already done, F failed, R change(s)`. Before it the pipeline lists the
run's units (`T … (Pacific), slot … Central; actual tiers on/off; fill on/off`), and each unit logs its
outcome (`NEW VERSION`, `unchanged (seen again)`, `plan not yet posted`, or the actual range's counts).

**What a normal day looks like.**
- 07:12–~09:30 CT: forecast reads answer `plan not yet posted` until the day's first plan posts ("by
  8:00 AM" PT); then a NEW VERSION per endpoint. Later plans of the day (e.g. ~16:24 PT) are new versions
  too; unchanged reads only move `LastSeenAt`.
- Each hour 07–23: the recent tier re-reads T−3..T−1 (D−1 is released mid-morning, storage inventory later).
- 13:12: the hot pass; on the first of a month's eligibility, its settled read; Sundays the audit.
- 00:12–01:57 CT: forecasts only (the announced 11:00 PM PT plan).

**The first day after the deploy** runs the fill: 143 months × 2 endpoints at 4 a run (about a day).

**Times.** T is the PACIFIC date of the run start (Core's `UsPacificTime`, a fixed US rule table). The
archive has no hours, so DST changes no shape. On the Central fall-back night the 01:xx hour runs twice,
and the second pass is not skipped: it falls on the next Pacific day (00:xx PDT), so its forecast keys carry
a new `issue=`. It is harmless, because no plan for that day is posted yet ("plan not yet posted", nothing stored).

**Validation findings** are logged after each run as `PGE validation WARN …`: gas days in [T−10, T−2]
without their 16 + 31 rows, placeholders older than T−5 (storage) / T−3 (S&D), "no plan captured today"
after 12:00 CT, the S&D/storage invariants over 30 days (information), stale stage tokens. Full checks, on
demand, off-peak: `EXEC PGE.arm.usp_ValidateIntegrity;`.

## Support runbook (design §10)

| Symptom (in the unit's `core.LoadLog` message or the log) | What to do |
|---|---|
| **Layout failure** (`is labelled '…', expected '…'`, `section header '…'`, `token '…' is outside the grammar`, `N/A on a row that does not allow it`, `holds N value(s) for M date(s)`) | PG&E changed the archive. Nothing applied. Compare with API §1.1/§2.1; a new label sequence needs `arm.PgeRow` (seed in `001`) and `PgeDescriptors.Rows` changed together |
| **"no plan captured today"** (validator, after 12:00 CT) | Check the archive horizon on the site (does a T+3 column exist?). A day whose forecast was never captured is lost for good (a past date returns the actual) |
| **`the archive returned …, not the requested …`** (actuals) | A past day not served, the default 8 days, or swapped parameters. Nothing applied; the next run retries. If it persists, compare with API "Request parameters" |
| **`HTTP 301 … MALFORMED date`** (storage) / **`0-byte body … MALFORMED date`** (S&D) | A code fault: dates are formatted by code. Not retried |
| **Placeholder findings** (validator) | The vendor never filled a gas day. Nothing to retry; the value replaces the placeholder if PG&E publishes it later |
| **`SHRINK GUARD TRIPPED (51603)`** (stage KEPT) | Not expected while the label sequence is asserted. Inspect `SELECT * FROM PGE.arm.StageHold ORDER BY HeldAtUtc DESC;` and tell the owner |
| **`OLDER READ refused (51605)`** | Not expected (runs are serialised). The next run re-reads. If it persists, look for two hosts running the loader |
| **`Run STOPPED`** (403/429/503 + Retry-After) | The CDN or a WAF refused the client. Units not yet started opened no load-log row. Lower the cadence (hourly forecast polling outside 05:00–15:00 PT) before retrying, and tell the owner |
| **`ForecastSource '…' is not built`** | Only `Archive` ships. JSON modes wait for the J0 contract and the J1 shadow comparison (design §5.2) |
| **An `ADDPROC_FAILED`** for `merge_pge` | The load worked; the Mako merge did not. See `docs/runbooks/watchdog-findings.md` § ADDPROC_FAILED; rollback below |

## Settings worth knowing (`Loaders:PGE`)

| Setting | Shipped | Note |
|---|---|---|
| `EnabledEndpoints` | `storage`, `supplydemand` | |
| `DaysBack` / `SettledAfterDays` | 10 / 10 | The platform default, explicit. Floors: storage 10/10 (revisions after D+2 observed), S&D 2/2 |
| `RecentActualDays` / `RecentActualHoursCentral` / `CorrectionHourCentral` | 3 / 7..23 / 13 | Actual tiers never run in the 00–01 late window |
| `AuditDays` / `AuditDay` | 120 / Sunday | `0` turns the audit off |
| `ActualHistoryStart` / `FillMaxUnitsPerRun` / `FillSettledZone` | 2015-01-01 / 4 / true | S4. `0` stops the backfill |
| `ForecastDays` / `ForecastSource` | 3 / `Archive` | Both fixed by contract today |
| `UserAgent` | `ARM-DataLoaderPlatform` | |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | 30 / 3 / 5000 | Per attempt. Retried: 408, 502, 503 without Retry-After, 504, timeouts, resets. Never: 200s, 3xx (the storage 301), 403, 429 |
| `MinRequestIntervalMs` / `MaxConcurrentWorkUnits` | 2000 / 1 | Units always run one at a time |
| `MaxResponseBytes` | 256 KB | ~30× the largest body |
| `WorkUnitTimeoutSeconds` | 300 | Must exceed 4 × 30 + 35 backoff + 120 apply = 275 s; the module warns if it does not |
| `MaxDeleteFraction` / `ApplyCommandTimeoutSeconds` / `StaleStageHours` | 0.01 / 120 / 24 | |
| `ValidateAfterRun` / `ValidationCommandTimeoutSeconds` | true / 120 | Observational; never fails the run |

`DateFrom`/`DateTo` are ignored; on-demand runs build exactly the same keys and gates as scheduled runs.

## Cutover (design §10; owner/IT/DBA only)

Every script is parse-checked with `scripts\Test-SqlParses.ps1`, compile-checked on DEV under
`SET NOEXEC ON` with a positive control, and reviewed by a person before it runs.
1. **Prepare (read-only):** design §13; the shared items are in SoCalGas §13a (item 7's DBA timings open).
2. **Deploy `PGE`** (IT/DBA): `sql/PGE/001` (starts `USE [master];`) → `002` → `003` → `004`; backup plan.
3. **Secrets:** none.
4. **Release and register** (owner): commit and push `Platform:EnabledLoaders` + `PGE`,
   `Platform:Watchdog:Loaders:PGE { "MaxGapHours": 7 }` and `Platform:RunDeadlineMinutes:PGE: 30` (the platform minimum; also add PGE to `RunDeadlineConfigTests.Expected`);
   `scripts\Release.ps1`; `scripts\Generate-Launchers.ps1` for `PGE.cmd`; then
   `sql/Core/hotfixes/2026-12-16_AddPGE.sql` (the merge step registers with `Enabled = 0`).
5. **Shadow ≥ 14 days** (two audits). Daily, read-only:
   `EXEC PGE.arm.usp_CompareArmToMako @TablePair = N'Actual';` and `@TablePair = N'Forecast'`. Gates G-A1,
   G-A2, G-F1, G-K per design §10 step 5; no unit failing 3 runs running; validator clean.
6. **Shared Mako schema:** if marker `DLP_OF_SH3` is absent, run SH1 (00:15–04:15 CT), SH2, SH3 from
   `sql/SoCalGas/hotfixes/` and confirm all seven legacy rows still load.
7. **PGE Mako objects:** PG-H1 (`…_MakoPgeLegacyCorrections.sql`), PG-H2 (`sql/PGE/005_MergePGEToMako.sql`).
8. **Switch** (a weekday after 16:00 CT), in this order:
   - `sql/PGE/hotfixes/2026-12-18_MakoPgeSwitchLegacyOff.sql`: `vendor.API_Info` 8–11 → `IsActive = 0`;
   - PG-H3 (`…_MakoPgeArchiveAdopted.sql`), then PG-H1 again;
   - take the SoCalGas checksum for step 9;
   - `…_MakoPgeSwitchDlpOn.sql`: step `Enabled = 1`, then the catch-up until it reports `caught up`. If
     the budget runs out first, re-run it.
9. **Verify:** classified residue only; the actual views reach 2015 and D−2; today's forecast vintage is
   present; SoCalGas rows (sources 1, 4, 5) byte-identical to a checksum taken before the catch-up; no
   `ADDPROC_FAILED`; a consumer spot-check.
10. **30 days later:** S1 usage check; `…_MakoPgeDropLegacy.sql`; the shared legacy drop
    (`…_MakoOperationsForecastDropLegacyShared.sql`) once SoCalGas has also switched; drop
    `arm.usp_CompareArmToMako`.

**Rollback** (design §9.7; independent of SoCalGas): `sql/PGE/hotfixes/2026-12-18_MakoPgeSwitchBack.sql`.
It sets the step for `Mako.DLP.merge_pge` to `Enabled = 0`, then `vendor.API_Info` 8, 9, 10, 11 →
`IsActive = 1`. **Re-enabling:** SwitchLegacyOff, PG-H3 (it skips), PG-H1, SwitchDlpOn. Forecasts resume
above the moved floor by themselves; for actuals (owner) run `EXEC PGE.arm.usp_RestampForMako @From = …, @To = …;` over the rollback
period so the merge re-sends the corrected days the legacy rewrote.
