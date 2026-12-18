# SoCalGas loader: design (replaces `API_Loader` rows 3, 6, 7)

Status 2026-12-16: stage 2 (design). The owner accepted SC1–SC8 and X1–X4 on 2026-12-16 (§16); the
pre-build checks are in §13a and this revision applies them (SC9 in §16a is new). Nothing is built or
deployed, and the `SoCalGas` database does not exist yet. Vendor facts come from `docs/apis/SoCalGas.md`, cited as "API §n"; PG&E facts from
`docs/apis/PGE.md`, cited as "PGE API §n". Any number this design needs that those docs do not give is
listed in §13 as a fact to verify. Cadences, caps, timeouts and sizes chosen here are labelled as
design settings or estimates, not vendor facts. Nothing is invented.

SoCalGas is the fourth of six modules absorbed from `etl-tools\API_Loader`
(`docs/design/ApiLoaderAbsorption.md`). Patterns P1–P9 (`docs/design/Gaslytics.md` §0) are binding.
It reuses Eurostat's R1 (version-token keys) and R2 (composite-cursor merge batching) and TCEnergy's
R4 (Mako-shaped `arm` views).

**This doc also holds the normative contract for the Mako table that SoCalGas shares with PG&E**
(`vendor.Operations_Forecast`, its five lookups and its 12 views): §9.1–§9.6 and the shared hotfix
SH1–SH3 in §9.10. `docs/design/PGE.md` §9 follows that contract and refers here. If the two docs ever
disagree on a shared rule, this one wins and `PGE.md` is corrected.

**Binding inputs and where each is met**

| Input | Met in |
|---|---|
| A. Mako tables and views keep working, fed by `Mako.DLP.merge_socalgas` after each run | §9. One step, SourceIds 1, 4, 5 only (§9.3) |
| B. History stays in Mako; nothing copied | §5.5. `arm` holds what the vendor serves. Mako keeps every legacy vintage it has |
| C. Corrected values | §9.5 (`real` → `FLOAT`), §9.6 (adoption of re-fetchable pages), §9.12 |
| S1. Both modules are built; usage checked after cutover | §10 step 10 |
| S2. Keep each distinct intra-day version, including the final ~20:20 PT one | §5.2–§5.3, §7.4, §8.2. 15-minute polling; a version is stored only when content changes; Mako source 4 gets every version (§9.8) |
| S3. Store the per-event maintenance detail | §5.4, §8.3: firm capacity and `(FlowDate, PointNo, EventId, Reduction, Description)`, with change history |
| S4. Keep Mako's SoCalGas 2020-09-30..2023-10-31 history in Mako | §5.5, §9.6: the merge only touches pages `arm` holds, and `arm` never holds pages below the vendor floor |
| Conventions: own DB via `001`, `arm`, typed tables, TVP→apply on change, Central times, watchdog, dispatcher, outside `EnabledLoaders` until the SQL is deployed | §3, §8, §11 |

---

## 0. Patterns applied

| # | Pattern (Gaslytics §0) | How SoCalGas applies it |
|---|---|---|
| P1 | Staged scope mirror | Core's `StagedScopeWriter`, **unchanged**. Scopes: one Daily Operations page (140 staged rows), and one maintenance read range (capacity cells and events in **one** TVP with a `Kind` discriminator, so a read applies in one transaction without a second writer). Header values (`LastUpdated`, `LastPublished`, the fetch instant, the content hash) travel as apply scope parameters (the TCEnergy precedent) |
| P2 | One scope object per unit | `OpsPageScope(EstimateDate)` builds the URL and asserts `hiddenEstimateDate` and the five header dates. `LedgerScope(From, To)` validates the range **before sending**, builds the URL, walks the header columns to derive the year, and supplies `@From`/`@To` to the apply |
| P3 | Request ledger | **Not used** (written deviation, as TCEnergy and Eurostat). Public site, no key, no published limit (API "Shared facts"). About 105 requests a day (§6). 403/429 stop the run |
| P4 | Settled-zone fill | Daily Operations pages from the vendor floor (probed daily) to today − `DaysBack`, oldest first. Maintenance month blocks from `MaintenanceHistoryStart` (§5.4) |
| P5 | Database bootstrap | As specified, with Mako's collation `SQL_Latin1_General_CP1_CI_AS` (Gaslytics §12a). **Deviation:** the two version tables never delete. Daily Operations versions are immutable; maintenance uses validity intervals (`ValidFrom`/`ValidTo`), so "closed" replaces `IsDeleted` |
| P6 | Mako merge proc plus deletes | `DLP.merge_socalgas` (§9.7). R2 cursor over touched pages and report days. Deletes are mirror deletes inside one owned scope. Shared-table rules §9.1–§9.4 |
| P7 | Mako hotfix checklist | Shared SH1–SH3 (run once, for both modules) plus SC-H1–SC-H3 (§9.10). **In place only**: the table is small (3,766,194 rows, 132 MB), its key is kept, and it has no object-level grants to lose (§13a item 1). Every new column is NULL-able, because the server is Standard Edition (§9.2, §13a item 7) |
| P8 | Rollback-compatible legacy procs | The shared generic proc is patched in SH1. The SoCalGas maintenance wrapper is patched in SC-H1, which also fixes its Feb 29 year bug (API §2.7) |
| P9 | Shadow comparison | `arm.usp_CompareArmToMako` (`004`), three pairs, plus the version-capture gate G1 (§10 step 5) |

**R1 here:** the maintenance window unit is keyed on the ledger's `Last Published Date` token (`lp=`),
read by a cheap one-day probe. **R4 here:** `arm.vw_Mako_*` views (§8.4) are the only place arm→Mako
rules live; the merge and the P9 comparison both read them.

**Core impact.** One small addition, because SC6 was accepted: a `UsPacificTime` helper in Core
(§3.1), shared with PGE. CODE_TESTER runs the solution-wide tests once for that change.

---

## 1. Legacy being replaced (detail in API §3)

`\ETL Tools\API Loader` (every 10 min, 04:15–00:15 Central) reads `Mako.vendor.API_Info` ids 3, 6 and
7. It splits HTML on string markers, bulk-copies `vendor.Operations_Forecast_Raw`, and the generic proc
`vendor.usp_Operations_Forecast_Process_Raw` appends every row to `vendor.Operations_Forecast`. The
table, its lookups and the four SoCalGas-relevant views **stay**, fed by the merge step.

| Legacy defect (API §3.6) | New behaviour |
|---|---|
| 1. The final version is never stored (30/30 days differ in 43–64 of 126 cells) | 15-minute polling until 23:52 CT; the final (20:15–20:22 PT = 22:15–22:22 CT) is caught by the 22:22/22:37 polls, and the next day's correction pass re-reads it in any case (§5.2, §5.3) |
| 2. #3 duplicates #6 (700/711 identical) | One read path. Mako source 1 becomes the **latest (final) page per gas day**; source 4 holds every distinct version (§9.8) |
| 3. Hourly vintages labelled by the Central clock | `ReportDate` is the page's own `hiddenEstimateDate` (§9.2) |
| 4. Lost slots never re-read | Every page in the 10-day window is re-read daily; versions are detected by content, not by slot (§5.3) |
| 5. `real` rounds the storage balance to multiples of 8, and `Cumulative Customer Imbalance` above 2^24 too (§13a item 5) | `arm` is `DECIMAL`; Mako's `OperationValue` becomes `FLOAT` (§9.5). Pages from the vendor floor are rewritten with exact finals (§9.6). Legacy-only rows stay rounded (§9.12) |
| 6. MCF/°F rows under `(Dth)` categories | `arm.DailyOpsRow.Unit` records the real unit. Mako keeps the legacy category names, because both pivot views are built from them (SC7) |
| 7. Maintenance down 14½ months while "complete" | Parse failures fail the unit and reach the failure email and the watchdog; the merge is a separate step whose failure raises `ADDPROC_FAILED` |
| 8. Maintenance year inference breaks on Feb 29 | The year comes from walking the columns from the requested `fromDate` (§7.3). The legacy wrapper is patched too (SC-H1) |
| 9. Event detail and past-day restatements discarded | Stored with change history in `arm` (§8.3) |
| 10. A page with no table becomes an exception; a layout change becomes "complete, 0 rows" | Every 200 is classified by its body (§4). A missing table without a known message fails loudly; a missing known row fails the unit |
| 11. 2020–2023 history exists only in Mako | Kept there and never touched (S4, §9.6) |

---

## 2. Vendor behaviours the design depends on

All are verified in the API doc unless marked.

- **Host and access** (API "Shared facts"): `https://www.socalgas-envoy.com`, plain cookie-less GET, no
  key. **Every outcome is HTTP 200**; the body carries `[msg:NNNN]` codes. No `ETag` or `Last-Modified`
  (saved headers, `scratchpad\probes\SoCalGas\raw\*.hdr`); `Cache-Control: no-cache`;
  `Vary: Accept-Encoding,User-Agent`; a `TS01087c2d` cookie is set, which looks like a web application
  firewall's *(inferred from the name)*; its tolerance of an automated client over days is §13 item 8.
- **Charsets:** Daily Operations is UTF-8; the maintenance ledger is **ISO-8859-4**; the msg:6006 error
  page is **ISO-8859-1** (§13a item 9). Every body is decoded by its own declared charset, never by the
  endpoint's usual one. .NET 8 decodes ISO-8859-4 only after
  `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)`.
- **gzip is served** on both pages (§13a item 15): a Daily Operations page is 57,154 bytes decoded and
  6,162 on the wire.
- **Daily Operations** (API §1): one page per gas day E, 28 rows × 5 columns, 126 non-blank cells. Machine
  attributes on every cell (`td@id`, `groupType`, `realValue`). `hiddenEstimateDate` is authoritative.
  Column roles `daf, dof, dbf, dbf1, dbf2` = E−1..E+3 on all 45 pages.
  - Republished several times during day E: 08:05→12:05 PT changed on 376/376 days, 12:05→16:05 on
    380/380, 16:05→20:05 on 246/380. **Final at 20:15–20:22 PT** on 44 of 45 pages; one next-morning
    republish (03/09/2026 09:07 AM). No update later than E+1 was seen (API §1.7).
  - **`LastUpdated` is not a change token**: receipts changed under an unchanged stamp (API §1.7).
  - **No column is final at first read, not even Actual (`daf`).** `Cumulative Customer Imbalance`'s
    Actual changed during the day on 1,010 of 1,011 pages and between the legacy's 18:00 and 22:00 CT
    reads on 714 of 1,005; temperature's changed earlier in the day on 93 pages (§13a item 10). Only the
    final page is final.
  - Archive floor 11/01/2023, probably rolling monthly *(inferred)*; ~1,140 pages. msg:6006 = not
    published, msg:24526 = before the floor (the floor date is in the text), msg:6007 = malformed.
  - A page has no hours: DST cannot duplicate a key (API §1.6, §1.8).
- **Maintenance ledger** (API §2): explicit `fromDate`/`toDate` (inclusive, `MM/dd/yyyy`) work; the
  default is today..today+89.
  - 90 days ≈ 2.37 MB; 10 days ≈ 290 KB; 122 days ≈ 3.19 MB; ~26 KB per day.
  - **A bad `fromDate` returns 223 MB of zeros from 2000-01-01**; a reversed range returns a 46 KB page
    with no date columns and no message.
  - Day headers are `Mon dd` with **no year**.
  - `maintData.capacity[...]` holds firm capacity and per-event reductions, descriptions and event ids;
    every array ends with one sentinel. `displayed = Σ` and `comment = Σ` always held. **Available is
    clamped at 0:** `Available = max(0, firm − Σ reductions)`. When Σ exceeds firm the page shows
    Available 0; seen on `Storage - INJ` (26) and `Storage - WTH` (27) with firm 0, on 31 cells in
    12/2014, 61 in 12/2015, 62 in 12/2020 and none in the current window, and on point 13 with firm
    553,000 in 03/2024 (§13a item 12, corrected).
  - Republished irregularly (64 of 106 day-over-day comparisons changed, 178–356 of ~2,740 cells
    typically, 1,866 on 2026-09-19). **Past flow days are overwritten in place** (10 of 320 cells on 5
    of 10 days within 10 days). `Last Published Date` is identical for every query on a day.
  - History reaches before 2015: 12/2014 and 01/2010 return the normal shape (§13a item 12). A 31-day
    range has the normal shape; a one-day range is 51,186 bytes (6,808 gzipped, §13a item 14).
- **Stamps** carry the suffix `PCT` in both PST and PDT (API "Shared facts").

---

## 3. Time

### 3.1 Pacific wall-clock stamps → Central instants (a rule table, never an OS time-zone lookup)

`LastUpdated` and `LastPublished` are Pacific wall-clock times whose `PCT` suffix never says the offset.
`UsPacificTime` converts them with the **US 2007 rule coded explicitly** (the TCEnergy `AlbertaTime`
lesson: a silent dependency on OS time-zone data is what broke there):

| Local stamp L | Result |
|---|---|
| Before 2007-03-11 02:00 | **Refused**: instant NULL, text kept, one warning. No stamp that old is expected (pages from 2023) |
| From the 2nd Sunday of March 02:00 to the 1st Sunday of November 02:00 | −07:00 (PDT) |
| Otherwise | −08:00 (PST) |
| Spring-forward gap, 02:00–02:59 on the 2nd Sunday of March | **Impossible**: instant NULL, text kept, warning |
| Fall-back overlap, 01:00–01:59 on the 1st Sunday of November | The earlier instant (PDT), with a warning. Update stamps fall 07:00–21:00 local, so none is expected |

- The instant goes to Central with `DataLoader.Core.Dispatcher.CentralTime.ToCentral` and is stored as
  `DATETIMEOFFSET(0)`, with the published text next to it.
- **A stamp never fails a unit.** Neither stamp is part of a key, and a failed live unit would lose an
  intra-day version forever (S2).
- **Why not "Central − 2 h":** Pacific and Central switch at their own local 02:00, an hour apart in UTC,
  so on each DST night the gap is 1 h or 3 h for an hour. The rule table is exact.
- Test vectors (API "Shared facts"): `11/01/2026 08:20 PM PCT` → PST → 2026-11-01 22:20 −06:00;
  `06/01/2026 08:17 PM PCT` → PDT → 2026-06-01 22:17 −05:00.

### 3.2 Dates and "vendor today"

- Gas days (`EstimateDate`, `ColumnDate`, `FlowDate`) are Pacific gas days stored as `DATE`, as
  published. Nothing is converted.
- **"Vendor today" (T) is the Pacific date of `StartedAtUtc`**, computed with the same rule table.
  Every vendor-facing window (the live page, the ledger window, hot and settled zones) uses T. With the
  cron in §5.1 (06:07–23:52 CT = 04:07–21:52 PT) T always equals the Central date; an on-demand run
  between 00:00 and 02:00 CT gets the correct, earlier T.
- The maintenance "report day" of a read is the Pacific date of its fetch instant (§9.2).

### 3.3 Keys

`ScheduleClockUtc` in Central decides every key token (`slot=`, `run=`, `week=`) and every hour gate
(the platform rule). `StartedAtUtc` decides T and every date window. `DateFrom`/`DateTo` are ignored.
On-demand runs behave exactly like scheduled runs.

---

## 4. Status matrices

Quoted vendor text goes through `ErrorTextRedactor` (platform rule; there is no secret). Polly retries
only 408, 502, 503 (without `Retry-After`), 504, per-attempt timeouts, connection resets, DNS and TLS
handshake failures (the legacy saw all of the last three, API §3.6). Redirects are not followed
(`AllowAutoRedirect = false`). Responses are streamed with a hard byte cap (`MaxResponseBytes`).

### 4.1 Daily Operations (`ViewExternalDailyOperations.getDailyOperation?estimateDate=E`)

| Response | Meaning | Action |
|---|---|---|
| 200 with `table#ledger_table`, `hiddenEstimateDate` = E, header dates E−1..E+3, all 28 seed `RowId`s × 5 roles | Data | Build, stage, apply |
| 200 with `hiddenEstimateDate` ≠ E | Clamp or drift | **Fail the unit**, nothing applied, no retry in this run |
| 200 `[msg:6006]`, E = T (live unit) | Not yet published | **0-row success**, note "not yet published" |
| 200 `[msg:6006]`, E < T | A past page missing | Fail; alerts |
| 200 `[msg:24526]`, fill unit | Below the vendor floor (it rolled) | Success with 0 rows and a warning; the settled key completes (the page can never be read again) |
| 200 `[msg:24526]`, live, hot or settled unit | The floor moved into the normal window | Fail loudly |
| 200 `[msg:6007]` | Malformed request (a bug: dates are formatted by code) | Fail, no retry |
| 200 without the table and without a known `msg` | Layout change or edge error page | Fail loudly, no retry in this run |
| 200 with a seed `RowId` missing, a 6th value column, or a non-numeric `realValue` | Layout change | Fail the unit |
| 200 with a blank among the 126 always-published seed cells (all but the 14 structural blanks; added 2026-12-17) | A partial or empty page | Fail the unit: as the latest version it would delete those cells' Mako source-1 rows (§9.7 mirror). Every saved page holds all 126 |
| 200 with an unknown extra `RowId` | New vendor row | Stored, one warning per run, not mapped to Mako until the seed knows it |
| 200 with a label, `Section`, `groupType` or display-text drift on a known row | Cosmetic drift | Stored as published; one warning per run; validator finding. **Never fails**: a failed live read loses a version (S2) |
| Body over `MaxResponseBytes` (1 MB) | Not a Daily Operations page | Fail, stream aborted |
| 3xx | Not followed | Fail |
| 403, 429, or 503 with `Retry-After` | WAF or throttling | **Stop the run.** Units not yet started open no load-log row. No retry |
| 408 / 502 / 503 / 504, timeout, reset, DNS, TLS | Transient (legacy evidence, API §1.2) | Polly, then fail; the next run retries |

### 4.2 Maintenance ledger (`ViewExternalSystemMaintenance.getMaintenanceImpactLedger?fromDate=F&toDate=L`)

| Response | Meaning | Action |
|---|---|---|
| (before sending) F or L not a valid date, F > L, or L − F + 1 > 122 | Would draw the 223 MB zero page or the silent empty page | **Refused in code**; the unit fails without a request (a test pins it) |
| 200 whose header columns, walked from F, are exactly F..L (`MMM dd`, invariant culture) | Data | Parse table and `maintData`, check invariants, stage, apply |
| 200 with no date columns | Reversed or empty range | Fail (it cannot happen given the guard) |
| 200 whose columns ≠ F..L | Range ignored or drift | Fail |
| 200 where a point row, a `maintData` block, a sentinel or an invariant (§7.3) is missing or wrong | Layout change or truncation | Fail; nothing applied |
| 200 where Σ reductions > firm and Available = 0 on a cell | **Valid data**: the page clamps Available at 0 (§13a item 12) | Stored as published with `IsClamped = 1` (§8.3). On a point other than 26/27, one warning per run; the validator reports clamps as INFO only; never a failure |
| 200 where every firm and available capacity in the read is 0 | The garbage shape (API §2.2) | Fail |
| 200 with an event id on two points, or a repeated `(FlowDate, PointNo, EventId)` | Drift (never observed, API §2.9) | Fail |
| `Last Published Date` unparsable | Drift | Warning; `LastPublishedAt` NULL; the probe key falls back to `lp=unknown` (§5.4) |
| Body over `MaxResponseBytes` (8 MB; the 90-day page is 2.37 MB) | The 223 MB shape or drift | Stream aborted at the cap; fail |
| 3xx, 403/429, transient | As in §4.1 | As in §4.1 |

---

## 5. Work units

### 5.1 Clocks and cadence

**Dispatcher cron (Central): `7,22,37,52 6-23 * * *`**, 72 runs a day (design setting, SC3).
- **15 minutes** because intra-day versions exist only while they are current (S2) and the page has no
  change token (§2). A version that lives under 15 minutes can be missed; §13 item 10 measures it.
- **Minutes :22 and :37** straddle the final at 20:15–20:22 PT (22:15–22:22 CT), and :52 confirms it.
- **06:07 CT (04:07 PT) start:** a page's first publication time is unknown (§13 item 9; the earliest
  observed stamp is 07:46 AM PT). Nothing changes overnight after the final.
- **Minutes :07/:22/:37/:52** avoid :00 and the platform's busy :05. The first run (06:07) falls after
  the daily 11:00–11:04:30 UTC host stall on `ARMH-OPSDB01` (05:00–05:04 CST / 06:00–06:04 CDT), so it
  never starts inside it.

### 5.2 Daily Operations: live poll (S2)

| Unit | Scope | Key | Cadence |
|---|---|---|---|
| Live | page E = T | `ops;day={E:yyyyMMdd};slot={yyyyMMddHHmm}` | every run |

- Every poll reads page T explicitly (P2), never the no-date page, whose date lags (API §1.6).
- The apply (§7.4) stores a **new version only when the 140-cell content hash differs from page E's
  latest version**. Otherwise it only moves `LastSeenAt`. So 72 reads a day produce as many versions
  as the vendor publishes (3–4 a day per the legacy evidence) and nothing more.
- Page T−1 is **not** polled live; the correction pass (§5.3) re-reads it the next day at 13:xx CT
  (11:xx PT), after the one observed next-morning republish (09:07 PT).

### 5.3 Daily Operations: correction pass, settled zone, fill

| Tier | Pages E | Key | Cadence |
|---|---|---|---|
| Hot (correction pass) | T − `SettledAfterDays` < E ≤ T − 1 | `ops;day={E:yyyyMMdd};run={yyyyMMdd}` | first run at or after `CorrectionHourCentral` (13) |
| Settled | T − `DaysBack` ≤ E ≤ T − `SettledAfterDays` | `ops;day={E:yyyyMMdd}` | once |
| Fill (P4) | `VendorFloor` ≤ E < T − `DaysBack` with no completed `ops;day=E` key | `ops;day={E:yyyyMMdd}` (the settled key) | ≤ `OpsFillMaxUnitsPerRun` (20) per run, **oldest first** |

- Each re-read goes through the same version apply, so a late republish becomes a new version and a
  re-read of a frozen page changes nothing.
- **The final is guaranteed within a day.** If every live poll after 22:15 CT failed (runner down), the
  next day's correction pass stores the final as a version with `FirstSeenBy = 'C'`.
- **Vendor floor.** Once a day, in the correction-pass run (and in any run while no floor is stored),
  enumeration GETs `estimateDate=01/01/2000`, parses the floor date from the msg:24526 text (API §1.2)
  and stores it in `arm.VendorFloor`. Every run reads the stored floor with the load history. No stored
  floor, or a failed read, means **no fill units** (the Gaslytics VendorMin rule).
- **Oldest first** because the floor rolls (*inferred*, API §1.9): a page that falls below it before
  being read is lost to `arm` (it stays in Mako's source 1, legacy).
- The fill reads ~1,140 pages at 20 per run: about 57 runs, under one day (estimate).
- **No two units of one run cover the same page** (live = T; hot ≤ T−1; settled and fill below), and a
  key appears at most once per run (tests pin both).

### 5.4 Maintenance ledger

| Unit | Scope | Key | Cadence |
|---|---|---|---|
| Probe (enumeration) | [T, T], one GET | none (enumeration) | first run of each hour in `MaintenanceProbeHoursCentral` (6..23) |
| Window (R1) | [T, T + `MaintenanceWindowDays` − 1] (90 days) | `maint;win;from={T:yyyyMMdd};lp={LastPublished:yyyyMMddHHmm}` | when that key is not yet complete |
| Probe apply | [T, T] | `maint;day={T:yyyyMMdd};slot={yyyyMMddHH}` | the probe's body, when no window unit runs this run |
| Past hot | [HotFrom, T − 1] | `maint;past;run={yyyyMMdd}` | first run at or after `CorrectionHourCentral` |
| Settled month | one calendar month M | `maint;m={yyyyMM}` | once, when M's last day ≤ T − `SettledAfterDays` |
| Fill (P4) | settled months from `MaintenanceHistoryStart` (2015-01) without a completed key | `maint;m={yyyyMM}` | ≤ `MaintFillMaxUnitsPerRun` (2) per run, oldest first |
| Audit | [T − `MaintAuditDays`, HotFrom − 1] in ≤ 31-day parts | `maint;audit;week={yyyy-'W'ww};part={n}` | first run on `AuditDay` (Sunday) at or after `CorrectionHourCentral` |

- **HotFrom** is the first day of the oldest month that is not yet settled-eligible (a month is
  eligible once its last day ≤ T − `SettledAfterDays`). The hot range is therefore 10 to ~41 days, one
  request (~0.3–1.1 MB). The day a month becomes eligible, its settled key gives it one final read and
  HotFrom moves past it, so hot, settled and audit never overlap.
- **The window is keyed on the token, R1.** A new Pacific day changes `from=`, so the window is read at
  least once a day; a new `Last Published Date` reads it again. **The token's reliability is unverified**
  (§13 item 11): `LastUpdated` on Daily Operations is *not* a token. Until the shadow proves it, the
  hourly probe apply also catches today's column changes, and the past hot read catches restatements.
  If the probe fails, the key is `maint;win;from={T};lp=unknown;run={RunId:N}`, which always runs (the
  ICE precedent).
- **The probe body is applied** as a one-day scope when no window read follows, so today's changes are
  stored hourly at 51 KB decoded / 6.8 KB on the wire (§13a item 14) instead of 2.37 MB.
- **What a read stores** (§7.4, §8.3): per (FlowDate, PointNo) the firm capacity, available capacity
  and total reduction, and per event the reduction and description, each as a validity interval. A
  value that did not change writes nothing.
- **History (SC5, accepted):** the fill reads the *current view* of past flow days back to 2015 into
  `arm` only. It is not an as-published series (API §2.8) and is not sent to Mako, whose source 5 holds
  forward vintages (§9.8). About 143 months × ~0.8 MB decoded (31 days are 762–825 KB, 30–32 KB
  gzipped; §13a item 15). The ledger serves earlier years too (§13a item 12); the start stays a setting.
  The Dec 2014, 2015 and 2020 storage cells with Available clamped at 0 load as valid data (§7.3).

### 5.5 Correction horizon and backfill (skill check 0)

| Feed | Horizon | Written reason |
|---|---|---|
| Daily Operations | `DaysBack 10` / `SettledAfterDays 10` explicit; descriptor floors 2/2 | Default. The evidence would allow 2 (final by E+1 morning, API §1.7); 10 costs 8 extra pages a day |
| Daily Operations live | No date window; a 15-minute version poll of page T | Deviation: S2 versions are capturable only live |
| Maintenance past flow days | 10/10, floors 10/10, plus a weekly 90-day audit | Edits seen within 10 days; beyond is unmeasured (API §2.8, §13 item 13) |
| Maintenance forward window | Whole window every read | Every forward day stays "hot" until it is past; strictly wider than 10/10 |

**Backfill (decision B, S4).** Nothing is copied from Mako. `arm` gets Daily Operations pages from the
vendor floor (11/01/2023 today) and the maintenance current view from 2015. Mako's source 1 pages
2020-09-30..2023-10-31 and every legacy vintage of sources 4 and 5 stay in Mako only.

### 5.6 Order, concurrency, run stop

- **Order:** live page → maintenance probe/window → Daily Operations correction pass → maintenance past
  hot → settled → audit → fills. The version capture never waits.
- **`MaxConcurrentWorkUnits = 1`**, and at least `MinRequestIntervalMs` (2,000) between requests: the
  pacing used for the 70 probes that drew no throttling (API "Shared facts").
- **Run stop:** 403, 429, or 503 with `Retry-After`. Any other failure fails only its own unit.

---

## 6. Requests and etiquette

| Work | Requests/day | Bytes/day decoded (wire with gzip, §13a items 14–15) |
|---|---:|---|
| Live page | 72 | ≈ 4.1 MB (≈ 0.44 MB: 6.2 KB each) |
| Correction pass (9 hot + 1 settled) | 10 | ≈ 0.6 MB (≈ 0.06 MB) |
| Vendor floor probe | ≤ 1 | ≈ 3 KB |
| Maintenance probes | 18 | ≈ 0.92 MB (≈ 0.12 MB) |
| Maintenance window | 1–2 (legacy content changed on 64 of 106 days) | ≈ 2.4–4.7 MB (90 days not measured gzipped; 31 days compress to ~4 %) |
| Maintenance past hot | 1 | ≈ 0.3–1.1 MB |
| Maintenance audit (weekly, 3 parts) | ≈ 0.4 average | ≈ 0.3 MB average |
| **Total** | **≈ 105** | **≈ 9–12 MB decoded; under 1 MB on the wire (estimate)** |
| Fill (one-off) | ≈ 1,140 pages + ≈ 143 months | ≈ 65 MB + ≈ 115 MB decoded over ~1–3 days |
| *Legacy* | *≈ 6* | *≈ 2.7 MB* |

**Etiquette** (design rules for a public utility bulletin board):
- Serial requests, ≥ 2 s apart; never parallel against the host.
- `Accept-Encoding: gzip, deflate` with automatic decompression (served, §13a item 15). The byte cap
  applies to the decompressed stream.
- `User-Agent: ARM-DataLoaderPlatform` (the TCEnergy precedent), no cookies kept (`UseCookies = false`;
  every probe was cookie-less).
- Fill pacing per run, and a full stop on any throttling signal (§5.6).
- No request outside the cron window; the heavy maintenance window only on a new day or a new token.

---

## 7. Pipeline and sinks

### 7.1 Composition (`src/DataLoader.SoCalGas`)

| Piece | Role | Precedent |
|---|---|---|
| `SoCalGasModule` | `ILoaderModule`. One HttpClient: Polly retry (§4) wrapping a per-attempt timeout, `client.Timeout = Infinite`, `AllowAutoRedirect = false`, `UseCookies = false`, gzip, `RemoveAllLoggers()`, the UA, a 2 s pacing handler. Registers the CodePages provider | TCEnergy; the EIA timeout lesson |
| `SoCalGasDescriptors` | Seeds (28 rows, 27 points), roles, caps, floors | TCEnergy |
| `SoCalGasWorkUnitProvider` | Pure: settings + both clocks + load history + probe results → units (§5) | `TCEnergyWorkUnitProvider` |
| `SoCalGasLoadHistory` | Completed `ops;day=` and `maint;m=` keys, one read per run; empty on failure, which disables the fill | `EiaLoadHistory` |
| `VendorFloorProbe`, `LedgerTokenProbe` | Enumeration-time GETs (§5.3, §5.4) | `IceHeadVersionProbe` |
| `SoCalGasPipeline` | Streaming `ILoaderPipeline`: idempotency, concurrency 1, unit timeout, run stop, "not yet" outcomes | `TCEnergyPipeline` |
| `DailyOpsParser` | HTML → 140 cells from attributes (§7.3) | new |
| `LedgerParser` + `MaintDataParser` | Table + `maintData` script, year walk, invariants | new |
| `UsPacificTime` (Core, SC6) | §3.1 | `AlbertaTime` |
| `StagedScopeWriter` (Core) | Two tables: `DailyOpsValue`, `LedgerCell` | Gaslytics O1 |
| `SoCalGasLoadValidator` | Calls the bounded `arm.usp_ValidateLoad` after the run | Criterion rule |

The Mako merge is **not** C#; it runs as a `core.AdditionalProcesses` step (§9.7).

### 7.2 Read loop (one unit)

1. `BeginAsync`: a completed key skips before any request.
2. New `LoadToken`. Record the fetch instant (UTC) when the response headers arrive.
3. Fetch (or take the held probe body). Classify per §4. Parse and validate **everything** before
   staging (§7.3).
4. "Not yet" (live msg:6006) and "below floor" (fill msg:24526): `CompleteSuccess(0)` with the note.
5. Stage in one call (140 rows; a 90-day ledger is ≈ 2,250 cells + ≈ 2,100 events, under 10,000).
6. **Apply once** (§7.4). `CompleteSuccess` with changes only, so a healthy re-read reports 0.
7. On failure: `TryDiscardAsync(cause)`; a guard trip keeps its stage for diagnosis.

### 7.3 Parsing and row building

- **Daily Operations: attributes, not text** (API §1.4). Per value cell: `RowId` from the label cell's
  `id`, `ColumnRole` from `groupType`, `Value` from `realValue` parsed as invariant `decimal`
  (empty → NULL; more than 3 decimals or a non-number fails). `ColumnDate = EstimateDate + offset(role)`
  and must equal the header date. `DisplayText` kept as published (NBSP trimmed). `CellId` must equal
  `RowId_role`.
- **Content hash:** SHA-256 over `(RowId, ColumnRole, Value or a NULL marker)` for every cell, ordered
  by seed `SortOrder` then role (unknown rows last, by `RowId`), joined with U+001F. Labels and display
  text are not hashed: a version is a change of values.
- **Ledger:** decode as ISO-8859-4. From the table: 27 point rows in seed order (`PointNo` from the
  `showReductionDetailsPanel` argument), header flags equal to the seed, available capacity and
  displayed reduction per cell. From `maintData`: per point and day, `firmCapacity`, `reductions[]`,
  `descr[]`, `event[]`, last element dropped after asserting it is the `0`/`''`/`''` sentinel and the
  three arrays have equal length. A strict tokenizer for that object-literal grammar (single-quoted
  strings; JavaScript escapes decoded; tabs and trailing spaces kept); anything else fails.
- **Year derivation:** column i is `F + i` days; its header must equal `(F + i).ToString("MMM dd",
  Invariant)`. No year is ever appended to a string, so Feb 29 and year ends cannot break it.
- **Invariants** per non-header cell (API §2.6 as corrected by §13a item 12):
  `Available = max(0, firm − Σ reductions)`, `displayed reduction = Σ`, `comment = Σ`, and `EventId`
  numeric and non-empty. Any failure fails the unit. **A clamped cell (Σ > firm, Available 0) is valid
  data**, stored as published; `arm.LedgerCapacity.IsClamped` marks it. It was seen mostly on points
  26/27 with firm 0, and on point 13 (firm 553,000) in 03/2024; on any point other than 26/27 it is
  stored with one warning per run, and the validator reports clamps as INFO only (valid data), because
  the rule still holds and a failure would block the month forever. Reductions are stored as published
  (positive); Mako's sign is applied in the view (§9.8).
- **Header points** (1, 25): blank in the table; must stay blank (a value is a warning). Not stored as
  capacity.
- **Strings:** an over-length description (`NVARCHAR(2000)`; 250+ seen) fails the unit and names it.

### 7.4 Apply semantics (one transaction each, `XACT_ABORT ON`, the P1 applock)

Error numbers are the `StagedScopeErrorNumbers` defaults (51600–51604), plus **51605 "older read"**:
an unclassified number, so the writer surfaces it as an ordinary failure.

**`arm.usp_Apply_DailyOps`** — parameters `@LoadToken, @EstimateDate, @SeenAt DATETIMEOFFSET(0),
@SeenBy CHAR(1)` (`L` live, `C` correction, `F` fill/settled), `@ContentHash BINARY(32),
@LastUpdatedText, @LastUpdatedAt, @ExpectedRows, @MaxDeleteFraction, @ShrinkExempt` (the last two
accepted for the P1 contract and ignored: **this apply never deletes**).
1. Assert, or THROW 51602: staged rows = `@ExpectedRows`; every staged `EstimateDate` = `@EstimateDate`;
   every seed `RowId` × 5 roles staged.
2. THROW 51605 if `@SeenAt` is earlier than page E's latest `LastSeenAt` (runs are serialised by the
   overlap guard; this is a cheap defence).
3. If E has no version, or its latest version's hash ≠ `@ContentHash`: insert version
   `VersionSeq = latest + 1` with its 140 `arm.DailyOpsValue` rows; stamp `ModifiedAtUtc`. An A → B → A
   sequence therefore stores three versions: "distinct" means different from the one before.
4. Otherwise: update the latest version's `LastSeenAt`, `SeenCount`, and `LastUpdated*` if they moved.
   **`ModifiedAtUtc` is not stamped**: nothing Mako carries changed.
5. Return `Inserted` (140 or 0), `Updated` (0/1), `Tombstoned` 0.

**`arm.usp_Apply_LedgerCell`** — parameters `@LoadToken, @From, @To, @ReadAt DATETIMEOFFSET(0),
@ReadKind CHAR(1)` (`W` window, `P` probe, `H` past hot, `S` settled/fill, `A` audit),
`@LastPublishedText, @LastPublishedAt, @ExpectedRows, @MaxDeleteFraction, @ShrinkExempt`.
1. Assert, or THROW 51602: exactly one capacity row per (day in [`@From`, `@To`], non-header point);
   every staged day inside the range; `(FlowDate, PointNo, EventId)` unique.
2. THROW 51605 if `@ReadAt` ≤ the latest `ValidFrom` inside the range.
3. **Event guard (51603, stage kept):** a read with zero staged events while the range has open events,
   and the range is ≥ 30 days. A sudden empty ledger is far likelier a glitch than the end of all
   maintenance (zone events like 8903 run for months, API §2.4); the support runbook explains release.
4. **Capacity, per (FlowDate, PointNo) in range:** current open version differs (NULL-safe `EXCEPT`
   over firm, available, reduction) → close it (`ValidTo = @ReadAt`) and insert a new open version;
   none open → insert; equal → nothing.
5. **Events, per key in range:** staged and not open → insert open; open and not staged → close; open
   and staged with a different reduction or description → close and insert.
6. Insert one `arm.LedgerRead` row. **Stamp its `ModifiedAtUtc` only if step 4 or 5 changed something,
   or it is the first `W` read of its Pacific report day.** That stamp is what the merge walks (§9.7).
7. Return `Inserted`, `Updated` (closures), `Tombstoned` 0.

Rows outside `[@From, @To]` are never touched.

---

## 8. Schema (`arm` in database `SoCalGas`; for DATABASE_DEVELOPER)

**Every data table (P5):** `ModifiedAtUtc DATETIME2(3) NOT NULL` stamped only on a change, with
`IX_<T>_ModifiedAtUtc`; `CreatedAtUtc DATETIME2(3) NOT NULL`; key columns `NOT NULL`; a clustered PK on
the natural key; no `Id`. Deviation: no `IsDeleted` on the version tables (§0 P5). Vendor and
observation instants are Central `DATETIMEOFFSET(0)`; audit stamps are UTC `DATETIME2(3)`.

### 8.1 Reference (seeded by `001` with re-runnable MERGEs, from the verified catalog, §13a item 6)

The `Mako*` name columns are `VARCHAR(150)` in the shared collation, the lookups' own type, so the
merge's name join needs no conversion and the `°` (byte `0xB0`, code page 1252) matches as stored.

| Table | Columns |
|---|---|
| `arm.DailyOpsRow` (28) | PK `RowId VARCHAR(40)`. `RowLabel NVARCHAR(100)`, `Section VARCHAR(20)`, `GroupAttr VARCHAR(40)` (as published, including the five leading spaces), `Unit VARCHAR(8)` (`Dth/d`, `Dth`, `MCF`, `degF`, API §1.5), `IsSubtotal BIT`, `MakoGroup VARCHAR(150)` (legacy names with the four overrides), `MakoOperation VARCHAR(150)` (the stored `_Operation` names, ids 1–28), `SortOrder TINYINT` |
| `arm.MaintenancePoint` (27) | PK `PointNo TINYINT`. `PointType CHAR(3)`, `Label NVARCHAR(60)`, `IsHeader BIT`, `MakoGroup VARCHAR(150)` (the five legacy zone groups, ids 12–16), `MakoOperation VARCHAR(150)` (ids 71–95), `SortOrder` |
| `arm.ColumnRole` (5) | PK `ColumnRole CHAR(4)`. `DayOffset SMALLINT` (−1..3), `MakoCategory VARCHAR(150)` (`Actual (Dth)`, `Estimate (Dth)`, `Forecast (Dth)`) |

### 8.2 Daily Operations

| Table | Columns | Notes |
|---|---|---|
| `arm.DailyOpsVersion` | PK `(EstimateDate DATE, VersionSeq SMALLINT)`. `ContentHash BINARY(32)`, `FirstSeenAt`, `LastSeenAt DATETIMEOFFSET(0)`, `SeenCount INT`, `FirstSeenBy CHAR(1)`, `LastUpdatedText VARCHAR(40) NULL`, `LastUpdatedAt DATETIMEOFFSET(0) NULL` | One row per distinct version (S2). Index `(FirstSeenAt)` |
| `arm.DailyOpsValue` | PK `(EstimateDate, VersionSeq, RowId, ColumnRole)`. `ColumnDate DATE`, `Value DECIMAL(19,3) NULL`, `DisplayText NVARCHAR(32) NULL` | 140 rows per version. Measured values are integers (scale 0 + 3 headroom). PAGE compression |

TVP `arm.DailyOpsValue_Type` = `(EstimateDate, RowId, ColumnRole, ColumnDate, Value, DisplayText)`.

### 8.3 Maintenance

| Table | Columns | Notes |
|---|---|---|
| `arm.LedgerCapacity` | PK `(FlowDate DATE, PointNo TINYINT, ValidFrom DATETIMEOFFSET(0))`. `ValidTo DATETIMEOFFSET(0) NULL` (NULL = current), `FirmCapacity`, `AvailableFirmCapacity`, `CapacityReduction` as `DECIMAL(19,3) NULL`, `EventCount TINYINT`, `IsClamped AS CONVERT(BIT, CASE WHEN CapacityReduction > FirmCapacity THEN 1 ELSE 0 END) PERSISTED` | Filtered index on current rows. Firm capacity exists only in the script (S3). `IsClamped` marks the published Available-0 clamp (§7.3) |
| `arm.LedgerEvent` | PK `(FlowDate, PointNo, EventId VARCHAR(10), ValidFrom)`. `ValidTo NULL`, `Reduction DECIMAL(19,3)`, `Description NVARCHAR(2000) NULL` | Per-event detail (S3) |
| `arm.LedgerRead` | PK `ReadAt DATETIMEOFFSET(0)`. `ReadKind CHAR(1)`, `ReportDay DATE` (Pacific date of `ReadAt`), `FromDate`, `ToDate`, `LastPublishedText VARCHAR(40) NULL`, `LastPublishedAt DATETIMEOFFSET(0) NULL`, `CellsChanged INT`, `EventsChanged INT`, `RunId UNIQUEIDENTIFIER` | The vintage anchor for Mako (§9.8). Index `(ReportDay, ReadAt)` |

TVP `arm.LedgerCell_Type` = `(Kind CHAR(1)` (`C` capacity, `E` event)`, FlowDate, PointNo, EventId
VARCHAR(10)` (`''` for `C`)`, FirmCapacity, AvailableFirmCapacity, CapacityReduction, EventReduction,
Description)`.

### 8.4 Mako-shaped views (R4): the only place arm→Mako rules live

Each emits Mako **names** (never Mako ids), the vintage columns of §9.2 and a `ScopeStamp` for the merge.

| View | Mako source | Rows |
|---|---|---|
| `arm.vw_Mako_DailyOpsLatest` | 1 | Per page E, its latest version's non-NULL cells with a seed mapping. `ReportDate = E`, `ReportHour` NULL, `VintageAt = FirstSeenAt`, `ScopeStamp` = that version's `ModifiedAtUtc` |
| `arm.vw_Mako_DailyOpsVersions` | 4 | Every version's non-NULL mapped cells. `ReportDate = E`, `ReportHour = DATEPART(hour, FirstSeenAt)` (Central), `VintageAt = FirstSeenAt` |
| `arm.vw_Mako_MaintenanceVintage` | 5 | Per report day R that has a `W` read: T_R = the latest stamped read of R. For FlowDate in [R, R + 89] and non-header points, the capacity version valid at T_R: `Available Firm Operating Capacity (Dth)` = available; `Capacity Reduction (Dth)` = −reduction where reduction > 0 (the legacy's emission and sign, API §3.1). `ReportDate = R`, `VintageAt = T_R` |

Category for Daily Operations comes from `arm.ColumnRole.MakoCategory`; `CategoryDate = ColumnDate`;
`OperationValue = CAST(Value AS FLOAT)`.

### 8.5 Supporting objects

| Object | Content |
|---|---|
| `arm.<T>_Stage` (×2) | `LoadToken` + TVP columns + `StagedAt`; PK `(LoadToken, natural key)` |
| `arm.usp_Stage_<T>`, `arm.usp_Apply_<T>`, `arm.usp_Discard_<T>Stage` | The P1 contract (§7.4); stage sweeps tokens older than `StaleStageHours` |
| `arm.usp_ValidateLoad` (bounded, 120 s) | (1) every page in [T−9, T−1] has ≥ 1 version, and each one's latest `LastUpdatedAt` is ≥ 20:00 PT on E or later (else "final possibly missed", a finding); (2) after 10:00 CT page T has ≥ 1 version; (3) a `W` read exists today after 07:00 CT and the current capacity covers [T, T+89] × 25 points; (4) stale stage tokens; (5) unknown `RowId`s or label drift in the last 7 days (warning); (6) clamped cells by point in the last 7 days (INFO only: valid data on any point, §13a item 12) |
| `arm.usp_ValidateIntegrity` | On demand: version counts per day, gaps in pages since the floor, overlapping validity intervals |
| `arm.usp_CompareArmToMako @Date, @TablePair` (`004`) | P9. Reads the three `vw_Mako_*` views and `Mako.vendor.Operations_Forecast` (sources 1, 4, 5) read-only; output shape of `usp_CompareArmToDbo`; plus the G1 version-capture mode (§10 step 5) |
| `arm.VendorFloor` + `arm.usp_SetVendorFloor` | One row: the Daily Operations floor date and when it was probed (§5.3) |
| `arm.usp_RestampForMako @From, @To` | Owner-run after a rollback (§9.11): re-stamps the versions and reads of those days so the merge re-sends them |

---

## 9. Feeding Mako (decisions A, B, C)

**§9.1–§9.6 are the shared contract for `vendor.Operations_Forecast`. PGE follows them unchanged.**

### 9.1 The shared target and who owns which rows

`vendor.Operations_Forecast` (Mako) is one EAV table for both utilities. Columns in order (§13a item 1):
`Id INT IDENTITY` (clustered PK `PK_SoCalGas_DailyOperations`), `API_Log_Id INT`, `SourceId`, `GroupId`,
`SubgroupId`, `CategoryId` (`SMALLINT`), `CategoryDate DATE` (7th, before `OperationId`),
`OperationId SMALLINT`, `OperationValue REAL`; all NULL-able except `Id`. No other index, FK, trigger or
object-level grant; 3,766,194 rows, 132 MB, uncompressed. Its only writer is the generic legacy proc.
Every insert names its columns, so the column order matters only to `SELECT *` readers.

| SourceId | Source name | Owner | Class (§9.6) |
|---|---|---|---|
| 1 | SoCalGas Daily Operations | `DLP.merge_socalgas` | **Adopted**: re-fetchable, one vintage per page |
| 4 | SoCalGas Daily Operations (Hourly) | `DLP.merge_socalgas` | **Live-only**: one vintage per distinct version, append |
| 5 | SoCalGas Maintenance Impact | `DLP.merge_socalgas` | **Live-only**: one vintage per report day |
| 6 | PG&E Storage Activity Forecast | `DLP.merge_pge` | Live-only: one vintage per issue day |
| 7 | PG&E Storage Activity Actual | `DLP.merge_pge` | Adopted: one vintage per gas day |
| 8 | PG&E Supply & Demand Forecast | `DLP.merge_pge` | Live-only: one vintage per issue day |
| 9 | PG&E Supply & Demand Actual | `DLP.merge_pge` | Adopted: one vintage per gas day |
| 2, 3 | Dead PG&E HTML sources | nobody | Never written; only their `ReportDate` is backfilled |

### 9.2 How a vintage is represented

The legacy vintage is `API_Log_Id`, and every view takes `ReportDate`/`ReportHour` from
`vendor.API_Info_Log.API_Param`, which DLP cannot write. SH1 adds the vintage to the table itself:

| New column | Type | DLP rows | Legacy rows (SH2 backfill from `API_Info_Log`) |
|---|---|---|---|
| `ReportDate` | `DATE NULL` | Per source: 1/4 page date; 5 the read's Pacific report day; 6/8 issue day; 7/9 gas day | `API_Param` parsed with an explicit style per source: 101 for `MM/dd/yyyy` (source 1) and `MM/dd/yyyy HH` (source 4), 23 for `yyyy-MM-dd` (sources 2, 3, 5–9). **Resolved (§13a item 4):** equal to the views' `TRY_CAST` on all 12,914 log rows |
| `ReportHour` | `TINYINT NULL` | Source 4: Central hour of `VintageAt`. Others NULL | Source 4: the `HH` of `API_Param` (equal to the views' parse on all rows) |
| `VintageAt` | `DATETIMEOFFSET(0) NULL` | **The version stamp**: the Central instant the vintage's content was first seen (§8.4; PGE §8.4) | The log row's fetch time: `RecordDate` is server-local Central (§13a item 2), converted with `AT TIME ZONE 'Central Standard Time'` |
| `dlp_last_update` | `DATETIME2(3) NULL` | The scope stamp (UTC) | NULL |
| `update_timestamp` | `DATETIME NULL`, default constraint `GETDATE()` | merge time | NULL (no backfill; it has no meaning for a row never merged) |
| `IsDLP` | `BIT NULL` | 1 | 0 (set by SH2 and by the patched proc) |

**Every new column is added NULL-able, and stays NULL-able (SC9, §16a).** `ARMH-OPSDB01` is Standard
Edition (§13a item 7), where `ADD … NOT NULL DEFAULT` is not metadata-only: it would rewrite all 3.77M
rows (132 MB) inside SH1's schema-lock window. Adding a NULL-able column, even with a default constraint
(no `WITH VALUES`), changes metadata only. The cost moves to SH2's batched backfill, which writes
`ReportDate`/`ReportHour`/`VintageAt`/`IsDLP` into every legacy row: one full pass in resumable
100,000-row batches that do not block the legacy for long, followed by an offline rebuild of
`PK_SoCalGas_DailyOperations` in the quiet window (Standard has no online rebuild) to remove the page
splits the wider rows cause. Tightening to `NOT NULL` afterwards is **not needed**: nothing reads the
columns as keys except the filtered `IsDLP = 1` index (where DLP always fills them), the views tolerate
NULL as the old `TRY_CAST` did, and on Standard the tightening would be one more full scan under a
schema lock. `update_timestamp` therefore deviates from the house `NOT NULL`. Durations and log use of
SH1's type change, SH2 and the rebuild are §13 item 7 (pending, DBA on a DEV restore).

- **A vintage is `(SourceId, ReportDate, VintageAt)`.** For legacy rows that is one log row; for DLP rows
  one arm version or one report day.
- `API_Log_Id` stays nullable. DLP inserts write NULL; adopted legacy rows keep theirs as provenance.
- `vendor.Operations_Forecast_Source` gains `ParamStyle SMALLINT NULL` and `ParamHasHour BIT NULL`
  (SH1, metadata-only): 101 for source 1; 101 with hour for source 4; 23 for sources 2, 3 and 5–9
  (§13a item 4). The generic view rebuilds `API_Param` from them byte-for-byte; no verbatim
  `ReportParam` column is needed.

### 9.3 Isolation: a merge can never touch the other module's rows

1. **Owned set by name.** Each proc resolves its own source **names** to ids at start (SoCalGas: the
   three names above; PGE: its four) and THROWs unless exactly that many distinct ids resolve. No id is
   hard-coded.
2. **Every target is a CTE filtered to `SourceId IN (owned)` and to the batch's scopes**, so a
   `NOT MATCHED BY SOURCE` delete cannot reach another source or another day (TCEnergy's rule).
3. **Every source row is asserted owned:** a resolved `SourceId` outside the owned set THROWs 51711
   before any write.
4. **One writer at a time on the table.** Each batch transaction takes
   `sp_getapplock 'Mako.vendor.Operations_Forecast'`, Exclusive, Transaction-owned, 60 s timeout
   (THROW 51712 on timeout). Batches are seconds, so the two procs interleave instead of contending for
   row and page locks or lock escalation. Each proc also holds its own Session applock
   (`DLP.merge_socalgas` / `DLP.merge_pge`, timeout 0: a second caller skips).
5. **Separate watermarks.** Each part reads `MAX(dlp_last_update)` over **its own SourceIds** only,
   through `IX_Operations_Forecast_SourceConduit (SourceId, dlp_last_update)`.
6. **Tested.** A rollback-only DEV test seeds rows for every non-owned SourceId, runs a full catch-up of
   one proc, and asserts `CHECKSUM_AGG` over the non-owned rows is unchanged. Each module ships it.

The legacy generic proc only ever INSERTs (or, patched, replaces its own source and day, §9.10), so a
module whose legacy rows are still active cannot collide with the other module's merge either.

### 9.4 Lookups: race-free by construction

- **The merge procs never write a lookup.** They resolve `Source`, `Group`, `Category` and `Operation`
  names (emitted by the `arm.vw_Mako_*` views) to ids by joining the lookup tables, and THROW 51710
  listing any unresolved name before any write. Name joins are case-insensitive under Mako's collation,
  which is how `Composite Temperature` already matches `COMPOSITE TEMPERATURE` (PGE API §2.1).
- **Every name DLP needs already exists** (sources 1–9 have been loading for years). The module hotfix
  (SC-H1 / PG-H1) asserts that every seed name resolves and lists any that does not; a new vendor row
  gets its lookup row from an owner-run seed hotfix, never from a merge.
- **The unique name indexes already exist** (§13a item 3): `UK_Operations_Forecast_Source_Name`,
  `UK_Operations_Forecast_Group_Name`, `UK_Operations_Forecast_Category_Name`,
  `UK_Operations_Forecast_Operation_Name` and `UK_Operations_Forecast_Subgroup_GroupId_Name`, with no
  duplicate under any folding. A racing duplicate insert already fails loudly. **SH1 creates nothing
  here; it only asserts that all five exist** (THROW if one is missing).
- **The patched legacy proc's lookup MERGEs gain `WITH (HOLDLOCK)`** (SH1), for the rollback case.

### 9.5 `real` → `FLOAT` (decision C) and its consumer impact

- **Change:** `ALTER TABLE vendor.Operations_Forecast ALTER COLUMN OperationValue FLOAT NULL`, in place.
  It rewrites all 3,766,194 rows (132 MB; a size-of-data change under a schema-modification lock on any
  edition, and Standard has no online alternative), run in the legacy runner's quiet window 00:15–04:15
  CT. Duration and log space are measured on DEV first (§13 item 7, pending). The raw table's
  `OperationValue` follows (109,908 rows; shared and only used by the legacy).
- **Why `FLOAT`, not `DECIMAL`:** every legacy integer value below 2^24 converts exactly; PG&E
  temperatures (one decimal) display exactly as a double; and the pivot views already output `FLOAT`
  (`AVG` over `real`), so only the non-pivot views' `OperationValue` changes type, from `real` to
  `float`. `DECIMAL` would change every view's type family. (The Gaslytics §8.3 house view: the problem
  is `REAL`, not `FLOAT`.)
- **Consumer impact:** `vendor.v_Operations_Forecast`, the four PG&E non-pivot views and
  `v_Operations_Forecast_SoCalGas_MaintenanceImpact` return `float` instead of `real`. Power BI and Excel
  read both as a double. A typed .NET reader calling `GetFloat` would throw (`GetDouble` is needed);
  none is SQL-visible (API §3.5), and §9.12 lists it as a risk.
- **Going forward** `FLOAT` holds every integer up to 2^53 exactly, so no new DLP value is rounded.
- **History:** the type change alone does not repair values already rounded. Two SoCalGas operations
  exceed 2^24 = 16,777,216 (§13a item 5):

  | Operation | Source 1 rows | Source 4 rows | Fate |
  |---|---:|---:|---|
  | `Ending Storage Balance (MCF)` (op 9, ≈ 95–109M) | 11,330 | 20,120 | Source 1 rows from the vendor floor are rewritten exactly by adoption (§9.6); rows below the floor (2020-09-30 → ~2023-10-31) and all source 4 rows stay rounded |
  | `Cumulative Customer Imbalance` (op 5, −18.2M … −82.0M; `CategoryDate` 2025-07-07 … 2026-08-09) | 24 | 104 | The 24 source 1 rows are above the floor and are rewritten exactly by adoption; the 104 source 4 rows stay rounded |

  - Source 4 vintages are live-only snapshots, so their rounded values **cannot be recovered**; SC8
    (leave and document) covers both operations.
  - PG&E temperatures are the only non-integer values in the table; PGE's PG-H1 rounds them back to one
    decimal (archived first). PG&E actuals 7/9 are rewritten by adoption.

### 9.6 Adoption, the legacy-overlap floor, and what DLP never touches

**Adopted sources (1, 7, 9): the vendor still serves the data, so Mako takes the corrected value.**
- The merge mirrors one `(SourceId, ReportDate)` scope at a time: insert new keys, update changed rows,
  delete rows the `arm` view no longer emits for that scope (for example PG&E's mislabelled pre-template
  storage row, PGE §9).
- Legacy rows in an adopted scope are updated in place (`IsDLP` 0 → 1). Exact duplicate legacy rows in a
  scope are deleted first, keeping the lowest `Id`.
- **Archive before adopt:** at the switch, the module's hotfix (SC-H3 / PG-H3) copies all legacy rows of
  its adopted sources into `vendor.Operations_Forecast_Archive` (SH1 creates it: the table's columns +
  `ArchivedAtUtc`, `ArchivedReason`; the TC8/E4 precedent).
- A scope `arm` does not hold is never touched. For SoCalGas that keeps the 2020-09-30..2023-10-31 pages
  (S4) and any page that rolled below the floor before the fill read it.

**Live-only sources (4, 5, 6, 8): the past cannot be re-fetched, so legacy vintages are never touched.**
- **Floor:** the merge writes a DLP vintage only if it is newer than the newest legacy vintage of that
  source: `VintageAt > MAX(VintageAt WHERE IsDLP = 0)` for source 4; `ReportDate > MAX(ReportDate WHERE
  IsDLP = 0)` for 5, 6 and 8. Index `IX_Operations_Forecast_Scope (SourceId, IsDLP, ReportDate,
  VintageAt)` makes each floor one seek.
- So DLP versions captured during the shadow stay in `arm` only, and Mako never shows the legacy slot and
  the DLP version of the same moment side by side. After a rollback and re-enable, the floor moves past
  the legacy's rollback-period vintages by itself.
- Source 4 vintages are **insert-only** (a version is immutable). Sources 5, 6 and 8 hold one vintage per
  `ReportDate`, mirrored while that day is open and frozen once it ends.

**Uniqueness guard.** `UX_Operations_Forecast_DLP (SourceId, ReportDate, VintageAt, GroupId, CategoryId,
OperationId, CategoryDate) WHERE IsDLP = 1` (SH3). DLP rows never carry a subgroup. Filtered indexes
require `QUOTED_IDENTIFIER`/`ANSI_NULLS ON` for every writer. **Resolved (§13a item 1):** the generic
proc is the only writer of the table and lookups, and all 21 related modules already run with both ON;
SH1 re-creates the generic proc with them explicitly anyway. The same item found no legacy duplicates and
exactly one vintage per `ReportDate` in every source except 4 (PGE §13a item 8), so the de-dup steps
are defensive.

### 9.7 `Mako.DLP.merge_socalgas` (P6)

**Registration.** `core.AdditionalProcesses`, `ProcessText` = `Mako.DLP.merge_socalgas` (bare name),
`ProcessOrder 1`, registered with `Enabled = 0`.

**Parameters:** `@MaxScopes INT = 200`, `@MaxSeconds INT = 300`, `@LookbackMinutes INT = 60`.

**Start.** Session applock (§9.3 item 4); resolve `@S1, @S4, @S5` by name; compute `@Floor4`, `@Floor5`.

**Part A, Daily Operations (sources 1 and 4).**
1. `@lo = MAX(dlp_last_update)` over sources 1 and 4 − `@LookbackMinutes` (NULL → `'1900-01-01'`);
   `@upTo = MAX(SoCalGas.arm.DailyOpsVersion.ModifiedAtUtc)`, fixed at the start.
2. Touched pages: `EstimateDate`s with a version stamped in (`@lo`, `@upTo`], walked by the composite
   cursor `(page stamp, EstimateDate)` (R2), `@MaxScopes` per batch, while elapsed < `@MaxSeconds`.
3. **One transaction per batch**, holding the shared table applock:
   - resolve ids for the batch's rows from both views (THROW 51710 / 51711);
   - **source 1**: delete duplicate rows in the batch's scopes; `MERGE` the target CTE
     (`SourceId = @S1 AND ReportDate IN batch`) `USING vw_Mako_DailyOpsLatest` on
     `(ReportDate, GroupId, CategoryId, OperationId, CategoryDate)`:
     `MATCHED AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ScopeStamp)` →
     `UPDATE OperationValue, VintageAt, ReportHour = NULL`, DLP columns, `IsDLP = 1`;
     `NOT MATCHED BY TARGET` → `INSERT`; `NOT MATCHED BY SOURCE` → `DELETE`;
   - **source 4**: `INSERT` the rows of every version of the batch's pages with `VintageAt > @Floor4`
     that has no DLP vintage yet (`NOT EXISTS` on `(SourceId, ReportDate, VintageAt)`). Never update or
     delete;
   - `OUTPUT $action` → `conduit.usp_Log_Loader_Results 'SoCalGas', 'vendor.Operations_Forecast',
     @MergeResults`; `COMMIT`.

**Part B, Maintenance (source 5).** Same loop over report days R from `arm.LedgerRead` rows stamped in
(`@lo`, `@upTo`], **only R > `@Floor5`**, mirroring `(SourceId = @S5, ReportDate = R)` from
`vw_Mako_MaintenanceVintage` with the same three clauses. About 2,500 rows per vintage (API §2.10).

**End.** PRINT `caught up` when both parts reached `@upTo`. No touched scope → no batch and no log row.

**Notes.**
- The stamp rule is P6's "update only when changed": `arm` stamps only on a content change, so a newer
  scope stamp means the scope changed. A legacy row (`dlp_last_update` NULL) is stamped once when
  adopted.
- Steady state per run: at most one new version (126 inserted rows into source 4 and 126 updated in
  source 1) and at most one maintenance vintage; seconds. The catch-up at the switch is ≈ 1,140 pages ×
  126 rows into source 1; it is run by hand with `@MaxSeconds = 1800`.
- **Budget:** `AdditionalProcessesTimeoutSeconds` (1800) covers the chain; `@MaxSeconds 300` stops new
  batches well inside it.
- A failure raises `ADDPROC_FAILED` and the run's failure email; it never changes the loader's success.

### 9.8 Mapping, `arm` → Mako

| Mako column | Source 1 | Source 4 | Source 5 |
|---|---|---|---|
| `SourceId` | by name | by name | by name |
| `GroupId` | `DailyOpsRow.MakoGroup` | same | `MaintenancePoint.MakoGroup` |
| `CategoryId` | `ColumnRole.MakoCategory` | same | `Available Firm Operating Capacity (Dth)` / `Capacity Reduction (Dth)` |
| `OperationId` | `DailyOpsRow.MakoOperation` | same | `MaintenancePoint.MakoOperation` |
| `SubgroupId` | NULL | NULL | NULL |
| `CategoryDate` | `ColumnDate` | `ColumnDate` | `FlowDate` |
| `OperationValue` | `CAST(Value AS FLOAT)` | same | available; reduction negated |
| `ReportDate` / `ReportHour` / `VintageAt` | page / NULL / latest version's `FirstSeenAt` | page / Central hour / version's `FirstSeenAt` | report day / NULL / T_R |
| `API_Log_Id` / `IsDLP` | kept on adopted rows, else NULL / 1 | NULL / 1 | NULL / 1 |
| `dlp_last_update` / `update_timestamp` | scope stamp / merge time | same | same |

NULL cells produce no row, as in the legacy. Firm capacity and per-event detail stay in `arm` (SC4).

### 9.9 View changes (SH3, all 12 views, both modules)

All views: **remove the `vendor.API_Info_Log` join**; `ReportDate`/`ReportHour` come from the columns.
`CREATE OR ALTER` keeps permissions (there are no object-level grants anyway; readers come through the
`vendor` schema grant, §13a item 1). The exact baseline definitions of all 12 views and 9 procs are
captured in `scratchpad\opsforecast-baseline-exact\` (hash-verified against the server, §13a); revert
scripts are generated from those files, never retyped.

| View | Change beyond the join |
|---|---|
| `vendor.v_Operations_Forecast` | `API_Param` rebuilt from `ReportDate`, `ReportHour` and the source's `ParamStyle`/`ParamHasHour`; `VintageAt` **appended** as the last column |
| `vendor.v_Operations_Forecast_SoCalGas_DailyOperations` | None. `EstimateDate = ReportDate`. Source 1 holds one vintage per page, so its `AVG` sees one value |
| `vendor.v_Operations_Forecast_SoCalGas_DailyOperations_Hourly` | `EstimateDate = ReportDate` (the page date for DLP rows); `ReportHour` from the column; **`VintageAt` appended and included in the pivot's grouping**, so two versions first seen in the same Central hour are two rows and are never averaged. Legacy rows keep their grain (one log = one `VintageAt`) |
| `vendor.v_Operations_Forecast_SoCalGas_MaintenanceImpact` | `VintageAt` appended |
| `vendor.v_Operations_Forecast_PGE_Storage_Actual`, `…_Storage_Forecast`, `…_Supply_Demand_Actual`, `…_Supply_Demand_Forecast` | `VintageAt` appended |
| The four `…_OLD` views | Join removed only (they read the dead sources 2/3) |

**Resolved (§13a item 4):** every table row has its log row, so the old inner join hid nothing and the
new views need no filter. SH2 still asserts it (0 rows left without `VintageAt`).

### 9.10 One-time Mako hotfixes (each starts `USE [Mako];` + `GO`)

All are owner- or DBA-run, idempotent, refuse on an unexpected state, change objects **in place only**,
and end by checking that the grants captured beforehand still exist (THROW and roll back otherwise;
the TCEnergy rule). Today that means the `vendor` schema grants only; there is no object-level grant
(§13a item 1). Each sets an extended property marker on success. The server is **Standard Edition**
(§13a item 7): no online index operations, and no metadata-only `NOT NULL` column adds, so every
size-of-data step below runs in the legacy's quiet window, 00:15–04:15 CT.

**Shared, run once by whichever module cuts over first** (`sql/SoCalGas/hotfixes/`, owned by SoCalGas,
which is built first; PGE's runbook checks the marker and runs them if absent):

| Script | Content |
|---|---|
| **SH1** `<date>_MakoOperationsForecastShared1_Schema.sql` (00:15–04:15 CT) | (1) The §9.2 columns, **all NULL-able** (metadata-only on Standard Edition). (2) `OperationValue` → `FLOAT` (§9.5), on both the table and `vendor.Operations_Forecast_Raw`: the only size-of-data step in SH1. (3) `vendor.Operations_Forecast_Archive`. (4) `ParamStyle`/`ParamHasHour` on `_Source`: 101 for id 1, 101 + hour for id 4, 23 for ids 2, 3, 5–9 (§13a item 4). (5) **Asserts** the five existing `UK_Operations_Forecast_*` lookup indexes (§9.4, §13a item 3); creates nothing. (6) **P8: re-create `vendor.usp_Operations_Forecast_Process_Raw`** with `QUOTED_IDENTIFIER`/`ANSI_NULLS ON`: it fills `ReportDate`, `ReportHour`, `VintageAt` from the log row it processes and sets `IsDLP = 0`; one transaction per log row; lookup MERGEs `WITH (HOLDLOCK)`; and for every source **except 4** it **replaces** the rows of `(SourceId, ReportDate)` instead of appending, so a rollback keeps one vintage per day (a legacy param is read once, so this changes nothing today). Marker `DLP_OF_SH1` |
| **SH2** `<date>_MakoOperationsForecastShared2_Backfill.sql` (quiet window; may span nights) | Resumable batches of 100,000 rows, one transaction each, in `Id` order: `ReportDate`, `ReportHour`, `VintageAt`, `IsDLP = 0` for rows with `VintageAt IS NULL AND API_Log_Id IS NOT NULL`. This is a full pass over 3.77M rows, the cost moved out of SH1 by the NULL-able columns (§9.2). Re-asserts (a) explicit-style parse = the views' `TRY_CAST` under `us_english` and (b) no row without a log row, both 0 on 2026-12-16 (§13a item 4). Then `ALTER INDEX PK_SoCalGas_DailyOperations REBUILD` (offline on Standard; the rows grew). Marker `DLP_OF_SH2` only when nothing is pending. No `NOT NULL` tightening follows (SC9) |
| **SH3** `<date>_MakoOperationsForecastShared3_IndexesViews.sql` (quiet window) | Refuses without `DLP_OF_SH2`. Indexes `IX_Operations_Forecast_SourceConduit`, `IX_Operations_Forecast_Scope`, `UX_Operations_Forecast_DLP` (§9.3, §9.6), built offline (Standard): each blocks the legacy writer for its build. All 12 views (§9.9). Verifies each view's row count equals its baseline count taken in the same transaction before the change. Marker `DLP_OF_SH3` |

**SoCalGas only** (`sql/SoCalGas/hotfixes/`; SC-H2, the merge proc, is `sql/SoCalGas/005_MergeSoCalGasToMako.sql`):

| Script | Content |
|---|---|
| **SC-H1** `<date>_MakoSoCalGasLegacyPatch.sql` | (1) **P8 + defect 8:** re-create `vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact` so the year is chosen by comparing (month, day) with the run date and the date is built with `DATEFROMPARTS`, never by appending a year to `'Mon dd'` (Feb 29 safe). Generated from its exact baseline file. (2) Read-only assertion that every `MakoGroup`/`MakoOperation`/`MakoCategory` in the SoCalGas seeds resolves in the lookups (lists the missing; THROW). All resolve today (§13a item 6) |
| **SC-H2** `sql/SoCalGas/005_MergeSoCalGasToMako.sql` | `DLP.merge_socalgas` (§9.7). Created after SH3 (it names the new columns and indexes) |
| **SC-H3** `<date>_MakoSoCalGasArchiveAdopted.sql` | At the switch, after rows 3/6/7 are inactive: copies every source-1 row into the archive (`ArchivedReason = 'ADOPTED_BY_DLP'`). Marker-guarded |
| **Later** `<date>_MakoSoCalGasDropLegacy.sql` | ≥ 30 days after the switch: drops the two SoCalGas wrapper procs. The generic proc and the raw table are shared; PGE's shared drop removes them once both modules have switched |

**Core:** `sql/Core/hotfixes/<date>_AddSoCalGas.sql` (`USE [DataLoaderPlatform];`): the
`core.LoaderInfo` row; the dispatcher schedule (`ScheduleSourceId` 2, `TaskName` NULL, cron §5.1); the
`core.AdditionalProcesses` row with `Enabled = 0`.

### 9.11 Rollback

Because of P8, rollback is the reverse switch, and it does not affect PGE:
1. `core.AdditionalProcesses.Enabled = 0` for `DLP.merge_socalgas`.
2. `vendor.API_Info` 3, 6, 7 → `IsActive = 1`.

`sql/SoCalGas/hotfixes/2026-12-18_MakoSoCalGasSwitchBack.sql` does both, in that order, and prints the
re-enable steps below, including the `usp_RestampForMako` call.

What remains: DLP rows stay. The patched generic proc **replaces** a source-1 page or a source-5 report
day it writes, and appends source-4 slots; views keep working; nothing is reverted. The legacy C#
parser itself is single precision (`float.TryParse`, API §3.1), so rows it writes during a rollback are
rounded again, whatever the column type.

**Re-enabling:** set the step back to 1. Live-only sources resume after the new floor by themselves.
For source 1, run `SoCalGas.arm.usp_RestampForMako @From, @To` over the rollback period so the merge
re-sends finals for the pages the legacy rewrote (a write to `SoCalGas`; owner-run).

### 9.12 Consumer-visible changes (decision C)

**`…_SoCalGas_DailyOperations` (source 1)**
1. Each page shows its **final** values (the 20:15–20:22 PT version) from the vendor floor on, instead of
   the 16:05 PT read. Today's page updates in place during the day.
2. `Ending Storage Balance (MCF)` is exact (103,948,638, not a multiple of 8) for those pages, and so are
   the 24 `Cumulative Customer Imbalance` values beyond 2^24 (2025-07 … 2026-08).
3. Pages before the floor (2020-09-30 → ~2023-10-31) are unchanged, `real`-rounded storage included.
4. Because no column is final before the page freezes (§2), today's row and yesterday's Actual keep
   changing until ~20:22 PT, as on the vendor's page.

**`…_SoCalGas_DailyOperations_Hourly` (source 4)**
1. After the switch, one row set per **distinct version**, not per fixed slot: `ReportHour` is the
   Central hour the version was first seen (no longer always 10/14/18/22), and the final version appears
   at about 22:xx.
2. `EstimateDate` is the page's own date (defect 3 fixed for new rows).
3. A new last column, `VintageAt`. Legacy vintages are unchanged, including their 20,120 rounded storage
   balances and 104 rounded `Cumulative Customer Imbalance` values (SC8).

**`…_SoCalGas_MaintenanceImpact` (source 5)**
1. One vintage per Pacific report day, holding the ledger as of the day's last changing read (the legacy
   took 02:15 PT). Values and categories are unchanged in shape; `VintageAt` is appended.
2. Firm capacity and per-event detail are in `SoCalGas.arm` only (SC4).

**All:** `OperationValue` is `float` in the non-pivot views (§9.5); `IsDLP = 1` marks DLP rows; `Id`s of
new rows are new.

---

## 10. Cutover runbook

All writes to `ARMH-OPSDB01` are made by the owner, IT or the DBA (the CLAUDE.md standing rule). Claude
hands over commands and runs none. Every script is parse-checked (`scripts\Test-SqlParses.ps1`),
compile-checked on DEV under `SET NOEXEC ON` with a positive control, and **reviewed by a person**
(AI-generated).

1. **Prepare (read-only).** §13 items 1–6 are resolved (§13a); item 7's DBA timings are still needed.
   The exact definitions of the 12 views and 9 procs are in `scratchpad\opsforecast-baseline-exact\`;
   re-check their hashes against `sys.sql_modules` on the day of step 6 and re-capture the `vendor`
   schema grants. Generate SH1–SH3 (if PGE has not run them), SC-H1–SC-H3 and the seeds from the live
   catalog.
2. **Deploy `SoCalGas`** (IT/DBA): `001` (starts `USE [master];`, creates the DB with Mako's collation,
   then `USE [SoCalGas];`) → `002` → `003` → `004`. Add it to the backup plan.
3. **Secrets:** none.
4. **Release and register** (owner): commit and push `Loaders:SoCalGas`, `Watchdog:Loaders`,
   `RunDeadlineMinutes` and, after step 2, `EnabledLoaders` (§11). `scripts\Release.ps1`, then
   `scripts\Generate-Launchers.ps1` for `SoCalGas.cmd`, then the Core hotfix (step `Enabled = 0`).
5. **Shadow ≥ 7 days.** The fill finishes in about a day. Daily gates with `arm.usp_CompareArmToMako`
   (read-only):
   - **G1 version capture (S2):** every legacy source-4 vintage fetched during the shadow equals, on all
     its cells, some `arm` version of the same page (matched by page date; the legacy Central-label case
     is classified). **Zero unexplained misses.** A miss means the 15-minute poll lost a version the
     legacy saw.
   - **G2 final captured:** every shadow page's latest version has `LastUpdated` ≥ 20:00 PT on E (or an
     E+1 republish).
   - **G3 source 1 mapping and capture:** for every shadow page, (a) `vw_Mako_DailyOpsLatest` and the
     legacy source-1 vintage have identical key sets (0 `MISSING_IN_*`), which proves the name mapping;
     and (b) the legacy source-1 vintage (its 16:05 PT read) equals, on **all** its cells, **some** `arm`
     version of the same page, matched by content as in G1, not the latest one. **No column is assumed
     final at first read:** the Actual (`daf`) changes during the day too (`Cumulative Customer
     Imbalance` between the legacy's 18:00 and 22:00 CT reads on 714 of 1,005 pages, §13a item 10).
     `VALUE_DIFF`s between the legacy vintage and the latest version, in any column including `daf`, are
     expected and classified `PRE_FINAL`. Unmatched legacy vintages are allowed only on the first shadow
     day (no earlier DLP read); any other is a capture miss and blocks the switch, like G1.
   - **G4 maintenance:** each shadow day's legacy vintage and the `arm` state at that day's first DLP read
     have identical key sets; `VALUE_DIFF` only where `Last Published` moved between the two reads.
   - **Health:** no unit fails 3 runs running; validator clean; no 403/429.
6. **Shared Mako schema** (only if marker `DLP_OF_SH3` is absent): SH1 in 00:15–04:15 CT, SH2, SH3.
   Confirm the next legacy ticks of all seven rows (3, 6–11) succeed with `IsDLP = 0` and filled
   `ReportDate`, and that nothing new lands in `vendor.API_Info_Error_Log`.
7. **SoCalGas Mako objects:** SC-H1, SC-H2.
8. **Switch** (an evening after 22:40 CT, so the day's final is in `arm` and the legacy's 22:05 slot is
   its last vintage). The scripts are in `sql/SoCalGas/hotfixes/`:
   - `2026-12-18_MakoSoCalGasSwitchLegacyOff.sql`: `vendor.API_Info` 3, 6, 7 → `IsActive = 0`. It
     refuses unless SH1–SH3, SC-H1 and SC-H2 have completed;
   - SC-H3 (archive source 1);
   - `2026-12-18_MakoSoCalGasSwitchDlpOn.sql`: step `Enabled = 1`, then the catch-up (1,800 s budget)
     until it reports `caught up`. It refuses without SC-H3's marker. Take the step 9 PG&E checksum
     before you run it.
9. **Verify.** Comparison shows only classified residue; the daily view shows finals from the floor;
   the hourly view shows the switch day's final as a new vintage; tomorrow's maintenance vintage lands;
   no `ADDPROC_FAILED`; **PG&E rows (sources 2, 3, 6–9) are byte-identical** to a checksum taken before
   the catch-up; a consumer spot-checks.
10. **S1 usage check, 30 days later:** Query Store / `sys.dm_db_index_usage_stats` on the table and the
    four views; report readers to the owner.
11. **Rollback:** §9.11.
12. **Later** (≥ 30 days): SoCalGas DropLegacy; drop `arm.usp_CompareArmToMako`. `API_Info` rows stay
    inactive for audit.

**Support runbook** (goes into `docs/runbooks/socalgas.md`):

| Symptom | Action |
|---|---|
| Live unit fails on layout | Compare a saved body with API §1.4/§1.5. Versions are being lost while it fails; fix fast |
| Validator "final possibly missed" | Check the 22:xx runs in `Log\SoCalGas.log`. The next correction pass stores the final anyway |
| Event guard 51603 (stage kept) | Look at the page. If the vendor really cleared all events, run once on demand with `AllowEmptyLedger: true` (a one-release setting), then remove it |
| msg:24526 in the hot window | The vendor floor moved past 10 days: raise with the owner; nothing to retry |
| Unknown `RowId` warning | Add the row to the seed and, if Mako should get it, its lookup names (owner seed hotfix) |
| 403/429 run stop | WAF or throttling: lower the cadence (SC3) before retrying |

---

## 11. Settings, watchdog, dispatcher

`Loaders:SoCalGas`. Class-default lists are **empty** (the binder appends; the ICE lesson). Validation
fails on an empty or unknown `EnabledEndpoints` or `MaintenanceProbeHoursCentral`.

| Setting | Value | Note |
|---|---|---|
| `ConnectionString` | `Server=ARMH-OPSDB01;Database=SoCalGas;Integrated Security=SSPI;TrustServerCertificate=True;` | No secrets anywhere |
| `BaseUrl` | `https://www.socalgas-envoy.com/` | |
| `EnabledEndpoints` | `daily-operations`, `maintenance` | |
| `DaysBack` / `SettledAfterDays` | **10 / 10 (explicit)** | Floors: Daily Operations 2/2, maintenance 10/10 |
| `CorrectionHourCentral` | 13 | After the observed 09:07 PT republish |
| `OpsFillMaxUnitsPerRun` / `MaintFillMaxUnitsPerRun` / `FillSettledZone` | 20 / 2 / true | P4 |
| `MaintenanceWindowDays` | 90 | The vendor default |
| `MaintenanceProbeHoursCentral` | 6..23 | |
| `MaintenanceHistoryStart` | 2015-01-01 | SC5 |
| `MaintAuditDays` / `AuditDay` | 90 / Sunday | |
| `AllowEmptyLedger` | false | Support runbook |
| `UserAgent` | `ARM-DataLoaderPlatform` | |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | 90 / 3 / 5000 | Per attempt; the legacy saw two 100 s maintenance timeouts |
| `MinRequestIntervalMs` / `MaxConcurrentWorkUnits` | 2000 / 1 | §6 |
| `MaxResponseBytes` | daily-operations 1 MB, maintenance 8 MB | ≈ 18× and 3.4× the largest observed |
| `WorkUnitTimeoutSeconds` | 600 | A test asserts it exceeds (RetryCount+1) × HttpTimeoutSeconds + backoff + `ApplyCommandTimeoutSeconds` = 4 × 90 + 35 + 120 = 515 s |
| `ApplyCommandTimeoutSeconds` / `StaleStageHours` | 120 / 24 | |

**Platform settings.**
- `EnabledLoaders` gets `SoCalGas` only after step 2.
- `Watchdog:Loaders:SoCalGas` = `{ "MaxGapHours": 8 }`: the overnight gap 23:52 → 06:07 is 6¼ h.
- `RunDeadlineMinutes:SoCalGas` = 30, the platform minimum (`RunDeadlineConfigTests` requires 30–10080; an overrun makes the next 15-minute slot skip through the overlap lock); a typical run is two requests.
- `AdditionalProcessesTimeoutSeconds` stays at the global 1800.

**Dispatcher:** cron `7,22,37,52 6-23 * * *` (Central), `ScheduleSourceId` 2.

**`DATA_VOLUME`:** leave SoCalGas out; `RecordsProcessed` counts changes and most runs report 0.

---

## 12. Resume-key and status-matrix check (`.claude/skills/resume-key-and-status-matrix-check`)

| Check | Result |
|---|---|
| 0. Correction horizon | **Pass, with written deviations** (§5.5): Daily Operations 10/10 explicit with floors 2/2; live versions have no window (S2); maintenance past days 10/10 with floors 10/10 plus a weekly 90-day audit; the forward window is re-read whole |
| 1. Settled keys stable; hot keys vary at the intended cadence | **Pass.** Settled `ops;day=E` and `maint;m=M` are shared by the settled tier and the fill. Hot tokens: `slot=` (live, every run), `run=yyyyMMdd` (daily pass), `lp=` (R1), `week=` (audit), all from `ScheduleClockUtc` |
| 2. Legitimate empty results succeed where required | **Pass.** Only live msg:6006 ("not yet") and fill msg:24526 ("below floor") are 0-row successes; every other empty fails |
| 3. Malformed requests throw | **Pass.** Ledger ranges are validated before sending; msg:6007 and the 0-column page fail without retry; the byte cap stops the 223 MB shape |
| 4 / 4a. Auth and key refusal | **Pass.** No credential. 403, 429 and 503+`Retry-After` stop the run and are never retried |
| 5. Provider and validator agree | **Pass**, provided the validator's windows come from the provider's helper (tested) |

**Risks if the configuration is tightened.** A cadence slower than 15 minutes loses versions; a
`SettledAfterDays` below 2 freezes the E+1 republish (the floor prevents it); `MaintFillMaxUnitsPerRun 0`
disables the maintenance history; `MaintAuditDays 0` removes late-edit detection.

**Tests to pin.**
- **Keys:** every format byte for byte; both clocks; live/hot/settled/fill never overlap; the fill runs
  oldest first and is absent when the history read or the floor probe fails; `lp=unknown` always runs.
- **`UsPacificTime`:** the §3.1 vectors, both 2026 transitions, the gap, the overlap, the pre-2007 refusal.
- **Daily Operations:** the parser on the 45 saved pages in `scratchpad\probes\SoCalGas\raw\`, including
  the DST days; the three msg pages; the content hash ignores labels and display text; A → B → A gives
  three versions.
- **Ledger:** the four saved samples, including `01/01–01/03/2015` and `03/01–06/30/2027`, plus the
  verification reads of 12/2014 and 01/2010 in `scratchpad\probes\SoCalGas\verify-2026-12-16\`; **the
  clamped storage cells of 12/2014 load as valid data with `IsClamped = 1`**, and a synthetic
  `Available ≠ max(0, firm − Σ)` cell still fails; the year walk across Dec 31 and Feb 29 (synthetic
  2028 fixture); the range guard refuses `abc` and reversed ranges; the byte cap aborts a synthetic
  oversized stream; the sentinel; ISO-8859-4 `°`; the ISO-8859-1 msg:6006 page.
- **Version capture:** a fixture where only the `daf` cell of `cumulative_customer_imbalance` changes
  produces a new version (the hash covers every column).
- **Contracts and budgets:** TVPs against `002`; the budget coupling; `arm` widths ≤ Mako widths.
- **SQL, rollback-only on DEV:** the version apply (new, same, older-read 51605); the ledger apply
  (close/insert, event guard 51603, rows outside the range untouched); the merge isolation test (§9.3
  item 6); source-1 mirror deletes confined to batch pages; source-4 insert-only above the floor; the
  hotfixes' grant post-check.

---

## 13. Facts to verify before build

All checks are read-only (`SELECT`s, catalog reads, or a few anonymous GETs) unless marked as a shadow
measurement. **Status** records where each item stands after §13a; the design text applies every
resolved answer.

| # | Fact | Why | How | If negative / what changes | Status |
|---|---|---|---|---|---|
| 1 | **Mako catalog** of `vendor.Operations_Forecast`, `_Raw`, the five lookups, the 12 views and the generic and wrapper procs: types, nullability, identity, PK and index names, triggers, compression, object-level grants, `uses_quoted_identifier`, and any other module or job writing the table | SH1–SH3, §9.6 filtered index | `sys.columns`, `sys.indexes`, `sys.identity_columns`, `sys.triggers`, `sys.database_permissions`, `sys.sql_modules`, `sys.sql_expression_dependencies` | Hotfixes adapt. Another writer without `QUOTED_IDENTIFIER ON` → drop the filtered index and rely on the merge's invariants plus a validator duplicate check | **Resolved** (§13a item 1): **the generic proc is the only writer**; all 21 modules `QUOTED_IDENTIFIER`/`ANSI_NULLS ON`; no triggers, FKs or object-level grants. The filtered index stays (§9.6) |
| 2 | `vendor.API_Info_Log`: `RecordDate` type and zone; `API_Param` type | §9.2 backfill | `sys.columns`; compare `RecordDate` with `API_Info_Error_Log` stamps | If `RecordDate` is UTC, drop the `AT TIME ZONE` conversion | **Resolved** (§13a item 2): server-local Central; `AT TIME ZONE` kept |
| 3 | Lookup names unique (case-insensitive) per lookup table | §9.4 unique indexes | `GROUP BY Name HAVING COUNT(*) > 1` | Skip that table's index; the owner decides which id the seed uses | **Resolved** (§13a item 3): unique indexes already exist, 0 duplicates. SH1 only asserts them (§9.4) |
| 4 | `API_Param` formats per source; explicit-style parse = `TRY_CAST` under `us_english` on every row; rows with no log row | §9.2, §9.9 | One `SELECT` per source | Add `ReportParam VARCHAR(50)` (verbatim copy) in SH1 and have the generic view read it | **Resolved** (§13a item 4): source 1 `MM/dd/yyyy`, source 4 `MM/dd/yyyy HH`, sources 2/3 and 5–9 `yyyy-MM-dd`; explicit-style parse equals the views' `TRY_CAST` on all 12,914 log rows; 0 orphans. No `ReportParam` |
| 5 | SoCalGas legacy rows with `ABS(OperationValue) > 16,777,216`, by source and operation | §9.5, SC8 | `SELECT … GROUP BY` | Only changes the §9.12 text | **Resolved** (§13a item 5): op 9 and **op 5 (`Cumulative Customer Imbalance`)**; §9.5 and §9.12 updated |
| 6 | Exact stored names of `_Operation` 1–28 and 71–95, the SoCalGas groups and categories (incl. the `°` row) | Seeds, SC-H1 | `SELECT` | Seeds copy what is stored, by definition | **Resolved** (§13a item 6); seed columns made `VARCHAR(150)` (§8.1) |
| 7 | ADD COLUMN `NOT NULL DEFAULT` metadata-only on this edition; `ALTER COLUMN real → float`, SH2 backfill and PK rebuild duration and log on a DEV restore | SH1–SH2 windows | DBA on DEV | `update_timestamp` NULL-able; split SH1 across two windows | **Edition resolved** (§13a item 7): Standard, so every new column is NULL-able and stays so (§9.2, SC9). **Timings pending** (DBA) |
| 8 | The Envoy WAF accepts the .NET client (UA, gzip, no cookies) at 15-minute cadence for 48 h | §5.1 | DEV run against the live site, 2 s pacing | Lower the cadence to 30 min (SC3) | Pending (10 GETs fine so far) |
| 9 | When page E first appears; whether `estimateDate=E` answers msg:6006 before that (API open question 3) | Live unit, cron start | Probes at 00:30–07:30 PT, 30 min apart, one night | Earlier first publication with changes before 04:07 PT → move the cron start earlier | Pending; msg:6006 page is ISO-8859-1 (applied, §2) |
| 10 | Versions per day and minimum lifetime | S2 completeness | Shadow: count versions and consecutive changed polls | Frequent sub-15-minute versions → 10-minute cadence (owner) | Pending; the "Actual changes too" finding is applied to G3 and §2 |
| 11 | `Last Published Date` changes with every ledger content change | R1 key | Shadow: reads with changes under an unchanged token | Token unreliable → window read at fixed hours `[6, 14, 22]` instead of `lp=` | Pending (no counter-example so far) |
| 12 | Ledger history before 2015; a 31-day range has the normal shape | SC5 | Two GETs | Earlier history → `MaintenanceHistoryStart` is the owner's call | **Resolved** (§13a item 12): earlier history exists (start stays 2015, SC5); 31 days fine; **the Available-0 clamp is applied** (§7.3, §4.2) |
| 13 | Maintenance edits beyond 10 days | Floors | Weekly audit counts during the shadow and the first month | Common → raise the maintenance floor | Pending |
| 14 | Size of a one-day ledger response | §6 | One GET | Probe hours reduced if large | **Resolved** (§13a item 14): 51,186 bytes, 6,808 gzipped (§6) |
| 15 | gzip support and compressed sizes | §6 | Two GETs with `Accept-Encoding` | No change; bytes stay as estimated | **Resolved** (§13a item 15): served (§6) |
| 16 | Who reads the views (S1) | §10 step 10 | Query Store after cutover | Not blocking | Pending (candidates: the `vendor` grantees, §13a item 1) |

---

### 13a. Verified 2026-12-16

Checks run 2026-12-16, 22:53–23:25 CT, all read-only. Nothing was written to `ARMH-OPSDB01`.
- **[SQL]**: a `SELECT` or catalog read on `ARMH-OPSDB01`/`Mako` through `scratchpad\Read-SqlRaw.ps1`.
- **[GET]**: an anonymous GET sent serially, 3 s apart, with `User-Agent: ARM-DataLoaderPlatform`,
  `Accept-Encoding: gzip, deflate` and no cookies. Ten requests went to Envoy at 21:03–21:06 PT. Bodies
  and headers are in `scratchpad\probes\SoCalGas\verify-2026-12-16\`.
- **Pending**: needs a shadow run, a DEV run or the DBA.
- **⚠ changes §n**: a finding that contradicts this design. Only this section was edited.

**Baseline capture (§9.9, §10 step 1).**
- The exact `sys.sql_modules.definition` of all 12 views and 9 procs is in
  `scratchpad\opsforecast-baseline-exact\<schema>.<name>.sql`. The 9 procs are the generic proc and
  **eight** wrappers, not seven: 2 SoCalGas, 4 active PG&E, and 2 for the inactive API rows 4/5.
- The files are UTF-8 without BOM, written with `[IO.File]::WriteAllText` from a read-only SqlClient
  connection. For all 21, SHA-256 over the file's UTF-16LE text equals `HASHBYTES('SHA2_256', definition)`
  on the server.
- All are ASCII with CRLF. 14 of the 21 have trailing whitespace on some lines, so generate revert
  scripts from these files; do not retype them.
- Use these files instead of `tools\legacy_views.sql.txt`.

| # | Finding | How |
|---|---|---|
| 1 | **`vendor.Operations_Forecast` columns, in order:** `Id int IDENTITY NOT NULL`, `API_Log_Id int`, `SourceId`, `GroupId`, `SubgroupId`, `CategoryId` (all `smallint`), **`CategoryDate date` (7th, before `OperationId`)**, `OperationId smallint`, `OperationValue real`. Every column except `Id` is NULL-able. **Storage:** the only index is the clustered PK `PK_SoCalGas_DailyOperations (Id)`, uncompressed, one partition, on `PRIMARY`. 3,766,194 rows, 132 MB, identity last value 3,773,696. **None of:** triggers (table or database DDL), FKs, check constraints, user statistics | [SQL] |
| 1 | **`_Raw`:** `Id int IDENTITY` (last value 3,776,339), `API_Log_Id int`, five name columns and `CategoryDate`, all `varchar(150)`, and `OperationValue real`. PK `PK_Operations_Forecast_Raw`; 109,908 rows. **Lookups:** `Id smallint IDENTITY` and `Name varchar(150)` in `SQL_Latin1_General_CP1_CI_AS`. `_Operation` adds `IsTotal bit NOT NULL`; `_Subgroup` adds `GroupId smallint NOT NULL`. PKs are `PK_Operations_Forecast_<T>`. Identity last values: Source 9, Group 17, Category 8, Operation 108, Subgroup 5 | [SQL] |
| 1 | **Grants:** no object-level permission on any of these tables, views or procs. Schema `vendor` (owner `dbo`) grants `SELECT` to the roles `Analysts` and `Fundamentals` and to five Windows users, among them `ARM\powerbi_svc`. One of those users also has `VIEW DEFINITION`. So SH1–SH3's grant post-check has no object grant to preserve | [SQL] `sys.database_permissions`, classes 1 and 3 |
| 1 | **Writers in Mako:** only `vendor.usp_Operations_Forecast_Process_Raw` writes the table (`INSERT`) and the lookups (`MERGE`). It also updates `API_Info_Log` and deletes old `_Raw` rows. It sets `XACT_ABORT ON` but opens no transaction. The maintenance wrapper updates `_Raw` only. **All 21 modules** have `uses_quoted_identifier = 1` and `uses_ansi_nulls = 1`, are not schema-bound, and have no `EXECUTE AS`. **Other writers:** none. No module in the other 52 accessible databases and no step of the 13 `msdb` jobs mentions `Operations_Forecast`; there are no synonyms, and Query Store is off on Mako. Since the 2026-11-12 restart the table and lookups show 348 updates, the last at 22:45:04 CT today (the legacy runner). **So no writer would trip the §9.6 filtered index** | [SQL] `sys.sql_modules` in every DB, `sysjobsteps`, `sys.dm_db_index_usage_stats` |
| 1 | **Existing objects:** schema `DLP` (owner `dbo`) and `conduit.usp_Log_Loader_Results` exist. `DLP.merge_socalgas`, `DLP.merge_pge`, `vendor.Operations_Forecast_Archive` and any `DLP_OF_*` extended property do not | [SQL] |
| 2 | **`API_Info_Log.RecordDate` is server-local Central**, as §9.2 assumes. It is `datetime NULL DEFAULT (getdate())`, and the server clock is Central (`SYSDATETIMEOFFSET()` −06:00 today). On all 4,034 hourly log rows (2024-03-07 … 2026-12-16, both DST seasons) the `HH` of `API_Param` equals `DATEPART(hour, RecordDate)` on the same date. No log row of ids 3–11 falls in hours 01–03, so the fall-back overlap never occurs. Mako's `AT TIME ZONE` follows the US rule at both 2026 transitions, Central and Pacific (PGE §13a item 11). `API_Param` is `varchar(50) NOT NULL` | [SQL] |
| 3 | **⚠ changes §9.4 and §9.10 SH1 (5): the unique name indexes already exist.** They are `UK_Operations_Forecast_Source_Name`, `UK_Operations_Forecast_Group_Name`, `UK_Operations_Forecast_Category_Name` and `UK_Operations_Forecast_Operation_Name` on `Name`, and `UK_Operations_Forecast_Subgroup_GroupId_Name` on `(GroupId, Name)`. All are unique nonclustered. **No duplicates:** 0 under the column collation, 0 after trimming and folding case and accents, and no name has a leading or trailing space. SH1 has nothing to create and can only assert that they exist | [SQL] `sys.indexes`, `COUNT(DISTINCT …)` |
| 4 | **`API_Param` formats; every row conforms to its source's format:** id 3 (source 1) `MM/dd/yyyy`, 2,272 rows; id 6 (source 4) `MM/dd/yyyy HH`, 4,034 rows, hours 10/14/18/22; ids 7–11 (sources 5–9) `yyyy-MM-dd`. **The dead ids 4/5 (sources 2/3) are `yyyy-MM-dd`**: 125 log rows each, 2023-11-26/28 … 2024-04-01. **Parse check:** style 101 (ids 3, 6) or 23 (the rest) gives the same date as the views' `TRY_CAST` under `us_english`, and the same hour for id 6, on all 12,914 log rows. **No missing log rows:** every table row has its log row (0 NULL `API_Log_Id`, 0 orphans), so the views' inner join hides nothing. Each source maps to one API id, with one vintage per `API_Param` | [SQL] |
| 4 | **Rows per source** (vintages; `CategoryDate` range): 1: 272,277 (2,268; 2020-09-30 … 2026-12-19); 2: 1,980 (22); 3: 4,510 (22); 4: 507,393 (4,030; 2024-03-06 … 2026-12-19); 5: 2,749,723 (994; 2024-03-26 … 2027-03-15); 6: 51,842 (987); 7: 20,400 (1,444); 8: 113,305 (987); 9: 44,764 (1,444). No NULL in any column except `SubgroupId` | [SQL] |
| 5 | **Values above 2^24.** `Ending Storage Balance (MCF)` (op 9): 11,330 rows in source 1 and 20,120 in source 4. **`Cumulative Customer Imbalance` (op 5) is affected too:** −18.2M … −82.0M, 24 rows in source 1 and 104 in source 4, `CategoryDate` 2025-07-07 … 2026-08-09. Adoption rewrites the source-1 rows (their pages are above the vendor floor); the source-4 rows cannot be recovered. **⚠ changes the §9.5, §9.12 and SC8 text, which name only `UGS_INV`.** The only non-integer values in the whole table are in `COMPOSITE TEMPERATURE` (op 39, PG&E) | [SQL] |
| 6 | **Stored names** (`varchar(150)`, code page 1252; an `nvarchar` seed column joins by converting the lookup side):<br>• ops 1–28 equal the API §1.5 labels exactly; op 1's `°` is byte `0xB0`;<br>• ops 71–95 equal the API §2.4 point labels;<br>• groups: 1 Balancing, 2 Deliveries, 3 Receipts, 11 Capacity, 12 Storage, 13 Northern Zone, 14 Southern Zone, 15 `Total L.85, N.Coastal, & Other CA Production`, 16 Wheeler Ridge Zone;<br>• categories: 1 `Actual (Dth)`, 2 `Estimate (Dth)`, 3 `Forecast (Dth)`, 7 `Available Firm Operating Capacity (Dth)`, 8 `Capacity Reduction (Dth)`.<br>`IsTotal` is 1 on ops 9, 20 and 21. The stored (group, operation) pairs of sources 1, 4 and 5 match API §1.5 and §2.4. The dump is in `scratchpad\probes\SoCalGas\tools\mako_combos.txt` | [SQL] |
| 7 | **⚠ triggers item 7's fallback unless the DBA's timing says otherwise.** The server runs Standard Edition (64-bit) 16.0.1165.1, compatibility level 150. Microsoft's `ALTER TABLE` documentation makes a metadata-only `ADD … NOT NULL DEFAULT` an Enterprise feature. So here `update_timestamp` would rewrite all 3.77M rows (132 MB); this was not tested. **Pending (DBA):** the duration and log use of that change and of `real → float` on a DEV restore | [SQL] `SERVERPROPERTY`; documentation |
| 8 | **Pending** (48 h DEV run). So far: today's 10 GETs (this UA, gzip, no cookies) all returned 200 with no throttling | [GET] |
| 9 | **Pending** (night probes). So far: at 21:03 PT on 12/16, `estimateDate=12/17/2026` answered `[msg:6006]`, and that error page is `charset=ISO-8859-1`. The no-date page served 12/16 | [GET] |
| 10 | **Pending** (shadow). So far: page 12/16 carried stamp `07:46 AM` when read at 11:27 PT and `08:19 PM PCT` at 21:03 PT. 60 of its 140 cells changed between those reads | [GET], against `raw\dailyops_2026-12-16.html` |
| 10 | **⚠ changes §10 step 5 G3: the `daf` (Actual) column is not final in every vintage.** For `Cumulative Customer Imbalance`, the Actual differs between the legacy 18:00 and 22:00 CT hourly vintages of the same page on 714 of 1,005 pages, and changes during the day on 1,010 of 1,011. Other Actual rows differ 18→22 on 1 page each; temperature changes earlier in the day on 93 pages. Today's values were 5,221,610 (10:05 CT), 5,183,612, 5,174,452 and 5,175,326 (22:05 CT), the last equal to the 08:19 PM final. G3 as written fails on that row on about 71 % of days | [SQL] source 4; [GET] |
| 11 | **Pending** (shadow). So far: `Last Published Date: 12/14/2026 12:21 PM PCT` at both 11:3x and 21:0x PT. Under it, the 12/01–12/10 page was byte-identical (290,081 bytes) and the 12/16 cells were identical in both reads. That is no counter-example, and no proof | [GET], against `raw\maint_*` |
| 12 | **History exists before 2015.** 12/01–12/31/2014 and 01/01–01/03/2010 return the normal shape: 27 rows, `maintData` for every point-day, and real firm capacities. 2014 has events with ids and descriptions; the 2010 days have no reductions. **A 31-day range has the normal shape:** 31 columns, 837 cells, a sentinel on every array, and no repeated `(day, point, event)`. Whether to start before 2015 stays SC5 | [GET] |
| 12 | **⚠ changes §7.3 and §4.2: `Available = firm − Σ reductions` does not always hold.** When Σ reductions exceeds firm, the page shows Available **0** (clamped), while the displayed reduction and the comment still equal Σ. **Where:** in these reads, `Storage - INJ` (26) and `Storage - WTH` (27), all with firm 0: 31 cells in 12/2014, 61 in 12/2015, 62 in 12/2020, 0 in today's reads. **Correction (2026-12-17, CODE_TESTER on the saved pages):** the clamp is NOT confined to 26/27 or to firm 0. The saved 03/25–03/27/2024 read clamps point 13 (`Topock Sub Zone`, firm 553,000, reductions 553,338) on 3 cells. The clamp is valid data on any point; `arm.usp_ValidateLoad` reports it as INFO only, and the loader logs one warning per run for a point other than 26/27. **Effect:** as written, every such month of the fill fails. The rule that held on every cell read is `Available = max(0, firm − Σ)` | [GET], parsed with `tools\Parse-Maint.ps1` plus a classifier |
| 13 | **Pending** (weekly audit counts) | — |
| 14 | **One-day ledger** (`12/16`–`12/16`): **51,186 bytes**, 6,808 gzipped; 27 rows, 27 cells, invariants hold. So 18 probes a day are about 0.92 MB decoded, not the 1.3 MB of §6 | [GET] |
| 15 | **gzip is served** on both pages (`Content-Encoding: gzip`, `Vary: Accept-Encoding`). **Daily Operations:** 57,154 → 6,162 bytes, and the decoded body equals an identity fetch byte for byte. **Ledger:** 1 day 51,186 → 6,808; 10 days 290,081 → 14,670; 31 days 762–825 KB → 30–32 KB | [GET] |
| 16 | **Pending** (after cutover). The `vendor` grantees in item 1 are the candidate readers | [SQL] |

## 14. Risks

- **A version that lives under 15 minutes is lost** (S2). G1 and item 10 measure it.
- **The site is a public HTML bulletin board with a WAF.** A layout change fails loudly but loses live
  versions until fixed; a WAF change could block the client.
- **`real`-rounded history stays rounded** where the vendor no longer serves it (SC8): source 4's
  20,120 storage balances and 104 `Cumulative Customer Imbalance` values, and source 1's pre-floor
  storage balances.
- **SH2 rewrites every legacy row once** (the price of NULL-able columns on Standard Edition) and the PK
  is rebuilt offline afterwards; both need the quiet window and their timings are still pending.
- **Changing `OperationValue` to `float`** breaks any typed reader calling `GetFloat` (none SQL-visible).
- **Hourly view semantics change** (version, not slot). Consumers filtering `ReportHour = 10` find
  nothing for new days.
- **Shared table:** a bug in one merge could in principle touch the other's rows; §9.3's five guards and
  the isolation test exist for that reason.
- **The maintenance token** may prove unreliable (item 11); the fallback costs ~5 MB a day more.
- **Data lives in two places**, `SoCalGas` and Mako, as for every loader.

## 15. Deliverables by stage

- **DATABASE_DEVELOPER:** `sql/SoCalGas/001_CreateSoCalGasDatabase.sql` (line 1 `USE [master];`, then
  `USE [SoCalGas];`, seeds), `002_CreateSoCalGasTvpTypes.sql`, `003_CreateSoCalGasProcedures.sql`
  (with the `vw_Mako_*` views), `004_CreateSoCalGasComparison.sql`, `999_DropSoCalGasObjects.sql` (`arm`
  only); `sql/SoCalGas/005_MergeSoCalGasToMako.sql` (SC-H2, the merge proc, `USE [Mako];`, run at the
  cutover); `sql/SoCalGas/hotfixes/`: SH1–SH3, SC-H1, SC-H3, DropLegacy (each `USE [Mako];`);
  `sql/Core/hotfixes/<date>_AddSoCalGas.sql`. Every `IF`/`SELECT` per `sql-formatting`; every script
  parse-checked.
- **CODER:** `src/DataLoader.SoCalGas/`; `UsPacificTime` (Core if SC6); appsettings entries outside
  `EnabledLoaders`; `tests/DataLoader.SoCalGas.Tests/` (§12); `docs/runbooks/socalgas.md` per the org
  README/RUNBOOK rule (ownership, environments, data, a diagram: Envoy → `arm` → `vw_Mako_*` →
  `DLP.merge_socalgas` → `vendor.Operations_Forecast` → four views; §10; the support runbook).
- **CODE_TESTER:** module tests; solution-wide once if `UsPacificTime` goes into Core.
- **DATA_QUALITY_VALIDATOR:** only after step 2.

---

## 16. Open decisions (owner)

**All decisions in this section, including the shared X1–X4, were accepted by the owner on 2026-12-16.**

| # | Decision | Proposed default |
|---|---|---|
| SC1 | Mako representation of Daily Operations | **Source 1 = the latest (final) page per gas day**, adopted: legacy pages from the vendor floor are rewritten with finals (originals archived, SC-H3). **Source 4 = every distinct version**, append-only above the legacy floor |
| SC2 | Hourly view grain | Append `VintageAt` and group by it, so two versions in one Central hour are never averaged. Alternative (no new column) is rejected: `AVG` would blend versions |
| SC3 | Live cadence | Every 15 minutes, 06:07–23:52 CT (`7,22,37,52 6-23 * * *`). Fallback 30 minutes if the WAF objects (§13 item 8) |
| SC4 | Maintenance in Mako | One vintage per Pacific report day (the ledger as of the day's last changing read), the two legacy categories only. Firm capacity, events and intra-day changes in `arm` only. Alternative: add a `Firm Operating Capacity (Dth)` category to source 5 (changes the row count consumers see) |
| SC5 | Maintenance history | Fill `arm` with the current view of past flow days from 2015 (≈ 115 MB once); not sent to Mako |
| SC6 | Where `UsPacificTime` lives | Core (`DataLoader.Core`), shared with PGE, one test suite; costs one solution-wide test run. Alternative: a copy per module |
| SC7 | Unit labels (defect 6) | Keep the legacy `(Dth)` category names in Mako (both pivots are built from them); `arm` carries the real unit |
| SC8 | Unrecoverable `real` rounding (source 4 vintages, pre-floor source 1) | Leave and document; no fabricated correction |
| X1 | `OperationValue` type | `FLOAT`, in place (§9.5). Alternative `DECIMAL(19,4)` changes every view's type family |
| X2 | Overlap rule for live-only sources | The legacy-overlap floor (§9.6): shadow-period DLP vintages stay in `arm`; no side-by-side duplicates in Mako |
| X3 | Shared hotfix ownership | SH1–SH3 live under `sql/SoCalGas/hotfixes/` and run once, by whichever module switches first; the shared legacy drop is PGE's (last to switch) |
| X4 | Archive before adopt | Yes: legacy rows of sources 1, 7, 9 are copied to `vendor.Operations_Forecast_Archive` before the first catch-up |

### 16a. Raised by the 2026-12-16 revision (for the owner)

| # | Decision | Proposed default |
|---|---|---|
| SC9 | The new Mako columns on Standard Edition (§9.2) | Add all six (`ReportDate`, `ReportHour`, `VintageAt`, `dlp_last_update`, `update_timestamp`, `IsDLP`) NULL-able and **never tighten** them; `update_timestamp` deviates from the house `NOT NULL`. The cost is SH2's one batched full pass plus an offline PK rebuild in the quiet window. Alternative: tighten afterwards, one more full scan under a schema lock for no functional gain |

The Available-0 clamp (§7.3) and the revised G3 (§10) follow from the evidence and need no decision.
