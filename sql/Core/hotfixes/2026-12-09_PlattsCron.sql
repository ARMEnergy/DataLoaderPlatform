-- =============================================================================
-- 2026-12-09_PlattsCron.sql
-- Replaces Platts' seeded cron line '0 5,17,19,20 * * 1-5' with the two lines
-- that reproduce what the \DLP\Platts task actually does (Central wall clock):
--
--     0 5,19,21 * * 1-5     weekdays 05:00, 19:00, 21:00
--     0 17 1-5 * *          17:00 on days 1-5 of every month, weekends included
--
-- Why the seed was wrong (verified on ARMH-OPSDB01 2026-12-09, read-only):
--   * Three of the task's triggers carry a fixed '-06:00' offset in StartBoundary.
--     Task Scheduler resolves that offset ONCE, with the DST rule of the start date,
--     and then fires at the resulting wall clock all year:
--         2021-10-09T04:00:00-06:00  (start date in CDT) -> fires 05:00
--         2024-05-01T20:00:00-06:00  (start date in CDT) -> fires 21:00
--         2022-11-06T19:00:00-06:00  (start date in CST) -> fires 19:00
--     core.LoaderRun_Summary shows 05/19/21 in October (CDT) and December (CST)
--     alike. The seed took 05 from the observed runs but 20 from the literal.
--   * The 17:00 trigger is MONTHLY (ScheduleByMonth, DaysOfMonth 1-5), not weekly:
--     it ran on Sat 2026-12-05, Sun 2026-11-01 and Sat 2026-10-03. The seed put 17
--     into the weekday line, which would run it every weekday and skip days 1-5
--     that fall on a weekend. NGI's '0 17 1-5 * *' is the same form, already live.
--
-- Needed because 011 is insert-if-missing and prod was seeded with the old line.
-- Idempotent: deletes only the exact old line, inserts each new line only if it is
-- missing. Refuses to run if Platts has any OTHER cron line (a hand edit this
-- script does not know about).
-- Safe while Platts is on ScheduleSourceId 1 (nothing reads these rows for it yet);
-- run it BEFORE Switch-LoadersToDispatcher.ps1 -Apply -Loader Platts.
-- 🔒 PROD write: owner only.
-- =============================================================================

USE DataLoaderPlatform;
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @LoaderId INT;

SELECT @LoaderId = li.Id
    FROM core.LoaderInfo AS li
    WHERE li.Name = 'Platts';

IF (@LoaderId IS NULL)
    BEGIN
        THROW 51091, N'2026-12-09_PlattsCron: Platts is not in core.LoaderInfo. Nothing changed.', 1;
    END

IF (EXISTS (
        SELECT 1
            FROM core.LoaderScheduleCron AS c
            WHERE c.LoaderId = @LoaderId
              AND c.CronExpression NOT IN ('0 5,17,19,20 * * 1-5', '0 5,19,21 * * 1-5', '0 17 1-5 * *')
    ))
    BEGIN
        SELECT c.LoaderScheduleCronId, c.CronExpression AS UnexpectedCronLine
            FROM core.LoaderScheduleCron AS c
            WHERE c.LoaderId = @LoaderId
              AND c.CronExpression NOT IN ('0 5,17,19,20 * * 1-5', '0 5,19,21 * * 1-5', '0 17 1-5 * *');
        THROW 51092, N'2026-12-09_PlattsCron: Platts has a cron line this script does not expect (listed above). Nothing changed.', 1;
    END

BEGIN TRANSACTION;

DELETE c
    FROM core.LoaderScheduleCron AS c
    WHERE c.LoaderId = @LoaderId
      AND c.CronExpression = '0 5,17,19,20 * * 1-5';
DECLARE @Deleted INT = @@ROWCOUNT;

INSERT core.LoaderScheduleCron (LoaderId, CronExpression)
    SELECT @LoaderId, n.CronExpression
        FROM (VALUES ('0 5,19,21 * * 1-5'), ('0 17 1-5 * *')) AS n (CronExpression)
        WHERE NOT EXISTS (
                SELECT 1
                    FROM core.LoaderScheduleCron AS x
                    WHERE x.LoaderId = @LoaderId
                      AND x.CronExpression = n.CronExpression
              );
DECLARE @Inserted INT = @@ROWCOUNT;

COMMIT TRANSACTION;

SELECT @Deleted AS CronLinesDeleted, @Inserted AS CronLinesInserted;   -- 1 / 2 on the first run, 0 / 0 after

SELECT li.Name, s.ScheduleSourceId, s.TaskName, c.LoaderScheduleCronId, c.CronExpression
    FROM core.LoaderInfo AS li
        JOIN core.LoaderSchedule AS s ON s.LoaderId = li.Id
        LEFT JOIN core.LoaderScheduleCron AS c ON c.LoaderId = li.Id
    WHERE li.Name = 'Platts'
    ORDER BY c.LoaderScheduleCronId;

SET XACT_ABORT OFF;
GO
