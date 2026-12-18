# Runbook: Eurostat

Eurostat loads five monthly energy datasets from Eurostat's public dissemination API (JSON-stat 2.0)
into the `Eurostat` database, and feeds Mako's `ESTAT.<code>` tables and views through
`Mako.DLP.merge_eurostat`. It replaces `API_Loader` rows 37–41. Design:
[`docs/design/Eurostat.md`](../design/Eurostat.md). Vendor behaviour:
[`docs/apis/Eurostat.md`](../apis/Eurostat.md).

⚠ **Status 2026-12-16: built, not deployed.** The `Eurostat` database does not exist yet, and the
loader is not in `Platform:EnabledLoaders`, has no watchdog entry and no `RunDeadlineMinutes`
entry. All of those are added at cutover, with the release (see "Cutover" below). Every cutover
step is an owner/IT/DBA write to `ARMH-OPSDB01`. Claude never runs one.

## README

| | |
|---|---|
| Owner | Yaroslav Chekhuta (DataLoaderPlatform) |
| Code | `src/DataLoader.Eurostat/` (module), `src/DataLoader.Core/Sinks/StagedScopeWriter.cs` (shared write path) |
| Tests | `tests/DataLoader.Eurostat.Tests/` (fixtures are live API bodies saved 2026-12-16) |
| SQL | `sql/Eurostat/001`–`004`, `999`; Mako merge proc `sql/Eurostat/005` (run at the cutover); Mako hotfixes in `sql/Eurostat/hotfixes/`; `sql/Core/hotfixes/2026-12-16_AddEurostat.sql` |
| Environments | DEV: a developer machine against a DEV copy of `Eurostat` (never `ARMH-OPSDB01`). PROD: `ARMH-OPSDB01`, deployed only by `scripts\Release.ps1` after the SQL (see `docs/runbooks/deployment.md`) |
| Runs | Dispatcher cron `20 4-6,16-18 * * *` Central (6 runs a day), `ScheduleSourceId` 2 |
| Log | `C:\ETL_Tools\DataLoaderPlatform\Log\Eurostat.log` (the only place stack traces exist) |
| Per-unit record | `core.LoadLog` (LoaderId `Eurostat`). `RecordsProcessed` counts CHANGES only, so 0 is healthy |
| Config | `Loaders:Eurostat` in the release's `appsettings.json` |
| Auth | None to the API (public). The database uses integrated Windows authentication. There is no `core.Param` row and no secret |
| Fair use | Eurostat asks for one extraction at a time. The loader is serial: about 30 probes (~6 KB each) a day, plus one download per changed dataset |

**Data.** Five `arm` tables, named after the dataset codes. Each mirrors the latest release Eurostat
serves (U1: latest values only). A row is inserted, updated only on a real change (value, flag or
confidentiality status), and **tombstoned** (`IsDeleted = 1`, `WithdrawnReason` `Cell`/`Period`/`Code`)
when Eurostat stops publishing it. Values are kept on a tombstone. `ModifiedAtUtc` changes only on a
change (or when a code's label is renamed); it is the Mako merge's watermark. Status-only cells
(`m`, `|C`) are rows with `ObsValue` NULL.

| arm table | Natural key (clustered PK) | Rows (2026-12-16) | Mako |
|---|---|---|---|
| `arm.nrg_chdd_m` | Freq, Unit, IndicNrg, Geo, Period | 34,224 | `ESTAT.nrg_chdd_m` |
| `arm.nrg_cb_gasm` | Freq, NrgBal, Siec, Unit, Geo, Period | 130,492 + 624 status-only | `ESTAT.nrg_cb_gasm` |
| `arm.nrg_cb_pem` | Freq, Siec, Unit, Geo, Period | 213,137 + 290 | `ESTAT.nrg_cb_pem` |
| `arm.nrg_ti_gasm` | Freq, Siec, Partner, Unit, Geo, Period | 2,652,971 + 5,862 | `ESTAT.nrg_ti_gasm` |
| `arm.nrg_te_gasm` | Freq, Siec, Partner, Unit, Geo, Period | 2,465,343 + 5,944 | `ESTAT.nrg_te_gasm` |

Supporting tables: `arm.DimensionCode` (every code's EN label per dataset, with rename history),
`arm.StatusLabel`, `arm.Dataset` (the loaded release of each dataset), `arm.DatasetRelease` (one row
per apply, with the counts), `arm.StageHold` (withdrawal-guard trips).

**Diagram.**

```
Eurostat dissemination API (public, GET only, "one extraction at a time")
   |
   | every run, per dataset, serially:
   |   probe  GET sdmx/2.1/dataflow/ESTAT/{code}          (~6 KB: UPDATE_DATA, UPDATE_STRUCTURE, OBS_COUNT)
   |   fallback GET statistics/1.0/data/{code}?lang=EN&lastTimePeriod=1   (if the probe failed/unusable)
   v
Eurostat loader (dispatcher slot 04:20 / 05:20 / 06:20 / 16:20 / 17:20 / 18:20 Central)
   unit key = {code};data={UD};struct={US};epoch={E}     (completed key -> skip, nothing downloaded)
   per new release:
     GET statistics/1.0/data/{code}?lang=EN   (413 -> resend the same URL every 45 s, up to 15 min)
     validate: payload token = probe token; dimensions, sizes, codes, labels
     stream cells --stage (50,000/batch)--> arm.<code>_Stage (LoadToken)
     value count = OBS_COUNT  --apply once-->  arm.<code>  (insert / update-on-change / tombstone /
                                                            revive, withdrawal guard; labels)
   after the run: arm.usp_ValidateLoad + token-lag check (observational)
   v
core.AdditionalProcesses step  Mako.DLP.merge_eurostat  (Enabled = 0 until the switch)
   v
Mako ESTAT.<code> tables, ESTAT.v_<code> views (WHERE Value IS NOT NULL)
```

## Day-to-day

**"Did it run?"** `Log\Eurostat.log` ends each run with
`Eurostat run complete: N loaded, M already loaded, F failed, R row(s) changed`. Before that, each
dataset logs what its probe said (`dataflow says data=… struct=…, OBS_COUNT …`) and, for a new
release, `applied - V value(s) + S status-only, … async resend(s); +I ~U -T`.

**What a normal day looks like.** Most runs download nothing: every key is already loaded and the
run takes seconds. On a release day (gas and electricity ~2–3 times a week, chdd once a year) the
04:20 or 16:20 slot (05:20 / 17:20 in the US/EU DST-mismatch weeks) downloads the changed datasets.
A 413 on ti/te is normal on about half of release days: it is resent every 45 s and usually
answers within a minute.

**Force a reload of every dataset.** Raise `Loaders:Eurostat:ReloadEpoch` by 1 in a config
release. The next slot re-downloads all five; the apply writes only differences. It is the only
forced-reload lever (`nrg_chdd_m`'s token may not move for a year).

**The weekly audit.** Saturday 06:20 Central re-reads all five datasets under `…;audit=yyyyMMdd`.
`audit found N change(s) under an unchanged token` (a warning) means Eurostat changed data without
moving either token. It is the evidence for keeping the audit. `AuditDayOfWeek: null` turns it off.

**Validation findings** are logged after each run as `Eurostat validation WARN …`:
`LiveCountMismatch` (live rows vs the loaded release's counts), `LiveCodeWithoutLabel`,
`StaleStageToken`, `WithdrawalGuardTrip`, and `TokenLag` (a dataset still behind a release published
more than `StaleReleaseWarnHours`, 30 h, ago). Full checks, on demand, off-peak:
`EXEC Eurostat.arm.usp_ValidateIntegrity;`.

## Support runbook (design §10)

| Symptom (in the unit's `core.LoadLog` message) | What to do |
|---|---|
| **`WITHDRAWAL GUARD`** (SQL 51603). The unit fails, reports S and the counts per class; the stage is kept 24 h | `SELECT * FROM Eurostat.arm.StageHold ORDER BY HeldAtUtc DESC;` then compare `arm.<code>_Stage WHERE LoadToken = '<token>'` with the live table, and check the dataset on Eurostat's site. If the removal is real, raise `MaxCellWithdrawFraction` (cells) or `MaxStructuralWithdrawFraction` (periods/codes) for one release, then restore 0.01 / 0.10. If Eurostat published it broken, wait for the next release |
| **`WITHDRAWAL GUARD (already held)`** at every later slot | The same release under the same caps would only trip again, so it is NOT re-downloaded (the message repeats the held counts and token). Raising a cap applies it at the next slot; once a release has loaded after its trip, the hold is ignored (audits and epoch reloads proceed after the cap is restored). An on-demand run re-downloads and re-stages it for diagnosis (a stage is swept after 24 h, and the message then says it expired); a new Eurostat release replaces it |
| **`a JSON body that does not parse or ends early`** | A truncated or corrupt body, re-requested `RetryCount` times; then only that dataset fails and the others still run. The next slot retries. (An HTML page that persists stops the whole run instead) |
| **`download: not finished within its …s budget`** | The 413 resends or the re-requests outlived the download's own deadline (`WorkUnitTimeoutSeconds` minus staging and the apply). The message names the last answer; the next slot retries |
| **Token mismatch** (`the payload is release … but the … probe said …`) | Normally transient (a release landing between probe and download, or a stale cache node); the next slot heals it. If it persists, compare the probe and payload tokens in `Log\Eurostat.log` |
| **Async timeout** (`still asynchronous (413) after …`) | The next slot retries. If it persists, check Eurostat's status page, then raise `AsyncMaxWaitSeconds` (keep the unit budget below `WorkUnitTimeoutSeconds`; the module warns if it is not) |
| **`EXTRACTION_TOO_BIG`** | Not observed so far. If it appears, Eurostat has started enforcing its 5M-cell limit on ti/te. Build the slicing contingency (design §3.4: one `siec` code at a time, staged under one token, applied once) |
| **Older release** (SQL 51605, `the release is OLDER than the loaded one`) | If Eurostat really rolled back, set `AllowOlderReleaseFor: ["<code>"]` for one release, then remove it |
| **`both release probes failed`** | Nothing was downloaded. The next slot re-probes. A `fault 100` / 404 means the dataset is no longer disseminated (check `EnabledDatasets`) |
| **`OBS_COUNT` / completeness mismatch** | A truncated or inconsistent body; nothing was applied and the stage was discarded. The next slot retries |
| **`the dimensions are […], not […]`** | Eurostat changed the dataset's structure (a DSD change). The table and TVP need a schema change: `sql/Eurostat` 001–003 and `EurostatDescriptors`, in one pass |
| **`Run STOPPED`** | A 401/403/407 (proxy or firewall), a 429 (fair use), or a maintenance page that persisted through every retry. Datasets not yet started opened no load-log row and run on the next slot |
| **Forced reload wanted** | Raise `ReloadEpoch` |

## Settings worth knowing (`Loaders:Eurostat`)

| Setting | Shipped | Note |
|---|---|---|
| `EnabledDatasets` | all five | The run order is fixed in code: chdd, cb_gasm, cb_pem, ti, te |
| `HttpTimeoutSeconds` / `RetryCount` / `RetryDelayMs` | 300 / 3 / 5000 | Per attempt, inside the retry policy. Below ~60 s the 42 MB body times out |
| `ProbeTimeoutSeconds` | 30 | |
| `AsyncRetryDelaySeconds` / `AsyncMaxWaitSeconds` | 45 / 900 | The 413 loop |
| `WorkUnitTimeoutSeconds` | 3600 | Must exceed async + downloads + backoff + staging + apply (≈ 3,335 s) |
| `MaxCellWithdrawFraction` / `MaxStructuralWithdrawFraction` | 0.01 / 0.10 | The withdrawal guard. Below ~0.04 structural blocks chdd's annual slide and code changes |
| `ReloadEpoch` | 1 | Raise to reload everything once |
| `AuditDayOfWeek` / `AuditHourCentral` | Saturday / 6 | `null` turns the audit off |
| `MaxConcurrentWorkUnits` | 1 | Ignored above 1 (always serial), with a warning |

There is deliberately no `DaysBack` / `SettledAfterDays` (design §5.5): Eurostat revises up to 45
years back, so every changed release re-reads the whole history. `DateFrom`/`DateTo` are ignored.

## Cutover (design §10; owner/IT/DBA only)

Every script is parse-checked, compile-checked on DEV under `SET NOEXEC ON`, and reviewed by a
person before it runs.
1. **Prepare (read-only):** close design §13 items 1 and 9.
2. **Deploy `Eurostat`** (IT/DBA): `sql/Eurostat/001` → `002` → `003` → `004`. Add the database to the
   backup plan.
3. **Secrets:** none.
4. **Release and register** (owner), in this order: commit and push `Platform:EnabledLoaders` +
   `Eurostat`, `Platform:Watchdog:Loaders:Eurostat { "MaxGapHours": 13 }` and
   `Platform:RunDeadlineMinutes:Eurostat: 120`; run `scripts\Release.ps1`; run
   `scripts\Generate-Launchers.ps1` for `Eurostat.cmd`; then run
   `sql/Core/hotfixes/2026-12-16_AddEurostat.sql`. The schedule is then live; the merge step is
   registered with `Enabled = 0`.
5. **Shadow, at least 7 days** (≥ 2 gas releases and ≥ 1 `nrg_cb_pem` release), checked daily
   between 07:00 and 15:30 Central with `EXEC Eurostat.arm.usp_CompareArmToMako @Mode = 'Label';`
   (it reads Mako read-only).
6. **Mako schema:** H1 then H2, outside 06:00–07:00 Central (the legacy run).
7. **Mako objects:** H3 (the merge proc), then H4 (the views).
8. **Switch:** run `sql/Eurostat/hotfixes/2026-12-18_MakoEurostatSwitchLegacyOff.sql`, which sets
   `API_Info` 37–41 to `IsActive = 0`. Then run `…_MakoEurostatSwitchDlpOn.sql`, which enables the step
   and runs the catch-up until it reports "caught up". If its 7,200 s budget runs out first, re-run it.
   Then run H5 (the ghost sweep).
9. **Verify:** code-mode comparison clean, latest periods in the views, one row per key in
   `v_nrg_chdd_m`, no `ADDPROC_FAILED`.
10. **Later** (≥ 30 days): `…_MakoEurostatDropLegacy.sql`, and drop `arm.usp_CompareArmToMako`.

**Rollback** at any time: run `sql/Eurostat/hotfixes/2026-12-18_MakoEurostatSwitchBack.sql`. It sets
the `core.AdditionalProcesses` step to `Enabled = 0`, then `API_Info` 37–41 back to `IsActive = 1`.
The patched legacy procs write the new shape, so the views keep working (design §9.7).
