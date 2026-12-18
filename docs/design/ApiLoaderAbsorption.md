# Absorbing `etl-tools\API_Loader` into DataLoaderPlatform: program decisions

Status 2026-12-16. Stage 1 (API documentation) is done for all six modules below; stage 2 (design)
starts with Gaslytics. Nothing is built or deployed yet.

The legacy `etl-tools\API_Loader` is a table-driven runner over `Mako.vendor.API_Info`
(task `\ETL Tools\API Loader` on `ARMH-OPSDB01`, every 10 min 04:15–00:15, as `ARM\sqltask_svc`).
It writes raw `NVARCHAR(150)` staging tables in Mako, and a per-API proc moves them into final Mako
tables that `V_*` views expose. Its defects (silent HTTP failures, permanent "complete, 0 rows"
reads, all-or-nothing re-reads, keys that drop rows on clock changes) are evidenced per vendor in
the API docs below.

## Scope: six modules, one database each

| Module | Database | Legacy `API_Info` ids | API doc |
|---|---|---|---|
| Gaslytics | `Gaslytics` | 63, 64, 65 | [docs/apis/Gaslytics.md](../apis/Gaslytics.md) |
| Eurostat | `Eurostat` | 37, 38, 39, 40, 41 | [docs/apis/Eurostat.md](../apis/Eurostat.md) |
| TCEnergy | `TCEnergy` | 16, 23, 24, 25 | [docs/apis/TCEnergy.md](../apis/TCEnergy.md) |
| SoCalGas | `SoCalGas` | 3, 6, 7 | [docs/apis/SoCalGas.md](../apis/SoCalGas.md) |
| PGE | `PGE` | 8, 9, 10, 11 | [docs/apis/PGE.md](../apis/PGE.md) |
| ERCOT | `ERCOT` | 12, 13, 14, 22, 27, 28, 29, 30, 32, 42, 44 | [docs/apis/ERCOT.md](../apis/ERCOT.md) |

**Build order:** Gaslytics → Eurostat → TCEnergy → SoCalGas → PGE → ERCOT. Gaslytics goes first
because #65 costs the most today. ERCOT goes last because its cutover must be coordinated with
FileDownloader (Link source 1) and ExcelParser (rows 7, 8, 9, 41, 43).

The first module's design sets the cross-cutting patterns (the Mako merge proc, Mako schema
hotfixes, view changes, cutover steps); the others follow it.

Out of scope here: module extensions (MISO #31, IHSPointLogic #26, AGSI #36, Criterion #60),
retirements (NUCORE #34/#46, MISO #19, PJM #20/#21, Criterion #15), single-endpoint feeds
(One Exchange #47 and similar), and GasQuest #35 (to become a FileDownloader listing source).

## Conventions every module follows

- **Own database, created by its `001` script.** `001` creates the database, the `arm` schema, and
  `ARM\sqltask_svc` as `db_owner`, re-runnably (`.claude/skills/sql-use-database/SKILL.md`). The
  owner is IT and the DBA and runs the scripts; Claude never runs them against `ARMH-OPSDB01`.
- **Typed `arm` tables, not the legacy shapes.** Keys are the ones verified in the API doc over
  complete populations, including a DST day. Writes go through TVP → MERGE procs. The MERGE
  updates a row only when a value changed.
- **The new path never reads or writes** `vendor.API_Info`, `vendor.API_Info_Log`,
  `vendor.API_Info_Error_Log` or any legacy staging table. Tracking is `core.LoadLog`.
- **Secrets in `core.Param`** (`SEE_DB` in config), copied from `vendor.API_Info` by the owner,
  never via chat.
- **Times:** Central as `datetimeoffset(0)` for instants; gas days and report dates as `DATE`.
  Vendor-local stamps are converted with the vendor's own rules. Example: Alberta has been UTC-6
  year-round since 2026-11-01, and Windows' time-zone data on `ARMH-OPSDB01` does not know that.
- **Correction horizon:** DaysBack = 10 / SettledAfterDays = 10 by default, with per-dataset floors
  from each API doc's revision evidence.
- **Every module** gets `Platform:Watchdog:Loaders` (MaxGapHours) and a dispatcher schedule, and
  ships out of `Platform:EnabledLoaders` until its SQL is deployed.

## Feeding Mako: a merge proc after each run (owner decision, 2026-12-16)

The Mako final tables stay. Consumers keep reading them and their views, unchanged except for the
`vendor.API_Info_Log` join, which goes. Each module feeds Mako exactly as the existing loaders do:

- **`Mako.DLP.merge_<module>`**, registered in `DataLoaderPlatform.core.AdditionalProcesses`, so
  it runs after each loader run (`core.usp_RunAdditionalProcesses`). Precedent: `DLP.merge_agsi`
  and `DLP.merge_criterion_financial`.
- **Incremental, house pattern:** read the Mako table's `MAX(dlp_last_update)`, select only
  `arm` rows with `ModifiedAtUtc` after it, MERGE (update only when changed), set
  `dlp_last_update`, `update_timestamp` and `IsDLP = 1`, and log through
  `conduit.usp_Log_Loader_Results`. A full scan of the `arm` table every run is not acceptable for
  the large tables (Gaslytics pipeline flows, ERCOT LMPs). The whole chain shares one budget,
  `AdditionalProcessesTimeoutSeconds`.
- **Column name (owner, 2026-12-18): `dlp_last_update`, not `conduit_last_update`.** Every table
  these conversions add the column to gets `dlp_last_update DATETIME2(3) NULL`. The older DLP
  targets still carry `conduit_last_update` (90 Mako tables, read by 65 procs and 28 views on
  2026-12-18, e.g. `DLP.merge_agsi`, `DLP.merge_criterion_financial`). They will be renamed later
  in a separate change, not by these scripts.
- **Deletes and withdrawals** (Gaslytics upstream deletes, Eurostat withdrawn observations) must be
  carried into Mako explicitly; none of the existing merge procs delete.
- **One-time Mako schema hotfixes** where a legacy table cannot hold correct data. Each design
  lists its own. Known so far:
  - Gaslytics: V1 is rebuilt at cutover with the G2 key (`pipelineId` added) and becomes the only
    pipeline-flows target; V2 is retired (decision G7).
  - ERCOT DAM SPP's unique index lacks the DST flag, so the fall-back day is lost.
  - Eurostat `nrg_chdd_m` holds 519 copies of every value, and rows are keyed on labels.
  - Several `real` / `NVARCHAR(150)` columns round or mistype values (decision C).
  - `API_Log_Id` is `NOT NULL` on several tables.
  - Legacy tables lack the `dlp_last_update` / `update_timestamp` / `IsDLP` columns the
    pattern uses.
- **Views:** drop the `vendor.API_Info_Log` join. Where `ReportDate` is not already a column of the
  table, add it to the Mako table, have the merge fill it, and backfill history from
  `vendor.API_Info_Log` once.

Mako merge procs and Mako hotfixes ship as scripts under `sql/<Module>/hotfixes/` (the Criterion
and ICE precedent), starting with `USE [Mako];`.

### Cutover steps

1. Deploy `001`–`003` (new database, empty objects).
2. Insert secrets into `core.Param`.
3. Release, enable, and shadow-run next to the legacy row, with the `AdditionalProcesses` step
   registered but `Enabled = 0`. Compare `arm` with the Mako table.
4. Backfill what the vendor still serves; this also refills legacy gaps.
5. Deploy the Mako hotfixes and the view changes.
6. Set the legacy rows `IsActive = 0` in `vendor.API_Info`, then set the merge step `Enabled = 1`.
7. Rollback is the reverse: disable the step and re-activate the legacy rows.
8. Later, drop the legacy staging tables and the legacy procs.

Nothing is re-pointed and no history is copied, so no new read grants are needed for Mako's
consumers. Data lives in both the loader database and Mako, as for every other loader today.

## Owner decisions (2026-12-16)

**All modules**
- **A.** The existing Mako tables and views keep working, fed by `Mako.DLP.merge_<module>` after
  each run (revised the same day; this replaces re-pointing the views at the new database).
- **B.** History stays in Mako. Nothing is copied into the new database; it holds what the loader
  and its backfill read. Where this list says "copy" below, read "keep in Mako".
- **C.** Views return corrected values (no zero-for-missing, no wrong unit factors, no `real`
  rounding) unless a consumer turns out to depend on the old behaviour.

**ERCOT**
- **E1.** Prices are stored as published. ERCOT's price corrections (NP4-196-M / NP4-197-M) go in
  their own table and are not applied to node-level prices.
- **E2.** On the fall-back day, both forecast postings that share one `postedDatetime` are kept,
  told apart by the archive document name.
- **E3.** Backfill: copy Mako history, and refill its gaps from the API (data from Dec 2023), e.g.
  the DAM SPP fall-back days 2024-11-03, 2025-11-02 and 2026-11-01, which are missing entirely.
- **E4.** The dashboard is accepted as the only fuel-mix source, documented as fragile.
- **E5.** The "ERCOT Loader Complete" email is replaced by the platform's failure notifications.
- Source per report (from the API doc): `api.ercot.com` data endpoints for #14, #42, #44 and
  #22, #27–30; MIS documents for #12/#13 (the annual files carry corrected prices); the dashboard
  for #32.

**Eurostat**
- **U1.** Keep only the latest values, not every release.
- **U2.** Store confidential and missing cells as rows carrying Eurostat's flag.
- **U3.** Mark withdrawn observations as withdrawn; the views filter them out.
- **U4.** English labels only; aggregates (EU, euro area, partner totals) loaded as published.

- **U5.** The Eurostat design's own decisions E1–E10 (JSON-stat, status-only cells kept with flags,
  chdd rebuilt by build-and-swap, archive then delete stale rows, weekly audit, a unique index on
  codes, `arm` tables named by dataset code, 1%/10% withdrawal caps, manual catch-up, cron
  `20 4-6,16-18 * * *`) were accepted on 2026-12-16; see `docs/design/Eurostat.md` §14.

**TCEnergy**
- **T1.** Drop #23 (the HTML report) and derive its view from the JSON (#16), once the 9 of 200
  mismatching cells are explained.
- **T2.** Store values as published, with a flag for the pre-2021-11-15 sign convention; the views
  normalise.
- **T3.** Keep each distinct intra-day DOP version.
- **T4.** The TCEnergy design's own decisions TC1–TC12 were accepted on 2026-12-16
  (`docs/design/TCEnergy.md` §16). TC8 was changed to archive the fabricated zeros before deleting
  or blanking them.

**SoCalGas and PGE**
- **S1.** Both modules are built. Whether anyone uses the data is checked after cutover.
- **S2.** Keep each distinct SoCalGas intra-day version, including the final ~20:20 Pacific one
  that the legacy never stores.
- **S3.** Store the per-event maintenance detail. Use PG&E's JSON endpoints (they carry the plan
  number) if they match the HTML numbers.
- **S4.** Backfill PG&E actuals to 2015, and copy Mako's SoCalGas 2020-09-30..2023-10-31 history.
- **S5.** The designs' own decisions SC1–SC8, PG1–PG10 and the shared X1–X4 were accepted on
  2026-12-16 (`docs/design/SoCalGas.md` and `docs/design/PGE.md` §16). The two modules write the
  shared `vendor.Operations_Forecast` through `Mako.DLP.merge_socalgas` and `Mako.DLP.merge_pge`,
  each scoped to its own source ids.

**Gaslytics**
- **G1.** Load the full forecast vintage (8,022 rows a day); the view stays filtered to the
  legacy's 14 rows.
- **G2.** Add `pipelineId` to the pipeline-flows key.
- **G3.** Include throughput and aggregate rows. Backfill the vendor's 5-year daily window, plus a
  one-time copy of V1's pre-2021-12-16 history.
- **G4.** Market balances: re-read a recent window daily plus a weekly full refresh, sized in the
  design.
- **G5.** Evaluate S&P's versioned `pipeline-flows-essentials-delta` feed in the design.
- **G6.** Ask S&P whether `flowDate` is the gas day or one day off (not blocking).
- **G7.** V1 (`vendor.Gaslytics_Pipeline_Flows`) is the only Mako target for pipeline flows; V2
  is retired. At cutover a new V1 is built next to the old one and swapped in by name. It takes
  pre-2025-01-03 days from V1, keeping the Daily days 2021-06-15..2021-12-15 that the vendor no
  longer serves (~19.4M rows; before that V1 holds only month-start aggregates, which the vendor
  still serves), and later days from V2. Never truncated, because V1 is read all day.
  `v_Gaslytics_Pipeline_Flows_V2` is re-pointed at V1. The design's other defaults (O1, O3–O8)
  are accepted; O1 puts the staged-scope writer in Core for reuse.
