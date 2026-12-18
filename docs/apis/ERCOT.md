# ERCOT loader — source reference (stage 1, API documentation)

Scope: the eleven `Mako.vendor.API_Info` rows the new **ERCOT** module replaces — **Group A**
(public API: #22, #27, #28, #29, #30), **Group B** (MIS documents: #12, #13, #14, #42, #44) and
**#32** (fuel-mix dashboard). Target: new database `ERCOT`, schema `arm` (IT has not created it).
Design: `docs/design/ERCOT.md` (not written yet).

Everything below was established on **2026-12-16** and is marked:

- **V** = verified: observed in a live response, a downloaded file, or a read-only query against
  `ARMH-OPSDB01` (`scratchpad\Read-SqlRaw.ps1`). The probe that proves it is named.
- **R** = reconstructed: from the legacy code (`etl-tools\API_Loader`, `FileDownloader`,
  `ExcelParser`), ERCOT documentation, or inference. Treat as unverified.

Keyed calls went through `scratchpad\Invoke-LegacyApi.ps1` (ids 22 and 27–30; all five
authenticate). Raw probe output is in `scratchpad\probes\ERCOT\` (gitignored): `api\` (JSON and
archive zips), `mis\` (doc lists and one downloaded document per report), `dashboard\`, `legacy\`
(proc definitions and Mako extracts).

---

## 0. Summary

| Legacy id | ERCOT product (EMIL / reportTypeId) | Today's source | Rows per day | Vendor history | Recommended source (§4) |
|---|---|---|---|---|---|
| #22 | NP6-346-CD Actual System Load by Forecast Zone / 14836 | API data | 24 (23/25 on DST days) | data endpoint from op-day 2023-12-11; archive from 2017-06-29 | API data endpoint, with a completeness check and archive repair |
| #27 | NP3-566-CD Seven-Day Load Forecast by Model and Study Area / 15953 | API data | 18,432 (24 postings × 768) | data endpoint from 2023-12-11 | API data endpoint |
| #28 | NP3-565-CD Seven-Day Load Forecast by Model and Weather Zone / 14837 | API data | 36,864 (24 × 1,536) | data endpoint from posting 2023-12-11 14:30 | API data endpoint |
| #29 | NP4-742-CD Wind Power Production, hourly, by region / 14787 | API data | 5,184 (24 × 216) | data endpoint from posting 2023-12-11 14:55 | API data endpoint |
| #30 | NP4-745-CD Solar Power Production, hourly, by region / 21809 | API data | 5,184 (24 × 216) | data endpoint from posting 2023-12-11 14:55 | API data endpoint |
| #12 | NP6-785-ER Historical RTM Load Zone and Hub Prices / 13061 | MIS doc → share → ExcelParser | 2,208 (23 points × 96 intervals) | MIS: every year 2010 → current | **MIS only** |
| #13 | NP4-180-ER Historical DAM Load Zone and Hub Prices / 13060 | MIS doc → share → ExcelParser | 360 (15 points × 24) | MIS: every year 2010 → current | **MIS only** |
| #14 | NP4-190-CD DAM Settlement Point Prices / 12331 | MIS doc → share → ExcelParser | ~27,400 | data endpoint from delivery 2023-12-13; archive from 2014-05-01; MIS 31 days | API data endpoint |
| #42 | NP4-183-CD DAM Hourly LMPs / 12328 | MIS doc → share → ExcelParser | ~474,700 | data endpoint from 2023-12-13; archive from 2014-05-01; MIS 31 days | API data endpoint (archive is the cheaper alternative) |
| #44 | NP6-788-CD LMPs by Resource Nodes, Load Zones and Trading Hubs (SCED) / 12300 | MIS doc → share → ExcelParser | ~340,000 (~1,143 points × ~295 SCED runs) | data endpoint from 2023-12-11 14:35; archive from 2014-05-01; MIS 5 days | API data endpoint |
| #32 | Fuel mix dashboard (no EMIL) | www.ercot.com dashboard JSON | 288 five-minute rows | about 2 days | dashboard (no API product covers it) |

The ten most important findings (each is detailed below):

1. **The annual hub/zone files exist only on MIS.** The API catalogue lists NP6-785-ER and
   NP4-180-ER without a data endpoint, and its archive holds only the last 11 weekly versions of the
   current year. The 2025 final files are MIS-only. They are still served (HTTP 200, verified).
2. **The annual files carry price corrections; the daily reports and the API data endpoints do
   not.** Verified for one DAM and one RTM correction (§3.6). Switching #12/#13 to NP6-905-CD or
   NP4-190-CD data would silently change prices that consumers see today.
3. **MIS `PublishDate` carries today's UTC offset, not the offset at publication.** A June 2013
   document reads `2013-06-14T14:07:18-06:00` today. Parsed as an instant, every document's
   publish time moves one hour at each DST change. The legacy re-downloaded every annual file on
   2026-03-08 and again on 2026-11-01 because of it.
4. **MIS answers HTTP 200 for every failure.** An expired or unknown DocID returns a 105-byte XML
   body `Error Downloading Content - NO Results`. An unknown reportTypeId returns an empty list. A
   missing reportTypeId returns a `ResponseFaultList`. Saving such a body as a `.zip` is how 23 SCED
   intervals were lost.
5. **On the fall-back day two forecast postings share one `postedDatetime`.** It has no offset and
   no flag (NP3-565/566 01:30, NP4-742 2025 01:55:11). The data endpoint cannot tell them apart.
   Only the archive can: the second posting's `friendlyName` ends in `_xhr_csv`. The legacy kept
   one posting and dropped the other.
6. **Every key needs its DST discriminator** (`DSTFlag` / `repeatHourFlag` / `Repeated Hour Flag`).
   Without it the fall-back hour collides. The legacy DAM SPP table has lost the fall-back delivery
   day in each of 2024, 2025 and 2026, while marking the file processed.
7. **The API data endpoint can lag a published day by more than 10 days.** Operating day
   2026-10-30 of NP6-346-CD was absent from at least 10 consecutive legacy reads, though its
   archive document was posted on time. It is present now.
8. **Omitting the date filter behaves differently per endpoint.** NP4-183-CD and NP6-788-CD inject
   a default of *today*, visible only in `_meta.query.parameters`. NP6-346-CD, NP4-190-CD and the
   forecast endpoints return all history. A date-only bound on a DATETIME filter means midnight, so
   `postedDatetimeFrom=D&postedDatetimeTo=D` returns 0 rows with HTTP 200.
9. **Rate limit:** about 30 requests per rolling minute. HTTP 429 carries a JSON body
   `Rate limit is exceeded. Try again in N seconds.` and a `Retry-After` header.
10. **`data` rows are positional arrays.** Map them by `fields[].name`, never by position (the
    legacy maps by position).

---

## 1. ERCOT Public API (`api.ercot.com`) — Group A and the API side of Group B

### 1.1 Access

| Item | Detail | V/R |
|---|---|---|
| Base | `https://api.ercot.com/api/public-reports` | V |
| Auth, step 1 | POST to ERCOT's Azure AD B2C token URL, with no body. The URL is stored in `vendor.API_Info.TokenURL`, and its query string carries the username, password and client id, all secret. Read `id_token` from the JSON response. | V (helper does this) |
| Auth, step 2 | Send `Authorization: Bearer <id_token>`, plus a subscription-key header. The header name and value are stored together as `Name,Value` in `vendor.API_Info.SubscriptionKey`; ERCOT documents the name as `Ocp-Apim-Subscription-Key`. | V (shape); R (name) |
| Token lifetime | Not observed: the helper fetches a fresh token per call. ERCOT documents 1 hour. | R |
| Without credentials | `401`, empty body. This applies to data, catalogue and archive alike. | V (`curl`-style unauthenticated GET) |
| Credentials | Ids 22, 27, 28, 29 and 30 all authenticate. The module will need its own `core.Param` rows (`SEE_DB`). | V |
| CDN | Imperva (`X-CDN: Imperva`, `incap_ses_*` cookies). The API does not need the cookies. | V |
| Rate limit | About 30 requests per rolling 60 s. A serial burst returned 28 × 200, then a 429 at request 29 (t = 33 s). After that, 429s were interleaved with 200s, each with `Retry-After: 1`–`2`. The 429 body is `{ "statusCode": 429, "message": "Rate limit is exceeded. Try again in 7 seconds." }`. Token requests go to another host and do not count. | V (`rl_*` burst, `dam_lmp_20261215_p1_100k.json` first attempt) |

### 1.2 Resources

| Resource | Purpose | V/R |
|---|---|---|
| `GET /api/public-reports` | The catalogue: 121 products in `_embedded.products[]` (§1.6). | V `api\root.json` |
| `GET /api/public-reports/{emil}/{report}` | Data endpoint (paged JSON). | V |
| `GET /api/public-reports/archive/{emil}` | Lists posted documents: `archives[]` of `{docId, friendlyName, postDatetime, _links.endpoint.href}`, plus `product{emilId,name,reportTypeId}`. Filters are `postDatetimeFrom`/`postDatetimeTo`, with `page`/`size`. The default sort is `postDatetime: DESC`. | V |
| `GET /api/public-reports/archive/{emil}?download={docId}` | Returns one posted document: `application/zip` with `Content-Disposition: attachment; filename={docId}.{ConstructedName}`. It holds the same CSV MIS serves. | V (`dl_archive_np6-346_1292996185`, `dl_archive_lfsa_*`) |
| `GET /api/public-reports/bundle/{emil}` | Monthly bundles: `bundles[]` of `{docId (negative), friendlyName "<PREFIX>_yyyy-MM", postDatetime "…-MM-lastT23:59:59"}`. NP4-183-CD and NP6-788-CD each have 106; the annual reports have none. Bundle content and size were not downloaded. | V (listing only) |

### 1.3 Data-endpoint request and paging

| Behaviour | Evidence | V/R |
|---|---|---|
| Each `fields[]` entry with `hasRange:true` is filtered by `{name}From` / `{name}To`. Others are filtered by `{name}=value`, for example `settlementPoint=HB_HOUSTON`, `model=E` or `busName=…`. | probes `rtm_spp_20251102_hou`, `lfsa_spring_postday`, `damlmp_fb2025_bus` | V |
| **Both bounds are inclusive.** `postedDatetimeFrom=To=2026-12-15T10:30:00` returns that posting's 768 rows. `operatingDayFrom=To=2026-12-14` returns 24 rows. | `b_exact`, `asl_20261214` | V |
| **A date-only value on a DATETIME filter means 00:00:00.** `postedDatetimeFrom=2026-12-15&postedDatetimeTo=2026-12-15` returns **0 rows with HTTP 200**. `…From=2026-12-15&…To=2026-12-16` returns the 18,432 rows of 12-15, the same as `T00:00:00`–`T23:59:59`. | `b_dateonly_sameday`, `b_dateonly_nextday`, `b_fullday` | V |
| `page` is 1-based. `size` defaults to 1,000 and is **silently clamped to 2,000,000** (`size=2000001` → `pageSize: 2000000`). This is `report.downloadLimit`. | `sm_size_over` | V |
| `sort={field}&dir=asc|desc` works. The default sort is reported in `_meta.query.sortedBy`. | `dam_spp_oldest` | V |
| **A page beyond the last returns 400**, `The requested page does not exist…`, rather than an empty 200. | `sm_page_beyond` | V |
| Paging is offset-based. Stability across pages was not tested, because no endpoint needed more than one page at `size` ≤ 2,000,000. | — | open |
| One page handles a lot: 340,614 rows (16.7 MB) in 5.3 s, and 100,000 DAM LMP rows (4.7 MB) in 4.7 s. | `sced_lmp_20261215_full`, `dam_lmp_20261215_p1_100k` | V |

### 1.4 Response envelope (every data endpoint)

```
{"_meta":{"totalRecords":24,"pageSize":1000,"totalPages":1,"currentPage":1,
          "query":{"parameterCount":2,"parameters":{"operatingDayFrom":"2026-12-14",...},
                   "sortedBy":"operatingDay: DESC,hourEnding: ASC"}},
 "report":{"reportName":"act_sys_load_by_fzn","reportDisplayName":"…","reportId":"14836",
           "reportEMIL":"NP6-346-CD","downloadLimit":2000000},
 "fields":[{"name":"operatingDay","label":"Operating Day","cardinality":1,"dataType":"DATE",
            "searchable":true,"sortable":true,"hasRange":true}, …],
 "data":[["2026-12-14","01:00",16446.66,13004.32,10046.01,10682.0,50178.99,false], …],
 "_links":{"self":{…},"parent":{…}}}
```

- **`data` rows are arrays in `fields[]` order (`cardinality`)**, not objects. A loader must build
  its column map from `fields[].name` on every response. The legacy maps by position (§6.3).
- `report.reportId` is a string. When the result is empty, `totalPages` and `currentPage` are 0.
- `_meta.query.parameters` echoes what the server applied, **including defaults it injected**
  (§1.5). Assert it equals what was asked.
- `dataType` values seen: `DATE` (`yyyy-MM-dd`), `DATETIME` (`yyyy-MM-ddTHH:mm:ss`, **no offset,
  no fraction**), `STRING`, `INTEGER`, `DOUBLE` (JSON number or `null`), `BOOLEAN` (`true`/`false`).

### 1.5 Status matrix (data endpoints)

| Request | Answer | Meaning | V/R |
|---|---|---|---|
| Valid window, data exists | 200, rows | — | V |
| Future window (`operatingDay` 2027-01-01..02) | **200, `totalRecords:0`** | legitimate empty read | V `sm_future` |
| Reversed window (`From` > `To`) | **200, `totalRecords:0`** | indistinguishable from empty — validate before sending | V `sm_reversed` |
| Same-day date-only DATETIME window | **200, 0 rows** | malformed request that looks empty | V `b_dateonly_sameday` |
| No date filter, NP6-346-CD / NP4-190-CD / NP3-565/566-CD / NP4-742/745-CD | 200, **all history** (26,400 / 26,710,239 / 39.5M / 20.3M / 5.7M rows) | not an error | V |
| No date filter, NP4-183-CD | 200, **only `deliveryDate` = today** (`_meta.query.parameters` gains `deliveryDateFrom/To`) | silent default | V `dam_lmp_oldest` |
| No date filter, NP6-788-CD | 200, **only today 00:00:00–23:59:59** | silent default | V `sced_lmp_oldest` |
| Garbage date (`operatingDayFrom=garbage`) | 400 `{"timestamp","code":400,"status":"BAD_REQUEST","message":"…must be in the format of yyyy-MM-dd."}` | malformed | V |
| Unknown parameter name (`operatingDateFrom`) | 400, with `"data":["operatingDateFrom","operatingDateTo"]` listing the offenders | malformed (good: not silent) | V `sm_typo_param` |
| Page beyond last | 400 | malformed | V |
| Unknown report path | 404 `{ "statusCode": 404, "message": "Resource not found" }` | — | V |
| Missing or invalid token / key | 401, empty body | auth | V (missing); R (invalid) |
| Over rate | 429 JSON + `Retry-After` | throttle | V |
| Transport timeout | The legacy logged `HttpClient.Timeout of 100 seconds` on the same days for all five Group A ids (2026-01-26, 03-06, 06-20, 09-07, …) | vendor fault, transient | V (`API_Info_Error_Log`) |

The 400 body's `timestamp` uses a 12-hour clock without AM/PM: `"2026-12-16 01:42:28"` came back
at 13:42 CST. Do not parse it.

### 1.6 Catalogue (`/api/public-reports`) fields

The fields are `emilId, name, description, status, reportTypeId, audience, generationFrequency,
securityClassification, lastUpdated, firstRun, eceii, channel, userGuide, postingType, market,
extractSubscriber, xsdName, misPostingLocation, certificateRole, fileType, ddlName,
misDisplayDuration, archiveDuration, notificationType, contentType, downloadLimit,
lastPostDatetime, bundle, protocolRules{}, artifacts[{reportTypeId, displayName,
_links.endpoint.href}], _links{self,parent,archive,bundle}`. All verified.
- `lastPostDatetime` is Central wall-clock time without an offset. NP6-788-CD read `13:25:19` at
  13:31 CST.
- `misDisplayDuration` is the MIS listing window in days: 31 for DAM, 5 for SCED, 0 for the annual
  reports. It matches the MIS `ExpiredDate`s observed (§2.1).
- `archiveDuration` is 2555 for every product, but **it is not the real archive horizon.** The
  NP4-190-CD archive reaches back to 2014-05-01 (12.6 years).
- Product `downloadLimit` (50–1000) is different from the data `report.downloadLimit` (2,000,000).
  Its meaning was not tested.
- **NP6-785-ER and NP4-180-ER have `artifacts: []`: no data endpoint.**

### 1.7 Time conventions (API)

| Field kind | Zone / meaning | V/R |
|---|---|---|
| `DATE` (`operatingDay`, `deliveryDate`) | Central prevailing date | V |
| `hourEnding` | **The type and format differ by product.** NP6-346, NP4-190 and NP4-183 use a STRING `"01:00"`…`"24:00"`. NP3-565/566 use a STRING **without the leading zero**, `"1:00"`…`"24:00"`. NP4-742/745 use an INTEGER, 1…24. NP6-905 uses INTEGER `deliveryHour` 1–24 plus `deliveryInterval` 1–4. HE *n* covers the hour ending at *n*:00, so HE 24 ends at 00:00 of the next day. | V |
| `DATETIME` (`postedDatetime`, `SCEDTimestamp`) | **Central wall-clock time with no offset.** The value is ambiguous during the repeated fall-back hour (§2.3, §3.5). | V |
| `DSTFlag` / `repeatHourFlag` | `true` only on the **second** (CST) occurrence of the repeated hour on the fall-back day. | V |
| Spring forward (2026-03-08) | HE 03:00 is **absent**: the day has 23 rows per series. The 02:30 and 02:55 postings do not exist. | V (ASL, LF, WPP, DAM annual, RTM annual) |
| Fall back (2025-11-02, 2026-11-01) | HE 02:00 appears twice (`DSTFlag` false, then true) for ASL, DAM SPP, DAM LMP, LFWZ (NP3-565) and WPP/SPP. **NP3-566 (study area) has no 25th hour**: 24 rows, all `DSTFlag:false`. | V |
| Archive `postDatetime` | Central wall-clock time, milliseconds, no offset (`2026-12-16T05:50:00.000`) | V |

---

## 2. MIS documents (`www.ercot.com`) — Group B today

### 2.1 Document list: `GET https://www.ercot.com/misapp/servlets/IceDocListJsonWS?reportTypeId={id}`

No authentication. A browser-like `User-Agent` works. The response has no `Content-Type` header.

```
{"ListDocsByRptTypeRes":{"DocumentList":[{"Document":{ … }}, …]}}
```

| Field | Type (JSON) | Example | Notes | V/R |
|---|---|---|---|---|
| `ExpiredDate` | string, ISO with offset | `2027-01-16T23:59:59-06:00` | The day the document leaves the list: publish + 31 days (DAM), + 5 days (SCED), `4712-12-31` (annual). | V |
| `ILMStatus` | string | `EXT` | constant in samples | V |
| `SecurityStatus` | string | `P` | public | V |
| `ContentSize` | string (bytes) | `12986736` | size of the zip | V |
| `Extension` | string | `zip` | always `zip` | V |
| `ReportTypeID` | string | `13061` | | V |
| `Prefix` | string | `rpt` (annual) / `cdr` (daily, SCED) | | V |
| `FriendlyName` | string | `RTMLZHBSPP_2026`, `DAMSPNP4190_csv`, `DAMSPNP4190_xml`, `LMPSROSNODENP6788_20261216_133018_csv`, `LMPSROSNODENP6788_retry_20261008_154519_csv` | **Daily reports list a `_csv` and an `_xml` twin per posting** (12331/12328: 64 docs = 32 + 32). SCED names embed the SCED time. **`_retry_` names occur**: 25 since 2025-11, posted 15–25 min late. The annual name is `<PREFIX>_<year>` with no format suffix. | V |
| `ConstructedName` | string | `rpt.00013061.0000000000000000.20261213.081539758.RTMLZHBSPP_2026.zip` | `{Prefix}.{8-digit reportTypeId}.{16-digit DUNS}.{yyyyMMdd}.{HHmmssfff}.{FriendlyName}.zip`. The timestamp is **local Central wall-clock publish time**, about 2 s after `PublishDate`. | V |
| `DocID` | string (numeric, ~1.31e9 now) | `1309975345` | Increases over time. A re-published annual file gets a **new** DocID. | V |
| `PublishDate` | string, ISO with offset | `2026-12-13T08:15:37-06:00` | **The wall-clock part is correct; the offset is today's, not the one in force at publication** (§2.4). | V |
| `ReportName` | string | `Historical RTM Load Zone and Hub Prices` | | V |
| `DUNS` | string | `0000000000000000` | | V |
| `DocCount` | string | `0` | | V |

All values are JSON strings. Retention, as listed on 2026-12-16:

| reportTypeId | Docs listed | csv docs | Oldest → newest PublishDate |
|---|---|---|---|
| 13061 (RTM annual) | 17 | — | one per year, 2010 → 2026; only the **latest** version of each year |
| 13060 (DAM annual) | 17 | — | same |
| 12331 (DAM SPP) | 64 | 32 | 2026-11-15 → 2026-12-16 |
| 12328 (DAM LMP) | 64 | 32 | 2026-11-15 → 2026-12-16 |
| 12300 (SCED LMP) | 3,262 | 1,631 | 2026-12-11 00:00 → 2026-12-16 13:30 (≈ 289–298 csv/day) |

### 2.2 Download: `GET https://www.ercot.com/misdownload/servlets/mirDownload?doclookupId={DocID}`

A good document answers 200 with `Content-Disposition: attachment; filename={ConstructedName}`,
and the body is a zip (`PK`). There is no `Content-Type`.

### 2.3 MIS status matrix — **everything is HTTP 200**

| Request | Answer | V/R |
|---|---|---|
| Doc list, valid id | 200, `DocumentList[…]` | V |
| Doc list, **unknown** id (`99999999`) | **200, `{"ListDocsByRptTypeRes":{"DocumentList":[]}}`**: the same shape as "nothing published" | V |
| Doc list, missing / non-numeric id | **200, `{"ResponseFaultList":[{"ResponseFault":{"FaultID":1,"FaultDescription":"Did not recieve a numeric ReportTypeId…"}}]}`** | V |
| Download, **expired** DocID (1280863285, published 2026-09-30, expired 10-31) | **200, 105-byte XML `<root>Error Downloading Content - NO Results</root>`**, no `Content-Disposition` | V |
| Download, nonexistent DocID (`1`) | the same 200 XML | V |
| Download, non-numeric id | 200 XML `…Did not recieve a numeric DocLookUpId…` | V |
| ERCOT MIS maintenance | 503 on download, and HTML (not JSON) from the doc list (`Unexpected character… <`). Both clustered on Thursdays: 2025-09-04, 10-02; 2026-01-08, 02-05, 04-09, 05-07, 06-04, 07-09, 08-06, 11-05, 12-03, around 16:00–18:00 CPT. | V (`FileDownloader_Info_Error_Log` FD_Id 1, `API_Info_Error_Log` #13/#14/#44) |
| Download timeouts | 52 × 100 s timeouts on 2026-03-16 | V (same log) |

A download is good only if it has a `Content-Disposition` header **and** the body starts with `PK`.
Anything else is a failure, whatever the status.

### 2.4 The `PublishDate` offset defect (verified)

- The live list today (CST) shows `RTMLZHBSPP_2010` as `2013-06-14T14:07:18-06:00`. Its
  `ConstructedName` time is `140718`, which is 14:07:18 **CDT**: the instant is 19:07:18Z, so the
  string is off by one hour.
- The share holds every 2010–2024 annual zip **twice**, written by the legacy downloader on
  2026-03-08 and again on 2026-11-01. The names differ by exactly one hour:
  `RTMLZHBSPP_2010_20130614140718.zip` and `…150718.zip`, `RTMLZHBSPP_2024_20250101071828.zip`
  and `…081828.zip`. The same happened to the 2026 file in October:
  `…_20261025080806.zip` and `…_20261025090806.zip`.
- The cause: ERCOT stamps the **current** offset on a correct local wall-clock time.
  Newtonsoft and .NET convert that to the server's local time, which shifts it by an hour. The
  legacy MERGE then sees `PublishDate` change for every row (§6.4) and queues them all again.

**Rule:** treat `PublishDate` as Central wall-clock time and discard its offset, or take the
timestamp from `ConstructedName`. Never use it as a key or change detector after converting it
to an instant.

---

## 3. Group B reports

### 3.1 NP6-785-ER Historical RTM Load Zone and Hub Prices (#12, reportTypeId 13061)

- **Container:** zip → one `.xlsx` (`rpt.00013061.0000000000000000.RTMLZHBSPP_{year}.xlsx`) →
  **12 sheets, `Jan`…`Dec`**, with header row 1 and data from row 2. The 2025 file is 13,969,454
  bytes zipped and 22,516,514 bytes as xlsx, 805,920 rows. V (`mis\dl_rtm_annual_2025`)
- **Columns:**

| Column | XLSX cell | Example | Meaning | V/R |
|---|---|---|---|---|
| `Delivery Date` | text `MM/dd/yyyy` | `01/01/2025` | Central operating date | V |
| `Delivery Hour` | number 1–24 | `2` | hour ending | V |
| `Delivery Interval` | number 1–4 | `3` | 15-min interval within the hour | V |
| `Repeated Hour Flag` | text `N`/`Y` | `Y` | second occurrence of the fall-back hour | V |
| `Settlement Point Name` | text | `HB_HOUSTON` | 7 hubs + 8 load zones | V |
| `Settlement Point Type` | text | `HU`, `SH` (HB_BUSAVG), `AH` (HB_HUBAVG), `LZ`, `LZEW` | **Each `LZ_*` appears twice, as `LZ` and `LZEW`** (energy-weighted) | V |
| `Settlement Point Price` | number, 2 dp | `29.21` | $/MWh | V |

- **Rows:** 23 point/type combinations × 96 intervals = 2,208 per day. Spring-forward days have
  2,116 (hour 3 absent); fall-back days 2,300 (hour 2 × 2). V
- **Key:** `(Delivery Date, Delivery Hour, Delivery Interval, Repeated Hour Flag,
  Settlement Point Name, Settlement Point Type)` is unique over all 805,920 rows of 2025, both DST
  days included. Without the type there are 280,320 collisions (LZ vs LZEW). Without the flag
  there are a further 60 on 2025-11-02. V (`uniq.js`)
- **Publication:** the current year's file is **re-published weekly on Sunday around 08:00–08:50
  CPT, under a new DocID** (archive: 2026-10-04 → 12-13, 11 versions, every one a Sunday). The
  first version of a year appears in early January: the 2026 file's first name is
  `…20260104…`, and the 2025 one's `…20250105…`. The **final** version of year Y is posted on
  **1 January of Y+1** (2025 final: 2026-01-01 13:25:58, DocID 1177737535). No re-issue after
  1 January was seen for 2023, 2024 or 2025: their DocIDs and PublishDates are unchanged today.
  MIS lists only the latest version per year. V
- **Coverage lag:** the version published Sunday 2026-12-13 ends at 2026-12-12 (DAM file checked;
  RTM inferred).
- **Revisions:** the weekly versions **include ERCOT price corrections** (§3.6). Mako's 2025 values
  (Jan 1 – Nov 1, 673,348 rows) are **identical** to the 2025 final file. V
- **Still served:** DocID 1177737535 (2025 final) returned HTTP 200 and the full 13,969,454 bytes
  on 2026-12-16. V
- **API:** no data endpoint and no bundles. The archive holds only the last 11 weekly versions of
  2026, and **nothing posted 2025-12-01 → 2026-02-01**. V

### 3.2 NP4-180-ER Historical DAM Load Zone and Hub Prices (#13, reportTypeId 13060)

- **Container:** zip → xlsx → 12 monthly sheets. The 2025 file is 2,050,483 bytes zipped, 131,400
  rows. V
- **Columns:** `Delivery Date` (text `MM/dd/yyyy`), `Hour Ending` (text `"01:00"`…`"24:00"`),
  `Repeated Hour Flag` (`N`/`Y`), `Settlement Point` (15 names: 7 `HB_*` + 8 `LZ_*`, **with no type
  column and no LZEW**), `Settlement Point Price` (number). V
- **Rows:** 15 × 24 = 360 per day, 345 on spring-forward days and 375 on fall-back days. V
- **Key:** `(Delivery Date, Hour Ending, Repeated Hour Flag, Settlement Point)` is unique over
  255,960 rows: the union of the 2025 final and the 2026 file to 12-12, with 3 DST days. Without
  the flag there are 30 collisions (15 × 2 fall-back days). V
- **Publication:** the same weekly Sunday cadence as §3.1. The 2025 final was posted 2026-01-01
  08:44:09 as DocID 1177667469; it is still served (200, 2,050,483 bytes). V
- **Revisions:** includes corrections (§3.6). Mako's 2025 values (109,785 rows) are identical to
  the final file. V

### 3.3 NP4-190-CD DAM Settlement Point Prices (#14, reportTypeId 12331)

**MIS document:** zip → `cdr.00012331.….DAMSPNP4190.csv` (1,014,521 bytes) — header
`DeliveryDate,HourEnding,SettlementPoint,SettlementPointPrice,DSTFlag`, values like
`12/17/2026,01:00,7RNCHSLR_ALL, 32.2,N`. The price has a **leading space**. 27,432 rows on
2026-12-17. V

**API data endpoint:** `GET /np4-190-cd/dam_stlmnt_pnt_prices?deliveryDateFrom=&deliveryDateTo=`

| Field | Type | Null | Example | V/R |
|---|---|---|---|---|
| `deliveryDate` | DATE (range) | no | `2026-12-15` | V |
| `hourEnding` | STRING `"01:00"`–`"24:00"` | no | `01:00` | V |
| `settlementPoint` | STRING | no | `7RNCHSLR_ALL` | V |
| `settlementPointPrice` | DOUBLE (range) | no | `36.34` | V |
| `DSTFlag` | BOOLEAN | no | `false` | V |

- **Equivalence:** for 2026-12-17 the API returns 27,432 rows, and all 27,432 match the MIS CSV
  value for value. For 2026-06-01, all 26,520 API rows match Mako as loaded from MIS at the time.
  V (`cmp_damspp*.js`)
- **Key:** `(deliveryDate, hourEnding, settlementPoint, DSTFlag)` is unique over 290,772 rows on 11
  complete days: 2025-11-01..03, 2026-03-07..09, 2026-10-31..11-02, 06-01 and 12-17. Without
  `DSTFlag` there are 2,183 collisions (1,053 on 2025-11-02 and 1,130 on 2026-11-01). V
- **Volume:** 1,053–1,143 settlement points × 24, about 25–27.4k rows/day (28,250 on 2026-11-01).
  That is about 1.3 MB of JSON, or 186 KB as a MIS zip. V
- **Publication:** once a day for the next delivery day, at about **12:32 CPT** (median), **latest
  16:11**. 381 archive docs for 381 days (2025-12-01 → 2026-12-16): **no day had two postings**. V
- **History:** the data endpoint starts at delivery 2023-12-13 (26,710,239 rows); the archive starts
  at 2014-05-01 (4,614 docs). MIS keeps 31 days. V
- **Corrections are NOT applied:** see §3.6. V

### 3.4 NP4-183-CD DAM Hourly LMPs (#42, reportTypeId 12328)

**MIS document:** zip (2,398,754 bytes) → CSV (16,472,758 bytes), with header
`DeliveryDate,HourEnding,BusName,LMP,DSTFlag`. 474,576 rows on 2026-12-17: 19,774 buses × 24. V

**API data endpoint:** `/np4-183-cd/dam_hourly_lmp`, with fields `deliveryDate` (DATE, range),
`hourEnding` (STRING `"01:00"`), `busName` (STRING), `LMP` (DOUBLE, range) and `DSTFlag` (BOOLEAN).
No nulls were seen. V

- **Key:** `(DeliveryDate, HourEnding, BusName, DSTFlag)` is unique over the complete 474,576-row
  MIS day. On 2025-11-02 a bus has 25 rows, with `02:00` both N and Y. Full-population uniqueness on
  a DST day was **not** checked (it would be about 495k rows). V / partially
- **Volume:** about 474.7k rows/day, about 22 MB of JSON (100k rows = 4.68 MB, 4.7 s). The archive
  zip is 2.4 MB/day. Prices have at most 2 decimals. V
- **Omitting the date filter returns only today's delivery date** (§1.5). V
- **Publication:** with the DAM, about 12:33 CPT, once a day. History: data endpoint from
  2023-12-13 (7,736,592 rows before 2024); archive from 2014-05-01; 106 monthly bundles. V

### 3.5 NP6-788-CD LMPs by Resource Nodes, Load Zones and Trading Hubs (#44, reportTypeId 12300)

**MIS document:** one zip per SCED run (about 8.7 KB) → CSV, with header
`SCEDTimestamp,RepeatedHourFlag,SettlementPoint,LMP`, values like
`12/16/2026 13:30:18,N,7RNCHSLR_ALL,       -6.01`. The **LMP is left-padded with spaces**. 1,143 rows.
V

**API data endpoint:** `/np6-788-cd/lmp_node_zone_hub?SCEDTimestampFrom=&SCEDTimestampTo=`, with
fields `SCEDTimestamp` (DATETIME, range), `repeatHourFlag` (BOOLEAN), `settlementPoint` (STRING) and
`LMP` (DOUBLE, range). V

- **SCED runs are irregular:** 298 distinct timestamps on 2026-12-15, not 288. Extra runs are
  common, and the timestamp seconds vary (`13:30:18`, `13:55:16`). V
- **Fall-back:** inside the repeated hour the wall-clock timestamps recur with
  `repeatHourFlag:true`, and some are **identical to the second**. For HB_HOUSTON on 2025-11-02,
  `01:05:13`, `01:20:11`, `01:25:11` and `01:40:12` each appear with N and with Y. V
- **Key:** `(SCEDTimestamp, repeatHourFlag, settlementPoint)` is unique over 367,992 rows (all of
  2026-12-15 plus 2025-11-02 00:55–02:05). Without the flag that 70-minute window alone has 4,212
  collisions. V
- **Volume:** 340,614 rows/day (2026-12-15), 16.7 MB of JSON in **one** page, 5.3 s. The same day
  as MIS or archive documents is about 290 downloads. V
- **Freshness:** a run at 13:55:16 was readable from the data endpoint at 13:58:45. V
- **Omitting the date filter returns only today** (§1.5). V
- **History:** data endpoint from 2023-12-11T14:35:17 (5,227,614 rows before 2024); archive from
  2014-05-01 (1,342,102 docs); 106 monthly bundles. MIS keeps 5 days. V
- **`_retry_` documents:** 25 since 2025-11-06 (for example
  `LMPSROSNODENP6788_retry_20261008_154519_csv`, posted 16:10:18). Any name parser must accept them.
  The data endpoint keys on the SCED time, so it is unaffected (R).

### 3.6 Price corrections (applies to §3.1–§3.5)

| Check | Daily report / API data endpoint | Annual hub/zone file (Mako, loaded from it) | V/R |
|---|---|---|---|
| DAM, delivery 2026-11-16 HE1. NP4-196-M lists a correction made 2026-11-18 10:00 for HB_HOUSTON (45.95 → 45.96) and 7RNCHSLR_ALL (43.95 → 43.96). | NP4-190-CD data: 7RNCHSLR_ALL **43.95**. Mako DAM SPP (from MIS daily): HB_HOUSTON **45.95**. | `vendor.ERCOT_DAM_Load_Zone_Hub_Prices` HB_HOUSTON **45.96** | V |
| RTM, delivery 2026-08-30 HE10 intervals 1–2. NP4-197-M correction made 2026-09-01 16:00 for HB_HOUSTON (15.70 → 15.68, 15.60 → 15.71). | NP6-905-CD data: **15.70 / 15.60** | `vendor.ERCOT_RTM_Load_Zone_Hub_Prices` **15.68 / 15.71** | V |

So the daily DAM SPP, DAM LMP and SCED reports, and their API data endpoints, are
**as-first-published**. Corrections are published separately, about 2 days later, in NP4-196-M
(DAM: `dam_price_corrections_spp` / `_eblmp` / `_mcpc`, 206,659 rows) and NP4-197-M (RTM:
`rtm_price_corrections_spp`, `_splmp`, `_eblmp`, …, 2,172,791 rows). Fields:
`deliveryDate, deliveryHour, [deliveryInterval,] settlementPoint[Name], [settlementPointType,]
SPPOriginal, SPPCorrected, priceCorrectionTime, DSTFlag`. V. The annual hub/zone files **do** carry
corrections.

### 3.7 KEY QUESTION — does `api.ercot.com` serve the Group B reports?

| Report | API data endpoint | API archive | Field set vs MIS | History reach vs legacy | Verdict |
|---|---|---|---|---|---|
| NP6-785-ER RTM hub/zone annual (#12) | **none** (catalogue `artifacts: []`) | last 11 weekly 2026 versions; no 2025 | — | MIS has every year; the API has nothing older than 2026-10-04 | **MIS only.** NP6-905-CD has the same points and values (HB_HOUSTON 2025-11-02 hour 2 N/Y, matched) plus LZ_DC/LZ_DCEW, but **without corrections** (§3.6), so it is not a substitute. |
| NP4-180-ER DAM hub/zone annual (#13) | **none** | same 11 | — | as above | **MIS only.** NP4-190-CD is uncorrected. |
| NP4-190-CD DAM SPP (#14) | `np4-190-cd/dam_stlmnt_pnt_prices` | from 2014-05-01 | Identical: same 5 fields, same values (27,432/27,432) | data endpoint from 2023-12-13; legacy table starts 2024-05-13 | **API data endpoint.** Archive for anything before 2023-12-13. |
| NP4-183-CD DAM LMP (#42) | `np4-183-cd/dam_hourly_lmp` | from 2014-05-01; monthly bundles | Same 5 fields (values not diffed) | data endpoint from 2023-12-13; legacy from 2025-06-18 | **API data endpoint** (one request per delivery day, ~22 MB). The archive zip is 10× smaller, if bandwidth matters. |
| NP6-788-CD SCED LMP (#44) | `np6-788-cd/lmp_node_zone_hub` | from 2014-05-01 (1.34M docs); bundles | Same 4 fields (CSV `RepeatedHourFlag` = JSON `repeatHourFlag`) | data endpoint from 2023-12-11 | **API data endpoint**: 1 request per day against ~290 document downloads, at 30 requests/min. |

The reasons, and the caveat:
- MIS keeps only 31 days (DAM) or 5 days (SCED), while the API keeps all of it.
- The API data endpoint removes the list → download → unzip → CSV chain, and with it every
  HTTP-200 failure body in §2.3.
- The archive is the repair path when the data endpoint lags (§4.1). On the fall-back day it is
  also the only source that tells the repeated-hour posting apart (§4.2–4.4).

---

## 4. Group A endpoints

### 4.1 NP6-346-CD Actual System Load by Forecast Zone (#22)

`GET /np6-346-cd/act_sys_load_by_fzn?operatingDayFrom={yyyy-MM-dd}&operatingDayTo={yyyy-MM-dd}`.
The default sort is `operatingDay: DESC, hourEnding: ASC`.

| Field | Type | Null | Example | V/R |
|---|---|---|---|---|
| `operatingDay` | DATE (range) | no | `2026-12-14` | V |
| `hourEnding` | STRING `"01:00"`…`"24:00"` | no | `01:00` | V |
| `north` | DOUBLE (MW) | no in 9,025 rows | `16446.66` | V |
| `south` | DOUBLE | no | `13004.32` | V |
| `west` | DOUBLE | no | `10046.01` | V |
| `houston` | DOUBLE | no | `10682.0` | V |
| `total` | DOUBLE | no | `50178.99` | V |
| `DSTFlag` | BOOLEAN | no | `false` | V |

- **The archive CSV uses different names.** Its header is
  `OperDay,HourEnding,NORTH,SOUTH,WEST,HOUSTON,TOTAL,DSTFlag`, with dates `MM/dd/yyyy` and flag
  `N`/`Y`. V (`dl_archive_np6-346_1292996185`)
- **Key:** `(operatingDay, hourEnding, DSTFlag)` is unique over 9,025 rows, 376 complete days from
  2025-10-25 to 2026-11-05 (including 2025-11-02, 2026-03-08 and 2026-11-01). Without `DSTFlag`
  there are 2 collisions. V
- **Publication:** once a day at **05:50 CPT** for the previous operating day (archive
  `postDatetime` 05:50:00 every day). V
- **Revisions:** none seen. All 744 January 2025 rows in Mako (read within the 10-day window at the
  time) equal the API today, to the last digit. V
- **The data endpoint can lag the posting by days.** Op-day 2026-10-30 was posted on time (archive
  DocID 1292996185, 2026-10-31 05:50). The legacy read `[D-10, D]` every morning, and every run
  from 2026-10-31 to 2026-11-09 returned 216/217 rows instead of 240/241, one day short, while
  10-30 was inside the window. On 2026-11-10, with 10-30 out of the window, it returned 241 again.
  Mako still lacks 10-30, and the API serves it now (24 rows). Normal behaviour is D-1 available
  by 07:05 (324 of 350 runs in 2026 returned the full 240). V
- **History:** the data endpoint has 26,400 rows (op-day 2023-12-11 → today). The archive has
  3,456 CSV docs; the oldest was posted 2017-06-30 05:50, for op-day **2017-06-29** (`firstRun`),
  which is exactly Mako's history. V (`archive_np6-346_oldest.json`)

### 4.2 NP3-565-CD Seven-Day Load Forecast by Model and Weather Zone (#28)

`GET /np3-565-cd/lf_by_model_weather_zone?postedDatetimeFrom={yyyy-MM-ddTHH:mm:ss}&postedDatetimeTo=…`.
The default sort is `postedDatetime DESC, deliveryDate DESC, hourEnding ASC`.

| Field | Type | Null | Example | V/R |
|---|---|---|---|---|
| `postedDatetime` | DATETIME (range), Central wall-clock time, no offset | no | `2026-12-15T10:30:00` | V |
| `deliveryDate` | DATE (range) | no | `2026-12-22` | V |
| `hourEnding` | STRING **`"1:00"`…`"24:00"` (no leading zero)** | no | `1:00` | V |
| `coast` `east` `farWest` `north` `northCentral` `southCentral` `southern` `west` | DOUBLE (MW, up to 4 dp) | no | `11397.6973` | V |
| `systemTotal` | DOUBLE | no | `46496.0976` | V |
| `model` | STRING | no | `A3`, `A6`, `E`, `E1`, `E2`, `E3`, `M`, `X` | V |
| `inUseFlag` | BOOLEAN | no | exactly one model `true` per posting (`X` on 2026-12-15) | V |
| `DSTFlag` | BOOLEAN | no | `true` only for the repeated HE 2:00 | V |

- **Posting (vintage):** one per hour at **HH:30:00**, 24 a day and 23 on spring-forward days.
  Each covers delivery days D..D+7, 192 hours × 8 models = **1,536 rows**. V
- **Immutability:** not diffed for this report (see §4.4). R
- **Key:** `(postedDatetime, deliveryDate, hourEnding, model, DSTFlag)` is unique over 72,008 rows
  (all postings of 2026-12-15 and 2026-03-08). V
- **Fall-back collision:** `postedDatetime=2026-11-01T01:30:00` returns **3,088 rows**, two postings
  of 1,544 each (1,536 + 8 for the 25th hour). The same holds for 2025-11-02 01:30. **No field
  separates them.** The archive lists them as `…_csv` and `…_xhr_csv` with different docIds (§4.3).
  Within one posting, the fall-back delivery day has 25 HE (`2:00` N and Y). V
- **Volume:** 36,864 rows/day, about 5.5 MB of JSON per posting-day. 39,504,471 rows from posting
  2023-12-11T14:30 to today. V

### 4.3 NP3-566-CD Seven-Day Load Forecast by Model and Study Area (#27)

`GET /np3-566-cd/lf_by_model_study_area?postedDatetimeFrom=…&postedDatetimeTo=…`

| Field | Type | Null | Example | V/R |
|---|---|---|---|---|
| `postedDatetime` | DATETIME (range) | no | `2026-12-15T10:30:00` | V |
| `deliveryDate` | DATE (range) | no | `2026-12-22` | V |
| `hourEnding` | STRING `"1:00"`…`"24:00"` | no | `1:00` | V |
| `valley` | DOUBLE (MW) | no | `953.1327` | V |
| `model` | STRING | no | `E`, `E1`, `E2`, `E3` | V |
| `DSTFlag` | BOOLEAN | no | **always `false`** | V |

- **Posting:** hourly at HH:30, **768 rows** (192 h × 4 models). There is no `inUseFlag`. V
- **No 25th hour on the fall-back day.** Delivery 2026-11-01 has 24 HE in both the 2026-10-31
  12:30 and the 2026-11-01 03:30 postings. Spring-forward day: 23 HE and 23 postings
  (4,393 rows for model E). V
- **Fall-back collision:** `postedDatetime 2026-11-01T01:30:00` returns 1,536 rows, two postings of
  768. The same holds for 2025-11-02. The archive shows them as
  `LFMODSTUDYAREA3566_csv` (docId 1293316933) and `LFMODSTUDYAREA3566_xhr_csv` (1293329290), both
  `postDatetime 2026-11-01T01:30:00.000`. **Their values differ**: E HE1 is 1274.417 against
  1273.012. **The archive CSV has no posted-time column**
  (`DeliveryDate,HourEnding,Valley,Model,DSTFlag`), so the posting time lives only in the document
  metadata. V
- **Key:** `(postedDatetime, deliveryDate, hourEnding, model)` is unique except on that one hour a
  year. V (by construction from the counts above; the full-day union was checked for §4.2 only)
- **Volume:** 18,432 rows/day; 20,288,212 rows in total. V

### 4.4 NP4-742-CD Wind Power Production — Hourly Averaged Actual and Forecasted Values by Geographical Region (#29)

`GET /np4-742-cd/wpp_hrly_actual_fcast_geo?postedDatetimeFrom=…&postedDatetimeTo=…`

| Field(s) | Type | Null | Meaning (R = ERCOT definition) | V/R |
|---|---|---|---|---|
| `postedDatetime` | DATETIME (range) | no | posting time, about **HH:55:xx**; the seconds vary (`10:55:12`, `10:55:32`) | V |
| `deliveryDate` | DATE (range) | no | | V |
| `hourEnding` | **INTEGER** 1–24 (range) | no | | V |
| `genSystemWide` `genPanhandle` `genCoastal` `genSouth` `genWest` `genNorth` | DOUBLE (MW) | **null for the 168 future hours** | actual hourly-averaged generation (R) | V |
| `COPHSLSystemWide` `COPHSLPanhandle` `COPHSLCoastal` `COPHSLSouth` `COPHSLWest` `COPHSLNorth` | DOUBLE | no | COP High Sustained Limit (R) | V |
| `STWPFSystemWide` `STWPFPanhandle` `STWPFCoastal` `STWPFSouth` `STWPFWest` `STWPFNorth` | DOUBLE | no | Short-Term Wind Power Forecast (R) | V |
| `WGRPPSystemWide` `WGRPPPanhandle` `WGRPPCoastal` `WGRPPSouth` `WGRPPWest` `WGRPPNorth` | DOUBLE | no | WGR Production Potential (R) | V |
| `HSLSystemWide` | DOUBLE | null for future hours | actual HSL (R) | V |
| `DSTFlag` | BOOLEAN | no | | V |

That is 28 fields. The legacy column order equals the API order.

- **Posting:** hourly at about HH:55. It is a rolling 216-hour window: 48 hours back, which carry
  actuals, plus 168 ahead. For the 2026-12-15 10:55 posting that runs from 12-13 HE11 to 12-22
  HE10. 216 rows per posting, 217 when the window spans the 25-hour day. V
- **Vintages are immutable:** the 2026-06-01T10:55:32 posting is identical, all 216 rows, in Mako
  (stored that day) and in the API today. Actual `gen*` and `HSLSystemWide` values for the same
  hour are identical in postings a day apart (24/24). The forecast columns differ by vintage, as
  expected. V
- **Key:** `(postedDatetime, deliveryDate, hourEnding, DSTFlag)`. **It collided on 2025-11-02**: the
  CDT and CST 01:55 postings both carry `01:55:11`, giving 433 rows and 216 duplicate keys. The
  archive names them `WPPHRLYAVGACTGEONP4742_csv` (1156384902) and `…_xhr_csv` (1156395995). Spring
  forward has no 02:55 posting and no HE 3. V
- **Volume:** 5,184 rows/day; 5,699,594 rows since posting 2023-12-11T14:55:46. V

### 4.5 NP4-745-CD Solar Power Production — Hourly Averaged Actual and Forecasted Values by Geographical Region (#30)

The structure is the same as §4.4. Its 32 fields are: `postedDatetime`, `deliveryDate`,
`hourEnding` (INTEGER); `genSystemWide`, `genCenterWest`, `genNorthWest`, `genFarWest`,
`genFarEast`, `genSouthEast`, `genCenterEast` (null for future hours); `COPHSL*`, `STPPF*`
(short-term PV power forecast) and `PVGRPP*` (PV production potential), each across the same 7
regions; `HSLSystemWide` (null for future hours); and `DSTFlag`. V

- **Posting:** about HH:55, 216 rows. Night hours are 0, not null. V
- **Fall-back 2026-11-01:** the two 01:55 postings arrived as `01:55:11` and `01:55:17`, so **this
  year they did not collide**. They are still not identifiable as CDT or CST from the data alone. V
- **Volume:** 5,184 rows/day; 5,705,296 rows since 2023-12-11T14:55:38. V

---

## 5. #32 Fuel mix dashboard

`GET https://www.ercot.com/api/1/services/read/dashboards/fuel-mix.json`. No authentication. The
response is 171 KB with `Cache-Control: max-age=60`, and has no `Last-Modified` or ETag. V

```
{"lastUpdated":"2026-12-16 13:36:00-0600",
 "monthlyCapacity":{"Power Storage":21136,"Solar":40812,"Wind":40820,"Hydro":579,"Other":0,
                    "Natural Gas":69555,"Coal and Lignite":13705,"Nuclear":5268},
 "data":{"2026-12-15":{"2026-12-15 00:00:00-0600":{"Coal and Lignite":{"gen":8343.479…}, …}, …},
         "2026-12-16":{ … }}}
```

| Path | Type | Notes | V/R |
|---|---|---|---|
| `lastUpdated` | string `yyyy-MM-dd HH:mm:ss±hhmm` | | V |
| `monthlyCapacity.{fuel}` | number (MW) | 8 fuels. **The legacy drops it.** | V |
| `data.{date}` | object | **yesterday and today only**: 288 and 164 intervals at 13:36 | V |
| `data.{date}.{timestamp}` | key `yyyy-MM-dd HH:mm:ss±hhmm`, **with an offset** | Every 5 minutes, from 00:00 to 23:55 for a complete day, so each key is the interval *start* (R). On the fall-back day the offset tells the two 01:xx hours apart (R: not observable today, inferred from the legacy PK violation on `2025-11-02 01:05`). | V/R |
| `…{timestamp}.{fuel}.gen` | number (MW, float noise) | 10 fuels: `Coal and Lignite`, `Hydro`, `Nuclear`, `Other`, `Power Storage`, `Solar`, `Wind`, `Natural Gas`, **`Power Storage Charging`, `Power Storage Discharging`** (the legacy drops the last two). Every timestamp carried all 10. `Power Storage` = charging + discharging (net). | V |

- **No `api.ercot.com` product covers this data.** The catalogue's 121 products contain no fuel
  mix. The nearest are NP4-733/738 (5-minute wind/solar actuals) and NP3-910-ER (2-day aggregated
  generation). V
- **History alternative:** the "Fuel Mix Report" (`IntGenbyFuel{year}.xlsx` under
  `https://www.ercot.com/files/docs/…`). The 2026 file is updated in place (Last-Modified
  2026-12-08). It is **not equivalent**: 15-minute **settlement** intervals (MWh), with fuel
  categories `Biomass, Coal, Gas, Gas-CC, Hydro, Nuclear, Other, Solar, WSL, Wind`, a
  `Settlement Type` column (`INITIAL`, …) and Excel serial dates. V (2026 file downloaded,
  November sheet)
- **This is a dashboard, not a contract.** Any change of key names, offsets or fuels arrives as
  HTTP 200.

---

## 6. Legacy (what the new tables must keep feeding)

### 6.1 Pipeline

- **API_Loader** (`\ETL Tools\API Loader`, every 10 minutes from 04:15) reads
  `vendor.API_Info WHERE IsActive=1`. For each (API, period) it does
  `vendor.usp_API_Info_Log_Check` → `…_Create` → fetch → bulk copy into the raw table (all
  NVARCHAR, new columns auto-added by `vendor.API_raw_column_check`) → `…_Complete` →
  `EXEC RawProcName`. The raw proc is called without parameters and loops over every `IsComplete=1
  AND IsProcessed=0` log row of its API. **`CompleteReport` runs before the raw proc**, so a proc
  failure never triggers a refetch: it is retried on the next call, with the raw rows still there.
  V (code + `sys.sql_modules`)
- **Doc relay (Group B):**
  1. API_Loader #12/13/14/42/44 writes `IceDocListJsonWS` into `vendor.ERCOT_Documents_Info_Raw`.
  2. The raw procs MERGE that into `vendor.ERCOT_Documents_Info`.
  3. FileDownloader Link (`\ETL Tools\FileDownloader Link`, hourly at :47 plus every 10 minutes
     from 12:37) reads `download.v_ERCOT_Documents_Info_Not_Downloaded` (`DateDownloaded IS NULL AND
     ISNULL(IsNotFound,0)<>1`). It downloads `mirDownload?doclookupId={DocID}` to
     `\\arm.local\data\Assetrisk\Models\ERCOT Reports\{FriendlyName}_{PublishDate:yyyyMMddHHmmss}.zip`
     and stamps `DateDownloaded` / `IsNotFound`.
  4. ExcelParser (`\ETL Tools\ExcelParser`, triggers at 12:40, 14:33 and 14:45 repeating every
     10–30 minutes) lists the share by name pattern, **not the DB**, unzips into `{UniqueName}\`
     and loads `staging.*`. It logs to `vendor.ExcelParser_Info_Log` keyed on a report-date string
     parsed from the file name, then runs the processing proc.

  V

### 6.2 Per-id configuration (`vendor.API_Info`, `IsActive=1` for all 11)

| Id | Name | APIUrl (template) | Params | Freq | Back start/end | 2nd range | DateFormat | Min hh:mm | Max | RunHours | ReRuns | Fetcher | Raw table → raw proc |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 22 | ERCOT Actual System Load by Forecast Zone | `…/np6-346-cd/act_sys_load_by_fzn?operatingDayFrom={1}&operatingDayTo={0}` | N DAYS | 10 | 0/0 | −10 | yyyy-MM-dd | 7:00 | — | — | 0 | `GetData_JSON_7` | `staging.ERCOT_Actual_System_Load_by_Forecast_Zone` → `staging.usp_ERCOT_Actual_System_Load_by_Forecast_Zone_Process` |
| 27 | ERCOT LF By Model & Study Area | `…/np3-566-cd/lf_by_model_study_area?postedDatetimeFrom={1}&postedDatetimeTo={0}&size=500000` | N DAYS | 10 | 0/0 | −10 | yyyy-MM-dd | 7:00 | — | — | 0 | `_7` | `staging.ERCOT_LF_By_Model_Study_Area` → `staging.usp_ERCOT_LF_By_Model_Study_Area_Process` |
| 28 | ERCOT LF By Model & Weather Zone | `…/np3-565-cd/lf_by_model_weather_zone?…&size=500000` | N DAYS | 10 | 0/0 | −10 | yyyy-MM-dd | 7:00 | — | — | 0 | `_7` | `staging.ERCOT_LF_By_Model_Weather_Zone` → `staging.usp_ERCOT_LF_By_Model_Weather_Zone_Process` |
| 29 | ERCOT WPP Hourly Actual Forcast Geo | `…/np4-742-cd/wpp_hrly_actual_fcast_geo?…&size=500000` | N DAYS | 10 | 0/0 | −10 | yyyy-MM-dd | 7:00 | — | — | 0 | `_7` | `staging.ERCOT_WPP_Hourly_Actual_Forecast_Geo` → `staging.usp_ERCOT_WPP_Hourly_Actual_Forecast_Geo_Process` |
| 30 | ERCOT SPP Hourly Actual Forcast Geo | `…/np4-745-cd/spp_hrly_actual_fcast_geo?…&size=500000` | N DAYS | 10 | 0/0 | −10 | yyyy-MM-dd | 7:00 | — | — | 0 | `_7` | `staging.ERCOT_SPP_Hourly_Actual_Forecast_Geo` → `staging.usp_ERCOT_SPP_Hourly_Actual_Forecast_Geo_Process` |
| 32 | ERCOT Fuel Mix | dashboard URL | HOUR | HOURLY | 0/0 | — | yyyy-MM-dd HH | 5:00 | — | 5,11,17,23 | 0 | `GetData_JSON_11` | `staging.ERCOT_Fuel_Mix` → `staging.usp_ERCOT_Fuel_Mix_Process` |
| 12 | ERCOT Historical RTM Load Zone and Hub Prices | `IceDocListJsonWS?reportTypeId=13061` | DAY | DAILY | 0/0 | — | (yyyy-MM-dd) | 7:00 | — | — | 0 | `GetData_JSON_2` | `vendor.ERCOT_Documents_Info_Raw` → `vendor.usp_ERCOT_Historical_RTM_Load_Zone_And_Hub_Prices_Process_Raw` |
| 13 | ERCOT Historical DAM Load Zone and Hub Prices | `…=13060` | DAY | DAILY | 0/0 | — | | 7:00 | — | — | 0 | `_2` | same raw → `vendor.usp_ERCOT_Historical_DAM_Load_Zone_And_Hub_Prices_Process_Raw` |
| 14 | ERCOT DAM Settlement Point Prices | `…=12331` | DAY | DAILY | 0/0 | — | | 12:30 | — | — | **1** | `_2` | same raw → `vendor.usp_ERCOT_DAM_Settlement_Point_Prices_Process_Raw` |
| 42 | ERCOT DAM Hourly LMPs | `…=12328` | DAY | DAILY | 0/0 | — | | 7:00 | — | — | 0 | `_2` | same raw → `vendor.usp_ERCOT_DAM_Hourly_LMPs_Process_Raw` |
| 44 | ERCOT LMPSROSNODENP | `…=12300` | DAY | HOURLY | —/— | — | yyyy-MM-dd HH | 7:00 | — | 7–18 | 0 | `_2` | same raw → `staging.usp_ERCOT_LMPSROSNODENP_Process` |

Effective behaviour (V, from `API_Info.cs` and the log):
- #22, #27–30 run **once a day** (the period is today, so the log param is `yyyy-MM-dd`) over
  `[today−10, today]`.
- #14 (`AllowMultipleReRuns=1`) re-polls the doc list on every 10-minute tick from 12:30: 34,321
  runs since 2024-06-04.
- #44 runs once per hour from 07 to 18; #32 at 05, 11, 17 and 23.

Run statistics (`vendor.API_Info_Log`, all time):

| Id | First run | Runs | Complete | Avg / max rows |
|---|---|---|---|---|
| 12 | 2024-06-04 | 918 | 918 | 16 / 17 |
| 13 | 2024-06-04 | 919 | 918 | 16 / 17 |
| 14 | 2024-06-04 | 34,321 | 34,200 | 63 / 64 |
| 22 | 2025-03-28 | 745 | 727 | 221 / 745 |
| 27 | 2025-04-16 | 679 | 644 | 185,055 / 203,232 |
| 28 | 2025-04-22 | 673 | 646 | 368,111 / **408,584** |
| 29 | 2025-04-23 | 670 | 646 | 51,661 / 52,104 |
| 30 | 2025-04-23 | 671 | 646 | 51,658 / 52,104 |
| 32 | 2025-04-28 | 2,376 | 2,376 | 455 / 575 |
| 42 | 2025-07-18 | 512 | 512 | 62 / 64 |
| 44 | 2025-08-06 | 5,866 | 5,857 | 3,221 / 3,510 |

The ExcelParser rows (`vendor.ExcelParser_Info`):

| Id | Name | Pattern on share | Sheets | Processing proc | NumOfFiles | DaysKeepFiles |
|---|---|---|---|---|---|---|
| 7 | Historical RTM Load Zone and Hub Prices | `RTMLZHBSPP_*.zip` | all | `staging.usp_ERCOT_RTM_Load_Zone_Hub_Prices_Process` | 77 | — |
| 8 | Historical DAM Load Zone and Hub Prices | `DAMLZHBSPP_*.zip` | all | `staging.usp_ERCOT_DAM_Load_Zone_Hub_Prices_Process` | 77 | — |
| 9 | DAM Settlement Point Prices | `DAMSPNP4190_csv_*.zip` | one | `staging.usp_ERCOT_DAM_Settlement_Point_Prices_Process` | 311 | — |
| 41 | DAM Hourly LMPs | `DAMHRLMPNP4183_csv_*.zip` | one | `staging.usp_ERCOT_DAM_Hourly_LMPs_Process` | 311 | — |
| 43 | ERCOT LMPSROSNODENP | `LMPSROSNODENP6788_*.zip` | one | `staging.usp_EP_ERCOT_LMPSROSNODENP_Process` | 873 | 3 |

The report-date keys: annual files use `"{year} {publish yyyy-MM-dd}"`, DAM files the publish date,
and SCED files `"yyyy-MM-dd HH:mm:ss"` from the name (with `_retry` stripped).

### 6.3 Fetch methods

- **`GetData_JSON_7`** (#22, #27–30) makes one GET and **does not page**. It relies on
  `size=500000`; #22 sends no size, so the default is 1,000 rows, enough for 240. It sends a bearer
  token plus the `Name,Value` subscription-key header. A 429 waits 60 s and retries up to 11 times.
  **Any other non-2xx returns `null` without logging.** It reads `data` and copies `row[i]` into
  hard-coded column `i`: **positional mapping**, so a reordered or added API field would land in
  the wrong column silently.
- **`GetData_JSON_2`** (doc lists) deserialises `ListDocsByRptTypeRes.DocumentList`. A
  `ResponseFaultList` body becomes `null` with nothing logged. An HTML body throws (logged).
- **`GetData_JSON_11`** (fuel mix) reads `data.{date}.{ts}.{fuel}.gen`. It parses `ts` with
  `DateTime.Parse`, which converts to server-local time and **drops the offset**. Every fuel is
  initialised to 0, so a missing fuel reads as 0. Unknown fuels are ignored, which is how the two
  storage sub-series are dropped.

V for all three.

### 6.4 Raw / processing procs (from `sys.sql_modules`, V)

| Proc | Behaviour |
|---|---|
| `staging.usp_ERCOT_Actual_System_Load_by_Forecast_Zone_Process` | MERGE into `ercot.Actual_System_Load_by_Forecast_Zone` **ON (OperatingDay, HourEnding)**, without DSTFlag. It updates on any value or flag change (ISNULL-guarded). Raw rows are deleted after 1 week (processed) or 1 month. |
| `staging.usp_ERCOT_LF_By_Model_Study_Area_Process` | `CAST(PostedDateTime AS SMALLDATETIME)`. Duplicates are collapsed by `MAX(Id)` per (posted, delivery, HE, model, DST). MERGE ON the same columns, updating only when `Valley` differs. |
| `staging.usp_ERCOT_LF_By_Model_Weather_Zone_Process` | The same pattern, with 9 zones + model + `InUseFlag`. The matched condition uses bare `<>`, so a change to or from NULL never updates. |
| `staging.usp_ERCOT_WPP_…` / `…SPP_…` | `CAST(PostedDateTime AS DATETIME)`, collapse by `MAX(Id)`, MERGE ON (posted, delivery, HE, DSTFlag). |
| `staging.usp_ERCOT_Fuel_Mix_Process` | `CAST(DateTime AS SMALLDATETIME)`, collapse by `MAX(Id)`, MERGE ON `GenDateTime` (PK). |
| `vendor.usp_ERCOT_Historical_Load_Zone_And_Hub_Prices_Process_Raw` (called by the #12/#13 wrappers) | MERGE `vendor.ERCOT_Documents_Info` **ON (FriendlyName, ReportTypeID)**. On a `PublishDate` or `DocID` change it sets `PublishDate`, `DocID` and **`DateDownloaded = NULL` — but never resets `IsNotFound`.** |
| `vendor.usp_ERCOT_DAM_Settlement_Point_Prices_Process_Raw`, `…DAM_Hourly_LMPs_Process_Raw`, `staging.usp_ERCOT_LMPSROSNODENP_Process` | Filter `FriendlyName LIKE '%_csv'`, then MERGE ON (DocID, ReportTypeID), insert only. |
| `staging.usp_ERCOT_RTM_Load_Zone_Hub_Prices_Process` (ExcelParser 7) | MERGE ON (date, hour, interval, name, type, RepeatedHourFlag); update when the price differs. |
| `staging.usp_ERCOT_DAM_Load_Zone_Hub_Prices_Process` (8) | MERGE ON (date, HE, point, RepeatedHourFlag). |
| `staging.usp_ERCOT_DAM_Settlement_Point_Prices_Process` (9) | MERGE **ON (DeliveryDate, HourEnding, SettlementPoint)**, without DSTFlag. No XACT_ABORT. At the end, **`EXEC email.usp_Send_Alert 'ERCOT Loader Complete'`** if any file was processed: a side effect consumers may depend on. |
| `staging.usp_ERCOT_DAM_Hourly_LMPs_Process` (41) | MERGE ON (date, HE, BusName, DSTFlag); update when the LMP differs. |
| `staging.usp_EP_ERCOT_LMPSROSNODENP_Process` (43) | **Plain INSERT (append), no key, no dedupe.** |

### 6.5 Final tables (Mako)

| Table | Columns (type, NN = not null) | PK / unique indexes | Rows | Range |
|---|---|---|---|---|
| `ercot.Actual_System_Load_by_Forecast_Zone` | Id int IDENT, RecordDate datetime, API_Log_Id int, OperatingDay date, HourEnding tinyint, North/South/West/Houston/Total float NULL, DSTFlag bit NULL | PK (OperatingDay, HourEnding, Id) | 82,937 | 2017-06-29 → 2026-12-15 |
| `ercot.LF_By_Model_Study_Area` | Id, RecordDate, API_Log_Id, PostedDateTime **smalldatetime**, DeliveryDate date, HourEnding tinyint, Valley float, Model varchar(50), DSTFlag bit (all NN) | PK (PostedDateTime, DeliveryDate, HourEnding, Model, DSTFlag) | 20,098,516 | posted 2023-12-15 00:30 → 2026-12-15 23:30 |
| `ercot.LF_By_Model_Weather_Zone` | as above, plus Coast, East, FarWest, North, NorthCentral, SouthCentral, Southern, West, SystemTotal float, InUseFlag bit | PK (PostedDateTime, DeliveryDate, HourEnding, Model, DSTFlag) | 39,427,559 | posted 2023-12-11 14:30 → 2026-12-15 23:30 |
| `ercot.WPP_Hourly_Actual_Forecast_Geo` | Id, RecordDate, API_Log_Id, PostedDateTime **datetime**, DeliveryDate, HourEnding tinyint, 25 float NULL columns (Gen/COPHSL/STWPF/WGRPP × SystemWide, Panhandle, Coastal, South, West, North; HSLSystemWide), DSTFlag bit | PK (PostedDateTime, DeliveryDate, HourEnding, DSTFlag) | 5,692,058 | posted 2023-12-11 14:55 → 2026-12-15 23:55 |
| `ercot.SPP_Hourly_Actual_Forecast_Geo` | the same shape, with Gen/COPHSL/STPPF/PVGRPP × SystemWide, CenterWest, NorthWest, FarWest, FarEast, SouthEast, CenterEast; HSLSystemWide | PK (PostedDateTime, DeliveryDate, HourEnding, DSTFlag) | 5,694,509 | posted 2023-12-11 14:55 → 2026-12-15 23:55 |
| `ercot.Fuel_Mix` | Id, RecordDate, API_Log_Id, GenDateTime **smalldatetime**, CoalAndLignite, Hydro, NaturalGas, Nuclear, Other, PowerStorage, Solar, Wind float NN | PK (GenDateTime) | 1,046,639 | 2017-01-01 00:05 → 2026-12-16 11:00. Rows before 2025-04-28 have API_Log_Id = −1 (backfilled 2025-04-28 15:33). |
| `vendor.ERCOT_RTM_Load_Zone_Hub_Prices` | Id, ReportId int, DeliveryDate date, DeliveryHour tinyint, DeliveryInterval tinyint, RepeatedHourFlag varchar(5), SettlementPointName varchar(50), SettlementPointType varchar(10), SettlementPointPrice **real** (all NN) | PK (Id); unique (DeliveryDate, DeliveryHour, DeliveryInterval, SettlementPointName, SettlementPointType, RepeatedHourFlag) | 12,159,346 | 2010-12-01 → 2026-12-12 |
| `vendor.ERCOT_DAM_Load_Zone_Hub_Prices` | Id, ReportId, DeliveryDate, HourEnding tinyint, RepeatedHourFlag varchar(5), SettlementPoint varchar(50), SettlementPointPrice real | PK (Id); unique (DeliveryDate, HourEnding, SettlementPoint, RepeatedHourFlag) | 2,013,394 | 2010-12-01 → 2026-12-12 |
| `vendor.ERCOT_DAM_Settlement_Point_Prices` | Id, ReportId, DeliveryDate, HourEnding tinyint, SettlementPoint varchar(50), SettlementPointPrice real, DSTFlag varchar(5) `'N'`/`'Y'` | PK (Id); **unique (DeliveryDate, HourEnding, SettlementPoint)** | 23,378,848 | 2024-05-13 → 2026-12-17 |
| `vendor.ERCOT_DAM_Hourly_LMPs` | Id, ReportId, RecordDate, DeliveryDate, HourEnding tinyint, BusName varchar(150) NULL, LMP real NULL, DSTFlag varchar(10) NULL | PK (DeliveryDate, HourEnding, Id) | **249,591,075** | 2025-06-18 → 2026-12-16 |
| `vendor.ERCOT_LMPSROSNODENP` | Id, ReportId, RecordDate, SCEDTimestamp datetime NULL, RepeatedHourFlag varchar(10), SettlementPoint varchar(150), LMP float | PK (ReportId, Id); **no index on SCEDTimestamp** | **160,259,688** | ReportId 18,740 → 232,028 (≈ 2025-08 →) |

### 6.6 Consumers

Every final table has exactly one view in Mako, and nothing else in Mako reads them apart from the
load procs. A search of `sys.sql_modules` in the other 47 online user databases on `ARMH-OPSDB01` found
**no reference** to these objects. GridStatusIO's own `dbo.v_ercot_*` views matched by name only and
reference nothing in Mako. Reports, Excel and Power BI outside SQL Server are unknown. V

| View | Columns exposed | Joins a log? |
|---|---|---|
| `ercot.V_Actual_System_Load_by_Forecast_Zone` | Id, OperatingDay, HourEnding, North, South, West, Houston, Total, DSTFlag | no |
| `ercot.V_LF_By_Model_Study_Area` | Id, PostedDateTime, DeliveryDate, HourEnding, Valley, Model, DSTFlag | no |
| `ercot.V_LF_By_Model_Weather_Zone` | Id, PostedDateTime, DeliveryDate, HourEnding, Coast…SystemTotal, Model, InUseFlag, DSTFlag | no |
| `ercot.V_WPP_Hourly_Actual_Forecast_Geo` | Id, PostedDateTime, DeliveryDate, HourEnding, 25 value columns, DSTFlag | no |
| `ercot.V_SPP_Hourly_Actual_Forecast_Geo` | Id, PostedDateTime, DeliveryDate, HourEnding, 29 value columns, DSTFlag | no |
| `ercot.V_Fuel_Mix` | Id, GenDateTime, CoalAndLignite, Hydro, NaturalGas, Nuclear, Other, PowerStorage, Solar, Wind | no |
| `vendor.v_ERCOT_RTM_Load_Zone_Hub_Prices` | Id, **ReportId**, DeliveryDate, DeliveryHour, DeliveryInterval, RepeatedHourFlag, SettlementPointName, SettlementPointType, SettlementPointPrice | no (but exposes the ExcelParser log id) |
| `vendor.v_ERCOT_DAM_Load_Zone_Hub_Prices` | Id, **ReportId**, DeliveryDate, HourEnding, RepeatedHourFlag, SettlementPoint, SettlementPointPrice | no (same) |
| `vendor.v_ERCOT_DAM_Settlement_Point_Prices` | Id, **ReportId**, DeliveryDate, HourEnding, SettlementPoint, SettlementPointPrice, DSTFlag | no (same) |
| `vendor.v_ERCOT_DAM_Hourly_LMPs` | Id, DeliveryDate, HourEnding, BusName, LMP, DSTFlag | no |
| `vendor.v_ERCOT_LMPSROSNODENP` | Id, **ReportDate**, SCEDTimestamp, RepeatedHourFlag, SettlementPoint, LMP | **yes: `JOIN vendor.ExcelParser_Info_Log L ON E.ReportId = L.Id`** for `ReportDate`, the SCED file's time string. The new loader cannot write that log. |

**No view joins `vendor.API_Info_Log`.** One view joins `vendor.ExcelParser_Info_Log`. Three views
expose an ExcelParser `ReportId`, and all eleven expose the surrogate `Id`. Side effect: the DAM SPP
proc sends the `'ERCOT Loader Complete'` email alert.

### 6.7 Legacy defects (with evidence)

1. **The 2025 annual hub/zone gap (2025-11-02 → 12-31 missing from both final tables; V)**
   - What is in Mako: `vendor.ERCOT_Documents_Info` Ids 276 and 277 (FriendlyName
     `RTMLZHBSPP_2025` / `DAMLZHBSPP_2025`) hold `DocID` 1177737535 / 1177667469 and `PublishDate`
     2026-01-01, with **`IsNotFound=1` and `DateDownloaded=NULL`**. ExcelParser last processed
     `"2025 2025-11-02"`, and the share's last extracted xlsx is `…_2025_20251102….xlsx`.
   - How it happened: every ERCOT document the deployed downloader handled in two windows,
     **2025-10-29 14:05 → 11-01 18:00** and **2025-11-06 18:05 → 11-11 10:00**, was stamped
     `IsNotFound=1` with a `DateDownloaded`. That is 2,279 SCED, 8 DAM LMP and 7 DAM SPP documents,
     and those daily files *were* on the share and were parsed (SCED log 288–299 complete/day). The
     GitLab FileDownloader source never sets `IsNotFound` for ERCOT, so the deployed binary differs.
   - Why it never recovered: the historical raw proc's MERGE refreshes `DocID` and `PublishDate`
     every week and nulls `DateDownloaded`, but never clears `IsNotFound`. The queue view excludes
     `IsNotFound=1`, so the 2025 row was never queued again, including the final version of
     2026-01-01.
   - Fix available: ERCOT still serves both 2025 finals (HTTP 200, 2026-12-16). They contain the
     missing 60 days (RTM through 12/31, 68,448 Dec rows; DAM 11,160 Dec rows).
2. **Every annual file is re-downloaded twice a year** (2026-03-08 and 2026-11-01). §2.4 explains
   why: the `PublishDate` offset flips, the MERGE sees a "change", and `DateDownloaded` is nulled.
   About 30 files, roughly 150 MB, each time. ExcelParser skips them because its key has no hour.
   V (share listing)
3. **DAM SPP loses the fall-back delivery day every year: 2024-11-03, 2025-11-02 and 2026-11-01
   are absent.** The unique index `IDX_ERCOT_DAM_Settlement_Point_Prices_Merge` lacks DSTFlag. The
   error logged is `Cannot insert duplicate key … (2025-11-02, 2, 7RNCHSLR_ALL). The statement has
   been terminated.` Without XACT_ABORT the proc continues: it **marks the file processed and
   still sends the 'ERCOT Loader Complete' email** (`Mail (Id: …) queued` in the same error text).
   V
4. **Two loads were stalled for about 6.5 months by the 2025 fall-back hour.**
   - The WPP raw proc failed 201 times, from 2025-11-03 to 2026-05-24, with
     `Violation of PRIMARY KEY constraint 'PK_ERCOT_WPP_Hourly_Actual_Forecast_Geo' … (Nov 2 2025
     1:55AM, 2025-10-31, 2, 0)`.
   - The fuel-mix proc failed 794 times, from 2025-11-02 to 2026-05-22, with
     `PK_ERCOT_Fuel_Mix … (Nov 2 2025 1:05AM)`.
   - Why it blocked everything: with XACT_ABORT, and a loop that always starts at the oldest
     unprocessed batch, every later batch waited behind the failing one.
   - The data was eventually processed: no posted-day gaps for WPP, fuel missing only 2025-11-22.
     How it was unblocked is unknown.

   The exact reason the per-batch `MAX(Id)` dedupe did not prevent the WPP violation was not
   determined. V (errors and gaps); R (mechanism)
5. **Repeated-hour data is silently collapsed:**
   - WPP posting 2025-11-02 01:55:11 keeps 217 of 433 rows.
   - LFSA 2026-11-01 01:30 keeps 768 of 1,536.
   - `ercot.Fuel_Mix` on 2026-11-01 holds only 12 five-minute rows from 01:00 to 01:55 (24
     expected), and **no 02:00 row**.

   V
6. **ASL lacks 2026-10-30.** The API data endpoint omitted it for at least 10 consecutive reads,
   and the 10-day window then moved past it (§4.1). V
7. **23 SCED intervals were lost to non-zip bodies saved as `.zip`.** ExcelParser 43 logged
   `End of Central Directory record could not be found` 6,569 times, retrying the same 23 files
   from 2025-10-29 to 2026-09-13, none of them ever completed. They cluster on ERCOT maintenance
   days: 12 on 2026-01-08 and 9 on 2026-09-10, the same days as the downloader's 503s. This is
   consistent with MIS answering 200 with a non-zip body (§2.3). V
8. **The ExcelParser procs time out repeatedly:** RTM annual 70, DAM annual 4, DAM LMP 448, and
   SCED 6, plus 29 `CompleteReport` timeouts. Doc-list fetch errors: #14 had 47 HTML bodies, 27 DNS
   failures, 25 null references and 22 timeouts; #44 had 10. The raw procs of #27–30 timed out
   2–223 times each (#28: 223). V (`ExcelParser_Info_Error_Log`, `API_Info_Error_Log`)
9. **Fragile fetchers** (§6.3): no paging (the #28 maximum was 408,584 rows against a 500,000
   cap), positional column mapping, and a silent `null` on non-2xx. V (code)
10. **Precision and shape losses:** prices stored as `real`; `LF.PostedDateTime` as `smalldatetime`
    (harmless, since postings are at :30:00); `Fuel_Mix.GenDateTime` as `smalldatetime` with the
    offset dropped; storage sub-series and `monthlyCapacity` dropped. SCED is append-only with no
    key, so re-processing a file would duplicate it. V (DDL)
11. **ASL's MERGE key lacks DSTFlag.** Both HE-2 rows of 2025-11-02 were rewritten on 2025-11-12
    (RecordDate), but the stored values match the API (42,212.74 N / 40,828.66 Y). V

---

## 7. Open questions

1. **Corrections:** should DAM SPP (#14), DAM LMP (#42) and SCED (#44) stay as-first-published, as
   today, or should the module also load NP4-196-M / NP4-197-M and apply or expose corrected
   prices? Today the hub/zone tables are corrected and the node-level tables are not.
2. **The fall-back duplicate posting** (NP3-565/566 at 01:30, NP4-742/745 at 01:55): keep both
   vintages (which needs the archive `_xhr` document, or a synthetic discriminator), or keep one
   (which one?). The legacy keeps whichever came last in the batch.
3. **Backfill scope:** the API data endpoints start in December 2023, and the archives reach back
   to 2014 (2017 for ASL).
   - The legacy tables start in 2023-12 (LF, WPP, SPP), 2024-05-13 (DAM SPP) and 2025-06-18 (DAM
     LMP); hub/zone and ASL hold full history.
   - Is a deeper backfill wanted for DAM LMP (about 474k rows/day, 249M rows already for 18
     months) or SCED (about 340k rows/day)?
4. **Fuel-mix vendor contract:** accept the dashboard as the only source of 5-minute fuel mix?
5. **External consumers:** who uses the `vendor.v_ERCOT_*` and `ercot.V_*` views, and the
   `'ERCOT Loader Complete'` email? Do they rely on `Id`, `ReportId`, or the
   `ExcelParser_Info_Log`-derived `ReportDate`?
6. **Mako tables vs the new `ERCOT` database:** must the existing views keep working
   (cross-database views onto `ERCOT.arm.*`), or will consumers move?
7. **The legacy writers:** retire the 11 `API_Info` rows, the 5 ExcelParser rows and FileDownloader
   source 1 together, at cutover. The DLP FileDownloader port currently plans to drain the ERCOT
   queue (`docs/apis/FileDownloader.md` §2).
8. Not measured: whether the forecast vintages of NP3-565/566 are immutable (only NP4-742 was
   diffed); the content and size of monthly bundles; the paging stability of a multi-page data
   pull; the API token lifetime.

---

## 8. Implications for design

- **There are two transports.** MIS is needed for #12/#13 (annual XLSX; only latest version per
  year listed; new DocID weekly; final on 1 January). The API is the recommended transport for
  everything else. The ERCOT queue in `vendor.ERCOT_Documents_Info` and the share are not needed
  by the new module.
- **Validate every MIS response by content, not status.**
  - A download is good only with `Content-Disposition` and a `PK` body.
  - A doc list is good only if it holds `ListDocsByRptTypeRes`.
  - An empty `DocumentList` for an annual report means "wrong id", never "nothing yet": those
    lists always have 17 entries.
  - A failed download must stay retryable. Never record a permanent "not found" for an annual row
    (the 2025 gap).
- **Version the annual files by DocID, or by ConstructedName time, per FriendlyName.** Never use
  `PublishDate` as an instant: its offset is today's, not the one in force at publication.
- **Years are not settled until 1 January of the next year.** A year Y annual file changes weekly
  until the final version posted on 1 January of Y+1. Weekly versions also restate earlier weeks
  with corrections, so a merge must update changed prices, not insert only.
- **Every natural key needs its DST discriminator.** Verified keys:

  | Report | Key |
  |---|---|
  | ASL | (`operatingDay`, `hourEnding`, `DSTFlag`) |
  | DAM SPP | (`deliveryDate`, `hourEnding`, `settlementPoint`, `DSTFlag`) |
  | DAM LMP | (…, `busName`, `DSTFlag`) |
  | SCED | (`SCEDTimestamp`, `repeatHourFlag`, `settlementPoint`) |
  | RTM annual | (date, hour, interval, `Repeated Hour Flag`, point name, **point type**) |
  | DAM annual | (date, HE, `Repeated Hour Flag`, point) |
  | LF / WPP / SPP | (posted, delivery, HE, [`model`], `DSTFlag`), **except** the duplicated fall-back posting |

- **Converting to `datetimeoffset(0)` Central:**
  - Wall-clock time plus flag maps to −05:00 during CDT and to −06:00 for `DSTFlag` /
    `repeatHourFlag` = true on the fall-back day.
  - `postedDatetime` has **no flag**, so its fall-back hour is ambiguous. Only the archive `_xhr`
    name resolves it.
  - Hour-ending 24 belongs to the next day's 00:00.
  - `hourEnding` comes in three formats (`"01:00"`, `"1:00"`, integer).
- **Always send explicit date bounds** with `T` times on DATETIME filters. Assert that
  `_meta.query.parameters` echoes them: NP4-183-CD and NP6-788-CD inject "today" when they are
  omitted, and a date-only same-day DATETIME window returns 0 rows. Reject reversed windows
  client-side.
- **Map `data` by `fields[].name`.** Fail the unit if a known field disappears or an unknown one
  appears.
- **Throttle to about 30 requests/min across the whole module** (one key for all reports), and
  honour `Retry-After`. Prefer one large page (`size` ≤ 2,000,000; 340k rows in 5 s) over many
  small ones.
- **Settled vs hot:**
  - ASL is immutable once posted, but the data endpoint can be late by more than 10 days. Check
    completeness (24/23/25 rows per op-day) before settling; repair from the archive (CSV headers
    differ).
  - Forecast postings are immutable vintages. A posting time is settled once read complete, at the
    expected rows per posting: 1,536 / 768 / 216, ±1 per model on DST.
  - DAM is published once a day at about 12:32 (as late as 16:11). SCED is near-real-time (≤ 4 min).
  - Corrections arrive about 2 days later, in separate products.
- **Volume:**
  - DAM LMP: about 475k rows/day, about 22 MB JSON. The legacy table has 249M rows for 18 months.
  - SCED: about 340k rows/day. The legacy table has 160M rows.
  - LF weather zone: 36.9k/day; 39.4M rows in the legacy table.
  - Plan batching and indexing for 250M+ row targets. The legacy SCED table has no time index.
- **Legacy compatibility:**
  - No consumer view joins `API_Info_Log`.
  - `vendor.v_ERCOT_LMPSROSNODENP` joins `ExcelParser_Info_Log` for `ReportDate` and must be
    re-pointed.
  - Three views expose ExcelParser `ReportId`, all eleven expose `Id`, and `DSTFlag` is stored as
    `'N'`/`'Y'` text in the vendor tables but as `bit` in `ercot.*`.
  - The DAM SPP load sends the `'ERCOT Loader Complete'` email, which needs a decision.
- **Repairs the first runs can make:**
  - hub/zone 2025-11-02 → 12-31 (from the 2025 final files);
  - DAM SPP 2024-11-03, 2025-11-02, 2026-11-01;
  - ASL 2026-10-30;
  - fuel mix 2025-11-22 (dashboard history is 2 days: unrecoverable from this source);
  - the 23 lost SCED intervals (archive);
  - the dropped fall-back postings and fall-back hours (WPP 2025-11-02 01:55, LFSA/LFWZ 01:30,
    fuel mix 2026-11-01 01:xx and 02:00).
- **The fuel-mix dashboard has no contract.**
  - Parse the timestamps with their offsets, and keep all 10 fuels plus `monthlyCapacity`.
  - Only about 48 hours are served, so the schedule must not leave a gap longer than a day.
