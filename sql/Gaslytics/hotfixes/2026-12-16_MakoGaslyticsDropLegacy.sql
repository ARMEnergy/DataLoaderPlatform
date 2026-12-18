USE [Mako];
GO

-- =====================================================================================
-- Gaslytics - Mako: drop the legacy API_Loader staging tables and procs  ⚠ DESTRUCTIVE
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only, a separate decision.
-- ORDER (§9)       Step 12 (program step 8), at least 30 days after the switch.
-- WHAT IT CHANGES  Drops exactly these objects, by schema-qualified name:
--                    procs  staging.usp_API_Gaslytics_14_Day_Ahead_Process
--                           staging.usp_API_Gaslytics_Market_Balances_Process
--                           staging.usp_API_Gaslytics_Pipeline_Flows_Process   (unconfigured old V1 proc)
--                           staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2
--                    tables staging.API_Gaslytics_14_Day_Ahead
--                           staging.API_Gaslytics_Market_Balances
--                           staging.API_Gaslytics_Pipeline_Flows             (~91M raw rows)
--                  vendor.API_Info rows 63/64/65 stay (inactive, for audit) - but they name
--                  these procs/tables, so re-activating them after this would fail every tick.
--                  Not dropped: vendor.Gaslytics_14_Day_Ahead_O6Deleted (H1's copy of the 28
--                  deleted rows) and vendor.Gaslytics_Pipeline_Flows_GhostSwept (H5) - drop
--                  those by hand once nobody needs them.
-- GUARDS           Refuses, dropping nothing, unless ALL of these hold:
--                    * @Confirm below is set to the exact phrase;
--                    * vendor.API_Info 63/64/65 are all inactive;
--                    * the swap (BuildEvent 'SWAP') is >= 30 days old;
--                    * the Mako.DLP.merge_gaslytics step is ENABLED;
--                    * no SQL module other than these four procs references any of the seven.
--                  The refusal prints the staging tables' row counts.
-- REVERT           None: rollback (§8.7) is no longer possible afterwards. Restore from backup.
-- =====================================================================================

SET NOCOUNT ON;

-- ⚠ Set this to N'DROP Gaslytics legacy staging and procs' to proceed.
DECLARE @Confirm NVARCHAR(100) = N'';

DECLARE @Problems    NVARCHAR(2000) = N'',
        @SwapAt      DATETIME2(3),
        @StepEnabled INT            = 0,
        @Refs        NVARCHAR(1000),
        @Counts      NVARCHAR(1000);

DECLARE @Legacy TABLE (ObjectName NVARCHAR(256) NOT NULL PRIMARY KEY, EntityName SYSNAME NOT NULL, IsProc BIT NOT NULL);

INSERT INTO @Legacy (ObjectName, EntityName, IsProc)
    VALUES (N'staging.usp_API_Gaslytics_14_Day_Ahead_Process',     N'usp_API_Gaslytics_14_Day_Ahead_Process',     1),
           (N'staging.usp_API_Gaslytics_Market_Balances_Process',  N'usp_API_Gaslytics_Market_Balances_Process',  1),
           (N'staging.usp_API_Gaslytics_Pipeline_Flows_Process',   N'usp_API_Gaslytics_Pipeline_Flows_Process',   1),
           (N'staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2', N'usp_API_Gaslytics_Pipeline_Flows_Process_V2', 1),
           (N'staging.API_Gaslytics_14_Day_Ahead',                 N'API_Gaslytics_14_Day_Ahead',                 0),
           (N'staging.API_Gaslytics_Market_Balances',              N'API_Gaslytics_Market_Balances',              0),
           (N'staging.API_Gaslytics_Pipeline_Flows',               N'API_Gaslytics_Pipeline_Flows',               0);

IF (NOT EXISTS (
        SELECT 1
            FROM @Legacy AS l
            WHERE OBJECT_ID(l.ObjectName) IS NOT NULL
    ))
    BEGIN
        PRINT N'DropLegacy: none of the legacy objects exists; nothing to do.';
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        IF (EXISTS (
                SELECT 1
                    FROM vendor.API_Info
                    WHERE Id IN (63, 64, 65)
                      AND ISNULL(IsActive, 0) = 1
            ))
            BEGIN
                SET @Problems += N' vendor.API_Info 63/64/65 are not all inactive.';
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
                        SET @Problems += N' The Mako.DLP.merge_gaslytics step is not enabled.';
                    END
            END

        -- Any module outside the four legacy procs that still uses one of the seven objects.
        SELECT @Refs = STRING_AGG(CONCAT(OBJECT_SCHEMA_NAME(d.referencing_id), N'.', OBJECT_NAME(d.referencing_id), N' -> ', d.referenced_entity_name), N', ')
            FROM sys.sql_expression_dependencies AS d
                JOIN @Legacy AS l
                    ON l.EntityName = d.referenced_entity_name
            WHERE ISNULL(d.referenced_schema_name, N'staging') = N'staging'
              AND d.referenced_database_name IS NULL
              AND NOT EXISTS (
                    SELECT 1
                        FROM @Legacy AS p
                        WHERE p.IsProc = 1
                          AND OBJECT_ID(p.ObjectName) = d.referencing_id
                  );

        IF (@Refs IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' Still referenced by: ', LEFT(@Refs, 600), N'.');
            END

        SELECT @Counts = STRING_AGG(CONCAT(OBJECT_SCHEMA_NAME(ps.object_id), N'.', OBJECT_NAME(ps.object_id), N' = ', ps.row_count, N' row(s)'), N', ')
            FROM sys.dm_db_partition_stats AS ps
                JOIN @Legacy AS l
                    ON  l.IsProc = 0
                    AND OBJECT_ID(l.ObjectName) = ps.object_id
            WHERE ps.index_id IN (0, 1);

        IF (@Confirm <> N'DROP Gaslytics legacy staging and procs')
            BEGIN
                SET @Problems += N' @Confirm is not set.';
            END

        IF (@Problems <> N'')
            BEGIN
                SET @Problems += CONCAT(N' [', ISNULL(@Counts, N'no staging rows'), N']');
                RAISERROR(N'DropLegacy refused, nothing dropped:%s', 16, 1, @Problems);
                SET NOEXEC ON;
            END
        ELSE
            BEGIN
                PRINT CONCAT(N'DropLegacy: dropping the four legacy procs and the staging tables (', @Counts, N').');
            END
    END
GO

DROP PROCEDURE IF EXISTS staging.usp_API_Gaslytics_14_Day_Ahead_Process;
DROP PROCEDURE IF EXISTS staging.usp_API_Gaslytics_Market_Balances_Process;
DROP PROCEDURE IF EXISTS staging.usp_API_Gaslytics_Pipeline_Flows_Process;
DROP PROCEDURE IF EXISTS staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2;
GO

DROP TABLE IF EXISTS staging.API_Gaslytics_14_Day_Ahead;
DROP TABLE IF EXISTS staging.API_Gaslytics_Market_Balances;
DROP TABLE IF EXISTS staging.API_Gaslytics_Pipeline_Flows;

PRINT N'DropLegacy: done.';
GO

SET NOEXEC OFF;
GO
