# Eurostat (dissemination API) — source field reference

Stage-1 API documentation for the **Eurostat** loader, which replaces rows **37–41** of the
legacy `etl-tools\API_Loader` (`Mako.vendor.API_Info`). Five monthly energy datasets:

| # | Code | Title (EN) |
|---|---|---|
| 37 | `nrg_cb_gasm` | Gas supply, transformation and consumption - monthly data |
| 38 | `nrg_ti_gasm` | Natural gas imports - monthly data |
| 39 | `nrg_chdd_m` | Cooling and heating degree days by country - monthly data |
| 40 | `nrg_cb_pem` | Net electricity generation by type of fuel - monthly data |
| 41 | `nrg_te_gasm` | Natural gas exports - monthly data |

Target: new database **`Eurostat`**, schema **`arm`** (IT will create it; it does not exist yet).
Nothing here is a design. Stage 2 decides tables, units and keys.

---

## Verification provenance (READ THIS)

Every statement is tagged **[V]** (verified: observed on 2026-12-16, method stated) or
**[R]** (reconstructed: from vendor docs or legacy code, not observed).

| Item | Status | How |
|---|---|---|
| All five full datasets: dimensions, code lists, value and flag encoding, counts | **[V]** | Each dataset downloaded in full once (JSON-stat for 37/38/39/40, SDMX-CSV for 41) and decoded with a throwaway C# profiler. |
| JSON-stat decoding (flat index → codes) | **[V]** | `nrg_cb_pem` decoded from JSON-stat and from SDMX-CSV: 213,427 lines (key + value text + flag) identical, 0 differences. |
| Natural key uniqueness | **[V]** | Over complete datasets (§9). |
| Change signals (dataflow annotations, TOC, `updated`, Last-Modified/304, `updatedAfter`) | **[V]** | Live probes, repeated across backend nodes (§5). |
| Status matrix (bad code, bad filter, future period, async, 404, 400) | **[V]** | Live probes (§6). |
| Async extraction (JSON 413, SDMX 200 + SOAP envelope, status/data endpoints) | **[V]** | Triggered twice on purpose and polled to AVAILABLE (§6.2). |
| `EXTRACTION_TOO_BIG` (> 5,000,000 cells) | **[R]** | Vendor docs only. The largest dataset here (6.18M cells) went async instead of being rejected. |
| Release times 11:00 / 23:00 Luxembourg time | **[V]** + **[R]** | Every annotation timestamp seen is 11:00 or 23:00 local; vendor docs say the same. |
| Update cadence and revision depth | **[V]** | From the legacy's own vintages in Mako (352 daily copies of `nrg_cb_gasm` in staging, all daily copies of `nrg_chdd_m` in its final table, last-change dates in the others) (§8). |
| Legacy behaviour and defects | **[V]** | `sys.sql_modules`, `vendor.API_Info_Log`, `vendor.API_Info_Error_Log`, and data in the `ESTAT` tables, all read-only (§11). |
| Who reads the `ESTAT` tables outside Mako | **unknown** | No SQL object in any of the 49 databases on ARMH-OPSDB01 references them, but index-usage stats show reads (§11.6). |

Probe artefacts (gitignored): `scratchpad\probes\Eurostat\` (full downloads, `keys_*.tsv` decoded
key lists, `errors\`, `sdmx\`).

Request budget actually spent (Eurostat is public): about 80 requests, all serial except one
background poll. Full-dataset bodies: `nrg_ti_gasm` 1 (JSON); `nrg_te_gasm` 2 (CSV; the second was
an unintended 200 during the conditional-GET test); `nrg_cb_gasm` 3 (JSON + 2 CSV during the 304
tests); `nrg_cb_pem` 3 (JSON, CSV, TSV); `nrg_chdd_m` 2 JSON + 8 CSV (≈178 KB each, during the
304 tests). The async polls read at most 64 KB of each body.

---

## Gate status: READ PATH VERIFIED LIVE (all five datasets). Change detection answered. No SQL exists.

---

## ⚠⚠ THE THINGS THAT WILL BITE YOU (silent if you get them wrong)

1. **HTTP 413 from the JSON API is "come back in a minute", not an error.** The body is
   `{"error":[{"status":413,"id":413,"label":"ASYNCHRONOUS_RESPONSE. Your request will be treated
   asynchronously. Please try again later."}]}`. The same request returned 200 46 s later. It is the
   legacy's most common download failure. 90% of its 413 days were days the dataset changed, because
   a release empties the cache. §6.2
2. **The SDMX API's async answer is HTTP 200**, with a SOAP XML envelope (`Content-Type:
   application/xml`) where you asked for gzip CSV. A client that checks only the status code parses
   XML as CSV, or stores nothing. §6.2
3. **An unknown code or an out-of-range period in a JSON filter returns HTTP 200 with
   `"value":{}`**, and that dimension's `size` is 0. It looks exactly like "no data".
   (`geo=ZZ` → 200. The SDMX API answers 400 for the same mistake.) §6.1
4. **Labels are not identifiers, and the legacy keys on labels.** Eurostat renamed partner `KR`
   from "South Korea" to "Republic of Korea" on 2026-11-17. The legacy now holds the whole Korea
   history twice (21,712 stale rows + 21,824 new rows in `ESTAT.nrg_ti_gasm`). Codes change too:
   `CF_NR` became `CF_NR_OTH` in `nrg_cb_pem` on 2026-06-04 (8,302 stale rows). §8.4, §11.7
5. **Observations disappear.** Eurostat withdraws cells: `nrg_cb_gasm`'s count fell on 8 legacy
   days. It also slides `nrg_chdd_m`'s window, dropping 1979 when 2025 arrived. A merge that never
   deletes keeps them forever. Example: Austria `FC_IND` 2026-10 is still 0 in Mako, but Eurostat
   stopped publishing it on 2026-12-01. §8.3
6. **Revisions are deep.** Month over month, `nrg_cb_gasm` changes values 12–17 months back.
   `nrg_cb_pem` revised back to 2017 in June 2026. `nrg_chdd_m` recomputes its entire 45-year history
   once a year (19,812 of 32,016 values changed on 2026-04-21). A short hot window loses those
   changes. §8.2
7. **`updatedAfter` is silently ignored.** An `updatedAfter` in the future still returns every row.
   It cannot drive incremental loads. §5
8. **Conditional GET depends on the backend node, and `Last-Modified` is wrong.** Some `rps-NN`
   nodes answer `304`, others always `200`. `Last-Modified` is the local release time *plus* its UTC
   offset again, labelled GMT. For example, 11:00 CET appears as `12:00:00 GMT`, when the true UTC
   time is 10:00. §5
9. **A flag can change while the value stays the same** (for example, provisional → final). Cells
   with a status and no value (confidential `|C`, missing `m`) carry information. The legacy drops
   both. §3.4
10. **Eurostat geo codes are not ISO 3166.** Greece is `EL`, the United Kingdom is `UK`, Kosovo is
    `XK`. There are aggregates too: `EU27_2020`, and `EA21`, which appeared in 2026. §10
11. **Time filters take `2026-10` only.** `2026M10`, the old bulk-file style, gets HTTP 400. §2.3
12. **The JSON API does not compress.** It ignores `Accept-Encoding: gzip`, so the full
    `nrg_ti_gasm` is 42 MB of JSON. SDMX with `compressed=true` returns the same data as a 7.2 MB
    gzip. §2.4

---

## 1. Connection

| | |
|---|---|
| Host | `https://ec.europa.eu/eurostat/api/dissemination` **[V]** |
| Auth | none — public **[V]** |
| Protocol | HTTPS; GET (and HEAD) only (`Access-Control-Allow-Methods: GET`) **[V]** |
| Load balancing | many backend nodes, identified by the `X-Target-Serv=rps-NN` cookie (seen: 15, 16, 17, 19, 20, 26, 27, 28). Behaviour differs per node for conditional GET (§5). **[V]** |
| Rate limits | none published as numbers. Vendor docs **[R]**: "fair use" can force any request asynchronous, based on concurrent extractions, request counts and cumulative cost per day / 7 days / 30 days. Eurostat asks clients to send one extraction at a time and not to parallelise. |
| Caching | an identical request already served is answered from cache, synchronously **[R]**. A release invalidates the cache (consistent with §6.2's 413 correlation **[V]**). |

## 2. Request patterns

### 2.1 Statistics API (JSON-stat 2.0) — what the legacy uses

```
GET {host}/statistics/1.0/data/{datasetCode}?lang=EN[&{dim}={code}...][&time filter]
```

| Parameter | Notes |
|---|---|
| `lang` | `EN` \| `FR` \| `DE`; anything else → 400 `Invalid value for 'wsLanguage' parameter.` **[V]** Changes **labels only**, never codes. |
| `format` | only `JSON` (default) **[R]** |
| `{dim}={code}` | Dimension filter; repeat to select more codes. Dimension names and codes are case-insensitive: `geo=de&nrg_bal=imp` worked **[V]**. An unknown dimension name → 400. An unknown code → **200 empty** (§6.1). **[V]** |
| `time` / `TIME_PERIOD` | one period **[V]** |
| `sinceTimePeriod`, `untilTimePeriod` | May be combined **[V]**. |
| `lastTimePeriod=N` | the latest N periods **[V]** |
| (rule) | Only one time parameter per query, except since+until. Otherwise 400: `'TIME' parameter, 'TIME_PERIOD' parameter, 'lastTimePeriod' parameter and 'sinceTimePeriod' parameter cannot be set at the same time.` **[V]** |
| `geoLevel` | `aggregate`/`country`/`nuts1..3`/`city`; not with `geo` **[R]** |

### 2.2 SDMX 2.1 REST

```
GET {host}/sdmx/2.1/data/{datasetCode}[/{key}]?format=SDMX-CSV|TSV[&compressed=true][&startPeriod=..][&endPeriod=..][&lastNObservations=N]
GET {host}/sdmx/2.1/dataflow/ESTAT/{datasetCode}          (structure + change annotations, §5)
```

- `{key}` is dot-separated in the dataset's **dimension order without `time`**. Use `+` for OR, and
  leave a position empty for all codes. Example: `M.G3000+G3200.NO+RU+TOTAL.MIO_M3.DE+NL` for
  `nrg_te_gasm`. A key with the wrong number of positions → 400 fault 140
  `INVALID_QUERY_NB_FILTERS`. **[V]**
- `compressed=true` → gzip body, `Content-Disposition: attachment; filename="estat_{code}_en.csv.gz"`.
  The Content-Type stays `application/vnd.sdmx.data+csv; version=1.0.0`, and there is **no**
  `Content-Encoding` header, so the body is a .gz file, not a transfer encoding. **[V]**
- `lastNObservations=2` returned the last 2 periods **that have a value** for each series. **[V]**
  It does not reduce the cost estimate. **[R]**
- `updatedAfter` → **ignored** (§5). **[V]**
- Structure queries take one dataflow id per call. `+` or comma-separated lists → 404 fault 100
  `ERR_NOT_FOUND_4`. **[V]**

### 2.3 SDMX 3.0 REST

```
GET {host}/sdmx/3.0/data/dataflow/ESTAT/{code}/1.0/{key}?format=csvdata&formatVersion=2.0&c[TIME_PERIOD]=ge:2026-09
```

Works **[V]**. The columns are `STRUCTURE,STRUCTURE_ID,<dims>,TIME_PERIOD,OBS_VALUE,OBS_FLAG,CONF_STATUS`,
and there is no `LAST UPDATE` column. It offers nothing this loader needs beyond 2.1.

**Time period format** in every API, both in responses and in filters: monthly is `YYYY-MM` (`2026-10`).
`time=2026M10` and `sinceTimePeriod=2026M09` both answer 400. **[V]**

### 2.4 Formats and sizes (same data, measured 2026-12-16) [V]

| Dataset | JSON-stat | SDMX-CSV gz | TSV gz | Time to download, full |
|---|---:|---:|---:|---|
| `nrg_chdd_m` | 485,841 B | 177,568 B | — | JSON 2.8 s |
| `nrg_cb_gasm` | 2,161,156 B | 736,308 B | — | JSON 6.3 s |
| `nrg_cb_pem` | 3,361,637 B | 1,184,074 B | 466,568 B | JSON 3.5 s |
| `nrg_ti_gasm` | **42,172,471 B** | (≈7.2 MB by analogy) | — | JSON **31.8 s** (TTFB 0.48 s, cached) |
| `nrg_te_gasm` | (≈42 MB by analogy) | 7,220,881 B | — | CSV 27.2 s, then 17.4 s |

JSON-stat sent `Accept-Encoding: gzip` came back uncompressed, without `Content-Encoding`. **[V]**

## 3. JSON-stat 2.0 response

### 3.1 Root fields [V]

| Field | Type | Meaning | Legacy use |
|---|---|---|---|
| `version` | string `"2.0"` | | ignored |
| `class` | string `"dataset"` | An error body has no `class` (§6) | ignored |
| `label` | string | dataset title, in `lang` | ignored |
| `source` | string `"ESTAT"` | | ignored |
| `updated` | string `yyyy-MM-ddTHH:mm:ss±hhmm` | **= the dataflow's `UPDATE_DATA`** (§5) | ignored |
| `value` | **object**: `"flatIndex"` → number | **sparse**: only cells that have a value | decoded |
| `status` | object: `"flatIndex"` → string | flags. Present only if any cell has a flag; may index cells absent from `value` | **ignored** |
| `id` | string[] | dimension ids, in cube order | used |
| `size` | int[] | category count per dimension, in the same order | read, not used |
| `dimension` | object | `{dimId: {label, category: {index: {code: position}, label: {code: text}}}}` | labels used |
| `extension` | object | see 3.3 | ignored |

`value` was always an **object** for these datasets (JSON-stat also allows an array). The values
were always JSON **numbers**: never `null`, never strings, never exponent form. They keep the
vendor's fixed decimals (`0.000`, `0.37`). **[V]**

### 3.2 Decoding [V]

Row-major order, with the **last** dimension (`time`) varying fastest. With
`mult[last]=1` and `mult[i] = mult[i+1] * size[i+1]`:
`position_i = (flatIndex / mult[i]) % size[i]`, and the code is the `category.index` key whose value
is `position_i`. Verified by the CSV round trip described in the provenance table.

### 3.3 `extension` [V]

`lang`, `description` (HTML), `id` (upper-case dataflow id, e.g. `NRG_CB_GASM`), `agencyId`
(`ESTAT`), `version` (`"1.0"`), `datastructure {id, agencyId, version}` (the DSD version, e.g.
`211.0`; it increments often), `status.label` (flag → text, see 3.4),
`positions-with-no-data {dim: [positions]}` (in a filtered result, the category positions that have
no data), and `annotation[]`, which carries the same items as the dataflow (§5): `{type, date}` or
`{type, title}`, including `UPDATE_DATA`, `UPDATE_STRUCTURE`, `OBS_COUNT`,
`OBS_PERIOD_OVERALL_LATEST/OLDEST`.

### 3.4 Flags (`status`) [V]

In JSON-stat a cell's status string is the **concatenated `OBS_FLAG` letters**, followed by
**`|` + `CONF_STATUS`** when the cell is confidential. SDMX-CSV carries the same information in two
columns, `OBS_FLAG` and `CONF_STATUS`.

| Flag | Label (from `extension.status.label`) | Seen in | With value? |
|---|---|---|---|
| `p` | provisional | 37, 38, 40, 41 | yes |
| `e` | estimated | 37, 38, 40 | yes |
| `n` | not significant | 37, 40 | yes |
| `d` | definition differs (see metadata) | 40 | yes |
| `u` | low reliability | 40 | yes |
| `b` | break in time series | 38, 41 | yes |
| `bp` | break in time series, provisional | 38, 41 | yes (two letters, one string) |
| `m` | missing value; data cannot exist | 37, 38, 41 | **never**: status-only cell |
| `\|C` | \|confidential (OBS_FLAG empty, CONF_STATUS `C`) | 37, 40 | **never**: status-only cell |

Eurostat also documents `c`, `f`, `r`, `s`, `z` and others **[R]**. A loader must accept any
string here, not an enum.

## 4. SDMX-CSV 1.0 and TSV [V]

**SDMX-CSV** (`format=SDMX-CSV`) — long format, one row per cell. Rows include `m` and confidential
cells with an empty `OBS_VALUE`.

```
DATAFLOW,LAST UPDATE,freq,siec,partner,unit,geo,TIME_PERIOD,OBS_VALUE,OBS_FLAG,CONF_STATUS
ESTAT:NRG_TE_GASM(1.0),16/12/26 11:00:00,M,G3000,NO,MIO_M3,DE,2026-06,0.000,,
```

- `LAST UPDATE` is the same for every row: the dataset's `UPDATE_DATA` as `dd/MM/yy HH:mm:ss`,
  Luxembourg local time, **with no offset**. It is not a per-observation timestamp.
- No quoting was seen (0 quoted lines in 2.47M); codes contain no commas.
- Row counts: `te` 2,471,287 = 2,465,343 values + 5,944 `m`; `pem` 213,427 = 213,137 + 290 `C`.

**TSV** (`format=TSV`) — wide format, one row per series and one column per period. The header is
`freq,siec,unit,geo\TIME_PERIOD<TAB>2008-01 <TAB>...`, and every period label carries a trailing
space. A cell is `value<space>flags`: `"0.000 "`, `"12.3 e"`, `": "` for no value, and
**`": @C"` for confidential** (CONF_STATUS gets an `@` prefix). Because the format is wide, it is
compact (pem 467 KB gz), but it has to be unpivoted.

## 5. How to know a dataset changed WITHOUT downloading it

**Answer: `GET {host}/sdmx/2.1/dataflow/ESTAT/{code}`. It is ≈6 KB and takes 0.3–0.5 s.** Read
these annotations **by `AnnotationType`**, because their order varies between dataflows **[V]**:

| AnnotationType | Example (`nrg_cb_gasm`, 2026-12-16) | Use |
|---|---|---|
| `UPDATE_DATA` | `2026-12-16T11:00:00+0100` | **primary change token**; equals JSON `updated` and CSV `LAST UPDATE` |
| `UPDATE_STRUCTURE` | `2026-12-15T23:00:00+0100` | secondary token (codes and periods added or removed, §8.4) |
| `OBS_COUNT` | `130492` | = cells **with a value**. Equals the TOC `values`, the JSON `value` entry count and the legacy `RecordsCount`. Use it as a completeness check on read. |
| `OBS_PERIOD_OVERALL_OLDEST` / `_LATEST` | `2008-01` / `2026-11` | history bounds |
| `DISSEMINATION_TIMESTAMP_DATA` | = `UPDATE_DATA` in all 5 | redundant |
| `DISSEMINATION_TIMESTAMP_GLOBAL` / `_PLANNED` | `nrg_chdd_m`: `2026-10-02T23:00+0200` while `UPDATE_DATA` is `2026-05-08` | **not** a data signal: it moves without any data change |

The other candidates, and why they are not the answer **[V]**:

| Candidate | Verdict |
|---|---|
| TOC `catalogue/toc/txt?lang=en` (2.0 MB, every dataset; columns `title, code, type, last update of data, last table structure change, data start, data end, values`) | Correct, but **date only** (`16.12.2026`). It cannot tell the 11:00 release from the 23:00 one on the same day. The XML TOC (`catalogue/toc/xml`) also has only `dd.MM.yyyy`. Usable as a coarse cross-check. |
| JSON `updated` | Correct and to the second, but it needs a data request. The smallest filtered JSON request is ≈3–13 KB. Use it only as a fallback. |
| HTTP `ETag` | Never sent. |
| `Last-Modified` / `If-Modified-Since` | 200 responses carry **no** `Last-Modified`. With `If-Modified-Since` set, some nodes (rps-27/28 seen) answer **304** with `Last-Modified`; others (rps-15/17/19/20) always answer **200** with the full body. Same request: 2 of 4 tries got 304 for `nrg_cb_gasm`, 0 of 4 for `nrg_chdd_m`, which had returned 304 once 10 minutes earlier. The value is also wrong: `nrg_chdd_m` (`UPDATE_DATA 11:00+0200`) → `Fri, 08 May 2026 13:00:00 GMT`; `nrg_cb_gasm` (`11:00+0100`) → `12:00:00 GMT`. True UTC is 09:00 and 10:00. The JSON Statistics API ignores `If-Modified-Since` entirely (200, full body). |
| HEAD | 200 with `Content-Length` only, and no date header. |
| `updatedAfter` (SDMX 2.1) | **Ignored.** `updatedAfter=2026-12-17T00:00:00` (future) returned the same 38,542 bytes as `…16T00:00:00`. |
| SDMX 3.0 structure for 5 ids in one call | 404 (one id per call). |

**Checked across nodes:** `nrg_cb_pem` and `nrg_chdd_m` dataflows were fetched from two different
nodes each, and their annotations were identical. **[V]**

**Is the token trustworthy?**
- It moves on every real change seen. Across the legacy's 50 daily `nrg_cb_gasm` vintages
  (2026-10-28 → 12-16), the aggregate checksum of key and value changed in 15 of the 49
  day-over-day comparisons: 11-03, 11-04, 11-13, 11-14, 11-16, 11-17, 11-18, 11-20, 11-24, 11-25,
  11-26, 12-01, 12-04, 12-11, 12-16. Today's change matches `UPDATE_DATA 2026-12-16T11:00`.
  **The other 34 downloads repeated the previous day's content.** **[V]**
- It can move **without** a value change. `nrg_chdd_m`'s `UPDATE_DATA` is 2026-05-08, but its
  legacy vintages show no value or row change on or after that date. The cost is one unnecessary
  download. **[V]**
- A data change can show up under `UPDATE_STRUCTURE`. `nrg_chdd_m`'s values, new geos (CH, UK) and
  new year (2025) all appeared in the legacy run of 2026-04-21 06:05 Central. That matches
  `UPDATE_STRUCTURE 2026-04-20T23:00+0200`, not the current `UPDATE_DATA`. **[V]** A token built from
  `UPDATE_DATA` alone could miss a change like that, so use both.

Releases happen only at **11:00 and 23:00 Luxembourg time** (04:00 and 16:00 US Central for most of
the year). Every timestamp seen ends in `T11:00:00` or `T23:00:00`. **[V]**/**[R]** The dataflow
document is regenerated within a minute of a release (`m:Prepared` 11:00:05–11:00:47). **[V]**

## 6. Status matrix

### 6.1 Statistics API (JSON-stat) [V]

Error bodies are `{"error":[{"status":<int>,"id":<int>,"label":"..."}]}`. Note the **array**: the
vendor docs show an object, and show the async case as `"warning"`.

| Case | HTTP | Body | Classification |
|---|---|---|---|
| OK | 200 | dataset | |
| Unknown dataset code (`nrg_xx_gasm`) | **404** | `id 100 ERR_NOT_FOUND_4: NRG_XX_GASM (DATA_FLOW:ALL,1.0) is not available for dissemination.` | config error, fail loudly |
| Unknown dimension name (`foo=bar`) | 400 | `id 150 INVALID_QUERY_DIMENSION: ... Dimension "FOO" is not defined` | malformed |
| ⚠ Unknown code value (`geo=ZZ`) | **200** | dataset with `value:{}`, that dimension's `size` 0 | **looks like an empty read**: malformed |
| ⚠ Period beyond data (`time=2030-01`) | **200** | `value:{}`, `time` size 0 | empty, indistinguishable from the case above |
| Valid filter, cell exists but is 0 | 200 | `value:{"0":0.000,...}` | data |
| `time=2026M10`, `time=garbage` | 400 | `id 400 Invalid value for 'time' parameter.` | malformed |
| Two time parameters | 400 | `id 400 ... cannot be set at the same time` | malformed |
| `lang=XX` | 400 | `id 400 Invalid value for 'wsLanguage' parameter.` | malformed |
| ⚠ Not cached and large | **413** | `id 413 ASYNCHRONOUS_RESPONSE. Your request will be treated asynchronously. Please try again later.` | **transient**: resend the identical request later (§6.2) |
| Not cached and > 5M cells | 413 | `EXTRACTION_TOO_BIG` **[R]**, not observed | malformed (filter it) |
| Vendor fault | 500 | (legacy saw it 2026-12-16 06:05 Central for `nrg_cb_gasm`, and it succeeded at 08:05) | transient |
| ⚠ Maintenance page | 2xx + **HTML** | legacy JSON parse failed with `'<' is an invalid start of a value` for **all 5 datasets at the same minute** on 2025-10-23, 2026-04-13, 2026-06-25 and 2026-09-21 (all 06:05 Central). `GetStringAsync` returns only on a 2xx, so the HTML came with a success status. **[R from legacy evidence]** | transient: check Content-Type and parse before trusting |
| DNS / TLS / reset | — | legacy: `No such host is known` (2026-11-16, all 5), `The SSL connection could not be established`, `Error while copying content to a stream` | transient |

### 6.2 Asynchronous extraction [V]

Vendor rules **[R]**: an uncached request is costed as the product of the matched positions per
dimension. Below 500,000 cells it is synchronous, from 500,000 to 5,000,000 it is asynchronous, and
above that it is rejected. Results expire "after a few days", or sooner when the dataset is
updated. Observed:

- **JSON-stat**: `nrg_te_gasm?sinceTimePeriod=2016-01` (3.57M cells) and the full `nrg_ti_gasm` with
  `lang=DE` (6.18M cells, which was *not* rejected) both → **413 ASYNCHRONOUS_RESPONSE**.
  The identical requests returned **200 within 46 s**, on the first re-poll. There is no key. You
  resend the same URL.
- **SDMX 2.1**: `nrg_ti_gasm?format=SDMX-CSV&startPeriod=2017-01&compressed=true` → **HTTP 200**,
  `Content-Type: application/xml`, with this body:
  ```xml
  <env:Envelope ...><env:Body><ns0:syncResponse ...><processingTime>74</processingTime>
  <queued><id>5d765c79-...</id><status>SUBMITTED</status></queued></ns0:syncResponse></env:Body></env:Envelope>
  ```
  Then `GET {host}/1.0/async/status/{id}` → `<ns1:status>PROCESSING</ns1:status>`, and AVAILABLE
  ≈21 s later. Then `GET {host}/1.0/async/data/{id}` → 200, `application/octet-stream`,
  `estat_nrg_ti_gasm_filtered_en.csv.gz`, a gzip body. Other status values per the vendor
  **[R]**: SUBMITTED, PROCESSING, AVAILABLE, EXPIRED, UNKNOWN_REQUEST, ERROR. Fetching data too early
  returns fault 100 `DATA_NOT_YET_AVAILABLE`.
- **The legacy's own evidence**: 99 days with a 413 for `nrg_ti_gasm` and 98 for `nrg_te_gasm`.
  89 and 87 of those (≈90%) fell on days the dataset's observation count changed. That count is a
  lower bound on update days, so the true share is higher. Roughly half of all update days produced
  a 413 for the first full request.

### 6.3 SDMX 2.1 errors [V]

The body is a SOAP fault `<S:Fault><faultcode>N</faultcode><faultstring>...</faultstring></S:Fault>`,
`application/xml`.

| Case | HTTP | faultcode / text |
|---|---|---|
| Unknown dataset | 404 | 100 `ERR_NOT_FOUND_2: DATA_SET:NRG_XX_GASM is not available for dissemination.` |
| Unknown code in key (`.ZZ`) | **400** (unlike JSON's 200) | 150 `INVALID_QUERY_DIMENSION_VALUE: ... GEO=ZZ.` |
| Period beyond data (`startPeriod=2030-01`) | **400** | 150 `... TIME_PERIOD: >=2030-01-01.` |
| Wrong number of key positions | 400 | 140 `INVALID_QUERY_NB_FILTERS: Incorrect number of filters` |
| Async | **200** | SOAP `syncResponse/queued` (§6.2) |

## 7. Time semantics

- **Period**: `YYYY-MM`, a calendar month. There is no day and no time zone. All five datasets are
  `freq=M` only. **[V]**
- **Release instants**: `UPDATE_DATA` / `UPDATE_STRUCTURE` carry an explicit offset
  (`+0100` in winter, `+0200` in summer), so they convert unambiguously. SDMX-CSV `LAST UPDATE` is the
  same instant in local time **without** an offset (`16/12/26 11:00:00`). `Last-Modified` is wrong
  (§5). **[V]**
- An 11:00 Luxembourg release lands at 04:00 Central. During the US/EU DST mismatch weeks (from
  mid-March to late March, and from late October to early November) it lands at 05:00. A 23:00
  release lands at 16:00, or 17:00 in those weeks. Derived from the annotation offsets.
- The legacy's `RecordDate` / `API_Param` are server-local (Central) dates of *its* run, not
  Eurostat's release time. **[V]**

## 8. Publication and revision behaviour [V]

### 8.1 Cadence

| Dataset | Evidence | Cadence |
|---|---|---|
| `nrg_cb_gasm` | exact daily fingerprints: 15 changes in 49 day-over-day comparisons; obs count changed on 193 of 519 legacy days | ~2–3 releases per week (current `UPDATE_DATA` 11:00, `UPDATE_STRUCTURE` 23:00; one legacy run a day cannot tell the two apart) |
| `nrg_ti_gasm` / `nrg_te_gasm` | count changed on 178/516 and 176/513 days; last-change dates match `cb_gasm`'s days | same release days as `cb_gasm` |
| `nrg_cb_pem` | count changed on 178/519 days; latest `UPDATE_DATA` 2026-12-11 | ~2–3 per week |
| `nrg_chdd_m` | count changed on **1** of 519 days (2026-04-21) | **annual** (April), plus no-op token bumps |

**Latest period vs. release date** (2026-12-16): the gas datasets already hold **2026-11**, the
month just ended, but sparsely (`cb_gasm` 2026-11: 247 obs vs ~1,080 in a full month; 2026-10: 821;
2026-09: 1,036). Months fill in over about three months. `nrg_cb_pem` is one month behind (2026-10:
570 of ~1,666). `nrg_chdd_m` ends at 2025-12.

### 8.2 Revision depth

**`nrg_cb_gasm`**, comparing the first legacy vintage of each month (staging holds every daily
vintage since 2025-12-30). The table counts values *changed* vs. the previous month's vintage, by
how old the period was:

| Vintage month | 0–3 mo | 4–6 | 7–12 | 13–24 | >24 | max age (months) |
|---|---:|---:|---:|---:|---:|---:|
| 2026-02 (vs 2026-01-01, whose content equalled 2025-12-30's) | 176 | 151 | 212 | 135 | 123 | 37 |
| 2026-04 | 142 | 178 | 280 | 142 | 0 | 15 |
| 2026-06 | 143 | 245 | 54 | 32 | 0 | 17 |
| 2026-11 | 155 | 191 | 229 | 24 | 0 | 16 |
| 2026-12 | 180 | 233 | 291 | 0 | 0 | 11 |

*New* observations also arrive for old periods (late reporters), up to 17 months back
(2026-06: 60 new cells aged 13–24 months).

**`nrg_cb_pem`** (last-change date per row in the final table): 2026-06-05 rewrote 5,609 values back
to **2017-01** (the day after the `CF_NR`→`CF_NR_OTH` change). 2026-08-28 reached back to 2024-04, and
2026-07-22 to 2025-01.

**`nrg_ti_gasm`**: most changes fall in the last 2–4 months. 2026-11-13 reached 2026-01.

**`nrg_chdd_m`**: on 2026-04-21, **19,812 of 32,016 historical values (1980–2024) changed**. For
example, AT HDD 2010-01 went from 680.92 to 685.53. On the same day 2025 was added, CH and UK were
added with full history, and **1979 was removed**. The window is a rolling 46 years
(1979–2024 → 1980–2025).

### 8.3 Withdrawals

`nrg_cb_gasm`'s count decreased on 8 legacy days. On 2026-12-01 two cells vanished outright
(AT `FC_IND` 2026-10, both units, previously `0`) and 36 changed. Today they are absent from the
dataset entirely, with no value and no flag. **[V]**

### 8.4 Code and label changes

- Partner `KR` label: "South Korea" → "Republic of Korea", visible from the 2026-11-17 run. **[V]**
- `nrg_cb_pem` SIEC: `CF_NR` "Combustible fuels - non-renewable" (last seen 2026-06-02) →
  `CF_NR_OTH` "Combustible fuels - non-renewable - other" (from 2026-06-04). This is a **code**
  change. The old code no longer exists in the dataset. **[V]** (The old code is inferred from the
  label, because the legacy stores labels.)
- `EA21` "Euro area – 21 countries (from 2026)" exists in the gas datasets. **[V]**
- `UPDATE_STRUCTURE` and the DSD version (e.g. `211.0`) move with changes like these. **[V]**

## 9. Natural key verification [V]

**Key = every dimension code + `TIME_PERIOD`.** It cannot be anything else:

- **JSON-stat**: each cube position is a unique code tuple by construction. The decoded key sets
  had 0 label-tuple collisions in all five datasets. Labels happen to be unique today, but 8.4 shows
  they are not stable.
- **SDMX-CSV `nrg_te_gasm`**: 2,471,287 rows, 2,471,287 distinct `(freq,siec,partner,unit,geo,TIME_PERIOD)`,
  0 duplicates.
- **SDMX-CSV `nrg_cb_pem`**: 213,427 rows, 213,427 distinct, 0 duplicates.
- Values and flags are attributes of the key. A key can have a flag and **no value** (§3.4).

`freq` has a single code (`M`) everywhere, and `siec` has one code (`G3000`) in `nrg_cb_gasm`.
Today they add no uniqueness, but they are dimensions of the DSD and may gain codes.

## 10. Per-dataset field reference [V]

Common observation fields, present in every dataset:

| Field | Source (JSON-stat / SDMX-CSV) | Type | Null? | Example | Notes |
|---|---|---|---|---|---|
| `freq` | dim `freq` | code, ASCII, len 1 | No | `M` | only `M` |
| `TIME_PERIOD` | dim `time` / `TIME_PERIOD` | `YYYY-MM` | No | `2026-10` | |
| `OBS_VALUE` | `value[idx]` / `OBS_VALUE` | decimal | **Yes** (status-only cells) | `6738.143` | see max per dataset |
| `OBS_FLAG` | `status[idx]` part before `\|` / `OBS_FLAG` | string 0–2 chars seen | Yes | `p`, `bp` | |
| `CONF_STATUS` | `status[idx]` part after `\|` / `CONF_STATUS` | string, 1 char seen | Yes | `C` | |
| label of each code | `dimension.{d}.category.label` | Unicode text, language-dependent | — | `Türkiye` | non-ASCII present: `Türkiye`, `Côte d’Ivoire` (U+2019), `São Tomé…`, `Curaçao`, en dash in `Euro area – 21…`, `Kosovo*` |

Dataset-level fields (one per release): `updated`/`UPDATE_DATA`, `UPDATE_STRUCTURE`, `OBS_COUNT`,
the DSD version and `label`.

### 10.1 `nrg_cb_gasm` (#37)

- Dimension order: `freq, nrg_bal, siec, unit, geo, time`. Size `1,16,1,2,41,227`, so 297,824 cells.
- Values **130,492**. Status-only 624 (`|C` 252, `m` 372). Flags on values: `p` 779, `e` 238, `n` 50.
- Value range: max |v| **2,430,669.659**, 7 integer digits, **3 decimals**, **5,614 negatives**
  (stock changes, statistical differences).
- Periods 2008-01 → 2026-11. DSD 211.0. `UPDATE_DATA` 2026-12-16T11:00+0100.
- `nrg_bal` (16, codes ≤10 chars, labels ≤80): `IPRD, TOS, IMP, EXP, STK_CHG_CG, STK_CHG_MG, INTMARB, IC_OBS, IC_CAL_MG, TI_EHG_MAP, DL, VENT, FLARE, FC_IND, FC_OTH, STATDIFF`
- `siec` (1): `G3000` Natural gas. `unit` (2): `MIO_M3` Million cubic metres, `TJ_GCV` Terajoule (GCV).
- `geo` (41, ≤9 chars): `EU27_2020, EA21, BE, BG, CZ, DK, DE, EE, IE, EL, ES, FR, HR, IT, CY, LV, LT, LU, HU, MT, NL, AT, PL, PT, RO, SI, SK, FI, SE, IS, NO, UK, ME, MD, MK, GE, AL, RS, TR, UA, XK`

### 10.2 `nrg_ti_gasm` (#38) and 10.3 `nrg_te_gasm` (#41)

- Dimension order: `freq, siec, partner, unit, geo, time`. Size `1,2,166,2,41,227`, so **6,179,848
  cells**: above the documented 5M sync limit.
- **ti**: values **2,652,971**, status-only 5,862 (`m`). Flags `p` 2,559, `b` 520, `bp` 5, `e` 8.
  Max |v| 2,424,087.300, 3 decimals, no negatives.
- **te**: values **2,465,343**, status-only 5,944 (`m`). Flags `p` 2,342, `b` 382, `bp` 3. Max |v|
  1,405,728.200, 3 decimals.
- Both: periods 2008-01 → 2026-11, DSD 204.0, `UPDATE_DATA` 2026-12-16T11:00+0100. Identical
  partner and geo code sets (verified).
- `siec` (2): `G3000` Natural gas, `G3200` Liquefied natural gas. `unit`: `MIO_M3, TJ_GCV`. `geo`: the same 41 as 10.1.
- `partner` (166, codes ≤11 chars, labels ≤70): `BE, BG, CZ, DK, DE, EE, IE, EL, ES, FR, HR, IT, CY, LV, LT, LU, HU, MT, NL, AT, PL, PT, RO, SI, SK, FI, SE, IS, LI, NO, CH, UK, BA, ME, MD, MK, GE, AL, RS, TR, UA, XK, AD, BY, GI, RU, EX_SU_OTH, EUR_OTH, AO, CM, CG, CD, GQ, GA, ST, DJ, ER, ET, KE, MG, MU, MZ, UG, TZ, DZ, EG, LY, MA, SS, SD, TN, BW, NA, ZA, BJ, CV, CI, GH, GW, LR, MR, NG, SN, SL, TG, AFR_OTH, CA, US, AW, BS, BB, VG, CU, CW, DO, JM, TT, BZ, CR, GT, HN, MX, PA, AR, BO, BR, CL, CO, EC, GY, PE, UY, VE, AME_OTH, KZ, KG, TJ, TM, UZ, CN, HK, JP, MN, KP, KR, TW, BD, IN, IR, NP, PK, LK, BN, KH, ID, LA, MY, MM, PH, SG, TH, TL, VN, AM, AZ, BH, IQ, IL, JO, KW, LB, OM, QA, SA, SY, AE, YE, ASI_NME_OTH, ASI_OTH, AU, NZ, NC, PG, MH, TOTAL, NSP`
  (`TOTAL` and the `*_OTH` codes are aggregates; `NSP` = not specified.)

### 10.4 `nrg_cb_pem` (#40)

- Dimension order: `freq, siec, unit, geo, time`. Size `1,23,2,42,226`, so 436,632 cells.
- Values **213,137**. Status-only 290 (`|C`). Flags on values: `e` 8,750, `p` 747, `n` 647, `u` 60, `d` 12.
- Max |v| 271,874.687, 3 decimals, 2 negatives. `unit=PC` rows are percentages.
- Periods 2008-01 → 2026-10. DSD 192.0. `UPDATE_DATA` 2026-12-11T11:00+0100, `UPDATE_STRUCTURE` 2026-12-04T23:00+0100.
- `siec` (23): `TOTAL, CF, CF_R, CF_NR_OTH, C0000, G3000, O4000XBIO, RA000, RA100, RA110, RA120, RA130, RA200, RA300, RA310, RA320, RA400, RA410, RA420, RA500_5160, N9000, X9900, FE` (these form a hierarchy, so do not sum them blindly).
- `unit` (2): `GWH` Gigawatt-hour, `PC` Percentage.
- `geo` (42): the 41 of 10.1 **minus `EA21`**, plus `CH, BA`.

### 10.5 `nrg_chdd_m` (#39)

- Dimension order: `freq, unit, indic_nrg, geo, time`. Size `1,1,2,31,552`. **Dense**: 34,224 cells
  = 34,224 values, no flags.
- Max 1,200.40, **2 decimals**, no negatives.
- Periods **1980-01 → 2025-12** (rolling 46 years). DSD 27.0. `UPDATE_DATA` 2026-05-08T11:00+0200,
  `UPDATE_STRUCTURE` 2026-04-20T23:00+0200.
- `unit` (1): `NR` Number. `indic_nrg` (2): `HDD` Heating degree days, `CDD` Cooling degree days.
- `geo` (31): `EU27_2020, BE, BG, CZ, DK, DE, EE, IE, EL, ES, FR, HR, IT, CY, LV, LT, LU, HU, MT, NL, AT, PL, PT, RO, SI, SK, FI, SE, NO, CH, UK`

### 10.6 Volume summary [V]

| Dataset | Values | Status-only | Cells | History | Full payload (best format) |
|---|---:|---:|---:|---|---|
| nrg_cb_gasm | 130,492 | 624 | 297,824 | 2008-01→ | 0.74 MB gz |
| nrg_ti_gasm | 2,652,971 | 5,862 | 6,179,848 | 2008-01→ | ≈7.2 MB gz / 42 MB JSON |
| nrg_te_gasm | 2,465,343 | 5,944 | 6,179,848 | 2008-01→ | 7.2 MB gz |
| nrg_cb_pem | 213,137 | 290 | 436,632 | 2008-01→ | 1.2 MB gz |
| nrg_chdd_m | 34,224 | 0 | 34,224 | 1980-01→ (rolling) | 0.18 MB gz |
| **Total** | **5,496,167** | 12,720 | | | ≈16 MB gz |

---

## 11. Legacy (`etl-tools\API_Loader`, rows 37–41)

### 11.1 Fetch [V]

- Dispatch: `Program.GetData` → `api.Name.StartsWith("Eurostat")` → `DataHelper.GetData_JSON_15_V2`.
- It makes one `new HttpClient()` per call, at the **default 100 s timeout, which covers the whole
  body**, then `GetStringAsync(url)` and `JsonDocument.Parse`. Dimensions come from `id`. The column
  count per dimension is taken by **splitting `category.index`'s raw JSON text on commas**. `size`
  is read but not used.
- It iterates `value` only: **status is ignored, and status-only cells are never seen**. Each cell
  becomes a row of **labels** (`category.label`, `lang=EN`), **not codes**, plus `value`, which
  passes through `GetDouble().ToString()`. The DataTable columns are named after the dimension ids
  (`freq, nrg_bal, siec, unit, geo, time, value`).
- Decoder quirk: the first dimension's position is forced to 0 (`% 1`). That is correct only
  because `freq` has one code everywhere. A second code in the first dimension would mislabel
  rows silently. A `null` value would throw (none has been seen).
- Next: bulk copy into `staging.API_Eurostat_<code>`. Every column is NVARCHAR(150), auto-added by
  `vendor.API_raw_column_check`. Then `CompleteReport` (**IsComplete=1 is set BEFORE the raw
  proc runs**), then `ProcessRaw` with a 300 s `CommandTimeout`.

### 11.2 Schedule (`vendor.API_Info`) [V]

The same for all five rows:
`APIUrl = https://ec.europa.eu/eurostat/api/dissemination/statistics/1.0/data/<code>?lang=EN`
(no placeholder), `APIUrl_Params = DAY`, `Frequency = DAILY`, `DataType = JSON`,
`PeriodsBackStart = 0`, `PeriodsBackEnd = 0` (so `API_Param` = today, `yyyy-MM-dd`),
`SecondRangeDate`, `DateFormat`, `APIUrl_Params_DateFormat`, `Additional_Params` and
`Custom_Table_Name` all NULL, `Min_Hour = 6`, `Min_Minute = NULL` (0), `Max_Hour = NULL` (24),
`RunHours = NULL` (any), `AllowMultipleReRuns = NULL` (once per day), `IsActive = 1`.
The task `\ETL Tools\API Loader` ticks every 10 min (04:15–00:15). That comes from the 2026-12-16
API_Loader assessment. The log's run times confirm it: 2,435 of the 2,861 Eurostat runs started in
hour 06. So each dataset runs at **06:05 Central**. `usp_API_Info_Log_Check` re-runs an incomplete day only after **2 hours**.
Descriptions: 37 "Supply, transformation and consumption of gas - monthly data", 38 "Imports of
natural gas by partner country - monthly data", 39 "Cooling and heating degree days by country -
monthly data", 40 "Net electricity generation by type of fuel - monthly data", 41 "Exports of
natural gas by partner country - monthly data".

### 11.3 Raw procs (`staging.usp_API_Eurostat_<code>_Process`) [V]

Each proc loops over `vendor.API_Info_Log` rows for its `@API_Id` with `IsComplete=1 AND
IsProcessed=0`, in Id order. It `MERGE`s staging into `ESTAT.<code>` with `TimeYear = LEFT(time,4)`
and `TimeMonth = RIGHT(time,2)`, inserting when not matched and updating
`Value/API_Log_Id/RecordDate` when matched and `S.value <> D.Value`. It then sets
`IsProcessed=1`, and finally deletes staging rows (processed and over 1 week old, or any row over
1 month old). **There is no `WHEN NOT MATCHED BY SOURCE`, so nothing is ever deleted from the
final table.**

| Proc | MERGE ON (labels) | Defect |
|---|---|---|
| `…nrg_cb_gasm_Process` (37) | TimeYear, TimeMonth, geo, nrg_bal, unit | Omits `siec` and `freq` (one code each today, so harmless for now). ⚠ **The cleanup deletes from `staging.API_Eurostat_ESTAT`, the wrong table**, so `staging.API_Eurostat_nrg_cb_gasm` is never cleaned. |
| `…nrg_ti_gasm_Process` (38) | TimeYear, TimeMonth, geo, partner, unit, siec | `SELECT DISTINCT` source; omits `freq` |
| `…nrg_chdd_m_Process` (39) | ⚠ **`S.time_year = D.TimeMonth`** (year compared with month: never true) | **Every row is NOT MATCHED, so the whole dataset is appended daily** |
| `…nrg_cb_pem_Process` (40) | TimeYear, TimeMonth, geo, siec, unit, freq | complete |
| `…nrg_te_gasm_Process` (41) | TimeYear, TimeMonth, geo, partner, unit, siec | omits `freq` |

### 11.4 Final tables (Mako, schema `ESTAT`) [V]

Every table has the clustered PK `(TimeYear, TimeMonth, Id)`, with `Id` INT IDENTITY. **There is no
unique business key and no other index.** Common columns: `Id int`,
`RecordDate datetime NOT NULL` (the last insert or change, server-local), `API_Log_Id int NOT NULL`,
`TimeFrequency nvarchar(150)` (label `Monthly`), `TimeYear int NOT NULL`, `TimeMonth int NOT NULL`,
`Value float`. Every dimension column is an `nvarchar(150)` **label**, and the misspelling
`GeopiliticalEntity` is in the schema.

| Table | Dimension columns (labels) | Rows | Reserved | Periods | Vintages kept |
|---|---|---:|---:|---|---|
| `ESTAT.nrg_cb_gasm` | EnergyBalance, SIEC, UnitOfMeasure, GeopiliticalEntity (`Value` NOT NULL; others nullable) | 130,842 | 29 MB | 2008-01 → 2026-11 | latest only (+350 rows Eurostat no longer publishes) |
| `ESTAT.nrg_ti_gasm` | SIEC, Partner, UnitOfMeasure, GeopiliticalEntity | 2,675,939 | 524 MB | 2008-01 → 2026-11 | latest only (+22,968 stale, incl. 21,712 "South Korea") |
| `ESTAT.nrg_te_gasm` | SIEC, Partner, UnitOfMeasure, GeopiliticalEntity | 2,488,331 | 487 MB | 2008-01 → 2026-11 | latest only (+22,988 stale; 167 partner labels vs 166 codes) |
| `ESTAT.nrg_cb_pem` | SIEC, UnitOfMeasure, GeopiliticalEntity | 221,459 | 32 MB | 2008-01 → 2026-10 | latest only (+8,322 stale, incl. 8,302 `CF_NR`) |
| `ESTAT.nrg_chdd_m` | UnitOfMeasure, EnergyIndicator, GeopiliticalEntity | **17,146,224** | **2,233 MB** | 1979-01 → 2025-12 | **every daily vintage** (the 11.3 bug): ~32–34k rows per run since 2025-06-27; 2025-01 alone has 14,880 rows for 62 keys |

Staging (`staging.API_Eurostat_*`; NVARCHAR(150) dims, `time`, `value`, `RecordDate` default
`getdate()`, PK `(API_Log_Id, Id)`): `nrg_cb_gasm` **43,806,323 rows / 10.6 GB**. That is exactly the
sum of `RecordsCount` over all 352 complete runs since 2025-12-30, i.e. never cleaned. `nrg_ti_gasm`
18.5M / 3.8 GB, `nrg_te_gasm` 17.2M / 3.5 GB (≈7 days each), `nrg_cb_pem` 1.7M / 269 MB,
`nrg_chdd_m` 274k / 41 MB, plus an orphan `staging.API_Eurostat_ESTAT` of 111,579 rows / 27 MB from
the first run on 2025-06-27.

### 11.5 Views (the only SQL readers) [V]

One view per table, created 2025-06-27 or 2025-07-14. Each is a plain `SELECT` from its table.
**None joins `vendor.API_Info_Log`**, and none exposes `RecordDate` or `API_Log_Id`.

| View | Columns |
|---|---|
| `ESTAT.v_nrg_cb_gasm` | Id, EnergyBalance, SIEC, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value (**no TimeFrequency**) |
| `ESTAT.v_nrg_ti_gasm` | Id, TimeFrequency, SIEC, Partner, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value |
| `ESTAT.v_nrg_te_gasm` | Id, TimeFrequency, SIEC, Partner, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value |
| `ESTAT.v_nrg_cb_pem` | Id, TimeFrequency, SIEC, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value |
| `ESTAT.v_nrg_chdd_m` | Id, TimeFrequency, UnitOfMeasure, EnergyIndicator, GeopiliticalEntity, TimeYear, TimeMonth, Value (exposes **all duplicate vintages**) |

### 11.6 Who reads them

- `sys.sql_modules` in **all 49 online databases**: only the 5 views and 5 raw procs mention
  `ESTAT`, `Eurostat` or the dataset codes. No SQL Agent job does either. No cached plan touches
  `v_nrg_*`. **[V]**
- `sys.dm_db_index_usage_stats` since the 2026-11-12 restart (34 days): 87–237 user scans per table,
  against 34 `user_updates`. The daily MERGE accounts for about 34 scans, and this investigation for
  roughly 5–10. That leaves **about 1.5–6 reads per day per table from something outside SQL**
  (Power BI, Excel, or an app). The readers are **unidentified**. **[V]** for the counts; the
  attribution is an inference.

### 11.7 Legacy defects, with evidence [V]

| # | Defect | Evidence |
|---|---|---|
| D1 | `nrg_chdd_m` MERGE compares year to month, so the full dataset is appended every day. Consumers of `v_nrg_chdd_m` see each key up to ~519 times | 17,146,224 rows; ≈992k inserted per 31-day month; 2025-01 = 14,880 rows / 62 keys / 240 log ids |
| D2 | `nrg_cb_gasm` cleanup targets `staging.API_Eurostat_ESTAT` | staging 43.8M rows = Σ RecordsCount of all 352 runs since 2025-12-30 |
| D3 | Rows keyed on **labels**, so a rename duplicates history and a code change strands rows | "South Korea" 21,712 rows (last write 2026-11-16) + "Republic of Korea" 21,824 (first write 2026-11-17); `CF_NR` 8,302 rows stale since 2026-06-02 |
| D4 | No deletes: withdrawn cells live forever | AT `FC_IND` 2026-10 still `0` (RecordDate 2026-11-20), absent from Eurostat since 2026-12-01; the final tables exceed the vendor's `OBS_COUNT` by 350 / 22,968 / 22,988 / 8,322; `nrg_chdd_m` keeps 1979 |
| D5 | Flags and status-only cells dropped | the design of `GetData_JSON_15_V2` |
| D6 | 413 ASYNCHRONOUS_RESPONSE treated as failure; next try ≥2 h later | 103 (38) and 102 (41) logged 413s; ≈90% on change days |
| D7 | 100 s `HttpClient.Timeout` covers the 42 MB body | 20 (38) and 16 (41) timeouts, including 2026-12-01, 12-06 and 12-15 |
| D8 | Raw-proc MERGE of 2.5M rows into an unindexed table, under a 300 s timeout; IsComplete set before it runs, so data lands a day late | 134 (38) and 127 (41) `Processing raw data` timeouts, nearly daily Aug–Dec 2025; 2 + 2 `connection is closed` |
| D9 | Full download every day whatever changed | 34 of 49 day-over-day `nrg_cb_gasm` vintages identical; ≈5.5M staging rows/day (≈164M per 30 days) |
| D10 | HTML-on-2xx and DNS failures fail the day until the 2 h retry | 4 dates × 5 datasets `'<' is an invalid start of a value`; 2026-11-16 `No such host is known` × 5 |

Run outcomes since 2025-06-27 (`vendor.API_Info_Log`): 37: 525 runs / 519 complete days; 38: 648 /
516 (3 days never completed: 2025-06-30, 07-18, 07-22); 39: 525 / 519; 40: 525 / 519; 41: 638 / 513
(3 never completed: 2025-07-16, 07-18, 07-22). **[V]**

---

## 12. Coverage checklist

| Dataset | Dimensions documented | Code lists | Value / flags | Key verified | Volume | Cadence and revisions |
|---|---|---|---|---|---|---|
| nrg_cb_gasm | 6/6 | full | yes | yes (JSON) | yes | exact vintages |
| nrg_ti_gasm | 6/6 | full | yes | yes (JSON) | yes | counts + last-change dates |
| nrg_te_gasm | 6/6 | full | yes | yes (CSV, 0 dupes / 2.47M) | yes | counts + last-change dates |
| nrg_cb_pem | 5/5 | full | yes | yes (CSV and JSON, identical) | yes | counts + last-change dates |
| nrg_chdd_m | 5/5 | full | yes (none) | yes (JSON, dense) | yes | every vintage |

## 13. Open questions (for the user)

1. **Who reads `ESTAT.v_nrg_*`?** Something outside SQL scans them every day (§11.6). Do those
   consumers need the legacy label-based shape (`GeopiliticalEntity = 'Germany'`, `TimeYear/TimeMonth`)?
   Do they already de-duplicate `v_nrg_chdd_m` (D1)?
2. Keep **revision history** (one row per release per key), or the latest value only, as the legacy
   does? The legacy's accidental chdd history is the only revision record that exists today.
3. Store **status-only cells** (confidential `C`, missing `m`) as rows with a NULL value, or omit them?
4. **Withdrawn observations**: hard-delete them, or mark them withdrawn? Either way, it is a
   behaviour change for consumers who currently see stale values.
5. **Language**: codes plus EN labels only, or FR/DE too?
6. Load the aggregates (`EU27_2020`, `EA21`, partner `TOTAL`/`*_OTH`, SIEC parents) as-is? The
   legacy does.
7. The legacy `staging` tables (≈23 GB with `ESTAT`) and the chdd duplicates are not this loader's
   to clean, but cutover is the natural moment. Who owns that with IT?

## 14. Implications for design (facts the design must honour; no design here)

- **Gate each dataset on the dataflow annotations** (`UPDATE_DATA` + `UPDATE_STRUCTURE`, with
  `OBS_COUNT` as a check). This is ICE's LastModified pattern with a better token: 5 × 6 KB per run,
  and a download only when the token moved. Releases come only at 11:00 and 23:00 Luxembourg time,
  so polling more often than that buys nothing. Do not rely on 304, `Last-Modified`, `updatedAfter`
  or the date-only TOC.
- **The unit of work is a whole dataset release, not a period window.** Revisions reach 17+ months,
  sometimes 9 years, and once a year 45 years. Cells and codes disappear. The largest dataset is
  7.2 MB gzipped. Settled/hot period zones do not match how this vendor publishes. A full read per
  changed release does, and it is cheap.
- **The asynchronous path is a normal path.** JSON: treat 413 `ASYNCHRONOUS_RESPONSE` as retry the
  same URL after about 30–60 s. SDMX: an XML envelope in a 200 response means poll
  `/1.0/async/status/{id}`, then fetch `/1.0/async/data/{id}`. Neither may count as a failed or an
  empty read. Expect it on roughly half of release days.
- **Validate every read** against what the dataflow said: rows with a value = `OBS_COUNT`,
  `updated`/`LAST UPDATE` = the token being loaded, the right Content-Type, and a parse that
  succeeds. This catches HTML-on-2xx, async envelopes, a stale cache node, and the JSON API's
  "200 + empty" for a bad filter.
- **Key on codes plus `TIME_PERIOD`.** Labels are mutable and translatable, and belong outside the
  fact key. Keep the flags. A flag can change on its own, and a cell can have a flag and no value.
- **Values** need 7 integer digits and 3 decimals (chdd needs 2); negatives occur. The vendor text
  (`6738.143`, `0.000`) is exact decimal. The legacy's `float` is not.
- Per-attempt timeouts must allow 30+ s bodies. Requests should be serial (vendor fair-use rule).
- Prefer **SDMX-CSV `compressed=true`** for transport: about 6× smaller than JSON, long format,
  `OBS_FLAG`/`CONF_STATUS` already split, status-only rows explicit. JSON-stat is equivalent in
  content (verified identical) if the async handling is simpler there.
- **Consumers**: the existing views are label-based and exclude `RecordDate`/`API_Log_Id`. None
  depends on `vendor.API_Info_Log`, so a compatibility layer needs only code→label lookups. D1, D3
  and D4 mean a faithful copy of legacy *behaviour* is undesirable.
