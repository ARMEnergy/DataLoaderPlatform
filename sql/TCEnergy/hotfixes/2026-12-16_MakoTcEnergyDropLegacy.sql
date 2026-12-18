USE [Mako];
GO

-- =====================================================================================
-- TCEnergy - Mako: drop the legacy API_Loader staging tables and raw procs   ⚠ DESTRUCTIVE
-- (design §9.7 "Later", §10 step 11)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only, a separate decision.
-- ORDER (§10)      Step 11, at least 30 days after the switch (step 8) of ALL FOUR feeds.
-- WHAT IT CHANGES  Drops exactly these objects, by schema-qualified name:
--                    procs  staging.usp_TC_Energy_Gas_Day_Summary_Process
--                           staging.usp_NGTL_GP_MMCF_Process
--                           staging.usp_TC_Energy_NGTL_E6M3_Process
--                           staging.usp_TC_Energy_NGTL_Outages_Process
--                    tables staging.TC_Energy_Gas_Day_Summary, staging.NGTL_GP_MMCF,
--                           staging.TC_Energy_NGTL_E6M3, staging.TC_Energy_NGTL_Outages
--                  and, ONLY if @DropArchives = 1 (the owner is satisfied with TC8's originals):
--                           vendor.TC_Energy_Gas_Day_Summary_Removed, canada.NGTL_GP_MMCF_Removed
--                  It NEVER touches the four tables (vendor.TC_Energy_Gas_Day_Summary,
--                  canada.NGTL_GP_MMCF, canada.TC_Energy_NGTL_E6M3, canada.TC_Energy_NGTL_Outages)
--                  or their four views - the WCSB dashboard's grants stay (checked at the end).
--                  vendor.API_Info rows 16/23/24/25 stay (inactive, for audit) - but they name these
--                  procs/tables, so re-activating them after this would fail every tick.
-- GUARDS           Refuses, dropping nothing, unless ALL of these hold:
--                    * @Confirm below is set to the exact phrase;
--                    * vendor.API_Info 16/23/24/25 are all inactive;
--                    * no vendor.API_Info_Log row for them is newer than 30 days;
--                    * both TCEnergy merge steps (Mako.DLP.merge_tcenergy and
--                      Mako.DLP.merge_tcenergy_gpmmcf) are ENABLED;
--                    * no SQL module other than the four procs references any of the eight objects;
--                    * the WCSB dashboard's SELECT grants (canada.NGTL_GP_MMCF and
--                      canada.V_TC_Energy_NGTL_Outages, -Dev and -Prd) are present BEFORE it starts,
--                      so the post-check at the end can only ever report damage this script did.
--                  The refusal prints the staging tables' row counts.
-- REVERT           None: rollback (§9.8) is no longer possible afterwards. Restore from backup.
-- =====================================================================================

SET NOCOUNT ON;

-- ⚠ Set this to N'DROP TCEnergy legacy staging and procs' to proceed.
DECLARE @Confirm      NVARCHAR(100) = N'';
-- ⚠ Set to 1 to also drop the two TC8 archives (the original fabricated-zero rows).
DECLARE @DropArchives BIT           = 0;

DECLARE @Problems      NVARCHAR(4000) = N'',
        @LastLog       DATETIME,
        @StepEnabled   INT            = 0,
        @Refs          NVARCHAR(1000),
        @Counts        NVARCHAR(1000),
        @MissingGrants NVARCHAR(1000);

DECLARE @Legacy TABLE (ObjectName NVARCHAR(256) NOT NULL PRIMARY KEY, EntityName SYSNAME NOT NULL, IsProc BIT NOT NULL);

INSERT INTO @Legacy (ObjectName, EntityName, IsProc)
    VALUES (N'staging.usp_TC_Energy_Gas_Day_Summary_Process', N'usp_TC_Energy_Gas_Day_Summary_Process', 1),
           (N'staging.usp_NGTL_GP_MMCF_Process',              N'usp_NGTL_GP_MMCF_Process',              1),
           (N'staging.usp_TC_Energy_NGTL_E6M3_Process',       N'usp_TC_Energy_NGTL_E6M3_Process',       1),
           (N'staging.usp_TC_Energy_NGTL_Outages_Process',    N'usp_TC_Energy_NGTL_Outages_Process',    1),
           (N'staging.TC_Energy_Gas_Day_Summary',             N'TC_Energy_Gas_Day_Summary',             0),
           (N'staging.NGTL_GP_MMCF',                          N'NGTL_GP_MMCF',                          0),
           (N'staging.TC_Energy_NGTL_E6M3',                   N'TC_Energy_NGTL_E6M3',                   0),
           (N'staging.TC_Energy_NGTL_Outages',                N'TC_Energy_NGTL_Outages',                0);

IF (NOT EXISTS (
        SELECT 1
            FROM @Legacy AS l
            WHERE OBJECT_ID(l.ObjectName) IS NOT NULL
    )
    AND (@DropArchives = 0
         OR (OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary_Removed', N'U') IS NULL
             AND OBJECT_ID(N'canada.NGTL_GP_MMCF_Removed', N'U') IS NULL)))
    BEGIN
        PRINT N'DropLegacy: none of the legacy objects exists; nothing to do.';
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        IF (EXISTS (
                SELECT 1
                    FROM vendor.API_Info
                    WHERE Id IN (16, 23, 24, 25)
                      AND ISNULL(IsActive, 0) = 1
            ))
            BEGIN
                SET @Problems += N' vendor.API_Info 16/23/24/25 are not all inactive.';
            END

        SELECT @LastLog = MAX(l.RecordDate)
            FROM vendor.API_Info_Log AS l
            WHERE l.API_Id IN (16, 23, 24, 25);

        IF (@LastLog IS NOT NULL AND @LastLog > DATEADD(DAY, -30, GETDATE()))
            BEGIN
                SET @Problems += CONCAT(N' The last legacy log row for 16/23/24/25 is only from ', CONVERT(CHAR(19), @LastLog, 120),
                                        N' (server time); wait 30 days after the switch.');
            END

        IF (DB_ID(N'DataLoaderPlatform') IS NULL)
            BEGIN
                SET @Problems += N' Database DataLoaderPlatform is not on this server; cannot confirm the merge steps are enabled.';
            END
        ELSE
            BEGIN
                EXEC sp_executesql
                    N'SELECT @n = COUNT(*)
                          FROM DataLoaderPlatform.core.AdditionalProcesses
                          WHERE ProcessText IN (N''Mako.DLP.merge_tcenergy'', N''Mako.DLP.merge_tcenergy_gpmmcf'')
                            AND Enabled = 1;',
                    N'@n INT OUTPUT',
                    @n = @StepEnabled OUTPUT;

                IF (@StepEnabled < 2)
                    BEGIN
                        SET @Problems += N' The Mako.DLP.merge_tcenergy and Mako.DLP.merge_tcenergy_gpmmcf steps are not both enabled.';
                    END
            END

        -- Any module outside the four legacy procs that still uses one of the eight objects.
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
            WHERE ps.index_id IN (0, 1)
              AND ps.object_id IN (
                    OBJECT_ID(N'staging.TC_Energy_Gas_Day_Summary'),
                    OBJECT_ID(N'staging.NGTL_GP_MMCF'),
                    OBJECT_ID(N'staging.TC_Energy_NGTL_E6M3'),
                    OBJECT_ID(N'staging.TC_Energy_NGTL_Outages'),
                    OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary_Removed'),
                    OBJECT_ID(N'canada.NGTL_GP_MMCF_Removed')
                  );

        -- Grant PRE-check (§9.7), the same as the other hotfixes': grants already missing refuse.
        SELECT @MissingGrants = STRING_AGG(CONCAT(g.PrincipalName, N' SELECT on ', g.ObjectName), N'; ')
            FROM (
                VALUES (N'ARM\svc_WCSBDshBrd-Dev', N'canada.NGTL_GP_MMCF'),
                       (N'ARM\svc_WCSBDshBrd-Prd', N'canada.NGTL_GP_MMCF'),
                       (N'ARM\svc_WCSBDshBrd-Dev', N'canada.V_TC_Energy_NGTL_Outages'),
                       (N'ARM\svc_WCSBDshBrd-Prd', N'canada.V_TC_Energy_NGTL_Outages')
            ) AS g (PrincipalName, ObjectName)
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM sys.database_permissions AS p
                            JOIN sys.database_principals AS dp
                                ON dp.principal_id = p.grantee_principal_id
                        WHERE p.class = 1
                          AND p.major_id = OBJECT_ID(g.ObjectName)
                          AND p.minor_id = 0
                          AND p.permission_name = N'SELECT'
                          AND p.state IN ('G', 'W')
                          AND dp.name COLLATE DATABASE_DEFAULT = g.PrincipalName
                  );

        IF (@MissingGrants IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' The WCSB dashboard grants are ALREADY missing before this script (', @MissingGrants,
                                        N'); restore them before running any TCEnergy hotfix.');
            END

        IF (@Confirm <> N'DROP TCEnergy legacy staging and procs')
            BEGIN
                SET @Problems += N' @Confirm is not set.';
            END

        IF (@Problems <> N'')
            BEGIN
                SET @Problems += CONCAT(N' [', ISNULL(@Counts, N'no rows'), N']');
                RAISERROR(N'DropLegacy refused, nothing dropped:%s', 16, 1, @Problems);
                SET NOEXEC ON;
            END
        ELSE
            BEGIN
                PRINT CONCAT(N'DropLegacy: dropping the four legacy procs and staging tables',
                             CASE WHEN @DropArchives = 1 THEN N' and the two _Removed archives' ELSE N'' END,
                             N' (', @Counts, N').');
            END
    END

-- Carried to the archive batch below (a variable does not survive GO).
IF (OBJECT_ID(N'tempdb..#DropLegacyArchives') IS NOT NULL)
    BEGIN
        DROP TABLE #DropLegacyArchives;
    END

CREATE TABLE #DropLegacyArchives (DropArchives BIT NOT NULL);

INSERT INTO #DropLegacyArchives (DropArchives)
    VALUES (@DropArchives);
GO

DROP PROCEDURE IF EXISTS staging.usp_TC_Energy_Gas_Day_Summary_Process;
DROP PROCEDURE IF EXISTS staging.usp_NGTL_GP_MMCF_Process;
DROP PROCEDURE IF EXISTS staging.usp_TC_Energy_NGTL_E6M3_Process;
DROP PROCEDURE IF EXISTS staging.usp_TC_Energy_NGTL_Outages_Process;
GO

DROP TABLE IF EXISTS staging.TC_Energy_Gas_Day_Summary;
DROP TABLE IF EXISTS staging.NGTL_GP_MMCF;
DROP TABLE IF EXISTS staging.TC_Energy_NGTL_E6M3;
DROP TABLE IF EXISTS staging.TC_Energy_NGTL_Outages;
GO

IF (EXISTS (
        SELECT 1
            FROM #DropLegacyArchives
            WHERE DropArchives = 1
    ))
    BEGIN
        DROP TABLE IF EXISTS vendor.TC_Energy_Gas_Day_Summary_Removed;
        DROP TABLE IF EXISTS canada.NGTL_GP_MMCF_Removed;
        PRINT N'DropLegacy: the two _Removed archives dropped.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Grant post-check (§9.7): the four tables and views were not touched; prove the grants stand.
-- -------------------------------------------------------------------------------------
DECLARE @MissingGrants NVARCHAR(1000),
        @Msg           NVARCHAR(2048);

SELECT @MissingGrants = STRING_AGG(CONCAT(g.PrincipalName, N' SELECT on ', g.ObjectName), N'; ')
    FROM (
        VALUES (N'ARM\svc_WCSBDshBrd-Dev', N'canada.NGTL_GP_MMCF'),
               (N'ARM\svc_WCSBDshBrd-Prd', N'canada.NGTL_GP_MMCF'),
               (N'ARM\svc_WCSBDshBrd-Dev', N'canada.V_TC_Energy_NGTL_Outages'),
               (N'ARM\svc_WCSBDshBrd-Prd', N'canada.V_TC_Energy_NGTL_Outages')
    ) AS g (PrincipalName, ObjectName)
    WHERE NOT EXISTS (
            SELECT 1
                FROM sys.database_permissions AS p
                    JOIN sys.database_principals AS dp
                        ON dp.principal_id = p.grantee_principal_id
                WHERE p.class = 1
                  AND p.major_id = OBJECT_ID(g.ObjectName)
                  AND p.minor_id = 0
                  AND p.permission_name = N'SELECT'
                  AND p.state IN ('G', 'W')
                  AND dp.name COLLATE DATABASE_DEFAULT = g.PrincipalName
          );

IF (@MissingGrants IS NOT NULL)
    BEGIN
        SET @Msg = CONCAT(N'DropLegacy GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END
ELSE
    BEGIN
        PRINT N'DropLegacy: done; WCSB dashboard grants intact.';
    END
GO

SET NOEXEC OFF;
GO
