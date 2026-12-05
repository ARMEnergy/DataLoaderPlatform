# Hyperion loader — design (absorbs `etl-tools\Hyperion_API`)

Status 2026-12-02: designed and built, build-only. Not deployed; no arm object exists on
`ARMH-OPSDB01` yet. Every fact below was read from the live catalog (SELECT only) or from
small live API probes (read-only POSTs) on 2026-12-02.

**Owner decisions (2026-12-02):**
1. New schema **`arm`** in DB **`Hyperion`**. Each arm table is its dbo twin — same name,
   same columns, order and types — and the `dbo.v_*` views are re-pointed at it (cutover/02).
   The collation is case-insensitive, so `ARM` and `arm` are the same schema; `arm` matches
   every other loader.
2. **Denormalised: arm stores names, not `dims` ids** (revised the same day; the first build
   kept dbo's `*Id` columns and shared `dims`). Where dbo has `CountyId`, arm has `County` —
   the column name the view already exposes — so each re-pointed view is a plain SELECT with
   an unchanged column list. arm never reads or writes `dims`; only cutover/01 reads it, once,
   to turn dbo's history ids into names. Why: no consumer sees the ids (the views return
   names), a dims name is never corrected in place (a rename is a new id), and sharing dims
   meant whole-table locks on unindexed `dims.Name`, deadlock exposure to the legacy procs,
   and smallint ids (Field, Formation) already half used. The storage cost is paid back by
   PAGE compression on the three big tables (SQL Server 2022 Standard).
3. **No row is dropped for a NULL dimension.** Every non-key column is nullable. (The legacy
   procs INNER JOIN, which is why FracCrews has loaded nothing since 2026-05 — §1.)
4. **Backfill the known gaps** once deployed: ProductionByWell from 2025-10, FracCrews from
   2026-05, every other date-windowed endpoint from 2026-11-01 (§6).
5. Tracking is the platform's (`core.LoadLog` work units). Nothing in the new path reads or
   writes `dbo.API_Info`, `dbo.API_Info_Log`, `dbo.API_Log`, `dbo.API_Parameters` or `raw.*`.

🔒 dbo in the same database holds ~84M live rows in tables with **identical names**
(`dbo.ProductionByWell` vs `arm.ProductionByWell`). Every statement in `sql/Hyperion/` is
`arm.`-qualified, and `999` drops only arm objects — never `dims`, `dbo` or `raw`.

---

## 1. The legacy loader (what is being replaced)

A ~1,000-line .NET 9 console app (`Program.cs`). For each active `dbo.API_Info` row it builds a
period list, POSTs `{start_date, end_date, pagination:{start}}` to
`https://hyperion.api.synmax.com//v3/<endpoint>` with header `access_key`, bulk-copies every
page as strings into an auto-widening `raw.<Table>`, then `dbo.usp_<Table>_Process_Raw` adds new
names to `dims.*`, resolves them to ids, MERGEs into `dbo.<Table>` and deletes raw rows older
than a month. Deployed at `C:\ETL_Tools\Hyperion_API\` (exe dated 2025-12-01), run as
`sqltask_svc` by:

| Task | Trigger | Action |
|---|---|---|
| `\ETL Tools\Hyperion_API` | daily 05:15 | `Hyperion_API.exe`, then `sqlcmd … EXEC dbo.usp_Process_Raw` |
| `\ETL Tools\Hyperion_API Hourly` | 07:15, hourly for 12h | `Hyperion_API.exe 1` (endpoints with `IsHourlyRun=1`: DailyProduction only), then the same sqlcmd |

Inventory (2026-12-02): 14 `API_Info` rows, 10 active; ~84M dbo rows (ProductionByWell 50.5M /
5.9 GB, ShortTermForecast 28.6M / 3.3 GB, DucsByOperator 3.1M, Rigs 860k, FracCrews 331k,
Wells 110k, DailyProduction 98k, Completions 45k, DailyFrackedFeet 18k, LongTermForecast 3.6k);
10 views `dbo.v_<Table>` read by 34 `db_datareader` members (incl. `powerbi_svc`,
`PricingReport_svc`, `UA-Balance_svc`). `raw.ShortTermForecastHistory` holds 91.6M rows (15 GB)
from an inactive endpoint.

Defects found — all verified against live data and the API on 2026-12-02:

| # | Legacy defect | Effect | New loader |
|---|---|---|---|
| 1 | The daily run asks for **yesterday only, once**. The vendor publishes days later (rigs/frac crews ~2 days, DUCs ~2 weeks, production months over many months) | ~98% of daily requests return 0 rows and are never asked again. dbo stops at **2026-11-14** for Rigs/Completions/DUCs/DailyFrackedFeet while the API has data through 11-30 | Every run re-reads a correction window per endpoint, sized to its lag (§4) |
| 2 | ProductionByWell's `date` is a month start, and asking for one day gets it only on the 2nd of a month | **Nothing loaded since 2025-11-01**; the API holds 10.27M rows since 2025-10 that dbo lacks | Month units, the last 6 months re-read weekly (§4) |
| 3 | The procs INNER JOIN every dimension | The vendor has sent `service_company = NULL` since ~2026-05: **every FracCrews row is dropped** (dbo stops at 2026-05-20) while `API_Info_Log.IsProcessed = 1`. ShortTermForecast loses ~3.2% of each vintage (23,969 of 758,301 on 2026-11-30) | Names stored on the row, every non-key column nullable (owner decisions 2–3) |
| 4 | Errors are swallowed: a failed MERGE still marks the batch processed; non-200 returns null; both tasks exit 0 | Silent loss | Status matrix §3; failures land in `core.LoadLog` → notifications/watchdog |
| 5 | Credential in plaintext in `dbo.API_Parameters.Access_Token`; an older token committed in a code comment | | `SEE_DB` → `core.Param(LoaderName='Hyperion', ParamName='AccessKey')` |
| 6 | Source in git ≠ what runs: the committed `PopulateAPIs` has `WHERE Id = 3--` left from debugging | | n/a |
| 7 | Merge-update predicates are NULL-unsafe (`(S.x IS NOT NULL AND D.x IS NULL)` twice, never the reverse), so a value the vendor clears is never cleared | | `EXCEPT`-based, NULL-safe change detection |

Also observed: at 09:18 on 2026-12-02 someone altered `usp_DailyProduction_Process_Raw`
(the run failed with `Invalid object name 'dbo.DailyProduction2'`), and `dbo.DailyProduction`
was rebuilt from 2018 the day before, with the previous table kept as `dbo.DailyProduction_OLD`.
cutover/01 copies whatever `dbo.DailyProduction` holds when it runs.

## 2. Vendor behaviours (live-verified 2026-12-02)

- **Request:** `POST https://hyperion.api.synmax.com/v3/<endpoint>`, header `access_key`, body
  `{"start_date":"yyyy-MM-dd","end_date":"yyyy-MM-dd","pagination":{"start":N}}`.
  LongTermForecast takes no dates (`{"pagination":{"start":N}}`).
- **`end_date` is INCLUSIVE** (`2026-11-20..2026-11-20` → that day's 19 DailyFrackedFeet rows;
  `..11-21` → 38).
- **Pages are fixed at 10,000 rows.** `pagination.page_size` in the request is ignored.
- ⚠ **`pagination.total_count` is only true on the FIRST page.** Asked at `start=20000` the
  same 23,526-row query answered `total_count: 1`. The reader takes the total from `start=0`
  and never re-reads it.
- ⚠ **A malformed request answers HTTP 200**: `start_date: "garbage"` → `{"data":[],
  "pagination":{}}`. A missing `total_count` therefore fails the unit — it is not an empty day.
- **A reversed range answers 200 with nothing** (`total_count: 0`). The loader never builds one.
- **Empty window** (the future): 200, `data: []`, `total_count: 0`.
- **Auth:** a bad key → **401, empty body**. Unknown endpoint → 404 (HTML body).
- **Latency:** most pages 0.5–10 s; productionbywell ~30–40 s per page; a one-day wells
  request has taken 27 s. `HttpTimeoutSeconds` is 300.
- **What the window filters**, per endpoint (the field the reader checks every row against):

| Endpoint | Window field | Notes |
|---|---|---|
| dailyproduction, dailyfrackedfeet, ducsbyoperator, fraccrews, rigs | `date` | |
| completions | `start_date` | `end_date` fills in days later (32 of 34 rows for 2026-11-20 still NULL on 12-02) |
| wells | `spud_date` | `completion_date`, `production_first_date` fill in months later |
| shorttermforecast | `date` (forecast month, a month start) | serves only the **latest vintage** (`forecast_run_date` 2026-11-30 for every month asked); ~758k rows per forecast month |
| productionbywell | `date` (production month, a month start) | recent months are still filling (2026-10: 181k rows; 2026-11: 40k zero-gas placeholders; a settled month: 0.75–1.0M) |
| longtermforecast | none | 3,336 rows, whole snapshot |

- **Publication lag** (2026-12-02): rigs, fraccrews, dailyfrackedfeet through 11-30 (2 days);
  ducsbyoperator through 11-16 plus a partial 11-17 (~15 days); productionbywell months fill
  over 6+ months.
- **Keys** — every dbo merge key is enforced by a unique index with zero duplicates, and
  re-verified within complete pulls (NUCORE rule): ShortTermForecast `(api, date,
  forecast_run_date)` over all 758,301 rows of the 11-30 vintage; every retained `raw.*` pull
  of the other endpoints; ProductionByWell `(api, date)` over the complete 2026-10 month
  (see `docs/apis/Hyperion.md`). Wells' key is `(api, spud_date)`: `api` alone repeats 1,978
  times in dbo.
- `ducsbyoperator.operator_name` is NULL on ~0.75% of rows; the legacy maps it to the
  `dims.Operator` member `'N/A'` (Id 0), and it is part of the key. arm stores `'N/A'` too.

## 3. Status matrix

| Response | Meaning | Action |
|---|---|---|
| 200, numeric `pagination.total_count` on page 1, `data` array | data (possibly empty) | page on |
| 200 without `pagination.total_count` on page 1 | malformed request (vendor answers 200) | fail unit, no retry |
| 200, 0 rows, `total_count: 0` | empty window | succeed only where the unit allows it (§4 "Empty"); otherwise fail so it is retried |
| a page with 0 rows before `total_count` is reached, or more rows than `total_count` | unstable paging | fail unit |
| 3xx | not followed (`AllowAutoRedirect=false`; `access_key` is a custom header .NET would re-send) | fail, no retry |
| 401 | bad or missing key | fail unit, **stop the run** (every endpoint shares the key) |
| 400 / 403 / 404 | deterministic | fail unit, no retry |
| 408 / 429 / 5xx / timeouts / truncated body | transient | retry (Polly, per-attempt timeout, `client.Timeout = Infinite`) |

## 4. Work units

The loader runs **hourly at :15, Central 05:15–20:15** (owner, 2026-12-04; the legacy ran
daily 05:15 plus hourly 07:15–18:15). Every run is the same command; nothing tells a run
whether it is "daily" or "hourly". The work-unit keys decide:
- a **daily** unit's key carries the Central DATE (`run=yyyyMMdd`), so the first run on/after
  `EarliestHourCentral` (5), normally 05:15, does it, every later run that day finds it done and
  skips it before any request, and a failed one is retried by the next hourly run;
- the **hourly** unit (DailyProduction, `Intraday`) carries the Central HOUR (`run=yyyyMMddHH`),
  so every run from `EarliestHourCentral` to `IntradayLastHourCentral` (20) gets a fresh one.

Central = `America/Chicago`; `today` is the Central date of the run's start.

| Endpoint | Mode | Units per scheduled run | Resume key |
|---|---|---|---|
| dailyproduction | `Intraday` | one, `[today−15, today]`, in Central hours 5–18 (legacy re-read 15 days every hour) | `dailyproduction;days=A..B;run=yyyyMMddHH` |
| dailyfrackedfeet, rigs, fraccrews | `DailyWindow` | one, `[today−DaysBack, today]` (`DaysBack` 10) | `{ep};days=A..B;run=yyyyMMdd` |
| ducsbyoperator | `DailyWindow` | as above, floor `MinDaysBack` **30** (~15-day lag) | as above |
| completions | `DailyWindow` | floor **60** (`end_date` arrives later) | as above |
| wells | `DailyWindow` | floor **365** (completion/first-production dates arrive months later; ~7 rows per spud day, so 1–2 pages) | as above |
| longtermforecast | `Snapshot` | one, no dates | `longtermforecast;run=yyyyMMdd` |
| shorttermforecast | `ForecastMonth` | one, forecast month = the current Central month M | `shorttermforecast;month=yyyy-MM;run=yyyyMMdd` |
| productionbywell | `ProductionMonths` | one per month `[M−ProductionHotMonths, M]` (6 → 7 units), re-read once a week | `productionbywell;month=yyyy-MM;week=yyyyMMdd` |

- **Correction horizon.** The platform default (`DaysBack 10`) applies; the descriptor floors
  above (`MinDaysBack`) can only widen it. Every day in the window is re-read daily, so a
  late-published or corrected row arrives on the first run after the vendor has it.
- **ShortTermForecast (legacy-equivalent vintages).** dbo holds, for each vintage, the forecast
  for the month it was loaded in (the 2nd of the month asked for `date = M-01`). The unit
  asks for `date = M-01` and reads page 1:
  - every row's `forecast_run_date` must be the same vintage V (else fail);
  - V ≥ M-01 + `VintageCutoffDays` (15) → V is NEXT month's vintage, published early; this
    month keeps what it has. Succeed with 0 rows (the next month's unit loads V). Vintages are
    stamped around month end but sometimes on the 1st — dbo holds 2025-08-01, 2026-04-01 and
    2026-09-01, each loaded for its own month — or late, so a vintage dated in the first half of
    M belongs to M (a review finding: the first cut used V ≥ M-01 and would have filed those
    under the following month);
  - `arm.ShortTermForecast` already holds `total_count` rows for `(M-01, V)` → succeed, no
    further pages (one request instead of ~76 a day);
  - otherwise read all pages.
  If the vintage for M is published late (after M-01), the previous vintage is loaded first and
  the late one is added when it appears — both are kept (key includes `Forecast_Run_Date`),
  as dbo did on 2025-11-30.
- **ProductionByWell.** Months older than `M−ProductionHotMonths` are settled: read once (by a
  backfill) under `productionbywell;month=yyyy-MM`. The hot months are re-read once a week,
  keyed on the most recent `ProductionRefreshDay` (Saturday) on or before today; a full refresh
  is ~3.5M rows ≈ 350 pages ≈ 3–4 hours. ⚠ While it runs, the loader's overlap lock makes the
  hourly runs skip, so Saturday's DailyProduction updates pause during it.
- **Empty.** A scheduled unit fails on 0 rows (so it is retried on the next run and alerts,
  rather than being recorded done): every scheduled window is 10+ days and every endpoint has
  rows every day (fewest: `dailyfrackedfeet`, 19/day). Exceptions: the current and previous
  production month (still filling), the ShortTermForecast early-vintage case above (0 rows,
  succeeds), and backfill units — except ProductionByWell months from
  `ProductionHistoryStart` (2018-01) on, which are read once under a settled key and so must
  have rows.
- **A NULL key field fails the unit, loudly** (owner decision 3 covers non-key dimensions only).
  A key cannot hold NULL, and inventing a member (as the legacy did for DUC operators) would
  merge distinct rows. None was observed: 0 NULL `county`/`region`/`state_ab`/`sub_region` in
  any retained `raw.*` pull. Cost if it happens: that endpoint's whole window fails every run
  until the vendor fixes the row or the row ages out of the window — visible in `core.LoadLog`
  and the watchdog.
- **Backfill** = `Loaders:Hyperion:BackfillFrom` / `BackfillTo` (dates, both or neither) and
  optional `BackfillEndpoints` (empty = every endpoint that supports it), set for one run via
  `DATALOADER_Loaders__Hyperion__BackfillFrom` etc. `DailyWindow`/`Intraday` endpoints build
  settled units `{ep};days=A..B` in `BackfillChunkDays` (30) chunks; ProductionByWell builds
  settled month units. Snapshot/ForecastMonth endpoints ignore it. Backfill units are ADDED to
  the scheduled ones. ⚠ Like GridStatusIO, the loader ignores `LoaderRunContext.DateFrom/
  DateTo`: the host fills them on every run from `Platform:DefaultDaysBackStart` (90).

## 5. Schema (GENERATED — `scripts\Generate-HyperionArmSchema.ps1`)

The generator reads the live dbo catalog (column names, order, types; view definitions and
their output columns) and a hand-written per-table spec inside it (which vendor field feeds
each column, which `dims` table a dbo `*Id` resolved through, the key). Never hand-edit its
outputs:

| File | Content |
|---|---|
| `sql/Hyperion/001_CreateHyperionArmTables.sql` | 10 `arm.<Table>` |
| `sql/Hyperion/002_CreateHyperionTvpTypes.sql` | `arm.<Table>_Type` — the arm row exactly |
| `sql/Hyperion/003_CreateHyperionProcedures.sql` | `arm.usp_Merge_<Table> @Records` |
| `sql/Hyperion/999_DropHyperionObjects.sql` | arm-qualified drop |
| `sql/Hyperion/cutover/01_CopyDboHistoryToArm.sql` | history copy |
| `sql/Hyperion/cutover/02_RepointDboViewsToArm.sql` | views → arm |
| `sql/Hyperion/cutover/99_RevertDboViewsToDbo.sql` | the live view definitions, verbatim |
| `src/DataLoader.Hyperion/HyperionColumns.Generated.cs` | the TVP column registry |

Each arm table: `Id INT IDENTITY` (every view exposes it) · dbo's columns in dbo order, each
dbo `*Id` replaced in place by a `VARCHAR(150)` name column (`dims.*.Name`'s width) named as the
view exposes it (`County`, `Operator`, `SubRegion`, `ServiceCompany`, `WellboreType`, …) ·
`ModifiedAtUtc DATETIME2(3)` · **clustered PK = the dbo merge key** (its unique index today;
an id in it becomes the name — names compare case-insensitively, exactly as the dims lookup
did) · `UNIQUE (Id)` · `DATA_COMPRESSION = PAGE` on DucsByOperator, ProductionByWell and
ShortTermForecast. Key columns are NOT NULL; every other column is nullable (decision 3).
`DailyProduction.RecordDate` keeps its legacy meaning (set on insert and on every change). No
vendor column is missing from dbo. The generator fails if a re-pointed view would lose a column.

The TVP is the arm row exactly (minus `Id`, `RecordDate`, `ModifiedAtUtc`); the registry also
records which JSON field feeds each column. The merge proc is a single MERGE on the key: it
inserts new keys, updates a row only when a value genuinely differs (`EXCEPT`, NULL-safe),
stamping `ModifiedAtUtc`, never deletes, and returns inserted + changed.

cutover/01 translates dbo history through `dims` (LEFT JOIN on id; an id missing from dims
becomes NULL, as the re-pointed view would show it; a NULL key is counted and not copied) and
keeps one row per name key should two ids ever share a name (none do: every dims table has as
many distinct names as rows, 2026-12-02).

ShortTermForecast's PK is ordered `(Forecast_Run_Date, date, api)` so the vintage check (§4) is
a range seek.

**Type overrides (2026-12-03).** Three dbo types no longer fit the vendor's values (see
`docs/apis/Hyperion.md`, "Field types that drifted"), so the spec's `TypeOverride` widens them:
`Rigs.Wellpad_Id` and `Completions.Wellpad_Id` INT → `VARCHAR(50)`, `ProductionByWell`
`Gas_Daily`/`Oil_Daily`/`Water_Daily` INT → `FLOAT`. Only widenings are accepted by the
generator. cutover/01 `CAST`s those dbo columns into `#batch`, so the key match compares
VARCHAR to VARCHAR and never converts arm's `'C14924'` back to INT. The re-pointed views
`v_Rigs`, `v_Completions` and `v_ProductionByWell` therefore change those columns' types:
a consumer that relies on them being INT (e.g. a Power BI column type) must accept it.
A database deployed before this change needs `sql/Hyperion/hotfixes/2026-12-03_WidenVendorDriftedColumns.sql`,
then 002 and 003 again.

## 6. Cutover and backfill

1. **DEPLOY SQL** 001 → 002 → 003 (empty arm objects; nothing that is read changes).
2. **Insert** the access key into `core.Param(LoaderName='Hyperion', ParamName='AccessKey')`
   (copy of `Hyperion.dbo.API_Parameters.Access_Token`; the owner does it, never via chat).
3. **Release**; enable `Hyperion`; add it to `Platform:Watchdog:Loaders` and the dispatcher
   schedule (cron `15 5-20 * * *`). Shadow-run alongside the legacy tasks; compare.
4. **Backfill** (one run each, off-peak): ProductionByWell `BackfillFrom=2025-10-01`
   (~10.3M rows, ~11 h); FracCrews from `2026-05-01`; the rest from `2026-11-01`.
5. **Disable** both `\ETL Tools\Hyperion_API*` tasks.
6. **Pause** the Hyperion schedule, run **`cutover/01`** (history; resumable; ~84M rows; its
   key check takes `UPDLOCK, HOLDLOCK`, so a concurrent merge cannot fail it, but would block
   behind ~1.5M-row month batches), resume the schedule, then run **`cutover/02`** (views).
   Rollback = `cutover/99`.
   Before the dispatcher schedule exists, add `Platform:RunDeadlineMinutes:Hyperion` sized for
   the Saturday ProductionByWell refresh (3–4 h); run the ~11 h backfill on demand with a
   raised deadline.
7. Later: retire `raw.*` (incl. the 15 GB `raw.ShortTermForecastHistory`), the legacy procs,
   `dbo.API_*`, and eventually the dbo tables. ⚠ `db_datareader` members can read the dbo
   TABLES directly, not only the views; after step 5 those tables stop changing.

## 7. Settings (`Loaders:Hyperion`)

`ConnectionString` (`Database=Hyperion`, Integrated Security) · `AccessKey: "SEE_DB"` ·
`BaseUrl https://hyperion.api.synmax.com/v3` · `HttpTimeoutSeconds 300` · `RetryCount 3` ·
`RetryDelayMs 5000` · `RequestDelayMs 250` · `MaxPages 150` · `WorkUnitTimeoutSeconds 10800` ·
`MaxConcurrentWorkUnits 1` · `EarliestHourCentral 5` · `IntradayLastHourCentral 20` ·
`DaysBack 10` · `IntradayDaysBack 15` · `ProductionHotMonths 6` ·
`ProductionRefreshDay Saturday` · `ProductionHistoryStart 2018-01-01` · `VintageCutoffDays 15` · `BackfillFrom`/`BackfillTo`/`BackfillEndpoints` (empty) ·
`BackfillChunkDays 30` · `BatchSize 20000` · `FailOnUnknownColumns true` · `EndpointEnabled`.

The loader ships **out of `Platform:EnabledLoaders`** until deployed.
