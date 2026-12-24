# CLAUDE.md

This file provides guidance to Claude Code when working in this repository.

## 🔒 NEVER WRITE TO `ARMH-OPSDB01` UNLESS SPECIFICALLY ASKED

`ARMH-OPSDB01` is production. **Read it freely; never change it.** This is a standing
rule, not a per-task preference, and it outranks any instruction implied by a task —
"fix it", "apply it", "deploy it", "make it live" are NOT specific requests to write.
A specific request names the write: *"update the live `appsettings.json` on prod"*,
*"run `Release.ps1`"*, *"execute that migration against `CWG`"*. Approval for
one write is not approval for the next one.

**Writing** includes all of:
- any file under `\\armh-opsdb01\...`, the admin shares (`c$`, `e$`, `f$`, `g$`), or
  `C:\ETL_Tools\DataLoaderPlatform\**` — including *backups and `.bak` copies*, which
  are still writes to production
- `scripts\Release.ps1` (except `-DryRun`/`-SelfTest`), `scripts\Deploy-Release.ps1`,
  `scripts\Migrate-ToReleases.ps1`, `scripts\Switch-LoadersToDispatcher.ps1` (except
  `-DryRun`/`-SelfTest`), `Register-ScheduledTask`, `scripts\Generate-Launchers.ps1` against
  the real platform root, `EXEC core.usp_RequestLoaderRun` (it starts a loader), and the legacy `scripts\Publish-ToProd.ps1` /
  `-p:DeployToProd=true` / `/publish-to-prod`
- any SQL that is not a `SELECT`: `INSERT`/`UPDATE`/`DELETE`/`MERGE`, any DDL, and
  **`EXEC` of a proc that mutates** (a stored-procedure call is easy to mistake for a
  read — `core.usp_RunAdditionalProcesses` and every `Mako.DLP.merge_*` write data)
- scheduled tasks, services, registry, and env vars on that host

**Reading is expected and encouraged** — `SELECT`s, `sys.*` catalog queries,
`sys.sql_modules` definitions, listing/reading files on the share and under
`C:\ETL_Tools\DataLoaderPlatform\`, and the `Log\<Loader>.log` files. Most production
questions are answerable entirely from those; see the investigation that produced the
`AdditionalProcessesTimeoutSeconds` finding.

When a task genuinely needs a write, **stop and hand the exact command to the user**
rather than running it, and say plainly what it would change.

## Build and Run

```bash
# Build entire solution
dotnet build DataLoaderPlatform.sln -c Release

# Publish deployable artifacts
dotnet publish src/DataLoader.Host/DataLoader.Host.csproj -c Release -o publish

# Run a specific loader
cd src/DataLoader.Host/bin/Release/net8.0
DataLoader.Host.exe EnergyAspects

# Run all enabled loaders
DataLoader.Host.exe
```

Exit codes: `0` success or overlap-skip, `1` error, `2` cancelled.

## Non-negotiable quality gates

- TVP contract must match by NAME + ORDER + TYPE across DataTable and TVP.
- Resume-key semantics must be correct for settled and hot zones.
- Status matrix must distinguish legitimate empty reads from malformed requests.
- Reviewer and tester gates must pass before completion.
- Secrets must use `SEE_DB` or environment overrides and must never be logged.
- SQL changes must be parse-checked; build/test do not compile SQL.

## Architecture summary

- Plugin-based ETL: `DataLoader.<Vendor>` -> `DataLoader.Core` <- `DataLoader.Host`.
- One module per loader: `ILoaderModule`.
- Standard pipeline via `LoaderPipelineBase<TUnit, TItem, TRow>`.
- `SqlSinkBase<T>` handles TVP writes and acquires `SqlWriteGate`.
- Overlap is guarded by SQL app lock per loader.

## Routing policy (default)

Always start with `.claude/skills/loader-routing/SKILL.md`.

### Fast lane
Use for routine changes that do NOT alter endpoint contract or DB shape.

Flow:
1. CODER
2. CODE_REVIEWER
3. CODE_TESTER

### Full lane
Use for new loaders or cross-stage contract changes.

Flow:
1. API_DOCUMENTATION_EXPERT (only if API contract changes)
2. APPLICATION_DESIGNER (only if flow changes)
3. DATABASE_DEVELOPER (only if schema/TVP/proc/key changes)
4. CODER
5. CODE_REVIEWER
6. CODE_TESTER
7. DATA_QUALITY_VALIDATOR (only with live loaded DB)

### Escalation
Escalate from fast lane to full lane if any schema/API/key contract change is discovered mid-run.

## Test execution policy

Always apply `.claude/skills/scoped-test-policy/SKILL.md`.

Default command:
```bash
dotnet test tests/DataLoader.<Vendor>.Tests/DataLoader.<Vendor>.Tests.csproj -c Release
```

Escalate to solution-wide tests only when:
- `src/DataLoader.Core/**` changed, or
- `src/DataLoader.Host/**` changed, or
- shared contracts changed across loaders.

Solution-wide command:
```bash
dotnet test DataLoaderPlatform.sln -c Release
```

## SQL safety rule

For SQL changes, parse-check scripts with ScriptDom before reporting done.
Green build/test does not validate SQL syntax.

```powershell
.\scripts\Test-SqlParses.ps1                  # every .sql in sql/
.\scripts\Test-SqlParses.ps1 -Path sql\NUCORE # one loader
```

It also enforces the `USE <DatabaseName>` rule below. ScriptDom comes from the NuGet
package cache; if it is missing, `dotnet restore` any project referencing
`Microsoft.SqlServer.TransactSql.ScriptDom` once. All 114 `.sql` files in the repo parse
as of 2026-10-16.

**Every `.sql` file must START with its target database**: line 1 is
`USE [DatabaseName];` and line 2 is `GO`, before the header comment and everything else
(a database-creating `001_*` script starts with `USE [master];` instead). No exceptions
— loader scripts, `sql/Core/`, hotfixes, migrations, one-off scripts. The name is
literal (there is no templating in this repo) and comes from the `Database=` value
in `appsettings.json`, not from the folder name: CME's database is **`CMEGroup`**
and `sql/Core/`'s is **`DataLoaderPlatform`**. These scripts are run by hand in
SSMS against a server holding every loader's database side by side, several with
identically-named objects, so a missing `USE` runs the script wherever the editor
was last pointed. Always apply `.claude/skills/sql-use-database/SKILL.md`, and lay out
every `IF` and `SELECT` per `.claude/skills/sql-formatting/SKILL.md`.

## arm-to-dbo reconciliation (`004_Create<Loader>Comparison.sql`)

Each loader that shadows an incumbent `dbo` dataset has a 5th SQL file creating
`arm.usp_CompareArmToDbo @Date = NULL, @TablePair = NULL, @MaxRowsPerIssue = 1000`.
It reports `MISSING_IN_DBO` / `MISSING_IN_ARM` / `VALUE_DIFF` (one row per differing
column) plus a per-pair `SUMMARY`, in one uniform result set.

**These files are GENERATED — do not hand-edit the pair list.** Run
`scripts\Generate-ArmToDboComparison.ps1` after any schema change; it resolves every
arm↔dbo pair, join key and date column from the **live catalog**, so the mapping
cannot be invented. Value columns are rediscovered at run time (common columns minus
key, minus audit columns, minus types that `<>` cannot compare), so adding a column
does not stale the proc.

With `@Date` NULL the window is the **arm table's own MIN..MAX** of its date column,
not all of history — `dbo` holds years and `arm` only what the loader has run for, so
an unfiltered compare would report nearly all of `dbo` as `MISSING_IN_ARM`.

Three loaders are deliberately different:
- **Argus** — no comparison is possible: not one table corresponds (dbo is a generic
  time-series model, arm is a single purpose-built fact), and the arm lookups have no
  primary keys. Its 004 file explains this and returns the reason per table.
- **Criterion** — its database has **zero** `dbo` tables; nothing to reconcile.
- **OilX** — the `OilX` database is NEW and holds no incumbent `dbo` dataset, so there
  is nothing to shadow. It ships 001/002/003/999 only.

**CWG stopped being an exception on 2026-10-05.** Its arm tables were reshaped to mirror
the incumbent `dbo` ones (same names, same primary keys, same column names/types), so the
hand-written `sql/CWG/CompareLegacyDboVsArm.sql` was deleted and CWG is now an ordinary
entry in the generator. Four pairs still need a name override (`$TableNameOverride`),
because the arm names describe the breakdown while the legacy dbo names carry a `US`
prefix and a singular `DegreeDay`: `Regions5DegreeDays`↔`US5RegionDegreeDay`,
`Regions9DegreeDays`↔`US9RegionDegreeDay`, `ISODegreeDays`↔`USISODegreeDay`,
`NationalDegreeDays`↔`USNationalDegreeDay`. Its `004` file does not exist yet — the
generator reads the **live catalog**, and CWG's new schema has not been deployed.

## Skills

Project skills are under `.claude/skills/`:
- `loader-routing`
- `tvp-contract-check`
- `scoped-test-policy`
- `compact-stage-reporting`
- `resume-key-and-status-matrix-check`
- `sql-use-database` (required for every `.sql` file)
- `sql-formatting` (required for every `.sql` file: `IF (...)` with indented `BEGIN`/`END`; `FROM`/`WHERE` one level under `SELECT`)
- `new-loader-config` (required for every new loader). It ships LIVE in config by default:
  - listed in `Platform:EnabledLoaders`;
  - a `Platform:Watchdog:Loaders` entry;
  - a `RunDeadlineMinutes` value, also added to `RunDeadlineConfigTests.Expected`.

  It is never "build-only". Its dispatcher schedule is still registered disabled, and the owner enables it in the same session as the release.

Use relevant skills on demand; do not load unrelated guidance.

## Deploying to production

**`scripts\Release.ps1` is how production is deployed** (added 2026-10-28/29). It runs on a dev
machine and drives `scripts\Deploy-Release.ps1` **on `ARMH-OPSDB01`** over PowerShell remoting,
under the caller's own Windows identity (no stored credential). The full procedure, the
one-time migration, and the failure playbook are in **`docs/runbooks/deployment.md`**.

```powershell
.\scripts\Release.ps1 -DryRun      # preflight + build + test + publish for real; no remote write
.\scripts\Release.ps1              # full pipeline, one confirmation prompt
.\scripts\Release.ps1 -Force       # same, no prompt
.\scripts\Release.ps1 -Rollback    # flip current.txt back to previous.txt; builds nothing
.\scripts\Release.ps1 -SelfTest    # its own tests against throwaway temp state
```

The steps are: **preflight**, **build**, **test**, **publish** to `.\publish-staging`, **sync**
the whole `scripts\` folder to the server, **copy** the build to `<PlatformRoot>\_staging`,
**confirm**, run `Deploy-Release.ps1` remotely, then **verify** that `current.txt` moved.
Preflight checks four things:
- the branch is `master`;
- local `master` matches `origin/master` (it runs a `git fetch`);
- there are no uncommitted source changes;
- the server is reachable and already migrated.

**So everything you want deployed must be committed AND pushed first.**
`Deploy-Release.ps1` copies the build into a new `Releases\<yyyy_MM_dd_HH_mm_ss>\` folder. It
smoke-tests that folder with `DataLoader.Host.exe --watchdog` before it goes live. It then
atomically flips `current.txt`, writing `previous.txt` in the same step, and prunes old
releases (keeping 5, plus current and previous). Each release goes into a new folder rather
than over the old one, so **a loader mid-run is never killed by a deploy**. The old
copy-over-`Loader\` process killed runs on 2026-10-13 and 2026-10-27.

Layout on `ARMH-OPSDB01`:

```
C:\ETL_Tools\DataLoaderPlatform\
    current.txt       one line: the active Releases\ folder name  <- WHAT ACTUALLY RUNS
    previous.txt      the release before the last deploy (the -Rollback target)
    Releases\<ts>\    one folder per release, each with its OWN appsettings.json
    _staging\         Release.ps1's copy target
    scripts\          synced from the repo on every Release.ps1 run
    <Loader>.cmd      generated from scripts\templates\Launcher.cmd.template; reads current.txt
    Watchdog.cmd      the same template under another name (passes --watchdog)
    Dispatcher.cmd    the same template under another name (passes --dispatch)
    Log\<Loader>.log  per-loader stdout, the ONLY place stack traces exist
    files\            ICE's download cache, shared across releases
    Loader\           LEGACY: no launcher uses it since the migration (fallback only)
    Src\              LEGACY: the \\armh-opsdb01\DataLoaderPlatform share, Publish-ToProd's drop
```

⚠ **There is NO `appsettings.json` gate any more.** Each release takes the repo's
`appsettings.json` exactly as committed. `Deploy-Release.ps1` only **warns**, naming the
differing keys without their values. **A config change goes live with the release.** For
example, enabling a new endpoint in config takes effect immediately, so any SQL it depends
on must be deployed **before** the release. The live config is
`Releases\<current.txt>\appsettings.json`, not `Loader\`'s. `Platform:*` settings are read at
startup, so each loader's next scheduled run picks up the new release with no restart.

🔒 Deploying is a WRITE to `ARMH-OPSDB01`: see the standing rule at the top of this file.
That covers `Release.ps1` (except `-DryRun` and `-SelfTest`), `Deploy-Release.ps1`, and
`Migrate-ToReleases.ps1`. It also covers `Generate-Launchers.ps1` against the real platform
root and any edit under `C:\ETL_Tools\DataLoaderPlatform\`. Never run any of them unless the
user specifically asked for that write. Hand over the command instead.

**`scripts\Publish-ToProd.ps1` is legacy.** It updates only the `Src\` drop on the share, and
**changes nothing about what runs**. Its appsettings gate
(`-KeepProdSettings`/`-OverwriteSettings`) compares against a copy nothing reads. It also
remains reachable via `-p:DeployToProd=true` and `/publish-to-prod`, and it is still a
production write. Don't recommend it for deploying.

Scheduled tasks live under **`\DLP\`** in Task Scheduler on `ARMH-OPSDB01`; the older
`\CDT\<Name> Loader` tasks are **Disabled**. Each task runs
`cmd.exe /C "%DataLoaderPlatform%\<Loader>.cmd"`, where `%DataLoaderPlatform%` is a machine
env var set to `C:\ETL_Tools\DataLoaderPlatform`. The launcher resolves `current.txt`,
refuses to run if it is missing or names a folder without the exe, then runs
`cd /d Releases\<release>` and `.\DataLoader.Host.exe <LoaderName> >> Log\<LoaderName>.log 2>&1`.
After the dispatcher cutover (`docs/runbooks/loader-dispatcher.md`) the per-loader `\DLP\` tasks
are disabled and `\DLP\Dispatcher` launches `<Loader>.cmd` itself.
There is **no SQL Agent job**; `msdb` has none. Each run passes ONE loader as argv, so a run
row can name a single loader regardless of `Platform:EnabledLoaders`. Logging is
console-only (`Program.cs`).

**Loader dispatcher (2026-11-27).** `\DLP\Dispatcher` runs `DataLoader.Host.exe --dispatch` every 5 min and starts
loaders from `core.LoaderSchedule`/`core.LoaderScheduleCron`/`core.LoaderRunRequest`. `ScheduleSourceId` 1 = Task
Scheduler, 2 = dispatcher. Until the cutover every loader is on source 1 and its `\DLP\<Loader>` task starts it
(the dispatcher serves only OnDemand requests); after it the dispatcher starts loaders and those tasks are disabled.
`scripts\Switch-LoadersToDispatcher.ps1` moves them: `-DryRun` (default) is a read, `-Apply`/`-Rollback` are PROD
writes under the standing rule (owner only; hand over the command). Registering the task is a write too.
Runbook: `docs/runbooks/loader-dispatcher.md`; daily check `sql/Core/checks/dispatcher_slots_last_24h.sql`.

## Workflows

Workflow docs are under `docs/copilot/workflows/`:
- `fast-lane-workflow.md`
- `full-lane-workflow.md`
- `review-fix-test-loop-workflow.md`

Pick one workflow at task start and report the choice.

## Reporting format

Use `.claude/skills/compact-stage-reporting/SKILL.md`.
Return only:
- Files changed
- Key decisions
- Risks/open questions
- Verification results

Avoid large inline dumps of code, SQL, or logs.

## Build-only loaders

IHSPointLogic, IIR, NGI, ModernCommodities, EvolutionMarkets, Argus, ICE, EOX, CME,
Genscape, NGX, Marex, OilX, Hyperion are build-only unless explicitly deployed and run.
Do not report data validation as passed when no live loaded database exists.

⚠ **EIA and NUCORE are NOT build-only — both are deployed and loaded** (EIA per its own
paragraph below; NUCORE holds 16.5M rows on `ARMH-OPSDB01`). An earlier version of this line
listed both as build-only. Their `999` drop scripts are destructive against real data.

NUCORE (ARM's own risk system via `NUCORE.IntegrationService`, **10 endpoints** (3 added 2026-12-08), **`dbo` schema**,
DB **`NUCORE`**) is the only loader reading an *internal* ARM API, and the only one whose
target schema is `dbo` rather than `arm`. Its read path is live-verified end to end (225,677
rows across the original five endpoints, zero dropped). ⚠ **`ARMH-OPSDB01`/`NUCORE` IS
DEPLOYED AND LOADED** — 16,537,682 rows as of 2026-11-05 (`Volatilities` 11.32M,
`PositionDetails` 2.59M, `PositionSummary` 1.02M, `PnlExplain` 850k, `VarResults` 756k) — so
treat it as a live database and remember `sql/NUCORE/999` would drop all of it. Its 481 columns
across 7 tables are **GENERATED** — never hand-edit
`NucoreColumns.Generated.cs` or `sql/NUCORE/*.sql`; re-run `scripts\Generate-NucoreSchema.ps1`,
which reads the vendor's **own OpenAPI document** (`docs/apis/NUCORE.openapi.json`, discovered
via `/swagger/index.js` — it is NOT at any `/swagger/v1/swagger.json` path) plus an observed
full-day profile. Five behaviours are silent if you get them wrong, and two of them mean the
originally-specified URLs were wrong. **`PnlExplain` ignores `systemDate`; its parameter is
`CurDate`** — asked the wrong way it answers HTTP 200 with the LATEST run for every date
(2026-10-14, 2025-10-15 and 2024-01-10 all returned curDate 2026-10-15, 11,376 rows; the
correct `CurDate` returns 11,364). **`PositionDetails` has NO date parameter at all** — the
spec offers only `TradeMonthFrom`/`TradeMonthTo`/`TradeStatus`/`Page`/`PageSize`/`SortFields`,
so one unfiltered call returns the ENTIRE history (2,468,453 rows / 392 system dates /
~10 GB) and `pageSize=500000` answers **HTTP 504**; it is partitioned by trade month (a
**lossless** split — the 2025–2031 yearly census sums to exactly 2,468,453) and made
incremental by paging `SortFields=-systemDate` down to a per-trade-month watermark read from
the target table. **Omitting a date parameter returns 200 with the latest day**, not an error,
which is why every row's echoed date is asserted against the requested one — the single most
important check in the loader. **A garbage date answers HTTP 500, not 400**, so 500 is
deterministic here and is deliberately excluded from the retry predicate (only 408/429/502/503/504
retry), while weekends/holidays/future dates answer 200 with zero rows as legitimate empty
reads. And **`id` is always 0 and `guid` always all-zeros** on every row of every endpoint, so
neither is ever a key.

⚠ **Two faults from the first real run, fixed 2026-10-18 — THREE of the five tables have no
usable key, and paging was silently lossy.** (1) **`PositionDetails` died on
`Violation of PRIMARY KEY constraint 'PK_PositionDetails'`.** Its key had been "verified
unique" over 100,000 rows that were the first page of a **trade-ordered** response covering
only **130 distinct trades** — a sample, not a population. Over five COMPLETE trade months
(443,477 rows) that key has **45,151 duplicates**, and nothing rescues it: `+specId` → 2,189,
`+priceType,settlementIndex` → 129, `+productId` → still 129, and the survivors are NOT exact
duplicates (one group is 17 distinct settlement rows at 17 contract prices, differing only in
measures, so de-duplicating would destroy real realized P&L). `PnlExplain`'s key fails the
same way on 2025-10-15 (19 byte-identical copies of one row). Both now REPLACE instead of
merge — `PnlExplain` per `(CurDate)`, `PositionDetails` per `(TradeMonth, SystemDate)` —
joining `PositionSummary`, which never had a key. Only **`VarResults` and `Volatilities`
still merge**, re-verified over 7 and 5 COMPLETE days. ⚠ A uniqueness check on this vendor is
meaningless unless it is over a complete population, compares values **as SQL will** (`7.5`
and `7.50` are one DECIMAL), and is repeated across several periods.
⚠ A replace depends on **a scope never being split across two write calls** — the second
call's DELETE would remove the first's rows, silently. A `ReplaceByDate` unit is therefore
written as ONE batch and a `ReplaceByScope` unit flushes only on a `SystemDate` boundary;
`NucoreSourceReader` throws if a scope repeats.
(2) **Paging without `SortFields` is NOT stable, and half of it is invisible.** One
`Volatilities` day's pages 1 and 2 at `pageSize=20000` shared **111 rows** unsorted and **0**
sorted — meaning ~111 rows were never returned at all. The loader sent `SortFields` only for
`PositionDetails`, so the loaded `Volatilities` was short by **~2.6% per day** (144,107 stored
vs 147,908 available) across all 64 days, with nothing failing. **Every request now carries
`SortFields`**, and the reader reconciles rows read against the envelope's own `totalRecords`
so a residual shortfall fails the unit. Only multi-page units were exposed: `VarResults`
(9,378/day) and `PositionSummary` (13,555/day) are single-page and verified complete.
Migration: `sql/NUCORE/hotfixes/2026-10-18_RemoveUntrustworthyKeys.sql`.

⚠ **Two endpoints added 2026-11-05 — `SettlementPublicationIndexPrices` (20 cols, 1,823
rows/day) and `ProductSpecCurves` (25 cols, ~44,350 rows/day, 10.5M of history).** Both are
live-verified, both MERGE on keys proven unique over 5 complete days *and their union*
(SPIP 7,728 rows; PSC 134,750), and both are **the only endpoints taking a From/To pair**
rather than a single date param — so `NucoreDateParamStyle` now decides the request shape.
Their tables do **not exist in production yet**; the hand-over commands are in
`docs/design/NUCORE.md` §6 (001/002 are creation-guarded and 003's six existing procs were
verified **byte-identical** to prod's `sys.sql_modules`, so re-running is a proven no-op on
the five live tables). Four things are silent if you get them wrong.
**A date-only bound on SPIP means the midnight INSTANT, not the day** — `LocalTimeFrom=D&LocalTimeTo=D`
returns **56** rows where the day holds **1,823**, and every one of them echoes the right
date, so the date-echo guard does NOT catch it; the bounds must be `T00:00:00`/`T23:59:59`,
and `LocalTimeTo` is **INCLUSIVE** so the next midnight would swallow the following day's
first row (verified lossless: 1,823 + 1,823 = the 3,646 the two-day window returns).
**SPIP publishes SEVEN DAYS A WEEK** — a full 1,823 rows every Saturday and Sunday — so the
loader-wide `SkipWeekends` must not apply to it or two days in seven vanish silently; it also
publishes **day-ahead** (tomorrow has rows, `createdAt` up to 14 days before the flow day) and
is **restated for up to 21 days**, so `SettledAfterDays=3` would freeze it long before the
vendor stops correcting it. Those three facts live on the descriptor (`PublishesOnWeekends`,
`DaysAhead`, `MinSettledAfterDays` — a **floor**, not an override, so the global lever can
only widen). **`ProductSpecCurves` does NOT default to the current system date** when its
bounds are blank, whatever the vendor spec says — an unfiltered call returns all 10,551,909
rows. And **PSC reports decimal scales up to 18**, which is `double` round-trip noise, not
precision — `DECIMAL(28,12)` rounding it is correct and is not a reason to widen the scale.
Both endpoints have history from **2024-11-01**, two months before the shipped
`StartDate` of 2025-01-01; `Loaders:NUCORE:StartDateByEndpoint` (ships empty) picks it up.
⚠ **SPIP's `LocalTime` is wall-clock and REPEATS on a DST fall-back day** — 2026-11-01 has
1,900 rows and 75 collisions on the original key, so that unit failed every run from
2026-11-07 (the tables went live with the 2026-11-06 release). The key is now
`(LocalTime, BeginningUtc, Spi, Spif)`; `BeginningUtc` alone also collides, because on older
fall-back days the vendor maps local 00:00 and 01:00 to the same UTC. Migration:
`sql/NUCORE/hotfixes/2026-11-09_SpipKeyAddBeginningUtc.sql`, then 003, then the release.
A key verified without a DST day in the sample is not verified for a local-time column.

⚠ **Three endpoints added 2026-12-08 — `CurveScalars` (Merge), `RtHourlyPositions` and
`TradeBlotterView` (both Replace).** Their tables are **not in production yet**, and they ship
in the class-default `EnabledEndpoints`, so **run 001 → 002 → 003 before the release** (all 8
existing procs verified byte-identical to prod; see `docs/design/NUCORE.md` §6). Four traps:
- **`RtHourlyPositions` is CURRENT state with no system date.** Flow dates run 2025-07-01 →
  2030-02-28 and the far end moves as trades are booked. So the window runs to the vendor's latest flow
  date, probed per run (`ForwardHorizonFromVendor`), and a failed probe fails the endpoint.
  Its "key" collides in 375 groups that differ in `amount`/quantity/product, and fall-back
  repeats hour `0200`.
- **`TradeBlotterView` is current state too** (`ttlPnl`, `mktPrice`, status), so it is
  `AlwaysHot` and re-reads every trade date every run.
- **`tradeId` repeats** (73 ids, byte-identical copies), and **41 trades have weekend trade
  dates**, so `PublishesOnWeekends` must stay on.
- **Five nested properties of `TradeBlotterDto` are NOT stored**, because they were empty on
  all 9,914 rows. The generator's `ExcludedProperties` and the descriptor's
  `MustBeEmptyProperties` must list the same names (a test enforces it), and the reader fails
  a unit if one arrives populated. `pricing` reaches 4,941 chars, hence the generator's new
  `VARCHAR(MAX)` tier (> 2000).
A `$ref` that is not an integer enum now throws in the generator instead of becoming an INT.

NUCORE's `RunHour`/`RunDate` hot token now follows the run's slot, else its START time (it used to read
`DateTime.UtcNow` at enumeration, so a long run keyed later endpoints with the next hour).

**`NUCORE_Intraday` (2026-12-21)** is a SECOND loader in the NUCORE assembly. Every 10 min (`*/10 * * * *`) it
loads NuCore's current System Date (S) for the Power P&L Dashboard. See `docs/design/NUCORE.md` §8. Five traps:
- **It is its own loader name ON PURPOSE.** The dispatcher skips a slot while `DataLoader:<name>` is held, so a
  shared name would let intraday skip the daily `3 6 * * *` run. Its keys are recorded under `NUCORE_Intraday`
  and carry the run id, so they can never make the daily skip or settle a unit.
- **S is DETECTED, never computed.** A `pageSize=1` PositionSummary probe asks today (weekday), then earlier
  weekdays, at most 7. There is no Date-Roll on holidays, and there is no calendar. A failed or empty probe
  fails the run. P (the prior System Date) is re-read for 180 min after S is first seen (post-roll grace).
  Without it, Fridays stay frozen pre-roll.
- **Intraday yields.** It skips while `DataLoader:NUCORE` is held, and stops mid-run once it is. Both loaders
  write through a per-table app lock (`NUCORE:Write:<proc>`, transaction-owned, NUCORE db). The daily waits for
  it (≤ `WriteLockTimeoutSeconds`); intraday never does.
- **`NucoreDoubledReadGuard`** fails a PositionSummary day with > 20% exact-repeat rows (a mid-roll read)
  before writing. It is on in BOTH loaders.
- **Watchdog and e-mail are tuned for a 10-min cadence.** Watchdog: `GapFromLastSuccess` +
  `ReportFailedRuns: false` (one OVERDUE per outage, no per-run FAILED findings). E-mail: a streak rule
  (alert after 3 failed runs, 6-h reminder, recovery notice). Status for readers is
  `core.vw_NucoreIntradayStatus` (DataLoaderPlatform).

See `docs/apis/NUCORE.md` and `docs/design/NUCORE.md`.

EIA (U.S. Energy Information Administration API v2, 95 series × 154 frequency axes, `arm`
schema, DB **`EIAv2`**) is the only loader whose **scope lives in the database rather than
in config** — `arm.Series` / `arm.SeriesFrequency` / `arm.SeriesDataType` say what to
request, read through stored procs so no query is compiled into the binary — and the only
one that lands 95 structurally different datasets in **one generic table**,
`arm.SeriesData`, as canonical JSON plus two hashes. Its read path is live-verified end to
end (10,002 rows across all 8 frequencies); its SQL has **never been deployed**.
🔒 **`dbo.SeriesData` in the SAME database is the live incumbent with ~94M rows and an
identical column list**, so every statement in `sql/EIA/*` is `arm.`-qualified and a test
asserts that `999` drops nothing else; the three `arm` catalog tables are INPUT and are
neither created by `001` nor dropped by `999`. Six behaviours are silent if you get them
wrong. **`FacetKey`/`DataHash` are NOT a free choice** — they are the non-randomised .NET
*Framework* `String.GetHashCode` over the canonical JSON, recovered from the incumbent and
verified 20,000/20,000; .NET 8 randomises `GetHashCode` per process, so calling it would
re-key every row every run and append ~90M rows instead of updating. A **`local-hourly`
`start`/`end` without a two-digit `±HH` zone suffix answers HTTP 500**, not 400 — it looks
transient and gets retried forever (`Z` and `-0400` also 500; a raw `+` decodes to a space
and 500s, which is why bounds render `-00`). An **`offset` past the end returns 200 with
ZERO rows while still carrying the `"incomplete return"` warning**, so that warning is not
a "there is more" signal and the stop condition must be an empty page. **404 has an EMPTY
body** and means the catalog has drifted from the API. **`response.total` is a string and
`warnings` sits at the ROOT**, outside `response`. And the vendor **changed its JSON value
types from numbers to strings between 2022 and 2024**, which forked the incumbent into
duplicate rows under two FacetKeys (`international` 1949: API 49 rows, `dbo` 98) — the
loader normalises numeric strings so a future flip re-keys nothing, which is also what the
request specifies.

⚠ **Two faults from the first full run, fixed 2026-10-16 — both pointed at the wrong
thing.** (1) **`HttpClient.Timeout` bounds a RETRIED operation, not one attempt.** A Polly
policy from `AddPolicyHandler` runs *inside* it, so `HttpTimeoutSeconds=120` with
`RetryCount=4` gave all five attempts 120s between them; against `electricity/rto/*`,
whose gateway 504s at ~60s, attempt 2 blew the budget and the error surfaced as a CLIENT
timeout, hiding the vendor's 504. The budget now lives in the policy per attempt
(`retry.WrapAsync(timeout)`) with `client.Timeout = InfiniteTimeSpan`, and
`TimeoutRejectedException` is in the retry predicate. ⚠ The budgets are coupled —
`(RetryCount+1) × HttpTimeoutSeconds` + backoff must stay under
`WorkUnitTimeoutSeconds`; a test asserts it, and that test caught `EiaSettings` inheriting
the base 300s default while appsettings shipped 3600. (2) **EIA's `offset` paging hits a CLIFF.**
A controlled run (idle API, no cached URLs, 136 cold requests) found offsets of 0 / 15,000
/ 100,000 all failing **0%** with no latency penalty between them, and offset 400,000
failing **100% (4/4 HTTP 503)** — so the old `daily: 365` window (704,880 rows, 141 pages,
offset 700,000) could never finish. `WindowSteps` are now sized from measured density to
~25,000 rows/window (`daily: 12`, `hourly: 48`, `annual: 5`, …), capping offset at 20,000,
with `WindowStepsBySeries` for outliers (`international` annual is 55,711 rows/YEAR) and
`MaxRowsPerWindow` as an automatic backstop that **splits a too-big range in half and
recurses** rather than paging deeper.
⚠ **Do NOT throttle this loader to fix 503s.** The same run ruled out every other
variable: concurrency 1/2/4 over 72 requests → 0 failures (and c=4 is ~4× the throughput
of c=1), `sort` on/off over 36 → 0, cheap-vs-heavy endpoint at concurrency 8 over 24 → 0.
⚠ **api-umbrella caches successful responses** (cold ≈7–13s, same URL again ≈0.2s), which
invalidated an earlier version of this very finding — benchmark with unique URLs and check
`X-Cache`. Latency also wanders 7.5–14.4s run to run with zero failures, so a slow cell is
not a failing one.
⚠ **That burst experiment does NOT clear the loader for sustained load.** A real
multi-hour backfill degraded ~20× (321 → 13 units per 30 min, avg unit 22s → 250s) with
**zero failures** — errors shifting from 503 to mostly 504/502 — so the only symptom was a
log full of retries. The backfill is resumable at zero cost (settled units skip before any
request), so the response to degradation is **stop and resume off-peak**, not grind.
⚠ **Window sizing is not a free knob once data exists** — it is baked into settled resume
keys. `daily: 12` and `hourly: 48` are FROZEN (9.7M and 24.1M rows settled under them).
The sparse frequencies were widened 2026-10-16 (`monthly` 6→60, `annual` 5→25,
`quarterly` 12→40, cutting ~4,550 of 12,755 units) because sizing each frequency for its
DENSEST member made 4,398 monthly units across 49 tiny series; that is safe only because
`MaxRowsPerWindow` subdivision now handles the dense outliers.
⚠⚠ **MOST OF THE 2026-10-16 PERFORMANCE FINDINGS WERE MEASURED DURING AN EIA OUTAGE AND
ARE RETRACTED.** `electricity/rto/*` spent hours returning 502/503/504; once it recovered,
**56 consecutive requests succeeded across every shape** at 2–9s medians. Retracted: the
"offset cliff" (400,000 and 700,000 now answer in 6–9s), "1-hour windows are more
reliable" (7/8 vs 6/8 — noise), and "faceting reduces backend cost" (48 interleaved
requests, all six shapes 100% at 2.1–2.5s — **faceting is NOT implemented**). Unproven:
"sustained load degrades throughput 20×". Still valid: the per-attempt timeout bug (a code
defect), api-umbrella caching, and the facet cross-product combinatorics (structural).
**Before attributing anything to request shape, prove the endpoint is healthy** — a
handful of plain requests costs seconds. Interleave test cells rather than running blocks,
and use unique URLs so the cache cannot flatter the result.
**The incremental run** re-attempts failed units, re-fetches every HOT window (fresh
`;run=<UTC date>` token), and skips everything settled before any request — measured
**186 hot units ≈ 1.4h/day**. ⚠ Widening the sparse windows (§4.1) made the hot tail as
wide as the window: the FINAL tile of every axis ends in the future and never settles, so
each annual series was re-reading **25 years daily** for the current year.
`NarrowHotWindowReads` (default on) starts a hot read at
`max(WindowStart, min(today − SettledAfterDays, currentPeriod − RevisionLookbackPeriods))`. ⚠ The key is built from `WindowStart`, NEVER
`ReadStart`, so narrowing changes no identity and re-downloads nothing. It narrows only a
window that has **completed at least once before** (`EiaLoadHistory`, one read of
`core.LoadLog` per run, empty-on-failure so it disables itself rather than guessing) —
narrowing a never-fully-read window would skip its older half today, again tomorrow under
a fresh token, and it would settle having never loaded it.
⚠⚠ **`SettledAfterDays` counts from a period's START, not its publication** — EIA
publishes monthly data 2–3 months late, so until 2026-11-10 the narrowed read
(`today − 45d`) never re-asked for a month published after that, and 38 of 47 monthly
series sat a month behind with every run green (`poe2` 2026-08 missing, 2026-07 at
285/390). `RevisionLookbackPeriods` (`monthly 24`, `quarterly 8`, `annual 3`) now
widens BOTH the narrowed read start and the settle rule; frequencies without an entry
are unchanged.
⚠ `WindowSteps` and `MaxBackfillDaysByFrequency` are COUPLED — 1-hour tiles over the full
2019-onward hourly axis would be 70,080 units — and a test fails if a window is narrowed
past ~5,000 implied units without a matching cap. `MaxBackfillDaysByFrequency` ships
EMPTY: it ABANDONS history rather than deferring it, and a 7-day hourly cap briefly added
on 2026-10-16 (and reverted the same day) would have discarded ten months. When used, it
filters the FIXED tiling grid and never moves its origin — moving it would shift every
settled key daily.
`Loaders:EIA:ExcludedFrequencies` ships excluding **`local-hourly`** — same instants as
`hourly`, relabelled to each respondent's local offset, 27.7M rows / ~29% of the backfill
(operator decision 2026-10-16). It is an operational lever; the architectural one is
`arm.SeriesFrequency.Enabled` + a predicate in the proc, which needs the column populated
(NULL on all 371 rows).
Note also `arm.SeriesFrequency.Enabled` and
`arm.SeriesDataType.Enabled` are **NULL on every row**, so adding an `Enabled = 1` filter
to those procs would load nothing, and `arm.SeriesDataType`'s audit column is
**`ModifedAtUtc`** (sic), not the `ConduitLastUpdate` the `dbo` twin uses.
See `docs/apis/EIA.md` and `docs/design/EIA.md`.

**CWG is only HALF build-only** — it is not in `Platform:EnabledLoaders`, so it never runs on a
schedule, but its **pre-reshape SQL is deployed and carries ~1.91M manually-loaded rows**. Treat
it as a live database for anything destructive. See the CWG paragraph below.

**AGSI is NOT build-only any more** — its SQL is deployed to `ARMH-OPSDB01`/`AGSI` and it has been
running daily since ~2026-08-18. Three vendor behaviours are silent if you get them wrong, all
live-verified 2026-09-28: `?country=eu` and `?country=ne` return the **same two-element body**
(`total:2`, `data[0]`=eu, `data[1]`=ne) regardless of which aggregate you ask for, so **every
`data[]` element must be attributed by its OWN `code`** — stamping the requesting unit's
`EntityId` on all of them collapses them onto one `(EntityId, GasDayStart)` merge key and the
de-dup silently keeps the wrong one (this stored the Non-EU aggregate as EU for 61 days); an
**unpublished or future `date` is silently clamped** to the latest available gas day rather than
answering empty, so a record whose `gasDayStart` ≠ the request date must be dropped or it
overwrites the previous day's row; and a **missing/invalid API key answers HTTP 200** with
`{"error":"access denied", "total":0, "data":[]}`, shaped exactly like an empty day, so `error`
must be read before any no-data tolerance. That same `error` channel also carries transient
vendor faults (~0.7% of requests), and 🔒 **AGSI echoes the secret `x-key` back in the error
body's `message` field** (`"API key: <the key>"`) — so `message` must NEVER be logged, quoted
or re-thrown, and anything else quoted out of a response body must be redacted. Note also that
`/api/about` returns only the 22 real country codes — `eu`, `ne` and `RS` are **hand-inserted**
into `arm.GasStorageEntity` (`FileLogId IS NULL`) and sit outside the discovery contract.
See `docs/apis/AGSI.md` §2 Behaviours 1, 2, 2a, 6, 7.

ICE (21 file feeds, `arm` schema, DB `ICE`) enforces a **hard 30 requests/min account-wide**, and
`downloads.ice.com` answers **HTTP 200 for everything** — real data, a missing file and expired
auth alike — so outcome is read from the body, never the status code. Feeds 19-21 pull the
**`Settlement_Reports/Environmentals` XLSX set**, a different directory from the `_CSV` `.dat`
tree and a separate publication that lands in its own tables (`arm.PhysEnvFutures`,
`arm.PhysEnvOptions`); nothing de-duplicates across the two. `icecleared_physenv` and
`ngxphysical_env` share `arm.PhysEnvFutures`, told apart by **`SourceSystem`** — loader-derived
like `SourcePath`, but REQUIRED and the 2nd PK column. Four things are silent if you get them
wrong: `Strip` must stay `VARCHAR` because the two feeds sharing that table disagree about it
(ICE publishes `Apr27`/`23 Sep 26`/spreads, NGX publishes `9/1/2026`); `STRIKE` is blank on
**every** futures row and Excel **omits the cell entirely**, so a document-order read shifts every
later column; the sheets store numbers as doubles, so they carry round-trip noise
(`78.01000000000001`) and exponent forms (`-1E-05`) the `.dat` twins never show; and the read path
for these three feeds is **verified against real files but never downloaded by the loader** — the
URL template and the entitlement are unexercised. Its SQL has never been deployed.
See `docs/apis/ICE.md` §4A.

⚠ **ICE ships `HotKeyStrategy=LastModified` (2026-11-10): a hot date is keyed on its
file's `Last-Modified`, read by a `HEAD`** (`:lm={yyyyMMddHHmmss}`, `:lm=none` when no
file, `:lm=unknown:run={RunId}` when the `HEAD` failed). The old UTC `RunDate` key let
the 15:03 run record today's not-yet-published file as done with 0 rows, so nothing
re-asked until 00:00 UTC — files ICE published at ~16:05 Central loaded at 18:33. And
the file cache served any cached copy regardless of age, so a re-published file
(ICE replaced the 09-30 gas file on 10-08) was never re-downloaded; cached files now
carry a `.version` sidecar that must match. Ordinary runs `HEAD` only
`[today−3, today]` (`VersionCheckDaysBack`); a run for a slot (else starting) in a **Central** hour in
`FullVersionCheckHoursCentral` (`[21]`, the 21:30 run) checks all 30 days — a `HEAD`
costs one of the 30/min requests, and 651 of them take ~26 min. Three facts are silent
if you get them wrong: `Last-Modified` says **GMT but is Eastern** (an opaque token
only); `If-Modified-Since` is **ignored** (no conditional GET); and the loader's account
**cannot list a directory** ("No Files Available"), so there is no one-call alternative.
The hour list's class default is EMPTY because the config binder APPENDS to a
pre-populated list. See `docs/apis/ICE.md` §2b and `docs/design/ICE.md` §3.2.

ICE has a **22nd feed, `PromptDateCharge` (2026-12-15)**. It is ICE Clear Europe's
PUBLIC, undated `prompt_date_charge.csv` on `www.ice.com`, so it needs no SSO and has no
rate limit. It is deliberately NOT in `IceDescriptors.All`: it has its own pipeline
(`IcePromptDateCharge.cs`), and `EnabledFeeds` still switches it. It loads **at most
once per Central day**: its key `ice:PromptDateCharge:{date}` is stable for the day, so
the first successful run loads it and the other ~11 runs skip it. Each load stamps
`ReportDate` (the Central date) and REPLACES only that date in `arm.PromptDateCharge`,
which has no PK. Its `Effective Date` is **day first** in the file and is stored as a
real `DATE` (UK in, US out). Its objects ship in
`sql/ICE/hotfixes/2026-12-15_AddPromptDateCharge.sql`, which **must run before the
release**: the shipped config enables the feed. See `docs/apis/ICE.md` §4B.

Criterion is the only loader with a **relational (PostgreSQL) source**. Its read path is verified
against live production.

**Criterion is NOT build-only any more** — its SQL is deployed and it runs against a live database
with enough data that `arm.Financial_SeriesData` can no longer be scanned in 30 seconds. That table
is by far the largest in the repo (~110M rows for a 30-day window), and it produced a trap worth
remembering: **a post-load validator's timeout is silent and total**. `arm.usp_ValidateLoad`'s
`OrphanSeriesData` check scanned it unbounded, expired at `SqlCommand`'s 30-second default
(`SqlException` -2), and because the validator swallows its own failures by design, the abort took
**every other check in the proc** down with it while the run still reported success (observed
2026-10-02). Two rules came out of it: **every check in `usp_ValidateLoad` must be bounded**
(the orphan check now scopes on `ModifiedAtUtc` via `@OrphanLookbackHours`, default 48h, backed by
`IX_ARM_Financial_SeriesData_ModifiedAtUtc`), and deliberately expensive full-history work lives in
**`arm.usp_ValidateIntegrity`** — which nothing calls per run and which is meant for a scheduled or
on-demand sweep. `CriterionValidationTests` enforces both, and the bounding guard carries its own
two-sided self-test so it cannot rot into passing on anything. Note every OTHER loader's validator
still uses the 30s default; Criterion is simply the first whose tables outgrew it.

Genscape (oil fundamentals, DB `Genscape`) is verified against the live API end to end; its SQL
has never been deployed. Three of its behaviours are silent if you get them wrong: `endDate` is
**exclusive**, responses are **capped at 5,000 rows** with no indication (oldest dropped), and the
crude-storage endpoint's `week` is a week-of-**month**, so the loader derives `Year`/`Week` from
`ReportDate` in C# — never with `DATEPART` in SQL, because `Week` is in the primary key and
`DATEPART(week, …)` follows the session's `DATEFIRST`. See `docs/apis/Genscape.md`.

EOX's read path is verified end to end against the live FTP drop (25 files, 2011-2026, parsed
through the real reader); its SQL has never been deployed.

CME is the only loader whose source is a **fixed-width report**, and the only one whose SFTP
server rejects absolute paths (`/dir` fails, `./dir` works). Its read path is verified against
16 live bulletins (757,360 rows, 8 feeds); its SQL has never been deployed. BALMO/day-label
futures rows are **deliberately not loaded** — see `sql/CME/001` for why and what it costs.

NGX (ICE NGX clearing, DB `NGX`) is the only loader whose target database **already holds live
incumbent tables** (`dbo.IndexPrice`, `dbo.StripTradingSummary`, still written by Conduit today);
the new `arm.*` tables shadow them, and the loader reads `dbo.[Index]` but never writes `dbo`.
Its read path is verified live end to end; its SQL has never been deployed. Four behaviours are
silent if you get them wrong: auth is **HTTP Basic**, not the documented `/api/v2` bearer token
(which these `.xml` paths ignore, answering 302 to ICE SSO — so redirects must never be
followed); at most **10 `indexId` params** per request, and **one unentitled id returns 403 for
the whole batch**; the index response **truncates at 50 rows** unless `pageSize` is sent, and the
paging param is `page` (`pageNumber` and `size` are silently ignored); and every timestamp must
be converted from the vendor's Mountain offset to **US Central**, which matters doubly because
`TradeDateTime` is in the primary key. Amounts also carry thousands separators (`313,100`).
See `docs/apis/NGX.md`.

Marex (Neon crude market, DB `Marex`) is the only loader whose source **pushes rather than
answers**, and the only one built on a **vendor SDK** — three .NET Framework 4.6.1 assemblies
vendored in `lib/neon` (not on any NuGet feed). They run fine in-process on .NET 8; the vendor's
own integration note says to build a separate net48 connector, and that is **not** necessary —
see `lib/neon/README.md`. There is no request that fetches data: the client authenticates
(Auth0 password grant), opens a SignalR websocket, and the gateway pushes one opening snapshot of
every entity. So a run is connect once → capture → merge five tables → disconnect; the live
`*Update` delta stream is deliberately not consumed, because that would need a resident process
and this platform runs loaders as batch jobs under an overlap lock. Its read path is verified
live end to end; its SQL has never been deployed. Four behaviours are silent if you get them
wrong, and three of them contradict the vendor's own note: `NeonApiConfig.Name` is the SignalR
**hub name** (`Gateway.Crude`, supplied by the SDK when null) and NOT a client label — a wrong
value makes the gateway answer the negotiate with **HTTP 500** while the SDK retries every 5s
forever and the status sits on `Connecting`; handlers must be attached **before** `Connect` and
the run must wait on the **snapshots**, not on `ConnectionStatus == Connected`, which is reached
*after* they arrive; `PasswordConnectionData` **does** carry `Domain` and `ClientId` (the note
says it does not), so `GetToken` works and hand-rolling the Auth0 call is unnecessary; and
`ClosingPriceDto.Time`/`.PreviousTime` are **non-nullable**, so "no value" arrives as
`0001-01-01`, which `DATETIME2` stores silently. `ExchangeDate`/`TradeDate` exist in no DTO —
they come only from the separate `ExchangeDateSnapshot` event and lead both fact tables' primary
keys. Also note `MarketState` lives in `SignalRClient.Contracts`, not `Common.Core.Enums`.
See `docs/apis/Marex.md`.

OilX (Energy Aspects' OilX line, 8 CSV feeds, `arm` schema, DB `OilX`) is the only loader whose
API returns a **manifest of presigned S3 URLs** rather than data, and the only one where each
daily file is a **full snapshot of all history** — one day is ~2.07M rows across the eight feeds
(CargoTracking alone is 208 MB / 396,866 rows), so a 31-day window is ~64M rows and ~6.5 GB and
everything streams and merges in 20,000-row batches. Its read path is verified live end to end
(all 8 feeds, 2.46M real rows, zero dropped, every RowId unique); its SQL has never been deployed.
Five behaviours are silent if you get them wrong: those presigned URLs **expire in 5 hours**, so
the manifest is fetched per day at the moment that day runs and never once up front; **an empty
day and a bad feed name are BOTH HTTP 422**, told apart only by the message prefix (`No data for
files` = legitimate empty read, `Unavailable files` = fail loudly), so neither blanket reading is
safe; a **multi-feed manifest request answers 200 and silently omits** any feed that published
nothing, which is why the loader asks for **one feed per request**; a day now publishes **up to
four snapshots per feed, all carrying the same in-file `RunDate`**, so they collide on
`(RunDate, RowId)` and must merge in ascending `uploaded_at` order for the newest value to win
(the count is NOT historic — 8 files/day before mid-2026, 17 now); and 🔒 the **`api_key` travels
in the QUERY STRING**, unlike every other HTTP loader here, so the client has `RemoveAllLoggers()`
and nothing derived from a URL reaches a log unredacted. `RowId` is a deterministic UUIDv5 over
each feed's business key — never random, or the merge would become an append of ~2M rows a run —
and **Flow's two usually-empty sub-country columns are load-bearing in that key**: dropping them
collapses 28,887 of its 232,311 rows. Unlike ICE/Genscape/EvolutionMarkets it ships
`SettledAfterDays = 1`, because a published OilX day is immutable and all-hot would re-download
~6.5 GB per run for data that cannot change. See `docs/apis/OilX.md` §2 and `docs/design/OilX.md`.

Hyperion (SynMax Hyperion API v3, 10 endpoints, `arm` schema, DB **`Hyperion`**) replaces the
legacy `etl-tools\Hyperion_API` (tasks `\ETL Tools\Hyperion_API` and `… Hourly` on
`ARMH-OPSDB01`, still live). Its arm SQL (001–003) IS deployed on `ARMH-OPSDB01` (test rows only,
2026-12-03), so a schema change there needs a hotfix — 001/002 are creation-guarded. 🔒 `dbo` next door holds
~84M live rows in tables with **identical names**, so `999` must drop arm objects only. arm is
**denormalised**: where dbo stores an id into the legacy `dims.*` lookups (`CountyId`), arm
stores the name under the column the view already exposes (`County`), so the re-pointed views
are a plain SELECT. arm never touches `dims`; only `cutover/01` reads it, to translate history.
Everything under `sql/Hyperion/` and `HyperionColumns.Generated.cs`
is **GENERATED** by `scripts\Generate-HyperionArmSchema.ps1` from the live catalog; never
hand-edit it. The legacy loader was silently losing most data, and four vendor behaviours are
silent if you get them wrong (all live-verified 2026-12-02):
- **Data publishes days to months late.** The legacy loader asked for yesterday once, so ~98% of
  requests returned 0 rows and were never re-asked. FracCrews also lost every row since 2026-05
  to an INNER JOIN on the now-NULL `service_company`. Every endpoint now re-reads a correction
  window, and a NULL dimension is kept as a NULL name.
- **`pagination.total_count` is only true on the first page.** At `start=20000` it said `1`.
- **A malformed body answers 200** with `"pagination": {}`, which looks like an empty day.
- **ShortTermForecast serves only the latest vintage** for every forecast month. The loader keeps
  dbo's semantics (a month takes vintages dated before its 16th; later ones are next month's,
  published early), and stops after page 1 once arm holds the vintage's `total_count` rows.
- **That 200 `"pagination": {}` empty body also arrives at random for a page that HAS rows**
  (2026-12-03), so the reader retries an empty page past the first rather than failing it.
- **Field types drifted from dbo's INT** (2026-12-03): `rigs.wellpad_id` is now `'C14924'`-style
  and `productionbywell.*_daily` is fractional. Each is why the legacy CAST stopped that table.
  arm widens them via the generator's `TypeOverride` (widening only).

See `docs/apis/Hyperion.md` and `docs/design/Hyperion.md`.

FileDownloader (port of `etl-tools/FileDownloader`, ConnectionString **`Mako`**, `download` schema) is
a **fetcher**. Its product is files on the AssetRisk shares; `download.FileDownloader_File` is only
a manifest. It is **build-only until the cutover** in `docs/runbooks/filedownloader.md`, and the
four legacy `\ETL Tools\FileDownloader *` tasks still run until then. Its Link mode drains
the legacy queue views and **stamps the legacy tables** (`download.*`, `vendor.ERCOT_Documents_Info`,
`vendor.GasQuest_Gulf_South_Document_Info`), so running it locally against `ARMH-OPSDB01` is a PROD write.
The sync proc and the stamp proc are both writes. Five traps:
- **The legacy GitLab source is not what runs.** Task Scheduler is the truth: Link and SFTP
  are live, FTP has been disabled since 2026-07, and Click fails daily (not ported).
- **Platts History goes back to 2005, but the legacy app started at 2014.** `WildcardFilters`
  keeps that floor. Without it, about 40 GB of never-held files land on the share.
- **NW Natural's missing document is an HTTP 404** whose body says "Document Not Found". Body
  markers count on error statuses too, or the unit fails every hour.
- **Link keys are per run**, because the queue decides what is pending. **Listing keys are
  permanent**, on the DESTINATION name, so changing `LocalFileName` re-keys and re-fetches
  the history.
- 🔒 **Secrets are `core.Param` only**, including the Wells Fargo key TEXT and Quantum's URL
  token (`{{secret:QuantumToken}}` in `BaseURL`, resolved at fetch time). Disabled sources
  keep empty credentials, because a `SEE_DB` with no row fails the whole loader at startup.
See `docs/apis/FileDownloader.md` and `docs/design/FileDownloader.md`.

CWG (20 endpoints, `arm` schema, DB `CWG`) was **reshaped on 2026-10-05 so every arm fact mirrors
its incumbent `dbo` twin** by name, primary key and column name/type — arm is now a drop-in for
dbo. Facts lost `FileLogId`/`DateCreated` and gained `RecordHash CHAR(32)`, an MD5 over the
non-key value columns computed **only in the merge proc**; the MERGE updates solely when the hash
differs, so `ModifiedAtUtc` tracks real change and **a no-op re-merge reports
`RecordsProcessed = 0`** (correct, not a bug). `arm.FileLog` survives as the per-request run/status
log. Five things are silent if you get them wrong. The forecast key is re-derived as
`ForecastDate` = the INIT date and `UTCHourEnding` = valid day + hour label **+ the file's own zone
offset**, read from the Shape C/D matrix header: `Date (EST)` → **+4h** (northamerica),
`Date (UTC)` → **+0h** (europe). Each offset is a **FIXED per-zone constant, never a time-zone
lookup**, because DST would give 23 hours on spring-forward and a *duplicate* hour on fall-back that
collides on the PK; an unrecognised zone is **refused** rather than guessed. (Until 2026-10-12 the
+4h was hardcoded and the header matched the literal `Date (EST)`, so **every europe wind file
parsed to ZERO rows on an HTTP 200** — see the wind paragraph below.) `ForecastLabel`/`HourLabel`
are kept alongside so the un-shifted values stay recoverable — and they hold the file's *own* label
(`12:00 AM` NA, `00:00` europe), since `CwgHours` now indexes both clock formats; both are arm-only
columns that `dbo` lacks. Since `(ForecastLabel, HourLabel) → UTCHourEnding` is a bijection no
forecast run is lost. Four
dimensions no longer have a column and are handled by **narrowing the read, never by colliding**:
CityForecast/CityObservation/Station are flagged `RegionMergedTarget`, meaning every geography in
`Geographies` **merges into the one table** exactly as the incumbent `dbo` tables do — safe because
all three key on the station and CWG station identifiers are globally unique (verified 2026-10-12:
`dbo.Station` = 891 rows / 891 distinct `Identifier` across 51 countries, and `dbo.CityForecast`
has carried US 19.47M alongside France 1.47M / Italy 1.40M / UK 1.22M under that key for years).
⚠ **Units are per-geography and nothing on the row records them**: CityForecast is fetched °F for
`northamerica` and °C for `europe` (`RegionUnits`), which is what `dbo.CityForecast` stores too
(US mean 65.6 °F vs Norway 8.8 °C); CityObservation is °F for both. Join `arm.Station.Country` to
resolve the unit. *(Until 2026-10-12 the provider instead **threw** when a second geography
survived, on the belief the rows would collide on the PK — they cannot, and that guard was what
kept Europe out of the load.)* WindTotalCapacityMW/Pct
write the **Current block only**; DailyNormal/WindHourly drop NW+SW; SolarHourly keeps 2 of 14
regions — and for those last two the descriptor holds `WideRegionColumns` (full in-file
VALIDATION set, unknown column still fatal) separately from `TargetRegionColumns` (the narrower
WRITE set). Shape B is **no longer an unpivot** — its three targets are wide, so a `"NULL"` cell
is a NULL column on a kept row rather than a dropped record. `StateDegreeDayObservation` is a
**19th endpoint added and live-verified 2026-10-05** (`northamerica_state_wdd_observations_{date}.csv`
— its OWN filename, *not* the `{subregion}` wdd family; 48 rows, one `DATES` = the filename date,
**no `END.` footer** unlike its siblings).
`CityForecast16To30` is a **20th endpoint, added 2026-12-08**. It reads
`city16-30dfcst_{region}_{date}_{units}.csv`, with days +15…+29 and the same layout and units
rule as CityForecast. It lands in its OWN `arm.CityForecast16To30` table, which has no dbo twin,
and its HDD/CDD are fractional. Its objects ship in `sql/CWG/hotfixes/2026-12-08_AddCityForecast16To30.sql`.
See `docs/apis/CWG.md` §19–§20 and the 2026-10-05 addendum at the top of `docs/design/CWG.md`.

**CWG's SQL IS deployed — corrected 2026-10-06** (earlier notes here claimed it never had been;
that was wrong, verified against the live catalog). `ARMH-OPSDB01`/`CWG` holds the **pre-reshape**
`arm` schema with **~1.91M loaded rows** (CityForecast 600,030; SolarHourly 498,213;
WindForecastSubRegion 232,560; …), 18 TVP types, 19 procs and 3,088 `arm.FileLog` rows. CWG is
still **not** in `Platform:EnabledLoaders` on either side, so nothing loads it on a schedule —
the data came from manual runs. The reshape therefore needs a **tear-down first**: 001/002 are
creation-guarded (`IF OBJECT_ID … IS NULL` / `IF TYPE_ID … IS NULL`), so re-running them over the
old objects is a silent no-op. `sql/CWG/999_DropCwgObjects.sql` does it in dependency order
(procs → types → facts), keeping `FileLog`/`Endpoint`/`Status`/`Region` since their shapes did not
change and 001's seed MERGEs top them up. 🔒 That script is the single most dangerous file in the
repo: the same database's `dbo` schema holds the live incumbent dataset (~95M rows) in tables with
**identical names** (`dbo.CityForecast` vs `arm.CityForecast`), so every statement is explicitly
`arm.`-qualified and must stay that way.

## Failure notifications and the watchdog

Two mechanisms, because neither covers every failure class alone. **In-process**
(`DataLoader.Core/Notifications/`) emails at the end of a run when any loader
failed, when the process throws, or when the load-log sweeper closed rows an
EARLIER run left open. **The watchdog** (`DataLoader.Host.exe --watchdog`, its own
hourly `\DLP\Watchdog` task) reports loaders that have not run inside their
configured `MaxGapHours`, run rows still open after `StuckAfterHours`, recent
`Success = 0` runs, misconfigured loaders, and anything it could not check.
In-process code cannot report its own death; the watchdog cannot report the box
being down. Both are configured under `Platform:Notifications` / `Platform:Watchdog`.

Six things are silent if you get them wrong:

- 🔒 **Email leaves the box; logs do not.** All vendor error text goes through
  `ErrorTextRedactor` first — AGSI echoes your `x-key` back in its error body, OilX
  puts `api_key` in the query string, and IIR/NUCORE use JWT bearer tokens. Its rule:
  a keyword that is also an English word (`key`, `token`) counts as a credential only
  in `name=value` or `"name":` form; one that is never English (`api_key`, `password`)
  counts in either. `FailureNotifier` redacts the finished message again as a backstop.
- ⚠ **`core.LoaderRun_Summary.StartTime` is CENTRAL, `core.LoaderRun.StartedAtUtc`
  is UTC.** Production's `usp_CompleteLoaderRun` converts before storing. Mixing them
  reports every loader ~5h overdue; `WatchdogEvaluator` takes `nowCentral` and a test
  pins it.
- ⚠ **The relay accepts NO credentials.** `armenergy-com.mail.protection.outlook.com`
  is Exchange Online's inbound MX connector — an `EHLO` probe advertises STARTTLS and
  no `AUTH` verb. `NotificationSettings` rejects `SmtpUsername`/`SmtpPassword` outright
  so nobody "fixes" it later with a real password. Recipients must be internal
  `@armenergy.com`; direct send relay-denies external addresses.
- ⚠ **A bad notification config must never stop the loaders.** `BuildServiceProvider`
  catches validation failure and degrades to `NullNotificationSender` with a loud log
  line, because an uncaught throw there aborts before `host.RunAsync()` and would mean
  zero loaders ran because of a typo in a side channel.
- ⚠ **The watchdog exits 0 when it finds overdue loaders** — that is the job working.
  It exits 1 only when it could not read history or could not deliver a finding,
  because an undelivered alert looks exactly like all-clear. A failure in a secondary
  query degrades that signal and reports it rather than discarding the whole pass.
- ⚠ **A loader absent from `Platform:Watchdog:Loaders` is never reported**, so
  build-only loaders run by hand once do not alert forever. The flip side: a
  misconfigured entry (`MaxGapHours` missing or ≤ 0) IS reported, and an empty
  `Loaders` section reports itself — a watchdog monitoring nothing otherwise looks
  exactly like a healthy platform.

`core.LoaderRun_Summary` is a **table** in production (written by prod's
`usp_CompleteLoaderRun`), not a view, and prod's `core.LoaderRun` has a 6th column
`LoaderRunId` the repo DDL does not create. The watchdog depends on both, and
`sql/Core/` has drifted from them — a clean deploy to a fresh server would not
produce a database it can read. Nothing sweeps `core.LoaderRun` either (the
`AbandonStaleLoadLogs` sweeper closes `core.LoadLog` rows only), so orphaned run
rows accumulate forever; the watchdog's stuck-run query is bounded by
`StuckLookbackDays` and this host for that reason.

**The watchdog persists its findings (added 2026-11-12, for the DBA Agent).** Each pass
records itself in `core.WatchdogPass` (one row per pass; `MAX(StartedAtUtc)` is the
heartbeat the off-box check reads) and its findings in `core.WatchdogFinding` (one row
per finding from first detection to resolution, read through
`core.vw_WatchdogFinding_Open`), via `core.usp_RecordWatchdogPass` — `sql/Core/007`.
It is an ADDITIONAL sink fed from the same `WatchdogReport`: detection, email and exit
codes are unchanged, persistence runs **before** the email (bounded by
`PersistTimeoutSeconds`) so a failure adds one line, `Findings were NOT persisted: …`,
and `Platform:Watchdog:PersistFindings=false` turns it off without a redeploy. Detection
only — ack/notification state belongs to the DBA Agent. Four rules are silent if you get
them wrong:
- ⚠ **A degraded check never resolves anything.** A finding closes only if its signal is
  in `SignalsChecked`; each stable degraded code blinds specific signals
  (`WatchdogDegradedCodes.SignalsBlindedBy`). `NO_LOADERS_CONFIGURED` must blind OVERDUE
  and MISCONFIGURED, or an empty `Loaders` section would close every open OVERDUE as
  fixed; a `HISTORY_QUERY` failure checks nothing and is recorded as a `Failed` pass that
  closes nothing.
- ⚠ **Ageing out is not being fixed.** A STUCK run still open in `core.LoaderRun`, or a
  FAILED run with no confirmed recovery, closes as `AgedOutUnresolved`, never
  `NotDetected`. FAILED's verdict reuses `WatchdogFailureResolver` without the window
  (passed as `@ResolvedHints`) so resolution is never re-implemented in T-SQL; if that
  read fails, FAILED is treated as degraded for the pass (`DEGRADED|FAILURE_RESOLUTION`).
- ⚠ **A self-healed failure stays in the 2h window for ~2 passes**, so a suppressed row is
  inserted already resolved only if NO row with its key exists, and one arriving for an
  OPEN key closes that row as `SelfHealed` — otherwise trend history double-counts.
- ⚠ **`HoursSinceLastRun` is `+∞` for a never-run loader** and `System.Text.Json` throws on
  it; `DetailJson` writes it as `null` with `neverRun: true`.
The proc uses table variables, not `#temp` tables, because this database's collation
(`Latin1_General_CI_AS_KS_WS`) differs from the server's. Deploy order is **SQL first,
then the release**, and the deploy's own `--watchdog` smoke test records a real pass.
Its closure rules are tested by `sql/Core/tests/007_WatchdogFindings.Tests.sql`
(rollback-only, single transaction — still a write, so DEV only). See
`docs/runbooks/watchdog-findings.md`.

**`DATA_VOLUME` (added 2026-11-20, OFF by default, `sql/Core/008`)** flags a loader-day that
succeeded but wrote unusually few or many rows. `WatchdogVolumeEvaluator` compares the day
with the same-weekday median: Zero/Low are Warning, below `LowPercent`%; High is Info, above
`HighMultiple`×. Findings are keyed `DATA_VOLUME|<Loader>|<yyyy-MM-dd>` (Central) and are
persisted only unless `Notify=true`. With `Enabled=false` and nothing open, a pass is
byte-for-byte unchanged; it is deliberately absent from `WatchdogSignals.All`. Four traps:
- ⚠ It counts rows **WRITTEN** (`TotalRecords`), not available. A fix that stops re-writes
  is a real permanent drop. ICE (2026-11-11) and AGSI (2026-11-17) need
  `Volume:BaselineFromCentral` when it is enabled.
- ⚠ A day sums **ALL** its runs and is judged only if ≥ 1 succeeded. A success-only sum
  read every AGSI retry day as −98%.
- ⚠ The baseline must not raise its own goalposts. Reported days (open, or closed with
  anything but `NotDetected`) never become samples, and the walk reaches back 18 weeks.
- ⚠ An open finding that can't be judged gets the `KeepOpen` hint, never `NotDetected`.
  Since 2026-11-27, 007 and 008 carry the SAME `usp_RecordWatchdogPass` body (a test keeps
  them identical), so either can be re-run in any order; 007 also widens the signal CHECK.
- ⚠ Yesterday is judged only after `SettleHours` (3) Central. Production's `usp_BeginLoadLog`
  inserts the `core.LoaderRun_Summary` row when the run's first work unit begins (`EndTime` NULL
  while running) and `usp_CompleteLoaderRun` completes it; a day's rows/totals are final only at
  completion, and runs start up to 23:00 and last up to 126 min, so a 00:05 pass would read a
  partial day as Low.

**`DISPATCHER_SILENT` / `DISPATCH_FAILED` (added 2026-11-27)** watch `--dispatch` and are active only with
`Platform:Dispatcher:Enabled` AND at least one `core.DispatcherPass` row. They read through
`SqlDispatcherWatchRepository` (inline, read-only SELECTs); a healed event is suppressed like FAILED. Four traps:
- ⚠ Zero passes is NOT "switched off": nothing opens or closes before the dispatcher's first pass (tables present, no passes). Tables invisible -> `DEGRADED|DISPATCHER_QUERY`, emailed: with the documented deploy order (010 before the release) invisible tables mean a missing grant or a broken deploy.
- ⚠ A `LaunchLost` request is never retried, by design, so the finding is the only signal.
- ⚠ `SlotMissed` is matched (`CHARINDEX`) on `SlotPlanner.MissedDetail`; changing that text without the contract test breaks detection.
- ⚠ `NoProcessStartTime` means the run-deadline kill is off for that run.
Runbook: `docs/runbooks/watchdog-findings.md`.

**Post-run step failures are reported (2026-12-01).** Until then `core.usp_RunAdditionalProcesses` never raised and
the host swallowed its errors, so a failing Mako merge reached nobody. Criterion's step 12 failed 66 of 66 runs from
2026-11-27 under a 3930 that masked a 547, and EOX's step 1 failed on every run with a PK violation, while every run
reported success. Now three things happen:
- the proc (`sql/Core/009`) rolls back a failed step's doomed transaction before logging it, runs every step, and
  THROWs once at the end;
- `SqlAdditionalProcessRunner` returns an `AdditionalProcessFailure`, and `RunFailureReport` mails it under "Post-run
  processing";
- the watchdog's `ADDPROC_FAILED|<Loader>|<stepId>` reads `core.AdditionalProcesses_Log` directly.

Three traps:
- ⚠ A chain failure does NOT change the loader's `Success` or the exit code. The load worked; that is deliberate.
- ⚠ An attempt with `EndTime` NULL counts as **aborted** only once its run has closed. That is how the pre-fix proc
  recorded every Criterion failure.
- ⚠ Deploy `sql/Core/007` (the CHECK gains `ADDPROC_FAILED`) BEFORE the release, or the pass's persistence fails.

Runbook: `docs/runbooks/watchdog-findings.md` § ADDPROC_FAILED.

**LoadedLater (2026-12-16).** A FAILED finding closed `AgedOutUnresolved` is re-checked each pass for
`RecheckAgedOutFailedDays` (30). Once every failed unit has a later success, by the same resolver, step 2e of the
proc re-closes it `LoadedLater`, and the age-out moves into `DetailJson` (`agedOutAtUtc`, `agedOutPassId`). Three traps:
- ⚠ The resolver was never wrong. StormVista's 12-05..09 findings aged out because the data really was missing.
  It loaded after a manual reseed, and nothing looked again. The resolver matches `WorkUnitDisplay`, never the
  `run=`-stamped key.
- ⚠ The re-check never degrades FAILED, and it never squeezes out the proc call. It runs last, gets at most a
  quarter of `PersistTimeoutSeconds`, ends by half of it, and on failure only logs. `GetLaterSuccessesAsync` now
  aggregates in SQL from the failed runs' first `LoadLogId`, grouping by the display `COLLATE Latin1_General_BIN2`
  because the CI collation merges `'X'`/`'X '`. A 30-day re-check would otherwise ship ~1M rows, and
  `core.LoadLog` has no index on `StartedAtUtc` or `WorkUnitDisplay`.
- ⚠ DBAdmin does not follow. The WATCHDOG rule marks an `AgedOutUnresolved` event `ManualCloseOnly = 1`, which is
  sticky in `alert.usp_Evaluate`, so a `LoadedLater` finding's event stays open until a person closes it.
Deploy `sql/Core/007` (CHECK + proc). Step 2e is guarded on the CHECK, so 008 alone is safe but leaves it off.
Runbook: § LoadedLater.

**Scheduled time (`DLP_SCHEDULED_AT`, 2026-11-27).** A dispatcher-started run gets the slot time;
`LoaderRunContext.ScheduleClockUtc` is the slot (else the start) — rule: **`ScheduleClockUtc` only for slot
decisions** (ICE full check, IHS `RunHoursCST`, every loader's `RunHour`/`RunDate` hot token; not IIR/Vulcan,
Platts, IHS archetype-B date segment, Argus `force=`, PJM's snapshot `pub=` key — the publication slot, start-based
by design). Windows, "today" and data stamps stay on `StartedAtUtc`. The launcher sets `DLP_REQUEST_ID` on EVERY
dispatcher launch, `DLP_SCHEDULED_AT` only for a slot, and `DLP_REQUEST_TYPE=OnDemand` when there is no slot. The host
ignores a slot without a request id (a leftover machine/user variable), and a slot more than **26 hours** before
the start; any bad value is ignored with a Warning. `LoaderRunContext.IsOnDemandRequest` is true only when type=OnDemand
+ a valid request id + no slot + one loader. IHS on-demand bypasses `RunHoursCST` (every enabled endpoint runs) and ICE
on-demand does the full version check. The dispatcher kills an overrun at run deadline + `AdditionalProcessesTimeoutSeconds`
+ `KillGraceMinutes`.

See `docs/superpowers/specs/2026-10-24-failure-notifications-design.md`.

## Log rotation

`C:\ETL_Tools\DataLoaderPlatform\Log\` — one `<LoaderName>.log` per loader plus
`Watchdog.log` — is the ONLY place a loader's stack trace exists (the app logs to
console only, and `core.LoadLog` stores just `ex.Message`), and until 2026-10-27
nothing rotated it: measured that day, 24 files / 157 MB, `EnergyAspects.log` alone
127 MB over seven weeks and growing ~2.7 MB/day. `scripts\Rotate-Logs.ps1` is the fix.
Disk was never the constraint (52.9 GB free) — diagnosability was: nobody should page
through a 127 MB file at 6am to find why a run failed.

Defaults (every parameter has one, so a bare invocation is correct): `-LogPath
C:\ETL_Tools\DataLoaderPlatform\Log`, `-ThresholdMB 25`, `-CompressAfterDays 7`,
`-DeleteAfterDays 90`. Each pass runs, in order: **rotate** any `*.log` at/above
threshold into `Archive\<basename>_yyyy_MM_dd_HH_mm_ss.log` (same stamp convention as
`Publish-ToProd.ps1`'s `Old\`, `Archive\` created on demand); **compress** any
`Archive\*.log` older than `-CompressAfterDays` into a `.zip` next to it (~15x
smaller), deleting the `.log` only once the `.zip` verifiably exists and is
non-empty; **delete** any `Archive\*.zip`/`*.log` older than `-DeleteAfterDays`; then
print rotated/skipped-locked/compressed/deleted counts and bytes reclaimed.

🔒 **A locked file is the NORMAL case, not a bug.** Each `.cmd` launcher's
`>> "%LOGFILE%" 2>&1` holds `cmd.exe`'s append handle open for the whole run — minutes
to hours — of several concurrent loaders, so renaming an active log routinely fails.
The script catches that, logs it at information level, and moves on; **exit code
stays 0** even for a pass where every file was locked. The one loud exception: a file
still at/above **3× `-ThresholdMB`** after a failed rotation attempt means it has been
locked across many passes (or something else is wrong), and gets a named warning —
otherwise the ordinary skip would hide a permanently-stuck file forever. The only
non-zero exit is `-LogPath` missing or unreadable, i.e. the script itself could not
function.

`-SelfTest` is the test surface: Pester (3.4.0, the version bundled with Windows
PowerShell 5.1) is technically present but unused anywhere in `scripts\`, so this
follows the house precedent set by `Test-SqlParses.ps1` — a self-contained pass/fail
script rather than a framework. It calls the SAME `Invoke-LogRotationPass` /
`Invoke-RotateStep` / `Invoke-CompressStep` / `Invoke-DeleteStep` functions a real
pass uses (not a reimplementation) against a throwaway temp directory, covering
rotate-over-threshold, leave-under-threshold, skip-locked-exit-0, loud-warning-at-3x,
compress-then-remove-log, delete-expired-zip, dry-run-changes-nothing, and
missing/empty `Archive\`. `-DryRun` reports every candidate action and changes
nothing on disk — verified against a fabricated 127 MB + 9 MB + twenty-small-file
directory. Never point this at `ARMH-OPSDB01` without being specifically asked — see
the standing rule at the top of this file; it has only ever been run against local
temp directories.

## Key files

- `src/DataLoader.Core/Abstractions/`
- `src/DataLoader.Core/Pipeline/LoaderPipelineBase.cs`
- `src/DataLoader.Core/Sinks/SqlSinkBase.cs`
- `src/DataLoader.Core/Concurrency/SqlWriteGate.cs`
- `src/DataLoader.Core/Persistence/SqlLoaderOverlapGuard.cs`
- `src/DataLoader.Host/Program.cs`
- `sql/Core/`
- `docs/apis/`
- `docs/design/`
- `tests/`

## Configuration reminders

- Loader settings live in `src/DataLoader.Host/appsettings.json`.
- Sensitive settings default to `SEE_DB` and resolve from `core.Param`.
- Use `AddLoaderSettings<TSettings>` for correct `SEE_DB` resolution.
