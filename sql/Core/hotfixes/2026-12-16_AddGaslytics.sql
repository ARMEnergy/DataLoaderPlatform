USE [DataLoaderPlatform];
GO

-- =============================================================================
-- 2026-12-16_AddGaslytics.sql
-- Registers the new Gaslytics loader (design docs/design/Gaslytics.md §8.5, §10):
--   * core.LoaderInfo          'Gaslytics'
--   * core.LoaderSchedule      ScheduleSourceId 2 (dispatcher), TaskName NULL - there is
--                              no \DLP\Gaslytics task to hand over from (the FileDownloader
--                              precedent, 2026-12-11)
--   * core.LoaderScheduleCron  '10 5-23 * * *'  (US Central wall clock: 05:10 .. 23:10,
--                              19 runs a day; :10 sits between the vendor's :01-:02 and :31
--                              postings, and 05:10 follows the ~04:50 forecast publication)
--   * core.AdditionalProcesses ProcessText 'Mako.DLP.merge_gaslytics' (the BARE proc name,
--                              as the existing rows hold it), ProcessOrder 1, Enabled = 0
--
-- ⚠ The merge step is registered DISABLED. It is enabled only at the switch (§9 step 8.6),
--   after H2b/H3 exist in Mako; enabling it earlier makes every run fail the step (the proc
--   does not exist yet) and raises ADDPROC_FAILED. Re-running this script NEVER changes
--   Enabled on an existing row, so it cannot undo the switch.
--
-- WHERE IT RUNS  ARMH-OPSDB01 / DataLoaderPlatform. 🔒 PROD write: owner only.
-- ORDER (§9)     Step 4: Gaslytics SQL 001-004 deployed -> config committed and pushed
--                (Gaslytics in Platform:EnabledLoaders, Watchdog:Loaders MaxGapHours 8,
--                RunDeadlineMinutes 90) -> scripts\Release.ps1 -> scripts\Generate-Launchers.ps1
--                (Gaslytics.cmd) -> core.Param BasicCredential row -> THIS script. The
--                dispatcher starts the loader at the next :10 slot after it commits.
-- IDEMPOTENT     Inserts only what is missing. Refuses (changes nothing) if Gaslytics already
--                has a cron line this script does not know, or another post-run step at
--                ProcessOrder 1.
-- REVERT         Stop scheduling:   UPDATE core.LoaderSchedule SET IsEnabled = 0
--                                   WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'Gaslytics');
--                Disable the merge: UPDATE core.AdditionalProcesses SET Enabled = 0
--                                   WHERE ProcessText = N'Mako.DLP.merge_gaslytics';
--                (rows are kept for history; core.LoaderRun/LoadLog reference the loader by name)
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Cron TABLE (CronExpression VARCHAR(100) NOT NULL PRIMARY KEY);

INSERT INTO @Cron (CronExpression)
    VALUES ('10 5-23 * * *');

DECLARE @ProcessText NVARCHAR(500) = N'Mako.DLP.merge_gaslytics',
        @LoaderId    INT;

BEGIN TRANSACTION;

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderInfo
            WHERE Name = 'Gaslytics'
    ))
    BEGIN
        INSERT INTO core.LoaderInfo (Name, Description)
            VALUES ('Gaslytics', 'S&P Global Gaslytics (Americas Gas): pipeline flows, market balances, modeled demand forecast. Replaces API_Loader ids 63/64/65; feeds Mako via DLP.merge_gaslytics.');
    END

SELECT @LoaderId = Id
    FROM core.LoaderInfo
    WHERE Name = 'Gaslytics';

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
        THROW 51116, N'2026-12-16_AddGaslytics: Gaslytics has a cron line this script does not expect. Nothing changed.', 1;
    END

IF (EXISTS (
        SELECT 1
            FROM core.AdditionalProcesses AS ap
            WHERE ap.LoaderId = @LoaderId
              AND ap.ProcessOrder = 1
              AND ap.ProcessText <> @ProcessText
    ))
    BEGIN
        THROW 51117, N'2026-12-16_AddGaslytics: Gaslytics already has a different post-run step at ProcessOrder 1. Nothing changed.', 1;
    END

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderSchedule
            WHERE LoaderId = @LoaderId
    ))
    BEGIN
        INSERT INTO core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName)
            VALUES (@LoaderId, 2, NULL);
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

IF (NOT EXISTS (
        SELECT 1
            FROM core.AdditionalProcesses AS ap
            WHERE ap.LoaderId = @LoaderId
              AND ap.ProcessText = @ProcessText
    ))
    BEGIN
        INSERT INTO core.AdditionalProcesses (LoaderId, ProcessText, ProcessOrder, Enabled)
            VALUES (@LoaderId, @ProcessText, 1, 0);
    END

COMMIT TRANSACTION;

SELECT li.Name, s.ScheduleSourceId, s.TaskName, s.IsEnabled, c.CronExpression
    FROM core.LoaderInfo AS li
        JOIN core.LoaderSchedule AS s
            ON s.LoaderId = li.Id
        LEFT JOIN core.LoaderScheduleCron AS c
            ON c.LoaderId = li.Id
    WHERE li.Name = 'Gaslytics'
    ORDER BY c.CronExpression;

SELECT ap.Id, ap.ProcessText, ap.ProcessOrder, ap.Enabled
    FROM core.AdditionalProcesses AS ap
        JOIN core.LoaderInfo AS li
            ON li.Id = ap.LoaderId
    WHERE li.Name = 'Gaslytics'
    ORDER BY ap.ProcessOrder;
GO
