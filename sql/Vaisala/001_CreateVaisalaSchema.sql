USE [Misc];
GO

-- =============================================================================
-- 001_CreateVaisalaSchema.sql
-- Schema and target tables for the two Vaisala forecast loaders.
--   * schema vaisala                      (created here if missing)
--   * vaisala.Forecast_3TIER_Blend   <- loader Vaisala3Tier    (source '3TIER Blend', 14 variables)
--   * vaisala.Forecast_xweather      <- loader VaisalaXweather (source 'XWEATHER', 9 variables)
--   * IX_<Table>_HourEndingAt on each  ("latest forecast for hour H" and as-of curves)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Misc (Loaders:Vaisala3Tier and Loaders:VaisalaXweather
--                  ConnectionString -> Database=Misc). PRODUCTION WRITE when run against
--                  ARMH-OPSDB01: run by the owner, by hand, in SSMS.
-- ORDER            001 -> 002 -> 003 (design docs/design/Vaisala.md §12 step 1), before the
--                  release that puts either loader in Platform:EnabledLoaders.
-- RE-RUNNABLE      Creation-guarded: the schema is IF SCHEMA_ID(...) IS NULL guarded, each
--                  table IF OBJECT_ID(...) IS NULL, each index IF NOT EXISTS (sys.indexes).
--                  A re-run does NOT alter an existing object; a shape change needs its own
--                  hotfix (or 999 on an empty schema, then 001-003).
-- REVERT           999_DropVaisalaObjects.sql.
--
-- `Misc` is a SHARED database that already exists: PJM's tables live in [dbo] and
-- MISO's in [miso]. This script NEVER creates the database, and outside the [vaisala]
-- schema it touches only one thing: it adds ARM\sqltask_svc as a db_owner user if
-- missing (see the access batch below). If `Misc` does not exist, `USE [Misc]`
-- fails and the guard below turns every later batch into a no-op.
--
-- Spec: docs/design/Vaisala.md §2 (binding: names, column ORDER, types, PKs).
-- Vendor facts: docs/apis/Vaisala.md.
-- =============================================================================

-- Guard: if USE [Misc] failed, SSMS would otherwise go on running the next
-- batches in whatever database the window points at. SET NOEXEC ON persists
-- across GO for the session; SET NOEXEC OFF at the end restores it.
DECLARE @CurrentDb SYSNAME = DB_NAME();

IF (@CurrentDb <> N'Misc')
    BEGIN
        RAISERROR('001_CreateVaisalaSchema: current database is %s, not Misc. Nothing was created.', 16, 1, @CurrentDb);
        SET NOEXEC ON;
    END
GO

-- Informational. Project (3TIER) and ProjectName (Xweather) compare under this
-- collation in the PK and the merge procs (003).
DECLARE @Collation NVARCHAR(128) = CONVERT(NVARCHAR(128), DATABASEPROPERTYEX(N'Misc', 'Collation'));

PRINT N'Misc collation: ' + ISNULL(@Collation, N'(unknown)');
GO

-- CREATE SCHEMA must be the only statement in its batch, hence dynamic SQL.
IF (SCHEMA_ID(N'vaisala') IS NULL)
    BEGIN
        EXEC (N'CREATE SCHEMA vaisala AUTHORIZATION dbo');
    END
GO

-- Loader access. ARM\sqltask_svc runs every DataLoaderPlatform loader and is db_owner in
-- every loader database (ERCOT, TCEnergy, ... checked 2026-12-23), but it had NO user in
-- Misc on 2026-12-23 and is not sysadmin, so without this both loaders' first write would
-- fail. The grant is database-wide, so it also covers PJM and MISO (both not yet enabled).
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

-- -----------------------------------------------------------------------------
-- Conventions (design §2 "Common"):
--   * One row per (project, run, hour). A run (vintage) is identified by the
--     vendor's creation_time; EVERY run is kept, never only the latest.
--   * Instants are US Central DATETIMEOFFSET(0): CreationTime,
--     InitializationTime, HourEndingAt. DATETIMEOFFSET compares and sorts by the
--     instant, so the fall-back hour's two 01:00 labels are distinct keys.
--     HourEndingAt = start_time + i x 3600 s, computed on the instant by the
--     loader (values are hour-ENDING).
--   * Measures are FLOAT NULL: model doubles spanning 1e-6 (precipitation in
--     metres) to 1e5 (pressure in Pa); a double round-trips into FLOAT exactly,
--     so the EXCEPT change test in 003 is exact. A variable the project's source
--     does not offer is stored NULL. PrecipitationType is a category (0-6).
--   * Audit columns (table only, never in a TVP): CreatedAtUtc is set by its
--     default on INSERT and never updated; ModifiedAtUtc is refreshed by the
--     merge proc only when a value really changed. Runs are immutable, so
--     ModifiedAtUtc > CreatedAtUtc would expose a vendor restatement.
--   * Column order below is the TVP order (002), then the two audit columns.
--   * Clustered PK and the HourEndingAt index are PAGE compressed (night-time
--     zeros and constant capacity compress well; ~16M rows for 3TIER after the
--     backfill from 2025-01-01).
-- -----------------------------------------------------------------------------

-- -----------------------------------------------------------------------------
-- vaisala.Forecast_3TIER_Blend  (Vaisala3Tier)          design §2.1
-- PK (Project, CreationTime, HourEndingAt). Project = the listing `name`, exact
-- case: 3TIER addresses a project by its case-sensitive name.
-- -----------------------------------------------------------------------------
IF (OBJECT_ID(N'vaisala.Forecast_3TIER_Blend', N'U') IS NULL)
    BEGIN
        CREATE TABLE vaisala.Forecast_3TIER_Blend
        (
            Project                    NVARCHAR(100)     NOT NULL,  -- KEY; listing name
            CreationTime               DATETIMEOFFSET(0) NOT NULL,  -- KEY; creation_time (the run)
            InitializationTime         DATETIMEOFFSET(0) NOT NULL,  -- initialization_time (NWP cycle)
            HourEndingAt               DATETIMEOFFSET(0) NOT NULL,  -- KEY; start_time + i x 3600 s
            PowerMW                    FLOAT             NULL,      -- power
            PowerP5MW                  FLOAT             NULL,      -- power_P5 (exceedance: highest)
            PowerP10MW                 FLOAT             NULL,      -- power_P10
            PowerP50MW                 FLOAT             NULL,      -- power_P50
            PowerP90MW                 FLOAT             NULL,      -- power_P90
            PowerP95MW                 FLOAT             NULL,      -- power_P95 (exceedance: lowest)
            PowerCapacityMW            FLOAT             NULL,      -- power_capacity (changes over time)
            RelativePower              FLOAT             NULL,      -- relative_power (fraction)
            GlobalTiltedIrradianceWm2  FLOAT             NULL,      -- global_tilted_irradiance (W m-2)
            AirTemperatureC            FLOAT             NULL,      -- air_temperature
            AirPressurePa              FLOAT             NULL,      -- air_pressure
            WindSpeedMps               FLOAT             NULL,      -- wind_speed (m s-1)
            WindDirectionDeg           FLOAT             NULL,      -- wind_direction
            PrecipitationM             FLOAT             NULL,      -- precipitation (metres per hour)
            CreatedAtUtc               DATETIME2(3)      NOT NULL CONSTRAINT DF_Forecast_3TIER_Blend_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            ModifiedAtUtc              DATETIME2(3)      NOT NULL CONSTRAINT DF_Forecast_3TIER_Blend_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_Forecast_3TIER_Blend PRIMARY KEY CLUSTERED (Project, CreationTime, HourEndingAt)
                WITH (DATA_COMPRESSION = PAGE)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vaisala.Forecast_3TIER_Blend')
              AND name = N'IX_Forecast_3TIER_Blend_HourEndingAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_Forecast_3TIER_Blend_HourEndingAt
            ON vaisala.Forecast_3TIER_Blend (Project, HourEndingAt, CreationTime)
            INCLUDE (PowerMW)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

-- -----------------------------------------------------------------------------
-- vaisala.Forecast_xweather  (VaisalaXweather)          design §2.2
-- PK (ProjectId, CreationTime, HourEndingAt). Xweather addresses a project by
-- its UUID (listing `id`); ProjectName (listing `name`) is an attribute, not a
-- key, so a renamed project updates its rows rather than forking them.
-- -----------------------------------------------------------------------------
IF (OBJECT_ID(N'vaisala.Forecast_xweather', N'U') IS NULL)
    BEGIN
        CREATE TABLE vaisala.Forecast_xweather
        (
            ProjectId                  UNIQUEIDENTIFIER  NOT NULL,  -- KEY; listing id
            ProjectName                NVARCHAR(100)     NOT NULL,  -- listing name (attribute)
            CreationTime               DATETIMEOFFSET(0) NOT NULL,  -- KEY; creation_time (the run)
            InitializationTime         DATETIMEOFFSET(0) NOT NULL,  -- initialization_time (NWP cycle)
            HourEndingAt               DATETIMEOFFSET(0) NOT NULL,  -- KEY; start_time + i x 3600 s
            PowerMW                    FLOAT             NULL,      -- power
            PowerCapacityMW            FLOAT             NULL,      -- power_capacity
            RelativePower              FLOAT             NULL,      -- relative_power (fraction)
            AirTemperatureC            FLOAT             NULL,      -- air_temperature
            AirPressurePa              FLOAT             NULL,      -- air_pressure
            WindSpeedMps               FLOAT             NULL,      -- wind_speed (m s-1)
            WindDirectionDeg           FLOAT             NULL,      -- wind_direction
            PrecipitationM             FLOAT             NULL,      -- precipitation (metres per hour)
            PrecipitationType          TINYINT           NULL,      -- precipitation_type (category 0-6)
            CreatedAtUtc               DATETIME2(3)      NOT NULL CONSTRAINT DF_Forecast_xweather_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            ModifiedAtUtc              DATETIME2(3)      NOT NULL CONSTRAINT DF_Forecast_xweather_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_Forecast_xweather PRIMARY KEY CLUSTERED (ProjectId, CreationTime, HourEndingAt)
                WITH (DATA_COMPRESSION = PAGE)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vaisala.Forecast_xweather')
              AND name = N'IX_Forecast_xweather_HourEndingAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_Forecast_xweather_HourEndingAt
            ON vaisala.Forecast_xweather (ProjectId, HourEndingAt, CreationTime)
            INCLUDE (PowerMW)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

SET NOEXEC OFF;
GO
