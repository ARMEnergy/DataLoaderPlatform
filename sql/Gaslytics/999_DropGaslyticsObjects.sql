USE [Gaslytics];
GO

-- =====================================================================================
-- Gaslytics 999 - drop every [arm] object that 001-004 create.  ⚠ DESTRUCTIVE
--
-- WHERE IT RUNS    ARMH-OPSDB01 (or DEV) / database Gaslytics. 🔒 Owner only.
-- WHAT IT CHANGES  Drops, in dependency order and by explicit [arm]-qualified name only:
--                    procs  usp_CompareArmToMako, usp_ValidateIntegrity, usp_ValidateLoad,
--                           usp_ReserveApiRequest, usp_Apply_/usp_Stage_/usp_Discard_<T>
--                    types  arm.PipelineFlows_Type, arm.MarketBalances_Type, arm.DemandForecast_Type
--                    tables arm.PipelineFlows, arm.MarketBalances, arm.DemandForecast, their
--                           _Stage tables, arm.StageHold, arm.ApiRequestBudget
--                  It does NOT drop the database, the [arm] schema, the ARM\sqltask_svc user,
--                  or anything in Mako. Mako keeps everything the merge already wrote.
-- ORDER (§9)       Not part of the runbook: a teardown for a rebuild, or after retirement.
-- GUARDS           Refuses, changing nothing, unless ALL of these hold:
--                    * the current database is Gaslytics;
--                    * no ENABLED core.AdditionalProcesses step runs Mako.DLP.merge_gaslytics
--                      (that step reads these tables after every run);
--                    * if any data table holds rows, @Confirm below is set to the exact phrase.
--                  The refusal prints the row counts it found.
-- REVERT           None: the arm rows are gone. Re-run 001-004 and let the loader's settled-
--                  zone fill reload what the vendor still serves (forecast vintages cannot be
--                  reloaded - the vendor serves only the current one).
-- =====================================================================================

SET NOCOUNT ON;

-- ⚠ Set this to N'DROP Gaslytics arm data' to drop tables that hold rows.
DECLARE @Confirm NVARCHAR(100) = N'';

DECLARE @Problems    NVARCHAR(2000) = N'',
        @StepEnabled INT            = 0,
        @Rows        BIGINT         = 0,
        @Counts      NVARCHAR(1000);

IF (DB_NAME() <> N'Gaslytics')
    BEGIN
        SET @Problems += N' The current database is not Gaslytics.';
    END

IF (DB_ID(N'DataLoaderPlatform') IS NOT NULL)
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM DataLoaderPlatform.core.AdditionalProcesses
                  WHERE ProcessText LIKE N''%merge[_]gaslytics%''
                    AND Enabled = 1;',
            N'@n INT OUTPUT',
            @n = @StepEnabled OUTPUT;
    END

IF (@StepEnabled > 0)
    BEGIN
        SET @Problems += N' An enabled core.AdditionalProcesses step still runs Mako.DLP.merge_gaslytics; disable it first.';
    END

SELECT @Rows = ISNULL(SUM(ps.row_count), 0),
       @Counts = STRING_AGG(CONCAT(OBJECT_SCHEMA_NAME(ps.object_id), N'.', OBJECT_NAME(ps.object_id), N'=', ps.row_count), N', ')
    FROM sys.dm_db_partition_stats AS ps
    WHERE ps.index_id IN (0, 1)
      AND ps.object_id IN (
            OBJECT_ID(N'arm.PipelineFlows'),
            OBJECT_ID(N'arm.MarketBalances'),
            OBJECT_ID(N'arm.DemandForecast'),
            OBJECT_ID(N'arm.PipelineFlows_Stage'),
            OBJECT_ID(N'arm.MarketBalances_Stage'),
            OBJECT_ID(N'arm.DemandForecast_Stage'),
            OBJECT_ID(N'arm.StageHold'),
            OBJECT_ID(N'arm.ApiRequestBudget')
          );

IF (@Rows > 0 AND @Confirm <> N'DROP Gaslytics arm data')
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
        PRINT CONCAT(N'999: dropping the Gaslytics arm objects (', @Rows, N' row(s)).');
    END
GO

DROP PROCEDURE IF EXISTS arm.usp_CompareArmToMako;
DROP PROCEDURE IF EXISTS arm.usp_ValidateIntegrity;
DROP PROCEDURE IF EXISTS arm.usp_ValidateLoad;
DROP PROCEDURE IF EXISTS arm.usp_ReserveApiRequest;
DROP PROCEDURE IF EXISTS arm.usp_Apply_PipelineFlows;
DROP PROCEDURE IF EXISTS arm.usp_Stage_PipelineFlows;
DROP PROCEDURE IF EXISTS arm.usp_Discard_PipelineFlowsStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_MarketBalances;
DROP PROCEDURE IF EXISTS arm.usp_Stage_MarketBalances;
DROP PROCEDURE IF EXISTS arm.usp_Discard_MarketBalancesStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_DemandForecast;
DROP PROCEDURE IF EXISTS arm.usp_Stage_DemandForecast;
DROP PROCEDURE IF EXISTS arm.usp_Discard_DemandForecastStage;
GO

DROP TYPE IF EXISTS arm.PipelineFlows_Type;
DROP TYPE IF EXISTS arm.MarketBalances_Type;
DROP TYPE IF EXISTS arm.DemandForecast_Type;
GO

DROP TABLE IF EXISTS arm.PipelineFlows_Stage;
DROP TABLE IF EXISTS arm.MarketBalances_Stage;
DROP TABLE IF EXISTS arm.DemandForecast_Stage;
DROP TABLE IF EXISTS arm.StageHold;
DROP TABLE IF EXISTS arm.ApiRequestBudget;
DROP TABLE IF EXISTS arm.PipelineFlows;
DROP TABLE IF EXISTS arm.MarketBalances;
DROP TABLE IF EXISTS arm.DemandForecast;
GO

SET NOEXEC OFF;
GO
