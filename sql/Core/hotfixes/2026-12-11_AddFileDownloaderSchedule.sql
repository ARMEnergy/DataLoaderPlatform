USE [DataLoaderPlatform];
GO

-- =============================================================================
-- 2026-12-11_AddFileDownloaderSchedule.sql
-- Registers the new FileDownloader loader with the dispatcher (ScheduleSourceId 2):
-- a core.LoaderInfo row, a core.LoaderSchedule row and its cron lines (US Central
-- wall clock), reproducing the legacy '\ETL Tools\FileDownloader Link' task's
-- triggers, read from ARMH-OPSDB01 2026-12-11:
--
--     47 * * * *        hourly at :47        (TimeTrigger 07:47, repeat PT1H, no end)
--     37,57 12 * * *    12:37, 12:57         (DailyTrigger 12:37, repeat PT10M for PT30M:
--     7 13 * * *        13:07                  12:37/12:47/12:57/13:07; 12:47 is the hourly line)
--
-- The legacy SFTP task (06:25 and 18:25) needs no line of its own: the Wells Fargo
-- source carries RunHoursCentral [6,18] and Platts PipelineFlows [6] in appsettings.json,
-- so they run in the 06:47/18:47 slots, 22 minutes later than before.
--
-- ScheduleSourceId 2 with TaskName NULL: there is no \DLP\FileDownloader task to hand
-- over from (CK_LoaderSchedule_TaskNameRequired only demands one for source 1).
--
-- ⚠ ORDER (hard cutover): 001-005 SQL -> Release.ps1 -> FileDownloader.cmd launcher ->
-- disable the four legacy '\ETL Tools\FileDownloader *' tasks -> THIS script. The
-- dispatcher starts the loader on the next :47 slot after it commits.
-- Idempotent: inserts only what is missing; refuses if FileDownloader already has a
-- cron line this script does not know.
-- 🔒 PROD write: owner only.
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Cron TABLE (CronExpression VARCHAR(100) NOT NULL PRIMARY KEY);
INSERT @Cron (CronExpression)
    VALUES ('47 * * * *'), ('37,57 12 * * *'), ('7 13 * * *');

BEGIN TRANSACTION;

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderInfo
            WHERE Name = 'FileDownloader'
    ))
    BEGIN
        INSERT core.LoaderInfo (Name, Description)
            VALUES ('FileDownloader', 'Port of etl-tools/FileDownloader: Link HTTP queue (Mako download.*) + SFTP/FTP listing sources to the AssetRisk shares.');
    END

DECLARE @LoaderId INT;

SELECT @LoaderId = Id
    FROM core.LoaderInfo
    WHERE Name = 'FileDownloader';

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
        THROW 51111, N'2026-12-11_AddFileDownloaderSchedule: FileDownloader has a cron line this script does not expect. Nothing changed.', 1;
    END

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderSchedule
            WHERE LoaderId = @LoaderId
    ))
    BEGIN
        INSERT core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName)
            VALUES (@LoaderId, 2, NULL);
    END

INSERT core.LoaderScheduleCron (LoaderId, CronExpression)
    SELECT @LoaderId, n.CronExpression
        FROM @Cron AS n
        WHERE NOT EXISTS (
                SELECT 1
                    FROM core.LoaderScheduleCron AS x
                    WHERE x.LoaderId = @LoaderId
                      AND x.CronExpression = n.CronExpression
              );

COMMIT TRANSACTION;

SELECT li.Name, s.ScheduleSourceId, s.TaskName, s.IsEnabled, c.CronExpression
    FROM core.LoaderInfo AS li
        JOIN core.LoaderSchedule AS s ON s.LoaderId = li.Id
        LEFT JOIN core.LoaderScheduleCron AS c ON c.LoaderId = li.Id
    WHERE li.Name = 'FileDownloader'
    ORDER BY c.CronExpression;
GO
