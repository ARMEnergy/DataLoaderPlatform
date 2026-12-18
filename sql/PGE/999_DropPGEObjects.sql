USE [PGE];
GO

-- =====================================================================================
-- PGE 999 - drop every [arm] object that 001-004 create.  ⚠ DESTRUCTIVE
--
-- WHERE IT RUNS    ARMH-OPSDB01 (or DEV) / database PGE. 🔒 Owner only.
-- WHAT IT CHANGES  Drops, in dependency order and by explicit [arm]-qualified name only:
--                    procs  usp_CompareArmToMako, usp_RestampForMako, usp_ValidateIntegrity,
--                           usp_ValidateLoad, usp_Apply_/usp_Stage_/usp_Discard_<T> for
--                           ActualValue and ForecastValue
--                    views  vw_Mako_Actual, vw_Mako_Forecast
--                    types  arm.ActualValue_Type, arm.ForecastValue_Type
--                    tables the two _Stage tables, arm.StageHold, arm.ForecastValue,
--                           arm.ForecastVersion, arm.ActualValue, arm.PgeRow
--                  It does NOT drop the database, the [arm] schema, the ARM\sqltask_svc user, or
--                  anything in Mako. Mako keeps everything the merge already wrote;
--                  Mako.DLP.merge_pge would fail on its next call.
-- ORDER (§10)      Not part of the runbook: a teardown for a rebuild, or after retirement.
-- GUARDS           Refuses, changing nothing, unless ALL of these hold:
--                    * the current database is PGE;
--                    * no ENABLED core.AdditionalProcesses step runs Mako.DLP.merge_pge;
--                    * if any data table holds rows, @Confirm below is set to the exact phrase.
-- REVERT           None: the arm rows are gone. Re-run 001-004 and let the fill reload the
--                  actuals the archive still serves. ⚠ Captured forecast versions cannot be
--                  reloaded: a past issue day's forecast is not served again.
-- =====================================================================================

SET NOCOUNT ON;

-- ⚠ Set this to N'DROP PGE arm data' to drop tables that hold rows.
DECLARE @Confirm NVARCHAR(100) = N'';

DECLARE @Problems    NVARCHAR(2000) = N'',
        @StepEnabled INT            = 0,
        @Rows        BIGINT         = 0,
        @Counts      NVARCHAR(1000);

IF (DB_NAME() <> N'PGE')
    BEGIN
        SET @Problems += N' The current database is not PGE.';
    END

IF (DB_ID(N'DataLoaderPlatform') IS NOT NULL)
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM DataLoaderPlatform.core.AdditionalProcesses
                  WHERE ProcessText LIKE N''%merge[_]pge%''
                    AND Enabled = 1;',
            N'@n INT OUTPUT',
            @n = @StepEnabled OUTPUT;
    END

IF (@StepEnabled > 0)
    BEGIN
        SET @Problems += N' An enabled core.AdditionalProcesses step still runs Mako.DLP.merge_pge; disable it first.';
    END

-- Data and stage tables only: the seed arm.PgeRow always holds rows and is re-created by 001.
SELECT @Rows = ISNULL(SUM(ps.row_count), 0),
       @Counts = STRING_AGG(CONCAT(OBJECT_SCHEMA_NAME(ps.object_id), N'.', OBJECT_NAME(ps.object_id), N'=', ps.row_count), N', ')
    FROM sys.dm_db_partition_stats AS ps
    WHERE ps.index_id IN (0, 1)
      AND ps.row_count > 0
      AND ps.object_id IN (
            OBJECT_ID(N'arm.ActualValue'),
            OBJECT_ID(N'arm.ForecastVersion'),
            OBJECT_ID(N'arm.ForecastValue'),
            OBJECT_ID(N'arm.ActualValue_Stage'),
            OBJECT_ID(N'arm.ForecastValue_Stage'),
            OBJECT_ID(N'arm.StageHold')
          );

IF (@Rows > 0 AND @Confirm <> N'DROP PGE arm data')
    BEGIN
        SET @Problems += CONCAT(N' The arm tables hold ', @Rows, N' row(s) (', @Counts, N'); set @Confirm to confirm.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'999 refused, nothing dropped:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT CONCAT(N'999: dropping the PGE arm objects (', @Rows, N' data row(s)).');
    END
GO

DROP PROCEDURE IF EXISTS arm.usp_CompareArmToMako;
DROP PROCEDURE IF EXISTS arm.usp_RestampForMako;
DROP PROCEDURE IF EXISTS arm.usp_ValidateIntegrity;
DROP PROCEDURE IF EXISTS arm.usp_ValidateLoad;
DROP PROCEDURE IF EXISTS arm.usp_Apply_ActualValue;
DROP PROCEDURE IF EXISTS arm.usp_Stage_ActualValue;
DROP PROCEDURE IF EXISTS arm.usp_Discard_ActualValueStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_ForecastValue;
DROP PROCEDURE IF EXISTS arm.usp_Stage_ForecastValue;
DROP PROCEDURE IF EXISTS arm.usp_Discard_ForecastValueStage;
GO

DROP VIEW IF EXISTS arm.vw_Mako_Actual;
DROP VIEW IF EXISTS arm.vw_Mako_Forecast;
GO

DROP TYPE IF EXISTS arm.ActualValue_Type;
DROP TYPE IF EXISTS arm.ForecastValue_Type;
GO

DROP TABLE IF EXISTS arm.ActualValue_Stage;
DROP TABLE IF EXISTS arm.ForecastValue_Stage;
DROP TABLE IF EXISTS arm.StageHold;
DROP TABLE IF EXISTS arm.ForecastValue;      -- before arm.ForecastVersion (FK)
DROP TABLE IF EXISTS arm.ForecastVersion;
DROP TABLE IF EXISTS arm.ActualValue;
DROP TABLE IF EXISTS arm.PgeRow;
GO

SET NOEXEC OFF;
GO
