# Eurostat loader: design (replaces `API_Loader` rows 37–41)

Status 2026-12-16: stage 2 (design). Nothing is built or deployed, and the `Eurostat` database does
not exist yet. Vendor facts come from `docs/apis/Eurostat.md`, cited as "API §n". Any number this
design needs that is not in that doc is listed in §13 as a fact to verify. Estimates are labelled as
estimates. None is invented.

Eurostat is the second of six modules absorbed from `etl-tools\API_Loader`
(`docs/design/ApiLoaderAbsorption.md`). It follows the patterns P1–P9 that Gaslytics set
(`docs/design/Gaslytics.md` §0, binding). §0 below says how each one applies here, where Eurostat
deviates and why, and three refinements the remaining modules may reuse.

**Binding inputs and where each is met**

| Input | Met in |
|---|---|
| A. The Mako tables and views keep working, fed by `Mako.DLP.merge_eurostat` after each run | §9 |
| B. History stays in Mako; nothing is copied into `Eurostat` | §5.6. The legacy chdd table is kept (renamed) and every row a hotfix removes is archived first (§9.5) |
| C. Corrected values | §9.8 lists the consumer-visible corrections |
| U1. Keep only the latest values | §7.4: MERGE in place. `arm.DatasetRelease` keeps per-release counts, not values |
| U2. Confidential and missing cells stored as rows carrying the flag | §8.1 (`arm`), §9.3 (Mako, E2) |
| U3. Withdrawn observations marked; views filter them out | §7.4 tombstones in `arm`; §9.4 Mako deletes them, so the views never show them |
| U4. English labels only; aggregates loaded as published | §3.3 (`lang=EN`), §8.2 |
| O1. `StagedScopeWriter` lives in Core | §7.1 |
| Conventions: own DB via `001`; `arm`; typed tables; TVP→MERGE on change; Central times; watchdog and dispatcher; outside `EnabledLoaders` until the SQL is deployed | §8, §11 |

---

## 0. Patterns applied

| # | Pattern (Gaslytics §0) | How Eurostat applies it |
|---|---|---|
| P1 | Staged scope mirror | **The scope is one whole dataset.** A unit stages every cell of one release under a `LoadToken`, in batches. Then **one** `arm.usp_Apply_<dataset>` call makes the table equal to the release: insert, update on change, tombstone, revive (§7.4). |
| P2 | One scope object per unit | A `DatasetRelease` object (dataset code, data token, structure token, `OBS_COUNT`, the descriptor's dimension order) produces the URL, the unit key, every payload assertion (§3.5) and the apply parameters. |
| P3 | Request ledger | **Not used** (written deviation). Eurostat is public and has no quota, only "fair use" (API §1). A run sends 5 small probes, and downloads only datasets whose release changed (§6). Requests are serial. A 429 stops the run. |
| P4 | Settled-zone fill | **Not used** (written deviation). Every read is the whole dataset, including all the history Eurostat serves, so the first successful load of each dataset *is* its backfill (§5.6). |
| P5 | Database bootstrap | As specified: Mako's collation, `arm`, `ARM\sqltask_svc` as `db_owner`, `ModifiedAtUtc` stamped only on change and indexed, `IsDeleted`. |
| P6 | Mako merge proc plus deletes | As specified, with two refinements. **(a)** Batches walk the composite `(ModifiedAtUtc, natural key)`, so a tie group larger than `@BatchRows` is split. A first load stamps ~2.66M rows with one instant, so Gaslytics' "every tie rides along" would make one batch of the whole dataset. **(b)** A label change stamps the affected live rows (§7.4 step 5), so the merge carries a rename into Mako without scanning it. |
| P7 | Mako hotfix checklist | §9.5, per table. Deviation: the natural key becomes a **unique index**, and the clustered PK stays (reason in §9.5 H1). `ReportDate` is not needed, because no view joins `vendor.API_Info_Log` (API §11.5). |
| P8 | Rollback-compatible legacy procs | The five legacy procs are patched to MERGE on codes they resolve from labels (§9.5). This also fixes D1 and D2 for a rollback. |
| P9 | Shadow comparison | `arm.usp_CompareArmToMako` (`004`). Label mode before the hotfixes, code mode after (§10). |

**Refinements proposed for the remaining four modules:**
- **R1. Release-token units.** When the vendor publishes a cheap version token, the unit key *is*
  the token, and there are no hot or settled zones. This is ICE's `lm=` key with a better token.
- **R2. Composite-key merge batching** (P6a above).
- **R3. Withdrawal guard by class** (§7.5). Completeness is proven before the apply, exactly, so the
  guard does not have to infer truncation from shrinkage. Structural withdrawals (a period leaving
  the window, a code leaving the dataset) and cell withdrawals get separate caps.

**Core impact:** none beyond `StagedScopeWriter` (O1, accepted). The module runs its own streaming
`ILoaderPipeline`, as Gaslytics does, because `LoaderPipelineBase` reads a whole unit and then writes
once, and one unit here is up to ~2.66M rows.

---

## 1. Legacy being replaced (detail in API §11)

`\ETL Tools\API Loader` runs each of the five datasets once a day at **06:05 Central**
(`Min_Hour = 6`, API §11.2). It downloads the full JSON-stat dataset, keeps labels instead of codes,
drops flags and status-only cells, bulk-copies into `staging.API_Eurostat_<code>`, and a raw proc
MERGEs into `ESTAT.<code>`. Those five tables and their five views **stay**, and from now on
`DLP.merge_eurostat` feeds them.

| Legacy defect (API §11.7) | New behaviour |
|---|---|
| D1. `nrg_chdd_m` MERGE compares year with month, so the whole dataset is appended daily (17,146,224 rows) | `arm` keys on codes + period. Mako's chdd table is rebuilt with one row per key (H2) |
| D2. `nrg_cb_gasm` cleanup targets the wrong staging table (43.8M rows) | The new path never writes staging. The patched legacy proc cleans its own table. Staging is dropped later |
| D3. Rows keyed on labels: a rename duplicates history, a code change strands rows | `arm` keys on codes. Mako gains code columns and a unique code key. A rename updates the label in place (§9.4) |
| D4. No deletes | Tombstones in `arm`, `DELETE` in Mako, one-time ghost sweep (H5) |
| D5. Flags and status-only cells dropped | Stored (U2) |
| D6. 413 treated as failure, next try ≥ 2 h later | 413 `ASYNCHRONOUS_RESPONSE` means "resend the same URL": every 45 s, for up to 15 min; after that the next slot, 1 h later (§3.4) |
| D7. A 100 s `HttpClient.Timeout` covers a 42 MB body | Per-attempt timeout of 300 s, `client.Timeout = Infinite` (the EIA lesson) |
| D8. Raw-proc MERGE timeouts; log marked complete before processing | A unit completes only after its apply commits. The apply is a key-ordered merge join on a PK-clustered table |
| D9. Full download every day, changed or not | A dataset is downloaded only when its release token moved (§3) |
| D10. HTML on a 2xx, DNS failures: the day fails until the 2 h retry | Classified as transient; the next slot is 1 h later. A payload must parse and prove itself before it is used (§3.5) |

---

## 2. Vendor behaviours the design depends on (all [V] unless marked)

- **Access:** public, GET only, many backend nodes. Eurostat asks clients to send one extraction at
  a time and not to parallelise [R] (API §1).
- **Datasets:** five, all `freq = M`, periods `YYYY-MM` (API §7, §10).
- **Change token:** the SDMX dataflow document (~6 KB, 0.3–0.5 s) carries `UPDATE_DATA`,
  `UPDATE_STRUCTURE`, `OBS_COUNT` and `OBS_PERIOD_OVERALL_OLDEST/LATEST` as annotations, in an order
  that varies by dataflow. Two nodes gave identical annotations (API §5).
- **Token trust:** it moved on every real change seen. It can move with no change (chdd
  2026-05-08). A data change can surface **only** under `UPDATE_STRUCTURE` (chdd 2026-04-20T23:00)
  (API §5).
- **Releases** happen only at 11:00 and 23:00 Luxembourg time. That is 04:00 / 16:00 Central, or
  05:00 / 17:00 during the US/EU DST-mismatch weeks. The dataflow is regenerated within a minute
  (API §5, §7).
- **Cadence:** gas and electricity ~2–3 releases a week; `nrg_chdd_m` annual (April), plus no-op
  token bumps (API §8.1).
- **Revision depth:** 12–17 months routinely, back to 2017 once (`nrg_cb_pem` 2026-06-05), and the
  entire 45-year history of `nrg_chdd_m` every April (API §8.2).
- **Withdrawals:** cells vanish with no value and no flag (`nrg_cb_gasm`, 8 legacy days).
  `nrg_chdd_m` drops its oldest year when a new one arrives (API §8.3).
- **Codes and labels change:** the `KR` label was renamed; `CF_NR` became `CF_NR_OTH` (API §8.4).
- **Natural key** = every dimension code + `TIME_PERIOD`, verified over complete datasets (API §9).
- **Values** are JSON numbers with at most 7 integer digits and 3 decimals (chdd 2), and negatives
  occur. Flags are free strings (`p`, `bp`, `|C`, …) (API §3.4, §10).
- **JSON-stat is self-describing:**
  - `updated` = `UPDATE_DATA`;
  - `extension.annotation[]` carries the dataflow's annotations;
  - the `value` entry count = `OBS_COUNT`;
  - decoding is row-major with `time` fastest (API §3).
- **Async:**
  - JSON answers 413 `ASYNCHRONOUS_RESPONSE`, and the same URL answered 200 within 46 s;
  - SDMX answers 200 with a SOAP envelope;
  - `EXTRACTION_TOO_BIG` (> 5M cells) is documented [R] and never observed;
  - `nrg_ti_gasm` and `nrg_te_gasm` are 6,179,848 cells each (API §6.2, §10.2).
- **The 200-empty trap:** an unknown code or out-of-range period in a JSON *filter* returns 200 with
  `value: {}` (API §6.1).
- **Sizes:** JSON is 42.2 MB for `nrg_ti_gasm` (te ≈ the same), ≤ 3.4 MB for the other three; JSON
  is never compressed (API §2.4).
- **Rejected signals:** `updatedAfter`, 304, `Last-Modified` and the TOC are useless or unreliable
  (API §5).
- **Maintenance:** an HTML page can arrive on a 2xx [R, from legacy evidence] (API §6.1).

---

## 3. Change detection and download path

### 3.1 Release token

**Token = (`UPDATE_DATA`, `UPDATE_STRUCTURE`).**
- Both are read from annotations whose timestamps carry an explicit offset (`+0100`/`+0200`). They
  are converted to UTC instants and rendered `yyyyMMddHHmmss`.
- Both are needed, because a data change can surface only under `UPDATE_STRUCTURE` (API §5).
- `OBS_COUNT` is not part of the token. It is the completeness check (§3.5).
- `DISSEMINATION_TIMESTAMP_*` is ignored, because it moves without any data change (API §5).

### 3.2 Probe

- **Primary:** `GET {BaseUrl}sdmx/2.1/dataflow/ESTAT/{code}`, once per dataset per run, serially,
  while units are enumerated.
- Annotations are read **by `AnnotationType`**, never by position.
  - `UPDATE_DATA` and `OBS_COUNT` are required.
  - `UPDATE_STRUCTURE` is present on all five today. If it is ever absent, the token renders
    `struct=none` and a warning is logged.
  - A timestamp not in `yyyy-MM-ddTHH:mm:ss±hhmm` makes the probe unusable.
  - The XML element that carries each annotation's value is §13 item 2.
- **Fallback** (the primary failed after retries, or was unusable):
  `GET {BaseUrl}statistics/1.0/data/{code}?lang=EN&lastTimePeriod=1`.
  - It has **no code filter**, so the 200-empty trap cannot arise.
  - It reads `updated` and the `UPDATE_STRUCTURE` annotation. Its `OBS_COUNT` is not used, because
    whether it counts the dataset or the slice is unverified (§13 item 3).
- **Both failed:** the dataset's unit gets the key `{code};probe=failed;run={RunId:N}` and fails at
  once with the probe's error. **Nothing is downloaded.**
  - ICE downloads when its HEAD fails, so that a HEAD problem cannot hide a file behind a completed
    key. Here nothing completes: the next slot re-probes within an hour. Pulling 42 MB from an API
    that is failing also works against fair use.

### 3.3 Download format (E1): JSON-stat, the full dataset, for all five

```
GET {BaseUrl}statistics/1.0/data/{code}?lang=EN
```

This is exactly the legacy URL (API §11.2), with no filters.

| Criterion | **JSON-stat 2.0** (chosen) | SDMX-CSV `compressed=true` | TSV |
|---|---|---|---|
| Bytes (largest) | 42.2 MB, uncompressed | ≈ 7.2 MB gz | smallest (pem 467 KB) |
| Async handling | 413 → resend the same URL | 200 + SOAP → poll `async/status/{id}` → fetch `async/data/{id}`, with six vendor states | as SDMX |
| Proves which release it is | `updated`, `UPDATE_STRUCTURE`, `OBS_COUNT` and period bounds are inside the payload | `LAST UPDATE` (= `UPDATE_DATA`) only | nothing per row |
| Labels (U4 and the Mako mapping) | **inline** EN label for every code; flag labels in `extension.status.label` | none: needs a structure or codelist call, **unverified** | none |
| Status-only cells | in `status`, absent from `value` | explicit rows | `": "` / `": @C"` |
| Decoding | flat index → codes (verified, API §3.2); needs the whole body | streaming lines | unpivot |
| Verified | full decode of four datasets; identical to CSV on `nrg_cb_pem` | full decode of te and pem | pem only |

**Verdict.** JSON-stat for all five.
- **Cost in bytes:** about 90 MB on a day when all five change, against the legacy's ≈ 90 MB every
  day (sum of API §2.4). Most release days change fewer than five.
- **Memory:** the body is held as bytes (capped by `MaxBodyMegabytes`) and decoded in two
  `Utf8JsonReader` passes. Rows stream to the stage in batches, so memory is one body plus one
  batch.
- **SDMX-CSV stays the documented alternative (E1).** The stage/apply contract is
  format-independent, so switching would replace only the reader and the decoder. It would also need
  a verified label source (§13 item 4).

### 3.4 Async, size and `EXTRACTION_TOO_BIG`

- **413 whose label starts `ASYNCHRONOUS_RESPONSE`, or any 413 other than `EXTRACTION_TOO_BIG`:**
  - wait `AsyncRetryDelaySeconds` (45) and resend the **identical** URL;
  - stop after `AsyncMaxWaitSeconds` (900) in total, fail the unit as transient, and let the next
    slot retry;
  - expect this on roughly half of release days for ti/te (API §6.2);
  - it is never counted as a failed or an empty read. Each resend is logged with its elapsed time,
    and the shadow measures the distribution (§13 item 6).
- **Size:** the largest dataset (6,179,848 cells) exceeds the documented 5M limit, but it went
  async rather than being rejected (API §6.2).
- **If `EXTRACTION_TOO_BIG` ever arrives:** fail the unit without retry. The message names the
  dataset and points to the **slicing contingency**, which is not built in V1:
  - the unit requests the dataset one `siec` code at a time (2 codes, ≈ 3.09M cells each);
  - it stages every slice under one token;
  - it checks that the slice value counts sum to `OBS_COUNT`;
  - it applies **once** over the whole dataset.

  Slicing brings back code filters, and with them the 200-empty trap. So each slice must return
  more than zero values, and its `siec` size must be 1.
- **No filters on the data path.** The 200-empty-on-unknown-code trap (API §6.1) therefore cannot
  arise. It is guarded anyway (§3.5 check 3).

### 3.5 Payload validation (all of it before anything is applied)

1. **Body:** within `MaxBodyMegabytes` (256). It parses as JSON, the root has `class = "dataset"`,
   and there is no root `error`. Anything else is classified per §4.
2. **Dimensions:** `id` equals the descriptor's dimension order exactly, with `time` last. A new,
   removed or reordered dimension fails the unit, because a DSD change needs a schema change.
3. **Sizes:** every `size[i]` is > 0 and equals dimension i's category count. Each
   `category.index` (object or array form) is a bijection onto `0..size−1`.
4. **Token:**
   - `updated` must equal the probe's `UPDATE_DATA`;
   - the payload's `UPDATE_STRUCTURE` annotation must equal the probe's, when the probe had one;
   - a mismatch in either direction fails the unit with both values quoted. The cause is a stale
     cache node, or a release landing between probe and download. The next slot re-probes.
5. **Completeness:** the `value` entry count must equal the payload's own `OBS_COUNT` annotation,
   and the primary probe's `OBS_COUNT`. This proves the body is complete and fully decoded. It is
   why the withdrawal guard (§7.5) can let legitimate deletes through.
6. **Codes and periods:**
   - `freq` codes must be in the descriptor's allowed set (`M`);
   - every `time` code must be `YYYY-MM` with a month of 01–12;
   - a gap in the monthly time categories is a warning, not a failure.
7. **Field limits:**
   - codes match the SDMX id charset `[A-Za-z0-9_@$-]` and are ≤ 20 characters;
   - every code has a label, ≤ 150 characters (Mako's width);
   - a status string has at most one `|`, with a flag ≤ 10 and a confidentiality status ≤ 4
     characters;
   - values are parsed as `decimal` from the JSON text, have ≤ 6 decimals, and fit `DECIMAL(19,6)`.
8. **Period bounds:** `OBS_PERIOD_OVERALL_OLDEST/LATEST` against the time categories' minimum and
   maximum is a warning only, because whether status-only periods count is unverified.

Checks 5 and 7 complete during the streaming pass. A failure there discards the stage token, so
nothing is ever applied.

---

## 4. Status matrix

### 4.1 Probe (SDMX 2.1 dataflow, XML)

| Response | Meaning | Action |
|---|---|---|
| 200 XML with the dataflow and its annotations | OK | Build the unit |
| 200 XML without a parseable `UPDATE_DATA` or `OBS_COUNT` | Vendor drift | Fallback probe; warn |
| 200 non-XML (HTML) | Maintenance page | Retry, then the fallback probe |
| 404 SOAP fault 100 | Dataset not disseminated (config error, or retired by the vendor) | Probe-failed unit, no retry. The message names the code |
| 400 | Our URL is malformed | Probe-failed unit, no retry |
| 401 / 403 / 407 | Not expected from a public API (proxy or firewall) | **Stop the run**, no retry |
| 429 | Fair-use refusal (never observed) | **Stop the run**, no retry |
| 408 / 5xx, timeout, DNS, TLS, reset | Transient | Polly retry, then the fallback probe, then a probe-failed unit |

### 4.2 Data (JSON-stat)

| Response | Meaning | Action |
|---|---|---|
| 200 dataset that passes §3.5 | Data | Stage, then apply |
| 200 dataset whose token differs from the probe's | Stale node, or a release race | Fail the unit, with no retry in this run. The next slot re-probes |
| 200 dataset failing completeness, decode or field limits | Truncation, or a vendor inconsistency | Fail the unit and discard the stage |
| 200 with `value: {}` or a dimension of size 0 | The bad-filter shape (API §6.1). We send no filter, so it means vendor drift | Fail the unit. **Never an empty success** |
| 200 HTML or non-JSON | Maintenance page | Retry `RetryCount` times with backoff, then fail the unit and **stop the run**, so the other datasets are not hammered |
| 200 JSON with a root `error` array | An error delivered under 200 (not observed) | Classify by the inner `status`, as if it were the HTTP status |
| 413 `ASYNCHRONOUS_RESPONSE` (or any 413 except the next row) | Asynchronous extraction | Resend the same URL every 45 s, for up to 900 s; then fail as transient |
| 413 `EXTRACTION_TOO_BIG` [R] | More than 5M cells | Fail, no retry (slicing contingency, §3.4) |
| 404 (`id 100`) | Dataset not available | Fail the unit, no retry |
| 400 | Malformed request | Fail the unit, no retry |
| 3xx | Not followed (`AllowAutoRedirect = false`) | Fail the unit, no retry |
| 401 / 403 / 407 | Not expected | **Stop the run** |
| 429 | Fair use | **Stop the run**, no retry |
| 408 / 500 / 502 / 503 / 504, a per-attempt timeout, DNS / TLS / reset, a body-copy error | Transient (the legacy's 500 at 06:05 succeeded by 08:05, API §6.1) | Polly retry (`RetryCount` 3, exponential backoff, per-attempt timeout) |

- **No legitimate empty result exists.** Every dataset always has values (`OBS_COUNT` > 0), so a
  read with zero values is always a failure.
- Quoted vendor text goes through `ErrorTextRedactor` before it reaches an email. There is no
  secret here, but the platform rule applies to every loader.

---

## 5. Work units

### 5.1 Scope

- **One unit = one dataset × one release token.** Each run builds at most one unit per enabled
  dataset, so units never overlap (a test pins it).
- Descriptors give, per dataset:
  - the code and the `arm` table;
  - the dimension ids in cube order, mapped to columns;
  - the allowed `freq` codes;
  - the default withdrawal caps.

### 5.2 Key format

| Kind | Key | Built when |
|---|---|---|
| Release | `{code};data={UD};struct={US};epoch={E}` | Every run. A completed key skips before any download |
| Audit | `{code};data={UD};struct={US};epoch={E};audit={yyyyMMdd}` | The slot that matches `AuditDayOfWeek` / `AuditHourCentral` (§5.4). The date is the slot's Central date |
| Probe failed | `{code};probe=failed;run={RunId:N}` | Both probes failed. The unit fails at once (§3.2) |

`UD` and `US` are UTC `yyyyMMddHHmmss` (`US` = `none` if the annotation is absent), and `E` is
`ReloadEpoch`. For example: `nrg_cb_gasm;data=20261216100000;struct=20261215220000;epoch=1`.

What the keys mean:
- **A key changes only when Eurostat publishes**, when the owner bumps the epoch, or at the weekly
  audit. "Already done" therefore means "this release is loaded".
- **A no-op token bump** (chdd 2026-05-08) costs one download and writes nothing.
- **A failed unit leaves its key open.** Every slot retries it until the release is loaded or
  superseded.
- **A superseded release:** if release N fails all day and N+1 arrives, the key moves to N+1, and N
  is never loaded on its own. That is correct under U1 (latest values only).

### 5.3 Clocks and cadence

**Dispatcher cron (Central): `20 4-6,16-18 * * *`**, 6 runs a day.

| Slot (Central) | Purpose |
|---|---|
| 04:20, 16:20 | The 11:00 / 23:00 Luxembourg release, in most weeks (04:00 / 16:00 Central) |
| 05:20, 17:20 | The same releases in the DST-mismatch weeks (05:00 / 17:00), and the first retry otherwise |
| 06:20, 18:20 | Retry |

- **:20** leaves 20 minutes after a release for the regenerated dataflow (it takes under a minute)
  and for Eurostat's extraction.
- **The slots avoid the daily 11:00–11:04:30 UTC host stall on `ARMH-OPSDB01`** (05:00 CST /
  06:00 CDT), which kills CWG's 05:00 run. A 04:20 CST run that lasts more than 40 minutes would
  overlap it (§14 risks).
- **Why not hourly:** nothing is published between the two release times (API §5). Six runs give
  each release two retries, and a failed release key stays open until it loads.
- **Clocks.**
  - `ScheduleClockUtc` (converted to Central) decides only the audit gate and the audit date.
  - `StartedAtUtc` decides nothing, because there are no date windows. `DateFrom`/`DateTo` are
    ignored.
- **On-demand runs** behave exactly like scheduled runs: same keys, no audit. The platform rule is
  that keys never depend on the request type.

### 5.4 Weekly audit and the reload epoch

- **Weekly audit (E5).**
  - One slot a week (default Saturday 06:20 Central) re-reads all five datasets under the audit key.
  - It writes only differences. `RecordsProcessed > 0` on an audit unit means Eurostat changed data
    without moving either token. It is logged as a warning ("audit found N changes under an
    unchanged token"), and is the evidence for keeping or dropping the audit.
  - Cost: ≈ 90 MB a week. `AuditDayOfWeek: null` turns it off.
  - If a new release arrived the same morning, the next ordinary run downloads it once more under its
    release key. That costs one extra download, at most once a week.
- **`ReloadEpoch`** is an integer in every key. Raising it (in a config release) reloads every dataset
  once at the next slot, for example after a decoder fix.
  - It is the only forced-reload lever, and it is needed because `nrg_chdd_m`'s token may not move
    for a year. The platform has no generic force-reload.
  - A reload is harmless: the apply writes only differences.

### 5.5 Correction horizon (skill check 0): written deviation

`DaysBack` / `SettledAfterDays` are **not defined** for this loader.
- **Why:**
  - revisions reach 12–17 months routinely, 9 years once (`nrg_cb_pem`), and 45 years every April
    (`nrg_chdd_m`) (API §8.2);
  - withdrawals hit any period (API §8.3);
  - a full read costs at most one 42 MB body.
- **Effect:** every changed release re-reads the whole history. That is strictly wider than 10/10,
  and nothing is ever "settled".
- **The only horizon knob is the token.** A test pins that the provider has no date window and
  ignores `DateFrom`/`DateTo`.

### 5.6 Backfill (decision B)

- The first successful unit of each dataset loads everything Eurostat serves: from 2008-01 for the
  gas and electricity datasets, and the rolling 46 years of `nrg_chdd_m`.
- Nothing is copied from Mako.
- History Eurostat no longer serves stays in Mako:
  - chdd's 1979 rows and its accidental daily vintages stay in the renamed legacy table (H2);
  - stale-label rows and pre-DLP withdrawn cells are archived in `ESTAT.<table>_Removed` before
    they are deleted (H1, H5).

### 5.7 Ordering, concurrency, run stop

- **Serial:** `MaxConcurrentWorkUnits = 1`, as Eurostat asks.
- **Order:** `nrg_chdd_m` → `nrg_cb_gasm` → `nrg_cb_pem` → `nrg_ti_gasm` → `nrg_te_gasm`. The small
  datasets never wait behind a 15-minute async wait.
- **Run stop** (units not yet started open no load-log row): 401/403/407, 429, or a maintenance
  page that persists after retries. Any other failure fails only its own dataset.

---

## 6. Request budget and fair use

| Work | Requests | Bytes |
|---|---:|---|
| Probes: 5 per run × 6 runs | 30 a day (+ ≤ 5 fallbacks) | ≈ 180 KB a day |
| Downloads on a release day | 1 per changed dataset | up to ≈ 90 MB if all five changed |
| Async resends | ≤ 20 per async dataset (900 s / 45 s) | small error bodies |
| Weekly audit | 5 | ≈ 90 MB |
| *Legacy, until cutover* | 5 full downloads a day + its retries | ≈ 90 MB a day |

- No ledger (P3), because there is no quota. All requests are serial.
- The `User-Agent` names the platform. No contact data is needed.
- **During the shadow,** our 04:20 request is usually the first after a release, so it warms
  Eurostat's cache for the legacy's 06:05 run. The legacy's 413 rate may drop. That is not a legacy
  fix.

---

## 7. Pipeline and sinks

### 7.1 Composition (`src/DataLoader.Eurostat`)

| Piece | Role | Precedent |
|---|---|---|
| `EurostatModule` | `ILoaderModule`. One HttpClient: Polly retry wrapping a per-attempt timeout, `client.Timeout = Infinite`, `AllowAutoRedirect = false`, no credential | NUCORE; the EIA timeout lesson |
| `EurostatDatasetDescriptor` | Code, `arm` table, dimension ids → columns, allowed `freq`, value scale, default withdrawal caps | NUCORE / Hyperion descriptors |
| `EurostatReleaseProbe` | Dataflow probe, plus the JSON-stat fallback (§3.2) | `IceHeadVersionProbe` |
| `EurostatWorkUnitProvider` | Pure: settings + probe results + slot clock → units (§5) | `IceWorkUnitProvider` |
| `EurostatPipeline` | Streaming `ILoaderPipeline`: idempotency, serial units, unit timeout, run stop | `NucorePipeline` / Gaslytics |
| `EurostatSourceReader` | The GET, the 413 loop, classification (§4), the body cap | |
| `JsonStatDecoder` | Two-pass decode → structure, annotations, labels, status labels, cells | new |
| `EurostatRowBuilder` | Cell → typed `object[]` in descriptor order | `NucoreRowBuilder` |
| `StagedScopeWriter` (Core, O1) | Stage via TVP through `SqlSinkBase` and `SqlWriteGate`; apply; discard | Gaslytics O1 |
| `EurostatLoadValidator` | Bounded `arm.usp_ValidateLoad`, plus the token-lag check (§8.3) | the Criterion rule |

The Mako merge is **not** C#. It runs as a `core.AdditionalProcesses` step (§9.2).

### 7.2 Read loop (one unit)

1. **Begin.** `BeginAsync` skips a completed key before any request. A probe-failed unit fails here
   with the probe's error.
2. Generate a new `LoadToken`.
3. **GET** the dataset, running the 413 loop and classifying per §4. Buffer the body.
4. **Pass 1 (structure):** run §3.5 checks 1–4, 6 and 8, the label part of 7, and load the `status`
   map.
5. **Pass 2 (cells):** decode and build each cell, apply the value checks, count valued and
   status-only rows, and stage in batches of `StageBatchRows` (50,000) through `usp_Stage_<ds>`.
6. **Completeness:** §3.5 check 5.
7. **Apply** once (§7.4).
8. **Complete:** `CompleteSuccess` with Inserted + Updated + Tombstoned + Revived, i.e. **changes
   only**. A run that reports 0 is healthy.
9. **On failure:** discard the token (best effort; stale tokens are swept after `StaleStageHours`).
   The exception is a withdrawal-guard trip, which keeps the stage for diagnosis (§10, support
   runbook).

### 7.3 Decoding and row building

- **Pass 1** reads the root properties in **any order**:
  - `class`, `updated`, `id`, `size`;
  - `dimension`: each category's `index` (object or array) and `label`;
  - `extension`: `annotation[]` and `status.label`;
  - `status`, into a map from flat index to status string. It holds a few thousand entries.

  `value` is skipped in this pass. The actual field order is §13 item 5; the decoder does not depend
  on it.
- **Pass 2** iterates `value` (object or array; a `null` in the array form is an absent cell):
  - each entry becomes one row, and its status is looked up and removed from the map;
  - after `value`, every status entry left in the map becomes a **status-only row** (`ObsValue`
    NULL).
- **Decoding** (API §3.2): `mult[last] = 1`, `mult[i] = mult[i+1] · size[i+1]`, and
  `position_i = (idx / mult[i]) % size[i]`, in 64-bit arithmetic. An index ≥ Π size fails the unit.
  - **Every** dimension is decoded, including the first. The legacy forced the first dimension's
    position to 0 (API §11.1). A test uses a fixture whose first dimension has two codes.
- **Status strings** are split at the first `|`: the left part is `ObsFlag` (empty → NULL), the right
  part is `ConfStatus` (absent or empty → NULL). `bp` stays `bp`. Any string is accepted (API §3.4).
- **Values** are parsed as `decimal` from the JSON text, never through `double`.
- **Period:** `YYYY-MM` → a `DATE` on the first day of the month.
- Rows come out in flat-index order, which is the PK order, so the stage appends in key order.

### 7.4 Apply semantics (`arm.usp_Apply_<ds>`): one transaction, `XACT_ABORT ON`

**Parameters:** `@LoadToken`, `@ExpectedRows`, `@ExpectedValues`, `@UpdateData`, `@UpdateStructure`,
`@PeriodOldest`, `@PeriodLatest`, `@DsdVersion`, `@TitleEn`, `@Codes arm.DimensionCode_Type`,
`@StatusLabels arm.StatusLabel_Type`, `@LoadKind`, `@RunId`, `@MaxCellWithdrawFraction`,
`@MaxStructuralWithdrawFraction`, `@AllowOlderRelease`.

1. **Assert, or THROW:**
   - staged rows = `@ExpectedRows`;
   - staged rows with a value = `@ExpectedValues`;
   - every staged code is in `@Codes` for its dimension;
   - every staged period lies in [`@PeriodOldest`, `@PeriodLatest`].
2. **Release order:** THROW if (`@UpdateData`, `@UpdateStructure`) is older than the tokens stored in
   `arm.Dataset`, unless `@AllowOlderRelease`. Equal tokens are allowed (an audit or an epoch
   reload).
3. **Withdrawal guard** (§7.5).
4. **Merge into the table** (the scope is the whole table):

   | Case | Action |
   |---|---|
   | New key | Insert, with `ReleaseUpdatedAt = @UpdateData` (in Central) |
   | Live row whose values differ | Update `ObsValue`, `ObsFlag`, `ConfStatus`, `ReleaseUpdatedAt`; set `ModifiedAtUtc = SYSUTCDATETIME()` |
   | Live key that is not staged | Tombstone: `IsDeleted = 1`, `WithdrawnReason` (`Cell`/`Period`/`Code`, §7.5), `ReleaseUpdatedAt`, `ModifiedAtUtc`. **Values are kept** |
   | Tombstoned key staged again | Revive: `IsDeleted = 0`, `WithdrawnReason = NULL`, values updated, stamped |
   | Live row with identical values | Nothing: no write and no new stamp |

   - "Values differ" is a NULL-safe `EXISTS (SELECT staged EXCEPT SELECT stored)` over `ObsValue`,
     `ObsFlag` and `ConfStatus`.
   - **A flag-only change is a change.** For example, provisional → final with the same value
     (API §3.4).
   - `ReleaseUpdatedAt`, `CreatedAtUtc` and `ModifiedAtUtc` are excluded from the comparison.
5. **Labels.** MERGE `@Codes` into `arm.DimensionCode` for the dataset:
   - insert new codes;
   - on a **label change**, set `LabelEn`, `PreviousLabelEn`, `LabelChangedAtUtc` and
     `ModifiedAtUtc`, **and stamp `ModifiedAtUtc` on every live fact row that carries that code**.
     This is the label touch (P6b): the merge then carries the rename into Mako. It is deliberate
     that `ModifiedAtUtc` also means "a label this row is shown with changed", because Mako stores
     labels;
   - a code missing from `@Codes` gets `IsCurrent = 0` (its label is kept); a code that reappears
     gets `IsCurrent = 1`.

   `@StatusLabels` is MERGEd into `arm.StatusLabel` the same way, without a touch.
6. Upsert `arm.Dataset` and insert one `arm.DatasetRelease` row (§8.2).
7. Delete the token's stage rows. Return `Inserted, Updated, Tombstoned, Revived, Relabelled`.

Tombstones are never purged automatically (the Gaslytics rule).

**Performance (estimate, §13 item 9).** The stage and the table are both ordered by the natural key,
so the comparison is a merge join over at most ~2.7M rows. The first load of ti/te is ~2.66M / 2.47M
inserts in one transaction, and the log grows by about the table's size. `ApplyCommandTimeoutSeconds`
is 900.

### 7.5 Withdrawal guard (the Eurostat form of Gaslytics §6.3 step 2)

**Truncation is caught before the apply, exactly:** by the `OBS_COUNT` check (§3.5 check 5) and again
by apply step 1. The guard therefore does not have to infer a short read from shrinkage. Its job is
narrower: stop a release that Eurostat itself published broken from wiping history out of Mako.

It classifies each live key that is not staged:

| Class | Rule | Example (API §8) | Cap (fraction of live rows S) |
|---|---|---|---|
| `Period` | Its period is outside [`@PeriodOldest`, `@PeriodLatest`] | chdd drops 1979 when 2025 arrives, ≈ 1/46 of the dataset | `MaxStructuralWithdrawFraction` 0.10, shared with `Code` |
| `Code` | One of its codes is missing from `@Codes`: the code left the dataset | pem `CF_NR` → `CF_NR_OTH`: 8,302 of 221,459 Mako rows ≈ 3.7% | shared 0.10 |
| `Cell` | Everything else: the code and the period still exist, but the cell is gone | cb_gasm AT `FC_IND` 2026-10, 2 cells on 12-01 | `MaxCellWithdrawFraction` 0.01 |

**THROW, changing nothing,** if:
- nothing is staged while S > 0;
- `Cell` > 0.01 × S; or
- `Period` + `Code` > 0.10 × S.

Notes:
- **Updates are never capped.** chdd's April recompute changed 19,812 of 32,016 values (API §8.2),
  and that is legitimate.
- **A first load** (S = 0) has nothing to guard.
- **A wrongly withdrawn code is recoverable.** A whole geo dropped by mistake (≈ 2.4% of ti) would
  pass the cap and be tombstoned. `arm` keeps the values, the next correct release revives the rows,
  and the merge re-inserts them in Mako. The cap exists to stop a mass loss, not to second-guess
  Eurostat's content.
- **The caps** are global settings, raised for one release by a config release when a legitimate
  change exceeds them (§10, support runbook). Their sizing rests on §13 item 8.

---

## 8. Schema (`arm` in database `Eurostat`; for DATABASE_DEVELOPER)

**Every fact table** (P5):
- `IsDeleted BIT NOT NULL DEFAULT 0`, plus `WithdrawnReason VARCHAR(6) NULL`.
- `ModifiedAtUtc DATETIME2(3) NOT NULL`, set on insert and on every change, tombstone, revive or
  label touch, with the index `IX_<T>_ModifiedAtUtc`. The merge's composite cursor range-scans it;
  the clustered key rides in the index.
- `CreatedAtUtc DATETIME2(3) NOT NULL`, never updated.
- `ReleaseUpdatedAt DATETIMEOFFSET(0) NOT NULL`: the `UPDATE_DATA` (in Central) of the release that
  last changed the row.
- Key columns `NOT NULL`. **Clustered PK on the natural key, in cube order** (the order JSON-stat
  emits). No `Id`: Mako keeps its own.

**Types:**

| Column | Type | Measured (API §10) |
|---|---|---|
| Code columns | `VARCHAR(20)` | longest 11 (`ASI_NME_OTH`); SDMX ids are ASCII |
| `Period` | `DATE`, first day of the month | `YYYY-MM` only |
| `ObsValue` | `DECIMAL(19,6) NULL` | max \|v\| 2,430,669.659, ≤ 3 dp (chdd 2), negatives occur. NULL for status-only cells (U2) |
| `ObsFlag` | `VARCHAR(10) NULL` | ≤ 2 seen; any string accepted |
| `ConfStatus` | `VARCHAR(4) NULL` | 1 seen (`C`) |

**Table names are the dataset codes** (E7). It is the identifier Eurostat, Mako (`ESTAT.<code>`) and
every log message share, which makes P9 pairing and support trivial.

### 8.1 Fact tables

| Table | Natural key = clustered PK, in cube order | Rows (API §10.6): values + status-only | Compression |
|---|---|---|---|
| `arm.nrg_cb_gasm` | `Freq, NrgBal, Siec, Unit, Geo, Period` | 130,492 + 624 | none |
| `arm.nrg_ti_gasm` | `Freq, Siec, Partner, Unit, Geo, Period` | 2,652,971 + 5,862 | PAGE |
| `arm.nrg_te_gasm` | `Freq, Siec, Partner, Unit, Geo, Period` | 2,465,343 + 5,944 | PAGE |
| `arm.nrg_cb_pem` | `Freq, Siec, Unit, Geo, Period` | 213,137 + 290 | none |
| `arm.nrg_chdd_m` | `Freq, Unit, IndicNrg, Geo, Period` | 34,224 + 0 | none |

- `Freq` (and `Siec` in cb_gasm) has one code today, but it is a DSD dimension and stays in the key
  (API §9).
- **Why not EIA's generic table:** these are five fixed datasets with known dimensions. Typed tables
  make the Mako mapping a column map and the key a real PK. A DSD change fails loudly (§3.5 check 2).
  The evidence shows only code and label changes, never a dimension change (API §8.4).

### 8.2 Dimension, label and release tables

| Table | Key and columns | Note |
|---|---|---|
| `arm.DimensionCode` | PK `(DatasetCode, DimensionId, Code)`; `LabelEn NVARCHAR(150) NOT NULL`, `Position INT`, `IsCurrent BIT`, `PreviousLabelEn NVARCHAR(150) NULL`, `LabelChangedAtUtc`, `FirstSeenAtUtc`, `LastSeenAtUtc`, `ModifiedAtUtc` | **Per dataset**, because each dataflow references its own DSD version (211.0 / 204.0 / 192.0 / 27.0, API §10), so one code could carry different labels in two datasets. Holds every non-time dimension, including `freq`; time periods are not stored here |
| `arm.StatusLabel` | PK `(DatasetCode, Status)`; `LabelEn` | From `extension.status.label` |
| `arm.Dataset` | PK `DatasetCode`; `TitleEn`, `DimensionOrder`, `DsdVersion`, `UpdateData`, `UpdateStructure` (`DATETIMEOFFSET(0)`, Central), `ObsCount`, `StatusOnlyCount`, `PeriodOldest`, `PeriodLatest`, `LoadedAtUtc`, `ModifiedAtUtc` | The loaded release of each dataset |
| `arm.DatasetRelease` | PK `(DatasetCode, LoadedAtUtc)`; both tokens, `LoadKind` (`Release`/`Audit`/`Reload`), `ObsCount`, `Inserted`, `Updated`, tombstoned counts by class, `Revived`, `Relabelled`, `RunId` | One row per apply. The audit trail U1 leaves: counts, not values |

- Labels are English only (`lang=EN`, U4).
- Aggregates (`EU27_2020`, `EA21`, partner `TOTAL` / `*_OTH` / `NSP`, the SIEC parents) are
  ordinary codes, loaded as published. Nothing is summed or interpreted.

### 8.3 Supporting objects in `Eurostat`

| Object | Content |
|---|---|
| `arm.<ds>_Type` (×5, in `002`) | Dimension columns, `Period`, `ObsValue`, `ObsFlag`, `ConfStatus`. Name, order and type are pinned by a test that parses `002` |
| `arm.DimensionCode_Type`, `arm.StatusLabel_Type` | `(DimensionId, Code, LabelEn, Position)` and `(Status, LabelEn)` |
| `arm.<ds>_Stage` (×5) | `LoadToken` + the TVP columns + `StagedAt`. PK `(LoadToken, natural key)`, so a duplicate cell fails at insert |
| `arm.usp_Stage_<ds> @LoadToken, @Records` | INSERT. Returns the count. Sweeps tokens older than `StaleStageHours` |
| `arm.usp_Apply_<ds>` | §7.4 |
| `arm.usp_Discard_<ds>Stage @LoadToken` | Deletes the token's stage rows |
| `arm.usp_ValidateLoad` (bounded; Criterion rule) | Per dataset: live valued rows = `arm.Dataset.ObsCount`, and live status-only rows = `StatusOnlyCount`; every live code has a label; no stage token older than `StaleStageHours` (guard keeps are reported). Each check is bounded by table size (≤ ~2.7M rows); command timeout 300 s |
| `arm.usp_ValidateIntegrity` | On demand: period contiguity per series, tombstone statistics, label history |
| `arm.usp_CompareArmToMako` (`004`) | P9, §10 step 5. Reads Mako read-only. Dropped with the legacy objects |

**Token-lag check (C#, after the run):** for each dataset, the run's probe token is compared with
`arm.Dataset`'s. A dataset behind its release for more than `StaleReleaseWarnHours` (30), which is
about five slots, is a validator finding.

---

## 9. Feeding Mako (decisions A, B, C)

### 9.1 Targets and column mapping

| `arm` table | Mako table | View (its shape is unchanged) |
|---|---|---|
| `arm.nrg_cb_gasm` | `ESTAT.nrg_cb_gasm` | `ESTAT.v_nrg_cb_gasm` |
| `arm.nrg_ti_gasm` | `ESTAT.nrg_ti_gasm` | `ESTAT.v_nrg_ti_gasm` |
| `arm.nrg_te_gasm` | `ESTAT.nrg_te_gasm` | `ESTAT.v_nrg_te_gasm` |
| `arm.nrg_cb_pem` | `ESTAT.nrg_cb_pem` | `ESTAT.v_nrg_cb_pem` |
| `arm.nrg_chdd_m` | `ESTAT.nrg_chdd_m` (rebuilt, H2) | `ESTAT.v_nrg_chdd_m` |

| Mako column (API §11.4) | Value |
|---|---|
| `TimeFrequency` | label of `Freq` (`Monthly`) |
| `EnergyBalance` (cb_gasm) | label of `NrgBal` |
| `SIEC` | label of `Siec` |
| `Partner` (ti, te) | label of `Partner` |
| `UnitOfMeasure` | label of `Unit` |
| `EnergyIndicator` (chdd) | label of `IndicNrg` |
| `GeopiliticalEntity` (sic) | label of `Geo` |
| `TimeYear` / `TimeMonth` | `YEAR(Period)` / `MONTH(Period)` |
| `Value` | `CAST(ObsValue AS FLOAT)`; NULL for status-only rows (§9.3). `float` shows ≤ 7 integer digits + 3 decimals exactly; the legacy's own path went through `double` (API §11.1) |
| `RecordDate` | `@now`, server-local: its legacy meaning, the time written |
| `API_Log_Id` | NULL (made nullable by H1/H2) |
| `Id` | the identity |
| **new:** `FreqCode`, `NrgBalCode`, `SiecCode`, `PartnerCode`, `UnitCode`, `IndicNrgCode`, `GeoCode` | the codes: Mako's natural key |
| **new:** `ObsFlag`, `ConfStatus` | §9.3 |
| **new:** `dlp_last_update` / `update_timestamp` / `IsDLP` | `arm.ModifiedAtUtc` / `@now` / 1 |

**Labels** come from `arm.DimensionCode`: the current label per dataset, dimension and code. The
legacy stored the same thing, the JSON-stat EN category labels (API §11.1), so the mapping reproduces
the legacy's values exactly, except where Eurostat has since renamed a code. Then Mako shows the
current label on all history (§9.4). The shadow's label-mode comparison proves the equality
(§10 step 5).

### 9.2 `Mako.DLP.merge_eurostat` (P6)

**Call and registration.** `EXEC Mako.DLP.merge_eurostat`, run by `core.AdditionalProcesses`
(`ProcessOrder 1`), registered with `Enabled = 0` until the switch. Parameters:
- `@BatchRows INT = 100000`;
- `@MaxSeconds INT = 900`;
- `@LookbackMinutes INT = 60`.

**Concurrency.** `sp_getapplock 'DLP.merge_eurostat'`, Session-owned, timeout 0. A second caller
PRINTs and skips.

**Parts, in order:** `nrg_chdd_m`, `nrg_cb_gasm`, `nrg_cb_pem`, `nrg_ti_gasm`, `nrg_te_gasm`. The
smallest go first, so they never wait behind a large catch-up.

**Per part:**
- Set `@lo = MAX(dlp_last_update) − @LookbackMinutes` (NULL → `'1900-01-01'`).
- Set `@upTo = MAX(arm.ModifiedAtUtc)`, fixed at the start so the loop never chases new writes.
- Walk a **composite cursor** `(ModifiedAtUtc, natural key)`: each batch is the next `@BatchRows` `arm`
  rows in that order after the cursor, up to `@upTo` (P6a). Unlike Gaslytics, a tie group is split
  by key. DATABASE_DEVELOPER chooses the exact keyset predicate.
- One transaction per batch: `MERGE target USING (batch, joined to arm.DimensionCode for labels) ON
  (TimeYear, TimeMonth, FreqCode, <dimension codes>)`, with the branches below. Then `OUTPUT $action`
  → `conduit.usp_Log_Loader_Results 'Eurostat', @TableName, @MergeResults`, and `COMMIT`.
- **Resume.** A run that stops mid-group restarts from `@lo`. Rows already merged fail the stamp test
  and are no-ops.
- **Label guard.** A source row whose label resolves to NULL THROWs for its part. The apply
  guarantees labels, and this keeps a NULL label out of Mako regardless.

| MERGE branch | Action |
|---|---|
| `WHEN MATCHED AND src.IsDeleted = 1` | `DELETE` (§9.4) |
| `WHEN MATCHED AND src.IsDeleted = 0 AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ModifiedAtUtc)` | `UPDATE` every mapped column, including labels and flags; `dlp_last_update = src.ModifiedAtUtc`, `update_timestamp = @now`, `RecordDate = @now`, `IsDLP = 1` |
| `WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0` | `INSERT` |

**Volumes.**
- **Steady state** (estimate): changed rows per release are hundreds to low thousands for cb_gasm and
  pem, more for ti/te (cells filling in for new periods), and ≈ 20–34k for chdd's April recompute.
  That is one batch each: seconds.
- **Catch-up at the switch:** ≈ 5.5M `arm` rows (API §10.6), including an update that stamps every
  matched legacy-written row once (the Gaslytics rule). It is a manual run (§10 step 8). Throughput
  is §13 item 9.

**Budget.** `AdditionalProcessesTimeoutSeconds` (1800) covers the whole chain. This is Eurostat's
only step, and `@MaxSeconds 900` stops new batches at half the budget.

**Side effects.**
- One `conduit.Loader_Log` row per batch.
- A 100k-row batch may escalate to a table lock on ti/te during the catch-up.
- A merge failure surfaces as `ADDPROC_FAILED` and in the run's failure email. It never changes the
  loader's success.

### 9.3 Flags and status-only cells (U2; E2)

- **Valued cells** carry `ObsFlag`/`ConfStatus` into the new Mako columns. The views do not select
  them.
- **Status-only cells** (`m`, `|C`) are merged as rows with `Value` NULL. That needs
  `ESTAT.nrg_cb_gasm.Value` made nullable; it is the only `NOT NULL` one recorded (API §11.4; the
  other four are §13 item 1).
- **The views add `WHERE Value IS NOT NULL`**, so their population stays what the legacy showed:
  values only.
- **A cell that turns from a value into confidential** keeps its Mako row, with `Value` NULL and the
  flag, and drops out of the view. The legacy kept the old value forever (decision C).
- **Alternative (E2):** keep status-only cells out of Mako. The merge would then `DELETE` a Mako row
  whose `arm` row loses its value, and insert only valued rows.

### 9.4 Withdrawals, renames and code changes

| Event | `arm` | Mako |
|---|---|---|
| Cell withdrawn (cb_gasm AT `FC_IND` 2026-10) | Tombstone, `Cell` | `DELETE` through the merge |
| Period leaves the window (chdd 1979) | Tombstone, `Period` | `DELETE` |
| Code replaced (`CF_NR` → `CF_NR_OTH`) | Old-code rows tombstoned (`Code`); new-code rows inserted | Old rows deleted; new rows inserted under the new label |
| Label renamed (`KR`: "South Korea" → "Republic of Korea") | `DimensionCode` updated; every live `KR` row stamped (the label touch) | The merge **updates the label in place** on every `KR` row: one row per key, no duplicated history |
| Code reappears | Revive | `INSERT` |

- **A code change is not re-labelled backwards.** Eurostat publishes no mapping from `CF_NR` to
  `CF_NR_OTH`, so the old history is not re-labelled. The new code arrives with its own history
  (5,609 values back to 2017-01 the day after the change, API §8.2).
- **Pre-DLP debris** is rows Eurostat stopped publishing before `arm` existed. It has no tombstone, so
  it is handled once: by H1 (labels nobody publishes any more) and by H5 (the ghost sweep). Both
  archive before they delete.

### 9.5 One-time Mako hotfixes (`sql/Eurostat/hotfixes/`, except the merge proc H3 in `sql/Eurostat/005`; each starts `USE [Mako];` + `GO`)

Every script is owner- or DBA-run and idempotent. The live types are confirmed by §13 item 1 before
writing. Each script first captures the current table, view and proc definitions and the grants, so
it can be reverted verbatim.

**H1 `…_MakoEurostatTables.sql`**: `nrg_cb_gasm`, `nrg_ti_gasm`, `nrg_te_gasm`, `nrg_cb_pem`, **in
place**. Existing `Id`s are preserved. Per table:
1. Add nullable columns (metadata-only): the code columns `VARCHAR(20)`, `ObsFlag VARCHAR(10)`,
   `ConfStatus VARCHAR(4)`, and `dlp_last_update` / `update_timestamp` / `IsDLP`, typed as in the
   house tables (§13 item 1).
2. Make `API_Log_Id` nullable, and cb_gasm's `Value` (E2).
3. **Resolve codes from labels.** Join each label column to `Eurostat.arm.DimensionCode` on
   (dataset, dimension, `LabelEn`), using every label `arm` holds, current or not.
   - `PreviousLabelEn` is not used.
   - The script aborts if a label maps to two codes within one dimension.
4. **Unresolved rows** are rows with a label `arm` does not know.
   - Expected: the stale "South Korea" rows in ti/te and the `CF_NR` rows in pem (API §11.7), plus
     whatever the shadow lists (§13 item 10).
   - The script holds the **owner-approved list** and aborts on any label that is not on it.
   - Approved rows are copied to `ESTAT.<table>_Removed` (same columns + `RemovedAtUtc`,
     `RemovedReason`) and then deleted.
5. Abort if any `(TimeYear, TimeMonth, codes)` still has more than one row.
6. Make the code columns `NOT NULL` (validated by a scan), then create:
   - `UNIQUE NONCLUSTERED UX_<table>_NaturalKey (TimeYear, TimeMonth, FreqCode, <dimension codes in cube order>)`;
   - an index on `dlp_last_update`.
7. Work in per-`TimeYear` batches, so the log stays bounded on ti/te (≈ 2.6M rows each).
8. **P8:** patch `staging.usp_API_Eurostat_<code>_Process` (four procs):
   - resolve codes from the staged labels through `Eurostat.arm.DimensionCode`;
   - `MERGE ON (TimeYear, TimeMonth, codes)`;
   - update `Value` and the labels when changed; insert with codes and `IsDLP = 0`; leave the conduit
     columns alone;
   - a label it cannot resolve fails its run loudly. That happens only during a rollback, and the
     loader keeps running then, so `arm` learns a renamed label at its next load and the following
     legacy run succeeds;
   - cb_gasm's patch also cleans its own staging table (D2).

**Why the clustered PK stays** (a P7 deviation): `(TimeYear, TimeMonth, Id)` leaves consumers' plans
unchanged. A unique nonclustered index enforces the key and serves the merge. There is no offline
rebuild.

**H2 `…_MakoEurostatChddRebuild.sql`**: `nrg_chdd_m`. It takes minutes, with a brief schema lock at the
swap.
- **De-duplication by rebuild, not in place:** 17,146,224 rows become ≈ 34k, one per key. Deleting
  ~17.1M rows in place would log the table's size and lock a table that is read daily (Gaslytics G7
  reasoning) (E3).
- Create `ESTAT.nrg_chdd_m_DLP`:
  - the legacy columns, in their order and types, plus the code, flag and DLP columns;
  - `Id` IDENTITY **seeded above the legacy `MAX(Id)`**, so a new `Id` never collides with one a
    reader has already seen;
  - clustered PK `(TimeYear, TimeMonth, Id)`;
  - `UNIQUE (TimeYear, TimeMonth, FreqCode, UnitCode, IndicNrgCode, GeoCode)`, which is chdd's key;
  - an index on `dlp_last_update`.
- **Fill it from `arm.nrg_chdd_m`**'s live rows, with labels mapped as in §9.1,
  `dlp_last_update = ModifiedAtUtc` and `IsDLP = 1`. The merge later continues from that
  watermark.
- **One transaction:**
  - `sp_rename` `ESTAT.nrg_chdd_m` → `ESTAT.nrg_chdd_m_Legacy`, and `_DLP` → `nrg_chdd_m`, renaming
    constraints and indexes too;
  - re-apply the captured grants;
  - `sp_refreshview 'ESTAT.v_nrg_chdd_m'`.
- `ESTAT.nrg_chdd_m_Legacy` (all 519 vintages, including 1979) stays as the archive (decision B)
  until DropLegacy.
- **P8:** patch `staging.usp_API_Eurostat_nrg_chdd_m_Process` to MERGE on codes. That also fixes D1.

**H3 `sql/Eurostat/005_MergeEurostatToMako.sql`**: `DLP.merge_eurostat` (§9.2). It is created **after** H1/H2, because
it names their new columns.

**H4 `…_MakoEurostatViews.sql`**: §9.6.

**H5 `…_MakoEurostatGhostSweep.sql`**: for the four H1 tables, archive to `_Removed` and then delete
the Mako rows whose code key has no live `arm` row.
- That is the D4 debris, e.g. the ~350 cb_gasm rows Eurostat no longer publishes (API §11.4). chdd
  needs no sweep, because H2 rebuilt it from `arm`.
- It refuses to run unless, at its start, `MAX(dlp_last_update)` ≥ `arm`'s `MAX(ModifiedAtUtc)`
  for every table.
- It works per table and year, and prints its counts through variables (the Msg 1046 lesson).

**Later, `…_MakoEurostatDropLegacy.sql`** (owner, ≥ 30 days after the switch). It drops:
- the six `staging.API_Eurostat_*` tables (≈ 18 GB; the cb_gasm table alone is 43.8M rows /
  10.6 GB; the six include the orphan `staging.API_Eurostat_ESTAT`, API §11.4);
- the five legacy procs;
- `ESTAT.nrg_chdd_m_Legacy` (2.2 GB);
- the `_Removed` archives, once the owner is satisfied.

It never touches the five tables or their views.

**Core** (`sql/Core/hotfixes/<date>_AddEurostat.sql`, starting `USE [DataLoaderPlatform];`) adds:
- the `core.LoaderInfo` row;
- the dispatcher schedule (`ScheduleSourceId` 2, cron `20 4-6,16-18 * * *`);
- the `core.AdditionalProcesses` row `EXEC Mako.DLP.merge_eurostat` with **`Enabled = 0`**.

### 9.6 View changes (H4)

| View | Change |
|---|---|
| All five | Add `WHERE Value IS NOT NULL` (E2). Same columns, order and types |

- No view joins `vendor.API_Info_Log` or exposes `RecordDate`/`API_Log_Id` (API §11.5), so no
  `ReportDate` column is added.
- `v_nrg_chdd_m` returns one row per key after H2, with no change to its definition.
- `CREATE OR ALTER` keeps permissions. No view reads another database, so no new grants are needed.
- If E2 is "keep them out", H4 is only `sp_refreshview`.

### 9.7 Rollback

Because of P8, rollback is the reverse switch:
1. Set `core.AdditionalProcesses.Enabled = 0`.
2. Set `API_Info` 37–41 back to `IsActive = 1`.

`sql/Eurostat/hotfixes/2026-12-18_MakoEurostatSwitchBack.sql` does both, in that order, and prints
these notes. To switch again, run SwitchLegacyOff and then SwitchDlpOn (§10 step 8).

The patched legacy procs write the new shape (codes, `IsDLP = 0`), so the views keep working.

What rollback leaves behind:
- DLP-written status-only rows stay. The views hide them.
- Flags go stale on rows the legacy updates.
- Withdrawals during the rollback are not deleted (D4 again).
- Re-enabling the step resumes from `MAX(dlp_last_update)`. Legacy writes don't touch it, so every
  `arm` change made meanwhile is merged.
- H2 and H5 are not reverted. The legacy chdd table is still there, renamed, if it is ever needed.

### 9.8 Consumer-visible changes in Mako (decision C)

**`nrg_chdd_m`:** one row per key (≈ 34k instead of 17.1M). 1979 is gone, because Eurostat dropped it.
Values are Eurostat's current ones. `Id`s are new.

**`nrg_ti_gasm` / `nrg_te_gasm`:**
- Korea appears once, as "Republic of Korea", for all of history.
- The stale and withdrawn rows are gone: 22,968 / 22,988 beyond `OBS_COUNT` (API §11.4).

**`nrg_cb_pem`:** the `CF_NR` rows are gone. `CF_NR_OTH` carries the history.

**`nrg_cb_gasm`:** the ~350 withdrawn rows are gone, for example AT `FC_IND` 2026-10, which still
reads 0 today.

**All five:**
1. Releases appear 20–80 minutes after publication, twice a day. Today they land at 06:05 Central the
   next morning, or a day late after a D6/D8 failure.
2. The tables, but not the views, gain code, flag and DLP columns, and status-only rows with
   `Value` NULL (E2).
3. A future rename updates the label on all history, in place.
4. `RecordDate` and `update_timestamp` are the merge time. `IsDLP = 1` marks DLP-written rows.

---

## 10. Cutover runbook (the program's steps 1–8, made concrete)

All writes to `ARMH-OPSDB01` are done by the owner, IT or the DBA (the CLAUDE.md standing rule).
Claude hands over commands and runs none. Every script is parse-checked (`scripts\Test-SqlParses.ps1`)
and compile-checked under `SET NOEXEC ON` on DEV with a positive control before it runs. A person
reviews every AI-generated script.

1. **Prepare (read-only):**
   - Close §13, especially item 1 (the Mako catalog) and item 9 (durations and merge throughput).
   - Capture the current view, proc and table definitions and the grants.
2. **Deploy `Eurostat`** (IT/DBA): `001` (`USE [master];`, which creates the database with Mako's
   collation, then `USE [Eurostat];` for the objects) → `002` → `003` → `004`. Add the database to the
   backup plan.
3. **Secrets:** none. The API is public.
4. **Release and register** (owner):
   - Commit and push `Loaders:Eurostat`, `Watchdog:Loaders`, `RunDeadlineMinutes` and, after step 2,
     `EnabledLoaders` (§11).
   - Run `scripts\Release.ps1`, then `scripts\Generate-Launchers.ps1` for `Eurostat.cmd`, then the
     Core hotfix. The schedule is then live, and the merge step is registered with `Enabled = 0`.
5. **Shadow, ≥ 7 days, covering ≥ 2 gas releases and ≥ 1 `nrg_cb_pem` release.** The first run loads
   all five datasets. Gates, checked daily with `arm.usp_CompareArmToMako` in label mode, **between
   07:00 and 15:30 Central** (after the legacy's 06:05 run and before the 16:00 release):
   - per dataset, `arm`'s valued rows equal `OBS_COUNT`, and the validator is clean;
   - `MISSING_IN_ARM` holds only stale labels (`KR`, `CF_NR`), D4-withdrawn cells and chdd's 1979.
     chdd is compared against Mako's newest copy per key (the highest `API_Log_Id`);
   - `MISSING_IN_MAKO` holds only status-only cells, plus cells of a release the legacy has not yet
     processed (check `vendor.API_Info_Log`);
   - `VALUE_DIFF` is 0, except for that same legacy lag;
   - the unresolved-label list per table is produced, and the owner approves it for H1;
   - no dataset fails 3 consecutive slots, and the async waits are recorded (§13 item 6).
6. **Mako schema:** H1, then H2, outside 06:00–07:00 Central (the legacy run). Confirm that the next
   legacy run succeeds on the new shape: rows with `IsDLP = 0`, and nothing new in
   `vendor.API_Info_Error_Log`.
7. **Mako objects:** H3 (the merge proc), then H4 (the views).
8. **Switch** (a weekday after the legacy's 06:05 run has processed, or an evening). Two scripts in
   `sql/Eurostat/hotfixes/`, each guarded and re-runnable:
   - `2026-12-18_MakoEurostatSwitchLegacyOff.sql` sets `API_Info` 37–41 to `IsActive = 0`. It refuses
     unless H1–H4 have completed.
   - `2026-12-18_MakoEurostatSwitchDlpOn.sql` sets the step to `Enabled = 1`, then runs the
     **catch-up** (`DLP.merge_eurostat` in a loop, 7,200 s budget) until it reports "caught up". The
     proc's applock keeps it and the scheduled step apart, so the step is enabled first. If the budget
     runs out first, re-run the script.
   - Then run H5 (the ghost sweep).
9. **Verify:**
   - the comparison in code mode shows no unexplained differences;
   - the views return the latest periods;
   - `v_nrg_chdd_m` has one row per key;
   - there is no `ADDPROC_FAILED`;
   - a consumer spot-checks.
10. **Rollback** at any time: §9.7.
11. **Later** (owner, ≥ 30 days after step 8):
    - run `…_MakoEurostatDropLegacy.sql`;
    - drop `arm.usp_CompareArmToMako`.

    The `API_Info` rows stay inactive, for audit.

**Support runbook** (it goes into `docs/runbooks/eurostat.md`):

| Symptom | What to do |
|---|---|
| **Withdrawal-guard trip.** The unit fails and reports S and the counts per class; the stage is kept 24 h | Compare `arm.<ds>_Stage` for the token with the live table, and check the dataset on Eurostat's site. If the removal is real, raise the cap for one release (a config release), then restore it. If Eurostat published it broken, wait for the next release |
| **Token mismatch** | Normally transient (a release race or a stale node), and the next slot heals it. If it persists, compare the probe and payload tokens in `Log\Eurostat.log` |
| **Async timeout** | The next slot retries. If it persists, check Eurostat's status, then raise `AsyncMaxWaitSeconds` |
| **`EXTRACTION_TOO_BIG`** | Build the slicing contingency (§3.4) |
| **"Older release" THROW** | If Eurostat really rolled back, set `AllowOlderReleaseFor: ["<code>"]` for one release |
| **Forced reload** | Raise `ReloadEpoch` |

---

## 11. Settings, watchdog, dispatcher

`Loaders:Eurostat`. Class-default lists are **empty**, because the binder appends to a pre-populated
list (the ICE lesson). Validation fails on an empty `EnabledDatasets` or on an unknown code.

| Setting | Value | Note |
|---|---|---|
| `ConnectionString` | `Server=ARMH-OPSDB01;Database=Eurostat;Integrated Security=SSPI;TrustServerCertificate=True;` | |
| `BaseUrl` | `https://ec.europa.eu/eurostat/api/dissemination/` | |
| `EnabledDatasets` | `nrg_chdd_m`, `nrg_cb_gasm`, `nrg_cb_pem`, `nrg_ti_gasm`, `nrg_te_gasm` | Run order (§5.7) |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | 300 / 3 / 5000 | Per attempt; the 42 MB body took 31.8 s (API §2.4) |
| `ProbeTimeoutSeconds` | 30 | The probe takes 0.3–0.5 s |
| `AsyncRetryDelaySeconds` / `AsyncMaxWaitSeconds` | 45 / 900 | §3.4 |
| `MaxBodyMegabytes` | 256 | 6× the largest body |
| `MaxConcurrentWorkUnits` | 1 | Fair use |
| `WorkUnitTimeoutSeconds` | 3600 | A test asserts that `AsyncMaxWaitSeconds` + `(RetryCount+1) × HttpTimeoutSeconds` + backoff + the stage allowance + `ApplyCommandTimeoutSeconds` stays below it: 900 + 1,200 + 35 + ~300 + 900 ≈ 3,335 s (the EIA lesson; the stage allowance is an estimate, §13 item 9) |
| `StageBatchRows` | 50000 | |
| `ApplyCommandTimeoutSeconds` | 900 | |
| `MaxCellWithdrawFraction` / `MaxStructuralWithdrawFraction` | 0.01 / 0.10 | §7.5 |
| `AllowOlderReleaseFor` | `[]` | |
| `ReloadEpoch` | 1 | §5.4 |
| `AuditDayOfWeek` / `AuditHourCentral` | Saturday / 6 | `null` turns the audit off |
| `StaleStageHours` / `StaleReleaseWarnHours` | 24 / 30 | |
| (`DaysBack` / `SettledAfterDays`) | **not defined** | §5.5 |

The language is fixed to `EN` in code (U4); it is not a setting.

**Platform settings:**
- `EnabledLoaders` gets `Eurostat` only after step 2.
- `Watchdog:Loaders:Eurostat` = `{ "MaxGapHours": 13 }`. The longest gap between slots is 10 h (11 h
  on a DST day); 2 h is added as margin.
- `RunDeadlineMinutes:Eurostat` = 120. That covers the first load and two async datasets. Ordinary
  runs take seconds (probes only) to minutes.
- `AdditionalProcessesTimeoutSeconds` stays at the global 1800.

**Dispatcher:** cron `20 4-6,16-18 * * *` (Central), `ScheduleSourceId` 2.

**`DATA_VOLUME`:** leave Eurostat out. `RecordsProcessed` counts changes, and most runs report 0.

---

## 12. Resume-key and status-matrix check (`.claude/skills/resume-key-and-status-matrix-check`)

| Check | Result |
|---|---|
| 0. Correction horizon | **Pass, with a written deviation** (§5.5). There is no date window: every changed release re-reads all history |
| 1. Settled keys stable; hot keys vary at the intended cadence | **Pass.** A release key is stable for the life of the release and changes only on publication, an epoch bump or the weekly audit. There is no clock-based hot key |
| 2. Legitimate empty results succeed where required | **Pass.** None exists: every read with zero values fails (§4.2) |
| 3. Malformed requests throw | **Pass.** 400, 404 and `EXTRACTION_TOO_BIG` are never retried. The 200-empty shape fails |
| 4 / 4a. Auth and key refusal | **Pass.** There is no credential. 401/403/407 and 429 stop the run and are never retried on a seconds scale |
| 5. Provider and validator agree | **Pass.** The validator reads the same probe results and `arm.Dataset` |

**Risks if the config is tightened:**
- `AsyncMaxWaitSeconds` below the real async latency fails every release-day slot for ti/te.
- `HttpTimeoutSeconds` below ~60 times out the 42 MB body (D7 again).
- `MaxStructuralWithdrawFraction` below ~0.04 blocks a `CF_NR`-type code change, and below ~0.03
  blocks chdd's annual slide.
- `AuditDayOfWeek: null` removes the detection of changes made without a token move.
- `MaxConcurrentWorkUnits` > 1 goes against Eurostat's fair-use request.

**Tests to pin:**
- the key formats, byte for byte; the token built from both annotations; UTC conversion from
  `+0100`/`+0200`;
- probe parsing by `AnnotationType`, whatever the order; the fallback probe; probe-failed units
  download nothing;
- the audit gate on `ScheduleClockUtc`; on-demand equals scheduled; no date window; `DateFrom`/`DateTo`
  ignored;
- every status-matrix row, including the 413 loop resending the identical URL, HTML on 200, a root
  `error` under 200, and the run stops;
- JSON-stat decoding: object and array forms of `value` and `index`; row-major order with `time`
  fastest; **a first dimension with two codes**; status-only cells; the `bp` and `|C` splits; the
  `nrg_cb_pem` JSON-vs-CSV round trip from the API probe artefacts;
- the token-mismatch, `OBS_COUNT`-mismatch, dimension-order and size-0 failures;
- decimal scale overflow fails; a label over 150 characters fails; `arm` widths ≤ Mako widths;
- the TVP contract against `002`;
- the budget coupling (§11);
- in SQL, rollback-only on DEV: the apply's classes (a period slide passes; a code removal passes up to
  the cap; cell withdrawals over 1% THROW; zero staged THROWs), the label touch, equal-token reloads
  writing nothing, and an older release THROWing.

---

## 13. Facts to verify before build

| # | Fact | Why | How (read-only) | If negative |
|---|---|---|---|---|
| 1 | **The Mako catalog** for the five `ESTAT` tables, five views and five legacy procs | H1–H5, the merge, the views | `sys.columns`, `sys.indexes`, `sys.identity_columns`, `sys.sql_modules`, `sys.database_permissions`, `sys.triggers`: column types and nullability (`Value` on the other four), `Id` identity and `MAX(Id)` (the chdd seed), PK and index names, grants on tables and views. Also the house DLP column types, the `conduit.usp_Log_Loader_Results` / `conduit.Merge_Results` signatures, and Mako's collation | The hotfixes adapt; the design does not change |
| 2 | The SDMX dataflow XML: namespaces, and which element carries each annotation's value | The probe parser and its test fixture | The saved bodies in `scratchpad\probes\Eurostat\sdmx\`, or one GET | — |
| 3 | The fallback probe `?lang=EN&lastTimePeriod=1`: synchronous? size? are its `updated` / `UPDATE_STRUCTURE` dataset-level? | §3.2 | 5 GETs | Drop the fallback; a probe failure then fails the unit straight away |
| 4 | (E1 alternative only) a verified label source for SDMX-CSV (a codelist or `references` structure query) | Only if SDMX-CSV is chosen | A few GETs | Stay on JSON-stat |
| 5 | JSON-stat root field order and `category.index` form, per dataset | Confirms the two-pass decode | The saved full bodies | The decoder handles any order anyway |
| 6 | Async latency on release days, measured on a healthy endpoint first (the EIA lesson) | Sizing `AsyncMaxWaitSeconds` | The shadow's logs | Raise it |
| 7 | JSON-stat `Content-Type` on a 200 and on the maintenance page | Error messages only; classification parses the body | Saved headers, or one GET | — |
| 8 | **Withdrawal magnitudes per release, by class** | Sizing the 1% / 10% caps | cb_gasm: every daily vintage since 2025-12-30 is in staging, so count keys present one day and absent the next. ti/te/pem: drops in `RecordsCount` in `vendor.API_Info_Log` (a lower bound) | Adjust the caps |
| 9 | Stage and apply durations (first load, a release); cross-database merge throughput into ti/te; log growth | `WorkUnitTimeoutSeconds`, catch-up length | DEV against restored copies | Raise the timeouts; run the catch-up over two nights |
| 10 | **Labels:** Mako's stored labels vs the JSON-stat EN labels, i.e. the unresolved-label list per table (it should include te's 167th partner label, API §11.4) | H1's approved list | The label-mode comparison after the first load | The owner reviews each entry |
| 11 | Who reads the views: do they use `Id`, rely on chdd's duplicates, or read the tables directly? | E2/E3 risk | Query Store on Mako or an XE session (the DBA's call) | Revisit E2/E3 |
| 12 | Release hours and weekdays over the shadow | The cron | `arm.DatasetRelease` | Add slots |
| 13 | Does `UPDATE_STRUCTURE` move with every period added or removed? | Informational (§7.5) | `Period`-class tombstones under an unchanged structure token | — |
| 14 | Mako disk and log for H1 (code backfill on 2 × 2.6M rows) and H2 | The maintenance plan | DBA, on a restored copy | Smaller batches |

### 13a. Verified 2026-12-16 (read-only, `ARMH-OPSDB01` and the public API)

These are inputs to the SQL and code stages. Items 1, 2, 3 and 7 are resolved; the rest stay open as
listed above.

- **Item 1, the Mako catalog.** Collation `SQL_Latin1_General_CP1_CI_AS`. The house DLP columns
  and the `conduit.usp_Log_Loader_Results` / `conduit.Merge_Results` signatures are as recorded in
  `docs/design/Gaslytics.md` §12a. Type `dlp_last_update` as `DATETIME2(3)` here too, so the
  merge compares exactly.
  - **All five tables:** `Id INT IDENTITY NOT NULL`, `RecordDate DATETIME NOT NULL`,
    `API_Log_Id INT NOT NULL`, every label column `NVARCHAR(150)`, `TimeYear INT NOT NULL`,
    `TimeMonth INT NOT NULL`, `Value FLOAT`. The clustered PK is `PK_ESTAT_<code>` on
    `(TimeYear, TimeMonth, Id)`. No other index, no trigger.
  - **Per-table differences:**
    - `nrg_cb_gasm` has `EnergyBalance`, `UnitOfMeasure` and `GeopiliticalEntity` `NOT NULL`, and
      ⚠ **`Value FLOAT NOT NULL`**. E2 stores status-only cells with `Value` NULL, so **H1 must make
      `nrg_cb_gasm.Value` nullable**. The other four already allow NULL.
    - `TimeFrequency` and every other label column are nullable.
    - Column order: cb_gasm `TimeFrequency, EnergyBalance, SIEC, UnitOfMeasure, GeopiliticalEntity`;
      cb_pem `TimeFrequency, SIEC, UnitOfMeasure, GeopiliticalEntity`; chdd `TimeFrequency,
      UnitOfMeasure, EnergyIndicator, GeopiliticalEntity`; ti/te `TimeFrequency, SIEC, Partner,
      UnitOfMeasure, GeopiliticalEntity`. Each is followed by `TimeYear, TimeMonth, Value`.
  - **Identity last values equal the row counts:** cb_gasm 130,842; ti 2,675,939; te 2,488,331;
    cb_pem 221,459; chdd 17,146,224. Nothing has ever been deleted.
  - **No explicit grant** on any `ESTAT` object or on the schema. Readers come through database-role
    membership, so H2's rename swap needs **no re-grant** (unlike Gaslytics V1).
  - **Baseline captured** (exact production text, for H4 and the revert scripts):
    `scratchpad\eurostat-baseline\` holds the five views `ESTAT.v_<code>` and the five procs
    `staging.usp_API_Eurostat_<code>_Process`.
- **Item 2.** The SDMX 2.1 dataflow bodies (~6 KB each, all five datasets) are saved in
  `scratchpad\probes\Eurostat\dataflow_<code>.xml`. Use them as the probe parser's test fixtures.
- **Item 3, the fallback probe**
  (`…/statistics/1.0/data/<code>?lang=EN&lastTimePeriod=1`, five GETs).
  - It is **synchronous**: 200 in 0.17–0.56 s, 4.8–107 KB.
  - Every body carries the dataset-level `extension.annotation` entries `UPDATE_DATA`,
    `UPDATE_STRUCTURE`, `OBS_COUNT`, `OBS_PERIOD_OVERALL_OLDEST/LATEST` and
    `DISSEMINATION_TIMESTAMP_DATA`, plus the root `updated`. **The fallback is viable; keep it.**
  - Observed release state: cb_gasm, ti, te and cb_pem `updated = 2026-12-16T23:00:00+0100` (the
    23:00 Luxembourg release); chdd `2026-05-08T11:00:00+0200`.
  - chdd's body has no `extension.status`, because it has no flags.
  - Saved in `scratchpad\probes\Eurostat\fallback\`.
- **Item 7.** The data API's 200 `Content-Type` is `application/json`. Classification parses the body
  anyway.
- **The legacy API_Loader's login is `ARM\sqltask_svc`.** It is the only local session on Mako,
  program `Core .Net SqlClient Data Provider`, which matches API_Loader (.NET 9,
  `System.Data.SqlClient`). After H1, the patched legacy procs read `Eurostat.arm.DimensionCode`
  across databases. `001` already makes `ARM\sqltask_svc` `db_owner` of `Eurostat`, so **no extra
  grant is needed** (raised by the SQL stage).
- **SQL stage.** All 14 files under `sql/Eurostat/` and `sql/Core/hotfixes/2026-12-16_AddEurostat.sql`
  parse (ScriptDom, 2026-12-16). H1's approved label list is pre-filled with the two "South Korea"
  entries and the `CF_NR` label. The owner confirms it against the shadow's label-mode comparison,
  including te's 167th partner label, before H1 runs.

## 14. Open decisions (owner) and risks

**Decisions:** all ten defaults below were **accepted by the owner on 2026-12-16**. The
`core.AdditionalProcesses.ProcessText` registration uses the bare proc name
(`Mako.DLP.merge_eurostat`), as the existing rows do, not `EXEC …`.

| # | Decision | Default |
|---|---|---|
| E1 | Download format | JSON-stat for all five: labels and tokens are inline, and async is a resend. SDMX-CSV gz is the alternative |
| E2 | Status-only cells in Mako | Yes, with flag columns; the views filter `Value IS NOT NULL` |
| E3 | chdd de-duplication | Rebuild from `arm` and swap by name; keep the legacy table, renamed, until DropLegacy |
| E4 | Pre-DLP stale and withdrawn rows in Mako | Archive to `ESTAT.<table>_Removed`, then delete (H1, H5), per U3 |
| E5 | Weekly audit re-read | On: Saturday 06:20 Central, ≈ 90 MB a week |
| E6 | Mako natural key | A unique nonclustered index on codes; the clustered PK is unchanged |
| E7 | `arm` table names | The dataset codes |
| E8 | Withdrawal caps | 1% for cells, 10% for structural withdrawals |
| E9 | Catch-up | A manual run at the switch |
| E10 | Schedule | `20 4-6,16-18 * * *` Central |

**Risks:**
- **Unidentified readers** of the views see chdd shrink from 519 copies to 1, Korea's history
  merged, and `CF_NR` gone. Table readers also see NULL-valued rows (E2).
- **An undetected token-less change** is only caught by the weekly audit.
- **`EXTRACTION_TOO_BIG`** is documented but never seen. If Eurostat enforces it, ti/te fail until the
  slicing contingency is built.
- **A broken Eurostat publication under the caps** (for example, one geo dropped) is tombstoned and
  deleted from Mako until the next release revives it.
- **The host stall:** a 04:20 CST run that lasts over 40 minutes would meet the 11:00 UTC host stall.
- **The rollback path depends on `Eurostat.arm.DimensionCode`** to resolve legacy labels.
- **Lock escalation** on ti/te during the catch-up.
- **Two copies:** data lives in both `Eurostat` and Mako, as for every other loader.

## 15. Deliverables by stage

- **DATABASE_DEVELOPER:**
  - `sql/Eurostat/001_CreateEurostatDatabase.sql`: line 1 `USE [master];`, then `USE [Eurostat];`
    before creating the objects;
  - `002_CreateEurostatTvpTypes.sql`, `003_CreateEurostatProcedures.sql`,
    `004_CreateEurostatComparison.sql`;
  - `999_DropEurostatObjects.sql`, which drops `arm` objects only;
  - `sql/Eurostat/005_MergeEurostatToMako.sql` (H3, the merge proc, `USE [Mako];`; run at the cutover,
    not with 001–004);
  - `sql/Eurostat/hotfixes/` H1, H2, H4, H5 and DropLegacy, each starting `USE [Mako];`;
  - `sql/Core/hotfixes/<date>_AddEurostat.sql`, starting `USE [DataLoaderPlatform];`;
  - every `IF`/`SELECT` laid out per `sql-formatting`.
- **CODER:**
  - `src/DataLoader.Eurostat/`;
  - the `appsettings.json` entries, outside `EnabledLoaders`;
  - `tests/DataLoader.Eurostat.Tests/` (§12);
  - `docs/runbooks/eurostat.md`: ownership, environments, data, a diagram, the §10 operations and the
    support runbook (the org README/RUNBOOK rule).
- **CODE_TESTER:** module tests. Solution-wide too if `StagedScopeWriter` lands in Core with this
  module.
- **DATA_QUALITY_VALIDATOR:** only after step 2. Eurostat is build-only until then.
