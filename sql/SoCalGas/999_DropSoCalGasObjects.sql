USE [SoCalGas];
GO

-- =====================================================================================
-- SoCalGas 999 - drop every [arm] object that 001-004 create.  ⚠ DESTRUCTIVE
--
-- WHERE IT RUNS    ARMH-OPSDB01 (or DEV) / database SoCalGas. 🔒 Owner only.
-- WHAT IT CHANGES  Drops, in dependency order and by explicit [arm]-qualified name only:
--                    procs  usp_CompareArmToMako, usp_RestampForMako, usp_ValidateIntegrity,
--                           usp_ValidateLoad, usp_GetVendorFloor, usp_SetVendorFloor,
--                           usp_Apply_/usp_Stage_/usp_Discard_<T> for DailyOpsValue, LedgerCell
--                    views  vw_Mako_DailyOpsLatest, vw_Mako_DailyOpsVersions, vw_Mako_MaintenanceVintage
--                    types  arm.DailyOpsValue_Type, arm.LedgerCell_Type
--                    tables the two _Stage tables, arm.StageHold, arm.VendorFloor, arm.LedgerRead,
--                           arm.LedgerEvent, arm.LedgerCapacity, arm.DailyOpsValue,
--                           arm.DailyOpsVersion, arm.ColumnRole, arm.MaintenancePoint, arm.DailyOpsRow
--                  It does NOT drop the database, the [arm] schema, the ARM\sqltask_svc user, or
--                  anything in Mako. Mako keeps everything the merge already wrote;
--                  Mako.DLP.merge_socalgas would fail on its next call.
-- ORDER (§10)      Not part of the runbook: a teardown for a rebuild, or after retirement.
-- GUARDS           Refuses, changing nothing, unless ALL of these hold:
--                    * the current database is SoCalGas;
--                    * no ENABLED core.AdditionalProcesses step runs Mako.DLP.merge_socalgas;
--                    * if any data table holds rows, @Confirm below is set to the exact phrase.
-- REVERT           None: the arm rows are gone. Re-run 001-004 and let the fill reload what the
--                  vendor still serves. ⚠ Intra-day Daily Operations versions (S2), their
--                  first-seen times and the ledger's change history cannot be reloaded.
-- =====================================================================================

SET NOCOUNT ON;

-- ⚠ Set this to N'DROP SoCalGas arm data' to drop tables that hold rows.
DECLARE @Confirm NVARCHAR(100) = N'';

DECLARE @Problems    NVARCHAR(2000) = N'',
        @StepEnabled INT            = 0,
        @Rows        BIGINT         = 0,
        @Counts      NVARCHAR(1000);

IF (DB_NAME() <> N'SoCalGas')
    BEGIN
        SET @Problems += N' The current database is not SoCalGas.';
    END

IF (DB_ID(N'DataLoaderPlatform') IS NOT NULL)
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM DataLoaderPlatform.core.AdditionalProcesses
                  WHERE ProcessText LIKE N''%merge[_]socalgas%''
                    AND Enabled = 1;',
            N'@n INT OUTPUT',
            @n = @StepEnabled OUTPUT;
    END

IF (@StepEnabled > 0)
    BEGIN
        SET @Problems += N' An enabled core.AdditionalProcesses step still runs Mako.DLP.merge_socalgas; disable it first.';
    END

-- Data, log and stage tables only: the reference seeds always hold rows and are re-created by 001.
SELECT @Rows = ISNULL(SUM(ps.row_count), 0),
       @Counts = STRING_AGG(CONCAT(OBJECT_SCHEMA_NAME(ps.object_id), N'.', OBJECT_NAME(ps.object_id), N'=', ps.row_count), N', ')
    FROM sys.dm_db_partition_stats AS ps
    WHERE ps.index_id IN (0, 1)
      AND ps.row_count > 0
      AND ps.object_id IN (
            OBJECT_ID(N'arm.DailyOpsVersion'),
            OBJECT_ID(N'arm.DailyOpsValue'),
            OBJECT_ID(N'arm.LedgerCapacity'),
            OBJECT_ID(N'arm.LedgerEvent'),
            OBJECT_ID(N'arm.LedgerRead'),
            OBJECT_ID(N'arm.VendorFloor'),
            OBJECT_ID(N'arm.DailyOpsValue_Stage'),
            OBJECT_ID(N'arm.LedgerCell_Stage'),
            OBJECT_ID(N'arm.StageHold')
          );

IF (@Rows > 0 AND @Confirm <> N'DROP SoCalGas arm data')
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
        PRINT CONCAT(N'999: dropping the SoCalGas arm objects (', @Rows, N' data row(s)).');
    END
GO

DROP PROCEDURE IF EXISTS arm.usp_CompareArmToMako;
DROP PROCEDURE IF EXISTS arm.usp_RestampForMako;
DROP PROCEDURE IF EXISTS arm.usp_ValidateIntegrity;
DROP PROCEDURE IF EXISTS arm.usp_ValidateLoad;
DROP PROCEDURE IF EXISTS arm.usp_GetVendorFloor;
DROP PROCEDURE IF EXISTS arm.usp_SetVendorFloor;
DROP PROCEDURE IF EXISTS arm.usp_Apply_DailyOpsValue;
DROP PROCEDURE IF EXISTS arm.usp_Stage_DailyOpsValue;
DROP PROCEDURE IF EXISTS arm.usp_Discard_DailyOpsValueStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_LedgerCell;
DROP PROCEDURE IF EXISTS arm.usp_Stage_LedgerCell;
DROP PROCEDURE IF EXISTS arm.usp_Discard_LedgerCellStage;
GO

DROP VIEW IF EXISTS arm.vw_Mako_DailyOpsLatest;
DROP VIEW IF EXISTS arm.vw_Mako_DailyOpsVersions;
DROP VIEW IF EXISTS arm.vw_Mako_MaintenanceVintage;
GO

DROP TYPE IF EXISTS arm.DailyOpsValue_Type;
DROP TYPE IF EXISTS arm.LedgerCell_Type;
GO

DROP TABLE IF EXISTS arm.DailyOpsValue_Stage;
DROP TABLE IF EXISTS arm.LedgerCell_Stage;
DROP TABLE IF EXISTS arm.StageHold;
DROP TABLE IF EXISTS arm.VendorFloor;
DROP TABLE IF EXISTS arm.LedgerRead;
DROP TABLE IF EXISTS arm.LedgerEvent;
DROP TABLE IF EXISTS arm.LedgerCapacity;
DROP TABLE IF EXISTS arm.DailyOpsValue;      -- before arm.DailyOpsVersion (FK)
DROP TABLE IF EXISTS arm.DailyOpsVersion;
DROP TABLE IF EXISTS arm.ColumnRole;
DROP TABLE IF EXISTS arm.MaintenancePoint;
DROP TABLE IF EXISTS arm.DailyOpsRow;
GO

SET NOEXEC OFF;
GO
