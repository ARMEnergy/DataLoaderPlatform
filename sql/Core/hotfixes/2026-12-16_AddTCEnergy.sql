USE [DataLoaderPlatform];
GO

-- =============================================================================
-- 2026-12-16_AddTCEnergy.sql
-- Registers the new TCEnergy loader (design docs/design/TCEnergy.md §9.2, §9.7 "Core", §10, §11):
--   * core.LoaderInfo          'TCEnergy'
--   * core.LoaderSchedule      ScheduleSourceId 2 (dispatcher), TaskName NULL - there is no
--                              \DLP\TCEnergy task to hand over from
--   * core.LoaderScheduleCron  '5,20,35,50 * * * *'  (US Central wall clock, every 15 minutes,
--                              96 runs a day, TC9: DOP versions are visible only while current,
--                              and the vendor's history file misses dates, so the polling is the
--                              record. :05/:20/:35/:50 avoid :00, and :05 lands after the daily
--                              11:00-11:04:30 UTC host stall)
--   * core.AdditionalProcesses two post-run steps, BARE proc names as the existing rows hold them
--                              (TC12 - #23 can be held back or rolled back on its own):
--                                ProcessOrder 1  'Mako.DLP.merge_tcenergy'         (#16, #24, #25)
--                                ProcessOrder 2  'Mako.DLP.merge_tcenergy_gpmmcf'  (#23)
--                              BOTH registered Enabled = 0.
--
-- ⚠ Both merge steps are registered DISABLED. They are enabled only at the switch (§10 step 8):
--   step 1 after H5 exists in Mako and its catch-up printed "caught up"; step 2 only if gate G-T1
--   passed, after H6 and its catch-up. Enabling either earlier makes every run fail that step (the
--   proc does not exist yet) and raises ADDPROC_FAILED. Re-running this script NEVER changes
--   Enabled on an existing row, so it cannot undo the switch.
--
-- WHERE IT RUNS  ARMH-OPSDB01 / DataLoaderPlatform. 🔒 PROD write: owner only.
-- ORDER (§10)    Step 4, in this order:
--                  1. sql/TCEnergy 001 -> 002 -> 003 -> 004 deployed (step 2);
--                  2. config committed and pushed: Loaders:TCEnergy, Platform:Watchdog:Loaders:
--                     TCEnergy { MaxGapHours: 2 }, RunDeadlineMinutes:TCEnergy 30, and TCEnergy in
--                     Platform:EnabledLoaders (only after 1);
--                  3. scripts\Release.ps1 - the release carrying that config (EnabledLoaders,
--                     Watchdog, RunDeadline) goes live BEFORE this script runs;
--                  4. scripts\Generate-Launchers.ps1 (TCEnergy.cmd);
--                  5. THIS script. It registers the schedule DISABLED, so nothing starts yet.
--                     No core.Param row: all four feeds are public (§10 step 3);
--                  6. ENABLE (below). The dispatcher starts the loader at the next
--                     :05/:20/:35/:50 slot after it commits.
-- IDEMPOTENT     Inserts only what is missing. Refuses (changes nothing) if TCEnergy already has a
--                cron line this script does not know, or another post-run step at ProcessOrder 1
--                or 2, or one of the two procs at another ProcessOrder.
-- ENABLE         The schedule is registered DISABLED, so registering before the release
--                cannot make the dispatcher fail on a missing launcher every slot (that
--                happened to Gaslytics on 2026-12-16). After the release and
--                Generate-Launchers (TCEnergy.cmd exists), start it with:
--                  UPDATE core.LoaderSchedule SET IsEnabled = 1
--                      WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'TCEnergy');
-- REVERT         Stop scheduling:   UPDATE core.LoaderSchedule SET IsEnabled = 0
--                                   WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'TCEnergy');
--                Disable a merge:   UPDATE core.AdditionalProcesses SET Enabled = 0
--                                   WHERE ProcessText IN (N'Mako.DLP.merge_tcenergy', N'Mako.DLP.merge_tcenergy_gpmmcf');
--                (rows are kept for history; core.LoaderRun/LoadLog reference the loader by name)
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Cron TABLE (CronExpression VARCHAR(100) NOT NULL PRIMARY KEY);

INSERT INTO @Cron (CronExpression)
    VALUES ('5,20,35,50 * * * *');

DECLARE @Steps TABLE (ProcessText NVARCHAR(500) NOT NULL PRIMARY KEY, ProcessOrder INT NOT NULL UNIQUE);

INSERT INTO @Steps (ProcessText, ProcessOrder)
    VALUES (N'Mako.DLP.merge_tcenergy',        1),
           (N'Mako.DLP.merge_tcenergy_gpmmcf', 2);

DECLARE @LoaderId INT;

BEGIN TRANSACTION;

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderInfo
            WHERE Name = 'TCEnergy'
    ))
    BEGIN
        INSERT INTO core.LoaderInfo (Name, Description)
            VALUES ('TCEnergy', 'TC Energy NGTL (public): GDSR JSON, DOP JSON + history file, capability/outage chart CSV. Replaces API_Loader ids 16/23/24/25; feeds Mako via DLP.merge_tcenergy (#16/#24/#25) and DLP.merge_tcenergy_gpmmcf (#23).');
    END

SELECT @LoaderId = Id
    FROM core.LoaderInfo
    WHERE Name = 'TCEnergy';

IF (EXISTS (
        SELECT 1
            FROM core.LoaderScheduleCron AS c
            WHERE c.LoaderId = @LoaderId
              AND c.CronExpression NOT IN (
                    SELECT CronExpression
                        FROM @Cron
                  )
    ))
    BEGIN
        THROW 51120, N'2026-12-16_AddTCEnergy: TCEnergy has a cron line this script does not expect. Nothing changed.', 1;
    END

IF (EXISTS (
        SELECT 1
            FROM core.AdditionalProcesses AS ap
                LEFT JOIN @Steps AS s
                    ON s.ProcessText = ap.ProcessText
            WHERE ap.LoaderId = @LoaderId
              AND (   (ap.ProcessOrder IN (1, 2) AND s.ProcessText IS NULL)
                   OR (s.ProcessText IS NOT NULL AND ap.ProcessOrder <> s.ProcessOrder))
    ))
    BEGIN
        THROW 51121, N'2026-12-16_AddTCEnergy: TCEnergy already has a different post-run step at ProcessOrder 1 or 2, or a TCEnergy merge proc at another order. Nothing changed.', 1;
    END

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderSchedule
            WHERE LoaderId = @LoaderId
    ))
    BEGIN
        -- Registered DISABLED (IsEnabled defaults to 1). Enabling is a separate cutover step,
        -- run only once the release with TCEnergy.cmd exists (see ENABLE in the header).
        INSERT INTO core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName, IsEnabled)
            VALUES (@LoaderId, 2, NULL, 0);
    END

INSERT INTO core.LoaderScheduleCron (LoaderId, CronExpression)
    SELECT @LoaderId, n.CronExpression
        FROM @Cron AS n
        WHERE NOT EXISTS (
                SELECT 1
                    FROM core.LoaderScheduleCron AS x
                    WHERE x.LoaderId = @LoaderId
                      AND x.CronExpression = n.CronExpression
              );

-- Missing steps only, always DISABLED; an existing row's Enabled is never touched.
INSERT INTO core.AdditionalProcesses (LoaderId, ProcessText, ProcessOrder, Enabled)
    SELECT @LoaderId, s.ProcessText, s.ProcessOrder, 0
        FROM @Steps AS s
        WHERE NOT EXISTS (
                SELECT 1
                    FROM core.AdditionalProcesses AS ap
                    WHERE ap.LoaderId = @LoaderId
                      AND ap.ProcessText = s.ProcessText
              );

COMMIT TRANSACTION;

SELECT li.Name, s.ScheduleSourceId, s.TaskName, s.IsEnabled, c.CronExpression
    FROM core.LoaderInfo AS li
        JOIN core.LoaderSchedule AS s
            ON s.LoaderId = li.Id
        LEFT JOIN core.LoaderScheduleCron AS c
            ON c.LoaderId = li.Id
    WHERE li.Name = 'TCEnergy'
    ORDER BY c.CronExpression;

SELECT ap.Id, ap.ProcessText, ap.ProcessOrder, ap.Enabled
    FROM core.AdditionalProcesses AS ap
        JOIN core.LoaderInfo AS li
            ON li.Id = ap.LoaderId
    WHERE li.Name = 'TCEnergy'
    ORDER BY ap.ProcessOrder;
GO
