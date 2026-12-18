-- =============================================================================
-- 011_SeedLoaderSchedules.sql
-- Schedule rows and cron lines for the 25 production loaders. INSERT-IF-MISSING:
-- an existing row or cron line is never changed, so re-running is a no-op and
-- edits made in the table after the first run survive.
--
-- Every row starts on ScheduleSourceId = 1 (TaskScheduler): the \DLP\ task keeps
-- running the loader and the cron lines are idle until the cutover
-- (scripts\Switch-LoadersToDispatcher.ps1). Cron lines are US Central WALL CLOCK
-- all year. Source: the \DLP\ task triggers read 2026-11-27 (spec Part A.12).
-- No rows for PJM or MISO (build-only). GridStatusIO added 2026-12-02 at go-live
-- (re-running this file adds only rows that are missing). Its cron line changed
-- from '10 * * * *' the same day; prod was already seeded, so the change went in
-- by hand (sql/Core/hotfixes/2026-12-02_GridStatusIOCron.sql). Hyperion added
-- 2026-12-04 at go-live: hourly at :15, Central 05-20 (dailies at 05:15, the
-- hourly DailyProduction every run). Re-running adds only its rows.
--
-- 🔒 The owner reviews this before PROD. Requires 009 and 010.
-- =============================================================================

USE DataLoaderPlatform;
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Seed TABLE (LoaderName VARCHAR(150) NOT NULL PRIMARY KEY, TaskName NVARCHAR(260) NOT NULL);
INSERT @Seed (LoaderName, TaskName) VALUES
    ('AGSI',              N'\DLP\AGSI'),
    ('Argus',             N'\DLP\Argus'),
    ('CME',               N'\DLP\CME'),
    ('Criterion',         N'\DLP\Criterion'),
    ('CWG',               N'\DLP\CWG'),
    ('EIA',               N'\DLP\EIA'),
    ('EnergyAspects',     N'\DLP\Energy Aspects'),
    ('EOX',               N'\DLP\EOX'),
    ('EvolutionMarkets',  N'\DLP\Evolution Markets'),
    ('Genscape',          N'\DLP\Genscape'),
    ('GridStatusIO',      N'\DLP\GridStatusIO'),
    ('Hyperion',          N'\DLP\Hyperion'),
    ('ICE',               N'\DLP\ICE'),
    ('IHSPointLogic',     N'\DLP\IHS PointLogic'),
    ('IIR',               N'\DLP\IIR'),
    ('Marex',             N'\DLP\Marex'),
    ('ModernCommodities', N'\DLP\Modern Commodities'),
    ('NGI',               N'\DLP\NGI'),
    ('NGX',               N'\DLP\NGX'),
    ('NUCORE',            N'\DLP\NUCORE'),
    ('OilX',              N'\DLP\OilX'),
    ('OPIS',              N'\DLP\OPIS'),
    ('Platts',            N'\DLP\Platts'),
    ('StormVista',        N'\DLP\Storm Vista'),
    ('Vulcan',            N'\DLP\Vulcan');

DECLARE @Cron TABLE (LoaderName VARCHAR(150) NOT NULL, CronExpression VARCHAR(100) NOT NULL,
                     PRIMARY KEY (LoaderName, CronExpression));
INSERT @Cron (LoaderName, CronExpression) VALUES
    ('AGSI',              '0 12 * * *'),
    ('AGSI',              '30 15 * * *'),
    ('Argus',             '5 16 * * 1-5'),
    ('Argus',             '30 19 * * 1-5'),
    ('CME',               '23 0 * * *'),
    ('Criterion',         '0 5-20 * * *'),
    ('CWG',               '10 5 * * 0-5'),
    ('CWG',               '0 7 * * 0-5'),
    ('CWG',               '1 12 * * 0-5'),
    ('EIA',               '30 22 * * *'),
    ('EnergyAspects',     '0 6 * * *'),
    ('EOX',               '10 10,12,14,16,20 * * 1-5'),
    ('EvolutionMarkets',  '0 14-23 * * *'),
    ('EvolutionMarkets',  '0 0-2 * * *'),
    ('Genscape',          '10 8 * * *'),
    ('GridStatusIO',      '10 0,3,6,9,12,14,15,18,21 * * *'),
    ('Hyperion',          '15 5-20 * * *'),
    ('ICE',               '3,33 15-19 * * 1-5'),
    ('ICE',               '3 20 * * 1-5'),
    ('ICE',               '30 21 * * 1-5'),
    ('IHSPointLogic',     '0 1-23/2 * * *'),
    ('IIR',               '0 18 * * *'),
    ('Marex',             '0 21 * * *'),
    ('ModernCommodities', '0 20 * * *'),
    ('NGI',               '15 19 * * *'),
    ('NGI',               '0 17 1-5 * *'),
    ('NGX',               '6 5 * * 1-5'),
    ('NGX',               '0 19 * * 1-5'),
    ('NUCORE',            '3 6 * * *'),
    ('OilX',              '10 5 * * *'),
    ('OPIS',              '5 17 * * 1-5'),
    ('OPIS',              '35 19 * * 1-5'),
    ('Platts',            '0 5,19,21 * * 1-5'),     -- the task's -06:00 triggers fire 05/19/21 all year; see hotfixes/2026-12-09_PlattsCron.sql
    ('Platts',            '0 17 1-5 * *'),          -- monthly trigger: days 1-5, weekends included
    ('StormVista',        '10 6 * * *'),
    ('Vulcan',            '5 6 * * *');

-- Refuse to seed anything if a name is missing from core.LoaderInfo: a partial
-- seed would leave a loader with no schedule row and no error.
IF EXISTS (SELECT 1 FROM @Seed AS s WHERE NOT EXISTS (SELECT 1 FROM core.LoaderInfo AS li WHERE li.Name = s.LoaderName))
BEGIN
    SELECT s.LoaderName AS MissingFromLoaderInfo
      FROM @Seed AS s
     WHERE NOT EXISTS (SELECT 1 FROM core.LoaderInfo AS li WHERE li.Name = s.LoaderName);
    THROW 51090, N'011_SeedLoaderSchedules: loader name(s) missing from core.LoaderInfo (listed above). Nothing seeded.', 1;
END

BEGIN TRANSACTION;

INSERT core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName)
SELECT li.Id, 1, s.TaskName
  FROM @Seed AS s
  JOIN core.LoaderInfo AS li ON li.Name = s.LoaderName
 WHERE NOT EXISTS (SELECT 1 FROM core.LoaderSchedule AS x WHERE x.LoaderId = li.Id);
DECLARE @SchedulesAdded INT = @@ROWCOUNT;

INSERT core.LoaderScheduleCron (LoaderId, CronExpression)
SELECT li.Id, c.CronExpression
  FROM @Cron AS c
  JOIN core.LoaderInfo AS li ON li.Name = c.LoaderName
 WHERE NOT EXISTS (SELECT 1 FROM core.LoaderScheduleCron AS x
                    WHERE x.LoaderId = li.Id AND x.CronExpression = c.CronExpression);
DECLARE @CronAdded INT = @@ROWCOUNT;

COMMIT TRANSACTION;

SELECT @SchedulesAdded AS SchedulesAdded, @CronAdded AS CronLinesAdded;

SELECT li.Name AS LoaderName, ss.Code AS Source, s.TaskName, s.CatchUpMinutes, s.IsEnabled,
       STRING_AGG(c.CronExpression, ' | ') WITHIN GROUP (ORDER BY c.LoaderScheduleCronId) AS CronLines
  FROM core.LoaderSchedule AS s
  JOIN core.LoaderInfo     AS li ON li.Id = s.LoaderId
  JOIN core.ScheduleSource AS ss ON ss.ScheduleSourceId = s.ScheduleSourceId
  LEFT JOIN core.LoaderScheduleCron AS c ON c.LoaderId = s.LoaderId
 GROUP BY li.Name, ss.Code, s.TaskName, s.CatchUpMinutes, s.IsEnabled
 ORDER BY li.Name;
SET XACT_ABORT OFF;
GO
