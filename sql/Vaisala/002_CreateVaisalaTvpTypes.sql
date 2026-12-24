USE [Misc];
GO

-- =============================================================================
-- 002_CreateVaisalaTvpTypes.sql
-- Table-valued parameter types for the two Vaisala merge procs.
--   * vaisala.Forecast3TierBlendType  -> vaisala.usp_MergeForecast3TierBlend  (18 columns)
--   * vaisala.ForecastXweatherType    -> vaisala.usp_MergeForecastXweather    (14 columns)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Misc. PRODUCTION WRITE when run against
--                  ARMH-OPSDB01: run by the owner, by hand, in SSMS.
-- ORDER            001 -> 002 -> 003. Requires the [vaisala] schema from 001.
-- RE-RUNNABLE      Creation-guarded (IF TYPE_ID(...) IS NULL). A re-run does NOT
--                  alter an existing type. A shape change needs the procs dropped
--                  first (they bind the type), i.e. 999 on an empty schema, then
--                  001-003.
-- REVERT           999_DropVaisalaObjects.sql.
--
-- TVP CONTRACT: column NAME + ORDER + TYPE + NULLABILITY must match, exactly,
-- the DataTable each Vaisala sink builds, the 001 table bodies (minus the two
-- audit columns, which are never TVP columns) and the 003 INSERT lists.
-- Spec: docs/design/Vaisala.md §2.1-§2.3.
--
-- Each type carries the table's PRIMARY KEY, so a batch that repeats a key
-- fails when SqlClient fills the TVP; the procs' own duplicate check (THROW
-- 50001) stays as defence in depth.
-- =============================================================================

DECLARE @CurrentDb SYSNAME = DB_NAME();

IF (@CurrentDb <> N'Misc')
    BEGIN
        RAISERROR('002_CreateVaisalaTvpTypes: current database is %s, not Misc. Nothing was created.', 16, 1, @CurrentDb);
        SET NOEXEC ON;
    END
GO

-- vaisala.Forecast3TierBlendType: 18 columns, this exact order (design §2.1).
IF (TYPE_ID(N'vaisala.Forecast3TierBlendType') IS NULL)
    BEGIN
        CREATE TYPE vaisala.Forecast3TierBlendType AS TABLE
        (
            Project                    NVARCHAR(100)     NOT NULL,
            CreationTime               DATETIMEOFFSET(0) NOT NULL,
            InitializationTime         DATETIMEOFFSET(0) NOT NULL,
            HourEndingAt               DATETIMEOFFSET(0) NOT NULL,
            PowerMW                    FLOAT             NULL,
            PowerP5MW                  FLOAT             NULL,
            PowerP10MW                 FLOAT             NULL,
            PowerP50MW                 FLOAT             NULL,
            PowerP90MW                 FLOAT             NULL,
            PowerP95MW                 FLOAT             NULL,
            PowerCapacityMW            FLOAT             NULL,
            RelativePower              FLOAT             NULL,
            GlobalTiltedIrradianceWm2  FLOAT             NULL,
            AirTemperatureC            FLOAT             NULL,
            AirPressurePa              FLOAT             NULL,
            WindSpeedMps               FLOAT             NULL,
            WindDirectionDeg           FLOAT             NULL,
            PrecipitationM             FLOAT             NULL,
            PRIMARY KEY (Project, CreationTime, HourEndingAt)
        );
    END
GO

-- vaisala.ForecastXweatherType: 14 columns, this exact order (design §2.2).
IF (TYPE_ID(N'vaisala.ForecastXweatherType') IS NULL)
    BEGIN
        CREATE TYPE vaisala.ForecastXweatherType AS TABLE
        (
            ProjectId                  UNIQUEIDENTIFIER  NOT NULL,
            ProjectName                NVARCHAR(100)     NOT NULL,
            CreationTime               DATETIMEOFFSET(0) NOT NULL,
            InitializationTime         DATETIMEOFFSET(0) NOT NULL,
            HourEndingAt               DATETIMEOFFSET(0) NOT NULL,
            PowerMW                    FLOAT             NULL,
            PowerCapacityMW            FLOAT             NULL,
            RelativePower              FLOAT             NULL,
            AirTemperatureC            FLOAT             NULL,
            AirPressurePa              FLOAT             NULL,
            WindSpeedMps               FLOAT             NULL,
            WindDirectionDeg           FLOAT             NULL,
            PrecipitationM             FLOAT             NULL,
            PrecipitationType          TINYINT           NULL,
            PRIMARY KEY (ProjectId, CreationTime, HourEndingAt)
        );
    END
GO

SET NOEXEC OFF;
GO
