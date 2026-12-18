USE [Mako];
GO

-- =====================================================================================
-- Gaslytics - Mako: drop the retired pipeline-flows tables  ⚠ DESTRUCTIVE (~182 GB)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only, a separate decision.
-- ORDER (§9)       Step 12, at least 30 days after the switch (step 8).
-- WHAT IT CHANGES  DROP TABLE vendor.Gaslytics_Pipeline_Flows_Old (old V1, ~126 GB) and
--                  DROP TABLE vendor.Gaslytics_Pipeline_Flows_V2 (~56 GB). Nothing else.
--                  Records BuildEvent 'DROP_OLD_TABLES'.
-- GUARDS           Refuses, dropping nothing, unless ALL of these hold:
--                    * @Confirm below is set to the exact phrase;
--                    * V1 is the rebuilt table, and the swap (BuildEvent 'SWAP') is >= 30 days old;
--                    * the core.AdditionalProcesses step running Mako.DLP.merge_gaslytics is
--                      ENABLED (the loader feeds V1; this is not a rolled-back state);
--                    * vendor.API_Info 63/64/65 are all inactive;
--                    * no view, proc or function still references either table (after H4b the
--                      V2 view reads V1; after H2b the legacy V2 proc writes V1).
--                  The refusal prints what it found, with both tables' row counts.
-- REVERT           None. Undoing the swap (§8.7) is impossible after this; restore from backup.
-- =====================================================================================

SET NOCOUNT ON;

-- ⚠ Set this to N'DROP Gaslytics_Pipeline_Flows_Old and _V2' to proceed.
DECLARE @Confirm NVARCHAR(100) = N'';

DECLARE @Problems    NVARCHAR(2000) = N'',
        @SwapAt      DATETIME2(3),
        @StepEnabled INT            = 0,
        @Refs        NVARCHAR(1000),
        @Counts      NVARCHAR(1000);

IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old', N'U') IS NULL
    AND OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_V2', N'U') IS NULL)
    BEGIN
        PRINT N'DropOldTables: neither table exists; nothing to do.';
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        IF (COL_LENGTH(N'vendor.Gaslytics_Pipeline_Flows', N'dlp_last_update') IS NULL)
            BEGIN
                SET @Problems += N' vendor.Gaslytics_Pipeline_Flows is not the rebuilt V1.';
            END

        IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_BuildEvent', N'U') IS NOT NULL)
            BEGIN
                SELECT @SwapAt = e.EventAtUtc
                    FROM vendor.Gaslytics_Pipeline_Flows_BuildEvent AS e
                    WHERE e.EventName = 'SWAP';
            END

        IF (@SwapAt IS NULL OR @SwapAt > DATEADD(DAY, -30, SYSUTCDATETIME()))
            BEGIN
                SET @Problems += CONCAT(N' The swap is not 30 days old (recorded: ', ISNULL(CONVERT(CHAR(19), @SwapAt, 120) + N' UTC', N'none'), N').');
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
                          WHERE ProcessText LIKE N''%merge[_]gaslytics%''
                            AND Enabled = 1;',
                    N'@n INT OUTPUT',
                    @n = @StepEnabled OUTPUT;

                IF (@StepEnabled = 0)
                    BEGIN
                        SET @Problems += N' The Mako.DLP.merge_gaslytics step is not enabled (a rollback may be in progress).';
                    END
            END

        IF (EXISTS (
                SELECT 1
                    FROM vendor.API_Info
                    WHERE Id IN (63, 64, 65)
                      AND ISNULL(IsActive, 0) = 1
            ))
            BEGIN
                SET @Problems += N' vendor.API_Info 63/64/65 are not all inactive (a rollback may be in progress).';
            END

        SELECT @Refs = STRING_AGG(CONCAT(OBJECT_SCHEMA_NAME(d.referencing_id), N'.', OBJECT_NAME(d.referencing_id), N' -> ', d.referenced_entity_name), N', ')
            FROM sys.sql_expression_dependencies AS d
            WHERE d.referenced_entity_name IN (N'Gaslytics_Pipeline_Flows_Old', N'Gaslytics_Pipeline_Flows_V2')
              AND ISNULL(d.referenced_schema_name, N'vendor') = N'vendor'
              AND d.referenced_database_name IS NULL;

        IF (@Refs IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' Still referenced by: ', @Refs, N'.');
            END

        SELECT @Counts = STRING_AGG(CONCAT(OBJECT_NAME(ps.object_id), N' = ', ps.row_count, N' row(s)'), N', ')
            FROM sys.dm_db_partition_stats AS ps
            WHERE ps.index_id IN (0, 1)
              AND ps.object_id IN (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old'), OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_V2'));

        IF (@Confirm <> N'DROP Gaslytics_Pipeline_Flows_Old and _V2')
            BEGIN
                SET @Problems += N' @Confirm is not set.';
            END

        IF (@Problems <> N'')
            BEGIN
                SET @Problems += CONCAT(N' [', ISNULL(@Counts, N'no rows'), N']');
                RAISERROR(N'DropOldTables refused, nothing dropped:%s', 16, 1, @Problems);
                SET NOEXEC ON;
            END
        ELSE
            BEGIN
                PRINT CONCAT(N'DropOldTables: dropping ', @Counts, N'.');
            END
    END
GO

DROP TABLE IF EXISTS vendor.Gaslytics_Pipeline_Flows_Old;
DROP TABLE IF EXISTS vendor.Gaslytics_Pipeline_Flows_V2;

IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_BuildEvent', N'U') IS NOT NULL)
    BEGIN
        DELETE FROM vendor.Gaslytics_Pipeline_Flows_BuildEvent
            WHERE EventName = 'DROP_OLD_TABLES';

        INSERT INTO vendor.Gaslytics_Pipeline_Flows_BuildEvent (EventName, Detail)
            VALUES ('DROP_OLD_TABLES', N'vendor.Gaslytics_Pipeline_Flows_Old and vendor.Gaslytics_Pipeline_Flows_V2 dropped.');
    END

PRINT N'DropOldTables: done.';
GO

SET NOEXEC OFF;
GO
