# Vaisala (3TIER + Xweather) forecast loaders — design

Input of record: `docs/apis/Vaisala.md` (live-verified 2026-12-23). This is the hand-off for
DATABASE_DEVELOPER and CODER. Reference implementation to mirror: **`src/DataLoader.MISO/`** and
**`sql/MISO/`** (same database `Misc`, own schema, day units, TVP MERGE returning a changed-row count,
run guard on 401, rate limiter, `.RemoveAllLoggers()`). Where this document is silent, do what MISO does.

## 0. Locked decisions (owner, 2026-12-23)

- **Two loaders, one project.** Loader ids **`Vaisala3Tier`** and **`VaisalaXweather`** (separate run
  locks, schedules, watchdog entries, resume keys and `core.Param` rows). Their code lives in a NEW
  project **`src/DataLoader.Misc/`** (namespace `DataLoader.Misc.Vaisala`, folder `Vaisala/`), the home
  for single-endpoint vendors. A vendor that outgrows it moves to its own project later **without
  renaming its loader**, so keys and secrets survive. NUCORE already ships two `ILoaderModule`s in one
  assembly (`NucoreModule`, `NucoreIntradayModule`); `ModuleDiscovery` finds both.
- Database **`Misc`** (exists; shared with PJM in `dbo` and MISO in `miso`); schema **`vaisala`** for both.
- Tables named by the owner: **`vaisala.Forecast_3TIER_Blend`** and **`vaisala.Forecast_xweather`**.
- Keep **every run** (vintage), keyed by `creation_time`. **All variables** the source offers, one
  column each. **All visible projects**, discovered every run. **Backfill from 2025-01-01**.
- Correction horizon: the standing **`DaysBack = 10` / `SettledAfterDays = 10`**, made cheap by a
  daily token (§6). No exception requested.
- No Mako table and no Mako merge (new feed, not an API_Loader port).
- **Config ships live** (`.claude/skills/new-loader-config`): both loaders are in
  `Platform:EnabledLoaders`, watched at `MaxGapHours` 3 and given a `RunDeadlineMinutes` of 50, so the
  next release carries them. SQL not deployed; the dispatcher schedule is registered disabled.

## 1. The two loaders

| | `Vaisala3Tier` | `VaisalaXweather` |
|---|---|---|
| `BaseUrl` | `https://energy.vaisala.com/api/v2` | `https://api.weatherdesk.xweather.com/services/renewables/v2` |
| Auth | HTTP Basic `ApiUser:ApiKey` | header `X-API-TOKEN: ApiToken` |
| Source (fixed in code, not config) | `3TIER Blend` | `XWEATHER` |
| Project path segment | listing `name` (case-sensitive) | listing `id` (UUID) |
| Table / TVP / proc | `vaisala.Forecast_3TIER_Blend` / `vaisala.Forecast3TierBlendType` / `vaisala.usp_MergeForecast3TierBlend` | `vaisala.Forecast_xweather` / `vaisala.ForecastXweatherType` / `vaisala.usp_MergeForecastXweather` |
| Variables (§7 of the API doc) | 14 | 9 |

Shared code, parameterised by a descriptor (`VaisalaApiDescriptor`: id, base URL, source, auth kind,
project addressing, variable → column map with expected unit, TVP/proc names). One reader, one client
(auth chosen by descriptor), one row type, two sinks.

## 2. SQL contract (DATABASE_DEVELOPER) — exact

Files in **`sql/Vaisala/`**: `001_CreateVaisalaSchema.sql`, `002_CreateVaisalaTvpTypes.sql`,
`003_CreateVaisalaProcedures.sql`, `999_DropVaisalaObjects.sql`, plus
**`sql/Core/hotfixes/2026-12-23_AddVaisala.sql`** (§10). Apply `.claude/skills/sql-use-database` and
`.claude/skills/sql-formatting`: line 1 `USE [Misc];`, line 2 `GO`, then MISO's
`DB_NAME() <> N'Misc'` → `SET NOEXEC ON` guard. 001 creates the schema with
`IF SCHEMA_ID(N'vaisala') IS NULL EXEC(N'CREATE SCHEMA vaisala AUTHORIZATION dbo');` and never creates
the database. 001 also adds `ARM\sqltask_svc` as a `db_owner` user of `Misc` if missing (template in
`.claude/skills/sql-use-database`): on 2026-12-23 it had **no user in `Misc`** and is not sysadmin, so
without it the first write would fail (PJM and MISO have never run there). Every object is `vaisala.`-qualified. Tables `IF OBJECT_ID … IS NULL` guarded; types
`IF TYPE_ID … IS NULL`; procs `CREATE OR ALTER`. No `#temp` tables.

Common:
- Instants are **Central `DATETIMEOFFSET(0)`** (owner rule, as ERCOT): `CreationTime`,
  `InitializationTime`, `HourEndingAt`. No `Utc` suffix on vendor times.
- Measures are **`FLOAT` NULL**. Reason: the values are model doubles spanning 1e-6 (precipitation in
  metres) to 1e5 (pressure in Pa); any single `DECIMAL` scale either destroys precipitation or wastes
  pressure, and `System.Text.Json` double → SQL `float` round-trips bit-exactly, so the `EXCEPT`
  change check (§2.4) is exact. `PrecipitationType` is `TINYINT` NULL (category 0…6).
- Audit columns (table only, never in the TVP): `CreatedAtUtc DATETIME2(3) NOT NULL DEFAULT
  SYSUTCDATETIME()` and `ModifiedAtUtc DATETIME2(3) NOT NULL DEFAULT SYSUTCDATETIME()`, named
  constraints `DF_<Table>_<Column>` (ERCOT's convention).
- Clustered PK with `DATA_COMPRESSION = PAGE` (ERCOT precedent; night-time zeros and constant
  capacity compress well; ≈ 16M rows for 3TIER after the backfill).
- Nonclustered `IX_<Table>_HourEndingAt` on (project column, `HourEndingAt`, `CreationTime`)
  INCLUDE (`PowerMW`), PAGE compressed — serves "latest forecast for hour H" and as-of curves.
- Column order below is the **TVP order**; the table is the TVP columns, then the two audit columns.

### 2.1 `vaisala.Forecast_3TIER_Blend` — PK (`Project`, `CreationTime`, `HourEndingAt`)

| # | Column | Type | API |
|---|---|---|---|
| 1 | `Project` | `NVARCHAR(100) NOT NULL` | listing `name`, exact case |
| 2 | `CreationTime` | `DATETIMEOFFSET(0) NOT NULL` | `creation_time` |
| 3 | `InitializationTime` | `DATETIMEOFFSET(0) NOT NULL` | `initialization_time` |
| 4 | `HourEndingAt` | `DATETIMEOFFSET(0) NOT NULL` | `start_time + i × 3600 s` |
| 5 | `PowerMW` | `FLOAT NULL` | `power` |
| 6 | `PowerP5MW` | `FLOAT NULL` | `power_P5` |
| 7 | `PowerP10MW` | `FLOAT NULL` | `power_P10` |
| 8 | `PowerP50MW` | `FLOAT NULL` | `power_P50` |
| 9 | `PowerP90MW` | `FLOAT NULL` | `power_P90` |
| 10 | `PowerP95MW` | `FLOAT NULL` | `power_P95` |
| 11 | `PowerCapacityMW` | `FLOAT NULL` | `power_capacity` |
| 12 | `RelativePower` | `FLOAT NULL` | `relative_power` |
| 13 | `GlobalTiltedIrradianceWm2` | `FLOAT NULL` | `global_tilted_irradiance` |
| 14 | `AirTemperatureC` | `FLOAT NULL` | `air_temperature` |
| 15 | `AirPressurePa` | `FLOAT NULL` | `air_pressure` |
| 16 | `WindSpeedMps` | `FLOAT NULL` | `wind_speed` |
| 17 | `WindDirectionDeg` | `FLOAT NULL` | `wind_direction` |
| 18 | `PrecipitationM` | `FLOAT NULL` | `precipitation` |

### 2.2 `vaisala.Forecast_xweather` — PK (`ProjectId`, `CreationTime`, `HourEndingAt`)

| # | Column | Type | API |
|---|---|---|---|
| 1 | `ProjectId` | `UNIQUEIDENTIFIER NOT NULL` | listing `id` |
| 2 | `ProjectName` | `NVARCHAR(100) NOT NULL` | listing `name` (attribute, not key) |
| 3 | `CreationTime` | `DATETIMEOFFSET(0) NOT NULL` | `creation_time` |
| 4 | `InitializationTime` | `DATETIMEOFFSET(0) NOT NULL` | `initialization_time` |
| 5 | `HourEndingAt` | `DATETIMEOFFSET(0) NOT NULL` | `start_time + i × 3600 s` |
| 6 | `PowerMW` | `FLOAT NULL` | `power` |
| 7 | `PowerCapacityMW` | `FLOAT NULL` | `power_capacity` |
| 8 | `RelativePower` | `FLOAT NULL` | `relative_power` |
| 9 | `AirTemperatureC` | `FLOAT NULL` | `air_temperature` |
| 10 | `AirPressurePa` | `FLOAT NULL` | `air_pressure` |
| 11 | `WindSpeedMps` | `FLOAT NULL` | `wind_speed` |
| 12 | `WindDirectionDeg` | `FLOAT NULL` | `wind_direction` |
| 13 | `PrecipitationM` | `FLOAT NULL` | `precipitation` |
| 14 | `PrecipitationType` | `TINYINT NULL` | `precipitation_type` |

### 2.3 TVP types

`vaisala.Forecast3TierBlendType` = §2.1 columns 1-18, same names, order, types and nullability, with
`PRIMARY KEY (Project, CreationTime, HourEndingAt)`. `vaisala.ForecastXweatherType` = §2.2 columns
1-14 with `PRIMARY KEY (ProjectId, CreationTime, HourEndingAt)`. (The TVP PK makes a duplicate key in a
batch fail at the TVP insert in .NET; the proc's own duplicate check stays as defence in depth.)

### 2.4 Procs

`vaisala.usp_MergeForecast3TierBlend @Records vaisala.Forecast3TierBlendType READONLY` and
`vaisala.usp_MergeForecastXweather @Records vaisala.ForecastXweatherType READONLY`. Exactly MISO's
pattern: `SET NOCOUNT ON; SET XACT_ABORT ON;` THROW 50001 on a duplicate key in `@Records` (never
de-dup); MERGE on the PK with the target scoped to the batch's projects and `CreationTime` MIN..MAX;
`WHEN MATCHED AND EXISTS (SELECT t.<non-key cols> EXCEPT SELECT s.<non-key cols>)` → update every
non-key column + `ModifiedAtUtc = SYSUTCDATETIME()` (for Xweather `ProjectName` is a non-key column, so a
renamed project updates); `WHEN NOT MATCHED BY TARGET` → insert; **no delete**; return one row, one INT
column `RecordsProcessed` (= inserted + changed rows). Runs are immutable (API doc §6), so a steady-state
re-read reports 0 — correct, not a bug — and `ModifiedAtUtc > CreatedAtUtc` would expose a vendor
restatement.

`999` drops procs → types → tables, all `vaisala.`-qualified, then the schema only if empty.
🔒 Nothing outside `vaisala` may be touched: `Misc.dbo` holds PJM's live tables and `Misc.miso` MISO's.

## 3. Time

- Parse `creation_time`, `initialization_time`, `start_time` with
  `DateTimeOffset.ParseExact(s, "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)`; a value
  without an offset, or with fractional seconds, **fails the unit** (it would change the key's meaning).
- `HourEndingAt[i] = start_time + i × sample_period` computed **on the instant** (`DateTimeOffset`
  arithmetic is absolute), then expressed in Central with
  `TimeZoneInfo.ConvertTime(x, CentralTz)` (`"Central Standard Time"`, the house helper if one exists —
  reuse Core's Central time helper rather than a new one). `CreationTime` and `InitializationTime` are
  converted the same way. Never step a wall-clock `DateTime`.
- `start_time` must be on a whole hour (`Minute == 0 && Second == 0`) and `sample_period == 3600`;
  otherwise fail the unit (the hour-ending semantics were verified only for that shape).
- "Today" is the **Central** date of `context.StartedAtUtc`. The hot tokens (§6) use
  `context.ScheduleClockUtc` (slot, else start), per the platform rule.
- `context.DateFrom` / `DateTo` are **ignored** (log once at Information, as TCEnergy does):
  `Platform:DefaultDaysBackStart` sets them on every run and would silently clip the window to 90 days.

## 4. Reading one unit (one project, one Central creation day `D`)

Window `[from, to)` = Central midnight of `D` → Central midnight of `D + 1`, as instants (23/25-hour
days are handled by the conversion; US transitions are at 02:00, so midnight is never ambiguous).

```
bound = to                                    # exclusive upper bound on creation_time
loop:
  GET {project}/forecasts/{source}?limit=10&variables={requested}&max_creation_time={bound:o, UTC 'Z'}
  validate the page (§5); collapse vendor copies of one run (§5.2 rule 5);
    de-duplicate runs on creation_time (an overlap run is expected)
  keep runs with from ≤ creation_time < to; write them (one TVP batch per page)
  if the VENDOR sent < 10 runs (copies included), or oldest creation_time < from: stop
  if the page added no new run: fail the unit (stuck paging guard)
  bound = oldest creation_time + 1 s          # +1 s: robust against two runs in one whole second
```

- `min_creation_time` is **ignored** by the vendor (API doc §4); the stop is in code.
- Format `max_creation_time` as UTC `yyyy-MM-ddTHH:mm:ssZ` (URL-encode the value).
- For today's unit `to` is in the future, so the first page is simply the newest runs.
- **As built (accepted in review, 2026-12-23):** the reader validates **every page of the unit first**
  and only then writes, in TVP calls of ≤ 10 runs × ≤ 377 hours = ≤ 3,770 rows (≈ 32k rows per unit in
  memory). So nothing is written after a validation failure. The calls are not one transaction: a SQL
  failure on call k leaves calls 1…k−1 committed, which is harmless because the proc is an upsert
  (never a replace) and the failed unit is re-read.
- `requested` = the descriptor's variables that this project's source **offers** (from the listing,
  §5.1), comma-joined in descriptor order. `power` is mandatory (§5.1).
- Units are ordered newest day first, every project for that day (a partial run lands the freshest
  data first for every project).

## 5. Validation (fail the unit, never silently drop)

### 5.1 Per run of the loader (discovery; failure fails the whole run)

1. `GET /projects` → list. Keep entries with `is_group == false && is_region == false`; others are
   logged once at Warning and skipped (aggregate semantics unverified).
2. `Projects` setting empty → all kept projects; else each configured value must match a kept project
   by **exact** `name` (3TIER) or `id`/`name` (Xweather), or the run fails (misconfiguration is loud).
3. Per project, `GET /projects/{p}/forecasts` → the source must be listed (else fail the run: the
   vendor renamed or removed it). `power` must be in its variables (else fail). Descriptor variables
   missing from the listing are **not requested**, stored NULL, and logged at Warning once per
   project per run. Listed variables the descriptor does not know are logged at Information (a new
   vendor variable needs a column — a schema change).

### 5.2 Per page

1. Envelope `project` equals the listing `name` and `source` equals the descriptor source (ordinal).
2. Every run: timestamps per §3; `sample_period == 3600`; `length ≥ 1`; every **requested** variable
   present, `unit` equal to the descriptor's expected unit (ordinal: `MW`, `fraction`, `W m-2`, `C`,
   `Pa`, `m s-1`, `deg`, `m`, `categorical`), and `values.Length == length`.
3. Each value is a JSON number or `null` (→ NULL). A string, bool, object or array fails the unit.
   `precipitation_type` must be an integer 0…255.
4. Runs on a page are strictly decreasing in `creation_time` after rule 5, and every run is strictly
   before the request's `bound`.
5. **Vendor copies of one run (changed 2026-12-24).** The vendor can return two runs with the same
   `creation_time`. The first local backfill failed on Aktina Solar 2025-07-12 07:46:21 CDT: same
   `initialization_time`, `start_time` and `length`, identical `power` and weather series, but different
   `power_P5`…`power_P95` (up to 6.6 MW). The vendor's order of the two was the same in 7 requests over
   4 bounds and two limits. The key holds one, so:
   - a later copy whose metadata and **every non-quantile series** match the run before it is dropped
     and the **first** copy is kept. Quantile series are the descriptor's `IsQuantile` variables:
     3TIER's five `power_P*`, none on Xweather;
   - one Warning per run of the unit's day, logged after paging, gives the most copies any page showed
     and every quantile series that differed (or "identical"). A neighbouring day's copies are that
     day's unit to report;
   - a copy differing in metadata or in any non-quantile series is a different run: the unit fails,
     even when the copy was created on the neighbouring day, because every page read is validated;
   - the overlap run served again on the next page is compared on its values too. If its quantiles
     changed (the vendor's "first" copy is a different one on this request), the earlier page's copy
     stays and a Warning says so;
   - the short-page stop (§4) tests the vendor's count. A full page whose last two places are one run's
     copies holds 9 runs, and stopping there would silently lose the rest of the day;
   - more than 10 runs in one second cannot be paged past with whole-second bounds: the unit fails with
     a message saying so (never seen);
   - a scan of each project's full window (`scratchpad\probes\Vaisala\Scan-Duplicates.ps1`, 2026-12-24)
     found none on either Xweather project (4,403 and 5,559 runs). On 3TIER it found exactly two pairs
     in 2025-01-01 → 2026-12-24 (6,205 pages, ~55,800 runs): 2025-07-12 07:46:21 CDT and 2025-01-14
     08:44:58 CST. Both differ only in the five `power_P*` series.

An empty `forecasts` array is a **legitimate empty read** (before history start, or a vendor gap such as
Lockett 2026-09-29 → 2026-11-03), because §5.1 guarantees every requested variable exists. The unit
succeeds with 0 rows.

## 6. Work units and resume keys

`Start = min(StartDate, todayCentral − DaysBack)`; `End = todayCentral` (today included). One unit per
`(project, D)` for `D ∈ [Start, End]`, newest first. `age = todayCentral − D`.

| Zone | Ages | Key | Re-read |
|---|---|---|---|
| Today | 0 | `{LoaderId}\|{projectKey}\|{D:yyyy-MM-dd}\|run={slot:yyyy-MM-ddTHHzzz}` | every run (hourly token; the offset keeps the two 01:xx hours of the fall-back night distinct) |
| Hot | 1 … `SettledAfterDays` | `{LoaderId}\|{projectKey}\|{D}\|run={slot:yyyy-MM-dd}` | once per Central day (the daily correction pass) |
| Settled | > `SettledAfterDays` | `{LoaderId}\|{projectKey}\|{D}` | never again after one success |

- `projectKey` = the 3TIER project **name** / the Xweather project **UUID** (lower-case `D` format).
  Keys never carry a credential, URL or run id. `slot` = Central time of `ScheduleClockUtc`.
- Today's hourly token is what makes an hourly loader fresh; the daily token makes the 10-day
  correction window cost ~60 requests a day per project instead of ~60 per run. A day's set of runs is
  final once the day ends (runs are immutable and carry their creation time), so the 10-day window is
  the platform default, not a measured need; it also re-asks a vendor-gap day for 10 days.
- An empty read settles like any other read once the day is older than `SettledAfterDays`. Keep a
  test asserting no settled key can be produced for age ≤ `SettledAfterDays`.
- ⚠ Every run enumerates every day since `StartDate` (≈ 720 units per project today), one
  `core.LoadLog` lookup each, even for skipped settled units. After the backfill completes, raise
  `StartDate` (e.g. to ~30 days back) in config, as MISO's design advises; the last `DaysBack` days are
  always enumerated.

Budget: backfill 3TIER ≈ 720 units × ~7 pages ≈ 5k requests; Xweather ≈ 2 × 155 days × ~6 pages +
~2 × 200 empty days × 1 ≈ 2.3k. At the default 120 requests/min that is ~42 and ~20 minutes, and both are
resumable. Steady state per project: today ≈ 1-6 pages per run, plus ~60 once a day.

## 7. Status matrix

Implement `docs/apis/Vaisala.md` §8:

| Outcome | Rows | Unit result | Settles? |
|---|---|---|---|
| 200, runs | n | success | per zone (§6) |
| 200, `forecasts: []` | 0 | success | per zone |
| 400 | — | **fail**, not retried | — |
| 401 / 403 | — | **stop the run** via a run guard (mirror `MisoRunGuard`): cancel the run token, no further units begun, one aggregate failure | — |
| 404 | — | **fail** the unit, not retried (project/source vanished; discovery should have caught it) | — |
| 408 / 429 / 500 / 502 / 503 / 504 / `HttpRequestException` / per-attempt timeout | — | retry (Polly, honour `Retry-After`), then fail | — |
| Validation failure (§5) | — | **fail**, not retried | — |

🔒 **Error text.** A 401/403 body is never read into a message (Xweather echoes the token). Any other
body excerpt (≤ 300 chars) goes through `ErrorTextRedactor` **and** has the configured `ApiKey`,
`ApiUser`, `ApiToken` values replaced literally before it reaches a log, `core.LoadLog` or email.
Headers are never logged. Add a test that a 401 body containing the token never appears in any
exception message or log line.

## 8. HTTP

`IHttpClientFactory` named clients (one per loader) with `.RemoveAllLoggers()`. Credentials are added
per request by the client (`Authorization: Basic …` / `X-API-TOKEN`), never as `DefaultRequestHeaders`.
`client.Timeout = InfiniteTimeSpan`; Polly `retry.WrapAsync(perAttemptTimeout(HttpTimeoutSeconds))`.
One rate limiter per loader (`RequestsPerMinute`, default **120** — no vendor quota observed, so this is
courtesy; mirror `src/DataLoader.MISO/Throttling.cs`) inner of the retry. Path segments are
`Uri.EscapeDataString`-encoded (`Aktina%20Solar`, `3TIER%20Blend`). Test-enforced coupling:
`(RetryCount+1) × HttpTimeoutSeconds + total backoff < WorkUnitTimeoutSeconds`.

## 9. Settings

`VaisalaSettingsBase : LoaderSettingsBase`, then `Vaisala3TierSettings` (section `Loaders:Vaisala3Tier`)
and `VaisalaXweatherSettings` (section `Loaders:VaisalaXweather`), each registered with
`AddLoaderSettings<TSettings>` so `SEE_DB` resolves from `core.Param` under its own loader name.

| Key | Default | Notes |
|---|---|---|
| `ConnectionString` | `Server=ARMH-OPSDB01;Database=Misc;Integrated Security=SSPI;TrustServerCertificate=True;` | |
| `BaseUrl` | per §1 | absolute https |
| `ApiUser` / `ApiKey` (3TIER) | `SEE_DB` / `SEE_DB` | `core.Param('Vaisala3Tier','ApiUser'|'ApiKey')`; env `DATALOADER_Loaders__Vaisala3Tier__ApiKey` |
| `ApiToken` (Xweather) | `SEE_DB` | `core.Param('VaisalaXweather','ApiToken')` |
| `Projects` | `[]` (all visible) | class default MUST stay empty: the binder appends to a pre-populated list |
| `StartDate` | `2025-01-01` | |
| `DaysBack` / `SettledAfterDays` | 10 / 10 | `DaysBack ≥ 1`, `SettledAfterDays ≥ 1` |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | 60 / 3 / 2000 | |
| `WorkUnitTimeoutSeconds` / `MaxConcurrentWorkUnits` | 600 / 4 | |
| `RequestsPerMinute` | 120 | |

Validate at startup (fail fast): https URL, positive ints, the timeout coupling, `StartDate` not in
the future. `appsettings.json` gets both blocks explicitly (including `DaysBack`/`SettledAfterDays`, per
the standing rule), and they are **not** added to `EnabledLoaders`.

## 10. Wiring and registration

- `src/DataLoader.Misc/DataLoader.Misc.csproj` (references Core like MISO's) and
  `tests/DataLoader.Misc.Tests/` (tests under `Vaisala/`), both added to `DataLoaderPlatform.sln`;
  `DataLoader.Host.csproj` references `DataLoader.Misc`. Dev launchers `Vaisala3Tier.cmd` and
  `VaisalaXweather.cmd` at the repo root, like `MISO.cmd`.
- `sql/Core/hotfixes/2026-12-23_AddVaisala.sql` (`USE [DataLoaderPlatform];`), mirroring
  `2026-12-16_AddTCEnergy.sql`: `core.LoaderInfo` rows for both loaders; `core.LoaderSchedule`
  ScheduleSourceId 2 (dispatcher), TaskName NULL, **registered DISABLED**; `core.LoaderScheduleCron`
  `50 * * * *` (Vaisala3Tier) and `55 * * * *` (VaisalaXweather) — Central wall clock, hourly, after
  the vendors' usual :30-:50 publication minutes and clear of the 11:00-11:04:30 UTC host stall. No
  `core.AdditionalProcesses` rows. Idempotent; refuses on an unknown existing cron line. The
  `core.Param` INSERTs are in the hand-over (§11) as placeholders, never with values.

## 11. Tests (CODE_TESTER; scoped per `scoped-test-policy`)

- **A fake vendor server** built from fixture runs that implements the real semantics: `limit` 1…10
  (400 otherwise), newest-first, `max_creation_time` **exclusive**, `min_creation_time` **ignored**,
  `variables` filter that **drops unknown names** and returns `forecasts: []` if none match, 401 with the
  token echoed in the body (Xweather shape). Paging tests run the real reader against it, including the
  +1 s overlap and a two-runs-in-one-second case.
- Fixtures (copy from `scratchpad\probes\Vaisala\`, no secrets inside): `v_projects.json`,
  `v_forecasts.json`, `x_projects.json`, `x_forecasts_lockett.json`, `v_allvars.json`, `x_allvars.json`,
  `pages\v_2025-11-02_fallback\page001.json` + `page009.json` (fall-back day, 25-hour Central window),
  `pages\x_lockett_2026-07-21\page001-002.json` (first day of history, short last page),
  `pages\x_logans_2026-12-22\page001.json`. Target ≤ ~4 MB.
- Time: hour-ending mapping, absolute step across 2025-11-02 and 2026-03-08, Central conversion,
  `DATETIMEOFFSET(0)` truncation refusal.
- Status matrix rows of §7; discovery rules of §5.1; unit/variable validation of §5.2.
- Keys/zones of §6 (no settled key at age ≤ SettledAfterDays; hourly vs daily token; DateFrom ignored).
- TVP contract: DataTable columns = `002` TVP columns by name + order + type (parse the SQL, as MISO's
  `SqlContractTests` do); 999 touches only `vaisala.` objects; every `.sql` starts with `USE [Misc];`/`GO`
  (`USE [DataLoaderPlatform];` for the Core hotfix).
- Secret hygiene: no credential in keys, URLs, logs or exception text.

## 12. Deploy hand-over (production writes — the owner runs them)

The config is already live in the repo: both loaders are in `Platform:EnabledLoaders`, watched at
`MaxGapHours` 3, with `RunDeadlineMinutes` 50 (pinned by `RunDeadlineConfigTests` and
`SettingsAndWiringTests`). The first run is the backfill, ~45 min for 3TIER. If it takes longer, it is cut
at 50 min, reports one failure and resumes on the next slot.

1. `sql/Vaisala/001` → `002` → `003` against `ARMH-OPSDB01`/`Misc`.
2. In `DataLoaderPlatform`: `core.Param` rows `('Vaisala3Tier','ApiUser',N'<user>')`,
   `('Vaisala3Tier','ApiKey',N'<key>')`, `('VaisalaXweather','ApiToken',N'<token>')`.
3. Commit and push, then `scripts\Release.ps1`, then `scripts\Generate-Launchers.ps1` (creates both
   `.cmd` launchers).
4. `sql/Core/hotfixes/2026-12-23_AddVaisala.sql`, then enable both schedules, **in the same session
   as step 3**. The watchdog entries go live with the release, and a watched loader that has never run
   is reported OVERDUE until its first run.
5. After the backfill has settled, raise `StartDate` to ~30 days back (§6).

## 13. Open items

- The credentials were pasted in chat on 2026-12-23; rotating the 3TIER key and the Xweather token is
  advised.
- Neither account's quota is known (no 429 seen in ~400 burst requests).
- If the vendor ever back-fills runs into a settled day (e.g. Lockett's 35-day gap), this design does
  not pick them up; a one-off reload of those days would.
- A convenience view (latest run per hour) can be added when a consumer needs it.
- A 429 that survives every retry fails units one at a time; it never stops the run (MISO behaves the
  same). If a quota ever appears, trip the run guard after N consecutive 429-exhausted units.
- The startup timeout check is per request and counts the limiter wait as `60 / RequestsPerMinute × workers`.
  A backfill burst can stall the limiter up to ~60 s, so the theoretical worst case (every attempt timing
  out *and* waiting the full minute) is ~660 s against the 600 s unit budget. A unit that hits it fails
  and is re-read on the next run.
- 3TIER `Project` compares under `Misc`'s case-insensitive collation (`SQL_Latin1_General_CP1_CI_AS`),
  while the vendor's names are case-sensitive. That matters only if two names ever differ only in case.
- Observations (`/projects/{p}/observations`) exist on both APIs and are not loaded.
