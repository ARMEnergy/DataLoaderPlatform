# SoCalGas (Southern California Gas Envoy) loader: API field reference

Two public pages on SoCalGas's **Envoy** electronic bulletin board:

1. **Daily Operations**: system receipts, deliveries, storage and balancing for one gas day, five
   columns (Actual D-1, Estimate D, Forecast D+1..D+3).
2. **Maintenance Impact ledger**: firm operating capacity and capacity reductions per receipt
   point, zone and storage, per flow day, with the individual maintenance events behind each
   reduction.

This doc replaces rows **3, 6 and 7** of the legacy `etl-tools\API_Loader` (`Mako.vendor.API_Info`).
The target is a new database **`SoCalGas`**, schema `arm`. IT has not created it yet. This is the
stage-1 (API documentation) gate: no DDL and no module structure here.

- **Verified**: observed live on 2026-12-16 (about 70 cookie-less `curl` GETs at 2 s spacing), or
  read from `ARMH-OPSDB01` with read-only `SELECT`s. Each section says which.
- **Reconstructed**: read from the legacy source (`C:\Users\yaroslav.chekhuta\MyProjects\etl-tools\API_Loader`)
  or inferred. These are marked *(reconstructed)* or *(inferred)*.
- Raw probe bodies are in `scratchpad\probes\SoCalGas\raw\` and the probe parsers are in
  `scratchpad\probes\SoCalGas\tools\` (both gitignored).

## Verification provenance

| Item | Status |
|---|---|
| Daily Operations structure, all 28 rows × 5 columns, cell attributes, number format | **Verified**: 45 distinct pages parsed (11/01/2023 … 12/16/2026, including DST days 03/10/2024, 11/03/2024, 03/09/2025, 11/02/2025, 03/08/2026, 11/01/2026) |
| Daily Operations status matrix (no data, too old, malformed, no parameter) | **Verified** live |
| Daily Operations archive floor (11/01/2023 today) and that it rolls | **Verified** floor today. That it rolls is **inferred** from the legacy backfill: on 2023-11-24 it fetched pages back to 10/01/2020 |
| Daily Operations intra-day update cadence | **Verified** from 4,027 legacy hourly vintages, plus the `Last updated` stamp on 45 pages |
| Final page differs from every legacy vintage | **Verified**: 30 of 30 days (11/16 … 12/15/2026) |
| Maintenance ledger structure, embedded event detail, arithmetic invariants | **Verified**: 4 samples (default view, 12/01–12/10/2026, 01/01–01/03/2015, 03/01–06/30/2027): 5,260 reduction entries and 2,700 cells checked |
| Maintenance `fromDate`/`toDate`/`point_type` query parameters | **Verified** live. The legacy never sends them |
| Maintenance revision behaviour | **Verified** from 107 legacy daily vintages (2026-09-01 … 12-16) plus a re-read of 12/01–12/10 |
| Units | **Verified** from on-page labels. The column header says `(Dth)` even on rows whose own label says `(MCF)` or `(° F)` |
| CSV/Excel/PDF export, the Archive page (1998+) | **Not exercised**. Both are POST/AJAX; see Open questions |

---

## Shared facts (both endpoints)

- **Host:** `https://www.socalgas-envoy.com`. No authentication and no API key. A plain `GET`
  works. The server sets `SESSION` and `TS01087c2d` cookies, but no request needs them: every
  probe was a fresh, cookie-less request.
- **Everything answers HTTP 200.** That includes no data, a date before the archive floor, a
  malformed date and a reversed range. Each error is an HTML page with a `[msg:NNNN]` code in its
  text. **The status code says nothing about the outcome; read the body.** (Verified.)
- **Time zone:** every timestamp is Pacific wall clock, labelled **`PCT`** in both PST and PDT
  (`Last updated: 11/01/2026 08:20 PM PCT` is PST; `06/01/2026 08:17 PM PCT` is PDT). The
  label never says which offset applies. (Verified.)
- **Encoding:** Daily Operations is `text/html;charset=UTF-8`. The Maintenance ledger is
  `text/html;charset=ISO-8859-4`. Decode each with its declared charset: the `°` in
  `Composite Weighted Average Temperature (° F)` survives only if you do. (Verified.)
- **Rate limits:** none published. About 70 requests at 2 s spacing drew no throttling.

---

## 1. Daily Operations

### 1.1 Request

```
GET https://www.socalgas-envoy.com/Public/ViewExternalDailyOperations.getDailyOperation?estimateDate=MM/dd/yyyy
```

| Parameter | Required | Format | Meaning |
|---|---|---|---|
| `estimateDate` | no | `MM/dd/yyyy`, zero-padded (the legacy sends this). Other forms were not tried. | The **gas day E** the page is centred on. Omitted, the server returns the **latest published** page, which is not necessarily today (see 1.3). |

The response is a full HTML page of about 57 KB. The data is the **only** `<table>` on the page,
`table#ledger_table`. No paging; one page is one gas day.

### 1.2 Status matrix (all verified 2026-12-16)

| Request | HTTP | Body | Meaning | Correct handling |
|---|---|---|---|---|
| Published date (11/01/2023 … today) | 200 | ~57 KB, `table#ledger_table` with 28 data rows | Data | Parse |
| No `estimateDate` | 200 | Same layout, for the **latest published** gas day | Latest page | Read the date from `hiddenEstimateDate`, **never** from the clock |
| Today+1 or later (12/17/2026, 12/20/2026, 12/31/2027) | 200 | ~2.9 KB, no table, `There is no data available for this date [msg:6006] [12/17/2026]` | Legitimate empty: not published yet | Empty read, retry later |
| Before the floor (10/31/2023, 01/01/2021, 09/30/2020, 01/01/2015) | 200 | ~2.9 KB, `Estimate Date cannot be earlier than 11/01/2023 [msg:24526]` | Outside the online archive | Not an error for a backfill, but fail loudly if it appears inside the normal window |
| Malformed (`abc`, `2026-12-15`, `13/45/2026`) | 200 | ~2.9 KB, `Invalid estimate date <x>. Date must be in mm/dd/yyyy format. [msg:6007]` | Request bug | Fail the unit, do not retry |
| Network faults (legacy evidence) | n/a | `No such host is known` (2025-11-05), `The SSL connection could not be established` (2026-04-18, 2025-04-07, 2026-06-29) | Transient | Retry |

⚠ **Silent if you get it wrong:** the three error pages are 200s. A parser that looks only for
`<table` sees "no table" and must then decide. The legacy handles exactly one of the three:
msg:6006, by a substring check. For msg:24526 and msg:6007,
`result.Substring(result.IndexOf("<table") …)` throws on index −1. The fetch is then logged as a
generic error and retried every 2 hours *(reconstructed from `DataHelper.GetData_HTML_1`)*.

### 1.3 Page-level fields

| Field | Where | Type | Example | Notes |
|---|---|---|---|---|
| `LastUpdated` | `div.last-updated` text: `Last updated: MM/dd/yyyy hh:mm AM/PM PCT` | Pacific local datetime, minute precision | `12/15/2026 08:19 PM PCT` | When the vendor last republished this gas day's page. **Not a reliable change token**: see 1.7 |
| `EstimateDate` | `<input type="hidden" name="hiddenEstimateDate" value="…">`, also `input#estimateDate` | date `MM/dd/yyyy` | `12/16/2026` | The page's gas day E. **Authoritative**: use this, not the request or the clock |
| Column header × 5 | `thead tr.header_row th` 2..6: `<Label> (Dth)<br>MM/dd/yyyy` | label + date | `Actual (Dth)<br>12/15/2026` | Labels are always `Actual`, `Estimate`, `Forecast`, `Forecast`, `Forecast`. Dates are always E−1, E, E+1, E+2, E+3 (verified on all 45 pages) |
| Section rows | `tr.group_row th` text | string | `Receipts`, `Deliveries`, `Balancing` | Three section headers |
| Footer | last `<tr>`, `td colspan="6"` | string | `Figures shown are from daily field checks, pipeline pack and draft, and other estimates` | Constant |

### 1.4 Cell-level fields (every value cell)

Each data row (`tr.even_row` or `tr.total_row`) has one label cell and five value cells. Every
value cell carries **machine-readable attributes**. The legacy ignores them all and parses the
display text instead. (Verified on all 45 distinct pages: 46 fetches, 6,440 cells.)

| Field | Source | Type | Null? | Example | Notes |
|---|---|---|---|---|---|
| `RowId` | label `td@id` | varchar(40) | no | `LINE85`, `S_pge`, `UGS_INV` | Stable machine id for the row. Case is mixed (`S_pge`, `tsso`) |
| `RowLabel` | label `td` text with `&nbsp;` trimmed | nvarchar(100) | no | `CP - Line 85` | Display label. Stable over the 45 pages, but the legacy keys on it |
| `Section` | preceding `tr.group_row` | varchar(20) | no | `Receipts` | The page's own grouping. The legacy overrides it for 4 rows (see 1.5) |
| `RowClass` | `tr@class` | `even_row` or `total_row` | no | `total_row` | `total_row` on `TOT_RECPTS`, `total_deliveries`, `UGS_INV` |
| `CellId` | value `td@id` | varchar(48) | no | `LINE85_dbf1` | `RowId` + `_` + `ColumnRole` |
| `ColumnRole` | `td@groupType` | `daf`, `dof`, `dbf`, `dbf1`, `dbf2` | no | `dof` | Fixed day offset from E: `daf`=−1 (Actual), `dof`=0 (Estimate), `dbf`=+1, `dbf1`=+2, `dbf2`=+3 (Forecast). Verified on all 6,440 cells |
| `ColumnDate` | header date for the column | date | no | `12/17/2026` | Always `EstimateDate + offset(ColumnRole)` |
| `ColumnLabel` | header text before `<br>` | varchar(20) | no | `Forecast (Dth)` | Carries `(Dth)` even for MCF and °F rows |
| `GroupAttr` | `td@group` | varchar(40) | no | `receipts`, `deliveries`, `netinjections`, `injectionCapacity`, `storage_activity`, `     Balancing` (sic: 5 leading spaces), `txnFuelUse`, `compWgtAvTemp` | Vendor's machine group. `max_wc` (Withdrawal Capacity) also carries `injectionCapacity` |
| `Description` | `td@description` | nvarchar(150) | no | `CP - Line 85 (Forecast)` | Label + role, redundant |
| `RealValue` | `td@realValue` | signed integer as text, or empty | **yes** (empty) | `-279000` | **The value to store.** No separators, minus sign for negatives. Equals the display text on all 6,440 cells |
| `DisplayValue` | `td` text with `&nbsp;` trimmed | text | yes | `(279,000)` | Thousands separators; negatives in parentheses. Empty when `RealValue` is empty |
| `Subtotal` | `td@subtotal` | `true` or `false` | no | `true` | `true` on `TOT_RECPTS`, `total_deliveries`, `UGS_INV` |

All `RealValue`s seen are integers. The temperature row is whole degrees °F (`61`).

### 1.5 Row catalogue (all 28 rows: verified, identical on all 45 pages)

| # | RowId | RowLabel | Section | GroupAttr | Unit (inferred from label) | Blank columns | Legacy `GroupName` |
|---|---|---|---|---|---|---|---|
| 1 | `LINE85` | CP - Line 85 | Receipts | receipts | Dth/d | — | Receipts |
| 2 | `COASTAL` | CP - North Coastal | Receipts | receipts | Dth/d | — | Receipts |
| 3 | `CPNORTH` | CP - North Desert | Receipts | receipts | Dth/d | — | Receipts |
| 4 | `OTHERS` | CP - Others | Receipts | receipts | Dth/d | — | Receipts |
| 5 | `CPSOUTH` | CP - South Desert | Receipts | receipts | Dth/d | — | Receipts |
| 6 | `CPWR` | CP - Wheeler Ridge | Receipts | receipts | Dth/d | — | Receipts |
| 7 | `S_EPEHR` | El Paso - Ehrenberg | Receipts | receipts | Dth/d | — | Receipts |
| 8 | `S_EPTOP` | El Paso - Topock | Receipts | receipts | Dth/d | — | Receipts |
| 9 | `S_OXYR` | Elk Hills - Wheeler Ridge | Receipts | receipts | Dth/d | — | Receipts |
| 10 | `S_KMKJ` | Kern River/Mojave - Kramer Junction | Receipts | receipts | Dth/d | — | Receipts |
| 11 | `S_KMWR` | Kern River/Mojave - Wheeler Ridge | Receipts | receipts | Dth/d | — | Receipts |
| 12 | `S_NBPBLY` | North Baja - Blythe | Receipts | receipts | Dth/d | — | Receipts |
| 13 | `S_pge` | PG & E - Wheeler Ridge | Receipts | receipts | Dth/d | — | Receipts |
| 14 | `S_TGNOTAY` | TGN - Otay Mesa | Receipts | receipts | Dth/d | — | Receipts |
| 15 | `S_TWNND` | Transwestern - North Needles | Receipts | receipts | Dth/d | — | Receipts |
| 16 | `S_TWTOP` | Transwestern - Topock | Receipts | receipts | Dth/d | — | Receipts |
| 17 | `TOT_RECPTS` | Total Receipts | Receipts | receipts | Dth/d | — | Receipts |
| 18 | `tsso` | System Sendout | Deliveries | deliveries | Dth/d | — | Deliveries |
| 19 | `total_deliveries` | Total Deliveries | Deliveries | deliveries | Dth/d | — | Deliveries |
| 20 | `Tot_inj_wd` | Net Injections(Withdrawals) | Deliveries | netinjections | Dth/d | — | **Balancing** (override) |
| 21 | `max_nc` | Injection Capacity | Deliveries | injectionCapacity | Dth/d | `daf` | **Capacity** (override) |
| 22 | `max_wc` | Withdrawal Capacity | Deliveries | injectionCapacity | Dth/d | `daf` | **Capacity** (override) |
| 23 | `UGS_INV` | Ending Storage Balance (MCF) | Deliveries | storage_activity | **MCF** (inventory, not a flow) | — | **Storage** (override) |
| 24 | `customer_imbalance` | Total Daily Customer Imbalance | Balancing | `     Balancing` | Dth/d | all but `daf` | Balancing |
| 25 | `cumulative_customer_imbalance` | Cumulative Customer Imbalance | Balancing | `     Balancing` | Dth (cumulative) | all but `daf` | Balancing |
| 26 | `strg_wdr_bal` | Storage Injection for Customer Balancing(Withdrawal) | Balancing | `     Balancing` | Dth/d | all but `daf` | Balancing |
| 27 | `txn_fuel_use` | Transmission Fuel Use | Balancing | txnFuelUse | Dth/d | — | Balancing |
| 28 | `cwa_temp` | Composite Weighted Average Temperature (° F) | Balancing | compWgtAvTemp | **°F** | — | Balancing |

Each page has 28 × 5 = **140 cells**. Of those, **126 are non-blank**: the legacy's
`RecordsCount` is 126 on current pages. History differs: when the legacy backfilled on
2023-11-24, pages before 2023-02-01 lacked rows 3, 5 and 6 (the legacy's first `CategoryDate`
for them is 2023-02-01). The current archive no longer reaches that far back.

**Arithmetic invariants** (verified over 44 pages, 220 columns). Store the published totals
rather than derive them:

- `UGS_INV(k) = UGS_INV(k−1) + Tot_inj_wd(k)` held for every one of 176 column pairs (dof … dbf2).
- `tsso = total_deliveries` held in all 220 columns.
- `customer_imbalance = strg_wdr_bal` held in all 44 `daf` cells.
- `TOT_RECPTS ≠ Σ(rows 1–16)` in 24 of 220 columns.
- `Tot_inj_wd ≠ TOT_RECPTS − total_deliveries` in 20 of 220 columns.

Observed value oddities in the legacy store (sources 1 and 4): `Ending Storage Balance (MCF)`
Estimate as low as −779,983 and Forecast as low as −2,446,877. `Withdrawal Capacity` Forecast up
to 7,232,000. Both look like vendor glitches; they are not parse errors.

### 1.6 Time semantics

- `EstimateDate` is the **gas day** (Pacific). Column dates are calendar dates with no time
  component. The page has no hours, so DST cannot duplicate or drop a row. Both DST days in each
  of 2024, 2025 and 2026 have the normal 28 × 5 layout (verified).
- **The no-parameter page is the latest *published* gas day, not "today".** On 2025-02-02 at
  10:15 CT (08:15 PT) it still served 02/01/2025. The legacy hourly feed stored it under
  `API_Param = '02/02/2025 10'` (verified: 1 of 4,027 legacy hourly vintages). Always take the
  date from `hiddenEstimateDate`.
- `LastUpdated` is Pacific wall clock with the ambiguous `PCT` suffix. On the fall-back day it
  cannot be placed on the UTC line without an offset rule.

### 1.7 Publication and revision behaviour

A gas day E's page is **republished several times during day E**. It then **freezes** after a
final update at about **20:15–20:22 PT**, apart from rare next-day corrections.

- **Intra-day updates** (verified from 4,027 legacy hourly vintages since 2024-03, slots at 08:05,
  12:05, 16:05 and 20:05 PT):
  - 08:05 → 12:05 PT: changed on 376 of 376 comparable days.
  - 12:05 → 16:05 PT: changed on 380 of 380.
  - 16:05 → 20:05 PT: changed on 246 of 380 (65%).
  - Today's page read at 11:27 PT carried `Last updated: 07:46 AM`.
- **Final version:** the `LastUpdated` stamp of 44 of 45 sampled past pages falls between 08:15 PM
  and 08:22 PM PT on day E itself. The exception is 03/08/2026, a spring-forward Sunday, stamped
  **`03/09/2026 09:07 AM`**: a next-morning republish. No page showed an update later than E+1.
- **The legacy never captured a final version.** For each of the 30 days 11/16 … 12/15/2026, the
  page re-read on 2026-12-16 differs from the legacy's last vintage of that day (22:05 CT = 20:05 PT)
  in **43 to 64 of 126 cells** (verified). Example, gas day 12/15:

  | Value | Legacy last vintage | Final page |
  |---|---|---|
  | Total Receipts, Estimate | 2,123,498 | 2,113,638 |
  | System Sendout, Forecast 12/16 | 2,283,000 | 2,274,000 |

- ⚠ **`LastUpdated` is not a change token.** On 12/16/2026 the legacy's 08:05 PT vintage held a
  Total Receipts Estimate of 2,105,820. The page fetched at 11:27 PT and again at 11:51 PT showed
  2,038,127 under the **same** stamp, `07:46 AM` (System Sendout was identical in both). Receipts
  appear to follow nomination cycles without bumping the stamp *(inferred)*. Detect change by
  comparing content, not the stamp.
- **What each column means across pages.** A calendar day X appears on exactly five pages:
  - as `dbf2` on page X−3;
  - as `dbf1` on page X−2;
  - as `dbf` on page X−1;
  - as `dof` (Estimate) on page X;
  - as `daf` (Actual) on page X+1.

  Re-reading page X later re-reads the **frozen final** page X, not a newer view of X. The Actual
  for X is only ever on page X+1.
- **Settling:** a page is final after about 20:22 PT on E, or after E+1 morning for the rare late
  republish. DLP's default `DaysBack=10` / `SettledAfterDays=10` covers this with a wide margin.
  A narrower floor of 2 days would still cover every observation.

### 1.8 Natural keys (verified)

- Within one page: `CellId` (= `RowId` + `ColumnRole`) is unique. 0 duplicates over 45 distinct
  pages.
- Across pages, a **snapshot** (one fetch of page E) is keyed by
  `(EstimateDate, RowId, ColumnRole)`. This is unique over 45 distinct pages and 6,300 cells. The
  second, identical fetch of 12/16 is excluded. `ColumnDate` is derived from it.
- `(ColumnDate, RowId, ColumnRole)` is equally unique (one-to-one with the above).
- `(ColumnDate, RowId)` alone is **not** unique: 1,064 collisions, because each date sits on five
  pages.
- A **vintage** (intra-day re-reads of the same E) needs a fetch identity on top: fetch time, or
  `LastUpdated` + content hash. `LastUpdated` alone collides, per 1.7.
- The DST days (11/03/2024, 11/02/2025, 11/01/2026, 03/10/2024, 03/09/2025, 03/08/2026) are in
  the sample. A daily page has no repeated wall-clock key.

### 1.9 Volume and history

- One page is 140 cells: 126 non-blank, 14 structurally blank. That is about 57 KB of HTML.
- Online history: **11/01/2023 → today** (about 1,140 pages today). The floor probably rolls
  (≈ first of the month, 37 months back) *(inferred)*.
- The legacy table already holds pages from **10/01/2020** that the vendor no longer serves
  (vintages fetched 2023-11-24). **Those can never be re-fetched.**
- Legacy volume: Daily 272,151 rows / 2,267 vintages; Hourly 507,015 rows / 4,027 vintages.

---

## 2. Maintenance Impact ledger

### 2.1 Request

```
GET https://www.socalgas-envoy.com/Public/ViewExternalSystemMaintenance.getMaintenanceImpactLedger
    [?fromDate=MM/dd/yyyy&toDate=MM/dd/yyyy][&point_type=NNN]
```

| Parameter | Required | Format | Meaning |
|---|---|---|---|
| `fromDate`, `toDate` | no | `MM/dd/yyyy` | Flow-day range, **inclusive both ends** (12/01–12/10 gives 10 columns). Omitted, the window is **today … today+89** (90 columns). The legacy always omits them |
| `point_type` | no | `001`…`027` (the `<select name="point_type">` codes) | Filter to one point. `026` gives Storage - INJ only (verified) |

The response is a full HTML page:

| Request | Size | Columns |
|---|---|---|
| Default 90-day view | 2.37 MB | 90 |
| 10 days | 290 KB | 10 |
| 122 days | 3.19 MB | 122 |

Size is roughly 26 KB per day across 27 points. The data is in the only `<table>`
(`table.ledger_table`) **and** in an embedded `<script>` (`maintData.capacity[...]`). The script
holds detail the table does not show.

### 2.2 Status matrix (verified 2026-12-16)

| Request | HTTP | Body | Meaning |
|---|---|---|---|
| No parameters | 200 | 90 day-columns starting **today** (Dec 16 … Mar 15) | Data: the forward window |
| Valid past range (12/01–12/10/2026; 01/01–01/03/2015; 01/01–01/03/2020; 03/25–03/27/2024) | 200 | Full layout with real values | History. It goes back to **at least 2015**, with event descriptions |
| Valid far-future range (03/01–06/30/2027) | 200 | 122 columns with values (long-running events extend forward) | Data |
| Reversed range (`fromDate=12/22/2026&toDate=12/20/2026`) | 200 | 46 KB, 27 rows, **no date columns, no message** | ⚠ Silent empty |
| Invalid `fromDate` (`abc`) | 200 | **223 MB**, 9,853 columns from **2000-01-01** to `toDate`, **every value `0`** | ⚠ **Silent garbage**: an unvalidated date means one huge request whose every capacity is zero |
| Date with no maintenance | 200 | Cells present. `Available` = firm capacity, reduction blank | Legitimate |

The page carries no `[msg:…]` error text for these cases. Validate the request dates yourself.
Check that the returned header dates equal the requested range.

### 2.3 Page-level fields

| Field | Where | Example | Notes |
|---|---|---|---|
| `LastPublished` | `div.caption`: `Last Published Date: MM/dd/yyyy hh:mm AM/PM PCT` | `12/14/2026 12:21 PM PCT` | Ledger-wide publication stamp, Pacific wall clock. Identical on every query of the day, whatever the range |
| Day columns | `thead th` 3..n, text `Mon dd` | `Dec 16`, `Jan 01` | ⚠ **No year.** The year must come from the request range: the first column is `fromDate` (or today), and columns are consecutive days |

### 2.4 Row catalogue: 27 points (verified, same set and order in all 4 samples, 2015 to 2027)

`PointNo` is the 1-based row number. It is the `showReductionDetailsPanel(this,'<PointNo>',…)`
argument and the `maintData.capacity['<PointNo>']` key. `point_type` is the `<select>` option
code. Its numeric value equals `PointNo`.

| PointNo | point_type | Label (cell `title` after `Mon dd - `) | Header row? (`'Y'`, no values) | Legacy `GroupName` |
|---|---|---|---|---|
| 1 | 001 | Total L.85, N.Coastal, & Other CA Production | **Y** | (group header) |
| 2 | 002 | CP-Line 85 | N | Total L.85, N.Coastal, & Other CA Production |
| 3 | 003 | CP-North Coastal | N | ″ |
| 4 | 004 | CP-Other | N | ″ |
| 5 | 005 | Southern Zone | N | Southern Zone |
| 6 | 006 | Blythe Sub Zone | N | ″ |
| 7 | 007 | EP-Ehrenberg | N | ″ |
| 8 | 008 | NBP-Blythe | N | ″ |
| 9 | 009 | TGN-Otay Mesa | N | ″ |
| 10 | 010 | CP-South Desert | N | ″ |
| 11 | 011 | Northern Zone | N | Northern Zone |
| 12 | 012 | Needles/Topock - Area Zone | N | ″ |
| 13 | 013 | Topock Sub Zone | N | ″ |
| 14 | 014 | EP-Topock | N | ″ |
| 15 | 015 | TW-Topock | N | ″ |
| 16 | 016 | TW-Needles | N | ″ |
| 17 | 017 | KR/MP - Kramer Junction | N | ″ |
| 18 | 018 | CP-North Desert | N | ″ |
| 19 | 019 | Wheeler Ridge Zone | N | Wheeler Ridge Zone |
| 20 | 020 | KR/MP - Wheeler Ridge | N | ″ |
| 21 | 021 | North - Wheeler Ridge | N | ″ |
| 22 | 022 | PGE-Wheeler Ridge | N | ″ |
| 23 | 023 | EH-Wheeler Ridge | N | ″ |
| 24 | 024 | CP-Wheeler Ridge | N | ″ |
| 25 | 025 | Storage | **Y** | (group header) |
| 26 | 026 | Storage - INJ | N | Storage |
| 27 | 027 | Storage - WTH | N | Storage |

The page also has a `tr@id="maintStyle<PointNo>"` and leading `&nbsp;` indentation on the row
label. The deeper nesting the indentation implies (sub-zone under zone) is **not verified**. Only
the legacy's five-zone grouping is known. A zone row (5, 11, 19) is a point with its own values
and its own events, not a sum of the rows under it. Example: Southern Zone carries event 8903,
"Zone reduced because of seasonal load conditions", −570,640.

### 2.5 Cell fields (table)

| Field | Source | Type | Null? | Example | Notes |
|---|---|---|---|---|---|
| `FlowDate` | header column + year from the request | date | no | 2026-12-16 | ⚠ Year inference (see 2.3) |
| `PointNo` | `showReductionDetailsPanel` 2nd argument | smallint | no | 2 | |
| `PointLabel` | `td@title` after `Mon dd - ` | nvarchar(60) | no | `CP-Line 85` | Matches the `maintData` `head`/`subhead` |
| `IsHeader` | 4th argument, `'Y'`/`'N'` | bit | no | N | `Y` rows always have blank values |
| `AvailableFirmCapacity` | `div.mi-available-cap-value` | int, Dth/d | yes (blank on header rows) | `43,584` | Thousands separators, no sign |
| `CapacityReduction` | `div.mi-reduction-value span.negative_number` | int, shown negative | **yes** (blank when there is no reduction) | `(21,792)` | Parenthesised. The legacy stores it as −21792 |
| `ReductionComment` | HTML comment `<!-- 21,792 -->` inside `div.mi_data` | int text | yes | `21,792` | Equals Σ reductions (verified) |
| `CellCss` | `td@class` | `''` or `negative_bg` | — | `negative_bg` | Highlight; `negative_bg` iff a reduction is present |

### 2.6 Embedded event detail (`maintData.capacity`): the legacy ignores all of it

The page script holds one block per point:

```
maintData.capacity['<PointNo>']={head:'<label>',subhead:'<label>',
  '<Mon dd>':{flowDate:'<Mon dd>',firmCapacity:'<int>',
     'reductions':[<int>, … ,0],'descr':['<text>', … ,''],'event':['<id>', … ,''],
  }, …
```

| Field | Type | Null? | Example | Notes |
|---|---|---|---|---|
| `head`, `subhead` | nvarchar(60) | no | `CP-Line 85` | Always equal in the samples |
| `flowDate` | `Mon dd` | no | `Dec 16` | Same no-year issue |
| `firmCapacity` | int as string, Dth/d | no | `65376` | **Not shown in the table.** Header rows carry `'0'` |
| `reductions[i]` | int, Dth/d, positive | no | `21792` | One per event. Up to 13 per point-day (Storage - WTH) |
| `descr[i]` | nvarchar(max) | yes (`''`) | `L8109 Maintenance` | Free text. Contains `\n` escapes, tabs and trailing spaces. Some are long (2015 text runs to 250+ chars) |
| `event[i]` | varchar(10), numeric id | no (when real) | `7885` | Vendor event id. One event belongs to exactly one point (verified) |
| trailing sentinel | `0` / `''` / `''` | — | — | **Every** array ends with one dummy entry (verified on all 3,000 point-days). Drop it |

**Invariants (verified on 2,700 cells, 0 mismatches):**

```
AvailableFirmCapacity = firmCapacity − Σ reductions
displayed reduction   = Σ reductions
ReductionComment      = Σ reductions
```

So the table is fully derivable from `maintData`, but **not** the reverse: firm capacity and the
per-event split exist only in the script.

### 2.7 Time semantics

- Flow days are Pacific gas days. A daily ledger has no hours, so DST cannot duplicate a key.
- The default window starts at **today** (Pacific). Fetched 2026-12-16 at 11:33 PT, it started at
  `Dec 16`.
- `LastPublished` uses the same ambiguous `PCT` suffix as Daily Operations.
- **Year inference is the trap.** Headers say `Dec 31` then `Jan 01`. Derive the year by walking
  the columns from the known start date.
  - The legacy appends the run's `API_Param` year and adds 1 when the result falls before the run
    date *(reconstructed from `usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact`)*.
  - That rule breaks on **`Feb 29`**. Any run from 2027-12-01 to 2028-02-28 would build
    `'Feb 29 2027'`, whose `CAST` fails and stops the whole proc *(reconstructed; not yet
    observed)*.

### 2.8 Publication and revision behaviour

- **Republished irregularly.** Measured from 106 day-over-day comparisons of legacy daily
  vintages (2026-09-02 … 12-16, read at 02:15 PT), on cells for the same flow day:
  - 64 vintages changed at least one cell versus the day before: typically 178–356 of about 2,740.
    On 2026-09-19 it was 1,866 cells, when a new event set was posted.
  - 42 vintages were unchanged.
  - `LastPublished` today is `12/14/2026 12:21 PM`. The 12-15 vintage changed 211 cells; the
    12-16 vintage changed none.
- **Past flow days are overwritten, not frozen.** The 12/01–12/10 range re-read on 12-16 differs
  from the legacy vintage taken on each of those mornings in **10 of 320 cells, on 5 of 10 days**.
  Example, Storage - WTH on 12/08: 1,687,647 at 02:15 PT that day, 1,790,867 now. Querying a past
  range returns the **current** view of it, not the view as published then. **The as-published
  forward schedule (the vintage series) exists only if captured live.**
- How far back retroactive edits reach is unmeasured beyond the 10-day sample. Treat the whole
  window as revisable.

### 2.9 Natural keys (verified on 4 samples: 2,700 cells, 5,260 reduction entries)

- **Capacity:** `(FlowDate, PointNo)` is unique per fetch. `PointLabel` is equivalent today, but
  the label is display text.
- **Event detail:** `(FlowDate, PointNo, EventId)` is unique per fetch. There were 0 duplicates,
  0 blank event ids and 0 zero reductions, once the sentinel is dropped. `EventId` never spans
  points.
- **Vintage:** add the fetch identity (`LastPublished` and/or fetch time) to keep the forward
  schedule's history.
- There is no hourly key, so DST days add nothing.

### 2.10 Volume and history

- Default fetch: 27 points × 90 days = 2,430 cells.
  - Non-blank cells: about 2,250 available values plus about 250–500 reductions. The legacy's
    `RecordsCount` ran 2,493–2,926.
  - Reduction entries: about 2,100.
- Legacy: **2,749,723 rows / 994 vintages**, 73% of the whole `vendor.Operations_Forecast` table
  for this one feed.
- History: valid past ranges return data back to **at least 2015-01-01** with descriptions. The
  real start is unknown. `fromDate=abc` returning zeros from 2000 proves nothing.

---

## 3. Legacy implementation (API_Loader rows 3, 6, 7)

### 3.1 Fetch method *(reconstructed from `Program.cs` / `DataHelper.cs`)*

- `Program.GetData` dispatches on `api.Name`:
  - `SoCalGas Daily Operations` and `SoCalGas Daily Operations (Hourly)` →
    `DataHelper.GetData_HTML_1`;
  - `SoCalGas Maintenance Impact` → `GetData_HTML_4`.
- Both use `new HttpClient()`, which has a 100 s timeout and follows redirects. Neither checks
  the status code. Both take the substring between the first `<table` and the first `</table>`
  and split it on string markers.
- **`GetData_HTML_1` (Daily Operations).**
  - Removes `&nbsp;`, tabs and newlines, then splits on `</tr>`.
  - `header_row`: `CategoryName` = text before `<br>` (e.g. `Actual (Dth)`); `CategoryDate` = text
    after it (`MM/dd/yyyy` string). Into `string[5]` arrays.
  - `group_row`: sets the current group.
  - `even_row`/`total_row`: cell 0 gives `OperationName` (the label); cells 1–5 give the
    `OperationValue`.
  - Value parsing: commas removed, `(x)` read as −x, then `float.TryParse`. Blank or non-numeric
    cells are **skipped silently**.
  - Group overrides: `Injection Capacity`/`Withdrawal Capacity` → `Capacity`;
    `Net Injections(Withdrawals)` → `Balancing`; `Ending Storage Balance (MCF)` → `Storage`.
  - The machine attributes (`id`, `groupType`, `realValue`, `subtotal`), `LastUpdated` and the
    page's own `hiddenEstimateDate` are **not read**.
  - A sixth value column would overflow the `string[5]` arrays and lose the whole page.
- **`GetData_HTML_4` (Maintenance).**
  - Replaces `&nbsp;` with a space and splits rows on `<td `.
  - A `ledger_data` cell whose text is in a hard-coded list of 5 zone names sets the group.
  - Each `mi-data-cell` emits up to two rows:
    - `CategoryName='Available Firm Operating Capacity (Dth)'`, value from
      `mi-available-cap-value`;
    - `'Capacity Reduction (Dth)'`, value from `negative_number`, made negative.

    `CategoryDate` is the `Mon dd` text from `title` and `OperationName` is the point label.
  - `maintData` (firm capacity, per-event reductions, descriptions, event ids) and
    `LastPublished` are **not read**.
- Both write `SourceName = api.Name`. `Program` adds `API_Log_Id`. `SqlHelper.ProcessData`
  bulk-copies into `vendor.Operations_Forecast_Raw`, then runs the `RawProcName`.

### 3.2 `vendor.API_Info` schedule (verified; secret columns not read)

| Id | Name | APIUrl | APIUrl_Params | PeriodsBackStart..End | DateFormat | Min_Hour | Min_Minute | Max_Hour | RunHours | AllowMultipleReRuns | Frequency | RawProcName |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 3 | SoCalGas Daily Operations | `…getDailyOperation?estimateDate={0}` | DAY | 10..0 | `MM/dd/yyyy` | 18 | NULL | NULL | '' | NULL | DAILY | `vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Daily_Operations` |
| 6 | SoCalGas Daily Operations (Hourly) | `…getDailyOperation` (**no placeholder**) | HOUR | 0..0 | `MM/dd/yyyy HH` | 10 | NULL | NULL | `10,14,18,22` | NULL | HOURLY | same proc |
| 7 | SoCalGas Maintenance Impact | `…getMaintenanceImpactLedger` (**no placeholder**) | DAY | 0..0 | NULL (→ `yyyy-MM-dd`) | 4 | NULL | NULL | '' | NULL | DAILY | `…_SoCalGas_Maintenance_Impact` |

All three: `RawTableName = vendor.Operations_Forecast_Raw`, `DataType = HTML`, `IsActive = 1`.
The runner is the `\ETL Tools\API Loader` task: every 10 min, 04:15–00:15 Central, as
`sqltask_svc`. Hours are **Central** (`DateTime.Now` on the server).

- **#3** fetches each `estimateDate` once, on its own day at ≥ 18:00 CT (16:00 PT). The 10-day
  look-back only catches up missed days.
- **#6** fetches the no-date page at 10, 14, 18 and 22 CT (08/12/16/20 PT). It labels each fetch
  with the **Central** date and hour.
- **#7** fetches the default 90-day window once a day at ≥ 04:00 CT, in practice 04:15 CT =
  02:15 PT.

Resume uses `vendor.API_Info_Log`, one row per `(API_Id, API_Param)`:

- `usp_API_Info_Log_Check` skips a param that has a complete row.
- It also skips one whose incomplete row is less than 2 h old.
- Otherwise it retries.

### 3.3 Procedures (verified, `sys.sql_modules`)

- `vendor.usp_Operations_Forecast_Process_Raw @SourceName` is the generic proc. For each
  `API_Info_Log` row with `IsComplete=1 AND IsProcessed=0`, in Id order, it:
  1. MERGEs insert-only into the lookups `_Source`, `_Group`, `_Subgroup`, `_Category` and
     `_Operation`. `IsTotal = OperationName LIKE 'Total %'`.
  2. `INSERT`s every raw row into `vendor.Operations_Forecast` with
     `CAST(R.CategoryDate AS DATE)`. That cast is language-dependent for `MM/dd/yyyy`.
  3. Sets `IsProcessed=1`.

  It then deletes processed raw rows older than one month. There is no transaction around the
  loop and no de-duplication. The table is **append-only**.
- `…_SoCalGas_Daily_Operations` runs the generic proc for `'SoCalGas Daily Operations'`, then for
  `'SoCalGas Daily Operations (Hourly)'`.
- `…_SoCalGas_Maintenance_Impact` (modified **2026-05-24**):
  1. Rewrites `Raw.CategoryDate` from `'Mon dd'` to a date. It appends `YEAR(TRY_CAST(L.API_Param AS DATE))`
     and adds a year when the result precedes the run date.
  2. Runs the generic proc for `'SoCalGas Maintenance Impact'`.

### 3.4 Storage (verified)

**`vendor.Operations_Forecast`** (Mako).

| Column | Type | Notes |
|---|---|---|
| `Id` | int, identity | Clustered PK named `PK_SoCalGas_DailyOperations` (left over from a rename) |
| `API_Log_Id` | int, null | FK by convention only to `vendor.API_Info_Log.Id`. This is the **only** link to the run date |
| `SourceId`, `GroupId`, `SubgroupId`, `CategoryId`, `OperationId` | smallint, null | Lookup ids |
| `CategoryDate` | date, null | |
| `OperationValue` | **real** (float32) | See defect 5 |

There are no other indexes and no FKs.
`vendor.Operations_Forecast_Raw` holds the same names as varchar(150) plus `OperationValue real`,
110,001 rows today.

**Lookups:**

- `_Source`: 1 `SoCalGas Daily Operations`; 4 `SoCalGas Daily Operations (Hourly)`;
  5 `SoCalGas Maintenance Impact`.
- `_Category` (SoCalGas): 1 `Actual (Dth)`, 2 `Estimate (Dth)`, 3 `Forecast (Dth)`,
  7 `Available Firm Operating Capacity (Dth)`, 8 `Capacity Reduction (Dth)`.
- `_Group` (SoCalGas):
  - Sources 1/4: 1 Balancing, 2 Deliveries, 3 Receipts, 11 Capacity, 12 Storage.
  - Source 5: 12 Storage, 13 Northern Zone, 14 Southern Zone,
    15 Total L.85, N.Coastal, & Other CA Production, 16 Wheeler Ridge Zone.
- `_Operation` (SoCalGas):
  - Sources 1/4: ids 1–28, the labels in §1.5. `IsTotal=1` on 9 (Ending Storage Balance),
    20 (Total Deliveries) and 21 (Total Receipts).
  - Source 5: ids 71–95, the point labels in §2.4.
- `SubgroupId` is NULL on every SoCalGas row. None of these parsers emits a subgroup.

| SourceId | Rows | Vintages | CategoryDate range | Fetched (`RecordDate`) | Rows/vintage |
|---|---|---|---|---|---|
| 1 Daily | 272,151 | 2,267 | 2020-09-30 … 2026-12-18 | 2023-11-24 … 2026-12-15 (pages 10/01/2020+ backfilled on 2023-11-24) | 105–126 |
| 4 Hourly | 507,015 | 4,027 | 2024-03-06 … 2026-12-19 | 2024-03-07 … 2026-12-16 | 102–126 |
| 5 Maintenance | 2,749,723 | 994 | 2024-03-26 … 2027-03-15 | 2024-03-26 … 2026-12-16 | 2,493–2,926 |

### 3.5 Readers (verified)

Four SoCalGas-relevant views. **All join `vendor.API_Info_Log` for the report date**, and **all
return every vintage**: none picks the latest.

| View | Columns | Vintage handling |
|---|---|---|
| `vendor.v_Operations_Forecast` (all sources) | `Id, API_Param, ReportDate, ReportHour, Source, Group, Subgroup, Category, Operation, IsTotal, CategoryDate, OperationValue` | `ReportDate`/`ReportHour` are parsed from `API_Param` (`'MM/dd/yyyy HH'` for hourly) |
| `vendor.v_Operations_Forecast_SoCalGas_DailyOperations` | `EstimateDate, Group, Operation, [Actual (Dth) -1], [Estimate (Dth)], [Forecast (Dth) +1], [Forecast (Dth) +2], [Forecast (Dth) +3]` | `PIVOT … AVG(OperationValue)` per `(EstimateDate, Group, Operation)` |
| `vendor.v_Operations_Forecast_SoCalGas_DailyOperations_Hourly` | `ReportHour, EstimateDate, Group, Operation`, + same 5 pivot columns | One row per Central run slot |
| `vendor.v_Operations_Forecast_SoCalGas_MaintenanceImpact` | `Id, ReportDate, Source, Group, Category, Operation, CategoryDate, OperationValue` | Every daily vintage |

- `AVG` in the Daily view would silently **average** two vintages of one `EstimateDate`. Today
  there is one complete log row per param, so it averages a single value.
- In the Hourly view, `EstimateDate`/`ReportHour` are the **Central** run date and hour, not the
  page's date (defect 3).
- **No other reader exists that SQL can see.**
  - No module in any of the 49 user databases on ARMH-OPSDB01 and no `msdb` job step references
    `Operations_Forecast`.
  - `sys.dm_db_index_usage_stats` since the 2026-11-12 restart shows **one** user scan of
    `vendor.Operations_Forecast`, at 13:01 CT today. That coincides with the caller's own
    assessment queries.
  - Any consumer (Power BI, Excel) has therefore not read this table in 34 days. Who consumes it
    is an open question.

### 3.6 Legacy defects (with evidence)

1. **The final daily version is never stored.** The vendor's last update is at 20:15–20:22 PT. The
   last legacy fetch is at 20:05 PT (22:05 CT), and #3's own fetch is at 16:05 PT. In 30 of 30
   recent days the frozen page differs from every legacy vintage in 43–64 of 126 cells (§1.7).
   The "Actual" for D−1 is final in every vintage. The Estimate and Forecasts the legacy keeps are
   all pre-final.
2. **#3 duplicates #6.** Since 2025-01-01, 700 of 711 daily vintages are byte-identical (by
   content checksum) to the hourly 18:00 slot fetched in the same minute. #3 adds only catch-up
   reads of missed days: 5 since 2025, e.g. 11/22 and 11/23/2025 fetched on 11/24.
3. **Hourly vintages are labelled by the Central clock, not the page.** 02/02/2025 10:15 CT stored
   page 02/01 as `'02/02/2025 10'` (1 of 4,027).
4. **Lost hourly slots are never re-read.** A slot's param is unique (`date + hour`), the window is
   0..0, and a failed slot's incomplete row is "still running" for 2 h, so the next tick skips it.
   - Evidence: 4 incomplete slots (SSL errors 2025-04-07 and 2026-06-29, timeouts).
   - 14 past days have fewer than 4 slots, e.g. 05/07/2025 (2), 11/02/2025 (3) and
     12/11/2026 (3).
   - 2025-11-22 and 11-23 have no hourly or maintenance vintage at all: the runner did not run.
5. **`OperationValue` is `real`.** Integers above 16,777,216 lose precision. Every stored
   `Ending Storage Balance (MCF)` (about 95–109 million) is a multiple of 8. The vendor publishes
   values like 103,948,638 (12/15/2026 final Estimate), which `real` cannot hold.
6. **Unit labels are wrong in the data.** `Ending Storage Balance (MCF)` and the temperature row
   are stored under `Category = 'Actual (Dth)'`/`'Estimate (Dth)'`/`'Forecast (Dth)'`.
7. **The maintenance feed was down for 14½ months while reporting success.**
   - From 2025-03-07 to 2026-05-24 the raw proc failed **every day** with
     `Conversion failed when converting date and/or time from character string.`: 444
     `API_Info_Error_Log` rows, `ErrorOrigin='Processing raw data'`.
   - The fetch kept completing (`IsComplete=1`), so nothing alerted.
   - Because unprocessed raw rows are kept, the backlog was inserted when the proc was rewritten on
     2026-05-24. The 2025-06 vintages have `Operations_Forecast.Id` 2,048,386+, above the
     1,890,807 of the 2026-05-23 daily vintage.
   - No data was lost, but none was visible for 14 months. Earlier failures: 22 errors in 2024-10
     and 1 in 2024-11.
8. **The maintenance year inference will break on Feb 29** (§2.7, *reconstructed*). The same
   all-or-nothing proc would stop again from 2027-12-01.
9. **The maintenance event detail is discarded** (§2.6). So is the past-day re-statement (§2.8).
10. **A page with no table fails as an exception, not as "no data"** (msg:24526 and msg:6007,
    §1.2). It retries every 2 h inside the window, logged only as
    `Getting data (HTML) from …`. The opposite failure is silent and permanent *(reconstructed)*:
    a layout change that keeps a `<table>` but renames the row classes yields 0 rows. The param is
    then completed with `RecordsCount = 0` and never re-read. Nothing checks the row count. So far
    the minimum `RecordsCount` is 105 (#3), 102 (#6) and 2,493 (#7).
11. **The year-2020–2023 history exists only in Mako.** The vendor's floor is now 11/01/2023, so
    the legacy table is the only source for 2020-09-30 … 2023-10-31.

`vendor.API_Info_Error_Log` totals for ids 3/6/7 (all time):

- #3: 24 token errors from the 2023-11-24 setup, 1 SSL, 2 DNS, 1 raw-proc timeout.
- #6: 4 SSL, 2 raw-proc timeouts.
- #7: 2 HTTP timeouts and 444 raw-proc conversion failures.

---

## Open questions

1. **Who reads these views?** Nothing SQL-visible has read `vendor.Operations_Forecast` since
   2026-11-12. If Power BI or Excel uses `v_Operations_Forecast_SoCalGas_*`, which columns and
   which vintage do they rely on: every hourly slot, or only the latest?
2. **Keep every intra-day vintage, or only the final page per gas day?** The final is always
   recoverable for 37 months. The intra-day versions are not.
3. **When does gas day E first appear,** and what does the no-date page serve between Pacific
   midnight and E's first publication? The evidence says D−1 until at least 08:15 PT on
   2025-02-02. A probe at 00:30–07:30 PT would settle it.
4. **The 2020-09-30 … 2023-10-31 history** exists only in Mako. Migrate it, or leave it behind?
   The Envoy *Archive* page (`ViewExternalArchive.showArchive?archiveType=daily_operations`,
   years from 1998 on, POST/AJAX) may serve older files. It was not exercised, because this stage
   allowed GETs only.
5. **CSV export** (`ViewExternalDailyOperations.submitDailyOperationsSaveAs`, POST) may be a
   steadier format than HTML. It was not exercised.
6. **Maintenance history depth and retroactive-edit horizon.** History reaches at least 2015.
   Edits to past days were seen within 10 days. Is a one-time history backfill wanted? With
   per-event detail it is about 26 KB per day of HTML.
7. **Is the per-event detail (event id, description, firm capacity) in scope?** It exists only in
   the embedded script.

## Implications for design

- **Never trust HTTP 200.** Classify each body:
  - Daily Operations: `msg:6006` is a legitimate empty; `msg:24526` is out of range; `msg:6007` is
    a request bug. A missing `table#ledger_table` with none of these is a layout change and must
    fail loudly.
  - Maintenance: assert that the returned day columns equal the requested `fromDate..toDate`.
    Reject an invalid or reversed range **before** sending it: the server answers with zeros or an
    empty table, and the zeros come as one 223 MB page.
- **Daily Operations: parse attributes, not text.**
  - Key on `RowId` + `groupType`; take values from `realValue`.
  - Keep the page's own `hiddenEstimateDate`, `LastUpdated` and labels as data.
  - Store values as exact integers. `real` cannot hold the storage balance.
- **Daily Operations: two different products exist.**
  - The **final page per gas day** is settled by E+1, about 03:00 PT, and re-readable for 37
    months. A DaysBack/SettledAfterDays reader suits it. A floor of 2 days covers the one
    next-morning republish seen; the default 10 is generous.
  - **Intra-day vintages** are only capturable live. The legacy's 08/12/16/20 PT slots miss the
    final 20:15 PT update. If the user wants intra-day history, it needs slot-keyed reads of the
    no-date page, labelled with the page's date, and a content hash, because `LastUpdated` does
    not change when receipts do.
- **Maintenance: the vintage is the product.**
  - Each fetch of the forward window is a snapshot of a schedule that is overwritten in place,
    past days included. Key snapshots on the fetch, with `LastPublished` recorded.
  - Store firm capacity and per-event `(FlowDate, PointNo, EventId, Reduction, Description)` as
    well as the two legacy numbers.
  - Derive the year by walking the columns from the requested start date, never by
    string-appending a year.
- **The report date must become a column.** All four legacy views take `ReportDate`/`ReportHour`
  from `vendor.API_Info_Log.API_Param`, which the DLP loader cannot write. The new tables need the
  snapshot identity themselves: page `EstimateDate`, fetch time (UTC and Pacific), `LastUpdated`
  or `LastPublished`. Any rewritten view must read those.
- **History migration** must carry the legacy-only 2020-09-30 … 2023-10-31 pages, and must
  remember:
  - legacy values are `real`, rounded to multiples of 8 above 16.7M;
  - legacy hourly labels are Central;
  - legacy groups are overridden (§1.5).
