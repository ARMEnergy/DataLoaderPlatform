-- =============================================================================
-- 2026-12-02_GridStatusIOCron.sql
-- Replaces GridStatusIO's seeded cron line '10 * * * *' with
-- '10 0,3,6,9,12,14,15,18,21 * * *' (Central wall clock), matching 011 and the
-- \DLP\GridStatusIO task. Real-time datasets read once per 3-hour UTC slot, and the
-- day-ahead datasets at 14:00 and 18:00 Central, so the hourly runs between did nothing.
--
-- Needed because 011 is insert-if-missing and prod was seeded with the old line
-- on 2026-12-02. Idempotent: it changes only the old line, and only if it exists.
-- Nothing reads this row until the dispatcher cutover (ScheduleSourceId stays 1).
-- 🔒 PROD write: owner only.
-- =============================================================================

USE DataLoaderPlatform;
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRANSACTION;

UPDATE c
   SET c.CronExpression = '10 0,3,6,9,12,14,15,18,21 * * *'
  FROM core.LoaderScheduleCron AS c
  JOIN core.LoaderInfo AS li ON li.Id = c.LoaderId
 WHERE li.Name = 'GridStatusIO'
   AND c.CronExpression = '10 * * * *'
   AND NOT EXISTS (SELECT 1 FROM core.LoaderScheduleCron AS x
                    WHERE x.LoaderId = c.LoaderId
                      AND x.CronExpression = '10 0,3,6,9,12,14,15,18,21 * * *');

SELECT @@ROWCOUNT AS CronLinesUpdated;   -- 1 on the first run, 0 after

COMMIT TRANSACTION;

SELECT li.Name, s.ScheduleSourceId, s.TaskName, c.CronExpression
  FROM core.LoaderInfo AS li
  JOIN core.LoaderSchedule AS s ON s.LoaderId = li.Id
  LEFT JOIN core.LoaderScheduleCron AS c ON c.LoaderId = li.Id
 WHERE li.Name = 'GridStatusIO';
SET XACT_ABORT OFF;
GO
