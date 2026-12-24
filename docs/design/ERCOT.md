# ERCOT loader: design (replaces `API_Loader` rows 12, 13, 14, 22, 27, 28, 29, 30, 32, 42, 44)

Status 2026-12-16: stage 2 (design). Nothing is built or deployed, and the `ERCOT` database does not
exist yet. Vendor and legacy facts come from `docs/apis/ERCOT.md`, cited as "API §n" (its V/R
provenance tags carry over). Every number this design needs that the API doc does not give is listed
in §13 as a fact to verify. Cadences, caps, timeouts and sizes chosen here are labelled as design
settings or estimates, not vendor facts. Nothing is invented.

ERCOT is the sixth and largest module absorbed from `etl-tools\API_Loader`
(`docs/design/ApiLoaderAbsorption.md`). Patterns P1–P9 (`docs/design/Gaslytics.md` §0) are binding.
It reuses Eurostat's R1 (version-token keys) and R2 (composite-cursor merge batching), TCEnergy's R4
(Mako-shaped `arm` views), its in-place/grant-check rules and archive-first, and SoCalGas §9's
scope-filtered merges. It proposes two refinements of its own (R5, R6 in §0).

Through the eleven `API_Info` rows it also retires the ERCOT part of the legacy document relay:
**FileDownloader Link source 1** (`download.FileDownloader_Info` Id 1, queue
`download.v_ERCOT_Documents_Info_Not_Downloaded`) and **ExcelParser rows 7, 8, 9, 41, 43**. The new
module downloads nothing to a share: for the two MIS reports it lists, downloads, parses and merges
itself (§5.6).

**Binding inputs and where each is met**

| Input | Met in |
|---|---|
| A. Mako tables and views keep working, fed by `Mako.DLP.merge_*` after each run | §9. Three steps: `DLP.merge_ercot`, `DLP.merge_ercot_sced`, `DLP.merge_ercot_dam_lmp` (ER1) |
| B. History stays in Mako; nothing copied into `ERCOT` | §5.11. `ERCOT` holds what the loader and its fill read. Mako-only history (ASL 2017-06-29..2023-12-10, DAM LMP and SCED before the fill floor, fuel mix) is never touched |
| C. Corrected values | §9.9 (consumer-visible changes); REAL rounding handled at the views (ER3) |
| **E1.** Prices as published; NP4-196-M / NP4-197-M in their own table, not applied to node prices | §5.8, §8.6 (`arm.PriceCorrection`), §9.1 (new Mako table, ER5). No apply path writes a corrected value into a node-price table |
| **E2.** Both fall-back forecast postings kept, told apart by the archive document name | §3.3, §5.3.4 (fall-back unit reads the archive `_csv` / `_xhr_csv` pair), §8.2 (`PostedRepeatFlag` in every forecast key), §9.5 EH3 (Mako forecast keys) |
| **E3.** Keep Mako history; refill its gaps from the API (data from Dec 2023), e.g. DAM SPP 2024-11-03, 2025-11-02, 2026-11-01 | §5.11 (P4 fill from each report's API start), §9.2 R5 (the merge writes only what differs, so a refill adds gaps without rewriting history), §10 step 9 (the gap list to verify) |
| **E4.** The dashboard is the only fuel-mix source, documented as fragile | §5.7, §14, runbook |
| **E5.** "ERCOT Loader Complete" replaced by platform failure notifications | §5.4 (a DAM day not complete by 17:07 Central fails and emails), §9.5 EH2, ER13 |
| Source per report: API data for #14, #42, #44, #22, #27–30; MIS documents for #12/#13; dashboard for #32 | §5 |
| Conventions: own DB via `001`, `arm`, typed tables, TVP→MERGE on change, `core.Param`, Central `datetimeoffset(0)`, watchdog, dispatcher, outside `EnabledLoaders` until the SQL is deployed | §3, §8, §11 |

---

## 0. Patterns applied

| # | Pattern (Gaslytics §0) | How ERCOT applies it |
|---|---|---|
| P1 | Staged scope mirror | Through Core's `StagedScopeWriter` (`src/DataLoader.Core/Sinks/StagedScopeWriter.cs`), **unchanged**: `IStagedScopeWriterFactory` → one writer per `arm` table, one session per unit, stage per 10,000-row batch, one apply. Two apply families (§7.4): **day mirrors** (ASL, DAM SPP, DAM LMP, annual hub/zone years, corrections) with the shrink guard at `MaxDeleteFraction = 0`, and **vintage upserts** (forecast postings, SCED intervals, fuel-mix intervals) that never tombstone (the TCEnergy DOP precedent). Header values that are not rows (annual DocID and publish time, fuel-mix `lastUpdated` and `monthlyCapacity`) travel as apply scope parameters, so no Core change is needed |
| P2 | One scope object per unit | `ErcotScope` (report, scope kind, bounds) produces the query string, the `_meta.query.parameters` echo assertion, the per-row scope assertion, the expected-row rule (§5.9) and the apply's scope parameters |
| P3 | Request ledger | **Not used** (written deviation). The limit is a rolling 30 requests per minute, not a daily quota (API §1.1). A process-wide pace limiter (ICE precedent) and a run-stop on repeated 429s replace it (§4.2, §6) |
| P4 | Settled-zone fill | Every API report (§5.11): each settled day or posting-day from the report's `FillFrom` without a completed settled key, oldest first, paced per report. The annual MIS reports need no fill: the first run reads all 17 listed years (§5.6) |
| P5 | Database bootstrap | As specified, with Mako's collation `SQL_Latin1_General_CP1_CI_AS` (Gaslytics §12a). The two node-price tables use `DATA_COMPRESSION = PAGE` |
| P6 | Mako merge proc plus deletes | Three procs (§9.2), with R2's composite cursor and two ERCOT refinements (R5). Deletes reach Mako only through an operator-approved tombstone (§7.4) |
| P7 | Mako hotfix checklist | §9.5, per table. Written deviations: REAL columns stay REAL and the views round (ER3); `vendor.ERCOT_DAM_Hourly_LMPs` (250M rows) is changed in place with no new index (ER7); the conduit watermark lives in a cursor table, so no `dlp_last_update` index is built (R5) |
| P8 | Rollback-compatible legacy procs | All eleven legacy processing procs are patched (§9.5), including the five ExcelParser procs and the MIS doc-list raw proc |
| P9 | Shadow comparison | `arm.usp_CompareArmToMako @Date, @TablePair` (`004`), eleven pairs, bounded per day for the two node-price tables (§8.7) |
| R1 | Version-token keys (Eurostat) | Annual hub/zone units are keyed on MIS `DocID` + the `ConstructedName` publish time (§5.6) |
| R2 | Composite-cursor merge batching (Eurostat) | All three merge procs (§9.2): one apply stamps a whole DAM LMP day (≈ 475k rows) with one instant |
| R4 | Mako-shaped `arm` views (TCEnergy) | `arm.vw_Mako_*` (§8.7) hold every arm→Mako rule: `'N'`/`'Y'` flags, `HourEnding` as `TINYINT`, the fuel-mix pivot, `PostedRepeatFlag` |

**Refinements proposed here.**
- **R5. Cursor-table watermark and "write legacy rows only when different".** The house watermark
  `MAX(dlp_last_update)` only advances when every merged row is stamped, which forces a one-time
  re-stamp of every matched legacy row (the Gaslytics rule). For ERCOT that would rewrite most of
  ~500M Mako rows to fill a handful of gap days. Instead, each part persists its composite cursor in
  `Mako.DLP.MergeCursor` in the same transaction as the batch, and a legacy row
  (`dlp_last_update IS NULL`) is updated only when a mapped value differs **in the target's
  type**. Identical legacy rows are never written. DLP rows keep the P6 stamp rule.
- **R6. Archive repair inside a unit.** The API data endpoint can lag a posted document by more than
  10 days (API §4.1). An ASL or forecast unit whose data-endpoint read lacks an expected hour or
  posting older than `RepairAfterMinutes` fetches that document from the API archive in the same
  unit, before staging. The fall-back posting pair (E2) is the always-archive case of the same reader.

**Core impact: none.** The module runs its own streaming `ILoaderPipeline` (Gaslytics, Eurostat and
TCEnergy precedent), because one unit stages up to ≈ 495k rows, units need availability probes at
enumeration, and a unit may switch transport mid-read (R6). The XLSX reader is module-local and
streaming (ICE's `IceXlsx` is internal and loads a DOM, which a 22 MB workbook would make expensive).
CODE_TESTER runs the module tests only (`scoped-test-policy`).

---

## 1. Legacy being replaced (detail in API §6)

Group A (#22, #27–30) is `API_Loader` → raw `NVARCHAR` staging → five processing procs →
`ercot.*`. #32 is the same path from the dashboard. Group B (#12, #13, #14, #42, #44) is a relay:
`API_Loader` writes MIS doc lists into `vendor.ERCOT_Documents_Info_Raw` → raw procs MERGE into
`vendor.ERCOT_Documents_Info` → FileDownloader Link source 1 downloads to
`\\arm.local\data\Assetrisk\Models\ERCOT Reports\` → ExcelParser rows 7, 8, 9, 41, 43 parse the share
into `vendor.ERCOT_*` (API §6.1). All eleven Mako tables and views **stay**, fed by the merge steps.

| Legacy defect (API §6.7, §6.3) | New behaviour |
|---|---|
| D1. 2025 hub/zone 11-02..12-31 missing: `IsNotFound=1` stamps never cleared, the final never queued | Annual units are keyed per DocID and fail (retryable) on any non-zip body; nothing is ever stamped "not found" (§5.6). The first run reads the 2025 finals; the merge fills the 60 days (E3). The P8 patch clears `IsNotFound` on a DocID change, for rollback |
| D2. Every annual file re-downloaded twice a year (`PublishDate` offset flip) | The version token is DocID + the `ConstructedName` wall-clock time. `PublishDate` is stored as text and never parsed as an instant (§3.4) |
| D3. DAM SPP loses every fall-back day (unique index lacks DSTFlag; no XACT_ABORT; marks processed; emails) | `DSTFlag` in every key (§8). EH2 rebuilds the Mako unique index with it. The fill reloads 2024-11-03, 2025-11-02, 2026-11-01 |
| D4. WPP and fuel mix stalled ~6.5 months behind one fall-back PK violation | No legacy loop: one unit per scope, failures isolated. Keys carry the flag or the posting discriminator, so the collision cannot happen (§3) |
| D5. Fall-back postings collapsed (WPP 433→217; LFSA 1,536→768; fuel mix 12 of 24 rows) | E2: the archive pair is loaded as two postings (§5.3.4). Fuel mix keys on the offset-bearing timestamp (§5.7) |
| D6. ASL lacks 2026-10-30 (data endpoint lagged; the 10-day window moved past it) | Settled keys require completeness; R6 repairs from the archive; the fill reloads it |
| D7. 23 SCED intervals lost to non-zip bodies saved as `.zip` | SCED comes from the data endpoint, one request per day (§5.5). The fill reloads the 23 intervals |
| D8. ExcelParser and raw-proc timeouts | Streaming stage + one apply per unit; no share, no parser host |
| D9. No paging, positional column mapping, silent `null` on non-2xx | Columns mapped by `fields[].name`; `_meta.totalRecords` reconciled; full status matrix (§4) |
| D10. Prices `real`; `Fuel_Mix.GenDateTime` loses its offset; storage sub-series and `monthlyCapacity` dropped; SCED append-only with no key | `arm` stores `DECIMAL`; views round REAL exactly (ER3); fuel mix keeps all ten fuels and capacity (§5.7); SCED Mako table rebuilt keyed (ER6) |
| D11. ASL MERGE key lacks DSTFlag | EH1 adds a unique index on `(OperatingDay, HourEnding, DSTFlag)`; the P8 patch MERGEs on it |
| `'ERCOT Loader Complete'` email sent even on failure | E5: replaced by the failure email and the watchdog (ER13) |

---

## 2. Vendor behaviours the design depends on

All [V] unless marked; section numbers are the API doc's.

**API (`api.ercot.com`)**
- Token: POST to the Azure AD B2C token URL whose query string carries username, password and client
  id (all secret); read `id_token`. Data calls send `Authorization: Bearer` plus a subscription-key
  header stored as `Name,Value` (§1.1). Lifetime is documented as 1 hour [R].
- ~30 requests per rolling 60 s: 28 × 200 then 429 at request 29 (t = 33 s); 429 carries
  `Retry-After` 1–2 s and a JSON body. Token requests go to another host and do not count (§1.1).
- Paging: `size` clamps silently to 2,000,000; a page past the end is 400; one page carried 340,614
  rows in 5.3 s (§1.3). Rows are positional arrays in `fields[]` order (§1.4).
- **Both bounds inclusive; a date-only value on a DATETIME filter means 00:00:00**, so a same-day
  date-only window answers 200 with 0 rows (§1.3).
- **NP4-183-CD and NP6-788-CD inject "today" when the date filter is omitted**, visible only in
  `_meta.query.parameters`; NP6-346, NP4-190 and the forecast endpoints return all history (§1.5).
- Reversed and future windows answer 200 with 0 rows; garbage dates, unknown parameters and pages
  past the end answer 400 (§1.5).
- `DATETIME` values are Central wall-clock with no offset; `DSTFlag`/`repeatHourFlag` is true only on
  the second occurrence of the repeated hour (§1.7). `hourEnding` comes as `"01:00"` (NP6-346,
  NP4-190, NP4-183), `"1:00"` (NP3-565/566) or an integer (NP4-742/745) (§1.7).
- The archive (`/archive/{emil}`) lists posted documents with Central wall-clock `postDatetime`
  (milliseconds, no offset) and downloads one as a zip holding the MIS CSV (§1.2).
- Transport timeouts hit all five Group A ids on the same days in 2026 (§1.5).
- **Multi-hour outages look like slow 5xx, not refusals (§13a).** On 2026-12-17 every keyed request
  failed from at most 15:24Z until at least 17:58Z. It answered either 500 with an empty body after
  133–135 s, or 504 (20-byte `text/html` `GatewayTimeout`) or **499** (empty) after ~240 s. The
  request shape made no difference. Meanwhile the B2C token host answered every time, and an
  unauthenticated request got its 401 in 0.5 s. So the gateway cuts at **240 s**, and the fault sits
  behind authentication.
- **The data endpoint can omit a posting that ERCOT published, for days (§13a item 5).** Examples:
  LFSA 2026-12-12 04:30 and LFWZ 2026-12-14 08:30 were missing from 5 and 3 daily reads, while the
  documents were complete on MIS. Mako lacks 141 forecast posting-hours since 2025-01-01.

**Reports**
- ASL (NP6-346-CD): posted once a day at 05:50 CPT for D−1; normally on the data endpoint by 07:05;
  **op-day 2026-10-30 was absent from the data endpoint for ≥ 10 days while its archive document was
  on time**; no revisions seen; archive CSV header differs (`OperDay,HourEnding,NORTH,…,DSTFlag`,
  `MM/dd/yyyy`, `N`/`Y`) (§4.1).
- LFWZ (NP3-565-CD) / LFSA (NP3-566-CD): hourly postings at HH:30 (one exception, 2025-06-15 12:32:00,
  §13a). **Not always on the whole minute:** 608 LFWZ postings of 2023-12-11..2024-03-16 are stamped
  HH:30:01 (one :02); the legacy stored them rounded down to HH:30:00, and `merge_ercot` stopped on
  them at the 2026-12-23 switch until guard 51721 was narrowed (§8.2). 1,536 / 768 rows, delivery days D..D+7; LFSA has no 25th hour; **on the fall-back day two
  postings share `postedDatetime` 01:30 with no discriminator; the archive names them `…_csv` and
  `…_xhr_csv`, and their values differ** (759 of 768 on 2026-11-01); no archive CSV has a posted-time
  column (§4.2, §4.3). **Vintages are immutable** (§13a item 5: 29,184/29,184 values equal, 0 of 382
  postings changed over 2–9 re-reads).
- WPP (NP4-742-CD) / solar (NP4-745-CD): postings ~HH:55 (sometimes :56) with varying seconds;
  **vintages are immutable** (WPP diffed). Row counts: 216, or **215** when the window holds the
  product's absent spring label, or **217** only when the *backward* 48 h hold both HE 02
  occurrences (§5.9, §13a item 6). **The two products label the spring-forward day differently:**
  WPP 1, 2, 4…24 (like ASL, LF and the annual files), solar 1, 3…24 (§3.2). The fall-back 01:55 pair
  shares one second in 2 of 6 cases (WPP 2025 at `01:55:11`, solar 2024 at `01:55:08`). Otherwise the
  CDT posting is the earlier second with 216 rows and the CST one has 217 (§4.4, §4.5, §13a item 4).
- DAM SPP (NP4-190-CD): one posting a day for D+1 at ~12:32 CPT median, latest 16:11; API equals MIS
  27,432/27,432; ~25–27.4k rows (28,250 on 2026-11-01); data from 2023-12-13 (§3.3).
- DAM LMP (NP4-183-CD): ~474.7k rows/day, ~22 MB JSON, ≤ 2 decimals; data from 2023-12-13 (§3.4).
- SCED LMP (NP6-788-CD): ~340k rows/day; irregular SCED runs, 288–298 a day over the last 30 days and
  **278–321** over Mako's history (§13a item 8); repeated-hour timestamps recur with
  `repeatHourFlag`, some identical to the second; readable ~4 min after the run; data from
  2023-12-11T14:35:17 (§3.5).
- Annual hub/zone (NP6-785-ER #12, NP4-180-ER #13): **MIS only**; zip → one xlsx → monthly sheets
  (`Jan`…`Dec` from 2017; `Jan_1`… numbered, and split mid-day in RTM 2012–2016, before; §5.6);
  current year re-published weekly on Sunday ~08:00–08:50 CPT under a new DocID; final on 1 January
  of Y+1; MIS lists only the latest version per year (17 docs, 2010 → current, 243,424,866 bytes);
  weekly versions carry price corrections; 2025 finals still served (§3.1, §3.2, §13a item 12).
- Corrections: daily reports and data endpoints are as-first-published; corrections come in
  NP4-196-M (DAM) and NP4-197-M (RTM), 206,659 and 2,172,791 rows (§3.6). **The lag is not ~2 days
  for RTM:** in July 2026 ERCOT corrected RTM prices of January 2026, up to **187.67 days** late; DAM's
  one event in 180 days was 2.42 days (§13a item 9). `PriceCorrectionTime` is a stamp on the
  publication day, 0.1–6.9 h **after** the document was posted (32 of 32 documents), never before.

**MIS (`www.ercot.com`)**
- **HTTP 200 for every failure**: an unknown reportTypeId gives an empty list, a missing one a
  `ResponseFaultList`, an expired or unknown DocID a 105-byte XML body; maintenance gives 503 or an
  HTML list, clustered on Thursdays ~16:00–18:00 CPT (§2.3).
- **`PublishDate`'s offset is today's, not the one at publication**; `ConstructedName` carries the
  Central wall-clock publish time (§2.4).

**Dashboard (#32):** anonymous JSON, yesterday and today only, timestamp keys with an offset, 10
fuels plus `monthlyCapacity`; no `api.ercot.com` product covers it; a dashboard, not a contract (§5).

---

## 3. Time and labels

### 3.1 Clocks (platform rule)

- `ScheduleClockUtc`, in Central, decides every key token (`run=`, `audit=`) and every hour gate.
- `StartedAtUtc`, in Central, decides "today", every date window, the recent windows' `To` bound,
  and the DAM/ASL deadlines.
- `LoaderRunContext.DateFrom`/`DateTo` are ignored. On-demand runs use the same keys and gates.
- On the Central fall-back day the repeated hour 01 reuses one `yyyyMMddHH` token, so one recent read
  is skipped. That is harmless (TCEnergy §5.1).

### 3.2 Delivery labels are stored as published; instants are derived by a fixed rule

`ErcotTime` is a pure rule function, never a `TimeZoneInfo` lookup for an ambiguous label (the CWG
lesson): US Central since 2007 — standard −06:00, daylight −05:00 from the second Sunday of March
02:00 to the first Sunday of November 02:00. A test asserts it equals Windows' Central zone for every
unambiguous hour 2010–2040.

| Label | Central instant |
|---|---|
| `(date, HE n, flag)` | End of the hour: `date + n h` wall-clock, HE 24 = next day 00:00. Offset −06:00 when the wall-clock is standard time **or the flag is true**; −05:00 otherwise. So fall-back HE 02 N = 02:00−05:00 (07:00Z), HE 02 Y = 02:00−06:00 (08:00Z) |
| SCED `(SCEDTimestamp wall, repeatHourFlag)` | The wall-clock with −06:00 if the flag is true or standard time applies, else −05:00 |
| Posting `(postedDatetime wall, PostedRepeatFlag)` | The same rule, with `PostedRepeatFlag` from the archive (§3.3) |
| A wall-clock **instant** in the spring-forward gap (02:00–02:59 on the second Sunday of March: a SCED time, a posted time, a fuel-mix stamp) | **Refused**: the unit fails |
| An **hour-ending label** on the spring-forward day | HE 02 ends at 02:00 standard time (02:00−06:00) and HE 03 at 03:00 daylight time (03:00−05:00), **so both are 08:00Z**. Each product publishes exactly one of them, and the descriptor declares which one is absent: `SpringAbsentHour` = 3 (ASL, LF, WPP, DAM, annual files; API §1.7) or **2 (solar, NP4-745; §13a item 6)**. A label the product does not publish that day, or both labels in one scope, is **refused**. A test pins both products on the 2026-03-08 fixtures. (The earlier rule "refuse an end in 02:00–02:59" would have refused HE 02, which ASL, LF and WPP publish) |
| A flag set outside the fall-back day's repeated hour | **Refused**: the unit fails |

Keys keep the published labels **with the DST discriminator in every natural key** (§8). The two
node-price tables store labels only (volume); their `arm.vw_*` views expose the instant through
`arm.CentralCalendar` (seeded 2010–2040 by `001`). The ASL, forecast and fuel-mix tables also store
the instant as `DATETIMEOFFSET(0)`.

### 3.3 The fall-back posting pair (E2)

- On the fall-back day F, each forecast report posts hour 01 twice (LF at 01:30, WPP/solar at
  ~01:55). The data endpoint returns both under one wall-clock `postedDatetime` and **cannot** tell
  them apart (API §4.2–§4.5).
- **The archive can**: the first posting's `friendlyName` ends `_csv`, the second's `_xhr_csv`, with
  different docIds (API §4.3, §4.4).
- Rule: `PostedRepeatFlag = 0` for the `_csv` document (CDT, −05:00); `= 1` for the `_xhr_csv`
  document (CST, −06:00). **Guard:** the `_xhr` docId must be greater than the plain docId, else the
  unit fails (it would mean the naming convention is not "second posting"). It held in both pairs
  measured (+11,093 and +12,357), but 10 of the 12 pairs are still unmeasured (§13a item 4).
- The document's posted time is its `postDatetime` truncated to seconds, which equals the data
  `postedDatetime` (48/48 postings, plus the WPP 2025 pair). The inner CSV entry name's `HHmmss` is the
  same value. **Never use the `ConstructedName` time:** it runs 0–1.3 s later.
- Data-endpoint rows whose `postedDatetime` wall-clock lies in [F 01:00:00, F 01:59:59] are **always
  discarded** by every data-endpoint unit; only the fall-back unit (§5.3.4) loads that hour.
- `PostedRepeatFlag` is 0 on every other posting. It is part of every forecast key in `arm` and Mako.

### 3.4 MIS `PublishDate`

- The version time is parsed from `ConstructedName` (`{Prefix}.{8-digit type}.{16-digit DUNS}.{yyyyMMdd}.{HHmmssfff}.{FriendlyName}.zip`),
  a Central wall-clock time, converted by §3.2's rule.
- `PublishDate` is stored verbatim as text. Its wall-clock part is compared with the
  `ConstructedName` time (a warning if they differ by more than 10 s; they differ by ~2 s, API §2.1).
  It is **never** converted to an instant or used as a key or change detector (API §2.4).

### 3.5 Dates and request bounds

- `DATE` filters are sent `yyyy-MM-dd`; `DATETIME` filters always `yyyy-MM-ddTHH:mm:ss` (never
  date-only). The request builder takes each filter's `dataType` from the descriptor and refuses a
  reversed window client-side. A test pins every query string byte for byte.
- `_meta.query.parameters` must equal exactly the **filters** that were sent: the same key set and
  each value string-equal, since filters are echoed verbatim, not normalised. `size`, `page`, `sort` and
  `dir` are never echoed there. Instead, `_meta.pageSize` must equal the sent `size` (clamped at
  2,000,000) and `_meta.currentPage` the page (§13a item 22). An injected parameter (the NP4-183/NP6-788
  "today" default) fails the unit with no retry.
- **No request sends `sort`.** A custom `sort` replaces the whole default composite sort with one
  field, leaving ties unordered (§13a item 22). No reader depends on row order: rows are grouped by key.
- "Today" is the Central date of `StartedAtUtc`.

---

## 4. Status matrices

Quoted vendor text goes through `ErrorTextRedactor`. The token URL, the bearer token and the
subscription key are never logged (§11.2).

### 4.1 Token (B2C)

| Answer | Action |
|---|---|
| 200 with `id_token` | Cache until `exp` − 5 min (from the JWT; 55 min if absent). Lifetime measured 3,600 s (§13a item 10) |
| 200 without `id_token`, 400, 401, 403 | **Stop the run** (credential refused). No retry |
| 408 / 429 / 5xx / timeout | Retry with backoff (3 attempts), then stop the run |

### 4.2 Data endpoint (`/api/public-reports/{emil}/{report}`)

| Answer | Meaning | Action |
|---|---|---|
| 200, `_meta` + `fields` + `data`, echo equal, rows = `totalRecords`, `totalPages ≤ 1` | Data, possibly empty | Per §5.9 (expected rows) |
| 200, echo differs from the request | Injected default or ignored filter | Fail the unit, no retry |
| 200, `totalPages > 1` | Outgrew `size = 2,000,000` (never expected: the largest unit is one DAM LMP day) | Fail the unit, no retry |
| 200, a known field missing, or an unknown field present | Contract change | Fail the unit, no retry (API §8; ER14). `AllowedExtraFields` per report accepts a reviewed addition |
| 200, a row outside the scope (date, posting window) | Filter ignored | Fail the unit, discard the stage |
| 200, rows ≠ `totalRecords`, or a duplicate natural key | Truncated or unstable | Fail the unit, retry next run |
| 200, 0 rows | Legitimate empty **only** where §5.9 allows it | Otherwise fail |
| 200, empty or non-JSON body | Truncated | Transient: retry |
| 400 | Malformed (bad date, unknown parameter, page past the end) | Fail the unit, no retry |
| 401 | Token expired or refused | Refresh the token once and resend; a second 401 **stops the run** |
| 403 | Subscription refused | **Stop the run**, no retry |
| 404 | Wrong path | Fail the report's pipeline, no retry |
| 429 | Rate | Wait `Retry-After` (else 2 s) + jitter, pausing the **shared** limiter; retry. More than `Max429PerRun` (20) in one run **stops the run** (skill check 4a: something else is spending the key) |
| 408 / 500 / 502 / 503 / 504, per-attempt timeout, reset | Transient (the legacy saw same-day 100 s timeouts) | Retry with backoff (Polly, per-attempt timeout, `client.Timeout = Infinite`) |
| **499** (empty body, no content type) after ~240 s; **504** with the 20-byte `text/html` body `GatewayTimeout` after ~240 s; **500** with an empty body after ~134 s | The gateway's own cut during an outage (§2, §13a). Not request shape | Transient, as the row above. The per-attempt timeout (300 s, §11.1) must exceed 240 s, so the vendor's answer arrives before the client cuts (the EIA lesson). Each counts toward the **circuit breaker** below |

**Circuit breaker (`api.ercot.com`, per run).** An outage can last hours, and every attempt in it
costs 2–4 minutes. So **two consecutive slow failures** trip the breaker for the rest of the run. A
slow failure is any 5xx or 499 that arrives at least `SlowFailureSeconds` (60) after sending, or a
per-attempt timeout. Once tripped:
- the units in flight stop retrying and fail;
- no further `api.ercot.com` unit starts, and units not started open no load-log row (as deferral
  does);
- the run fails once, with `ercot;api-circuit-open;run={RunId:N}` (one failure email per run, not
  one per unit);
- MIS and the dashboard pipelines continue (they stayed healthy throughout the 2026-12-17 outage);
- the next run tries again from scratch.

A fast 5xx (under 60 s) is an ordinary transient and is **neutral**: it neither counts nor resets the
streak, so a degraded gateway mixing fast 503s with 240 s 504s still trips the breaker. Only a
non-5xx answer resets the streak. The token mint runs **outside** the per-attempt timeout and the
slow-failure clock, so a hung B2C host is a token failure (§4.1: run stop), never an api.ercot.com
slow failure.

### 4.3 Archive (`/archive/{emil}`)

| Request | Good | Otherwise |
|---|---|---|
| List (`postDatetimeFrom`/`To` with `T` times, `size=1000`) | 200 with `archives[]`; `product.emilId` = the report | Status rows of §4.2. A list with the wrong `emilId` fails the unit |
| Download (`?download={docId}`) | 200 with `Content-Disposition` **and** a body starting `PK`, and exactly one CSV inside | Fail the unit (retry next run). Never recorded as permanently missing |

### 4.4 MIS (`www.ercot.com`; everything is HTTP 200)

| Request | Good | Otherwise |
|---|---|---|
| Doc list `IceDocListJsonWS?reportTypeId=` | JSON with `ListDocsByRptTypeRes.DocumentList`, ≥ 1 document per year from the first listed year to the current year − 1 | `ResponseFaultList` or an **empty list** → fail the report (wrong id: annual lists always hold 17). HTML or 503 → MIS unavailable: the report is skipped this run with a warning, not a failure (maintenance is routine on Thursdays); validator check 5 (§8.7) catches a long outage |
| Download `mirDownload?doclookupId=` | `Content-Disposition` **and** a `PK` body, size = `ContentSize` | The 105-byte XML or any non-zip body → fail the unit (retry next run). **Never** a permanent "not found" (D1) |

### 4.5 Dashboard (`fuel-mix.json`)

| Answer | Action |
|---|---|
| 200 with `lastUpdated`, `monthlyCapacity`, `data` holding ≥ 1 date whose timestamp keys parse **with an offset** and whose fuel objects carry numeric `gen` | Stage |
| 200 with any other shape (a key without an offset, a non-numeric `gen`, no `data`) | Fail the unit (E4: a contract change arrives as 200) |
| `lastUpdated` older than 2 h | Warning; older than 24 h → fail |
| A known fuel missing from an interval | Stored as missing (no row), warning; never 0 (decision C) |
| An unknown fuel | Stored (long table), warning once per run, not mapped to Mako until seeded |
| 403 / 429 | Stop the fuel-mix pipeline for this run |
| 5xx / timeout | Transient: retry |

---

## 5. Work units

### 5.1 Cadence

**Dispatcher cron (Central), two lines (ER10):**
- `7 * * * *`: 24 runs a day. :07 lands after the daily 11:00–11:04:30 UTC host stall (05:00 CST /
  06:00 CDT), after the :55 wind/solar postings, and away from FileDownloader's :47.
- `17,27,37,47,57 12-13 * * *`: the DAM window. DAM SPP and LMP post at ~12:32 median (API §3.3); the
  legacy chain polled every 10 minutes from 12:30. These extra runs find every hourly key already done,
  so they run only the probe-gated DAM tier (§5.4) and the two MIS doc lists, and nothing deferrable.

34 runs a day. A slot whose previous run is still going is an overlap-skip (exit 0).

**Order inside a run** (time-critical first): DAM fresh (SPP, LMP) → SCED recent → forecast recent →
fuel mix → ASL fresh → annual MIS → fall-back units → daily passes (ASL, forecasts, DAM SPP,
corrections) → settled → audit → fill. The last two are deferrable (§5.12).

### 5.2 ASL (NP6-346-CD, legacy #22): operating-day units

| Tier | Op-days | Key | Cadence | 0 rows / incomplete means |
|---|---|---|---|---|
| Fresh | D = today − 1 | `asl;day={yyyyMMdd};fresh` (stable) | Every run from `AslFirstHourCentral` (6) until done; built only when the enumeration probe (`size=1`) shows `totalRecords` = the expected rows, or once the run starts at or after `AslDeadlineHourCentral` (12) | Before the deadline: no unit (logged "not yet"). After: the unit runs and repairs from the archive (R6); missing in both → failure |
| Hot (daily pass) | today − 9 ≤ D ≤ today − 2 | `asl;day={yyyyMMdd};run={yyyyMMdd}` | First run at or after `CorrectionHourCentral` (8) | Repair from the archive (R6); else failure |
| Settled | D = today − 10 | `asl;day={yyyyMMdd}` | Once | as Hot; a settled key completes only on a complete day |
| Fill (P4) | `FillFrom` ≤ D < today − 10 without a completed settled key | `asl;day={yyyyMMdd}` | Deferrable, oldest first | as Hot |

- **Correction horizon 10/10 (the default, no deviation).** No revision was seen (API §4.1), so 10/10
  is generous; it costs ~10 requests a day of ≤ 25 rows and keeps re-reading the lag window that lost
  2026-10-30.
- **Archive repair (R6):** list `postDatetimeFrom=(D+1)T00:00:00&postDatetimeTo=(D+1)T23:59:59`, take
  the one `_csv` document, download, parse `OperDay,HourEnding,NORTH,SOUTH,WEST,HOUSTON,TOTAL,DSTFlag`
  by header name. Rows carry `Source = 'A'` and the docId. If the data endpoint later serves the day,
  the next hot read replaces only differing values (none expected: identical content).

### 5.3 Forecasts (NP3-565-CD #28, NP3-566-CD #27, NP4-742-CD #29, NP4-745-CD #30): posting vintages

Vintages are immutable (WPP and LF verified, §13a item 5), so the apply is an **upsert** (§7.4), and
a posting is applied **only when complete** (§5.9). **Archive repair (R6) is a routine path, not an
edge case.** The data endpoint left two published LF postings out of every read for 3–5 days in one
week, and Mako lacks 141 posting-hours since 2025-01-01. So every tier compares what it read against
the expected posting set (24 a day; 23 on the spring-forward day; 23 + the pair on the fall-back day)
and fetches each gap from the archive. What happens when the archive does not complete it:
- **Short identically in both sources** (the same slots and models in the data endpoint's copy and the
  archive document): applied **as published**, with a `PUBLISHED SHORT` warning. An archive document never
  changes, so two copies that agree are ERCOT's final publication. First seen on the first live run
  (2026-12-18): WPP and solar 2026-12-12 08:55 each had 215 of 216 rows, the window ending an hour
  early, in both sources and in the legacy's Mako copy. That was 1 of 44 days for that hour.
- **Missing from both, or the two disagree** (one may still be loading): the unit fails and retries
  every run, until the posting is listed in `KnownVendorGaps` (§11.1) with its observed row count. Then
  it is applied as served and the unit completes.

Units:

#### 5.3.1 Recent (freshness)

- **Key** `{r};recent;run={yyyyMMddHH}`, one per report per run.
- **Window** `postedDatetimeFrom = (StartedAt hour − RecentHours):00:00`,
  `postedDatetimeTo = StartedAt (Central wall-clock, seconds)`; `RecentHours` = 3 (design setting;
  §13 item 7 measures the publication lag). It may cross midnight.
- Complete postings are staged; an incomplete posting (still loading at the vendor) is skipped with a
  note and picked up by the next run or the daily pass. A posting older than `RepairAfterMinutes`
  (120) that is still missing or incomplete is repaired from the archive (R6).
- 0 rows is a success (overnight windows are never empty in practice, so the validator, not the unit,
  watches for a missing posting).

#### 5.3.2 Daily correction pass and settled zone (skill "hourly-cadence" pattern)

| Tier | Posting days | Key | Cadence |
|---|---|---|---|
| Hot | today − 9 ≤ D ≤ today − 1 | `{r};postday={yyyyMMdd};run={yyyyMMdd}` | First run at or after `CorrectionHourCentral` (8) |
| Settled | D = today − 10 | `{r};postday={yyyyMMdd}` | Once |
| Fill (P4) | `FillFrom` ≤ D < today − 10 without a completed settled key | `{r};postday={yyyyMMdd}` | Deferrable, oldest first |

- **Scope:** `postedDatetimeFrom = DT00:00:00`, `To = DT23:59:59`, minus F's hour 01 on a fall-back day
  (§3.3). One request: at most 36,864 rows / ~5.5 MB (API §4.2).
- **Every expected posting must be present and complete** (24 a day; 23 on spring-forward; 23 from the
  data endpoint on F, plus the archive pair). A missing posting is repaired from the archive (R6); a
  posting missing in both fails the unit.
- **Correction horizon 10/10 (default).** It costs ~40 small requests a day and measures LF
  immutability for free: `Updated > 0` on a hot unit is logged as a warning ("vintage changed").

#### 5.3.3 No overlap inside a run

The recent window's `From` is clamped to start after the end of the newest posting-day scope built in
the same run. `CorrectionHourCentral` ≥ `RecentHours` makes the clamp a no-op in practice. A test pins
that no two units of one run share a posting.

#### 5.3.4 Fall-back unit (E2)

- **Key** `{r};fallback={yyyyMMdd}` (stable), one per report per fall-back day F in
  [`FillFrom`, today], built from F 03:00 Central onward until done (not deferrable on F itself).
- **Read:** archive list `postDatetimeFrom=FT01:00:00&postDatetimeTo=FT01:59:59`; keep documents whose
  `friendlyName` ends `_csv`. **Exactly two** are required: one `…_csv`, one `…_xhr_csv` (§3.3 guard).
  Download both. Parse each CSV by **its own header names**, per report (§13a item 4). They differ
  from the API's field names (`SYSTEM_WIDE_GEN`, not `genSystemWide`); NP4-742 is upper snake case
  while NP4-745's region suffixes are mixed case (`GEN_CenterWest`); dates are `MM/dd/yyyy` and flags
  `N`/`Y`. A descriptor maps each archive header to its `arm` column, and a test pins all four.
- **Posted time:** the document's `postDatetime`, truncated to seconds, as the wall-clock (§3.3); the
  flag from the name. **The archive pair alone defines the two postings.** The unit does not match
  archive documents to data-endpoint postings. That is impossible when both CDT and CST postings carry
  the same second (2 of 6 measured cases), and the data endpoint's rows in that hour are discarded
  anyway (§3.3).
- **Completeness:** each document is one complete posting (§5.9).
- **History:** the fill builds these units for 2024-11-03, 2025-11-02 and 2026-11-01 (E3), provided
  the archive still lists them (§13 item 21).

### 5.4 DAM SPP (NP4-190-CD, #14) and DAM LMP (NP4-183-CD, #42): delivery-day units

**Enumeration probe** (each run from `DamFirstHourCentral` 12 until D+1 is done): `GET
…?deliveryDateFrom=D+1&deliveryDateTo=D+1&size=1` → `_meta.totalRecords`. 0 → no unit ("not yet
published"), unless the run starts at or after `DamDeadlineHourCentral` (17), when the unit is built
anyway and fails on 0 rows: **this failure email is what replaces the legacy completion email (E5)**.
A positive count becomes the unit's expected `totalRecords`.

| Report | Tier | Delivery days | Key |
|---|---|---|---|
| DAM SPP | Fresh (probe-gated) | D = today + 1 | `dam-spp;day={yyyyMMdd};fresh` (stable) |
| DAM SPP | Hot (daily pass at `CorrectionHourCentral`) | today − 9 ≤ D ≤ today | `dam-spp;day={yyyyMMdd};run={yyyyMMdd}` |
| DAM SPP | Settled / Fill | D = today − 10 / `FillFrom` ≤ D < today − 10 | `dam-spp;day={yyyyMMdd}` |
| DAM LMP | First complete read (probe-gated) = settled | D = today + 1 | `dam-lmp;day={yyyyMMdd}` |
| DAM LMP | Fill | `FillFrom` ≤ D ≤ today, no completed key | `dam-lmp;day={yyyyMMdd}` |
| DAM LMP | Audit (weekly, `AuditDayOfWeek` Saturday, first run ≥ `AuditHourCentral` 3) | today − `DamLmpAuditDays` (3) < D ≤ today | `dam-lmp;day={yyyyMMdd};audit={yyyyMMdd}` |

- **One request per day**, `size=2000000`, with **no `sort`**: the default sort
  (`deliveryDate: DESC, hourEnding: ASC, busName: ASC`, or `settlementPoint` for SPP) is the order the
  data arrives in, and nothing depends on it (§3.5). DAM LMP is ~22 MB and is parsed streaming (§7.2).
- **DAM SPP keeps 10/10** (cheap: ~1.3 MB a day).
- **DAM LMP deviates (written, ER11):** it is as-first-published by definition (corrections are a
  separate product, E1; 381 archive documents for 381 days, no re-post, API §3.3), and 10/10 would
  re-read ~220 MB a day. A day settles on its first complete read. The weekly audit re-reads the last 3
  days; `Updated > 0` there is logged as a warning and is the evidence for keeping or widening it.
  Lag (the ASL lesson) is covered because only a complete read completes the key.
- **Completeness (§5.9)** includes a point-count guard against a partially ingested day.

### 5.5 SCED LMP (NP6-788-CD, #44): recent window plus day units

| Tier | Scope | Key | Cadence |
|---|---|---|---|
| Recent | `SCEDTimestampFrom = (StartedAt hour − ScedRecentHours 3):00:00`, `To = StartedAt` | `sced;recent;run={yyyyMMddHH}` | Every run (first of the hour) |
| Day (settles on complete) | D ≤ today − 1 | `sced;day={yyyyMMdd}` | From `ScedSettleHourCentral` (4) for D = today − 1; fill for older days |
| Audit | today − `ScedAuditDays` − 1 ≤ D ≤ today − 2 (yesterday is never audited: its own first read at 04:07 settles it) | `sced;day={yyyyMMdd};audit={yyyyMMdd}` | Weekly. A day whose first read is still pending (a unit for it in this run, or not done in the history) is not audited; the same rule applies to the DAM LMP audit |

- **Upsert apply** (SCED intervals are vintages: never withdrawn, never re-stated on this product).
  The recent window keeps Mako as fresh as the legacy's hourly 07–18 relay, and fresher overnight.
- **Day units** re-read the whole day in one request (~340k rows, ~16.7 MB, API §3.5) to prove
  completeness (§5.9) and repair any interval the recent windows missed. **Deviation (ER11):** the day
  settles on its first complete read, for the same reason as DAM LMP. The recent clamp of §5.3.3
  applies (a day unit for today − 1 is built only from 04:07, when the 3-hour window no longer reaches
  yesterday).
- `_retry_` MIS documents do not matter: the data endpoint keys on the SCED time (API §3.5).

### 5.6 Annual hub/zone prices (#12 NP6-785-ER, #13 NP4-180-ER): MIS document units (R1)

- **Enumeration:** one MIS doc list per report per run (13061, 13060). It is not a unit; a malformed
  list fails as `{r};list-failed;run={RunId:N}` (Eurostat precedent); an unavailable MIS skips the
  report (§4.4).
- **One unit per listed document whose key is not done:**
  `{rtm|dam}-hubzone;year={Y};doc={DocID};pub={yyyyMMddHHmmssfff}` (DocID and the `ConstructedName`
  time, R1). Y comes from `FriendlyName` `<PREFIX>_<year>` and must equal the year of every row.
- **What this picks up:** every weekly current-year republication (new DocID), the 1 January final of
  the previous year, and, on the first run, all 17 listed years. No date window, no hot zone: a year
  changes only when ERCOT publishes a new document.
- **Read:** download (§4.4) → unzip → exactly one `.xlsx` → stream every sheet whose name matches
  `^(Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)(_\d+)?$`, in workbook order, **as one row
  stream** (§7.3). Any other sheet name fails the unit. The variants, all 34 files measured (§13a
  item 12):
  - 2010 has one sheet, `Dec_1`;
  - 2011–2016 have `Jan_1`…`Dec_12`;
  - RTM 2012–2016 have 18–19 sheets, because a 31-day month is **split across two sheets at a row
    limit, mid-day and even mid-interval**;
  - 2017 onward have `Jan`…`Dec`.

  So a sheet boundary is never a day boundary. Each sheet holds only rows of the month its name
  starts with; a row from another month fails the unit.
- **Header** row of every sheet must match exactly. It is identical in every sheet of every year:
  - RTM: `Delivery Date, Delivery Hour, Delivery Interval, Repeated Hour Flag, Settlement Point Name,
    Settlement Point Type, Settlement Point Price`;
  - DAM: `Delivery Date, Hour Ending, Repeated Hour Flag, Settlement Point, Settlement Point Price`.

  (API §3.1, §3.2.)
- **Stray trailer row.** RTM 2011–2021 each end one October sheet with a non-data row. Its
  `Delivery Date` cell is an Excel serial number (the file's publication date), it has a small integer
  in column D and a time fraction in F, and every other cell is empty. Such a row is skipped and
  counted in a warning **only** if all three hold: the date cell is not `MM/dd/yyyy` text, the point
  name is empty, and the price is empty. Any other malformed row fails the unit, as §7.3 requires.
- **Float noise.** Only the two 2010 files carry prices like `34.700000000000003`. An annual-file price
  within 1e-9 of a 2-dp value is rounded to it. Any other price with more than 2 dp still fails (§7.3).
- **Scope:** the whole year Y. The apply mirrors Y (day-mirror family, guard 0), so the weekly
  corrections update in place and nothing is ever tombstoned by a republication.
- **Version order:** the apply refuses (THROW 51605) a DocID lower than the one already applied for Y,
  so an out-of-order list can never roll a year back.
- **Volume:** RTM 2025 is 13,969,454 bytes zipped / 805,920 rows; DAM 2,050,483 bytes / 131,400 rows
  (API §3.1, §3.2). The first run is ~34 downloads (estimate: ≈ 250 MB, §13 item 12).
- The legacy share, the `vendor.ERCOT_Documents_Info` queue and FileDownloader are not used (API §8).

### 5.7 Fuel mix dashboard (#32, E4)

- **Key** `fuelmix;run={yyyyMMddHH}`: every run (first of the hour). The dashboard serves only ~2
  days (API §5), so hourly reads leave no gap longer than an hour; the legacy read at 05, 11, 17, 23.
- **Scope:** the intervals present in the body; upsert apply, never tombstones. Values are final when
  first published (§13a item 15: two reads an hour apart agree on all 401 shared intervals, including
  one read a minute after its stamp). A later differing value would still be updated and logged as
  "vintage changed".
- **Rows:** long format, one per `(GenDateTime, Fuel)`, all 10 fuels (the legacy dropped
  `Power Storage Charging`/`Discharging`). `GenDateTime` is the dashboard's timestamp key **stored
  verbatim** with its offset, as Central `DATETIMEOFFSET(0)`. The offset makes fall-back intervals
  distinct. **It is not called a start or an end, and no "true" interval is derived from it.**
  Mako's stamps match GridStatusIO's interval END until 2026-08-27 16:00 CT and its interval START
  after that, with no break in Mako's own key sequence. The sources cannot say which side changed
  (§13a item 15). Backfill and live rows use one convention, so no history is shifted.
- **`monthlyCapacity`** goes to `arm.FuelMixMonthlyCapacity` for the Central month of `lastUpdated`,
  passed to the apply as an `NVARCHAR(MAX)` JSON scope parameter (no Core change).
- **Fragility (E4):** shape checks of §4.5; validator check 6 (§8.7) reports any missing 5-minute
  interval in the last 36 h. A missed day is unrecoverable from this source (2025-11-22, API §6.7).

### 5.8 Price corrections (E1)

- **Endpoints (ER5, default):** NP4-196-M `dam_price_corrections_spp` and `_eblmp`; NP4-197-M
  `rtm_price_corrections_spp` and `_splmp`. These correct what this module stores (DAM SPP, DAM LMP,
  SCED LMP) and what the annual RTM file already absorbed. `_mcpc` and RTM `_eblmp` are not loaded
  (no matching product here); adding one is a descriptor entry.
- **Window on `priceCorrectionTime`, never on the delivery date (§13a item 9).** No delivery-date
  window is safe. RTM corrections reached back **187.67 days** in July 2026, and the next event can
  reach further. A correction's own time, by contrast, is the day it is published: in 32 of 32
  documents it was stamped 0.1–6.9 h *after* posting, on the same day. So the axis is the correction
  time, with the **default 10/10 horizon** (no deviation):

  | Tier | Correction days | Key | Request |
  |---|---|---|---|
  | Hot (daily pass at `CorrectionHourCentral`) | today − 9 ≤ C ≤ today + 1 | `corr;ep={e};run={yyyyMMdd}` | One: `priceCorrectionTimeFrom = (today − 9)T00:00:00`, `To = (today + 1)T23:59:59`. The `To` bound reaches past now, because the stamp follows posting by up to ~7 h |
  | Settled | the correction month whose last day < today − 10 | `corr;ep={e};cmonth={yyyyMM}` | One per month |
  | Fill (P4) | from the endpoint's first correction month | `corr;ep={e};cmonth={yyyyMM}` | Deferrable, oldest first |

  - The fill starts at `firstRun` (DAM 2011-04, RTM 2012-04; §13a item 9). That is ~730 monthly
    requests for the four endpoints, mostly empty.
  - A month unit with `totalPages > 1` fails as everywhere (§4.2). One measured event was 1.26M rows,
    so a month is still far below 2,000,000.
  - ⚠ The API's range flag on `priceCorrectionTime` is **confirmed for `_spp` (DAM and RTM) only**.
    `_eblmp` and `_splmp` are queued probes. If either lacks it, that endpoint falls back to a daily
    delivery-date window of `CorrectionsFallbackDaysBack` (200) and says so in its descriptor.
- **Scope:** the correction-time range. Mirror apply with guard 0, scoped on `PriceCorrectionWall`, so
  a correction is never tombstoned by a read of a different window. 0 rows in a window is a
  legitimate empty read (corrections are rare).
- **Two shapes (§8.6):**
  - Three endpoints are delivery-labelled: DAM `spp` `(DeliveryDate, DeliveryHour, SettlementPoint,
    DSTFlag)`, DAM `eblmp` `(…, ElectricBusName, DSTFlag)`, and RTM `spp` `(…, DeliveryInterval,
    SettlementPointName, SettlementPointType, DSTFlag)`.
  - **RTM `splmp` has no delivery date.** It is keyed on `(SCEDTimestamp, SettlementPoint, DSTFlag)`,
    where `DSTFlag` is SCED LMP's repeated-hour flag.

  Each key was unique **without** the correction time over 180 days (1.97M rows). `PriceCorrectionWall`
  stays in the key anyway, until an all-history pull shows no price is ever corrected twice: a second
  correction must not overwrite the first.
- **One event, several files.** DAM EBLMP published one event as 5 files, 08:46–09:10. On the API it is
  one set, and the apply is idempotent per `(key, PriceCorrectionWall)`.
- **Labels are checked per endpoint.**
  - `arm.usp_Apply_PriceCorrection` accepts only `dam_price_corrections_spp`, `dam_price_corrections_eblmp`
    and `rtm_price_corrections_spp` (51600 otherwise).
  - DAM rows carry `DeliveryInterval` 0 and `PointType` `''`; RTM `spp` rows carry interval 1–4 and a
    type (51602).
  - `splmp` goes only to `arm.usp_Apply_ScedPriceCorrection`.
- **Never applied** to node prices (E1). The Mako tables are separate (§9.1).

### 5.9 Completeness: when a scope is "complete" (expected rows)

`slots(D)` = 24, 23 on the spring-forward day, 25 on the fall-back day, from `arm.CentralCalendar`.

| Report | Complete when | 0 rows means |
|---|---|---|
| ASL day | exactly `slots(D)` rows, one per `(HE, DSTFlag)` | fail (settled/hot) or "not yet" (fresh, before 12) |
| LFWZ posting | for each model present: every slot of delivery days D..D+7 (D = posting date), 8 models with exactly one `inUseFlag = true` model **in every slot**. ERCOT picks the model per delivery day, so one posting can use X on some days and M on others: all 216,408 slots of 1,127 Mako postings (2026-11-01..12-17) had exactly one, while 260 of those postings used two or more models; a change of the model set vs the previous posting is a warning | — |
| LFSA posting | as LFWZ, but **24** slots on the fall-back day (no 25th hour, API §4.3), 4 models, no `inUseFlag` | — |
| WPP / solar posting | one row per slot, contiguous **in the product's own label sequence** (§3.2), from (posting date − 2, posting HE). Expected count (§13a item 6): **215** when the label range contains the product's absent spring label (WPP HE 03, solar HE 02); **217** only when the posting's *backward* part holds both HE 02 N and HE 02 Y of the fall-back day F (postings F 01:55 CST … F+2 00:55); **216** otherwise, including postings whose forward part covers the whole 25-hour day. A hole in the range (e.g. WPP 2026-03-10 21:55, 187 rows) is incomplete → archive repair → applied as published if the archive holds the same slots (§5.3), else `KnownVendorGaps` | — |
| Posting day | every expected posting (24 / 23 / 23 + archive pair) complete | fail |
| DAM SPP / LMP day | rows = probe `totalRecords` = read `totalRecords`; every point has `slots(D)` rows; point count within ±5% of the trailing 7-complete-day median | fresh before 17:00: no unit; else fail |
| SCED day | rows = `totalRecords`; each SCED timestamp has the day's modal point count ±1% (never an exact match: counts step mid-day, e.g. 2026-09-02 13:25, 1,118 → 1,123); no gap > `ScedMaxGapMinutes` (15) between consecutive instants; first within 15 min of 00:00, last within 15 min of 24:00. No cap on runs per day (278–321 measured). A day listed in `KnownVendorGaps` with its gap passes with a warning (§13a item 8) | fail |
| Annual year | every day from the file's first date to its last is present; every day rectangular over **that day's own point/type set** (each point/type has all its slots), which may differ from the neighbouring days only by additions (`LZEW` from 2012-02-24, `HB_PAN` from RTM 2019-04-05 / DAM 2019-04-06; §13a item 12); final (published in Y+1) ends 12-31; a current-year file ends ≥ publish date − 8 days. A listed vendor gap (RTM 2013-11-03 HE 2 interval 1 `N`, all 22 point/types absent at the source) passes with a warning | fail |
| Corrections window | none (rare data) | success |

### 5.10 Correction horizon (skill check 0)

| Report | Horizon | Written reason |
|---|---|---|
| ASL, forecasts, DAM SPP | **10/10 explicit** (default) | — |
| DAM LMP, SCED | First complete read settles; weekly audit 3 / 2 days | **Deviation (ER11):** as-first-published products (corrections are separate, E1), ~22 MB and ~17 MB a day; 10/10 would re-read ~390 MB a day of immutable data. Lag is covered by the completeness rule |
| Annual hub/zone | DocID tokens (R1), no window | **Deviation:** the vendor republishes the whole year as a new document; a date window cannot express that |
| Fuel mix | Every read covers all the dashboard serves | **Deviation:** two days of history only |
| Corrections | **10/10 explicit** (default), on the **correction-time** axis | — (the delivery-date window and its 45-day floor are gone: the measured lag reaches 187.67 days, so no delivery window is safe; §5.8) |

Both `DaysBack` and `SettledAfterDays` are loader-level settings with class defaults 10 and explicit
`10` entries in `appsettings.json`; descriptor floors apply as `max(setting, floor)`; a test pins all.

### 5.11 Backfill (E3, decision B)

The fill (P4) reads, oldest first, every settled scope from `FillFrom` that has no completed settled
key. The completed keys are read once per run from `core.LoadLog` (`ErcotLoadHistory`, the
`EiaLoadHistory` precedent); if that read fails, no fill units are built.

| Report | `FillFrom` default | Reason | Units (estimate) |
|---|---|---|---|
| ASL | 2023-12-11 | Data-endpoint start (API §4.1). Mako holds 2017-06-29 onward; its gaps since the start are 2026-10-30 and 2024-11-03's CDT HE 2 (§13a) | ~1,090 |
| LFWZ / LFSA / WPP / solar | 2023-12-11 | Data-endpoint start. Mako lacks the fall-back postings (D5) **and 141 posting-hours since 2025-01-01** (LFSA 37, LFWZ 38, WPP 26, solar 40; clustered on 2026-05-01..22 and 2026-10-29..31; 2023-12..2024 not censused; §13a). Each is refilled from the data endpoint, or from the archive (R6) where the endpoint still omits it | ~1,090 each, plus 3 fall-back units each, plus the archive repairs |
| DAM SPP | 2023-12-13 | Data-endpoint start. Mako starts 2024-05-13, and lacks the three fall-back days (D3) | ~1,100 |
| DAM LMP | **2025-06-18** (Mako's first day) | **ER2:** filling from 2023-12-13 would add ~262M rows to both `arm` and Mako (≈ 553 days × 474.7k, estimate) | ~550 |
| SCED | **2025-08-01** (Mako's first day, and complete: 320 runs × 1,034 points, 00:00:12–23:55:11; §13a item 20) | **ER2:** the 23 lost intervals (2025-10-29..2026-09-13) and the 8 missing repeated-hour runs are inside; earlier days would add ~200M rows (estimate) | ~503 |
| Corrections | each endpoint's first correction month (DAM 2011-04, RTM 2012-04) | §5.8, on the correction-time axis | ~730 (4 endpoints × ~180 months) |
| Annual | all listed years (2010 →) | 17 documents per report | 34 |

- **How gap refills reach Mako:** through the merge, which inserts the keys Mako lacks and updates
  only legacy rows whose value differs (R5, §9.2). History that matches is never rewritten.
- Known refills the merge must produce (verified in §10 step 9; census §13a):
  - hub/zone 2025-11-02..12-31;
  - DAM SPP 2024-11-03, 2025-11-02, 2026-11-01 and 2023-12-13..2024-05-12 (no partial day found);
  - ASL 2026-10-30 and **2024-11-03 HE 2 `DSTFlag = 0`**;
  - the 23 SCED intervals and **the 4 repeated-hour SCED runs on each of 2025-11-02 and 2026-11-01**
    (8 runs, ~8.7k rows);
  - the second fall-back postings of 2024–2026 for all four forecasts;
  - **the 141 forecast posting-hours** listed in `scratchpad\probes\ERCOT\verify\B_gaps_forecasts.csv`,
    to be copied into the runbook's check list.
  - DAM LMP has no gap (548/548 days).
- **SCED days with a gap over 15 minutes in Mako** (10 days, e.g. 2026-01-08 65 min, 2025-10-08
  44.5 min, and three 10:30 → 10:47 gaps) are read once from the API **before** the fill (§13a
  item 8). If the vendor has the same gap, the day goes into `KnownVendorGaps`, or its fill unit would
  fail on every run.
- **Not refillable** (the dashboard serves ~2 days):
  - fuel mix 2025-11-21 17:05 → 2025-11-23 00:00;
  - 32 ordinary days missing 1–7 intervals;
  - 2025-03-01..04-27's missing 00:00 rows (57 days);
  - the 2026-11-01 01:xx/02:00 intervals.

  ASL before 2023-12-11 is Mako's, and its seven fall-back days 2017–2023 lack the second HE 2: a
  legacy gap before the data endpoint's start, left as is.
- Lowering `FillFrom` later (ER2) is a config release: P4 picks up the older days on its own.

### 5.12 Ordering, concurrency, deferral, run stop

- **Pipelines** run per report; a report's failure does not stop the others. A run stop (§4) does,
  and units not yet started open no load-log row. The `api.ercot.com` circuit breaker (§4.2) stops
  only the API reports; MIS and the dashboard carry on.
- **`MaxConcurrentWorkUnits` = 2** (design setting): HTTP is bounded by the limiter; the large applies
  are database-bound.
- **Deferrable** = fill and audit. A deferrable unit is not started once the run has lasted
  `RunSoftCapMinutes` (30), or in a run starting in `FillBlackoutHoursCentral` [11, 12, 13] (the DAM
  window must not overlap-skip behind a fill), or beyond `FillMaxUnitsPerRun` per report (forecasts
  40, ASL 40, DAM SPP 40, DAM LMP 4, SCED 4, corrections 24; design settings). A unit that started
  always finishes.
- Pacing estimate for the first fill: ~21 non-blackout runs a day → forecasts and DAM SPP in ~2 days,
  DAM LMP and SCED in ~6–7 days (durations are §13 item 17).

---

## 6. Request budget (≈ 30 requests per rolling minute on `api.ercot.com`, one key)

The limiter paces every `api.ercot.com` request, retries included, at `RequestsPerMinute` = 24
(design setting: 80% of the observed limit, leaving room for the legacy during the shadow). Token
calls, MIS and the dashboard are other hosts and are not counted (API §1.1).

| Work (`api.ercot.com`) | Requests/day |
|---|---:|
| Forecast recent: 4 reports × 24 hourly runs | 96 |
| Forecast daily pass 4 × 9 + settled 4 × 1 | 40 |
| ASL fresh probes (~1–3) + fresh + hot 8 + settled 1 | ~12 |
| DAM probes (2 reports × ~4 slots until published) + SPP fresh 1 + SPP hot 10 + SPP settled 1 + LMP 1 | ~21 |
| SCED recent 24 + day 1 | 25 |
| Corrections daily pass (4 endpoints) | 4 |
| Archive repairs (R6), fall-back units | ~0–4 (a list + a download per missing posting; measured ~1–2 a week, §13a item 5) |
| **Steady state** | **≈ 200**, ≤ ~70 in the busiest run (08:07) ≈ 3 min of pacing |
| Weekly audit (DAM LMP 3 + SCED 2) | 5 / week |
| **Fill (one-off)** | ≈ 4,400 forecasts + ~300 archive repairs + 1,100 DAM SPP + 1,090 ASL + 550 DAM LMP + 503 SCED + ~730 corrections ≈ **8,700**, ≤ ~210 per run |
| Legacy during the shadow (ids 22, 27–30: one request each a day, API §6.2) | 5 |

- **Peak run during the fill:** ≤ ~270 requests ≈ 11 min of pacing, inside the 30-minute soft cap.
- **Other holders of the key** are unknown (§13 item 10, an owner question). The 429 run-stop (§4.2)
  is the guard if something else spends it. 0 × 429 was seen in 14 paced probes (§13a).
- **Outage cost.** Without the circuit breaker, an outage would cost 2–4 minutes per attempt, × 4
  attempts × every unit. With it, a run spends at most ~2 slow attempts per concurrent unit (≈ 8 min)
  before the API reports defer to the next run (§4.2).
- **MIS:** 2 doc lists per run (68 a day) + ~2 downloads a week (34 on the first run), serial,
  `MisMinIntervalMs` 1,000. **Dashboard:** 24 a day (171 KB each).

---

## 7. Pipeline and sinks

### 7.1 Composition (`src/DataLoader.ERCOT`)

| Piece | Role | Precedent |
|---|---|---|
| `ErcotModule` | `ILoaderModule`. Three named HttpClients: `api` (token handler → limiter → Polly retry with a 429-aware wait wrapping a per-attempt timeout), `mis` and `dashboard` (Polly, per-attempt timeout, `MisMinIntervalMs`). All: `RemoveAllLoggers()`, `AllowAutoRedirect = false`, `client.Timeout = Infinite`, `User-Agent` from settings | ICE limiter, Gaslytics, EIA timeout lesson |
| `ErcotTokenProvider` | B2C POST, `id_token` cache, single-flight refresh on 401 | NUCORE/IIR JWT handling |
| `ErcotReports` | Descriptors: EMIL, path, fields (name, `dataType`, CLR/SQL type, scale, key role), `hourEnding` format, sort, archive CSV headers, completeness rule, floors | NUCORE / Hyperion |
| `ErcotWorkUnitProvider` | Pure: settings + both clocks + probes + load history → units (§5) | `GaslyticsWorkUnitProvider` |
| `ErcotProbe` | DAM/ASL `size=1` probes; MIS doc lists | NUCORE `ProbeLatestDateAsync`, Eurostat probe |
| `ErcotLoadHistory` | Completed settled keys, read once per run; empty on failure (no fill) | `EiaLoadHistory` |
| `ErcotPipeline` | Streaming `ILoaderPipeline`: idempotency, concurrency 2, deferral, unit timeout, run stop | `GaslyticsPipeline` |
| `ErcotApiReader` | Streaming JSON (`Utf8JsonReader` over the response stream): `_meta`, `fields`, then `data` arrays mapped by name | new |
| `ErcotArchiveReader` | List, download, zip/`PK` check, CSV by header (R6, §5.3.4) | new |
| `MisAnnualReader` + `ErcotXlsxReader` | Doc list, download, streaming OOXML (`XmlReader` per sheet; cells placed by their `r` reference; shared strings) | `IceXlsx` rules, streaming |
| `FuelMixReader` | §4.5 | |
| `ErcotTime` | §3.2 | CWG fixed-offset rule |
| `StagedScopeWriter` (Core) | One writer per `arm` table (§8) | Gaslytics O1 |
| `ErcotLoadValidator` | Calls the bounded `arm.usp_ValidateLoad` after the run | Criterion rule |

The Mako merges are **not** C#; they run as `core.AdditionalProcesses` steps (§9.2).

### 7.2 Read loop (one unit)

1. `BeginAsync`: a completed key skips before any request.
2. New `LoadToken`.
3. Fetch (§4); assert the echo, `totalPages ≤ 1`, and the field set.
4. Stream rows: build (§7.3), assert in scope, check the natural key is new within the unit, group for
   completeness (§5.9). Stage every 10,000 rows (`StageBatchRows`). Memory: one batch plus the JSON
   reader's buffer. If `data` precedes `fields` in the envelope, fail. That was never observed: the
   order was `_meta` < `report` < `fields` < `data` < `_links` in all 60 responses checked, including
   the 16.7 MB SCED one (§13a item 22).
5. At the end: rows = `totalRecords`; completeness per §5.9; for forecast units, postings that are
   incomplete are dropped **before staging** by streaming them into a per-posting buffer (≤ 1,544
   rows) that is staged only once complete. Repair (R6) where §5 allows.
6. **Apply once** (§7.4). `CompleteSuccess` with inserted + updated + tombstoned, so only changes are
   counted and a healthy re-read reports 0.
7. On failure `TryDiscardAsync(cause)`; a shrink-guard trip keeps its stage for diagnosis.

### 7.3 Row building

- **Numbers** are parsed from the JSON/CSV/XLSX text as `decimal`, invariantly, never via `double`.
  - **Prices** (`DECIMAL(12,2)`): more than 2 decimals **fails the unit** (it would break the exact
    REAL round-trip, ER3); the MIS CSV's leading spaces are trimmed. Values seen have ≤ 2 dp (API §3.4).
    The one exception is the 2010 annual files' float noise (§5.6).
  - **MW and forecast values** (`DECIMAL(19,6)`): up to 4 dp seen (API §4.2). More than 6 → round half
    away from zero with a warning (float-noise rule, TCEnergy §7.3). Integer overflow fails.
- **`hourEnding`:** strict per descriptor: `"01:00"`…`"24:00"`, `"1:00"`…`"24:00"`, or integer 1–24.
  The wrong form fails the unit (it would mean the vendor changed the field).
- **Flags:** JSON `true`/`false`; CSV and XLSX `N`/`Y`; anything else fails.
- **Strings** (point, bus, model names) are stored as published; over-length fails and names the
  column; `arm` widths ≤ Mako widths (§13 item 1).
- **XLSX dates** are the shared-string text `MM/dd/yyyy` in all 34 files (API §3.1, §13a item 12). An
  Excel serial number is refused, never guessed (the `IceXlsx` rule). The only exemption is the
  trailer row of §5.6, which is skipped, not parsed.
- **NULLs:** WPP/solar `gen*` and `HSLSystemWide` are null for future hours (API §4.4) and stay NULL.
  A NULL in a key column fails the unit.

### 7.4 Apply semantics (one transaction each, `XACT_ABORT ON`, the P1 applock)

Error numbers are the `StagedScopeErrorNumbers` defaults (51600–51604), plus **51605 "older
version"** (annual only), surfaced as an ordinary failure.

| Family | Tables | Scope parameters | Rules |
|---|---|---|---|
| **Day mirror**, shrink guard | `ActualSystemLoad`, `DamSettlementPointPrice`, `DamHourlyLmp`, `RtmHubZonePrice`, `DamHubZonePrice`, `PriceCorrection`, `ScedPriceCorrection` | ASL `@OperatingDay`; DAM `@DeliveryDate`; annual `@Year`, `@DocId`, `@FriendlyName`, `@ConstructedName`, `@PublishedWall`, `@PublishDateText`; corrections `@Endpoint`, `@CorrectedFrom`, `@CorrectedTo` (wall-clock bounds on `PriceCorrectionWall`, §5.8) | Assert count and scope (51601/51602). Insert new keys; update when a value differs (NULL-safe `EXCEPT`; `Source`/doc provenance columns excluded from the comparison); revive tombstones. **Live keys not staged → tombstone only within `@MaxDeleteFraction`, which the loader passes as 0**, so any would-be delete THROWs 51603 and keeps the stage. ERCOT has never been seen withdrawing a published row; an operator who confirms one raises `MaxDeleteFraction` for one run (§10 support). Annual: THROW 51605 if `@DocId` < the stored DocID for `@Year`; upsert `arm.AnnualDocument` in the same transaction |
| **Vintage upsert**, never tombstones | `LoadForecastWeatherZone`, `LoadForecastStudyArea`, `WindPowerForecast`, `SolarPowerForecast`, `ScedLmp`, `FuelMix` | forecasts `@PostedFrom`, `@PostedTo` (wall + flag bounds, for the assertion only); SCED `@ScedFrom`, `@ScedTo`; fuel mix `@LastUpdated`, `@MonthlyCapacityJson` | Assert count and scope. Insert new keys; update when a value differs (logged by the loader as "vintage changed"); never tombstone. `@MaxDeleteFraction`/`@ShrinkExempt` are accepted for the P1 contract and ignored (TCEnergy DOP precedent). Fuel mix also upserts `FuelMixMonthlyCapacity` from the JSON |

`ModifiedAtUtc` is stamped `SYSUTCDATETIME()` only on insert, change, tombstone or revive, so it means
"changed": the merge's contract. Large applies (one DAM LMP day) run under
`ApplyCommandTimeoutSeconds` (900, §11); DATABASE_DEVELOPER chooses `MERGE … WITH (HOLDLOCK)` over a
scope-filtered CTE or separate statements, and must keep a day's apply a clustered range operation.

---

## 8. Schema (`arm` in database `ERCOT`; for DATABASE_DEVELOPER)

**Every data table (P5):** `IsDeleted BIT NOT NULL DEFAULT 0`; `ModifiedAtUtc DATETIME2(3) NOT NULL`
with `IX_<T>_ModifiedAtUtc (ModifiedAtUtc)` **including the key** (the R2 cursor walks it);
`CreatedAtUtc DATETIME2(3) NOT NULL`; key columns `NOT NULL`; clustered PK on the natural key **with
its DST discriminator**; no `Id`. Instants are Central `DATETIMEOFFSET(0)`; audit stamps UTC.
Database collation `SQL_Latin1_General_CP1_CI_AS`.

### 8.1 ASL

| Table | Key | Columns |
|---|---|---|
| `arm.ActualSystemLoad` | `(OperatingDay DATE, HourEnding TINYINT, DSTFlag BIT)` | `HourEndingAt DATETIMEOFFSET(0)`; `North`, `South`, `West`, `Houston`, `Total DECIMAL(19,6) NULL`; `Source CHAR(1)` (`D` data endpoint / `A` archive); `ArchiveDocId BIGINT NULL` |

### 8.2 Forecasts (one table per report; `PostedRepeatFlag` is E2's discriminator)

| Table | Key | Columns |
|---|---|---|
| `arm.LoadForecastWeatherZone` (NP3-565) | `(PostedWall DATETIME2(0), PostedRepeatFlag BIT, DeliveryDate DATE, HourEnding TINYINT, DSTFlag BIT, Model VARCHAR(8))` | `PostedAt DATETIMEOFFSET(0)`; `Coast`, `East`, `FarWest`, `North`, `NorthCentral`, `SouthCentral`, `Southern`, `West`, `SystemTotal DECIMAL(19,6)`; `InUseFlag BIT`; `Source`, `ArchiveDocId` |
| `arm.LoadForecastStudyArea` (NP3-566) | same key | `PostedAt`; `Valley DECIMAL(19,6)`; `Source`, `ArchiveDocId` |
| `arm.WindPowerForecast` (NP4-742) | `(PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag)` | `PostedAt`; the 25 vendor value fields (`gen*`, `COPHSL*`, `STWPF*`, `WGRPP*` × 6 regions; `HSLSystemWide`) as `DECIMAL(19,6) NULL`; `Source`, `ArchiveDocId` |
| `arm.SolarPowerForecast` (NP4-745) | same | the 29 value fields (`gen*`, `COPHSL*`, `STPPF*`, `PVGRPP*` × 7 regions; `HSLSystemWide`); `Source`, `ArchiveDocId` |

Column names follow the vendor's `fields[].name` in PascalCase; the Mako names come from the view
(§9.3).

### 8.3 Node and hub prices

| Table | Key | Columns | Notes |
|---|---|---|---|
| `arm.DamSettlementPointPrice` | `(DeliveryDate, HourEnding, DSTFlag, SettlementPoint VARCHAR(50))` | `Price DECIMAL(12,2)` | |
| `arm.DamHourlyLmp` | `(DeliveryDate, HourEnding, DSTFlag, BusName VARCHAR(150))` | `Lmp DECIMAL(12,2)` | `DATA_COMPRESSION = PAGE`; ~474.7k rows/day; labels only (§3.2) |
| `arm.ScedLmp` | `(ScedTimestamp DATETIME2(0), RepeatHourFlag BIT, SettlementPoint VARCHAR(50))` | `Lmp DECIMAL(12,2)` | `PAGE`; ~340k rows/day; the verified key (API §3.5); labels only |
| `arm.RtmHubZonePrice` | `(DeliveryDate, DeliveryHour TINYINT, DeliveryInterval TINYINT, RepeatedHourFlag BIT, SettlementPointName VARCHAR(50), SettlementPointType VARCHAR(10))` | `Price DECIMAL(12,2)`; `DocId BIGINT` | The verified key; the type separates `LZ` from `LZEW` (API §3.1) |
| `arm.DamHubZonePrice` | `(DeliveryDate, HourEnding, RepeatedHourFlag BIT, SettlementPoint VARCHAR(50))` | `Price`; `DocId` | API §3.2 |
| `arm.AnnualDocument` | `(ReportTypeId INT, DocId BIGINT)` | `Year`, `FriendlyName`, `ConstructedName`, `PublishedWall DATETIME2(3)`, `PublishedAt DATETIMEOFFSET(0)`, `PublishDateText VARCHAR(40)`, `ContentSize BIGINT`, `Rows`, `Inserted`, `Updated`, `Tombstoned`, `LoadedAtUtc` | One row per applied document |

Widths are ≤ the Mako widths (`varchar(50)` points, `varchar(150)` buses; §13 item 1).

### 8.4 Fuel mix

| Table | Key | Columns |
|---|---|---|
| `arm.FuelMix` | `(GenDateTime DATETIMEOFFSET(0), Fuel VARCHAR(40))`; the published key verbatim (§5.7) | `Gen DECIMAL(19,6)`; `LastUpdated DATETIMEOFFSET(0)` (of the read that last changed it) |
| `arm.FuelMixMonthlyCapacity` | `(Month DATE, Fuel VARCHAR(40))` | `CapacityMw DECIMAL(19,3)`; `LastUpdated` |
| `arm.FuelMixFuel` (seeded by `001`) | `Fuel` | `MakoColumn VARCHAR(50) NULL` (`Coal and Lignite` → `CoalAndLignite`, …, the two storage sub-series → the new columns, §9.5) |

### 8.5 Archive provenance

`arm.ArchiveDocument (Emil VARCHAR(20), DocId BIGINT)` PK; `FriendlyName`, `PostDatetimeWall
DATETIME2(3)`, `IsRepeatPosting BIT`, `UsedFor VARCHAR(20)` (`fallback`/`repair`), `Rows`,
`LoadedAtUtc`.

### 8.6 Price corrections (E1)

Two tables, because RTM `splmp` has no delivery date (§5.8, §13a item 9):

| Table | Key | Columns |
|---|---|---|
| `arm.PriceCorrection` (DAM `spp`, DAM `eblmp`, RTM `spp`) | `(Endpoint VARCHAR(40), DeliveryDate DATE, DeliveryHour TINYINT, DeliveryInterval TINYINT /* 0 when the endpoint has none */, DSTFlag BIT, PointName VARCHAR(150) /* SettlementPoint, ElectricBusName or SettlementPointName */, PointType VARCHAR(10) /* '' when none */, PriceCorrectionWall DATETIME2(0))` | `PriceOriginal`, `PriceCorrected DECIMAL(12,2)`; `PriceCorrectionAt DATETIMEOFFSET(0) NULL` |
| `arm.ScedPriceCorrection` (RTM `splmp`) | `(ScedTimestamp DATETIME2(0), RepeatHourFlag BIT /* the CSV's DSTFlag */, SettlementPoint VARCHAR(50), PriceCorrectionWall DATETIME2(0))` | `LmpOriginal`, `LmpCorrected DECIMAL(12,2)`; `PriceCorrectionAt DATETIMEOFFSET(0) NULL` |

- `PriceCorrectionAt` is NULL inside the fall-back repeated hour, where the wall-clock is ambiguous and
  no flag exists. All 32 measured stamps were 10:00 or 16:00, so this does not arise in practice.
- **Field names observed on the first live run (2026-12-18).** The point fields differ from the MIS CSV
  headers the descriptors had been guessed from:
  - `_eblmp` serves `electricalBus`, not `ElectricBusName`;
  - `_splmp` serves `settlementPointName`, not `SettlementPoint`.

  The other fields matched (`LMPOriginal`, `LMPCorrected`, `priceCorrectionTime`, `DSTFlag`, `SCEDTimestamp`,
  `deliveryDate`, `deliveryHour`). The field-set check (§4.2) caught both on the first read: each endpoint failed
  alone, with nothing loaded. A test pins the observed names.

### 8.7 Supporting objects

| Object | Content |
|---|---|
| `arm.<T>_Type` (`002`) | One TVP per data table: vendor columns in table order, without `IsDeleted`/stamps. Name, order and type pinned by a test that parses `002` (tvp-contract-check) |
| `arm.<T>_Stage` | `LoadToken` + TVP columns + `StagedAt`; PK `(LoadToken, natural key)`; the two node-price stages `PAGE` compressed |
| `arm.usp_Stage_<T>`, `arm.usp_Apply_<T>`, `arm.usp_Discard_<T>Stage` | The P1 contract (§7.4); stage sweeps tokens older than `StaleStageHours` |
| `arm.CentralCalendar` | `Year`, `SpringForward DATE`, `FallBack DATE`, 2010–2040, seeded by `001` from the 2007 rule |
| `arm.vw_Mako_*` (R4, `003`) | One per Mako target (§9.3). Every arm→Mako rule lives here; the merge and the P9 comparison both read them |
| `arm.vw_ActualSystemLoad`, `arm.vw_DamHourlyLmp`, `arm.vw_ScedLmp`, … | Consumer-friendly views adding the Central instants (§3.2) |
| `arm.usp_ValidateLoad` (bounded; the Criterion rule; 120 s) | Checks 1–8 below, windows from the provider's helper |
| `arm.usp_ValidateIntegrity` | On demand: full-range gaps and completeness for every table |
| `arm.usp_CompareArmToMako @Date, @TablePair` (`004`) | P9, eleven pairs + corrections; reads Mako read-only. **`@Date` is required for `DamLmp` and `Sced`** (it refuses NULL: a full compare of 250M rows is not a shadow check), and a window longer than `@MaxNodeDays` (7) THROWs 51610 whenever either is included, by name or through `@TablePair` NULL. Each node-price day costs ~0.5M rows of tempdb per side, on a volume with 313 GB free. Output shape of `usp_CompareArmToDbo`, plus classes: `REAL_ROUNDING` (equal after `CAST(arm AS REAL)`), `FALLBACK_POSTING`, `DUPLICATE_IN_MAKO`, `LEGACY_GAP` |

`arm.usp_ValidateLoad` checks:
1. ASL: every op-day in [today − 10, today − 2] has `slots(D)` rows.
2. Forecasts: every posting of [today − 10, today − 1] present and complete, per report.
3. DAM SPP/LMP: every delivery day in [today − 10, today] complete; after 17:00, today + 1 too.
4. SCED: every day in [today − 3, today − 1] complete (§5.9).
5. Annual: the current-year document applied ≤ 8 days ago; from 3 January, the previous year's
   1-January final applied.
6. Fuel mix: no missing 5-minute interval in [now − 36 h, now − 1 h]; `lastUpdated` ≤ 2 h old.
7. Corrections: a successful daily pass ≤ 26 h ago.
8. Stage tokens older than `StaleStageHours` (shrink-guard keeps reported).

---

## 9. Feeding Mako (decisions A, B, C; E1–E5)

### 9.1 Targets and the three merge steps (ER1)

| `arm` source (view) | Mako table (rows, API §6.5) | Mako view | Step |
|---|---|---|---|
| `vw_Mako_ActualSystemLoad` | `ercot.Actual_System_Load_by_Forecast_Zone` (82,937) | `ercot.V_Actual_System_Load_by_Forecast_Zone` | `merge_ercot` |
| `vw_Mako_LfStudyArea` | `ercot.LF_By_Model_Study_Area` (20.1M) | `ercot.V_LF_By_Model_Study_Area` | `merge_ercot` |
| `vw_Mako_LfWeatherZone` | `ercot.LF_By_Model_Weather_Zone` (39.4M) | `ercot.V_LF_By_Model_Weather_Zone` | `merge_ercot` |
| `vw_Mako_Wpp` | `ercot.WPP_Hourly_Actual_Forecast_Geo` (5.7M) | `ercot.V_WPP_Hourly_Actual_Forecast_Geo` | `merge_ercot` |
| `vw_Mako_SppGeo` | `ercot.SPP_Hourly_Actual_Forecast_Geo` (5.7M) | `ercot.V_SPP_Hourly_Actual_Forecast_Geo` | `merge_ercot` |
| `vw_Mako_FuelMix` | `ercot.Fuel_Mix` (1.05M) | `ercot.V_Fuel_Mix` | `merge_ercot` |
| `vw_Mako_DamSpp` | `vendor.ERCOT_DAM_Settlement_Point_Prices` (23.4M) | `vendor.v_ERCOT_DAM_Settlement_Point_Prices` | `merge_ercot` |
| `vw_Mako_DamHubZone` | `vendor.ERCOT_DAM_Load_Zone_Hub_Prices` (2.0M) | `vendor.v_ERCOT_DAM_Load_Zone_Hub_Prices` | `merge_ercot` |
| `vw_Mako_RtmHubZone` | `vendor.ERCOT_RTM_Load_Zone_Hub_Prices` (12.2M) | `vendor.v_ERCOT_RTM_Load_Zone_Hub_Prices` | `merge_ercot` |
| `vw_Mako_PriceCorrection` | **new** `vendor.ERCOT_Price_Corrections` (ER5) | **new** `vendor.v_ERCOT_Price_Corrections` | `merge_ercot` |
| `vw_Mako_ScedPriceCorrection` | **new** `vendor.ERCOT_SCED_Price_Corrections` (ER5 as revised in §13a: `splmp` is SCED-keyed) | **new** `vendor.v_ERCOT_SCED_Price_Corrections` | `merge_ercot` |
| `vw_Mako_Sced` | `vendor.ERCOT_LMPSROSNODENP` (160.3M), **rebuilt** (ER6) | `vendor.v_ERCOT_LMPSROSNODENP` | **`merge_ercot_sced`** |
| `vw_Mako_DamLmp` | `vendor.ERCOT_DAM_Hourly_LMPs` (249.6M), in place (ER7) | `vendor.v_ERCOT_DAM_Hourly_LMPs` | **`merge_ercot_dam_lmp`** |

**Why three steps:**
- **Size and cadence.** The two node-price tables are ~410M rows and receive ~815k rows a day
  between them; everything else together receives ~70k (estimates from API volumes). Their catch-ups
  are long manual runs; a shared applock would make the small tables wait behind them.
- **Separate switch and rollback.** `core.AdditionalProcesses` has one `Enabled` per row and a bare
  proc name (Gaslytics §12a). The SCED rebuild (EH5) and the DAM LMP in-place change (EH4) are the
  riskiest hotfixes; each step can be held back or rolled back alone (TCEnergy TC12 precedent).
- **Budget.** `AdditionalProcessesTimeoutSeconds` (1800) is one budget for the whole chain:
  `@MaxSeconds` 300 + 300 + 600 = 1,200 s leaves margin for the batch in flight.

`ProcessOrder`: 1 `merge_ercot`, 2 `merge_ercot_sced`, 3 `merge_ercot_dam_lmp`. All registered
`Enabled = 0`.

### 9.2 The merge procs (P6 + R2 + R5)

**Parameters:** `@BatchRows INT = 100000` (`merge_ercot`, `merge_ercot_sced`) / `@BatchDays INT = 1`
(`merge_ercot_dam_lmp`), `@MaxSeconds INT` (300 / 300 / 600), `@LookbackMinutes INT = 60`.

**Concurrency:** Session applock on the proc name, timeout 0 (a second caller PRINTs and skips).

**`Mako.DLP.MergeCursor`** (new, EH6): `(ProcName SYSNAME, PartName SYSNAME)` PK, `CursorStampUtc
DATETIME2(3)`, `CursorKey NVARCHAR(400) NULL`, `UpdatedAtUtc`. Read-only to everything but the three
procs.

**Per part:**
1. `@lo` = the part's `CursorStampUtc − @LookbackMinutes` (no row → `'1900-01-01'`); `@upTo =
   MAX(arm.ModifiedAtUtc)`, fixed at the start.
2. Walk the composite cursor `(ModifiedAtUtc, natural key)` (R2) from `@lo` to `@upTo` in batches:
   `@BatchRows` rows, or for DAM LMP one delivery day's rows (all of a day share one apply stamp).
3. **One transaction per batch:**
   - `MERGE` a target CTE **filtered to the batch's scope** (delivery days, posting range or SCED
     range: the Mako clustered or unique prefix), so no branch reaches outside it (a test pins it),
     `USING` the `arm.vw_Mako_*` rows of the batch:

     | Branch | Action |
     |---|---|
     | `MATCHED AND src.IsDeleted = 1` | Archive the pre-image to `<table>_Archive` (`ArchivedReason = 'DELETED_UPSTREAM'`), `DELETE` |
     | `MATCHED AND src.IsDeleted = 0 AND dst.dlp_last_update IS NOT NULL AND dst.dlp_last_update < src.ModifiedAtUtc` | `UPDATE` mapped columns; `dlp_last_update = src.ModifiedAtUtc`, `update_timestamp = @now`, `RecordDate = @now` **where the table has it**, `IsDLP = 1` (the P6 stamp rule for DLP rows) |
     | `MATCHED AND src.IsDeleted = 0 AND dst.dlp_last_update IS NULL AND <a mapped value differs>` | **R5:** archive the legacy pre-image (`'REPLACED_BY_DLP'`), then `UPDATE` as above. "Differs" is a NULL-safe `EXCEPT` **in the target's types** (`CAST(src.Price AS REAL)` for a REAL column), so REAL rounding is never a difference |
     | `NOT MATCHED BY TARGET AND src.IsDeleted = 0` | `INSERT`, supplying **every NOT NULL column explicitly**: no Mako ERCOT table has a single DEFAULT (§13a item 1) |

     `RecordDate` exists on 8 of the 11 legacy tables: ASL, LF × 2, WPP, solar, fuel mix, DAM LMP and
     SCED. It does **not** exist on DAM SPP, DAM hub/zone or RTM hub/zone, so their branches never
     name it (§13a item 1).

   - Update `DLP.MergeCursor` to the batch's last `(ModifiedAtUtc, key)`.
   - `OUTPUT $action` → `conduit.usp_Log_Loader_Results 'ERCOT', @TableName, @MergeResults`;
     `COMMIT`.
4. Stop starting batches at `@MaxSeconds`; PRINT `caught up` when every part reached `@upTo`.

**Guards (THROW, nothing written):**
- A REAL target value that does not round-trip: `ROUND(CAST(CAST(x AS REAL) AS FLOAT), 2) <> x`
  (impossible for |x| < 131,072 with ≤ 2 dp; §13 item 3), THROW 51720.
- A fuel-mix interval whose arm `GenDateTime` has non-zero seconds (the SMALLDATETIME key cannot hold
  it: it would never match, or two stamps in one minute would collide in the MERGE), THROW 51722.
- A `PostedRepeatFlag = 1` row for a target whose hotfix has not run (column missing) cannot compile:
  the proc is created only after EH3 (§9.5).

**Why R5 is safe.** A legacy row identical to `arm` stays `IsDLP = 0` with `dlp_last_update`
NULL; a later `arm` change stamps a newer `ModifiedAtUtc`, which the cursor reaches, and the third
branch then updates it. Unchanged stretches do not stall the cursor, because the cursor, not the
target, holds the watermark.

**Parts:**
- `merge_ercot`: ASL → fuel mix → DAM SPP → DAM hub/zone → RTM hub/zone → LFSA → LFWZ → WPP → solar →
  corrections (small first).
- `merge_ercot_sced`: one part. Batches are SCED-timestamp ranges on the rebuilt table's clustered PK.
- `merge_ercot_dam_lmp`: one part; a batch is one delivery day, matched on the Mako clustered prefix
  `(DeliveryDate, HourEnding)` plus `(BusName, DSTFlag)` within it (no new index, ER7). A day newer
  than the cursor is read whole; a look-back day only for its rows stamped inside the window. The
  cursor's own (day, stamp) is skipped (one apply = one stamp, so its batch read them all), and the
  cursor only advances, so the look-back never re-reads the last merged day.

**Volumes (estimates; throughput is §13 item 17).**
- Steady state per run: tens of thousands of rows (`merge_ercot`), ~14k (SCED per hour), ~475k once a
  day (DAM LMP). Each fits its `@MaxSeconds`; DAM LMP is the one to measure.
- **Catch-ups at the switch** compare the whole filled `arm` ranges against Mako and write only
  differences (R5): DAM LMP ~550 days and SCED ~500 days at one day per batch, forecasts ~70M rows.
  They are manual off-hours runs with a large `@MaxSeconds` (§10 step 8), resumable from the cursor.

**Side effects.** One `conduit.Loader_Log` row per batch. A 100k-row batch may escalate to a table
lock. None of the eleven views carries a hint (§13a item 1), so readers block briefly behind a batch. A failure raises `ADDPROC_FAILED` and the run's
failure email and never changes the loader's success.

### 9.3 Mapping, `arm` → Mako (in `arm.vw_Mako_*`)

| Target | Mapping |
|---|---|
| ASL | `OperatingDay`; `HourEnding` TINYINT; the five values `CAST(… AS FLOAT)`; `DSTFlag` BIT |
| LF ×2 | `PostedDateTime = CAST(PostedWall AS SMALLDATETIME)` (postings are normally at :30:00, once 12:32:00, §13a; 608 LFWZ postings of 2023-12-11..2024-03-16 at HH:30:01 / :02 round DOWN to the minute the legacy itself stored. `merge_ercot` refuses (THROW 51721, nothing written) a batch holding an LF `PostedWall` with seconds >= 30, or one within 30 s of another posting's minute, since the cast would move it or collide two postings; narrowed from "any non-zero seconds" on 2026-12-23); `DeliveryDate`; `HourEnding`; values FLOAT; `Model`; `InUseFlag` (WZ); `DSTFlag`; **new `PostedRepeatFlag`** |
| WPP / solar | `PostedDateTime = CAST(PostedWall AS DATETIME)`; the value columns by vendor name (exact Mako names §13 item 1); `DSTFlag`; **new `PostedRepeatFlag`** |
| Fuel mix | Pivot of `arm.FuelMix` by `arm.FuelMixFuel.MakoColumn`; `GenDateTime = CAST(<wall-clock of arm GenDateTime> AS SMALLDATETIME)`; **new `DSTFlag`** = 1 for the second occurrence (offset −06:00 on the fall-back day's 01:xx); **new `PowerStorageCharging`, `PowerStorageDischarging`**; a fuel absent from an interval is NULL (decision C; EH1 makes the columns nullable) |
| DAM SPP | `DeliveryDate`, `HourEnding`, `SettlementPoint`, `SettlementPointPrice = CAST(Price AS REAL)`, `DSTFlag` `'N'`/`'Y'`, `ReportId` NULL |
| DAM hub/zone | `DeliveryDate`, `HourEnding`, `RepeatedHourFlag` `'N'`/`'Y'`, `SettlementPoint`, price REAL, `ReportId` NULL |
| RTM hub/zone | `DeliveryDate`, `DeliveryHour`, `DeliveryInterval`, `RepeatedHourFlag`, `SettlementPointName`, `SettlementPointType`, price REAL, `ReportId` NULL |
| DAM LMP | `DeliveryDate`, `HourEnding`, `BusName`, `LMP = CAST(Lmp AS REAL)`, `DSTFlag` **`'N'`/`'Y'`** (the stored form, full history, §13a item 2), `ReportId` NULL (EH4 makes it nullable), `RecordDate = @now` |
| SCED | `SCEDTimestamp = CAST(ScedTimestamp AS DATETIME)`, `RepeatedHourFlag` **`'N'`/`'Y'`**, `SettlementPoint`, `LMP = CAST(Lmp AS FLOAT)`, **new `ReportDate` `varchar(50)` = `CONVERT(varchar(19), SCEDTimestamp, 120)`** (equal to the logged value in 30 of 30 files, §13a item 1), `ReportId` NULL |
| Corrections | all `arm.PriceCorrection` columns → `vendor.ERCOT_Price_Corrections`; all `arm.ScedPriceCorrection` columns → `vendor.ERCOT_SCED_Price_Corrections`; FLOAT prices |
| All | `API_Log_Id` NULL; `Id` identity; DLP columns per §9.2 |

`ReportId` is NULL on DLP rows (ER8): it is an ExcelParser log id and must not be faked.

### 9.4 Per-table Mako problems this design must fix

| Table | Problem | Fix |
|---|---|---|
| ASL | MERGE key lacks DSTFlag (D11); `DSTFlag` nullable (no NULL stored, §13a item 2) | EH1: `DSTFlag` NOT NULL and a unique index on `(OperatingDay, HourEnding, DSTFlag)` |
| LF ×2, WPP, solar | PK cannot hold the second fall-back posting (E2) | EH3: build-and-swap with `PostedRepeatFlag` in the PK |
| Fuel mix | PK `GenDateTime` cannot hold the fall-back hour (D4/D5); NOT NULL fuels force zero-for-missing; storage sub-series dropped | EH1, in place (1.05M rows) |
| DAM SPP | unique index lacks DSTFlag (D3); REAL; `ReportId` NOT NULL | EH2, in place |
| DAM/RTM hub/zone | REAL; `ReportId` NOT NULL | EH1, in place |
| DAM LMP | 249.6M rows; no unique key; REAL; no DLP columns | EH4, in place, metadata-only (ER7) |
| SCED | 160.3M rows; no key; no time index; append-only (duplicates possible); view joins `vendor.ExcelParser_Info_Log` for `ReportDate` | EH5, build-and-swap (ER6) |

### 9.5 One-time Mako hotfixes (`sql/ERCOT/hotfixes/`, except the merge procs EH6 in `sql/ERCOT/005`–`007`; each starts `USE [Mako];` + `GO`)

All are owner- or DBA-run, idempotent, refuse on an unexpected state, set an extended-property marker
on success, and **end by checking that every object-level grant captured beforehand still exists**
(THROW and roll back otherwise; the TCEnergy rule). Each first captures the current table, view and
proc definitions so it can be reverted verbatim. The DLP columns on ERCOT targets are
`dlp_last_update DATETIME2(3) NULL` (Gaslytics §12a), `update_timestamp DATETIME NULL` and
`IsDLP BIT NULL`: **all nullable, so adding them is metadata-only on any edition**. That matters,
because `ARMH-OPSDB01` is **Standard Edition** (§13a item 16): there is no `ONLINE` index build, and a
`NOT NULL … DEFAULT` add rewrites every row. There is also no index on
`dlp_last_update` (R5: the cursor table holds the watermark; written P7 deviation). Each target
gets `<table>_Archive` (its columns + `ArchivedAtUtc`, `ArchivedReason`).

| Script | Target | Content |
|---|---|---|
| **EH1** `…_MakoErcotSmallTables.sql` (in place; the quiet window 00:15–04:15 CT) | ASL, fuel mix, DAM/RTM hub/zone, corrections | (1) DLP columns, `API_Log_Id`/`ReportId` nullable (metadata-only), archives. (2) **ASL:** refuse if any `(OperatingDay, HourEnding, DSTFlag)` duplicates or any `DSTFlag` is NULL (the census found neither, §13a item 2); `ALTER COLUMN DSTFlag BIT NOT NULL` (83k rows); create `UX_…_DST`. (3) **Fuel mix:** add `DSTFlag BIT NOT NULL DEFAULT 0` (size-of-data on Standard: 1.05M rows, seconds), `PowerStorageCharging`/`Discharging FLOAT NULL`; make the eight fuel columns nullable; drop and re-create the PK as `(GenDateTime, DSTFlag)` (offline). (4) **Corrections:** create `vendor.ERCOT_Price_Corrections` and `vendor.ERCOT_SCED_Price_Corrections` (natural-key clustered PKs per §8.6, DLP columns, `Id` identity) and their views (ER5 as revised in §13a). (5) **P8:** patch `staging.usp_ERCOT_Actual_System_Load_by_Forecast_Zone_Process` (MERGE ON `DSTFlag` too), `staging.usp_ERCOT_Fuel_Mix_Process` (insert with `DSTFlag = 0`; rollback limitation: the legacy C# drops the offset, API §6.3), `staging.usp_ERCOT_RTM_/DAM_Load_Zone_Hub_Prices_Process` (`IsDLP = 0` **and `XACT_ABORT ON`**, which both lack today, §13a item 1), and `vendor.usp_ERCOT_Historical_Load_Zone_And_Hub_Prices_Process_Raw` (**compare `DocID` only, never `PublishDate`, and clear `IsNotFound` on a DocID change**: fixes D1/D2 for any rollback). All re-created with `QUOTED_IDENTIFIER`/`ANSI_NULLS ON` |
| **EH2** `…_MakoErcotDamSpp.sql` (in place; quiet window) | DAM SPP | (1) Refuse if `(DeliveryDate, HourEnding, SettlementPoint, DSTFlag)` has duplicates. (2) Create `UX_ERCOT_DAM_Settlement_Point_Prices_Natural` on that key (23.4M rows, ~650 MB; **offline**, since Standard Edition has no `ONLINE` build, so it runs in the quiet window), then drop `IDX_ERCOT_DAM_Settlement_Point_Prices_Merge`. The census found no duplicate (§13a item 2). (3) Conduit, archive, `ReportId` nullable. (4) **P8:** patch `staging.usp_ERCOT_DAM_Settlement_Point_Prices_Process`: MERGE ON the four columns, `XACT_ABORT ON`, `IsDLP = 0`, and **`email.usp_Send_Alert 'ERCOT Loader Complete'` only after a successful MERGE** (ER13: the email exists again only on a rollback) |
| **EH3a** `…_MakoErcotForecastBuild.sql` / **EH3b** `…_MakoErcotForecastSwap.sql` (P7 build-and-swap) | LFSA, LFWZ, WPP, solar | (1) Create `<table>_New`: the legacy columns in order and type, **then the new columns appended after the last legacy column** (`PostedRepeatFlag BIT NOT NULL DEFAULT 0`, the DLP columns). The order matters because LFWZ, WPP and solar have `SELECT *` readers on the tables themselves (§13a item 18). Clustered PK = the legacy PK with `PostedRepeatFlag` after `PostedDateTime`, created under the **legacy PK's captured name**. LFSA's is `PK_Seven_Day_Load_Forecast`, not the table-derived name, DLP columns, `API_Log_Id` nullable, `Id` identity seeded above the legacy `MAX(Id)` (Eurostat H2), `PAGE` (§13 item 17 sizes it). (2) **Populate** by posted month, resumable (insert keys not present; once a table reconciles, a value re-sync of the last `@ResyncDays` (15) posted days catches legacy UPDATEs to rows already copied, final pass at §10 step 8.4), `IsDLP = 0`, preserving `Id` (`IDENTITY_INSERT`). **Rows posted in a fall-back day's 01:00–01:59 are not copied**: they are copied to `<table>_Archive` (`'FALLBACK_AMBIGUOUS'`). For WPP and solar, three of the four legacy pairs are in fact told apart by their seconds (§13a item 4). They are archived all the same, because the legacy cannot say which second is CDT. The merge re-inserts both postings from `arm` (E2), so the populate must run only once `arm` holds the three fall-back units of that report (§10 step 5 gate). (3) **Swap in one transaction per table:** rename legacy → `_Old`, `_New` → canonical; rename constraints/indexes; **re-issue the captured grants**; `sp_refreshview` the view; refuse unless per-month counts equal legacy minus archived. (4) **P8:** patch the four legacy procs to MERGE with `PostedRepeatFlag = 0` and `IsDLP = 0`; fix the WZ proc's bare `<>` (a change to or from NULL never updated, API §6.4). `_Old` is dropped later (≥ 30 days) |
| **EH4** `…_MakoErcotDamLmp.sql` (in place, **metadata-only**) | DAM LMP | (1) **Duplicate census** per month on `(DeliveryDate, HourEnding, BusName, DSTFlag)` and NULL key values; refuse if any. The §13a census of all 250M rows found **none**, so this is a guard against new ones. (2) Nullable DLP columns; **`ReportId` made nullable** (`int NOT NULL` today, in no index, so metadata-only; §13a item 1); archive table. **No new index**: the merge matches inside the clustered prefix `(DeliveryDate, HourEnding)`. **REAL stays** (ER3). (3) **P8:** patch `staging.usp_ERCOT_DAM_Hourly_LMPs_Process` (`IsDLP = 0`, SET options). Written P7 deviation: a unique index on 250M rows (and a REAL→FLOAT rewrite) is a size-of-data operation for no consumer-visible gain |
| **EH5a** `…_MakoErcotScedBuild.sql` / **EH5b** `…_MakoErcotScedSwap.sql` (build-and-swap, ER6) | SCED | (1) `vendor.ERCOT_LMPSROSNODENP_New`: the legacy columns, then (appended) **`ReportDate varchar(50) NOT NULL`** and the DLP columns; the three key columns declared **NOT NULL** (nullable today; §13a item 1); **clustered PK `(SCEDTimestamp, RepeatedHourFlag, SettlementPoint)`** (the verified key: 0 duplicates and 0 NULLs over 160.5M rows, §13a item 2), `Id` preserved, `PAGE`, `ReportId` nullable. (2) **Populate** by `ReportId` range (the legacy table's only index leads on it; SCED time has none), resumable: `ReportDate` from `vendor.ExcelParser_Info_Log` once (this is the only time it is read), cross-checked against `CONVERT(varchar(19), SCEDTimestamp, 120)` with any mismatch counted and reported; **duplicates keep the lowest `Id`, the rest go to the archive (`'DUPLICATE'`)**; rows with a NULL key column go to the archive (`'UNKEYED'`). (3) Swap as EH3b, with grants and `sp_refreshview`. (4) **P8:** patch `staging.usp_EP_ERCOT_LMPSROSNODENP_Process` to insert only absent keys, fill `ReportDate`, `IsDLP = 0` (it was a plain append, API §6.4). Populate size and duration: §13 item 17 |
| **EH6** `sql/ERCOT/005_MergeERCOTToMako.sql`, `sql/ERCOT/006_MergeERCOTScedToMako.sql`, `sql/ERCOT/007_MergeERCOTDamLmpToMako.sql` | — | `DLP.MergeCursor` (first script only) and the three procs (§9.2). Each is created **after** its targets' hotfixes, because it names their new columns |
| **EH7** `…_MakoErcotViews.sql` | the eleven views | §9.6 |
| **Later** `…_MakoErcotDropLegacy.sql` (≥ 30 days after the switch) | — | Drops the `_Old` tables (EH3, EH5), the legacy staging tables and raw/processing procs, and `vendor.ERCOT_Documents_Info(_Raw)` only after FileDownloader source 1 is retired for good (§10 step 12). Archives are dropped only once the owner is satisfied |

**Core:** `sql/Core/hotfixes/<date>_AddERCOT.sql` (`USE [DataLoaderPlatform];`), on the
`2026-12-16_AddTCEnergy.sql` pattern: the `core.LoaderInfo` row; the dispatcher schedule
(`ScheduleSourceId` 2, `TaskName` NULL, the two cron lines of §5.1) **registered with
`IsEnabled = 0`**, with a separate **ENABLE** statement run only after the release and
`Generate-Launchers` (`ERCOT.cmd` exists); the three `core.AdditionalProcesses` rows (bare proc
names, `ProcessOrder` 1–3), all `Enabled = 0`. Re-running never changes an existing `Enabled`.

### 9.6 View changes (EH7)

`CREATE OR ALTER` only (permissions kept); existing columns keep their names and order; new columns
are **appended**.

| View | Change |
|---|---|
| `ercot.V_Actual_System_Load_by_Forecast_Zone` | None (`sp_refreshview`) |
| `ercot.V_LF_By_Model_Study_Area`, `…_Weather_Zone`, `V_WPP_…`, `V_SPP_…` | Append `PostedRepeatFlag` |
| `ercot.V_Fuel_Mix` | Append `DSTFlag`, `PowerStorageCharging`, `PowerStorageDischarging`; fuel columns may now be NULL. Its catalog metadata is stale today: re-creating it changes the reported type of `GenDateTime` from `datetime` to `smalldatetime`. The values are unchanged, but metadata readers (Power BI) see it (§13a item 1). A comment records the 2026-08-27 16:00 CT alignment break against GridStatusIO (§5.7) |
| `vendor.v_ERCOT_RTM_/DAM_Load_Zone_Hub_Prices`, `v_ERCOT_DAM_Settlement_Point_Prices`, `v_ERCOT_DAM_Hourly_LMPs` | **ER3:** price exposed as `ROUND(CAST(col AS FLOAT), 2)`: exact for prices with ≤ 2 dp and \|x\| < 131,072, the type changes `real` → `float` (the SoCalGas §9.5 consumer note). `ReportId` NULL on DLP rows |
| `vendor.v_ERCOT_LMPSROSNODENP` | **Drop the `vendor.ExcelParser_Info_Log` join**: `ReportDate` is the table column (EH5) |
| `vendor.v_ERCOT_Price_Corrections`, `vendor.v_ERCOT_SCED_Price_Corrections` | New (ER5) |

### 9.7 Rollback

Because of P8, rollback is the reverse switch, **per step** (each can roll back alone):

| Step | Disable | Re-activate (legacy) |
|---|---|---|
| 1 `merge_ercot` | `Enabled = 0` on step 1 | `API_Info` 12, 13, 14, 22, 27, 28, 29, 30, 32 → `IsActive = 1`; ExcelParser 7, 8, 9 active; **FileDownloader source 1 active** |
| 2 `merge_ercot_sced` | step 2 | `API_Info` 44; ExcelParser 43; source 1 active |
| 3 `merge_ercot_dam_lmp` | step 3 | `API_Info` 42; ExcelParser 41; source 1 active |

Order inside a rollback is **downstream first**: step disabled → ExcelParser row active →
FileDownloader source 1 active → `API_Info` row active, so a queued document is never downloaded
with nothing to parse it. `sql/ERCOT/hotfixes/2026-12-18_MakoErcotSwitchBack.sql` does this per step
(`@RollBackStep1`/`2`/`3`, all 1 by default) and prints these notes.

What remains: DLP rows stay; the patched procs write the new shapes (`PostedRepeatFlag = 0`,
`DSTFlag`-keyed DAM SPP, keyed SCED); MIS keeps 31 days (DAM) and 5 days (SCED) of documents, so the
legacy can only reach back that far (DLP rows cover the earlier days). Re-enabling resumes from the
cursor; the legacy never touches `DLP.MergeCursor`.

**Not reverted:** the swaps (EH3, EH5), the DAM SPP index (EH2), the fuel-mix key (EH1). Undoing a
swap is possible only while `_Old` exists, from the captured definitions; it is not planned.

### 9.8 What DLP never touches

ASL before 2023-12-11; DAM LMP before 2025-06-18 and SCED before the fill floor (until ER2 widens
them); fuel mix history; hub/zone values equal to `arm`'s; any legacy row equal to `arm` (R5).

### 9.9 Consumer-visible changes (decision C)

1. **Fall-back postings (E2):** LF/WPP/solar views **and tables** gain a second posting per fall-back
   day, distinguished by the appended `PostedRepeatFlag`; the first posting's values may change where
   the legacy kept the CST values (archived first). **The notice names the four tables, not only the
   views.** LFWZ, WPP and solar have `SELECT *` readers on the tables (§13a item 18), which also
   receive the appended DLP columns. Ask the owner of those queries to switch to the views.
2. **DAM SPP:** 2024-11-03, 2025-11-02, 2026-11-01 appear (25 hours each), and 2023-12-13..2024-05-12
   is added.
3. **Hub/zone:** 2025-11-02..12-31 appears; current-year prices follow each Sunday's corrected file.
4. **ASL:** 2026-10-30 appears.
5. **SCED:** the 23 lost intervals and the 8 missing repeated-hour runs appear; `Id`s are kept (the
   census found no duplicate to archive); `ReportDate` unchanged for legacy rows; DLP rows carry
   `ReportId` NULL. No reader of SCED or DAM LMP was seen in 35 days (§13a item 18).
6. **Prices in the four REAL views** are exact 2-dp values typed `float` (`32.2`, not
   `32.200000762939453`).
7. **Fuel mix:** the two storage sub-series and `DSTFlag` are appended; a missing fuel is NULL, not 0;
   the fall-back hour keeps both occurrences.
8. **New:** `vendor.v_ERCOT_Price_Corrections` and `vendor.v_ERCOT_SCED_Price_Corrections` (E1).
   Node prices stay as first published.
9. **Freshness:** DAM prices within ~5–10 minutes of the 12:32 posting (the 10-minute DAM window);
   SCED hourly around the clock (legacy 07–18 only); forecasts hourly (legacy once a day at 07:00).
10. **The 'ERCOT Loader Complete' email stops (E5)**; a DAM day not complete at 17:07 sends a failure
    email instead. ⚠ Its four recipients include the service mailbox **`powerbi_svc@armenergy.com`**
    (§13a item 14), which may be an automation trigger. That is an open owner question (§13a).
11. `RecordDate`/`update_timestamp` hold the merge time; `IsDLP = 1` marks DLP-written rows.

---

## 10. Cutover runbook

All writes to `ARMH-OPSDB01` are made by the owner, IT or the DBA (the CLAUDE.md standing rule).
Claude hands over commands and runs none. Every script is parse-checked (`scripts\Test-SqlParses.ps1`),
compile-checked on DEV under `SET NOEXEC ON` with a positive control, and **reviewed by a person**
(AI-generated).

1. **Prepare (read-only).** Close §13, above all items 1–4, 16 and 17. Capture every view, proc and
   grant definition (the revert baseline). Generate EH1–EH7 from the live catalog.
2. **Deploy `ERCOT`** (IT/DBA): `001` (starts `USE [master];`, creates the database with Mako's
   collation, then `USE [ERCOT];`) → `002` → `003` → `004`. Add the database to the backup plan. Size
   the data volume from §13 item 17 first.
3. **Secrets** (owner, §11.2): two `core.Param` rows, copied in SQL from `vendor.API_Info` without
   displaying them.
4. **Release and register** (owner): commit and push `Loaders:ERCOT`, `Watchdog:Loaders:ERCOT`,
   `RunDeadlineMinutes:ERCOT`, and `ERCOT` in `EnabledLoaders`; `scripts\Release.ps1`;
   `scripts\Generate-Launchers.ps1` for `ERCOT.cmd`; the Core hotfix; then its ENABLE statement. The
   three merge steps are `Enabled = 0`.
5. **Shadow ≥ 14 days, including two Sundays** (two annual republications). The fill completes in
   ~1 week (§5.12). Daily gates with `arm.usp_CompareArmToMako` (read-only):
   - **ASL:** `MISSING_IN_MAKO` only 2026-10-30, 2024-11-03 HE 2 `DSTFlag = 0`, and days the legacy
     has not reached; no `VALUE_DIFF`.
   - **Forecasts:** `MISSING_IN_MAKO` only the `PostedRepeatFlag = 1` postings and the known missing
     posting-hours (§5.11); `VALUE_DIFF` only `FALLBACK_POSTING`; `MISSING_IN_ARM` 0 over `arm`'s
     filled range. **Gate for EH3:** the three fall-back units of each report are done.
   - **DAM SPP:** `MISSING_IN_MAKO` only the three fall-back days and 2023-12-13..2024-05-12;
     `VALUE_DIFF` only `REAL_ROUNDING`.
   - **DAM LMP / SCED** (per day, sampled across the fill range and every shadow day): counts equal;
     `VALUE_DIFF` only `REAL_ROUNDING` (DAM LMP); SCED `MISSING_IN_MAKO` only the 23 intervals and
     the 8 repeated-hour runs, `DUPLICATE_IN_MAKO` 0 (the census found none; any new one is listed for
     EH5).
   - **Hub/zone:** `MISSING_IN_MAKO` only 2025-11-02..12-31 and the week the legacy has not parsed
     yet; `VALUE_DIFF` only `REAL_ROUNDING` and corrections newer than the legacy's last parse.
   - **Fuel mix:** overlapping intervals equal (fuel by fuel).
   - **Health:** no unit fails 3 runs running; validator clean; no run-stop on 429.
6. **Small and in-place Mako changes** (quiet window 00:15–04:15 CT): EH1, EH2, EH4 (after the EH4
   census is clean or the owner approved the archive-and-delete). Confirm the next legacy ticks and
   ExcelParser passes succeed (`IsDLP = 0` rows, no new errors in `vendor.API_Info_Error_Log` /
   `vendor.ExcelParser_Info_Error_Log`).
7. **Builds:** EH3a and EH5a populate (resumable; may span nights; the legacy keeps writing the old
   tables meanwhile, so each populate is re-run up to the switch to copy the newest rows).
8. **The switch** (one evening after 18:00 CT, after the DAM and the 18:07 run; ER15). **Retire the
   legacy relay upstream-first**, so nothing is queued that nobody parses. Steps 8.1–8.3 are
   `sql/ERCOT/hotfixes/2026-12-18_MakoErcotSwitchLegacyOff.sql`, run repeatedly. Each run does at most
   one stage, waits (changing nothing) while the queue or the parse log is not clear, and says what is
   left. Stage 1 refuses unless EH1, EH2 and EH4 have completed and the EH3a/EH5a builds are populated.
   Step 8.6 is `…_MakoErcotSwitchDlpOn.sql`.
   1. `vendor.API_Info` 12, 13, 14, 22, 27, 28, 29, 30, 32, 42, 44 → `IsActive = 0`. No new MIS
      documents enter `vendor.ERCOT_Documents_Info`.
   2. Wait for the next FileDownloader Link pass (:47) to drain the ERCOT queue, then
      `download.FileDownloader_Info` **Id 1 → `IsActive = 0`**. This lever works for **whichever
      FileDownloader is live**: the DLP port reads only `IsActive = 1` rows (verified in
      `Catalog.cs`); the legacy app's filter is §13 item 13.
   3. Wait for ExcelParser to finish the files already on the share (no `ExcelParser_Info_Log` row
      for 7, 8, 9, 41, 43 with `IsComplete = 1 AND IsProcessed = 0`), then set ExcelParser rows 7, 8,
      9, 41, 43 inactive (flag name §13 item 13).
   4. Final EH3a/EH5a populate pass (EH3a ends each table with a value re-sync of the last
      `@ResyncDays` (15) posted days, so a legacy UPDATE to an already-copied row is not lost), then
      **EH3b and EH5b** (swaps, grants re-issued, post-checks).
   5. **EH6** (cursor table and the three procs), then **EH7** (views).
   6. Steps 1, 2, 3 → `Enabled = 1`. Run the catch-ups, each until it reports `caught up`
      (SwitchDlpOn: `merge_ercot` 3,600 s, then `merge_ercot_sced` and `merge_ercot_dam_lmp` 28,800 s
      each, one after another). It refuses unless EH3b, EH5b, the three EH6 procs and EH7 have
      completed. Scheduled runs skip a step while the manual run holds its applock. If item 17 shows
      one night is not enough, the scheduled steps' 300/600 s per run continue between nights. Re-run
      the script the next night; Mako stays readable throughout.
9. **Verify.** The comparison shows only classified residue. Each §5.11 refill is present in Mako:
   hub/zone 2025-11-02..12-31; DAM SPP's three fall-back days (25 hours each); ASL 2026-10-30 and
   2024-11-03 HE 2; the 23 SCED intervals and 8 repeated-hour runs; both fall-back postings 2024–2026
   in the four forecast views; the 141 forecast posting-hours of `B_gaps_forecasts.csv` (those the
   vendor still serves). Today's DAM day for tomorrow is in both DAM views after 12:45. No
   `ADDPROC_FAILED`. Grants intact (the two `svc_WindSwpCalc-Dev` grants on the hub/zone tables and the
   two view grants, §13a item 1). A consumer spot-checks. Tell the `'ERCOT Loader Complete'`
   recipients (§13a item 14) that it has stopped (E5), and tell the owner of `ARM\ARM-Power_svc`, which
   polls the DAM SPP view at ~12:30–12:45.
10. **FileDownloader coordination afterwards.** If the DLP FileDownloader port cuts over later, its
    runbook must leave Id 1 inactive (a one-line note added to `docs/runbooks/filedownloader.md`,
    §15). If the port cut over earlier, nothing changes: it simply stops seeing source 1 at step 8.2.
11. **Rollback:** §9.7, per step, downstream first.
12. **Later** (≥ 30 days): EH DropLegacy; drop `arm.usp_CompareArmToMako`. The `API_Info`,
    ExcelParser and FileDownloader rows stay inactive, for audit. The share folder is left as is.

**Support runbook** (goes into `docs/runbooks/ercot.md`):

| Symptom | What to do |
|---|---|
| Run stopped: 401 after refresh / 403 / token failure | Credential or subscription problem. Check `core.Param` `ERCOT/TokenUrl` and `SubscriptionKey` against the vendor portal; rotate there, then update the rows (never in chat) |
| Run stopped: 429 storm | Something else spends the key (§13 item 10), or ERCOT lowered the limit. Lower `RequestsPerMinute` in a config release |
| DAM day failed at 17:07 | ERCOT has not posted, or the endpoint lags. Check the archive/MIS; the next run retries the stable key automatically |
| Run failed with `ercot;api-circuit-open` | `api.ercot.com` is in an outage (slow 500/504/499). Nothing to do: MIS and the dashboard still loaded, and the next run retries. If it persists past a day, check ERCOT's status page and the token host |
| Forecast or ASL unit failed: "missing in data endpoint and archive" | Vendor outage. It retries daily. A posting ERCOT never published, or published short at both sources, is listed in `KnownVendorGaps` (config), with its report, scope, observed row count and a reason |
| Fall-back unit failed: not exactly two archive docs / `_xhr` docId order | Vendor naming changed. Inspect the archive list; do not hand-load |
| Annual unit failed: non-zip body | MIS maintenance or an expired DocID; the next run retries. Never mark it done |
| Shrink guard 51603 | `arm` holds a key the vendor no longer serves. Confirm on the vendor side; if real, run once with `MaxDeleteFraction` raised (on-demand run with a config release), then restore 0 |
| Dashboard shape failure (E4) | The dashboard changed. Compare with API §5 and update the reader; intervals older than ~2 days are lost |
| "Vintage changed" warning | Evidence against the immutability assumption (§13 item 5); report it |

---

## 11. Settings, secrets, watchdog, dispatcher

### 11.1 `Loaders:ERCOT`

Class-default lists are **empty** (the binder appends; the ICE lesson). Validation fails on an empty
or unknown `EnabledReports`.

| Setting | Value | Note |
|---|---|---|
| `ConnectionString` | `Server=ARMH-OPSDB01;Database=ERCOT;Integrated Security=SSPI;TrustServerCertificate=True;` | Windows authentication; no password anywhere |
| `ApiBaseUrl` | `https://api.ercot.com/api/public-reports/` | |
| `TokenUrl` | `SEE_DB` | `core.Param`; the whole B2C URL is secret (its query string carries the credentials) |
| `SubscriptionKeyHeader` | `Ocp-Apim-Subscription-Key` | Name only, not secret; confirmed (§13a item 11) |
| `SubscriptionKey` | `SEE_DB` | `core.Param`; value only |
| `MisBaseUrl` / `DashboardUrl` | `https://www.ercot.com/` / `https://www.ercot.com/api/1/services/read/dashboards/fuel-mix.json` | |
| `UserAgent` | `ARM-DataLoaderPlatform` | MIS serves byte-identical lists and downloads to it and to a browser UA (§13a item 12) |
| `EnabledReports` | `asl`, `lf-study-area`, `lf-weather-zone`, `wpp`, `solar`, `dam-spp`, `dam-lmp`, `sced`, `rtm-hubzone`, `dam-hubzone`, `fuelmix`, `corrections` | |
| `DaysBack` / `SettledAfterDays` | **10 / 10 (explicit)** | Corrections use them too, on the correction-time axis (§5.8); DAM LMP/SCED deviation (§5.10) |
| `RequestsPerMinute` / `Max429PerRun` | 24 / 20 | §6, §4.2 |
| `RecentHours` / `ScedRecentHours` / `RepairAfterMinutes` | 3 / 3 / 120 | §13 items 7, 8 |
| `CorrectionHourCentral` | 8 | ASL D−1 is normally on the endpoint by 07:05 (API §4.1) |
| `AslFirstHourCentral` / `AslDeadlineHourCentral` | 6 / 12 | |
| `DamFirstHourCentral` / `DamDeadlineHourCentral` | 12 / 17 | latest posting seen 16:11 (API §3.3) |
| `ScedSettleHourCentral` / `ScedMaxGapMinutes` | 4 / 15 | |
| `CorrectionsEndpoints` / `CorrectionsFallbackDaysBack` | the four of §5.8 / 200 | ER5; the fallback applies only to an endpoint without a `priceCorrectionTime` range filter (§5.8) |
| `AuditDayOfWeek` / `AuditHourCentral` / `DamLmpAuditDays` / `ScedAuditDays` | Saturday / 3 / 3 / 2 | `null` turns the audit off |
| `FillFrom` (per report) | §5.11 | ER2 |
| `FillMaxUnitsPerRun` (per report) / `RunSoftCapMinutes` / `FillBlackoutHoursCentral` | §5.12 / 30 / [11, 12, 13] | |
| `KnownVendorGaps` / `AllowedExtraFields` | class default `[]` / `{}`; `appsettings.json` ships the measured permanent gaps (RTM 2013-11-03 HE 2 interval 1 `N`, §5.9) plus any the pre-fill SCED reads confirm (§5.11) | Each entry: report, scope (posting, day or year), the observed row count or gap, and a reason. Support levers |
| `MaxDeleteFraction` | 0 | §7.4 |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | **300** / 3 / 5000 | Per attempt. It must exceed the gateway's 240 s cut (§4.2, §13a), so the vendor's 499/504 arrives instead of a client timeout; a DAM LMP page is ~22 MB |
| `SlowFailureSeconds` | 60 | The circuit breaker's threshold (§4.2) |
| `MisMinIntervalMs` | 1000 | |
| `MaxConcurrentWorkUnits` | 2 | |
| `StageBatchRows` / `StaleStageHours` / `ApplyCommandTimeoutSeconds` | 10000 / 24 / 900 | |
| `WorkUnitTimeoutSeconds` | 2400 | A test asserts it exceeds `(RetryCount+1) × HttpTimeoutSeconds` + backoff + `ApplyCommandTimeoutSeconds` (4 × 300 + 35 + 900 = 2,135 s; the EIA lesson). The circuit breaker normally ends an outage's retries long before that. The measured end-to-end time of one DAM LMP day (§13 item 17) must leave at least 2× margin below it |
| `ValidateAfterRun` / `ValidationCommandTimeoutSeconds` | true / 120 | |

### 11.2 Secrets

- `core.Param (LoaderName = 'ERCOT', ParamName = 'TokenUrl')` and `('ERCOT', 'SubscriptionKey')`.
- The owner copies them **in SQL**, never displaying them: `TokenUrl` from `vendor.API_Info.TokenURL`
  of id 22; `SubscriptionKey` = the part after the first comma of `vendor.API_Info.SubscriptionKey`
  (`INSERT … SELECT SUBSTRING(…)`), after §13 item 11 confirms ids 22 and 27–30 share one credential
  (a `HASHBYTES` comparison).
- Never in config, chat, logs or email: `RemoveAllLoggers()` on all three clients; the token handler
  logs neither the URL nor the response; `ErrorTextRedactor` on every quoted body; the B2C URL never
  appears in an exception message the loader raises.
- MIS and the dashboard need no credential.

### 11.3 Platform

- `EnabledLoaders` gets `ERCOT` only after step 2. Until then it is build-only.
- `Watchdog:Loaders:ERCOT` = `{ "MaxGapHours": 3 }` (hourly cadence, 24/7).
- `RunDeadlineMinutes:ERCOT` = 50 (below the hourly cadence; the soft cap keeps fill runs ≤ ~35 min).
- `AdditionalProcessesTimeoutSeconds` stays at 1800; the three steps use ≤ 1,200 s.
- **Dispatcher:** `ScheduleSourceId` 2, cron `7 * * * *` and `17,27,37,47,57 12-13 * * *` (Central).
- **`DATA_VOLUME`:** leave ERCOT out; `RecordsProcessed` counts changes only.

---

## 12. Resume-key and status-matrix check (`.claude/skills/resume-key-and-status-matrix-check`)

| Check | Result |
|---|---|
| 0. Correction horizon | **Pass, with written deviations** (§5.10): 10/10 explicit for ASL, forecasts, DAM SPP; settle-on-complete + audit for DAM LMP and SCED (immutable, volume); DocID tokens for annual files; whole-window fuel mix; 10/10 on the correction-time axis for corrections (§5.8) |
| 1. Settled keys stable; hot keys vary at the intended cadence | **Pass.** Settled keys (`day=`, `postday=`, `fallback=`, `doc=…;pub=`, `cmonth=`) are shared by the settled tier and the fill. Hot tokens `run=yyyyMMdd` / `run=yyyyMMddHH` / `audit=` come from `ScheduleClockUtc`. The probe-gated `fresh` keys complete only on a complete read |
| 2. Legitimate empty reads succeed where required | **Pass** (§5.9): future and not-yet DAM days build no unit; corrections windows may be empty; everything that always publishes fails on 0 rows, including every settled day |
| 3. Malformed requests throw | **Pass.** 400 never retried; injected-default echo, `totalPages > 1`, field-set change, MIS `ResponseFaultList`/empty list and non-zip bodies all fail; DATETIME bounds always carry `T` times |
| 4 / 4a. Auth and key refusal | **Pass.** One token refresh on 401, then run stop; 403 and token failures stop the run; > 20 429s stop the run; two consecutive slow 5xx/499 open the API circuit for the run (§4.2) |
| 5. Provider and validator agree | **Pass**, provided the validator's windows come from the provider's helper (tested) |

**Risks if the configuration is tightened.**
- `RequestsPerMinute` > ~28 invites 429 storms and run stops.
- Moving corrections back to a delivery-date window would miss lags like July 2026's 187.67 days
  (§5.8).
- `HttpTimeoutSeconds` ≤ 240 hides the vendor's 504/499 behind a client timeout (§4.2).
- `DamDeadlineHourCentral` < 17 fails days ERCOT posts late (16:11 seen).
- `FillMaxUnitsPerRun = 0` stops the E3 refill.
- `RecentHours` below the publication lag (§13 item 7) leaves postings to the daily pass.

**Tests to pin.**
- **Keys and windows:** every key format byte for byte; both clocks; recent/daily-pass/settled/fill
  never overlap in a run; the fill runs oldest first and is absent when the history read fails;
  deferral opens no load-log row; the DAM window runs only probe-gated units.
- **Requests:** every query string (DATE vs DATETIME bounds, never date-only); echo mismatch; reversed
  windows refused; `size`/sort per report.
- **Time:** `ErcotTime` against Windows' Central zone 2010–2040; HE 24; fall-back HE 02 N/Y; SCED
  repeated-hour pairs (`01:05:13` N/Y, API §3.5); a spring-gap **instant** refused; the spring-day
  **labels per product** (WPP 1, 2, 4…24 and solar 1, 3…24 both accepted, HE 02 = HE 03 = 08:00Z;
  the wrong product's label and both labels in one scope refused); `ConstructedName` parsing;
  `PublishDate` never parsed as an instant (the 2013 `RTMLZHBSPP_2010` example, API §2.4).
- **Outage:** 499 empty / 504 `GatewayTimeout` / slow 500 are retried; two consecutive slow failures
  open the circuit, start no further API unit, open no load-log row for the deferred units, record one
  `api-circuit-open` failure, and leave the MIS and dashboard pipelines running; a fast 500 does not
  count.
- **Corrections:** the hot window's `To` = (today + 1)T23:59:59; the `cmonth=` keys; the `splmp` shape
  in its own table.
- **E2:** the fall-back hour discarded from data-endpoint reads; the archive pair → flags 0/1; the
  docId-order guard; exactly-two-documents rule.
- **Parsing:** `fields[]` by name with reordered fixtures; the three `hourEnding` forms; price scale
  > 2 fails; XLSX sparse cells and shared strings on the 2025 files' first rows; **the sheet-name
  variants (`Dec_1`, `Jan_1`…, the split RTM 2013 month, `Jan`…) as one stream; the RTM trailer row
  skipped and any other malformed row failing; the 2010 float noise rounded and a real 3-dp price
  failing**; the four archive CSV headers (NP4-742 upper case, NP4-745 mixed case); MIS 105-byte XML
  and `ResponseFaultList` bodies; dashboard offsets.
- **Completeness:** every §5.9 rule with DST-day fixtures (2025-11-02, 2026-03-08, 2026-11-01),
  including the WPP/solar 215/216/217 bands of §13a item 6, the annual point set growing mid-year,
  and a `KnownVendorGaps` entry passing with a warning.
- **Contracts and budgets:** TVPs against `002`; the timeout coupling; `arm` widths ≤ Mako widths.
- **SQL, rollback-only on DEV:** 51601–51605; the guard-0 tombstone refusal; the merge's scope-filtered
  CTE; R5 (identical legacy row untouched, differing one archived then updated, REAL rounding not a
  difference); the cursor resumes; each hotfix's grant post-check rolls back on a missing grant.

---

## 13. Facts to verify before build

All read-only: `SELECT`s, catalog reads, or single API/MIS GETs. Nothing writes to production.

| # | Fact | Why | How (read-only) | If negative / what changes |
|---|---|---|---|---|
| 1 | **Mako catalog** for the 11 tables, 11 views and all writer procs: column types, nullability, identity, PK/index names, compression, triggers, **object-level grants**, `sys.sql_modules.uses_quoted_identifier`; WPP/solar exact column names; DAM LMP `DSTFlag` and SCED `RepeatedHourFlag` stored values (`DISTINCT`); `vendor.ExcelParser_Info_Log`'s report-date column type and the SCED view's `ReportDate` type; `email.usp_Send_Alert` signature | EH1–EH7, mappings, R4 views | `sys.columns`, `sys.indexes`, `sys.identity_columns`, `sys.partitions`, `sys.triggers`, `sys.database_permissions`, `sys.sql_modules`; `SELECT DISTINCT` | Hotfixes adapt. A grant on a build-and-swap table is re-issued in the swap (EH3b/EH5b) |
| 2 | **Duplicates and NULL keys**: DAM LMP on `(DeliveryDate, HourEnding, BusName, DSTFlag)` per month; SCED on `(SCEDTimestamp, RepeatedHourFlag, SettlementPoint)` per month; ASL NULL `DSTFlag` rows; DAM SPP with `DSTFlag` | EH1, EH2, EH4, EH5 | `GROUP BY … HAVING COUNT(*) > 1` per month (DBA's call on timing, or a restored copy) | Owner approves archive-then-delete keeping the lowest `Id` |
| 3 | Every REAL price has ≤ 2 dp and \|x\| < 131,072 | ER3's exact view rounding | `ROUND(CAST(x AS FLOAT)*100, 0) <> CAST(x AS FLOAT)*100` beyond REAL tolerance; `MAX(ABS(x))` per table | Fall back to `ALTER COLUMN … FLOAT` for that table (size-of-data, quiet window) |
| 4 | Archive: hour-01 documents of each fall-back day (2024-11-03, 2025-11-02, 2026-11-01) for NP3-565, NP3-566, NP4-742, NP4-745 — exactly one `_csv` + one `_xhr_csv`, `_xhr` docId higher; archive CSV headers for NP3-565, NP4-742, NP4-745; archive `postDatetime` equals the data `postedDatetime` to the second for WPP/solar | §3.3, §5.3.4 | 4 list calls + downloads | If `_xhr` ever has the lower docId, the guard fails: ask ERCOT which is CST and adjust the rule. If seconds differ, key WPP/solar on the data value matched to the doc by content |
| 5 | NP3-565/566 vintage immutability | Upsert apply, 10/10 | Diff 2 postings: Mako (stored that day) vs the API today | If revised: keep the upsert (it already updates) and the 10/10 pass; record the evidence |
| 6 | WPP/solar row count for a posting whose window spans the spring-forward day (215 or 216) | §5.9 | Postings of 2026-03-06..08 | Adjust the rule |
| 7 | Data-endpoint lag for forecast postings (posted → readable) | `RecentHours`, `RepairAfterMinutes` | Shadow: first-seen minute per posting | Resize |
| 8 | SCED: max gap between consecutive SCED timestamps over 30 days; per-timestamp point-count spread | `ScedMaxGapMinutes`, §5.9 | 30 day reads in the shadow | Resize the rule |
| 9 | Corrections endpoints: exact paths and field names (`_eblmp`, `_splmp`), which fields are range-filterable, history start, key uniqueness incl. `priceCorrectionTime`, lag distribution `priceCorrectionTime − deliveryDate` | §5.8, §8.6 | Catalogue + one full pull per endpoint (≤ ~2.2M rows total, API §3.6) | Adjust descriptors; widen or narrow the 45-day floor to the measured maximum + margin |
| 10 | Token lifetime (`exp`); 401 on expiry; **is the rate limit per subscription key or per IP**; other users of the key at ARM | §4.1, §6 | Decode one token's `exp` (not its claims' secrets); owner asks the key's holders | Shorter cache; if per IP, other ERCOT callers on `ARMH-OPSDB01` share the budget, so lower `RequestsPerMinute` |
| 11 | ids 22, 27–30 share one credential; the header name part of `SubscriptionKey` | §11.2 | `HASHBYTES` comparison; `LEFT(SubscriptionKey, CHARINDEX(',', SubscriptionKey) − 1)` (the name only) | Use id 22's; set `SubscriptionKeyHeader` to the stored name |
| 12 | MIS accepts the platform `User-Agent`; the 2010–2024 annual files share the 2025 headers and sheet names; total size of the 34 documents | §5.6 | One list + one old-year download per report; sum `ContentSize` | Configure a browser-like UA; per-year header variants in the descriptor |
| 13 | The **legacy** FileDownloader reads only `IsActive = 1` rows of `download.FileDownloader_Info`; `download.usp_Sync_Download_Links` never inserts ERCOT rows; the column that deactivates an ExcelParser row. **Verified 2026-12-16 (first two parts):** the deployed `C:\ETL_Tools\FileDownloader\FileDownloader.exe` (built 2026-05-11) contains the query `… FROM Mako.download.FileDownloader_Info WHERE IsActive = 1` (UTF-16 string scan, read-only), as does the GitLab source (`Program.cs:929`). The sync proc's definition never mentions ERCOT. **ExcelParser honours `vendor.ExcelParser_Info.IsActive`:** none of the 15 inactive rows ran in the last 30 days, while 35 of 58 active rows did, and `vendor.v_ExcelParser_Info_Complete` references `IsActive`. (The GitLab source hard-codes an id list with the filter commented out, so it is not what runs.) Fully verified | §10 step 8 | `sys.sql_modules` of the sync proc; the deployed legacy binary's config/strings (read-only); `vendor.ExcelParser_Info` columns | If the legacy ignores `IsActive`: rely on step 8.1 (no new documents) and 8.3 (no parsing); pending queue rows are harmless |
| 14 | Recipients of `'ERCOT Loader Complete'` | E5 notice | `email` schema alert definition | — |
| 15 | Dashboard: do values of an interval change between reads; is the key the interval start; does Mako's backfilled history (2017-01-01 00:05 →, `API_Log_Id = −1`) use interval-end stamps | §5.7, §9.3 | Two reads an hour apart; compare Mako rows around 2025-04-28 | If history is interval-end, document a 5-minute shift in the view comment (no data change) |
| 16 | SQL Server edition and version on `ARMH-OPSDB01` | `ONLINE` index build (EH2), metadata-only adds | `SERVERPROPERTY('Edition')` | Offline builds in the quiet window |
| 17 | **Durations, space, throughput** (DEV, restored or partial copies): EH3a/EH5a populates (70M / 160M rows), EH2 index, one DAM LMP unit end to end, catch-up rows/s, `arm` size after the fill (DAM LMP ~550 days, SCED ~500 days; PAGE) | Windows, `@MaxSeconds`, `WorkUnitTimeoutSeconds`, disk | DEV runs | Split populates and catch-ups across nights (resumable); resize volumes |
| 18 | Consumers of the 11 views and tables outside SQL, and whether any reads `ReportId` | Decision C, ER8 | Query Store / XE (DBA's call); index usage stats | Revisit ER8 |
| 19 | Whether the DAM LMP data endpoint ever serves a partial day | §5.4 guard | Shadow: probe `totalRecords` vs read rows across the 12:3x window | None: the guard fails loudly |
| 20 | First full day of `vendor.ERCOT_LMPSROSNODENP` (`MIN(SCEDTimestamp)`) and its completeness | SCED `FillFrom` | `SELECT MIN(…)`, per-day counts for the first week | Set `FillFrom` to the first complete day |
| 21 | Archive horizon for the four forecast EMILs (oldest doc) | 2024 fall-back refill | `sort` ascending archive list | If 2024-11-03 is gone, that day's second posting stays unrecoverable; document it |
| 22 | `_meta.query.parameters` exact echo format (does it echo `size`, `sort`, `page`?); envelope order (`fields` before `data`) on the large endpoints | §3.5, §7.2 | One request per endpoint | Adjust the echo comparison; buffer to a temp file if `data` can precede `fields` |

## 13a. Verified 2026-12-17

**How it was done.** Every check was read-only:
- Mako `SELECT`s and catalog reads, run serially, chunked on the clustered keys, `MAXDOP 2`, 300 s
  cap, all before the DAM window; the longest query took 33.9 s;
- keyed `api.ercot.com` GETs through the redacting helper, paced ≥ 6.5 s apart;
- 84 MIS GETs and two dashboard reads.

Nothing was written to `ARMH-OPSDB01`. The evidence is in `scratchpad\probes\ERCOT\verify\`
(gitignored):
- `A_catalog.md`: Mako catalog, consumers, space;
- `B_census.md`: duplicates, precision, SCED cadence, gaps;
- `C_api.md`: API, archive, MIS, corrections, endpoint health;
- `D_main.md`: token, credential, email, edition, dashboard.

**`api.ercot.com` was in an outage for the whole API part** (from at most 15:24Z to at least 17:58Z,
§2). So no new keyed data was obtained. Where the same facts are published elsewhere, they were
measured there instead: MIS serves the archive's documents, and Mako holds the data endpoint's rows.
The remaining API calls are queued (§13a "Still open").

| # | Verdict | Result | Design change |
|---|---|---|---|
| 1 | CONFIRMED, with corrections | All 11 tables and views exist. No triggers, FKs, checks, CDC or temporal tables, and **no DEFAULT on any table**. `RecordDate` is on 8 of 11 tables (none on DAM SPP or either hub/zone table). LFSA's PK is named `PK_Seven_Day_Load_Forecast`. DAM LMP `ReportId` is `int NOT NULL` (in no index). The DAM/RTM hub/zone procs lack `XACT_ABORT`. SCED `ReportDate` is `varchar(50) NOT NULL` and equals `CONVERT(varchar(19), SCEDTimestamp, 120)` in 30/30 files. `V_Fuel_Mix` has stale metadata. **No object-level grant on any build-and-swap table**: grants exist only on the two hub/zone tables (`ARM\svc_WindSwpCalc-Dev`) and on two views | §9.2 (`RecordDate` only where present; INSERT supplies every NOT NULL column), §9.3, §9.5 (EH1 `XACT_ABORT`; EH3a column order and PK name; EH4 `ReportId`; EH5 NOT NULL keys, `ReportDate` cross-check), §9.6 |
| 2 | CONFIRMED | **No duplicate and no NULL key** in DAM LMP (250.1M rows), SCED (160.5M), ASL or DAM SPP. Stored flags: DAM LMP `DSTFlag` and SCED `RepeatedHourFlag` are `'N'`/`'Y'`; DAM SPP holds only `'N'` | EH1/EH2/EH4/EH5 refusals pass; there is no archive-then-delete for the owner to approve. §9.3 flags |
| 3 | CONFIRMED | Every stored price is the REAL image of a 2-dp value. The largest is 26,956.60, ~4.9× below 131,072 | ER3 holds as decided |
| 4 | PARTIAL | 2 of 12 fall-back pairs measured (NP4-742 2025, NP3-566 2026). Each is exactly 1 `_csv` + 1 `_xhr_csv`, **with the `_xhr` docId higher**. Pair values differ (759/768). Document `postDatetime` = data `postedDatetime` to the second (48/48 + the WPP 2025 pair); `ConstructedName` runs 0–1.3 s later. The pair shares one second in 2 of 6 cases. All four archive CSV headers obtained (via MIS, the same files) | §3.3, §5.3.4 (posted time; the archive alone defines the pair; header maps per report) |
| 5 | CONFIRMED (no "API today" diff) | Published CSV = Mako in 29,184/29,184 values (4 postings). 0 of 382 postings changed over 2–9 daily legacy re-reads. **Side finding:** the data endpoint omitted two published LF postings from every read for 3–5 days | §2, §5.3 (archive repair is routine), §6 |
| 6 | CONFIRMED 215; fall-back rule NEGATIVE | 215 rows when the window holds the absent spring label. On the fall-back side, 217 rows **only** for postings F 01:55 CST … F+2 00:55, whose backward part holds both HE 02s; otherwise 216. **Solar labels the spring day 1, 3…24; WPP (like ASL, LF, annual) 1, 2, 4…24.** Short postings exist at the source (WPP 2026-03-10 21:55, 187 rows; 2026-11-05 15:55, 148) | §3.2 (per-product spring labels; the old rule would refuse WPP/ASL/LF HE 02), §5.9, `KnownVendorGaps` |
| 8 | CONFIRMED (30 days), PARTIAL (history) | Last 30 days: max gap 5.88 min, 288–298 runs/day, point count constant within each day. Whole history (503 days): 10 gaps > 15 min (65 min on 2026-01-08; three 10:30 → 10:47 gaps that look like a vendor pattern); 278–321 runs/day; the point count steps mid-day twice | Keep `ScedMaxGapMinutes` 15 and ±1%, with no exact-count or run-count rule (§5.9); read the 10 days from the API before the fill (§5.11) |
| 9 | **NEGATIVE** for the 45-day floor; PARTIAL overall | Paths confirmed from the catalogue. All 32 MIS correction documents of 180 days (1.97M rows) were measured. **RTM lag up to 185.67 d (SPP) and 187.67 d (SP LMP)**; DAM 2.42 d. Natural keys are unique without the correction time. **RTM `splmp` has no delivery date** (keyed on `SCEDTimestamp`). `PriceCorrectionTime` = the publication day, 0.1–6.9 h after posting, in 32/32 documents | §5.8 rewritten: correction-time windows, 10/10, `cmonth=` keys; §8.6 two tables; ER5 revised (below) |
| 10 | CONFIRMED (lifetime) | `exp − iat` = 3,600 s. The B2C host answered throughout the outage. Per-key vs per-IP limit and other holders of the key are **owner questions**; 0 × 429 in 14 paced probes | §4.1 |
| 11 | CONFIRMED | ids 22, 27–30 are all active and share one `SubscriptionKey` and one `TokenURL` (equal SHA2_256). Header name `Ocp-Apim-Subscription-Key` | §11.1, §11.2 as designed |
| 12 | CONFIRMED (UA, size), PARTIAL (variants) | UA accepted (byte-identical to a browser UA). 34 documents = 243,424,866 bytes. Headers identical in every sheet of every year. Sheet names vary (`Dec_1`; `Jan_1`…; RTM 2012–2016 split months at a row limit mid-interval; `Jan`… from 2017). One stray trailer row in each RTM 2011–2021 file. Point sets grow (`LZEW` 2012-02-24, `HB_PAN` 2019-04-05/06). Only 2010 has float noise. Vendor gap: RTM 2013-11-03 HE 2 int 1 `N` | §5.6, §5.9, §7.3 |
| 13 | CONFIRMED (2026-12-16) | See the §13 row | — |
| 14 | DONE | `email.Alert_Info` Id 23, active, sent daily ~12:40 (30 in 30 days), only by `staging.usp_ERCOT_DAM_Settlement_Point_Prices_Process`. Recipients: two contractors, one employee, and **`powerbi_svc@armenergy.com`**, a service mailbox | Open owner question (below) |
| 15 | CONFIRMED (immutable); the start/end question cannot be settled | Two reads an hour apart: 0 changed cells over 401 intervals, including one read a minute after its stamp. Mako's backfill and live rows share one convention (no 2025-04-28 shift). Against GridStatusIO, Mako's stamps align with interval END until **2026-08-27 16:00 CT** and START after it. 72 days lack the 00:00 row (gaps, not shifts) | §5.7 (`GenDateTime` verbatim; no derived start), §8.4, §9.3, §9.6 comment |
| 16 | DONE | SQL Server 2022 16.0.1165.1 RTM, **Standard Edition** | No `ONLINE` builds; every column add on a big table nullable (§9.5) |
| 17 | Space only | Mako is 2.08 TB with 40 MB free in the file. **F:\ has 313 GB free (6.1%)**, shared with tempdb. SIMPLE recovery; instant file initialization ON. The swap sources reserve 17.3 GB. EH2's index is ~650 MB | Size the `ERCOT` database against F:\'s 313 GB or place it elsewhere; a pre-grow before EH3a/EH5a is the DBA's option. Durations still need DEV |
| 18 | PARTIAL | Query Store is OFF. BlitzCache/BlitzWho history shows **`SELECT *` on the LFWZ, WPP and solar tables**, direct reads of the DAM SPP and both hub/zone tables, and `ARM\ARM-Power_svc` polling the DAM SPP view at ~12:30–12:45. **No reader of `ReportId`, SCED or DAM LMP** in 35 days | §9.5 EH3a column order, §9.9 (notice names the tables), §10 step 9; ER8 stands |
| 20 | **NEGATIVE** for SCED; CONFIRMED for DAM LMP | SCED starts **2025-08-01 00:00:12**, a complete day (320 runs × 1,034 points), not ≈ 2025-08-06. DAM LMP runs 2025-06-18 → 2026-12-17, 548/548 days, no gap | SCED `FillFrom` 2025-08-01 (§5.11); ER2 text revised (below) |
| 21 | NOT MEASURED (outage) | Other archives reach 2014/2017, and the 2025 and 2026 pairs were listed, so 2024-11-03 is very likely still archived. Unproven | None until measured |
| 22 | CONFIRMED (60 earlier responses) | `size`, `page`, `sort` and `dir` are never in `parameters` (seen only as `pageSize`, `currentPage` and `sortedBy`). Filters are echoed verbatim. A custom `sort` replaces the whole default composite. `fields` precedes `data` in every response, including the 16.7 MB SCED one | §3.5 (echo compares filters only; no `sort` sent), §5.4, §7.2 |

**Gap census (feeds E3, B §5).**
- DAM SPP and DAM LMP match the design's known gaps exactly.
- ASL adds 2024-11-03 HE 2.
- SCED adds 8 repeated-hour runs.
- **The four forecasts lack 141 posting-hours since 2025-01-01**: the design had listed only the
  fall-back postings.
- **Fuel mix lacks ~525 interval slots**, all unrefillable.

§5.11 and §10 carry the lists.

**Decisions revised by measurement** (accepted 2026-12-17; their text is revised here, not re-opened):
- **ER2:** SCED's first full day is **2025-08-01**.
- **ER3:** holds. 0 failures; maximum 26,956.60.
- **ER5:** the same four endpoints, but RTM `splmp` is SCED-keyed with no delivery date. So Mako gets
  **two** new tables: `vendor.ERCOT_Price_Corrections` for DAM `spp`/`eblmp` and RTM `spp`, and
  `vendor.ERCOT_SCED_Price_Corrections` for RTM `splmp`, each with its view. The window moves to
  `priceCorrectionTime` (§5.8).
- **ER11** stands, now on measured ground: DAM LMP has no gap and no duplicate, and SCED's settle
  rules fit the 30-day data with a wide margin.

**Open owner questions.**
- **ER13 and `powerbi_svc@armenergy.com`.** The completion email has a service-mailbox recipient.
  That is the pattern of a flow that refreshes a Power BI dataset when the mail lands. If so, ER13 (the
  email stops at the switch) would break that refresh silently.
  - The alternative: `merge_ercot` sends the same alert through `email.usp_Send_Alert 'ERCOT Loader
    Complete'` once per delivery day, when a DAM SPP day first lands in Mako. It is a small,
    self-contained addition.
  - Either way, ask the mailbox's owner.
- **Item 10:** who else holds the ERCOT key, and whether ERCOT limits per key or per IP.

**Still open.**
- **Needs the API** (queued, serial, outage-aware:
  `scratchpad\probes\ERCOT\verify\C\scripts\RunQueue.ps1` over `queue1.tsv` and `queue2.tsv`):
  - item 4's other 10 pairs;
  - item 5's "API today" diff;
  - item 9's all-history pulls (history start, all-time key uniqueness and lag). The `_eblmp`/`_splmp`
    field names were confirmed by the first live run on 2026-12-18 (§8.6). Both answered a
    `priceCorrectionTime` range request with data rather than a 400, so the range filter works there too;
  - item 21;
  - item 22's fresh `size`+`page`+`sort` requests;
  - the 10 SCED gap days of §5.11.
- **Needs the shadow or DEV:** items 7, 17 (durations and throughput) and 19.

None of these blocks the SQL or the code. Each lands in a descriptor value, a `KnownVendorGaps`
entry or a setting.

---

## 14. Risks

- **Fuel mix is a dashboard (E4).** Any change arrives as HTTP 200; ~2 days of history means a
  multi-day outage loses data for good.
- **Mako growth and rebuild windows.** EH3/EH5 need space for `_New` beside the live tables and a
  multi-night populate; DAM LMP and SCED `arm` tables are hundreds of millions of rows (§13 item 17).
- **R5 and R2 are new in the merge procs** (cursor table, write-only-when-different). They are
  covered by DEV tests, but a cursor bug would skip rows silently; validator and P9 checks are the
  backstop.
- **The `_xhr` naming convention** is ERCOT's, undocumented; the docId-order guard fails loudly if it
  changes.
- **Correction lag is unbounded** (E1): measured up to 187.67 days. Windowing on correction time
  (§5.8) makes the lag irrelevant. That rests on `PriceCorrectionTime` being stamped on the
  publication day (32/32 documents) and on the API filtering it by range (seen on `_spp` only).
- **Multi-hour API outages** (2026-12-17, ≥ 2.5 h): the circuit breaker bounds the cost. The
  freshness of the API reports is lost for the duration. MIS and the dashboard are unaffected.
- **The data endpoint omits published postings for days**; the archive repair is the only remedy,
  so the archive is load-bearing, not a fallback.
- **REAL stays in four tables (ER3):** direct table readers still see single-precision values; only
  the views are exact.
- **The `'ERCOT Loader Complete'` email stops** (E5). Anyone using it as a "DAM is in" signal must
  switch to the data or the failure email. One recipient is the service mailbox `powerbi_svc`
  (§13a, open owner question).
- **F:\ is 94% full** (313 GB free, shared with tempdb). The `arm` node-price tables and the swaps'
  `_New` copies compete for it (§13a item 17).
- **One API key** for all eleven reports; an unknown co-user can trigger run stops.
- **MIS maintenance Thursdays** can delay a Sunday annual file by a run or two; validator check 5
  catches anything longer.
- **Data lives in two places**, `ERCOT` and Mako, as for every loader.

## 15. Deliverables by stage

- **DATABASE_DEVELOPER:**
  - `sql/ERCOT/001_CreateERCOTDatabase.sql`: line 1 `USE [master];`, then `USE [ERCOT];` for the
    objects and the `CentralCalendar`/`FuelMixFuel` seeds;
  - `002_CreateERCOTTvpTypes.sql`, `003_CreateERCOTProcedures.sql` (stage/apply/discard, `vw_Mako_*`,
    validators), `004_CreateERCOTComparison.sql`;
  - `999_DropERCOTObjects.sql` (`arm` objects only);
  - `sql/ERCOT/005_MergeERCOTToMako.sql`, `006_MergeERCOTScedToMako.sql`, `007_MergeERCOTDamLmpToMako.sql`
    (EH6, the three merge procs, each `USE [Mako];`; run at the cutover, not with 001–004);
  - `sql/ERCOT/hotfixes/`: EH1, EH2, EH3a/b, EH4, EH5a/b, EH7, DropLegacy, each
    starting `USE [Mako];`, archive-first, grant post-checked;
  - `sql/Core/hotfixes/<date>_AddERCOT.sql` (`USE [DataLoaderPlatform];`, schedule disabled + ENABLE);
  - every `IF`/`SELECT` per `sql-formatting`; every script parse-checked.
- **CODER:**
  - `src/DataLoader.ERCOT/`; `appsettings.json` entries outside `EnabledLoaders`;
    `tests/DataLoader.ERCOT.Tests/` (§12);
  - `docs/runbooks/ercot.md`, per the org README/RUNBOOK rule: ownership, environments, data, a
    diagram (api.ercot.com / MIS / dashboard → `arm` → `vw_Mako_*` → three merge steps → eleven Mako
    tables + corrections → views), §10 and the support runbook;
  - a note in `docs/runbooks/filedownloader.md` that Link source 1 stays inactive after the ERCOT
    switch (§10 step 10).
- **CODE_TESTER:** module tests (Core unchanged).
- **DATA_QUALITY_VALIDATOR:** only after step 2; ERCOT is build-only until then.

---

## 16. Open decisions (owner)

**All seventeen were accepted by the owner on 2026-12-17 as proposed.** Where §13 measures a fact a
decision rests on (ER3 on item 3, ER2 on item 20, ER5 on item 9), the measured value is recorded in
§13a and the decision's text is revised there, not re-opened.

| # | Decision | Decided |
|---|---|---|
| ER1 | Merge procs | **Three steps**: `merge_ercot` (everything but the two node-price tables), `merge_ercot_sced`, `merge_ercot_dam_lmp`; orders 1–3, `@MaxSeconds` 300/300/600 |
| ER2 | Fill range for DAM LMP and SCED | **From Mako's own first day** (DAM LMP 2025-06-18; SCED its first full day, **2025-08-01**, §13a item 20). Going back to the API start (2023-12) adds ~262M + ~200M rows to `arm` and Mako (estimates); it is a `FillFrom` change later. All other reports fill from the API start (E3) |
| ER3 | REAL price columns (four tables, ~287M rows) | **Keep REAL; the views return `ROUND(CAST(x AS FLOAT), 2)`**, exact under §13 item 3; `arm` refuses prices with > 2 dp. Alternative: `ALTER COLUMN … FLOAT` on the three smaller tables in the quiet window |
| ER4 | E2 in Mako | **`PostedRepeatFlag` in the four forecast PKs by build-and-swap (EH3)**, appended to the views; legacy ambiguous-hour rows archived and replaced from the archive pair |
| ER5 | Corrections scope and Mako table | **Load DAM `spp`/`eblmp` and RTM `spp`/`splmp`; add `vendor.ERCOT_Price_Corrections` + view in Mako** (schema `vendor`, inheriting its grants). *Revised by measurement (§13a):* `splmp` is SCED-keyed, so it gets its own `vendor.ERCOT_SCED_Price_Corrections` + view; windows on `priceCorrectionTime` |
| ER6 | SCED Mako table | **Build-and-swap with the natural PK, `PAGE`, a `ReportDate` column filled once from `ExcelParser_Info_Log`; duplicates archived; `Id`s kept** |
| ER7 | DAM LMP Mako table | **In place, metadata-only; no unique index; day-scoped merge on the clustered prefix**; refuse on duplicates found by the census |
| ER8 | `ReportId` on DLP rows | **NULL** (made nullable); it is an ExcelParser log id |
| ER9 | Fuel mix in Mako | **`DSTFlag` added to the PK in place; storage sub-series appended; fuels nullable; `monthlyCapacity` `arm`-only** |
| ER10 | Cadence | **`7 * * * *` + `17,27,37,47,57 12-13 * * *`** (34 runs a day) |
| ER11 | DAM LMP / SCED horizon | **Settle on first complete read; weekly audit of 3 / 2 days** (written deviation, §5.10) |
| ER12 | Merge refinement R5 (cursor table, legacy rows written only when different, pre-images archived) | **Yes**, for all three procs |
| ER13 | `'ERCOT Loader Complete'` email | **Stops at the switch (E5)**; the DAM-deadline failure email replaces it; the P8-patched legacy proc keeps it, success-only, for a rollback. ⚠ Re-asked in §13a: a recipient is the service mailbox `powerbi_svc` |
| ER14 | Unknown API field | **Fail the unit** (API doc §8), with `AllowedExtraFields` to accept a reviewed addition. Alternative: warn and continue (Gaslytics) |
| ER15 | Switch grouping | **All three steps in one evening window**; FileDownloader source 1 is deactivated only when every Group B row is off |
| ER16 | `arm` retention for the node-price tables | **Keep everything**; revisit at 12 months with the measured size |
| ER17 | Forecast fill depth | **Full API history (2023-12-11 →, ~4,400 requests, ~11 GB, estimate)**, so every gap and fall-back posting is found by data, not by census. Alternative: fall-back days only |
