USE [Mako];
GO

-- =====================================================================================
-- Eurostat - Mako: drop the legacy API_Loader staging tables, procs and chdd archive
-- (design §9.5 "Later", §10 step 11)                                        ⚠ DESTRUCTIVE
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only, a separate decision.
-- ORDER (§10)      Step 11, at least 30 days after the switch (step 8).
-- WHAT IT CHANGES  Drops exactly these objects, by schema-qualified name:
--                    procs  staging.usp_API_Eurostat_nrg_cb_gasm_Process, _nrg_ti_gasm_Process,
--                           _nrg_te_gasm_Process, _nrg_cb_pem_Process, _nrg_chdd_m_Process
--                    tables staging.API_Eurostat_nrg_cb_gasm (43.8M rows / 10.6 GB, D2),
--                           staging.API_Eurostat_nrg_ti_gasm, _nrg_te_gasm, _nrg_cb_pem,
--                           _nrg_chdd_m, and the orphan staging.API_Eurostat_ESTAT (~18 GB in all)
--                           ESTAT.nrg_chdd_m_Legacy (H2's archive: 519 vintages, 2.2 GB)
--                  and ONLY when @DropArchives = 1 (once the owner is satisfied):
--                           ESTAT.nrg_cb_gasm_Removed, _ti_gasm_Removed, _te_gasm_Removed,
--                           _cb_pem_Removed (H1/H5's archive-then-delete copies, E4)
--                  It NEVER touches the five ESTAT tables or their views. vendor.API_Info rows
--                  37-41 stay (inactive, for audit) - but they name these procs/tables, so
--                  re-activating them after this would fail every legacy run.
--                  Also at step 11, separately: DROP PROCEDURE arm.usp_CompareArmToMako in the
--                  Eurostat database.
-- GUARDS           Refuses, dropping nothing, unless ALL of these hold:
--                    * @Confirm below is set to the exact phrase;
--                    * vendor.API_Info 37-41 are all inactive;
--                    * the last legacy run (MAX API_Param of API_Info_Log 37-41) is >= 30 days ago;
--                    * ESTAT.nrg_chdd_m is the rebuilt table (so _Legacy really is the legacy one);
--                    * the Mako.DLP.merge_eurostat step is ENABLED;
--                    * no SQL module other than the five procs references any object dropped.
--                  The refusal prints the row counts.
-- REVERT           None: rollback (§9.7) is no longer possible afterwards. Restore from backup.
-- =====================================================================================

SET NOCOUNT ON;

-- ⚠ Set this to N'DROP Eurostat legacy staging and procs' to proceed.
DECLARE @Confirm NVARCHAR(100) = N'';

-- ⚠ 1 = also drop the four ESTAT.<table>_Removed archives.
DECLARE @DropArchives BIT = 0;

DECLARE @Problems    NVARCHAR(4000) = N'',
        @LastRun     DATE,
        @StepEnabled INT            = 0,
        @Refs        NVARCHAR(MAX),
        @Counts      NVARCHAR(MAX);

DECLARE @Legacy TABLE
(
    ObjectName NVARCHAR(256) NOT NULL PRIMARY KEY,
    SchemaName SYSNAME       NOT NULL,
    EntityName SYSNAME       NOT NULL,
    Kind       CHAR(1)       NOT NULL   -- P proc, T table, A archive (only with @DropArchives)
);

INSERT INTO @Legacy (ObjectName, SchemaName, EntityName, Kind)
    VALUES (N'staging.usp_API_Eurostat_nrg_cb_gasm_Process', N'staging', N'usp_API_Eurostat_nrg_cb_gasm_Process', 'P'),
           (N'staging.usp_API_Eurostat_nrg_ti_gasm_Process', N'staging', N'usp_API_Eurostat_nrg_ti_gasm_Process', 'P'),
           (N'staging.usp_API_Eurostat_nrg_te_gasm_Process', N'staging', N'usp_API_Eurostat_nrg_te_gasm_Process', 'P'),
           (N'staging.usp_API_Eurostat_nrg_cb_pem_Process',  N'staging', N'usp_API_Eurostat_nrg_cb_pem_Process',  'P'),
           (N'staging.usp_API_Eurostat_nrg_chdd_m_Process',  N'staging', N'usp_API_Eurostat_nrg_chdd_m_Process',  'P'),
           (N'staging.API_Eurostat_nrg_cb_gasm',             N'staging', N'API_Eurostat_nrg_cb_gasm',             'T'),
           (N'staging.API_Eurostat_nrg_ti_gasm',             N'staging', N'API_Eurostat_nrg_ti_gasm',             'T'),
           (N'staging.API_Eurostat_nrg_te_gasm',             N'staging', N'API_Eurostat_nrg_te_gasm',             'T'),
           (N'staging.API_Eurostat_nrg_cb_pem',              N'staging', N'API_Eurostat_nrg_cb_pem',              'T'),
           (N'staging.API_Eurostat_nrg_chdd_m',              N'staging', N'API_Eurostat_nrg_chdd_m',              'T'),
           (N'staging.API_Eurostat_ESTAT',                   N'staging', N'API_Eurostat_ESTAT',                   'T'),
           (N'ESTAT.nrg_chdd_m_Legacy',                      N'ESTAT',   N'nrg_chdd_m_Legacy',                    'T'),
           (N'ESTAT.nrg_cb_gasm_Removed',                    N'ESTAT',   N'nrg_cb_gasm_Removed',                  'A'),
           (N'ESTAT.nrg_ti_gasm_Removed',                    N'ESTAT',   N'nrg_ti_gasm_Removed',                  'A'),
           (N'ESTAT.nrg_te_gasm_Removed',                    N'ESTAT',   N'nrg_te_gasm_Removed',                  'A'),
           (N'ESTAT.nrg_cb_pem_Removed',                     N'ESTAT',   N'nrg_cb_pem_Removed',                   'A');

IF (ISNULL(@DropArchives, 0) = 0)
    BEGIN
        DELETE FROM @Legacy
            WHERE Kind = 'A';
    END

-- Later batches read the archive switch from the session context.
EXEC sp_set_session_context @key = N'EurostatDropArchives', @value = @DropArchives;

IF (NOT EXISTS (
        SELECT 1
            FROM @Legacy AS l
            WHERE OBJECT_ID(l.ObjectName) IS NOT NULL
    ))
    BEGIN
        PRINT N'DropLegacy: none of the objects exists; nothing to do.';
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        IF (EXISTS (
                SELECT 1
                    FROM vendor.API_Info
                    WHERE Id IN (37, 38, 39, 40, 41)
                      AND ISNULL(IsActive, 0) = 1
            ))
            BEGIN
                SET @Problems += N' vendor.API_Info 37-41 are not all inactive.';
            END

        SELECT @LastRun = MAX(TRY_CAST(l.API_Param AS DATE))
            FROM vendor.API_Info_Log AS l
            WHERE l.API_Id IN (37, 38, 39, 40, 41);

        IF (@LastRun IS NOT NULL AND @LastRun > DATEADD(DAY, -30, CAST(GETDATE() AS DATE)))
            BEGIN
                SET @Problems += CONCAT(N' The legacy loader last ran on ', CONVERT(CHAR(10), @LastRun, 23), N', less than 30 days ago.');
            END

        IF (COL_LENGTH(N'ESTAT.nrg_chdd_m', N'FreqCode') IS NULL)
            BEGIN
                SET @Problems += N' ESTAT.nrg_chdd_m is not the rebuilt table; ESTAT.nrg_chdd_m_Legacy may still be needed.';
            END

        IF (DB_ID(N'DataLoaderPlatform') IS NULL)
            BEGIN
                SET @Problems += N' Database DataLoaderPlatform is not on this server; cannot confirm the merge step is enabled.';
            END
        ELSE
            BEGIN
                EXEC sp_executesql
                    N'SELECT @n = COUNT(*)
                          FROM DataLoaderPlatform.core.AdditionalProcesses
                          WHERE ProcessText LIKE N''%merge[_]eurostat%''
                            AND Enabled = 1;',
                    N'@n INT OUTPUT',
                    @n = @StepEnabled OUTPUT;

                IF (@StepEnabled = 0)
                    BEGIN
                        SET @Problems += N' The Mako.DLP.merge_eurostat step is not enabled.';
                    END
            END

        -- Any module outside the five legacy procs that still uses one of the objects.
        SELECT @Refs = STRING_AGG(CAST(CONCAT(OBJECT_SCHEMA_NAME(d.referencing_id), N'.', OBJECT_NAME(d.referencing_id), N' -> ', d.referenced_entity_name) AS NVARCHAR(MAX)), N', ')
            FROM sys.sql_expression_dependencies AS d
                JOIN @Legacy AS l
                    ON  l.EntityName = d.referenced_entity_name
                    AND ISNULL(d.referenced_schema_name, l.SchemaName) = l.SchemaName
            WHERE d.referenced_database_name IS NULL
              AND NOT EXISTS (
                    SELECT 1
                        FROM @Legacy AS p
                        WHERE p.Kind = 'P'
                          AND OBJECT_ID(p.ObjectName) = d.referencing_id
                  );

        IF (@Refs IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' Still referenced by: ', LEFT(@Refs, 600), N'.');
            END

        SELECT @Counts = STRING_AGG(CAST(CONCAT(OBJECT_SCHEMA_NAME(ps.object_id), N'.', OBJECT_NAME(ps.object_id), N' = ', ps.row_count, N' row(s)') AS NVARCHAR(MAX)), N', ')
            FROM sys.dm_db_partition_stats AS ps
                JOIN @Legacy AS l
                    ON  l.Kind IN ('T', 'A')
                    AND OBJECT_ID(l.ObjectName) = ps.object_id
            WHERE ps.index_id IN (0, 1);

        IF (@Confirm <> N'DROP Eurostat legacy staging and procs')
            BEGIN
                SET @Problems += N' @Confirm is not set.';
            END

        IF (@Problems <> N'')
            BEGIN
                SET @Problems += CONCAT(N' [', LEFT(ISNULL(@Counts, N'no rows'), 1200), N']');
                RAISERROR(N'DropLegacy refused, nothing dropped:%s', 16, 1, @Problems);
                SET NOEXEC ON;
            END
        ELSE
            BEGIN
                PRINT CONCAT(N'DropLegacy: dropping the five legacy procs, the staging tables and ESTAT.nrg_chdd_m_Legacy',
                             CASE WHEN @DropArchives = 1 THEN N' and the _Removed archives' ELSE N'' END,
                             N' (', LEFT(ISNULL(@Counts, N'no rows'), 1500), N').');
            END
    END
GO

DROP PROCEDURE IF EXISTS staging.usp_API_Eurostat_nrg_cb_gasm_Process;
DROP PROCEDURE IF EXISTS staging.usp_API_Eurostat_nrg_ti_gasm_Process;
DROP PROCEDURE IF EXISTS staging.usp_API_Eurostat_nrg_te_gasm_Process;
DROP PROCEDURE IF EXISTS staging.usp_API_Eurostat_nrg_cb_pem_Process;
DROP PROCEDURE IF EXISTS staging.usp_API_Eurostat_nrg_chdd_m_Process;
GO

DROP TABLE IF EXISTS staging.API_Eurostat_nrg_cb_gasm;
DROP TABLE IF EXISTS staging.API_Eurostat_nrg_ti_gasm;
DROP TABLE IF EXISTS staging.API_Eurostat_nrg_te_gasm;
DROP TABLE IF EXISTS staging.API_Eurostat_nrg_cb_pem;
DROP TABLE IF EXISTS staging.API_Eurostat_nrg_chdd_m;
DROP TABLE IF EXISTS staging.API_Eurostat_ESTAT;
DROP TABLE IF EXISTS ESTAT.nrg_chdd_m_Legacy;
GO

IF (CAST(SESSION_CONTEXT(N'EurostatDropArchives') AS BIT) = 1)
    BEGIN
        DROP TABLE IF EXISTS ESTAT.nrg_cb_gasm_Removed;
        DROP TABLE IF EXISTS ESTAT.nrg_ti_gasm_Removed;
        DROP TABLE IF EXISTS ESTAT.nrg_te_gasm_Removed;
        DROP TABLE IF EXISTS ESTAT.nrg_cb_pem_Removed;
    END

PRINT N'DropLegacy: done.';
GO

SET NOEXEC OFF;
GO

EXEC sp_set_session_context @key = N'EurostatDropArchives', @value = NULL;
GO
