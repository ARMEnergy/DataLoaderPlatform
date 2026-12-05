# SynMax Hyperion API (v3) — what the loader relies on

Live-verified 2026-12-02 with read-only POSTs using the production access key. Design and
loader behaviour: `docs/design/Hyperion.md`.

## Request

```
POST https://hyperion.api.synmax.com/v3/<endpoint>
access_key: <key>                      (custom header; 401 with an EMPTY body when wrong)
Content-Type: application/json

{"start_date":"2026-11-20","end_date":"2026-11-20","pagination":{"start":0}}
```

`longtermforecast` takes no dates: `{"pagination":{"start":0}}`. (The legacy URLs carry a double
slash, `//v3/`; the single-slash form works the same.)

## Response

```
{"data":[{...}, ...], "pagination":{"page_size":10000,"start":0,"total_count":23526}}
```

| Behaviour | Evidence |
|---|---|
| `end_date` is **inclusive** | dailyfrackedfeet 11-20..11-20 → 19 rows (one day); 11-20..11-21 → 38; 11-19..11-21 → 57 |
| Page size is **fixed at 10,000**; a requested `pagination.page_size` (50,000) is ignored | rigs Nov: 10,000 rows, `page_size: 10000` |
| ⚠ `total_count` is only meaningful at `start=0` | same rigs query at `start=20000`: 3,526 rows, `total_count: 1` |
| ⚠ A malformed body answers **200** `{"data":[],"pagination":{}}` | `start_date:"garbage"` |
| A reversed range answers 200, `total_count: 0` | 11-30..11-01 |
| Future window: 200, `data: []`, `total_count: 0` | dailyfrackedfeet 2027 |
| Bad key: **401**, empty body | |
| Unknown endpoint: 404, HTML | |
| Offset paging is stable over a complete large pull | productionbywell 2026-10: 19 pages, 181,475 rows = `total_count`, 181,475 distinct `(api, date)` |
| ⚠ The `{"data":[],"pagination":{}}` shape ALSO arrives **intermittently for a valid page that has rows**; the same page asked again returns them (2026-12-03) | shorttermforecast 2026-12 (758,301 rows): a loader run got it at `start=40000`, a probe at `start=50000`; both returned 10,000 rows on the next request. The reader retries an empty page that cannot be legitimate (any page after the first, or a first page without `total_count`) up to `RetryCount` times |

### Field types that drifted from dbo (2026-12-03)

The legacy procs `CAST` these to `INT`, so each drift silently stopped the legacy load
(`API_Info_Log` kept saying processed):

| Field | Now | Evidence | arm |
|---|---|---|---|
| `rigs.wellpad_id` | JSON string; ~23% `'C'`-prefixed (`C14924`) | 2,151 of 9,517 rows 11-20..12-02; 763 of 3,768 in 10-01..10-05; `raw.Rigs` has them from 2026-11-13 (dbo.Rigs stops 11-14) | `VARCHAR(50)` (as FracCrews/Wells) |
| `completions.wellpad_id` | JSON string, all digits so far | 1,642 rows 10-01..12-02 | `VARCHAR(50)` pre-emptively |
| `productionbywell.gas_daily` / `oil_daily` / `water_daily` | fractional = monthly ÷ days (`oil_daily` 6.966666666666667 = 209 / 30) | every month probed (2025-06, 2026-10); dbo held integers (331 / 31 → 10) until it stopped after 2025-11 | `FLOAT` |

⚠ **A missing value can arrive as the STRING `"nan"`** (pandas), not JSON null: productionbywell
rows without a survey location carry `section`, `range` and `township` all `"nan"` (13 of 10,000
rows on a 2026-06 page; failed months 2026-06..09). dbo holds NULL for these (no `dims` member
is 'nan'), so the loader reads a whole-value, case-insensitive `"nan"` as NULL in every column.
None of the other endpoints showed it (rigs, fraccrews, completions, wells, ducsbyoperator,
shorttermforecast, 2026-11/12 pages).

`section` arrives as `"10.0"` in older months and `"10"` in recent ones; both are integral and
load into `SMALLINT`. `*_monthly`, `production_month`, `ducsbyoperator.count` are still integers.

## Endpoints (the 10 active ones)

| Endpoint | Window field | Fields (JSON, all present on every row, NULL allowed) | Key (in vendor terms) |
|---|---|---|---|
| completions | `start_date` | api, completion_class, county, end_date, operator_name, region, start_date, state_ab, sub_region, wellpad_id | api |
| dailyfrackedfeet | `date` | date, fracked_feet, region, sub_region | date, region, sub_region |
| dailyproduction | `date` | date, dry_gas, region, sub_region | date, region, sub_region |
| ducsbyoperator | `date` | count, county, date, operator_name, region, state_ab, sub_region | county, operator_name (NULL → 'N/A'), region, state_ab, sub_region, date |
| fraccrews | `date` | county, date, frac_class, lat, long, operator_name, region, service_company, state_ab, sub_region, wellpad_id | wellpad_id, date |
| longtermforecast | — | date, gas_daily, oil_daily, region, sub_region | date, region, sub_region |
| productionbywell | `date` (month start) | api, county, date, field_name, formation, gas_daily, gas_monthly, oil_daily, oil_monthly, operator_name, production_month, range, region, section, state_ab, sub_region, township, water_daily, water_monthly, well_name, well_no | api, date |
| rigs | `date` | county, date, lat, long, operator_name, region, rig_class, state_ab, sub_region, wellpad_id | wellpad_id, date |
| shorttermforecast | `date` (month start) | api, county_name, date, forecast_run_date, gas_daily, gas_monthly, oil_daily, oil_monthly, operator_name, region, state_ab, sub_region | api, date, forecast_run_date |
| wells | `spud_date` | api, completion_date, county, horizontal_length, lat, lat_bottomhole, long, lon_bottomhole, measured_depth, operator_name, permit_date, production_first_date, region, spud_date, state_ab, sub_region, total_vertical_depth, wellbore_type, wellpad_id | api, spud_date |

Inactive in the legacy catalog and not loaded: `productionbycountyandoperator` (no columns ever
staged), `operatorclassification` and `regions` (GET, last run 2024-07-19),
`shorttermforecasthistory` (last run 2023-12-26).

## Timing and volume (2026-12-02)

| Endpoint | Rows | Latency |
|---|---|---|
| rigs, one month | 23,526 | 5–10 s/page |
| fraccrews, one month | 6,247 | 5 s |
| ducsbyoperator, one month | 18,303 | 5 s/page |
| dailyproduction, 5 days | 150 | <1 s |
| longtermforecast | 3,336 | 3 s |
| shorttermforecast, one forecast month | ~758,000 | 7–9 s/page |
| productionbywell, settled month | 750k–1.0M | 12–40 s/page |
| wells, one spud day | 7 | 6–28 s |

Freshness on 2026-12-02: rigs/fraccrews/dailyfrackedfeet through 11-30; ducsbyoperator through
11-16 (+ a partial 11-17); productionbywell 2026-10 = 181k rows, 2026-11 = 40k zero-gas
placeholders; shorttermforecast vintage 2026-11-30 for every forecast month.
