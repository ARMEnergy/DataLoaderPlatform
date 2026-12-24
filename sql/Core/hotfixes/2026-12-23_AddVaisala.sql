USE [DataLoaderPlatform];
GO

-- =============================================================================
-- 2026-12-23_AddVaisala.sql
-- Registers the two new Vaisala forecast loaders (design docs/design/Vaisala.md §10, §12):
--   * core.LoaderInfo          'Vaisala3Tier', 'VaisalaXweather'
--   * core.LoaderSchedule      ScheduleSourceId 2 (dispatcher), TaskName NULL (there is no
--                              \DLP\ task to hand over from), registered DISABLED
--   * core.LoaderScheduleCron  ONE line each, US Central wall clock, hourly:
--                                Vaisala3Tier     '50 * * * *'
--                                VaisalaXweather  '55 * * * *'
--                              after the vendors' usual :30-:50 publication minutes, and clear
--                              of the daily 11:00-11:04:30 UTC host stall
--   * no core.AdditionalProcesses rows (new feed: no Mako table, no Mako merge).
--
-- Two loader names on purpose (design §0): separate run locks, schedules, watchdog entries,
-- resume keys and core.Param rows, although both live in src/DataLoader.Misc.
--
-- WHERE IT RUNS  ARMH-OPSDB01 / DataLoaderPlatform. 🔒 PRODUCTION WRITE: run by the owner,
--                by hand, in SSMS.
-- ORDER (§12)    1. sql/Vaisala 001 -> 002 -> 003 against ARMH-OPSDB01 / Misc;
--                2. the three core.Param rows (Vaisala3Tier: ApiUser, ApiKey;
--                   VaisalaXweather: ApiToken), entered by hand; NOT created here, and
--                   never with values in a committed file;
--                3. config committed and pushed: both loaders in Platform:EnabledLoaders,
--                   Platform:Watchdog:Loaders { MaxGapHours: 3 } and RunDeadlineMinutes 50 each;
--                4. scripts\Release.ps1, then scripts\Generate-Launchers.ps1
--                   (Vaisala3Tier.cmd, VaisalaXweather.cmd);
--                5. THIS script. It registers both schedules DISABLED, so nothing starts yet;
--                6. ENABLE (below). The dispatcher starts each loader at its next :50 / :55 slot.
-- IDEMPOTENT     Inserts only what is missing; never changes an existing row (so a re-run
--                cannot undo ENABLE). Refuses (changes nothing) if either loader already has
--                a cron line this script does not know.
-- ENABLE         After the release and Generate-Launchers (both .cmd launchers exist). See the
--                commented block at the end of this file.
-- REVERT         Stop scheduling:  UPDATE core.LoaderSchedule SET IsEnabled = 0
--                                  WHERE LoaderId IN (SELECT Id FROM core.LoaderInfo
--                                                     WHERE Name IN ('Vaisala3Tier', 'VaisalaXweather'));
--                (rows are kept for history; core.LoaderRun/LoadLog reference the loaders by name)
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

-- One row per loader. Description is VARCHAR(1500) in core.LoaderInfo: ASCII only.
DECLARE @Loaders TABLE
(
    Name           VARCHAR(150)  NOT NULL PRIMARY KEY,
    Description    VARCHAR(1500) NOT NULL,
    CronExpression VARCHAR(100)  NOT NULL
);

INSERT INTO @Loaders (Name, Description, CronExpression)
    VALUES ('Vaisala3Tier',
            'Vaisala 3TIER (energy.vaisala.com API v2): hourly renewable power forecasts from source ''3TIER Blend'', every run (vintage) of every visible project, all 14 variables, into Misc.vaisala.Forecast_3TIER_Blend. See docs/design/Vaisala.md.',
            '50 * * * *'),
           ('VaisalaXweather',
            'Vaisala Xweather WeatherDesk (renewables API v2): hourly renewable power forecasts from source ''XWEATHER'', every run (vintage) of every visible project, all 9 variables, into Misc.vaisala.Forecast_xweather. See docs/design/Vaisala.md.',
            '55 * * * *');

DECLARE @Unexpected VARCHAR(150),
        @Msg        NVARCHAR(400);

BEGIN TRANSACTION;

-- Refuse before writing anything if either loader already has a cron line this
-- script does not know (someone changed its schedule by hand; do not stack ours on top).
SELECT TOP (1) @Unexpected = li.Name
    FROM core.LoaderScheduleCron AS c
        JOIN core.LoaderInfo AS li
            ON li.Id = c.LoaderId
        JOIN @Loaders AS l
            ON l.Name = li.Name
    WHERE c.CronExpression <> l.CronExpression
    ORDER BY li.Name;

IF (@Unexpected IS NOT NULL)
    BEGIN
        SET @Msg = N'2026-12-23_AddVaisala: ' + CONVERT(NVARCHAR(150), @Unexpected)
                 + N' has a cron line this script does not expect. Nothing changed.';
        THROW 51125, @Msg, 1;
    END

INSERT INTO core.LoaderInfo (Name, Description)
    SELECT l.Name, l.Description
        FROM @Loaders AS l
        WHERE NOT EXISTS (
                SELECT 1
                    FROM core.LoaderInfo AS li
                    WHERE li.Name = l.Name
              );

-- Registered DISABLED (IsEnabled defaults to 1). Enabling is a separate step, run only
-- once the release with both .cmd launchers exists, so the dispatcher never fails a slot
-- on a missing launcher (that happened to Gaslytics on 2026-12-16).
INSERT INTO core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName, IsEnabled)
    SELECT li.Id, 2, NULL, 0
        FROM @Loaders AS l
            JOIN core.LoaderInfo AS li
                ON li.Name = l.Name
        WHERE NOT EXISTS (
                SELECT 1
                    FROM core.LoaderSchedule AS s
                    WHERE s.LoaderId = li.Id
              );

INSERT INTO core.LoaderScheduleCron (LoaderId, CronExpression)
    SELECT li.Id, l.CronExpression
        FROM @Loaders AS l
            JOIN core.LoaderInfo AS li
                ON li.Name = l.Name
        WHERE NOT EXISTS (
                SELECT 1
                    FROM core.LoaderScheduleCron AS x
                    WHERE x.LoaderId = li.Id
                      AND x.CronExpression = l.CronExpression
              );

COMMIT TRANSACTION;

SELECT li.Name, s.ScheduleSourceId, s.TaskName, s.CatchUpMinutes, s.IsEnabled, c.CronExpression
    FROM core.LoaderInfo AS li
        JOIN core.LoaderSchedule AS s
            ON s.LoaderId = li.Id
        LEFT JOIN core.LoaderScheduleCron AS c
            ON c.LoaderId = li.Id
    WHERE li.Name IN ('Vaisala3Tier', 'VaisalaXweather')
    ORDER BY li.Name, c.CronExpression;
GO

-- =============================================================================
-- ENABLE - run SEPARATELY, only after the release and Generate-Launchers
-- (Vaisala3Tier.cmd and VaisalaXweather.cmd exist) and after the core.Param rows
-- are in place. Left commented so running this file never starts a loader.
-- =============================================================================
-- USE [DataLoaderPlatform];
-- GO
-- UPDATE core.LoaderSchedule
--     SET IsEnabled = 1
--     WHERE LoaderId IN (
--             SELECT Id
--                 FROM core.LoaderInfo
--                 WHERE Name IN ('Vaisala3Tier', 'VaisalaXweather')
--           );
-- GO
