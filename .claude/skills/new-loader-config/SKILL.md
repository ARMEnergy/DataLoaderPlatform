---
name: new-loader-config
description: Use whenever a new loader (a new ILoaderModule / loader name) is designed or built, including a second loader in an existing project. A new loader ships LIVE in appsettings.json by default - in Platform:EnabledLoaders, with a watchdog entry and a run deadline, pinned by tests - never in a "build-only" posture.
---

# new-loader-config

Purpose: A new loader ships **live in config** by default. The release that carries it is the
release that can run it, and nobody has to remember a later "now enable it" step. Owner decision,
2026-12-24.

## Trigger
Use whenever a new loader name is added: a new project, or a second `ILoaderModule` in an existing
one (NUCORE_Intraday, Vaisala3Tier/VaisalaXweather).
- APPLICATION_DESIGNER writes the values into the design (§0 decisions and the deploy hand-over).
- CODER applies them in the same change that adds the loader.
- CODE_REVIEWER and CODE_TESTER check them.

The older loaders' "build-only posture" (left out of `EnabledLoaders`, no watchdog entry, no deadline)
is history, not precedent. Do not copy it.

## Rule: five edits, in the same change that adds the loader

All of them are in `src/DataLoader.Host/appsettings.json` and the tests:

1. **`Platform:EnabledLoaders`**: append the loader name.
2. **`Platform:Watchdog:Loaders:<Loader>`**: `{ "MaxGapHours": N }`, column-aligned with its neighbours.
   Add `"SkipWeekends": true` for a weekday-only feed.
3. **`Platform:RunDeadlineMinutes:<Loader>`**: inserted in alphabetical order.
4. **`tests/DataLoader.Host.Tests/RunDeadlineConfigTests.cs`**: add the same value to `Expected`.
   `ExactlyTheScheduledLoaders_AreListed` fails without it, and `Release.ps1` runs the tests.
5. **The loader's own settings/wiring test** asserts all three: listed in `EnabledLoaders`, the
   `MaxGapHours`, and the deadline. Templates:
   - `ErcotSettingsAndContractTests.ErcotIsDeployed_InEnabledLoaders_WithItsWatchdogGapAndDeadline`
   - Vaisala's `SettingsAndWiringTests.Both_loaders_ship_enabled_watched_and_deadlined`

   Never write a test asserting that a new loader is ABSENT from these places.

The loader name must match `ILoaderModule.LoaderId` exactly in all five places.

## Sizing

### `MaxGapHours`
The watchdog measures from the last run's START, in Central time, and alerts only when the gap is
strictly greater than the setting. Take the **longest normal gap between two scheduled starts**, then add:
- **+2 h for a sub-daily loader**, so one missed run is tolerated;
- **+7 h for a daily loader**.

| Cadence (cron, Central) | Precedent | MaxGapHours |
|---|---|---|
| every 15 min, all day (`5,20,35,50 * * * *`) | TCEnergy | 2 |
| hourly (`7 * * * *`, `50 * * * *`) | ERCOT, Vaisala3Tier, VaisalaXweather | 3 |
| every 15 min, 06–23 only (gap ≈ 6 h overnight) | SoCalGas | 8 |
| hourly, 05–20 only (gap 9 h overnight) | Hyperion | 11 |
| daily | Vulcan, NUCORE, StormVista, Genscape | 31 |

- Add `"SkipWeekends": true` when the vendor publishes on weekdays only (ICE, EOX, Platts, Argus, OPIS, NGX).
- A loader running every few minutes needs a design decision, recorded in the design: use
  `GapFromLastSuccess: true` and `ReportFailedRuns: false`, plus a `Platform:Notifications:Loaders`
  streak rule. NUCORE_Intraday is the precedent.

### `RunDeadlineMinutes`
At the deadline, the host cancels the loader. The unit in flight fails, units not yet started are
skipped, and the run closes as a failure with an email. The dispatcher kills it at deadline +
`AdditionalProcessesTimeoutSeconds` + `KillGraceMinutes`.

- **The house formula needs history:** `max(30, ceil-to-15(2 × slowest successful run in 90 days))`.
  A new loader has none, so apply the same formula to the design's estimate of a NORMAL run.
- **Hourly loaders get 50.** That keeps one run from making the dispatcher skip the next slot
  (ERCOT, Vaisala).
- **A cadence under 30 minutes needs a choice.** Either accept 30 and let the dispatcher skip slots
  while a slow run holds the lock (TCEnergy), or go below 30 and add the loader to `HighFrequency` in
  `RunDeadlineConfigTests` (NUCORE_Intraday, 8).
- **The first-run backfill does not size the deadline.** Units are resumable, so a long backfill is cut,
  reports one failure, and continues on the next slot.
  - Say how many slots it will take in the hand-over.
  - If that means many failure emails, offer the owner a manual console backfill with the deadline
    lifted: `$env:DATALOADER_Platform__RunDeadlineMinutes__<Loader> = '0'`. The owner runs it; it is
    a production write.
- Re-derive both values with the formula after about two weeks of real runs.

## What stays off, and why that is safe

- **The dispatcher schedule stays registered DISABLED.** The loader's
  `sql/Core/hotfixes/<date>_Add<Loader>.sql` inserts `core.LoaderSchedule` with `IsEnabled = 0` and the
  enable statement commented out, as every `Add*` hotfix does. Enabling it is a production write the
  owner runs once the loader's SQL, its `core.Param` rows and the release are in place.
- **The schedule is what starts a loader, not `EnabledLoaders`.** Every scheduled run passes the loader
  name on the command line, and that name overrides `EnabledLoaders` (`Program.cs`). So a release
  carrying a not-yet-scheduled loader starts nothing.

## Hand-over consequences (write these into the design's deploy section)

- **Each release ships `appsettings.json` exactly as committed**, so the config goes live with the next
  `Release.ps1` of `master`, whoever runs it and for whatever reason.
- **A watched loader that has never run is reported OVERDUE** (`HoursSinceLastRun = +∞`) from that
  release until its first run. The hand-over therefore says to enable the schedule **in the same session
  as the release**.
- **Order:** loader SQL (001→003) → `core.Param` secrets → commit/push → `Release.ps1` →
  `Generate-Launchers.ps1` → Core `Add<Loader>` hotfix → enable the schedule.

## Exception (only with the owner's say-so, written in the design)
Some loaders will not be scheduled at their first release, for example while waiting on a legacy
cutover or a vendor entitlement. Keep all five edits, but set `"Enabled": false` on the loader's
watchdog entry. It keeps its `MaxGapHours` and does not report OVERDUE for weeks. Flip it at cutover.
Nothing else is skipped.

## Checks
1. The loader appears in `EnabledLoaders`, `Watchdog:Loaders` and `RunDeadlineMinutes`, and in
   `RunDeadlineConfigTests.Expected` with the same deadline.
2. The values follow the sizing rules, or the design says why not.
3. The loader's own test pins all three. No test asserts the loader is absent.
4. The design's §0 says the config ships live, and its hand-over enables the schedule in the same
   session as the release.
5. `appsettings.json` is under `src/DataLoader.Host/`, so run the Host tests:
   `dotnet test tests/DataLoader.Host.Tests/DataLoader.Host.Tests.csproj -c Release`. Also run the
   loader's own tests, and solution-wide when `scoped-test-policy` says so.

## Output template
- Loader name(s):
- EnabledLoaders: added yes/no
- Watchdog: MaxGapHours = N (cadence + slack), SkipWeekends yes/no, Enabled true/false (+ reason)
- RunDeadlineMinutes = N (estimate × 2, rounded; or the hourly 50)
- Tests pinning it: RunDeadlineConfigTests + <loader test name>
