# TCEnergy loader: design (replaces `API_Loader` rows 16, 23, 24, 25)

Status 2026-12-16: stage 2 (design). Nothing is built or deployed, and the `TCEnergy` database does
not exist yet. Vendor facts come from `docs/apis/TCEnergy.md`, cited as "API §n" with its provenance
tags ([V] live, [V-DB] Mako, [R] reconstructed, [I] inference). Any number this design needs that the
API doc does not give is listed in §13 as a fact to verify. Cadences, caps and timeouts chosen here
are labelled as design settings, not vendor facts. Nothing is invented.

**Revised 2026-12-16** after the owner accepted TC1–TC12 (TC8 changed to "archive first") and the
pre-build checks in §13a.
- **T1 is explained:** the HTML uses factor 35.30096, not 35.301. #23 is therefore derived from the
  JSON and switches at cutover with the other three feeds.
- **Sign factors are per (source, field).**
- **The DOP history file is incomplete in 2026**, so TC4 and TC5 correct only part of the history,
  and the 15-minute polling stays.
- **The WCSB dashboard's table and view grants** require every Mako change to be made in place.

The pending items are listed in §13.

TCEnergy is the third of six modules absorbed from `etl-tools\API_Loader`
(`docs/design/ApiLoaderAbsorption.md`). Patterns P1–P9 (`docs/design/Gaslytics.md` §0) are binding.
It also reuses Eurostat's R1 (version-token keys) and R2 (composite-cursor merge batching), and
proposes R4 (§0) for the remaining three modules.

**Binding inputs and where each is met**

| Input | Met in |
|---|---|
| A. Mako tables and views keep working, fed by a `Mako.DLP.merge_*` step after each run | §9. Two steps: `DLP.merge_tcenergy` (#16, #24, #25) and `DLP.merge_tcenergy_gpmmcf` (#23), so #23 can still be switched or rolled back on its own (TC12) |
| B. History stays in Mako; nothing copied | §5.6. Mako-only history: #23 as-of 2019-01-01..2021-09-10, #25 gas days before the vendor's 18-month window. #16 has none (the JSON serves more than Mako holds) |
| C. Corrected values | §9.7 (hotfixes), §9.9 (what consumers see) |
| **T1.** Drop #23; derive its view from #16 once the 9 of 200 mismatching cells are explained | **Explained (§13a item 3):** the factor is 35.30096. §9.4 has the derivation. #23 switches at cutover (§10 step 8), behind the full-overlap gate G-T1 (§10 step 5) |
| **T2.** Store as published, flag the pre-2021-11-15 sign convention, views normalise | §3.3 (one factor per source and field), §8.1 (`IsLegacySignConvention`, `arm.GdsrFieldSign`), §9.6 |
| **T3.** Keep each distinct intra-day DOP version | §5.3–§5.4, §8.2 (`arm.DopVersion`). The 15-minute JSON polling is the primary record. The vendor's history file only supplements it, because it misses dates (§13a item 10) |
| Conventions: own DB via `001`, `arm`, typed tables, TVP→MERGE on change, Central times, watchdog, dispatcher, outside `EnabledLoaders` until the SQL is deployed | §3, §8, §11 |

---

## 0. Patterns applied

| # | Pattern (Gaslytics §0) | How TCEnergy applies it |
|---|---|---|
| P1 | Staged scope mirror | Through Core's `StagedScopeWriter` (`src/DataLoader.Core/Sinks/StagedScopeWriter.cs`), **unchanged**. Scopes: one gas day (GDSR), one DOP publication or the whole DOP history file, and the chart file's window. All are small: 24 to ~65k staged rows, so a unit stages in 1–7 calls and applies once. **Header values that are not rows** (GDSR `asofDay`, DOP `Last-Modified`) travel as apply scope parameters (`StagedScopeParameter`), so header and rows commit in one transaction without a Core change |
| P2 | One scope object per unit | `GdsrScope(GasDay)` makes the URL, the `data.gasDay` echo assertion and the apply's `@GasDay`. `DopScope` (`ScheduledDate`, `PublishedAt`, `ETag`) comes from the fetched body and headers. `ChartScope(WindowFrom, WindowTo)` comes from `Content-Disposition` and is asserted against the body |
| P3 | Request ledger | **Not used** (written deviation, as Eurostat). All four sources are public and anonymous with no documented quota (API §1). Total is about 133 small requests a day (§6). A 429 stops the run |
| P4 | Settled-zone fill | **GDSR only**: every gas day from 2021-09-10 without a completed settled key, oldest first, paced by `FillMaxUnitsPerRun`. DOP history comes from the vendor's history file (§5.4). The chart is a whole-window read |
| P5 | Database bootstrap | As specified, with Mako's collation `SQL_Latin1_General_CP1_CI_AS` (verified in Gaslytics §12a) |
| P6 | Mako merge proc plus deletes | Two procs (§9.2). Batches walk **touched days** with a composite cursor `(day stamp, day)` (R2), because two of the four targets are day-level derivations: #23's rows, and #24's "latest version of the day". Deletes: chart tombstones, and #16 rows for a mapped pair the vendor no longer serves |
| P7 | Mako hotfix checklist | §9.7. All four tables are small (≤ 128,133 rows) and keep their keys, so every change is made in place. **No build-and-swap is needed, and none is allowed:** object-level grants sit on the table `canada.NGTL_GP_MMCF` and on the view `canada.V_TC_Energy_NGTL_Outages` (§9.7, §13a item 1) |
| P8 | Rollback-compatible legacy procs | All four raw procs are patched (§9.7) |
| P9 | Shadow comparison | `arm.usp_CompareArmToMako` with four pairs. The `GpMmcf` pair, over the full overlap, is #23's switch gate G-T1 (§10 step 5) |

**R4 (proposed for the remaining modules): Mako-shaped `arm` views.** Every arm→Mako rule (unit
factors, label maps, the #23 derivation, "latest DOP version") lives once, in an `arm.vw_Mako_*` view
(§8.4). The merge procs and the P9 comparison both read those views. The shadow therefore tests
exactly what the merge will write, and a rule change (for example T1's 35.30096) is one view change.

**Core impact: none.** The module runs its own `ILoaderPipeline` (Gaslytics and Eurostat
precedent). Three reasons:
- the apply needs per-unit scope parameters;
- a DOP unit carries a body fetched during enumeration;
- "not yet published" is a 0-row success, not a write.

CODE_TESTER runs the module tests only (`scoped-test-policy`).

---

## 1. Legacy being replaced (detail in API §7)

`\ETL Tools\API Loader` (every 10 min, 04:15–00:15 Central) reads `Mako.vendor.API_Info` ids 16, 23,
24 and 25. It bulk-copies `NVARCHAR` staging tables, and four raw procs MERGE them into
`vendor.TC_Energy_Gas_Day_Summary`, `canada.NGTL_GP_MMCF`, `canada.TC_Energy_NGTL_E6M3` and
`canada.TC_Energy_NGTL_Outages`. Those tables and their four views **stay**, fed by the merge steps.

| Legacy defect (API §7.3) | New behaviour |
|---|---|
| L16-1. Status never checked: 150 `NullReferenceException`s in 30 days | §4.1. A 500 "not enough data" on the fresh day is a 0-row "not yet" success. On any older day it fails and alerts |
| L16-2. 16 fabricated zeros a day (29,712 rows) | Absent fields are NULL in `arm` and never become Mako rows. H1 archives and then deletes the existing ones (TC8; guarded: all exactly 0) |
| L16-3. `gasDay`, `asofDay`, `toleranceLastChanged`, `linepackChange` and `difference` dropped | All stored in `arm` (§8.1). Mako's shape is unchanged |
| L16-4. Single-precision `float`, then ×35.3147 | Parsed as `decimal`. The factor is applied in `FLOAT` to the exact value (§9.3). The factor itself is TC2 |
| L16-5. Gas days 2021-09-10..2021-11-14 not loaded | Filled by P4 and flagged as the old sign convention (§3.3). Reach Mako under TC6 |
| L23-1. `ReportDate` is the as-of date | `arm` keys on the gas day. The derived Mako `ReportDate` is set to gas day + 1 explicitly (§9.4) |
| L23-2. `Total Export Deliveries (Gross)` never stored | `totalExportDeliveries` is stored in `arm`. It is not added to Mako (TC7) |
| L23-3. Fabricated zeros in `ProratedNOM` and `[800NOM]` on single-value rows | 7 labels on 2,906 days, 20,342 rows (§13a item 1). H4 archives and then sets them to NULL (TC8) |
| L23-4. Tolerance rows dropped | Stored in `arm` (`toleranceMin`, `toleranceMax`, `ToleranceLastChanged`). Not in Mako |
| L23-5. Mixed sign convention, no marker | Flag plus view normalisation (§3.3, §9.6) |
| L23-6. CSS-class parser | Nothing is parsed: the HTML is not read (T1) |
| L23-7. 22,046 runs in 30 days | 0 after cutover |
| L23-8. As-of 2023-06-02 missing (vendor 404) | Filled: the JSON serves gas day 2023-06-01 (§13a item 6), so the derivation produces the missing as-of row |
| L24-1. "Unrestricted" `" "` stored as 0 | NULL plus the published text plus an `IsUnrestricted` flag. History is corrected from the vendor's history file, **for the dates the file holds** (TC4, TC5; §5.4) |
| L24-2. Free-text annotations lost | Raw text kept. A leading number is parsed (`"331 (…)"` → 331) |
| L24-3. Insert-only; correct only by timing | Every distinct version is kept in `arm` (T3). Mako holds the latest one, updated intraday |
| L24-4. `Neda*` columns hold the vendor's OSDA | `arm` keeps the vendor key `neda` with its display label `OSDA`. Mako column names are unchanged and documented |
| L24-5. Brittle `CAST`; new fields silently ignored | Strict parse: the unit fails. `dashGasDay`/`dashMessage` (read by the vendor's JS, absent today) are stored when present. Other new keys log a warning |
| L25-1. ÷28.3 applied to FT-D (TJ/d) and heat value (GJ/10³m³) | `arm` stores them as published, and the merge writes them unconverted. H3 corrects history: FT-D to whole numbers, heat value to one decimal (§13a item 9) |
| L25-2. `Split(',')` with no quoting | Exact header and 27-field checks. A comma in a description fails the unit loudly instead of shifting columns |
| L25-3. Mako is the only store of days before the window | Kept: the apply never touches a gas day before the file's window |

---

## 2. Vendor behaviours the design depends on

All are [V] unless marked.

- **Auth:** none on any of the four feeds (API §1). `User-Agent: ARM-DataLoaderPlatform` is accepted
  on both hosts (§13a item 12).
- **GDSR JSON** (API §3): one gas day per request, about 3.2 KB.
  - `data.gasDay` echoes `D 08:00:00`. **Omitting `date` returns the latest gas day with HTTP 200**:
    a silent clamp (the AGSI trap).
  - A 500 "There isn't enough data…" for D = today. D = yesterday before publication is also a 500,
    but that is inferred.
  - 502 `Internal server error` for future, malformed and pre-2021-09-10 dates.
  - History starts at gas day **2021-09-10**.
  - **Three versions a day**: v1 first seen by D+1 ~14:05 UTC, v2 ~14:35 UTC, v3 final ~16:02 UTC.
    There was no change after v3 on the 20 fully observed days (API §3.5).
  - **No CloudFront caching**: every `gdsr` GET was `X-Cache: Miss`, with `Cache-Control: no-cache`
    (§13a item 13).
  - **Gas day 2023-06-01 is served** (§13a item 6).
  - Late publication happens: the 2026-11-01 report came out at D+1 22:43 UTC.
  - Values carry float noise (`473.1000000000058`). The 8 fields absent from `eight`/`prorated` are
    absent, not 0. `eight` holds **D+1's** 08:00 nominations.
  - The sign convention flips at gas day 2021-11-15 (API §3.3). **Which fields flip differs between the
    JSON and the HTML for `storageReceipts`** (§13a item 2, §3.3).
- **GDSR HTML (#23), T1 explained** (§13a item 3, over the full overlap: 1,856 gas days, 86,214 cells):
  - **The HTML is `ROUND(JSON × 35.30096 / 1000, 0)`, half away from zero.** 35.30096 is the ideal-gas
    conversion from 101.325 kPa/15 °C to 14.73 psia/60 °F. The 35.301 printed in the footnote is that
    value rounded.
  - **At 35.301, 535 of 81,502 volume cells differ, across 17 labels** — not only
    `Total NGTL Deliveries`. **At 35.30096, 16 differ.**
  - Over the whole overlap, 304 cells differ on 75 days at 35.30096.
    - **287 cells in 69 day-blocks are version differences.** On those days the legacy HTML load and the
      legacy JSON load hold different report versions; related rows move together and some differences
      exceed 1.
    - **17 cells are ±1, in 10 day-blocks**, also on related rows.
  - **SD/OBA (TJ) = `ROUND(x, 1)` half away from zero, computed on the decimal value.** That has 0
    misses on 3,676 cells, 47 of which are exact halves.
  - **On the four API §4.2 probe days, 193/200 cells match.** All 7 misses are on
    `Total Export Deliveries (Gross)`.
  - **The Gross row's rule cannot be determined.** It matches the sum of the displayed borders in 10 of
    12 cells, and the −7,970 does not. Mako has no history of it (L23-2).
- **DOP JSON** (API §5): a static 470-byte file holding only the current state.
  - `ETag` and `Last-Modified` are present. `If-None-Match` → 304 works on this IIS server, as shown
    on the HTML files (API §4.1).
  - Published at about **14:25 UTC**, **republished intraday**, and some days are never published.
  - Every value is a string. `" "` means unrestricted; free text occurs.
- **DOP history file** `/alberta/dashboard/ngtldash.csv` (API §5.3, §13a item 10):
  - 2,711 rows covering 2019-10-24 → 2026-12-15, with 25 columns. Dates are `yyyy-MM-dd`.
  - UTF-8 with a BOM, CRLF line ends. Every data field is quoted, but **the header line is not**.
  - Every intraday republication is a repeated date: 95 dates repeat, up to 14 rows on one date, and
    14 of those dates differ in content.
  - **Its text equals the JSON's (24/24, raw and canonical)** wherever both hold a version.
  - **It misses 35 calendar dates: 2 in 2020, 1 in 2022, 1 in 2025 and 31 in 2026.** That includes
    2026-12-12 and 12-13, which the JSON served. It lags the JSON by at least a day, and carries `ETag`
    and `Last-Modified`.
- **Chart CSV** (API §6, §13a items 8, 9, 16): one request returns the rolling window, today − 18
  months → 2027-10-31.
  - It is 868 rows and 27 unquoted fields, and the window bounds appear only in the filename.
    `Content-Disposition` was present on every GET.
  - The window start follows the **UTC** date (one observation).
  - **No `ETag` and no `Last-Modified`**, so a version-token key is impossible.
  - **Past rows change for up to 39 days.** Future rows change daily. One row ages out each day.
  - Actual flow for D was present on D+1 at 19:30 CST and absent at 13:25 CST (one observation). API
    §6.2's "D+2" was measured only at 05:07 reads.
  - Number formats drift between vintages (`387000` vs `387000.0`).
  - **FT-D values are whole numbers; heat values have one decimal.**
  - **The legacy already stores empty cells as NULL.**
- **Alberta has been UTC-6 year-round since 2026-11-01**, and this dev box's Windows `Mountain
  Standard Time` still says −07:00 (API §2).

---

## 3. Time

### 3.1 Alberta wall-clock stamps → Central instants (a fixed rule, never a time-zone lookup)

`asofDay` and `toleranceLastChanged` are Alberta local times with no offset. Following the CWG rule
(fixed offsets, an unrecognised case refused), `AlbertaTime` converts them with a **rule table in
code**. It never calls `TimeZoneInfo` for Alberta, because Windows' Mountain zone gets
2026-11-01 onward wrong by an hour (API §2).

| Local stamp L | Offset | Basis |
|---|---|---|
| Before 2007-03-11 02:00 | **Refused**: the unit fails | Outside the table. Only `toleranceLastChanged` could be that old (§13 item 17) |
| 2007-03-11 02:00 → 2026-03-08 02:00 | US/Canada 2007 rule: **−06:00** (MDT) from the 2nd Sunday of March 02:00 to the 1st Sunday of November 02:00; **−07:00** (MST) otherwise | API §2 table: the 2012, 2022, 2025 and 2026-07 rows |
| Spring-forward gap: 02:00–02:59 on a 2nd Sunday of March, 2007–2026 | **Refused** | Impossible stamp |
| Fall-back overlap: 01:00–01:59 on a 1st Sunday of November, 2007–2025 | The earlier instant (MDT), with a warning | Ambiguous. No stamp is expected there (they fall 08:00–17:00 local) |
| From 2026-03-08 03:00 | **−06:00 permanently** | MDT until 2026-11-01, then ABT with no fall-back (API §2, alberta.ca) |

- The 2026 boundary is seamless: MDT and ABT are both UTC-6, so 2026-11-01 itself has no gap or
  overlap.
- The instant is converted to Central with `DataLoader.Core.Dispatcher.CentralTime.ToCentral`. US
  Central's rules are unchanged, so Windows' data is correct for that zone. The result is stored as
  `DATETIMEOFFSET(0)`.
- `asofDay` carries microseconds (`10:02:27.867000`). The typed column truncates them, so the
  **published text is stored next to it** (`AsOfText`), which keeps the vendor's full-precision version
  token.
- **HTTP `Last-Modified`** on `www.tccustomerexpress.com` is real GMT. It matches the HTML's
  `<META Last-Modified>` UTC within a minute (API §2, §4.4), unlike ICE's. It is converted straight
  to Central.
- Any future change to Alberta time needs a code change. That is deliberate: a silent dependency on
  OS data is what broke here.

### 3.2 Dates

- **Gas days are `DATE`.** `data.gasDay` must be exactly `{D:yyyy-MM-dd} 08:00:00`, or the unit fails.
  `scheduledDate` is `yyyy-MM-dd`. The chart's `Gas Day` is `dd-MMM-yy`, parsed invariantly with the
  year set to **2000 + yy explicitly** (the EOX two-digit-year lesson). It must lie inside the file's
  window.
- **No gas-day instants are stored.** For reference, gas day D runs from 08:00 Alberta time on D to
  08:00 on D+1. That is 15:00 UTC under MST and 14:00 UTC under MDT before 2026-11-01, and 14:00 UTC
  year-round since [I] (API §2). No payload has hourly rows, so DST changes no row shapes.
- **`eight` is stored under D as published.** It is D+1's 08:00 nominations (API §3.2), and the HTML's
  `08:00 NOM` column for gas day D holds the same thing, so no shift is needed anywhere. The runbook
  documents it for consumers.
- **"Today" is the Central date of `StartedAtUtc`** (the platform rule). Alberta is never ahead of
  Central (equal in winter, one hour behind in summer), so no unit ever asks for a vendor-future gas
  day.

### 3.3 Sign convention (T2)

- **The flag is certain.** Gas days ≤ 2021-11-14 use the old convention (API §3.3, L23-5).
  - `arm.GdsrDay.IsLegacySignConvention` is a persisted computed column, `GasDay < '2021-11-15'`.
  - The Mako #16 and #23 tables get a real `IsLegacySignConvention` column. The merge fills it, and H4
    backfills #23's legacy rows where `ReportDate <= '2021-11-15'` (as-of = gas day + 1).
- **Values stay as published** everywhere: in `arm`, and in both Mako tables. "As published" means the
  publishing source's convention: the JSON for #16, the HTML for #23.
- **Which fields flip is per (source, field)**, in `arm.GdsrFieldSign (Source, Field, LegacySignFactor)`
  (§8.1). Source is `Json` or `Html`. −1 means the field flips at 2021-11-15, 1 means it does not, and
  NULL means it cannot be classified. One factor per field cannot serve both sources: `storageReceipts`
  flips in the HTML but not in the JSON (§13a item 2).

  | Field | `Json` | `Html` | Evidence (§13a item 2) |
  |---|---:|---:|---|
  | `empressBorder`, `mcneilBorder`, `albertaBorder`, `otherBorders`, `intraprovincial`, `totalStorageIntraprovincial`, `totalDeliveries`, `storageDeliveries`, `groundBirchEast`, `gordondaleBorder`, `netStorage` | −1 | −1 | Single-sign flips at the exact boundary; `netStorage` by identity |
  | `totalExportDeliveries` | −1 | — (no stored HTML row) | Positive on 12/12 old-era JSON days; negative on all 1,857 new days |
  | **`storageReceipts`** | **1** | **−1** | The HTML flips. The JSON is positive in both eras: 29/29 non-zero old-era JSON cells are the HTML value negated |
  | `fieldReceipts`, `totalReceipts`, `endDayLinepack`, `linepackTarget`, `linepackChange`, `linepackRateOfChange` | 1 | 1 | Positive throughout; `linepackChange` by identity; `linepackRateOfChange` statistically (73% vs 74%) |
  | `toleranceMin`, `toleranceMax` | 1 | — | Min ≤ 0 ≤ Max in both eras |
  | `willowValley`, `totalSDAccount`, `totalOBAAccount` | NULL | NULL | **Cannot classify (TC11).** `willowValley` is 0.0 on every old-era JSON day and has no HTML row before as-of 2024-07-02. SD/OBA are mixed-sign in both eras |

- **The views normalise** (§9.6) to the current convention. Each view's flip list is generated from its
  own source's factors:
  - `vendor.v_TC_Energy_Gas_Day_Summary` uses the `Json` factors;
  - `canada.V_NGTL_GP_MMCF` uses the `Html` factors.

  Inlining the list in the view is safe: no new old-convention data can ever arrive. A NULL factor is
  not normalised, and the view and runbook document that (TC11).
- **Converting the JSON into the HTML's convention**, for the derived #23 old-era rows (gas days
  2021-09-10..11-14, §9.4): a JSON value is multiplied by `Json factor × Html factor` when both are
  known. Today that is −1 only for `storageReceipts`. For a NULL factor the multiplier is 1, which the
  12 old-era days compared cell by cell support: only `storageReceipts` differed.
- **The vendor's signed `difference` values on gas day 2021-11-15** subtract the un-normalised
  old-convention day (for example `difference.volume.netStorage` = 22,968.4, §13a item 2). `difference.*`
  is stored as published in `arm` and never goes to Mako.

---

## 4. Status matrices

Quoted vendor text goes through `ErrorTextRedactor` (the platform rule; there is no secret here).
**Polly retries only 408, 502, 503, 504, per-attempt timeouts and connection resets.** It never
retries 500 (the GDSR "not yet" is a deterministic 500) or 429. Redirects are not followed
(`AllowAutoRedirect = false`).

### 4.1 GDSR JSON (`gdsr?date=D`)

| Response | Meaning | Action |
|---|---|---|
| 200, `message = "Success"`, `data.gasDay = "D 08:00:00"` | Data | Build, stage, apply |
| 200 whose `data.gasDay` ≠ the requested D | **Silent clamp** (API §3.4), or vendor drift | **Fail the unit; nothing is applied.** No retry in this run (the AGSI lesson) |
| 200 with no `data`, a missing known field, or a non-number value | Drift or truncation | Fail the unit, nothing applied |
| 200 that is empty or not JSON | An edge error page | Fail the unit. The next run retries |
| 500 containing `There isn't enough data`, **D = today − 1** | Not yet published | **0-row success** ("not yet"). The fresh key is hourly, so the next hour re-reads (§5.2) |
| 502, **D = today − 1** | Possibly the pre-publication shape (inferred, §13 item 5), or a fault | Treated as "not yet", exactly like the row above. This is safe: D is re-read hourly today, and the hot pass fails it from tomorrow if it is still missing. The fresh request does not retry 502 |
| 500 (any text) or 502, **D ≤ today − 2** | Late publication or a vendor fault. The deterministic 502s (future, malformed, pre-history) cannot occur, because the provider only asks for [2021-09-10, today − 1] | 502: retried, then fail. 500: fail. **A day still unpublished at D+2 alerts** |
| 400 / 404 | Path or parameter changed | Fail. A 404 also stops the endpoint for the rest of the run |
| 3xx | Not followed | Fail |
| 401 / 403 / 407 | Not expected (anonymous API): a WAF or proxy | **Stop the run** |
| 429 | Fair use (never observed) | **Stop the run**, no retry |
| 408 / 503 / 504, timeout, reset | Transient | Polly, then fail; the next run retries |

### 4.2 DOP JSON (`/alberta/dashboard/ngtl-dop-dashboard.json`, no `rn`: it is ignored, API §5.1)

| Response | Meaning | Action |
|---|---|---|
| 304 to `If-None-Match` | Unchanged since the newest **applied** JSON version | No DOP unit this run |
| 200 JSON object with `scheduledDate` (`yyyy-MM-dd`, within [today − 7, today + 1]) and all 24 value keys as strings | Data | Unit `dop;lm=…` (§5.3) with the held body |
| 200 missing a value key, a non-string value, or a bad or out-of-range `scheduledDate` | Drift | Fail the unit, nothing applied |
| 200 with extra keys | New fields | `dashGasDay`/`dashMessage` are stored. Others: one warning per run |
| 200 that is not JSON | Edge error page | Fail. The next run retries |
| 404 | File moved | Fail, and stop the endpoint |
| 401 / 403 / 407 / 429 | | **Stop the run** |
| 5xx / 408, timeout | Transient | Polly, then fail |

Always 200 so far: 30/30 legacy runs and every probe (API §5.4).

### 4.3 DOP history CSV (`/alberta/dashboard/ngtldash.csv`)

| Response | Meaning | Action |
|---|---|---|
| 200, UTF-8 with a BOM, CRLF line ends. The header line is **unquoted** and is the 25 expected names verbatim, including the vendor's typo `Foorhills BC`. Every data record has 25 quoted RFC 4180 fields. Dates are `yyyy-MM-dd`, and the newest date is ≥ today − 7 | Data | Stage and apply (never deletes) |
| A header mismatch, a field count ≠ 25, an unparsable date or number, or the newest date < today − 7 | Drift, or a stale file | Fail the unit, nothing applied |
| A row out of date order (2025-02-03 before 2025-02-02 today) | Vendor ordering | Accepted. Ordinals count within a date in file order, so global order does not matter |
| Others | As in §4.2 | |

The format above is verified (§13a items 10a, 10e). The parser accepts both a quoted and an
unquoted header, because the vendor already mixes the two forms in one file.

### 4.4 Chart CSV (`production/chart/csv`)

| Response | Meaning | Action |
|---|---|---|
| 200 `text/csv`. The header is the 27 names verbatim (API §6.1). Every line has exactly 27 fields. Every `Gas Day` parses and is unique, the dates are **contiguous**, min/max equal the `Content-Disposition` window, and min ≤ today − `ChartMinPastDays` (45) | Data | Stage, apply |
| Any check above fails | Malformed or drifted. A comma in a description makes a 28-field line | Fail the unit, nothing applied, no retry in this run |
| `Content-Disposition` absent or unparsable | Drift | Warning. The window is taken from the body's min/max |
| Empty body | Truncated | Retried, then fail |
| 4xx / 5xx | As in §4.1 | |

### 4.5 GDSR HTML (#23): not requested

T1 drops it, and the condition for dropping it is met (§13a item 3). Nothing reads the HTML or its
`.csv` sibling. The HTML-only `Total Export Deliveries (Gross)` row is not needed, because Mako never
held it (TC7).

---

## 5. Work units

### 5.1 Clocks and cadence

**Dispatcher cron (Central): `5,20,35,50 * * * *`**, which is 96 runs a day (TC9).
- **Why every 15 minutes:** DOP versions (T3) are visible only while they are current. The GDSR and
  chart units are keyed independently of the cadence, so a run with no due work costs one conditional
  GET (usually a 304).
- **TC9's "relax to hourly" condition is not met.** The vendor's history file misses 31 dates in
  2026, so it cannot back-stop slower polling (§13a item 10). The 15-minute cadence is permanent unless
  that changes.
- **Minutes :05/:20/:35/:50** avoid :00, when many loaders start. The :05 run lands after the daily
  11:00–11:04:30 UTC host stall on `ARMH-OPSDB01` (05:00 CST / 06:00 CDT).
- **Clocks.**
  - `ScheduleClockUtc`, in Central, decides every key token (`run=`, `slot=`) and every hour gate.
  - `StartedAtUtc`, in Central, decides "today" and every date window.
  - `DateFrom` / `DateTo` are ignored.
- **On-demand runs** behave exactly like scheduled runs: the same keys and gates.
- On the Central fall-back day, the repeated hour 01 reuses one `yyyyMMddHH` token. One fresh GDSR
  read is skipped. That is harmless.

### 5.2 GDSR (legacy #16): hourly fresh day, daily correction pass, settled zone, fill

| Tier | Gas days | Key | Cadence | "Not yet" (500/502) means |
|---|---|---|---|---|
| Fresh | D = today − 1 | `gdsr;day={yyyyMMdd};run={yyyyMMddHH}` | First run of each hour | 0-row success |
| Hot (daily pass) | today − `SettledAfterDays` < D ≤ today − 2 | `gdsr;day={yyyyMMdd};run={yyyyMMdd}` | First run of the day | Failure |
| Settled | today − `DaysBack` ≤ D ≤ today − `SettledAfterDays` | `gdsr;day={yyyyMMdd}` | Once | Failure |
| Fill (P4) | D ∈ [`GdsrHistoryStart`, today − `DaysBack`) with no completed `gdsr;day=D` key, minus `GdsrKnownMissingDays` | `gdsr;day={yyyyMMdd}` (the same settled key) | ≤ `FillMaxUnitsPerRun` (100) per run, oldest first | Failure |

**Why this shape.**
- **The fresh day changes three times on D+1** (v1, v2, v3) and is sometimes late (API §3.5, §2).
  Re-reading it hourly applies each version as it lands. The final reaches `arm` within about an hour
  of ~16:02 UTC (10:02 CST / 11:02 CDT); the legacy took until the next morning's 04:15 run.
- **The skill's hourly pattern:** one short "recent" read keyed on the hour, plus a daily correction
  pass of whole-day units. The daily pass excludes today − 1, so **no two units of one run cover the
  same day** (a test pins it).
- **A day still missing at D+2 fails the hot pass**, which reaches the failure email and the watchdog.
  The legacy turned this into a `NullReferenceException` (L16-1).
- **Correction horizon:** `DaysBack = 10` / `SettledAfterDays = 10`, explicit (skill check 0, no
  deviation).
  - The evidence would allow 2: final by D+1 ~16:02 UTC, and no change after v3 on 20 fully observed
    days (API §3.5).
  - The descriptor floors are `MinDaysBack 2` and `MinSettledAfterDays 2`, so lowering the setting can
    never freeze v1 or v2.
  - Keeping 10/10 costs 8 extra 3 KB requests a day and covers a late restatement the 29-day sample
    could not show.
- **The fill** reads the completed `gdsr;day=` keys once per run from `core.LoadLog` (the
  `EiaLoadHistory` / `GaslyticsLoadHistory` precedent). If that read fails, no fill units are built.
  - About 1,925 days at 100 per run take about 20 runs, roughly 5 h, on the first day.
  - A day the vendor never serves fails every run until it is listed in `GdsrKnownMissingDays` (support
    runbook, §10).
- **A key appears at most once per run.** The fill range ends before the settled band starts (a test
  pins it).

### 5.3 DOP JSON (legacy #24): one unit per publication (R1)

- **Enumeration** sends one GET with `If-None-Match` = `LastETag` of the newest JSON-seen version
  **in `arm`** (`arm.usp_GetDopLatestEtag`). If there is none, the GET is unconditional.
  - **304** → no unit.
  - **200** → one unit `dop;lm={Last-Modified as UTC yyyyMMddHHmmss}`, which carries the 470-byte
    body. The UTC token follows Eurostat's key precedent.
  - **No `Last-Modified`** → `dop;lm=none;run={RunId:N}`. It always runs, and the apply de-duplicates
    by content.
  - **GET failed after retries** → `dop;fetch-failed;run={RunId:N}`, which fails at once with the
    error (Eurostat's probe-failed precedent).
- **Why the ETag comes from `arm`, not from the last fetch:** a version that was fetched but never
  applied (for example, the DB was down) is fetched again by construction.
- **Distinct versions (T3):** the apply keys on `(ScheduledDate, ContentHash)` (§7.4).
  - A republication with new content becomes a new version row.
  - Identical content only moves `LastPublishedAt` forward.
  - An A → B → A sequence leaves A as the latest.
- **Coverage:** the first publication lands at about 14:25 UTC (08:25 CST / 09:25 CDT), and polling
  sees it within 15 minutes. **The polling is the primary record of versions.**
  - A version that lives less than 15 minutes is missed by polling. It is recovered only if the
    history file records it (§5.4), and the file is known to miss dates.
  - The **last** version of each day always lives until the next day's publication, so polling always
    captures it with its timestamp. That last version is what Mako needs.

### 5.4 DOP history file: partial backfill and a supplement to the polling (T3, TC4, TC5)

- **Key `dop-history;run={yyyyMMdd}`**, at the first run at or after `DopHistoryHourCentral` (11).
  - The file was last written 2026-12-15 15:01 UTC, and had not been rewritten by 2026-12-17 01:30 UTC
    (§13a item 10). Its update schedule is §13 item 10d (pending).
- **The scope is the whole file.** Each row becomes a version of its date, with its **ordinal within
  that date in file order** (1..n).
  - The apply upserts by content hash. The file's text equals the JSON's 24/24 (§13a item 10a), so a
    version seen in both hashes alike. JSON-seen versions gain `SeenInHistory = 1` and an ordinal;
    versions the polling missed are inserted as history-only (no timestamp).
  - It **never deletes**: a version `arm` holds is never removed because the file changed.
- **The first run is the DOP backfill** for 2019-10-24 → 2026-12-15, **minus the 35 dates the file
  lacks** (§13a item 10).
  - Through the merge it corrects Mako's DOP history (TC5) for every date the file holds: blanks become
    NULL plus text (L24-1), annotations come back (L24-2), and gap days the file holds are filled.
- **What stays legacy in Mako.** A `canada.TC_Energy_NGTL_E6M3` row whose `ScheduledDate` is neither in
  the file nor polled by the loader is never touched by the merge. It keeps its legacy values,
  including the L24-1 zeros.
  - That is at most those of the 35 missing dates that Mako holds: 2 in 2020, 1 in 2022, 1 in 2025 and
    31 in 2026, among them 2026-12-12 and 12-13.
  - It also covers any later date the file skips before the loader's polling starts.
  - The exact list comes out of §13 item 18 (pending). The owner decides it per TC5's "reported".
- **After cutover the file only supplements the polling.** It adds versions that lived under 15
  minutes, when it records them. Validator check 2 reports JSON-seen dates missing from the file as
  information, not as a failure (§8.5).

### 5.5 Chart CSV (legacy #25): whole window, three reads a day

- **Key `chart;slot={yyyyMMdd}-{HH}`**, where HH is the latest hour in `ChartReadHoursCentral`
  ([7, 13, 19], a design setting) at or before the slot hour. Before the first configured hour there
  is no unit. A failed read retries at the next run under the same key.
  - The chart has no `ETag` or `Last-Modified` (§13a item 16), so there is no `lm=` key. The apply
    writes only changes, so an unchanged file costs a read and nothing else.
- **Scope `[WindowFrom, open)`.** Every gas day from the file's first day onward is mirrored. **Rows
  before `WindowFrom` (aged out) are never touched** (L25-3). A gas day after `WindowTo` that is no
  longer served would be tombstoned only under the horizon guard (§7.4).
- **The "≥ 45-day hot zone" holds by construction:** every read re-applies the whole ~18-month window,
  against a measured maximum revision lag of 39 days (API §6.2). `ChartMinPastDays = 45` makes a file
  that suddenly starts later fail instead of silently shrinking the hot zone.
- **Why three reads:**
  - actual flow for D was already present on D+1 at 19:30 CST, against API §6.2's D+2 05:07 (one
    observation, §13a item 16). The 19:00 read catches it the same evening;
  - future rows change daily (API §6.2);
  - the file's intraday change times are still unmeasured; the shadow's apply counts by slot will
    show them.

  Each read is about 262 KB and 2.4 s.
- **The window start follows the UTC date** (one observation, §13a item 16), so it moves at 18:00 CST /
  19:00 CDT. The `ChartScope` checks use the file's own bounds and never a Central "today − 18 months".

### 5.6 Correction horizon and backfill (skill check 0)

| Feed | Horizon | Written reason |
|---|---|---|
| GDSR | 10/10, floors 2/2 | Default (§5.2) |
| DOP | No date window. Keys are publications (R1). History comes from the vendor file, for the dates it holds | Deviation: a current-state file cannot be re-read for a past date |
| Chart | No per-day units. Every read covers the whole window | Deviation: each day stays "hot" for ~18 months, strictly wider than 10/10 |

**Backfill (decision B).** Nothing is copied from Mako.
- GDSR: the fill to 2021-09-10 (~1,925 days, API §3.6).
- DOP: the history file, 2019-10-24 →, minus the 35 dates it lacks (§5.4).
- Chart: whatever the window serves (from 2025-06-16 on 2026-12-16).

Older history stays in Mako. The chart's JSON twin (`/production/chart?start&end`, back to
2020-05-01, API §6.3) is **not used**: it lacks outage capability, impact, description and heat
value, and Mako already holds those days.

### 5.7 Order, concurrency, run stop

- **Order:** DOP → GDSR (fresh, hot, settled, fill) → chart → DOP history. The time-sensitive DOP
  capture never waits.
- **`MaxConcurrentWorkUnits = 2`.** These are small public endpoints, so fair use applies.
- **Run stop** (units not yet started open no load-log row): 401/403/407 or 429 from either host. A
  404 stops its endpoint. Any other failure fails only its own unit.

---

## 6. Request budget

| Work | Requests/day | Bytes/day |
|---|---:|---|
| DOP conditional GET | 96, mostly 304 | ≈ 470 B per 200 |
| GDSR fresh | 24 | ≈ 77 KB |
| GDSR hot + settled | 9 | ≈ 29 KB |
| Chart | 3 | ≈ 786 KB |
| DOP history | 1 | ≈ 399 KB |
| **Total** | **≈ 133** | **≈ 1.3 MB** |
| GDSR fill (one-off) | ≈ 1,925 over ~5 h | ≈ 6 MB |
| *Legacy (API §7.2, 30 days)* | *≈ 25,400 a month (3,260 + 22,046 + 30 + 30)* | *≈ 504k staged #23 rows* |

There is no ledger (P3). All requests are anonymous. Polly's per-attempt timeout is `HttpTimeoutSeconds`.

---

## 7. Pipeline and sinks

### 7.1 Composition (`src/DataLoader.TCEnergy`)

| Piece | Role | Precedent |
|---|---|---|
| `TCEnergyModule` | `ILoaderModule`. Two named HttpClients: `aws` (API Gateway) and `web` (IIS). Each has Polly retry (§4) wrapping a per-attempt timeout, `client.Timeout = Infinite`, `AllowAutoRedirect = false`, `RemoveAllLoggers()` (house hygiene) and `User-Agent: ARM-DataLoaderPlatform` (accepted by both hosts, §13a item 12) | Eurostat; the EIA timeout lesson |
| `TCEnergyEndpoints` | Descriptors: path, columns (name, CLR/SQL type, scale, length), settle floors, empty rules | NUCORE / Hyperion |
| `TCEnergyWorkUnitProvider` | Pure: settings + both clocks + load history + the DOP probe result → units (§5) | `GaslyticsWorkUnitProvider` |
| `TCEnergyLoadHistory` | Completed `gdsr;day=` keys, read once per run. Empty on failure, which disables the fill | `EiaLoadHistory` |
| `DopProbe` | The enumeration-time conditional GET (§5.3) | `IceHeadVersionProbe` |
| `TCEnergyPipeline` | Streaming `ILoaderPipeline`: idempotency, concurrency 2, unit timeout, run stop, "not yet" outcomes | `EurostatPipeline` |
| `GdsrReader` + `GdsrRowBuilder` | §4.1, §7.3 | |
| `DopParser` (JSON and history CSV) + `DopValueGrammar` | Canonical text, unrestricted, leading number, content hash (§7.3) | new |
| `ChartReader` | Strict CSV (§4.4) | |
| `AlbertaTime` | §3.1 | new |
| `StagedScopeWriter` (Core) | Three tables: `GdsrValue`, `DopValue`, `ChartDay` | Gaslytics O1 |
| `TCEnergyLoadValidator` | Calls the bounded `arm.usp_ValidateLoad` after the run | The Criterion rule |

The Mako merges are **not** C#. They run as `core.AdditionalProcesses` steps (§9.2).

### 7.2 Read loop (one unit)

1. `BeginAsync`: a completed key skips before any request. A `fetch-failed` DOP unit fails here.
2. New `LoadToken`.
3. Fetch, or use the held DOP body. Classify per §4.
4. Parse and validate **everything** before staging (§7.3).
5. "Not yet" (GDSR fresh day only): `CompleteSuccess(0)` with the note "not yet published". Nothing is
   staged.
6. Stage, in batches of `StageBatchRows` (10,000): 1 call for GDSR and DOP JSON, ~7 for the history
   file, 1 for the chart.
7. **Apply once** (§7.4). `CompleteSuccess` with the changes only, so a run that reports 0 is healthy.
8. On failure: `TryDiscardAsync(cause)`. A horizon-guard trip keeps its stage for diagnosis.

### 7.3 Row building

- **Numbers** are parsed from the text as `decimal`, invariantly, never through `double`. They are
  **rounded half away from zero to the column scale**: 6 for GDSR, 3 for DOP and chart.
  - The GDSR JSON is a `double` rendering with noise such as `473.1000000000058` (API §3.2). The
    digits past the 6th decimal are noise, not precision (the NUCORE PSC precedent).
  - Integer-digit overflow fails the unit and names the column.
- **GDSR.**
  - Rows are the 23 `volume` keys plus the pseudo-field `linepackChange` (`data.linepackChange` in the
    `Volume` column): 24 rows a day.
  - Each row has six value columns: `Volume`, `Prorated`, `Eight`, and their three `difference`
    counterparts.
  - The 8 fields absent from `eight`/`prorated` are **NULL, never 0** (L16-2).
  - A known field missing from `volume` fails the unit. An **unknown** field is stored, warned once per
    run, and not mapped to Mako until `arm.GdsrField` knows it.
  - Header: `AsOf` and `ToleranceLastChanged` via `AlbertaTime`, with both texts kept. If the `AsOf`
    local date is outside [D+1, D+3], a warning is logged.
- **DOP grammar** (`DopValueGrammar`, tested on every example in API §5.2 and the extra values in
  §13a item 11: `"132 (unrestricted for ID1)"` → 132, not unrestricted; `"80 (100%FT 0%IT)"` → 80;
  `"70 (after ID1)"` → 70; `"partial FT"` and `"Firm only"` → NULL):
  - **Canonical text** = the raw value with U+00A0 replaced by a space, whitespace runs collapsed, and
    the result trimmed. The raw text is stored too, as published.
  - **`IsUnrestricted`** = canonical text is `''` or equals `Unrestricted` (case-insensitive). The
    vendor's own note says blank means unrestricted.
  - **CGD/NGD value** = the leading number when the canonical text is `<number>` or
    `<number> (<anything>)`.
    - `"331 (100% FT-R, 0% IT-R starting @ 17:00)"` → 331; `"130 (NEDA)"` → 130; `"75 (13:00)"` → 75.
    - `"Firm Only"` and `"0% IT"` → NULL, and they are **not** unrestricted.
  - **FT/IT percent value** = the canonical text when it is a number (`"40.1"`). The percent fields were
    numeric on 2,711/2,711 history rows, never blank or text (§13a item 11). Blank and other text are
    still handled defensively: blank → NULL and unrestricted; other text → NULL with the raw text kept,
    one warning per run, and reported by the validator.
  - **`ContentHash`** = SHA-256 over the 24 canonical texts in descriptor order, joined with U+001F.
    `dashMessage` is excluded. The JSON and history renderings of one version were equal 24/24, raw and
    canonical, so they hash alike (§13a item 10a).
  - `neda` is stored under the vendor key, with display label `OSDA` in `arm.DopArea` (L24-4).
- **Chart.**
  - The 27 headers must match verbatim.
  - An empty cell is NULL ("empty = none", API §6.1).
  - Descriptions are stored **as published**, including the leading space and the `;  ` joins.
    Trimming would make the first merge rewrite every Mako row.
  - `387000` and `387000.0` are the same value.
- **Strings:** an over-length string fails the unit and names the column. `arm` widths are ≤ Mako's:
  `varchar(150)` for labels, `nvarchar(500)` for chart descriptions (§13a item 1).

### 7.4 Apply semantics (one transaction each, `XACT_ABORT ON`, the P1 applock)

Error numbers are the `StagedScopeErrorNumbers` defaults (51600–51604), plus **51605 "older
version"** (GDSR only). 51605 is not one of the classified kinds, so the writer surfaces it as an
ordinary failure. The unit fails and its stage is discarded.

**`arm.usp_Apply_GdsrValue`**

Parameters: `@LoadToken`, `@GasDay`, `@AsOf`, `@AsOfText`, `@ToleranceLastChanged`,
`@ToleranceLastChangedText`, `@ExpectedRows`, `@MaxDeleteFraction`, `@ShrinkExempt`.

1. **Assert, or THROW 51602:** staged rows = `@ExpectedRows`; every staged `GasDay` = `@GasDay`; every
   required field in `arm.GdsrField` is staged.
2. **Version order:** THROW 51605 if `@AsOf` is older than the stored `arm.GdsrDay.AsOf`. An equal
   `AsOf` is normal. No CloudFront caching was observed (§13a item 13), so this is a cheap defence, not
   an expected path.
3. **Upsert `arm.GdsrDay`**, stamping `ModifiedAtUtc` only on a change.
4. **Mirror `arm.GdsrValue` for the day:**

   | Case | Action |
   |---|---|
   | New key | Insert |
   | Live row whose values differ | Update, stamped. "Differ" is a NULL-safe `EXCEPT` over the six value columns |
   | Live key not staged | Tombstone. This can only be an unknown field that vanished; known fields fail at step 1. `@MaxDeleteFraction` 0.1 |
   | Tombstoned key staged again | Revive |
   | Live row with identical values | Nothing |

5. Return `Inserted`, `Updated` (+1 if the day header changed), `Tombstoned`.

**`arm.usp_Apply_DopValue`** (one proc for both DOP sources)

Parameters: `@LoadToken`, `@Source` (`J` JSON / `H` history), `@ScheduledDate`, `@PublishedAt`,
`@ETag`, `@DashGasDay`, `@DashMessage` (all for J), `@WindowFrom`, `@WindowTo` (for H),
`@ExpectedRows`, `@MaxDeleteFraction`, `@ShrinkExempt`. The last two are accepted for the P1 contract
and ignored: **this apply never tombstones.**

1. **Assert, or THROW 51602.**
   - J: exactly 24 rows, one `(ScheduledDate, ContentHash)`, and its date = `@ScheduledDate`.
   - H: every `(ScheduledDate, ContentHash)` group has 24 rows, and every date is in the window.
2. **Per `(ScheduledDate, ContentHash)`:**
   - **New** → insert the `arm.DopVersion` header and its 24 `arm.DopValue` rows.
   - **Existing, J** → `LastPublishedAt = max(stored, @PublishedAt)`, `FirstPublishedAt = min(…)`,
     `LastETag`, `SeenInJson = 1`, and the `dash*` fields.
   - **Existing, H** → `SeenInHistory = 1`, and `HistoryOrdinal` = the largest staged ordinal of that
     content (its last occurrence).
   - A row is stamped only if something changed.
3. `arm.DopValue` rows of an existing hash never change, because the content is the same by
   definition.
4. Return the counts.

**`arm.usp_Apply_ChartDay`**

Parameters: `@LoadToken`, `@WindowFrom`, `@WindowTo`, `@ExpectedRows`, `@MaxDeleteFraction`,
`@ShrinkExempt`.

1. **Assert, or THROW 51602:** the staged rows are exactly one per day of [`@WindowFrom`, `@WindowTo`],
   and their count = `@ExpectedRows`.
2. **Horizon guard.** Live rows after `@WindowTo` would be tombstoned. If there are any and
   `@MaxDeleteFraction = 0`, THROW 51603: nothing changes and the stage is kept.
   - The C# passes 0 unless `ChartAllowHorizonShrink` is set, in which case it passes 1.
   - Past days can never be tombstoned: contiguity (step 1) guarantees every day in the window is
     staged.
3. **Merge over `GasDay >= @WindowFrom`:** insert; update on a NULL-safe `EXCEPT` over the 26 columns;
   tombstone after `@WindowTo` (only when allowed); revive. **Rows before `@WindowFrom` are never
   touched.**
4. Insert one `arm.ChartFileLoad` row. Return the counts.

---

## 8. Schema (`arm` in database `TCEnergy`; for DATABASE_DEVELOPER)

**Every data table (P5):**
- `IsDeleted BIT NOT NULL DEFAULT 0`.
- `ModifiedAtUtc DATETIME2(3) NOT NULL`, stamped only on a change, with `IX_<T>_ModifiedAtUtc`.
- `CreatedAtUtc DATETIME2(3) NOT NULL`.
- Key columns `NOT NULL`; a clustered PK on the natural key; no `Id`.

Vendor instants are Central `DATETIMEOFFSET(0)`. Audit stamps are UTC `DATETIME2(3)`, which is the
merge contract.

### 8.1 GDSR

| Table | Columns | Notes |
|---|---|---|
| `arm.GdsrDay` | PK `GasDay DATE`. `AsOf DATETIMEOFFSET(0)`, `AsOfText VARCHAR(32)`, `ToleranceLastChanged DATETIMEOFFSET(0)`, `ToleranceLastChangedText VARCHAR(32)` (all NOT NULL: 0 nulls in the profile, API §3.2). `IsLegacySignConvention AS CONVERT(BIT, CASE WHEN GasDay < '20211115' THEN 1 ELSE 0 END) PERSISTED` | One row per gas day |
| `arm.GdsrValue` | PK `(GasDay, Field VARCHAR(40))`. `Volume`, `Prorated`, `Eight`, `VolumeDifference`, `ProratedDifference`, `EightDifference` as `DECIMAL(19,6) NULL` | 24 rows a day, ≈ 46k at full history. **Long**, so a new vendor field (as `groundBirchEast` and `willowValley` once were) needs no DDL |
| `arm.GdsrField` | Reference, seeded by `001` with a re-runnable MERGE. PK `Field`; `Unit VARCHAR(12)` (`10^3m^3/d`, `10^3m^3`, `TJ`, `%`); `IsVolume BIT`; `IsRequired BIT`; `InEightProrated BIT`; `MakoCategory VARCHAR(150) NULL` (#16); `GpMmcfLabel VARCHAR(150) NULL` (#23); `GpMmcfScale TINYINT` (0 for MMcf, 1 for TJ); `GpMmcfFromGasDay DATE NULL`; `SortOrder` | 24 rows. The mapping strings are the verified catalog values (§13a item 1): 23 PascalCase `MakoCategory` values, and 21 `GpMmcfLabel` values with no trailing spaces. `WILLOW VALLEY INTERCONNECT` has `GpMmcfFromGasDay = 2024-07-01`, because the legacy shows 20 labels to as-of 2024-07-01 and 21 from 2024-07-02 |
| `arm.GdsrFieldSign` | Reference, seeded by `001`. PK `(Source VARCHAR(4), Field)`, Source ∈ `Json`, `Html`; `LegacySignFactor SMALLINT NULL` (−1, 1, or NULL = unclassifiable) | **One factor per (source, field)** (§3.3). `Html` rows exist only for fields with an HTML label. The values are §3.3's table (§13a item 2) |

### 8.2 DOP

| Table | Columns | Notes |
|---|---|---|
| `arm.DopVersion` | PK `(ScheduledDate DATE, ContentHash BINARY(32))`. `FirstPublishedAt`, `LastPublishedAt DATETIMEOFFSET(0) NULL`; `LastETag VARCHAR(100) NULL`; `SeenInJson BIT`, `SeenInHistory BIT`; `HistoryOrdinal SMALLINT NULL`; `DashGasDay NVARCHAR(50) NULL`; `DashMessage NVARCHAR(1000) NULL` | One row per distinct version (T3). Index `(ScheduledDate, LastPublishedAt)` |
| `arm.DopValue` | PK `(ScheduledDate, ContentHash, Area VARCHAR(12), Metric VARCHAR(8))`. `RawText NVARCHAR(200) NOT NULL`, `CanonicalText NVARCHAR(200) NOT NULL`, `Value DECIMAL(12,3) NULL`, `IsUnrestricted BIT NOT NULL` | 24 rows per version. Area ∈ `egat`, `foothillsSk`, `wgat`, `foothillsBc`, `neda`, `usjr`; Metric ∈ `CGD`, `CGDFT`, `CGDIT`, `NGD`. `NVARCHAR(200)` is enough: the longest value is 62 characters raw and 60 canonical (§13a item 11) |
| `arm.DopArea` | Reference: `Area`, `DisplayLabel` (`neda` → `OSDA`), `MakoPrefix` (`Egat`, `FoothillsSk`, `Wgat`, `FoothillsBc`, `Neda`, `Usjr`) | Seeded by `001` |

The TVP `arm.DopValue_Type` is `(ScheduledDate, ContentHash, HistoryOrdinal NULL, Area, Metric,
RawText, CanonicalText, Value, IsUnrestricted)`. JSON header values arrive as apply parameters.

### 8.3 Chart

| Table | Columns |
|---|---|
| `arm.ChartDay` | PK `GasDay DATE`. Per area — `Usjr`, `AbBc`, `Egat`, `Osda` — `…ActualFlow`, `…BaseCapability`, `…OutageCapability`, `…Impact` as `DECIMAL(19,3) NULL` (10³m³/d); `…OutageDescription NVARCHAR(500) NULL`; `…AssumedHeatValue DECIMAL(9,3) NULL` (GJ/10³m³). `AbBcFtD` and `EgatFtD` as `DECIMAL(19,3) NULL` (TJ/d). 26 vendor columns (API §6.1) |
| `arm.ChartFileLoad` | PK `LoadedAtUtc DATETIME2(3)`. `WindowFrom`, `WindowTo`, `Rows`, `Inserted`, `Updated`, `Tombstoned`, `RunId`. One row per apply |

### 8.4 Mako-shaped views (R4): the only place arm→Mako rules live

| View | Output (= the Mako table's natural key + mapped columns) | Day stamp for the merge |
|---|---|---|
| `arm.vw_Mako_GasDaySummary` | `ReportDate, [Group], Category, Value, IsLegacySignConvention` (§9.3) | `MAX(GdsrValue.ModifiedAtUtc)` of the day |
| `arm.vw_Mako_NgtlGpMmcf` | `ReportDate, VolumeSummary, ProratedNOM, ExtrapolatedVOL, [800NOM], IsLegacySignConvention` (§9.4: factor 35.30096, decimal rounding, old-era `Json → Html` sign conversion) | the same |
| `arm.vw_Mako_NgtlE6M3` | `ScheduledDate`, 24 numeric, 12 text, `PublishedAt` (§9.5): the latest version of each date | `MAX(DopVersion.ModifiedAtUtc)` of the date |
| `arm.vw_Mako_NgtlOutages` | `GasDay`, 26 columns, `IsDeleted` (§9.5) | `ChartDay.ModifiedAtUtc` |

The merge first finds touched days by **seeks on the base tables' `IX_*_ModifiedAtUtc`**, then reads
the view for those days only (a PK seek). It never scans. `arm.GdsrDay` changes (a new `AsOf` alone)
do not touch Mako, because no Mako table stores `AsOf`.

### 8.5 Supporting objects

| Object | Content |
|---|---|
| `arm.GdsrValue_Type`, `arm.DopValue_Type`, `arm.ChartDay_Type` (`002`) | Name, order and type are pinned by a test that parses `002` |
| `arm.<T>_Stage` (×3) | `LoadToken` + the TVP columns + `StagedAt`. PK `(LoadToken, natural key)` |
| `arm.usp_Stage_<T>`, `arm.usp_Apply_<T>`, `arm.usp_Discard_<T>Stage` | The P1 contract (§7.4). Stage sweeps tokens older than `StaleStageHours` |
| `arm.usp_GetDopLatestEtag` | `LastETag` of the newest JSON-seen version |
| `arm.usp_ValidateLoad` (bounded; the Criterion rule) | Checks 1–5 below, each bounded by a date window; command timeout 120 s |
| `arm.usp_ValidateIntegrity` | On demand: GDSR gaps over all history, DOP versions per date, chart contiguity over all live rows |
| `arm.usp_CompareArmToMako @Date, @TablePair` (`004`) | P9. Reads the four `vw_Mako_*` views and the four Mako tables read-only. Output shape of `usp_CompareArmToDbo`. `GasDaySummary` compares `Value` with a relative tolerance of 1e-6, because legacy values went through single precision (L16-4). The other pairs compare exactly. **`GpMmcf` adds a `DAY_BLOCK` classification** to every `VALUE_DIFF`, for gate G-T1 (§10 step 5): `VERSION` when any cell of that (as-of, column) block differs by more than 1 MMcf / 0.1 TJ, otherwise `ROUNDING` |

`arm.usp_ValidateLoad` checks:
1. **GDSR.** Every gas day in [today − 9, today − 2] has its `GdsrDay` row and every required field.
2. **DOP.**
   - The newest `ScheduledDate` is ≥ today − 1 after 12:00 Central. This is a warning: the vendor
     skips days.
   - For the last 7 dates that the history file covers, the JSON-latest version is the file's last
     ordinal. A mismatch is a finding.
   - JSON-seen versions or dates missing from the file are **reported as information**, not as a
     finding. The file is known to skip dates (§13a item 10), so only the polling is relied on. The
     counts measure §13 item 10c.
3. **Chart.**
   - The last `ChartFileLoad` is ≤ 26 h old.
   - Its whole window is live and contiguous.
   - Actual flow is present for every day in [today − 45, today − 3].
4. **Stage tokens** older than `StaleStageHours` (guard keeps reported).
5. **DOP percent fields** with unparsed text in the last 30 days (a warning).

---

## 9. Feeding Mako (decisions A, B, C; T1, T2)

### 9.1 Targets

| `arm` view | Mako table | Mako view | Step |
|---|---|---|---|
| `vw_Mako_GasDaySummary` | `vendor.TC_Energy_Gas_Day_Summary` | `vendor.v_TC_Energy_Gas_Day_Summary` | `DLP.merge_tcenergy` |
| `vw_Mako_NgtlE6M3` | `canada.TC_Energy_NGTL_E6M3` | `canada.V_TC_Energy_NGTL_Transport` | `DLP.merge_tcenergy` |
| `vw_Mako_NgtlOutages` | `canada.TC_Energy_NGTL_Outages` | `canada.V_TC_Energy_NGTL_Outages` | `DLP.merge_tcenergy` |
| `vw_Mako_NgtlGpMmcf` | `canada.NGTL_GP_MMCF` | `canada.V_NGTL_GP_MMCF` | **`DLP.merge_tcenergy_gpmmcf`** (T1) |

**Why two procs (TC12):**
- `core.AdditionalProcesses` has one `Enabled` per row, and `ProcessText` is a bare proc name with no
  parameters (Gaslytics §12a).
- #23 now switches at cutover with the others (§10 step 8), but it keeps its own step. It is the only
  target whose values come from a different source than the legacy wrote (the JSON instead of the HTML),
  and its table has a direct external reader (the WCSB dashboard, §9.7). So it can be held back, or
  rolled back, without touching #16, #24 and #25.

**In-place only (grants, §13a item 1).** `ARM\svc_WCSBDshBrd-Dev` and `ARM\svc_WCSBDshBrd-Prd` hold
`SELECT` on the **table** `canada.NGTL_GP_MMCF` and on the **view** `canada.V_TC_Energy_NGTL_Outages`.
Object grants belong to the object, so every change to those two objects must keep the object itself:
- the table changes only by `ALTER TABLE`, `UPDATE` and `INSERT`;
- the view changes only by `CREATE OR ALTER VIEW` or `sp_refreshview`;
- **never** `DROP`/`CREATE`, `sp_rename`, `SELECT INTO` or a build-and-swap.

The same rule applies to all four tables and views, because no hotfix needs anything else. The schema
`vendor` grants (`Analysts`, `Fundamentals`, `ARM\powerbi_svc` and named users) are unaffected.

### 9.2 The merge procs (P6)

**Registration.** `Mako.DLP.merge_tcenergy` is `ProcessOrder 1` and `Mako.DLP.merge_tcenergy_gpmmcf`
is `ProcessOrder 2`. Both are called with no arguments and registered with `Enabled = 0`.

**Parameters:** `@BatchDays INT = 500`, `@MaxSeconds INT = 300`, `@LookbackMinutes INT = 60`.

**Concurrency.** `sp_getapplock` on the proc's name, Session-owned, timeout 0. A second caller PRINTs
and skips.

**Parts.**
- `merge_tcenergy`, in order: DOP → Outages → GasDaySummary.
- `merge_tcenergy_gpmmcf`: one part.

**Per part:**
1. `@lo = MAX(dlp_last_update) − @LookbackMinutes` (NULL → `'1900-01-01'`).
   `@upTo = MAX(base ModifiedAtUtc)`, fixed at the start.
2. Touched days are days with a base-table stamp in (`@lo`, `@upTo`]. Walk them by the composite
   cursor `(day stamp, day)` (R2), `@BatchDays` at a time, while the elapsed time is below
   `@MaxSeconds`.
3. **One transaction per batch.** `MERGE` a target CTE **filtered to the batch's days**, so a
   `NOT MATCHED BY SOURCE` branch can never reach another day (a test pins it), `USING` the view rows
   for those days. Then `OUTPUT $action` → `conduit.usp_Log_Loader_Results 'TCEnergy', @TableName,
   @MergeResults`, and `COMMIT`.
4. **No touched days → no batch and no log row.** The steps run after every 15-minute run.

| Part | Match key | Branches |
|---|---|---|
| GasDaySummary | `(ReportDate, [Group], Category)` | `MATCHED AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.DayStamp)` → `UPDATE Value, IsLegacySignConvention`, `RecordDate = @now`, DLP columns, `IsDLP = 1`. `NOT MATCHED BY TARGET` → `INSERT`. **`NOT MATCHED BY SOURCE AND dst.Category IN (<mapped categories>)`** → `DELETE`: a pair the vendor stopped serving, or a fabricated zero that H1 missed |
| NgtlE6M3 | `ScheduledDate` | Update by the same stamp rule, insert. Never deletes |
| NgtlOutages | `GasDay` | `src.IsDeleted = 1` → `DELETE`; update by the stamp rule; insert |
| NgtlGpMmcf | `(ReportDate, VolumeSummary)` | Update by the stamp rule, insert. **Never deletes**: label equality is part of gate G-T1 instead (§10 step 5) |

**Notes.**
- **The stamp rule** is P6's "update only when changed": `arm` stamps only on a content change. A
  legacy-written row (`dlp_last_update` NULL) is stamped once at the catch-up, even when it is
  identical (the Gaslytics rule).
- **Volumes are small** (row counts from API §3.6, §5.3, §6.1):
  - steady state is a handful of days per run;
  - the catch-up at cutover is about 1,925 days × 53 rows (#16), about 2,700 DOP dates, about 870
    chart days, and about 1,925 days × 21 rows (#23).

  Each proc should finish in one run, but that is unmeasured (§13 item 14).
- **Budget:** `AdditionalProcessesTimeoutSeconds` (1800) covers the whole chain, and the two steps
  stop new batches at 300 s each.
- **A failure** surfaces as `ADDPROC_FAILED` and in the run's failure email. It never changes the
  loader's success.

### 9.3 #16 mapping (`vendor.TC_Energy_Gas_Day_Summary`)

| Mako column | Value |
|---|---|
| `ReportDate` | `GasDay`: its legacy meaning, the gas day (API §7.2) |
| `[Group]` | `Volume` / `Eight` / `Prorated`, from the arm columns of the same name. These are the exact legacy strings (§13a item 1) |
| `Category` | `arm.GdsrField.MakoCategory` |
| `Value` | `IsVolume`: `CAST(x AS FLOAT) * 35.3147` (Mcf/d, the legacy factor; TC2). Otherwise `CAST(x AS FLOAT)` (TJ, %) |
| `IsLegacySignConvention` (new) | `arm.GdsrDay.IsLegacySignConvention` |
| `RecordDate` / `API_Log_Id` / `Id` | `@now` / NULL / identity |
| `dlp_last_update` / `update_timestamp` / `IsDLP` | day stamp / `@now` / 1 |

- **A NULL block value produces no row**, so a day has 53 rows, not 69 (L16-2).
- **Not mapped:** `linepackChange`, unknown fields, and the `difference` blocks (TC7). The legacy
  table never held them.

### 9.4 #23 derived from the JSON (T1: `canada.NGTL_GP_MMCF`)

| Mako column | Value |
|---|---|
| `ReportDate` | `DATEADD(day, 1, GasDay)`: **the as-of date, keeping the legacy meaning** (API §4.1, L23-1) |
| `VolumeSummary` | `arm.GdsrField.GpMmcfLabel`: the exact legacy string. Only fields with a label, and only when `GasDay >= GpMmcfFromGasDay` |
| `ExtrapolatedVOL` | f(`Volume`) |
| `ProratedNOM` | f(`Prorated`) |
| `[800NOM]` | f(`Eight`) |
| `IsLegacySignConvention` | `arm.GdsrDay` flag |

With x the published JSON value, the derived value is computed **entirely in `DECIMAL`**, cast to
`FLOAT` only at the end:
- **Sign conversion** (gas days < 2021-11-15 only): x is multiplied by the `Json → Html` factor from
  §3.3. That is −1 for `storageReceipts` and 1 otherwise. The legacy rows the derivation replaces carry
  the HTML's published sign, and the #23 view normalises with the `Html` factors (§9.6).
- **Volumes:** `ROUND(x × 35.30096 / 1000, 0)`, half away from zero, in MMcf. **35.30096 is the factor
  the HTML actually uses** (§13a item 3); the 35.301 in its footnote is that value rounded.
  - SQL `ROUND` on a `DECIMAL` is half away from zero.
  - The product must stay `DECIMAL`, for example `CAST(x AS DECIMAL(19,6)) * CAST(35.30096 AS
    DECIMAL(9,5)) / 1000`, so that no `FLOAT` step can move a .5.
- **TJ (SD/OBA):** `ROUND(x, 1)` on the decimal value. That has 0 misses on 3,676 cells, 47 of them
  exact halves. Rounding after a `FLOAT` cast, or half-even, would miss 21.
- **NULL** when x is NULL (the 7 single-value labels, L23-3).

`Linepack Change (Last 24 hours)` comes from the `linepackChange` row at the same factor. The old-era
`Linepack Target` 520000.0 → 18,356 confirms it; 35.301 would give 18,357 (§13a item 3).

**Rows.**
- **The legacy's 21 labels only**, with the verified strings (§13a item 1). `Total Export Deliveries
  (Gross)` and the two tolerance rows are not derived (TC7).
- `WILLOW VALLEY INTERCONNECT` starts at gas day 2024-07-01 (first as-of 2024-07-02), via
  `GpMmcfFromGasDay`. Its earlier JSON values are §13 item 7 (pending; answerable from Mako #16).
- **The derivation covers as-of 2021-09-11 → today.** That includes:
  - as-of 2023-06-02, which the legacy lacks: the JSON serves gas day 2023-06-01 (§13a item 6);
  - the old-era as-of 2021-09-11..2021-11-15.
- **As-of 2019-01-01..2021-09-10 stays legacy-only** (decision B).

**Evidence that T1 is explained** (§13a item 3, full overlap, gas days 2021-11-15 → 2026-12-15):

| Rule | Volume cells that differ (of 81,502 outside version day-blocks) |
|---|---:|
| 35.301 | 535, on 17 labels |
| **35.30096** | **16** |

- **The whole population at 35.30096:** 304 of 86,214 cells differ, on 75 of 1,856 days.
  - **287 cells in 69 day-blocks are version differences.** At least one cell in each block differs by
    more than 1, and related rows move together. On those days the legacy HTML final and the legacy
    JSON final are **different report versions**, and no rule reproduces both.
  - **17 cells are ±1 in 10 day-blocks**, also on related rows. They include 2026-12-15, where #16 was
    not final.
- **The four API §4.2 probe days:** 193/200 cells match. All 7 misses are on the Gross row, which is not
  derived.
- That meets the owner's T1 condition. #23 is derived from the JSON and switches at cutover (§10 step 8)
  behind gate G-T1 (§10 step 5).

**What the derivation does to history (decision C).** On the version-difference days, the merge
replaces the legacy HTML values with the JSON final's values. Both are vendor finals, but the JSON is
read fresh by the fill, so it is the vendor's current version. The gate lists those days, and §9.9
reports them to consumers.

**The Gross row's −24 is still undetermined** (§13a item 3).
- It equals the sum of the displayed borders in 10 of 12 probe cells. −7,970 equals
  `Total NGTL Deliveries` − `Total Storage + Intraprovincial` instead.
- #16's totals carry an undisplayed delivery component that would explain it [I].
- Handling: the row is **not derived and not in Mako** (TC7, L23-2), and gate G-T1 excludes it.
  `arm` keeps the JSON's `totalExportDeliveries` as published. That is a different quantity from the
  HTML's Gross row, and the runbook says so.
- No consumer can lose it, because Mako never held it.

**Freshness.** The HTML's preliminary numbers appear at 11:35–11:45 UTC (API §4.4). JSON v1 was first
seen by 14:05 UTC, but the legacy only polled #16 at 04:xx and 08:xx Central, so its real time is
unknown. If JSON v1 is later than the HTML preliminary, the derived view gets each day's first numbers
later than it does today (§13 item 4, pending; risk).

### 9.5 #24 and #25 mappings

**#24 `canada.TC_Energy_NGTL_E6M3`**, from `arm.vw_Mako_NgtlE6M3`. The **latest version** of a date is:
- the JSON-seen version with the greatest `LastPublishedAt`, if the date has any;
- otherwise the history-only version with the greatest `HistoryOrdinal`.

Today's row therefore appears from the first publication and updates intraday. The validator's check
2 compares the two orderings (§8.5).

| Mako column | Value |
|---|---|
| `ScheduledDate` | `ScheduledDate` |
| 24 numeric columns (`EgatCGD` … `UsjrNGD`, `Neda*` = OSDA) | `CAST(Value AS FLOAT)`. **NULL when unrestricted** or not numeric (L24-1, L24-2) |
| **new** 12 `…CGDText` / `…NGDText` | `CanonicalText`. `''` means blank, which means unrestricted (TC3) |
| **new** `PublishedAt DATETIMEOFFSET(0)` | `LastPublishedAt`. NULL for history-only versions |
| `RecordDate`, `API_Log_Id`, conduit | `@now`, NULL, the house values |

**#25 `canada.TC_Energy_NGTL_Outages`**, from `arm.vw_Mako_NgtlOutages`:

| Mako column | Value |
|---|---|
| `GasDay` | `GasDay` |
| 16 volume columns (`…ActualFlow`, `…BaseCapability`, `…OutageCapability`, `…Impact` × 4 areas) | `CAST(x AS FLOAT) / 28.316846592`: MMcf/d, **the legacy factor** (correct per API L25-1; TC2) |
| `ABBCFTD`, `EGATFTD` | `CAST(x AS FLOAT)`: TJ/d, **unconverted** (L25-1) |
| 4 × `…AssumedHeatValue` | `CAST(x AS FLOAT)`: GJ/10³m³, **unconverted** (L25-1) |
| 4 × `…OutageDescription` | As published |
| An `arm` tombstone | `DELETE` (horizon shrink only) |

- The Mako column names are the verified ones: `USJR…`, `ABBC…`, `EGAT…`, `OSDA…` (§13a item 1).
- Empty cells are NULL on both sides. The legacy already maps them with `NULLIF(x, '')` (§13a item 8),
  so no zero-for-missing correction is needed here.

### 9.6 View changes (H7, H7b)

| View | Change |
|---|---|
| `vendor.v_TC_Energy_Gas_Day_Summary` | **Drop the `vendor.API_Info_Log` join.** `ReportDate` is the table's own column, equal on 128,133/128,133 rows (API §7.2). **H7:** add `WHERE IsLegacySignConvention = 0`. **H7b** (same window, §13a item 2 is closed): replace that filter with `Value * CASE WHEN IsLegacySignConvention = 1 AND Category IN (<Json flip list>) THEN -1 ELSE 1 END` |
| `canada.V_NGTL_GP_MMCF` | **Drop the join** (equal on 59,018/59,018). **H7b:** the same normalisation by `VolumeSummary`, with the **`Html` flip list**, on all three value columns |
| `canada.V_TC_Energy_NGTL_Transport` | Append the 12 text columns and `PublishedAt` **at the end** (TC3). The existing 26 columns are unchanged |
| `canada.V_TC_Energy_NGTL_Outages` | Definition unchanged; `sp_refreshview`, which keeps the WCSB dashboard's grant (§9.1) |

**The two flip lists** are generated by H7b from `arm.GdsrFieldSign`, one source each (§3.3):
- **`Json` → #16 view, 12 `Category` values:** `EmpressBorder`, `McneilBorder`, `AlbertaBorder`,
  `OtherBorders`, `Intraprovincial`, `TotalStorageIntraprovincial`, `TotalDeliveries`,
  `StorageDeliveries`, `GroundBirchEast`, `GordondaleBorder`, `NetStorage`, `TotalExportDeliveries`.
  **`StorageReceipts` is not in it.**
- **`Html` → #23 view, 12 `VolumeSummary` values:** `EMPRESS BORDER`, `MCNEILL BORDER`,
  `ALBERTA-B.C. BDR`, `*OTHER BORDERS`, `Intraprovincial`, `Total Storage + Intraprovincial`,
  `Total NGTL Deliveries`, `Total Storage Deliveries`, `GROUNDBIRCH EAST`, `GORDONDALE BORDER`,
  `**Total Net Storage`, **`Total Storage Receipts`**.
- **Unclassifiable, not normalised (TC11):** `WillowValley` / `WILLOW VALLEY INTERCONNECT` (moot: 0.0
  or absent in the old era), `TotalSDAccount` / `Total SD Account (TJ)` and `TotalOBAAccount` /
  `Total OBA Account (TJ)`. A comment in each view and the runbook says so.

**Other rules.**
- Otherwise each view keeps its columns, order and types. `Value` stays `FLOAT`; its metadata may turn
  nullable, which §13 item 15 checks against consumers.
- **Readers of the table `canada.NGTL_GP_MMCF`, including the WCSB dashboard, see published signs,
  not normalised ones.** Normalisation lives only in the view, as T2 requires.
- `CREATE OR ALTER` keeps permissions. No view reads another database. Each hotfix captures the
  current definition first, so it can be reverted verbatim. The baseline is already saved in
  `scratchpad\tcenergy-baseline\` (§13a item 1).

### 9.7 One-time Mako hotfixes (`sql/TCEnergy/hotfixes/`, except the merge procs H5/H6 in `sql/TCEnergy/005`–`006`; each starts `USE [Mako];` + `GO`)

All are owner- or DBA-run, idempotent, and refuse on an unexpected state.
- **The live catalog is verified** (§13a item 1). None of the four tables has defaults, constraints
  other than the PK, nonclustered indexes, triggers or compression, so every `ALTER` below is plain.
- The DLP columns are `dlp_last_update DATETIME2(3) NULL` (the Gaslytics §12a rounding
  reason), `update_timestamp DATETIME NOT NULL` with a default, and `IsDLP BIT NULL`, plus an index on
  `dlp_last_update`.
- **In place only (§9.1).** No script drops, renames, swaps or re-creates a table or view.
  - H3, H4 and H7 end, inside their transaction, by checking `sys.database_permissions`. Both
    `ARM\svc_WCSBDshBrd-Dev` and `-Prd` must still hold `SELECT` on `canada.NGTL_GP_MMCF` and
    `canada.V_TC_Energy_NGTL_Outages`. If not, the script THROWs and rolls back.
- **Archive first (TC8).** A row whose fabricated value is removed is first copied to
  `<table>_Removed`, in the same transaction. The archive has the table's columns plus
  `RemovedAtUtc DATETIME2(3)` and `RemovedReason VARCHAR(50)` (the Eurostat E4 precedent).
  - `vendor.TC_Energy_Gas_Day_Summary_Removed` sits in schema `vendor`, so it inherits that schema's
    `SELECT` grants (§13a item 1). That is harmless, and it is documented.
- **Run them 13:00–16:00 Central**, away from the legacy's hours: #16 at 04:xx and 08:xx, #23 at
  05/11/17/23:xx, #24 and #25 at 05:07 (API §7.2).

| Script | Table | Changes |
|---|---|---|
| **H1** `…_MakoTcEnergyGasDaySummary.sql` | `vendor.TC_Energy_Gas_Day_Summary` (128,133 rows) | (1) DLP columns + index; `IsLegacySignConvention BIT NOT NULL DEFAULT 0`; `API_Log_Id` nullable. (2) **Decision C, archive first (TC8):** the fabricated zeros, `[Group]` ∈ {`Eight`, `Prorated`} × `FieldReceipts`, `EndDayLinepack`, `LinepackRateOfChange`, `LinepackTarget`, `TotalSDAccount`, `TotalOBAAccount`, `ToleranceMin`, `ToleranceMax` (L16-2). The script refuses unless every candidate has `Value = 0` and the count is 16 × the days present: **29,712** on 2026-12-16, as verified (§13a item 1). It copies them to `vendor.TC_Energy_Gas_Day_Summary_Removed`, then deletes them. (3) `UNIQUE NONCLUSTERED` on `(ReportDate, [Group], Category)` (0 duplicates, API §3.6). The clustered PK `PK_TC_Energy_Gas_Day_Summary` is unchanged (Eurostat E6). (4) **P8:** patch `staging.usp_TC_Energy_Gas_Day_Summary_Process` to skip the 16 absent pairs, set the flag, insert with `IsDLP = 0`, and leave the DLP columns alone |
| **H2** `…_MakoTcEnergyNgtlE6M3.sql` | `canada.TC_Energy_NGTL_E6M3` (2,597) | (1) DLP columns + index; `API_Log_Id` nullable; 12 text columns (`NVARCHAR(200)`, enough per §13a item 11); `PublishedAt DATETIMEOFFSET(0) NULL`. (2) **No value change here.** The catch-up merge corrects history from the vendor file for the dates it holds (TC5). Dates in neither the file nor the polling keep their legacy values and are reported (§5.4, §13 item 18). (3) **P8:** patch `staging.usp_TC_Energy_NGTL_E6M3_Process`: blank or NBSP-only becomes NULL (not 0); a leading number is parsed; the text columns are filled; the MERGE **updates on change** (no longer insert-only); `IsDLP = 0` |
| **H3** `…_MakoTcEnergyNgtlOutages.sql` | `canada.TC_Energy_NGTL_Outages` (2,746) | (1) DLP columns + index; `API_Log_Id` nullable. (2) **Decision C, L25-1:** on **every row, 2020-04-25 →**: `ABBCFTD` and `EGATFTD` → `ROUND(x × 28.316846592, 0)` (whole numbers); the four `…AssumedHeatValue` → `ROUND(x × 28.316846592, 1)` (one decimal) (§13a item 9). Guards: it refuses if extended property `DLP_L25_1_Corrected` exists, and refuses unless every non-NULL value × 28.316846592 lies within 1e-6 of a value at that scale. That holds today on 2,746 rows × 6 columns, and proves the columns hold divided published values. It sets the property on success. (3) **P8:** patch the raw proc to divide only the 16 volume columns and set `IsDLP = 0`. Empty cells already become NULL through its `NULLIF(x, '')` (§13a item 8), so nothing else changes. (4) The grant post-check (the table is not granted; the view `canada.V_TC_Energy_NGTL_Outages` is) |
| **H4** `…_MakoTcEnergyNgtlGpMmcf.sql` | `canada.NGTL_GP_MMCF` (59,018) | **In place: this table carries the WCSB dashboard's grants.** (1) DLP columns + index; `API_Log_Id`, `ProratedNOM` and `[800NOM]` nullable (`ALTER COLUMN`); `IsLegacySignConvention BIT NOT NULL DEFAULT 0`, set to 1 where `ReportDate <= '2021-11-15'`. (2) **Decision C, L23-3, archive first (TC8):** the **7 labels** `***NGTL Field Receipts`, `End of Day Linepack`, `Linepack Change (Last 24 hours)`, `Linepack Rate of Change`, `Linepack Target`, `Total OBA Account (TJ)` and `Total SD Account (TJ)`. The script refuses unless every row of those labels has `ProratedNOM = 0 AND [800NOM] = 0` and the count is 7 × the days present: **20,342** on 2026-12-16 (§13a item 1). It copies them to `canada.NGTL_GP_MMCF_Removed`, then sets both columns to NULL. (3) **P8:** patch `staging.usp_NGTL_GP_MMCF_Process` so that an empty cell is NULL, the flag is set, it updates only when a value changed, and it writes `IsDLP = 0`. After cutover this matters only for a rollback. (4) The grant post-check |
| **H5** `sql/TCEnergy/005_MergeTCEnergyToMako.sql` | — | `DLP.merge_tcenergy`. Created after H1–H3, because it names their new columns |
| **H6** `sql/TCEnergy/006_MergeTCEnergyGpMmcfToMako.sql` | — | `DLP.merge_tcenergy_gpmmcf`. Created after H4, in the same cutover window as H5 |
| **H7** `…_MakoTcEnergyViews.sql` / **H7b** `…_MakoTcEnergySignViews.sql` | the four views | §9.6, both in the cutover window (§13a item 2 is closed). H7b is generated from `arm.GdsrFieldSign`: the `Json` list goes into the #16 view and the `Html` list into the #23 view. `CREATE OR ALTER` / `sp_refreshview` only, plus the grant post-check |
| **Later** `…_MakoTcEnergyDropLegacy.sql` | — | ≥ 30 days after cutover, drops `staging.TC_Energy_Gas_Day_Summary`, `staging.NGTL_GP_MMCF`, `staging.TC_Energy_NGTL_E6M3`, `staging.TC_Energy_NGTL_Outages` and the four raw procs. It drops the two `_Removed` archives only once the owner is satisfied. It never touches the four tables or views |

**Core:** `sql/Core/hotfixes/<date>_AddTCEnergy.sql` (`USE [DataLoaderPlatform];`) adds:
- the `core.LoaderInfo` row;
- the dispatcher schedule (`ScheduleSourceId` 2, `TaskName` NULL, cron §11);
- the two `core.AdditionalProcesses` rows (`ProcessText` bare names, `ProcessOrder` 1 and 2), both
  **`Enabled = 0`**.

### 9.8 Rollback

Because of P8, rollback is the reverse switch, per step. Each step can be rolled back alone (TC12):
- **Step 1 (#16, #24, #25):** `Enabled = 0` on step 1; `vendor.API_Info` 16, 24 and 25 back to
  `IsActive = 1`.
- **Step 2 (#23):** `Enabled = 0` on step 2; `API_Info` 23 back to `IsActive = 1`.

`sql/TCEnergy/hotfixes/2026-12-18_MakoTcEnergySwitchBack.sql` does this. Set `@RollBackMainStep` and
`@RollBackGpMmcfStep` to choose the steps (both 1 by default). It disables the step before it
re-activates the rows, and prints these notes.

The patched procs write the new shapes, so the views keep working and no schema is reverted.

What a rollback leaves behind:
- DLP-written rows stay; the legacy updates them inside its window.
- #24 is again read once a day at 05:07.
- The flagged pre-2021-11-15 #16 rows stay.
- Re-enabling resumes from `MAX(dlp_last_update)`, which the legacy procs never touch.

**Not reverted:** H1's deletion, H3's ×28.3 and H4's NULLs. They are corrections, and the patched
procs do not recreate the defects. If one ever had to be undone, the `_Removed` archives hold the
original rows (TC8).

### 9.9 Consumer-visible changes (decision C)

**`vendor.v_TC_Energy_Gas_Day_Summary`**
1. **53 rows a day instead of 69:** the fabricated zeros are gone (L16-2).
2. **Finals arrive within ~1 h of publication** (D+1 ≈ 10:00–11:00 Central) instead of the next
   morning. Today's first numbers update as v1/v2/v3 land.
3. Values come from the exact decimal. The single-precision noise is gone (≈ 1e-7 relative).
4. Gas days 2021-09-10..2021-11-14 are added and shown sign-normalised with the `Json` factors (TC6,
   H7b). `StorageReceipts` keeps its sign, and SD/OBA stay un-normalised (TC11).
5. Existing `Id`s are kept.

**`canada.V_NGTL_GP_MMCF` and its table** (all at cutover)
1. `ProratedNOM` and `[800NOM]` are NULL instead of 0 on the 7 single-value labels, across all history
   (H4; the 20,342 originals are archived).
2. Signs are normalised for as-of ≤ 2021-11-15 with the `Html` factors, including
   `Total Storage Receipts`. SD/OBA stay un-normalised (TC11).
3. **Values from as-of 2021-09-11 come from the JSON at 35.30096.**
   - They equal the legacy HTML values everywhere except the version-difference days (§9.4; at most
     the 75 days listed in §13a item 3, re-measured by gate G-T1). On those days the JSON final's
     values replace the HTML's.
4. As-of 2023-06-02 is filled.
5. Each day's first numbers may appear later than the legacy's 05:45 preliminary (§9.4). The HTML's
   preliminary values are replaced by the JSON's v1/v2/v3.
6. **Direct readers of the table** — the WCSB dashboard (`svc_WCSBDshBrd-Dev`/`-Prd`, §13a item 1):
   - they see the NULLs and the new columns (`IsLegacySignConvention` and the DLP columns);
   - they see published, not normalised, signs, as they do today.

   A `SELECT *` on the table returns more columns.

**`canada.V_TC_Energy_NGTL_Transport`**
1. **Unrestricted is NULL, not 0.** Today `EgatCGD = 0` on 2,350 of 2,597 rows and `UsjrCGD = 0` on
   2,013 (L24-1). Consumers that read 0 as "shut" now see NULL.
2. Annotated values carry their number (331) **and** the text.
3. History from 2019-10-24 is re-derived from the vendor's file **for the dates it holds**. That
   includes the 21 USJR days of L24-2, and the gaps the file holds.
   - Rows for dates the file lacks keep their legacy values, zeros included, until the owner decides
     (§5.4).
4. Today's row appears at about 08:25 CST and follows republications.
5. Text columns and `PublishedAt` are appended.

**`canada.V_TC_Energy_NGTL_Outages`** (also read by the WCSB dashboard; its grant is kept)
1. FT-D is in TJ/d (whole numbers) and the heat value in GJ/10³m³ (one decimal) across all history:
   3322, not 117.3; 38.5, not 1.36 (L25-1).
2. Window rows are refreshed three times a day instead of once.
3. Volumes and NULLs are unchanged.

**All four:** `RecordDate` and `update_timestamp` hold the merge time, and `IsDLP = 1` marks
DLP-written rows.

---

## 10. Cutover runbook

All writes to `ARMH-OPSDB01` are made by the owner, IT or the DBA (the CLAUDE.md standing rule).
Claude hands over commands and runs none. Every script is:
- parse-checked with `scripts\Test-SqlParses.ps1`;
- compile-checked on DEV under `SET NOEXEC ON`, with a positive control;
- **reviewed by a person**, because it is AI-generated.

1. **Prepare (read-only).**
   - §13a closed items 1–3, 6, 8, 9, 10a, 10e, 11–13 and 16, and saved the baseline (views, procs).
   - Still to answer before build: item 7, from Mako #16, and item 14, on DEV.
   - Generate H1–H7b and the `arm.GdsrField` / `arm.GdsrFieldSign` seeds from the verified catalog and
     §3.3's table.
   - Re-capture the grants on the day of step 6.
2. **Deploy `TCEnergy`** (IT/DBA).
   - `001` starts with `USE [master];`, creates the database with Mako's collation, then switches to
     `USE [TCEnergy];`. Then `002` → `003` → `004`.
   - Add the database to the backup plan.
3. **Secrets:** none.
4. **Release and register** (owner).
   - Commit and push `Loaders:TCEnergy`, `Watchdog:Loaders`, `RunDeadlineMinutes` and, after step 2,
     `EnabledLoaders` (§11).
   - Run `scripts\Release.ps1`, then `scripts\Generate-Launchers.ps1` for `TCEnergy.cmd`, then the Core
     hotfix. The schedule is now live, and both steps are `Enabled = 0`.
5. **Shadow for ≥ 14 days.** The first day runs the fill (~5 h), the history file and the chart. Check
   these gates daily with `arm.usp_CompareArmToMako` (read-only):
   - **GasDaySummary.** `VALUE_DIFF` only within tolerance. `MISSING_IN_ARM` only the 16 fabricated
     zeros a day. `MISSING_IN_MAKO` only 2021-09-10..2021-11-14 and days the legacy has not reached.
   - **GpMmcf: gate G-T1**, which decides #23's switch. Run it once the fill has covered every gas day
     from 2021-09-10, then daily, and finally on the switch day. **It passes only if all of these
     hold:**
     1. **Labels.** For every as-of in [2021-09-11, the last as-of whose HTML and JSON finals have both
        been read], every Mako `VolumeSummary` has a derived row: `MISSING_IN_ARM` = 0.
        `MISSING_IN_MAKO` holds only as-of 2023-06-02 and as-of dates the legacy has not yet written.
     2. **Shadow days are exact.** For every as-of inside the shadow, both legacy #23 and `arm` read the
        vendor's finals, so **0 cells may differ**, in all three columns. One difference blocks the
        switch.
     3. **History residue is classified and no worse than the §13a baseline.** Before the shadow, every
        differing cell lies in a `VERSION` day-block (some cell of the block differs by more than 1,
        §8.5) or is a `ROUNDING` ±1. The baseline was measured against the legacy JSON load, not
        `arm`'s fresh reads, so the shadow may only match or improve it:
        - differing days ≤ 75;
        - differing cells ≤ 304;
        - `ROUNDING` cells ≤ 17.
     4. **SD/OBA:** 0 differing TJ cells outside `VERSION` blocks (`ROUND(x, 1)` in `DECIMAL`).
     5. **Old era** (as-of 2021-09-11..2021-11-15): criterion 3 applies. Additionally, every label's
        sign matches the HTML's, including `Total Storage Receipts`, which proves the `Json → Html`
        conversion (§3.3). A sign mismatch blocks the switch.
     6. **The Gross row is out of scope.** It is not derived and not in Mako (TC7), and its −24 is
        still undetermined (§13a item 3), so it neither passes nor blocks the gate.
     7. **The output** is the list of `VERSION` days whose values the switch will replace (§9.9). The
        owner signs it off with the switch.

     If G-T1 fails, #16, #24 and #25 still switch at step 8. #23 stays on the legacy (`API_Info` 23
     active, step 2 `Enabled = 0`) until the owner has the failing cells explained (TC12).
   - **NgtlE6M3.** Differences only of the classes 0 ↔ NULL (L24-1) and NULL ↔ number (L24-2); the rest
     are listed for the owner. JSON-seen versions missing from the history file are counted, as
     information (§8.5).
   - **NgtlOutages.** Volumes equal within tolerance. FT-D and heat value differ by exactly
     ×28.316846592 until H3. Descriptions and NULLs are equal.
   - **Health.** No unit fails 3 runs running, and the validator is clean.
6. **Mako schema** (13:00–16:00 Central): run H1, H2, H3 and H4. Each ends with the grant post-check
   where it applies (§9.7). Confirm that the next legacy ticks of all four rows succeed: rows with
   `IsDLP = 0`, and nothing new in `vendor.API_Info_Error_Log`.
7. **Mako objects:** H5 and H6, then H7 and H7b.
8. **Switch, all four feeds** (a weekday after 11:30 Central, after the GDSR final). Two scripts in
   `sql/TCEnergy/hotfixes/`, both run with the same `@IncludeGpMmcf` (1 only **if G-T1 passed**):
   - `2026-12-18_MakoTcEnergySwitchLegacyOff.sql` sets `API_Info` 16, 24 and 25 to `IsActive = 0`, plus
     23 with `@IncludeGpMmcf = 1`. It refuses unless H1–H7b have completed;
   - `2026-12-18_MakoTcEnergySwitchDlpOn.sql` sets step 1 to `Enabled = 1` (and step 2 with
     `@IncludeGpMmcf = 1`), then runs each catch-up (1,800 s budget per proc) until it reports
     "caught up". If a budget runs out first, re-run the script.

   If G-T1 passes later, run both scripts again with `@IncludeGpMmcf = 1`.
9. **Verify.**
   - The comparison shows only classified residue. `GpMmcf` now differs only on G-T1's signed-off
     `VERSION` days, which the merge has overwritten.
   - The #16 view has yesterday's final. The #23 view has today's as-of. The #24 view has today's row.
     #25's FT-D is in TJ.
   - The WCSB dashboard's grants are intact, and the dashboard still reads both objects.
   - There is no `ADDPROC_FAILED`.
   - A consumer spot-checks.
   - List the #24 dates that neither the vendor file nor the polling covers (§5.4, §13 item 18).
10. **Rollback:** §9.8. Each step rolls back alone.
11. **Later** (≥ 30 days after step 8): run DropLegacy, and drop `arm.usp_CompareArmToMako`. The
    `API_Info` rows stay inactive, for audit.

**Support runbook** (it goes into `docs/runbooks/tcenergy.md`):

| Symptom | What to do |
|---|---|
| A GDSR hot day fails (500/502) | Late vendor publication or a fault. If the day is still unpublished at D+3, check the vendor app. For a confirmed permanent hole, add it to `GdsrKnownMissingDays` (a config release) |
| GDSR 51605 "older version" | Not expected: no caching was observed (§13a item 13). The next read retries. If it persists, look at `X-Cache` in `Log\TCEnergy.log` |
| Someone needs `Total Export Deliveries (Gross)` | It was never in Mako, and it cannot be derived (§9.4). `arm`'s `totalExportDeliveries` is the JSON quantity, which differs from the HTML row |
| Chart horizon guard (51603) | The vendor shortened the forward window. Confirm on the site, set `ChartAllowHorizonShrink: true` for one release, then set it back |
| Chart header or field-count failure | The vendor changed the CSV, or a description contains a comma. Compare with API §6.1 and update the descriptor |
| DOP percent-text warning | Review the text. Extend the grammar if it is a new pattern |
| `arm.GdsrField` mapping change | After the seed update, an owner script re-stamps the affected days' `ModifiedAtUtc`, so the merge re-derives them |

---

## 11. Settings, watchdog, dispatcher

`Loaders:TCEnergy`. Class-default lists are **empty**, because the binder appends to a pre-populated
list (the ICE lesson). Validation fails on an empty or unknown `EnabledEndpoints`, or an empty
`ChartReadHoursCentral`.

| Setting | Value | Note |
|---|---|---|
| `ConnectionString` | `Server=ARMH-OPSDB01;Database=TCEnergy;Integrated Security=SSPI;TrustServerCertificate=True;` | No secrets anywhere |
| `AwsBaseUrl` | `https://f51561ras5.execute-api.us-west-2.amazonaws.com/production/` | `gdsr`, `chart/csv` |
| `WebBaseUrl` | `https://www.tccustomerexpress.com/` | DOP JSON and history |
| `EnabledEndpoints` | `gdsr`, `dop`, `dop-history`, `chart` | |
| `DaysBack` / `SettledAfterDays` | **10 / 10 (explicit)** | GDSR descriptor floors 2/2 (§5.2) |
| `GdsrHistoryStart` | 2021-09-10 | API §3.6 |
| `FillSettledZone` / `FillMaxUnitsPerRun` | true / 100 | Design pacing |
| `GdsrKnownMissingDays` | `[]` | |
| `DopHistoryHourCentral` | 11 | §13 item 10d (pending) |
| `ChartReadHoursCentral` | [7, 13, 19] | The 19:00 read catches D+1-evening actuals (§13a item 16). Revisit with the shadow's apply counts |
| `ChartMinPastDays` / `ChartAllowHorizonShrink` | 45 / false | |
| `UserAgent` | `ARM-DataLoaderPlatform` | Accepted by both hosts (§13a item 12) |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | 60 / 3 / 5000 | Per attempt. The chart took 2.4 s |
| `MaxResponseBytes` | gdsr 256 KB, dop 64 KB, dop-history 20 MB, chart 5 MB | ≥ 20× the observed sizes |
| `MaxConcurrentWorkUnits` | 2 | |
| `WorkUnitTimeoutSeconds` | 600 | A test asserts it exceeds `(RetryCount+1) × HttpTimeoutSeconds` + backoff + `ApplyCommandTimeoutSeconds` ≈ 4 × 60 + 35 + 120 = 395 s (the EIA lesson) |
| `ApplyCommandTimeoutSeconds` / `StageBatchRows` / `StaleStageHours` | 120 / 10000 / 24 | |

**Platform settings.**
- `EnabledLoaders` gets `TCEnergy` only after step 2. Until then it is build-only.
- `Watchdog:Loaders:TCEnergy` is `{ "MaxGapHours": 2 }`. The cadence is 15 minutes, so 2 h is 8
  missed slots.
- `RunDeadlineMinutes:TCEnergy` is 30, the platform minimum (`RunDeadlineConfigTests` requires 30–10080; a run that overruns into the next 15-minute slot makes that slot skip through the overlap lock). Ordinary runs take seconds, and the first
  run (fill + history file) is §13 item 14.
- `AdditionalProcessesTimeoutSeconds` stays at the global 1800. The two steps use ≤ 300 s each.

**Dispatcher.** Cron `5,20,35,50 * * * *` (Central), `ScheduleSourceId` 2.

**`DATA_VOLUME`:** leave TCEnergy out. `RecordsProcessed` counts changes, and most runs report 0.

---

## 12. Resume-key and status-matrix check (`.claude/skills/resume-key-and-status-matrix-check`)

| Check | Result |
|---|---|
| 0. Correction horizon | **Pass.** GDSR is 10/10 explicit, with evidence floors 2/2. DOP and chart have written deviations (§5.6) |
| 1. Settled keys stable; hot keys vary at the intended cadence | **Pass.** The settled `gdsr;day=D` key is shared by the settled tier and the fill. The hot tokens `run=yyyyMMdd` and `run=yyyyMMddHH` come from `ScheduleClockUtc`. `dop;lm=` moves only on publication, and `chart;slot=` once per read hour |
| 2. Legitimate empty results succeed where required | **Pass.** "Not yet" exists only for the fresh GDSR day (500 not-enough-data, or 502), and is a 0-row success. Everywhere else an empty read fails. A DOP 304 builds no unit |
| 3. Malformed requests throw | **Pass.** The clamp (`gasDay` ≠ requested) fails. Malformed bodies fail without retry. 500 is never retried. 502 is requested only where it means a fault or "not yet" |
| 4 / 4a. Auth and key refusal | **Pass.** There is no credential. 401/403/407 and 429 stop the run and are never retried |
| 5. Provider and validator agree | **Pass**, provided the validator's windows come from the provider's helper (tested) |

**Risks if the configuration is tightened.**
- `SettledAfterDays` < 2 would freeze v1/v2. The floor prevents it.
- An hourly cron would lose versions. The history file cannot back it up: it misses dates
  (§13a item 10).
- `FillMaxUnitsPerRun = 0` disables the GDSR backfill.
- `ChartMinPastDays` < 40 lets a short file shrink the hot zone below the observed 39-day lag.

**Tests to pin.**
- **Keys and windows:** every key format byte for byte; both clocks; fresh and hot never overlap; fill
  and settled never duplicate; the fill runs oldest first and is absent when the history read fails.
- **`AlbertaTime`:** the five API §2 rows (for example `2026-12-15 10:00:55` → `16:00:55Z` →
  `10:00:55-06:00` Central); both 2026 boundaries; the gap; the overlap; the pre-2007 refusal; a
  winter-2026 stamp that Windows' Mountain zone gets wrong.
- **GDSR:** the clamp; "not yet" by tier; 502 classification by tier; float-noise rounding; the 8
  absent fields NULL; an unknown field stored and unmapped.
- **DOP:** the grammar on every API §5.2 example, the §13a item 11 values and NBSP. JSON-vs-CSV hash
  equality on the five verified fixture dates (2026-12-09 → 12-15 minus 12-12/12-13, §13a item 10a).
  The history header both unquoted (today) and quoted. The conditional GET using `arm`'s ETag;
  `lm=none`; `fetch-failed`.
- **Signs:** `arm.GdsrFieldSign` holds a `Json` and an `Html` factor per field, matching §3.3, with
  `storageReceipts` = 1 / −1. The old-era `Json → Html` conversion negates `storageReceipts` only. The
  H7b generator emits the two 12-entry lists of §9.6.
- **Chart:** the header; 27 fields; a comma in a description; the two-digit year; contiguity; the
  window from `Content-Disposition`; number drift.
- **Contracts and budgets:** the TVP contracts against `002`; the budget coupling; `arm` widths ≤ Mako
  widths.
- **SQL, rollback-only on DEV:**
  - apply guards 51602, 51603 and 51605;
  - the DOP upsert by hash and ordinal;
  - the chart apply never touching pre-window rows;
  - the merge's `NOT MATCHED BY SOURCE` confined to batch days;
  - the hotfixes' grant post-check, which rolls back when a grant is missing.
- **The T1 derivation.** `vw_Mako_NgtlGpMmcf` must reproduce, from fixtures in
  `scratchpad\probes\TCEnergy\raw\` and `…\verify-2026-12-16\`:
  - **every derived cell of the four API §4.2 probe days.** At 35.30096, 193/200 cells match, and the
    7 misses are all on the non-derived Gross row;
  - the old-era `Linepack Target` 520000.0 → 18,356;
  - **the 47 exact-half SD/OBA cells** of §13a item 3, rounded half away from zero in `DECIMAL`;
  - the 12 old-era JSON days against their HTML as-of D+1, including `Total Storage Receipts`' sign.

  A negative control must fail: 35.301, or rounding after a `FLOAT` cast, may not pass.

---

## 13. Facts to verify before build

All checks are read-only: `SELECT`s, catalog reads, or single anonymous GETs. Nothing writes to
production. **Status** records where each item stands after §13a. The design text applies every
resolved answer.

| # | Fact | Why | How | If negative / what changes | Status |
|---|---|---|---|---|---|
| 1 | **The Mako catalog** for the four tables, four views and four raw procs: types, nullability, identity, PK and index names, grants, triggers. The exact `[Group]`/`Category` strings (69 a day), the 21 `VolumeSummary` strings, which labels carry the L23-3 zeros, and the #24/#25 column names | H1–H7, the `arm.GdsrField` seed, every mapping | `sys.columns`, `sys.indexes`, `sys.identity_columns`, `sys.sql_modules`, `sys.database_permissions`, `sys.triggers`; `SELECT DISTINCT` | The hotfixes and seed adapt. If a grant sits on a table, it is preserved (in-place changes keep it) | **Resolved** (§13a item 1): 7 L23-3 labels, 20,342 rows; WCSB dashboard grants on the #23 table and the #25 view (§9.1, §9.7) |
| 2 | **Which fields flip at 2021-11-15** | T2 normalisation, H7b | `canada.NGTL_GP_MMCF` holds as-of 2019-01-01..2021-11-15 in the old convention: compare per-label sign distributions before and after. Then the JSON 2021-09-10..11-14 after the fill. For mixed-sign fields (`netStorage`, `linepackRateOfChange`, SD/OBA), check the totals-to-components identities under each convention | A field that cannot be classified keeps factor 1 and is documented (TC11). Ask TC Energy | **Resolved** (§13a item 2): factors per (source, field), §3.3. `storageReceipts` differs by source; `willowValley` and SD/OBA unclassifiable |
| 3 | **T1: the rule behind `Total NGTL Deliveries` ±1** (and the Gross row's −24), and SD/OBA `ROUND(x, 1)` | The T1 gate | The `GpMmcf` comparison over the full overlap; test each hypothesis against every day | TC1 | **Resolved** (§13a item 3): factor 35.30096; SD/OBA in `DECIMAL`; the residue is version differences (§9.4, gate G-T1). The Gross −24 is undetermined and out of scope (TC7) |
| 4 | When JSON v1 first becomes available (between 10:55 and 14:05 UTC by the legacy evidence), against the HTML preliminary at 11:35–11:45 UTC | #23 freshness after T1 | Shadow: the fresh tier's hourly outcomes, "not yet" → data | Accept, or key the fresh day per run between 10:00 and 15:00 UTC | Pending (shadow) |
| 5 | The status for D = yesterday before publication: 500 or 502 (inferred, API §3.4) | §4.1 | One GET at ~04:00 Central | None: both are already "not yet". This confirms it | Pending |
| 6 | Is the JSON served for gas day 2023-06-01? | Filling as-of 2023-06-02 | One GET | The gap stays | **Resolved** (§13a item 6): served; the gap is filled |
| 7 | JSON `willowValley` values before 2024-07-01 | `GpMmcfFromGasDay` | `SELECT` on Mako #16 (it holds JSON `WillowValley` from 2021-11-15), and on the fill for 2021-09-10..11-14 | If earlier values are non-zero, the owner decides whether to add them (default: follow the HTML era) | Pending (answerable now, §13a) |
| 8 | #25: are empty CSV cells stored as 0 or as NULL in `canada.TC_Energy_NGTL_Outages`? | Decision C | Counts of 0 vs NULL for future gas days' `…ActualFlow`, compared with the current file | If 0: the merge corrects window rows; older rows are reported | **Resolved** (§13a item 8): NULL. H3 step 3 removed |
| 9 | The published scale of FT-D and heat value | H3 rounding | The current file + the staging vintages | — | **Resolved** (§13a item 9): FT-D whole numbers, heat value 1 decimal; H3's guard holds |
| 10 | DOP history file: (a) does a JSON version's canonical text equal its CSV row's? (b) is it append-only, with stable ordinals? (c) does it record every republication the JSON shows? (d) when is it updated each day? (e) what is its date format? | T3 completeness, hash identity, `DopHistoryHourCentral` | Two vintages a day apart; validator check 2 in the shadow | (a) No: hash a stricter canonical form. (b) No: ordinal changes re-stamp dates (harmless). (c) No: keep the 15-minute cadence and document the residue. (d) Move the hour | **(a), (e) resolved** (24/24 equal; `yyyy-MM-dd`, header unquoted). **(c) answered in part**: 35 dates missing, 31 of them in 2026, so the 15-minute cadence stays (TC9). (b), (d) and the rest of (c) pending |
| 11 | DOP: the maximum text length, and whether percent fields are ever blank or text | Widths, grammar | The history file (one pass) | Widen; extend the grammar | **Resolved** (§13a item 11): 62 characters raw; percent fields always numeric |
| 12 | Does each host accept a non-browser `User-Agent`? (The probes used a browser one, API "Verification provenance") | Every request | One GET per host with the platform UA | Configure `UserAgent` | **Resolved** (§13a item 12): `ARM-DataLoaderPlatform` accepted |
| 13 | Does CloudFront cache `gdsr` responses (`X-Cache: Hit`)? | Stale versions | Two identical GETs | 51605 already guards it | **Resolved** (§13a item 13): no caching observed |
| 14 | Durations: the first run (fill + history file), and each merge proc's catch-up | `RunDeadlineMinutes`, `@MaxSeconds` | DEV | Adjust the settings. The fill is resumable anyway | Pending (DEV) |
| 15 | Consumers outside SQL of the four views (Excel, Power BI, other servers) | Decision C risk: NULLs, signs, appended columns | Query Store or an XE session (the DBA's call) | Revisit TC3, TC5, TC6 | Pending. Named in the catalog: the WCSB dashboard (the #23 table, the #25 view); `powerbi_svc`, `Analysts` and `Fundamentals` (schema `vendor`) |
| 16 | Chart: `ETag`/`Last-Modified` support; intraday change times; contiguity across the staged vintages; is `Content-Disposition` always present? | `ChartReadHoursCentral`, the guards | Staging vintages; shadow apply counts by slot | Adjust the hours. Key on `lm=` if it is supported | **Resolved** (§13a item 16): no `ETag`/`Last-Modified`, so slot keys stay; `Content-Disposition` present. Intraday change times are measured by the shadow |
| 17 | The earliest `toleranceLastChanged` across history | The start of `AlbertaTime`'s table | After the fill | Extend the table | Pending (after the fill) |
| 18 | Mako #24 dates that neither the vendor history file nor the polling holds | Residue after TC5 (§5.4) | After the catch-up | The owner decides: keep them, or apply 0 → NULL by rule | Pending (after the catch-up). At most the 35 dates the file lacks |

---

### 13a. Verified 2026-12-16

All checks were read-only and ran on 2026-12-16 (Central).
- **[V-DB]**: `SELECT`s and catalog reads on `ARMH-OPSDB01`/`Mako` (`Application Name=ClaudeRead`).
- **[V]**: 10 serial, anonymous GETs with `User-Agent: ARM-DataLoaderPlatform`, 2026-12-17 01:30–01:35 UTC
  (19:30–19:35 CST). 9 went to the API Gateway host and 1 to `www.tccustomerexpress.com`. Bodies and headers
  are in `scratchpad\probes\TCEnergy\verify-2026-12-16\`.
- **Scripts** are in `scratchpad\probes\TCEnergy\tools\`: `q_t1_overlap.sql`, `Test-T1Hypotheses.ps1`,
  `Compare-OldEraJsonToGpMmcf.ps1`, `Compare-HtmlJsonFactors.ps1`, `Analyze-DopHistory.ps1`,
  `Analyze-ChartCsv.ps1`, `Get-ProbeUA.ps1` and `Save-ModuleDefinitions.ps1`.
- **Findings that contradict this design are marked ⚠.** The design text above is unchanged.
  - **Resolved 2026-12-16:** the design text above has since been revised to match every ⚠ finding.
    The marks below are kept as the record. Item status is in the §13 table.

**Item 1: Mako catalog [V-DB]** (`sys.columns`, `sys.identity_columns`, `sys.indexes`, `sys.triggers`,
`sys.objects`, `sys.extended_properties`, `sys.partitions`, `sys.database_permissions`; aggregates on the tables)

| Table | Columns in order (NN = NOT NULL) | Identity seed/incr/**last** | Clustered PK | Rows |
|---|---|---|---|---|
| `vendor.TC_Energy_Gas_Day_Summary` | `Id int NN IDENTITY`, `API_Log_Id int NN`, `ReportDate date NN`, `RecordDate datetime NN`, `[Group] varchar(150) NN`, `Category varchar(150) NN`, `Value float NN` | 1/1/**128,198** | `PK_TC_Energy_Gas_Day_Summary (ReportDate, Group, Category, Id)` | 128,133 |
| `canada.NGTL_GP_MMCF` | `Id int NN IDENTITY`, `RecordDate datetime NN`, `API_Log_Id int NN`, `VolumeSummary varchar(150) NN`, `ProratedNOM float NN`, `ExtrapolatedVOL float NN`, `[800NOM] float NN`, `ReportDate date NN` | 1/1/**59,102** | `PK_NGTL_GP_MMCF (ReportDate, VolumeSummary)` | 59,018 |
| `canada.TC_Energy_NGTL_E6M3` | `Id int NN IDENTITY`, `RecordDate datetime NN`, `API_Log_Id int NN`, `ScheduledDate date NN`, then 24 × `float NULL`: `EgatCGD`, `EgatCGDFT`, `EgatCGDIT`, `EgatNGD`, and the same four for `FoothillsSk`, `Wgat`, `FoothillsBc`, `Neda`, `Usjr` | 1/1/**4,958** | `PK_TC_Energy_NGTL_E6M3 (ScheduledDate)` | 2,597 |
| `canada.TC_Energy_NGTL_Outages` | `Id int NN IDENTITY`, `RecordDate datetime NN`, `API_Log_Id int NN`, `GasDay date NN`, then 26 NULL columns: `USJRActualFlow`, `USJRBaseCapability`, `USJROutageCapability`, `USJRImpact`, `USJROutageDescription`, `USJRAssumedHeatValue`, `ABBCFTD`, `ABBCActualFlow`, `ABBCBaseCapability`, `ABBCOutageCapability`, `ABBCImpact`, `ABBCOutageDescription`, `ABBCAssumedHeatValue`, `EGATFTD`, `EGATActualFlow`, `EGATBaseCapability`, `EGATOutageCapability`, `EGATImpact`, `EGATOutageDescription`, `EGATAssumedHeatValue`, `OSDAActualFlow`, `OSDABaseCapability`, `OSDAOutageCapability`, `OSDAImpact`, `OSDAOutageDescription`, `OSDAAssumedHeatValue`. Descriptions are `nvarchar(500)`; all others `float` | 1/1/**2,746** | `PK_TC_Energy_NGTL_Outages (GasDay)` | 2,746 |

- **Other structure.** Every `varchar`/`nvarchar` column is `SQL_Latin1_General_CP1_CI_AS`. None of the four tables
  has defaults, CHECK/FK/UNIQUE constraints, nonclustered indexes, triggers, extended properties or compression.
- **Grants.**
  - Object level: `SELECT` on the **table** `canada.NGTL_GP_MMCF` and on the view
    `canada.V_TC_Energy_NGTL_Outages`, both to `ARM\svc_WCSBDshBrd-Dev` and `ARM\svc_WCSBDshBrd-Prd`.
  - Schema `vendor`: `SELECT` to `Analysts`, `Fundamentals`, `ARM\powerbi_svc`, `ARM\Chris.Acosta`,
    `ARM\Jonathan.Nguyen`, `ARM\Kirsten.Makowichuk` and `ARM\Reilly.Radke`; `VIEW DEFINITION` to
    `ARM\Chris.Acosta`.
  - There are no grants on schemas `canada` or `staging`, on the other two views, on the other three tables, or
    on the four procs.
  - Fixed database roles were not examined.
- **Baseline.** The current definitions of the four views and four raw procs are saved byte-exact from
  `sys.sql_modules` in `scratchpad\tcenergy-baseline\<schema>.<name>.sql` (UTF-8, no BOM, 8 files). The
  `vendor` and `GP_MMCF` views join `vendor.API_Info_Log`, as API §7.2 says. The outages proc maps empty cells
  with `NULLIF(x, '')`.
- **#16 strings.** `[Group]` takes `Volume`, `Eight` and `Prorated`. There are 23 PascalCase `Category` values:
  `AlbertaBorder`, `EmpressBorder`, `EndDayLinepack`, `FieldReceipts`, `GordondaleBorder`, `GroundBirchEast`,
  `Intraprovincial`, `LinepackRateOfChange`, `LinepackTarget`, `McneilBorder`, `NetStorage`, `OtherBorders`,
  `StorageDeliveries`, `StorageReceipts`, `ToleranceMax`, `ToleranceMin`, `TotalDeliveries`,
  `TotalExportDeliveries`, `TotalOBAAccount`, `TotalReceipts`, `TotalSDAccount`, `TotalStorageIntraprovincial`,
  `WillowValley`.
  - That is 69 rows on 1,857/1,857 gas days (2021-11-15 → 2026-12-15).
  - H1's 16 pairs (`Eight`/`Prorated` × the 8 absent fields) are 0 on every day: **29,712 rows**, as H1 expects.
- **#23 strings.** There are 21 `VolumeSummary` values, with no trailing spaces (`DATALENGTH` = length):
  `***NGTL Field Receipts`, `**Total Net Storage`, `*OTHER BORDERS`, `ALBERTA-B.C. BDR`, `EMPRESS BORDER`,
  `End of Day Linepack`, `GORDONDALE BORDER`, `GROUNDBIRCH EAST`, `Intraprovincial`,
  `Linepack Change (Last 24 hours)`, `Linepack Rate of Change`, `Linepack Target`, `MCNEILL BORDER`,
  `Total NGTL Deliveries`, `Total NGTL Receipts`, `Total OBA Account (TJ)`, `Total SD Account (TJ)`,
  `Total Storage + Intraprovincial`, `Total Storage Deliveries`, `Total Storage Receipts`,
  `WILLOW VALLEY INTERCONNECT`.
  - Days carry 20 labels up to as-of 2024-07-01 (2,008 days) and 21 from as-of 2024-07-02 (898 days).
- ⚠ **L23-3 covers 7 labels, not the 9 in API §7.3** (the two tolerance rows are never stored).
  - `***NGTL Field Receipts`, `End of Day Linepack`, `Linepack Change (Last 24 hours)`, `Linepack Rate of Change`,
    `Linepack Target`, `Total OBA Account (TJ)` and `Total SD Account (TJ)` have `ProratedNOM = 0 AND [800NOM] = 0`
    on 2,906/2,906 days. No other label is zero in both columns on every day.
  - H4's guard population is therefore **20,342 rows**.
- **#24/#25 column names**: as in the table above.

**Item 2: which fields flip at gas day 2021-11-15 [V-DB] + [V]**

How it was checked:
- Per-label sign counts in `canada.NGTL_GP_MMCF`: old = as-of ≤ 2021-11-15 (1,050 days), new = after it
  (1,856 days).
- Identities tested on every day.
- 12 old-era GDSR JSON days (7 earlier probes plus 2021-09-20, 09-30, 10-05, 10-25 and 11-05) compared cell by
  cell with as-of D+1.
- `vendor.TC_Energy_Gas_Day_Summary` holds **no** old-convention day (it starts at gas day 2021-11-15), so it
  could not be used.

The boundary is exact. For the ten single-sign labels that flip, the last old-sign value is at as-of 2021-11-15
and the first new-sign value at 2021-11-16.

| Field (HTML label) | Result | Evidence |
|---|---|---|
| `empressBorder`, `mcneilBorder`, `albertaBorder`, `otherBorders`, `intraprovincial`, `totalStorageIntraprovincial`, `totalDeliveries` | **Flips** (both sources) | HTML: positive on 1,050/1,050 old days, negative on 1,856/1,856 new. Old-era JSON cells equal the HTML's |
| `storageDeliveries` | **Flips** (both) | HTML old: 876 positive, 174 zero, none negative. New: 1,519 negative, 337 zero, none positive |
| `groundBirchEast`, `gordondaleBorder` | **Flips** (both) | HTML old: GBE 1,016 −/1 +, GD 961 −/2 +. New: GBE 1,781 +/0 −, GD 1,753 +/7 − |
| `netStorage` | **Flips** (both) | Identity `Net = Storage Receipts + Storage Deliveries` (HTML rows) holds on 1,050/1,050 old and 1,856/1,856 new days in all three columns, and both components flip |
| `totalExportDeliveries` (JSON only) | **Flips** | Positive on 12/12 old-era JSON days. Negative on 1,857/1,857 days in #16, where it equals the sum of the 5 borders on every day in each block |
| ⚠ **`storageReceipts`** | **HTML flips; JSON does not** | HTML old: 564 −, 486 zero, 0 +. HTML new: 1,161 +, 695 zero, 0 −. The JSON is positive in both eras: **29/29** non-zero old-era JSON cells (12 days) are the HTML value with the opposite sign. The old-era JSON's `netStorage` = SD − SR |
| `fieldReceipts`, `totalReceipts`, `endDayLinepack`, `linepackTarget` | **Does not flip** | Positive on every day in both eras |
| `linepackChange` (`Linepack Change (Last 24 hours)`) | **Does not flip** | Equals End of Day Linepack(D) − (D−1) on 1,048/1,049 old and 1,853/1,855 new consecutive days. The JSON equals the HTML on 12/12 old-era days |
| `linepackRateOfChange` | **Does not flip** (statistical, not an identity) | Its sign agrees with that ΔEDL on 762/1,049 old and 1,381/1,855 new days (73% vs 74%). A flip would give about 27% in the old era |
| `toleranceMin`, `toleranceMax` (JSON only) | **Does not flip** | Min ≤ 0 ≤ Max on 12/12 old-era days and on all 1,857 new days |
| `willowValley` | **Cannot classify** | No HTML row before as-of 2024-07-02, and all 12 old-era JSON days are 0.0 in every block |
| `totalSDAccount`, `totalOBAAccount` | **Cannot classify** (TC11) | Mixed sign in both eras: SD old 602 +/448 −, new 781 +/1,075 −; OBA old 590 +/460 −, new 1,341 +/515 −. No identity ties either to a flipping field |

- On gas day 2021-11-15 the vendor's signed `difference` values subtract the un-normalised old-convention day.
  For example, `difference.volume.netStorage` = 22,968.4 = 20,000.2 − (−2,968.2).
- ⚠ **One factor per field (§3.3, §8.1 `LegacySignFactor`, §9.6 H7b) cannot serve both sources.**
  - `storageReceipts` needs +1 for the JSON-fed #16 rows and −1 for the HTML-fed legacy #23 rows.
  - The JSON-derived #23 rows for gas days 2021-09-10..11-14 (§9.4) would carry the opposite sign of the legacy
    `Total Storage Receipts` rows they replace, unless the derivation negates that label for those days.

**Item 3: the T1 rule [V-DB] + [V]**

How it was checked:
- The population is every cell of the full overlap: gas days 2021-11-15 → 2026-12-15 (1,856 days; as-of
  2023-06-02 is missing from #23), every stored label and column. That is **86,214 cells**: 82,502 volume and
  3,712 TJ.
- The JSON value was recovered exactly from Mako #16: volumes as `ROUND(Value / 35.3147, 1)` (residual
  ≤ 6e-11), TJ as `ROUND(Value, 3)` (residual 0).
- The HTML value is `canada.NGTL_GP_MMCF` at as-of = gas day + 1. All rounding was done in exact decimal
  arithmetic.

⚠ **The ±1 comes from the factor, not from summing rounded components.**
- The HTML uses **35.30096** Mcf/10³m³, not the 35.301 its footnote prints.
- 35.30096 is the ideal-gas conversion from 101.325 kPa/15 °C to 14.73 psia/60 °F (computed 35.3009597).
  35.301 is that value rounded.

| Rule, on the 81,502 volume cells outside version day-blocks (defined below) | Cells that differ |
|---|---:|
| `ROUND(x × 35.301 / 1000, 0)` (§9.4 as written). The misses fall on **17 labels**, not only `Total NGTL Deliveries` (121): `Total NGTL Receipts` 123, `Total Storage + Intraprovincial` 76, `Intraprovincial` 72, `End of Day Linepack` 40, `***NGTL Field Receipts` 24, `EMPRESS BORDER` 24, `ALBERTA-B.C. BDR` 18, and so on. In 531 of the 535, the HTML is smaller in magnitude | 535 |
| **`ROUND(x × 35.30096 / 1000, 0)`, half away from zero** | **16** |
| `ROUND(x × 35.3009597 / 1000, 0)` (3 cells sit on a .5 boundary) | 19 |
| Factor 35.3009 / 35.30098 / 35.3012 / 35.3147 | 1,034 / 282 / 3,011 / 49,406 |
| At 35.301: truncate / floor / half-even / via 10⁶m³ at 1 decimal | 38,453 / 39,647 / 535 / 55,245 |

- **The whole population at 35.30096: 304 of 86,214 cells differ, on 75 of 1,856 days.**
  - **Version differences: 287 cells in 69 day-blocks** where some difference exceeds 1 (51 in the `08:00 NOM`
    block, 17 in `Extrapolated`, 1 in `Prorated`). Related rows move by the same amount (for example,
    `Intraprovincial`, `Total Storage + Intraprovincial` and `Total NGTL Deliveries` together). So on those days
    the legacy HTML final and the legacy JSON final are **different versions**, and no rounding rule reproduces
    them.
  - **17 cells are ±1, in 10 day-blocks**, also on related rows. They include 2025-04-02 and 2026-12-15. #16 is
    not final for 2026-12-15, because its last legacy read comes before v3.
  - For comparison, at 35.301: 827 cells on 514 days, 536 of them ±1 in 508 day-blocks.
- **SD/OBA: `ROUND(x, 1)` half away from zero has 0 misses** on the 3,676 TJ cells outside version day-blocks.
  - 47 of those cells are exact halves; half-even misses 21 cells, truncation 1,841.
  - The rounding must therefore be done on the decimal value, not after the `FLOAT` cast that §9.4 describes.
- **The four HTML probe days (API §4.2) at 35.30096: 193/200 cells match.** All 7 misses are on
  `Total Export Deliveries (Gross)`. On the old-era JSON days, `Linepack Target` 520000.0 → 18,356 (35.301
  gives 18,357) is explained by the same factor.
- **The Gross row's rule cannot be determined.** It is not stored (TC7) and Mako has no history of it.
  - On the four probe days it equals the sum of the five displayed (rounded) border rows in 10 of 12 cells.
  - The other 2 cells, including −7,970 (2026-03-08 prorated), equal HTML `Total NGTL Deliveries` −
    `Total Storage + Intraprovincial` instead.
  - In #16, `TotalDeliveries` ≠ `TotalExportDeliveries` + `TotalStorageIntraprovincial` on 1,396/1,857
    prorated, 1,349/1,857 `Eight` and 20/1,857 volume days, always more negative. So the totals carry a
    delivery component that no displayed row shows, and the −24 is consistent with it [I].
- ⚠ **Contradicts §2, §9.4, TC1, TC2 and the §12 fixture test.**
  - Under 35.301, `Total NGTL Deliveries` is not the only label that differs; 17 labels do. The factor explains
    the ±1.
  - At 35.30096 the residue is version differences between the two legacy loads. Accepting it is the owner's
    TC1 call.

**Item 6 [V].** `gdsr?date=2023-06-01` returns **200**, with `asofDay` `2023-06-02 10:03:14.867000`. The L23-8
gap can be derived.

**Item 8 [V] + [V-DB]: empty cells are stored as NULL, never 0.**
- The current chart file was compared with `canada.TC_Energy_NGTL_Outages` over the window:
  - empty numeric cells: 4,518 NULL in Mako, 0 zeros;
  - empty text cells: 1,633 NULL, none `''`.
- Future gas days' `…ActualFlow`: 319/319 are empty in the file and NULL in Mako, in all four areas.
- 4 past cells hold a value in the file but NULL in Mako. They are gas day 2026-12-15's actual flows, which were
  published after Mako's 05:07 read.
- H3 step (3) is therefore not needed.

**Item 9 [V] + [V-DB]: published scale of FT-D and heat value.**
- **Heat value** has one decimal (`38.5`, `39.5`, `40.5`) in the current file (867/867 rows) and in all 8
  staging vintages (8,113 rows).
- **FT-D** values are whole numbers. They are written `3322.0` in the current file and the 7 December vintages,
  but `3322` in the 2025-04-13 vintage (2,016 rows).
- **H3's guard holds at scale 1 for all six columns.** Every Mako value × 28.316846592 lies within 1e-6 of a
  one-decimal value (for FT-D, of a whole number), on 2,746 rows × 6 columns.
- Over all history, each heat-value column has 1 distinct value; FT-D has 8 (AB/BC) and 15 (EGAT).

**Items 10a, 10e, 11 [V] + [V-DB]: one download of `ngtldash.csv`** (399,213 bytes, `ETag "79ebba2ba58cdd1:0"`,
`Last-Modified: Tue, 15 Dec 2026 15:01:32 GMT`, byte-identical to the 19:31 UTC vintage)
- **10a. The JSON text equals the file's text.**
  - The legacy kept 7 JSON fetches in `staging.TC_Energy_NGTL_E6M3`: scheduled dates 2026-12-09 → 12-15, each
    the day's last version.
  - All 5 whose date is in the file equal its row **24/24, raw and canonical**. 12-14 has two identical rows,
    and both equal it.
  - ⚠ **2026-12-12 and 12-13 were served by the JSON but are absent from the file.**
- **10e. Dates are `yyyy-MM-dd`** on 2,711/2,711 rows. Other layout facts:
  - UTF-8 with a BOM, CRLF line ends, and 25 fields on every record.
  - Every data field is quoted. ⚠ **The header line is not quoted** (0/25 fields), against §4.3's "every field
    is quoted".
  - One row is out of order (2025-02-03 comes before 2025-02-02).
- **11. Text lengths and percent fields.**
  - The longest value is 62 characters raw and 60 canonical (`WGAT` CGD/NGD, `"65 (Partial FT-D Alberta BC and
    Alberta Montana Borders)"`). `NVARCHAR(200)` is enough.
  - **Percent fields are never blank and never text.** All 12 columns are numeric on 2,711/2,711 rows, with 539
    non-integer values and at most 4 characters.
  - NBSP occurs only in `OSDA Next Gas Day E6M3` (88 cells).
  - `Foothills SK` CGD/NGD are blank on every row.
  - Values not listed in API §5.2: `"132 (unrestricted for ID1)"`, `"80 (100%FT 0%IT)"`, `"70 (after ID1)"`,
    `"partial FT"`, `"Firm only"`. The §7.3 grammar covers them.
- **Bearing on #10c/#10d (still pending).**
  - **35 calendar dates are missing** between 2019-10-24 and 2026-12-15: 2 in 2020, 1 in 2022, 1 in 2025 and
    **31 in 2026**.
  - The file had not been rewritten on 12-16 by 19:30 CST.
  - So in 2026 the file is not a complete record of the JSON-served versions (TC4, TC5, TC9).

**Item 12 [V].** `ARM-DataLoaderPlatform` is accepted on both hosts: 9/9 GETs to the API Gateway host and 1/1
to `www.tccustomerexpress.com` returned 200.

**Item 13 [V]: no CloudFront caching observed.**
- Two identical `gdsr?date=2026-12-10` GETs, a second apart, were both `X-Cache: Miss from cloudfront`, with
  `Cache-Control: no-cache` and no `Age`. The bodies were byte-identical.
- Every other `gdsr` GET was a Miss as well.

**Item 16 [V]: the chart has no `ETag` and no `Last-Modified`.**
- This held on both GETs (19:25 UTC 12-16 and 01:30 UTC 12-17), so `lm=` keying is not possible.
- `Content-Disposition` was present on both.
- The window start moved from `2025_06_16` to `2025_06_17` by 01:30 UTC 12-17 (19:30 CST 12-16): it follows
  the **UTC** date. This is one observation.
- Gas day 2026-12-15's actual flow was in the file at 19:30 CST on D+1 but not at 13:25 CST. That is earlier
  than API §6.2's "D+2", which was measured only at 05:07 reads.

**Still pending (shadow run or DBA): #4, #5, #7, #10b, #10c, #10d, #14, #15, #17, #18.**
- #7 can be answered now from Mako #16 for gas days from 2021-11-15, because that table holds JSON
  `WillowValley` for every day. It was not computed here.
- #15 has two named consumers from the catalog:
  - `svc_WCSBDshBrd-Dev`/`-Prd` read the **table** `canada.NGTL_GP_MMCF`, so H4's NULLs and new columns reach
    them without any view. They also read `canada.V_TC_Energy_NGTL_Outages`.
  - `ARM\powerbi_svc`, `Analysts` and `Fundamentals` read the whole `vendor` schema.

---

## 14. Risks

- **#23's history changes on the version-difference days.** §13a found 69 day-blocks (287 cells)
  where the legacy HTML and JSON loads hold different report versions. The switch replaces those days'
  HTML values with the JSON final's. G-T1 lists them for sign-off. If the gate fails, #23 stays on the
  legacy alone (TC12).
- **The Gross row's −24 is unexplained.** It is out of scope only because Mako never held the row.
- **The DOP JSON and the GDSR JSON are undocumented app backends** (API §1). A vendor change fails
  loudly, but there is no notice.
- **A DOP version shorter than 15 minutes is at risk.** The history file records some versions without
  a timestamp, but it misses dates (31 in 2026), so such a version can be lost.
- **#24 history stays partly uncorrected.** Mako dates that neither the file nor the polling covers keep
  their L24-1 zeros (§5.4).
- **Sign normalisation changes historical signs** that #23's view consumers have seen since 2019.
  Table readers (the WCSB dashboard) keep seeing published signs.
- **#24 NULLs** change numeric filters and sums for every consumer that read 0.
- **A hotfix that broke the WCSB dashboard's grants would cut it off.** The in-place rule and the
  grant post-checks guard against it (§9.7).
- **The derived #23 may get each day's first numbers later** than the HTML preliminary (§13 item 4).
- **Alberta time is hard-coded.** A future provincial change needs a release, by design (§3.1).
- **96 runs a day** add rows to `core.LoaderRun` and its summary.
- **Data lives in two places**, `TCEnergy` and Mako, as for every loader.

## 15. Deliverables by stage

- **DATABASE_DEVELOPER:**
  - `sql/TCEnergy/001_CreateTCEnergyDatabase.sql`: line 1 `USE [master];`, then `USE [TCEnergy];` for
    the objects and the `GdsrField`/`GdsrFieldSign`/`DopArea` seeds;
  - `002_CreateTCEnergyTvpTypes.sql`, `003_CreateTCEnergyProcedures.sql` (including the
    `vw_Mako_*` views), `004_CreateTCEnergyComparison.sql`;
  - `999_DropTCEnergyObjects.sql`, which drops `arm` objects only;
  - `sql/TCEnergy/005_MergeTCEnergyToMako.sql` and `006_MergeTCEnergyGpMmcfToMako.sql` (H5, H6, the
    merge procs, each `USE [Mako];`; run at the cutover, not with 001–004);
  - `sql/TCEnergy/hotfixes/`: H1–H4, H7, H7b and DropLegacy, each starting `USE [Mako];`. They change
    objects in place only, archive before removing (TC8), and run the grant post-check (§9.7);
  - `sql/Core/hotfixes/<date>_AddTCEnergy.sql`, starting `USE [DataLoaderPlatform];`;
  - every `IF`/`SELECT` laid out per `sql-formatting`; every script parse-checked.
- **CODER:**
  - `src/DataLoader.TCEnergy/`;
  - the `appsettings.json` entries, outside `EnabledLoaders`;
  - `tests/DataLoader.TCEnergy.Tests/` (§12);
  - `docs/runbooks/tcenergy.md`, per the org README/RUNBOOK rule: ownership, environments, data, a
    diagram (vendor → `arm` → `vw_Mako_*` → two merge steps → four Mako tables → four views), §10
    and the support runbook.
- **CODE_TESTER:** module tests. Core is unchanged.
- **DATA_QUALITY_VALIDATOR:** only after step 2. TCEnergy is build-only until then.

---

## 16. Open decisions (owner)

**All twelve were accepted by the owner on 2026-12-16.** TC8 was changed to archive first; the
others stand as proposed.

| # | Decision | Proposed default |
|---|---|---|
| TC1 | T1 if the ±1 on `Total NGTL Deliveries` cannot be explained | **Revised 2026-12-16; the condition is met** (§13a item 3). The ±1 is the factor: the HTML uses 35.30096. The remaining differences are version differences between the two legacy loads. **#23 is derived from the JSON and switches at cutover with the others** (§10 step 8), behind gate G-T1 (§10 step 5): labels complete; shadow days exact; history residue only in `VERSION`/±1 blocks and within the §13a baseline (≤ 75 days, ≤ 304 cells, ≤ 17 ±1); SD/OBA exact; old-era signs match. The Gross row's −24 stays undetermined and outside the gate (TC7). If G-T1 fails, #23 alone stays on the legacy (TC12) |
| TC2 | Volume factors in Mako | Keep the legacy factors: ×35.3147 for #16 (Mcf) and ÷28.316846592 for #25 volumes (MMcf), which are what consumers have. **Revised 2026-12-16:** #23 uses **35.30096**, the factor the HTML actually uses (§13a item 3). 35.301 is that value rounded and misses 535 cells, so #23 does not use it. Alternative for #16 and #25: 35.30096 there too (≈ −0.04%) |
| TC3 | #24 representation of "unrestricted" and annotations | Numeric NULL, plus 12 text columns and `PublishedAt` on the table, **appended to the view** |
| TC4 | Read the vendor's DOP history file | Yes, daily: T3 completeness, plus the exact L24-1/L24-2 correction from 2019-10-24. **Partial (§13a item 10):** the file misses 35 dates, 31 of them in 2026, so it supplements the 15-minute polling and does not replace it (§5.4) |
| TC5 | Correct Mako's DOP history from that file (decision C) | Yes, through the merge. Dates the file lacks keep their legacy values and are reported. **Partial (§13a item 10):** at most the 35 missing dates stay legacy, L24-1 zeros included (§5.4, §13 item 18) |
| TC6 | Add the 2021-09-10..2021-11-14 gas days (old convention) to the #16 table | Yes, flagged. The view hides them until H7b normalises them |
| TC7 | Add `Total Export Deliveries (Gross)`, the tolerance rows, `linepackChange` or `difference.*` to Mako | No: never there, and the Gross value is not reproducible from the JSON. All are kept in `arm` |
| TC8 | Fabricated zeros | **Decided (owner, 2026-12-16): archive first.** Copy the affected rows to `<table>_Removed` (as Gaslytics and Eurostat E4 do), then delete them (#16) or set them to NULL (#23) in place, guarded as all exactly 0 |
| TC9 | Cadence | `5,20,35,50 * * * *`. Relax to hourly if §13 item 10c shows the history file records every version. **Resolved (§13a item 10): the file does not record every date, so the 15-minute polling stays** |
| TC10 | Chart forward-horizon shrink | Fail loudly. Allow it for one release with `ChartAllowHorizonShrink` |
| TC11 | Mixed-sign fields whose flip cannot be classified | Leave them un-normalised and documented in the view and the runbook. **Applies to (§13a item 2):** `willowValley`, `totalSDAccount`, `totalOBAAccount` |
| TC12 | Two merge steps (#23 separate) | Yes. #23 now switches at cutover, but keeps its own step for a separate hold or rollback (§9.1) |

**Raised by the 2026-12-16 revision. Accepted by the owner on 2026-12-17 as proposed:**

| # | Decision | Decided |
|---|---|---|
| TC13 | On #23's version-difference days (about 69 day-blocks / 287 cells by §13a; the final list is G-T1's output), which value does history keep? | **Decided (owner, 2026-12-17): the JSON final** (decision C, derived per T1). The merge overwrites those legacy HTML cells, and the owner signs off G-T1's list at the switch. Rejected alternative: freeze the legacy values for as-of dates before cutover with an exclusion list in `arm.vw_Mako_NgtlGpMmcf`. That would leave #23 permanently unequal to #16 on those days |
