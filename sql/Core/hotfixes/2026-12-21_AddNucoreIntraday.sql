USE [DataLoaderPlatform];
GO

-- =============================================================================
-- 2026-12-21_AddNucoreIntraday.sql
-- Registers the intraday NUCORE loader, NUCORE_Intraday
-- (docs/superpowers/specs/2026-12-21-nucore-intraday-design.md, docs/design/NUCORE.md §8):
--   * core.LoaderInfo          'NUCORE_Intraday'
--   * core.LoaderSchedule      ScheduleSourceId 2 (dispatcher), TaskName NULL (there is no
--                              \DLP\ task), CatchUpMinutes 10: a slot missed by more than
--                              that is not worth running late, because the next one is
--                              never more than 10 minutes away.
--   * core.LoaderScheduleCron  ONE line, US Central wall clock, so it is easy to narrow later:
--                                '*/10 * * * *'   every 10 minutes, all day, every day
--                              The daily NUCORE line '3 6 * * *' is NOT touched.
--   * no core.AdditionalProcesses rows (NUCORE has none either).
--
-- Its own loader name is the point: the dispatcher skips a slot while DataLoader:<name> is
-- held, so if intraday shared the name NUCORE, an intraday run still going at 06:03 would
-- skip the daily run.
--
-- WHERE IT RUNS  ARMH-OPSDB01 / DataLoaderPlatform. 🔒 PROD write: owner only.
-- ORDER          1. the release carrying NucoreIntradayModule and the Loaders:NUCORE_Intraday,
--                   Platform:RunDeadlineMinutes:NUCORE_Intraday and
--                   Platform:Watchdog:Loaders:NUCORE_Intraday config (scripts\Release.ps1);
--                2. scripts\Generate-Launchers.ps1 -LoaderNames NUCORE_Intraday (NUCORE_Intraday.cmd);
--                3. THIS script. It registers the schedule DISABLED, so nothing starts yet;
--                4. ENABLE (below). The dispatcher starts the first run at the next :x0 slot.
-- IDEMPOTENT     Inserts only what is missing. Refuses (changes nothing) if NUCORE_Intraday
--                already has a cron line this script does not know.
-- ENABLE         After the release and Generate-Launchers (NUCORE_Intraday.cmd exists):
--                  UPDATE core.LoaderSchedule SET IsEnabled = 1
--                      WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'NUCORE_Intraday');
-- REVERT         Stop it:          UPDATE core.LoaderSchedule SET IsEnabled = 0
--                                  WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'NUCORE_Intraday');
--                (rows are kept for history; core.LoaderRun/LoadLog reference the loader by name)
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Cron TABLE (CronExpression VARCHAR(100) NOT NULL PRIMARY KEY);

INSERT INTO @Cron (CronExpression)
    VALUES ('*/10 * * * *');

DECLARE @LoaderId INT;

BEGIN TRANSACTION;

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderInfo
            WHERE Name = 'NUCORE_Intraday'
    ))
    BEGIN
        INSERT INTO core.LoaderInfo (Name, Description)
            VALUES ('NUCORE_Intraday', 'NUCORE intraday: NuCore''s current System Date (PositionSummary, PnlExplain, CurveScalars, RtHourlyPositions, TradeBlotterView, ProductSpecCurves) every 10 minutes for the Power P&L Dashboard. Yields to the daily NUCORE run; never settles anything. See docs/design/NUCORE.md section 8.');
    END

SELECT @LoaderId = Id
    FROM core.LoaderInfo
    WHERE Name = 'NUCORE_Intraday';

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
        THROW 51124, N'2026-12-21_AddNucoreIntraday: NUCORE_Intraday has a cron line this script does not expect. Nothing changed.', 1;
    END

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderSchedule
            WHERE LoaderId = @LoaderId
    ))
    BEGIN
        -- Registered DISABLED (IsEnabled defaults to 1). Enabling is a separate step, run only
        -- once NUCORE_Intraday.cmd exists, so the dispatcher never fails a slot on a missing
        -- launcher (that happened to Gaslytics on 2026-12-16).
        INSERT INTO core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName, CatchUpMinutes, IsEnabled)
            VALUES (@LoaderId, 2, NULL, 10, 0);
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

COMMIT TRANSACTION;

SELECT li.Name, s.ScheduleSourceId, s.TaskName, s.CatchUpMinutes, s.IsEnabled, c.CronExpression
    FROM core.LoaderInfo AS li
        JOIN core.LoaderSchedule AS s
            ON s.LoaderId = li.Id
        LEFT JOIN core.LoaderScheduleCron AS c
            ON c.LoaderId = li.Id
    WHERE li.Name IN ('NUCORE', 'NUCORE_Intraday')
    ORDER BY li.Name, c.CronExpression;
GO

-- =============================================================================
-- ENABLE - run SEPARATELY, only after the release and Generate-Launchers
-- (NUCORE_Intraday.cmd exists). Left commented so running this file never starts the loader.
-- =============================================================================
-- USE [DataLoaderPlatform];
-- GO
-- UPDATE core.LoaderSchedule
--     SET IsEnabled = 1
--     WHERE LoaderId = (
--             SELECT Id
--                 FROM core.LoaderInfo
--                 WHERE Name = 'NUCORE_Intraday'
--           );
-- GO
