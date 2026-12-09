# NUCORE Integration API

ARM's own risk system (NUCORE), read through the `NUCORE.IntegrationService` gateway at
`https://prodarmapigateway.azurewebsites.net`.

Everything in this document was verified against the live production API on **2026-10-16**
unless marked otherwise.

---

## 1. Discovery, auth and the spec

The gateway publishes an **OpenAPI document**, and it is the authority on parameter names.
It is **not** at any of the usual paths (`/swagger/v1/swagger.json` is 404); the URL is
listed inside `/swagger/index.js`:

```
https://prodarmapigateway.azurewebsites.net/swagger/docs/v1/Integration
```

A copy is checked in at `docs/apis/NUCORE.openapi.json`, alongside
`docs/apis/NUCORE.observed-profile.json` — a profile of real full-day responses that is the
evidence behind every `VARCHAR` size and every `DATETIME2`-vs-`DATETIMEOFFSET` choice in
`sql/NUCORE`. Both are inputs to `scripts/Generate-NucoreSchema.ps1`.

**Auth** is a single request header, `X-Api-Key`. Missing, empty or wrong all return a clean
`401`. 🔒 The key is never in source, config or a commit: `appsettings.json` carries the
`SEE_DB` sentinel and the real value is resolved at run time from
`core.Param(LoaderName='NUCORE', ParamName='ApiKey')`, or from the environment override
`DATALOADER_Loaders__NUCORE__ApiKey`.

**Response envelope** — identical across every endpoint:

```json
{ "success": true, "recordsReturned": 300, "totalRecords": 9378,
  "pageSize": 300, "page": 1, "totalPages": 32, "data": [ ... ] }
```

`success` has been `true` on every observed response, including empty ones, but the loader
reads it rather than assuming it.

---

## 2. The ten endpoints

| Endpoint | Date parameter | Rows / day | Columns |
|---|---|---:|---:|
| `/Integration/api/risk/VarResults/Get` | `VarDate` | 9,378 | 18 |
| `/Integration/api/risk/PositionSummary/Get` | `SystemDate` | 13,555 | 118 |
| `/Integration/api/risk/PnlExplain/Get` | **`CurDate`** | 11,364 | 120 |
| `/Integration/api/risk/PositionDetails/Get` | **none** | 2,468,453 *(all history)* | 165 |
| `/Integration/api/risk/Volatilities/Get` | `SystemDate` | 147,908 | 15 |
| `/Integration/api/risk/SettlementPublicationIndexPrices/Get` | **`LocalTimeFrom`/`LocalTimeTo`** | 1,823 | 20 |
| `/Integration/api/risk/ProductSpecCurves/Get` | **`SystemDateFrom`/`SystemDateTo`** | 44,351 | 25 |
| `/Integration/api/risk/CurveScalars/Get` | `SystemDate` | 698 | 52 |
| `/Integration/api/risk/RtHourlyPositions/Get` | **`FlowDateFrom`/`FlowDateTo`** | 5,128 *(per flow date)* | 54 |
| `/Integration/api/risk/TradeBlotterView/Get` | **`TradeDateFrom`/`TradeDateTo`** | 9,914 *(all trades)* | 68 *(of 73)* |

Every endpoint also accepts `Page`, `PageSize` and `SortFields`. Several accept extra
filters the loader does not use (`TradeStatus`, `Trader`, `ProductSpec`, `InstrumentType`,
`SettlementPublication`, `Frequency`, `ProductGroup`, `ProductRegion`).

### 2.1 The two endpoints added 2026-11-05

Both were live-verified end to end on that date. They are the only two taking a **From/To
pair** rather than a single date parameter, and the pair is not the same shape in each case.

**`SettlementPublicationIndexPrices`** — published settlement prices per publication index
(e.g. `ERCOT DA LMP` / `LZ_AEN`), at 15-minute and hourly granularity.
History begins **2024-11-01**; 1,241,136 rows in total. Its measures are `SettlePrice`,
`SystemEnergyPrice`, `CongestionPrice` and `MarginalLossPrice` — note the last three were
**constant 0 across all 56,486 rows profiled**, so only `SettlePrice` currently carries data.

**`ProductSpecCurves`** — the daily forward curve per product spec and trade month, with
prior-day prices and daily returns alongside. History begins **2024-11-01**; 10,551,909 rows
in total, and the daily volume has grown sharply (6,933 rows on 2024-12-04 against 44,351 on
2026-10-15), so a full backfill is ~10M rows.

Neither DTO carries `id`, `guid`, `recordState` or `entityName`, so §3.5 does not apply to
them. `SettlementPublicationIndexPrices` does expose a real vendor surrogate,
`settlementPublicationIndexPriceId` — see §5 for why it is still not the key.

### 2.2 The three endpoints added 2026-12-08

All three were profiled and key-checked against complete populations on 2026-12-08 (samples
in `NUCORE.observed-profile.json`). Each answers `200` with zero rows for an empty date, and
each accepts the exact `SortFields` the loader sends.

**`CurveScalars`** — ERCOT hourly shaping scalars per trade month: `he1`…`he24` with the
prior value of each (`priorHe1`…`priorHe24`), by `curveScalarType` (`ERCOT`, `Houston`,
`North`, `PLN_ALL`, `South`, `West`) and `curveScalarDef` (`Weekday`, `Weekend/Holidays`).
A single `SystemDate`; **omitted, it answers with the latest system date** (§3.3 applies).
Weekends are empty. History starts between 2024-11-01 (empty) and 2025-01-02 (148 rows); the
day's size has grown with the types (138 rows through 2026-03, 698 on 2026-12-07). **Merges**
on `(systemDate, tradeMonth, curveScalarType, curveScalarDef)`, unique over 5 complete days
(1,720 rows); without `curveScalarDef` every row collides with exactly one other.

**`RtHourlyPositions`** — real-time hourly power positions per trade detail and flow hour.
⚠ **There is no system date: every row is the CURRENT position**, so a flow date's rows change
as trades are booked, amended and realised (`realizedFlag` N → Y). Flow dates run from
**2025-07-01 to 2030-02-28** (3,639,241 rows on 2026-12-08), and the far end moves whenever a
longer trade is booked. `FlowDateFrom`/`FlowDateTo` are whole dates, both inclusive; day
slicing is lossless (2026-12-07's 5,128 + 2026-12-08's 4,744 = the two-day window's 9,872).
Unfiltered it does NOT default to "today + 30 days" as the spec says. It returned 139,627
rows. `hour` is a 4-character hour-ending label (`0100`…`2400`); spring-forward has 23 of them
and fall-back repeats `0200`, with nothing on the row to tell the two `0200`s apart.
⚠ **No usable key.** Over 11 complete flow days (10,822 rows, both 2026 DST days included)
`(pdThTradeId, detailId, flowDate, hour)` has 375 colliding groups. Only 115 of them are exact
duplicates: 186 differ only in `amount`, 72 in `direction`/`productSpec`/`product`, and 15 in
`actualQuantity` too. De-duplicating would destroy real positions, so a flow date is
**replaced** wholesale. `pdThTradeId` equals `tradeId` on every row seen.

**`TradeBlotterView`** — one row per trade, with its terms, counterparties and CURRENT
valuation (`ttlPnl`, `mktPrice`, `percOfMkt`, `tradeStatus`). These change daily for every open
trade, however old its trade date. `TradeDateFrom`/`TradeDateTo` are inclusive. Omitted, it
answers with the current month. Day slicing is lossless (29 + 56 = 85). The whole history is
small: **9,914 trades from 2025-01-01**, one request. ⚠ **41 trades carry a Saturday or Sunday
trade date.** ⚠ **`tradeId` is not a key:** over the complete population 73 ids appear 2–3
times (178 rows). Every copy is byte-identical today, the same pattern as `PnlExplain`, so trade
dates are **replaced** rather than merged. `pricing` is a free-text leg description up to
**4,941 chars**, hence `VARCHAR(MAX)`. Five declared properties are **not stored**, because they
were empty/null on all 9,914 rows: `significantNewTradeViolations`, `tradeAnomalyAlerts`,
`positionDetails`, `tradeAttributeValues` (arrays) and `doddFrankAttributes` (object). The
reader **fails the unit** if any of them arrives populated.

---

## 3. Behaviours that are silent if you get them wrong

### 3.1 `PnlExplain` ignores `systemDate`; its parameter is `CurDate`

Asked with `systemDate`, the endpoint returns **HTTP 200** and the **latest** run — for
every date. Verified: `systemDate=2026-10-14`, `=2025-10-15` and `=2024-01-10` all came back
as `curDate 2026-10-15`, 11,376 rows. Nothing in the response says the parameter was
ignored; the only tell is an identical `totalRecords` across unrelated dates.

With the correct `CurDate=2026-10-14` the same day returns **11,364** rows — a different
figure, which is the proof the parameter is now doing something.

The vendor's own spec confirms it: `PnlExplain`'s only date parameter is `CurDate`.

### 3.2 `PositionDetails` has no date parameter at all

The spec lists exactly `TradeMonthFrom`, `TradeMonthTo`, `TradeStatus`, `Page`, `PageSize`,
`SortFields`. Every date-ish name tried — `systemDate`, `positionDate`, `curDate`, `date`,
`asOfDate`, `asofDate`, `valuationDate`, `sysDate`, `tradeDate`, `priorDate` — was accepted
and **ignored**, each returning the same 2,468,453 rows.

One unfiltered call therefore returns the **entire history**: 2,468,453 rows spanning
**392 system dates (2025-03-27 … 2026-10-16)** and roughly **10 GB** of JSON. Rows are
ordered by trade, not by date — the first 100,000 rows alone span the whole range.

**`pageSize=500000` answers HTTP 504** after four minutes. `pageSize=25000` returns in ~39 s
(104 MB); `pageSize=100000` in ~133 s (405 MB).

**`TradeMonthFrom`/`TradeMonthTo` is the only partition the vendor offers, and it is
lossless.** The yearly census sums to exactly the unfiltered total:

| Trade-month year | Rows |
|---|---:|
| 2025 | 697,098 |
| 2026 | 946,664 |
| 2027 | 690,128 |
| 2028 | 119,952 |
| 2029 | 7,231 |
| 2031 | 7,380 |
| **Total** | **2,468,453** ✓ |

### 3.3 Omitting the date parameter returns 200 with the LATEST day

Not an error — the newest day's data, under whatever date you thought you asked for. So a
dropped or misspelled parameter is indistinguishable from success by status code alone.

Every response echoes its own date column, so **the loader asserts the echoed date equals
the requested one** and fails the unit otherwise. This is
`NucoreSourceReader.EchoedDateMatches`, and it is the single most important check in the
loader. A live negative control confirms it fires.

### 3.4 A legitimate empty read and a malformed request look nothing alike — and neither is loud

| Condition | Response |
|---|---|
| Weekend / holiday / pre-history date | `200`, `totalRecords: 0` — **legitimate empty read** |
| Future date | `200`, `totalRecords: 0` |
| Date parameter omitted | `200`, **latest day's data** |
| Date in the wrong format (`10/14/2026`) | `200`, leniently parsed |
| **Garbage date string** | **`500`**, empty body |
| Unknown `SortFields` value | `400`, `Invalid sort field: <name>` |
| Missing / wrong / empty `X-Api-Key` | `401` |
| `pageSize` far too large | `504` |

⚠ **The `500` is deterministic, not transient.** It is what a malformed request gets. Polly's
stock `HandleTransientHttpError` treats every 5xx as retryable, which would burn the whole
retry budget before failing anyway and bury the real cause — so `NucoreHttp.IsTransientStatus`
retries only `408`, `429`, `502`, `503`, `504`.

### 3.5 `id` and `guid` are always zero

On every row of every endpoint, `id` is `0` and `guid` is
`00000000-0000-0000-0000-000000000000`. `recordState` is constant `0` and `entityName` is
just the DTO class name. **None of these is usable as a key** — a key of `(date, guid)`
collapses a 9,378-row day to one row.

This applies to the original five endpoints. `SettlementPublicationIndexPrices` and
`ProductSpecCurves` do not carry these columns at all.

### ⚠ 3.6 A date-only bound on `SettlementPublicationIndexPrices` means MIDNIGHT, not the day (verified 2026-11-05)

`LocalTimeFrom` / `LocalTimeTo` are **datetimes**, not dates. A bare date is parsed as
midnight, so it selects the midnight *instant*:

| Request for 2026-10-15 | Rows |
|---|---:|
| `LocalTimeFrom=2026-10-15&LocalTimeTo=2026-10-15` | **56** |
| `LocalTimeFrom=2026-10-15T00:00:00&LocalTimeTo=2026-10-15T23:59:59` | **1,823** |

The 56 rows are one per index at hour `0100` — a plausible-looking answer that silently
drops 97% of the day. Every row echoes the right date, so the date-echo check in §3.3 does
**not** catch it.

**`LocalTimeTo` is also INCLUSIVE**, which rules out the obvious alternative of bounding
with the next midnight:

| Request | Rows | Days spanned |
|---|---:|---:|
| `From=2026-10-15T00:00:00`, `To=2026-10-16T00:00:00` | 1,879 | 2 |
| `From=2026-10-15T00:00:00`, `To=2026-10-15T23:59:59` | 1,823 | 1 |

The 1,879 is 1,823 + day 16's own 56 midnight rows, which day 16's unit would then load
again.

With `00:00:00`/`23:59:59` the split is **lossless**: day 15 (1,823) + day 16 (1,823) =
3,646, exactly what the two-day window returns. The data is 15-minute granularity (latest
observed `23:45`), so nothing falls between `23:59:59` and the next midnight.

`ProductSpecCurves`' `SystemDateFrom`/`SystemDateTo` are plain dates and are inclusive on
both ends; its day split is lossless too (44,351 + 44,388 = 88,739).

### ⚠ 3.7 `SettlementPublicationIndexPrices` publishes on weekends, and up to 21 days late (verified 2026-11-05)

Three calendar facts, each of which quietly loses data if the loader's platform-wide
defaults are applied to this endpoint:

| Day (2026-10) | Weekday | `SettlementPublicationIndexPrices` | `ProductSpecCurves` |
|---|---|---:|---:|
| 16 | Friday | 1,823 | 44,388 |
| 17 | **Saturday** | **1,823** | 0 |
| 18 | **Sunday** | **1,823** | 0 |
| 19 | Monday | 1,823 | 44,425 |

1. **It publishes seven days a week** — power flows every day. The loader ships
   `SkipWeekends: true`, which is right for the other six endpoints and would discard
   **two days in every seven** here. An unvisited day produces no error and no gap anyone
   would notice without counting.
2. **It publishes into the future.** Rows exist for tomorrow (456 of an eventual 1,823 when
   measured), and `createdAt` runs up to **14 days before** the flow day — these are
   day-ahead prices. A window ending at today picks every day up a day late.
3. **It is restated for up to 21 days.** `modifiedAt` reaches flow day + 21 on 2026-10-15
   and + 20 on 2026-06-10. `SettledAfterDays: 3` would freeze a day two and a half weeks
   before the vendor stops correcting it, and a settled unit is skipped *without a request*,
   so every later correction is lost in silence.

`ProductSpecCurves` has none of these: weekends are genuinely empty, nothing is published
ahead, and a closed day stops changing within a day or so.

### 3.8 `ProductSpecCurves` does NOT default to the current system date

The vendor's spec says `SystemDateFrom`/`SystemDateTo` "will default to the current system
date if left blank". They do not — an unfiltered call returns **all 10,551,909 rows** of
history, and takes ~15 s just to count them. This is harmless given the loader always sends
both bounds, but it means an exploratory call is far more expensive than the spec implies.

### ⚠ 3.9 `SettlementPublicationIndexPrices`' `localTime` repeats on a DST fall-back day (found 2026-11-09)

`localTime` is Central **wall-clock with no offset**. On the fall-back day the 01:00–01:45
hour happens twice, so two rows carry the same `localTime` and index and differ only in
`beginningUtc`:

| Day | Rows | Collisions on `(localTime, spi, spif)` | on `(beginningUtc, spi, spif)` | on `(localTime, beginningUtc, spi, spif)` |
|---|---:|---:|---:|---:|
| 2024-11-03 (fall-back) | 475 | 19 | **19** | 0 |
| 2025-11-02 (fall-back) | 1,529 | 61 | **5** | 0 |
| 2026-11-01 (fall-back) | **1,900** | **75** | 0 | 0 |
| 2025-03-09, 2026-03-08 (spring-forward) | 1,729 / 1,731 | 0 | 0 | 0 |

The original key `(localTime, spi, spif)` had been verified over five days with no
fall-back day among them, so on 2026-11-01 the loader's duplicate guard refused the unit on
**every run from 2026-11-07** and that day was never loaded.

`beginningUtc` alone is **not** a fix: on the two older fall-back days the vendor maps local
00:00 **and** local 01:00 of some hourly indexes to the **same** `06:00Z` (00:00 CDT is
really 05:00Z), so it collides there instead. Only the pair is unique, and that is the key
now. A day's row count also changes on DST days (1,900 on fall-back), so 1,823 is not an
invariant.

---

## 4. Paging

`Page` is 1-based. A page past the end returns **`200` with `recordsReturned: 0`**, not an
error, so **an empty or short page is the stop condition**.

`SortFields` takes a comma-separated list, with a `-` prefix for descending. An unknown field
returns `400` by name.

### ⚠ 4.1 Paging without a sort is NOT stable (verified 2026-10-18)

This is the most dangerous behaviour in the API, because half of it is invisible.

Fetching one `Volatilities` day (147,908 rows) at `pageSize=20000` **without** `SortFields`:

| | |
|---|---|
| rows on page 1 | 20,000 |
| rows on page 2 | 20,000 |
| **keys appearing on BOTH pages** | **111** |

With `SortFields` set, the same two pages overlap by **zero**.

111 rows returned twice also means **111 rows were never returned at all**. The duplicates
are loud — they violate a primary key — but the omissions are completely silent. Measured
against the live API, a loader that paged unsorted left `Volatilities` short by ~2.6% per
day (2026-10-14: 144,107 stored vs 147,908 available).

**Every request must therefore carry `SortFields`**, not only the paged ones. The loader
sends the most discriminating column list each endpoint offers (`NucoreEndpoint.SortFields`),
and additionally reconciles the rows it read against the envelope's own `totalRecords`, so a
residual shortfall fails the unit instead of being stored.

Only endpoints needing more than one page are exposed: at `pageSize=20000` that is
`Volatilities` (8 pages/day) and `PositionDetails`. `VarResults` (9,378/day) and
`PositionSummary` (13,555/day) are single-page and were verified complete.

### 4.2 Descending sort and the watermark

**`SortFields=-systemDate` works on `PositionDetails`**, and that is what makes an endpoint
with no date filter incremental: the loader pages a trade month newest-first and stops below
the newest date already stored (`dbo.usp_GetPositionDetailsWatermark`). Without it, every run
would re-download all of history.

The loader sends `-systemDate,tradeId,detailId,tradeMonth`. The trailing columns make the
order as close to total as the payload allows — though see §5, which shows that no column
list makes it genuinely total for this endpoint.

---

## 5. Natural keys — and the three endpoints that have none

⚠ **Read this section before giving any NUCORE table a primary key.** Three of the seven do
not have one, and the first attempt at this loader gave keys to four of them on the strength
of a single sample each. One of those keys failed in production.

### How the keys were (re-)verified

A uniqueness check on this vendor is only meaningful if it is:

1. **over a complete population** — a whole day, or a whole trade month. The original
   `PositionDetails` key was "verified unique" over 100,000 rows that were the first page of
   a **trade-ordered** response and covered just **130 distinct trades**. Over five complete
   trade months (443,477 rows) the same key has 45,151 duplicates.
2. **compared the way SQL Server will compare** — as converted values, not raw JSON text.
   `7.5` and `7.50` are different strings and the same `DECIMAL`.
3. **repeated across several periods** — `PnlExplain`'s key is unique on five of the six days
   sampled and not on the sixth.

### The four keys that survived

| Table | Key | Verified over |
|---|---|---|
| `VarResults` | `VarDate, VarBucket, LegalEntity, ConfidenceLevelId, HoldingPeriod, TradeBook, TradeMonth, ProductSpec` | 7 complete days, 2025-10 → 2026-10 |
| `Volatilities` | `SystemDate, ProductSpec, InstrumentType, StartTradeMonth, EndTradeMonth, PutCallFlag, StrikeType, StrikePrice` | 5 complete days, 712,004 rows |
| `SettlementPublicationIndexPrices` | `LocalTime, BeginningUtc, SpiSettlementPublicationIndexId, SpifSettlementPublicationIndexFrequencyId` | 9 complete days incl. **every DST change day** since 2024-11, 14,637-row union (2026-11-09) — see §3.9 |
| `ProductSpecCurves` | `SystemDate, PrsSpecId, TradeMonth, StartFlowDate, LocalStartFlowHour` | 5 complete days, 134,750 rows, 2024-12 → 2026-10 |

`ProductGroup` is deliberately **not** in `VarResults`' key — the key is already unique
without it, and it is a 100-character space-padded column that would cost 400 bytes of index
for nothing.

### The two keys added 2026-11-05

Both were checked day-by-day **and across the five days combined**, since a table-wide
primary key has to survive the union, not just each day. Every day also reconciled against
the envelope's own `totalRecords`, so each population really was complete:

- `SettlementPublicationIndexPrices` — 1,823 / 1,821 / 1,820 / 1,804 / 460 rows, zero
  duplicates at every stage.
- `ProductSpecCurves` — 44,351 / 41,861 / 33,921 / 7,684 / 6,933 rows, zero duplicates.

Two choices in those keys are deliberate:

**`SettlementPublicationIndexPriceId` is NOT the key**, although it is a genuine vendor
surrogate (unlike `id`, §3.5) and was equally unique over the same population. It carries no
business meaning, it would not group a day together in the clustered index, and a vendor-side
re-issue would silently append rather than update. The id-based natural key costs 16 bytes;
the equivalent text key (`SettlementPublication + Index + Frequency + LocalTime`, also
verified unique) costs ~460.

**`ProductSpecCurves` needs the flow-date pair.** The obvious coarser key
`(SystemDate, PrsSpecId, TradeMonth)` leaves **33,734 duplicates** in a 44,351-row day — one
spec/month holds many flow periods. `RiskType` is *not* needed; the key is already unique
without it.

Both keys **lead with the date column**, matching `VarResults` and `Volatilities`, so the
clustered index groups a day together.

### `PositionSummary` — no key

A full day of 13,555 rows. A 30-column candidate — every dimension the payload carries
**plus** `mktPrice` and `contractPrice` — still left **6 collisions**:

```
key = 2026-10-14 | tradeId 1376 | 202508 | HB_NORTH_5X16_FIN
  totalTradeQuantity   -336          |  -1344
  contractPrice         139.75       |   139.7
  totalRealizedAmount    33918.1875  |   135605.55
```

### `PnlExplain` — no trustworthy key

`(CurDate, TradeId, DetailId, TradeMonth, ProductSpec)` is unique on 2026-10-15, 2026-09-30,
2026-06-16, 2026-03-10 and 2025-12-19 — and **not** on 2025-10-15, which carries **19
byte-identical copies** of one row (1,712 distinct keys for 1,730 rows). On a first load all
19 take the `NOT MATCHED` branch and the INSERT violates the primary key.

Those duplicates are exact, so de-duplicating would be lossless *today*. That was observed on
one day, and betting on it is precisely the mistake that caused the `PositionDetails` outage.

### `PositionDetails` — no key exists, and none can be built

Over five complete trade months (443,477 rows):

| Candidate key | Duplicates |
|---|---:|
| `SystemDate, TradeId, DetailId, TradeMonth` *(the original)* | 45,151 |
| … `+ SpecId` | 2,189 |
| … `+ PriceType, SettlementIndex` | 129 |
| … `+ ProductId` | 129 |

And the 129 survivors are **not** exact duplicates. One group holds **17 distinct settlement
rows** for the same trade, detail line, month, spec and price leg, at 17 different contract
prices:

```
key = 2025-12-19 | 5455 | 7804 | 202509 | 103 | Float | ERCOT RT LMP-HB_NORTH-15 Minute
  contractPrice       0 | -2.6 | -1.32 | -0.32 | ... | 11.41 | 10.78 | 0.09 | ... | 1.61
  realizedAmount      0 |  2.6 |  1.32 |  0.32 | ... |     0 |     0 | -0.09 | ... | -1.61
  units              64 |    8 |     8 |     8 | ... |     8 |     8 |     8 | ... |    8
```

De-duplicating these would destroy real realized P&L.

### What the loader does instead

All three are **replaced**, not merged — the day (or the `(TradeMonth, SystemDate)` scope) is
deleted and re-inserted wholesale, which is what a snapshot actually means and needs no key
at all. See `docs/design/NUCORE.md` §5.

---

## 6. Data shape notes

- **Padded strings.** Fixed-width `CHAR` columns arrive space-padded — `VarResults.productGroup`
  is padded to 100 characters. All strings are trimmed on the way in, uniformly, so both
  sides of any later comparison agree.
- **Bare business dates.** Most dates are `2026-10-14T00:00:00` with no zone and are stored
  as `DATETIME2(7)` with `DateTimeKind.Unspecified`. Parsing them as local-or-UTC and
  converting would move them across a day boundary — and they are primary key columns.
- **Three offset-bearing stamps.** Only `createdAt`, `modifiedAt` and `originalModifiedAt`
  carry an offset (`2026-10-14T13:29:54.623437+00:00`); they are `DATETIMEOFFSET(7)`.
  `originalModifiedAt` is usually the sentinel `0001-01-01T00:00:00+00:00`.
- **Numbers are `double` in the spec, `DECIMAL(28,12)` in the database.** These are money and
  risk values that get `SUM`med downstream, where binary floating point drifts. The widest
  scale of *meaningful* data is **10** (the option greeks: `priorDelta -0.9094652105`,
  `gamma 0.4483348049`); the largest magnitude is ~3.57e6. `(28,12)` keeps every observed
  digit with 16 integer digits of headroom. Values are rounded in C# before they reach the
  server, so an over-precise value is a visible decision rather than a silent truncation.
  ⚠ `ProductSpecCurves` reports scales up to **18** (`dailyPriceReturn`, `price`), but that
  is binary floating-point noise from the vendor's `double` round-trip — the same artefact
  ICE shows as `78.01000000000001` — not real precision. Rounding it to 12 is correct; it is
  not a reason to widen the declared scale.
- **Business days only — for five of the seven endpoints.** A 14-day census found data on
  every weekday and `totalRecords: 0` on every Saturday and Sunday. Holidays behave the same
  way but are not predictable, so the loader skips weekends by configuration and treats
  everything else as a legitimate empty read.
  ⚠ `SettlementPublicationIndexPrices` is the exception and carries a **full day of prices
  every Saturday and Sunday** — see §3.7. It opts out of the weekend skip in its descriptor.

---

## 7. Live verification (2026-10-16)

The real `NucoreSourceReader` was run against the live API for every endpoint, with a
counting sink in place of SQL:

| Endpoint | Unit | Rows read | Dropped | Pages | Elapsed |
|---|---|---:|---:|---:|---|
| VarResults | 2026-10-14 | 9,378 | 0 | 1 | 1.9 s |
| PositionSummary | 2026-10-14 | 13,555 | 0 | 1 | 12.2 s |
| PnlExplain | 2026-10-14 | 11,364 | 0 | 1 | 3.9 s |
| PositionDetails | tradeMonth 202601 | 43,472 | 0 | 3 | 92.4 s |
| Volatilities | 2026-10-14 | 147,908 | 0 | 8 | 12.6 s |
| **Total** | | **225,677** | **0** | | |

All 436 columns converted; every row produced a full value array. A negative control with a
deliberately wrong parameter name confirmed the date-echo guard fires rather than storing the
latest day.

### 7.1 The two endpoints added 2026-11-05

Verified directly against the live API, paging each unit to completion and reconciling every
read against the envelope's own `totalRecords`:

| Endpoint | Units read | Rows | Reconciled | Notes |
|---|---|---:|---|---|
| `SettlementPublicationIndexPrices` | 5 complete days + one full month | 7,728 + 56,486 | 5/5 and 1/1 exact | key unique per day and combined |
| `ProductSpecCurves` | 5 complete days | 134,750 | 5/5 exact | key unique per day |

Also confirmed live: day-slicing is lossless for both (§3.6); a garbage date returns **500**
for both, matching §3.4 and the existing retry predicate; an unknown `SortFields` value
returns **400**; the key columns are accepted as sort fields in camelCase; and pages 1 and 2
of a day under the shipping sort overlap by **0** rows.

### 7.2 Deployment status (2026-11-05)

`ARMH-OPSDB01` / `NUCORE` **is deployed and loaded** — 16,537,682 rows across the original
five tables (`Volatilities` 11,323,594; `PositionDetails` 2,588,859; `PositionSummary`
1,020,052; `PnlExplain` 849,663; `VarResults` 755,514). *(An earlier version of this
document said the SQL had never been deployed; that has not been true since the first
production run.)*

The **two new tables do not exist in production yet**. Their DDL, TVP types and merge procs
are generated and parse-checked but unrun — see `docs/design/NUCORE.md` for the exact
hand-over commands.

---

## 8. See also

- `docs/design/NUCORE.md` — the loader's design of record
- `docs/apis/NUCORE.openapi.json` — the vendor's own spec
- `docs/apis/NUCORE.observed-profile.json` — observed column profile
- `scripts/Generate-NucoreSchema.ps1` — generates the descriptors and all four `.sql` files
