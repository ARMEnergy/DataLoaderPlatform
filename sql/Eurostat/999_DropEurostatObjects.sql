USE [Eurostat];
GO

-- =====================================================================================
-- Eurostat 999 - drop every [arm] object that 001-004 create.  ⚠ DESTRUCTIVE
--
-- WHERE IT RUNS    ARMH-OPSDB01 (or DEV) / database Eurostat. 🔒 Owner only.
-- WHAT IT CHANGES  Drops, in dependency order and by explicit [arm]-qualified name only:
--                    procs  usp_CompareArmToMako, usp_ValidateIntegrity, usp_ValidateLoad,
--                           usp_Apply_/usp_Stage_/usp_Discard_<ds>Stage for the five datasets
--                    types  arm.<ds>_Type (x5), arm.DimensionCode_Type, arm.StatusLabel_Type
--                    tables arm.<ds> (x5), arm.<ds>_Stage (x5), arm.DimensionCode,
--                           arm.StatusLabel, arm.Dataset, arm.DatasetRelease, arm.StageHold
--                  It does NOT drop the database, the [arm] schema, the ARM\sqltask_svc user,
--                  or anything in Mako. Mako keeps everything the merge already wrote.
-- ORDER (§10)      Not part of the runbook: a teardown for a rebuild, or after retirement.
-- GUARDS           Refuses, changing nothing, unless ALL of these hold:
--                    * the current database is Eurostat;
--                    * no ENABLED core.AdditionalProcesses step runs Mako.DLP.merge_eurostat
--                      (it reads these tables after every run);
--                    * the patched legacy procs no longer depend on arm.DimensionCode, i.e.
--                      no Mako module references Eurostat.arm.DimensionCode (they resolve
--                      labels through it during a rollback, §9.7) - unless @Confirm is set;
--                    * if any data table holds rows, @Confirm below is set to the exact phrase.
--                  The refusal prints the row counts it found.
-- REVERT           None: the arm rows are gone. Re-run 001-004; the next run reloads every
--                  dataset in full (each load is a backfill, §5.6).
-- =====================================================================================

SET NOCOUNT ON;

-- ⚠ Set this to N'DROP Eurostat arm data' to drop tables that hold rows.
DECLARE @Confirm NVARCHAR(100) = N'';

DECLARE @Problems    NVARCHAR(2000) = N'',
        @StepEnabled INT            = 0,
        @MakoRefs    INT            = 0,
        @Rows        BIGINT         = 0,
        @Counts      NVARCHAR(1000);

IF (DB_NAME() <> N'Eurostat')
    BEGIN
        SET @Problems += N' The current database is not Eurostat.';
    END

IF (DB_ID(N'DataLoaderPlatform') IS NOT NULL)
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM DataLoaderPlatform.core.AdditionalProcesses
                  WHERE ProcessText LIKE N''%merge[_]eurostat%''
                    AND Enabled = 1;',
            N'@n INT OUTPUT',
            @n = @StepEnabled OUTPUT;
    END

IF (@StepEnabled > 0)
    BEGIN
        SET @Problems += N' An enabled core.AdditionalProcesses step still runs Mako.DLP.merge_eurostat; disable it first.';
    END

IF (DB_ID(N'Mako') IS NOT NULL)
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM Mako.sys.sql_expression_dependencies AS d
                  WHERE d.referenced_database_name = N''Eurostat''
                    AND d.referenced_entity_name = N''DimensionCode'';',
            N'@n INT OUTPUT',
            @n = @MakoRefs OUTPUT;
    END

IF (@MakoRefs > 0 AND @Confirm <> N'DROP Eurostat arm data')
    BEGIN
        SET @Problems += CONCAT(N' ', @MakoRefs, N' Mako module reference(s) to Eurostat.arm.DimensionCode exist (the patched legacy procs / the merge); dropping it breaks a rollback. Set @Confirm to proceed.');
    END

SELECT @Rows = ISNULL(SUM(ps.row_count), 0),
       @Counts = STRING_AGG(CONCAT(OBJECT_SCHEMA_NAME(ps.object_id), N'.', OBJECT_NAME(ps.object_id), N'=', ps.row_count), N', ')
    FROM sys.dm_db_partition_stats AS ps
    WHERE ps.index_id IN (0, 1)
      AND ps.object_id IN (
            OBJECT_ID(N'arm.nrg_cb_gasm'),
            OBJECT_ID(N'arm.nrg_ti_gasm'),
            OBJECT_ID(N'arm.nrg_te_gasm'),
            OBJECT_ID(N'arm.nrg_cb_pem'),
            OBJECT_ID(N'arm.nrg_chdd_m'),
            OBJECT_ID(N'arm.nrg_cb_gasm_Stage'),
            OBJECT_ID(N'arm.nrg_ti_gasm_Stage'),
            OBJECT_ID(N'arm.nrg_te_gasm_Stage'),
            OBJECT_ID(N'arm.nrg_cb_pem_Stage'),
            OBJECT_ID(N'arm.nrg_chdd_m_Stage'),
            OBJECT_ID(N'arm.DimensionCode'),
            OBJECT_ID(N'arm.StatusLabel'),
            OBJECT_ID(N'arm.Dataset'),
            OBJECT_ID(N'arm.DatasetRelease'),
            OBJECT_ID(N'arm.StageHold')
          );

IF (@Rows > 0 AND @Confirm <> N'DROP Eurostat arm data')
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
        PRINT CONCAT(N'999: dropping the Eurostat arm objects (', @Rows, N' row(s)).');
    END
GO

DROP PROCEDURE IF EXISTS arm.usp_CompareArmToMako;
DROP PROCEDURE IF EXISTS arm.usp_ValidateIntegrity;
DROP PROCEDURE IF EXISTS arm.usp_ValidateLoad;
DROP PROCEDURE IF EXISTS arm.usp_Apply_nrg_cb_gasm;
DROP PROCEDURE IF EXISTS arm.usp_Stage_nrg_cb_gasm;
DROP PROCEDURE IF EXISTS arm.usp_Discard_nrg_cb_gasmStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_nrg_ti_gasm;
DROP PROCEDURE IF EXISTS arm.usp_Stage_nrg_ti_gasm;
DROP PROCEDURE IF EXISTS arm.usp_Discard_nrg_ti_gasmStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_nrg_te_gasm;
DROP PROCEDURE IF EXISTS arm.usp_Stage_nrg_te_gasm;
DROP PROCEDURE IF EXISTS arm.usp_Discard_nrg_te_gasmStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_nrg_cb_pem;
DROP PROCEDURE IF EXISTS arm.usp_Stage_nrg_cb_pem;
DROP PROCEDURE IF EXISTS arm.usp_Discard_nrg_cb_pemStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_nrg_chdd_m;
DROP PROCEDURE IF EXISTS arm.usp_Stage_nrg_chdd_m;
DROP PROCEDURE IF EXISTS arm.usp_Discard_nrg_chdd_mStage;
GO

DROP TYPE IF EXISTS arm.nrg_cb_gasm_Type;
DROP TYPE IF EXISTS arm.nrg_ti_gasm_Type;
DROP TYPE IF EXISTS arm.nrg_te_gasm_Type;
DROP TYPE IF EXISTS arm.nrg_cb_pem_Type;
DROP TYPE IF EXISTS arm.nrg_chdd_m_Type;
DROP TYPE IF EXISTS arm.DimensionCode_Type;
DROP TYPE IF EXISTS arm.StatusLabel_Type;
GO

DROP TABLE IF EXISTS arm.nrg_cb_gasm_Stage;
DROP TABLE IF EXISTS arm.nrg_ti_gasm_Stage;
DROP TABLE IF EXISTS arm.nrg_te_gasm_Stage;
DROP TABLE IF EXISTS arm.nrg_cb_pem_Stage;
DROP TABLE IF EXISTS arm.nrg_chdd_m_Stage;
DROP TABLE IF EXISTS arm.StageHold;
DROP TABLE IF EXISTS arm.DatasetRelease;
DROP TABLE IF EXISTS arm.Dataset;
DROP TABLE IF EXISTS arm.StatusLabel;
DROP TABLE IF EXISTS arm.DimensionCode;
DROP TABLE IF EXISTS arm.nrg_cb_gasm;
DROP TABLE IF EXISTS arm.nrg_ti_gasm;
DROP TABLE IF EXISTS arm.nrg_te_gasm;
DROP TABLE IF EXISTS arm.nrg_cb_pem;
DROP TABLE IF EXISTS arm.nrg_chdd_m;
GO

SET NOEXEC OFF;
GO
