# TC Energy (NGTL) — public operational data feeds

Source contract for the `TCEnergy` loader. It replaces rows **16, 23, 24 and 25** of the legacy
`etl-tools\API_Loader`, which are configured in `Mako.vendor.API_Info` on `ARMH-OPSDB01`. The target is a new
database, `TCEnergy` (schema `arm`). IT has not created it yet.

---

## Verification provenance (read this first)

Every claim carries one of these tags:

| Tag | Meaning |
|---|---|
| **[V]** | Verified live on **2026-12-16** between 19:25 and 20:15 UTC. About 80 serial, read-only GETs were made with a browser User-Agent. Raw bodies and headers are in `scratchpad\probes\TCEnergy\raw\` (gitignored). |
| **[V-DB]** | Verified from read-only `SELECT`s against `ARMH-OPSDB01` (`Mako`). Sources were `vendor.API_Info`, `vendor.API_Info_Log`, `vendor.API_Info_Error_Log`, the `staging.*` raw tables (which keep fetch vintages), the final tables, and `sys.sql_modules`. |
| **[R]** | Reconstructed from the vendor's own web pages and JavaScript, or from the legacy C# and SQL. It was not independently measured. |
| **[I]** | An inference from the evidence. It is stated as such and should be treated as unproven. |

Scripts used: `scratchpad\probes\TCEnergy\tools\` (`Get-Probe.ps1`, `Show-HtmlCells.ps1`,
`Compare-HtmlJson.ps1`, `Profile-GdsrJson.ps1`, `Analyze-DashCsv.ps1`, `q_outage_revisions.sql`).

---

## 1. The four feeds

| Legacy id | Legacy name | Request | Format | Where the vendor uses it |
|---|---|---|---|---|
| 16 | TC Energy Gas Day Summary | `GET https://f51561ras5.execute-api.us-west-2.amazonaws.com/production/gdsr?date=yyyy-MM-dd` | JSON | The undocumented backend of `https://my.tccustomerexpress.com` (React app `coat-dop-app`, "NGTL System overview dashboard"), on its GDSR view **[V]** |
| 23 | NGTL GP MMCF | `GET https://www.tccustomerexpress.com/gdsr/GdsrNGTLImperial{yyyyMMdd}.htm` | HTML (SSRS render) | Static files built by the archive form on `www.tccustomerexpress.com/gasdaysummaryreport.html` (`/includes/gdsr_javascript.js`) **[V]** |
| 24 | TC Energy NGTL Transport | `GET https://www.tccustomerexpress.com/alberta/dashboard/ngtl-dop-dashboard.json?rn=…` | JSON (static file) | The "Capability Authorized / Forecast" widget on `www.tccustomerexpress.com/ngtl.html` **[V]** |
| 25 | TC Energy NGTL Outages | `GET https://f51561ras5.execute-api.us-west-2.amazonaws.com/production/chart/csv` | CSV | **Officially linked.** It is in the "Downloads" box on the `www.tccustomerexpress.com` home page as *"Capability and Historical Flow (USJR, AB/BC, EGAT, OSDA) — csv download link"* **[V]** |

**Auth: none for any of the four.** Every probe was anonymous **[V]**.

The `my.` app also has an Okta login (`/production/processLogin`, `/refreshtoken`), but `gdsr` and the
`chart` paths answer without it. The AWS host is **API Gateway behind CloudFront** (headers `x-amz-apigw-id`,
`X-Cache`, `Via: … cloudfront.net`). Its CORS header is `Access-Control-Allow-Origin: https://my.tccustomerexpress.com`
on a `gdsr` 200 and `*` on errors and on `chart/csv`. CORS is irrelevant to a server-side client.
`www.tccustomerexpress.com` is IIS behind an F5 edge (`Server: volt-adc`, IIS-style `ETag "…:0"`) **[V]**.

### Is there an official data download?

- **#25 is the official download.** The home-page "Downloads" box lists three CSV links on the same AWS API:
  `production/csv/capabilities` ("NGTL/FH Base Capabilities"), `production/chart/csv` (this feed), and
  `production/csv/outages/` ("Daily Operating Plan Raw Data") **[V]**. The last two are out of scope here, but
  `csv/outages/` is probably the authoritative source behind #24.
- **The GDSR has two official exports** that the legacy does not use:
  - `production/gdsr/csv/?unit={MMcf|10%5E6M%5E3}&date=yyyy-MM-dd` is the app's "CSV" button. It was verified
    200, `text/csv` (§3.2).
  - The archive form builds `GdsrNGTL{Imperial|Metric}{yyyyMMdd}{.htm|.pdf|.csv}`. The `.csv` and `Metric` files
    were verified 200 (§4.5).
- **#24 has a vendor history file**, `/alberta/dashboard/ngtldash.csv` ("download historical CSV file"), plus
  sibling unit variants (`-e3m3`, `-mmcf`, `-tj`, `-gj`, for both the `.json` and the `.csv`) **[V]**.
- None of these feeds has published API documentation. The parameter semantics below come from probing and from
  the vendor's own JavaScript.

---

## 2. Time semantics common to all four (silent if wrong)

**Gas day.** An NGTL gas day *D* runs from **08:00 Alberta local time on D to 08:00 on D+1** **[R]**.
- Every GDSR stamps the gas day as `D 08:00:00` (JSON) or `M/d/yyyy 8:00:00 AM` (HTML `<META NAME="GasDay">`) **[V]**.
- The vendor app's `getGasDay()` rolls back to the previous day when the local hour is before 8 **[V]**.
- Every payload carries the gas day as a calendar date. None carries an hourly series, so a DST day changes no
  row shapes. The JSON for the calendar dates 2026-03-08 and 2026-11-01 has the same 23/15/15 field shape. The
  HTML for the gas days spanning those clock changes (2026-03-07 in file 20260308; 2026-10-31 in file 20261101)
  has 24 rows **[V]**. The legacy table holds exactly 69 rows on every day 2021-11-15 … 2026-12-15, every DST
  transition included **[V-DB]**.

**⚠ Alberta stopped observing DST on 2026-11-01.** The province moved to permanent "Alberta Time" (ABT),
**UTC-6 year-round**. Clocks did not fall back on 2026-11-01 (alberta.ca, *Alberta's new time system*,
retrieved 2026-12-16). The vendor's stamps follow it **[V]**:

| Report (as-of) | `ReportDateTime` (local) | `<META Last-Modified>` (UTC) | HTTP `Last-Modified` (UTC) | Implied offset |
|---|---|---|---|---|
| 2012-01-15 | 09:01:30 | 16:01:30 | — (re-written 2020-10-27) | UTC-7 (MST) |
| 2022-01-15 | 09:01:20 | 16:01:20 | 16:02:06 | UTC-7 (MST) |
| 2025-01-15 | 09:11:25 | 16:11:25 | 16:11:52 | UTC-7 (MST) |
| 2026-07-15 | 10:00:43 | 16:00:43 | 16:01:07 | UTC-6 (MDT) |
| **2026-12-15** | **10:00:55** | **16:00:55** | **16:01:38** | **UTC-6 (ABT)** |

Consequences:

- **The report job runs at about 16:00 UTC year-round.** The *local* "as of" moved from ~09:00 to ~10:00 in winter
  **[V]**.
- **This dev box's Windows time-zone data does not know about ABT.** `TimeZoneInfo 'Mountain Standard Time'`
  still returns **-07:00 for 2026-12-16** **[V]**. Converting a vendor local stamp through that zone after
  2026-11-01 puts it **one hour off** in winter. `ARMH-OPSDB01` was not checked; its SQL clock reports
  `(UTC-06:00) Central Time` **[V-DB]**.
- The vendor's own web app hard-codes `-7` (`MSTTime`, `getPreviousGasDay`) and `America/Boise`, so it is now an
  hour off in winter too **[V]**. Do not copy it.
- **The gas-day boundary in UTC moved**:
  - 15:00 UTC under MST and 14:00 UTC under MDT, before 2026-11-01;
  - **14:00 UTC year-round** since then **[I]**, derived from the 08:00-local definition plus the ABT change.
  - Because a gas day starts at 08:00, the one *spanning* a 02:00 clock change is the day before it. So gas day
    2025-11-01 was 25 hours long and 2026-03-07 was 23 hours. **Gas day 2026-10-31 was 24 hours in Alberta**
    [I]. No payload marks a short or long day.
- **The 2026-11-01 report was published late.** Its HTML as-of is 2026-11-02 **16:43** local (22:43 UTC), against
  the usual 10:00, and the JSON `asofDay` is `2026-11-02 16:44:14` **[V]**.
- **The legacy scheduler runs in US Central** (`ARMH-OPSDB01` local time) **[V-DB]**. Central (CST, UTC-6) equals
  ABT in winter. In summer, CDT (UTC-5) is one hour ahead of ABT.

---

## 3. Endpoint A — Gas Day Summary JSON (legacy #16)

### 3.1 Request

```
GET https://f51561ras5.execute-api.us-west-2.amazonaws.com/production/gdsr?date=2026-12-14
```

| Param | Meaning | Notes |
|---|---|---|
| `date` | **Gas day**, `yyyy-MM-dd` | `data.gasDay` echoes it as `D 08:00:00` **[V]**. Omitting it **returns the latest gas day with HTTP 200** (see §3.4). |
| `unit` | Ignored | `&unit=MMcf` returned byte-identical content **[V]** |

There is one gas day per request and no range form. Responses are about 3.2 KB in 0.3–0.7 s. No throttling was
seen in about 35 `gdsr` calls **[V]**.

### 3.2 Response envelope and every field

```json
{"message": "Success",
 "data": {"gasDay": "2026-12-14 08:00:00", "asofDay": "2026-12-15 10:02:27.867000",
          "toleranceLastChanged": "2026-11-13 08:00:00", "linepackChange": 1775.7,
          "volume":   {23 fields}, "eight": {15 fields}, "prorated": {15 fields},
          "difference": {"volume": {23}, "eight": {15}, "prorated": {15}}}}
```

All values were profiled across 16 successful days from 2021-09-10 to 2026-12-15, including 2026-03-08 and 2026-11-01. There
were **0 nulls and 0 missing keys** in any sample. Every number is a JSON number. **[V]**

**Scalars**

| Path | Type | Example | Meaning | Tag |
|---|---|---|---|---|
| `message` | string | `Success` | `Success` on 200. On failure it carries the error text (§3.4). | V |
| `data.gasDay` | string `yyyy-MM-dd HH:mm:ss` | `2026-12-14 08:00:00` | The gas day: its start in Alberta local time | V |
| `data.asofDay` | string `yyyy-MM-dd HH:mm:ss.ffffff` | `2026-12-15 10:02:27.867000` | When this version was produced, in **Alberta local** time (UTC-6 since 2026-11-01). It acts as the version marker (§3.5). | V (meaning I) |
| `data.toleranceLastChanged` | string `yyyy-MM-dd HH:mm:ss` | `2026-11-13 08:00:00` | When the linepack tolerance band last changed | V |
| `data.linepackChange` | number | `1775.7` | Linepack change over the last 24 h, in 10³m³. It equals HTML "Linepack Change (Last 24 hours)" ÷ 35.301 × 1000 (63 MMcf). | V |

**Blocks.** `volume` is the HTML column **Extrapolated VOL**, `prorated` is **Prorated NOM**, and `eight` is
**08:00 NOM**. This mapping was verified by matching 191 of 200 HTML cells over four gas days (§4.2) **[V]**.

> ⚠ **`eight` describes the *next* gas day.** The vendor's own CSV export labels that column `NextDayNominated`.
> Its trailing `Gas Day` row reads `2026-Dec-14, 2026-Dec-14, 2026-Dec-15` for `date=2026-12-14` **[V]**.
> So a payload keyed on gas day D holds D's measured/prorated figures and **D+1's 08:00 nominations**.

| Field | In `volume` | In `eight`/`prorated` | Unit | HTML row label | Example (volume, 2026-12-14) |
|---|---|---|---|---|---|
| `fieldReceipts` | ✓ | — | 10³m³/d | `***NGTL Field Receipts` | 392293.5 |
| `groundBirchEast` | ✓ | ✓ | 10³m³/d | `GROUNDBIRCH EAST` | 5991.2 |
| `gordondaleBorder` | ✓ | ✓ | 10³m³/d | `GORDONDALE BORDER` | 1484.8 |
| `totalReceipts` | ✓ | ✓ | 10³m³/d | `Total NGTL Receipts` | 451916.8 |
| `storageReceipts` | ✓ | ✓ | 10³m³/d | `Total Storage Receipts` | 52147.3 |
| `storageDeliveries` | ✓ | ✓ | 10³m³/d | `Total Storage Deliveries` | 0.0 |
| `netStorage` | ✓ | ✓ | 10³m³/d | `**Total Net Storage` | 52147.3 |
| `endDayLinepack` | ✓ | — | 10³m³ | `End of Day Linepack` | 577566.9 |
| `linepackRateOfChange` | ✓ | — | 10³m³/d | `Linepack Rate of Change` | 3302.6 |
| `linepackTarget` | ✓ | — | 10³m³ | `Linepack Target` | 590000.0 |
| `empressBorder` | ✓ | ✓ | 10³m³/d | `EMPRESS BORDER` | -134289.3 |
| `mcneilBorder` | ✓ | ✓ | 10³m³/d | `MCNEILL BORDER` (sic, two L) | -15244.9 |
| `albertaBorder` | ✓ | ✓ | 10³m³/d | `ALBERTA-B.C. BDR` | -85744.7 |
| `willowValley` | ✓ | ✓ | 10³m³/d | `WILLOW VALLEY INTERCONNECT` | -6167.0 |
| `otherBorders` | ✓ | ✓ | 10³m³/d | `*OTHER BORDERS` | -9511.9 |
| `totalExportDeliveries` | ✓ | ✓ | 10³m³/d | `Total Export Deliveries (Gross)` (≈, §4.2) | -250957.8 |
| `intraprovincial` | ✓ | ✓ | 10³m³/d | `Intraprovincial` | -195046.7 |
| `totalStorageIntraprovincial` | ✓ | ✓ | 10³m³/d | `Total Storage + Intraprovincial` | -195046.7 |
| `totalDeliveries` | ✓ | ✓ | 10³m³/d | `Total NGTL Deliveries` | -446004.5 |
| `totalSDAccount` | ✓ | — | **TJ** | `Total SD Account (TJ)` | -40.239 |
| `totalOBAAccount` | ✓ | — | **TJ** | `Total OBA Account (TJ)` | 11.527 |
| `toleranceMin` | ✓ | — | **%** | `Tolerance` (`-1/1 (%)`) | -1.0 |
| `toleranceMax` | ✓ | — | **%** | `Tolerance` | 1.0 |

- Units were verified against the HTML: volumes are ×35.301/1000 to MMcf, while SD/OBA and tolerance are
  unconverted **[V]**.
- The `eight` and `prorated` blocks carry **only 15 keys**. The other 8 do not exist in them, and they are not zero
  (see legacy defect L16-2).
- Values carry float noise: `473.1000000000058` and `-2137.9000000000233` were seen in `difference.*` **[V]**.

**`difference.volume` (23), `difference.eight` (15), `difference.prorated` (15)** use the same keys as their
parent blocks. They hold the day-over-day change against the previous gas day **[V]** (checked on 2026-12-14 →
2026-12-15). The rule is **not uniform**:
- Most fields use `|today| − |yesterday|`. For example, `empressBorder` -131756.3 vs -134289.3 gives **-2533.0**,
  and `fieldReceipts` gives +2144.4.
- `totalSDAccount` uses signed `today − yesterday`: 138.84 − (-40.239) = 179.079.
- `difference.volume.linepackTarget` was 0.0 in every sample.

The legacy discards the whole `difference` subtree.

### 3.3 Sign convention changed on gas day 2021-11-15

Up to gas day **2021-11-14**, deliveries are positive and border/storage receipts negative. From **2021-11-15**,
receipts are positive and deliveries negative. Examples: `empressBorder` **+102525.3** on 2021-11-14 and
**-100830.0** on 2021-11-15; `gordondaleBorder` **-4299.1** on 2021-09-15 **[V]**. `totalReceipts` and
`linepackTarget` stay positive throughout. Nothing in the payload flags the convention. The same flip is in the
HTML and in `canada.NGTL_GP_MMCF` (§7.2).

### 3.4 Status matrix

| Situation | HTTP | Body | Tag | Read as |
|---|---|---|---|---|
| Published gas day | 200 | `{"message":"Success","data":{…}}` | V | data |
| **`date` omitted** | **200** | **Latest published gas day** (`gasDay 2026-12-15`, asked nothing) | V | **silent clamp.** Always assert `data.gasDay` == the requested date. |
| Gas day in progress (D = today) | **500** | `{"message": "An error has occurred: There isn't enough data for the Gas Day Summary Report"}` | V | not yet published |
| D = yesterday before publication | 500 (inferred) | no `data` | V-DB / I | not yet published. The legacy hit it at 04:15–04:55 Central (10:15–10:55 UTC) **every day for 30 days** as `NullReferenceException`; the legacy does not record the status. |
| D = tomorrow (2026-12-17) or later (2027-06-01) | **502** | `{"message": "Internal server error"}` | V | future |
| Malformed (`garbage`) or empty `date=` | **502** | same body | V | malformed. **Indistinguishable from "future".** |
| Before history (≤ 2021-09-09) | **502** | same body | V | out of range |
| Vendor fault | 502/5xx (inferred) | | I | failure. A 502 in a date range known to be published (2021-09-10 … D-2) is the only way to tell a fault apart. |

### 3.5 Publication and revision: three versions, final by D+1 ~16:02 UTC

The evidence is the legacy staging table, which keeps every fetch for a month. Over **29 gas days**
(2026-11-16 … 2026-12-14), each day was re-read 17–105 times over D+1 … D+10. **Every day has exactly three
versions** **[V-DB]**:

| Version | First seen (Central = UTC-6) | UTC | Evidence |
|---|---|---|---|
| v1 (preliminary) | D+1 **08:05** (first 08:xx run; the 04:xx runs got the "not enough data" error) | ~14:05 | 29/29 days |
| v2 | D+1 **08:35** (08:45 on 2 days) | ~14:35 | 29/29 days |
| v3 (**final**) | by D+2 04:15 (next legacy run); live `asofDay` = **D+1 10:02 local** | ~16:02 | 29/29 days. For the 20 days whose whole D+1 … D+10 window is still in staging, **no change after v3**. |

The changes are material. For gas day 2026-12-13, `totalOBAAccount` went -38.487 → -8.369 → -3.964,
`linepackRateOfChange` went 2693.1 → -3400.1 → -4753.4, and `fieldReceipts` went 398710.6 → 398556.2 → 398151.5
**[V-DB]**.

History is never re-stamped. `asofDay` is always D+1 morning: for example `2021-11-15 09:03` (for D = 2021-11-14),
`2022-01-16 09:02`, `2025-01-16 09:02` and `2026-03-09 10:02` **[V]**. So **settled = fetched after D+1 ~16:05 UTC**,
and a floor of SettledAfterDays = 2 is safe. The DLP default of DaysBack = 10 costs 10 requests a run. The legacy
made **3,260 requests in 30 days** **[V-DB]**.

### 3.6 History, keys, volume

- **History: gas day 2021-09-10 → D-1.** 2021-09-09 returns 502 and 2021-09-10 returns 200 **[V]**. The vendor app
  says *"For historical data prior to gas day Nov 15, 2021 please go to [the archive]"* (`Nu="Nov 15, 2021"`), which
  is probably why the legacy history starts at 2021-11-15 [I]. The 2021-09-10 … 2021-11-14 days are served, in the **old sign
  convention** **[V]**.
- **Natural key: (GasDay, Block, Field).** It is unique by construction, since each is a JSON object key. Legacy
  `vendor.TC_Energy_Gas_Day_Summary` has **0 duplicates on (ReportDate, Group, Category)** across 1,857 complete
  days, including every DST day 2022–2026 **[V-DB]**. A wide alternative has one row per GasDay (107 numeric + 3
  string columns).
- **Volume**: one request per gas day, about 3.2 KB. Full history is about 1,925 days.

---

## 4. Endpoint B — Gas Day Summary Report, Imperial HTML (legacy #23)

### 4.1 Request

```
GET https://www.tccustomerexpress.com/gdsr/GdsrNGTLImperial20261215.htm
```

**⚠ `{yyyyMMdd}` is the *as-of (publication) date*, which is gas day + 1.** `GdsrNGTLImperial20261215.htm` contains
`For: 2026-Dec-14 as of 2026-Dec-15 10:00` and `<META NAME="GasDay" CONTENT="12/14/2026 8:00:00 AM">`. This holds
in every one of the 15 report files fetched, 2012–2026 **[V]**. The vendor's archive form labels its input field `GasDayDate`
anyway (`gdsr_javascript.js`) **[V]**. The legacy stores the URL date as `ReportDate`, so
`canada.NGTL_GP_MMCF.ReportDate` is **one day later** than `vendor.TC_Energy_Gas_Day_Summary.ReportDate` for the
same report (§7.2).

Static IIS file, about 31 KB, `text/html`, UTF-8. It carries `ETag` and `Last-Modified`, and **`If-None-Match` →
`304`** works **[V]**.

### 4.2 Structure

The file is a Microsoft SSRS 8.0 render of the "AfterFlow" report. `<META>` tags carry the identity **[V]**:

| META | Example | Note |
|---|---|---|
| `Author` | `AfterFlow 1.0.0.0` | |
| `PipelineSystemOwnerLegalName` | `NGTL GP Ltd.` | `NOVA Gas Transmission Ltd.` in 2012–2022 files |
| `ReportName` | `Gas Day Summary Report` | |
| `PipelineSystemCode` / `PipelineSystemName` | `AB` / `NGTL` | the body says `Alberta` in 2012 |
| `GasDay` | `12/14/2026 8:00:00 AM` | **format drift**: `01/14/2015 08:00:00` in 2012/2015 files |
| `ReportDateTime` | `12/15/2026 10:00:55 AM` | Alberta local (§2) |
| `HTTP-EQUIV Last-Modified` | `12/15/2026 16:00:55` | UTC |
| `UOM` | `ImperialVolume` | |
| `Location` / `Uri` | `http://ssrs-ngtl-prod-01.inet.tcpl.ca/ReportServer?/AGA/AfterFlow/Customer/GasDaySummaryReport` | internal origin |

One `<TABLE>` holds the title rows, then the header `VOLUME SUMMARY | Prorated NOM | Extrapolated VOL | 08:00 NOM`,
then **24 data rows** (2025–2026 layout) **[V]**:

- **14 three-value rows**: the 7 border rows (`EMPRESS BORDER` … `*OTHER BORDERS`), then
  `Total Export Deliveries (Gross)`, then `Intraprovincial` through `Total NGTL Receipts`. Every
  three-value label in §3.2 appears.
- **10 single-value rows** (Extrapolated column only): `***NGTL Field Receipts`, `End of Day Linepack`,
  `Linepack Rate of Change`, `Linepack Change (Last 24 hours)`, `Linepack Target`, **`Tolerance`** (string
  `-1/1 (%)`), **`Tolerance Last Changed`** (string `2026-Nov-13 at 08:00`), `Total SD Account (TJ)` (one
  decimal), and `Total OBA Account (TJ)`.

Below the table are footnotes. They list the members of *Other Borders* and *Net Storage*, and say *"negative
value is withdrawal"* and *"conversion factor … 14.73 psi"*.

**Values**: integers in **MMcf**, with thousands separators (`-4,753`). SD/OBA are in TJ with one decimal.

**The conversion factor is 35.301 Mcf/10³m³**, the NEB 14.73 psia basis (footnote 3). HTML =
`round(JSON × 35.301 / 1000)` held on **191 of 200 numeric cells** over gas days 2026-12-14, 2026-12-15,
2026-11-01 and 2026-03-08 **[V]**. Using 35.3147 matches only 17–20 of 50. The 9 misses are all totals:
- `Total NGTL Deliveries` (±1) **[V]**.
- `Total Export Deliveries (Gross)`. It is ±1 off in most cases, but on 2026-03-08 *prorated* it is
  **-7,970**, while its displayed components sum to -7,946 and the JSON gives -7,946 **[V]**. That row is
  computed some other way, and the gap is unexplained.

**Layout history (silent if wrong)** **[V]**:

| Era (as-of) | Data rows | CSS classes (label / 3 values) | Notes |
|---|---|---|---|
| 2012-01-15 | 22 | `a55` / `a56 a57 a58`; total `a34…a37` | no GROUNDBIRCH, no WILLOW VALLEY; *Other Borders* includes Boundary Lake |
| 2015, 2019, 2022 | 23 | `a109c` / `a113c a117c a121c`; total `a143c…a155c` | GROUNDBIRCH EAST present |
| 2024-07-02 onward | 24 | same | `WILLOW VALLEY INTERCONNECT` added (first as-of 2024-07-02 in the legacy table **[V-DB]**) |

- The class names are SSRS auto-generated and changed between 2012 and 2015.
- The **sign flip at gas day 2021-11-15** (§3.3) applies here too. The 2012 and 2019 files show Empress
  **positive** and Gordondale **negative** **[V]**.

### 4.3 Status matrix

| Situation | HTTP | Body | Tag | Read as |
|---|---|---|---|---|
| Final report | 200 | ~31 KB SSRS HTML with the table | V | data |
| Preliminary report (as-of today, before ~16:00 UTC) | 200 | same layout, different values (§4.4) | V-DB | data, not final |
| **As-of tomorrow (and today before ~11:40 UTC)** | **200** | **137 bytes**: `<HTML><BODY><PRE>The Alberta GDSR for today is not yet available.\nIt will be ready at approximately 7:00 am MST.\n</PRE></BODY></HTML>` | V (+V-DB) | **not yet.** It is an HTTP 200 with no table. The "7:00 am MST" text is stale. |
| As-of ≥ today+2, malformed name | **404** | 16,835-byte TC site "page not found" HTML | V | future / malformed |
| **Missing historical file** (as-of 2023-06-02) | **404** | same | V | **permanent hole**. The legacy is missing that date too. |
| Edge outage | **503** | — | V-DB | transient. 14 legacy errors in 30 days, all at 11:xx, 17:xx and 23:xx Central. |
| `If-None-Match` matches | 304 | empty | V | unchanged |

### 4.4 Publication and revision: written twice, then immutable

- **Placeholder**: the file for as-of X first appears as the 137-byte placeholder at about **01:00 UTC on X-1**.
  `GdsrNGTLImperial20261217.htm` has `Last-Modified: Wed, 16 Dec 2026 01:00:18 GMT` **[V]**.
- **Preliminary**: real report content arrives between **11:35 and 11:45 UTC** on X (05:35–05:45 local). This is
  *before* gas day X-1 ends at 08:00 local. The footnote says the numbers are *"extrapolated forward to the end
  of the gas day"*. Evidence: on 2026-12-16 the legacy log shows 4 placeholder (no-table) runs at 05:05–05:35
  Central, then 23-row runs from 05:45. There were 118 such runs in 30 days (about 4 a day), and the first 23-row
  fetch was at 05:45 on each of the 7 days staging still holds **[V-DB]**.
- **Final**: written at about **16:00–16:01 UTC** on X (10:00 local). 19 of 23 rows changed between the
  preliminary and the final on 2026-12-15. For example, Total SD Account went -74.0 → -40.2 and End of Day
  Linepack went 20,458 → 20,389 **[V-DB]**.
- **Never rewritten afterwards**:
  - HTTP `Last-Modified` is the as-of day at ~16:01–16:12 UTC on 11 of the 12 sampled 2022–2026 files **[V]**.
    The 12th, 2026-11-02, was written at 22:43 UTC the same day (§2).
  - In legacy staging, the 31 files for as-of 2026-11-09 … 12-09 were re-read 12–161 times each and show
    **1 version**. The 7 newest files show exactly 2 versions (preliminary + final) **[V-DB]**.
  - 2012–2019 files all carry `Last-Modified` 2020-10-27, a bulk migration, so `Last-Modified` is not the
    publication time for old files **[V]**.
- **Settled** once as-of X has passed ~16:05 UTC. The legacy re-reads **31 files every 10 minutes for 4 hours a
  day**: **22,046 runs in 30 days** **[V-DB]**.

### 4.5 Siblings, history, keys, volume

- `GdsrNGTLImperial{X}.csv` returned 200 **[V]**. It carries the same values as the HTML and the same factor,
  quoted with thousands separators (`"-4,753"`). It has header `Item,Prorated,Extrapolated,NextDayNominated` and
  **no `Total Export Deliveries (Gross)` row**. It is a machine-readable twin that does not depend on CSS classes.
- `GdsrNGTLMetric{X}.htm` returned 200 **[V]**. It holds 10⁶m³ to one decimal (`-134.3`) under the same layout.
- `.pdf` siblings exist per the archive JS **[R]**, but were not probed.
- **History**: as-of 2012-01-15 returned 200 **[V]**. Earlier dates were not probed. The archive JS comment says
  *"only 2 years worth of reports will be kept"*, which is contradicted by the 2012 file. The archive form labels
  NGTL *"(VALID TO May 31, 2023)"*, yet files continue to be written daily through today **[V]**.
- **Natural key: (AsOfDate or GasDay, RowLabel).** Labels are distinct within each of 15 files: 22/22, 23/23,
  24/24, including the files around both clock changes **[V]**. Legacy PK `(ReportDate, VolumeSummary)` holds 59,018 rows across 2,906
  days **[V-DB]**.
- **Volume**: one file per day, about 31 KB, 24 rows.

---

## 5. Endpoint C — NGTL Daily Operating Plan dashboard JSON (legacy #24)

### 5.1 Request

```
GET https://www.tccustomerexpress.com/alberta/dashboard/ngtl-dop-dashboard.json?rn=3076
```

- This is a **static file** holding **only the current state**. There is no date parameter.
- **`rn` is the page's `Math.random()*10000` cache-buster and is ignored.** The responses with no `rn`, `rn=1` and
  `rn=3076` are byte-identical **[V]**.
- The response is 470 bytes, `application/json`, and carries `ETag` and `Last-Modified`.
- Unit siblings `ngtl-dop-dashboard-{e3m3|mmcf|tj|gj}.json` exist; `-mmcf` and `-e3m3` returned 200 **[V]**. Per
  the page comment, the default file is **E6M3** and TJ/GJ use HV = 38.5 **[R]**.

### 5.2 Fields (25)

```json
{"scheduledDate":"2026-12-16","egatCGD":" ","egatCGDFT":"100","egatCGDIT":"100","egatNGD":" ", …}
```

| Field | Type | Meaning (from `ngtl.html` markup and JS) | Tag |
|---|---|---|---|
| `scheduledDate` | string `yyyy-MM-dd` | Date of the plan (current gas day). The page shows it as "Last Updated". | V (meaning R) |
| `{area}CGD` | string | **Capability Authorized, Current Gas Day** (E6M3/day) | V/R |
| `{area}CGDFT` | string | Current gas day **FT** authorized allowable %. Note: *"based on Evening Cycle Authorizations"*. | V/R |
| `{area}CGDIT` | string | Current gas day **IT** authorized allowable % | V/R |
| `{area}NGD` | string | **Capability Forecast, Next Gas Day** (E6M3/day) | V/R |

`{area}` takes six values: `egat` (East Gate), `foothillsSk`, `wgat` (West Gate), `foothillsBc`, **`neda`**, and
`usjr` (Greater USJR). ⚠ **The page displays `neda*` under the label "OSDA"** (the JS sets
`osdaCGD = currentNextGasDayCheckValue(data.nedaCGD)`), and the vendor's history CSV heads those columns "OSDA"
**[V]**. The page JS also reads `dashGasDay` and `dashMessage`, which are absent from today's file **[V]**.

**Value grammar (silent if wrong)** — every value is a **string**:
- **`" "` (one space) = unrestricted.** The page note reads *"Blank cells represent an unrestricted pipeline"*. On
  2026-12-16 every CGD/NGD was `" "` **[V]**.
- Percent fields are `"0"`…`"100"`. 539 history values are non-integers such as `40.1` **[V]**.
- CGD/NGD values can be numbers with padding (`" 289"`, `"75  "`), **or free text** found in the vendor history
  file **[V]**:
  - `"Firm Only"` / `"Firm only"`
  - `" 331 (100% FT-R, 0% IT-R starting @ 17:00)"`
  - `"130 (NEDA)"`, `"91 (NEDA 0%IT)"`
  - `"75 (13:00)"`
  - `"64 (Partial FT-D - Alberta B.C. and Alberta-Montana Borders)"`
  - `"0% IT"`, `"Unrestricted"`
  - `"326 (6.2% IT-D D/S of Berland C/S)"`
  - runs of up to ~50 spaces
  - a non-breaking space (U+00A0)

### 5.3 Vendor history file

`/alberta/dashboard/ngtldash.csv` **[V]**:
- 399 KB, UTF-8 **with BOM**, every field double-quoted, NBSP in 88 cells.
- 2,711 rows from **2019-10-24 → 2026-12-15**, 25 columns. The header contains the typo `Foorhills BC`.
- **95 dates repeat** (up to **14 rows** on 2026-10-29), and 14 of them have *different* content, for example
  2025-12-16 USJR `" "` → `"Firm Only"`. The repeats are intraday republications.
- 29 gaps, some vendor-side: 2026-11-01 is absent from both this file and the legacy table.
- One row is out of order. The file lags the JSON: on 12-16 the last row was 2026-12-15.

### 5.4 Status, publication, keys

- Always 200 (a static file). No error behaviour was observed or found in legacy logs (30/30 runs complete)
  **[V-DB]**.
- **Published daily at about 14:25 UTC** (08:25 local). `Last-Modified` was `Wed, 16 Dec 2026 14:25:29 GMT`, and
  the page says *"updated daily at 8:30am MDT"* **[V]**.
- It can be **republished intraday** (§5.3), and some days are never published.
- The legacy reads it at 05:07 Central, about 11:07 UTC, which is *before* that day's publication. So it stores
  the **previous day's last version** under that day's `scheduledDate` **[V-DB]**. That is correct only by
  accident of timing.
- **Natural key**: `scheduledDate` for "last version wins". The vendor history shows `scheduledDate` alone is
  **not unique across publications**, so vintages need (`scheduledDate`, `Last-Modified`).
- **History**: the JSON has none. History exists only via `ngtldash.csv` or the legacy table.

---

## 6. Endpoint D — Capability and Historical Flow CSV (legacy #25)

### 6.1 Request and shape

```
GET https://f51561ras5.execute-api.us-west-2.amazonaws.com/production/chart/csv
→ 200 text/csv, Content-Disposition: attachment; filename="NGTL Chart Data 2025_06_16-2027_10_31.csv"
```

- About 262 KB and 2.4 s. There are no parameters.
- It is a **rolling window**: start = **today − 18 months** (2025-06-16 on 2026-12-16), end = **2027-10-31** (the
  same on all 7 staged vintages and live). The window bounds appear only in the filename **[V]**.
- 868 data rows plus a header, **CRLF**, no BOM, ASCII only, **no quoting**. Every line has exactly 27 fields
  **[V]**.

| # | Header (verbatim) | Type / unit | Example |
|---|---|---|---|
| 1 | `Gas Day` | date **`dd-MMM-yy`** (two-digit year) | `16-Jun-25` |
| 2–5 | `USJR Actual Flow (10^3m^3/d)`, `USJR Base Capability (10^3m^3/d)`, `USJR Outage Capability (10^3m^3/d)`, `USJR Impact (10^3m^3/d)` | decimal 10³m³/d, empty = none | `345000.0` |
| 6 | `USJR Outage Description` | text, leading space, `;  `-joined | ` NPS 36 Western Alberta Mainline Extension - Pipeline Maintenance` |
| 7 | `USJR Assumed Heat Value (GJ/10^3m^3)` | decimal GJ/10³m³ | `40.5` |
| 8 | `AB/BC FT-D (TJ/d)` | decimal **TJ/d** (firm contract demand) | `3322.0` |
| 9–12 | `AB/BC Actual Flow` / `Base Capability` / `Outage Capability` / `Impact (10^3m^3/d)` | 10³m³/d | |
| 13 | `AB/BC Outage Description` | text | |
| 14 | `AB/BC Assumed Heat Value (GJ/10^3m^3)` | GJ/10³m³ | `38.5` |
| 15 | `EGAT FT-D (TJ/d)` | TJ/d | `5431.0` |
| 16–19 | `EGAT Actual Flow` / `Base Capability` / `Outage Capability` / `Impact (10^3m^3/d)` | 10³m³/d | |
| 20 | `EGAT Outage Description` | text | ` Didsbury - Compressor Station Maintenance ;  NPS 36 …` |
| 21 | `EGAT Assumed Heat Value (GJ/10^3m^3)` | GJ/10³m³ | `38.5` |
| 22–25 | `OSDA Actual Flow` / `Base Capability` / `Outage Capability` / `Impact (10^3m^3/d)` | 10³m³/d | |
| 26 | `OSDA Outage Description` | text | |
| 27 | `OSDA Assumed Heat Value (GJ/10^3m^3)` | GJ/10³m³ | `39.5` |

USJR and OSDA have **no** FT-D column.

**Number format drifts between vintages.** The same value arrives as `387000` on one day and `387000.0` on
another **[V-DB]**. Compare parsed values, never strings.

**No quoting**: a description containing a comma would shift every later column. None was seen (all 868 lines
have 26 commas) **[V]**, and there is no evidence of how the server would escape one.

### 6.2 Publication and revision (silent if wrong)

- **Actual flow for gas day D appears on D+2.** At 05:07 Central on D+2 the row has an actual flow; at 05:07 on
  D+1 it does not. This held for 6/6 days, 2026-12-09 … 12-14 **[V-DB]**. At 19:25 UTC on 12-16 the latest
  actual was 12-14 **[V]**.
- **Past rows keep changing for up to ~40 days.** Across 550 past gas days (2025-05-01 … 2026-11-01), measured
  from the legacy final table's last real-change time (its MERGE updates only on a value change) **[V-DB]**:

  | Last change after the gas day | Gas days |
  |---|---|
  | ≤ 2 days | 318 |
  | 3–5 | 51 |
  | 6–10 | 59 |
  | 11–20 | 69 |
  | 21–31 | 32 |
  | 32–45 (max **39**) | 21 |

  An example inside staging: gas day 2026-11-11 USJR actual went 363000 → **364000** on 2026-12-15, 34 days later
  **[V-DB]**.
- **Future rows change daily.** 82 of 273 gas days after 2027-01-31 changed within one week of daily vintages,
  as planned outages were rescheduled **[V-DB]**.
- **Rows age out of the window start daily.** One row drops per day (874 → 868 rows over 7 vintages)
  **[V-DB]**. Data older than 18 months exists only in whatever already stored it.

### 6.3 Keys, history, status

- **Natural key: `Gas Day`.** It is unique within the file (868/868) **[V]**. Legacy PK `GasDay` holds a union
  of 618 daily vintages, 2,746 rows **[V-DB]**.
- **Status**:
  - 200 every time, live and 30/30 legacy runs. Error behaviour was not observed.
  - An empty body, or a header that does not match the 27 expected columns, must be treated as malformed
    **[I]**.
- **Deeper history** comes from the app's JSON twin, `GET /production/chart?start=yyyy-MM-dd&end=yyyy-MM-dd`.
  It answered for 2020-05-01 **[V]** and returns
  `data[]{gasDay, historicalGasDay (same day, previous year), areaId, flow, historicalFlow, firmContractEnergy, capabilityVolume}`.
  It has **no outage capability, impact, description or heat value**.
  - areaId 1 ↔ USJR: `capabilityVolume` 401000 matches USJR Base Capability, and `firmContractEnergy` is null.
  - areaId 2 ↔ AB/BC: 90000 and 3322 match.
  - areaIds 3 and 7 are presumably EGAT and OSDA **[I]**.

---

## 7. Legacy implementation (so new tables can feed existing consumers)

### 7.1 Runner behaviour (all four)

**[R]** from `etl-tools\API_Loader\Program.cs`, `API_Info.cs` and `SqlHelper.cs`:
- The runner reads `vendor.API_Info WHERE IsActive = 1` and gates each API by Central local hour:
  `Min_Hour`/`Min_Minute`, `Max_Hour` (NULL → 24), and the `RunHours` list.
- For `APIUrl_Params = 'DAY'`, the dates run from now − `PeriodsBackStart` to now − `PeriodsBackEnd`, **newest
  first**. `APIUrl` is formatted with `APIUrl_Params_DateFormat` (falling back to `DateFormat`). `API_Param`
  (`DateFormat`, default `yyyy-MM-dd`) is the log key.
- With `AllowMultipleReRuns = 1`, `vendor.usp_API_Info_Log_Check` always answers "not in DB", so every run
  re-fetches every date.
- Per date, the flow is: `usp_API_Info_Log_Create` (one `API_Info_Log` row), fetch, `SqlBulkCopy` into the raw
  table (`vendor.API_raw_column_check` **auto-ADDs an `NVARCHAR(150)` column for any unseen field**),
  `usp_API_Info_Log_Complete`, then the parameterless raw proc. The proc walks every `IsComplete = 1 AND
  IsProcessed = 0` log row.
- Runs occur every 10 minutes (`hh:05` … `hh:55`) **[V-DB]**.

### 7.2 Per id

#### #16 — TC Energy Gas Day Summary

| Item | Value |
|---|---|
| `vendor.API_Info` **[V-DB]** | `APIUrl …/gdsr?date={0}`, `APIUrl_Params DAY`, `DateFormat` NULL (→ `yyyy-MM-dd`), `Min_Hour 4`, `Min_Minute` NULL, `Max_Hour` NULL, `RunHours 4,8`, `PeriodsBackStart 10`, `PeriodsBackEnd 1`, `AllowMultipleReRuns 1`, `Frequency DAILY`, `DataType JSON`, raw `staging.TC_Energy_Gas_Day_Summary`, proc `staging.usp_TC_Energy_Gas_Day_Summary_Process` |
| Fetch | `GetData_JSON_3`: deserialises into `TC_Energy_Root` (C# `double`s). Rows are (`Group` ∈ Volume/Eight/Prorated, `Category`, `Value` as C# **`float`** (single precision)). It never checks the HTTP status. |
| Raw proc | Per log row: `ReportDate = TRY_CAST(API_Param AS DATE)`. **`Value × 35.3147`** except `TotalSDAccount`, `TotalOBAAccount`, `ToleranceMin`, `ToleranceMax`. Then MERGE on (`ReportDate`, `Group`, `Category`): insert, or update `Value`/`RecordDate` when changed (`API_Log_Id` not updated). Deletes staging rows older than 1 month. |
| Final table | `vendor.TC_Energy_Gas_Day_Summary`: `Id int IDENTITY`, `API_Log_Id int NN`, `ReportDate date NN` (= **gas day**), `RecordDate datetime NN`, `[Group] varchar(150) NN`, `Category varchar(150) NN`, `Value float NN`. PK clustered (`ReportDate`, `Group`, `Category`, `Id`). **128,133 rows, gas days 2021-11-15 → 2026-12-15, 1,857/1,857 days, 69 rows every day.** Staging: 214,659 rows. |
| Unit stored | **Mcf/d** (10³m³ × 35.3147); TJ; %. |
| Consumers | `vendor.v_TC_Energy_Gas_Day_Summary` → `Id`, `ReportDate`, `Group`, `Category`, `Value`. ⚠ **Joins `vendor.API_Info_Log`** for `ReportDate = TRY_CAST(L.API_Param AS DATE)`. That join is redundant: it equals the table's own `ReportDate` on **128,133/128,133** rows **[V-DB]**. |
| Runs, last 30 d **[V-DB]** | 3,260 runs, 3,110 complete. **150 errors, all `Object reference not set to an instance of an object.`, 5 a day at 04:15–04:55 Central for D-1** (not yet published, §3.4). 59,882 runs since 2024-11-23. |

#### #23 — NGTL GP MMCF

| Item | Value |
|---|---|
| `vendor.API_Info` **[V-DB]** | `APIUrl …/GdsrNGTLImperial{0}.htm`, `APIUrl_Params DAY`, **`DateFormat 'yyyyMMdd HH'`** (log key: so each hour is a new key), `APIUrl_Params_DateFormat 'yyyyMMdd'`, `Min_Hour 5`, `Max_Hour 23`, `RunHours 5,11,17,23`, `PeriodsBackStart 30`, `PeriodsBackEnd 0`, `AllowMultipleReRuns 1`, `DataType HTML`, raw `staging.NGTL_GP_MMCF`, proc `staging.usp_NGTL_GP_MMCF_Process`, `Description 'Gas Day Summary Report'` |
| Fetch | `GetData_HTML_9` (HtmlAgilityPack). It builds four *independent* node lists by CSS class: `td[@class='a109c']/div` (label), `a113c` (Prorated), `a117c` (Extrapolated), `a121c` (08:00), then zips them by index. |
| Raw proc | `ReportDate` = the date part of `API_Param` (= **as-of date**). It excludes labels `Tolerance` and `Tolerance Last Changed`. `CAST(REPLACE(x, ',', '') AS FLOAT)`. MERGE on (`ReportDate`, `VolumeSummary`), updating every column on every match. Deletes processed staging rows older than 1 week (all older than 1 month). |
| Final table | `canada.NGTL_GP_MMCF`: `Id int IDENTITY`, `RecordDate datetime NN`, `API_Log_Id int NN`, `VolumeSummary varchar(150) NN`, `ProratedNOM float NN`, `ExtrapolatedVOL float NN`, `[800NOM] float NN`, `ReportDate date NN`. PK clustered (`ReportDate`, `VolumeSummary`). **59,018 rows, as-of 2019-01-01 → 2026-12-16, 2,906 of 2,907 days** (missing **2023-06-02**). 20 rows a day until 2024-07-01, then 21. Staging: 113,528 rows. |
| Unit stored | MMcf/d at the vendor's 35.301, integer; SD/OBA in TJ. |
| Consumers | `canada.V_NGTL_GP_MMCF` → `Id`, `ReportDate`, `VolumeSummary`, `ProratedNOM`, `ExtrapolatedVOL`, `[800NOM]`. ⚠ **Joins `vendor.API_Info_Log`** to rebuild `ReportDate` from `API_Param`. That join is redundant: it equals the table's own `ReportDate` on **59,018/59,018** rows **[V-DB]**. |
| Runs, last 30 d **[V-DB]** | **22,046 runs** (348,933 since 2025-04-01), 21,914 complete, 504,022 rows staged for about 30 new files. 132 incomplete: 118 placeholder hits with **no error logged**, and 14 `503 (Service Unavailable)`. |

#### #24 — TC Energy NGTL Transport

| Item | Value |
|---|---|
| `vendor.API_Info` **[V-DB]** | `APIUrl …/ngtl-dop-dashboard.json?rn=3076` (no `{0}`; hard-coded cache-buster), `APIUrl_Params DAY`, `PeriodsBackStart 0`, `PeriodsBackEnd 0`, `Min_Hour 5`, `RunHours` NULL, `AllowMultipleReRuns` NULL (so one successful run a day), `DataType JSON`, `Description 'TC Energy NGTL Systems E6M3'`, raw `staging.TC_Energy_NGTL_E6M3`, proc `staging.usp_TC_Energy_NGTL_E6M3_Process` (modified 2026-05-24) |
| Fetch | `GetData_JSON_8`: one row, one string column per top-level property. A non-2xx returns null with no error logged. |
| Raw proc | `CAST(scheduledDate AS DATE)` (not `TRY_`), `TRY_CAST(x AS FLOAT)` for the 24 values. **MERGE … WHEN NOT MATCHED THEN INSERT only**: a date's first row is never updated. Deletes processed staging rows older than 1 week. |
| Final table | `canada.TC_Energy_NGTL_E6M3`: `Id int IDENTITY`, `RecordDate datetime NN`, `API_Log_Id int NN`, `ScheduledDate date NN`, then 24 × `float NULL` (`EgatCGD`, `EgatCGDFT`, `EgatCGDIT`, `EgatNGD`, the same 4 for `FoothillsSk`, `Wgat`, `FoothillsBc`, `Neda`, `Usjr`). PK clustered (`ScheduledDate`). **2,597 rows, 2019-10-24 → 2026-12-15**, 12 gaps (13 days). Older rows were probably bulk-loaded when the feed started; the minimum `RecordDate` is 2025-04-07 15:55 [I]. |
| Consumers | `canada.V_TC_Energy_NGTL_Transport` → `Id`, `ScheduledDate`, then the 24 columns above. No log join. |
| Runs, last 30 d | 30/30 complete, 1 row each. 622 runs since 2025-04-07 **[V-DB]**. |

#### #25 — TC Energy NGTL Outages

| Item | Value |
|---|---|
| `vendor.API_Info` **[V-DB]** | `APIUrl …/production/chart/csv`, `APIUrl_Params DAY`, `PeriodsBack 0..0`, `Min_Hour 5`, `AllowMultipleReRuns` NULL, `DataType CSV`, `Description 'TC Energy NGTL Outages Chart Data'`, raw `staging.TC_Energy_NGTL_Outages` (columns named by the CSV headers verbatim, `nvarchar(500)`), proc `staging.usp_TC_Energy_NGTL_Outages_Process` |
| Fetch | `GetData_CSV_1`: `Split("\r\n")`, then **`Split(',')`** with no quote handling. The header defines the columns. |
| Raw proc | `GasDay = TRY_CAST(NULLIF([Gas Day], '') AS DATE)`. **Every numeric column `/ 28.316846592`** (= ×0.0353147, so 10³m³ → MMcf). MERGE on `GasDay`: insert, or update all columns when any differs (ISNULL-guarded). Deletes processed staging rows older than 1 week. |
| Final table | `canada.TC_Energy_NGTL_Outages`: `Id int IDENTITY`, `RecordDate datetime NN`, `API_Log_Id int NN`, `GasDay date NN`, then 26 columns: `USJRActualFlow`, `USJRBaseCapability`, `USJROutageCapability`, `USJRImpact` (float), `USJROutageDescription nvarchar(500)`, `USJRAssumedHeatValue`, `ABBCFTD`, `ABBCActualFlow` … `ABBCOutageDescription`, `ABBCAssumedHeatValue`, `EGATFTD`, `EGAT…` (same pattern), `OSDAActualFlow` … `OSDAAssumedHeatValue` (all float NULL except the descriptions). PK clustered (`GasDay`). **2,746 rows, 2020-04-25 → 2027-10-31, no gaps.** |
| Consumers | `canada.V_TC_Energy_NGTL_Outages` → `Id`, `GasDay`, then the 26 columns. No log join. |
| Runs, last 30 d | 30/30 complete, about 870 rows each. 618 runs since 2025-04-07 **[V-DB]**. |

**Consumer search.** `sys.sql_modules` in **all 48 online user databases (plus `msdb`)** on `ARMH-OPSDB01` was searched for
`TC_Energy_` and `NGTL_GP_MMCF`. The only hits are the four raw procs and the four views above, all in `Mako`.
Nothing references the views **[V-DB]**. Consumers outside SQL (Excel, Power BI, other servers) are unknown.

### 7.3 Legacy defects (with evidence)

**#16**
- **L16-1, unchecked status.** Every not-yet-published read becomes `NullReferenceException`: 150 in 30 days at
  exactly 5 a day **[V-DB]**.
- **L16-2, fabricated zeros.** The 8 fields absent from `eight`/`prorated` (`FieldReceipts`, `EndDayLinepack`,
  `LinepackRateOfChange`, `LinepackTarget`, `TotalSDAccount`, `TotalOBAAccount`, `ToleranceMin`, `ToleranceMax`)
  default to `0.0` in the C# class and are stored. That is **16 rows a day, 1,857/1,857 days each (29,712 rows),
  all `Value = 0`** **[V-DB]**.
- **L16-3, dropped fields.** `gasDay`, `asofDay`, `toleranceLastChanged`, `linepackChange` and the whole
  `difference` subtree are discarded.
- **L16-4, precision and units.** Values pass through single-precision `float`, then ×35.3147 (Mcf). That
  differs from the vendor's 35.301 and is 1000× the unit of `canada.NGTL_GP_MMCF`. For example, Empress for gas
  day 12-14 is **-4,742,386.34** here and **-4,741** there **[V-DB]**.
- **L16-5, missing history.** Gas days 2021-09-10 … 2021-11-14 are served (old sign convention) but not loaded.

**#23**
- **L23-1, offset date.** `ReportDate` is the as-of date (gas day + 1) with no gas-day column. Joined naively, it
  is one day off from #16 **[V]/[V-DB]**.
- **L23-2, dropped row.** `Total Export Deliveries (Gross)` uses a different CSS class (`a143c`), so it is
  **never stored**. The value is not reproducible from the JSON (§4.2).
- **L23-3, fabricated zeros.** The 9 single-value rows get `ProratedNOM = 0` and `[800NOM] = 0`
  (`CAST('' AS FLOAT) = 0`) on **2,906/2,906 days** **[V-DB]**.
- **L23-4, dropped labels.** `Tolerance` and `Tolerance Last Changed` are filtered out.
- **L23-5, mixed sign convention.** Empress `ExtrapolatedVOL` is positive on every as-of date through
  **2021-11-15**, and negative from **2021-11-16** **[V-DB]**. There is no marker column.
- **L23-6, brittle parser.** It depends on auto-generated CSS classes and an index zip. The 2012 layout yields
  nothing.
- **L23-7, missed placeholders and waste.** Placeholder 200s leave incomplete logs without an error (118 in 30
  days). It re-reads 31 immutable files 6× an hour for 4 hours a day (22,046 runs in 30 days).
- **L23-8, gap.** As-of 2023-06-02 is missing, and the vendor file is a 404 today.

**#24**
- **L24-1, unrestricted stored as zero.** `TRY_CAST(' ' AS FLOAT)` returns **0**, verified on the server. So
  "unrestricted" is stored as **0 capability**: `EgatCGD = 0` on 2,350 of 2,597 rows and `UsjrCGD = 0` on 2,013
  **[V-DB]**. Consumers read a fully open pipe as fully shut.
- **L24-2, annotations lost.** Free-text annotations become NULL. `UsjrCGD`/`UsjrNGD` are NULL on 21 days,
  2025-12-16 … 2026-01-05. The vendor history shows `" Firm Only"` on 2025-12-16 and 12-17 **[V]/[V-DB]**.
- **L24-3, insert-only merge.** A date is never corrected. It captures the previous day's last version only
  because it runs before that day's publication.
- **L24-4, mislabelled area.** `Neda*` columns hold what the vendor labels OSDA.
- **L24-5, brittle date cast.** `CAST(scheduledDate AS DATE)` (not `TRY_`) would abort the whole proc on a bad
  date. A new JSON field would silently become a new `NVARCHAR(150)` staging column that is ignored.

**#25**
- **L25-1, conversion applied to non-volumes.** The `/28.316846592` conversion is applied to **`FT-D (TJ/d)` and
  `Assumed Heat Value (GJ/10^3m^3)`** too. AB/BC FT-D 3322 TJ/d is stored as **117.315…**, and heat value 38.5 as
  **1.3596…** **[V-DB]**. The volume columns are correct MMcf/d.
- **L25-2, unquoted split.** `Split(',')` would misalign every later column if a description ever contained a
  comma.
- **L25-3, window starts at 2025-06-16.** It keeps aged-out rows (correctly), so `canada.TC_Energy_NGTL_Outages`
  is now the only store of gas days before the vendor's 18-month window, back to 2020-04-25.

---

## 8. Coverage checklist

| Feed | Vendor fields | Documented here | Legacy persists |
|---|---|---|---|
| GDSR JSON | 4 strings + 107 numbers | all | 53 real values + 16 fabricated zeros a day; drops 4 strings, `linepackChange`, 53 `difference` numbers |
| GDSR HTML | 9 META + 24 rows × up to 3 + 2 string rows | all | 21 rows (no `Total Export Deliveries`, no tolerance strings), plus 18 fabricated zeros |
| DOP JSON | 25 | all | 25, lossy (L24-1/2) |
| Chart CSV | 27 | all | 27, two families mis-converted (L25-1) |

---

## Open questions

1. **Keep #23 at all?** The JSON (#16) carries every HTML value at 100× finer precision. HTML = round(JSON ×
   35.301/1000) on 191/200 cells. HTML-only content is the pre-2021-09-10 history (back to 2012) and the
   unexplained `Total Export Deliveries (Gross)` row. If kept, the `.csv` sibling parses without CSS classes.
2. **Units for compatibility views.** Store the vendor's units (10³m³, TJ, %) and convert in views? The views
   would then have to reproduce three different factors: #16 = ×35.3147 (Mcf), #23 = the vendor's 35.301 (MMcf),
   #25 = ÷28.3168 (MMcf).
3. **Reproduce legacy defects in the compatibility views or fix them?**
   - #24 blank → 0 (L24-1). Do consumers rely on 0?
   - #25 FT-D and heat value ÷28.3 (L25-1).
   - The fabricated zeros (L16-2, L23-3).
4. **Pre-2021-11-15 sign convention.** Store it as published, flag it, or normalise it?
5. **DOP vintages.** Keep every intraday republication (`Last-Modified`), or only the last per `scheduledDate`
   as the legacy does?
6. **History and the org rule "never duplicate Mako data."** Should the legacy rows be moved into `TCEnergy`
   (#25 before 2025-06-16 exists nowhere else) or left in `Mako` and unioned? The legacy jobs also need to be
   switched off at cutover so the two systems do not load the same data in parallel.
7. **Consumers outside SQL** of the four views (Excel, Power BI, other servers): who are they?
8. **Time-zone data on `ARMH-OPSDB01`.** Does Windows there know about ABT? If not, vendor local stamps need a
   fixed UTC-6 rule from 2026-11-01. In either case, gas days should stay `DATE`.
9. **Out-of-scope siblings.** Are `csv/outages/` (DOP raw data) and `csv/capabilities` wanted? The first is
   probably a better source than the dashboard JSON for #24.

## Implications for design

These are consequences of the findings, not design.

- **GDSR JSON**:
  - Use one unit per gas day, and **assert `data.gasDay` equals the request** (§3.4 clamp).
  - Treat 500 "There isn't enough data" as *not yet* for D ≥ yesterday. Treat 502 as *future/malformed* for
    D ≥ today and as a fault inside 2021-09-10 … D-2.
  - A day is final after D+1 ~16:05 UTC; a floor of SettledAfterDays = 2 is safe. The DLP default of 10 costs 10
    small requests a run. Use `asofDay` as the version token.
  - Parse numbers as decimal; float noise exists.
- **GDSR HTML**:
  - Key on gas day = file date − 1, explicitly.
  - Detect the 200 placeholder (no table, or the "not yet available" text) as *not yet*.
  - A past-date 404 is a permanent hole; a future 404 is not yet.
  - Read by row label, not CSS class.
  - Final after as-of ~16:05 UTC; `If-None-Match` makes re-reads nearly free.
- **DOP JSON**:
  - A snapshot with no date: one read after ~14:30 UTC is enough, plus optional later reads to catch
    republications.
  - Store the raw string, a parsed number, and an "unrestricted" flag. Never collapse `" "` to 0 or drop text.
  - Keep `neda` with its vendor label OSDA documented.
- **Chart CSV**:
  - One request returns everything. Merge the whole window every run and **never delete rows that age out**.
  - Past rows need a hot zone of **≥ 45 days** (max observed lag 39); future rows are always hot.
  - Enforce exactly 27 fields per line and the expected header.
  - Parse `dd-MMM-yy` invariantly. Compare parsed numbers, not strings.
- **Time**:
  - Gas days are dates.
  - Vendor stamps (`asofDay`, `ReportDateTime`) are Alberta local: UTC-7/-6 before 2026-11-01, UTC-6 after.
  - Under the user's standing rule they would land as Central `datetimeoffset(0)` only after correct Alberta →
    UTC conversion.
- **Compatibility views**:
  - Two views must stop joining `vendor.API_Info_Log`. Their date equals the table's own column on 100% of rows.
  - `canada.V_NGTL_GP_MMCF.ReportDate` must keep the **as-of (gas day + 1)** meaning.
  - `vendor.v_TC_Energy_Gas_Day_Summary.ReportDate` is the **gas day**.
- **Request budget**: about 10 + 2 + 1 + 1 requests a run replace about 25,300 legacy fetches a month.
