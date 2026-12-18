USE [master];
GO

-- =====================================================================================
-- ERCOT 001 - database, [arm] schema, loader access, tables, reference seeds
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first). It starts in [master], creates [ERCOT] if it is
--                  missing, checks its collation and compatibility level, then switches to
--                  [ERCOT].
--                  ⚠ F:\ is 94% full (design §13a item 17). If the DBA wants the data files
--                  elsewhere, pre-create [ERCOT] with COLLATE SQL_Latin1_General_CP1_CI_AS,
--                  compatibility level 130 or higher, and the chosen file locations BEFORE
--                  running this; 001 then only checks the collation and the level. The two
--                  node-price tables reach hundreds of millions of rows.
-- WHAT IT CHANGES  * database ERCOT, COLLATE SQL_Latin1_General_CP1_CI_AS: Mako's collation (P5),
--                    so the Mako.DLP.merge_ercot* procs compare strings across the two
--                    databases with no COLLATE clause; COMPATIBILITY_LEVEL 160 when 001
--                    creates it (003 needs >= 130 for OPENJSON and STRING_SPLIT);
--                  * schema [arm]; database user ARM\sqltask_svc in db_owner (it runs every
--                    DataLoaderPlatform loader and is db_owner in every loader database);
--                  * reference   arm.CentralCalendar (2010-2040, seeded from the 2007 US rule),
--                                arm.FuelMixFuel (the 10 dashboard fuels -> Mako columns);
--                  * data tables arm.ActualSystemLoad                         (§8.1, #22)
--                                arm.LoadForecastWeatherZone, ...StudyArea,
--                                arm.WindPowerForecast, arm.SolarPowerForecast (§8.2, #28 #27 #29 #30)
--                                arm.DamSettlementPointPrice, arm.DamHourlyLmp,
--                                arm.ScedLmp, arm.RtmHubZonePrice, arm.DamHubZonePrice
--                                                                           (§8.3, #14 #42 #44 #12 #13)
--                                arm.FuelMix                                (§8.4, #32)
--                                arm.PriceCorrection, arm.ScedPriceCorrection (§8.6, E1)
--                  * side tables arm.AnnualDocument, arm.FuelMixMonthlyCapacity,
--                                arm.ArchiveDocument (§8.5), arm.ApplyLog, arm.StageHold;
--                  * stage tables arm.<T>_Stage, one per data table (P1).
-- ORDER (§10)      Step 2: 001 -> 002 -> 003 -> 004, BEFORE the release that puts ERCOT in
--                  Platform:EnabledLoaders. Add the database to the backup plan afterwards.
-- RE-RUNNABLE      Every object is creation-guarded; re-running never alters an existing table.
--                  A shape change needs its own hotfix (a TVP change also needs the procs that
--                  use the type dropped first). The two seeds are re-applied on every run (they
--                  converge on the seed; rows the seed does not know are kept).
-- REVERT           999_DropERCOTObjects.sql drops the arm objects (guarded). Dropping the
--                  database itself is a DBA step, by hand.
--
-- Table rules (design §8 preamble, P5): natural-key clustered PK WITH its DST discriminator,
-- key columns NOT NULL, no surrogate Id (Mako keeps its own), and three loader columns that are
-- never part of a TVP:
--   IsDeleted      tombstone. Only the day-mirror applies could set it, and the loader passes
--                  MaxDeleteFraction 0, so in practice only an operator-approved run does.
--   ModifiedAtUtc  stamped by arm.usp_Apply_<T> ONLY on insert, value change, tombstone or
--                  revive, so it means "changed": the merge procs' cursor (R2) walks
--                  IX_<T>_ModifiedAtUtc, whose key is (ModifiedAtUtc, <the natural key>).
--   CreatedAtUtc   set on insert, never updated.
-- Instants are Central DATETIMEOFFSET(0) (design §3); the loader's own stamps are UTC
-- DATETIME2(3), which is the merge contract (Mako dlp_last_update is DATETIME2(3) too).
-- Nullability rule: a value column whose Mako target is NOT NULL is NOT NULL here too (LF
-- values, prices), so a vendor NULL fails its own unit at the stage instead of stalling the
-- shared merge step; value columns Mako allows NULL in stay NULL (ASL, WPP/solar, §7.3).
--
-- Design: docs/design/ERCOT.md §3, §5.9, §7.4, §8 (facts §13a). Vendor facts: docs/apis/ERCOT.md.
-- =====================================================================================

-- The compatibility level is pinned only when 001 creates the database (160 = SQL Server
-- 2022, the server's version, design §13a item 16). A database the DBA pre-created keeps its
-- own level and is only checked below.
IF (DB_ID(N'ERCOT') IS NULL)
    BEGIN
        CREATE DATABASE [ERCOT] COLLATE SQL_Latin1_General_CP1_CI_AS;
        ALTER DATABASE [ERCOT] SET COMPATIBILITY_LEVEL = 160;
    END
GO

-- A pre-existing ERCOT database with another collation would make every cross-database
-- string comparison in the Mako merge procs fail. Stop rather than build on it.
IF (CONVERT(NVARCHAR(128), DATABASEPROPERTYEX(N'ERCOT', 'Collation')) <> N'SQL_Latin1_General_CP1_CI_AS')
    BEGIN
        RAISERROR(N'001 refused: database ERCOT exists with a collation other than SQL_Latin1_General_CP1_CI_AS (Mako''s). Nothing else was changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

-- 003 needs compatibility level 130 or higher: OPENJSON and STRING_SPLIT do not exist below
-- it. A pre-created database at a lower level would let 001 and 002 succeed and 003 fail
-- half-way. Stop here instead; the DBA raises the level (or drops and re-runs) and re-runs 001.
IF (ISNULL((
        SELECT d.compatibility_level
            FROM sys.databases AS d
            WHERE d.name = N'ERCOT'
    ), 0) < 130)
    BEGIN
        RAISERROR(N'001 refused: database ERCOT is missing or has a compatibility level below 130 (OPENJSON and STRING_SPLIT in 003 need 130+). Nothing else was changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

USE [ERCOT];
GO

IF (SCHEMA_ID(N'arm') IS NULL)
    BEGIN
        EXEC (N'CREATE SCHEMA arm AUTHORIZATION dbo');
    END
GO

IF (DATABASE_PRINCIPAL_ID(N'ARM\sqltask_svc') IS NULL)
    BEGIN
        CREATE USER [ARM\sqltask_svc] FOR LOGIN [ARM\sqltask_svc];
    END
GO

IF (ISNULL(IS_ROLEMEMBER(N'db_owner', N'ARM\sqltask_svc'), 0) = 0)
    BEGIN
        ALTER ROLE [db_owner] ADD MEMBER [ARM\sqltask_svc];
    END
GO

-- =====================================================================================
-- Reference tables
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.CentralCalendar - the US Central DST transitions, 2010-2040, from the 2007 rule (§3.2):
-- daylight time from the SECOND Sunday of March 02:00 to the FIRST Sunday of November 02:00.
-- A fixed rule, never a TimeZoneInfo lookup for an ambiguous label (the CWG lesson). Every
-- label -> instant rule in 003 (arm.fn_CentralLabelEnd, arm.fn_CentralInstant), the slot
-- count slots(D) of §5.9 (23 / 25 / 24) and the label checks of every apply read it.
--   DstStartWall    SF 02:00 wall-clock: the spring gap is [DstStartWall, DstStartWall + 1 h)
--   RepeatFromWall  FB 01:00 wall-clock: the repeated hour is [RepeatFromWall, DstEndWall)
--   DstEndWall      FB 02:00 wall-clock: the first CST instant after the repeated hour
-- A year outside 2010-2040 has no row; the applies refuse it (51600/51602) rather than guess.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.CentralCalendar', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.CentralCalendar
        (
            [Year]         SMALLINT NOT NULL,
            SpringForward  DATE     NOT NULL,
            FallBack       DATE     NOT NULL,
            DstStartWall   AS DATEADD(HOUR, 2, CONVERT(DATETIME2(0), SpringForward)),
            RepeatFromWall AS DATEADD(HOUR, 1, CONVERT(DATETIME2(0), FallBack)),
            DstEndWall     AS DATEADD(HOUR, 2, CONVERT(DATETIME2(0), FallBack)),
            CONSTRAINT PK_CentralCalendar PRIMARY KEY CLUSTERED ([Year]),
            CONSTRAINT CK_CentralCalendar_SpringForward CHECK (YEAR(SpringForward) = [Year] AND MONTH(SpringForward) = 3),
            CONSTRAINT CK_CentralCalendar_FallBack CHECK (YEAR(FallBack) = [Year] AND MONTH(FallBack) = 11)
        );
    END
GO

-- Weekday arithmetic is DATEFIRST-independent: 1900-01-07 was a Sunday, so
-- DATEDIFF(DAY, '19000107', d) % 7 is 0 on every Sunday. (7 - dow) % 7 = days to the next
-- Sunday, 0 when d is one.
WITH y AS (
    SELECT CAST(2010 + a.n + 10 * b.n AS SMALLINT) AS [Year]
        FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS a (n)
            CROSS JOIN (VALUES (0), (1), (2), (3)) AS b (n)
        WHERE a.n + 10 * b.n <= 30
),
m AS (
    SELECT y.[Year],
           DATEFROMPARTS(y.[Year], 3, 1) AS Mar1,
           DATEFROMPARTS(y.[Year], 11, 1) AS Nov1
        FROM y
)
MERGE INTO arm.CentralCalendar AS t
USING (
    SELECT m.[Year],
           DATEADD(DAY, 7 + (7 - DATEDIFF(DAY, CONVERT(DATE, '19000107', 112), m.Mar1) % 7) % 7, m.Mar1) AS SpringForward,
           DATEADD(DAY, (7 - DATEDIFF(DAY, CONVERT(DATE, '19000107', 112), m.Nov1) % 7) % 7, m.Nov1) AS FallBack
        FROM m
) AS s
    ON t.[Year] = s.[Year]
WHEN MATCHED AND (t.SpringForward <> s.SpringForward OR t.FallBack <> s.FallBack) THEN
    UPDATE SET
        t.SpringForward = s.SpringForward,
        t.FallBack = s.FallBack
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Year], SpringForward, FallBack)
    VALUES (s.[Year], s.SpringForward, s.FallBack);
GO

-- -------------------------------------------------------------------------------------
-- arm.FuelMixFuel - the dashboard's fuel names -> Mako ercot.Fuel_Mix columns (§8.4, §9.3).
-- arm.vw_Mako_FuelMix pivots arm.FuelMix by MakoColumn. A fuel the dashboard adds later is
-- still stored in arm.FuelMix (long table) but reaches Mako only once a row here names a
-- column AND the view (003) and the Mako table have that column. The two storage
-- sub-series map to the columns EH1 appends.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.FuelMixFuel', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.FuelMixFuel
        (
            Fuel       VARCHAR(40) NOT NULL,
            MakoColumn VARCHAR(50) NULL,
            SortOrder  TINYINT     NOT NULL,
            CONSTRAINT PK_FuelMixFuel PRIMARY KEY CLUSTERED (Fuel)
        );
    END
GO

MERGE INTO arm.FuelMixFuel AS t
USING (
    VALUES ('Coal and Lignite',          'CoalAndLignite',          1),
           ('Hydro',                     'Hydro',                   2),
           ('Natural Gas',               'NaturalGas',              3),
           ('Nuclear',                   'Nuclear',                 4),
           ('Other',                     'Other',                   5),
           ('Power Storage',             'PowerStorage',            6),
           ('Solar',                     'Solar',                   7),
           ('Wind',                      'Wind',                    8),
           ('Power Storage Charging',    'PowerStorageCharging',    9),
           ('Power Storage Discharging', 'PowerStorageDischarging', 10)
) AS s (Fuel, MakoColumn, SortOrder)
    ON t.Fuel = s.Fuel
WHEN MATCHED AND EXISTS (
        SELECT s.MakoColumn COLLATE Latin1_General_BIN2, s.SortOrder
        EXCEPT
        SELECT t.MakoColumn, t.SortOrder
    ) THEN
    UPDATE SET
        t.MakoColumn = s.MakoColumn,
        t.SortOrder = s.SortOrder
WHEN NOT MATCHED BY TARGET THEN
    INSERT (Fuel, MakoColumn, SortOrder)
    VALUES (s.Fuel, s.MakoColumn, s.SortOrder);
GO

-- =====================================================================================
-- §8.1 ASL (NP6-346-CD, legacy #22): one row per (operating day, HE, DSTFlag)
-- =====================================================================================

-- HourEndingAt is the loader's ErcotTime result; arm.usp_Apply_ActualSystemLoad refuses a row
-- whose HourEndingAt differs from arm.fn_CentralLabelEnd (the two rule implementations are
-- cross-checked on every apply). Source 'D' = data endpoint, 'A' = archive repair (R6), with
-- the archive docId.
IF (OBJECT_ID(N'arm.ActualSystemLoad', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ActualSystemLoad
        (
            OperatingDay  DATE              NOT NULL,
            HourEnding    TINYINT           NOT NULL,
            DSTFlag       BIT               NOT NULL,
            HourEndingAt  DATETIMEOFFSET(0) NOT NULL,
            North         DECIMAL(19,6)     NULL,
            South         DECIMAL(19,6)     NULL,
            West          DECIMAL(19,6)     NULL,
            Houston       DECIMAL(19,6)     NULL,
            Total         DECIMAL(19,6)     NULL,
            Source        CHAR(1)           NOT NULL,
            ArchiveDocId  BIGINT            NULL,
            IsDeleted     BIT               NOT NULL CONSTRAINT DF_ActualSystemLoad_IsDeleted DEFAULT (0),
            ModifiedAtUtc DATETIME2(3)      NOT NULL CONSTRAINT DF_ActualSystemLoad_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3)      NOT NULL CONSTRAINT DF_ActualSystemLoad_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ActualSystemLoad PRIMARY KEY CLUSTERED (OperatingDay, HourEnding, DSTFlag),
            CONSTRAINT CK_ActualSystemLoad_HourEnding CHECK (HourEnding BETWEEN 1 AND 24),
            CONSTRAINT CK_ActualSystemLoad_Source CHECK ((Source = 'D' AND ArchiveDocId IS NULL) OR (Source = 'A' AND ArchiveDocId IS NOT NULL))
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ActualSystemLoad')
              AND name = N'IX_ActualSystemLoad_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ActualSystemLoad_ModifiedAtUtc
            ON arm.ActualSystemLoad (ModifiedAtUtc, OperatingDay, HourEnding, DSTFlag);
    END
GO

-- =====================================================================================
-- §8.2 Forecasts: one table per report, one row per (posting, delivery label[, model]).
-- PostedWall is the Central wall-clock posting time to the second; PostedRepeatFlag is E2's
-- discriminator (1 only for the fall-back day's second hour-01 posting, the archive's
-- `_xhr_csv` document, §3.3); PostedAt is the instant (wall + flag, §3.2), cross-checked
-- against arm.fn_CentralInstant on every apply. Vintages are immutable: the applies upsert and
-- never tombstone (§7.4).
-- =====================================================================================

-- NP3-565-CD (#28): 8 models x 192 (+1 on the fall-back day) delivery hours per posting.
IF (OBJECT_ID(N'arm.LoadForecastWeatherZone', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.LoadForecastWeatherZone
        (
            PostedWall       DATETIME2(0)      NOT NULL,
            PostedRepeatFlag BIT               NOT NULL,
            DeliveryDate     DATE              NOT NULL,
            HourEnding       TINYINT           NOT NULL,
            DSTFlag          BIT               NOT NULL,
            Model            VARCHAR(8)        NOT NULL,
            PostedAt         DATETIMEOFFSET(0) NOT NULL,
            Coast            DECIMAL(19,6)     NOT NULL,
            East             DECIMAL(19,6)     NOT NULL,
            FarWest          DECIMAL(19,6)     NOT NULL,
            North            DECIMAL(19,6)     NOT NULL,
            NorthCentral     DECIMAL(19,6)     NOT NULL,
            SouthCentral     DECIMAL(19,6)     NOT NULL,
            Southern         DECIMAL(19,6)     NOT NULL,
            West             DECIMAL(19,6)     NOT NULL,
            SystemTotal      DECIMAL(19,6)     NOT NULL,
            InUseFlag        BIT               NOT NULL,
            Source           CHAR(1)           NOT NULL,
            ArchiveDocId     BIGINT            NULL,
            IsDeleted        BIT               NOT NULL CONSTRAINT DF_LoadForecastWeatherZone_IsDeleted DEFAULT (0),
            ModifiedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_LoadForecastWeatherZone_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_LoadForecastWeatherZone_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_LoadForecastWeatherZone PRIMARY KEY CLUSTERED (PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model),
            CONSTRAINT CK_LoadForecastWeatherZone_HourEnding CHECK (HourEnding BETWEEN 1 AND 24),
            CONSTRAINT CK_LoadForecastWeatherZone_Source CHECK ((Source = 'D' AND ArchiveDocId IS NULL) OR (Source = 'A' AND ArchiveDocId IS NOT NULL))
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.LoadForecastWeatherZone')
              AND name = N'IX_LoadForecastWeatherZone_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_LoadForecastWeatherZone_ModifiedAtUtc
            ON arm.LoadForecastWeatherZone (ModifiedAtUtc, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model);
    END
GO

-- NP3-566-CD (#27): 4 models x 192 delivery hours; NO 25th hour on the fall-back day.
IF (OBJECT_ID(N'arm.LoadForecastStudyArea', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.LoadForecastStudyArea
        (
            PostedWall       DATETIME2(0)      NOT NULL,
            PostedRepeatFlag BIT               NOT NULL,
            DeliveryDate     DATE              NOT NULL,
            HourEnding       TINYINT           NOT NULL,
            DSTFlag          BIT               NOT NULL,
            Model            VARCHAR(8)        NOT NULL,
            PostedAt         DATETIMEOFFSET(0) NOT NULL,
            Valley           DECIMAL(19,6)     NOT NULL,
            Source           CHAR(1)           NOT NULL,
            ArchiveDocId     BIGINT            NULL,
            IsDeleted        BIT               NOT NULL CONSTRAINT DF_LoadForecastStudyArea_IsDeleted DEFAULT (0),
            ModifiedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_LoadForecastStudyArea_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_LoadForecastStudyArea_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_LoadForecastStudyArea PRIMARY KEY CLUSTERED (PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model),
            CONSTRAINT CK_LoadForecastStudyArea_HourEnding CHECK (HourEnding BETWEEN 1 AND 24),
            CONSTRAINT CK_LoadForecastStudyArea_Source CHECK ((Source = 'D' AND ArchiveDocId IS NULL) OR (Source = 'A' AND ArchiveDocId IS NOT NULL))
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.LoadForecastStudyArea')
              AND name = N'IX_LoadForecastStudyArea_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_LoadForecastStudyArea_ModifiedAtUtc
            ON arm.LoadForecastStudyArea (ModifiedAtUtc, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model);
    END
GO

-- NP4-742-CD (#29): the 25 vendor value fields in the API's (= Mako's) order. gen* and
-- HSLSystemWide are NULL for future hours (API §4.4) and stay NULL.
IF (OBJECT_ID(N'arm.WindPowerForecast', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.WindPowerForecast
        (
            PostedWall       DATETIME2(0)      NOT NULL,
            PostedRepeatFlag BIT               NOT NULL,
            DeliveryDate     DATE              NOT NULL,
            HourEnding       TINYINT           NOT NULL,
            DSTFlag          BIT               NOT NULL,
            PostedAt         DATETIMEOFFSET(0) NOT NULL,
            GenSystemWide    DECIMAL(19,6)     NULL,
            COPHSLSystemWide DECIMAL(19,6)     NULL,
            STWPFSystemWide  DECIMAL(19,6)     NULL,
            WGRPPSystemWide  DECIMAL(19,6)     NULL,
            GenPanhandle     DECIMAL(19,6)     NULL,
            COPHSLPanhandle  DECIMAL(19,6)     NULL,
            STWPFPanhandle   DECIMAL(19,6)     NULL,
            WGRPPPanhandle   DECIMAL(19,6)     NULL,
            GenCoastal       DECIMAL(19,6)     NULL,
            COPHSLCoastal    DECIMAL(19,6)     NULL,
            STWPFCoastal     DECIMAL(19,6)     NULL,
            WGRPPCoastal     DECIMAL(19,6)     NULL,
            GenSouth         DECIMAL(19,6)     NULL,
            COPHSLSouth      DECIMAL(19,6)     NULL,
            STWPFSouth       DECIMAL(19,6)     NULL,
            WGRPPSouth       DECIMAL(19,6)     NULL,
            GenWest          DECIMAL(19,6)     NULL,
            COPHSLWest       DECIMAL(19,6)     NULL,
            STWPFWest        DECIMAL(19,6)     NULL,
            WGRPPWest        DECIMAL(19,6)     NULL,
            GenNorth         DECIMAL(19,6)     NULL,
            COPHSLNorth      DECIMAL(19,6)     NULL,
            STWPFNorth       DECIMAL(19,6)     NULL,
            WGRPPNorth       DECIMAL(19,6)     NULL,
            HSLSystemWide    DECIMAL(19,6)     NULL,
            Source           CHAR(1)           NOT NULL,
            ArchiveDocId     BIGINT            NULL,
            IsDeleted        BIT               NOT NULL CONSTRAINT DF_WindPowerForecast_IsDeleted DEFAULT (0),
            ModifiedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_WindPowerForecast_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_WindPowerForecast_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_WindPowerForecast PRIMARY KEY CLUSTERED (PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag),
            CONSTRAINT CK_WindPowerForecast_HourEnding CHECK (HourEnding BETWEEN 1 AND 24),
            CONSTRAINT CK_WindPowerForecast_Source CHECK ((Source = 'D' AND ArchiveDocId IS NULL) OR (Source = 'A' AND ArchiveDocId IS NOT NULL))
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.WindPowerForecast')
              AND name = N'IX_WindPowerForecast_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_WindPowerForecast_ModifiedAtUtc
            ON arm.WindPowerForecast (ModifiedAtUtc, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag);
    END
GO

-- NP4-745-CD (#30): the 29 vendor value fields in the API's (= Mako's) order. Night hours are
-- 0, not NULL; gen* and HSLSystemWide are NULL for future hours.
IF (OBJECT_ID(N'arm.SolarPowerForecast', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.SolarPowerForecast
        (
            PostedWall        DATETIME2(0)      NOT NULL,
            PostedRepeatFlag  BIT               NOT NULL,
            DeliveryDate      DATE              NOT NULL,
            HourEnding        TINYINT           NOT NULL,
            DSTFlag           BIT               NOT NULL,
            PostedAt          DATETIMEOFFSET(0) NOT NULL,
            GenSystemWide     DECIMAL(19,6)     NULL,
            COPHSLSystemWide  DECIMAL(19,6)     NULL,
            STPPFSystemWide   DECIMAL(19,6)     NULL,
            PVGRPPSystemWide  DECIMAL(19,6)     NULL,
            GenCenterWest     DECIMAL(19,6)     NULL,
            COPHSLCenterWest  DECIMAL(19,6)     NULL,
            STPPFCenterWest   DECIMAL(19,6)     NULL,
            PVGRPPCenterWest  DECIMAL(19,6)     NULL,
            GenNorthWest      DECIMAL(19,6)     NULL,
            COPHSLNorthWest   DECIMAL(19,6)     NULL,
            STPPFNorthWest    DECIMAL(19,6)     NULL,
            PVGRPPNorthWest   DECIMAL(19,6)     NULL,
            GenFarWest        DECIMAL(19,6)     NULL,
            COPHSLFarWest     DECIMAL(19,6)     NULL,
            STPPFFarWest      DECIMAL(19,6)     NULL,
            PVGRPPFarWest     DECIMAL(19,6)     NULL,
            GenFarEast        DECIMAL(19,6)     NULL,
            COPHSLFarEast     DECIMAL(19,6)     NULL,
            STPPFFarEast      DECIMAL(19,6)     NULL,
            PVGRPPFarEast     DECIMAL(19,6)     NULL,
            GenSouthEast      DECIMAL(19,6)     NULL,
            COPHSLSouthEast   DECIMAL(19,6)     NULL,
            STPPFSouthEast    DECIMAL(19,6)     NULL,
            PVGRPPSouthEast   DECIMAL(19,6)     NULL,
            GenCenterEast     DECIMAL(19,6)     NULL,
            COPHSLCenterEast  DECIMAL(19,6)     NULL,
            STPPFCenterEast   DECIMAL(19,6)     NULL,
            PVGRPPCenterEast  DECIMAL(19,6)     NULL,
            HSLSystemWide     DECIMAL(19,6)     NULL,
            Source            CHAR(1)           NOT NULL,
            ArchiveDocId      BIGINT            NULL,
            IsDeleted         BIT               NOT NULL CONSTRAINT DF_SolarPowerForecast_IsDeleted DEFAULT (0),
            ModifiedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_SolarPowerForecast_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_SolarPowerForecast_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_SolarPowerForecast PRIMARY KEY CLUSTERED (PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag),
            CONSTRAINT CK_SolarPowerForecast_HourEnding CHECK (HourEnding BETWEEN 1 AND 24),
            CONSTRAINT CK_SolarPowerForecast_Source CHECK ((Source = 'D' AND ArchiveDocId IS NULL) OR (Source = 'A' AND ArchiveDocId IS NOT NULL))
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.SolarPowerForecast')
              AND name = N'IX_SolarPowerForecast_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_SolarPowerForecast_ModifiedAtUtc
            ON arm.SolarPowerForecast (ModifiedAtUtc, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag);
    END
GO

-- =====================================================================================
-- §8.3 Node and hub prices. Prices are DECIMAL(12,2), NOT NULL: the row builder refuses
-- more than 2 dp (ER3: the views' REAL/FLOAT round-trip is exact only for 2-dp values).
-- The two node-price tables store labels only (volume); arm.vw_DamHourlyLmp / vw_ScedLmp
-- derive the instant through arm.CentralCalendar.
-- =====================================================================================

-- NP4-190-CD (#14): ~25-27.4k rows a day (28,250 on a fall-back day).
IF (OBJECT_ID(N'arm.DamSettlementPointPrice', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DamSettlementPointPrice
        (
            DeliveryDate    DATE          NOT NULL,
            HourEnding      TINYINT       NOT NULL,
            DSTFlag         BIT           NOT NULL,
            SettlementPoint VARCHAR(50)   NOT NULL,
            Price           DECIMAL(12,2) NOT NULL,
            IsDeleted       BIT           NOT NULL CONSTRAINT DF_DamSettlementPointPrice_IsDeleted DEFAULT (0),
            ModifiedAtUtc   DATETIME2(3)  NOT NULL CONSTRAINT DF_DamSettlementPointPrice_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc    DATETIME2(3)  NOT NULL CONSTRAINT DF_DamSettlementPointPrice_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DamSettlementPointPrice PRIMARY KEY CLUSTERED (DeliveryDate, HourEnding, DSTFlag, SettlementPoint),
            CONSTRAINT CK_DamSettlementPointPrice_HourEnding CHECK (HourEnding BETWEEN 1 AND 24)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DamSettlementPointPrice')
              AND name = N'IX_DamSettlementPointPrice_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DamSettlementPointPrice_ModifiedAtUtc
            ON arm.DamSettlementPointPrice (ModifiedAtUtc, DeliveryDate, HourEnding, DSTFlag, SettlementPoint)
            INCLUDE (Price, IsDeleted);
    END
GO

-- NP4-183-CD (#42): ~474.7k rows a day; PAGE (P5). The ModifiedAtUtc index covers the merge
-- view (Lmp, IsDeleted INCLUDEd), so the R2 cursor walk does no key lookups.
IF (OBJECT_ID(N'arm.DamHourlyLmp', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DamHourlyLmp
        (
            DeliveryDate  DATE          NOT NULL,
            HourEnding    TINYINT       NOT NULL,
            DSTFlag       BIT           NOT NULL,
            BusName       VARCHAR(150)  NOT NULL,
            Lmp           DECIMAL(12,2) NOT NULL,
            IsDeleted     BIT           NOT NULL CONSTRAINT DF_DamHourlyLmp_IsDeleted DEFAULT (0),
            ModifiedAtUtc DATETIME2(3)  NOT NULL CONSTRAINT DF_DamHourlyLmp_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_DamHourlyLmp_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DamHourlyLmp PRIMARY KEY CLUSTERED (DeliveryDate, HourEnding, DSTFlag, BusName)
                WITH (DATA_COMPRESSION = PAGE),
            CONSTRAINT CK_DamHourlyLmp_HourEnding CHECK (HourEnding BETWEEN 1 AND 24)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DamHourlyLmp')
              AND name = N'IX_DamHourlyLmp_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DamHourlyLmp_ModifiedAtUtc
            ON arm.DamHourlyLmp (ModifiedAtUtc, DeliveryDate, HourEnding, DSTFlag, BusName)
            INCLUDE (Lmp, IsDeleted)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

-- NP6-788-CD (#44): ~340k rows a day; PAGE. The verified key (API §3.5): inside the repeated
-- hour the wall-clock timestamps recur with RepeatHourFlag 1, some identical to the second.
IF (OBJECT_ID(N'arm.ScedLmp', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ScedLmp
        (
            ScedTimestamp   DATETIME2(0)  NOT NULL,
            RepeatHourFlag  BIT           NOT NULL,
            SettlementPoint VARCHAR(50)   NOT NULL,
            Lmp             DECIMAL(12,2) NOT NULL,
            IsDeleted       BIT           NOT NULL CONSTRAINT DF_ScedLmp_IsDeleted DEFAULT (0),
            ModifiedAtUtc   DATETIME2(3)  NOT NULL CONSTRAINT DF_ScedLmp_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc    DATETIME2(3)  NOT NULL CONSTRAINT DF_ScedLmp_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ScedLmp PRIMARY KEY CLUSTERED (ScedTimestamp, RepeatHourFlag, SettlementPoint)
                WITH (DATA_COMPRESSION = PAGE)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ScedLmp')
              AND name = N'IX_ScedLmp_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ScedLmp_ModifiedAtUtc
            ON arm.ScedLmp (ModifiedAtUtc, ScedTimestamp, RepeatHourFlag, SettlementPoint)
            INCLUDE (Lmp, IsDeleted)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

-- NP6-785-ER (#12): the annual MIS file's rows. The type separates LZ from LZEW (API §3.1).
-- DocId = the document that last inserted or changed the row (a scope parameter of the
-- apply, not a TVP column); arm.AnnualDocument lists every applied document.
IF (OBJECT_ID(N'arm.RtmHubZonePrice', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.RtmHubZonePrice
        (
            DeliveryDate        DATE          NOT NULL,
            DeliveryHour        TINYINT       NOT NULL,
            DeliveryInterval    TINYINT       NOT NULL,
            RepeatedHourFlag    BIT           NOT NULL,
            SettlementPointName VARCHAR(50)   NOT NULL,
            SettlementPointType VARCHAR(10)   NOT NULL,
            Price               DECIMAL(12,2) NOT NULL,
            DocId               BIGINT        NOT NULL,
            IsDeleted           BIT           NOT NULL CONSTRAINT DF_RtmHubZonePrice_IsDeleted DEFAULT (0),
            ModifiedAtUtc       DATETIME2(3)  NOT NULL CONSTRAINT DF_RtmHubZonePrice_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc        DATETIME2(3)  NOT NULL CONSTRAINT DF_RtmHubZonePrice_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_RtmHubZonePrice PRIMARY KEY CLUSTERED
                (DeliveryDate, DeliveryHour, DeliveryInterval, RepeatedHourFlag, SettlementPointName, SettlementPointType),
            CONSTRAINT CK_RtmHubZonePrice_Labels CHECK (DeliveryHour BETWEEN 1 AND 24 AND DeliveryInterval BETWEEN 1 AND 4)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.RtmHubZonePrice')
              AND name = N'IX_RtmHubZonePrice_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_RtmHubZonePrice_ModifiedAtUtc
            ON arm.RtmHubZonePrice (ModifiedAtUtc, DeliveryDate, DeliveryHour, DeliveryInterval, RepeatedHourFlag, SettlementPointName, SettlementPointType);
    END
GO

-- NP4-180-ER (#13): 15 hubs/zones, no type column, no LZEW (API §3.2).
IF (OBJECT_ID(N'arm.DamHubZonePrice', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DamHubZonePrice
        (
            DeliveryDate     DATE          NOT NULL,
            HourEnding       TINYINT       NOT NULL,
            RepeatedHourFlag BIT           NOT NULL,
            SettlementPoint  VARCHAR(50)   NOT NULL,
            Price            DECIMAL(12,2) NOT NULL,
            DocId            BIGINT        NOT NULL,
            IsDeleted        BIT           NOT NULL CONSTRAINT DF_DamHubZonePrice_IsDeleted DEFAULT (0),
            ModifiedAtUtc    DATETIME2(3)  NOT NULL CONSTRAINT DF_DamHubZonePrice_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc     DATETIME2(3)  NOT NULL CONSTRAINT DF_DamHubZonePrice_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DamHubZonePrice PRIMARY KEY CLUSTERED (DeliveryDate, HourEnding, RepeatedHourFlag, SettlementPoint),
            CONSTRAINT CK_DamHubZonePrice_HourEnding CHECK (HourEnding BETWEEN 1 AND 24)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DamHubZonePrice')
              AND name = N'IX_DamHubZonePrice_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DamHubZonePrice_ModifiedAtUtc
            ON arm.DamHubZonePrice (ModifiedAtUtc, DeliveryDate, HourEnding, RepeatedHourFlag, SettlementPoint);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.AnnualDocument - one row per APPLIED annual MIS document (R1: DocID + ConstructedName
-- time is the version token, §5.6). The annual applies refuse (51605) a DocId lower than the
-- highest one applied for the same (report, year), so an out-of-order list never rolls a year
-- back. PublishDateText is stored verbatim and never parsed (§3.4: its offset is TODAY's).
-- PublishedAt is derived in SQL from PublishedWall (NULL inside the fall-back repeated hour).
-- FileRows = the design's "Rows" (renamed: ROWS is a keyword).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.AnnualDocument', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.AnnualDocument
        (
            ReportTypeId    INT               NOT NULL,   -- 13061 RTM (NP6-785-ER), 13060 DAM (NP4-180-ER)
            DocId           BIGINT            NOT NULL,
            [Year]          SMALLINT          NOT NULL,
            FriendlyName    VARCHAR(200)      NOT NULL,
            ConstructedName VARCHAR(300)      NOT NULL,
            PublishedWall   DATETIME2(3)      NOT NULL,   -- ConstructedName's Central wall-clock time
            PublishedAt     DATETIMEOFFSET(0) NULL,
            PublishDateText VARCHAR(40)       NULL,
            ContentSize     BIGINT            NULL,
            FileRows        INT               NOT NULL,
            Inserted        INT               NOT NULL,
            Updated         INT               NOT NULL,
            Tombstoned      INT               NOT NULL,
            LoadedAtUtc     DATETIME2(3)      NOT NULL,
            CONSTRAINT PK_AnnualDocument PRIMARY KEY CLUSTERED (ReportTypeId, DocId),
            CONSTRAINT CK_AnnualDocument_ReportTypeId CHECK (ReportTypeId IN (13060, 13061))
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.AnnualDocument')
              AND name = N'IX_AnnualDocument_Year'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_AnnualDocument_Year
            ON arm.AnnualDocument (ReportTypeId, [Year], DocId)
            INCLUDE (PublishedWall, LoadedAtUtc);
    END
GO

-- =====================================================================================
-- §8.4 Fuel mix (#32, dashboard)
-- =====================================================================================

-- GenDateTime is the dashboard's timestamp key stored VERBATIM with its offset (§5.7). It is
-- not called a start or an end. The offset makes the fall-back hour's two 01:xx intervals
-- distinct keys (DATETIMEOFFSET compares instants). LastUpdated = the body's lastUpdated of
-- the read that last inserted or changed the row (a scope parameter, not a TVP column).
-- A fuel missing from an interval has NO row, never 0 (decision C).
IF (OBJECT_ID(N'arm.FuelMix', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.FuelMix
        (
            GenDateTime   DATETIMEOFFSET(0) NOT NULL,
            Fuel          VARCHAR(40)       NOT NULL,
            Gen           DECIMAL(19,6)     NOT NULL,
            LastUpdated   DATETIMEOFFSET(0) NOT NULL,
            IsDeleted     BIT               NOT NULL CONSTRAINT DF_FuelMix_IsDeleted DEFAULT (0),
            ModifiedAtUtc DATETIME2(3)      NOT NULL CONSTRAINT DF_FuelMix_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3)      NOT NULL CONSTRAINT DF_FuelMix_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_FuelMix PRIMARY KEY CLUSTERED (GenDateTime, Fuel)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.FuelMix')
              AND name = N'IX_FuelMix_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_FuelMix_ModifiedAtUtc
            ON arm.FuelMix (ModifiedAtUtc, GenDateTime, Fuel);
    END
GO

-- monthlyCapacity of the body, for the Central month of lastUpdated. arm-only (ER9): no Mako
-- target, so no IsDeleted and no ModifiedAtUtc index. Upserted by arm.usp_Apply_FuelMix from
-- its @MonthlyCapacityJson scope parameter.
IF (OBJECT_ID(N'arm.FuelMixMonthlyCapacity', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.FuelMixMonthlyCapacity
        (
            [Month]       DATE              NOT NULL,   -- first day of the Central month
            Fuel          VARCHAR(40)       NOT NULL,
            CapacityMw    DECIMAL(19,3)     NOT NULL,
            LastUpdated   DATETIMEOFFSET(0) NOT NULL,
            ModifiedAtUtc DATETIME2(3)      NOT NULL CONSTRAINT DF_FuelMixMonthlyCapacity_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3)      NOT NULL CONSTRAINT DF_FuelMixMonthlyCapacity_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_FuelMixMonthlyCapacity PRIMARY KEY CLUSTERED ([Month], Fuel),
            CONSTRAINT CK_FuelMixMonthlyCapacity_Month CHECK (DAY([Month]) = 1)
        );
    END
GO

-- =====================================================================================
-- §8.5 Archive provenance
-- =====================================================================================

-- One row per archive document a unit loaded rows from: the fall-back pair (E2, UsedFor
-- 'fallback') and the R6 repairs ('repair'). Written by arm.usp_RecordArchiveDocuments, which
-- the ASL and forecast applies call with their @ArchiveDocumentsJson scope parameter in the
-- same transaction; every staged row with Source 'A' must reference a row here.
-- PostDatetimeWall keeps the list's milliseconds; the posting key is it truncated to seconds.
IF (OBJECT_ID(N'arm.ArchiveDocument', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ArchiveDocument
        (
            Emil             VARCHAR(20)  NOT NULL,   -- e.g. NP3-565-CD
            DocId            BIGINT       NOT NULL,
            FriendlyName     VARCHAR(200) NOT NULL,
            PostDatetimeWall DATETIME2(3) NOT NULL,
            IsRepeatPosting  BIT          NOT NULL,   -- 1 = the `_xhr_csv` document (PostedRepeatFlag 1)
            UsedFor          VARCHAR(20)  NOT NULL,
            FileRows         INT          NULL,
            LoadedAtUtc      DATETIME2(3) NOT NULL,
            CONSTRAINT PK_ArchiveDocument PRIMARY KEY CLUSTERED (Emil, DocId),
            CONSTRAINT CK_ArchiveDocument_UsedFor CHECK (UsedFor IN ('fallback', 'repair'))
        );
    END
GO

-- =====================================================================================
-- §8.6 Price corrections (E1). Never applied to the node-price tables.
-- =====================================================================================

-- DAM `spp`, DAM `eblmp`, RTM `spp`: delivery-labelled. PointName = SettlementPoint,
-- ElectricBusName or SettlementPointName; PointType = '' when the endpoint has none;
-- DeliveryInterval = 0 when the endpoint has none. PriceCorrectionWall stays in the key until
-- an all-history pull shows no price is corrected twice (§5.8). PriceCorrectionAt is NULL
-- inside the fall-back repeated hour (ambiguous wall-clock, no flag).
IF (OBJECT_ID(N'arm.PriceCorrection', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.PriceCorrection
        (
            Endpoint            VARCHAR(40)       NOT NULL,
            DeliveryDate        DATE              NOT NULL,
            DeliveryHour        TINYINT           NOT NULL,
            DeliveryInterval    TINYINT           NOT NULL,
            DSTFlag             BIT               NOT NULL,
            PointName           VARCHAR(150)      NOT NULL,
            PointType           VARCHAR(10)       NOT NULL,
            PriceCorrectionWall DATETIME2(0)      NOT NULL,
            PriceOriginal       DECIMAL(12,2)     NOT NULL,
            PriceCorrected      DECIMAL(12,2)     NOT NULL,
            PriceCorrectionAt   DATETIMEOFFSET(0) NULL,
            IsDeleted           BIT               NOT NULL CONSTRAINT DF_PriceCorrection_IsDeleted DEFAULT (0),
            ModifiedAtUtc       DATETIME2(3)      NOT NULL CONSTRAINT DF_PriceCorrection_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc        DATETIME2(3)      NOT NULL CONSTRAINT DF_PriceCorrection_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_PriceCorrection PRIMARY KEY CLUSTERED
                (Endpoint, DeliveryDate, DeliveryHour, DeliveryInterval, DSTFlag, PointName, PointType, PriceCorrectionWall),
            CONSTRAINT CK_PriceCorrection_Labels CHECK (DeliveryHour BETWEEN 1 AND 24 AND DeliveryInterval BETWEEN 0 AND 4)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.PriceCorrection')
              AND name = N'IX_PriceCorrection_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_PriceCorrection_ModifiedAtUtc
            ON arm.PriceCorrection (ModifiedAtUtc, Endpoint, DeliveryDate, DeliveryHour, DeliveryInterval, DSTFlag, PointName, PointType, PriceCorrectionWall);
    END
GO

-- The apply's scope is (Endpoint, PriceCorrectionWall range): this makes it a seek.
IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.PriceCorrection')
              AND name = N'IX_PriceCorrection_Wall'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_PriceCorrection_Wall
            ON arm.PriceCorrection (Endpoint, PriceCorrectionWall)
            INCLUDE (IsDeleted);
    END
GO

-- RTM `splmp`: SCED-keyed, no delivery date (§13a item 9). RepeatHourFlag = the CSV's DSTFlag.
IF (OBJECT_ID(N'arm.ScedPriceCorrection', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ScedPriceCorrection
        (
            ScedTimestamp       DATETIME2(0)      NOT NULL,
            RepeatHourFlag      BIT               NOT NULL,
            SettlementPoint     VARCHAR(50)       NOT NULL,
            PriceCorrectionWall DATETIME2(0)      NOT NULL,
            LmpOriginal         DECIMAL(12,2)     NOT NULL,
            LmpCorrected        DECIMAL(12,2)     NOT NULL,
            PriceCorrectionAt   DATETIMEOFFSET(0) NULL,
            IsDeleted           BIT               NOT NULL CONSTRAINT DF_ScedPriceCorrection_IsDeleted DEFAULT (0),
            ModifiedAtUtc       DATETIME2(3)      NOT NULL CONSTRAINT DF_ScedPriceCorrection_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc        DATETIME2(3)      NOT NULL CONSTRAINT DF_ScedPriceCorrection_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ScedPriceCorrection PRIMARY KEY CLUSTERED (ScedTimestamp, RepeatHourFlag, SettlementPoint, PriceCorrectionWall)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ScedPriceCorrection')
              AND name = N'IX_ScedPriceCorrection_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ScedPriceCorrection_ModifiedAtUtc
            ON arm.ScedPriceCorrection (ModifiedAtUtc, ScedTimestamp, RepeatHourFlag, SettlementPoint, PriceCorrectionWall);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ScedPriceCorrection')
              AND name = N'IX_ScedPriceCorrection_Wall'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ScedPriceCorrection_Wall
            ON arm.ScedPriceCorrection (PriceCorrectionWall)
            INCLUDE (IsDeleted);
    END
GO

-- =====================================================================================
-- Logs
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.ApplyLog - one row per committed apply, written in the apply's own transaction.
-- arm.usp_ValidateLoad reads it for the checks no data row can answer: the corrections pass
-- age (check 7: an empty correction window leaves no data row) and the fuel-mix lastUpdated
-- age (check 6). ScopeKey = the corrections endpoint; ScopeFrom/ScopeTo = the scope bounds as
-- wall-clock DATETIME2 (a date scope is stored as its 00:00); SourceStampAt = fuel-mix
-- lastUpdated or the annual PublishedAt. Small (~100k rows a year); no retention.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.ApplyLog', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ApplyLog
        (
            TableName     NVARCHAR(128)     NOT NULL,
            AppliedAtUtc  DATETIME2(3)      NOT NULL,
            LoadToken     UNIQUEIDENTIFIER  NOT NULL,
            ScopeKey      VARCHAR(40)       NULL,
            ScopeFrom     DATETIME2(0)      NULL,
            ScopeTo       DATETIME2(0)      NULL,
            SourceStampAt DATETIMEOFFSET(0) NULL,
            StagedRows    INT               NOT NULL,
            Inserted      INT               NOT NULL,
            Updated       INT               NOT NULL,
            Tombstoned    INT               NOT NULL,
            Detail        NVARCHAR(400)     NULL,
            CONSTRAINT PK_ApplyLog PRIMARY KEY CLUSTERED (TableName, AppliedAtUtc, LoadToken)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.StageHold - one row per shrink-guard trip (51603). The apply rolls back, records the
-- trip here, then raises 51603; the loader KEEPS that token's stage rows for diagnosis
-- (StagedScopeWriter.KeepsStage). arm.usp_ValidateLoad reports recent trips. Stage rows are
-- still swept after StaleStageHours; this row stays as history.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.StageHold', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.StageHold
        (
            LoadToken         UNIQUEIDENTIFIER NOT NULL,
            TableName         NVARCHAR(128)    NOT NULL,
            Scope             NVARCHAR(400)    NOT NULL,
            LiveRows          INT              NOT NULL,   -- S: live rows in the scope
            StagedRows        INT              NOT NULL,   -- N: rows the read returned
            DeleteRows        INT              NOT NULL,   -- Del: live keys the apply would tombstone
            MaxDeleteFraction DECIMAL(9,6)     NOT NULL,
            HeldAtUtc         DATETIME2(3)     NOT NULL CONSTRAINT DF_StageHold_HeldAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_StageHold PRIMARY KEY CLUSTERED (LoadToken)
        );
    END
GO

-- =====================================================================================
-- Stage tables (P1, §8.7). A unit stages under its own LoadToken; nothing reaches a data
-- table until arm.usp_Apply_<T> runs once for the whole token. Columns = the TVP columns of
-- 002 in the same order, + LoadToken first and StagedAt last. PK (LoadToken, natural key):
-- a duplicate key inside one unit fails at the stage. arm.usp_Stage_<T> sweeps tokens older
-- than StaleStageHours (24 h) via StagedAt. The two node-price stages are PAGE compressed.
-- =====================================================================================
IF (OBJECT_ID(N'arm.ActualSystemLoad_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ActualSystemLoad_Stage
        (
            LoadToken    UNIQUEIDENTIFIER  NOT NULL,
            OperatingDay DATE              NOT NULL,
            HourEnding   TINYINT           NOT NULL,
            DSTFlag      BIT               NOT NULL,
            HourEndingAt DATETIMEOFFSET(0) NOT NULL,
            North        DECIMAL(19,6)     NULL,
            South        DECIMAL(19,6)     NULL,
            West         DECIMAL(19,6)     NULL,
            Houston      DECIMAL(19,6)     NULL,
            Total        DECIMAL(19,6)     NULL,
            Source       CHAR(1)           NOT NULL,
            ArchiveDocId BIGINT            NULL,
            StagedAt     DATETIME2(3)      NOT NULL CONSTRAINT DF_ActualSystemLoad_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ActualSystemLoad_Stage PRIMARY KEY CLUSTERED (LoadToken, OperatingDay, HourEnding, DSTFlag)
        );
    END
GO

IF (OBJECT_ID(N'arm.LoadForecastWeatherZone_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.LoadForecastWeatherZone_Stage
        (
            LoadToken        UNIQUEIDENTIFIER  NOT NULL,
            PostedWall       DATETIME2(0)      NOT NULL,
            PostedRepeatFlag BIT               NOT NULL,
            DeliveryDate     DATE              NOT NULL,
            HourEnding       TINYINT           NOT NULL,
            DSTFlag          BIT               NOT NULL,
            Model            VARCHAR(8)        NOT NULL,
            PostedAt         DATETIMEOFFSET(0) NOT NULL,
            Coast            DECIMAL(19,6)     NOT NULL,
            East             DECIMAL(19,6)     NOT NULL,
            FarWest          DECIMAL(19,6)     NOT NULL,
            North            DECIMAL(19,6)     NOT NULL,
            NorthCentral     DECIMAL(19,6)     NOT NULL,
            SouthCentral     DECIMAL(19,6)     NOT NULL,
            Southern         DECIMAL(19,6)     NOT NULL,
            West             DECIMAL(19,6)     NOT NULL,
            SystemTotal      DECIMAL(19,6)     NOT NULL,
            InUseFlag        BIT               NOT NULL,
            Source           CHAR(1)           NOT NULL,
            ArchiveDocId     BIGINT            NULL,
            StagedAt         DATETIME2(3)      NOT NULL CONSTRAINT DF_LoadForecastWeatherZone_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_LoadForecastWeatherZone_Stage PRIMARY KEY CLUSTERED
                (LoadToken, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model)
        );
    END
GO

IF (OBJECT_ID(N'arm.LoadForecastStudyArea_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.LoadForecastStudyArea_Stage
        (
            LoadToken        UNIQUEIDENTIFIER  NOT NULL,
            PostedWall       DATETIME2(0)      NOT NULL,
            PostedRepeatFlag BIT               NOT NULL,
            DeliveryDate     DATE              NOT NULL,
            HourEnding       TINYINT           NOT NULL,
            DSTFlag          BIT               NOT NULL,
            Model            VARCHAR(8)        NOT NULL,
            PostedAt         DATETIMEOFFSET(0) NOT NULL,
            Valley           DECIMAL(19,6)     NOT NULL,
            Source           CHAR(1)           NOT NULL,
            ArchiveDocId     BIGINT            NULL,
            StagedAt         DATETIME2(3)      NOT NULL CONSTRAINT DF_LoadForecastStudyArea_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_LoadForecastStudyArea_Stage PRIMARY KEY CLUSTERED
                (LoadToken, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model)
        );
    END
GO

IF (OBJECT_ID(N'arm.WindPowerForecast_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.WindPowerForecast_Stage
        (
            LoadToken        UNIQUEIDENTIFIER  NOT NULL,
            PostedWall       DATETIME2(0)      NOT NULL,
            PostedRepeatFlag BIT               NOT NULL,
            DeliveryDate     DATE              NOT NULL,
            HourEnding       TINYINT           NOT NULL,
            DSTFlag          BIT               NOT NULL,
            PostedAt         DATETIMEOFFSET(0) NOT NULL,
            GenSystemWide    DECIMAL(19,6)     NULL,
            COPHSLSystemWide DECIMAL(19,6)     NULL,
            STWPFSystemWide  DECIMAL(19,6)     NULL,
            WGRPPSystemWide  DECIMAL(19,6)     NULL,
            GenPanhandle     DECIMAL(19,6)     NULL,
            COPHSLPanhandle  DECIMAL(19,6)     NULL,
            STWPFPanhandle   DECIMAL(19,6)     NULL,
            WGRPPPanhandle   DECIMAL(19,6)     NULL,
            GenCoastal       DECIMAL(19,6)     NULL,
            COPHSLCoastal    DECIMAL(19,6)     NULL,
            STWPFCoastal     DECIMAL(19,6)     NULL,
            WGRPPCoastal     DECIMAL(19,6)     NULL,
            GenSouth         DECIMAL(19,6)     NULL,
            COPHSLSouth      DECIMAL(19,6)     NULL,
            STWPFSouth       DECIMAL(19,6)     NULL,
            WGRPPSouth       DECIMAL(19,6)     NULL,
            GenWest          DECIMAL(19,6)     NULL,
            COPHSLWest       DECIMAL(19,6)     NULL,
            STWPFWest        DECIMAL(19,6)     NULL,
            WGRPPWest        DECIMAL(19,6)     NULL,
            GenNorth         DECIMAL(19,6)     NULL,
            COPHSLNorth      DECIMAL(19,6)     NULL,
            STWPFNorth       DECIMAL(19,6)     NULL,
            WGRPPNorth       DECIMAL(19,6)     NULL,
            HSLSystemWide    DECIMAL(19,6)     NULL,
            Source           CHAR(1)           NOT NULL,
            ArchiveDocId     BIGINT            NULL,
            StagedAt         DATETIME2(3)      NOT NULL CONSTRAINT DF_WindPowerForecast_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_WindPowerForecast_Stage PRIMARY KEY CLUSTERED
                (LoadToken, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag)
        );
    END
GO

IF (OBJECT_ID(N'arm.SolarPowerForecast_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.SolarPowerForecast_Stage
        (
            LoadToken         UNIQUEIDENTIFIER  NOT NULL,
            PostedWall        DATETIME2(0)      NOT NULL,
            PostedRepeatFlag  BIT               NOT NULL,
            DeliveryDate      DATE              NOT NULL,
            HourEnding        TINYINT           NOT NULL,
            DSTFlag           BIT               NOT NULL,
            PostedAt          DATETIMEOFFSET(0) NOT NULL,
            GenSystemWide     DECIMAL(19,6)     NULL,
            COPHSLSystemWide  DECIMAL(19,6)     NULL,
            STPPFSystemWide   DECIMAL(19,6)     NULL,
            PVGRPPSystemWide  DECIMAL(19,6)     NULL,
            GenCenterWest     DECIMAL(19,6)     NULL,
            COPHSLCenterWest  DECIMAL(19,6)     NULL,
            STPPFCenterWest   DECIMAL(19,6)     NULL,
            PVGRPPCenterWest  DECIMAL(19,6)     NULL,
            GenNorthWest      DECIMAL(19,6)     NULL,
            COPHSLNorthWest   DECIMAL(19,6)     NULL,
            STPPFNorthWest    DECIMAL(19,6)     NULL,
            PVGRPPNorthWest   DECIMAL(19,6)     NULL,
            GenFarWest        DECIMAL(19,6)     NULL,
            COPHSLFarWest     DECIMAL(19,6)     NULL,
            STPPFFarWest      DECIMAL(19,6)     NULL,
            PVGRPPFarWest     DECIMAL(19,6)     NULL,
            GenFarEast        DECIMAL(19,6)     NULL,
            COPHSLFarEast     DECIMAL(19,6)     NULL,
            STPPFFarEast      DECIMAL(19,6)     NULL,
            PVGRPPFarEast     DECIMAL(19,6)     NULL,
            GenSouthEast      DECIMAL(19,6)     NULL,
            COPHSLSouthEast   DECIMAL(19,6)     NULL,
            STPPFSouthEast    DECIMAL(19,6)     NULL,
            PVGRPPSouthEast   DECIMAL(19,6)     NULL,
            GenCenterEast     DECIMAL(19,6)     NULL,
            COPHSLCenterEast  DECIMAL(19,6)     NULL,
            STPPFCenterEast   DECIMAL(19,6)     NULL,
            PVGRPPCenterEast  DECIMAL(19,6)     NULL,
            HSLSystemWide     DECIMAL(19,6)     NULL,
            Source            CHAR(1)           NOT NULL,
            ArchiveDocId      BIGINT            NULL,
            StagedAt          DATETIME2(3)      NOT NULL CONSTRAINT DF_SolarPowerForecast_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_SolarPowerForecast_Stage PRIMARY KEY CLUSTERED
                (LoadToken, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag)
        );
    END
GO

IF (OBJECT_ID(N'arm.DamSettlementPointPrice_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DamSettlementPointPrice_Stage
        (
            LoadToken       UNIQUEIDENTIFIER NOT NULL,
            DeliveryDate    DATE             NOT NULL,
            HourEnding      TINYINT          NOT NULL,
            DSTFlag         BIT              NOT NULL,
            SettlementPoint VARCHAR(50)      NOT NULL,
            Price           DECIMAL(12,2)    NOT NULL,
            StagedAt        DATETIME2(3)     NOT NULL CONSTRAINT DF_DamSettlementPointPrice_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DamSettlementPointPrice_Stage PRIMARY KEY CLUSTERED (LoadToken, DeliveryDate, HourEnding, DSTFlag, SettlementPoint)
        );
    END
GO

IF (OBJECT_ID(N'arm.DamHourlyLmp_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DamHourlyLmp_Stage
        (
            LoadToken    UNIQUEIDENTIFIER NOT NULL,
            DeliveryDate DATE             NOT NULL,
            HourEnding   TINYINT          NOT NULL,
            DSTFlag      BIT              NOT NULL,
            BusName      VARCHAR(150)     NOT NULL,
            Lmp          DECIMAL(12,2)    NOT NULL,
            StagedAt     DATETIME2(3)     NOT NULL CONSTRAINT DF_DamHourlyLmp_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DamHourlyLmp_Stage PRIMARY KEY CLUSTERED (LoadToken, DeliveryDate, HourEnding, DSTFlag, BusName)
                WITH (DATA_COMPRESSION = PAGE)
        );
    END
GO

IF (OBJECT_ID(N'arm.ScedLmp_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ScedLmp_Stage
        (
            LoadToken       UNIQUEIDENTIFIER NOT NULL,
            ScedTimestamp   DATETIME2(0)     NOT NULL,
            RepeatHourFlag  BIT              NOT NULL,
            SettlementPoint VARCHAR(50)      NOT NULL,
            Lmp             DECIMAL(12,2)    NOT NULL,
            StagedAt        DATETIME2(3)     NOT NULL CONSTRAINT DF_ScedLmp_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ScedLmp_Stage PRIMARY KEY CLUSTERED (LoadToken, ScedTimestamp, RepeatHourFlag, SettlementPoint)
                WITH (DATA_COMPRESSION = PAGE)
        );
    END
GO

IF (OBJECT_ID(N'arm.RtmHubZonePrice_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.RtmHubZonePrice_Stage
        (
            LoadToken           UNIQUEIDENTIFIER NOT NULL,
            DeliveryDate        DATE             NOT NULL,
            DeliveryHour        TINYINT          NOT NULL,
            DeliveryInterval    TINYINT          NOT NULL,
            RepeatedHourFlag    BIT              NOT NULL,
            SettlementPointName VARCHAR(50)      NOT NULL,
            SettlementPointType VARCHAR(10)      NOT NULL,
            Price               DECIMAL(12,2)    NOT NULL,
            StagedAt            DATETIME2(3)     NOT NULL CONSTRAINT DF_RtmHubZonePrice_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_RtmHubZonePrice_Stage PRIMARY KEY CLUSTERED
                (LoadToken, DeliveryDate, DeliveryHour, DeliveryInterval, RepeatedHourFlag, SettlementPointName, SettlementPointType)
        );
    END
GO

IF (OBJECT_ID(N'arm.DamHubZonePrice_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DamHubZonePrice_Stage
        (
            LoadToken        UNIQUEIDENTIFIER NOT NULL,
            DeliveryDate     DATE             NOT NULL,
            HourEnding       TINYINT          NOT NULL,
            RepeatedHourFlag BIT              NOT NULL,
            SettlementPoint  VARCHAR(50)      NOT NULL,
            Price            DECIMAL(12,2)    NOT NULL,
            StagedAt         DATETIME2(3)     NOT NULL CONSTRAINT DF_DamHubZonePrice_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DamHubZonePrice_Stage PRIMARY KEY CLUSTERED (LoadToken, DeliveryDate, HourEnding, RepeatedHourFlag, SettlementPoint)
        );
    END
GO

IF (OBJECT_ID(N'arm.FuelMix_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.FuelMix_Stage
        (
            LoadToken   UNIQUEIDENTIFIER  NOT NULL,
            GenDateTime DATETIMEOFFSET(0) NOT NULL,
            Fuel        VARCHAR(40)       NOT NULL,
            Gen         DECIMAL(19,6)     NOT NULL,
            StagedAt    DATETIME2(3)      NOT NULL CONSTRAINT DF_FuelMix_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_FuelMix_Stage PRIMARY KEY CLUSTERED (LoadToken, GenDateTime, Fuel)
        );
    END
GO

IF (OBJECT_ID(N'arm.PriceCorrection_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.PriceCorrection_Stage
        (
            LoadToken           UNIQUEIDENTIFIER  NOT NULL,
            Endpoint            VARCHAR(40)       NOT NULL,
            DeliveryDate        DATE              NOT NULL,
            DeliveryHour        TINYINT           NOT NULL,
            DeliveryInterval    TINYINT           NOT NULL,
            DSTFlag             BIT               NOT NULL,
            PointName           VARCHAR(150)      NOT NULL,
            PointType           VARCHAR(10)       NOT NULL,
            PriceCorrectionWall DATETIME2(0)      NOT NULL,
            PriceOriginal       DECIMAL(12,2)     NOT NULL,
            PriceCorrected      DECIMAL(12,2)     NOT NULL,
            PriceCorrectionAt   DATETIMEOFFSET(0) NULL,
            StagedAt            DATETIME2(3)      NOT NULL CONSTRAINT DF_PriceCorrection_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_PriceCorrection_Stage PRIMARY KEY CLUSTERED
                (LoadToken, Endpoint, DeliveryDate, DeliveryHour, DeliveryInterval, DSTFlag, PointName, PointType, PriceCorrectionWall)
        );
    END
GO

IF (OBJECT_ID(N'arm.ScedPriceCorrection_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ScedPriceCorrection_Stage
        (
            LoadToken           UNIQUEIDENTIFIER  NOT NULL,
            ScedTimestamp       DATETIME2(0)      NOT NULL,
            RepeatHourFlag      BIT               NOT NULL,
            SettlementPoint     VARCHAR(50)       NOT NULL,
            PriceCorrectionWall DATETIME2(0)      NOT NULL,
            LmpOriginal         DECIMAL(12,2)     NOT NULL,
            LmpCorrected        DECIMAL(12,2)     NOT NULL,
            PriceCorrectionAt   DATETIMEOFFSET(0) NULL,
            StagedAt            DATETIME2(3)      NOT NULL CONSTRAINT DF_ScedPriceCorrection_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ScedPriceCorrection_Stage PRIMARY KEY CLUSTERED
                (LoadToken, ScedTimestamp, RepeatHourFlag, SettlementPoint, PriceCorrectionWall)
        );
    END
GO

-- One StagedAt index per stage table: the stale sweep and validator check 8 seek it.
DECLARE @StageIndex TABLE (TableName SYSNAME NOT NULL PRIMARY KEY, Compress BIT NOT NULL);

INSERT INTO @StageIndex (TableName, Compress)
    VALUES (N'ActualSystemLoad_Stage', 0),
           (N'LoadForecastWeatherZone_Stage', 0),
           (N'LoadForecastStudyArea_Stage', 0),
           (N'WindPowerForecast_Stage', 0),
           (N'SolarPowerForecast_Stage', 0),
           (N'DamSettlementPointPrice_Stage', 0),
           (N'DamHourlyLmp_Stage', 1),
           (N'ScedLmp_Stage', 1),
           (N'RtmHubZonePrice_Stage', 0),
           (N'DamHubZonePrice_Stage', 0),
           (N'FuelMix_Stage', 0),
           (N'PriceCorrection_Stage', 0),
           (N'ScedPriceCorrection_Stage', 0);

DECLARE @Ix         SYSNAME,
        @IxCompress BIT,
        @IxSql      NVARCHAR(1000);

DECLARE ix_cur CURSOR LOCAL FAST_FORWARD FOR
    SELECT s.TableName, s.Compress
        FROM @StageIndex AS s
        WHERE NOT EXISTS (
                SELECT 1
                    FROM sys.indexes AS i
                    WHERE i.object_id = OBJECT_ID(N'arm.' + s.TableName)
                      AND i.name = N'IX_' + s.TableName + N'_StagedAt'
              );

OPEN ix_cur;

FETCH NEXT FROM ix_cur
    INTO @Ix, @IxCompress;

WHILE (@@FETCH_STATUS = 0)
    BEGIN
        SET @IxSql = N'CREATE NONCLUSTERED INDEX ' + QUOTENAME(N'IX_' + @Ix + N'_StagedAt')
                   + N' ON arm.' + QUOTENAME(@Ix) + N' (StagedAt)'
                   + CASE WHEN @IxCompress = 1 THEN N' WITH (DATA_COMPRESSION = PAGE)' ELSE N'' END + N';';

        EXEC sys.sp_executesql @IxSql;

        FETCH NEXT FROM ix_cur
            INTO @Ix, @IxCompress;
    END

CLOSE ix_cur;
DEALLOCATE ix_cur;
GO

-- -------------------------------------------------------------------------------------
-- Seed check: the calendar must reproduce the published transitions, and the fuel map must
-- hold the 10 fuels. Reports only (a failure raises an error and changes nothing more).
-- -------------------------------------------------------------------------------------
DECLARE @Years    INT,
        @Spot     INT,
        @Fuels    INT,
        @Mapped   INT;

SELECT @Years = COUNT(*)
    FROM arm.CentralCalendar
    WHERE [Year] BETWEEN 2010 AND 2040;

-- Known transitions (2010, the three fall-back days of the E3 refill, the 2026 spring day
-- the tests pin, 2040).
SELECT @Spot = COUNT(*)
    FROM arm.CentralCalendar AS c
        JOIN (
            VALUES (2010, '20100314', '20101107'),
                   (2024, '20240310', '20241103'),
                   (2025, '20250309', '20251102'),
                   (2026, '20260308', '20261101'),
                   (2040, '20400311', '20401104')
        ) AS k ([Year], SpringForward, FallBack)
            ON  k.[Year] = c.[Year]
            AND CONVERT(DATE, k.SpringForward, 112) = c.SpringForward
            AND CONVERT(DATE, k.FallBack, 112) = c.FallBack;

SELECT @Fuels = COUNT(*),
       @Mapped = COUNT(MakoColumn)
    FROM arm.FuelMixFuel;

IF (@Years <> 31 OR @Spot <> 5 OR @Fuels < 10 OR @Mapped < 10)
    BEGIN
        RAISERROR(N'001 seed check FAILED: CentralCalendar %d year(s) 2010-2040 (expected 31), %d of 5 known transitions match; FuelMixFuel %d fuel(s), %d mapped (expected >= 10 / 10).',
                  16, 1, @Years, @Spot, @Fuels, @Mapped);
    END
ELSE
    BEGIN
        PRINT CONCAT(N'001: seeds in place - CentralCalendar ', @Years, N' years (5/5 known transitions), FuelMixFuel ', @Fuels,
                     N' fuels (', @Mapped, N' mapped to Mako columns).');
    END
GO

SET NOEXEC OFF;
GO
