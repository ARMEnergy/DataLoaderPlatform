USE [Misc];
GO

-- =============================================================================
-- 999_DropVaisalaObjects.sql
-- Drops the 6 objects the two Vaisala loaders own in `Misc`, then the [vaisala]
-- schema only if it is empty, and nothing else:
--   procs:  vaisala.usp_MergeForecast3TierBlend, vaisala.usp_MergeForecastXweather
--   types:  vaisala.Forecast3TierBlendType,      vaisala.ForecastXweatherType
--   tables: vaisala.Forecast_3TIER_Blend,        vaisala.Forecast_xweather
--           (their PK, DF_ constraints and IX_<Table>_HourEndingAt go with them)
--   schema: vaisala (only when nothing at all remains in it)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Misc. PRODUCTION WRITE when run against
--                  ARMH-OPSDB01: run by the owner, by hand, in SSMS.
-- ORDER            Dependency order: procedures -> TVP types -> tables -> schema.
--                  To rebuild afterwards: 001 -> 002 -> 003.
--
-- DESTRUCTIVE. Once either loader has run, dropping the tables DESTROYS LOADED
-- DATA (every forecast run since the 2025-01-01 backfill). The vendors still
-- serve that history today, so a reload is possible, but nothing guarantees
-- they always will.
--
-- 🔒 `Misc` is SHARED: `Misc.dbo` holds PJM's LIVE tables and `Misc.miso` holds
-- MISO's. Every statement here names one Vaisala object explicitly,
-- vaisala-qualified and existence-guarded. Never add a wildcard, a dbo or miso
-- object, or any object not listed above.
-- =============================================================================

DECLARE @CurrentDb SYSNAME = DB_NAME();

IF (@CurrentDb <> N'Misc')
    BEGIN
        RAISERROR('999_DropVaisalaObjects: current database is %s, not Misc. Nothing was dropped.', 16, 1, @CurrentDb);
        SET NOEXEC ON;
    END
GO

DROP PROCEDURE IF EXISTS vaisala.usp_MergeForecast3TierBlend;
DROP PROCEDURE IF EXISTS vaisala.usp_MergeForecastXweather;
GO

DROP TYPE IF EXISTS vaisala.Forecast3TierBlendType;
DROP TYPE IF EXISTS vaisala.ForecastXweatherType;
GO

DROP TABLE IF EXISTS vaisala.Forecast_3TIER_Blend;
DROP TABLE IF EXISTS vaisala.Forecast_xweather;
GO

-- Drop the schema only if NOTHING remains in it (objects, types, XML schema
-- collections). If anything else was added to [vaisala], it stays and is reported.
IF (SCHEMA_ID(N'vaisala') IS NOT NULL)
    BEGIN
        IF (NOT EXISTS (
                SELECT 1
                    FROM sys.objects
                    WHERE schema_id = SCHEMA_ID(N'vaisala')
            )
            AND NOT EXISTS (
                SELECT 1
                    FROM sys.types
                    WHERE schema_id = SCHEMA_ID(N'vaisala')
            )
            AND NOT EXISTS (
                SELECT 1
                    FROM sys.xml_schema_collections
                    WHERE schema_id = SCHEMA_ID(N'vaisala')
            ))
            BEGIN
                EXEC (N'DROP SCHEMA vaisala');
            END
        ELSE
            BEGIN
                PRINT N'999_DropVaisalaObjects: schema vaisala is not empty; it was left in place.';
            END
    END
GO

SET NOEXEC OFF;
GO
