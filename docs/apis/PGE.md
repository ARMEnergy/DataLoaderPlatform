# PGE (PG&E Gas Transmission "Pipe Ranger") loader: API field reference

Two public archive endpoints on `www.pge.com` behind PG&E's Pipe Ranger "Current Pipeline Status"
page. Both return **tab-separated text**, one column per gas day:

1. **Storage Activity** (`storageactivityarchive`): injections and withdrawals per storage
   facility, imbalance gas, and storage inventory.
2. **Supply & Demand** (`supplydemandarchive`): pipeline inventory, composite temperature,
   demand by delivery point, supply by receipt point, and customer imbalance.

Each endpoint serves **both** actuals (past days) and the current forecast (today to today+3).
The legacy used it as four feeds. This doc replaces rows **8, 9, 10 and 11** of the legacy
`etl-tools\API_Loader` (`Mako.vendor.API_Info`). The target is a new database **`PGE`**, schema
`arm`. IT has not created it yet. This is the stage-1 (API documentation) gate: no DDL and no
module structure here.

- **Verified**: observed live on 2026-12-16 (about 40 cookie-less `curl` GETs at 2 s spacing), or
  read from `ARMH-OPSDB01` with read-only `SELECT`s. Each section says which.
- **Reconstructed**: read from the legacy source (`C:\Users\yaroslav.chekhuta\MyProjects\etl-tools\API_Loader`)
  or inferred. These are marked *(reconstructed)* or *(inferred)*.
- Raw probe bodies are in `scratchpad\probes\PGE\raw\` and the parser is in
  `scratchpad\probes\PGE\tools\Parse-Pge.ps1` (both gitignored).

## Verification provenance

| Item | Status |
|---|---|
| Request semantics: the range counts **backward from `start_date`**; horizon clipping; defaults | **Verified** with 14 parameter shapes per endpoint |
| Body format, row sets, number formats (`N/A`, `-0`, missing thousands separators) | **Verified** on 143 distinct gas days per endpoint (2015-01-01 … 2026-12-19, including DST days 2025-11-02, 2026-03-08, 2026-11-01) |
| Natural keys | **Verified** over the union of 11 files (143 days) per endpoint |
| Status matrix (future, malformed, missing params) | **Verified** live |
| Revisions after D+2 (storage inventory) and zero placeholders | **Verified**: 59 days of legacy D+2 reads compared with today's archive, plus a full-history zero count |
| Forecast vintages are not re-fetchable | **Verified**: 6 recent target days compared against the archive |
| Units, gas-day definition, plan cadence | **Verified** from footnotes on `/pipeline/en/operating-data/current-pipeline-status.html` and the live JSON `/bin/pipeline/supplydemand`. They apply to the archive *by inference* (same data, same labels) |
| The live JSON servlets (`/bin/pipeline/supplydemand`, `/storageactivity`) | **Observed once**, out of legacy scope; see Open questions |

---

## Shared facts (both endpoints)

- **Host:** `https://www.pge.com` (Akamai/Fastly CDN). No authentication. A plain `GET`. The
  server sets `affinity`/`cdn` cookies, but no request needs them.
- **Response:** `Content-Type: text/plain;charset=utf-8`; `Cache-Control: max-age=0, no-cache, no-store`.
  Line endings are LF. A 4-day body is about 0.6 KB (storage) or 1.1 KB (S&D); a 61-day body is
  about 5 KB or 8 KB.
- **Gas day:** "The Gas Day runs from 7:00 AM to 7:00 AM" Pacific (page footnote). Column dates are
  gas days with no time component. **No hours, so DST cannot duplicate or drop a row.** The
  DST-day columns are ordinary single columns (verified).
- **Units:**
  - Flows are **MMcf/d** ("All numbers are expressed in MMcf/d").
  - Inventories (S&D Beginning/Ending Inventory, storage Working/Base/Total Gas, Imbalance Gas) are
    **MMcf** (the page says so for System Inventory; storage inventory is *inferred*).
  - Composite Temperature is **°F**, with one decimal place.

  The archive text carries **no** unit labels (verified).
- **Rate limits:** none published. About 40 requests at 2 s spacing drew no throttling.

### Request parameters: identical for both endpoints

```
GET https://www.pge.com/bin/pipeline/storageactivityarchive?start_date=yyyy-MM-dd&end_date=yyyy-MM-dd
GET https://www.pge.com/bin/pipeline/supplydemandarchive?start_date=yyyy-MM-dd&end_date=yyyy-MM-dd
```

⚠ **Silent if you get it wrong: the range is NOT `start..end`.** The server returns
**N = |end − start| + 1 days, counting backward from `start_date`**, in descending column order,
whatever `end_date` is (verified):

| Request | Columns returned |
|---|---|
| `start=2026-12-14&end=2026-12-14` | 12/14 |
| `start=2026-12-19&end=2026-12-16` | 12/19, 12/18, 12/17, 12/16 |
| `start=2026-12-16&end=2026-12-19` | **12/16, 12/15, 12/14, 12/13** (not 12/16 … 12/19) |
| `start=2026-12-10&end=2026-12-16` | **12/10 … 12/04** (7 days, not 12/10 … 12/16) |
| `start=2026-10-17&end=2026-12-16` | **10/17 … 08/18** (61 days) |
| `start=2026-12-16&end=2026-10-17` | 12/16 … 10/17 (61 days) |

To read the days A..B (A ≤ B), send `start_date=B&end_date=A`.

- The legacy forecast URLs (`start_date={D+3}&end_date={D}`) work only because they happen to put
  the later date first.
- A "natural" `start=D&end=D+3` silently returns **actuals for D−3..D**, with the right row
  labels, the right shape and HTTP 200.
- **Assert that the returned header dates equal the requested set.**

### Status matrix (verified 2026-12-16)

| Request | Storage | Supply & Demand | Meaning |
|---|---|---|---|
| Any day from 2015-01-01 to today+3 | 200, data | 200, data | Data |
| Range reaching past the published horizon (`start=2026-12-21&end=2026-12-16`) | 200, **only 12/19..12/16** | same | ⚠ **Days beyond the horizon are dropped silently.** Asked 6, got 4 |
| Entirely beyond the horizon (`start=2026-12-25&end=2026-12-25`, `2026-12-21..20`) | 200, 364 B: **empty date line**, every label with no values | 200, 598 B: same | Legitimate empty: not published yet |
| No parameters, or `start_date` alone | 200, **the 8 days ending yesterday** (12/15 … 12/08) | same | Default. ⚠ A lone `start_date` is **ignored** |
| Malformed date (`abc`, `12/14/2026`) | **301** → `http://www.pge.com/en/errors/500.html` (note: plain `http`) | **200 with a 0-byte body** | Request bug. S&D's empty 200 looks like nothing to load |
| Horizon not yet rolled forward (morning) | Forecast stops at D+2 | same | See forecast semantics below |

Malformed dates never arose in the legacy: it always formats `yyyy-MM-dd`. A client that follows
redirects (.NET `HttpClient` does by default) turns the storage 301 into an HTML error page.

### Body format (verified)

```
<d1>\t<d2>\t…\t<dN>\t          ← line 1: column dates, M/d/yyyy, NOT zero-padded, trailing tab, no label column
<Group>                        ← storage only: a section header line has no tab
<Label>\t<v1>\t<v2>\t…\t<vN>\t  ← data line: label, then N values, trailing tab
```

Value tokens (verified across 143 days):

| Token | Example | Meaning |
|---|---|---|
| Integer, thousands comma | `1,309` | Normal |
| Integer, **no** comma | `40038` (storage Working Gas, 12/4/2026) | Same meaning. ⚠ Separators are **inconsistent** within one row |
| Negative | `-64`, `-162` | Normal (S&D Inventory Change, Customer Imbalance) |
| Negative zero | `-0` | S&D `SoCal Gas (KRS)` and `Kern River GT - HDL` in the **Supply** section. Read as 0 |
| Decimal | `48.3`, `45` | Composite Temperature only |
| `N/A` | `N/A` | Storage `PG&E Base Gas in Storage` and `PG&E Total Gas in Storage` for gas days **on or before 2026-08-24** |
| `0` placeholder | `0` | ⚠ **Not yet published** (see Revision behaviour) |
| empty | (nothing between tabs) | Only in the beyond-horizon empty body |

---

## 1. Storage Activity (`storageactivityarchive`)

### 1.1 Rows: 16 data lines in 4 sections (verified; the same labels on all 143 days, 2015 → 2026)

| # | Section header line | Label (exact) | Unit | Legacy `GroupName` / `OperationName` (OperationId) |
|---|---|---|---|---|
| 1 | `Injection` | PG&E Core and Market Center | MMcf/d | Injection / PG&E Core and Market Center (99) |
| 2 | Injection | Wild Goose | MMcf/d | Injection / Wild Goose (100) |
| 3 | Injection | Lodi | MMcf/d | Injection / Lodi (98) |
| 4 | Injection | Gill Ranch | MMcf/d | Injection / Gill Ranch (97) |
| 5 | Injection | Central Valley | MMcf/d | Injection / Central Valley (96) |
| 6 | Injection | Pipeline Balancing Injection | MMcf/d | Injection / Pipeline Balancing Injection (35) |
| 7 | `Withdrawal` | PG&E Core and Market Center | MMcf/d | Withdrawal / … (99) |
| 8 | Withdrawal | Wild Goose | MMcf/d | Withdrawal / … (100) |
| 9 | Withdrawal | Lodi | MMcf/d | Withdrawal / … (98) |
| 10 | Withdrawal | Gill Ranch | MMcf/d | Withdrawal / … (97) |
| 11 | Withdrawal | Central Valley | MMcf/d | Withdrawal / … (96) |
| 12 | Withdrawal | **Pipeline Balancing Injection** (sic) | MMcf/d | Withdrawal / Pipeline Balancing Injection (35) |
| 13 | `Balancing Gas` | Imbalance Gas in Storage | MMcf | Balancing Gas / Imbalance Gas in Storage (31) |
| 14 | `Inventory` | PG&E Working Gas in Storage | MMcf | Inventory / PG&E Working Gas in Storage (108), since 2026-09-14 |
| 15 | Inventory | PG&E Base Gas in Storage | MMcf | Inventory / PG&E Base Gas in Storage (107), since 2026-09-14 |
| 16 | Inventory | PG&E Total Gas in Storage | MMcf | **Balancing Gas** / PG&E Total Gas in Storage (34) **until 2026-09-13**, then Inventory / … (34) |

Notes:

- **Row 12 is a vendor label bug.** The HTML page calls it "Pipeline Balancing Withdrawal". Six
  labels repeat in both sections, so the **section is part of the identity**.
- **The 2026-09-14 template change: a silent semantic shift.**
  - Before it, the archive (and the legacy) had one inventory row, `PG&E Total Gas in Storage`,
    which held **working gas** (≈38–80 thousand MMcf).
  - Now the archive re-renders **all history** with three rows. `Working Gas` carries the old
    numbers. `Base Gas` is 117,745 from 2026-08-25 (`N/A` before). `Total` = Working + Base from
    2026-08-25 (`N/A` before).
  - Verified on 2026-09-10: legacy `Total` 38,414 = archive `Working` 38,414; archive `Total`
    156,159.
  - The legacy series `PG&E Total Gas in Storage` therefore **jumps by +117,745 on 2026-09-14**
    under an unchanged name. Since 2026-09-14 the legacy has 16 rows per actual vintage; before
    that, 14.
- **Invariant:** `Total = Working + Base` held on 60 of 61 days (10/17 … 12/16/2026).

### 1.2 Field list per cell

| Field | Source | Type | Null? | Example |
|---|---|---|---|---|
| `GasDay` | line-1 token for the column (`M/d/yyyy`) | date | no | 2026-12-14 |
| `Section` | the most recent header line (`Injection`, `Withdrawal`, `Balancing Gas`, `Inventory`) | varchar(20) | no | Withdrawal |
| `RowLabel` | token 0 of the data line (trim it) | nvarchar(80) | no | Wild Goose |
| `RowOrdinal` | 1-based position among data lines (1–16) | tinyint | no | 8 |
| `Value` | token *j* (commas stripped) | decimal(12,1) | **yes** (`N/A`) | 831 |
| `RawToken` | token *j* as sent | varchar(16) | yes | `1,309` |

---

## 2. Supply & Demand (`supplydemandarchive`)

### 2.1 Rows: 31 data lines with no section header lines (verified; the same 31 labels in the same order on all 143 days)

Sections are **positional**. The legacy derives them from neighbouring labels (§3.1). Seven labels
repeat in both Demand and Supply.

| # | Section (legacy rule) | Label (exact) | Unit | Legacy `OperationName` (Id) |
|---|---|---|---|---|
| 1 | Inventory | Beginning Inventory | MMcf | Beginning Inventory (101) |
| 2 | Inventory | Ending Inventory | MMcf | Ending Inventory (102) |
| 3 | Inventory | Inventory Change | MMcf | Inventory Change (103) |
| 4 | Temperature | Composite Temperature | °F | **COMPOSITE TEMPERATURE** (39) |
| 5 | Demand | On System Demand | MMcf/d | On System Demand (105) |
| 6 | Demand | SoCal Gas (KRS) | MMcf/d | SoCal Gas (KRS) (49) |
| 7 | Demand | Southwest Gas | MMcf/d | Southwest Gas (51) |
| 8 | Demand | Kern River GT - HDL | MMcf/d | Kern River GT - HDL (44) |
| 9 | Demand | Transmission Shrinkage | MMcf/d | Transmission Shrinkage (55) |
| 10 | Demand | PG&E Storage | MMcf/d | PG&E Storage (106) |
| 11 | Demand | Wild Goose Storage | MMcf/d | Wild Goose Storage (37) |
| 12 | Demand | Central Valley Storage | MMcf/d | Central Valley Storage (29) |
| 13 | Demand | Lodi Storage | MMcf/d | Lodi Storage (32) |
| 14 | Demand | Gill Ranch Storage | MMcf/d | Gill Ranch Storage (30) |
| 15 | Demand | TOTAL SYSTEM DEMAND | MMcf/d | TOTAL SYSTEM DEMAND (53) |
| 16 | Supply | Gas Transmission Northwest | MMcf/d | (41) |
| 17 | Supply | Ruby | MMcf/d | (48) |
| 18 | Supply | California Production | MMcf/d | (38) |
| 19 | Supply | SoCal Gas (KRS) | MMcf/d | (49), typically `-0` |
| 20 | Supply | Kern River GT - HDL | MMcf/d | (44), typically `-0` |
| 21 | Supply | Kern River GT Daggett | MMcf/d | (104) |
| 22 | Supply | Southern Trails | MMcf/d | (50) |
| 23 | Supply | El Paso Natural Gas | MMcf/d | (40) |
| 24 | Supply | Transwestern | MMcf/d | (56) |
| 25 | Supply | PG&E Storage | MMcf/d | (106) |
| 26 | Supply | Wild Goose Storage | MMcf/d | (37) |
| 27 | Supply | Central Valley Storage | MMcf/d | (29) |
| 28 | Supply | Lodi Storage | MMcf/d | (32) |
| 29 | Supply | Gill Ranch Storage | MMcf/d | (30) |
| 30 | Supply | TOTAL SYSTEM SUPPLY | MMcf/d | (54) |
| 31 | **Total** (stored as `TOTAL`, group 10) | TOTAL CUSTOMER IMBALANCE | MMcf/d | (52) |

Notes:

- In row 4, the archive label is `Composite Temperature`, but the legacy stores it as
  `COMPOSITE TEMPERATURE`. Its lookup MERGE is case-insensitive and matched the 2023 row from the
  older HTML source. Likewise the group `Total` matched `TOTAL`.
- The live HTML page shows rows the archive does **not** have: `Off-System Deliveries`, `Pisgah`
  and the sub-headers `Interconnect Supply`/`Injection`/`Withdrawal`. Some labels also differ:
  `On-System Demand`, `Kern River GT - Daggett`. **The archive is the contract.** Do not reuse
  labels from the page.

**Invariants** (verified on 61 days, 10/17 … 12/16/2026):

| Invariant | Held |
|---|---|
| `Inventory Change = Ending − Beginning` | 61 of 61 |
| `Ending(D) = Beginning(D+1)` | 60 of 60 |
| `TOTAL SYSTEM SUPPLY − TOTAL SYSTEM DEMAND = Inventory Change` | 60 of 61 |
| Section totals equal the sum of their rows | **only 28 of 61** (rounding) |

Store the published totals; do not recompute them.

### 2.2 Field list per cell

Same as §1.2, with `Section` derived from position (`Inventory` 1–3, `Temperature` 4, `Demand`
5–15, `Supply` 16–30, `Total` 31) and `RowOrdinal` 1–31.

---

## 3. Semantics common to both endpoints

### 3.1 What a column means: actual versus forecast (verified)

- On day D, the archive holds:
  - **D+1..D+3**: the **current forecast plan**.
  - **D**: today's plan estimate.
  - **D−1**: provisional or `0`. The page says "Until yesterday's final figures are released, all
    numbers in this column will appear as 0", and "Historical data for yesterday is not available
    until mid-morning today".
  - **≤ D−2**: actuals.
- **A past date returns the actual, never the forecast that was published for it.** The archive
  overwrites in place. Example, S&D `On System Demand` for 12/14/2026:

  | Source | Value |
  |---|---|
  | Legacy forecast vintage of 12/11 | 2,915 |
  | Legacy forecast vintage of 12/12 | 2,960 |
  | Legacy forecast vintage of 12/13 | 2,890 |
  | Legacy forecast vintage of 12/14 | 2,955 |
  | Archive today | **2,926** |

  **A forecast vintage that is not captured live is gone.** Example: the runner missed
  2025-11-22/23, so the legacy has no forecast vintage for those two days.
- **The forecast horizon rolls forward only when the day's first plan posts.**
  - The live JSON servlet (`/bin/pipeline/supplydemand`) on 2026-12-16 showed `Plan_Num 1` at
    `TimeStamp 2026-12-16 08:55:22`, with `NextUpdate "1:00 PM PT"`. The page footnote says the
    first plan is "posted by 8:00 AM".
  - Read before that, the archive's furthest day is **D+2**: the previous day's plan.
  - The legacy read at 08:05 PT. **293 of 987 forecast vintages (30%) contain only D..D+2**:
    93 S&D rows or 42–48 storage rows instead of 124 or 56–64 (verified). They are labelled as
    vintage D.
- **Several plans per gas day** (Plan 1, 2, …, at roughly 08:00–09:30 and 13:00 PT, *inferred*
  from the page). The archive serves only the **latest** plan and does not say which plan it is.
  The plan number and timestamp are available only from the live JSON servlets (see Open
  questions).

### 3.2 Revision behaviour of actuals (verified)

Legacy actual reads (#8/#10 read gas day D once, at **D+2 08:05 PT**) were compared with today's
archive for 2026-10-17 … 12-14 (59 days):

| Feed | Cells compared | Same | Different |
|---|---|---|---|
| S&D | 1,829 | 1,829 | **0** |
| Storage | 944 | 920 | **24**: all in `Working Gas` / `Total Gas` |

The 24 storage differences:

- **10 days were `0`** (Total then = Base = 117,745) at D+2 and hold real values now.
  Examples: 10/22, 10/24, 10/28, 10/31, 11/03, 11/06, 11/20, 11/24, 12/01, 12/04.
- **2 days were revised from one non-zero value to another.**
  - 12/12: 38,321 at D+2, now 36,932.
  - 12/14: 36,958 at 12/16 08:05 PT, and already 38,347 when re-read at 11:39 PT the same day.

Across the whole legacy history, storage inventory was stored as `0` on:

| Year | Zero days |
|---|---|
| 2023 (backfilled late) | 1 |
| 2024 | 3 |
| 2025 | 6 |
| 2026 | **31** (16 of them since 09-14) |

Examples: 2026-09-11 and 09-12 are `0` in the legacy, and 38,320 and 38,456 in today's archive.

**S&D zero vintages:** one whole S&D actual vintage is all zeros: gas day 2026-08-23, read
2026-08-25 10:05 CT (31 of 31 cells). Today's archive has real values for it (Beginning Inventory
4,239, Composite Temperature 74.4, …).

**Settling:** S&D actuals were final by D+2 in every compared case. Storage inventory can still be
`0` or change **after D+2 08:05 PT**. How late a revision can land beyond D+2 is unmeasured:
each comparison is a single legacy read against today. DLP's default `DaysBack=10` /
`SettledAfterDays=10` re-reads 10 days, which covers every observation here. Whether anything
changes after D+10 is open.

### 3.3 Natural keys (verified on the union of 11 files per endpoint: 143 gas days, 2,288 storage cells, 4,433 S&D cells)

- **Storage:** `(GasDay, Section, RowLabel)` is unique: 0 duplicates within or across files, and 0
  conflicting values for the same key across files. `(GasDay, RowLabel)` is **not** unique: 1,134
  collisions, because 6 labels repeat. `(GasDay, RowOrdinal)` is equivalent.
- **S&D:** `(GasDay, Section, RowLabel)` with the positional section, or `(GasDay, RowOrdinal)`, is
  unique: 0 duplicates and 0 conflicts. `(GasDay, RowLabel)` is **not** unique: 1,197 collisions,
  7 labels repeat.
- The union includes the DST days 2025-11-02, 2026-03-08 and 2026-11-01. Each is one ordinary
  column.
- **Forecasts:** the same keys plus a **vintage identity** (fetch time, ideally plan number and
  timestamp), because the archive keeps only the latest plan per gas day.

### 3.4 Volume and history (verified)

- History: **2015-01-01** answers with data on both endpoints. Earlier dates were not probed. The
  page's own date picker validates `year >= 1998` *(from the page script)*.
- One gas day is 16 storage cells and 31 S&D cells. A full 2015 → 2026 backfill is about 4,370
  days: ≈70k storage cells and ≈135k S&D cells. Ranges of 61 days per request worked; larger
  ranges were not tried.
- Legacy volume: #8 20,400 rows / 1,444 vintages; #9 51,842 / 987; #10 44,764 / 1,444;
  #11 113,305 / 987.

---

## 4. Legacy implementation (API_Loader rows 8–11)

### 4.1 Fetch method *(reconstructed from `Program.cs` / `DataHelper.cs`)*

- `Program.GetData` dispatches on `api.Name`:
  - `PG&E Storage Activity Actual|Forecast` → `DataHelper.GetData_HTML_5`;
  - `PG&E Supply & Demand Actual|Forecast` → `GetData_HTML_6`.
- Both use `new HttpClient()` (100 s timeout, follows redirects) and never check the status code.
- They test for the SoCalGas string "There is no data available for this date", which PG&E never
  sends.
- Both split the body on `\n`, then on `\t`.
  - Line 0 gives `dates[]`. A value at token *j* uses `dates[j−1]`. That is correct because
    line 1 has no label column.
  - Commas are stripped. The string is assigned to a `float` `DataColumn`. Blank tokens are
    skipped.
  - ⚠ An `N/A` token would throw, and the whole response would be lost and retried every 2 h.
    This never happened in practice: the legacy reads only recent days, and `N/A` exists only on
    or before 2026-08-24 (*reconstructed*).
- `GetData_HTML_5` (storage): a line with exactly one token is a section header and becomes the
  `GroupName`.
- `GetData_HTML_6` (S&D) sets `GroupName` by rule:
  - `beginning inventory` → `Inventory`;
  - `composite temperature` → `Temperature`;
  - `on system demand` → `Demand`;
  - the line after `total system demand` → `Supply`;
  - the line after `total system supply` → `Total`.
- `CategoryName` is the constant `Actual` or `Forecast`, by API name. It is `Forecast` even for
  the D column. `CategoryDate` is the `M/d/yyyy` string.
- `SourceName = api.Name`. `API_Log_Id` is added. The rows are bulk-copied into
  `vendor.Operations_Forecast_Raw` and the `RawProcName` is run.

### 4.2 `vendor.API_Info` schedule (verified; secret columns not read)

| Id | Name | APIUrl (query part) | APIUrl_Params | PeriodsBackStart..End | SecondRangeDate | DateFormat | Min_Hour | Min_Minute | Max_Hour | RunHours | AllowMultipleReRuns | Frequency | RawProcName |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 8 | PG&E Storage Activity Actual | `storageactivityarchive?start_date={0}&end_date={0}` | DAY | 10..2 | NULL | `yyyy-MM-dd` | 10 | NULL | NULL | '' | NULL | DAILY | `vendor.usp_Operations_Forecast_Process_Raw_PGE_Storage_Activity_Actual` |
| 9 | PG&E Storage Activity Forecast | `storageactivityarchive?start_date={1}&end_date={0}` | DAY | 0..0 | **3** | `yyyy-MM-dd` | 10 | NULL | NULL | '' | NULL | DAILY | `…_PGE_Storage_Activity_Forecast` |
| 10 | PG&E Supply & Demand Actual | `supplydemandarchive?start_date={0}&end_date={0}` | DAY | 10..2 | NULL | `yyyy-MM-dd` | 10 | NULL | NULL | '' | NULL | DAILY | `…_PGE_Supply_Demand_Actual` |
| 11 | PG&E Supply & Demand Forecast | `supplydemandarchive?start_date={1}&end_date={0}` | DAY | 0..0 | **3** | `yyyy-MM-dd` | 10 | NULL | NULL | '' | NULL | DAILY | `…_PGE_Supply_Demand_Forecast` |

All four: `RawTableName = vendor.Operations_Forecast_Raw`, `DataType = HTML`, `IsActive = 1`. The
runner is the `\ETL Tools\API Loader` task: every 10 min, 04:15–00:15, on Central server time.

- **#8 and #10** read each gas day **once**, when it first enters the window at D+2, at the first
  tick ≥ 10:00 CT (10:05 CT = 08:05 PT). The 10..2 look-back only catches up missed days, because
  a completed param is never re-read.
- **#9 and #11** read `start=D+3, end=D` once a day at 10:05 CT, with `API_Param = D`.
- The inactive rows 4 (`PG&E Storage Activity`) and 5 (`PG&E Supply & Demand`) scraped the HTML
  status page. Their sources 2 and 3 have no data after 2023-12-22.

### 4.3 Procedures (verified, `sys.sql_modules`)

- Each `vendor.usp_Operations_Forecast_Process_Raw_PGE_*` wrapper does one thing:
  `EXEC vendor.usp_Operations_Forecast_Process_Raw '<api.Name>'`.
- The generic proc:
  1. walks the complete and unprocessed `API_Info_Log` rows in Id order;
  2. MERGEs the five lookups insert-only, case-insensitively;
  3. `INSERT`s every raw row with `CAST(CategoryDate AS DATE)`;
  4. sets `IsProcessed = 1`;
  5. deletes processed raw rows older than one month.

  No transaction, no de-duplication. **Append-only**: every fetch is a new vintage. Full text is
  in `SoCalGas.md` §3.3.

### 4.4 Storage (verified)

`vendor.Operations_Forecast` (Mako) has these columns:

| Column | Type |
|---|---|
| `Id` | int identity; clustered PK `PK_SoCalGas_DailyOperations` |
| `API_Log_Id` | int |
| `SourceId`, `GroupId`, `SubgroupId`, `CategoryId`, `OperationId` | smallint |
| `CategoryDate` | date |
| `OperationValue` | **real** |

There are no other indexes and no FKs. `SubgroupId` is NULL on every PG&E row since sources 6–9
began. Only source 3 has subgroups.

**Lookups:**

- `_Source`: 6 `PG&E Storage Activity Forecast`, 7 `PG&E Storage Activity Actual`,
  8 `PG&E Supply & Demand Forecast`, 9 `PG&E Supply & Demand Actual`.
- `_Category`: 4 `Actual`, 5 `Forecast`.
- `_Group`: 4 Balancing Gas, 5 Injection, 6 Withdrawal, 7 Demand, 8 Supply, 9 Temperature,
  10 TOTAL, 17 Inventory.
- `_Operation`: the ids in §1.1 and §2.1.

| SourceId | Rows | Vintages | CategoryDate range | Fetched | Rows/vintage |
|---|---|---|---|---|---|
| 6 Storage Forecast | 51,842 | 987 | 2024-04-02 … 2026-12-19 | 2024-04-02 … 2026-12-16 | 42–64 (3 or 4 days) |
| 7 Storage Actual | 20,400 | 1,444 | 2023-01-01 … 2026-12-14 | 2024-04-02 (456-day backfill from 2023-01-01) … 2026-12-16 | 14, then 16 from 2026-09-14 |
| 8 S&D Forecast | 113,305 | 987 | 2024-04-02 … 2026-12-19 | same as 6 | 93 or 124 |
| 9 S&D Actual | 44,764 | 1,444 | 2023-01-01 … 2026-12-14 | same as 7 | 31 |
| 2 (old storage, HTML) | 1,980 | 22 | 2023-11-22 … 2023-12-22 | 2023-11-26 … 2023-12-19 | — |
| 3 (old S&D, HTML) | 4,510 | 22 | 2023-11-25 … 2023-12-22 | 2023-11-28 … 2023-12-19 | — |

API ids 4 and 5 logged 125 runs each until 2024-04-01, but only 22 runs each produced rows.

### 4.5 Readers (verified)

Every PG&E view joins `vendor.API_Info_Log` and returns **all vintages**. None selects the latest.

| View | Columns |
|---|---|
| `vendor.v_Operations_Forecast` (all sources) | `Id, API_Param, ReportDate, ReportHour, Source, Group, Subgroup, Category, Operation, IsTotal, CategoryDate, OperationValue` |
| `vendor.v_Operations_Forecast_PGE_Storage_Actual` | `Id, ReportDate, Source, Group, Category, Operation, CategoryDate, OperationValue` (source 7) |
| `vendor.v_Operations_Forecast_PGE_Storage_Forecast` | same columns (source 6) |
| `vendor.v_Operations_Forecast_PGE_Supply_Demand_Actual` | `Id, ReportDate, Source, Group, Subgroup, Category, Operation, CategoryDate, OperationValue` (source 9) |
| `vendor.v_Operations_Forecast_PGE_Supply_Demand_Forecast` | same columns (source 8) |
| `…_PGE_Storage_Actual_OLD` | `ReportDate, Group, Operation, [Actual-4], [Actual-3], [Actual-2]` (PIVOT `AVG`, source 2 only) |
| `…_PGE_Storage_Forecast_OLD` | `ReportDate, Group, Operation, [Forecast-1], [Forecast], [Forecast+1], [Forecast+2]` (source 2) |
| `…_PGE_Supply_Demand_Actual_OLD` | `ReportDate, Group, Subgroup, Operation, [Actual-3], [Actual-2], [Actual-1], [Actual]` (source 3) |
| `…_PGE_Supply_Demand_Forecast_OLD` | `ReportDate, Group, Subgroup, Operation, [Forecast], [Forecast+1], [Forecast+2], [Forecast+3]` (source 3) |

- `ReportDate = TRY_CAST(API_Param AS DATE)`, which means different things per feed:
  - **Actual views (#8/#10):** `API_Param` is the requested gas day, so `ReportDate` equals
    `CategoryDate`. The fetch happened at D+2.
  - **Forecast views (#9/#11):** `API_Param` is the run's **Central** date D, so `ReportDate` is
    the forecast's issue day. The plan behind it may be the previous day's (§3.1).
- The four `_OLD` views read only the dead sources 2 and 3.
- No module in any database on ARMH-OPSDB01 and no Agent job references these objects.
  `sys.dm_db_index_usage_stats` shows no read of `vendor.Operations_Forecast` since the
  2026-11-12 restart except one scan at 13:01 CT today (the caller's own assessment).

### 4.6 Legacy defects (with evidence)

1. **Storage inventory is read before it is published, and stored as `0` forever.** It is read
   once at D+2 08:05 PT and never again (§3.2):
   - 31 zero days in 2026 (16 since 09-14), 6 in 2025, 3 in 2024;
   - plus revisions that landed after the read (12/12, 12/14/2026).
2. **One whole S&D day is stored as zeros:** gas day 2026-08-23, 31 of 31 cells. The archive now
   has the real values.
3. **`PG&E Total Gas in Storage` changed meaning on 2026-09-14** (working gas → working + base,
   +117,745 MMcf) under the same `OperationId` 34. Its group also moved from `Balancing Gas` to
   `Inventory`. Nothing marks the break.
4. **Forecast vintages are often yesterday's plan, mislabelled as today's.** 293 of 987 (30%) stop
   at D+2, because the 08:05 PT read precedes the day's first plan (§3.1). Later plans of the day
   (about 13:00 PT) are never captured.
5. **Missed forecast days are unrecoverable.** 2025-11-22/23 have no vintage (the runner did not
   run). The archive returns actuals for past dates.
6. **`OperationValue` is `real`.** Temperatures like 48.3 are stored as 48.29999924. Integers are
   exact at these magnitudes.
7. **Naming drift through case-insensitive lookup MERGEs:**
   - `COMPOSITE TEMPERATURE` and group `TOTAL` come from the 2023 HTML source;
   - the vendor's mislabel `Pipeline Balancing Injection` is stored under `Withdrawal`.
8. **A layout change would complete silently with zero rows** *(reconstructed)*. The parsers
   accept any text, `RecordsCount` is never checked, and a completed param is never re-read. The
   minimum `RecordsCount` so far: #8 14, #9 42, #10 31, #11 93.
9. `vendor.API_Info_Error_Log` has **no** rows for ids 8–11, and `API_Info_Log` has no incomplete
   rows. Every defect above is silent by construction.

---

## Open questions

1. **Who reads these views?** Nothing SQL-visible has read the table since 2026-11-12. If a
   report uses `v_Operations_Forecast_PGE_*`, does it want every forecast vintage or the latest
   per gas day? Does it rely on `PG&E Total Gas in Storage` meaning working gas (pre-2026-09-14)?
2. **Forecast vintages: one per day, or every plan?** The archive does not expose the plan number
   or plan time. The live JSON servlets `GET /bin/pipeline/supplydemand` and
   `/bin/pipeline/storageactivity` do. Both returned the same ≈17 KB JSON array: 7 days
   (D−3..D+3), about 80 fields per day, and `Additional_Data.Auto_Generated.Day[].Plan_Num` /
   `TimeStamp` / `Other_Info.Posted_Time` / `NextUpdate`. They also carry fields the archive
   lacks (core vs non-core demand, scheduled vs physical flows, injection and withdrawal
   maxima). Is that richer source in scope? It was not documented field by field here; it was
   observed once (saved as `scratchpad\probes\PGE\raw\live_supplydemand.json`).
3. **How late can storage inventory change?** It is seen changing after D+2. A daily re-read for
   10–14 days during the build would bound it.
4. **History backfill.** The archive reaches at least 2015-01-01; the legacy starts 2023-01-01. Is
   a backfill wanted? Which inventory semantics should history carry? `N/A` appears on or before
   2026-08-24 for Base and Total.
5. **The 2023-11/12 HTML-scraped sources 2 and 3** (6,490 rows, dead since 2023-12-22): migrate
   them or drop them?

## Implications for design

- **Build requests as `start_date = later date, end_date = earlier date`.** Then assert that the
  returned date line equals the requested set. A mismatch means one of three things: a swapped
  pair, which silently returns the wrong days; the horizon not reached yet, where future days are
  silently dropped; or a default 8-day answer to a bad or missing parameter.
- **Classify bodies explicitly. Status codes carry almost nothing.**
  - An empty first line with value-less labels is a legitimate "not published".
  - A 0-byte 200 (S&D) or a 301 to `/en/errors/500.html` (storage) means a malformed request.
    Fail it and do not retry.
  - Anything that is not text/plain TSV with the known labels is a layout change. Fail loudly.
- **Parse tokens robustly:**
  - optional thousands commas;
  - `-0`;
  - one decimal place;
  - `N/A` → NULL, not an error;
  - **`0` in a D−1 or storage-inventory cell may mean "not yet published"**. It can be told
    apart only by re-reading later.
- **Key rows by `(GasDay, Section, RowLabel)` or by ordinal, never by label alone.** For S&D,
  derive the section by position and verify the 31-label sequence, so a template change fails
  instead of mis-grouping. Store values as exact decimals.
- **Actuals:** re-read a trailing window every run. The default `DaysBack=10`/`SettledAfterDays=10`
  covers every revision observed here. Do not settle storage inventory at D+2, as the legacy did.
- **Forecasts:** these are snapshots of the current plan and must be captured live. Key each
  snapshot by its own identity (fetch time, and plan number and time if the JSON servlet is
  adopted), not by run date. Read after the day's first plan, about 09:00 PT or later. A re-read
  after the about-13:00 PT update would add the second plan. Record the horizon actually returned
  (D+2 versus D+3).
- **The report date must become a column.** Every legacy view takes `ReportDate` from
  `vendor.API_Info_Log.API_Param`, which the DLP loader cannot write. The new tables must carry
  the snapshot identity and the gas day themselves.
- **History migration** (sources 7 and 9 from 2023-01-01; 6 and 8 from 2024-04-02) must account
  for:
  - legacy zeros that are really "unpublished": re-fetch actuals from the archive instead;
  - the 2026-09-14 meaning change of `PG&E Total Gas in Storage`;
  - the `real` type;
  - the legacy's names (`COMPOSITE TEMPERATURE`, group `TOTAL`).
