# S&P Global Gaslytics (Americas Gas) API: what the loader relies on

S&P Global Commodity Insights' North American gas analytics ("Gaslytics", called the "Americas Gas
service" in S&P's own client), read from `https://api.ci.spglobal.com/analytics/gas/na-gas/v1/`.
This document covers the three datasets that legacy `etl-tools\API_Loader` loads into Mako today
(`vendor.API_Info` ids 63, 64 and 65). The new DLP module, **Gaslytics**, replaces them. Its target is a
new database, `Gaslytics`, with the `arm` schema. IT has not created it yet.

Each fact below is tagged with its source:
- **[V]** means verified on **2026-12-16**. The sources are read-only GETs through
  `scratchpad\Invoke-LegacyApi.ps1` (74 serial calls, saved under `scratchpad\probes\Gaslytics\`), read-only
  queries against `ARMH-OPSDB01`/`Mako`, or the legacy staging table. That table still holds raw API
  responses captured between 2026-12-11 and 2026-12-16.
- **[R]** means reconstructed. The sources are the legacy code (`etl-tools\API_Loader`) and S&P's own
  open-source Python client `spgci` (`spgci/americas_gas.py` and `api_client.py`, Apache-2.0, GitHub
  `spgi-ci/spgci-python`, copy in `scratchpad\probes\Gaslytics\web\`). The field descriptions below come from
  that client's docstrings.

No public developer page for these endpoints turned up. The S&P developer portal
(`developer.spglobal.com`) is a JavaScript app that a plain fetch cannot read. `spgci` is the best public
reference.

---

## 1. Summary

| # | Endpoint | Legacy id | What it is | Grain | Rows | History served |
|---|---|---|---|---|---|---|
| 1 | `modeled-demand-forecast` | 63 "Gaslytics 14-day Ahead" | 14-day-ahead daily demand forecast by sector and geography, plus a ten-year normal and the delta to it | one row per (forecast vintage, flow day, `modelId`) | **8,022 per vintage**; the legacy keeps 14 of them | **Only the current vintage** [V] |
| 2 | `market-balances-data` | 64 "Gaslytics Market Balances" | Daily supply and demand balance by geography (supply, demand, LNG, storage, flows, balancing item) | one row per (flow day, frequency, `geographyPovId`, `concept`, `category`, `rowOrderRanking`) | **720 per day** (Daily) | Daily from **2005-01-01**, 5,773,305 rows [V] |
| 3 | `pipeline-flows` | 65 "Gaslytics Pipeline Flows" | Scheduled volume and capacity per meter, segment or compressor, per NAESB nomination cycle | one row per (flow day, frequency, cycle, point, location type, **pipeline**) | **~104–107k per day**; up to 169k on period-start days | Daily from **2021-12-16** only, a rolling 5-year window; aggregates from 2007. 203.8M rows [V] |

---

## 2. Request shape (all three endpoints)

### 2.1 Auth, host and limits

```
GET https://api.ci.spglobal.com/analytics/gas/na-gas/v1/<endpoint>?filter=<expr>&pageSize=<n>&page=<n>[&sort=...][&GroupBy=<field>]
Authorization: Basic <base64(user:password)>
```

- **Auth [V]:** HTTP Basic. The legacy code base64-encodes the whole `vendor.API_Info.SubscriptionKey`
  value, and ids 63, 64 and 65 share one working credential. S&P's own client uses a Bearer token from a
  token endpoint instead [R]; this gateway accepts Basic. 🔒 The credential lives in
  `vendor.API_Info.SubscriptionKey`, which is never selected or printed. DLP needs its own `core.Param`
  row (`SEE_DB`).
- **Gateway [V]:** Akamai in front of `Server: Kestrel`. The response carries `Cache-Control: no-store`.
- **Rate limits [V]:** the headers are `x-ratelimit-limit-second: 10` and `x-ratelimit-limit-day: 20000`,
  plus `ratelimit-reset: 1`. ⚠ `x-ratelimit-remaining-day` is **not monotonic** across consecutive requests:
  over consecutive requests it read 19999, 19932, 19999, 19931, 19985 and 19927 within minutes. It is probably a per-node counter, so a
  loader cannot budget from it. The quota is shared with the live legacy loader until cutover.
- **Latency and size [V]:** a 10,000-row `pipeline-flows` page is about 13 MB and takes 2.5–21 s (often
  ~17 s). A full 104,572-row day takes 11 pages. `queryTime` (ms, server side) is in `metadata`.

### 2.2 Envelope

```json
{"metadata":{"count":104572,"page":1,"pageSize":10000,"totalPages":11,"queryTime":1603},
 "results":[{...}], "aggResultValue":null, "facets":null}
```

- `metadata.count` is the total for the filter. `totalPages` = ceil(count / pageSize). [V]
- **The totals are reliable [V].** The 11 pages of 2026-12-09 returned exactly 104,572 rows, unsorted
  and sorted alike. The two-day `IN` count (233,522) equals the sum of the two single-day counts. The
  market-balances count of 33,120 is 46 days × 720 rows. The modified-rows counts per bucket summed to the
  rows actually paged (9,891 + 14,557 = 24,448).
- A `GroupBy=<field>` request returns `results: null` and
  `aggResultValue: [{"<field>": value}, ...]`. It gives the **distinct values only, with no counts** [V].
- Errors use a different envelope:
  `{"timestamp","status","error","path","cause","Request-ID"}`. The `cause` text is the useful part [V].

### 2.3 Filter grammar [V unless marked]

| Construct | Works | Evidence |
|---|---|---|
| `field = 'v'` / `field = "v"` / `field='v'` (single or double quotes, spaces optional) | yes | legacy URLs (single quotes); probes (double quotes) |
| `>`, `>=`, `<`, `<=` on dates and datetimes | yes | `flowDate >= "2026-11-01" AND flowDate <= "2026-12-16"` returned 33,120 rows, exactly 46 days |
| `!=` | yes | `flowDate = "2026-12-09" AND locationTypeCode != "THR"` returned 103,915, which is 104,572 − 657 THR rows |
| `IN ("a","b")` | yes | two flow days returned 233,522 = 104,572 + 128,950 |
| `AND` / `and` / `OR` | yes, case-insensitive | the `OR` form of the two days returned the same 233,522 |
| Field names | **case-insensitive** | `flowdate = "2026-12-09"` returned 104,572 |
| Dates | `"yyyy-MM-dd"`; datetimes `"yyyy-MM-ddTHH:mm:ss"` | `lastModifiedDate >= "2026-12-16T12:00:00"` |
| Bad date literal | **422** `Date Format is not correct for: garbage` | |
| Unknown or non-filterable field | **422** `filtering is not allowed on these fields: foobar` | |
| ⚠ **Malformed operator (`==`)** | **200, filter silently IGNORED, the whole dataset returned** | `flowDate == '2026-12-09'` returned `count` **203,766,724**, the same as no filter (§3, item 1) |
| Parentheses | [R] the `spgci` client wraps a raw expression in `( … )` | not probed |

### 2.4 Paging, sorting and page size

- `page` is 1-based. **The default `pageSize` is 1,000 [V]** (`metadata.pageSize: 1000` when it is
  omitted). The **maximum is 10,000 [V]**: `pageSize=10001` and `pageSize=50000` answer **422** with
  `pagesize can't be more than 10000`. Both `market-balances-data` and `pipeline-flows` were checked.
- A page past the end answers **200** with `results: []` and an intact `metadata` [V], for example
  `page=99` of an 11-page result. It is not an error.
- `sort=field:asc,field2:desc` works [V]. **Sorting is allowed only on some fields.**
  `geographyPovId` answers 422 `sorting is not allowed on these fields: geographyPovId`.
  On `pipeline-flows`, `dateFrequency,nominationCycle,pipelineId,componentPointId,locationTypeCode` was
  accepted and applied (page 1 starts at cycle `E`). On `market-balances-data`,
  `flowDate,geographyPov,concept,category,rowOrderRanking` was accepted.
- **Paging was stable on a quiet complete day [V].** 2026-12-09 was pulled twice in full, once without
  a sort and once with the 5-field sort above. Both passes gave exactly 104,572 distinct keys
  (key + `pipelineId`), equal to `metadata.count`. There were no repeats within or across pages, and the
  two key sets were identical in both directions. ⚠ **This was not tested while the day was being
  modified.** 2026-12-09 was ~7 days old, and the unsorted order appears grouped by `pipelineId`, which is
  an undocumented default. NUCORE silently lost 2.6% a day to unstable paging, so always send a sort over
  the full key.

---

## 3. Behaviours that are silent if you get them wrong

1. **A malformed filter answers 200 and returns everything [V].** `filter=flowDate == '2026-12-09'`
   returned `count: 203,766,724`, which is the whole pipeline-flows dataset. **`pipeline-flows` and
   `modeled-demand-forecast` accept no filter at all** and return everything [V]. Only
   `market-balances-data` insists: 422 `flowDate is mandatory in filter.` [V]. Guard: assert that every
   row's `flowDate` lies in the requested set, and that `metadata.count` is plausible for one unit.
2. **The default page size is 1,000 [V].** The legacy `GetData_JSON_21` (ids 63 and 64) sends no
   `pageSize` and reads one page, so it would silently keep only the first 1,000 rows. That is harmless
   today (14 and 720 rows) but becomes a truncation if a filter is ever widened.
3. **`modeled-demand-forecast` serves only the CURRENT vintage [V].** `forecastDate="2026-12-01"` returned
   0 rows, while `forecastDate="2026-12-16"` and the unfiltered call both returned 8,022. A vintage not
   captured on its day is gone for good.
4. **Market balances restate ALL history, every day [V].** Every day probed carried `lastModifiedDate`
   stamps from 2026-11-25 to 2026-12-16, back to 2005-01-01. The values really change: against the legacy
   copy, **585 of 720** values differ for 2026-06-15, **515 of 720** (plus 1 new row) for 2025-12-15, and
   **240 of 720** for 2026-12-15 within hours. For example, US Lower-48 dry gas production on 2026-06-15
   moved from 110,091 to 111,520. `lastModifiedDate` is therefore no use as an incremental signal for this
   endpoint.
5. **The legacy natural key of pipeline flows is not unique [V]:**
   `(flowDate, dateFrequency, nominationCycle, componentPointId, locationTypeCode)`. Over 15 complete
   staged days (1,897,762 raw rows) it collided once on each of **2026-11-01, 2026-12-01 and 2026-01-01**.
   Each time the colliding rows were **aggregate** rows (Seasonal, Monthly or Annual, cycle I3) of point
   `34633`. The point is reported under **two pipelines**, `pipelineId 1` (Kern River) and `108`
   (Kern - Mojave), with different values (`scheduledVolume` 99.688 vs 0). **Adding `pipelineId` makes
   all 15 days unique.** Legacy V2 hides this: `ROW_NUMBER() … ORDER BY Id DESC` silently drops one of
   the two real rows. See §6.6.
6. **Rows disappear [V].** Between staged snapshots of the same flow day, rows vanish. For 2026-12-10, 6
   rows dropped between 12-11 and 12-13, and 2 more by 12-15. They are 6 points on Mexican pipeline 337
   (EMRYC San Isidro Samalayuca …), plus the `34633`/pipeline-1 Daily and Weekly rows. All 6 Mexican rows
   **are still in legacy V2** (a merge-only table keeps ghosts). A loader that merges by key never sees a
   delete.
7. **`lastModifiedDate` moves without any value changing [V].** In the 24 hours to 2026-12-16 ~19:50 UTC,
   **1,817,162** pipeline-flows rows were re-stamped. That includes **994,953 Daily rows more than a year
   old** and every flow day back to 2021-12-16. Every month-start back to 2007 was re-stamped too (for
   the aggregates). On old days these are the 657 `THR` (throughput) rows, the 2 blank-location rows and
   ~22 others. A full-column compare of 2025-06-15's 681 re-stamped rows against legacy V2 found **no value
   change**. Writes must be driven by a content comparison, not by `lastModifiedDate`.
8. **Aggregate rows are dated at the START of their period and keep changing until it ends [V][R].**
   Weekly rows sit on the Thursday ending the EIA storage week (Fri–Thu), Monthly rows on the 1st,
   Seasonal rows on 04-01 and 11-01, and Annual rows on 01-01. Between 12-11 and 12-13, **10,040**
   `scheduledVolume` values changed on flow day 2026-12-01, almost all of them Monthly rows. A window keyed
   on "recent flow days" therefore stops refreshing a Monthly row ~10 days into its month, and a
   Seasonal or Annual row ~10 days after it starts.
9. **Daily pipeline-flows history is a rolling 5-year window [V].** The earliest Daily `flowDate` is
   **2021-12-16**, today minus exactly 5 years. Nothing Daily before 2021-12-16 can be fetched
   again. *(Corrected 2026-12-16 from V1's catalog: V1 does **not** hold Daily rows from 2014.
   For 2014–2020 it has only the 12 month-start days a year, carrying Monthly and Annual aggregates,
   ~1.4M rows; the API still serves those, since aggregates go back to 2007. V1's Daily rows start
   on **2021-06-15**, so its only rows the API cannot serve again are 2021-06-15..2021-12-15,
   ~19.4M rows by its PK histogram.)*
10. **The two `modelId`s have different types [V].** In `market-balances-data` it is a **string**, up to
    39 characters (`"110006"`, `"MID_31_0000_0000_0000_0000_0000_D"`). In `modeled-demand-forecast` it is
    an **integer** (`316001`). The legacy's first market-balances run failed casting
    `'MID_31_0000_0000_0000_0000_0000_D'` to `int` (error log, 2026-06-10).
11. **`componentPointId` is a string [V].** Meters are digits (`"1007312"`). Throughput rows are
    `THRnnn` or `MPnnnn`, and special points (blank `locationTypeCode`) are `SGnnnn`. The legacy's first
    V1 load failed casting `'THR299'` to `int` (2026-06-11).
12. **Empty string vs null is inconsistent [V].** `region`, `producingArea`, `flowDirection` and
    `flowDirectionCode` use `""` for missing, while their `…Id` twins are `null`. `zone` uses both
    (17,858 null and 1,444 `""` on 2026-12-09). The legacy stores `""` as `''`.
13. **`marketTypeId` is `2` for all three `marketType` names [V]** (`Forecast`, `Ten Year Normal`,
    `Delta to Ten Year Normal`), so it is not a discriminator.
14. **`lastModifiedDate` is UTC, with no zone marker and a variable precision [V]:** 0 or 6 fractional
    digits (`2026-12-16T10:49:30`, `2026-12-16T10:50:32.983162`). See §4.
15. **Future flow days exist [V].** On 2026-12-16, pipeline-flows held 828 Daily rows for 12-17 to 12-31,
    mostly forward E-cycle schedules on Mexican pipelines. Market balances already held 12-16 (today).
    An "up to yesterday" window misses them, and a "today" unit is never complete.

---

## 4. Time semantics (all endpoints)

- **`flowDate`** is a calendar gas day, always `T00:00:00`, with no zone and no hour [V]. It therefore has
  **no DST ambiguity**. The DST days have normal volumes and a unique key (with `pipelineId`):
  2026-03-08 has 104,821 rows and 2025-11-02 has 104,297. 2026-11-01 has 151,354, which is ~105.6k Daily
  rows plus Monthly and Seasonal; its single collision is the §3 item 5 aggregate case, which is
  unrelated to DST.
- **`lastModifiedDate` is UTC [V], shown three ways:**
  1. The legacy fetched the 2026-12-16 forecast at 06:07:29 CST (12:07:29 UTC) and received
     `lastModifiedDate 10:50:32`. A Central reading would put that in the future.
  2. On 2026-12-16 at 19:25 UTC, the newest pipeline-flows stamp was 18:32:52, about 1 hour behind UTC.
     A zone east of UTC would show a time ahead of UTC.
  3. Across 120 legacy vintages, the forecast stamp falls between 09:47 and 10:53 UTC (one outlier is
     the very first run, at 16:50). 2026-12 vintages stamp at ~10:47–10:53 UTC, which is ~04:47 CST.
     Summer vintages stamp from 09:47 UTC, which is ~04:47 CDT. The vendor seems to publish on a
     Central-local clock that follows DST [V, approximate].
- **`forecastDate`** (forecast only) is the vintage date, `T00:00:00` [V]. Flow days are
  forecastDate+1 … +14.
- **`componentCreateDate`** has millisecond precision. Its zone is unverified (probably UTC, like
  `lastModifiedDate`) [R].
- **Bounds [V]:** `<=` and `>=` on `flowDate` are inclusive. The 46-day range returned exactly 46 × 720.

---

## 5. Status matrix

| Situation | Answer | Tag |
|---|---|---|
| Data found | 200, `results` non-empty | V |
| Valid filter, no data (e.g. `flowDate = "2027-06-01"`, an old `forecastDate`) | 200, `count: 0`, `results: []` | V |
| Page beyond `totalPages` | 200, `results: []`, metadata intact | V |
| ⚠ Malformed filter syntax (`==`) | **200, filter ignored, the whole dataset** | V |
| ⚠ No filter at all (`pipeline-flows`, `modeled-demand-forecast`) | **200, the whole dataset** | V |
| No filter / no `flowDate` on `market-balances-data` | 422 `flowDate is mandatory in filter.` | V |
| Unknown field in filter | 422 `filtering is not allowed on these fields: …` | V |
| Bad date literal | 422 `Date Format is not correct for: …` | V |
| Non-sortable sort field | 422 `sorting is not allowed on these fields: …` | V |
| `pageSize` > 10,000 | 422 `pagesize can't be more than 10000` | V |
| Unknown path | 404, **empty body**, no content type | V |
| Bad or missing credential | 401 / 403. The body may carry `metadata.warning` entitlement details | R (`spgci._get`; not testable through the helper) |
| Per-second limit (10/s) | 429 with `x-ratelimit-remaining-day > 0` | R (`spgci`) |
| Daily quota (20,000/day) | 429 with `x-ratelimit-remaining-day = 0` | R (`spgci`) |
| Gateway or server fault | 500 / 502 / 503 / 504; `spgci` retries them as transient | R |
| Error body with no `metadata` | The legacy NRE'd on it 600 times (599 in one burst on 2026-12-11 19:2x–19:37 during a backfill, one per flow day) | V (legacy error log); cause unknowable, the legacy never logs status or body |
| Empty body | The legacy failed with `Error reading JObject … line 0` 155 times (June backfill, #65) and twice (#64) | V (legacy error log) |
| ⚠ An error response treated as data | The legacy recorded **"complete, 0 rows"** for #63 (2026-08-28) and #64 (flow day 2026-08-27). Both are permanently missing, with no error row | V (`API_Info_Log` 418019 and 418020) |

The 422 cases are deterministic and must not be retried. 429, 5xx and timeouts should be retried. A 200
must be read for its content, never taken as success on its status alone.

---

## 6. Endpoint: `pipeline-flows` (legacy #65)

### 6.1 Request

```
GET …/pipeline-flows?filter=flowDate = "2026-12-09"&pageSize=10000&page=N
                    &sort=dateFrequency:asc,nominationCycle:asc,pipelineId:asc,componentPointId:asc,locationTypeCode:asc
```

`filter` is optional (§3, item 1). The useful filters are `flowDate` (=, IN, ranges) and
`lastModifiedDate` (ranges; see 6.5), plus `dateFrequency`, `nominationCycle`, `locationTypeCode`
(with `!=`) and `bestAvailable`. The legacy sends `filter=flowDate='{0}'&pageSize=10000&page=N`, with
no sort.

### 6.2 Fields: 50, all present on every row (2026-12-09, 104,572 rows)

Types, nulls and lengths are [V] from the full day; descriptions are [R] (`spgci` docstrings).

| Field | JSON type | Nulls / `""` | Max len / dp | Example | Meaning |
|---|---|---|---|---|---|
| flowDate | string datetime | 0 | 19 | `2026-12-09T00:00:00` | gas day |
| lastModifiedDate | string datetime (UTC) | 0 | 26 (0–6 frac.) | `2026-12-09T06:02:32` | row last updated |
| dateFrequency | string | 0 | 8 | `Daily`/`Weekly`/`Monthly`/`Seasonal`/`Annual` | aggregation period |
| dateFrequencyDesc | string | 0 | ≥56 (the Monthly text is 56; Weekly, Seasonal and Annual not measured) | `A single day` | period description |
| nominationCycle | string | 0 | 2 | `T`/`E`/`I1`/`I2`/`I3` | NAESB Timely, Evening, Intraday 1–3 |
| legacyPointLogicPointId | int | 1,464 | 5 | `58753` | legacy PointLogic point id |
| legacyPointLogicLciId | string | 1,464 | 9 | `KRGT00132` | alternative PointLogic id |
| legacyBentekPointId | int | 1,022 | 5 | `81502` (and `0`) | legacy Bentek point id |
| componentPointId | **string** | 0 | 7 | `1007312`, `THR299`, `MP1107`, `SG1053` | Americas Gas point id |
| componentCreateDate | string datetime | 4,207 | 23 (ms) | `2023-05-23T18:18:48.069` | point record created |
| pipelineOperatorId | **int64** (12 digits) | 3,130 | 12 | `100000105721` | parent owner or operator |
| pipelineOperatorName | string | 14,324 | 32 | `Berkshire Hathaway Inc.` | ⚠ null more often than the id; the reverse also occurs (`Sempra` with a null id) |
| pipelineId | int | 0 | 3 | `1` | pipeline system (legacy Bentek ids) |
| pipelineName | string | 0 | 50 | `Kern River Gas Transmission Company` | |
| pointName | string | 0 | 76 | `OAK CREEK - CALPORTLAND` | |
| meterTypePrimary | string | 788 | 16 | `Industrial` | PointLogic classification |
| meterTypeIdPrimary | int | 783 | 2 | `3` | |
| meterTypeIdSecondary | int | 1,016 | 2 | `4` | Bentek classification |
| meterTypeSecondary | string | 359 | 28 | `End User` | |
| locationTypeCode | string | 0 / **2 `""`** | 3 | `A B C D G I M N P R S T THR W X Y ""` | Bentek location type |
| locationDescription | string | 0 | 17 | `Delivery`, `Throughput`, `LNG`, `Constraint` | |
| locationTypeId | int | 2 | 2 | `4` (THR = 21) | |
| flowDirection | string | 0 / 783 `""` | 35 | `Delivery` | PointLogic direction |
| flowDirectionCode | string | 0 / 784 `""` | 2 | `D` | |
| flowDirectionId | int | 784 | 2 | `2` | |
| zone | string | 17,858 / 1,444 `""` | 25 | `1` | pipeline zone |
| companyId | int | 2,636 | 5 | `5349` | connecting company |
| connectingParty | string | 2,636 | 60 | `Union Gas Limited` | |
| locProp | int | 22,236 | 9 | `101` | pipeline location code |
| pointIsActive | bool | 0 | – | `true` | |
| domain | string | 1,038 | 11 | `US Lower-48`, `Canada`, `Mexico` | |
| domainId | int | 1,038 | 4 | `1000` | |
| regionId | int | 1,107 | 4 | `1600` | |
| region | string | 0 / **1,107 `""`** | 22 | `Western` | |
| subregionId | int | 1,107 | 4 | `1601` | |
| subregion | string | 1,107 | 22 | `California` | |
| stateId | int | 1,110 | 5 | `4523` | |
| state | string | 1,107 | 16 | `Colorado` | |
| countyId | int | 1,134 | 6 | `1003` | |
| county | string | 1,039 | 32 | `Adams` | |
| producingArea | string | 0 / **7,034 `""`** | 24 | `Anadarko-CO` | |
| producingAreaId | int | 7,034 | 5 | `4203` | |
| latitude | number | 8,467 | 6 dp | `34.595299` | |
| longitude | number | 8,462 | 6 dp | `-100.206861` | |
| designCapacity | number | 3,833 | 3 dp | `450` | |
| uom | string | 0 | 6 | `MMcf/d`, `MMcf` | ⚠ two units in one column |
| operationalCapacity | number | 3,523 | 3 dp | `450` | |
| scheduledVolume | number | 0 | 3 dp | `99.688`, **negative values occur** | the measure |
| utilization | number | 681 | **9 dp** (len 16) | `0.000892900` | scheduled / operational |
| bestAvailable | bool | 0 | – | `true` | latest cycle for that meter and day |

Observed over 22 days of V2: `pointName` ≤ 76, `connectingParty` ≤ 60, `pipelineName` ≤ 50 and
`flowDirection` ≤ 35 characters. The legacy staging width of NVARCHAR(150) is not hit today, but a
longer value would fail the whole legacy bulk copy. Legacy `staging.API_Gaslytics_Pipeline_Flows` has
exactly these 50 columns, plus `Id`, `RecordDate` and `API_Log_Id`.

### 6.3 Cycles, frequencies and location types

- `nominationCycle` [V, GroupBy over everything]: `T`, `E`, `I1`, `I2`, `I3`. There is no separate
  "final" cycle. `I3` carries every aggregate row and every `THR` row.
- `dateFrequency` [V]: `Daily`, `Weekly`, `Monthly`, `Seasonal`, `Annual`. Aggregates come only in cycle
  `I3`, each ~22.8k rows on its period-start date. Flow days are therefore ~105k (normal), ~128k
  (Thursday or the 1st), ~151k (e.g. 11-01 or 10-01) and 169,023 (2026-01-01, with Annual, Monthly and
  Weekly).
- `locationTypeCode` [V]: `"" A B C D G I M N P R S T THR W X Y`. `THR` ("Throughput", 657 rows/day,
  ids `MP…`/`THR…`) and `""` (2 rows/day, ids `SG…`) are **modelled points, not meters**. They behave
  differently (6.5).
- `bestAvailable` [V]: every I3 row is `true`. A T/E/I1/I2 row is `true` only where no later cycle exists
  for that meter. The flag flips as later cycles arrive: on 2026-12-05, 85 rows flipped between ages
  8.6 and 10.8 days.

### 6.4 Natural key (verified over complete days and their union)

Proposed key: **`(flowDate, dateFrequency, nominationCycle, componentPointId, locationTypeCode, pipelineId)`**.

| Population | Rows | Legacy key (no `pipelineId`) | + `pipelineId` |
|---|---:|---|---|
| 2026-12-09, API, both full passes | 104,572 | unique | unique |
| 15 complete staged days: 2025-11-02, 2025-12-01, 2026-01-01, 03-08, 04-01, 06-01, 09-03, 10-01, 10-31, **11-01**, 11-02, 12-01, 12-05, 12-09, 12-10 | 1,897,762 | **3 colliding pairs** (11-01 Seasonal, 12-01 Monthly, 01-01 Annual: all point 34633 under pipelines 1 and 108) | **unique** |
| 2026-11-01 (DST fall-back day) | 151,354 | 1 collision (aggregate, not DST) | unique |
| 2026-03-08 (spring forward), 2025-11-02 | 104,821 / 104,297 | unique | unique |

`flowDate` is part of every key, so the union across days cannot add collisions. Uniqueness was checked
per complete day, on every frequency, cycle and location type, including the DST days. `pipelineId` was
never null. `locationTypeCode` is `""`, never null, on the 2–6 special rows per day.

### 6.5 Publication and revision behaviour

**When a flow day appears [V]** (lastModifiedDate ranges for 2026-12-09):

| Cycle | First stamp (UTC) | Rows |
|---|---|---:|
| T | 2026-12-07 22:31 (D−2, 16:31 CT) | 18,785 |
| E | 2026-12-08 02:31 (D−2, 20:31 CT) | 21,725 |
| I1 | 2026-12-08 18:31 (D−1) | 20,688 |
| I2 | 2026-12-08 23:01 (D−1) | 20,883 |
| I3 | 2026-12-09 11:02 (D) | 22,491 |

These are stamped about a day earlier than the NAESB schedule for gas day D would suggest. Whether
S&P's `flowDate` is the gas day or the gas day minus one is an open question. Today (D) is partial. In
legacy V2 at 13:25 CT on 2026-12-16, read at 12:55 CT, it had T and E complete, I1 1,646 rows, I2 4
and I3 726.

**Value revisions, from legacy staging snapshots of the same flow day [V].** Keys are matched with
`pipelineId`.

| Flow day | Snapshot ages (days) | `scheduledVolume` diffs (of which physical meters) | New rows | Removed rows | `bestAvailable` flips |
|---|---|---:|---:|---:|---:|
| 12-10 | 1.6 → 3.6 | 696 (314) | 101 | 6 | 10 |
| 12-10 | 3.6 → 5.8 | 164 (103) | 27 | 2 | 0 |
| 12-10 | 5.8 → 6.6 | 32 (10) | 2 | 0 | 0 |
| 12-09 | 2.6 → 4.6 | 64 (29) | 35 | 6 | 0 |
| 12-09 | 4.6 → 6.8 | 25 (8) | 4 | 1 | 0 |
| 12-09 | 6.8 → 7.6 | 15 (5) | 0 | 0 | 0 |
| 12-05 | 8.6 → 10.8 | 44 (23) | **86** | 3 | **85** |
| 12-01 (with Monthly) | 10.6 → 12.6 | **10,040** (9,446) | 11 | 0 | 0 |

**Re-stamps in the last 24 h (`lastModifiedDate >= 2026-12-15T19:00`), by flow-day age [V]:**

| Flow days | Rows re-stamped |
|---|---:|
| ≥ 12-15 (today, tomorrow, yesterday) | 120,251 |
| 12-06 … 12-14, Daily | 9,891: 659 THR/blank per day, plus 694–971 physical rows on 12-09, 12-12, 12-13 and 12-14, and 115–150 on the other days |
| 11-16 … 12-05, Daily | 14,557: 659 THR/blank on **every** day, plus ~48 physical I3 rows/day for 11-16…11-30 and ~130 (E and I3) for 12-01…12-05 |
| 2025-12-16 … 2026-11-15, Daily | 228,555 |
| < 2025-12-16, Daily | 994,953 |
| Weekly / Monthly / Seasonal / Annual | 471,572 |
| **Total** | **1,817,162** |

**Are the re-stamps real changes? [V]** Recently modified rows were compared with legacy V2:
The first two checks compared 16 value and attribute columns: the measures, capacities, `utilization`,
`bestAvailable`, names, `pipelineId`, `zone`, `locProp`, lat/long and the legacy ids.
- 2026-11-20 (26 days old): 707 rows re-stamped, 697 identical. The **10 that changed are all `THR`**
  (throughput), stamped `2026-12-16T12:21:15.749966`, the same instant as the market-balances run.
- 2026-12-01 and 2026-12-05 (physical rows re-stamped at 05–06 UTC, after V2's last read): 132 and 128
  rows, **all identical**.
- 2025-06-15: 681 rows re-stamped, **no value change in any column** (the full 50-column compare showed
  only a `componentCreateDate` formatting difference).

**Reading [V].** Physical Daily values still change at 7–11 days (tens of rows), new rows still arrive at
8–11 days (86 on 12-05), and deletions happen around 2–4 days. In the samples taken, no physical value
changed after ~2 weeks. `THR` rows (modelled) keep changing at least 26 days back and are re-stamped
daily across all 5 years. Aggregates change for their whole period. The DLP default of
`SettledAfterDays = 10` is therefore **too short for Daily** (86 new rows at day 10.8). It never applies
to an aggregate until its period ends.

### 6.6 `lastModifiedDate` as an incremental filter: works

- `filter=lastModifiedDate >= "2026-12-16T12:00:00"` works **without** any `flowDate` [V]: 1,722,623 rows
  over ~7.7 h.
- Combined with `flowDate` ranges or `GroupBy=flowDate` it also works. The distinct modified flow days
  since 12:00 were 2,008: every month-start from 2007-01-01, then every day from 2021-12-16 to 2026-12-17.
- The counts are consistent with the rows paged (24,448 = the B and C buckets).
- **Limits [V]:** an incremental pull sees **changes, not deletes** (§3 item 6). It also drags in
  ~1.8M re-stamped rows a day (~182 pages), ~1M of them unchanged `THR` history. `locationTypeCode != "THR"`
  removes 657 rows per day per frequency, but THR values do change.

### 6.7 Volume

- **Per request:** 10,000 rows, ~13 MB, 2.5–21 s [V].
- **Per flow day:** 104–107k Daily rows (11 pages), up to 169k on period-start days [V].
- **Whole dataset:** 203,766,724 rows, 191,232,799 of them Daily [V].
- **Legacy now:** one pass over 11 flow days (D−10…D) takes **~53 min** (11 days × ~11 pages each, plus
  proc time). Passes start roughly hourly (2026-12-16 12:55 and 13:55 CT) and read ~1.2M rows each. On
  2026-12-14 (backfill) it made 397 day-fetches and read 43.2M rows [V, `API_Info_Log`].

### 6.8 Related endpoints

These are not in scope, but they matter for design.
- `pipeline-flows-essentials-delta` is **entitled (200) [V]**. It is a versioned SCD2 feed with
  `queueId`, `validFrom`/`validTo` (open = `9999-12-31T23:59:59`), `dataActive` and `reason`
  (`"Collected data from bics"`), plus `operationallyAvailable`, `interruptibleFlow` and `dataSource`. It
  returned 115,965 rows for 2026-12-09, against 104,572 in `pipeline-flows`. Volumes are in a different
  unit, apparently Mcf or Dth (`scheduledVolume 158194.000` against `designCapacity 1758000.000` on Kern
  River), and the names are absent. The `spgci` client lists a `sort`
  parameter for it [R].
- `pipeline-flows-essentials-history`, `reference-data/pipeline-flows` and `regional-summaries-flow-data`
  exist in `spgci`'s path map [R]; they were not probed.

---

## 7. Endpoint: `market-balances-data` (legacy #64)

### 7.1 Request

```
GET …/market-balances-data?filter=flowDate >= "2026-11-01" AND flowDate <= "2026-12-16" AND dateFrequency IN ("Daily")
     &pageSize=10000&page=N&sort=flowDate:desc,geographyPov:asc,concept:asc,category:asc,rowOrderRanking:asc
```

**`flowDate` is mandatory** (422 otherwise) [V]. The legacy sends
`filter=flowDate = '{D}' AND dateFrequency IN ('Daily')` with no `pageSize`, which gets the default of
1,000, and reads one page.

### 7.2 Fields: 19 (46 complete days, 33,120 rows; no nulls, no `""`) [V]

| Field | JSON type | Max len | Example | Meaning [R] |
|---|---|---|---|---|
| flowDate | string datetime | 19 | `2026-12-15T00:00:00` | gas day |
| lastModifiedDate | string datetime (UTC) | 26 | `2026-12-16T12:16:36.359721` | ⚠ re-stamped across all history daily |
| dateFrequency | string | 8 | `Daily` (also `Weekly`, `Monthly`, `Seasonal`, `Annual` exist [V]) | |
| dateFrequencyDesc | string | ≥56 (Monthly) | `A single day` | |
| domain / domainId | string / int | 11 / 4 | `US Lower-48` / `1000` | |
| region / regionId | string / int | 22 / 4 | `Northeast` / `1100` | |
| subregion / subregionId | string / int | 22 / 4 | `Appalachia` / `1101` | |
| geographyType | string | 12 | `Domain`, `Region`, `Subregion`, `Substate`, `Special Area` | level of the row's point of view |
| geographyPov / geographyPovId | string / int | 22 / 4 | `Appalachia` / `1101` | 42 distinct |
| modelId | **string** | 39 | `110006`, `MID_31_0000_0000_0000_0000_0000_D` | internal; ⚠ not unique per row |
| concept | string | 14 | `Supply`, `Demand`, `LNG`, `Storage`, `Flows`, `Balancing Item` | |
| category | string | 36 | `Dry Gas Production` | unique within a concept |
| rowOrderRanking | int | 3 | `10` | display order; **part of the key** |
| uom | string | 6 | `MMcf/d`, `MMcf` | |
| value | number (all integers so far) | 7 | `48883` | |

### 7.3 Key [V]

**`(flowDate, dateFrequency, geographyPovId, concept, category, rowOrderRanking)`** is unique over 46
complete days and their union (33,120 rows). The legacy-looking alternatives fail on a single day:
`(geographyPov, concept, category)` has 15 collisions in 720 rows (e.g. Appalachia/Supply/Other at
rankings 20 and 50), and `(modelId, geographyPovId)` has 7 (`111026` is both Dry Gas Production and Total
Supply).

### 7.4 Publication and revision [V]

- Today's flow day exists the same day (12-16 rows at 12:16 UTC).
- The whole history is recomputed **several times a day**. The stamps cluster at ~09:15, ~12:16–12:35
  and ~21:15 UTC.
- The legacy fetched D−1 on 2026-12-16 at 06:07 CT (12:07 UTC). It received the **09:16 UTC** version,
  nine minutes before the 12:16 UTC run, and 240 of the 720 values have changed since (§3 item 4).
- History: Daily rows from **2005-01-01** (5,773,305 rows). The legacy holds 719 rows for 2019 days
  and for 2025-12-15. The API now returns 720 for 2025-12-15, so rows are added to old days too.

### 7.5 Volume

- Per day: 720 Daily rows, ~334 KB, ~1.5–2 s.
- A 46-day window takes 4 pages at 10,000 (~4.6 MB each, ~6.5 s).
- Full Daily history is 578 pages.

---

## 8. Endpoint: `modeled-demand-forecast` (legacy #63)

### 8.1 Request

The legacy URL is fixed, with no date parameter:

```
GET …/modeled-demand-forecast?filter=subregion IN ("Western") AND marketType IN ("Forecast") and modelType IN ("Power")
```

It returns **14 rows**: Western, Power, Forecast, Aggregation, flow days D+1…D+14. The whole current
vintage is `…/modeled-demand-forecast?pageSize=10000`, which returns **8,022 rows** in one page
(4.2 MB, 6.6 s) [V].

### 8.2 Fields: 21 (8,022 rows; no nulls) [V]

| Field | JSON type | Max len | Example | Meaning [R] |
|---|---|---|---|---|
| flowDate | string datetime | 19 | `2026-12-30T00:00:00` | forecast day (forecastDate+1…+14) |
| lastModifiedDate | string datetime (UTC) | 26 | `2026-12-16T10:50:32.983162` | ~04:47–04:53 CT daily; Ten-Year-Normal rows carry a separate stamp (`10:49:30`) |
| forecastDate | string datetime | 19 | `2026-12-16T00:00:00` | **vintage** ("Standard Forecast Date") |
| dateFrequency / dateFrequencyDesc | string | 5 / 12 | `Daily` / `A single day` | only Daily seen |
| modelId | **int** | 8 | `316001` | 573 per vintage |
| modelType / modelTypeId | string / int | 24 / 2 | `Power` / `7` | 8 types, including `Total Demand`, `Residential/Commercial`, `Pipe, Lease & Plant Fuel` |
| marketType / marketTypeId | string / int | 24 / 1 | `Forecast` / `2` | `Forecast`, `Ten Year Normal`, `Delta to Ten Year Normal`; ⚠ the id is always 2 |
| functionType / functionTypeId | string / int | 21 / 1 | `Aggregation` / `2` | `Prediction`, `Aggregation`, `Allocation`, `TenYearAverage`, `DeltaToTenYearAverage` |
| pointOfView | string | 26 | `Western` | 42 geographies |
| domain/domainId, region/regionId, subregion/subregionId | string / int | 26 / 4 | `US Lower-48`/`1000` | |
| uom | string | 6 | `MMcf/d` | |
| volume | number, ≤2 dp | 9 | `4364.35`, also negative (delta rows) | |

### 8.3 Key, vintages and publication [V]

- **Key:** `(forecastDate, flowDate, modelId)` is unique: 8,022 rows = 573 models × 14 days.
  `(flowDate, dateFrequency, modelId, pointOfView)` is also unique.
- **Vintage semantics:** one vintage per day, identified by `forecastDate`, published around **04:50
  US Central**. Over 120 legacy vintages the stamps fall between 09:47 and 10:53 UTC. Only the
  current vintage is served (§3 item 3), so history exists only if it is captured daily.
- **Late publication happens.** On 2026-09-04 and 2026-11-21 the legacy's 06:07–06:11 CT fetch still got
  the previous day's vintage. See §9.6, D3.

---

## 9. Legacy implementation (`etl-tools\API_Loader`, Mako)

### 9.1 How it runs

- **Task [R, 2026-12-16 API_Loader assessment]:** `\ETL Tools\API Loader` on `ARMH-OPSDB01` runs
  `C:\ETL_Tools\API_Loader\API_Loader.exe` as `sqltask_svc` every 10 min, 04:15–00:15. One process walks
  every active `vendor.API_Info` row in turn.
- **Per row [R, `Program.cs` / `SqlHelper.cs`]:**
  - Compute periods. For `DAY`, these are the dates `now − PeriodsBackStart … now − PeriodsBackEnd`,
    newest first, in server-local (Central) dates, formatted `yyyy-MM-dd`.
  - For each period:
    1. `vendor.usp_API_Info_Log_Check`. If `AllowMultipleReRuns = 1` it always runs. Otherwise it skips
       a period already complete, and skips one that is incomplete and younger than 2 h.
    2. `usp_API_Info_Log_Create` inserts the log row. It also sets `IsLatest = 0` on **all** earlier rows
       of the id.
    3. Fetch (9.2).
    4. Add `API_Log_Id`.
    5. `SqlBulkCopy` into `RawTableName`. Any unseen JSON property becomes a new `NVARCHAR(150)` column,
       via `vendor.API_raw_column_check`.
    6. `usp_API_Info_Log_Complete` sets `IsComplete = 1` and `RecordsCount`. This happens **before**
       processing.
    7. Run `RawProcName` (CommandTimeout 300 s, no parameters).
    8. Sleep 1 s.

### 9.2 Fetch methods [R, `DataHelper.cs`]

- `GetData_JSON_21` (#63, #64) sends one GET with Basic auth and a 300 s timeout. It **does not check
  the status** and parses whatever comes back. A body with no `results` becomes an empty table, which is
  then logged as "complete, 0 rows". It never pages, so it gets the default of 1,000 rows. Columns are
  taken from the first object only, and every value goes through `ToObject<string>`.
- `GetData_JSON_22` (#65) does the same per page, appending `&page=N`, with a new `HttpClient` per page
  and no retry or throttle. It reads `metadata.page` and `metadata.totalPages`, so an error body with no
  `metadata` throws an NRE. ⚠ An **empty page mid-sequence returns the rows collected so far as
  success.**

### 9.3 `vendor.API_Info` configuration [V]

Secrets columns were not read.

| Id | Name | APIUrl | APIUrl_Params | PeriodsBackStart / End | Min_Hour | Min_Minute | Max_Hour | RunHours | AllowMultipleReRuns | Frequency | DateFormat / URL format | RawTableName → RawProcName |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 63 | Gaslytics 14-day Ahead | `…/modeled-demand-forecast?filter=subregion+IN+("Western")+AND+marketType+IN+("Forecast")+and+modelType+IN+("Power")` (**no `{0}`**) | DAY | 0 / 0 | 6 | NULL (0) | NULL (24) | NULL (all) | NULL | DAILY | NULL (`yyyy-MM-dd`) | `staging.API_Gaslytics_14_Day_Ahead` → `staging.usp_API_Gaslytics_14_Day_Ahead_Process` |
| 64 | Gaslytics Market Balances | `…/market-balances-data?filter=flowDate+=+'{0}'+AND+dateFrequency+IN+('Daily')` | DAY | 30 / 1 | 6 | NULL | NULL | NULL | NULL | DAILY | NULL | `staging.API_Gaslytics_Market_Balances` → `staging.usp_API_Gaslytics_Market_Balances_Process` |
| 65 | Gaslytics Pipeline Flows | `…/pipeline-flows?filter=flowDate='{0}'&pageSize=10000` | DAY | 10 / 0 | 6 | NULL | NULL | NULL | **1** | DAILY | NULL | `staging.API_Gaslytics_Pipeline_Flows` → `staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2` |

All three have `IsActive = 1` and `Additional_Params` and `Custom_Table_Name` NULL. In effect:
- **#63:** one fetch per day after 06:00 CT. `API_Param` is the **run date**.
- **#64:** each flow day is fetched **once**, at ~06:07 CT on D+1, and never again. `API_Param` is the
  **flow date**.
- **#65:** D−10…D is re-read on every tick that is not still busy (~hourly in practice).

### 9.4 Procs [V, `sys.sql_modules`]

- `usp_API_Gaslytics_14_Day_Ahead_Process` and `usp_API_Gaslytics_Market_Balances_Process` loop over the
  id's `API_Info_Log` rows with `IsComplete = 1 AND IsProcessed = 0`, in Id order. For each one they
  **INSERT** that log's staging rows into the final table (implicit casts), then set `IsProcessed = 1`.
  **They are append-only, keyed by `API_Log_Id`.** At the end they delete staging rows that are
  processed and over 1 week old, or any over 1 month old.
- `usp_API_Gaslytics_Pipeline_Flows_Process` (old) is the same INSERT loop into
  `vendor.Gaslytics_Pipeline_Flows`. It is no longer configured.
- `usp_API_Gaslytics_Pipeline_Flows_Process_V2` runs the same loop with these steps per log:
  1. Copy into `#Gaslytics_Pipeline_Flows`, with `ROW_NUMBER() OVER (PARTITION BY flowDate,
     dateFrequency, nominationCycle, componentPointId, locationTypeCode ORDER BY Id DESC)`.
  2. Delete `RN > 1`. This **silently drops one of two real rows**; see §3 item 5.
  3. `MERGE … WITH (HOLDLOCK)` into `vendor.Gaslytics_Pipeline_Flows_V2`. `WHEN MATCHED` updates
     **every column unconditionally** (including `RecordDate` and `API_Log_Id`); `WHEN NOT MATCHED`
     inserts. There is **no delete** and no change check. The proc's own comment reads "Created by GitHub
     Copilot in SSMS - review carefully before executing".

### 9.5 Tables written and read [V]

`sys.sql_expression_dependencies`, `sys.partitions` and `sys.indexes` were read on 2026-12-16.

| Table | Rows | Range | PK (clustered) | Notes |
|---|---:|---|---|---|
| `staging.API_Gaslytics_14_Day_Ahead` | 112 | — | (API_Log_Id, Id) | 21 data cols, all NVARCHAR(150) |
| **`vendor.Gaslytics_14_Day_Ahead`** | 1,680 | forecastDate 2026-06-10…12-16 (118 vintages, 120 logs); flowDate 06-11…12-30 | (API_Log_Id, Id) | typed: flowDate/lastModifiedDate DATETIME, forecastDate DATE, *Id INT, modelId NVARCHAR(150), volume FLOAT |
| `staging.API_Gaslytics_Market_Balances` | 5,760 | — | (API_Log_Id, Id) | all NVARCHAR(150) |
| **`vendor.Gaslytics_Market_Balances`** | 2,088,925 | flowDate 2019-01-01…2026-12-15; 2,905 days, **2026-08-27 missing**; one log per day | (API_Log_Id, Id) | flowDate DATE, lastModifiedDate DATETIME, *Id INT, rowOrderRanking INT, modelId NVARCHAR(150), value FLOAT |
| `staging.API_Gaslytics_Pipeline_Flows` | 91,445,714 | raw per fetch, log ≥ 523446 | (API_Log_Id, Id) | 50 data cols, all NVARCHAR(150) |
| **`vendor.Gaslytics_Pipeline_Flows`** (V1) | 209,116,697 | flowDate 2014-01-01…2026-12-11; last write 2026-12-11 08:56 | (flowDate, Id) | append-only snapshots; typed (componentPointId NVARCHAR, pipelineId INT, FLOATs, bestAvailable BIT) |
| **`vendor.Gaslytics_Pipeline_Flows_V2`** | 77,930,290 | flowDate **2025-01-03**…2026-12-16 (01-01 and 01-02 absent); created 2026-12-11 | (flowDate, dateFrequency, nominationCycle, componentPointId, locationTypeCode) | as V1, but nominationCycle NVARCHAR(10) NN and locationTypeCode NVARCHAR(50) NN; one row per key, overwritten |

V1 caveat [V]: from August to October 2026 each flow day was fetched **once, on gas day D at ~06:15
CT**. Those days have almost no I1/I2 rows: 2026-10-15 has I1 = 1 and I2 = 4 in V1, against 20,241 and
21,071 in V2. Their later revisions were never captured. The June 2026 backfill days are complete, for
example 2024-06-14 and 2025-06-15.

### 9.6 Views and consumers [V]

| View | Over | Columns exposed | Uses `API_Info_Log` for |
|---|---|---|---|
| `vendor.v_Gaslytics_14_Day_Ahead` | 14_Day_Ahead **INNER JOIN** `API_Info_Log` | Id, **ReportDate**, flowDate, lastModifiedDate, forecastDate, dateFrequency, dateFrequencyDesc, modelType, marketType, functionType, pointOfView, domain, region, subregion, uom, volume | `ReportDate = TRY_CAST(API_Param AS DATE)`, the **fetch date**. It equals forecastDate except on 2026-09-04 and 11-21, where it labels the previous vintage. |
| `vendor.v_Gaslytics_Market_Balances` | Market_Balances **INNER JOIN** `API_Info_Log` | Id, **ReportDate**, flowDate, lastModifiedDate, dateFrequency, dateFrequencyDesc, domain, region, subregion, geographyType, geographyPov, concept, category, rowOrderRanking, uom, value | `ReportDate = API_Param`, which **equals flowDate on all 2,088,925 rows**, so it is redundant. |
| `vendor.v_Gaslytics_Pipeline_Flows` | V1, `NOLOCK` | 38 cols: Id, flowDate, lastModifiedDate, dateFrequency, dateFrequencyDesc, nominationCycle, legacyPointLogicPointId, legacyPointLogicLciId, legacyBentekPointId, componentPointId, componentCreateDate, pipelineOperatorName, pipelineName, pointName, meterTypePrimary, meterTypeSecondary, locationTypeCode, locationDescription, flowDirection, flowDirectionCode, zone, connectingParty, locProp, pointIsActive, domain, region, subregion, state, county, producingArea, latitude, longitude, designCapacity, uom, operationalCapacity, scheduledVolume, utilization, bestAvailable | not used |
| `vendor.v_Gaslytics_Pipeline_Flows_V2` | V2, `NOLOCK` | same 38 | not used |

The pipeline-flows views omit every `…Id` column, **including `pipelineId`**, which is needed for
uniqueness.

No other module in Mako, and no module in any of the 48 user databases on the server, references a
Gaslytics object. `msdb` has no job step that mentions it. So the readers are outside SQL modules.
`sys.dm_db_index_usage_stats` since the 2026-11-12 restart shows:
- **V1: 1,301 seeks and 65 scans**; the last seek was 2026-12-16 13:11, before this investigation began.
  V1 is still read even though it stopped loading on 12-11.
- V2: 990 seeks and 97 scans.
- Market balances: 69 scans, the last at 2026-12-16 07:59.
- 14-day: 4 scans, the last on 12-14.

The readers were not identified; the plan cache held none of their queries.

### 9.7 Legacy defects with evidence [V unless marked]

- **D1. HTTP status is never checked, and error bodies become data or vanish.**
  - On 2026-08-28 #63 and #64 both logged **complete with 0 rows and no error**
    (`API_Info_Log` 418019 and 418020), so the 2026-08-28 vintage and flow day 2026-08-27 are permanently
    missing.
  - #65 logged 600 `Object reference not set…` errors: 1 on 08-28 and 599 on 2026-12-11 between 19:2x
    and 19:37, one per flow day, immediately. That is an error body without `metadata`.
  - It also logged 155 `Error reading JObject … line 0` errors (empty body) in the June backfill (#64
    had 2).
  - Neither the status nor the body is logged, so the causes are unknowable.
- **D2. #63 failed silently for 69 days.** Between 2026-06-11 and 2026-08-18 it ran 9 times a day (the
  2-hour retry) and **none completed** (628 of 749 runs incomplete), with **zero error rows**. The only
  code paths that abandon a run without logging are these two [R]:
  - `GetAccessToken` returning `""` for a name not in its list when `TokenURL` is non-NULL.
  - `GetData` returning `null` for an unmatched name.
- **D3. #63 stores the wrong vintage under the wrong date.** It runs once at ≥06:00 CT. When S&P
  publishes late, the previous vintage is stored again under today's `ReportDate`, and the real vintage
  is lost. This happened on 2026-09-04 and 11-21.
- **D4. #63 keeps 14 of 8,022 rows.** It keeps only Western, Power, Forecast.
- **D5. #64 never re-reads.** It reads once at D+1 06:07 CT, **before** S&P's 06:16 CT recompute. The
  measured staleness is 240 of 720 values within hours, and 585 of 720 at six months (§3 item 4).
- **D6. No paging on #63/#64.** Anything beyond the default 1,000 rows is silently truncated. This is
  latent today.
- **D7. #65 can save a partial day as success.** An empty mid-sequence page returns the partial day.
  There is no retry or throttle against the 10/s limit.
- **D8. One long value fails the whole load.** Raw columns are NVARCHAR(150), so a value longer than 150
  characters fails the whole bulk copy. Columns come from the first object only.
- **D9. A day can be marked complete before it is processed.** `CompleteReport` precedes the processing
  proc. On 2026-12-14 and 15, three `Timeout expired` processing failures left logs complete but
  unprocessed; the next tick's loop picked them up.
- **D10. V2's MERGE updates every matched row on every fetch.** That is ~105k updates per flow day,
  ~1.2M per pass, and 43.2M rows read on 12-14, which is the cause of the 300 s timeouts. Nothing
  compares values.
- **D11. V2 silently de-duplicates two real rows into one.** This hit 2026-01-01, 11-01 and 12-01
  (§3 item 5).
- **D12. V2 never deletes.** Six vendor-deleted rows of 2026-12-10 are still in V2 (§3 item 6).
- **D13. Aggregates freeze early.** The D−10…D window stops re-reading an aggregate after ~10 days,
  while its values keep changing (10,040 changes on 12-01 between 12-11 and 12-13).
- **D14. V1 is incomplete and has no key.** It is missing I1/I2 for August–October and is append-only,
  so consumers must de-duplicate.
- **D15. History before 2021-12-16 exists only in V1.** The API no longer serves Daily rows from
  before that date.
- **D16. V2 has a coverage gap at its start.** V2 starts at 2025-01-03, and the market-balances history
  lacks 2026-08-27.

---

## 10. PointLogic relationship (brief)

The rows carry `legacyPointLogicPointId`, `legacyPointLogicLciId` and `legacyBentekPointId` [V]. S&P's
client describes them as point ids "used by the **legacy PointLogic service**" and "**legacy Bentek
service**". It calls this product the "Americas Gas service", and several attributes "utilize legacy
Bentek/PointLogic definitions" [R]. That reads as Gaslytics consolidating PointLogic and Bentek, but no
public S&P statement of succession or of a PointLogic sunset was found.

DLP's `IHSPointLogic` module (`api.connect.ihsmarkit.com`, `cs/v1/pointlogic/…`, including
`volumeHistory/point` → `arm.PointVolume`) keys on PointLogic point ids. `legacyPointLogicPointId` is the
join, but it is null on 1,464 of 104,572 rows.

---

## 11. Open questions

1. **Consumers.** Who reads V1 (still sought on 2026-12-16), V2, market balances and the 14-day table?
   Must the new tables, or compatibility views, reproduce the legacy view shapes? That includes
   `ReportDate`, and whether V1's pre-2021-12-16 history is kept as an archive.
2. **14-day scope.** Should the loader keep the full 8,022-row vintage (all sectors, geographies, normals
   and deltas) or only the legacy's 14 rows? Should duplicate vintages be stored when S&P is late?
3. **Market balances scope.** Should it load only `Daily`, or also Weekly, Monthly, Seasonal and Annual?
   S&P restates all history (2005 onward) daily. Does ARM want the latest values only, or revision
   history? How far back should a routine run re-read? The full Daily history is 578 calls.
4. **Pipeline-flows scope.**
   - Include the modelled `THR` and `""` rows (659 a day, re-stamped across all history daily)?
   - Include the aggregate frequencies, or derive them?
   - How deep should the backfill go? The API offers Daily from 2021-12-16, and V1 holds 2014 onward.
5. **Key change.** Add `pipelineId` to the pipeline-flows natural key. Without it, real rows collide
   (§6.4).
6. **Gas day.** Is S&P's `flowDate` the NAESB gas day? T and E stamps for flow day D appear on D−2
   (6.5). Ask S&P.
7. **Alternative feed.** Is `pipeline-flows-essentials-delta` (SCD2, entitled, apparently in Mcf, no
   names) of interest as a change feed? It is out of scope unless the user wants it.
8. **Quota.** Should S&P be asked for the per-key quota semantics, given the non-monotonic
   `remaining-day` header and that the key is shared with the legacy loader until cutover?
9. **Auth failures.** The 401/403 and 429 shapes are reconstructed, not observed. An observed shape needs
   a deliberately wrong credential, which the probe helper cannot send.

## 12. Implications for design

These are inputs to the designer, not a design.

- **Every request should:**
  - read the status, then the body. 422 is fatal, deterministic and never retried. 429, 5xx and timeouts
    are retried. A 404 has an empty body.
  - send `pageSize=10000` and a sort over the full key.
  - reconcile the rows read against `metadata.count`.
  - **assert that every row's `flowDate` (and `forecastDate`) is in the requested set.** This is the
    only guard against the ignored-filter 200 (§3 item 1).
- **Pipeline flows:**
  - The natural key needs `pipelineId`.
  - Rows are deleted upstream, so a flow day (or flow day and frequency) should be **replaced**, or deletes
    detected; merge-only is unsafe.
  - The Daily hot window needs a floor of **at least ~14 days**. Changes and new rows were measured at
    8–11 days, so the default `SettledAfterDays = 10` is too short.
  - Aggregates stay hot until their period ends, plus the same settle: Weekly 7 days, Monthly ~31,
    Seasonal ~6 months, Annual 12 months.
  - `THR` rows change for weeks.
  - `lastModifiedDate` filtering works and can find changed days cheaply (`GroupBy=flowDate`), but it
    returns ~1.8M re-stamped rows a day and cannot see deletes. Writes must be gated by content (a hash),
    not by the stamp.
  - A 14-day replace window is ~1.5M rows (~150 calls) per pass. That is far below the legacy's
    43M-row days, and well inside 20,000 calls a day even hourly.
- **Market balances:**
  - Re-read a rolling window every day. History is restated, so `SettledAfterDays` here is really "how
    stale we accept".
  - Use the 6-column key from §7.3. `modelId` is a string.
  - `lastModifiedDate` is useless as a signal for this endpoint.
- **14-day forecast:**
  - Poll from ~05:00 CT until the `forecastDate` equals today (it is sometimes late).
  - Append per `forecastDate`. The key is `(forecastDate, flowDate, modelId)`.
  - A missed day cannot be backfilled.
- **Types:**
  - `componentPointId` and market-balances `modelId` are strings; `pipelineOperatorId` is BIGINT.
  - `utilization` needs 9 decimals; the other measures need 3, and `scheduledVolume` can be negative.
  - `lastModifiedDate` is DATETIME2(6), UTC. `flowDate` and `forecastDate` are DATE.
  - Two `uom` values share one column. Decide how to normalise `""` against null.
- **The legacy views add `ReportDate` from `API_Info_Log`, which the new loader cannot write.**
  - For market balances it is simply `flowDate`.
  - For the forecast it should become `forecastDate`. This also fixes D3.
