USE [TCEnergy];
GO

-- =====================================================================================
-- TCEnergy 999 - drop every [arm] object that 001-004 create.  ⚠ DESTRUCTIVE
--
-- WHERE IT RUNS    ARMH-OPSDB01 (or DEV) / database TCEnergy. 🔒 Owner only.
-- WHAT IT CHANGES  Drops, in dependency order and by explicit [arm]-qualified name only:
--                    procs  usp_CompareArmToMako, usp_ValidateIntegrity, usp_ValidateLoad,
--                           usp_GetDopLatestEtag, usp_Apply_/usp_Stage_/usp_Discard_<T>
--                    views  vw_Mako_GasDaySummary, vw_Mako_NgtlGpMmcf, vw_Mako_NgtlE6M3,
--                           vw_Mako_NgtlOutages
--                    types  arm.GdsrValue_Type, arm.DopValue_Type, arm.ChartDay_Type
--                    tables the three _Stage tables, arm.StageHold, arm.ChartFileLoad,
--                           arm.ChartDay, arm.DopValue, arm.DopVersion, arm.GdsrValue,
--                           arm.GdsrDay, arm.GpMmcfLegacyKeepAsOf, arm.GdsrFieldSign,
--                           arm.GdsrField, arm.DopArea
--                  It does NOT drop the database, the [arm] schema, the ARM\sqltask_svc user,
--                  or anything in Mako. Mako keeps everything the merges already wrote; the
--                  Mako procs DLP.merge_tcenergy[_gpmmcf] would fail on their next call.
-- ORDER (§10)      Not part of the runbook: a teardown for a rebuild, or after retirement.
-- GUARDS           Refuses, changing nothing, unless ALL of these hold:
--                    * the current database is TCEnergy;
--                    * no ENABLED core.AdditionalProcesses step runs Mako.DLP.merge_tcenergy or
--                      Mako.DLP.merge_tcenergy_gpmmcf (both read these objects after every run);
--                    * if any data table holds rows, @Confirm below is set to the exact phrase.
--                  The refusal prints the row counts it found.
-- REVERT           None: the arm rows are gone. Re-run 001-004 and let the loader's fill reload
--                  what the vendor still serves. ⚠ Polled DOP versions and their timestamps, and
--                  chart days older than the vendor's 18-month window, cannot be reloaded.
-- =====================================================================================

SET NOCOUNT ON;

-- ⚠ Set this to N'DROP TCEnergy arm data' to drop tables that hold rows.
DECLARE @Confirm NVARCHAR(100) = N'';

DECLARE @Problems    NVARCHAR(2000) = N'',
        @StepEnabled INT            = 0,
        @Rows        BIGINT         = 0,
        @Counts      NVARCHAR(1000);

IF (DB_NAME() <> N'TCEnergy')
    BEGIN
        SET @Problems += N' The current database is not TCEnergy.';
    END

IF (DB_ID(N'DataLoaderPlatform') IS NOT NULL)
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM DataLoaderPlatform.core.AdditionalProcesses
                  WHERE ProcessText LIKE N''%merge[_]tcenergy%''
                    AND Enabled = 1;',
            N'@n INT OUTPUT',
            @n = @StepEnabled OUTPUT;
    END

IF (@StepEnabled > 0)
    BEGIN
        SET @Problems += N' An enabled core.AdditionalProcesses step still runs Mako.DLP.merge_tcenergy[_gpmmcf]; disable both first.';
    END

-- Data and log tables only: the reference seeds (GdsrField, GdsrFieldSign, DopArea) always hold
-- rows and are re-created by 001.
SELECT @Rows = ISNULL(SUM(ps.row_count), 0),
       @Counts = STRING_AGG(CONCAT(OBJECT_SCHEMA_NAME(ps.object_id), N'.', OBJECT_NAME(ps.object_id), N'=', ps.row_count), N', ')
    FROM sys.dm_db_partition_stats AS ps
    WHERE ps.index_id IN (0, 1)
      AND ps.row_count > 0
      AND ps.object_id IN (
            OBJECT_ID(N'arm.GdsrDay'),
            OBJECT_ID(N'arm.GdsrValue'),
            OBJECT_ID(N'arm.DopVersion'),
            OBJECT_ID(N'arm.DopValue'),
            OBJECT_ID(N'arm.ChartDay'),
            OBJECT_ID(N'arm.ChartFileLoad'),
            OBJECT_ID(N'arm.GpMmcfLegacyKeepAsOf'),
            OBJECT_ID(N'arm.GdsrValue_Stage'),
            OBJECT_ID(N'arm.DopValue_Stage'),
            OBJECT_ID(N'arm.ChartDay_Stage'),
            OBJECT_ID(N'arm.StageHold')
          );

IF (@Rows > 0 AND @Confirm <> N'DROP TCEnergy arm data')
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
        PRINT CONCAT(N'999: dropping the TCEnergy arm objects (', @Rows, N' data row(s)).');
    END
GO

DROP PROCEDURE IF EXISTS arm.usp_CompareArmToMako;
DROP PROCEDURE IF EXISTS arm.usp_ValidateIntegrity;
DROP PROCEDURE IF EXISTS arm.usp_ValidateLoad;
DROP PROCEDURE IF EXISTS arm.usp_GetDopLatestEtag;
DROP PROCEDURE IF EXISTS arm.usp_Apply_GdsrValue;
DROP PROCEDURE IF EXISTS arm.usp_Stage_GdsrValue;
DROP PROCEDURE IF EXISTS arm.usp_Discard_GdsrValueStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_DopValue;
DROP PROCEDURE IF EXISTS arm.usp_Stage_DopValue;
DROP PROCEDURE IF EXISTS arm.usp_Discard_DopValueStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_ChartDay;
DROP PROCEDURE IF EXISTS arm.usp_Stage_ChartDay;
DROP PROCEDURE IF EXISTS arm.usp_Discard_ChartDayStage;
GO

DROP VIEW IF EXISTS arm.vw_Mako_GasDaySummary;
DROP VIEW IF EXISTS arm.vw_Mako_NgtlGpMmcf;
DROP VIEW IF EXISTS arm.vw_Mako_NgtlE6M3;
DROP VIEW IF EXISTS arm.vw_Mako_NgtlOutages;
GO

DROP TYPE IF EXISTS arm.GdsrValue_Type;
DROP TYPE IF EXISTS arm.DopValue_Type;
DROP TYPE IF EXISTS arm.ChartDay_Type;
GO

DROP TABLE IF EXISTS arm.GdsrValue_Stage;
DROP TABLE IF EXISTS arm.DopValue_Stage;
DROP TABLE IF EXISTS arm.ChartDay_Stage;
DROP TABLE IF EXISTS arm.StageHold;
DROP TABLE IF EXISTS arm.ChartFileLoad;
DROP TABLE IF EXISTS arm.ChartDay;
DROP TABLE IF EXISTS arm.DopValue;      -- before arm.DopArea (FK)
DROP TABLE IF EXISTS arm.DopVersion;
DROP TABLE IF EXISTS arm.GdsrValue;
DROP TABLE IF EXISTS arm.GdsrDay;
DROP TABLE IF EXISTS arm.GpMmcfLegacyKeepAsOf;
DROP TABLE IF EXISTS arm.GdsrFieldSign; -- before arm.GdsrField (FK)
DROP TABLE IF EXISTS arm.GdsrField;
DROP TABLE IF EXISTS arm.DopArea;
GO

SET NOEXEC OFF;
GO
