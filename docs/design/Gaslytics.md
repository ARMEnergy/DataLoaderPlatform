# Gaslytics loader: design (replaces `API_Loader` rows 63, 64, 65)

Status 2026-12-16: stage 2 (design). The owner decided O1–O8 and the V1 target on 2026-12-16
(§13). Nothing is built or deployed, and the `Gaslytics` database does not exist yet. Vendor facts
come from `docs/apis/Gaslytics.md`, cited as "API §n". Any number not in that doc is listed in §12 as
a fact to verify. None is invented.

Gaslytics is the first of six modules absorbed from `etl-tools\API_Loader`. The program is described
in `docs/design/ApiLoaderAbsorption.md`, revised on 2026-12-16 to "feed Mako through a merge proc".
§0 lists the patterns the other five modules copy, and each later section says which pattern it
applies.

**Binding inputs and where each is met**

| Input | Met in |
|---|---|
| A. Mako tables and views keep working, fed by `Mako.DLP.merge_gaslytics` after each run | §8.1–§8.3. Pipeline flows go to **V1, the single target**. V2 is retired (§8.1) |
| B. History stays in Mako; nothing is copied into `Gaslytics` | §4.4. The rebuilt V1 keeps V1's own pre-2025 history (§8.1). `Gaslytics` holds only what the loader and its fill read |
| C. Corrected values | Consumer-visible corrections are listed in §8.8 |
| G1. Full forecast vintage; the view stays filtered to the legacy 14 rows | §4.3, §8.6 |
| G2. `pipelineId` in the pipeline-flows key | §7.1. The rebuilt V1's primary key (§8.5) |
| G3. THR and aggregate rows; the vendor's 5-year Daily window; V1's pre-2021-12-16 history **kept in Mako** | §4.1, §4.4. The V1 rebuild keeps V1's pre-window rows: Daily 2021-06-15..2021-12-15, plus 2014–2021 month-start aggregates (§8.1) |
| G4. Market balances: a recent window daily plus a weekly full refresh | §4.2 |
| G5. Evaluate `pipeline-flows-essentials-delta` | §2.2 |
| G6. Is `flowDate` the gas day? (not blocking) | §12 item 19. `FlowDate` is stored as published, and no key or window depends on the answer |
| Conventions: own database created by `001`, `arm` schema, typed tables, TVP→MERGE on change, `core.Param`, Central times, watchdog and dispatcher, kept out of `EnabledLoaders` until the SQL is deployed | §7, §10 |

---

## 0. Patterns this module sets for the other five

| # | Pattern | Rule | Why |
|---|---|---|---|
| P1 | **Staged scope mirror** (the `arm` write path) | A unit streams its rows page by page into its own slice of `arm.<T>_Stage`, identified by a `LoadToken`. Only after the whole read is verified does **one** `arm.usp_Apply_<T>` call run. It makes the scope's live rows equal the staged rows: it inserts new keys, updates a row only when a value differs, and **tombstones** keys the vendor no longer serves (`IsDeleted = 1`) | NUCORE's rule "never split a replace scope across two write calls" holds by construction, because there is one apply per unit. Memory stays bounded at one page. A truncated read never deletes anything, because the apply never runs. Tombstones are how deletes reach Mako (P6) |
| P2 | **One scope object per unit** | The same object produces the request `filter`, the per-row scope assertion, the page-1 row ceiling and the apply proc's scope parameters | They cannot drift apart. The ignored-filter 200 (API §3.1, 203.8M rows) is caught twice: once before the second request, and once per row |
| P3 | **Request ledger and a per-run soft cap** | Every send reserves one request in `arm.ApiRequestBudget` through `arm.usp_ReserveApiRequest` (the GridStatusIO precedent). A hard daily cap stops the run. A "deferrable" unit is not started once the run passes its soft cap or the fill ceiling; it runs in a later slot instead | The vendor's remaining-day header is not monotonic (API §2.1), and the quota is shared with the legacy loader until cutover |
| P4 | **Settled-zone fill instead of a backfill setting** | Each run reads the loader's completed keys once (as EIA's `EiaLoadHistory` does). It builds a settled unit for every vendor-served settled scope that has no completed key, oldest first, paced by P3. If the history read fails, no fill units are built | The first deploy backfills itself and refills Mako through P6. Any outage heals itself. No release is needed for a backfill. Oldest-first matters because the vendor's window rolls forward (API §3.9) |
| P5 | **Database bootstrap** | `001` creates the database with **Mako's collation**, plus `arm`, `ARM\sqltask_svc` as `db_owner`, the tables and the request ledger. Every `arm` table has `ModifiedAtUtc DATETIME2(3)`, stamped by SQL **only on a content change** and indexed, and an `IsDeleted` flag | The merge proc's cross-database `ON`/`EXCEPT` comparisons then need no `COLLATE`. `ModifiedAtUtc` is the house incremental contract |
| P6 | **Mako merge proc: the house pattern plus deletes** | `Mako.DLP.merge_<module>` runs as a `core.AdditionalProcesses` step (`ProcessText` = the bare proc name). Per target table it: reads `MAX(dlp_last_update)` minus a lookback; walks the `arm` rows with `ModifiedAtUtc` above it in ascending batches (ties kept together) up to a fixed upper bound, one transaction per batch, under a time budget; MERGEs with `DELETE` for tombstones, `UPDATE` when the `arm` stamp is newer than `dlp_last_update`, and `INSERT`; sets `dlp_last_update`, `update_timestamp` and `IsDLP = 1`; logs through `conduit.usp_Log_Loader_Results`. A session applock makes a second caller skip | It follows `DLP.merge_criterion_financial` (2026-12-01 batching and applock), and adds the explicit deletes the program requires (§8.4) |
| P7 | **Mako hotfix checklist** for each legacy table | Natural-key PK. `dlp_last_update`/`update_timestamp`/`IsDLP` columns, plus an **index on `dlp_last_update`**. `API_Log_Id` nullable. `Id` an identity. String widths ≥ `arm`'s. No `REAL`, and no `INT` that a vendor value would overflow. `ReportDate` added where the view derives it, filled by the merge and backfilled once from `API_Info_Log`. **A table that is read all day and whose key must change is rebuilt by build-and-swap:** a new table, populated in batches, then renamed in one transaction. Never `TRUNCATE`, and never an in-place offline rebuild | These are the program's known hotfixes as a checklist. Build-and-swap keeps the table readable throughout; only the rename blocks readers, for seconds |
| P8 | **Rollback-compatible legacy procs** | Whenever a legacy table's key or target changes, the same hotfix patches its legacy process proc so it writes the new shape and target (G2 key, `ReportDate`, `IsDLP = 0`) | Rollback is then exactly the reverse switch: disable the step and re-activate the `API_Info` rows. No schema is reverted |
| P9 | **Shadow comparison** | `004` creates `arm.usp_CompareArmToMako @Date, @TablePair`. Its output shape matches the repo's `usp_CompareArmToDbo` (`MISSING_IN_MAKO` / `MISSING_IN_ARM` / `VALUE_DIFF` / `SUMMARY`), and it reads Mako read-only | Objective gates for the shadow run (§9 step 5) and the post-switch check |

**Core impact (O1, decided: yes).** The module runs its own `ILoaderPipeline` per endpoint, as NUCORE
does. The reason: `LoaderPipelineBase` reads a whole unit and then writes once, and one Daily scope
here is up to ~107k rows. The stage/apply/discard writer is built in Core, vendor-agnostic, as
`DataLoader.Core/Sinks/StagedScopeWriter` (TVP staging through `SqlSinkBase`'s write gate), so the
next five modules reuse it. Core changes, so **CODE_TESTER runs the solution-wide tests**.

---

## 1. Legacy being replaced (detail in API §9)

`\ETL Tools\API Loader` runs every 10 minutes from 04:15 to 00:15 and reads `Mako.vendor.API_Info`
ids 63, 64 and 65. It writes `NVARCHAR(150)` staging tables, and per-API procs then append or MERGE
those rows into `vendor.Gaslytics_*`. After cutover, `DLP.merge_gaslytics` feeds the forecast,
balances and pipeline-flows tables. **V1 is rebuilt as the single pipeline-flows table, and V2 is
retired** (§8.1).

| Legacy defect (API §9.7) | New behaviour |
|---|---|
| D1. HTTP status never checked; error bodies become "complete, 0 rows" | Status matrix §3. A 200 is read for its content: envelope, count, ceiling, scope assertion |
| D2. #63 failed silently for 69 days | Failures land in `core.LoadLog`, which feeds notifications and the watchdog. The forecast deadline check is in §4.3. A merge failure raises `ADDPROC_FAILED` |
| D3. #63 stored the previous vintage under today's date | The vintage comes from the rows' `forecastDate` (§4.3). Mako's `ReportDate` is set to `forecastDate` |
| D4. #63 kept 14 of 8,022 rows | G1: the full vintage reaches Mako, and the view filters it to the 14 rows |
| D5. #64 read each day once, before the recompute | Recent window read twice a day, plus a weekly full refresh (§4.2) |
| D6. No paging on #63/#64 | `pageSize=10000`, and paging is reconciled against `metadata.count` |
| D7. An empty mid-sequence page saved a partial day | Per-page row checks and reconciliation. Nothing is applied until the read is complete (P1) |
| D8. One long value failed the whole bulk copy | The row builder checks length, scale and type, and fails **one unit**, naming the column |
| D9. Marked complete before being processed | A unit completes only after its apply has committed |
| D10. V2 updated every matched row on every fetch | `arm` changes only on a content change, and the merge updates only rows whose `arm` stamp is newer |
| D11. V2 de-duplicated two real rows into one | G2 key, both in `arm` and in the rebuilt V1 (§8.5) |
| D12. V2 never deleted | Tombstones are carried into Mako (§8.4), plus a one-time ghost sweep |
| D13. Aggregates froze after ~10 days | Aggregate periods stay hot until the period ends plus the settle period (§4.1) |
| D14/D15. V1 incomplete, no key, holds the only pre-2021-12-16 history | V1 is rebuilt keyed (G2), one row per key. It keeps its pre-2025 history and is fed again (§8.1) |
| D16. Gaps (V2 starts 2025-01-03; balances lack 2026-08-27) | The fill and the weekly refresh reload them, and the merge writes them into Mako |

---

## 2. Vendor behaviours the design depends on

### 2.1 Facts used (all [V] unless marked)

**Requests and responses**
- HTTP Basic auth, with one credential shared by all three endpoints and by the legacy loader. Limits
  are 10/s and 20,000/day; the remaining-day header is untrustworthy (API §2.1).
- `pageSize` is at most 10,000 and defaults to 1,000. A page past the end answers 200 with an empty
  `results`. `metadata.count` is reliable (API §2.2, §2.4).
- Sorting is limited. These sort orders were accepted: pipeline flows
  `dateFrequency,nominationCycle,pipelineId,componentPointId,locationTypeCode`; market balances
  `flowDate,geographyPov,concept,category,rowOrderRanking` (API §2.4).
- **A malformed filter (`==`) answers 200 with the whole dataset.** Pipeline flows and the forecast
  accept no filter at all; market balances insists on `flowDate` (API §3.1).

**What the vendor changes, and when**
- The forecast serves only the current vintage (API §3.3).
- Market balances restate all history several times a day (API §3.4, §7.4).
- Pipeline-flows rows disappear upstream (API §3.6).
- `lastModifiedDate` moves without any value changing (API §3.7).
- Aggregates are dated at the start of their period and keep changing until the period ends. Weekly
  rows sit on a Thursday, and the dating convention is ambiguous (API §3.8).
- Daily pipeline flows are a rolling 5-year window starting 2021-12-16. Aggregates go back to 2007
  (API §3.9).
- Pipeline-flows revisions (API §6.5):
  - physical values change for 7–11 days;
  - new rows still arrive at 8.6→10.8 days (86 rows) and at 10.6→12.6 days (11 rows);
  - deletes happen at about 2–4 days;
  - no physical change was seen after about 2 weeks;
  - THR rows changed at 26 days.
- Publication times for flow day D, in Central: T at D−2 16:31, E at D−2 20:31, I1 at D−1 12:31, I2
  at D−1 17:01, I3 at D 05:02. Future flow days exist (API §6.5, §3.15).

**Volumes**
- Pipeline flows: 104–107k Daily rows per day (11 pages); aggregates ~22.8k rows per period date.
- Market balances: 720 Daily rows per day, 5,773,305 since 2005.
- Forecast: 8,022 rows per vintage, one page.

### 2.2 Primary path for pipeline-flows (G5 evaluated)

| Criterion | **Per-flow-day mirror** (chosen) | `lastModifiedDate` incremental | `pipeline-flows-essentials-delta` |
|---|---|---|---|
| Sees upstream deletes | Yes (scope tombstones) | **No** (API §6.6) | Perhaps (`validTo`/`dataActive`); **unverified** |
| Same shape as Mako V1 (names, units) | Yes | Yes | **No.** Volumes are in another unit (apparently Mcf or Dth), and Dth→MMcf is not a constant factor, so it cannot feed V1. Names are absent (API §6.8) |
| Population matches | Yes | Yes | **No.** 115,965 rows vs 104,572 for 2026-12-09, unexplained |
| Paging safety | Verified stable on a quiet day with a full-key sort, plus reconciliation (API §2.4) | **The set mutates while being paged.** A re-stamped row leaves an upper bound, and an upstream delete shifts offsets left, so a row can be silently skipped | Unprobed |
| Cost | ~1,400 requests/day (§5) | ~182 pages/day, over 99% of them unchanged re-stamps (API §3.7) | Unknown |
| Verdict | **Primary** | Not used. The THR warm tier and the audit (§4.1) cover the tail without its blind spots | **Not adopted in v1.** A candidate *change detector* after a spike (§12 item 17) |

---

## 3. Status matrix

| Response | Meaning | Action |
|---|---|---|
| 200 with a `metadata` envelope, numeric `count` and a `results` array | Data, possibly empty | Page on (§6.2) |
| 200 where the page-1 `count` is above the unit's ceiling | Filter ignored (API §3.1) | **Fail the unit.** No further request, no retry. The message quotes the filter |
| 200 with a row outside the unit's scope (`flowDate`, frequency, location type, or a second `forecastDate`) | Filter ignored, or vendor drift | Fail the unit and discard its stage |
| 200 with `count: 0` | Legitimate empty | Success only where §4.6 allows it. Otherwise fail, so the unit is retried and alerts |
| 200 with an empty `results` before `count` is reached | Unstable or truncated page (legacy D7) | Re-request that page up to 2 times, then restart the unit |
| 200 where a later page's `metadata.count` differs from page 1's | Scope changed during the read (the vendor is publishing) | Discard the stage and restart from page 1 **once**, then fail |
| 200 where rows read ≠ `count` at the end, or a key repeats across pages | Unstable paging | Fail the unit (nothing was applied) |
| 200 with the error envelope (`status`/`error`/`cause`, no `metadata`) | Error delivered as a 200 | Fail the unit. Log `cause` after redaction |
| 200 with an empty or non-JSON body | Truncated (the legacy saw 157 of these) | Transient: retry |
| 3xx | Not followed (`AllowAutoRedirect=false`; the Basic header must never be re-sent) | Fail the unit, no retry |
| 401 | Bad or missing credential | **Stop the run.** No retry, because one credential serves every endpoint |
| 403 | Credential or entitlement | **Stop this endpoint's pipeline.** If the body has no entitlement `metadata.warning`, stop the run. No retry |
| 404 (empty body) | Wrong path | Fail the endpoint, no retry |
| 422 | Deterministic request error | Fail the unit and log `cause`. **Never retried** |
| 429 with `x-ratelimit-remaining-day` > 0 | Per-second limit | Retry after `Retry-After`, else `ratelimit-reset`, else 1 s. Each retry reserves a request |
| 429 with `remaining-day` = 0, or our own hard cap reached | Daily quota | **Stop the run** (the GridStatusIO quota guard). Units not yet started open no load-log row |
| 408 / 500 / 502 / 503 / 504, a per-attempt timeout, a connection reset | Transient (S&P's own client retries 5xx, API §5) | Retry with backoff (Polly, per-attempt timeout, `client.Timeout = Infinite`) |

The 401, 403 and 429 shapes are reconstructed, not observed (API §5; §12 item 9). Quoted vendor text
goes through `ErrorTextRedactor`. The `Authorization` header is never logged, because its Base64 value
*is* the secret.

---

## 4. Work units

### 4.0 Clocks, cadence and keys

**Cadence.** Dispatcher cron `10 5-23 * * *` (Central), so 19 runs a day.
- Minute :10 sits between the vendor's :01–:02 stamps (I2, I3) and its :31 stamps (T, E, I1)
  (API §6.5), so fewer reads overlap a posting.
- The 05:10 run comes after the ~04:50 forecast publication.

**Two clocks (platform rule).**
- `ScheduleClockUtc`, in Central, decides every key token (`run=`, `slot=`, `week=`, `audit=`) and
  every hour gate.
- `StartedAtUtc`, in Central, decides "today", every date window and the forecast deadline.
- `LoaderRunContext.DateFrom` and `DateTo` are ignored, as in Hyperion.

**On-demand runs** bypass the `CorrectionHourCentral` and `FullRefreshHourCentral` gates. They never
change windows or keys.

### 4.1 `pipeline-flows` (legacy #65)

**Scope shape:** `(FlowDateFrom, FlowDateTo | open, DateFrequency, LocationTypeCode | all)`.
- Day units always filter `dateFrequency = "Daily"`. Aggregate units always name one non-Daily
  frequency.
- The two sets are therefore disjoint. The provider asserts, and a test pins, that **no two units of
  one run overlap**.

**Sort:** `dateFrequency:asc,nominationCycle:asc,pipelineId:asc,componentPointId:asc,locationTypeCode:asc`,
as verified in API §2.4.
- Within a single-date, single-frequency unit, this is the full G2 key.
- Multi-date units prepend `flowDate:asc`, but only if §12 item 1 confirms it is sortable. Otherwise
  they become per-day units, and §5 shows the cost.

| Tier | Flow days / periods | Filter | Key | Cadence | Deferrable |
|---|---|---|---|---|---|
| Recent | each D in [today−3, today+2] | `flowDate = "D" AND dateFrequency = "Daily"` | `pipeline-flows;day=D;run=yyyyMMddHH` | every run | no |
| Far future | [today+3, open) | `flowDate >= "today+3" AND dateFrequency = "Daily"` | `pipeline-flows;future;run=yyyyMMddHH` | every run | no |
| Hot (daily pass) | each D in [today−21, today−4] | as Recent | `pipeline-flows;day=D;run=yyyyMMdd` | first run at or after `CorrectionHourCentral` (9) | yes |
| Settled | each D in [today−28, today−22] without a completed key | as Recent | `pipeline-flows;day=D` | once | yes |
| Aggregate, hot | each discovered period P of frequency F with `today ≤ end(P,F) + 21` | `flowDate = "P" AND dateFrequency = "F"` | `pipeline-flows;freq=F;day=P;run=yyyyMMdd` | daily pass | yes |
| Aggregate, settled | each discovered cold (P, F) without a completed key | as above | `pipeline-flows;freq=F;day=P` | once | yes |
| THR warm | [today−90, today−29], Daily, `THR` | `flowDate >= "A" AND flowDate <= "B" AND dateFrequency = "Daily" AND locationTypeCode = "THR"` | `pipeline-flows;thr;run=yyyyMMdd` | daily pass | yes |
| Audit | D in [VendorMin+30, today−91] with `(D − epoch) mod AuditCycleDays = (slotDate − epoch) mod AuditCycleDays`, where `epoch` is a fixed date. (Revised in the build, 2026-12-16: VendorMin rolls forward daily, so phasing on it would audit half the days twice per cycle and the other half never. Review and tests confirmed each day is audited exactly once per cycle.) | as Recent | `pipeline-flows;day=D;audit=yyyyMMdd` | daily pass | yes |
| Fill (P4) | each D in [VendorMin, today−29] without a completed `day=D` key, oldest first | as Recent | `pipeline-flows;day=D` (the same settled key) | until done | yes |

**Settle floor: 21 days.** The descriptor floors are `MinSettledAfterDays 21` and `MinDaysBack 28`,
over the platform's 10/10.
- Evidence: the strongest Daily evidence is 86 new rows at 10.8 days and 11 at up to 12.6 days
  (API §6.5). The doc's own floor is "≥ ~14", but it rests on only four sample days.
- 21 days gives ~70% margin for +7 days × 11 pages per day. The 8.6–10.8-day `bestAvailable` flips
  fall inside it.
- The 7-day settled band (22–28) lets an outage of up to a week still give each day its final read.
  P4 covers anything longer.

**Recent window (D−3…D+2, hourly).**
- The heaviest revision band is 1.6→3.6 days: 696 diffs, 101 new rows, 6 deletes.
- D+1 and D+2 receive the T/E/I1/I2 cycles during the day.
- The legacy re-read D−10…D hourly and never read future days. This window costs about half as much
  (§5).

**Aggregates are discovered, not computed.**
- Each daily pass sends one `GroupBy=flowDate` request per aggregate frequency
  (`filter=dateFrequency = "F"`). GroupBy is not capped at 1,000: it returned 2,008 values
  (API §6.6).
- Discovery resolves the Weekly dating question and finds future-dated aggregates.
- `end(P,F)` by frequency: Weekly P+6 (conservative under either convention); Monthly the last day of
  the month; Seasonal 04-01→10-31 and 11-01→03-31; Annual 12-31.
- About 8 scopes are hot at a time, at ≤ 3 pages each.
- If discovery fails, the aggregate units fail. There is no fallback to a computed calendar.

**THR warm tier.** THR values changed at 26 days and are re-stamped across all history daily. No
change was seen in an 18-month-old day (API §6.5).
- 90 days is a guess, costing about 5 pages a day. §12 item 8 measures the real horizon.
- The tier starts at 29 days so it never overlaps the settled band.

**Audit (O4, decided).** Every settled day older than 90 days that is inside the vendor window is
re-read once per `AuditCycleDays` (182). That is about 10 days, or ~110 requests, per day.
- It is the only reader that would catch a late physical change or delete in the settled zone.
- Its `RecordsProcessed` is the evidence for relaxing it later. Setting it to 0 turns it off.

**VendorMin.** A single `GroupBy=flowDate` probe with
`dateFrequency = "Daily" AND flowDate <= "today−5y+60d"`.
- It runs only in runs that build Fill or Audit units.
- Days before VendorMin are never requested. Their history is V1's (§8.1).
- If the probe fails, no Fill or Audit units are built.

**Rolling history.** A day that has left the vendor window returns 0 rows. The shrink guard (§6.3)
turns that into a failure, never a tombstone. The audit stays 30 days inside the window.

### 4.2 `market-balances-data` (legacy #64), G4

The vendor restates **all** history several times a day (API §3.4: 585 of 720 values differ on a
6-month-old day, 515 on a 1-year-old day). A settled key would freeze wrong values, so this endpoint
has **no settled zone**. That is the written deviation from 10/10: how stale a value may get is set by
the two tiers below.

**Units are per frequency.** `dateFrequency` is not verified sortable on this endpoint. Within one
frequency, the verified sort covers the key, provided `geographyPov`↔`geographyPovId` is 1:1 (§12
item 3).

| Tier | Range | Filter | Key | Cadence |
|---|---|---|---|---|
| Recent | [today−399, open) | `flowDate >= "today−399" AND dateFrequency = "F"` | `market-balances-data;freq=F;recent;slot=yyyyMMdd-HH`, HH = the latest hour in `BalancesReadHoursCentral` ≤ the slot hour | twice a day; not deferrable |
| Weekly full | each calendar year Y from 2005, clipped at today−400 | `flowDate >= "Y-01-01" AND flowDate <= "min(Y-12-31, today−400)" AND dateFrequency = "F"` | `market-balances-data;freq=F;year=Y;week=yyyyMMdd`, week = the latest `FullRefreshDay` ≤ the slot date | from `FullRefreshHourCentral` on that day until done; deferrable |

**Read hours: 8 and 17 Central.**
- The recomputes cluster at ~09:15, ~12:16 and ~21:15 UTC (API §7.4). Whether they follow DST is
  unknown.
- 08:10 comes after the 06:16 CST / 07:16 CDT run, and 17:10 after the 15:15 CST / 16:15 CDT run.
- Because the key uses the latest read hour, a failed 08:10 read is retried at 09:10 under the same
  key.

**Recent window: 400 days.** Values move materially at 6 and 12 months, so 13 months is read twice a
day (29 Daily pages). Older days are at most 7 days stale.

**Frequencies (O5, decided).** `arm` loads all five frequencies: the key includes `dateFrequency`,
and the extra cost is ≤ ~8 pages per read. **Mako receives Daily only**, which is what the legacy table
holds (§8.1).

**History.** The **first weekly refresh is the backfill** from 2005 (about 105 units). Only the latest
values are kept, not their revision history.

### 4.3 `modeled-demand-forecast` (legacy #63), G1

| Unit | Filter | Scope | Key | Cadence |
|---|---|---|---|---|
| Current vintage | **none**, `pageSize=10000` | `ForecastDate = V`, the vintage the rows carry | `modeled-demand-forecast;run=yyyyMMddHH` | every run; not deferrable |

**The vintage comes from the vendor, not from the run date** (this fixes D3).
- All rows must share one `forecastDate` V, or the unit fails.
- The request is unfiltered on purpose. A `forecastDate = today` filter would silently miss a vintage
  dated any other way, and a missed vintage is lost forever (API §3.3).
- An ignored filter is harmless here, because the unfiltered dataset *is* the vintage.

**Every run re-reads the current vintage** (1 request). If nothing changed, nothing is written. This
captures any intraday revision, which is unverified (§12 item 16).

**Deadline.**
- If V < today and the run *starts* at or after `ForecastDeadlineHourCentral` (10), the unit fails
  with "today's vintage not published by 10:00 CT".
- Before 10:00, V = today−1 is a success and is logged as "not yet published".

**Gap.** If V is more than one day after the newest stored vintage, a warning names the missed
vintages, and the validator reports them too.

**Paging.** If `count` > `pageSize`, the unit requires a verified sort (§12 item 4). Until one is
verified, it fails with "vintage outgrew one page".

### 4.4 Backfill (G3, decision B)

P4 does the backfill. There is no `BackfillFrom` setting.

- **Pipeline flows:** every Daily day in [VendorMin, today−29], and every cold aggregate period since
  2007, is read once under its settled key, oldest first and paced (§5). Through the merge this also
  **corrects and completes V1's vendor-window range**:
  - the I1/I2 rows missing in August–October 2026;
  - 2025-01-01 and 2025-01-02;
  - the pipeline-108 twins;
  - V2's ghosts, removed by the sweep (§8.4).
- **Market balances:** the first weekly refresh covers 2005 onward. Through the merge it adds Mako's
  2005–2018 and its missing 2026-08-27.
- **Forecast:** nothing can be backfilled. The 118 earlier vintages stay in Mako.
- **Days before VendorMin** are not in `Gaslytics`. Their history stays in Mako's V1 through the
  rebuild (§8.1, decision B).

`FillSettledZone: false` turns the fill off, for example if the shared quota is tight during the
shadow.

### 4.5 Ordering, deferral and the soft cap

**Order.** The three pipelines run in sequence: **forecast → pipeline-flows → market-balances**, so
the forecast, whose loss is permanent, never waits.
- An endpoint's failure does not stop the others (NUCORE precedent). A run stop (§3) does.
- Within flows the order is Recent, Far future, Hot, Settled, Aggregates, THR, Audit, Fill.

**Deferral.**
- A deferrable unit is not started once the run has sent `RunRequestSoftCap` (450) requests.
- A Fill unit is also not started once today's ledger has reached `BackfillStopAtRequests`.
- A deferred unit opens no load-log row and is not a failure. Its key stays open for the next slot.
- A unit that has started always finishes.
- 450 requests at concurrency 3 and ~15 s per page take ~38 min, so a run fits in its hour even while
  the fill is running.

### 4.6 Empty results and the shrink guard

| Scope | 0 rows means | Shrink guard (§6.3) |
|---|---|---|
| Flows day ≤ today+1 (Recent, Hot, Settled, Audit, Fill) | **Failure.** Every such day carries ~80–107k rows | applies |
| Flows D+2, Far future | Success. Forward schedules come and go (API §3.15) | exempt |
| Flows aggregate (a discovered date), THR warm | Failure | applies |
| Market balances, Forecast | Failure | applies |

A **NULL key value fails the unit**. `locationTypeCode` `""` is a real key value on 2–6 rows a day
(API §6.4) and is stored as `''`.

---

## 5. Request budget (10/s, 20,000/day per credential, shared with the legacy until cutover)

| Work | Runs/day | Requests/day |
|---|---:|---:|
| Forecast vintage | 19 | 19 |
| Flows Recent: 4 days × 11 pages, + D+1 (5–9), + D+2 (1–5), + Far future (1) | 19 | ~1,045 (51–59/run) |
| Flows Hot, D−21…D−4 (18 × 11) | 1 | ~200 |
| Flows Settled (one new day per day) | 1 | ~11 |
| Flows aggregates: discovery (4) + hot periods (~8 × ≤ 3) + newly cold | 1 | ~30 |
| Flows THR warm (~45k rows) | 1 | ~5 (≈ 62 if `flowDate` is not sortable) |
| Flows Audit (~10 days) | 1 | ~110 |
| VendorMin probe | ≤ 19 | ≤ 19 |
| Balances Recent: Daily 29 + ≈ 8 aggregate pages (§12 item 5) | 2 | ~74 |
| Balances weekly full: Daily ~560 + aggregates ≤ ~140, refresh day only | 1/week | ~560–700 that day |
| **Total, typical day / refresh day** | | **~1,500 / ~2,200** (≤ ~2,450 with 10% retries) |
| Legacy until cutover (~20 passes × ~120 pages, estimated; §12 item 10) | | ~2,400 |
| **Shadow, both loaders** | | **~3,900–4,850 (≤ 25%)** |

**Fill (one-off): ≈ 21,000–22,500 requests.**
- Daily days: [VendorMin, today−29] ≈ 1,797 × 11 ≈ 19,800.
- Aggregate periods since 2007: ~1,340 scopes holding ~12.5M rows (203.8M − 191.2M; an upper
  bound), so ≈ 1,300–2,600.
- Pacing: about 395 spare requests per run under the 450 soft cap gives ~7,000 a day, so the fill
  takes **~3 days**.
- Peak day ≈ 1,500 + 7,000 + legacy 2,400 ≈ 10,900, which is 55% of the quota.

**Ledger settings.**
- `DailyRequestBudget` is 15,000 during the shadow and 18,000 after cutover. It is a hard stop.
- `BackfillStopAtRequests` is 12,000 during the shadow and 15,000 after.
- The ledger day is the UTC date (§12 item 6).
- A client-side limiter of 5 requests/s backs this up. The actual rate is ~1/s.

---

## 6. Pipeline and sinks

### 6.1 Composition (`src/DataLoader.Gaslytics`)

| Piece | Role | Precedent |
|---|---|---|
| `GaslyticsModule` | `ILoaderModule`. Resolves `BasicCredential` (`SEE_DB`) and builds an HttpClient whose handlers, outer to inner, are: Polly retry with a 429-aware wait, a per-attempt timeout, a rate limiter, and a budget handler. Also sets `RemoveAllLoggers()`, `AllowAutoRedirect=false` and `client.Timeout = Infinite`. Runs the 3 pipelines (§4.5) | NUCORE, MISO limiter, GridStatusIO budget, `RetryPolicyFactory` + `PerAttemptHttpTimeout` |
| `GaslyticsEndpoint` descriptors | Path; columns (JSON field, SQL/CLR type, length/scale, key); sort; scope shape; ceilings; empty and shrink rules; settle floors | NUCORE / Hyperion |
| `GaslyticsWorkUnitProvider` | Pure function: context + probes + load history → units (§4) | `HyperionWorkUnitProvider` |
| `GaslyticsProbe` | VendorMin, and aggregate discovery (`GroupBy`) | NUCORE `ProbeLatestDateAsync` |
| `GaslyticsLoadHistory` | One read per run of completed keys. Returns empty on failure, which disables the fill | `EiaLoadHistory` |
| `GaslyticsPipeline` | Streaming `ILoaderPipeline`: idempotency, bounded concurrency, unit timeout, deferral | `NucorePipeline` |
| `GaslyticsSourceReader` | Page loop with every guard in §3 and §6.2 | `NucoreSourceReader` |
| `GaslyticsRowBuilder` | JSON → typed `object[]` in descriptor order (§6.4) | `NucoreRowBuilder` |
| `StagedScopeWriter` (**Core**, O1) | Stage via TVP (through `SqlSinkBase` and `SqlWriteGate`), apply, discard | new, vendor-agnostic |
| `GaslyticsRequestBudget` + quota guard | P3 | GridStatusIO |
| `GaslyticsLoadValidator` | Calls the bounded `arm.usp_ValidateLoad` after the run | Criterion rule |

The Mako merge is **not** C#. The host runs it after the loader, as a `core.AdditionalProcesses`
step (§8.2).

### 6.2 Read loop (one unit)

1. Check deferral, then `BeginAsync`. If the key is already done, skip before any request.
2. Generate a new `LoadToken`.
3. **Page 1.** Classify the status (§3) and parse the envelope.
   - `count` must be ≤ the unit's ceiling (the ignored-filter guard), checked before any second
     request.
   - `count = 0` is handled per §4.6.
   - Ceilings are ~2× the largest observed value and far below the unfiltered totals:

     | Unit | Ceiling |
     |---|---|
     | Flows Daily day | 200,000 |
     | Flows aggregate scope | 100,000 |
     | Flows THR | 2,000 × days |
     | Flows Far future | 200,000 |
     | Balances | 5,000 × days per frequency |
     | Forecast | 20,000 |

4. **Each page.**
   - Every page before the last must hold exactly `pageSize` rows.
   - `metadata.count` must equal page 1's; otherwise restart once (§3).
   - For each row: build it (§6.4), assert it is in scope (P2), and add its key to the unit's key set.
     A duplicate key fails the unit.
   - Stage the page: one `usp_Stage_<T>` call, ≤ 10,000 rows.
5. **End.**
   - Rows read must equal `count`.
   - **Apply** once (§6.3).
   - `CompleteSuccess` with inserted + updated + tombstoned, so **only changes** are counted. A run
     that reports 0 is healthy.
6. **Failure.** Discard the token (best effort; stale tokens are swept after 24 h). The exception is a
   **shrink-guard** trip, which keeps the staged rows for diagnosis (§9).

Memory per concurrent unit: one page (~13 MB of JSON) plus one TVP.

Filters use only the API §2.3 operators (`=`, `>=`, `<=`, `!=`, `AND`) with double-quoted literals. A
test pins every filter and sort string.

### 6.3 Apply semantics (`arm.usp_Apply_<T>`): one transaction, `XACT_ABORT ON`

1. **Preconditions.** The staged row count for the token must equal `@ExpectedRows`, and every staged
   row must lie inside the scope parameters. Otherwise THROW.
2. **Shrink guard** (skipped when `@ShrinkExempt` is set).
   - Let S = live rows in the scope, N = staged rows, and Del = live keys that are not staged.
   - THROW, changing nothing, if `N = 0 AND S > 0`, or if `Del > @MaxDeleteFraction × S`
     (`MaxDeleteFraction` defaults to 0.01).
   - Observed deletes are 6–8 rows in ~105k (API §6.5), so 1% is ~140× the observed rate.
   - A vendor glitch, or a day that has rolled out of the window, therefore fails loudly instead of
     tombstoning history.
3. **Merge into the target, restricted to the scope.**

   | Case | Action |
   |---|---|
   | New key | Insert |
   | Live row whose values differ | Update every non-key column and `LastModifiedAt`; set `ModifiedAtUtc = SYSUTCDATETIME()` |
   | Live key not staged | Tombstone: `IsDeleted = 1` and `ModifiedAtUtc` stamped. Values are kept |
   | Tombstoned key that reappears | Revive: `IsDeleted = 0`, values updated, stamped |
   | Live row with identical values | Nothing. No write, no new `ModifiedAtUtc` |

   - "Values differ" means a NULL-safe `EXISTS (SELECT staged non-key cols EXCEPT SELECT stored
     non-key cols)`.
   - **`LastModifiedAt` is excluded from the comparison**, because it moves without any change
     (API §3.7).
   - As a result `ModifiedAtUtc` means "changed", which is the merge proc's contract.
   - DATABASE_DEVELOPER chooses between one `MERGE … WITH (HOLDLOCK)` over a scope-filtered CTE and
     separate statements.
4. **Finish.** Delete the token's stage rows and return `Inserted, Updated, Tombstoned`.

Tombstones are never purged automatically. They are few, and a Mako merge that stays disabled for a
while still finds them later.

### 6.4 Row building

- **Missing field:** the unit fails.
- **Unknown new field:** one warning per run per endpoint, and the data keeps flowing.
- **Strings are stored as published:** `""` stays `''`, and `null` stays NULL.
  - That is the representation Mako already holds. Normalising it would make the first merge rewrite
    every such row and would change consumer filters.
  - An over-length string fails the unit and names the column.
  - `arm` widths are ≤ Mako's (§7).
- **Numbers** are parsed from the JSON text as `decimal`, never via `double`. A value with more
  fractional digits than the column scale fails the unit, as does integer overflow.
- **`lastModifiedDate`** is UTC with 0–6 fractional digits (API §4). It is stored as Central
  `DATETIMEOFFSET(3)`. That is a deliberate exception to the `(0)` convention: Mako's
  `lastModifiedDate` is a `DATETIME` that carries milliseconds today, and `(0)` would truncate every
  merged value to whole seconds.
- **`componentCreateDate`** is stored **as published**, as `DATETIME2(3)`. Its time zone is unverified
  (§12 item 15).
- **`flowDate` / `forecastDate`:** only `T00:00:00` is accepted.

---

## 7. Schema (`arm` in database `Gaslytics`; for DATABASE_DEVELOPER)

**Every table has:**
- `IsDeleted BIT NOT NULL DEFAULT 0`.
- `ModifiedAtUtc DATETIME2(3) NOT NULL`, set on insert, on every change, and on tombstone or revive,
  with a nonclustered **`IX_<T>_ModifiedAtUtc`** that the merge range-scans.
- `CreatedAtUtc DATETIME2(3) NOT NULL`, never updated.
- Key columns `NOT NULL`, and every other column nullable.
- A **clustered PK on the natural key**, in the same column order as the vendor sort.
- No `Id`. Mako keeps its own.

**Column type rules:**
- Strings are `NVARCHAR`, sized at about 2× the measured maximum but **≤ the Mako column width**
  (legacy `NVARCHAR(150)`; §12 item 11).
- Decimals get 3 digits of scale headroom over the measured maximum.
- Vendor instants are Central `DATETIMEOFFSET(3)`. The loader's audit stamps are UTC `DATETIME2(3)`,
  as the merge contract expects.

### 7.1 `arm.PipelineFlows`: 50 vendor fields, `DATA_COMPRESSION = PAGE`

**PK:** `(FlowDate, DateFrequency, NominationCycle, PipelineId, ComponentPointId, LocationTypeCode)`.
This is the G2 key, unique over 15 complete days including both DST days (API §6.4).

| Column (vendor field) | Type | Measured (API §6.2) |
|---|---|---|
| FlowDate | DATE | always `T00:00:00` |
| DateFrequency / NominationCycle | NVARCHAR(16) / NVARCHAR(4) | 8 / 2 |
| PipelineId | INT | 3 digits, never null |
| ComponentPointId | NVARCHAR(20) | 7, a string (`THR299`) |
| LocationTypeCode | NVARCHAR(8) | 3; `''` on 2–6 rows/day |
| LastModifiedAt (lastModifiedDate) | DATETIMEOFFSET(3) | UTC, converted |
| DateFrequencyDesc | NVARCHAR(150) | ≥ 56 |
| LegacyPointLogicPointId, LegacyBentekPointId | INT | 5 |
| LegacyPointLogicLciId | NVARCHAR(30) | 9 |
| ComponentCreateDate | DATETIME2(3) | ms; zone unverified |
| PipelineOperatorId | BIGINT | 12 digits |
| PipelineOperatorName / PipelineName / PointName | NVARCHAR(100) / (120) / (150) | 32 / 50 / 76 |
| MeterTypePrimary / MeterTypeSecondary | NVARCHAR(50) / NVARCHAR(80) | 16 / 28 |
| MeterTypeIdPrimary, MeterTypeIdSecondary, LocationTypeId, FlowDirectionId, CompanyId, DomainId, RegionId, SubregionId, StateId, CountyId, ProducingAreaId, LocProp | INT | ≤ 9 digits (LocProp: 9) |
| LocationDescription | NVARCHAR(50) | 17 |
| FlowDirection / FlowDirectionCode | NVARCHAR(100) / NVARCHAR(8) | 35 / 2 |
| Zone / ConnectingParty | NVARCHAR(60) / NVARCHAR(150) | 25 / 60 |
| PointIsActive, BestAvailable | BIT | |
| Domain, Region, Subregion, State / County / ProducingArea | NVARCHAR(50) / (80) / (60) | ≤ 22 / 32 / 24 |
| Latitude, Longitude | DECIMAL(12,9) | 6 dp, plus the 3-digit headroom rule (as built in `002`; review 2026-12-16) |
| DesignCapacity, OperationalCapacity, ScheduledVolume | DECIMAL(19,6) | 3 dp; volume can be negative |
| Uom | NVARCHAR(12) | `MMcf/d` and `MMcf` in one column, as published |
| Utilization | DECIMAL(28,12) | 9 dp |

### 7.2 `arm.MarketBalances`: 19 fields, PAGE compression

**PK:** `(FlowDate, DateFrequency, GeographyPovId, Concept, Category, RowOrderRanking)`, unique over
46 complete days and their union (API §7.3). `modelId` is not part of it.

**Other columns:**
- `LastModifiedAt`, `DateFrequencyDesc NVARCHAR(150)`.
- `Domain` / `Region` / `Subregion` as `NVARCHAR(50)`, each with its `…Id INT`.
- `GeographyType NVARCHAR(30)`, `GeographyPov NVARCHAR(50)`.
- `ModelId NVARCHAR(80)`: a string, up to 39 characters.
- `Uom NVARCHAR(12)`.
- `Value DECIMAL(19,6)`: integers so far, at most 7 digits.

The key columns `Concept` and `Category` are `NVARCHAR(30)` and `NVARCHAR(80)`.

### 7.3 `arm.DemandForecast`: 21 fields

**PK:** `(ForecastDate, FlowDate, ModelId INT)`, which gives 8,022 = 573 × 14 rows per vintage
(API §8.3).

**Other columns:**
- `LastModifiedAt`, `DateFrequency NVARCHAR(16)`, `DateFrequencyDesc NVARCHAR(50)`.
- `ModelType` and `MarketType` as `NVARCHAR(60)`, each with its `…Id INT`. `MarketTypeId` is always 2,
  so it is not a discriminator.
- `FunctionType NVARCHAR(50)` with its `…Id INT`.
- `PointOfView NVARCHAR(60)`.
- `Domain` / `Region` / `Subregion` as `NVARCHAR(60)`, each with its `…Id`.
- `Uom NVARCHAR(12)`.
- `Volume DECIMAL(19,6)`: ≤ 2 dp, can be negative.

### 7.4 Supporting objects in `Gaslytics`

| Object | Content |
|---|---|
| `arm.<T>_Type` (×3, in `002`) | Vendor columns in table order, without `IsDeleted` or the stamps. Name, order and type are pinned by a test that parses `002` |
| `arm.<T>_Stage` (×3) | `LoadToken UNIQUEIDENTIFIER` + the TVP columns + `StagedAt`. Clustered PK `(LoadToken, natural key)` |
| `arm.usp_Stage_<T> @LoadToken, @Records` | INSERT. Returns the row count. Sweeps tokens older than 24 h |
| `arm.usp_Apply_<T>` | §6.3. Scope parameters: flows `@FlowDateFrom, @FlowDateTo (NULL=open), @DateFrequency, @LocationTypeCode (NULL=all)`; balances `@FlowDateFrom, @FlowDateTo, @DateFrequency`; forecast `@ForecastDate`. All three also take `@ExpectedRows, @MaxDeleteFraction, @ShrinkExempt` |
| `arm.usp_Discard_<T>Stage @LoadToken` | Deletes the token's stage rows |
| `arm.ApiRequestBudget` + `arm.usp_ReserveApiRequest` | P3, shaped like `sql/GridStatusIO/005`. Fails closed |
| `arm.usp_ValidateLoad` (bounded; Criterion rule) | Four checks, whose windows come from the provider's helper (see the list below) |
| `arm.usp_ValidateIntegrity` | Full-history gap and count checks; run on demand |
| `arm.usp_CompareArmToMako` (`004`) | P9. Compares live `arm` rows with the three Mako tables, read-only. Dropped later with the legacy objects |

`arm.usp_ValidateLoad` checks:
1. After the deadline, a vintage exists for today, its row count is within ±5% of the previous one,
   and no vintage is missing in the last 30 days.
2. Every Daily `FlowDate` in [today−35, today−1] has ≥ 90% of the trailing-28-day median of live rows.
3. Balances have 720 ± 5 live Daily rows per day for [today−399, today−1].
4. No stage token is older than 24 h, except tokens kept by a shrink-guard trip, which are reported.

---

## 8. Feeding Mako (decisions A, B, C)

### 8.1 Which Mako table each `arm` table feeds

| `arm` table | Mako target | Rows merged | Why |
|---|---|---|---|
| `arm.PipelineFlows` | **`vendor.Gaslytics_Pipeline_Flows` (V1), rebuilt** | all frequencies, all live rows, including future flow days (O3) | Owner decision: V1 is the single pipeline-flows table, and V2 is retired. V1 is still read (1,301 seeks; API §9.6), and the rebuild gives it the G2 key and makes it current again |
| `arm.MarketBalances` | `vendor.Gaslytics_Market_Balances` | **Daily only** | That is what the table and its 69-scan readers hold today. Aggregates stay in `arm` (O5) |
| `arm.DemandForecast` | `vendor.Gaslytics_14_Day_Ahead` | **the full vintage** (G1) | The view filters to the legacy 14 rows (§8.6) |

**V1 rebuild: build-and-swap, never `TRUNCATE` (P7; V1 is read all day).** This is done at cutover,
after `API_Info` rows 63/64/65 are inactive, so V2 has stopped changing (§9 step 8).

1. **Create `vendor.Gaslytics_Pipeline_Flows_New`.**
   - It has V1's column list. `Id` is an `IDENTITY` and non-key; the view exposes it.
   - **Clustered PK on the G2 key** `(flowDate, dateFrequency, nominationCycle, pipelineId,
     componentPointId, locationTypeCode)`.
   - `dlp_last_update`, `update_timestamp` and `IsDLP` columns, plus an index on
     `dlp_last_update`.
   - `API_Log_Id` nullable.
   - **`DATA_COMPRESSION = PAGE`** (O7, decided).
   - Column types checked against `arm` (§8.5).
2. **Populate it in batches, one transaction per month.** Each batch inserts only keys not already
   present, so the populate is resumable. Rows get `IsDLP = 0` and `dlp_last_update = NULL`.
   `MAX()` ignores NULL, so the merge watermark is untouched.
   - **`flowDate < 2025-01-03`, from V1.** Take each day's **latest complete snapshot**: the highest
     `API_Log_Id` whose row count is ≥ 98% of that day's largest snapshot. This avoids D7 partial days
     and drops ghosts that a latest-row-per-key rule would keep. Then de-duplicate on the G2 key,
     keeping the highest `Id`. This keeps the only V1 rows the vendor no longer serves: the Daily days
     2021-06-15..2021-12-15 (~19.4M rows by V1's PK histogram). Before 2021-06-15, V1 holds only
     month-start Monthly/Annual aggregates for 2014–2020 (~1.4M rows), which the vendor still serves
     and the fill reloads (verified 2026-12-16).
   - **`flowDate >= 2025-01-03`, from V2.** V2 has one row per key, about 66M V1 rows' worth of range.
   - V1 has been static since 2026-12-11, so its part may optionally be populated before the switch to
     shorten the cutover. The V2 part runs only after V2 has stopped changing.
3. **Swap in one transaction:**
   - rename V1 → `vendor.Gaslytics_Pipeline_Flows_Old`;
   - rename `_New` → `vendor.Gaslytics_Pipeline_Flows`;
   - rename constraints and indexes to their canonical names;
   - re-issue V1's explicit GRANTs on the new table (permissions follow the object, not the name);
   - `sp_refreshview` the dependent views.

   Readers are blocked only for the renames. The swap refuses unless the per-day row counts in `_New`
   match the expected counts from steps 1–2.
4. **Keep `_Old` until verified.** Dropping `_Old` (126 GB) and V2 (56 GB) is a **separate owner step**
   (§9 step 12).

**Then** the merge step is enabled. The catch-up merge (O8: a manual overnight run) writes `arm`'s full
window into the new V1. That corrects the rows that came from V2 and from V1 snapshots, and adds the
pipeline-108 twins and the missing days. Then the ghost sweep runs against V1 (§8.4).

### 8.2 `Mako.DLP.merge_gaslytics` (P6)

**Registration.** It is called with no arguments, as `core.AdditionalProcesses` runs it. The row's
`ProcessText` holds the **bare proc name**, `Mako.DLP.merge_gaslytics`, as the existing rows do (for
example `Mako.dlp.merge_platts`). `ProcessOrder` is 1, and the row is registered with `Enabled = 0`
until the switch.

**Parameters:** `@BatchRows INT = 100000`, `@MaxSeconds INT = 900`, `@LookbackMinutes INT = 60`.

**Concurrency.**
- `sp_getapplock 'DLP.merge_gaslytics'`, Session-owned, timeout 0. A second caller PRINTs and skips,
  so a manual catch-up and the scheduled step cannot collide.
- The chain never runs concurrently for the same loader (the `sql/Core/005` contract), and it runs
  after the loader's writes have committed.

**Parts, in order:**
1. **Forecast** → `vendor.Gaslytics_14_Day_Ahead`. Small: one batch.
2. **Pipeline flows** → **V1**, in batches.
3. **Market balances** (Daily) → `vendor.Gaslytics_Market_Balances`, in batches.

Balances come last because the weekly refresh may restate millions of rows (§12 item 21).

**Per part:**
1. Set `@lo = MAX(dlp_last_update) − @LookbackMinutes`. This is an index seek. If it is NULL, use
   `'1900-01-01'`.
2. Fix `@upTo = MAX(arm.ModifiedAtUtc)`.
3. While `@lo < @upTo` and the elapsed time is below `@MaxSeconds`:
   - Set `@hi` = the `MAX` of the next `TOP (@BatchRows)` `ModifiedAtUtc` values above `@lo`. **Every
     row tied at `@hi` is included.** One apply stamps a whole scope with one `SYSUTCDATETIME()`, so a
     tie group can be a whole day of ~105k rows.
   - In one transaction, `MERGE` the target `USING` the arm rows with `@lo < ModifiedAtUtc <= @hi`,
     `ON` the natural key, with the clauses below.
   - `OUTPUT $action` into `@MergeResults`, then
     `conduit.usp_Log_Loader_Results 'Gaslytics', @TableName, @MergeResults`.
   - `COMMIT`, then set `@lo = @hi`.

| MERGE clause | Action |
|---|---|
| `WHEN MATCHED AND src.IsDeleted = 1` | `DELETE` (§8.4) |
| `WHEN MATCHED AND src.IsDeleted = 0 AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ModifiedAtUtc)` | `UPDATE` every mapped column (§8.3). Set `dlp_last_update = src.ModifiedAtUtc`, `update_timestamp = @now`, `IsDLP = 1` |
| `WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0` | `INSERT` the same columns |

**Why the stamp test means "update only when changed".**
- `arm` stamps a row only on a content change (§6.3). So "the `arm` stamp is newer than what Mako last
  took" is the same as "it changed since".
- The comparison is UTC to UTC. `merge_criterion_financial` instead compares `ModifiedAtUtc` with the
  Central `update_timestamp`.
- A rebuilt-V1 row copied from V2 or V1 (`dlp_last_update` NULL) is stamped **once** during the
  catch-up, even when its content is identical. That is deliberate. Without it, a long stretch of
  unchanged rows would never advance `MAX(dlp_last_update)`, and every run would re-scan that same
  range.
- If a batch holds only tombstones, the watermark does not advance and the next run re-reads them.
  That costs little and changes nothing.

**Budget.** `Platform:AdditionalProcessesTimeoutSeconds` (1800) is one budget for the whole chain, and
this is Gaslytics' only step. `@MaxSeconds 900` stops new batches at half of it, leaving room for the
batch in flight.
- **Steady state**, per hourly run, is small: rows changed in `arm` for pipeline flows ≲ 50k (cycle
  inserts of ~20k per posting, hundreds of revisions, ≤ ~10k aggregate changes in the daily pass);
  8,022 forecast rows once a day; up to ~100k balance rows per recent read. That is one or two
  batches, so seconds to a minute.
- **The refresh-day balances restatement** is unmeasured. If it does not finish, it resumes across
  runs.
- **The first catch-up** pushes ~204M `arm` flow rows into the rebuilt V1. It is a **manual,
  off-hours run** by the owner with a large `@MaxSeconds` (§9 step 8; Criterion precedent). Its
  throughput is §12 item 13.
- The dispatcher's kill time already includes this budget.

**Side effects.**
- One `conduit.Loader_Log` row per batch.
- A 100k-row batch may escalate to a table lock on V1 while it runs. The views read V1 with `NOLOCK`.
- A merge failure surfaces as `ADDPROC_FAILED` and in the run's failure email. It never changes the
  loader's success.

### 8.3 Column mapping, `arm` → Mako

Mako column names are the vendor's camelCase field names: the legacy staging table carries the 50
fields verbatim (API §6.2), and V1 is typed (API §9.5). Each `arm` column maps to the Mako column for
the same vendor field. Its value is `CAST` to the live Mako type, which the hotfix verifies can hold
it (§8.5). The special cases:

| Mako column | Value |
|---|---|
| `lastModifiedDate` (legacy: UTC `DATETIME`) | `CONVERT(DATETIME, SWITCHOFFSET(LastModifiedAt, '+00:00'))` |
| `flowDate` (V1: verify `DATE` or `DATETIME`; 14-day: `DATETIME`) | `CAST(FlowDate AS <type>)` |
| Measures (legacy `FLOAT`) | `CAST(decimal AS FLOAT)`. A double holds ≤ 3 dp (`utilization` ≤ 9 dp) exactly to display; the concern is `REAL`, not `FLOAT` |
| 14-day `modelId` (`NVARCHAR(150)`) | `CAST(ModelId AS NVARCHAR(150))` |
| `RecordDate` (V1) | `@now`, the time written, which is its legacy meaning |
| `ReportDate` (new, on the 14-day and balances tables; §8.5) | 14-day: `ForecastDate`. Balances: `FlowDate`, in the type the view exposes today |
| `API_Log_Id` | NULL |
| `Id` | the identity |
| `dlp_last_update` / `update_timestamp` / `IsDLP` | `arm.ModifiedAtUtc` / `@now` / 1 |

### 8.4 Upstream deletes reach Mako

1. **`arm` tombstones** a key that a complete, guarded read of its scope no longer returns (§6.3).
2. **The merge** carries the tombstone like any other change, and `DELETE`s the matching Mako row.
3. **Ghosts from before DLP.** The rebuilt V1 inherits rows deleted upstream that `arm` never had. In
   the V2-derived range these are V2's ghosts (D12), for example the six pipeline-337 rows of
   2026-12-10. In the V1-derived range they are snapshot leftovers. A **one-time ghost sweep** runs
   after the catch-up:
   - for each Daily and aggregate day in `arm`'s complete range, it deletes the V1 rows whose G2 key
     has no live `arm` row;
   - it works in bounded per-month batches, is run by the owner, and reports counts;
   - days before VendorMin are outside `arm`'s range and are never swept.
4. **Market balances and the forecast** use the same mechanism. No deletes have been observed there.

### 8.5 One-time Mako hotfixes (`sql/Gaslytics/hotfixes/`, except the merge proc H3 in `sql/Gaslytics/005`; each starting `USE [Mako];`)

Live types are confirmed by §12 item 11 before writing. Every script is idempotent and run by the
owner.

**H1, `…_MakoGaslyticsSmallTables.sql`** (minutes, before the switch).
- **`vendor.Gaslytics_14_Day_Ahead`** (1,680 rows):
  - add `ReportDate DATE` and backfill it once from `vendor.API_Info_Log`
    (`TRY_CAST(API_Param AS DATE)` on `API_Log_Id`);
  - **delete the 28 mislabelled duplicates** where `ReportDate <> forecastDate` (O6): the 2026-09-04
    and 11-21 re-stores of the previous vintage (D3);
  - change the **PK to `(forecastDate, flowDate, modelId)`**;
  - make `API_Log_Id` nullable and `Id` an identity or defaulted;
  - **patch `staging.usp_API_Gaslytics_14_Day_Ahead_Process`** (P8): insert only absent keys, set
    `ReportDate`, and set `IsDLP = 0`.
- **`vendor.Gaslytics_Market_Balances`** (2.09M rows):
  - add `ReportDate` in the type the view exposes today (the type of `API_Param`), and backfill it
    from `API_Info_Log`; it equals `flowDate` on every row (API §9.6);
  - verify the natural key is unique (§12 item 12);
  - change the **PK to `(flowDate, dateFrequency, geographyPovId, concept, category, rowOrderRanking)`**;
  - make `API_Log_Id` nullable and default `Id`;
  - **patch `staging.usp_API_Gaslytics_Market_Balances_Process`** the same way.
- **Both tables:** add the DLP columns (typed as in the house tables, §12 item 11) and an index on
  `dlp_last_update`.

**H2a, `…_MakoGaslyticsPipelineFlowsBuild.sql`.** Creates and populates
`vendor.Gaslytics_Pipeline_Flows_New` (§8.1 steps 1–2). It has a **V1 part** that may run before the
switch, and a **V2 part** that runs only after the legacy rows are inactive. The column checks:
- string widths ≥ `arm`'s;
- `pipelineOperatorId` must hold 12 digits;
- no `REAL`;
- `locProp` holds 9 digits.

Duration and space are §12 item 14.

**H2b, `…_MakoGaslyticsPipelineFlowsSwap.sql`.** The one-transaction swap (§8.1 step 3), plus the
P8 patch, so the legacy loader can write the new V1 if a rollback happens:
- **patch `staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2` to MERGE into V1** (no longer V2);
- its `ROW_NUMBER` `PARTITION BY` and its `MERGE ON` use the G2 key (this also fixes D11);
- it sets `IsDLP = 0`.

**H3, `sql/Gaslytics/005_MergeGaslyticsToMako.sql`:** `DLP.merge_gaslytics` (§8.2). It is created **after H2b**: the
DLP columns exist on V1 only once the swap has run, and `CREATE PROCEDURE` fails on a missing
column of an existing table.

**H4a, `…_MakoGaslyticsViewsSmall.sql`** (before the switch) and **H4b,
`…_MakoGaslyticsViewsPipelineFlows.sql`** (right after H2b): §8.6.

**H5, `…_MakoGaslyticsGhostSweep.sql`:** the one-time sweep (§8.4). It refuses to run until the merge
has caught up, that is, until `MAX(dlp_last_update)` ≥ the `arm` `MAX(ModifiedAtUtc)` at its
start.

**Later, owner steps, separate scripts:**
- `…_MakoGaslyticsDropOldTables.sql`: drops `vendor.Gaslytics_Pipeline_Flows_Old` (126 GB) and
  `vendor.Gaslytics_Pipeline_Flows_V2` (56 GB). It refuses unless the swap has stood ≥ 30 days with
  the step enabled.
- `…_MakoGaslyticsDropLegacy.sql`: drops the three `staging.API_Gaslytics_*` tables (~91M rows) and
  the four legacy procs (program step 8).

**Core, `sql/Core/hotfixes/<date>_AddGaslytics.sql`** (`USE [DataLoaderPlatform];`):
- the `core.LoaderInfo` row;
- the dispatcher schedule (`ScheduleSourceId` 2, `TaskName` NULL, cron `10 5-23 * * *`; the
  FileDownloader precedent);
- the `core.AdditionalProcesses` row, with `ProcessText` = `Mako.DLP.merge_gaslytics` (bare name) and
  **`Enabled = 0`**.

### 8.6 View changes (H4a, H4b)

| View | Change | When |
|---|---|---|
| `vendor.v_Gaslytics_14_Day_Ahead` | **Remove the `API_Info_Log` join.** `ReportDate` comes from the table column. **Add** `WHERE subregion = 'Western' AND marketType = 'Forecast' AND modelType = 'Power'`: the legacy URL's own predicate, which returned exactly 14 rows (G1), now needed because the table holds full vintages. The validator pins 14 rows per vintage. Same columns and types | H4a |
| `vendor.v_Gaslytics_Market_Balances` | **Remove the join.** `ReportDate` comes from the column, in the same type. Add `WHERE dateFrequency = 'Daily'` as a guard; it is a no-op | H4a |
| `vendor.v_Gaslytics_Pipeline_Flows` | Keeps reading V1 with its 38 columns. Add `flowDate <= today (Central)` (O3) | H4b |
| `vendor.v_Gaslytics_Pipeline_Flows_V2` | **Re-point from V2 to V1.** It has readers: 990 seeks since 2026-11-12. Its 38 columns are `CAST` to their current types. Add `flowDate <= today (Central)` | H4b, right after the swap, so its readers move from the frozen V2 to the current V1 |

`CREATE OR ALTER` keeps permissions. No view reads another database, so no new grants are needed.
Each hotfix captures the current definitions first, so it can be reverted verbatim.

**O3 (decided): future flow days.** The legacy never held days after today. A consumer's "latest
`flowDate`" would otherwise land on tomorrow's partial T/E schedules. The merge cannot skip future
days and stay incremental: a skipped row whose stamp the watermark passes is never re-taken when it
becomes "today". So the rows go into V1, and the views filter them out.

### 8.7 Rollback

Because of P8, rollback is the reverse switch:
1. Set `core.AdditionalProcesses.Enabled = 0`.
2. Set `API_Info` 63/64/65 to `IsActive = 1`.

`sql/Gaslytics/hotfixes/2026-12-18_MakoGaslyticsSwitchBack.sql` does both, in that order, and prints
these notes.

The patched legacy procs write the new key shapes into the same tables (pipeline flows into the
**rebuilt V1**) and fill `ReportDate`, so the views keep working and nothing is reverted.

**What remains after a rollback.**
- DLP-written rows stay. The legacy updates those inside its D−10…D window, and it may re-insert
  upstream-deleted keys there (D12 again).
- Balance days the legacy skips are never re-read (D5).
- Re-enabling the step resumes from `MAX(dlp_last_update)`. The legacy procs do not touch it, so
  every `arm` change made in the meantime is merged.

**Undoing the swap itself** is possible only while `_Old` exists. It means renaming back and
re-pointing the V2 view, using H4b's captured definition. The design does not plan for it: the
rebuilt V1 is a superset of both old tables.

### 8.8 Consumer-visible changes in Mako (decision C)

**Pipeline flows (the V1 table and both views)**
1. **The V1 table is current again.** It had been frozen since 2026-12-11.
2. One row per G2 key. V1 used to hold append-only snapshots. **`Id` values are new.**
3. Point 34633 shows **both** its pipeline-1 and pipeline-108 rows. V2 dropped one (D11).
4. Rows deleted upstream disappear (D12).
5. History: Daily from 2021-06-15 to today, and aggregates from 2007. The V2 view gains everything
   before 2025-01-03. The August–October 2026 I1/I2 rows appear.
6. **The V2 table freezes at the switch** and is later dropped (§13 risk). Its view moves to V1.
7. Future flow days are in the V1 table but not in the views (O3).
8. `lastModifiedDate` changes only with content, and then carries the vendor stamp of that change.
9. `RecordDate` and `update_timestamp` hold the merge time. `IsDLP = 1` marks DLP-written rows.

**Market balances**
1. Values are current, restated values instead of first-read values. They change weekly as S&P
   restates them.
2. 2005–2018 is added, and 2026-08-27 is filled.
3. Today's row is present.
4. `ReportDate` = `flowDate`, as before.

**Forecast**
1. The table holds full 8,022-row vintages. The view still shows 14.
2. The 28 mislabelled duplicates are gone. The `ReportDate` values 2026-09-04 and 2026-11-21 leave
   the view.
3. 2026-08-28 is still missing; it was never captured (D1).

---

## 9. Cutover runbook (the program's steps 1–8, made concrete)

All writes to `ARMH-OPSDB01` are made by the owner, IT or the DBA (the CLAUDE.md standing rule).
Claude hands over commands and runs none of them. Before any SQL runs, it is:
- parse-checked with `scripts\Test-SqlParses.ps1`;
- compile-checked on DEV under `SET NOEXEC ON`, with a positive control;
- reviewed by a person, because it is AI-generated.

1. **Prepare (read-only).**
   - Close §12, especially items 11 (the Mako catalog), 13 (merge throughput) and 14 (build space and
     duration).
   - Generate H1–H5 against the live catalog.
   - Capture the current view and legacy-proc definitions, so each change can be reverted.
2. **Deploy `Gaslytics`** (IT/DBA).
   - Run `001`, which starts with `USE [master];`, creates the database with Mako's collation, then
     switches to `USE [Gaslytics];` for the objects.
   - Then `002` → `003` → `004`.
   - Add the database to the backup plan.
3. **Store the secret** (owner).
   - Insert `core.Param(LoaderName='Gaslytics', ParamName='BasicCredential')`.
   - The value is the raw `user:password` from `Mako.vendor.API_Info.SubscriptionKey`, which ids 63,
     64 and 65 share. The owner copies it; the loader Base64-encodes it, as the legacy does.
   - It never goes into chat and is never SELECTed in a session.
4. **Release and register** (owner).
   - Commit and push `Platform:EnabledLoaders`, `Watchdog:Loaders`, `RunDeadlineMinutes` and
     `Loaders:Gaslytics` with the shadow budget (§10).
   - Run `scripts\Release.ps1`, then `scripts\Generate-Launchers.ps1` for `Gaslytics.cmd`, then the
     Core hotfix (§8.5).
   - The schedule is now live, and the merge step is registered with **`Enabled = 0`**.
5. **Shadow for at least 7 days.** The legacy keeps writing Mako, and the fill completes in about 3
   days. Each day, check these gates with `arm.usp_CompareArmToMako` (read-only):
   - **Flows vs V2, D−10…D−1.** Each `arm` day's live count equals the API's `metadata.count`.
     `MISSING_IN_ARM` holds only V2 ghosts (each confirmed by an API spot read). `MISSING_IN_MAKO`
     holds only the pipeline-108 twins and future days. `VALUE_DIFF` appears only where the `arm`
     stamp is later than V2's last legacy write.
   - **Forecast.** For every vintage both sides hold, the 14 legacy rows are identical.
   - **Balances, D−1.** The key sets are equal. Values are expected to differ (D5).
   - **Health.** No unit fails 3 days running, the validator is clean, and the ledger peak is below
     12,000.
6. **Small tables and views.**
   - Run H1. The patched legacy procs keep the legacy loader writing in the new shape. Confirm the
     next legacy ticks succeed.
   - Then run H4a. The two views now read `ReportDate` from the table, and the patched procs fill it.
   - Optionally, populate H2a's V1 part now: V1 has been static since 2026-12-11.
7. **Pre-switch check.** Confirm free space, from §12 item 14, and the fallback decision for the
   catch-up, from item 13.
8. **The switch**, on an evening after the 20:31 CT E-cycle posting. Steps 8.1 and 8.6 are the scripts
   `sql/Gaslytics/hotfixes/2026-12-18_MakoGaslyticsSwitchLegacyOff.sql` (it refuses unless H1 and H4a
   have completed) and `…_MakoGaslyticsSwitchDlpOn.sql` (it refuses unless H2b, H3 and H4b have).
   1. Set `API_Info` 63/64/65 to `IsActive = 0`. From here on V2 stops changing.
   2. Run **H2a**: its V2 part, plus its V1 part if that was not done in step 6. Verify the per-day
      counts.
   3. Run **H2b**: swap, then patch the legacy V2 proc to write V1.
   4. Run **H3**, which creates the merge proc.
   5. Run **H4b**: the V1 view gets its filter, and the V2 view is re-pointed at V1.
   6. Set the step to **`Enabled = 1`**, then run the **catch-up** (SwitchDlpOn: the proc in a loop,
      28,800 s budget) until it reports "caught up". Scheduled runs skip the step while the manual run
      holds the applock. If the budget runs out first, re-run the script the next night.
   7. Run **H5**, the ghost sweep.

   Until the catch-up finishes, the newest days in V1 come from V2 as of the switch. The oldest `arm`
   stamps merge first.

   **Fallback (O8)**, used only if item 13 shows one night is not enough: spread the catch-up over the
   following nights, letting the scheduled step's 900 s per run continue between them. Rows from V2
   and V1 remain readable the whole time.
9. **Verify.**
   - `usp_CompareArmToMako` shows no unexplained diffs over `arm`'s range.
   - Both pipeline views return yesterday and today.
   - The 14-day view has 14 rows for today's vintage.
   - There is no `ADDPROC_FAILED`.
   - A consumer spot-checks.
10. **Raise the budget** to 18,000, and `BackfillStopAtRequests` to 15,000 (config release).
11. **Rollback**, at any time: follow §8.7.
12. **Later** (owner, separate steps, at least 30 days after step 8):
    - run `…_MakoGaslyticsDropOldTables.sql` (`_Old` and V2);
    - run `…_MakoGaslyticsDropLegacy.sql` (staging tables and legacy procs);
    - drop `arm.usp_CompareArmToMako`.

    The `API_Info` rows stay inactive, for audit.

**Shrink-guard trip (support runbook).**
1. The unit fails and reports S, N and Del. Its stage token is kept for 24 h.
2. Compare `arm.<T>_Stage` for that token against the live scope.
3. If the vendor really did remove the rows, raise `MaxDeleteFraction` for one release, or for one
   on-demand run with a raised value. Then restore it.
4. If it was a vendor glitch, wait. The next run retries.

---

## 10. Settings, watchdog, dispatcher

`Loaders:Gaslytics`. Class-default lists are **empty**, because the binder appends to a pre-populated
list (the ICE lesson). Validation fails if a required list is empty.

| Setting | Value | Note |
|---|---|---|
| `ConnectionString` | `Server=ARMH-OPSDB01;Database=Gaslytics;Integrated Security=SSPI;TrustServerCertificate=True;` | |
| `BasicCredential` | `SEE_DB` | `core.Param`; never logged |
| `BaseUrl` | `https://api.ci.spglobal.com/analytics/gas/na-gas/v1/` | |
| `EnabledEndpoints` | `modeled-demand-forecast`, `pipeline-flows`, `market-balances-data` | |
| `PageSize` | 10000 | vendor maximum |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | 90 / 3 / 5000 | per attempt |
| `MaxConcurrentWorkUnits` | 3 | §12 item 7 |
| `WorkUnitTimeoutSeconds` | 1800 | A test asserts it exceeds `(RetryCount+1) × HttpTimeoutSeconds` + backoff (≈ 395 s) (the EIA lesson) |
| `MaxRequestsPerSecond` | 5 | the vendor allows 10 |
| `DaysBack` / `SettledAfterDays` | **10 / 10 (explicit)** | The flows Daily descriptor floors are 28/21. Balances and the forecast deviate (§4.2, §4.3) |
| `RecentDaysBack` / `ForwardDays` | 3 / 2 | |
| `CorrectionHourCentral` | 9 | |
| `ThrHotDays` / `AuditCycleDays` / `VendorHistoryMarginDays` | 90 / 182 / 30 | `AuditCycleDays` 0 = off |
| `FillSettledZone` | true | P4 |
| `BalancesRecentDays` / `BalancesReadHoursCentral` | 400 / [8, 17] | |
| `BalancesFrequencies` | Daily, Weekly, Monthly, Seasonal, Annual | O5: Mako gets Daily |
| `BalancesHistoryStart` | 2005-01-01 | |
| `FullRefreshDay` / `FullRefreshHourCentral` | Saturday / 10 | |
| `ForecastDeadlineHourCentral` | 10 | |
| `MaxDeleteFraction` | 0.01 | §6.3 |
| `DailyRequestBudget` / `BackfillStopAtRequests` / `RunRequestSoftCap` | 15000 / 12000 / 450 | after cutover: 18000 / 15000 |
| `StaleStageHours` | 24 | |

**Platform settings.**
- `EnabledLoaders` gets `Gaslytics` only after step 2.
- `Watchdog:Loaders:Gaslytics` is `{ "MaxGapHours": 8 }`. The overnight gap is 23:10→05:10, 6 h, plus
  2 h of margin.
- `RunDeadlineMinutes:Gaslytics` is 90. The soft cap keeps runs to about 45 min or less.
- `AdditionalProcessesTimeoutSeconds` stays at 1800, the global value. `DLP.merge_gaslytics` uses up
  to 900 s of it.

**Dispatcher.** Cron `10 5-23 * * *` (Central), `ScheduleSourceId` 2.

**`DATA_VOLUME`.** If it is enabled later, leave Gaslytics out or give it its own thresholds.
`RecordsProcessed` counts changes, so it is noisy.

---

## 11. Resume-key and status-matrix check (`.claude/skills/resume-key-and-status-matrix-check`)

| Check | Result |
|---|---|
| 0. Correction horizon | **Pass, with written deviations.** 10/10 is explicit. The flows Daily floors (21/28) come from the evidence (§4.1). Aggregates stay hot until their period ends + 21 days. Balances have no settled zone, because they are restated (§4.2). The forecast is current-vintage only (§4.3) |
| 1. Settled keys stable; hot keys vary at the intended cadence | **Pass.** The settled keys `day=D` and `freq=F;day=P` are shared by the scheduled reads and the fill. The hot tokens are `run=yyyyMMddHH`, `run=yyyyMMdd`, `slot=`, `week=` and `audit=` |
| 2. Legitimate empty results succeed where required | **Pass** (§4.6) |
| 3. Malformed requests throw | **Pass.** 422 is never retried. A 200 with an ignored filter fails at the ceiling and the scope assertion |
| 4 / 4a. Auth and key refusal | **Pass.** 401 stops the run. 403 stops the endpoint or the run. A quota 429 or the ledger cap stops the run. A per-second 429 waits |
| 5. Provider and validator windows agree | **Pass**, provided the validator's windows come from the provider's helper |

**Risks if the configuration is tightened.**
- `MinSettledAfterDays` below 12.6 freezes days that still receive rows.
- `AuditCycleDays 0` removes settled-zone delete detection.
- A `DailyRequestBudget` below ~3,000 starves the Recent tier.
- A lower merge `@MaxSeconds` stretches the catch-up.

**Tests to pin.**
- **Keys and windows:** every key format; both clocks; the latest-read-hour slot rule; no overlapping
  scopes in a run; no settled key for a hot day; the fill runs oldest first and is absent when the
  history read fails; deferral opens no load-log row.
- **Reads:** every filter and sort string, byte for byte; the page-1 ceiling; the scope assertion;
  reconciliation and the count-change restart; the empty and shrink rules per tier; the status-matrix
  rows.
- **Contract and values:** the TVP contract against `002`; the forecast vintage, deadline and gap
  rules; strings stored as published; decimal-scale overflow fails.
- **Budgets and widths:** the budget coupling; `arm` string widths ≤ the Mako widths from §12 item 11.
- **Core:** the `StagedScopeWriter` stage/apply/discard contract. These run in the solution-wide suite
  (O1).

---

## 12. Facts to verify before build

| # | Fact | Why | How (read-only) | If negative |
|---|---|---|---|---|
| 1 | Is `flowDate` sortable on pipeline flows? | Multi-date units (THR, Far future) | One `sort=flowDate:asc,…` GET; a 422 means no | Per-day THR units (+57 requests/day). Far future must be ≤ 1 page, or it fails |
| 2 | Is `dateFrequency` sortable on market balances? | The alternative to per-frequency units | One GET | No change |
| 3 | Is `geographyPov` ↔ `geographyPovId` 1:1? | Whether the sort covers the key | Distinct pairs in a 46-day pull | A duplicate key fails loudly; ask S&P |
| 4 | Which forecast fields are sortable? | Only if a vintage outgrows a page | One GET | Fails with "outgrew one page" |
| 5 | Market-balances row counts for the non-Daily frequencies | §5 sizing | `pageSize=1` count probes | Resize §5 |
| 6 | When does the daily quota reset? | The ledger day | `x-ratelimit-*` headers across UTC midnight | The ledger stays far under the quota either way |
| 7 | Latency at concurrency 1/2/3/4 | Concurrency setting, run length | Interleaved cells on a healthy endpoint, with unique URLs (the EIA lesson) | Use 2 |
| 8 | How far back THR and late physical revisions reach | `ThrHotDays`, `AuditCycleDays` | API full days aged 30/45/60/120/365 vs Mako, diffed by `locationTypeCode` | Resize the tiers |
| 9 | Observed 401/403/429 shapes | The status matrix | Owner decides whether to probe with a wrong credential | Keep the conservative classification |
| 10 | The legacy loader's real daily request count | The shadow budget | `API_Info_Log` rows/day for 63–65 × pages per fetch | Adjust `DailyRequestBudget` |
| 11 | **The Mako catalog** | H1–H5, the merge, the views | Read `sys.columns`, `sys.indexes`, `sys.identity_columns`, `sys.sql_modules` and `sys.database_permissions` (see the list below the table) | The hotfixes adapt; the design does not change |
| 12 | Is the balances natural key unique? Are the 14-day duplicates exactly 28 rows? | H1 PKs | `GROUP BY` the key, `HAVING COUNT(*) > 1` | Keep the latest log; list the cases for the owner |
| 13 | **Merge throughput** into V1 (rows/s, inserts and compares) | Catch-up duration (O8 fallback), `@BatchRows` | On DEV against a restored or partial copy | Spread the catch-up over several nights |
| 14 | **Free space and duration for the V1 build** | Disk and window | DBA, on a restored copy. Size `_New` (~20.8M pre-2021-12-16 rows + V1's 2021-12-16..2025-01-02 latest snapshots + V2's 77.9M, PAGE compressed, then the catch-up to ≈ 204M + 20.8M rows); time to populate and swap; log space; free space on Mako's data volume while `_Old` (126 GB) and V2 (56 GB) still exist | Plan the volume, and split the populate across nights (it is resumable) |
| 15 | The time zone of `componentCreateDate` | Representation only | Compare with `lastModifiedDate` on new points | Stays "as published" |
| 16 | Is a forecast vintage revised intraday? | Confirms the hourly re-read | The shadow run (`Updated` > 0) | Keep the re-read anyway |
| 17 | `essentials-delta`: key, unit, delete representation, `validFrom` filter, coverage | G5 follow-up | A spike on 2–3 days against the mirror | Stays out of scope |
| 18 | V1 snapshots per day for `flowDate` < 2025-01-03 | The 98% rule | `COUNT(*)`, `COUNT(DISTINCT API_Log_Id)` by `flowDate` | Review the rule if multi-snapshot days are common |
| 19 | G6: is `flowDate` the gas day, or D−1? (owner asks S&P) | Interpretation | Vendor answer | Decide on a view-level shift later. No key changes |
| 20 | Do the aggregate (2007+) and balances (2005+) histories roll forward? | Fill bounds | `GroupBy` minimum date on two days a week apart | The shrink guard already prevents tombstoning |
| 21 | Market balances' week-over-week restatement volume | Merge sizing on the refresh day | `Updated` from the second weekly refresh in the shadow | Lower `@BatchRows`, or move `FullRefreshDay` |
| 22 | Does an S&P error body echo the credential? | Redaction | Inspect a 422 body | Redaction applies anyway |

What item 11 reads in the Mako catalog:
- **For V1, V2, balances and 14-day:** each column's type and nullability (V1/V2 `flowDate`,
  `pipelineId` nulls, `pipelineOperatorId`, `locProp`, any `REAL`, string widths); whether `Id` is an
  identity; PK and index names; `RecordDate`; explicit GRANTs on V1.
- **For the four views:** their output types (balances `ReportDate` = `API_Param`'s type).
- **House conventions:** the DLP column types used by the house tables; the
  `conduit.usp_Log_Loader_Results` and `conduit.Merge_Results` signatures; an existing
  `core.AdditionalProcesses.ProcessText` value; Mako's collation.

### 12a. Verified 2026-12-16 (read-only, `ARMH-OPSDB01`)

Items 11, 12 and part of 18, read from the live catalog. These are inputs to the SQL stage.

- **Collation.** Mako is `SQL_Latin1_General_CP1_CI_AS` (database and every string column). `001`
  creates `Gaslytics` with it (P5).
- **V1 `vendor.Gaslytics_Pipeline_Flows`.** 53 columns.
  - `Id INT IDENTITY NOT NULL`, `RecordDate DATETIME NOT NULL`, `API_Log_Id INT NOT NULL`,
    `flowDate DATE NOT NULL`, `lastModifiedDate DATETIME`, `componentCreateDate DATETIME`.
  - Every string is `NVARCHAR(150)`, including `componentPointId`, `pipelineOperatorId` and
    `legacyPointLogicLciId`.
  - `INT`: `legacyPointLogicPointId`, `legacyBentekPointId`, `pipelineId`, `meterTypeIdPrimary`,
    `meterTypeIdSecondary`, `locationTypeId`, `flowDirectionId`, `companyId`, `locProp`, `domainId`,
    `regionId`, `subregionId`, `stateId`, `countyId`, `producingAreaId`.
  - `FLOAT`: `latitude`, `longitude`, `designCapacity`, `operationalCapacity`, `scheduledVolume`,
    `utilization`. `bestAvailable BIT`. No `REAL`.
  - PK `PK_Gaslytics_Pipeline_Flows` is clustered `(flowDate, Id)`. Every key column except `flowDate`
    is nullable, but none was NULL on 7 sampled days (2016 to 2026). Each sampled day held exactly
    one snapshot.
  - ⚠ **Explicit `GRANT SELECT` on the V1 table to `ARM\svc_WCSBDshBrd-Dev` and
    `ARM\svc_WCSBDshBrd-Prd`** (a WCSB dashboard; these are V1's direct readers). Grants belong to
    the object, so after the H2b swap they stay on `_Old`. **H2b must re-grant both on the new V1
    in the same transaction as the rename**, or the dashboard loses access at cutover.
  - What V1 holds before the vendor window (the table above, §8.1): month-start Monthly/Annual
    aggregates for 2014–2020 (~1.4M rows), and Daily from **2021-06-15** (2021-01-01..12-15:
    ~19.4M rows).
- **`vendor.Gaslytics_14_Day_Ahead`.** 24 columns: `Id INT IDENTITY`, `RecordDate DATETIME NOT NULL`,
  `API_Log_Id INT NOT NULL`, `flowDate DATETIME`, `lastModifiedDate DATETIME`, `forecastDate DATE`,
  strings `NVARCHAR(150)` (including `modelId`), the `…Id` columns `INT`, `volume FLOAT`.
  - PK is `(API_Log_Id, Id)`.
  - `(forecastDate, flowDate, modelId)` has **28 duplicate groups (56 rows)**, and exactly **28** rows
    have `API_Param <> forecastDate`. Deleting those 28 (O6) is what frees the key. No key column
    is NULL.
- **`vendor.Gaslytics_Market_Balances`.** 22 columns: `Id INT IDENTITY`, `RecordDate`, `API_Log_Id INT
  NOT NULL`, `flowDate DATE`, `lastModifiedDate DATETIME`, strings `NVARCHAR(150)` (including
  `modelId`), `geographyPovId INT`, `rowOrderRanking INT`, `value FLOAT`.
  - PK is `(API_Log_Id, Id)`.
  - The natural key `(flowDate, dateFrequency, geographyPovId, concept, category, rowOrderRanking)`
    is **unique, with no NULLs**, and only `Daily` is present.
- **`vendor.API_Info_Log.API_Param`** is `VARCHAR(50)`, formatted `yyyy-MM-dd`. So the balances view's
  `ReportDate` is `VARCHAR(50)`. Because it equals `flowDate` on every row, H4a can expose
  `CONVERT(VARCHAR(50), flowDate, 23) AS ReportDate` and **skip adding a balances column** (same
  type, same values).
- **House DLP columns** (from `vendor.agsi_gas_storage`): `dlp_last_update DATETIME NULL`,
  `update_timestamp DATETIME NOT NULL`, `IsDLP BIT NULL`.
  - ⚠ `DATETIME` resolves only to ~3 ms (it rounds to .000, .003 and .007).
  - `arm.ModifiedAtUtc` is `DATETIME2(3)`. Stored as `DATETIME`, a stamp can round *down*. The P6
    test `dst.dlp_last_update < src.ModifiedAtUtc` would then stay true, and the row would be
    re-updated every run within the lookback.
  - The columns are new on these tables, so **type `dlp_last_update` as `DATETIME2(3)`** here.
    If the house type must be kept, compare `CAST(src.ModifiedAtUtc AS DATETIME)` instead.
- **`conduit.usp_Log_Loader_Results`** takes `(@LoaderName VARCHAR(150), @TableName VARCHAR(150),
  @MergeResults conduit.Merge_Results READONLY)`. `conduit.Merge_Results` has one column,
  `Action NVARCHAR(10)`.
- **`core.AdditionalProcesses.ProcessText`** holds a bare name, for example `Mako.dlp.merge_agsi`.
- **API sort support (items 1, 2, 4), probed with 4 requests:**
  - Pipeline flows accepts `sort=flowDate:asc,dateFrequency:asc,nominationCycle:asc,pipelineId:asc,componentPointId:asc,locationTypeCode:asc`
    on a two-day filter (200; `count` 235,932 for 2026-12-01..02). **Multi-day units can sort by
    `flowDate`.**
  - Market balances accepts `sort=dateFrequency:asc,flowDate:asc` (200; 1,440 rows on 2026-12-01, a
    month start).
  - The forecast accepts `sort=flowDate:asc,modelId:asc,pointOfView:asc` (200; 8,022 rows).
  - An unknown sort field answers **422** with `"cause":"sorting is not allowed on these fields: …"`.
    A bad sort is loud, never silently ignored (unlike a malformed filter).
- **Item 22.** The 422 body is `timestamp`, `status`, `error`, `path`, `cause` and `Request-ID`. It
  does **not** echo the credential.

## 13. Owner decisions (decided 2026-12-16) and risks

| # | Decision |
|---|---|
| O1 | **Decided: yes.** `StagedScopeWriter` goes in Core. CODE_TESTER runs the solution-wide tests |
| O2 | **Decided (replaced):** V1 is the single pipeline-flows target and is rebuilt by build-and-swap (§8.1). V2 is retired, and its view moves to V1. `_Old` and V2 are dropped later as a separate owner step |
| O3 | **Decided:** future flow days go into V1, and the views filter `<= today` |
| O4 | **Decided:** audit cycle of 182 days (~110 requests/day) |
| O5 | **Decided:** balances aggregates stay in `arm` only. Mako gets Daily |
| O6 | **Decided:** delete the 28 mislabelled 14-day rows, enabling the natural-key PK |
| O7 | **Decided: yes,** PAGE compression, applied to the V1 build |
| O8 | **Decided:** an overnight manual catch-up at the switch, spread over more nights only if item 13 requires it |

**Risks.**
- **The V1 build** needs space for `_New` while `_Old` and V2 still exist, plus a populate window
  (item 14). The swap itself blocks readers for seconds.
- **Catch-up lag.** Until the catch-up finishes, the newest days in V1 are V2's state at the switch.
- **The V2 table** freezes at the switch, so direct readers of that table (not its view) go stale
  until it is dropped. Query Store on Mako would find them first.
- **V1 `Id` values change**, and V1 becomes one row per key. Consumers that de-duplicated snapshots
  still work.
- **Direct table readers** see future flow days in V1 and full vintages in the 14-day table.
- **The vendor publishing during a read** causes a restart. If it persists, hot units fail.
- **The rolling window.** Each day of delay before the fill reaches the oldest days leaves one more
  day covered only by V1.
- **One credential** is shared with the legacy loader until cutover.
- **The 401/403/429 shapes** are reconstructed, not observed.
- **Lock escalation** on V1 during merge batches.
- **Data lives in two places,** `Gaslytics` and Mako, as it does for every loader.

## 14. Deliverables by stage

**DATABASE_DEVELOPER**
- `sql/Gaslytics/001_CreateGaslyticsDatabase.sql`. Line 1 is `USE [master];`, then
  `USE [Gaslytics];` before the objects.
- `002_CreateGaslyticsTvpTypes.sql`, `003_CreateGaslyticsProcedures.sql`,
  `004_CreateGaslyticsComparison.sql`.
- `999_DropGaslyticsObjects.sql`, which drops `arm` objects only.
- `sql/Gaslytics/005_MergeGaslyticsToMako.sql` (H3, the merge proc, `USE [Mako];`; run at the cutover,
  not with 001–004).
- `sql/Gaslytics/hotfixes/`: H1, H2a, H2b, H4a, H4b, H5, DropOldTables, DropLegacy. Each starts
  with `USE [Mako];`.
- `sql/Core/hotfixes/<date>_AddGaslytics.sql`, starting with `USE [DataLoaderPlatform];`.
- Every `IF`/`SELECT` laid out per the `sql-formatting` skill.

**CODER**
- `src/DataLoader.Gaslytics/`.
- `src/DataLoader.Core/Sinks/StagedScopeWriter.cs` (O1).
- The `appsettings.json` entries, kept out of `EnabledLoaders`.
- `tests/DataLoader.Gaslytics.Tests/` and the Core tests (§11).
- `docs/runbooks/gaslytics.md`, per the org README/RUNBOOK rule: ownership, environments, data,
  diagram, §9 operations, the shrink-guard procedure, and the catch-up and swap procedures.

**CODE_TESTER:** solution-wide, because Core changes.

**DATA_QUALITY_VALIDATOR:** only after step 2. Gaslytics is build-only until then.
