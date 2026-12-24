# Runbook: watchdog findings (`core.WatchdogPass` / `core.WatchdogFinding`)

Every hourly watchdog pass (`\DLP\Watchdog` → `DataLoader.Host.exe --watchdog`) now
records itself in `DataLoaderPlatform` on `ARMH-OPSDB01` alongside sending its email:

| Object | What it is |
|---|---|
| `core.WatchdogPass` | One row per pass. `MAX(StartedAtUtc)` is the **heartbeat**. |
| `core.WatchdogFinding` | One row per finding, from first detection to resolution. |
| `core.vw_WatchdogFinding_Open` | Open findings plus `OpenMinutes`. **Main read surface (DBA Agent).** |
| `core.usp_RecordWatchdogPass` | The only write path. One transaction per pass, plus a retention sweep. |

Source: `sql/Core/007_CreateWatchdogFindings.sql`. Behaviour tests:
`sql/Core/tests/007_WatchdogFindings.Tests.sql` (rollback-only; run on a DEV copy).
Requirements: DBA Agent's `2026-11-12-watchdog-findings-requirements.md`.

This records **detection only**. Ack, assignment and notification state live in the DBA
Agent (`DBAdmin`), never here.

## Deploying (first time)

**Order matters: SQL first, then the release.** A config change goes live with the
release (`PersistFindings` ships `true`), and with no 007 in place every pass logs a
persistence failure and adds a "NOT persisted" line to any email it sends. That's noisy
but never harmful.

1. Run `sql/Core/007_CreateWatchdogFindings.sql` against `ARMH-OPSDB01` in SSMS. It's
   re-runnable. It PRINTs if the `DBAgent` user is missing from the database. If so,
   create that user and re-run the script to apply the read grants. *(Deployed to
   `ARMH-OPSDB01` 2026-11-13, with the `DBAgent` grants in place.)*
2. `.\scripts\Release.ps1`. ⚠ `Deploy-Release.ps1` smoke-tests the new release with
   `DataLoader.Host.exe --watchdog`, so **the deploy itself records a real pass**
   (`AppVersion` = the new release folder). That is expected.
3. Verify with the queries below. The first hourly pass after the release should
   appear with `Status = 'Complete'` and `CompletedAtUtc` set.

## Everyday queries

```sql
USE DataLoaderPlatform;

-- Heartbeat: is the watchdog running? (The DBA Agent alerts at > 90 minutes.)
SELECT TOP (5) PassId, StartedAtUtc, CompletedAtUtc, Status, SignalsDegraded, OpenCount, AppVersion
FROM core.WatchdogPass ORDER BY StartedAtUtc DESC;

-- What's wrong right now.
SELECT Signal, LoaderName, Severity, Summary, OpenMinutes, DetectionCount
FROM core.vw_WatchdogFinding_Open ORDER BY Severity, OpenMinutes DESC;

-- Trend: how often each loader went overdue or failed in the last 30 days.
SELECT LoaderName, Signal, COUNT(*) AS Findings,
       SUM(DATEDIFF(MINUTE, FirstDetectedAtUtc, ISNULL(ResolvedAtUtc, SYSUTCDATETIME()))) AS MinutesOpen
FROM core.WatchdogFinding
WHERE FirstDetectedAtUtc >= DATEADD(DAY, -30, SYSUTCDATETIME()) AND Signal IN ('OVERDUE','FAILED')
GROUP BY LoaderName, Signal ORDER BY Findings DESC;
```

## How findings open and close

- **Identity:** `FindingKey` is one of:
  - `OVERDUE|<Loader>` or `MISCONFIGURED|<Loader>`: the loader name uses the config spelling.
  - `STUCK|<RunId>` or `FAILED|<RunId>`.
  - `DATA_VOLUME|<Loader>|<yyyy-MM-dd>` (see [DATA_VOLUME](#data_volume-a-loader-ran-successfully-but-wrote-an-unusual-number-of-rows)).
  - `DISPATCHER_SILENT`, `DISPATCH_FAILED|<RequestId>`, `DISPATCH_FAILED|pass:<PassId>` or
    `DISPATCH_FAILED|passerror:<hash>` (see [DISPATCHER_SILENT and DISPATCH_FAILED](#dispatcher_silent-and-dispatch_failed)).
  - `ADDPROC_FAILED|<Loader>|<stepId>` (see [ADDPROC_FAILED](#addproc_failed-a-post-run-step-is-failing)).
  - `DEGRADED|<code>`, where the code is `HISTORY_QUERY`, `STUCK_QUERY`, `FAILURES_QUERY`,
    `NO_LOADERS_CONFIGURED`, `FAILURE_RESOLUTION`, `VOLUME_QUERY`, `DISPATCHER_QUERY`, `DISPATCH_RESOLUTION`
    or `ADDPROC_QUERY`.

  There is one open row per key. A key that clears and comes back later opens a new row.
- **A degraded check never resolves anything.** If a query could not run, its signal is
  left out of `SignalsChecked` and its open findings stay exactly as they were.
  - `NO_LOADERS_CONFIGURED` blinds OVERDUE and MISCONFIGURED.
  - A `HISTORY_QUERY` failure blinds everything. That pass is `Status = 'Failed'` and
    closes nothing.
- **Ageing out isn't the same as being fixed.**
  - A STUCK finding closes as `AgedOutUnresolved` if its `core.LoaderRun` row is still
    open, and as `NotDetected` once the run row has closed.
  - A FAILED finding closes as `SelfHealed` only when the resolver confirms that every
    failed unit later succeeded. Otherwise it closes as `AgedOutUnresolved`.
  - A FAILED finding closed `AgedOutUnresolved` is re-checked every pass for 30 days. Once
    every failed unit has succeeded, it is re-closed as `LoadedLater` (see
    [LoadedLater](#loadedlater-a-failed-finding-that-aged-out-then-loaded)).
- **Other closing reasons:**
  - OVERDUE and MISCONFIGURED close as `LoaderDisabled` (the loader's config was set to
    `Enabled = false`), `ConfigRemoved` (the loader was removed from
    `Platform:Watchdog:Loaders`), or `NotDetected` (fixed).
- **Self-healed failures** (the email never shows them) are recorded once, already
  resolved, with `Severity = 'Info'`. They're kept for trend history only.
  A recurring dispatcher pass error that heals itself is recorded as an already-healed row only the first time its
  key is ever seen (007's insert rule), so trend history under-counts repeats of the same error.

## When something is wrong

| Symptom | Meaning / action |
|---|---|
| Email line `Findings were NOT persisted: …` | The sink failed. The email and exit code are unaffected. Full exception is in `Log\Watchdog.log`. Common causes: 007 not deployed, platform DB unreachable, timeout. The budget is a hard bound: `PersistTimeoutSeconds` (default 60), capped at 15s when the history read already failed, with half of it given to the FAILED resolution read. |
| Open `DEGRADED\|FAILURE_RESOLUTION` | The no-window read that decides SelfHealed vs AgedOutUnresolved failed or timed out. Open FAILED findings are frozen, not closed, until it succeeds on a later pass. |
| `Watchdog could not re-check AgedOutUnresolved FAILED findings` or `skipped the LoadedLater re-check` (Warning in log) | The LoadedLater re-check did not run this pass. Nothing else is affected: those findings stay `AgedOutUnresolved`, and the next pass tries again. If it repeats every pass, the read is too slow for the budget; lower `RecheckAgedOutFailedDays`. |
| No new `WatchdogPass` row for > 90 min | Either the watchdog isn't running (check the `\DLP\Watchdog` task and `Log\Watchdog.log`) or every pass is failing to persist on an all-clear (no email is sent in that case, so the log is the only place it shows). |
| Latest pass `Status = 'Failed'` | The primary history query failed. A `DEGRADED\|HISTORY_QUERY` finding is open, and the fallback email went out. |
| Pass row with `CompletedAtUtc` NULL | Shouldn't happen: the pass is one transaction. Investigate. |
| `Watchdog findings retention sweep failed` (Warning in log) | The pass **was** recorded. Only the cleanup failed. It retries next pass. |
| Need to stop persisting now | Set `Platform:Watchdog:PersistFindings` to `false` in the live `Releases\<current.txt>\appsettings.json`. That's a production write: do it deliberately. It takes effect from the next pass. Detection and email are unchanged. |

## DATA_VOLUME: a loader ran successfully but wrote an unusual number of rows

Added 2026-11-20 (design: `docs/superpowers/specs/2026-11-20-watchdog-data-volume-design.md`;
SQL: `sql/Core/008_WatchdogDataVolume.sql`). **Off by default**
(`Platform:Watchdog:DataVolume:Enabled = false`). While it's off and no `DATA_VOLUME`
finding is open, a pass is exactly what it was before: no extra query, and `DATA_VOLUME`
doesn't appear in `SignalsChecked`.

### What it measures

For each of the last `WindowDays` (3) **completed Central days** (never today), it takes a
loader's rows for that day and compares them with the median of the same weekday in earlier
weeks.

**Settle lag:** yesterday counts only once the Central clock reaches `SettleHours` (default
3, allowed 0–23). Before that, the window ends the day before yesterday and is still 3 days
long. A summary row is written only when its run *completes*, and runs start as late as
23:00 Central and last up to about two hours. A 00:05 pass would otherwise see half of
yesterday and report a false Low. An open finding for yesterday on such a pass stays open.

The rules:

- **A day's rows** = `SUM(TotalRecords)` over **every** `core.LoaderRun_Summary` run that
  started that Central day, failed runs included. A day counts only if at least one of its
  runs succeeded. (On retry days the rows are split between the failed run and the retry;
  counting only successes made AGSI look 98% down every day.) A day with only failed runs is
  never judged; FAILED covers it.
- **It counts rows WRITTEN, not rows available.** Merge/hash loaders (CWG, NUCORE's merges)
  count only rows that changed. A settled unit counts 0. A code change that stops needless
  re-writes is a real, permanent drop.
- **Baseline:** walk back D−7, D−14, … up to `MaxBaselineLookbackWeeks` (18). Skip days with
  no successful run, days before the loader's `BaselineFromCentral`, and **excluded** days.
  Keep the most recent `BaselineWeeks` (6). A day is excluded when a `DATA_VOLUME` finding
  for it is open, or closed with anything other than `NotDetected`. So a reported day never
  becomes "normal", unless a rerun brings it back into range.
- **Not judged** when there are fewer than `MinSamples` (4) samples, or the median is below
  `MinMedianRows` (100, applied to the DAILY total) or is 0.
- **Verdict** (first match wins): **Zero** = 0 rows against a non-zero median (Warning).
  **Low** = below `median × LowPercent / 100` (50%; Warning). **High** = above
  `median × HighMultiple` (3×; Info). The High threshold is 3× because an ordinary rerun
  doubles a day.

### Reading a finding

`FindingKey` = `DATA_VOLUME|<Loader>|<yyyy-MM-dd>` (Central day). `RunId` is NULL. Example
`Summary`: `Marex loaded 2,500 rows on Thu 2026-11-19 (Central), 29% of its usual Thursday
(8,700).` `DetailJson` contains:

| Field | Meaning |
|---|---|
| `dayCentral`, `weekday`, `direction` | The day judged and `Zero` / `Low` / `High`. |
| `rows`, `successfulRuns`, `totalRuns` | That day's total over all runs, and how many of them succeeded. |
| `medianRows`, `ratio` | Baseline median and `rows / medianRows` (2 dp). |
| `lowPercent`, `highMultiple` | The **effective** thresholds (per-loader overrides applied). |
| `samples[]` | `{dayCentral, rows}` for each sample used, newest first. |
| `excludedSampleDays[]` | Same-weekday days skipped because they were reported earlier. A long list means a persistent change, which usually calls for `BaselineFromCentral`. |
| `baselineFromCentral` | The loader's declared level-change date, or null. |
| `loaderRunIds` | The day's `core.LoaderRun_Summary.LoaderRunId`s (at most 20). |

```sql
USE DataLoaderPlatform;
SELECT LoaderName, Severity, Summary, DetailJson, OpenMinutes
FROM core.vw_WatchdogFinding_Open WHERE Signal = 'DATA_VOLUME' ORDER BY LoaderName, FindingKey;
```

### Closing

A finding is refreshed on every pass where its day is still abnormal. When it is no longer
detected, it closes as follows (first match wins):

| Situation | Result |
|---|---|
| `DataVolume.Enabled` switched to `false` | closed `LoaderDisabled` |
| Loader removed from `Platform:Watchdog:Loaders` | closed `ConfigRemoved` |
| Loader `Enabled = false` or `Volume.Enabled = false` | closed `LoaderDisabled` |
| Key has no readable day (malformed) | closed `AgedOutUnresolved` |
| Day is older than the window | closed `AgedOutUnresolved` (aged out, **not** fixed) |
| Day re-judged and now within range (e.g. a rerun) | closed `NotDetected` |
| Loader's `BaselineFromCentral` is on or before the day | closed `NotDetected` (you declared that level normal) |
| Day in the window but **can't be judged** this pass, or newer than the window (yesterday before `SettleHours`) | **stays open** (`KeepOpen` hint) and ages out later |

The "can't be judged" cases are: too few samples, median too small or 0, invalid
per-loader config, or no successful run. `KeepOpen` is a hint the sink sends to the proc. It is never
stored as a `ResolutionReason`. When the master switch is turned off, the sink closes the
leftover findings with `LoaderDisabled`. It does **not** do this if
`Platform:Watchdog:Loaders` is empty, because that looks the same as config that failed to
bind.

If either volume read fails or is cancelled, the pass is `Degraded` and a
`DEGRADED|VOLUME_QUERY` finding opens. Open `DATA_VOLUME` findings stay untouched until a later
pass reads successfully. An open `DEGRADED|VOLUME_QUERY` is carried forward ("not
re-attempted") on passes where the check doesn't run, such as an invalid section or an empty
`Loaders`. It closes only when a later read succeeds, or when the master switch is turned off.
`NO_LOADERS_CONFIGURED` and `HISTORY_QUERY` also leave `DATA_VOLUME` unchecked. An invalid
`DataVolume` section logs a Warning and skips the check. Examples: `MinSamples > BaselineWeeks`,
`WindowDays` outside 1–7, `SettleHours` outside 0–23, or
`WindowDays + 7 × MaxBaselineLookbackWeeks ≥ 180`. The last limit exists because resolved
findings are purged after 180 days, after which a reported day would count as a normal sample
again. When the check is skipped, nothing opens or closes, and it's never a MISCONFIGURED
finding. An invalid
per-loader `Volume` block (a bad date, `LowPercent` outside 1..99, `HighMultiple ≤ 1`) skips
just that loader with a Warning, and its open findings stay open.

### Email

With `Notify = false` (the default), findings are persisted only. The email, its subject and
whether it's sent at all are unchanged, and a `VOLUME_QUERY` degradation is also kept out of
the email. With `Notify = true`, the email gets a **ROW VOLUME** section after RECENT
FAILURES (one line per anomaly, the same text as `Summary`), the subject gains
`N row-volume anomaly/anomalies`, and an anomaly alone is enough to send the email.

### Settings

```json
"Platform": { "Watchdog": {
  "DataVolume": { "Enabled": true, "Notify": false, "WindowDays": 3, "SettleHours": 3, "BaselineWeeks": 6,
                  "MaxBaselineLookbackWeeks": 18, "MinSamples": 4, "MinMedianRows": 100,
                  "LowPercent": 50, "HighMultiple": 3 },
  "Loaders": {
    "ICE":   { "MaxGapHours": 26, "Volume": { "BaselineFromCentral": "2026-11-11" } },
    "Marex": { "MaxGapHours": 26, "Volume": { "LowPercent": 30 } },
    "Argus": { "MaxGapHours": 26, "Volume": { "Enabled": false } }
  } } }
```

(`MaxGapHours` values above are placeholders. Keep each loader's real value.)

- **Mute one loader:** `"Volume": { "Enabled": false }`. Its open findings close as
  `LoaderDisabled`. Setting the loader's own `Enabled = false` mutes every signal for it.
- **`BaselineFromCentral` (`yyyy-MM-dd`, Central, quoted string):** use it when a loader's
  level changed **legitimately and permanently**. Samples before that date are ignored, so
  the loader stays silent until `MinSamples` new same-weekday samples exist (about 4 weeks).
  Open findings on or after the date close as `NotDetected`. Without it, a permanent change
  is reported every day for up to 18 weeks against the old level. Known cases to set **when
  enabling**:
  - **ICE `2026-11-11`.** It dropped from ~16.6M to ~0.75M rows/day when the `LastModified`
    hot key stopped re-merging unchanged files. Without this, it reports every day.
  - **AGSI `2026-11-17`** (recommended). It stepped from ~2,000 to 482 rows/day when the
    transient-retry fix ended re-writes.
- EvolutionMarkets **is** judged: its daily median is ~123, which is above `MinMedianRows`.

### Deploying (commands for the operator to run; an agent never runs these)

1. In SSMS, connected to `ARMH-OPSDB01`, run `sql/Core/008_WatchdogDataVolume.sql`. It
   starts with `USE DataLoaderPlatform;`. It replaces `core.usp_RecordWatchdogPass` so the
   proc honours the volume hints. The proc body is identical in 007 and 008, so either can be
   re-run safely; 007 also widens the signal CHECK to allow `DISPATCHER_SILENT` and
   `DISPATCH_FAILED`.
2. Release with `DataVolume.Enabled` absent or `false`:
   ```powershell
   .\scripts\Release.ps1 -DryRun
   .\scripts\Release.ps1
   ```
   The pass is unchanged at this point.
3. When ready, set `Platform:Watchdog:DataVolume:Enabled = true` in
   `src/DataLoader.Host/appsettings.json`, plus `BaselineFromCentral` for ICE (and AGSI). Commit,
   push, then run `.\scripts\Release.ps1` again. The config goes live with the release.
   Check the first pass:
   ```sql
   USE DataLoaderPlatform;
   SELECT TOP (3) StartedAtUtc, Status, SignalsChecked, SignalsDegraded
   FROM core.WatchdogPass ORDER BY StartedAtUtc DESC;   -- expect DATA_VOLUME in SignalsChecked
   ```

## DISPATCHER_SILENT and DISPATCH_FAILED

Added 2026-11-27 (plan: `docs/superpowers/plans/2026-11-27-loader-dispatcher-03-watchdog.md`;
SQL: `sql/Core/010`). They watch `DataLoader.Host.exe --dispatch` (the `\DLP\Dispatcher` task),
which starts loaders from `core.LoaderRunRequest`. Reads are inline, read-only SELECTs over
`core.DispatcherPass` and `core.LoaderRunRequest` (`SqlDispatcherWatchRepository`); no SQL object is added.
Like `DATA_VOLUME`, neither signal is in `WatchdogSignals.All`.

### When they are active

Only when **both** are true: `Platform:Dispatcher:Enabled = true` **and** `core.DispatcherPass` holds at
least one row. Creating `\DLP\Dispatcher` is what switches them on; no release is needed.

| State | What the pass does |
|---|---|
| `Enabled = false` | No query. Neither signal is checked or degraded. If dispatcher findings are still open, the sink declares both signals checked so they close (see below). |
| Enabled, tables / `LaunchRecordedAt` / `core.RunRequestType` not visible (010 not deployed, or the login lacks permission) | The watchdog logs a **Warning** (`... are not visible to the watchdog ...`) and records `DEGRADED\|DISPATCHER_QUERY`: both signals degraded, emailed under COULD NOT CHECK, exit 0. With the documented deploy order (010 before the release) invisible tables mean a missing grant or a broken deploy. |
| Enabled, tables present, no pass row yet | Information log. Signals off: neither checked nor degraded. Zero passes is **not** "switched off", so nothing opens and nothing closes before the dispatcher's first pass. |
| Enabled, at least one pass | Both signals are checked. |
| The read or the evaluation throws, or `Platform:Dispatcher` does not bind | `DEGRADED\|DISPATCHER_QUERY`, both signals degraded, emailed under COULD NOT CHECK. Nothing closes. |

A `HISTORY_QUERY` pass (run history unreadable) records neither dispatcher signal: nothing is checked, so nothing closes.

### DISPATCHER_SILENT

One finding, key `DISPATCHER_SILENT`, Warning, `RunId` NULL. It is raised when any of these holds
(the `Summary` lists every reason that applies):

1. No dispatcher pass has ever completed (`CompletedAt` is NULL on every row).
2. The last completed pass is more than `SilentAfterMinutes` (15) old.
3. The oldest `Queued` request is more than `QueuedTooLongMinutes` (15) old (the `Summary` names it and the queue depth).

It closes `NotDetected` when none of them holds. The DbaAgent heartbeat
(`MAX(core.DispatcherPass.StartedAt)`) is the first line of defence; this finding is the second (spec A.8).

### DISPATCH_FAILED

One finding per request (key `DISPATCH_FAILED|<RequestId>`), per unfinished pass (key
`DISPATCH_FAILED|pass:<PassId>`), or per **distinct pass error** (key `DISPATCH_FAILED|passerror:<hash>`, where
`<hash>` is the first 12 lowercase hex chars of SHA-256 over the cleaned `ErrorText`: redacted, capped at 1,000
chars, line breaks collapsed — the same text the email groups on). `RunId` NULL. Only events from the last `ReportWindowHours` (2) are reported. The seven kinds are
disjoint (one request is at most one event):

| Kind | What it means | What to do |
|---|---|---|
| `Killed` | The run-deadline kill stopped the loader (`KilledAt` set). | Find out why the run overran (`Log\<Loader>.log`, `core.LoaderRun`). Raise `Platform:RunDeadlineMinutes` only if the run is legitimately that long. |
| `RequestFailed` | Failed (status 4): no schedule row, a bad or busy task, or a launch that failed; `Detail` says which. | Fix the cause in `Detail`, then request the run again. |
| `SlotMissed` | A scheduled slot was skipped as "missed, outside the grace window" (status 3). The dispatcher was down or behind past `CatchUpMinutes`. Matched with `CHARINDEX` on `SlotPlanner.MissedDetail`, because `Detail` is appended to (for example after a fold note). | Check `DISPATCHER_SILENT` and `Log\Dispatcher.log` for the outage. Run the loader by hand if the slot mattered. |
| `LaunchLost` | The request was claimed (status 2) more than `LaunchLostAfterMinutes` (10) ago but `LaunchRecordedAt` is still NULL: the dispatcher claimed it, then lost the handle before recording the launch. It is **never retried**, by design (a retry could start the loader twice). If the loader did start, it also has no run-deadline kill (`usp_DispatcherGetLaunched` lists only rows with `LaunchRecordedAt` set). | Check whether the loader actually ran (`core.LoaderRun`, `Log\<Loader>.log`). Run it by hand if not. |
| `NoProcessStartTime` | Launched with a pid but no `ProcessStartedAt`, so the run-deadline kill cannot act on that run. | The run is unprotected. Watch it, and check `Log\Dispatcher.log` for why the start time was unreadable. |
| `PassUnfinished` | A pass started more than `SilentAfterMinutes` ago and never completed (killed or crashed). | `Log\Dispatcher.log`, the `\DLP\Dispatcher` task history. |
| `PassError` | One or more passes in the window completed with the same `ErrorText`. One finding per distinct text, refreshed every pass while the error repeats (its `Summary` reads `Dispatcher passes 1-3 (3 passes, … to …) recorded the same errors: …`). | Read `ErrorText` (`SELECT ... FROM core.DispatcherPass WHERE PassId IN (<DetailJson.passIds>)`) and fix the cause. |

`LoaderName` is set for request events and NULL for pass events. `DetailJson` carries `kind`, `requestId`,
`passId`, `requestType`, `atCentral`, `detail` and `healed`; a `passerror:` finding carries `kind`, `errorHash`,
`passIds` (up to 20, newest first), `count`, `firstAtCentral`, `lastAtCentral`, `detail` and `healed` instead.

**Healed events.** A request event is healed when a **later** request for the same loader was `Started` with its
launch recorded and (if it has a pid) a process start time. A later kill does not un-heal it: that kill is its own
`Killed` event. A pass event is healed when a later pass
completed without `ErrorText`. A `passerror:` group is healed only when its **newest** pass is (an older healed pass
followed by the same error means the error is back). A healed event is not emailed: it is persisted as `Info`,
inserted already `SelfHealed`, or it closes the open finding as `SelfHealed` (the same way FAILED is handled).

**Leaving the window.** When an open `DISPATCH_FAILED` finding is no longer detected, the sink asks the repository,
with no time window, whether it healed: `SelfHealed` if yes, otherwise `AgedOutUnresolved`. A `passerror:` finding
that left the window (no pass in the last `ReportWindowHours` recorded that text) closes `SelfHealed` when at least
one pass **completed without `ErrorText`** in the last `ReportWindowHours`, otherwise `AgedOutUnresolved` (that read
runs only when such a finding is closing). An unparseable key
closes `AgedOutUnresolved`. The FAILED and DISPATCH_FAILED resolutions share **one** deadline per pass, half of
`PersistTimeoutSeconds`. If the read fails, or no time is left for it, `DISPATCH_FAILED` is degraded for the pass
(`DEGRADED|DISPATCH_RESOLUTION`) and nothing closes.

**Caveats an operator will hit**

- A failed launch whose `RecordLaunch` write also failed appears **twice**: `LaunchLost` for the request and
  `PassError` for the pass.
- For a loader still on Task Scheduler (schedule source 1), a failed OnDemand request heals only through a **later
  OnDemand request**, because task-trigger runs write no request row. It therefore usually closes
  `AgedOutUnresolved`.
- A task start recorded as `task run requested ... (confirmation failed ...)` counts as a **successful launch**
  for healing.
- A pass error that repeats every pass (for example an invalid cron line) is **one** finding, refreshed every pass
  until it is fixed, and one grouped line in the email. If the text varies from pass to pass (it embeds a time or
  an id), each distinct text is its own finding.
- Findings recorded before 2026-11-29 used `DISPATCH_FAILED|pass:<PassId>` for pass errors too; any still open close
  through the per-pass rule above.

### Email

A `DISPATCHER` section after OVERDUE; the subject gains `dispatcher silent` and `N dispatch failure(s)`. There is
no `Notify` switch: when the signals are active they are emailed. Details:

- `Detail` text is redacted, cut to 1,000 characters and collapsed onto one line.
- Pass errors with identical cleaned text (ignoring a trailing `… (+N more)` or `… [truncated, N chars total]` note) become one line, with the ids as a range (`101-118`) or a list. Persistence
  groups the same way (one `passerror:` finding per text), so the line is also that finding's `Summary`. A group is emailed whole while its newest pass is unhealed, and the subject counts such groups (plus request events), not passes.
- Healed events are not emailed.

### While the signals are unchecked

When the signals are not checked this pass but not switched off, the sink only keeps an **already-open**
`DISPATCHER_QUERY` / `DISPATCH_RESOLUTION` finding open (it never raises one) instead of letting it close as fixed.
Invisible tables now raise `DISPATCHER_QUERY` through the runner. They close when a later read and resolution
succeed.

### Switching off

`Platform:Dispatcher:Enabled = false` with dispatcher findings still open: the sink declares both signals checked
for that pass. `DISPATCHER_SILENT` closes `NotDetected`; `DISPATCH_FAILED` closes `SelfHealed` or
`AgedOutUnresolved` as above. Carried `DEGRADED` codes are not kept.

### Deploying

Commands for the operator to run; an agent never runs them. Order matters:

1. **007 (re-run).** In SSMS on `ARMH-OPSDB01`, run `sql/Core/007_*.sql`. It widens `CK_WatchdogFinding_Signal` to
   allow `DISPATCHER_SILENT` / `DISPATCH_FAILED`. Without it the first dispatch finding fails the CHECK and rolls
   back the whole `usp_RecordWatchdogPass` transaction, losing the `core.WatchdogPass` heartbeat every pass.
2. **010** (and **011**) from `sql/Core/`.
3. **The release:** `.\scripts\Release.ps1 -DryRun`, then `.\scripts\Release.ps1`.
4. **Create the `\DLP\Dispatcher` task.** That switches the signals on.

Read-only check after step 1; the result must contain `DISPATCH_FAILED`:

```sql
USE DataLoaderPlatform;
GO
SELECT definition FROM sys.check_constraints WHERE name = 'CK_WatchdogFinding_Signal';
```

### Settings

`Platform:Watchdog:Dispatcher`. Values are **clamped**, not validated: a typo can widen or narrow a threshold but
never switches the signal off.

| Setting | Default | Clamp | Meaning |
|---|---|---|---|
| `SilentAfterMinutes` | 15 | 10-1440 | Last completed pass older than this is SILENT; also the age at which an unfinished pass counts as dead. |
| `QueuedTooLongMinutes` | 15 | 10-1440 | Oldest `Queued` request older than this is SILENT. |
| `LaunchLostAfterMinutes` | 10 | 5-240 | A claimed request with no recorded launch after this long is `LaunchLost`. |
| `ReportWindowHours` | 2 | 1-48 | How far back dispatch events are reported. |

### Queries (read-only)

Open dispatcher findings:

```sql
USE DataLoaderPlatform;
GO
SELECT Signal, LoaderName, Severity, Summary, DetailJson, OpenMinutes
FROM core.vw_WatchdogFinding_Open
WHERE Signal IN ('DISPATCHER_SILENT','DISPATCH_FAILED')
ORDER BY Signal, OpenMinutes DESC;
```

The latest requests (newest first; look at the ones that are not `Started` cleanly):

```sql
USE DataLoaderPlatform;
GO
SELECT TOP (50) r.RequestId, li.Name, r.RunRequestStatusId, r.StartedAt, r.KilledAt, r.LaunchRecordedAt, r.Detail
FROM core.LoaderRunRequest r
JOIN core.LoaderInfo li ON li.Id = r.LoaderId
ORDER BY r.RequestId DESC;
```

## ADDPROC_FAILED: a post-run step is failing

Added 2026-12-01. After each loader, the host runs `core.usp_RunAdditionalProcesses`, which runs that loader's
`core.AdditionalProcesses` steps (mostly Mako merges). Until 2026-12-01 a failed step reached nobody. Criterion's
`Mako.dlp.merge_criterion_financial` failed on every run from 2026-11-27, and so did EOX's
`EOX.arm.wti_1st_line_code`, while every run reported success. A failed step is now reported twice, independently:

- **In-process.** The proc raises once, after its last step (`THROW 50001`, "N of M post-run step(s) failed").
  The host puts that in the failure email's "Post-run processing" section. The loader's `Success` and exit
  code do not change: the load itself worked.
- **Watchdog.** It reads `core.AdditionalProcesses_Log` over `AddProcLookbackHours` (48). That window is longer
  than FAILED's on purpose: a daily loader's finding must survive until its next run, so it can heal there or stay
  open. With 2 hours it would close `AgedOutUnresolved` every day and reopen the next. This read sees a chain
  that died without recording anything, which the email cannot.

**Identity.** One finding per step: `ADDPROC_FAILED|<Loader>|<stepId>`, where `stepId` is
`core.AdditionalProcesses.Id`. A step failing hourly refreshes one finding; it does not open 24. The same proc
registered under two loaders is two steps.

**Outcome of an attempt.** `IsComplete = 1` means succeeded and `IsComplete = 0` means failed. An attempt is
**aborted** when `EndTime` is NULL although its run has closed: the chain died around the step (the
pre-2026-12-01 proc's 3930 on a doomed transaction, a chain timeout, a lost connection). An attempt whose run is
still open is not read.

**Open / heal / close.** A step is reported when it has a failed or aborted attempt in the window with no later
successful attempt. When a later attempt succeeds, the finding is sent suppressed and closes `SelfHealed`. If it
leaves the window without one, it closes `AgedOutUnresolved`, never `NotDetected`. A failed read is
`DEGRADED|ADDPROC_QUERY` and closes nothing.

**Email.** An unhealed step is listed under "POST-RUN STEPS FAILING" while its newest failure is within
`ReportRecentFailureHours` (2), like RECENT FAILURES. An hourly loader that keeps failing is therefore mailed
every pass; a daily one is mailed once or twice per failure. In between, the finding stays open in
`core.WatchdogFinding`. Healed steps are logged and persisted only.

**Known gaps.** The key is per step, so proc rule 2d ("insert a self-healed finding already resolved, only if no row
with that key exists") records only a step's FIRST fail-then-heal-between-passes incident. Later ones are not
counted in trend history; detection and email are unaffected. On the DST fall-back night, Central wall-clock
`StartTime` can order a success before an earlier failure, so a healed step may show as failing for a pass or two.

**Deploying.** Run `sql/Core/007` first: it adds `ADDPROC_FAILED` to `CK_WatchdogFinding_Signal`. Then
`sql/Core/008` (or 007's identical proc), then `sql/Core/009` (the wrapper's rollback + THROW), then the release.
If the release goes first, the first such finding fails the CHECK and the pass is not persisted ("Findings were NOT
persisted" in the email).

```sql
-- Read-only: the steps the watchdog would report right now (24 h).
SELECT li.Name, l.APId, ap.ProcessText, l.StartTime, l.IsComplete, l.EndTime, LEFT(l.ErrorMessage, 200) AS Err
FROM core.AdditionalProcesses_Log l
JOIN core.AdditionalProcesses ap ON ap.Id = l.APId
JOIN core.LoaderInfo li ON li.Id = ap.LoaderId
WHERE l.StartTime >= DATEADD(hour, -24, GETDATE()) AND ISNULL(l.IsComplete, 0) = 0
ORDER BY l.StartTime DESC;
```

## LoadedLater: a FAILED finding that aged out, then loaded

Added 2026-12-16. A FAILED finding's verdict used to be decided once, when it left the 2-hour window. If
nothing had recovered by then, it closed `AgedOutUnresolved` for good, even if someone fixed the cause the
next day.

**The case that prompted it.** StormVista's 06:10 Central runs on 12-05, 12-07, 12-08 and 12-09 failed on six
`iso` regions missing from `StormVista.dbo.Region` (FindingIds 26, 29, 34, 39). Each closed `AgedOutUnresolved`
at about 09:00 Central the same day, correctly, because the data was missing then. The regions were reseeded on
12-09 at 16:06 Central, and the 16:27 run loaded all 1,662 failed units. Nothing looked again, so DBAdmin kept
four WATCHDOG alerts open over data that was present.

The resolver was never the problem. It matches on `WorkUnitDisplay`, which carries no run id
(`Regional gfs 20261205 00z pw_cdd regiso`), not on `WorkUnitKey` (`…:regiso:run=845a4d80…`).

**What happens now.** Every pass (unless FAILED is degraded) the sink reads the FAILED findings closed
`AgedOutUnresolved` in the last `RecheckAgedOutFailedDays` (30), the newest 500 at most. It runs the same resolver
on their runs, with no window. A finding whose every failed unit has a later success is hinted `LoadedLater`. The
proc (step 2e) then:

- re-closes the row with this pass: `ResolvedAtUtc`, `ResolvedPassId`, `ResolutionReason = 'LoadedLater'`;
- copies the original age-out into `DetailJson` as `agedOutAtUtc` and `agedOutPassId`. The pass id is a plain
  value, so after 90 days the pass row it names may have been deleted by retention.

It never touches an open finding, a `SelfHealed` row, another signal, or a key detected this pass. A run with no
failed-unit rows (for example a post-run chain failure) can never be confirmed, so it stays `AgedOutUnresolved`.

**Cost and isolation.** The re-check reads `core.LoadLog` from the oldest failure it covers, a range seek on
`LoadLogId`: all eight aged-out runs (26 days) took 3.9 seconds on 2026-12-16. It runs last, capped at a quarter
of `PersistTimeoutSeconds` (15s at the default 60), and always ends by half of it, so the proc call keeps the
other half. If it times out or fails, the pass logs a Warning and carries on: FAILED is not degraded, nothing is
closed, nothing is emailed.

**Settings.** `Platform:Watchdog:RecheckAgedOutFailedDays`, default 30 (the DBA Agent surfaces
`AgedOutUnresolved` findings for 30 days), clamped 0–180; 0 switches it off. It is not in `appsettings.json`, so
the default applies until someone adds it.

⚠ **DBAdmin does not follow automatically.** Its WATCHDOG rule raises an `AgedOutUnresolved` finding with
`ManualCloseOnly = 1`, and `alert.usp_Evaluate` keeps that flag once set and never auto-resolves such an event.
So an event raised for a finding that is later re-closed `LoadedLater` drops out of the rule's hits but stays
open until a person closes it. Making those events close by themselves needs a change on the DbaAgent side.

**Deploying.** Run `sql/Core/007`. It adds `LoadedLater` to `CK_WatchdogFinding_ResolutionReason` and carries
the proc with step 2e. Either order with the release is safe: the old proc ignores the hint. Step 2e checks the
CHECK first and does nothing until it allows `LoadedLater`, so running only `sql/Core/008` (or 007 with a failed
CHECK batch) leaves the feature off but never fails a pass.

**Closing the DBAdmin events.** Close them only AFTER the first pass that re-closes their findings `LoadedLater`.
`alert.usp_Ack` notes that a closed event whose condition still exists is raised again as a new event, and an
`AgedOutUnresolved` finding is still a condition for 30 days. On 2026-12-16 the events to close then were 86,
101, 112 and 124 (StormVista), 7 (IHSPointLogic, finding 3) and 67 (EIA, finding 17). Events 2 and 3 (GridStatusIO,
findings 1 and 2) stay: that day was never loaded.

```sql
-- Read-only: what the re-check has done, and what is still aged out.
SELECT FindingId, LoaderName, RunId, ResolutionReason, ResolvedAtUtc, ResolvedPassId,
       JSON_VALUE(DetailJson, '$.agedOutAtUtc') AS AgedOutAtUtc,
       JSON_VALUE(DetailJson, '$.agedOutPassId') AS AgedOutPassId,
       JSON_VALUE(DetailJson, '$.unresolvedUnits') AS UnresolvedUnitsAtAgeOut
    FROM core.WatchdogFinding
    WHERE Signal = 'FAILED'
      AND ResolutionReason IN ('AgedOutUnresolved', 'LoadedLater')
    ORDER BY FindingId DESC;
```

## Frequent loaders: `GapFromLastSuccess` and `ReportFailedRuns`

Added 2026-12-21 for `NUCORE_Intraday`, which runs every 10 minutes (design:
`docs/superpowers/specs/2026-12-21-nucore-intraday-design.md` §2.7). At that cadence two signals misbehave.
FAILED is keyed per run, so a 3-hour outage opens 18 findings, and each one that leaves the 2-hour window
unresolved closes `AgedOutUnresolved` and becomes a DBAdmin event a person must close. OVERDUE measures from the
last run's START, so a loader that runs and fails every 10 minutes is never overdue. Two per-loader settings
under `Platform:Watchdog:Loaders:<Loader>` fix that:

```json
"NUCORE_Intraday": { "MaxGapHours": 1, "GapFromLastSuccess": true, "ReportFailedRuns": false }
```

| Setting | Default | With the non-default value |
|---|---|---|
| `GapFromLastSuccess` | `false` | OVERDUE is measured from the start of the last run with `Success = 1`. |
| `ReportFailedRuns` | `true` | The loader's failed runs are not reported as FAILED at all. |

Both are honoured only for a loader listed under `Loaders`. With the defaults, every pass, email line and
`DetailJson` is exactly what it was before.

**`GapFromLastSuccess`.**
- The email line and the persisted Summary say what was measured:
  `NUCORE_Intraday: no successful run for 1.4h (last success 2026-12-21 13:06 Central, last run 2026-12-21 14:20 Central, threshold 1h)`.
- A loader that has runs but no successful run on record is overdue at once, like one that never ran:
  `… no successful run on record (last run …, threshold 1h)`.
- The key stays `OVERDUE|<Loader>`. A sustained outage is ONE finding, refreshed each pass, and it closes
  `NotDetected` on the first pass after a run succeeds.
- `DetailJson` gains `gapFromLastSuccess: true`, `lastSuccessCentral` (null when there is none) and
  `neverSucceeded`. `hoursSinceLastRun` is then measured from `lastSuccessCentral` (null when there is none);
  `lastStartCentral` is still the last run of any outcome.
- `SkipWeekends` applies to the gap as usual. A run still in progress is not a success. A run that yielded to
  the daily NUCORE run records `Success = 1`, so it counts as a success here (the daily is loading the same
  data). The notification streak (design §2.6) is stricter (`Success = 1 AND HasErrors = 0`).
- ⚠ A newly configured loader is OVERDUE from its first run until one succeeds. A pass that lands in that gap
  reports it once, and the next pass closes it.

**`ReportFailedRuns = false`.**
- The loader's `Success = 0` runs are dropped straight after the read. They get no RECENT FAILURES line, no
  FAILED finding (neither open nor the already-resolved Info row of a self-healed failure), and no place in the
  pass's counts. `Log\Watchdog.log` gets one line per pass:
  `Watchdog: N failed run(s) not reported, because ReportFailedRuns is false for <Loader>`.
- It is honoured even with `Enabled = false`.
- ⚠ Set it only together with `GapFromLastSuccess`. Without it, nothing in the watchdog reports a loader that
  keeps running and failing. Short failures are the streak email's job (design §2.6).
- A FAILED finding already open for the loader still closes by the usual rules (`SelfHealed` or
  `AgedOutUnresolved`, and later `LoadedLater`). Nothing new is opened: the sink only sends closing hints for
  FAILED, and the proc inserts FAILED rows only from the pass's findings.
- STUCK, ADDPROC_FAILED, DATA_VOLUME and the dispatcher signals are unchanged.

**Deploying.** Config only: it goes live with the release. No SQL change. There is no new signal, and no CHECK
constraint changes. The last-runs read gained one column, `MAX(CASE WHEN Success = 1 THEN StartTime END)`, and
is still a single read-only SELECT on `core.LoaderRun_Summary`.

## Retention

At the end of each pass, in batches of 5,000:
- resolved findings older than 180 days are deleted;
- passes older than 90 days that no finding still references are deleted.

Expect about 8,800 passes a year.

## Permissions

| Principal | Grant |
|---|---|
| `ARM\sqltask_svc` (runs `\DLP\Watchdog`) | EXECUTE on the proc and both TVP types, SELECT on the view and on `core.WatchdogFinding` (granted by 007 and 008). It's also `db_owner` today, so these are the intended least privilege rather than what actually gates it. |
| `DBAgent` (DBA Agent, read-only; a **SQL login**, not a Windows account) | SELECT on both tables and the view. Nothing else in `DataLoaderPlatform`. |
| `ARM\sqltask_svc`'s write path | The watchdog itself still writes as the Watchdog task's own Windows identity (`Integrated Security=SSPI`). `DBAgent` cannot write here. |
