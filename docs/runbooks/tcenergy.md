# Runbook: TCEnergy

TCEnergy loads TC Energy's public NGTL feeds into the `TCEnergy` database, and feeds Mako's four
legacy TC Energy tables and views through two merge steps. It replaces `API_Loader` rows 16, 23, 24
and 25. Design: [`docs/design/TCEnergy.md`](../design/TCEnergy.md). Vendor behaviour:
[`docs/apis/TCEnergy.md`](../apis/TCEnergy.md).

⚠ **Status 2026-12-16: built, not deployed.** The `TCEnergy` database does not exist yet, and the
loader is not in `Platform:EnabledLoaders`, has no watchdog entry and no `RunDeadlineMinutes` entry.
All of those are added at cutover, with the release (see "Cutover" below). Every cutover step is an
owner/IT/DBA write to `ARMH-OPSDB01`. Claude never runs one. The code is AI-generated and must be
reviewed by a person before anyone relies on it.

## README

| | |
|---|---|
| Owner | Yaroslav Chekhuta (DataLoaderPlatform) |
| Code | `src/DataLoader.TCEnergy/` (module), `src/DataLoader.Core/Sinks/StagedScopeWriter.cs` (shared write path, unchanged) |
| Tests | `tests/DataLoader.TCEnergy.Tests/` (owned by CODE_TESTER; fixtures are the live bodies in `scratchpad\probes\TCEnergy\`) |
| SQL | `sql/TCEnergy/001`–`004`, `999`; Mako merge procs `sql/TCEnergy/005`–`006` (run at the cutover); Mako hotfixes H1–H4, H7, H7b and DropLegacy in `sql/TCEnergy/hotfixes/`; `sql/Core/hotfixes/2026-12-16_AddTCEnergy.sql` |
| Environments | DEV: a developer machine against a DEV copy of `TCEnergy` (never `ARMH-OPSDB01`). PROD: `ARMH-OPSDB01`, deployed only by `scripts\Release.ps1` after the SQL (see `docs/runbooks/deployment.md`) |
| Runs | Dispatcher cron `5,20,35,50 * * * *` Central (96 runs a day), `ScheduleSourceId` 2. Most runs cost one conditional GET (a 304) and take seconds |
| Log | `C:\ETL_Tools\DataLoaderPlatform\Log\TCEnergy.log` (the only place stack traces exist) |
| Per-unit record | `core.LoadLog` (LoaderId `TCEnergy`). `RecordsProcessed` counts CHANGES only, so 0 is healthy |
| Config | `Loaders:TCEnergy` in the release's `appsettings.json` |
| Auth | None to the vendor (all four feeds are anonymous). The database uses integrated Windows authentication. There is no `core.Param` row and no secret |
| Fair use | About 133 small requests a day (≈ 1.3 MB), plus a one-off GDSR backfill of ~1,925 requests over the first ~5 hours. Concurrency 2. A 429 stops the run |

**Data.** Every `arm` table carries `IsDeleted`, `ModifiedAtUtc` (stamped only on a real change: it is
the Mako merge's watermark) and `CreatedAtUtc`. Vendor instants are stored in US Central as
`DATETIMEOFFSET(0)`.

| arm table | Natural key | Source | Rows | Mako (via the `arm.vw_Mako_*` view) |
|---|---|---|---|---|
| `arm.GdsrDay` | GasDay | GDSR JSON header (`asofDay`, `toleranceLastChanged`, both texts kept) | 1 a day | none (no Mako table stores `AsOf`) |
| `arm.GdsrValue` | GasDay, Field | GDSR JSON: 23 `volume` fields + `linepackChange`; Volume/Prorated/Eight and their `difference` | 24 a day, ≈ 46k | `vendor.TC_Energy_Gas_Day_Summary` (#16) and, derived at 35.30096, `canada.NGTL_GP_MMCF` (#23) |
| `arm.DopVersion` | ScheduledDate, ContentHash | Every distinct DOP publication (T3), from the JSON polling and the vendor's history file | ≈ 2,700 dates | `canada.TC_Energy_NGTL_E6M3` (#24): the latest version of each date |
| `arm.DopValue` | ScheduledDate, ContentHash, Area, Metric | The 24 values of each version: raw text, canonical text, number, unrestricted flag | 24 per version | (as above) |
| `arm.ChartDay` | GasDay | The capability / historical-flow chart CSV, ~18-month rolling window | ≈ 870 live | `canada.TC_Energy_NGTL_Outages` (#25) |

Reference tables seeded by `001`: `arm.GdsrField` (the GDSR catalog and its Mako mappings),
`arm.GdsrFieldSign` (the 2021-11-15 sign flip per source and field), `arm.DopArea` (`neda` is displayed
as **OSDA**). Logs: `arm.ChartFileLoad` (one row per chart apply), `arm.StageHold` (guard trips).

Things consumers must know:
- **GDSR `eight` holds the NEXT gas day's 08:00 nominations** (D+1), stored under D as published. The
  HTML's `08:00 NOM` column does the same, so nothing is shifted.
- **Signs flip at gas day 2021-11-15.** Values are stored as published; `IsLegacySignConvention` flags
  the old era and the Mako views normalise it. `willowValley`, `totalSDAccount` and `totalOBAAccount`
  cannot be classified and are NOT normalised (TC11).
- **DOP "unrestricted" is NULL plus the text**, never 0. `"331 (…)"` carries 331 and keeps the text.
- `arm`'s `totalExportDeliveries` is the JSON quantity. It is NOT the HTML's
  `Total Export Deliveries (Gross)` row, which Mako never held and which cannot be derived.

**Diagram.**

```
TC Energy (public, anonymous)
  www.tccustomerexpress.com (IIS)                    f51561ras5.execute-api...amazonaws.com/production (API Gateway)
    alberta/dashboard/ngtl-dop-dashboard.json          gdsr?date=yyyy-MM-dd   (one gas day per request)
    alberta/dashboard/ngtldash.csv  (DOP history)      chart/csv              (rolling ~18-month window)
        |                                                   |
        v                                                   v
TCEnergy loader (dispatcher :05/:20/:35/:50 Central, concurrency 2), in run order:
  1. DOP    GET If-None-Match=<arm.usp_GetDopLatestEtag>  -> 304: nothing | 200: unit dop;lm=<Last-Modified UTC>
  2. GDSR   fresh  D=today-1   gdsr;day=D;run=yyyyMMddHH   (hourly; 500 "not enough data"/502 = "not yet", 0 rows)
            hot    today-9..-2 gdsr;day=D;run=yyyyMMdd     (daily correction pass)
            settled today-10   gdsr;day=D                  (once)
            fill   2021-09-10.. gdsr;day=D                 (no completed key; 100 a run, oldest first)
  3. chart  chart;slot=yyyyMMdd-HH  at 07 / 13 / 19 Central (whole window)
  4. DOP history  dop-history;run=yyyyMMdd  from 11:00 Central (whole file, never deletes)
  each unit: validate everything -> stage (arm.<T>_Stage, LoadToken) -> apply ONCE (arm.usp_Apply_<T>)
  after the run: arm.usp_ValidateLoad (bounded, observational)
        |
        v
arm.GdsrDay/GdsrValue, arm.DopVersion/DopValue, arm.ChartDay
        |
        v   R4: every arm->Mako rule lives once, in a view
arm.vw_Mako_GasDaySummary   arm.vw_Mako_NgtlE6M3   arm.vw_Mako_NgtlOutages   arm.vw_Mako_NgtlGpMmcf (35.30096, DECIMAL rounding)
        |                         |                       |                          |
        +----------- core.AdditionalProcesses step 1 -----+           step 2 --------+
                     Mako.DLP.merge_tcenergy                          Mako.DLP.merge_tcenergy_gpmmcf
                     (Enabled = 0 until the switch)                   (Enabled = 0 until G-T1 passes)
        |                         |                       |                          |
        v                         v                       v                          v
vendor.TC_Energy_Gas_Day_  canada.TC_Energy_NGTL_E6M3  canada.TC_Energy_NGTL_Outages  canada.NGTL_GP_MMCF
Summary (#16)              (#24)                       (#25)                          (#23)
vendor.v_TC_Energy_Gas_    canada.V_TC_Energy_NGTL_    canada.V_TC_Energy_NGTL_        canada.V_NGTL_GP_MMCF
Day_Summary                Transport                   Outages (WCSB dashboard grant)  (table: WCSB dashboard grant)
```

## Day-to-day

**"Did it run?"** `Log\TCEnergy.log` ends each run with
`TCEnergy run complete: N succeeded, M already done, F failed, R row(s) changed`. Before it, the
pipeline lists the run's units and windows (`today … Central, slot …; GDSR fresh …, hot …, settled …,
fill …`), and each unit logs its outcome (`+I ~U -T`).

**What a normal day looks like.**
- Most runs: the DOP GET answers 304, the GDSR fresh key for the hour is already done, and nothing
  else is due. The run takes seconds and reports 0 changes.
- 00:05: the GDSR daily correction pass (8 hot days + 1 settled day).
- Each hour: the fresh day D−1 is read once. Until ~08:05 CST it answers 500 "There isn't enough
  data" (`not yet published`, a success with 0 rows). v1 lands ~08:05 CST, v2 ~08:35, and the final v3
  ~10:02 CST (11:02 CDT); the next hourly read applies each.
- ~08:25 CST (09:25 CDT): the day's DOP publication; again whenever TC Energy republishes it intraday.
- 07:05 / 13:05 / 19:05: the chart. Most reads change a handful of future days and recent actuals.
- 11:05: the DOP history file. It usually changes nothing (it lags the JSON by a day or more).

**The first day after the deploy** runs the GDSR fill: ~1,925 gas days at 100 per run, so about
20 runs (~5 hours). The first history-file read is the DOP backfill (2019-10-24 →, minus the 35 dates
the vendor's file lacks).

**Validation findings** are logged after each run as `TCEnergy validation WARN …` / `INFO …`: GDSR days
missing in [today − 9, today − 2], the newest DOP date after 12:00 Central, the history file's last
ordinal vs the JSON's latest version, the chart's last load (≤ 26 h), contiguity and actual flows in
[today − 45, today − 3], stale stage tokens, DOP percent fields with text. Full checks, on demand,
off-peak: `EXEC TCEnergy.arm.usp_ValidateIntegrity;`.

## Support runbook (design §10)

| Symptom (in the unit's `core.LoadLog` message) | What to do |
|---|---|
| **A GDSR hot day fails** (`HTTP 500 … at or before today − 2` or `HTTP 502 after the retry policy`) | Late vendor publication or a fault. If the day is still unpublished at D+3, check the vendor app (`my.tccustomerexpress.com`, GDSR view). For a confirmed permanent hole, add the date to `GdsrKnownMissingDays` (a config release); every GDSR tier (fresh, hot, settled, fill) then skips it |
| **The same fill days fail every day** | A fill day whose settled key already failed today is skipped until tomorrow (`… failed earlier today and wait for tomorrow` in the log), so the fill keeps advancing; each such day still fails, and alerts, once a day. Find the cause in its message: a vendor hole → `GdsrKnownMissingDays`; a `toleranceLastChanged` before 2007-03-11 → extend `AlbertaTime` (design §13 item 17) |
| **`SILENT CLAMP`** (`asked for gas day X, the vendor answered data.gasDay Y`) | The vendor ignored the `date` parameter and served the latest day. Nothing was applied. If it persists, the API changed: compare with API §3 before changing anything |
| **GDSR `OLDER VERSION refused (51605)`** | Not expected: no caching was observed (§13a item 13). The next read retries. If it persists, look at `X-Cache` for `gdsr` in `Log\TCEnergy.log` |
| **`… is missing (a known field; drift or truncation)`** / `is String, not a number` | The GDSR JSON changed shape. Nothing was applied. Compare with API §3.2; a renamed field needs `arm.GdsrField` and `TCEnergyEndpoints.GdsrFields` changed together |
| **`unknown vendor field '…' is stored … but not mapped`** (warning) | A new GDSR field. It is stored in `arm.GdsrValue`. To send it to Mako, add it to `arm.GdsrField` (seed in `001`), then re-stamp the affected days' `ModifiedAtUtc` with an owner script so the merge re-derives them |
| Someone needs **`Total Export Deliveries (Gross)`** | It was never in Mako and cannot be derived (design §9.4). `arm`'s `totalExportDeliveries` is the JSON quantity, which differs from the HTML row |
| **Chart `GUARD TRIPPED (51603)` … HORIZON GUARD** | The vendor shortened the forward window. Nothing changed; the stage is kept (`SELECT * FROM TCEnergy.arm.StageHold ORDER BY HeldAtUtc DESC;`). Confirm on the site, set `ChartAllowHorizonShrink: true` for one release, then set it back |
| **Chart header or field-count failure** (`has 28 field(s)`, `header is not the expected 27 names`) | The vendor changed the CSV, or a description now contains a comma (the CSV is unquoted, so nothing is guessed). Compare with API §6.1 and update `TCEnergyEndpoints.ChartColumns` |
| **`chart body covers … but Content-Disposition says …`** | A truncated file. Nothing applied; the next read retries |
| **`chart window starts …, later than … (today − ChartMinPastDays)`** | The vendor shortened the past window. Nothing applied. Confirm on the site before lowering `ChartMinPastDays` (below ~40 it would cut into the 39-day revision zone) |
| **`dop: the conditional GET failed`** (`dop;fetch-failed;run=…`) | The next run re-probes. Persistent: check the file in a browser |
| **`scheduledDate … is outside [today − 7, today + 1]`** | The DOP file is stale or broken. Nothing applied; the key stays open and every run retries until the vendor publishes |
| **DOP percent-text warning** | A FT/IT percent field carried text (never seen in 2,711 history rows). Review it; extend `DopValueGrammar` if it is a new pattern |
| **`the history file is STALE`** | The vendor's `ngtldash.csv` has not been rewritten for over 7 days. The JSON polling is the primary record, so nothing is lost; tell the owner |
| **`Run STOPPED`** | A 401/403/407 (a WAF or proxy: the feeds are anonymous) or a 429 (fair use), from either host. Units not yet started opened no load-log row and run next time |
| **`Endpoint … STOPPED`** | A 404: the path moved. Check API §1 and the vendor's pages; update `AwsBaseUrl`/`WebBaseUrl` or the path in `TCEnergyEndpoints` |
| **`not finished within its …s fetch budget`** | The request and its retries outlived the fetch deadline (`WorkUnitTimeoutSeconds` minus staging and the apply). The message names the last problem; the next run retries |
| **`arm.GdsrField` mapping change** | After the seed update, an owner script re-stamps the affected days' `ModifiedAtUtc`, so the merge re-derives them |
| **An `ADDPROC_FAILED`** for `merge_tcenergy` / `merge_tcenergy_gpmmcf` | The load worked; the Mako merge did not. See `docs/runbooks/watchdog-findings.md` § ADDPROC_FAILED; each step can be disabled on its own (rollback below) |

## Settings worth knowing (`Loaders:TCEnergy`)

| Setting | Shipped | Note |
|---|---|---|
| `EnabledEndpoints` | `gdsr`, `dop`, `dop-history`, `chart` | The run order is fixed in code: dop → gdsr → chart → dop-history |
| `DaysBack` / `SettledAfterDays` | 10 / 10 | The platform default, explicit. GDSR floors 2/2 (v3 is final by D+1 ~16:02 UTC): a lower setting can never freeze v1/v2 |
| `GdsrHistoryStart` | 2021-09-10 | The vendor's first gas day (2021-09-09 answers 502) |
| `FillSettledZone` / `FillMaxUnitsPerRun` | true / 100 | `0` turns the GDSR backfill off |
| `GdsrKnownMissingDays` | `[]` | Confirmed permanent holes the fill skips |
| `DopHistoryHourCentral` | 11 | §13 item 10d (the file's update time) is still pending |
| `ChartReadHoursCentral` | `[7, 13, 19]` | Required. The 19:00 read catches D+1-evening actuals |
| `ChartMinPastDays` / `ChartAllowHorizonShrink` | 45 / false | See the support table |
| `UserAgent` | `ARM-DataLoaderPlatform` | Accepted by both hosts (§13a item 12) |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | 60 / 3 / 5000 | Per attempt, inside the retry policy. Retried: 408, 502 (not on the fresh day), 503, 504, timeouts, resets. Never: 500, 429 |
| `MaxResponseBytes` | gdsr 256 KB, dop 64 KB, dop-history 20 MB, chart 5 MB | ≥ 20× the observed sizes |
| `WorkUnitTimeoutSeconds` | 600 | Must exceed 4 × 60 + 35 backoff + ~35 staging + 120 apply ≈ 430 s; the module warns if it does not |
| `MaxConcurrentWorkUnits` | 2 | Small public endpoints: fair use |
| `ApplyCommandTimeoutSeconds` / `StageBatchRows` / `StaleStageHours` | 120 / 10000 / 24 | |
| `ValidateAfterRun` / `ValidationCommandTimeoutSeconds` | true / 120 | Observational; never fails the run |

`DateFrom`/`DateTo` are ignored. On-demand runs build exactly the same keys and gates as scheduled
runs. Alberta local stamps are converted by a fixed rule table in code (`AlbertaTime`): Alberta has
been UTC-6 year-round since 2026-11-01, and Windows' Mountain zone does not know it. A future
provincial change needs a code release, by design.

## Cutover (design §10; owner/IT/DBA only)

Every script is parse-checked with `scripts\Test-SqlParses.ps1`, compile-checked on DEV under
`SET NOEXEC ON` with a positive control, and reviewed by a person before it runs.
1. **Prepare (read-only):** design §13 items 7 (from Mako #16) and 14 (on DEV). Re-capture the grants
   on the day of step 6.
2. **Deploy `TCEnergy`** (IT/DBA): `sql/TCEnergy/001` (starts `USE [master];`) → `002` → `003` →
   `004`. Add the database to the backup plan.
3. **Secrets:** none.
4. **Release and register** (owner), in this order: commit and push `Platform:EnabledLoaders` +
   `TCEnergy`, `Platform:Watchdog:Loaders:TCEnergy { "MaxGapHours": 2 }` and
   `Platform:RunDeadlineMinutes:TCEnergy: 30` (the platform minimum; also add TCEnergy to `RunDeadlineConfigTests.Expected`); run `scripts\Release.ps1`; run
   `scripts\Generate-Launchers.ps1` for `TCEnergy.cmd`; then run
   `sql/Core/hotfixes/2026-12-16_AddTCEnergy.sql`. The schedule is then live; both merge steps are
   registered with `Enabled = 0`.
5. **Shadow, at least 14 days.** The first day runs the fill (~5 h), the history file and the chart.
   Check daily with `EXEC TCEnergy.arm.usp_CompareArmToMako @TablePair = N'<pair>';` (read-only on
   Mako; pairs `GasDaySummary`, `GpMmcf`, `NgtlE6M3`, `NgtlOutages`). `GpMmcf` is gate **G-T1**
   (design §10 step 5), which decides #23's switch.
6. **Mako schema** (13:00–16:00 Central): H1, H2, H3, H4, each ending with its grant post-check.
   Confirm the next legacy ticks succeed (`IsDLP = 0` rows, nothing new in `vendor.API_Info_Error_Log`).
7. **Mako objects:** H5 and H6 (the merge procs), then H7 and H7b (the views).
8. **Switch** (a weekday after 11:30 Central): run `sql/TCEnergy/hotfixes/2026-12-18_MakoTcEnergySwitchLegacyOff.sql`,
   then `…_MakoTcEnergySwitchDlpOn.sql`. Run both with `@IncludeGpMmcf = 1` only if G-T1 passed.
   - LegacyOff sets `API_Info` 16, 24, 25 to `IsActive = 0`, and 23 with `@IncludeGpMmcf = 1`.
   - DlpOn sets step 1 to `Enabled = 1` (and step 2 with `@IncludeGpMmcf = 1`), then runs the catch-ups
     until each reports "caught up". If a budget runs out first, re-run it.

   If G-T1 passes later, run both again with `@IncludeGpMmcf = 1`.
9. **Verify:** classified residue only in the comparison; the #16 view has yesterday's final, #23 today's
   as-of, #24 today's row, #25's FT-D in TJ; the WCSB dashboard's grants intact; no `ADDPROC_FAILED`; a
   consumer spot-check; list the #24 dates neither the vendor file nor the polling covers (§13 item 18).
10. **Later** (≥ 30 days): `…_MakoTcEnergyDropLegacy.sql`, and drop `arm.usp_CompareArmToMako`.

**Rollback** (design §9.8), per step, with `sql/TCEnergy/hotfixes/2026-12-18_MakoTcEnergySwitchBack.sql`
(`@RollBackMainStep`, `@RollBackGpMmcfStep`; both 1 by default):
- step 1 (#16, #24, #25): `Enabled = 0` on step 1; `API_Info` 16, 24, 25 back to `IsActive = 1`;
- step 2 (#23): `Enabled = 0` on step 2; `API_Info` 23 back to `IsActive = 1`.

The patched legacy procs write the new shapes, so the views keep working. H1's deletion, H3's ×28.3
correction and H4's NULLs are not reverted (they are corrections); the `_Removed` archives hold the
original rows.
