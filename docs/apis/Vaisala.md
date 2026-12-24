# Vaisala renewable power forecasts — 3TIER (energy.vaisala.com) and Xweather WeatherDesk

Live-verified 2026-12-23 with ARM's two accounts. Every fact marked **[LIVE]** was observed that day;
probe scripts and saved pages are in `scratchpad\probes\Vaisala\` (gitignored), and the pages the tests
replay are copied into `tests/DataLoader.Misc.Tests/Fixtures/live/Vaisala/`.

Two loaders read these two APIs (design: `docs/design/Vaisala.md`):

| Loader | API | Forecast source | Target |
|---|---|---|---|
| `Vaisala3Tier` | `https://energy.vaisala.com/api/v2` | `3TIER Blend` | `Misc.vaisala.Forecast_3TIER_Blend` |
| `VaisalaXweather` | `https://api.weatherdesk.xweather.com/services/renewables/v2` | `XWEATHER` | `Misc.vaisala.Forecast_xweather` |

The two APIs are the same product family (Xweather is Vaisala's weather brand; WeatherDesk is the
successor of the 3TIER portal). Paths, envelope, parameters and time semantics are identical; the
differences are auth, project identity, error-body shape and the variable lists. Neither has public
documentation: `energy.vaisala.com/api/v2/docs` redirects to a portal login, and WeatherDesk serves no
docs or OpenAPI path **[LIVE]**. Everything here was established by probing.

## 1. Auth and accounts [LIVE]

| | 3TIER (`energy.vaisala.com`) | Xweather (`api.weatherdesk.xweather.com`) |
|---|---|---|
| Scheme | HTTP Basic, `user:key` (`WWW-Authenticate: Basic realm="Users"`) | header `X-API-TOKEN: <token>` (no Basic, no query param) |
| Missing auth | `401` body `Unauthorized` (text) | `401` `{"message":"'X-API-TOKEN' header required","title":"Unauthorized"}` |
| Wrong credential | `401` (empty-ish body) | `401` `{"errors":[{"code":401,"message":"Not Authorized. (API Token is not valid <TOKEN>)."}]}` |
| Projects visible | `Aktina Solar` only (554 MW, US/Central) | `Lockett Wind` (184 MW), `Logans Gap Wind` (210 MW), network `ARM Energy` |
| Secrets | `core.Param` (`Vaisala3Tier`, `ApiUser` / `ApiKey`) | `core.Param` (`VaisalaXweather`, `ApiToken`) |

🔒 **Xweather echoes the token back in a 401 body.** Like AGSI's `x-key`, a 401 response body must never
be logged, quoted or re-thrown unredacted; run every body excerpt through `ErrorTextRedactor` and
additionally strip the configured token literally.

## 2. Operations

All `GET`, JSON. Path segments are URL-encoded (`Aktina%20Solar`, `3TIER%20Blend`).

| Path | Returns |
|---|---|
| `/` (3TIER only, trailing slash) | index: `projects`, `custom_groups` |
| `/projects` | `{"projects":[{name, latitude, longitude, elevation, timezone, is_region, is_group, forecasts_url, max_capacity, observations?}]}`; Xweather adds `id` (UUID) and `network` |
| `/projects/{project}/forecasts` | array of `{project, source, url, variables:[{name}]}`, one per forecast source |
| `/projects/{project}/forecasts/{source}` | the forecast envelope (§3) |
| `/projects/{project}/observations` | observed power (not loaded) |

- **Project identity differs.** 3TIER addresses a project by its **name**, and the name is
  **case-sensitive** (`aktina solar` → 404) **[LIVE]**. Xweather addresses it by **UUID** (`id`); a
  non-UUID answers `400 request/params/project must match format "uuid"` **[LIVE]**.
- Sources offered **[LIVE]**: 3TIER `Aktina Solar` → `3TIER Blend`, `ECMWF MOS`, `GFS MOS`, `NAM MOS`.
  Xweather (both projects) → `CANO, CANR, ECME, ECMO, GFSE, GFSO, HRRR, XWEATHER`. Only `3TIER Blend`
  and `XWEATHER` are loaded.

## 3. Forecast envelope [LIVE]

```json
{"project":"Aktina Solar","timezone":"US/Central","source":"3TIER Blend","variables":["power"],
 "forecasts":[{"creation_time":"2026-12-23T12:34:40-06:00","initialization_time":"2026-12-23T06:00:00-06:00",
   "start_time":"2026-12-23T15:00:00-06:00","sample_period":3600,"length":376,
   "variables":{"power":{"values":[253.50332355991284, 238.71, ...],"unit":"MW"}}}]}
```

- One element of `forecasts` is one **run** (vintage), identified by `creation_time`. ⚠ **Not always unique**
  (found 2026-12-24): 3TIER returned two runs created Aktina Solar 2025-07-12 07:46:21 CDT. They have the
  same `initialization_time`, `start_time` and `length`, and identical `power`, weather, `power_capacity` and
  `relative_power` series, but different `power_P5`…`power_P95`: 137 to 235 of 370 values differ per series,
  by up to 6.6 MW (P90), and 226 by up to 4.1 MW for P50. The vendor returned them in the same order in 7 requests (4 bounds, `limit` 10 and 3).
  There is no run id to tell them apart. Without `variables`, only `power` comes back, so the two look
  byte-identical. A full scan from 2025-01-01 found one more 3TIER pair (2025-01-14 08:44:58 CST, same
  pattern) in ~55,800 runs, and none on either Xweather project.
- `values[i]` is the value for the hour **ending** at `start_time + i × sample_period` (§5).
- `length` = `values.Length` for every variable (0 mismatches over 284 runs) **[LIVE]**.
- `sample_period` was `3600` on every run seen. The loader rejects any other value.
- The top-level `variables` echo is present on 3TIER and **absent on Xweather**. Do not rely on it.
- Values are JSON numbers: integers (`0`, `554`) and doubles with ~15 significant digits. **No nulls**,
  no strings, over 284 runs × 9-14 variables **[LIVE]**.

## 4. Query parameters [LIVE]

The server validates query parameters against a schema (express-openapi style), but **unknown
parameters are silently ignored** (`bogus=1`, `offset`, `page`, `skip`, `before`, `until`, `to`,
`end_time`, `start`, `history`, `count`, `forecasts`, `initialization_time`, `creation_time`: all 200,
all ignored).

| Parameter | Behaviour |
|---|---|
| *(none)* | the **latest run only**, variable `power` only |
| `limit` | number of runs, **newest first**. `1 ≤ limit ≤ 10`; `limit=11` → `400 request/query/limit must be <= 10`; `0`/`-1` → `400 ... must be >= 1`; `abc` → `400 ... must be number` |
| `max_creation_time` | runs with `creation_time` **strictly before** the bound (exclusive: `max=11:45:10` omits the 11:45:10 run). Any ISO-8601: offset, `Z`, or date-only (`2026-12-22` = midnight UTC). Garbage → `400 maxCreationTime must use iso8601 format` (3TIER) / `400 {"errors":[{"code":400,"message":"Bad Request. (max_creation_time must use iso8601 format)."}]}` (Xweather). A future bound returns the latest runs |
| `max_initialization_time` | filters on `initialization_time` (honoured) |
| `min_creation_time` | ⚠ **IGNORED** (accepted, has no effect). There is no lower bound: a window is read by paging **backwards** and stopping in code |
| `variables` | comma list, e.g. `variables=power,power_P50` |

⚠ **`variables` fails silently.** A name the source does not offer is **dropped**: `variables=power,bogus_var`
returns only `power`, and if **no** requested name exists (`variables=all`, `variables=bogus_var`,
`global_tilted_irradiance` on XWEATHER) the answer is **200 with `"forecasts":[]`** — identical to "no
runs in this window" **[LIVE]**. The loader therefore (1) takes the expected variable set from
`/projects/{p}/forecasts` and fails if a configured variable is not listed, and (2) asserts every
returned run carries every requested variable.

**Paging a window** `[from, to)`: request `limit=10&max_creation_time=to`, then repeat with
`max_creation_time` = the oldest `creation_time` on the page, until a page is short or its oldest run is
before `from`; keep runs with `from ≤ creation_time < to`. No duplicates arise because the bound is
exclusive. `creation_time` is printed to the whole second; to be safe against two runs in one second
(never observed in 284 runs), the design re-requests from `oldest + 1 s` and de-duplicates on
`creation_time` (design §4).

## 5. Time [LIVE]

- Every timestamp carries its offset (`-06:00` CST, `-05:00` CDT). Through the fall-back hour the
  offsets switch correctly (`01:53:00-05:00` then `01:34:00-06:00`), so instants are unambiguous.
- **Values are hour-ENDING.** Checked against computed sunrise/sunset at Aktina
  (29.0679 N, 96.2696 W) for 41 days across December, October-November and March: the first non-zero
  `global_tilted_irradiance` label is always the first whole hour **after** sunrise (+14…+44 min) and
  the last is the first whole hour after sunset (+18…+32 min). Hour-beginning or instantaneous labels
  would put them before.
- **The step is absolute time**, not wall-clock: in a run spanning 2026-11-01 the UTC label of the first
  daylight hour stays at 13:00Z before and after the change (and at 13:00Z after 2026-03-08). Compute
  `ValidTime = start_time + i × 3600 s` on the instant, then express it in Central.
- `start_time` is 2-3 hours after `creation_time` (created 12:34 → first hour ending 15:00).
- `initialization_time` is the NWP cycle: 00/06/12/18 Central standard time on recent runs
  (`01/07/13/19 -05:00` in summer on Xweather). Several runs share one initialization.

## 6. Cadence and history [LIVE]

| | 3TIER Blend (Aktina Solar) | XWEATHER (Lockett / Logans Gap) |
|---|---|---|
| Runs per Central day | 49 (2026-12-22), 76 (2025-01-01), 86 (2025-11-02) | Lockett 46, Logans Gap 36 (2026-12-22) |
| Run length | 370-376 h now; 353 h late 2025; **200 h** before 2024 | 370-377 h |
| Earliest run | **2021-07-07** ~16:34 CDT (binary search) | **2026-07-21** ~14:55 CDT, both projects |
| Gaps | none seen | ⚠ **Lockett: no runs 2026-09-29 08:34 CDT → 2026-11-03 18:33 CST** (~35 days). Logans Gap ran through it |

- Runs are created at irregular minutes, mostly :30-:50 past the hour; Xweather sometimes 2-3 in 10 min.
- **Runs are immutable**: the 2026-12-23 12:34:40 run re-fetched 22 min later and a 2025-01-01 run
  re-fetched both compared identical **[LIVE]**. A restated run would arrive with a new `creation_time`.
- An empty window (`forecasts: []`) is legitimate: before the earliest run, or inside a vendor gap.
- No rate-limit headers and no 429 over ~400 requests in bursts **[LIVE]**. Typical latency 0.3-0.5 s.
- Volume at full variable width (backfill from 2025-01-01, the owner's choice): 3TIER ≈ 45k runs,
  ≈ 16M rows, ≈ 4.5k requests; XWEATHER ≈ 2.0M (Lockett) + 2.4M (Logans Gap) rows, ≈ 1.2k requests.

## 7. Variables [LIVE]

Unit strings are returned per variable on every run; the loader asserts them (a unit change fails the
unit rather than storing wrong numbers).

| API name | Unit | 3TIER Blend | XWEATHER | Column | Observed range |
|---|---|:-:|:-:|---|---|
| `power` | `MW` | ✓ | ✓ | `PowerMW` | 0 … 0.99 × capacity |
| `power_P5` | `MW` | ✓ | | `PowerP5MW` | ≥ P10 |
| `power_P10` | `MW` | ✓ | | `PowerP10MW` | |
| `power_P50` | `MW` | ✓ | | `PowerP50MW` | |
| `power_P90` | `MW` | ✓ | | `PowerP90MW` | |
| `power_P95` | `MW` | ✓ | | `PowerP95MW` | ≤ P90 |
| `power_capacity` | `MW` | ✓ | ✓ | `PowerCapacityMW` | 3TIER 499.9 (2025-01) → 554 (2025-11 on) — **changes over time** |
| `relative_power` | `fraction` | ✓ | ✓ | `RelativePower` | 0 … 1 |
| `global_tilted_irradiance` | `W m-2` | ✓ | | `GlobalTiltedIrradianceWm2` | 0 … 883 |
| `air_temperature` | `C` | ✓ | ✓ | `AirTemperatureC` | −2.5 … 44.4 |
| `air_pressure` | `Pa` | ✓ | ✓ | `AirPressurePa` | 94,021 … 103,067 |
| `wind_speed` | `m s-1` | ✓ | ✓ | `WindSpeedMps` | 0.06 … 15.6 |
| `wind_direction` | `deg` | ✓ | ✓ | `WindDirectionDeg` | 0 … 360 |
| `precipitation` | `m` | ✓ | ✓ | `PrecipitationM` | 0 … 0.0069 (metres per hour) |
| `precipitation_type` | `categorical` | | ✓ | `PrecipitationType` | integers 0 … 6 |

- The P-quantiles are **exceedance** probabilities: `P5 ≥ P10 ≥ P50 ≥ P90 ≥ P95` (P95 is the low
  case). Stored as given.
- All runs of a day carried the same variable set, from 2025-01-01 on **[LIVE]**.

## 8. Status matrix [LIVE]

| HTTP | Body | Meaning | Loader action |
|---|---|---|---|
| 200, `forecasts` non-empty | — | runs | load |
| 200, `forecasts: []` | — | no runs before the bound (history start, vendor gap) — **or** unknown variable names (prevented by §4 validation) | legitimate empty read; the unit completes with 0 rows |
| 400 | `limit must be …` / `… iso8601 format` / `… format "uuid"` | malformed request (a code defect) | **fail the unit**, no retry |
| 401 | see §1 | bad or missing credential | **fail the run**, no retry; never log the body unredacted |
| 404 | 3TIER `{"message":"Not Found"}`; Xweather `{"errors":[{"code":404,"message":"Not Found. (Forecast not found)."}]}` | unknown project or source (renamed, removed, case) | **fail the unit**, no retry |
| 408, 429, 5xx | — | transient | retry with backoff (honour `Retry-After` if ever sent) |

## 9. Silent traps (summary)

1. `min_creation_time` is ignored — read windows by paging backwards from `max_creation_time` (exclusive).
2. An unknown variable name is dropped; all-unknown answers 200 with zero runs.
3. 🔒 Xweather echoes the token in its 401 body.
4. Values are hour-ending, and the hourly step is absolute (DST-safe only if computed on the instant).
5. `power_capacity` changes over time; it is a per-row value, not a project constant.
6. Lockett Wind has a 35-day vendor gap; empty days inside it are not failures.
7. 3TIER project names are case-sensitive; Xweather wants the UUID.
8. A request without `limit` returns only the latest run, so a loader that runs less often than the
   vendor publishes silently drops every run in between.
9. Two runs can share one `creation_time` (§3), differing only in the percentile series. A page of 10
   that holds both copies has 9 distinct runs, so "fewer than 10 means the last page" must count what the
   vendor sent, or the rest of the day is lost.
