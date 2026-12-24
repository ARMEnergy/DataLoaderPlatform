# NUCORE intraday load (every 10 minutes): design note

Date: 2026-12-21. Status: **approved by the owner on 2026-12-21 with every recommendation in §6 (the daily's bounded
wait, the Core changes, the view in DataLoaderPlatform, the daily doubled-read guard); implemented, not deployed.**
The design of record is now `docs/design/NUCORE.md` §8. AI-drafted; a person reviews the code before anyone relies on
it. Route: full lane (new run path, resume-key semantics, new SQL view, schedule rows).

The daily `3 6 * * *` NUCORE run keeps its endpoints, windows, resume keys, settling and write modes. Its only change
is in §2.2: a per-table write lock, so the two processes never write one table at the same time.

---

## 0. Production facts behind this design (read-only, 2026-12-21)

| Fact | Evidence |
|---|---|
| NUCORE is on the dispatcher: `LoaderInfo.Id` 24, source 2, cron `3 6 * * *`, `CatchUpMinutes` 120. | `core.LoaderSchedule*` |
| The daily starts at **06:05** (the 06:05 dispatcher pass) and ends at **06:11-06:13**, 228-240 units. | `core.LoaderRun_Summary`, 12-10 to 12-21 |
| Unit times in the daily: PositionSummary 15-19 s, PnlExplain 4-10 s, **ProductSpecCurves 16-31 s** (49,746 rows), CurveScalars < 1 s, RtHourlyPositions ~0.6 s, TradeBlotterView ~0.5 s. An **empty** PositionSummary day still takes ~7 s. | `core.LoadLog`, 12-14 to 12-21 |
| NUCORE has no post-run steps (`core.AdditionalProcesses`). | |
| `core.LoadLog` holds 6.5M rows since 2026-07-16; ~1.45M were written in the last 30 days across all loaders (StormVista alone 739k). | |
| `NUCORE` has `READ_COMMITTED_SNAPSHOT` **off**. | `sys.databases` |

**A finding about the out-of-scope items.** `Platform:DefaultDaysBackStart: 90` reaches NUCORE as an *explicit* window
(`NucoreWorkUnitProvider.HasExplicitWindow`). So `StartDate` 2025-01-01 is ignored, and the RtHourlyPositions horizon
probe never runs. Today's daily enumerated TradeBlotterView 2026-09-22 to 12-21 (= today minus 90) and RtHourlyPositions
12-11 to 12-21 only, with no future flow dates. This fits all three out-of-scope gaps. I am not fixing it here. The
intraday path ignores the platform window entirely.

---

## 1. Shape

A second module, **`NucoreIntradayModule`, loader name `NUCORE_Intraday`**, in the existing `DataLoader.NUCORE`
assembly. Module discovery finds it automatically. It reuses the descriptors, reader, sink and pipeline. Only the unit
enumeration, the keys and the locking are new.

**One run:**

1. `PlatformHost` takes the intraday loader's own lock, `DataLoader:NUCORE_Intraday`.
2. **Yield check.** If `DataLoader:NUCORE` is held (an `APPLOCK_TEST` on DataLoaderPlatform, never acquired), the run
   returns success with "Skipped: daily NUCORE run in progress" and exits 0. It makes no API call and writes no
   LoadLog row.
3. **Detect S.** Probe PositionSummary with `pageSize=1`: today (Central) if it is a weekday, then each earlier weekday,
   at most `ProbeMaxSteps` (7) requests. The first date with rows is S. The returned row's `SystemDate` must equal the
   date asked for (the loader's usual echo rule; an ignored parameter returns 200 with the latest day). An HTTP failure,
   or 7 empty answers, fails the run. S is never guessed.
4. **P** = `SELECT MAX(SystemDate) FROM NUCORE.dbo.PositionSummary WHERE SystemDate < @S`.
5. **Grace** is on when no earlier intraday probe found S, or the first one that did was less than
   `PostRollGraceMinutes` (180) ago. The first sighting is `MIN(CompletedAtUtc)` over successful `NUCORE_Intraday`
   LoadLog rows keyed `SystemDate;s=<S>;%`, an index-only seek.
6. **Record the probe as a LoadLog unit.** Key `SystemDate;s=<S>;p=<P>;grace=<0|1>;run=<RunId>`, display `SystemDate`.
   A failed probe is recorded as `SystemDate;run=<RunId>` with the error. Three things depend on this row: a failed
   probe is visible by loader name to the watchdog and to the e-mail rule (a run with no LoadLog rows gets an unnamed
   summary row), the status view reads S from it, and step 5 reads it on later runs.
7. **Read the endpoints** in this order: PositionSummary, PnlExplain, CurveScalars, RtHourlyPositions, TradeBlotterView,
   ProductSpecCurves (slowest last). Within an endpoint, up to 4 units run in parallel, as in the daily. Each unit
   re-checks the daily lock first (§2.2).
8. **Result.** The run succeeds when no unit failed. A yield also counts as success.

### Windows

| Endpoint | Intraday units | Write mode (unchanged) |
|---|---|---|
| PositionSummary, PnlExplain, ProductSpecCurves, CurveScalars | S, plus P while in grace | as in the daily |
| RtHourlyPositions | every calendar date S to today+1 (from P while in grace) | Replace per FlowDate |
| TradeBlotterView | every calendar date S to today | Replace per TradeDate |

These four endpoints are not read intraday: VarResults, Volatilities, PositionDetails and SettlementPublicationIndexPrices.
`EnabledEndpoints` is a setting. A name outside the six above is warned about and ignored, because PositionDetails and
SPIP have no System Date window.

| Now (Central) | Probes | S | P | Grace |
|---|---|---|---|---|
| Mon 12-21 05:00, before the roll | 12-21 empty, 12-18 rows | 12-18 | 12-17 | no (12-18 first seen on Friday) |
| Mon 12-21 09:00, after the roll | 12-21 rows | 12-21 | 12-18 | yes, for 180 min from the first sighting, so **Friday gets its post-roll read** |
| Fri 12-25 (holiday) | 12-25, 12-24 empty, 12-23 rows | 12-23 | 12-22 | no |
| Mon 12-28, before the roll | 12-28, 12-25, 12-24 empty, 12-23 rows | 12-23 | 12-22 | no |
| Mon 12-28, after the roll | 12-28 rows | 12-28 | 12-23 | yes, so 12-23 gets its post-roll read |

---

## 2. Requirements and how each is met

### 2.1 (Req 1) The daily is never skipped because of an intraday run
Intraday has its own loader name, its own lock (`DataLoader:NUCORE_Intraday`), launcher, schedule row and settings
section. The dispatcher's "already running" check for NUCORE tests only `DataLoader:NUCORE`, so an intraday run still
going at 06:03 cannot skip or delay the daily start.

### 2.2 (Req 2) Intraday yields, and the two processes never write one table at the same time

| Situation | What happens |
|---|---|
| The daily is running when intraday starts | Intraday exits 0 with "skipped: daily run in progress" (step 2). |
| The daily starts while intraday is running | Intraday stops before its next unit, because it tests `DataLoader:NUCORE` before every unit. It closes the interrupted unit as not loaded and exits 0. |
| Both reach the same table in the same moment | Every write takes a **per-table write lock**: `sp_getapplock 'NUCORE:Write:<proc>'`, owned by the transaction, in the NUCORE database. Intraday asks with **no wait** and, while holding the lock, tests `DataLoader:NUCORE` again. If the daily is running, intraday rolls back and yields. The daily asks with a wait of at most `WriteLockTimeoutSeconds` (300 as implemented, after review: the write's own command timeout; 120 was proposed here). |

`SqlWriteGate` stays as it is. It serialises units inside one process; the app lock does the same across the two
processes.

**The trade-off.** "The daily never waits" and "never the same table at the same time" cannot both hold in every case.
I chose never concurrent. In the worst case the daily waits for **one in-flight intraday batch on one table** (a single
TVP call, seconds), and only when it reaches that table in that same moment. In practice it will not happen: the daily's
first write to a shared table comes 15+ s after it starts, and intraday has stopped by then. A concurrent write is the
real risk, because two replace transactions on `PositionSummary` can deadlock and either one can be the victim. **This
lock is the only change to the daily's code path.**

### 2.3 (Req 3) Resume-key isolation
`core.usp_BeginLoadLog` decides "already loaded" on **(LoaderId, WorkUnitKey)**, so `NUCORE_Intraday` rows can never
make `NUCORE` skip a unit. On top of that, every intraday key carries the run id (`<Endpoint>;date=<d>;run=<RunId:N>`).
Nothing intraday ever settles. Displays use the daily's format (`PositionSummary 2026-12-21`), so the watchdog's
display-based failure resolver and the status view can match by date. Intraday never touches a date outside its window:
a replace deletes only the scopes in its batch, and a merge touches only the keys in its batch.

### 2.4 (Req 4) Doubled-read guard (intraday only)
For every PositionSummary unit (S or P), the whole day is buffered before its single replace write. The guard counts the
rows that exactly repeat an earlier row (all values equal). If that share is above `DoubledReadMaxRepeatPercent` (20),
the unit fails **before any write** with "doubled read: X of Y rows (Z%) are exact repeats; the stored copy is kept".
Normal is about 35 in ~17k rows (0.2%). ProductSpecCurves and CurveScalars are already covered, because a doubled read
repeats their keys and the existing duplicate-key check fails the unit. PnlExplain has natural exact duplicates (19
copies of one row on 2025-10-15), so I would measure its normal share before guarding it.

**Should the daily have the guard too? Yes, I recommend it, as a separate small change.** While intraday runs, a
doubled daily read of S or P is overwritten within 10 minutes, or by the grace read. If intraday is off or failing,
nothing corrects it, and a settled day keeps the doubled copy forever. At 20% against a normal 0.2% a false positive is
very unlikely. A guarded failure leaves the old copy, and the unit retries the next day under its unchanged key.

### 2.5 (Req 5) Fits in 10 minutes
Estimate from today's unit times: probe 7-30 s (1-4 requests at ~7 s), then PositionSummary ~17 s, PnlExplain ~8 s,
CurveScalars ~1 s, RtHourlyPositions and TradeBlotterView ~5 s together, ProductSpecCurves ~25 s. That is
**about 1-1.5 min per run**, plus ~30 s while grace adds P. ProductSpecCurves now takes ~25 s, not the 3 × 90 s that
`docs/design/NUCORE.md` recorded on 2026-11-05, so `productgroup=Electricity` is not needed.

**Measured 2026-12-21 16:19 Central** with a read-only harness: the real probe and reader against the live API, rows
discarded. A normal run took **49 s** (probe 10 s, PositionSummary 15 s, ProductSpecCurves 18 s); a run in grace took
**71 s**. The SQL writes add a few seconds; they still need to be timed on DEV.

Intraday gets its own HTTP budget: `HttpTimeoutSeconds` 120, `RetryCount` 2, `WorkUnitTimeoutSeconds` 420 (the coupling
test still applies), and `Platform:RunDeadlineMinutes:NUCORE_Intraday` 8. A run that overruns stops itself before the
next slot but one. In the meantime the dispatcher records slots as Skipped "already running".

### 2.6 (Req 6) No e-mail storm
Today, any failed run sends one e-mail. A per-loader, opt-in rule in Core, under `Platform:Notifications:Loaders:<Name>`:

- A **failure e-mail is sent only when the streak of consecutive failed runs reaches N** (`AlertAfterConsecutiveFailures`,
  3, so about 30 min).
- While the streak continues, **one reminder every `RepeatAfterHours`** (6).
- **One recovery e-mail** on the first successful run after an alerted streak, for example "recovered after 7 failed
  runs, 13:10-14:20".
- The streak is read from `core.LoaderRun_Summary` (`LoaderName`, `StartTime`, `Success`), so no new table. A run
  skipped by the yield has no named summary row, so it neither breaks nor extends a streak. A run counts as a success
  only when `Success = 1 AND HasErrors = 0`, so a run that yielded mid-way is neutral too.
- **Fail-open:** if the history read fails, the e-mail goes out.
- No other loader changes. Stale-row sweeps and bootstrap failures always send, as today.
- Worst case during a whole-day outage: about 5 e-mails (1 alert, 3 reminders, 1 recovery), instead of 144.

### 2.7 (Req 7) Watchdog
The watchdog's settings are per loader, and two of them behave badly at 6 runs an hour:

- **FAILED is keyed per run** (`FAILED|<RunId>`). A 3-hour outage would open 18 findings. The ones that leave the 2-hour
  window unresolved close `AgedOutUnresolved`. DBAdmin turns those into `ManualCloseOnly` events that a person must
  close one by one (see the 2026-12-16 StormVista events).
- **OVERDUE** measures time since the last run *started*, so a loader that runs and fails every 10 minutes is never
  overdue.

Proposed settings for `NUCORE_Intraday`:

```json
"NUCORE_Intraday": { "MaxGapHours": 1, "GapFromLastSuccess": true, "ReportFailedRuns": false }
```

`GapFromLastSuccess` (new) measures OVERDUE from the last *successful* start. A sustained outage then becomes **one**
`OVERDUE|NUCORE_Intraday` finding, which closes by itself when a run succeeds. `ReportFailedRuns` (new, default true)
turns off per-run FAILED for this loader only. Short failures are covered by the streak e-mail, sustained ones by
OVERDUE. A daily NUCORE run costs intraday one slot (06:10), well inside 1 h.

STUCK is unchanged. A hung run cancels itself at its 8-minute deadline. If it cannot, the dispatcher kills it at
8 + 30 (`AdditionalProcessesTimeoutSeconds`) + 15 = 53 minutes after launch. Its open run row is then reported STUCK
after 6 h, one finding per kill. Kills should be rare.

`DATA_VOLUME` (off) should stay off for `NUCORE_Intraday`. If it is ever enabled for NUCORE, note that the daily's
row counts for ProductSpecCurves and CurveScalars will drop, because intraday has already merged those rows.

### 2.8 (Req 8) `core.LoadLog` growth
Units per run: probe 1, plus PositionSummary, PnlExplain, CurveScalars and ProductSpecCurves 1 each, RtHourlyPositions
2-4, TradeBlotterView 1-3. That is about 8-12 units, plus about 5 for the ~18 runs a day inside grace.

| Table | Intraday rows/day | Rows/year |
|---|---|---|
| `core.LoadLog` | ~1,400 | **~0.5M** (≈ +3% on today's ~17.6M/yr platform rate) |
| `core.LoaderRun`, `core.LoaderRun_Summary`, `core.LoaderRunRequest` | ~144 each | ~52k each |

**Retention proposal (to agree with the database developer; not implemented until agreed):** delete `NUCORE_Intraday`
LoadLog rows older than **35 days**. That is longer than the watchdog's 30-day LoadedLater re-check, and the status view
needs only the latest run. Mechanism options: a bounded proc (`DELETE TOP (5000)`) that the intraday loader calls once a
day, or a DBA job. Intraday keys never settle, so these rows have no idempotency value after the run. Run rows (one per
run) could follow later, child rows first.

### 2.9 (Req 9) Load status for consumers
**One view, `core.vw_NucoreIntradayStatus`, in DataLoaderPlatform.** It has one row per (Endpoint, Date) in the window
of the latest successful intraday run:

`Endpoint, Date, Role (S | P | Window), SystemDate, PriorSystemDate, SystemDateDetectedAt, SystemDateFirstSeenAt,
InGrace, LastLoadedAt, LastLoadedBy (NUCORE | NUCORE_Intraday), LastAttemptAt, LastAttemptError, ReadAfterRoll (P rows)`

- `ReadAfterRoll` means a successful load of P, by either loader, that **started after S was first seen**.
- Times are Central `datetimeoffset(0)`, following the convention for new objects.
- It reads only `core.LoadLog`, through existing indexes: the latest probe row, then its run's units by `RunId`, then the
  last success per (loader, key prefix) on `IX_LoadLog_LoaderId_WorkUnitKey`.
- **Readers need:** a user in DataLoaderPlatform with **SELECT on that one view**. Ownership chaining covers
  `core.LoadLog`. They need nothing new in NUCORE beyond the data tables they already read.
- The alternative, if the dashboard must not touch DataLoaderPlatform: a small status table in NUCORE, written by
  intraday. That means more code and new DDL.

Dashboard note: `READ_COMMITTED_SNAPSHOT` is off on NUCORE. A read that collides with a replace therefore waits a few
seconds. It must not use `NOLOCK`, which would show a half-replaced day. Turning RCSI on is an option for the DBA.

---

## 3. What changes where

| Area | Change |
|---|---|
| `src/DataLoader.NUCORE` (new) | `NucoreIntradayModule`, `NucoreIntradaySettings`, `NucoreSystemDateDetector` (probe, P, grace), `NucoreIntradayWindow` (pure: S, P, grace, today to dates), `NucoreIntradayUnitProvider`, `NucoreLoaderLocks` (`APPLOCK_TEST`, write lock) |
| `src/DataLoader.NUCORE` (changed) | `NucorePipeline`: takes the loader id, a unit source and a "may I continue" check; the daily passes today's values. `NucoreSourceReader`: an optional pre-write check on a replace scope (the doubled-read guard), and the probe request. `NucoreSink`: the write lock. `NucoreSettings`: `WriteLockTimeoutSeconds` (300 as implemented). |
| `src/DataLoader.Core` | `SqlSinkBase`: one virtual hook around the proc call (default unchanged). Notifications: the streak rule and the recovery e-mail. Watchdog: `GapFromLastSuccess` and `ReportFailedRuns`. Everything defaults to today's behaviour. |
| `appsettings.json` | below |
| SQL (DataLoaderPlatform) | `sql/Core/hotfixes/2026-12-2x_AddNucoreIntraday.sql`: `LoaderInfo`, `LoaderSchedule` (source 2, **registered disabled**, `CatchUpMinutes` 10), cron `*/10 * * * *`, with the ENABLE step commented out (ERCOT pattern). `sql/Core/hotfixes/2026-12-2x_NucoreIntradayStatusView.sql`: the view, with the GRANT commented out. Each file starts with `USE [DataLoaderPlatform]; GO`, is parse-checked, and is compiled with `NOEXEC` on DEV. |
| SQL (NUCORE) | none. The write lock is an app lock, not DDL. |
| Launcher | `NUCORE_Intraday.cmd`, from `Generate-Launchers.ps1 -LoaderNames NUCORE_Intraday` (that name only). It logs to `Log\NUCORE_Intraday.log`. |
| Docs | `docs/design/NUCORE.md` §8 Intraday; the NUCORE paragraph in `CLAUDE.md`; `docs/runbooks/watchdog-findings.md` for the two settings |

```jsonc
"Platform": {
  "RunDeadlineMinutes": { "NUCORE_Intraday": 8 },
  "Notifications": { "Loaders": { "NUCORE_Intraday": { "AlertAfterConsecutiveFailures": 3, "RepeatAfterHours": 6, "NotifyRecovery": true } } },
  "Watchdog": { "Loaders": { "NUCORE_Intraday": { "MaxGapHours": 1, "GapFromLastSuccess": true, "ReportFailedRuns": false } } }
},
"Loaders": {
  "NUCORE": { "WriteLockTimeoutSeconds": 300 },
  "NUCORE_Intraday": {
    "EnabledEndpoints": [ "PositionSummary", "PnlExplain", "CurveScalars", "RtHourlyPositions", "TradeBlotterView", "ProductSpecCurves" ],
    "ProbeMaxSteps": 7, "PostRollGraceMinutes": 180, "DoubledReadMaxRepeatPercent": 20,
    "MaxConcurrentWorkUnits": 4, "HttpTimeoutSeconds": 120, "RetryCount": 2, "WorkUnitTimeoutSeconds": 420
  }
}
```

The API base URL, the key (`core.Param` `NUCORE`/`ApiKey`, so there is still one secret), the connection string and the
paging settings all come from `Loaders:NUCORE`. The class default for `EnabledEndpoints` is **empty**, because the
config binder appends the appsettings list to a pre-filled one.

---

## 4. Tests

NUCORE tests (scoped), plus solution-wide tests because Core changes:

- **S detection:** a normal weekday after the roll; Monday before the roll (S = Friday); 12-25 and 12-28 with 12-24 and
  12-25 as holidays; a probe that fails (HTTP and contract), never a guess; the step cap; an echo mismatch.
- **Windows:** every endpoint, in and out of grace; grace from the first sighting, 179 vs 181 min; P missing.
- **Key isolation:** an intraday success for PositionSummary on D, then a daily unit for D on the same UTC day still
  opens. Uses a load-log fake with `(LoaderId, WorkUnitKey)` semantics.
- **Locks, both ways:** daily held, so intraday skips with exit 0 and makes no request. Daily taken mid-run, so intraday
  stops before the next unit, and before a write under the write lock. The daily's lock check ignores the intraday
  lock. A SQL integration test for the write lock on DEV, with two sessions.
- **Doubled-read guard:** 0.2% passes, 20% passes, 20.1% fails with no write.
- **Core:** the streak decision as a pure function (N-th failure, reminder, recovery, neutral runs, fail-open); the two
  watchdog settings.
- **The daily is unchanged:** all existing NUCORE tests stay green.

---

## 5. Production hand-over (later, for you to run; I run none of it)

1. Merge, then `scripts\Release.ps1`. The release is harmless until the schedule is enabled. The daily picks up the
   write lock at its next run.
2. `scripts\Generate-Launchers.ps1 -LoaderNames NUCORE_Intraday -PlatformRoot C:\ETL_Tools\DataLoaderPlatform`
3. `sql/Core/hotfixes/2026-12-2x_AddNucoreIntraday.sql` (registered disabled), then its ENABLE block.
4. `sql/Core/hotfixes/2026-12-2x_NucoreIntradayStatusView.sql`, plus the user and the grant for the dashboard's login.

The exact commands, and what each one changes, come with the implementation.

---

## 6. Decisions I need from you

1. **The daily's bounded wait** on the write lock (§2.2): is that acceptable?
2. **Core changes** for the e-mail streak rule and the two watchdog settings (§2.6, §2.7), or do you prefer another rule?
3. **The DEV database:** which instance should I run against? The repo names only `ARMH-OPSDB01`. I need NUCORE and
   DataLoaderPlatform schemas there, plus a few days of PositionSummary so P exists.
4. **Status exposure:** the view in DataLoaderPlatform, or a status table in NUCORE (§2.9)? Which login does the
   dashboard use, so the grant names it?
5. **The daily doubled-read guard** (§2.4): I recommend it as a separate change. Do you want it?
