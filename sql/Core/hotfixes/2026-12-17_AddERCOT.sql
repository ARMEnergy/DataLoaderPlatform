USE [DataLoaderPlatform];
GO

-- =============================================================================
-- 2026-12-17_AddERCOT.sql
-- Registers the new ERCOT loader (design docs/design/ERCOT.md §5.1, §9.1, §9.5 "Core", §10, §11.3):
--   * core.LoaderInfo          'ERCOT'
--   * core.LoaderSchedule      ScheduleSourceId 2 (dispatcher), TaskName NULL - there is no
--                              \DLP\ERCOT task to hand over from
--   * core.LoaderScheduleCron  two lines, US Central wall clock (ER10, 34 runs a day):
--                                '7 * * * *'                   every hour at :07 (after the
--                                                              :55 wind/solar postings, after the
--                                                              11:00-11:04:30 UTC host stall,
--                                                              away from FileDownloader's :47)
--                                '17,27,37,47,57 12-13 * * *'  the DAM window (DAM posts ~12:32
--                                                              median): these runs find every
--                                                              hourly key done and run only the
--                                                              probe-gated DAM tier and the MIS
--                                                              doc lists
--   * core.AdditionalProcesses three post-run steps, BARE proc names as the existing rows hold
--                              them (ER1 - each step can be held back or rolled back alone):
--                                ProcessOrder 1  'Mako.DLP.merge_ercot'          (everything but
--                                                                                 the node prices)
--                                ProcessOrder 2  'Mako.DLP.merge_ercot_sced'     (SCED LMP)
--                                ProcessOrder 3  'Mako.DLP.merge_ercot_dam_lmp'  (DAM LMP)
--                              ALL registered Enabled = 0.
--
-- ⚠ The three merge steps are registered DISABLED. They are enabled only at the switch (§10
--   step 8.6), after their Mako hotfixes (EH1-EH7) exist and each catch-up printed "caught up".
--   Enabling one earlier makes every run fail that step (the proc does not exist yet) and
--   raises ADDPROC_FAILED. Re-running this script NEVER changes Enabled (steps) or IsEnabled
--   (schedule) on an existing row, so it cannot undo the switch.
--
-- WHERE IT RUNS  ARMH-OPSDB01 / DataLoaderPlatform. 🔒 PROD write: owner only.
-- ORDER (§10)    Step 4, in this order:
--                  1. sql/ERCOT 001 -> 002 -> 003 -> 004 deployed (step 2);
--                  2. the two core.Param secrets (ERCOT/TokenUrl, ERCOT/SubscriptionKey), copied
--                     in SQL from vendor.API_Info without displaying them (step 3, §11.2);
--                  3. config committed and pushed: Loaders:ERCOT, Platform:Watchdog:Loaders:ERCOT
--                     { MaxGapHours: 3 }, RunDeadlineMinutes:ERCOT 50, and ERCOT in
--                     Platform:EnabledLoaders (only after 1 and 2);
--                  4. scripts\Release.ps1 - the release carrying that config goes live BEFORE
--                     this script runs;
--                  5. scripts\Generate-Launchers.ps1 (ERCOT.cmd);
--                  6. THIS script. It registers the schedule DISABLED, so nothing starts yet;
--                  7. ENABLE (below). The dispatcher starts the loader at the next :07 slot
--                     (or DAM-window slot) after it commits.
-- IDEMPOTENT     Inserts only what is missing. Refuses (changes nothing) if ERCOT already has a
--                cron line this script does not know, another post-run step at ProcessOrder 1,
--                2 or 3, or one of the three procs at another ProcessOrder.
-- ENABLE         The schedule is registered DISABLED, so registering before the release cannot
--                make the dispatcher fail on a missing launcher every slot (that happened to
--                Gaslytics on 2026-12-16). After the release and Generate-Launchers (ERCOT.cmd
--                exists), start it with:
--                  UPDATE core.LoaderSchedule SET IsEnabled = 1
--                      WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'ERCOT');
-- REVERT         Stop scheduling:   UPDATE core.LoaderSchedule SET IsEnabled = 0
--                                   WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'ERCOT');
--                Disable a merge:   UPDATE core.AdditionalProcesses SET Enabled = 0
--                                   WHERE ProcessText IN (N'Mako.DLP.merge_ercot', N'Mako.DLP.merge_ercot_sced',
--                                                         N'Mako.DLP.merge_ercot_dam_lmp');
--                (rows are kept for history; core.LoaderRun/LoadLog reference the loader by name)
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Cron TABLE (CronExpression VARCHAR(100) NOT NULL PRIMARY KEY);

INSERT INTO @Cron (CronExpression)
    VALUES ('7 * * * *'),
           ('17,27,37,47,57 12-13 * * *');

DECLARE @Steps TABLE (ProcessText NVARCHAR(500) NOT NULL PRIMARY KEY, ProcessOrder INT NOT NULL UNIQUE);

INSERT INTO @Steps (ProcessText, ProcessOrder)
    VALUES (N'Mako.DLP.merge_ercot',         1),
           (N'Mako.DLP.merge_ercot_sced',    2),
           (N'Mako.DLP.merge_ercot_dam_lmp', 3);

DECLARE @LoaderId INT;

BEGIN TRANSACTION;

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderInfo
            WHERE Name = 'ERCOT'
    ))
    BEGIN
        INSERT INTO core.LoaderInfo (Name, Description)
            VALUES ('ERCOT', 'ERCOT: api.ercot.com public reports (ASL, LF x2, WPP, solar, DAM SPP, DAM LMP, SCED LMP, price corrections) with archive repair, MIS annual hub/zone files, and the fuel-mix dashboard. Replaces API_Loader ids 12, 13, 14, 22, 27, 28, 29, 30, 32, 42, 44, FileDownloader Link source 1 and ExcelParser rows 7, 8, 9, 41, 43; feeds Mako via DLP.merge_ercot, DLP.merge_ercot_sced and DLP.merge_ercot_dam_lmp.');
    END

SELECT @LoaderId = Id
    FROM core.LoaderInfo
    WHERE Name = 'ERCOT';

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
        THROW 51122, N'2026-12-17_AddERCOT: ERCOT has a cron line this script does not expect. Nothing changed.', 1;
    END

IF (EXISTS (
        SELECT 1
            FROM core.AdditionalProcesses AS ap
                LEFT JOIN @Steps AS s
                    ON s.ProcessText = ap.ProcessText
            WHERE ap.LoaderId = @LoaderId
              AND (   (ap.ProcessOrder IN (1, 2, 3) AND s.ProcessText IS NULL)
                   OR (s.ProcessText IS NOT NULL AND ap.ProcessOrder <> s.ProcessOrder))
    ))
    BEGIN
        THROW 51123, N'2026-12-17_AddERCOT: ERCOT already has a different post-run step at ProcessOrder 1, 2 or 3, or an ERCOT merge proc at another order. Nothing changed.', 1;
    END

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderSchedule
            WHERE LoaderId = @LoaderId
    ))
    BEGIN
        -- Registered DISABLED (IsEnabled defaults to 1). Enabling is a separate cutover step,
        -- run only once the release with ERCOT.cmd exists (see ENABLE in the header).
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
    WHERE li.Name = 'ERCOT'
    ORDER BY c.CronExpression;

SELECT ap.Id, ap.ProcessText, ap.ProcessOrder, ap.Enabled
    FROM core.AdditionalProcesses AS ap
        JOIN core.LoaderInfo AS li
            ON li.Id = ap.LoaderId
    WHERE li.Name = 'ERCOT'
    ORDER BY ap.ProcessOrder;
GO

-- =============================================================================
-- ENABLE - run SEPARATELY, only after the release and Generate-Launchers (ERCOT.cmd exists).
-- Left commented so running this file never starts the loader.
-- =============================================================================
-- USE [DataLoaderPlatform];
-- GO
-- UPDATE core.LoaderSchedule
--     SET IsEnabled = 1
--     WHERE LoaderId = (
--             SELECT Id
--                 FROM core.LoaderInfo
--                 WHERE Name = 'ERCOT'
--           );
-- GO
