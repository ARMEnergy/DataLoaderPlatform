# Runbook: ERCOT

ERCOT loads ERCOT's public reports into the `ERCOT` database and feeds Mako's eleven legacy ERCOT
tables (plus two new correction tables) through three merge steps. It replaces `API_Loader` rows 12,
13, 14, 22, 27, 28, 29, 30, 32, 42 and 44, FileDownloader Link source 1 and ExcelParser rows 7, 8, 9,
41 and 43. Design: [`docs/design/ERCOT.md`](../design/ERCOT.md). Vendor behaviour:
[`docs/apis/ERCOT.md`](../apis/ERCOT.md).

⚠ **Status 2026-12-17: built, not deployed.** The `ERCOT` database does not exist yet. The loader is
not in `Platform:EnabledLoaders` and has no watchdog entry and no `RunDeadlineMinutes` entry; all
three are added at cutover, with the release (see "Cutover" below). Every cutover step is an
owner/IT/DBA write to `ARMH-OPSDB01`. Claude never runs one. The code is AI-generated and must be
reviewed by a person before anyone relies on it.

## README

| | |
|---|---|
| Owner | Yaroslav Chekhuta (DataLoaderPlatform) |
| Code | `src/DataLoader.ERCOT/` (module), `src/DataLoader.Core/Sinks/StagedScopeWriter.cs` (shared write path, unchanged) |
| Tests | `tests/DataLoader.ERCOT.Tests/` (fixtures: small cuts of the live probes in `scratchpad\probes\ERCOT\`, credential-scanned) |
| SQL | `sql/ERCOT/001`–`004`, `999`; Mako merge procs `sql/ERCOT/005`–`007` (run at the cutover); Mako hotfixes EH1–EH5, EH7 and DropLegacy in `sql/ERCOT/hotfixes/`; `sql/Core/hotfixes/2026-12-17_AddERCOT.sql` |
| Environments | DEV: a developer machine against a DEV copy of `ERCOT` (never `ARMH-OPSDB01`). PROD: `ARMH-OPSDB01`, deployed only by `scripts\Release.ps1` after the SQL (see `docs/runbooks/deployment.md`) |
| Runs | Dispatcher cron `7 * * * *` and `17,27,37,47,57 12-13 * * *` Central (34 runs a day), `ScheduleSourceId` 2. The extra 12:xx/13:xx runs only add the probe-gated DAM day; everything else is already done or deferred (blackout hours 11–13) |
| Log | `C:\ETL_Tools\DataLoaderPlatform\Log\ERCOT.log` (the only place stack traces exist) |
| Per-unit record | `core.LoadLog` (LoaderId `ERCOT`). `RecordsProcessed` counts CHANGES only, so 0 is healthy |
| Config | `Loaders:ERCOT` in the release's `appsettings.json` |
| Auth, api.ercot.com | Azure AD B2C token (`id_token`) + `Ocp-Apim-Subscription-Key`. Both from `core.Param`: `ERCOT/TokenUrl` (the WHOLE B2C URL: its query string carries the username, password and client id) and `ERCOT/SubscriptionKey` (the value only). Never in config, chat, logs or email |
| Auth, MIS and dashboard | None (public). The database uses integrated Windows authentication |
| Request budget | api.ercot.com allows ~30 requests per rolling minute per key; the loader paces every request (retries included) at 24/min. ≈ 200 requests a day in steady state, ≤ ~270 per run during the one-off fill (~8,700 requests over ~1 week). MIS: 2 doc lists per run + ~2 downloads a week. Dashboard: 24 reads a day |

**Data.** Every `arm` table carries `IsDeleted`, `ModifiedAtUtc` (stamped only on a real change: it is
the Mako merges' watermark) and `CreatedAtUtc`. Instants are US Central `DATETIMEOFFSET(0)`, derived by
a fixed rule (never a time-zone lookup for an ambiguous label). Every natural key carries its DST
discriminator.

| arm table | Natural key | Source | Rows | Mako target (via `arm.vw_Mako_*`) |
|---|---|---|---|---|
| `arm.ActualSystemLoad` | OperatingDay, HourEnding, DSTFlag | NP6-346-CD data endpoint; archive repair (`Source 'A'`) | 24 a day | `ercot.Actual_System_Load_by_Forecast_Zone` |
| `arm.LoadForecastWeatherZone` | PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model | NP3-565-CD postings (vintages) | 36,864 a day | `ercot.LF_By_Model_Weather_Zone` |
| `arm.LoadForecastStudyArea` | same | NP3-566-CD | 18,432 a day | `ercot.LF_By_Model_Study_Area` |
| `arm.WindPowerForecast` | PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag | NP4-742-CD | 5,184 a day | `ercot.WPP_Hourly_Actual_Forecast_Geo` |
| `arm.SolarPowerForecast` | same | NP4-745-CD | 5,184 a day | `ercot.SPP_Hourly_Actual_Forecast_Geo` |
| `arm.DamSettlementPointPrice` | DeliveryDate, HourEnding, DSTFlag, SettlementPoint | NP4-190-CD | ~27k a day | `vendor.ERCOT_DAM_Settlement_Point_Prices` |
| `arm.DamHourlyLmp` | DeliveryDate, HourEnding, DSTFlag, BusName | NP4-183-CD (one ~22 MB request a day) | ~475k a day | `vendor.ERCOT_DAM_Hourly_LMPs` (step 3) |
| `arm.ScedLmp` | ScedTimestamp, RepeatHourFlag, SettlementPoint | NP6-788-CD | ~340k a day | `vendor.ERCOT_LMPSROSNODENP` (step 2) |
| `arm.RtmHubZonePrice` | date, hour, interval, flag, point name, point type | MIS NP6-785-ER annual workbook (13061) | ~806k a year | `vendor.ERCOT_RTM_Load_Zone_Hub_Prices` |
| `arm.DamHubZonePrice` | date, HE, flag, point | MIS NP4-180-ER annual workbook (13060) | ~131k a year | `vendor.ERCOT_DAM_Load_Zone_Hub_Prices` |
| `arm.FuelMix` | GenDateTime (verbatim, with its offset), Fuel | fuel-mix dashboard (all 10 fuels) | 2,880 a day | `ercot.Fuel_Mix` (pivoted) |
| `arm.PriceCorrection` | Endpoint + delivery label + point + PriceCorrectionWall | NP4-196-M `_spp`/`_eblmp`, NP4-197-M `_spp` | rare | `vendor.ERCOT_Price_Corrections` (new) |
| `arm.ScedPriceCorrection` | ScedTimestamp, RepeatHourFlag, SettlementPoint, PriceCorrectionWall | NP4-197-M `_splmp` | rare | `vendor.ERCOT_SCED_Price_Corrections` (new) |

Side tables: `arm.ArchiveDocument` (every archive document a unit loaded, `fallback`/`repair`),
`arm.AnnualDocument` (every applied annual DocID), `arm.FuelMixMonthlyCapacity`, `arm.ApplyLog`,
`arm.StageHold` (shrink-guard trips). Reference: `arm.CentralCalendar` (2010–2040), `arm.FuelMixFuel`.

Things consumers must know:
- **The fall-back day has TWO forecast postings at 01:30 (LF) / ~01:55 (WPP, solar).** Only the archive
  tells them apart (`…_csv` = CDT, `PostedRepeatFlag` 0; `…_xhr_csv` = CST, 1). Both are kept.
- **Prices are as first published.** Corrections live in their own tables and are never applied to the
  node prices. The annual hub/zone files DO carry corrections (ERCOT republishes them weekly).
- **Fuel mix `GenDateTime` is the dashboard's stamp, verbatim.** It is not called a start or an end:
  Mako's stamps line up with interval END until 2026-08-27 16:00 CT and START after it.
- **Solar labels the spring-forward day 1, 3…24; everything else 1, 2, 4…24.**

**Diagram.**

```mermaid
flowchart TD
    subgraph Sources
        API["api.ercot.com<br/>data endpoints + archive<br/>(B2C token + subscription key, 24 req/min)"]
        MIS["www.ercot.com MIS<br/>annual hub/zone workbooks<br/>(13061 RTM, 13060 DAM)"]
        DASH["www.ercot.com<br/>fuel-mix dashboard JSON"]
    end

    subgraph Loader["ERCOT loader (dispatcher :07 hourly + DAM window 12:17-13:57)"]
        ENUM["enumerate: load history, DAM/ASL size=1 probes,<br/>MIS doc lists, applied DocIDs"]
        UNITS["units in tier order: DAM fresh, SCED recent, forecast recent,<br/>fuel mix, ASL fresh, annual, fall-back pair, daily pass,<br/>settled, audit, fill (deferrable)"]
        READ["read -> verify (echo, fields, completeness)<br/>-> archive repair (R6) -> stage -> apply ONCE"]
        CB{{"api.ercot.com circuit breaker:<br/>2 consecutive slow 5xx/499"}}
        VAL["arm.usp_ValidateLoad (bounded, observational)"]
    end

    API --> ENUM
    MIS --> ENUM
    API --> READ
    MIS --> READ
    DASH --> READ
    ENUM --> UNITS --> READ
    READ -.-> CB
    READ --> ARM

    ARM[("ERCOT.arm.* 13 tables<br/>+ ArchiveDocument, AnnualDocument")]
    ARM --> VAL
    ARM --> VIEWS["arm.vw_Mako_* (R4: every arm->Mako rule)"]

    VIEWS --> M1["step 1 Mako.DLP.merge_ercot"]
    VIEWS --> M2["step 2 Mako.DLP.merge_ercot_sced"]
    VIEWS --> M3["step 3 Mako.DLP.merge_ercot_dam_lmp"]

    M1 --> T1["ercot.* ASL, LF x2, WPP, SPP, Fuel_Mix<br/>vendor.* DAM SPP, DAM/RTM hub/zone<br/>vendor.ERCOT_Price_Corrections, vendor.ERCOT_SCED_Price_Corrections"]
    M2 --> T2["vendor.ERCOT_LMPSROSNODENP"]
    M3 --> T3["vendor.ERCOT_DAM_Hourly_LMPs"]
    T1 --> V["the eleven legacy views (+ two new correction views)"]
    T2 --> V
    T3 --> V
```

## Day-to-day

**"Did it run?"** `Log\ERCOT.log` starts each run with `ERCOT: run start … Central, slot …` and the
unit list by tier, and ends with `ERCOT run complete: N succeeded, S skipped, F failed, D deferred,
X not started; R row(s) changed`. Each unit logs `+I ~U -T`; warnings name the unit.

**What a normal day looks like.**
- Every run (:07): SCED recent window (3 h), each forecast's recent window (3 h), fuel mix.
- 06:07–11:07: the ASL fresh probe for yesterday; the unit runs once the data endpoint has 24 rows, or
  regardless from 12:00 (then it repairs from the archive).
- 04:07: yesterday's SCED day (one ~17 MB request; settles on its first complete read).
- 08:07: the daily correction pass (ASL, forecasts, DAM SPP: 9 hot days each; corrections hot window)
  and the settled day (today − 10). This is the busiest run (~70 requests, ~3 min of pacing).
- 12:07–13:57 (every 10 min): the DAM probes for tomorrow; DAM SPP and DAM LMP load within ~10 min of
  ERCOT's ~12:32 posting. No fill or audit runs 11:00–13:59.
- Sunday ~08:00–09:00: ERCOT republishes the current year's annual workbooks under a new DocID; the
  next run loads them (~14 MB RTM, ~2 MB DAM).
- Saturday 03:07: the weekly audit (DAM LMP today−2..today; SCED today−3..today−2, never yesterday, whose first read runs the same morning; a day whose first read is still pending is not audited). `AUDIT: … changed` in the log
  is evidence about whether those products are really immutable.

**The first week after the deploy** runs the fill (oldest first, at most 40 forecast / ASL / DAM SPP
days, 4 DAM LMP / SCED days and 24 correction months per run): forecasts and DAM SPP in ~2 days, DAM
LMP and SCED in ~6–7 days, plus the three fall-back pairs (2024-11-03, 2025-11-02, 2026-11-01) and all 34
annual documents on the first run.

**Validation findings** are logged after each run as `ERCOT validation WARN …` / `INFO …` (checks 1–8 of
design §8.7). Full checks, on demand, off-peak: `EXEC ERCOT.arm.usp_ValidateIntegrity;`.

## Support runbook (design §10)

| Symptom | What to do |
|---|---|
| Run stopped: 401 after refresh / 403 / token failure (`ERCOT token request refused`, `answered HTTP 401 again after a token refresh`) | Credential or subscription problem. Check `core.Param` `ERCOT/TokenUrl` and `ERCOT/SubscriptionKey` against the vendor portal; rotate there, then update the rows (never in chat). Units not yet started opened no load-log row and run next time |
| Run stopped: 429 storm (`HTTP 429 answers this run (Max429PerRun 20)`) | Something else spends the key (design §13 item 10), or ERCOT lowered the limit. Lower `RequestsPerMinute` in a config release |
| DAM day failed at 17:07 (`0 rows: the day is not published`) | ERCOT has not posted, or the endpoint lags. Check the archive/MIS; the next run retries the stable key automatically. This failure email replaces the legacy 'ERCOT Loader Complete' mail (E5) |
| Run failed with `ercot;api-circuit-open;run=…` | api.ercot.com is in an outage: two consecutive slow 5xx/499 or per-attempt timeouts (a fast 5xx is neutral; only a non-5xx answer resets the count). Nothing to do: MIS and the dashboard still loaded, and the next run retries. If it persists past a day, check ERCOT's status page. A hung token host is NOT this: it stops the run as a token failure (first row) |
| Unit failed: `repair budget exhausted after …s … Last vendor error: …` | The unit had no time left for another archive request (one request's worst case plus the 900 s apply must fit `WorkUnitTimeoutSeconds`). The message names the vendor error that made the repair necessary; the next run retries the unit from scratch |
| Forecast or ASL unit failed: `missing in data endpoint and archive` | Vendor outage; it retries daily (the complete postings of the unit were applied). A forecast posting published short **identically** in both sources is applied automatically, with a `PUBLISHED SHORT` warning (nothing to do). A posting ERCOT never published, or one where the two sources still disagree after a few days, goes into `KnownVendorGaps` (config) with its report, `PostedWall` (or `Date`), the observed row count and a reason |
| Fall-back unit failed: `not exactly … _csv and one _xhr_csv` / `_xhr_csv docId … is not greater` | Vendor naming changed. Inspect the archive list; do not hand-load |
| Annual unit failed: non-zip body (`did not answer a document`) | MIS maintenance (Thursdays ~16:00–18:00) or an expired DocID; the next run retries. Never mark it done |
| Annual: `MIS lists DocID …, LOWER than DocID … already applied; skipped` (warning) | The list went backwards. Nothing is built for it (the apply would refuse 51605). Check the MIS list; if it persists, ask ERCOT |
| Annual: `MIS unavailable (…); the report is skipped this run` (warning) | Maintenance, or the doc list gave no answer within 60 s on 2 attempts. Validator check 5 catches anything longer than a week |
| `list-failed` unit (`ResponseFaultList` / `EMPTY list`) | The reportTypeId is refused or wrong. Check `ErcotReports` (13061/13060) against API §2 |
| Shrink guard 51603 (`SHRINK GUARD`) | `arm` holds a key the vendor no longer serves. Confirm on the vendor side; if real, run once with `MaxDeleteFraction` raised (an on-demand run with a config release), then restore 0. The stage is kept: `SELECT * FROM ERCOT.arm.StageHold ORDER BY 1 DESC;` |
| Dashboard shape failure (`the dashboard changed`) (E4) | The dashboard changed. Compare with API §5 and update `ErcotFuelMix`; intervals older than ~2 days are lost |
| `VINTAGE CHANGED` / `AUDIT: … changed` warning | Evidence against the immutability assumption (design §13 item 5); report it |
| `does not echo the request (injected: …)` | The vendor ignored or injected a filter (NP4-183/NP6-788 inject "today"). Nothing applied; not retried. Compare with API §1.5 |
| `the response's fields[] changed` | A contract change. Nothing applied. A reviewed addition goes into `AllowedExtraFields:<report>`; a renamed field needs the descriptor (`ErcotReports`) |
| `priceCorrectionTime is not range-filterable on …` | That correction endpoint lacks the range flag (design §5.8, still a queued probe for `_eblmp`/`_splmp`). Set its descriptor's `CorrectionTimeRange = false` (delivery-date fallback window of `CorrectionsFallbackDaysBack`) in a code release |
| SCED day failed: `gap(s) over ScedMaxGapMinutes 15 not listed in KnownVendorGaps: 65.0 min from 09:55:12` | Check the vendor's SCED runs for that day. If ERCOT has the same gap, add `{ "Report": "sced", "Date": "2026-01-08", "GapStart": "2026-01-08T09:55:00", "MaxGapMinutes": 65, "Reason": … }` to `KnownVendorGaps`: `GapStart` is the run BEFORE the gap (the day's 00:00 for a gap at the start), matched to the minute, and the size must match within a minute; any other gap that day still fails |
| A correction endpoint stopped (`corrections/rtm_price_corrections_splmp stopped: HTTP 404`) | The path of that endpoint moved (all four paths and field names were confirmed live on 2026-12-18, design §8.6). Only that endpoint stops; the others keep loading. Fix the descriptor in `ErcotCorrectionEndpoints` |
| An `ADDPROC_FAILED` for `merge_ercot` / `merge_ercot_sced` / `merge_ercot_dam_lmp` | The load worked; the Mako merge did not. See `docs/runbooks/watchdog-findings.md` § ADDPROC_FAILED; each step can be disabled on its own (rollback below) |

## Settings worth knowing (`Loaders:ERCOT`)

| Setting | Shipped | Note |
|---|---|---|
| `EnabledReports` | all 12 | `asl`, `lf-study-area`, `lf-weather-zone`, `wpp`, `solar`, `dam-spp`, `dam-lmp`, `sced`, `rtm-hubzone`, `dam-hubzone`, `fuelmix`, `corrections` |
| `TokenUrl` / `SubscriptionKey` | `SEE_DB` | `core.Param` rows `ERCOT/TokenUrl`, `ERCOT/SubscriptionKey` |
| `DaysBack` / `SettledAfterDays` | 10 / 10 | The platform default, explicit. DAM LMP and SCED settle on their first complete read (ER11); annual files are DocID-keyed; corrections use 10/10 on the CORRECTION-TIME axis |
| `RequestsPerMinute` / `Max429PerRun` | 24 / 20 | Above ~28 invites 429 storms and run stops |
| `RecentHours` / `ScedRecentHours` / `RepairAfterMinutes` | 3 / 3 / 120 | A posting overdue by 120 min is repaired from the archive |
| `CorrectionHourCentral` | 8 | The daily pass |
| `AslFirstHourCentral` / `AslDeadlineHourCentral` | 6 / 12 | |
| `DamFirstHourCentral` / `DamDeadlineHourCentral` | 12 / 17 | Below 17 fails days ERCOT posts late (16:11 seen) |
| `ScedSettleHourCentral` / `ScedMaxGapMinutes` | 4 / 15 | |
| `CorrectionsEndpoints` / `CorrectionsFallbackDaysBack` | the four of design §5.8 / 200 | |
| `AuditDayOfWeek` / `AuditHourCentral` / `DamLmpAuditDays` / `ScedAuditDays` | Saturday / 3 / 3 / 2 | `null` turns the audit off |
| `FillFrom` | ASL, forecasts 2023-12-11; DAM SPP 2023-12-13; DAM LMP 2025-06-18; SCED 2025-08-01 | Lowering it is a config release; the fill picks the older days up on its own (ER2) |
| `FillMaxUnitsPerRun` / `RunSoftCapMinutes` / `FillBlackoutHoursCentral` | 40 (forecasts, ASL, DAM SPP), 4 (DAM LMP, SCED), 24 (corrections) / 30 / [11, 12, 13] | `0` stops that report's fill |
| `KnownVendorGaps` | RTM 2013-11-03 HE 2 interval 1 N | Support lever; see the support table |
| `AllowedExtraFields` | `{}` | Reviewed field additions per report |
| `MaxDeleteFraction` | 0 | Any would-be tombstone refuses (51603) |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` / `SlowFailureSeconds` | 300 / 3 / 5000 / 60 | Per attempt; must exceed the gateway's 240 s cut |
| `WorkUnitTimeoutSeconds` / `ApplyCommandTimeoutSeconds` | 2400 / 900 | Must exceed 4 × 300 + 35 + 900 = 2,135 s (a test pins it) |
| `MaxConcurrentWorkUnits` / `StageBatchRows` / `StaleStageHours` | 2 / 10000 / 24 | |
| `ValidateAfterRun` / `ValidationCommandTimeoutSeconds` | true / 120 | Observational; never fails the run |

`DateFrom`/`DateTo` are ignored. On-demand runs use the same keys AND the same hour gates as a
scheduled run at that hour (design §3.1): an on-demand run at 05:00 does not run the 08:00 daily pass.
MIS requests run one at a time (doc lists with a 60 s budget and one retry); a dashboard 429 is never
retried.

## Cutover (design §10; owner/IT/DBA only)

All writes to `ARMH-OPSDB01` are made by the owner, IT or the DBA. Every script is parse-checked
(`scripts\Test-SqlParses.ps1`), compile-checked on DEV under `SET NOEXEC ON` with a positive control,
and reviewed by a person.

1. **Prepare (read-only).** Close design §13 (above all items 1–4, 16, 17). Capture every view, proc
   and grant definition (the revert baseline).
2. **Deploy `ERCOT`** (IT/DBA): `sql/ERCOT/001` (starts `USE [master];`) → `002` → `003` → `004`. Add
   the database to the backup plan; size the data volume first (F:\ is 94% full).
3. **Secrets** (owner): two `core.Param` rows, copied in SQL from `vendor.API_Info` without displaying
   them (`TokenUrl` from id 22; `SubscriptionKey` = the part after the first comma).
4. **Release and register** (owner), in this order: commit and push `ERCOT` in
   `Platform:EnabledLoaders`, `Platform:Watchdog:Loaders:ERCOT { "MaxGapHours": 3 }` and
   `Platform:RunDeadlineMinutes:ERCOT: 50` (also add ERCOT to `RunDeadlineConfigTests.Expected`); run
   `scripts\Release.ps1`; run `scripts\Generate-Launchers.ps1` for `ERCOT.cmd`; then
   `sql/Core/hotfixes/2026-12-17_AddERCOT.sql` and its ENABLE statement. The three merge steps are
   `Enabled = 0`.
5. **Shadow ≥ 14 days, including two Sundays.** Daily gates with `EXEC ERCOT.arm.usp_CompareArmToMako
   @Date = …, @TablePair = N'…';` (read-only on Mako; `@Date` is required for `DamLmp` and `Sced`). Gate
   for EH3: the three fall-back units of each forecast report are done. Before the fill reaches them,
   read the ten SCED days with a > 15 min gap in Mako (design §5.11) and list any vendor gap.
6. **Small and in-place Mako changes** (00:15–04:15 CT): EH1, EH2, EH4. Confirm the next legacy ticks
   and ExcelParser passes succeed.
7. **Builds:** EH3a and EH5a populate (resumable; may span nights).
8. **The switch** (an evening after 18:07 CT), upstream first. Steps 1–3 are
   `sql/ERCOT/hotfixes/2026-12-18_MakoErcotSwitchLegacyOff.sql`, run once per stage. Each run does one
   stage, or says "re-run" and changes nothing:
   1. `vendor.API_Info` 12, 13, 14, 22, 27, 28, 29, 30, 32, 42, 44 → `IsActive = 0`;
   2. after the next FileDownloader Link pass (:47) drains the queue, `download.FileDownloader_Info`
      Id 1 → `IsActive = 0` (it stays inactive for good: `docs/runbooks/filedownloader.md`);
   3. once ExcelParser has finished the files on the share, ExcelParser rows 7, 8, 9, 41, 43 inactive;
   4. final EH3a/EH5a populate, then EH3b and EH5b (swaps, grants re-issued);
   5. EH6 (cursor table and the three procs), then EH7 (views);
   6. `…_MakoErcotSwitchDlpOn.sql`: steps 1, 2, 3 → `Enabled = 1`, then the catch-ups until each
      reports `caught up` (`merge_ercot` 3,600 s, then `merge_ercot_sced` and `merge_ercot_dam_lmp`
      overnight, one after another). If a budget runs out first, re-run it.
9. **Verify.** Only classified residue in the comparison. Each design §5.11 refill is in Mako (hub/zone
   2025-11-02..12-31; DAM SPP 2024-11-03, 2025-11-02, 2026-11-01; ASL 2026-10-30 and 2024-11-03 HE 2;
   the 23 SCED intervals and 8 repeated-hour runs; both fall-back postings 2024–2026; the 141 forecast
   posting-hours of `scratchpad\probes\ERCOT\verify\B_gaps_forecasts.csv`). No `ADDPROC_FAILED`. Grants
   intact. Tell the 'ERCOT Loader Complete' recipients (including `powerbi_svc@armenergy.com`, an open
   owner question) and the owner of `ARM\ARM-Power_svc`.
10. **Later** (≥ 30 days): EH DropLegacy; drop `arm.usp_CompareArmToMako`.

**Rollback** (design §9.7), per step, downstream first (step disabled → ExcelParser row active →
FileDownloader source 1 active → `API_Info` row active), with
`sql/ERCOT/hotfixes/2026-12-18_MakoErcotSwitchBack.sql` (`@RollBackStep1`/`2`/`3`, all 1 by default):
- step 1 `merge_ercot`: `API_Info` 12, 13, 14, 22, 27, 28, 29, 30, 32; ExcelParser 7, 8, 9;
- step 2 `merge_ercot_sced`: `API_Info` 44; ExcelParser 43;
- step 3 `merge_ercot_dam_lmp`: `API_Info` 42; ExcelParser 41.

The swaps (EH3, EH5), the DAM SPP index (EH2) and the fuel-mix key (EH1) are not reverted; the patched
legacy procs write the new shapes, so the views keep working.
