# PGE loader: design (replaces `API_Loader` rows 8, 9, 10, 11)

Status 2026-12-16: stage 2 (design). The owner accepted PG1–PG10 and X1–X4 on 2026-12-16 (§16); the
pre-build checks are in §13a and this revision applies them (PG11–PG12 in §16a are new). Nothing is
built or deployed, and the `PGE` database does not exist yet. Vendor facts come from `docs/apis/PGE.md`, cited as "API §n"; SoCalGas facts and the shared
Mako contract from `docs/design/SoCalGas.md`, cited as "SoCalGas §n". Any number this design needs that
those docs do not give is listed in §13 as a fact to verify. Cadences, caps, timeouts and sizes chosen
here are design settings or labelled estimates. Nothing is invented.

PGE is the fifth of six modules absorbed from `etl-tools\API_Loader`
(`docs/design/ApiLoaderAbsorption.md`). Patterns P1–P9 (`docs/design/Gaslytics.md` §0) are binding;
R1/R2 (Eurostat) and R4 (TCEnergy) are reused.

**Shared Mako target.** PG&E and SoCalGas write the same table, `vendor.Operations_Forecast`, its five
lookups and its 12 views. **The normative contract is SoCalGas §9.1–§9.6, and the one-time shared
hotfix is SoCalGas §9.10 (SH1–SH3).** §9 below restates what PGE relies on and adds only PG&E-specific
rules. If the two docs ever disagree on a shared rule, SoCalGas.md wins and this doc is corrected.

**Binding inputs and where each is met**

| Input | Met in |
|---|---|
| A. Mako tables and views keep working, fed by `Mako.DLP.merge_pge` after each run | §9. One step, SourceIds 6–9 only |
| B. History stays in Mako; nothing copied | §5.6. `arm` holds what the archive serves; legacy forecast vintages stay in Mako only |
| C. Corrected values | §9.4–§9.6: adopted actuals rewritten from the archive, zero placeholders excluded, temperatures exact, `real` → `FLOAT` (SoCalGas §9.5) |
| S1. Both modules are built; usage checked after cutover | §10 step 10 |
| S3. Use PG&E's JSON endpoints (they carry the plan number) if they match the archive numbers | §5.2: gated by J0 (documentation) and J1 (match). The archive is the shipped source until both pass; `arm` already has the plan columns |
| S4. Backfill PG&E actuals to 2015 | §5.3: settled-month fill from 2015-01-01, both endpoints, then adopted into Mako sources 7 and 9 |
| Version detection: store a version only when content changes | §7.4: forecast versions by content hash; actuals mirror and update only on change |
| Conventions: own DB via `001`, `arm`, typed tables, TVP→apply on change, Central times, watchdog, dispatcher, outside `EnabledLoaders` until the SQL is deployed | §3, §8, §11 |

---

## 0. Patterns applied

| # | Pattern | How PGE applies it |
|---|---|---|
| P1 | Staged scope mirror | Core's `StagedScopeWriter`, unchanged. Scopes: one endpoint × gas-day range (actuals), and one endpoint × issue day (a forecast read). Header values (fetch instant, horizon, content hash, plan identity) are apply scope parameters |
| P2 | One scope object per unit | `ArchiveScope(Endpoint, From, To)` builds `start_date = To, end_date = From` (the archive counts **backward** from `start_date`, API "Request parameters"), the expected date set, and the apply's `@GasDayFrom`/`@GasDayTo`. The forecast scope adds the allowed horizon clip |
| P3 | Request ledger | **Not used** (written deviation, as TCEnergy). Public, anonymous, no published limit; ~190 tiny requests a day (§6). 403/429 stop the run |
| P4 | Settled-zone fill | Settled calendar months per endpoint from `ActualHistoryStart` (2015-01-01, S4), oldest first, paced |
| P5 | Database bootstrap | As specified, Mako's collation. Deviation: forecast versions are immutable (no `IsDeleted`) |
| P6 | Mako merge proc plus deletes | `DLP.merge_pge` (§9.3), R2 cursor over touched gas days and issue days, plus a bounded eligibility sweep (§9.3). Deletes are mirror deletes inside one owned scope |
| P7 | Mako hotfix checklist | Shared SH1–SH3 (SoCalGas §9.10, run once) plus PG-H1–PG-H3 (§9.6), in place only |
| P8 | Rollback-compatible legacy procs | The four PG&E wrappers only call the generic proc, which SH1 patches. Nothing PG&E-specific to patch |
| P9 | Shadow comparison | `arm.usp_CompareArmToMako` with four pairs, plus the forecast-capture gate (§10 step 5) |

**Core impact:** none beyond SoCalGas's `UsPacificTime` (SoCalGas SC6), which PGE uses unchanged.

---

## 1. Legacy being replaced (detail in API §4)

`\ETL Tools\API Loader` reads `Mako.vendor.API_Info` ids 8–11: actuals read **once** per gas day at D+2
08:05 PT, forecasts once a day at 08:05 PT, all appended to `vendor.Operations_Forecast` through the
generic proc. The table, lookups and the four PG&E views (plus four `_OLD` views on the dead sources 2/3)
**stay**, fed by the merge step.

| Legacy defect (API §4.6) | New behaviour |
|---|---|
| 1. Storage inventory read before publication and stored as 0 forever: **57 gas days** (2023 1, 2024 3, 2025 6, 2026 47, of which 31 before 09-14 as `Balancing Gas / Total` and 16 after as `Working`; §13a item 4) | Actuals re-read hourly (recent), daily (hot) and weekly (audit). Zero placeholders are flagged in `arm` and never reach Mako (§5.4). Adoption rewrites the legacy zeros (§9.2) |
| 2. Gas day 2026-08-23 stored as 31 zeros | Same: an all-zero column is a placeholder; adoption rewrites it with the archive's values |
| 3. `PG&E Total Gas in Storage` changed meaning on 2026-09-14 | `arm` stores the archive's three inventory rows for all history; Mako source 7 follows the vendor's current rendering (§9.5, PG4) |
| 4. 30% of forecast vintages are yesterday's plan labelled as today's | A read whose horizon has not reached D+3 is "plan not yet posted" and stores nothing (§5.2) |
| 5. Missed forecast days are unrecoverable | Still true (vendor). 15-minute polling all day makes a miss far less likely; a day with no plan captured alerts (§8.5) |
| 6. `real` stores 48.3 as 48.29999924 | `arm` is `DECIMAL`; Mako becomes `FLOAT` (SoCalGas §9.5); PG-H1 rounds legacy temperatures back to one decimal |
| 7. Naming drift (`COMPOSITE TEMPERATURE`, `TOTAL`, the row-12 mislabel) | Seeds map positions to the stored Mako names; `arm` keeps the vendor's labels (§8.1) |
| 8. A layout change completes with 0 rows | Exact date-line and label-sequence assertions; anything else fails loudly (§4) |
| 9. No errors ever logged for ids 8–11 | Every failure reaches `core.LoadLog`, the failure email and the watchdog |

---

## 2. Vendor behaviours the design depends on

All verified in the API doc unless marked.

- **Endpoints:** `/bin/pipeline/storageactivityarchive` and `/bin/pipeline/supplydemandarchive`,
  tab-separated text, one column per gas day, no auth, CDN in front (`X-Served-By: cache-dfw…`,
  `Cache-Control: no-cache, no-store`; saved headers `scratchpad\probes\PGE\raw\*.hdr`). No `ETag`.
- **The range counts backward from `start_date`:** N = |end − start| + 1 days ending at `start_date`,
  descending, whatever `end_date` is. To read A..B send `start_date=B&end_date=A`.
- **Silent traps:** days past the published horizon are dropped silently; a request entirely past it
  returns an empty date line with value-less labels; no or partial parameters return the 8 days ending
  yesterday; a malformed date answers **301 to `/en/errors/500.html`** (storage) or **200 with 0 bytes**
  (S&D).
- **Shapes:** storage 16 data lines in 4 sections (section header lines have no tab; six labels repeat,
  so the section is part of the identity); S&D 31 lines, sections by position (7 labels repeat). Same
  labels on all 143 sampled days 2015–2026, DST days included.
- **Tokens:** thousands commas present or absent within one row; `-0`; one decimal on Composite
  Temperature only; `N/A` on Base and Total gas for gas days ≤ 2026-08-24.
- **Meaning of a column on day D:** D+1..D+3 the current plan; D today's plan estimate; D−1 provisional
  or `0` ("all numbers in this column will appear as 0" until released mid-morning); ≤ D−2 actuals.
  **A past date returns the actual, never the forecast published for it.**
- **Horizon roll:** the archive reaches D+3 only after the day's first plan posts ("posted by 8:00 AM";
  plan 1 for D+1..D+3 was posted at 07:34 AM PT on 12/16, §13a item 6); before that it stops at D+2.
  Later plans of the day are served too, but the archive does not say which plan it shows. On 12/16
  plan 3 posted at **04:24 PM PT** and the JSON then announced `NextUpdate "11:00 PM PT"` (01:00 CT,
  §13a item 1): an announcement, not an observed posting.
- **Revisions:** S&D actuals were final by D+2 (1,829/1,829 cells). Storage `Working`/`Total` were 0 at
  D+2 on 10 of 59 days and changed later on 2 more; how late is unmeasured.
- **Template change 2026-09-14:** the archive now renders all history with Working, Base and Total;
  Total = Working + Base held on 60 of 61 days.
- **History:** the archive serves days before 2015 too (12/2014 and 01/2010, §13a item 3); the backfill
  starts at 2015-01-01 (S4, PG8). 61-day ranges work.
- **Legacy forecast zeros:** legacy forecast vintages hold 0 for `Imbalance Gas in Storage` in all 3,655
  cells, for `PG&E Total Gas in Storage` in every D+1..D+3 cell and 632 of 987 D cells, and for
  `Working` (from 2026-09-16) in every D+1..D+3 cell and 55 of 92 D cells; `Base` is never 0. Today's
  archive and JSON show the same zeros for D+1..D+3 (§13a item 9). The forecast does not forecast storage
  inventory; the zeros are placeholders (§5.4).
- **The live JSON servlets** `/bin/pipeline/supplydemand` and `/storageactivity` (API Open question 2),
  partly documented in §13a item 1 (J0 still pending):
  - both return the **same bytes**: an array of 7 `{"PlanData": …}` objects, **one per gas day** D−3..D+3,
    each with `whichDay` (`Today (3)` = plan number in parentheses, or `F`), 79 scalar fields and
    `Additional_Data` (`Auto_Generated.Day[5]` with `Plan_Num` int or `"F"` and `TimeStamp`
    `yyyy-MM-dd HH:mm:ss.fff`; `Other_Info` with `Posted_Date`, `Posted_Time`, `Plan`, `NextUpdate`);
  - **each element carries its own posting identity** (on 12/16: D plan 1 at 09:34 AM, D+1..D+3 plan 1
    at 07:34 AM, later plan 3 at 04:24 PM for D..D+3; plan 2 never seen);
  - value types drift (ints, decimals, comma strings such as `"1,453"`, `"n/a"`; 8 fields switch type
    between elements), and the response has **no `Content-Type` header**;
  - one same-run comparison matched 37 of the 47 archive rows to one JSON field each with equal values on
    all 7 days; 9 rows were 0 on all days and could not be identified; **`Inventory Change` has no JSON
    field** (§13a item 2).

---

## 3. Time

- **Gas days** are Pacific dates (the page's "7:00 AM to 7:00 AM" gas day), stored as `DATE` as
  published. The archive has no hours, so DST changes no shape.
- **"Vendor today" (T)** is the Pacific date of `StartedAtUtc`, via `UsPacificTime` (SoCalGas §3.1: the
  US 2007 rule coded explicitly, never an OS lookup, never "Central − 2 h"). With the cron in §5.1
  (07:12–01:57 CT = 05:12–23:57 PT) T is the Pacific date throughout: the 00:12–01:57 CT runs fall on
  the **next** Central date but still read issue day T (22:12–23:57 PT), which is what catches an
  11:00 PM PT plan for the right day (§5.1).
- **Vendor stamps** exist only in the JSON (`TimeStamp` as `yyyy-MM-dd HH:mm:ss.fff`, `Posted_Time`),
  presumed Pacific (§13 item 1, pending).
  If J0 adopts them they are converted with the same rule table, stored Central `DATETIMEOFFSET(0)` with
  the text, and never fail a unit.
- **Keys** use `ScheduleClockUtc` in Central; windows use T. `DateFrom`/`DateTo` are ignored.
- **The forecast vintage's report date** is the issue day = T at the read (the legacy used the Central
  run date, which is the same date at every hour it ran).

---

## 4. Status matrix (both archive endpoints)

Redirects are **not followed** (`AllowAutoRedirect = false`), so the storage 301 is seen as a 301. Polly
retries only 408, 502, 503 (without `Retry-After`), 504, per-attempt timeouts, resets, DNS and TLS
failures. Streams are capped at `MaxResponseBytes` (256 KB; a 61-day S&D body is ~8 KB).

| Response | Meaning | Action |
|---|---|---|
| 200 `text/plain`, date line = the requested set exactly, label sequence = the seed exactly | Data | Parse, stage, apply |
| 200, forecast unit, date line = T..T+2 (T+3 dropped) | Today's plan not yet posted (horizon not rolled) | **0-row success**, note "plan not yet posted". Nothing stored (fixes defect 4) |
| 200, forecast unit, empty date line | Not published | 0-row success with a warning (T itself should always be served) |
| 200, actual unit, any date missing or an empty date line | A past day not served | Fail |
| 200 whose dates are the default 8 days or any other set | Parameters ignored or swapped | Fail, no retry in this run |
| 200 with 0 bytes | S&D malformed request (a bug; dates are formatted by code) | Fail, no retry |
| 301 (any `Location`, typically `/en/errors/500.html`) | Storage malformed request | Fail, no retry |
| Other 3xx | Not followed | Fail |
| 200 with a label, section header or row-count mismatch, a token outside the grammar, or `N/A` on a row that does not allow it | Layout change | Fail loudly |
| 403, 429, or 503 with `Retry-After` | CDN/WAF or throttling | **Stop the run**, no retry |
| 408 / 502 / 503 / 504, timeout, reset | Transient | Polly, then fail |

The JSON servlets get their own matrix in the J0 addendum before any of them is requested (§5.2).

---

## 5. Work units

### 5.1 Clocks and cadence

**Dispatcher cron (Central): `12,27,42,57 0-1,7-23 * * *`**, 76 runs a day (design setting; PG9 as
extended by PG11, §16a).
- **15 minutes** because forecast versions are only capturable live (API §3.1) and postings land at
  irregular times (plan 1 at 07:34 and 09:34 AM PT, plan 3 at 04:24 PM PT on 12/16, §13a item 1). A 4-day
  body is ~0.6 KB (storage) / ~1.1 KB (S&D), so the cost is negligible.
- **07:12 CT (05:12 PT) start:** well before plan 1 ("by 8:00 AM").
- **The late window, 00:12–01:57 CT (22:12–23:57 PT), catches the announced 11:00 PM PT update the same
  night** (§13a item 1). Without it the last read would be 21:57 PT, and a plan posted at 23:00 PT would
  be lost for its issue day: by the next morning the archive serves the next day's horizon, and a
  forecast cannot be re-read for a past issue day (API §3.1). So "catch it next morning" is not
  possible; the window is extended instead. These runs read issue day T = the Pacific date (§3), not the
  Central one. Only forecast units run in them (§5.3's actual tiers are gated to 7..23 CT). A plan posted
  after 23:57 PT, should one ever appear, is still missed; §13 item 6b measures it.
- On the Central fall-back night the 01:xx hour runs twice, and the second pass is NOT skipped. Central
  falls back at 07:00 UTC, two hours before Pacific (09:00 UTC). So the first pass (01:xx CDT, 06:xx UTC)
  is 23:xx PDT on Saturday, issue day Saturday. The second pass (01:xx CST, 07:xx UTC) is 00:xx PDT on
  Sunday, issue day Sunday. Its `fc;…;issue=` token is new, so its keys are new and it runs. It is
  harmless: the archive still shows Saturday's plan, whose horizon stops at Sunday + 2, so every such
  read is "plan not yet posted" and stores nothing (corrected 2026-12-17).
- Minutes :12/:27/:42/:57 avoid :00, the busy :05, and SoCalGas's :07/:22/:37/:52.

### 5.2 Forecasts (legacy #9, #11)

**Archive mode (ships).**

| Unit | Request | Key | Cadence |
|---|---|---|---|
| Forecast, per endpoint | `start_date=T+3&end_date=T` (T..T+3) | `fc;ep={storage\|supplydemand};issue={T:yyyyMMdd};slot={yyyyMMddHHmm}` | every run |

- **Four columns returned** → today's plan has posted → stage the 4 × 16 or 4 × 31 cells → the apply
  stores a **new version only if the content hash differs from issue day T's latest version** (§7.4).
- **Three columns (T..T+2)** → horizon not rolled → "plan not yet posted", nothing stored. The previous
  day's last plan was already captured the evening before.
- Each version records `FirstSeenAt`, `LastSeenAt`, the horizon, and `ValueSource = 'A'`. `PlanNum` and
  `PlanTimestamp` stay NULL in archive mode.

**JSON mode (S3, gated; PG3 as refined by PG12).**
- **J0:** API_DOCUMENTATION_EXPERT completes the servlet contract (§13 item 1; shape, sameness of the two
  servlets and per-element posting identity are already known, §2): field-by-field meaning and units,
  `Plan_Num` semantics (`0`, int, `"F"`), the `TimeStamp` zone, type drift, the status matrix. The parser
  must not depend on `Content-Type` (there is none).
- **J1:** over ≥ 14 shadow days, for every archive version and the JSON read in the same run, the JSON
  values equal the archive values on the forecast days for every row J0 maps.
- **Two outcomes, decided by J0's mapping:**
  - **All 47 rows map** (the 9 always-zero rows identified, and `Inventory Change` found): one JSON GET
    per run becomes the forecast read (one request instead of two), `ValueSource = 'J'`.
  - **Otherwise (expected, because `Inventory Change` has no JSON field, §13a item 2): the archive stays
    the value read and the JSON supplies only the posting identity (PG12).** The JSON is read only in a
    run whose archive read is about to store a new version (a few runs a day). The version is tagged
    with issue day T's `Plan_Num`/`TimeStamp` only if that posting time precedes the archive fetch
    instant (a posting between the two reads leaves it untagged; the next version is tagged normally).
- In either case the version carries `PlanNum`, `PlanTimestamp`; detection stays by content hash, because
  several postings share one plan number (§2).
- **If J0 or J1 fails:** archive mode stays; the decision and the evidence go into the API doc.
- Switching modes needs no DDL (the columns exist) and no change to the Mako mapping.

### 5.3 Actuals (legacy #8, #10)

| Tier | Gas days | Key | Cadence |
|---|---|---|---|
| Recent | [T − `RecentActualDays` (3), T − 1] | `act;ep={ep};recent;run={yyyyMMddHH}` | first run of each hour in `RecentActualHoursCentral` (7..23) |
| Hot (daily pass) | [HotFrom, T − 4] | `act;ep={ep};hot;run={yyyyMMdd}` | first run at or after `CorrectionHourCentral` (13) |
| Settled month | one calendar month M, once its last day ≤ T − effective `SettledAfterDays` | `act;ep={ep};m={yyyyMM}` | once |
| Fill (P4, S4) | settled months from `ActualHistoryStart` (2015-01) without a completed key | `act;ep={ep};m={yyyyMM}` | ≤ `FillMaxUnitsPerRun` (4) per run, oldest first |
| Audit | [T − `AuditDays` (120), HotFrom − 1] in ≤ 61-day parts | `act;ep={ep};audit;week={yyyy-'W'ww};part={n}` | first run on `AuditDay` (Sunday) at or after 13:00 CT |

- **HotFrom** = the first day of the oldest month not yet settled-eligible (SoCalGas §5.4's rule), so
  the hot range is one request of up to ~41 days (~5 KB). Recent, hot, settled and audit never overlap
  in one run (a test pins it).
- **Recent, hourly:** D−1 is released mid-morning and storage inventory fills in later (API §3.1, §3.2).
  The legacy read once at D+2; this re-reads the last three days every hour.
- **Effective horizon per endpoint** (`max(setting, descriptor floor)`): storage floors 10/10 (revisions
  after D+2 are real and their reach unmeasured); S&D floors 2/2 (final by D+2 in every case).
- **Fill:** 2015-01 → 2026-11 is 143 months × 2 endpoints = 286 requests of ~2–4 KB (estimate) at 4 per
  run: about 72 runs, roughly one day.
- **Audit:** a weekly re-read of 120 days, because whether storage changes after D+10 is open (API §3.2).
  The audit counts are what §13 item 5 measures.

### 5.4 Zero placeholders and `N/A`

| Case | Rule (descriptor) | `arm` | Mako |
|---|---|---|---|
| `N/A` | Allowed only on `PG&E Base Gas in Storage` and `PG&E Total Gas in Storage` | `Value` NULL, `RawToken 'N/A'` | No row |
| Storage column where every row except Base is 0 | Whole column unpublished | `IsPlaceholder = 1` on every cell, value 0 as published | No rows |
| Storage `Working = 0` (Total then equals Base, API §3.2) | Working and Total unpublished | `IsPlaceholder = 1` on both | No rows for those two |
| S&D column where all 31 values are 0 or `-0` | Whole column unpublished (the 2026-08-23 case, the only one in the legacy, §13a item 4) | `IsPlaceholder = 1` | No rows |
| **Forecast** storage `Imbalance Gas in Storage`, `PG&E Working Gas in Storage` or `PG&E Total Gas in Storage` = 0, any forecast day (D..D+3) | Not forecast: the plan carries no inventory there (§13a item 9: 0 in all 3,655 legacy Imbalance cells, every D+1..D+3 Total/Working cell, 632 of 987 D Totals). In a forecast `Total` is 0 itself, not equal to Base, so the actual-side rule does not apply | `IsPlaceholder = 1`, value 0 as published | No row (PG5) |
| Forecast `PG&E Base Gas in Storage`, and every forecast flow or S&D cell | As published (Base was never 0) | as published | as published |
| Actual `Imbalance Gas in Storage` = 0 (3 legacy days, §13a item 4) | Treated as a real zero until the full-history census (§13 item 4) shows otherwise | as published | as published |
| Any other 0 or `-0` | A real zero (for example Supply `SoCal Gas (KRS)`) | as published | as published |

A placeholder is replaced by the real value when a later read brings it; the apply updates the cell and
clears the flag (for a forecast, a non-zero inventory value is part of a new version). A placeholder
on an actual gas day older than T − 5 (storage) or T − 3 (S&D) is a validator finding, not a unit
failure, so a vendor that never fills a day cannot block its settled key; the full-history zero census
(§13 item 4) decides whether to tighten this. The legacy's 57 zero inventory days (§1) are exactly what
these rules stop from reaching Mako again.

**Content hash and placeholders.** A forecast version's hash covers the published values, zeros
included; the flag is derived from the values, so it adds nothing to the identity. A forecast whose
only change is a placeholder becoming a real value (or the reverse) is therefore a new version.

### 5.5 Correction horizon (skill check 0)

| Feed | Horizon | Written reason |
|---|---|---|
| Storage actuals | 10/10 explicit, floors 10/10, recent hourly, weekly 120-day audit | Revisions after D+2 observed; reach unmeasured |
| S&D actuals | 10/10 explicit, floors 2/2 | Final by D+2 on 1,829/1,829 cells; 10 is the default and costs nothing |
| Forecasts | No date window; versions captured live | Deviation: the archive overwrites past forecasts with actuals |

### 5.6 Backfill and order

- **Backfill (B, S4):** actuals from 2015-01-01 through the fill; nothing copied from Mako. Legacy
  forecast vintages (sources 6 and 8, 2024-04-02 onward) stay in Mako only. Dead sources 2/3 untouched.
- **Order per run:** forecasts → recent actuals → hot → settled → audit → fill.
- **`MaxConcurrentWorkUnits = 1`**, ≥ 2,000 ms between requests. Run stop on 403/429/503+`Retry-After`.

---

## 6. Requests and etiquette

| Work | Requests/day | Bytes/day (estimate) |
|---|---:|---|
| Forecasts (76 runs × 2, including the 8 late-window runs) | 152 | ≈ 0.13 MB |
| Recent actuals (17 hours × 2) | 34 | ≈ 0.03 MB |
| Hot (2), settled (≤ 2 a month), audit (4 a week) | ≈ 3 | ≈ 0.01 MB |
| **Total** | **≈ 189** | **≈ 0.2 MB** |
| Fill (one-off) | 286 | ≈ 1 MB |
| *Legacy* | *4* | *≈ 4 KB* |

Etiquette as SoCalGas §6: serial, ≥ 2 s apart, gzip accepted (and served, §13a item 10),
`User-Agent: ARM-DataLoaderPlatform`, no cookies kept, full stop on any throttling signal, nothing outside
the cron window. If all 47 rows map (§5.2), the forecast read becomes 76 JSON requests of ~17 KB
(≈ 1.3 MB/day); in the identity-only outcome (PG12) the JSON adds a few ~17 KB requests a day.

---

## 7. Pipeline and sinks

### 7.1 Composition (`src/DataLoader.PGE`)

| Piece | Role | Precedent |
|---|---|---|
| `PgeModule` | `ILoaderModule`; one HttpClient (Polly retry around a per-attempt timeout, `client.Timeout = Infinite`, `AllowAutoRedirect = false`, `UseCookies = false`, gzip, `RemoveAllLoggers()`, the UA, 2 s pacing) | SoCalGas, TCEnergy |
| `PgeDescriptors` | The 47-row seed (16 + 31), sections, grammar, `N/A` and placeholder rules, floors | TCEnergy |
| `PgeWorkUnitProvider` | Pure: settings + clocks + load history → units (§5) | `TCEnergyWorkUnitProvider` |
| `PgeLoadHistory` | Completed `m=` keys, one read per run; empty on failure, which disables the fill | `EiaLoadHistory` |
| `PgePipeline` | Streaming `ILoaderPipeline`: idempotency, concurrency 1, unit timeout, run stop, "not yet" outcomes | `TCEnergyPipeline` |
| `PgeArchiveParser` | TSV → cells (§7.3) | new |
| `PgePlanReader` | JSON mode only, after J0 | — |
| `UsPacificTime` | SoCalGas §3.1 | SoCalGas SC6 |
| `StagedScopeWriter` (Core) | Two tables: `ActualValue`, `ForecastValue` | Gaslytics O1 |
| `PgeLoadValidator` | Calls the bounded `arm.usp_ValidateLoad` | Criterion rule |

### 7.2 Read loop

As SoCalGas §7.2: `BeginAsync` (a completed key skips before any request); new `LoadToken`; fetch and
classify (§4); parse and validate everything; "plan not yet posted" is `CompleteSuccess(0)`; stage
(one call; a 61-day S&D range is 1,891 cells); apply once; `CompleteSuccess` with changes only; on
failure `TryDiscardAsync(cause)`.

### 7.3 Parsing and row building

- Split on LF; drop one trailing CR if present. **Line 1:** tab-separated `M/d/yyyy` dates (not
  zero-padded) with a trailing tab and **no label column**; parsed invariantly; must be strictly
  descending and equal the scope's expected set.
- **Storage:** a line with no tab is a section header and must be the next of `Injection`, `Withdrawal`,
  `Balancing Gas`, `Inventory`. A data line is `label \t v1 … vN \t`; the label (trimmed) must equal the
  seed label at that position, and the line must hold exactly N values.
- **S&D:** 31 data lines, sections by position (Inventory 1–3, Temperature 4, Demand 5–15, Supply
  16–30, Total 31); labels must equal the seed sequence exactly, so a template change fails instead of
  mis-grouping.
- **Tokens:** `^-?\d{1,3}(,\d{3})+$`, `^-?\d+$`, or `^-?\d+\.\d+$` (decimal only where the descriptor
  allows it; scale ≤ 4), parsed as invariant `decimal` after removing commas; `-0` is 0; `N/A` per §5.4;
  empty only in the beyond-horizon empty body. Anything else fails the unit.
- **Forecast content hash:** SHA-256 over `(GasDay, RowOrdinal, Value)` ordered by day then ordinal,
  joined with U+001F (published values, placeholder zeros included, §5.4).
- **`IsPlaceholder`** is set by the row builder from the descriptor's rule (§5.4, §8.1), for actual and
  forecast cells alike.
- `RawToken` keeps the published text (`1,309`, `40038`, `-0`, `N/A`).

### 7.4 Apply semantics (one transaction, `XACT_ABORT ON`, the P1 applock)

Error numbers: the `StagedScopeErrorNumbers` defaults (51600–51604) plus 51605 "older read".

**`arm.usp_Apply_ActualValue`** — `@LoadToken, @Endpoint, @GasDayFrom, @GasDayTo, @ExpectedRows,
@MaxDeleteFraction, @ShrinkExempt`.
1. Assert, or THROW 51602: staged rows = days × rows of the endpoint = `@ExpectedRows`; every staged day
   in range.
2. Mirror the range: insert new keys; update when a NULL-safe `EXCEPT` over `(Value, RawToken,
   IsPlaceholder)` differs, stamping `ModifiedAtUtc`; tombstone unstaged live keys (impossible while
   the label sequence is asserted; the shrink guard at 0.01 stays as a defence); revive. Identical rows
   are not written.
3. Return `Inserted, Updated, Tombstoned`.

**`arm.usp_Apply_ForecastValue`** — `@LoadToken, @Endpoint, @IssueDate, @SeenAt, @Horizon,
@ContentHash, @PlanNum, @PlanTimestamp, @PlanTimestampText, @ValueSource, @ExpectedRows,
@MaxDeleteFraction, @ShrinkExempt` (the last two ignored: never deletes).
1. Assert, or THROW 51602: staged rows = 4 × rows; staged days exactly `@IssueDate`..`@IssueDate + 3`.
2. THROW 51605 if `@SeenAt` precedes the issue day's latest `LastSeenAt`.
3. Latest hash ≠ `@ContentHash` (or no version) → insert `VersionSeq = latest + 1` with its values,
   stamped. Otherwise update `LastSeenAt`/`SeenCount` (and plan metadata if it moved) without stamping
   `ModifiedAtUtc`.

---

## 8. Schema (`arm` in database `PGE`; for DATABASE_DEVELOPER)

Every data table follows P5 (`ModifiedAtUtc` stamped only on change and indexed, `CreatedAtUtc`, NOT
NULL keys, clustered natural-key PK, no `Id`); `arm.ActualValue` also has `IsDeleted`.

### 8.1 Reference

`arm.PgeRow` (47 rows, seeded by `001` from the verified catalog, §13 item 7): PK `(Endpoint
VARCHAR(12), RowOrdinal TINYINT)`; `Section VARCHAR(20)`; `Label NVARCHAR(80)` (the vendor's, including
row 12's mislabel); `Unit VARCHAR(8)` (`MMcf/d`, `MMcf`, `degF`); `AllowsDecimal BIT`; `AllowsNA BIT`;
`ActualPlaceholderRule VARCHAR(16)` (`None`, `StorageWorking`, `StorageTotal`);
`ForecastZeroIsPlaceholder BIT` (1 on storage rows 13, 14 and 16: Imbalance, Working, Total; §5.4);
`MakoGroup VARCHAR(150)`; `MakoOperation VARCHAR(150)` (the lookups' own type, so the join needs no
conversion); `Note NVARCHAR(200)`. `Endpoint` ∈ `storage`, `supplydemand`. The stored names are
verified (§13a item 7).

Mako names are the stored ones: S&D row 4 → `COMPOSITE TEMPERATURE`, row 31's group → `TOTAL`, storage
row 12 → `Withdrawal` / `Pipeline Balancing Injection` (35), storage row 16 → `Inventory` / `PG&E Total
Gas in Storage` (34), rows 14/15 → `Inventory` / ids 108/107 (API §1.1, §2.1).

### 8.2 Tables

| Table | Columns | Notes |
|---|---|---|
| `arm.ActualValue` | PK `(Endpoint, GasDay DATE, RowOrdinal)`. `Value DECIMAL(19,4) NULL`, `RawToken VARCHAR(16) NOT NULL`, `IsPlaceholder BIT NOT NULL` | ≈ 205k rows after the fill (4,370 days × 47, estimate). Scale 1 measured + 3 headroom |
| `arm.ForecastVersion` | PK `(Endpoint, IssueDate DATE, VersionSeq SMALLINT)`. `ContentHash BINARY(32)`, `FirstSeenAt`, `LastSeenAt DATETIMEOFFSET(0)`, `SeenCount INT`, `Horizon DATE`, `ValueSource CHAR(1)`, `PlanNum VARCHAR(4) NULL`, `PlanTimestamp DATETIMEOFFSET(0) NULL`, `PlanTimestampText VARCHAR(32) NULL` | One row per distinct forecast version. Index `(IssueDate, FirstSeenAt)` |
| `arm.ForecastValue` | PK `(Endpoint, IssueDate, VersionSeq, GasDay, RowOrdinal)`. `Value DECIMAL(19,4) NULL`, `RawToken VARCHAR(16) NOT NULL`, `IsPlaceholder BIT NOT NULL` | 64 or 124 rows per version |

TVPs: `arm.ActualValue_Type (Endpoint, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder)`;
`arm.ForecastValue_Type (Endpoint, IssueDate, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder)`.

### 8.3 Mako-shaped views (R4)

| View | Mako sources | Rows |
|---|---|---|
| `arm.vw_Mako_Actual` | 7, 9 | Live, non-placeholder, non-NULL actual cells. `ReportDate = CategoryDate = GasDay`, `Category = 'Actual'`, `ReportHour` NULL, `VintageAt` = Central of the day's `MAX(ModifiedAtUtc)`, `ScopeStamp` = that maximum |
| `arm.vw_Mako_Forecast` | 6, 8 | Per issue day, its latest version's non-NULL, **non-placeholder** cells (no forecast Imbalance row, and Working/Total only where the plan has a non-zero value). `ReportDate = IssueDate`, `CategoryDate = GasDay`, `Category = 'Forecast'` (also for day D, as the legacy), `VintageAt = FirstSeenAt`, `ScopeStamp` = that version's `ModifiedAtUtc` |

### 8.4 Supporting objects

| Object | Content |
|---|---|
| Stage tables and `usp_Stage_/Apply_/Discard_` procs | P1 contract (§7.4) |
| `arm.usp_ValidateLoad` (bounded, 120 s) | (1) every gas day in [T−10, T−2] has 16 + 31 actual rows; (2) placeholders older than T−5 (storage) / T−3 (S&D) reported; (3) after 12:00 CT, issue day T has ≥ 1 forecast version per endpoint, else "no plan captured today"; (4) S&D `Ending(D) = Beginning(D+1)` and storage `Total = Working + Base` over the last 30 days (information; held 60/60 and 60/61, API §1.1, §2.1); (5) stale stage tokens |
| `arm.usp_ValidateIntegrity` | On demand: gas-day gaps 2015 →, placeholder census, versions per issue day |
| `arm.usp_CompareArmToMako @Date, @TablePair` (`004`) | P9: the two views against Mako sources 6–9, read-only, `usp_CompareArmToDbo` shape, plus the forecast-capture mode G-F1 (§10). A legacy cell that is `MISSING_IN_ARM` because `arm` holds it as a placeholder (legacy value 0) is reported with class **`PLACEHOLDER`**, not as a failure; a placeholder that the legacy holds non-zero is a real `VALUE_DIFF` |
| `arm.usp_RestampForMako @From, @To` | Owner-run after a rollback (§9.7) |

---

## 9. Feeding Mako (decisions A, B, C)

### 9.1 What PGE relies on from the shared contract (SoCalGas §9.1–§9.6)

- **Vintage columns** on `vendor.Operations_Forecast`: `ReportDate`, `ReportHour`, `VintageAt` (the
  version stamp), `dlp_last_update`, `update_timestamp`, `IsDLP`, **all NULL-able and never
  tightened**, because the server is Standard Edition (SoCalGas §9.2, SC9). SH2 backfills legacy rows
  from `API_Info_Log`; PG&E's `API_Param` is `yyyy-MM-dd` for sources 2, 3 and 6–9 and parses equal to
  the views' `TRY_CAST` (SoCalGas §13a item 4). A vintage is `(SourceId, ReportDate, VintageAt)`.
- **Isolation:** the proc resolves its **four PG&E source names** to ids (THROW unless exactly four);
  every target CTE is filtered to those ids and the batch's scopes; every source row is asserted owned;
  each batch holds the shared `Mako.vendor.Operations_Forecast` applock; watermarks are computed over its
  own SourceIds only; the isolation test proves SoCalGas rows (1, 4, 5) are untouched.
- **Lookups:** the merge never inserts one; names resolve by join, an unresolved name THROWs; the
  existing `UK_Operations_Forecast_*` unique indexes already guard against duplicates (SH1 only asserts
  them, SoCalGas §9.4). The generic legacy proc is the only other writer (SoCalGas §13a item 1).
- **`OperationValue` is `FLOAT`** after SH1 (decision C).
- **Classes:** adopted (7, 9: mirror per gas day, legacy rows updated in place after being archived) and
  live-only (6, 8: one vintage per issue day, written only above the legacy floor
  `ReportDate > MAX(ReportDate WHERE IsDLP = 0)`).
- **Views:** SH3 rewrites all 12, including the four PG&E views (`VintageAt` appended) and the four
  `_OLD` views (join removed only).

### 9.2 PG&E sources

| SourceId | Name | Class | ReportDate | VintageAt | Vintages per ReportDate |
|---|---|---|---|---|---|
| 6 | PG&E Storage Activity Forecast | live-only | issue day | latest version's `FirstSeenAt` | 1 (the day's latest plan; mirrored while the day is open) |
| 7 | PG&E Storage Activity Actual | adopted | gas day | day's latest change | 1 |
| 8 | PG&E Supply & Demand Forecast | live-only | issue day | as 6 | 1 |
| 9 | PG&E Supply & Demand Actual | adopted | gas day | as 7 | 1 |

### 9.3 `Mako.DLP.merge_pge` (P6)

**Registration:** `core.AdditionalProcesses`, `ProcessText` = `Mako.DLP.merge_pge`, `ProcessOrder 1`,
`Enabled = 0` until the switch. **Parameters:** `@MaxScopes INT = 500`, `@MaxSeconds INT = 300`,
`@LookbackMinutes INT = 60`, `@MinAgeDays INT = 2` (PG6; `core.AdditionalProcesses` passes no
arguments, so changing it is a proc change, not a setting). Session applock `DLP.merge_pge`
(timeout 0: skip).

**Part A, actuals (7 and 9).**
1. `@lo` = `MAX(dlp_last_update)` over 7 and 9 − lookback; `@upTo` = `MAX(arm.ActualValue.ModifiedAtUtc)`.
2. **Eligibility (PG6):** only gas days ≤ `@Cutoff` = Pacific today − `@MinAgeDays` (2) are written. The
   touched set is (a) gas days stamped in (`@lo`, `@upTo`] that are eligible, **plus** (b) a bounded
   sweep of gas days in [`@Cutoff` − 12, `@Cutoff`] whose Mako scope is missing or older than the `arm`
   day stamp. (b) is required: a day stamped while still ineligible can fall behind the watermark, and
   the sweep picks it up the day it becomes eligible. Pacific today comes from
   `SYSDATETIMEOFFSET() AT TIME ZONE 'Pacific Standard Time'`, which follows the US rule on Mako
   (verified at both 2026 and 2027 transitions, §13a item 11).
3. Walk the set by `(day stamp, endpoint, gas day)` (R2), `@MaxScopes` per batch. In one transaction
   holding the shared applock: resolve ids (THROW 51710/51711); delete exact duplicate rows in the
   batch's scopes (lowest `Id` kept; defensive only, since the legacy has none, §13a item 8); `MERGE` target `(SourceId IN (@S7, @S9) AND (SourceId, ReportDate)
   in batch)` `USING vw_Mako_Actual` on `(SourceId, ReportDate, GroupId, CategoryId, OperationId,
   CategoryDate)`: stamp-rule `UPDATE`, `INSERT`, and `NOT MATCHED BY SOURCE` → `DELETE`; log through
   `conduit.usp_Log_Loader_Results 'PGE', 'vendor.Operations_Forecast', @MergeResults`; commit.

**Part B, forecasts (6 and 8).** Touched issue days stamped in (`@lo`, `@upTo`], **only above the legacy
floor** of each source; mirror `(SourceId, ReportDate = issue day)` from `vw_Mako_Forecast` with the
same three clauses. Placeholder cells are not in the view, so the mirror never writes the forecast
inventory zeros (§5.4). A plan caught in the late window (00:12–01:57 CT) is stamped after Central
midnight but carries its Pacific issue day, so it re-mirrors that issue day's vintage, as intended.

**Volumes.** Steady state: a few gas days and at most one issue day per run; seconds. The catch-up at the
switch writes ≈ 4,370 gas days × ≤ 47 rows ≈ 200k rows (estimate), by hand with `@MaxSeconds = 1800`.
A failure raises `ADDPROC_FAILED`; it never changes the loader's success.

### 9.4 Mapping, `arm` → Mako

| Mako column | Sources 7 / 9 | Sources 6 / 8 |
|---|---|---|
| `GroupId` / `OperationId` | by `PgeRow.MakoGroup` / `MakoOperation` | same |
| `CategoryId` | `Actual` (4) | `Forecast` (5) |
| `SubgroupId` | NULL | NULL |
| `CategoryDate` | gas day | gas day (issue day .. +3) |
| `OperationValue` | `CAST(Value AS FLOAT)` | same |
| `ReportDate` / `ReportHour` / `VintageAt` | gas day / NULL / day's latest change | issue day / NULL / latest version's `FirstSeenAt` |
| `API_Log_Id` / `IsDLP` | kept on adopted rows, else NULL / 1 | NULL / 1 |

Placeholders and `N/A` produce no row.

### 9.5 The 2026-09-14 storage template change (PG4)

- The archive now renders **every** gas day with Working, Base and Total under `Inventory`. Source 7 is
  adopted, so each re-read gas day is mirrored to that rendering: `Inventory / PG&E Working Gas in
  Storage` from 2015, `Base` and `Total` from 2026-08-25 (`N/A` before produces no row).
- The legacy rows `Balancing Gas / PG&E Total Gas in Storage` (which held **working** gas before
  2026-09-14) are not emitted by `arm`, so the mirror **deletes** them for every re-read day. They are in
  the archive table first (PG-H3).
- Result: before 2026-08-25 a day has 14 rows (as before), with Working where the mislabelled Total was;
  from 2026-08-25, 16 rows; `Total` always means Working + Base.
- Legacy forecast vintages (source 6, live-only) are not touched: their pre-2026-09-14 `Balancing Gas /
  Total` still means working gas. The runbook documents it.

### 9.6 One-time Mako hotfixes (`sql/PGE/hotfixes/`, except the merge proc PG-H2 in `sql/PGE/005`; each `USE [Mako];` + `GO`)

**Prerequisite: the shared SH1–SH3** (`sql/SoCalGas/hotfixes/`, SoCalGas §9.10). If PGE switches first,
its runbook runs them (they are idempotent and marker-guarded).

| Script | Content |
|---|---|
| **PG-H1** `<date>_MakoPgeLegacyCorrections.sql` | Requires `DLP_OF_SH1`. (1) **Decision C, archive first:** the `COMPOSITE TEMPERATURE` rows of sources 3, 8 and 9 are copied to `vendor.Operations_Forecast_Archive` (`ArchivedReason = 'REAL_ROUNDING'`), then set to `ROUND(OperationValue, 1)`. Refuses unless every candidate is within 1e-4 of its one-decimal rounding; reports the count. **Precondition verified** (§13a item 9): all 5,297 rows (source 3: 198, 8: 3,655, 9: 1,444) are within 3.1e-6. Temperature is the only fractional PG&E row; every other PG&E value is an integer below 2^24, which `real` held exactly. (2) Read-only assertion that every seed `MakoGroup`/`MakoOperation` and both categories resolve (lists the missing; THROW) |
| **PG-H2** `sql/PGE/005_MergePGEToMako.sql` | `DLP.merge_pge` (§9.3); after SH3 |
| **PG-H3** `<date>_MakoPgeArchiveAdopted.sql` | At the switch, after rows 8–11 are inactive: copies every source 7 and 9 row to the archive (`'ADOPTED_BY_DLP'`). Marker-guarded |
| **Later** `<date>_MakoPgeDropLegacy.sql` | ≥ 30 days after the switch: drops the six PG&E wrapper procs (four active, two for the inactive rows 4/5) |
| **Later, shared** `<date>_MakoOperationsForecastDropLegacyShared.sql` | Owned by PGE, the last module to switch: drops `vendor.usp_Operations_Forecast_Process_Raw` and `vendor.Operations_Forecast_Raw`. Refuses unless both merge steps are enabled and `vendor.API_Info_Log` has no row for ids 3, 6, 7, 8, 9, 10, 11 in 30 days. Never touches the table, lookups, views or archive |

**Core:** `sql/Core/hotfixes/<date>_AddPGE.sql` (`USE [DataLoaderPlatform];`): `core.LoaderInfo`, the
dispatcher schedule (`ScheduleSourceId` 2, cron §5.1), the `core.AdditionalProcesses` row (`Enabled = 0`).

### 9.7 Rollback

Independent of SoCalGas:
1. `Enabled = 0` for `DLP.merge_pge`.
2. `vendor.API_Info` 8, 9, 10, 11 → `IsActive = 1`.

`sql/PGE/hotfixes/2026-12-18_MakoPgeSwitchBack.sql` does both, in that order, and prints the
`usp_RestampForMako` call for the re-enable.

The SH1-patched generic proc replaces a `(SourceId, ReportDate)` it writes, so a rollback keeps one
vintage per day. On re-enable, forecasts resume above the moved floor by themselves; for actuals run
`PGE.arm.usp_RestampForMako @From, @To` over the rollback period so the merge re-sends the corrected days
the legacy rewrote (an owner write to `PGE`).

### 9.8 Consumer-visible changes (decision C)

**`…_PGE_Storage_Actual` (source 7)**
1. History from 2015-01-01 (legacy started 2023-01-01).
2. Legacy zeros (inventory 0 on **57** gas days, §13a item 4) and later revisions replaced by the
   archive's current values; unpublished values are absent instead of 0.
3. The 2026-09-14 template applied to all history (§9.5); `Total` always means Working + Base.
4. A gas day appears at D+2 (as before), storage inventory once published.
5. `VintageAt` appended; `OperationValue` is `float`.

**`…_PGE_Supply_Demand_Actual` (source 9)**
1. History from 2015-01-01; 2026-08-23 holds real values; temperatures exact (48.3).
2. Otherwise identical to the legacy D+2 reads (S&D was final by D+2).

**`…_PGE_Storage_Forecast`, `…_PGE_Supply_Demand_Forecast` (sources 6, 8)**
1. One vintage per issue day holding **the day's latest plan** (PG1), updated in place during the day,
   instead of the 08:05 PT read.
2. No vintage is ever yesterday's plan (defect 4).
3. **New storage-forecast vintages have no `Imbalance Gas in Storage` row and no `Working`/`Total` row
   where the plan shows 0** (PG5, §5.4). Legacy vintages keep their zeros: all 3,655 Imbalance cells and
   most Working/Total cells (§13a item 9).
4. A plan posted late in the evening (announced for 11:00 PM PT) updates that issue day's vintage the
   same night (§5.1).
5. Legacy vintages unchanged except temperatures rounded back to one decimal (PG-H1).

**All four:** `IsDLP = 1` on DLP rows; new rows get new `Id`s.

---

## 10. Cutover runbook

Same rules as SoCalGas §10: every write to `ARMH-OPSDB01` is the owner's, IT's or the DBA's; every
script is parse-checked, compile-checked on DEV under `SET NOEXEC ON`, and reviewed by a person.

1. **Prepare (read-only).** §13 items 3, 7, 8, 9 and 11 are resolved (§13a); the shared items are in
   SoCalGas §13a (only item 7's DBA timings are open). The exact view and proc baselines are in
   `scratchpad\opsforecast-baseline-exact\`. Generate PG-H1–PG-H3 and the seed from the catalog.
2. **Deploy `PGE`** (IT/DBA): `001` (`USE [master];` first, Mako's collation, then `USE [PGE];`) →
   `002` → `003` → `004`; backup plan.
3. **Secrets:** none.
4. **Release and register** (owner): `Loaders:PGE`, `Watchdog:Loaders`, `RunDeadlineMinutes`, and after
   step 2 `EnabledLoaders`; `Release.ps1`, `Generate-Launchers.ps1` for `PGE.cmd`, the Core hotfix.
5. **Shadow ≥ 14 days** (two audits; J1 if J0 is done). Daily gates with `arm.usp_CompareArmToMako`:
   - **G-A1 S&D actuals:** for every gas day the legacy read during the shadow, all 31 cells equal,
     except a legacy all-zero vintage (classified).
   - **G-A2 storage actuals:** equal except Working/Total where the legacy holds 0 (class
     `PLACEHOLDER` while `arm` still holds a placeholder, `VALUE_DIFF / LEGACY_ZERO` once `arm` has the
     real value) or `arm` recorded a change after the legacy's D+2 read (classified from `arm`'s history).
     Over the full adopted history the `LEGACY_ZERO` days must be a subset of the 57 listed in §13a item 4;
     any other legacy-zero day is a finding.
   - **G-F1 forecast capture:** compared on **stored values, placeholders included**: every legacy
     forecast vintage with four days equals, on all cells, some `arm` version of the same issue day (the
     legacy's inventory zeros equal `arm`'s stored placeholder zeros); every three-day legacy vintage
     (yesterday's plan) equals, on the shared days, the last `arm` version of the previous issue day. Zero
     unexplained misses.
   - **G-K keys:** for gas days from 2026-09-14 the key sets of `vw_Mako_Actual`/`vw_Mako_Forecast` and
     Mako are equal, except `MISSING_IN_ARM` rows classed `PLACEHOLDER` (the forecast Imbalance row, zero
     Working/Total, unpublished actual inventory). Any other `MISSING_IN_*` fails.
   - **J1** (if J0 is done) per §5.2.
   - **Health:** no unit fails 3 runs running; validator clean; no 403/429.
6. **Shared Mako schema:** if `DLP_OF_SH3` is absent, run SH1 (00:15–04:15 CT), SH2, SH3 from
   `sql/SoCalGas/hotfixes/` and confirm all seven legacy rows still load (SoCalGas §10 step 6).
7. **PGE Mako objects:** PG-H1, PG-H2.
8. **Switch** (a weekday after 16:00 CT, after the ~13:00 PT plan), with the scripts in
   `sql/PGE/hotfixes/`:
   - `2026-12-18_MakoPgeSwitchLegacyOff.sql`: `vendor.API_Info` 8–11 → `IsActive = 0`. It refuses
     unless SH3, PG-H1 and PG-H2 have completed;
   - PG-H3, then PG-H1 again (it rounds the legacy's last temperature rows);
   - `2026-12-18_MakoPgeSwitchDlpOn.sql`: step `Enabled = 1`, then the catch-up (1,800 s budget) until
     it reports `caught up`. It refuses without PG-H3's marker or with an unrounded legacy temperature.
     Take the step 9 SoCalGas checksum before you run it.
9. **Verify:** classified residue only; the actual views reach 2015 and D−2; today's forecast vintage is
   present; no `ADDPROC_FAILED`; **SoCalGas rows (sources 1, 4, 5) byte-identical** to a checksum taken
   before the catch-up; a consumer spot-checks.
10. **S1 usage check, 30 days later** (Query Store / index usage on the table and the four views).
11. **Rollback:** §9.7.
12. **Later** (≥ 30 days): PGE DropLegacy; the shared legacy drop once SoCalGas has also switched;
    drop `arm.usp_CompareArmToMako`. `API_Info` rows stay inactive.

**Support runbook** (`docs/runbooks/pge.md`): layout failure (compare with API §1.1/§2.1, update the
seed); "no plan captured today" (check the archive horizon on the site; a missed day is permanent);
placeholder findings (vendor never filled a day; nothing to retry); 403/429 (lower the cadence).

---

## 11. Settings, watchdog, dispatcher

`Loaders:PGE`. Class-default lists are empty (the ICE lesson); validation fails on an empty or unknown
`EnabledEndpoints`.

| Setting | Value | Note |
|---|---|---|
| `ConnectionString` | `Server=ARMH-OPSDB01;Database=PGE;Integrated Security=SSPI;TrustServerCertificate=True;` | No secrets |
| `BaseUrl` | `https://www.pge.com/` | |
| `EnabledEndpoints` | `storage`, `supplydemand` | |
| `DaysBack` / `SettledAfterDays` | **10 / 10 (explicit)** | Floors: storage 10/10, S&D 2/2 |
| `RecentActualDays` / `RecentActualHoursCentral` / `CorrectionHourCentral` | 3 / 7..23 / 13 | Actual tiers never run in the late window (§5.1) |
| `AuditDays` / `AuditDay` | 120 / Sunday | |
| `ActualHistoryStart` / `FillMaxUnitsPerRun` / `FillSettledZone` | 2015-01-01 / 4 / true | S4 |
| `ForecastDays` | 3 (T..T+3) | |
| `ForecastSource` | `Archive` | `Json` only if J0 maps all 47 rows and J1 passes; `ArchiveWithJsonIdentity` for the PG12 outcome (§5.2) |
| `UserAgent` | `ARM-DataLoaderPlatform` | |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | 30 / 3 / 5000 | Per attempt |
| `MinRequestIntervalMs` / `MaxConcurrentWorkUnits` | 2000 / 1 | |
| `MaxResponseBytes` | 256 KB | ~30× the largest body |
| `WorkUnitTimeoutSeconds` | 300 | A test asserts > 4 × 30 + 35 + 120 = 275 s |
| `ApplyCommandTimeoutSeconds` / `StaleStageHours` | 120 / 24 | |

**Platform:** `EnabledLoaders` gets `PGE` after step 2; `Watchdog:Loaders:PGE` = `{ "MaxGapHours": 7 }`
(overnight gap 01:57 → 07:12 is 5¼ h); `RunDeadlineMinutes:PGE` = 30 (the platform minimum: `RunDeadlineConfigTests` requires 30–10080); `AdditionalProcessesTimeoutSeconds`
stays 1800. **Dispatcher:** cron `12,27,42,57 0-1,7-23 * * *` (Central), `ScheduleSourceId` 2.
**`DATA_VOLUME`:** leave PGE out.

---

## 12. Resume-key and status-matrix check

| Check | Result |
|---|---|
| 0. Correction horizon | **Pass, with written deviations** (§5.5): 10/10 explicit; storage floors 10/10 plus recent hourly and a weekly 120-day audit; S&D floors 2/2; forecasts captured live |
| 1. Settled keys stable; hot keys vary at the intended cadence | **Pass.** `act;…;m=` is shared by settled and fill; hot tokens `slot=`, `run=yyyyMMddHH`, `run=yyyyMMdd`, `week=` come from `ScheduleClockUtc` |
| 2. Legitimate empty results succeed where required | **Pass.** Only the forecast's "plan not yet posted" (T+3 clipped, or an empty date line) is a 0-row success; any actual gap fails |
| 3. Malformed requests throw | **Pass.** 301 and the 0-byte 200 fail without retry; any date set other than the requested one fails (the backward-range and default-8-day traps) |
| 4 / 4a. Auth and key refusal | **Pass.** No credential; 403/429/503+`Retry-After` stop the run, never retried |
| 5. Provider and validator agree | **Pass**, with windows from the provider's helper (tested) |

**Risks if tightened:** a slower cadence loses forecast postings; storage `SettledAfterDays` < 10 would
freeze days still revised (the floor prevents it); `AuditDays 0` removes late-revision detection;
`FillMaxUnitsPerRun 0` stops S4.

**Tests to pin.** Request building (`start_date` = later date, always) and the expected-set assertion
for every saved probe in `scratchpad\probes\PGE\raw\` (forward and backward pairs, horizon clip, empty
body, 0-byte, 301, default 8 days); the token grammar (`40038`, `1,309`, `-0`, `48.3`, `N/A` on the
right rows only); placeholder rules on synthetic columns and on the 2026-08-23 shape; **the forecast
placeholder rule on the saved 12/16 verification bodies** (`scratchpad\probes\PGE\verify-2026-12-16\`:
Imbalance, Working and Total zeros flagged, Base not); the storage section sequence; key formats and
non-overlap; **a run at 00:12 CT reads issue day T = the previous Central date** and builds no actual
units; fill oldest first and absent on a failed history read; the forecast version apply (new, same,
older, placeholder-to-value); the merge's eligibility sweep; the isolation test; TVP contracts against
`002`.

---

## 13. Facts to verify before build

**Status** records where each item stands after §13a; the design text applies every resolved answer.

| # | Fact | Why | How | If negative / what changes | Status |
|---|---|---|---|---|---|
| 1 | **J0: the JSON servlets' contract** (fields, element meaning, `Plan_Num` 0/1/`"F"`, `TimeStamp` zone, same body from both servlets, status matrix) | S3, §5.2 | API_DOCUMENTATION_EXPERT addendum to `docs/apis/PGE.md`, from repeated GETs across two days | Not documentable → archive mode stays (PG3) | **Partial** (§13a item 1): same bytes from both, one element per gas day with its own posting identity, type drift, no `Content-Type`. Field meanings, zone and status matrix pending |
| 2 | **J1: JSON values = archive values** for the forecast days and the 47 rows | S3 | Shadow, ≥ 14 days, same-run pairs | Mismatch → archive values; JSON at most for plan identity, if its postings map one-to-one to archive versions | **Partial** (§13a item 2): 37 of 47 rows match on one pair; 9 unidentifiable; `Inventory Change` has no field → PG12 outcome expected |
| 3 | Archive history before 2015-01-01 | S4 bound | GETs for 2014-12 and 2010-01 (one each) | S4 says 2015; an earlier start is the owner's call | **Resolved** (§13a item 3): earlier days exist; start stays 2015 (PG8) |
| 4 | Zero census over 2015 → (per row and year) | §5.4 rules | From the fill, `arm.usp_ValidateIntegrity` | Refine the placeholder rules; possibly fail settled placeholders | **Partial** (§13a item 4): legacy census done (57 days; §1, §9.8, G-A2); full-history census pending the fill |
| 5 | How late storage inventory changes | Floors, audit | Shadow recent/hot/audit change counts by age | Raise the storage floor or `AuditDays` | Pending |
| 6 | Time of the daily horizon roll (first T+3) | Cron start | Shadow forecast units' first non-empty slot per day | Move the start hour | Pending (plan 1 seen at 07:34 PT) |
| 6b | Whether plans really post at the announced 11:00 PM PT, and at what minute | Late window (§5.1, PG11) | Shadow: versions first seen in the 00:12–01:57 CT runs; one probe after 23:00 PT | None seen in 14 days → the owner may drop the late window; postings after 23:57 PT → extend it to 02:57 CT | Pending (§13a item 1: announced only) |
| 7 | Stored Mako names for PG&E operations (29–56, 96–108), groups and categories | Seed, PG-H1 | `SELECT` | The seed copies what is stored | **Resolved** (§13a item 7) |
| 8 | Legacy duplicates in sources 6–9 per `(ReportDate, key)`; vintages per `ReportDate` for 6/8 | §9.3 de-dup, floors | `GROUP BY … HAVING COUNT(*) > 1` | De-dup handles 7/9; for 6/8 report to the owner (live-only, untouched) | **Resolved** (§13a item 8): none; one vintage per `ReportDate`; de-dup is defensive |
| 9 | Zero storage inventory in legacy forecast vintages (source 6) | Forecast placeholder rule | `SELECT` | If present, apply the storage rule to forecasts too | **Resolved** (§13a item 9): present almost everywhere → forecast rule added (§5.4); PG-H1 precondition holds |
| 10 | The CDN accepts the client (UA, no cookies, gzip) at 15-minute cadence for 48 h | §5.1 | DEV run | Hourly forecast polling outside 05:00–15:00 PT | Pending (8 GETs fine) |
| 11 | Mako's Windows time-zone data has current US Pacific rules | §9.3 eligibility cutoff | Compare `AT TIME ZONE` with the rule table for both 2026 transitions | Pass the cutoff from the loader instead (a merge parameter cannot be passed by `core.AdditionalProcesses`, so a small config row would be needed) | **Resolved** (§13a item 11) |
| 12 | Shared items if PGE switches first | SH1–SH3 | SoCalGas §13 items 1–4, 7 | As there | **Resolved** except item 7's DBA timings: API_Param formats (sources 2/3 and 6–9 `yyyy-MM-dd`, all 12,914 rows parse-equal) and **the generic proc as the only writer** (SoCalGas §13a items 1, 4) |

---

### 13a. Verified 2026-12-16

Checks run 2026-12-16, all read-only. Nothing was written to `ARMH-OPSDB01`.
- **[SQL]**: a `SELECT` or catalog read on `ARMH-OPSDB01`/`Mako` through `scratchpad\Read-SqlRaw.ps1`.
- **[GET]**: an anonymous GET sent serially, 3 s apart, with `User-Agent: ARM-DataLoaderPlatform`,
  `Accept-Encoding: gzip, deflate` and no cookies. Eight requests went to `www.pge.com` at
  21:06:55–21:07:19 PT. Bodies and headers are in `scratchpad\probes\PGE\verify-2026-12-16\`.
- **Pending**: needs a shadow run, a DEV run or the API_DOCUMENTATION_EXPERT.
- **⚠ changes §n**: a finding that contradicts this design. Only this section was edited.

The shared Mako facts are in SoCalGas §13a: catalog, grants, writers, the existing unique lookup
indexes, `API_Param` formats, the `RecordDate` zone and the exact baseline capture.

| # | Finding | How |
|---|---|---|
| 1 | **J0, partial; the rest is pending (API_DOCUMENTATION_EXPERT).**<br>• **Both servlets return the same bytes:** `/bin/pipeline/supplydemand` and `/storageactivity` were byte-identical at 11:46 and again at 21:06 PT.<br>• **Shape:** an array of **7 `{"PlanData": …}` objects, one per gas day**, with `PlanData.Date` = D−3 … D+3. Each has `whichDay` (`Yesterday-2 (F)` … `Today (3)` … `Today+3 (3)`, where the parenthesis holds the plan number or `F`), 79 scalar fields, and `Additional_Data`. That holds `Auto_Generated.DateTime`; `Auto_Generated.Day[5]`, whose `Plan_Num` is an int or `"F"` and whose `TimeStamp` reads `yyyy-MM-dd HH:mm:ss.fff`; and `Other_Info` (`Posted_Date`, `Posted_Time`, `Plan`, `NextUpdate`, `Composite_Temp`).<br>• **Each element carries its own posting identity.** At 11:46 PT: D was plan 1 posted 09:34 AM, D+1..D+3 plan 1 posted 07:34 AM, D−1 09:24 AM, D−3/D−2 08:54 AM. At 21:06 PT: D..D+3 were **plan 3 posted 04:24 PM**, with `NextUpdate "11:00 PM PT"`. Plan 2 was never seen.<br>• **Value types over the 7 elements:** 398 ints, 7 decimals, 97 numbers sent as strings with commas (`"1,453"`) and 37 `"n/a"`. 8 fields switch between number and string from one element to the next.<br>• **The response has no `Content-Type` header** | [GET] |
| 1 | **⚠ may change §5.1 (the cron ends at 21:57 PT):** after plan 3 the JSON announces `NextUpdate 11:00 PM PT` (01:00 CT). If a plan posts then, archive mode misses it for that issue day. This is announced text only, not an observed posting. **Pending:** a probe after 23:00 PT | [GET] |
| 2 | **J1, one same-run pair; ≥ 14 shadow days still pending.** The JSON (05:06:55Z) was compared with both archives read 7–10 s later, over D−3..D+3.<br>• **37 of the 47 archive rows** matched exactly one JSON field, with equal values on all 7 days. Examples: `Inv_Begin`, `MeanTemp`, `System_Demand`, `Demand_Sys`, `Supply_Sys`, `Cust_Imbal`, `PgtNW`, `WildG_in`, `Bal_Withdrawal`, `PGE_Working_Gas_in_Storage`, `PGE_Stor_Inv`.<br>• **9 rows** were 0 on all 7 days, so value matching cannot tell which field is theirs.<br>• **`Inventory Change`** has no JSON field.<br>No value disagreed. At that moment the archive's D column held plan 3 | [GET] |
| 3 | **The archive serves days before 2015**, on both endpoints, with today's 16/31 label sequence. 12/01–12/31/2014 (31 days): real values, with Base and Total `N/A`. 01/01–01/03/2010: S&D real (temperature 52.8, 49.5, 48.4); storage Working Gas 0 on all three days. An earlier `ActualHistoryStart` stays the owner's call (PG8) | [GET] |
| 4 | **The full-history census is pending** (it needs the fill). In Mako's legacy actuals, **storage inventory is 0 on 57 gas days:** 2023 1, 2024 3, 2025 6, 2026 **47**. Of the 2026 days, 31 are before 09-14 (as `Balancing Gas / Total`) and 16 from 09-14 (as `Working`). **⚠ §1 and §9.8 say 41** (API §3.2 counts 2026 as 31). Also: `Imbalance Gas` is 0 on 3 days; the only all-zero S&D vintage is gas day 2026-08-23; no storage vintage is all zero except Base | [SQL] |
| 5 | **Pending** (shadow) | — |
| 6 | **Pending** (shadow). So far: the JSON shows plan 1 for D+1..D+3 posted at 07:34 AM PT on 12/16. When the archive rolled is not known | [GET] |
| 7 | **Stored names** (`varchar(150)`) match API §1.1 and §2.1.<br>• **Ops used by sources 6–9:** 29–32, 34, 35, 37–41, 44, 48–56 and 96–108. Among them: 39 `COMPOSITE TEMPERATURE`, 104 `Kern River GT Daggett`, 105 `On System Demand`, 106 `PG&E Storage`, 107 `PG&E Base Gas in Storage`, 108 `PG&E Working Gas in Storage`. `IsTotal` is 1 on 52–54.<br>• **Ops of the dead sources 2/3 only:** 33, 36, 42, 43, 45–47 and 57–70.<br>• **Groups:** 4 Balancing Gas, 5 Injection, 6 Withdrawal, 7 Demand, 8 Supply, 9 Temperature, 10 `TOTAL`, 17 Inventory.<br>• **Categories:** 4 `Actual`, 5 `Forecast`.<br>• **(group, operation) pairs:** storage row 12 is stored as `Withdrawal / Pipeline Balancing Injection`. `Balancing Gas / PG&E Total Gas in Storage` runs to 2026-09-13 in source 7 and to `CategoryDate` 2026-09-18 in source 6 | [SQL] |
| 8 | **No legacy duplicates:** 0 duplicate groups in any of sources 1–9 per `(API_Param, GroupId, CategoryId, OperationId, CategoryDate, SubgroupId)`. **Exactly one vintage per `ReportDate`** in every source (987 each for 6 and 8). So the §9.3 de-dup step has nothing to remove today | [SQL] |
| 9 | **⚠ changes §5.4 (forecast cells), as this item's "if present" foresees. Legacy forecast vintages (source 6) hold 0 for inventory almost everywhere:**<br>• `Imbalance Gas in Storage`: 0 in all 3,655 forecast cells;<br>• `PG&E Total Gas in Storage`: 0 in every D+1..D+3 cell and in 632 of 987 D cells;<br>• `Working` (from 2026-09-16): 0 in every D+1..D+3 cell and in 55 of 92 D cells;<br>• `Base`: never 0.<br>Unlike in actuals, the forecast `Total` is 0 as well rather than equal to Base, so the actual-side rule does not fit as written. Today's archive and JSON show the same zeros for D+1..D+3 | [SQL]; [GET] |
| 9 | **PG-H1's precondition holds.** All 5,297 `COMPOSITE TEMPERATURE` rows (source 3: 198, 8: 3,655, 9: 1,444) are within 3.1e-6 of their one-decimal rounding; none is beyond 1e-4. No other PG&E value is fractional | [SQL] |
| 10 | **Pending** (48 h DEV run). So far: all 8 GETs (this UA, no cookies, gzip accepted and served) returned 200 | [GET] |
| 11 | **Mako's time-zone data follows the US rule.**<br>• `AT TIME ZONE 'Pacific Standard Time'` changes offset at 2026-03-08 10:00 UTC (−08 → −07) and 2026-11-01 09:00 UTC (−07 → −08), and likewise in 2027 (03-14, 11-07).<br>• Central changes at 08:00 and 07:00 UTC on the same days.<br>• A local time in the fall-back hour gets the daylight offset; one in the spring gap moves forward an hour | [SQL] |
| 12 | Shared items: see SoCalGas §13a, items 1–4 and 7 | — |

## 14. Risks

- **The JSON servlets are undocumented app backends**; S3 may not be achievable, leaving plan numbers
  unknown.
- **A forecast posting replaced within 15 minutes is lost**, and a day with no capture is lost for good.
  A late plan posted after 23:57 PT would still be missed (§13 item 6b).
- **New forecast vintages drop the inventory placeholder rows** (no Imbalance; Working/Total only where
  non-zero), so a consumer summing forecast inventory sees fewer rows than in legacy vintages.
- **Storage history changes meaning in Mako** (§9.5): any consumer still reading the old mislabelled
  `Balancing Gas / Total` loses it (archived).
- **Forecast vintages now hold the day's last plan**, not the 08:05 PT read.
- **`OperationValue` becomes `float`** in the non-pivot views (SoCalGas §9.5).
- **Shared table:** guarded by SoCalGas §9.3; the isolation test runs in both modules.
- **Data lives in two places**, `PGE` and Mako.

## 15. Deliverables by stage

- **API_DOCUMENTATION_EXPERT:** the J0 addendum (§13 item 1), before JSON mode is built.
- **DATABASE_DEVELOPER:** `sql/PGE/001_CreatePGEDatabase.sql` (line 1 `USE [master];`, then
  `USE [PGE];`, seed), `002_CreatePGETvpTypes.sql`, `003_CreatePGEProcedures.sql` (with the views),
  `004_CreatePGEComparison.sql`, `999_DropPGEObjects.sql` (`arm` only); `sql/PGE/005_MergePGEToMako.sql` (PG-H2, the merge proc, `USE [Mako];`, run at
  the cutover); `sql/PGE/hotfixes/` PG-H1, PG-H3,
  DropLegacy and the shared legacy drop (`USE [Mako];`); `sql/Core/hotfixes/<date>_AddPGE.sql`. Shared
  SH1–SH3 are SoCalGas's deliverable. `sql-formatting` and parse checks as always.
- **CODER:** `src/DataLoader.PGE/`; appsettings outside `EnabledLoaders`; `tests/DataLoader.PGE.Tests/`;
  `docs/runbooks/pge.md` (ownership, environments, data, diagram: archive → `arm` → `vw_Mako_*` →
  `DLP.merge_pge` → `vendor.Operations_Forecast` → four views; §10; support runbook).
- **CODE_TESTER:** module tests (Core unchanged by PGE).
- **DATA_QUALITY_VALIDATOR:** only after step 2.

---

## 16. Open decisions (owner)

**All decisions in this section, including the shared X1–X4, were accepted by the owner on 2026-12-16.**

| # | Decision | Proposed default |
|---|---|---|
| PG1 | Forecast representation in Mako | One vintage per issue day = **the day's latest plan**, updated in place until the day ends; every distinct version kept in `arm`. Alternative: every version as its own vintage (like SoCalGas source 4), with consumers picking by `VintageAt` |
| PG2 | Reads before the day's first plan | Never stored as today's vintage (horizon T+2 = "plan not yet posted") |
| PG3 | S3, the JSON servlets | Ship on the archive; adopt the JSON for the forecast read and plan identity only after J0 (documented) and J1 (values match) |
| PG4 | Storage history after the 2026-09-14 template change | Mako source 7 follows the vendor's current rendering for all history; the mislabelled `Balancing Gas / Total` legacy rows are archived and removed. Alternative: keep them alongside |
| PG5 | Zero placeholders | Flagged in `arm`, never sent to Mako |
| PG6 | Provisional D−1 actuals in Mako | Not sent; Mako actuals start at D−2 (the legacy's timing), via the merge's eligibility sweep. Alternative: send D−1 and let it converge in place |
| PG7 | Legacy temperature rounding | PG-H1: archive, then round to one decimal (sources 3, 8, 9) |
| PG8 | Backfill start | 2015-01-01 (S4); earlier only if §13 item 3 finds data and the owner asks |
| PG9 | Cadence | 15 minutes, 07:12–23:57 CT (`12,27,42,57 7-23 * * *`); hourly outside 05:00–15:00 PT if the CDN objects |
| PG10 | Dead sources 2/3 and their `_OLD` views | Left as they are (decision B); only the view join is removed |
| X1–X4 | Shared: `FLOAT`, the legacy-overlap floor, SH1–SH3 ownership (SoCalGas), archive before adopt | As proposed in SoCalGas §16; decided once for both modules |

### 16a. Raised by the 2026-12-16 revision (for the owner)

| # | Decision | Proposed default |
|---|---|---|
| PG11 | Catch the announced 11:00 PM PT plan (§13a item 1), which falls after PG9's window | Extend the cron to `12,27,42,57 0-1,7-23 * * *` (adds 00:12–01:57 CT = 22:12–23:57 PT, 8 runs, forecast units only). "Catch it next morning" is impossible: by then the archive shows the next day's horizon, and a past issue day's forecast cannot be re-read. Revisit with §13 item 6b after the shadow |
| PG12 | How S3 applies when the JSON cannot supply every row (`Inventory Change` has no JSON field; 9 rows unidentifiable, §13a item 2) | The archive stays the value read; the JSON only tags each new version with its plan number and posting time. JSON values replace the archive only if J0 maps all 47 rows and J1 passes |

The forecast placeholder rule (§5.4) applies PG5 as accepted and needs no new decision. SC9 (SoCalGas
§16a: the new Mako columns stay NULL-able on Standard Edition) is shared and decided there.
