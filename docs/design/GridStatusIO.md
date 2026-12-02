# GridStatusIO loader — design (absorbs `etl-tools\GridStatusIO`)

Status 2026-12-01: loader built; work units reshaped for the key's monthly budget (§4.1a);
not deployed. The arm objects (44 tables, 44 procs) EXIST on `ARMH-OPSDB01` and hold ~1.5M
rows from the 2026-11-19 dev-machine run. Every fact below was read from the live catalog
(SELECT only), the vendor's dataset metadata, or a handful of tiny live API probes.

**Owner decisions (2026-11-19)** that shape everything below:
1. Vendor corrections are **applied** (upsert on a business key) — the legacy loader never did.
2. Vendor columns dbo never received are **added**.
3. **Nothing** in the new path uses `dbo.API_Info` or `dbo.API_Info_Log`. Tracking is the
   platform's: work units + resume keys in `core.LoadLog`. Endpoint configuration lives in the
   loader (descriptors + appsettings), like every other DLP loader.

DB **`GridStatusIO`**, schema **`arm`**, one table per dataset with the **same name as its dbo
twin** (dbo stays the legacy loader's until cutover). 🔒 dbo holds ~73M live rows in
identically-named tables — every SQL statement must be `arm.`-qualified.

---

## 1. The legacy loader (what is being replaced)

A ~900-line .NET 9 console app, entirely metadata-driven: for each active `dbo.API_Info` row
of the requested `PeriodType` (`DAY` default / `HOUR` with arg `2`) it expands a period list,
skips periods already complete in `dbo.API_Info_Log`, GETs
`/v1/datasets/{Dataset}/query?start_time&end_time&timezone=market&api_key=…[&AddlFilters]`,
bulk-copies every JSON field as a string into an auto-widening `staging.<table>`, and calls a
generated `staging.usp_<table>_Process`. Scheduled on `ARMH-OPSDB01` as
`\ETL Tools\Grid Status IO` (daily 05:07) and `\ETL Tools\Grid Status IO Hourly`
(05:00 + hourly, arg `2`), from `C:\ETL_Tools\GridStatusIO\`. No SQL is in source control.

Inventory: 44 datasets (42 active), 5 hourly, ~73M rows / ~12 GB, 44 views `dbo.v_<table>`
read by 28 `db_datareader` members (incl. `PricingReport_svc`, `UA-Balance_svc`).

Defects found — all fixed by this design unless noted:

| # | Legacy defect | New loader |
|---|---|---|
| 1 | 🔒 API key in plaintext in `dbo.API_Parameters`, sent in the **query string** | `SEE_DB` → `core.Param`, sent as header **`x-api-key`**; `RemoveAllLoggers()` |
| 2 | **No paging.** The API caps a page at **100,000 rows** (default *and* maximum) and says so only in `meta.hasNextPage` | Pages until `hasNextPage=false`; guards in §4 |
| 3 | Non-2xx returns `null` silently; both tasks always exit 0 | Status matrix §4; failures land in `core.LoadLog` → notifications/watchdog |
| 4 | 26 tables insert-only, first write wins; keys coarser than the grain (MISO/ERCOT LMP keyed on interval alone dropped every later location) | Vendor's own key, verified; MERGE updates on genuine change |
| 5 | 5 vendor columns reached staging but never dbo | Added (§3) |
| 6 | 258,414 data rows reference deleted `API_Info_Log` rows (2026-02-28..03-03) | Not copied for forecast tables (their views already hide them) |
| 7 | Inactive endpoints leave staging uncleaned (`staging.aeso_*_7_day` 1.68M rows each) | No staging |

## 2. Vendor behaviours (live-verified 2026-11-19; full metadata in `docs/apis/GridStatusIO.datasets.json`)

- **Auth:** header `x-api-key` works. **An invalid key answers HTTP 400** `{"detail":"Invalid API key."}`
  (not 401); a missing key 401. So **400 is fatal and never retried** — it is never a "no data".
- **Unknown dataset:** 404 `{"detail":"Dataset … not found."}` — fatal.
- ⚠ **Request limits are per KEY, and the key is shared with the legacy loader** (observed
  2026-11-19, when a 91-day backfill from a dev machine made ~1,180 requests in 22 min):
  - **HTTP 429** `"Too Many Requests. Limit: 1200 per 1 hour."` — a rolling hourly rate.
  - **HTTP 403** `"API requests limit reached. Usage: 10,000, Limit: 1,000. Please visit your
    account settings…"` — a request QUOTA, worded like an entitlement status code. Its period
    (daily/monthly) and units are unknown; check the account settings page.
  - Both refuse the key, not the request: every later request fails too, and the legacy
    production loader's 20:00 and 21:00 Central runs failed alongside. So both **stop the
    whole run** (`GridStatusIOQuotaGuard`), are **never retried** on a seconds-scale backoff,
    and the 403 is told apart from an entitlement 403 by the word "limit" in its detail.
    Whether a 429 carries `Retry-After` is unverified; it is logged when present.
- **Empty window** (e.g. the future): 200, `data: []`, `hasNextPage:false` — a legitimate empty read.
- **Envelope:** `{status_code, data:[…], meta:{page, limit, page_size, hasNextPage, cursor}, dataset_metadata}`.
- **Paging:** `page_size` max **100,000** (`page_size=500000` → 400 "Page size must be ≤ 100000");
  `page=N` (1-based). Rows come back ordered by time then entity (verified on two datasets).
- **`end_time` is EXCLUSIVE** (`05:00–06:00` on 5-minute data → 12 rows, `05:00`…`05:55`).
- **`timezone=market`** returns `*_local` columns as ISO with the ISO's offset
  (`2026-11-18T00:00:00-05:00`) and `*_utc` with `+00:00`. The `*_local` columns are not in
  `dataset_metadata.all_columns`. dbo stores `*_local` as the **wall clock with the offset
  dropped** and `*_utc` as UTC; arm does the same.
- **Dotted names** (NYISO: `load.capitl`, `fuel_mix.hydro`, `btm_solar.nyc`, …) map to `_`.
- **Keys:** `dataset_metadata.primary_key_columns`. Four "latest-only" forecast datasets
  (`caiso/miso/pjm/spp_load_forecast`) declare `interval_start_utc` alone, i.e. the vendor keeps
  only the latest vintage; we add `publish_time_utc` so each vintage is kept (legacy behaviour).
- Datasets carry `data_frequency` (`5_MINUTES`, `1_HOUR`, `ERCOT_SCED_RUN`, `IRREGULAR`, …) and
  `publish_time_column` / `time_index_column`.

**Key verification** (NUCORE rule: a key is verified only over complete populations): every
key below was checked for duplicates **within each complete legacy pull** — 486–588 pulls per
forecast table (dbo keeps every pull), every staged pull for the actuals — **zero** duplicates
on all 44. `spp_solar_and_wind_forecast_mid_term` needs `baa` (0 dups with it in staging,
44,879 duplicate groups without it in dbo, where `baa` was never stored).

## 3. Schema (GENERATED — `scripts\Generate-GridStatusIOArmSchema.ps1`)

The generator reads the live dbo catalog (names/order/types of existing columns, view shapes)
and the vendor metadata (keys, missing columns). Never hand-edit its outputs:

| File | Content |
|---|---|
| `sql/GridStatusIO/001_CreateGridStatusIOArmTables.sql` | 44 `arm.<table>` |
| `sql/GridStatusIO/002_CreateGridStatusIOTvpTypes.sql` | `arm.<table>_Type`, each with the table's PK |
| `sql/GridStatusIO/003_CreateGridStatusIOProcedures.sql` | `arm.usp_Merge_<table> @Records` |
| `sql/GridStatusIO/999_DropGridStatusIOObjects.sql` | arm-qualified drop |
| `sql/GridStatusIO/cutover/01_CopyDboHistoryToArm.sql` | history copy |
| `sql/GridStatusIO/cutover/02_RepointDboViewsToArm.sql` | views → arm |
| `sql/GridStatusIO/cutover/99_RevertDboViewsToDbo.sql` | rollback |
| `src/DataLoader.GridStatusIO/GridStatusIOColumns.Generated.cs` | column registry (same model as the SQL) |

Each arm table: `Id INT IDENTITY` (views expose it) · `RecordDate DATETIME` (first written,
legacy meaning) · dbo's vendor columns in dbo order and types · **new** vendor columns ·
`ReportDate DATETIME` (forecast tables only, §5) · `ModifiedAtUtc DATETIME2(3)` ·
**clustered PK = business key** (time index first). `API_Info_Log_Id` is gone.

New vendor columns: `caiso_lmp_day_ahead_hourly.ghg`, `miso_fuel_mix.battery_storage`,
`spp_fuel_mix_detailed.energy_storage_market` / `energy_storage_self`,
`spp_solar_and_wind_forecast_mid_term.baa` (a key column).

Merge proc: insert new keys; update a matched row **only if a value differs** (`EXCEPT`,
NULL-safe) and stamp `ModifiedAtUtc`; **never update `ReportDate`**; never delete; returns
inserted + changed (a no-op re-read returns 0 — correct, not a bug).

## 4. Loader

Modelled on **NUCORE** (`src/DataLoader.NUCORE/`): one pipeline per dataset over the standard
`LoaderPipelineBase`, a descriptor registry, a generated column registry, a generic row builder
and a generic TVP sink. Pipelines are independent: one dataset failing must not cost the others.

### 4.1 Work units — four modes (reshaped 2026-12-01 for the key's budget, §4.1a)

Loader runs **hourly** (one scheduled task `\DLP\GridStatusIO`). Central = `America/Chicago`.

**The correction pass** (every interval mode, scheduled runs) covers the Central days
`today−DaysBack … today+LastDayOffset` as **one unit per span**, not one per day: the days
D ≤ today−`SettledAfterDays` form the settled span (stable key), the newer days the hot span
(key carries the Central run date, so it is re-read once a day). With the shipped 10/11 every
day is hot: ONE unit `"{ds};days={today−10}..{yesterday};run={yyyyMMdd}"` a day instead of 10,
and every day is still read 10 times, D+1 … D+10 (a test counts it).
A one-day span keeps the old `day=` key; a longer one is `days=A..B`.

| Mode | Scheduled units | Resume key |
|---|---|---|
| `DailyIntervals` (actuals) | the correction pass | as above |
| `HourlyIntervals` (real-time) | ONE "recent" unit `[floor(nowUtc)−RecentHours, floor(nowUtc)−LagHours)` per run + the correction pass (not gated by `EarliestHourCentral`) | recent: `"{ds};recent;run={UTC yyyyMMddHH}"` |
| `DayAhead` (ercot_spp_day_ahead_hourly, caiso_lmp_day_ahead_hourly) | for delivery days today and tomorrow, one unit per slot in `DayAheadSlotsCentral` (14, 18) whose instant — D−1 at that Central hour — has passed; the LAST slot is also rebuilt for the 7 previous delivery days (skipped before any request if done, retried if failed); + the correction pass unless `NoCorrections` (CAISO). ⚠ The window is the delivery day in the **market's** zone (`MarketTimeZone`: Pacific for CAISO) — a Central window on CAISO holds D−1's last 2 hours, so the last slot's must-have-rows check would pass on them while D was unpublished | `"{ds};da=yyyy-MM-dd;slot=HH"` (stable: each slot read once) |
| `DailySnapshot` (forecasts, EIA inventory) | one unit `[today+WindowStartDays, today+WindowEndDays)` | `"{ds};report=yyyy-MM-dd"` (re-read once a day, retried hourly until it succeeds) |

- `DailyIntervals` and `DailySnapshot` units are built only when the Central hour is
  **≥ `EarliestHourCentral` (default 5)** — the legacy daily run was 05:07. Before that a run
  builds zero units for those datasets (logged, not an error).
- Central-day windows are DST-correct (23h / 25h days) — convert through `TimeZoneInfo`, never
  a fixed offset. Hourly windows are pure UTC.
- **Backfill** = `Loaders:GridStatusIO:BackfillFrom` / `BackfillTo` (Central days, inclusive),
  set for one run via `DATALOADER_Loaders__GridStatusIO__BackfillFrom` / `__BackfillTo` (date-only
  values; both or neither, else the run fails). Interval datasets build the range IN ADDITION to
  their scheduled units (de-duplicated by key), split settled/hot as above and cut into
  `BackfillChunkDays` (10) chunks — so a backfill run never skips a day-ahead slot. In the
  scheduled correction pass settled days are always ONE-DAY units (stable keys even when
  `DaysBack` > `SettledAfterDays`); only the hot span is one multi-day unit.
  ⚠ **The loader ignores `LoaderRunContext.DateFrom/DateTo`.** The host fills them on EVERY run
  from `Platform:DefaultDaysBackStart` (90), so honouring them (as the first build did) made
  every ordinary run a 91-day backfill — that is what the 2026-11-19 "backfill" was: the arm
  tables' data starts at exactly 2026-08-22.
- **Empty reads** are decided per unit (`EmptyFails`): a settled span, a multi-day hot span, a
  snapshot and the LAST day-ahead slot fail on `data: []` (retried next run); a single hot day,
  the recent unit and an earlier day-ahead slot may be empty. Never for `ExpectsRows=false`.

### 4.1a Budget (the shared key, measured 2026-11-19 / 2026-12-01)

Vendor limits per key: **blocked at 10,000 requests** per calendar month (UTC) until the 1st
(the account page says 1,000; not enforced so far), **50M rows/month**, **1,200 requests/hour**.
The legacy loader used 4.5k–6.2k requests/month.

**Owner limit (2026-12-01): 100 requests per Central day, HARD.** `DailyRequestLimit` (100) is
enforced by `GridStatusIOBudgetHandler`, which sits INSIDE the Polly policy so every send — each
page and each retry — first reserves one request in `arm.ApiRequestBudget` through
`arm.usp_ReserveApiRequest` (`sql/GridStatusIO/005`, hand-written). At the cap it trips the
quota guard: the run stops exactly as on a 429 (remaining units make no request, open no
load-log row) and resumes after Central midnight. It **fails closed**: if the budget cannot be
checked (005 not deployed, DB down) no request is sent. Deploy 005 BEFORE the release.
`SELECT * FROM arm.ApiRequestBudget` shows each day's `Requests` and `Refused`.

Steady state, from `GridStatusIOWorkUnitTests.SteadyStateUnitsPerDatasetPerDay`:

| Datasets | Units/day each | Total/day |
|---|---|---|
| 17 DailyIntervals | 1 (whole 10-day window; `SettledAfterDays` 11) | 17 (+1 page: miso_lmp's window is 101,760 rows) |
| 3 HourlyIntervals | 8 recent (3-hour UTC slots, `RecentEveryHours` 3) + 1 | 27 |
| ercot_spp_day_ahead_hourly | 2 slots + 1 | 3 |
| caiso_lmp_day_ahead_hourly | 2 slots (a full day is 2 pages) | 2 (≈3–4 requests) |
| 20 enabled DailySnapshot | 1 | 20 |

≈ **69 units ≈ 72 requests/day**, ≈ 2,200/month, ≈ 15M rows/month — ~28 requests/day of
headroom for retries. Two shape choices bought it: `SettledAfterDays = DaysBack + 1` makes the
whole window hot, so it is ONE request while each day is still read exactly 10 times (with
10/10 the oldest day was a separate settled request — the same 10th read); and the real-time
datasets are read in 3-hour slots instead of hourly (data at most ~3h old).
**Re-cost here before adding units**; a test pins the daily unit total.

A first run after a gap costs more (CAISO's 7-day last-slot retries ≈ 14 pages, ERCOT DA ≈ 7);
a backfill on top will hit the cap and finish the next day, unless the run raises
`DATALOADER_Loaders__GridStatusIO__DailyRequestLimit` for itself.

### 4.2 Request

`GET {BaseUrl}/datasets/{dataset}/query?start_time={UTC ISO Z}&end_time={UTC ISO Z}&timezone=market&page_size={PageSize}&page={n}` + the descriptor's
filter params; header `x-api-key`. Filters are given as name/value pairs and URL-encoded
(legacy appended raw strings with spaces: `filter_value=Resource Node`).

### 4.3 Status matrix

| Response | Meaning | Action |
|---|---|---|
| 200, `data:[]`, `hasNextPage:false` | legitimate empty window **only for a HOT interval unit** (vendor ingestion lag) or a dataset with `ExpectsRows=false` (EIA inventory) | unit succeeds, 0 rows |
| 200, `data:[]` for a SETTLED unit or a snapshot of an `ExpectsRows` dataset | the vendor had nothing for a window that must have data (outage) — succeeding would mark it done forever | **fail the unit** (retried next run) |
| 3xx | redirects are NOT followed (`AllowAutoRedirect=false`): .NET re-sends custom headers like `x-api-key` to the new host | fail, no retry |
| 200 with rows | data | parse/validate |
| 400 | invalid key **or** bad parameter (both deterministic) | fail unit, **no retry** |
| 401 | missing key | fail unit, no retry |
| 403 whose detail says "limit" | request QUOTA of the shared key exhausted | fail unit, **stop the run** (remaining units and datasets not attempted, no load-log rows), no retry |
| 403 otherwise | key not entitled to this dataset | fail unit, no retry; other datasets continue |
| 404 | dataset no longer exists | fail unit, no retry |
| 429 | hourly RATE limit of the shared key (1,200/hour) | fail unit, **stop the run**, no retry (a 2/4/8 s backoff cannot outlast an hourly limit and spends more of the key) |
| 408 / 500 / 502 / 503 / 504, timeouts | transient | retry (Polly, per-attempt timeout, `client.Timeout = Infinite` — the EIA lesson); each retry waits for the request throttle |

### 4.4 Validation (each failure fails the unit loudly — none may drop rows silently)

- Every key column non-null.
- `TimeColumn` value inside the requested window `[start, end)` — catches a vendor that clamps
  or ignores the window (AGSI lesson). Skipped for `DailySnapshot` on EIA (`period` is a month
  start and can precede the window start): apply only when the descriptor says so.
- **No key repeats across pages** of one unit (would mean unstable paging, the NUCORE ~2.6% loss).
  A key repeated *within* a page also fails (the TVP's PK would reject it anyway).
- Page count ≤ `MaxPages` (default 50).
- **Unknown JSON field** (not in the registry) → fail the unit naming the field, unless
  `FailOnUnknownColumns=false`. That is how the next vendor column gets noticed instead of
  silently dropped (defect 5). Fix = re-run the generator.
- A registry column absent from a row → NULL (non-key only). But a non-key column absent from
  **every** row of a non-empty page fails the unit: the merge would otherwise NULL out values
  already stored, on every re-read, for a column the vendor dropped.
- The duplicate-key guard compares keys **as SQL does** (case-insensitive, trailing spaces
  ignored, DATETIME rounded to 1/300 s) — two keys distinct in C# but equal in SQL would
  otherwise land in different TVP batches and the second MERGE would overwrite the first.
- A page's body download and JSON parse are retried as a unit (truncated/stalled bodies are
  transient) and bounded per attempt — the Vulcan truncated-NDJSON lesson.

**Correction horizon (platform default `DaysBack 10` / `SettledAfterDays 10`).** Every interval
dataset re-reads its last 10 Central days once per day: a day stays hot while
D > today − `SettledAfterDays`, so vendor corrections are upserted, and the day leaving the
window gets one final settled read. Hourly datasets get this as a separate daily pass of day
units; their recent unit exists for freshness only, and the day pass is also what fills any hour
a run outage longer than `RecentHours` left out. AESO keeps its legacy 12/12 as a per-descriptor FLOOR (`MinDaysBack` /
`MinSettledAfterDays`): the settings can widen a dataset's horizon, never narrow it. A vendor
correction older than the horizon is not re-read; backfill it with a run window
(`DateFrom`/`DateTo`).
- String longer than its VARCHAR length → fail (never truncate).
- Integer columns (`int`/`smallint`/`tinyint`) range-checked.

### 4.5 Parsing

DateTime: `DateTimeOffset.Parse(…, InvariantCulture, AssumeUniversal)`; a column whose name ends
`_local` stores `.DateTime` (wall clock, offset dropped), every other one `.UtcDateTime`.
Date: `.Date`. Float: JSON number or numeric string. Varchar: string, or a number rendered
invariant. JSON `null` → DBNull.

### 4.6 Sink

One generic sink over `SqlSinkBase`: TVP `arm.<table>_Type`, proc `arm.usp_Merge_<table>`, rows
built in generated column order. Writes in batches of `BatchSize` (default 20,000) — safe,
because the merge is an upsert. Forecast rows carry `ReportDate` (§5).

### 4.7 Settings (`Loaders:GridStatusIO`)

`ConnectionString` (`Database=GridStatusIO`, Integrated Security) · `ApiKey: "SEE_DB"` ·
`BaseUrl: https://api.gridstatus.io/v1` · `PageSize 100000` · `MaxPages 50` ·
`RequestDelayMs 4000` (spacing between EVERY request start — pages and Polly retries alike —
loader-wide: ≤ 900 requests/hour, leaving ~300/hour of the vendor's 1,200 for the legacy loader
that shares the key; the module warns below 3000) ·
`HttpTimeoutSeconds` · `RetryCount` · `RetryDelayMs` · `WorkUnitTimeoutSeconds` (must exceed
`(RetryCount+1)×HttpTimeoutSeconds + backoff`, times `MaxPages` is not required — test the
single-request bound like EIA) · `MaxConcurrentWorkUnits 1` · `EarliestHourCentral 5` ·
`DaysBack 10` · `SettledAfterDays 11` · `RecentHours 3` · `RecentEveryHours 3` · `DailyRequestLimit 100` · `BackfillChunkDays 10` ·
`BackfillFrom`/`BackfillTo` (empty) · `FailOnUnknownColumns true` ·
`BatchSize 20000` · `DatasetEnabled` (dictionary; overrides the descriptor default).

Loader ships **out of `Platform:EnabledLoaders`** until deployed (build-only posture).

## 5. ReportDate (forecast views)

The 18 forecast views expose `ReportDate` and `IsForecast = interval_start_utc > ReportDate`.
dbo derived `ReportDate` from `dbo.API_Info_Log.API_Date` — the run's day anchored at
**05:00 UTC**, text `yyyy-mm-ddThh:mi:ss+00:00`. Without that log:

- arm stores `ReportDate` on the row = the **report day (Central date) at 05:00**, as a
  `DATETIME` meaning UTC — the same anchor the legacy loader wrote;
- it is set when a vintage is **first** inserted and never updated (the proc enforces it);
- the view renders it back into the legacy text format.

Consequence (the one consumer-visible change): dbo appended the same vintage once **per daily
pull**, so a vintage appeared under several ReportDates. arm keeps each vintage **once**, under
the day it was first seen. "Latest forecast as of day X" is now
`MAX(publish_time_utc) WHERE publish_time_utc <= X`, not `ReportDate = X`. For the
`publish_time=latest` datasets (a new vintage every day) the views look the same.

`ercot_load_by_forecast_zone` has a forecast-style view but **no publish column** (key =
`interval_start_utc`); it still gets `ReportDate` = first-seen day.

## 6. Dataset descriptors (hand-written in code; seeded once from `dbo.API_Info`, 2026-11-19)

| Dataset (= table) | Mode | Window / range | Filters | Enabled |
|---|---|---|---|---|
| spp_fuel_mix_detailed, pjm_fuel_mix, miso_fuel_mix, ercot_fuel_mix, caiso_fuel_mix, caiso_load, miso_load, pjm_load, spp_load, miso_zonal_load_hourly, pjm_lmp_day_ahead_hourly, miso_lmp_day_ahead_hourly, aeso_daily_average_pool_price | DailyIntervals | DaysBack/SettledAfterDays from settings (10/10), LastDayOffset −1 | pjm_lmp: `location_type in ZONE,HUB`; miso_lmp: `location_type = Hub` (no operator) | yes |
| aeso_fuel_mix, aeso_interchange, aeso_supply_and_demand, aeso_load | DailyIntervals | floors MinDaysBack 12 / MinSettledAfterDays 12 (legacy re-read 12 days every run), LastDayOffset −1 | — | yes |
| ercot_spp_real_time_15_min | HourlyIntervals | recent 3h + daily correction pass (10/10) | `location_type != Resource Node` | yes |
| ercot_lmp_by_settlement_point | HourlyIntervals | recent 3h + daily correction pass (10/10) | `location in HB_NORTH,HB_HOUSTON,HB_SOUTH,HB_WEST,PLN_ALL` | yes |
| nyiso_standardized_hourly | HourlyIntervals | recent 3h, LagHours 1 + daily correction pass (10/10) | — | yes |
| ercot_spp_day_ahead_hourly | DayAhead | slots 14, 18 Central on D−1 + daily correction pass (10/10) | `location_type != Resource Node` | yes |
| caiso_lmp_day_ahead_hourly | DayAhead | slots 14, 18 Central on D−1, **no correction pass** | `location_type in Trading Hub,Node` | yes |
| caiso_load_forecast, ercot_load_by_forecast_zone, ercot_load_forecast_by_forecast_zone, miso_load_forecast, pjm_load_forecast, spp_load_forecast, pjm_solar_forecast_hourly, pjm_wind_forecast_hourly, ercot_solar_actual_and_forecast_by_geo_region_hourly, ercot_wind_actual_and_forecast_by_geo_region_hourly, miso_solar_forecast_hourly, miso_wind_forecast_hourly, spp_solar_and_wind_forecast_mid_term | DailySnapshot | −1 … +7 | `publish_time=latest` | yes |
| pjm_load_forecast_hourly, caiso_load_forecast_7_day | DailySnapshot | −1 … +7 | — (all vintages) | yes |
| aeso_load_forecast | DailySnapshot | −12 … +15 | — | yes |
| aeso_solar_forecast_7_day, aeso_wind_forecast_7_day | DailySnapshot | −12 … +7 | — | **no** (inactive in legacy since 2026-10-21) |
| eia_monthly_generator_inventory_{retired,planned,operating,canceled_or_postponed} | DailySnapshot | −180 … +1, no window check on `period` | — | yes |

Filter syntax: `filter_column`, `filter_value` (comma list), `filter_operator` (`in`, `!=`, or
omitted = equality). Copy them exactly as above.

Deliberate deviations from legacy scheduling (owner decisions 2026-12-01):
- **The two day-ahead datasets are read twice a day, not hourly.** Legacy read each delivery
  hour as it passed (24 requests/day each); DA data is published once on D−1, so the hourly
  reads were all re-reads. Tomorrow's prices now arrive a day earlier than legacy delivered them.
- **`caiso_lmp_day_ahead_hourly` has NO correction pass** — an exception to the 10/10 default.
  It returns ~188k rows/day (80% of all GridStatusIO volume); a 10-day re-read alone would be
  ~56M rows/month, over the key's 50M cap. A vendor correction to CAISO DA after the 18:00
  read is not picked up unless backfilled. (Legacy `PeriodStart −1000` + `AllowRerun` made
  24 requests/day in practice.)
- The EIA datasets read one 180-day window (paged) instead of 182 one-day windows (177 of them
  empty every day).

## 7. Cutover

1. **DEPLOY SQL** 001 → 002 → 003 (creates empty arm objects; nothing that is read changes), then **005** (daily request budget — the loader makes no request without it).
2. **Insert** the API key into `core.Param` for `SEE_DB` (ask the owner; never via chat).
3. **Release** the loader, enable it, add it to `Platform:Watchdog:Loaders`, create the
   `\DLP\GridStatusIO` hourly task. Shadow-run alongside legacy; compare (add GridStatusIO to
   `scripts\Generate-ArmToDboComparison.ps1` once arm is deployed).
4. **Disable** `\ETL Tools\Grid Status IO` and `\ETL Tools\Grid Status IO Hourly`.
5. Run **`cutover/01`** (history; resumable; ~12 GB), then **`cutover/02`** (views).
   Rollback = `cutover/99` (committed copy from before the cutover).
6. Later: retire `staging.*`, the legacy procs, `dbo.API_*`, and eventually the dbo tables.

`spp_solar_and_wind_forecast_mid_term`'s dbo history cannot be copied (no `baa`), so after
step 5 its view shows only what DLP loaded. Open question for the owner.
