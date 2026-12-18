USE [Mako];
GO

-- =====================================================================================
-- ERCOT - Mako: drop the legacy ERCOT relay and the swapped-out tables          ⚠ DESTRUCTIVE
-- (design §9.5 "Later", §9.7, §10 steps 10 and 12)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only, a separate decision.
-- ORDER (§10)      Step 12, at least 30 days after the switch (step 8) of ALL THREE merge steps.
-- WHAT IT CHANGES  Drops exactly these objects, by schema-qualified name:
--   always (once every guard passes):
--     tables  ercot.LF_By_Model_Study_Area_Old, ercot.LF_By_Model_Weather_Zone_Old,
--             ercot.WPP_Hourly_Actual_Forecast_Geo_Old, ercot.SPP_Hourly_Actual_Forecast_Geo_Old,
--             vendor.ERCOT_LMPSROSNODENP_Old (EH3b / EH5b), vendor.ERCOT_LMPSROSNODENP_Build (EH5a)
--     the eleven legacy staging tables: staging.ERCOT_Actual_System_Load_by_Forecast_Zone,
--             staging.ERCOT_LF_By_Model_Study_Area, staging.ERCOT_LF_By_Model_Weather_Zone,
--             staging.ERCOT_WPP_Hourly_Actual_Forecast_Geo, staging.ERCOT_SPP_Hourly_Actual_Forecast_Geo,
--             staging.ERCOT_Fuel_Mix, staging.ERCOT_DAM_Settlement_Point_Prices,
--             staging.ERCOT_DAM_Load_Zone_Hub_Prices, staging.ERCOT_RTM_Load_Zone_Hub_Prices,
--             staging.ERCOT_DAM_Hourly_LMPs, staging.ERCOT_LMPSROSNODENP
--     the eleven processing procs (staging.usp_ERCOT_*_Process, staging.usp_EP_ERCOT_LMPSROSNODENP_Process)
--     and the six document-relay raw procs (vendor.usp_ERCOT_DAM_Settlement_Point_Prices_Process_Raw,
--             vendor.usp_ERCOT_DAM_Hourly_LMPs_Process_Raw, staging.usp_ERCOT_LMPSROSNODENP_Process,
--             vendor.usp_ERCOT_Historical_Load_Zone_And_Hub_Prices_Process_Raw and its RTM / DAM wrappers)
--   ONLY with @DropDocumentRelay = 1 (FileDownloader Link source 1 retired for good, §10 step 10):
--             download.v_ERCOT_Documents_Info_Not_Downloaded (source 1's queue view), then
--             vendor.ERCOT_Documents_Info and vendor.ERCOT_Documents_Info_Raw
--   ONLY with @PurgeArchives = 1 (the owner is satisfied with the archived pre-images): the thirteen
--             <table>_Archive tables are TRUNCATED, not dropped - the three merge procs write their
--             pre-images there, so dropping them would break every later delete / R5 replace.
--   It NEVER touches the eleven ERCOT tables, their views, the two correction tables or views,
--   DLP.MergeCursor or the three merge procs. vendor.API_Info 12-14, 22, 27-30, 32, 42, 44,
--   ExcelParser 7, 8, 9, 41, 43 and FileDownloader source 1 stay (inactive, for audit) - but they
--   name these procs and tables, so re-activating them afterwards would fail every tick.
-- GUARDS           Refuses, dropping nothing, unless ALL of these hold:
--                    * @Confirm is set to the exact phrase;
--                    * no transaction is already open in the session (one that is, is the DBA's and
--                      is left alone: commit or roll it back, then re-run);
--                    * those vendor.API_Info rows and ExcelParser rows are all inactive, and none
--                      logged anything in the last 30 days;
--                    * the three ERCOT merge steps are ENABLED in DataLoaderPlatform.core.AdditionalProcesses;
--                    * EH3b and EH5b have run (markers), and BOTH ran at least 30 days ago;
--                    * no SQL module other than the dropped procs references a dropped object, by a one-,
--                      two- or three-part (Mako.schema.object) name;
--                    * with @DropDocumentRelay = 1: download.FileDownloader_Info Id 1 is inactive.
-- ONE TRANSACTION  The drops, the truncates and the grant post-check run in one XACT_ABORT
--                  transaction: if any statement fails, or a grant captured before the drops (on an
--                  object that survives them) is gone afterwards (THROW 51729), everything rolls back
--                  and nothing is dropped. No grant is required to exist beforehand.
-- REVERT           None: rollback (§9.7) is no longer possible afterwards. Restore from backup.
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;

-- ⚠ Set this to N'DROP ERCOT legacy relay' to proceed.
DECLARE @Confirm           NVARCHAR(100) = N'';
-- ⚠ Set to 1 to also drop the ERCOT document queue (FileDownloader source 1 retired for good).
DECLARE @DropDocumentRelay BIT           = 0;
-- ⚠ Set to 1 to also EMPTY the thirteen _Archive tables (the merge's pre-images, EH3a / EH5a copies).
DECLARE @PurgeArchives     BIT           = 0;

DECLARE @Problems      NVARCHAR(4000) = N'',
        @Bad           NVARCHAR(MAX),
        @LastLog       DATETIME,
        @StepEnabled   INT            = 0,
        @SwappedAt     NVARCHAR(400),
        @ScedSwappedAt NVARCHAR(400),
        @Active        INT            = 0;

DECLARE @Drop TABLE
(
    ObjectName NVARCHAR(256) NOT NULL PRIMARY KEY,
    SchemaName SYSNAME       NOT NULL,
    EntityName SYSNAME       NOT NULL,
    Kind       CHAR(1)       NOT NULL,   -- P proc, U table, V view, T table to TRUNCATE (archives)
    Grp        CHAR(1)       NOT NULL    -- L legacy, D document relay, A archive
);

INSERT INTO @Drop (ObjectName, SchemaName, EntityName, Kind, Grp)
    VALUES (N'staging.usp_ERCOT_Actual_System_Load_by_Forecast_Zone_Process', N'staging', N'usp_ERCOT_Actual_System_Load_by_Forecast_Zone_Process', 'P', 'L'),
           (N'staging.usp_ERCOT_LF_By_Model_Study_Area_Process',              N'staging', N'usp_ERCOT_LF_By_Model_Study_Area_Process',              'P', 'L'),
           (N'staging.usp_ERCOT_LF_By_Model_Weather_Zone_Process',            N'staging', N'usp_ERCOT_LF_By_Model_Weather_Zone_Process',            'P', 'L'),
           (N'staging.usp_ERCOT_WPP_Hourly_Actual_Forecast_Geo_Process',      N'staging', N'usp_ERCOT_WPP_Hourly_Actual_Forecast_Geo_Process',      'P', 'L'),
           (N'staging.usp_ERCOT_SPP_Hourly_Actual_Forecast_Geo_Process',      N'staging', N'usp_ERCOT_SPP_Hourly_Actual_Forecast_Geo_Process',      'P', 'L'),
           (N'staging.usp_ERCOT_Fuel_Mix_Process',                            N'staging', N'usp_ERCOT_Fuel_Mix_Process',                            'P', 'L'),
           (N'staging.usp_ERCOT_DAM_Settlement_Point_Prices_Process',         N'staging', N'usp_ERCOT_DAM_Settlement_Point_Prices_Process',         'P', 'L'),
           (N'staging.usp_ERCOT_DAM_Load_Zone_Hub_Prices_Process',            N'staging', N'usp_ERCOT_DAM_Load_Zone_Hub_Prices_Process',            'P', 'L'),
           (N'staging.usp_ERCOT_RTM_Load_Zone_Hub_Prices_Process',            N'staging', N'usp_ERCOT_RTM_Load_Zone_Hub_Prices_Process',            'P', 'L'),
           (N'staging.usp_ERCOT_DAM_Hourly_LMPs_Process',                     N'staging', N'usp_ERCOT_DAM_Hourly_LMPs_Process',                     'P', 'L'),
           (N'staging.usp_EP_ERCOT_LMPSROSNODENP_Process',                    N'staging', N'usp_EP_ERCOT_LMPSROSNODENP_Process',                    'P', 'L'),
           (N'vendor.usp_ERCOT_DAM_Settlement_Point_Prices_Process_Raw',      N'vendor',  N'usp_ERCOT_DAM_Settlement_Point_Prices_Process_Raw',     'P', 'L'),
           (N'vendor.usp_ERCOT_DAM_Hourly_LMPs_Process_Raw',                  N'vendor',  N'usp_ERCOT_DAM_Hourly_LMPs_Process_Raw',                 'P', 'L'),
           (N'staging.usp_ERCOT_LMPSROSNODENP_Process',                       N'staging', N'usp_ERCOT_LMPSROSNODENP_Process',                       'P', 'L'),
           (N'vendor.usp_ERCOT_Historical_RTM_Load_Zone_And_Hub_Prices_Process_Raw', N'vendor', N'usp_ERCOT_Historical_RTM_Load_Zone_And_Hub_Prices_Process_Raw', 'P', 'L'),
           (N'vendor.usp_ERCOT_Historical_DAM_Load_Zone_And_Hub_Prices_Process_Raw', N'vendor', N'usp_ERCOT_Historical_DAM_Load_Zone_And_Hub_Prices_Process_Raw', 'P', 'L'),
           (N'vendor.usp_ERCOT_Historical_Load_Zone_And_Hub_Prices_Process_Raw', N'vendor', N'usp_ERCOT_Historical_Load_Zone_And_Hub_Prices_Process_Raw', 'P', 'L'),
           (N'staging.ERCOT_Actual_System_Load_by_Forecast_Zone',             N'staging', N'ERCOT_Actual_System_Load_by_Forecast_Zone',             'U', 'L'),
           (N'staging.ERCOT_LF_By_Model_Study_Area',                          N'staging', N'ERCOT_LF_By_Model_Study_Area',                          'U', 'L'),
           (N'staging.ERCOT_LF_By_Model_Weather_Zone',                        N'staging', N'ERCOT_LF_By_Model_Weather_Zone',                        'U', 'L'),
           (N'staging.ERCOT_WPP_Hourly_Actual_Forecast_Geo',                  N'staging', N'ERCOT_WPP_Hourly_Actual_Forecast_Geo',                  'U', 'L'),
           (N'staging.ERCOT_SPP_Hourly_Actual_Forecast_Geo',                  N'staging', N'ERCOT_SPP_Hourly_Actual_Forecast_Geo',                  'U', 'L'),
           (N'staging.ERCOT_Fuel_Mix',                                        N'staging', N'ERCOT_Fuel_Mix',                                        'U', 'L'),
           (N'staging.ERCOT_DAM_Settlement_Point_Prices',                     N'staging', N'ERCOT_DAM_Settlement_Point_Prices',                     'U', 'L'),
           (N'staging.ERCOT_DAM_Load_Zone_Hub_Prices',                        N'staging', N'ERCOT_DAM_Load_Zone_Hub_Prices',                        'U', 'L'),
           (N'staging.ERCOT_RTM_Load_Zone_Hub_Prices',                        N'staging', N'ERCOT_RTM_Load_Zone_Hub_Prices',                        'U', 'L'),
           (N'staging.ERCOT_DAM_Hourly_LMPs',                                 N'staging', N'ERCOT_DAM_Hourly_LMPs',                                 'U', 'L'),
           (N'staging.ERCOT_LMPSROSNODENP',                                   N'staging', N'ERCOT_LMPSROSNODENP',                                   'U', 'L'),
           (N'ercot.LF_By_Model_Study_Area_Old',                              N'ercot',   N'LF_By_Model_Study_Area_Old',                            'U', 'L'),
           (N'ercot.LF_By_Model_Weather_Zone_Old',                            N'ercot',   N'LF_By_Model_Weather_Zone_Old',                          'U', 'L'),
           (N'ercot.WPP_Hourly_Actual_Forecast_Geo_Old',                      N'ercot',   N'WPP_Hourly_Actual_Forecast_Geo_Old',                    'U', 'L'),
           (N'ercot.SPP_Hourly_Actual_Forecast_Geo_Old',                      N'ercot',   N'SPP_Hourly_Actual_Forecast_Geo_Old',                    'U', 'L'),
           (N'vendor.ERCOT_LMPSROSNODENP_Old',                                N'vendor',  N'ERCOT_LMPSROSNODENP_Old',                               'U', 'L'),
           (N'vendor.ERCOT_LMPSROSNODENP_Build',                              N'vendor',  N'ERCOT_LMPSROSNODENP_Build',                             'U', 'L'),
           (N'download.v_ERCOT_Documents_Info_Not_Downloaded',                N'download', N'v_ERCOT_Documents_Info_Not_Downloaded',                'V', 'D'),
           (N'vendor.ERCOT_Documents_Info',                                   N'vendor',  N'ERCOT_Documents_Info',                                  'U', 'D'),
           (N'vendor.ERCOT_Documents_Info_Raw',                               N'vendor',  N'ERCOT_Documents_Info_Raw',                              'U', 'D'),
           (N'ercot.Actual_System_Load_by_Forecast_Zone_Archive',             N'ercot',   N'Actual_System_Load_by_Forecast_Zone_Archive',           'U', 'A'),
           (N'ercot.LF_By_Model_Study_Area_Archive',                          N'ercot',   N'LF_By_Model_Study_Area_Archive',                        'U', 'A'),
           (N'ercot.LF_By_Model_Weather_Zone_Archive',                        N'ercot',   N'LF_By_Model_Weather_Zone_Archive',                      'U', 'A'),
           (N'ercot.WPP_Hourly_Actual_Forecast_Geo_Archive',                  N'ercot',   N'WPP_Hourly_Actual_Forecast_Geo_Archive',                'U', 'A'),
           (N'ercot.SPP_Hourly_Actual_Forecast_Geo_Archive',                  N'ercot',   N'SPP_Hourly_Actual_Forecast_Geo_Archive',                'U', 'A'),
           (N'ercot.Fuel_Mix_Archive',                                        N'ercot',   N'Fuel_Mix_Archive',                                      'U', 'A'),
           (N'vendor.ERCOT_DAM_Settlement_Point_Prices_Archive',              N'vendor',  N'ERCOT_DAM_Settlement_Point_Prices_Archive',             'U', 'A'),
           (N'vendor.ERCOT_DAM_Load_Zone_Hub_Prices_Archive',                 N'vendor',  N'ERCOT_DAM_Load_Zone_Hub_Prices_Archive',                'U', 'A'),
           (N'vendor.ERCOT_RTM_Load_Zone_Hub_Prices_Archive',                 N'vendor',  N'ERCOT_RTM_Load_Zone_Hub_Prices_Archive',                'U', 'A'),
           (N'vendor.ERCOT_DAM_Hourly_LMPs_Archive',                          N'vendor',  N'ERCOT_DAM_Hourly_LMPs_Archive',                         'U', 'A'),
           (N'vendor.ERCOT_LMPSROSNODENP_Archive',                            N'vendor',  N'ERCOT_LMPSROSNODENP_Archive',                           'U', 'A'),
           (N'vendor.ERCOT_Price_Corrections_Archive',                        N'vendor',  N'ERCOT_Price_Corrections_Archive',                       'U', 'A'),
           (N'vendor.ERCOT_SCED_Price_Corrections_Archive',                   N'vendor',  N'ERCOT_SCED_Price_Corrections_Archive',                  'U', 'A');

-- Archives are emptied, never dropped (the merge procs write to them).
UPDATE @Drop
    SET Kind = 'T'
    WHERE Grp = 'A';

-- Only the groups this run handles.
DELETE FROM @Drop
    WHERE (Grp = 'D' AND @DropDocumentRelay = 0)
       OR (Grp = 'A' AND @PurgeArchives = 0);

IF (@@TRANCOUNT > 0)
    BEGIN
        -- A transaction already open in this session is the DBA's (this script has opened none); it
        -- would hold every drop below uncommitted. Refuse and leave it alone.
        RAISERROR(N'ERCOT DropLegacy refused: a transaction is already open in this session; commit or roll it back yourself, then re-run. Nothing dropped.', 16, 1);
        SET NOEXEC ON;
    END
ELSE IF (NOT EXISTS (
        SELECT 1
            FROM @Drop AS d
            WHERE OBJECT_ID(d.ObjectName) IS NOT NULL
    ))
    BEGIN
        PRINT N'ERCOT DropLegacy: none of the objects exists; nothing to do.';
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        IF (EXISTS (
                SELECT 1
                    FROM vendor.API_Info
                    WHERE Id IN (12, 13, 14, 22, 27, 28, 29, 30, 32, 42, 44)
                      AND ISNULL(IsActive, 0) = 1
            ))
            BEGIN
                SET @Problems += N' vendor.API_Info 12-14, 22, 27-30, 32, 42, 44 are not all inactive.';
            END

        SELECT @LastLog = MAX(l.RecordDate)
            FROM vendor.API_Info_Log AS l
            WHERE l.API_Id IN (12, 13, 14, 22, 27, 28, 29, 30, 32, 42, 44);

        IF (@LastLog IS NOT NULL AND @LastLog > DATEADD(DAY, -30, GETDATE()))
            BEGIN
                SET @Problems += CONCAT(N' The last legacy API log row is only from ', CONVERT(CHAR(19), @LastLog, 120), N' (server time); wait 30 days after the switch.');
            END

        SET @LastLog = NULL;

        SELECT @LastLog = MAX(l.RecordDate)
            FROM vendor.ExcelParser_Info_Log AS l
            WHERE l.ExcelParser_Id IN (7, 8, 9, 41, 43);

        IF (@LastLog IS NOT NULL AND @LastLog > DATEADD(DAY, -30, GETDATE()))
            BEGIN
                SET @Problems += CONCAT(N' The last ExcelParser log row for 7/8/9/41/43 is only from ', CONVERT(CHAR(19), @LastLog, 120), N'; wait 30 days.');
            END

        IF (COL_LENGTH(N'vendor.ExcelParser_Info', N'IsActive') IS NULL)
            BEGIN
                SET @Problems += N' vendor.ExcelParser_Info.IsActive does not exist; cannot confirm rows 7, 8, 9, 41, 43 are off.';
            END
        ELSE
            BEGIN
                EXEC sp_executesql
                    N'SELECT @n = COUNT(*)
                          FROM vendor.ExcelParser_Info
                          WHERE Id IN (7, 8, 9, 41, 43)
                            AND ISNULL(IsActive, 0) = 1;',
                    N'@n INT OUTPUT',
                    @n = @Active OUTPUT;

                IF (@Active > 0)
                    BEGIN
                        SET @Problems += N' vendor.ExcelParser_Info 7, 8, 9, 41, 43 are not all inactive.';
                    END
            END

        IF (@DropDocumentRelay = 1)
            BEGIN
                SET @Active = 0;

                EXEC sp_executesql
                    N'SELECT @n = COUNT(*)
                          FROM download.FileDownloader_Info
                          WHERE Id = 1
                            AND ISNULL(IsActive, 0) = 1;',
                    N'@n INT OUTPUT',
                    @n = @Active OUTPUT;

                IF (@Active > 0)
                    BEGIN
                        SET @Problems += N' download.FileDownloader_Info Id 1 (the ERCOT source) is still active; @DropDocumentRelay needs it retired for good (§10 step 10).';
                    END
            END

        IF (DB_ID(N'DataLoaderPlatform') IS NULL)
            BEGIN
                SET @Problems += N' Database DataLoaderPlatform is not on this server; cannot confirm the merge steps are enabled.';
            END
        ELSE
            BEGIN
                EXEC sp_executesql
                    N'SELECT @n = COUNT(DISTINCT REPLACE(ProcessText, N''Mako.'', N''''))
                          FROM DataLoaderPlatform.core.AdditionalProcesses
                          WHERE REPLACE(ProcessText, N''Mako.'', N'''') IN (N''DLP.merge_ercot'', N''DLP.merge_ercot_sced'', N''DLP.merge_ercot_dam_lmp'')
                            AND Enabled = 1;',
                    N'@n INT OUTPUT',
                    @n = @StepEnabled OUTPUT;

                IF (@StepEnabled < 3)
                    BEGIN
                        SET @Problems += N' The three ERCOT merge steps (Mako.DLP.merge_ercot, _sced, _dam_lmp) are not all enabled.';
                    END
            END

        -- BOTH swaps must have happened at least 30 days ago (each marker's value carries its UTC time;
        -- a re-run of a swap script moves it forward).
        SELECT @SwappedAt = CONVERT(NVARCHAR(400), ep.value)
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'ercot.LF_By_Model_Study_Area')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_ERCOT_EH3b';

        SELECT @ScedSwappedAt = CONVERT(NVARCHAR(400), ep.value)
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_ERCOT_EH5b';

        IF (@SwappedAt IS NULL OR @ScedSwappedAt IS NULL)
            BEGIN
                SET @Problems += N' EH3b and EH5b have not both run (no DLP_ERCOT_EH3b / DLP_ERCOT_EH5b marker).';
            END
        ELSE IF (ISNULL(TRY_CONVERT(DATETIME2(0), SUBSTRING(@SwappedAt, CHARINDEX(N'20', @SwappedAt), 19), 126), '99991231') > DATEADD(DAY, -30, SYSUTCDATETIME())
                 OR ISNULL(TRY_CONVERT(DATETIME2(0), SUBSTRING(@ScedSwappedAt, CHARINDEX(N'20', @ScedSwappedAt), 19), 126), '99991231') > DATEADD(DAY, -30, SYSUTCDATETIME()))
            BEGIN
                SET @Problems += CONCAT(N' A swap was less than 30 days ago (EH3b: ', @SwappedAt, N'; EH5b: ', @ScedSwappedAt, N').');
            END

        -- Any module outside the dropped procs that still uses a dropped object: by a one- or two-part
        -- name, or by a three-part name in this database (Mako.schema.object). A reference to another
        -- server's object of the same name is not ours.
        SELECT @Bad = STRING_AGG(CAST(CONCAT(OBJECT_SCHEMA_NAME(dep.referencing_id), N'.', OBJECT_NAME(dep.referencing_id), N' -> ', dep.referenced_entity_name) AS NVARCHAR(MAX)), N', ')
            FROM sys.sql_expression_dependencies AS dep
                JOIN @Drop AS d
                    ON  d.EntityName = dep.referenced_entity_name
                    AND d.SchemaName = ISNULL(dep.referenced_schema_name, OBJECT_SCHEMA_NAME(dep.referencing_id))
                    AND d.Kind <> 'T'
            WHERE dep.referenced_server_name IS NULL
              AND (dep.referenced_database_name IS NULL OR dep.referenced_database_name = N'Mako')
              AND NOT EXISTS (
                    SELECT 1
                        FROM @Drop AS p
                        WHERE p.Kind IN ('P', 'V')
                          AND OBJECT_ID(p.ObjectName) = dep.referencing_id
                  );

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' Still referenced by: ', LEFT(@Bad, 600), N'.');
            END

        IF (@Confirm <> N'DROP ERCOT legacy relay')
            BEGIN
                SET @Problems += N' @Confirm is not set.';
            END

        IF (@Problems <> N'')
            BEGIN
                RAISERROR(N'ERCOT DropLegacy refused, nothing dropped:%s', 16, 1, @Problems);
                SET NOEXEC ON;
            END
        ELSE
            BEGIN
                PRINT CONCAT(N'ERCOT DropLegacy: dropping the legacy procs, staging tables, _Old tables and the build log',
                             CASE WHEN @DropDocumentRelay = 1 THEN N', the document relay' ELSE N'' END,
                             CASE WHEN @PurgeArchives = 1 THEN N', and emptying the thirteen archives' ELSE N'' END, N'.');
            END
    END

-- Carried to the drop batch below (variables do not survive GO).
DROP TABLE IF EXISTS #ErcotDrop;

CREATE TABLE #ErcotDrop (ObjectName NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY, Kind CHAR(1) NOT NULL, Seq INT NOT NULL);

INSERT INTO #ErcotDrop (ObjectName, Kind, Seq)
    SELECT d.ObjectName, d.Kind, CASE d.Kind WHEN 'P' THEN 1 WHEN 'V' THEN 2 ELSE 3 END
        FROM @Drop AS d;

-- Every ERCOT object grant and the ercot / vendor / staging / DLP schema grants as they stand now,
-- for the post-check (it proves no grant on a surviving object was lost). Grants on the objects this
-- run drops go with them, so they are left out; none is required to exist.
DROP TABLE IF EXISTS #ErcotGrants;

CREATE TABLE #ErcotGrants
(
    Class          TINYINT       NOT NULL,
    SecurableName  NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL,
    ColumnName     SYSNAME       COLLATE DATABASE_DEFAULT NULL,
    Grantee        SYSNAME       COLLATE DATABASE_DEFAULT NOT NULL,
    PermissionName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    StateDesc      NVARCHAR(60)  COLLATE DATABASE_DEFAULT NOT NULL
);

INSERT INTO #ErcotGrants (Class, SecurableName, ColumnName, Grantee, PermissionName, StateDesc)
    SELECT p.class,
           CASE WHEN p.class = 1 THEN CONCAT(OBJECT_SCHEMA_NAME(p.major_id), N'.', OBJECT_NAME(p.major_id)) ELSE SCHEMA_NAME(p.major_id) END,
           CASE WHEN p.class = 1 AND p.minor_id > 0 THEN COL_NAME(p.major_id, p.minor_id) END,
           dp.name,
           p.permission_name,
           p.state_desc
        FROM sys.database_permissions AS p
            JOIN sys.database_principals AS dp
                ON dp.principal_id = p.grantee_principal_id
        WHERE ((p.class = 3 AND SCHEMA_NAME(p.major_id) IN (N'ercot', N'vendor', N'staging', N'DLP'))
               OR (p.class = 1
                   AND (OBJECT_SCHEMA_NAME(p.major_id) = N'ercot'
                        OR (OBJECT_SCHEMA_NAME(p.major_id) IN (N'vendor', N'staging', N'DLP') AND OBJECT_NAME(p.major_id) LIKE N'%ERCOT%'))))
          AND NOT EXISTS (
                SELECT 1
                    FROM @Drop AS d
                    WHERE d.Kind IN ('P', 'U', 'V')
                      AND p.class = 1
                      AND OBJECT_ID(d.ObjectName) = p.major_id
              );

-- For information only.
SET @Bad = NULL;

SELECT @Bad = STRING_AGG(CAST(CONCAT(g.StateDesc, N' ', g.PermissionName, N' ON ', g.SecurableName, N' TO ', g.Grantee) AS NVARCHAR(MAX)), N'; ')
    FROM #ErcotGrants AS g;

PRINT CONCAT(N'ERCOT DropLegacy: grants captured for the post-check: ', ISNULL(LEFT(@Bad, 3000), N'none'), N'.');
GO

-- -------------------------------------------------------------------------------------
-- The drops and the grant post-check, in ONE XACT_ABORT transaction: a failed drop, or a grant on a
-- surviving object that is gone afterwards, rolls every drop back. Procs first, then the queue view,
-- then the tables (each by its exact name); archives are emptied.
-- -------------------------------------------------------------------------------------
SET XACT_ABORT ON;

DECLARE @sql           NVARCHAR(MAX),
        @MissingGrants NVARCHAR(MAX),
        @Msg           NVARCHAR(2048);

-- Before the script's own BEGIN TRANSACTION: an open transaction is the DBA's, so refuse without
-- touching it (RETURN ends this batch; NOEXEC keeps the later ones from running).
IF (@@TRANCOUNT > 0)
    BEGIN
        RAISERROR(N'ERCOT DropLegacy refused: a transaction is already open in this session; commit or roll it back yourself, then re-run. Nothing dropped.', 16, 1);
        SET NOEXEC ON;
        RETURN;
    END

BEGIN TRY
    IF (OBJECT_ID(N'tempdb..#ErcotDrop') IS NULL OR OBJECT_ID(N'tempdb..#ErcotGrants') IS NULL)
        BEGIN
            RAISERROR(N'ERCOT DropLegacy: #ErcotDrop or #ErcotGrants is missing (the script was run in pieces).', 16, 1);
        END

    SELECT @sql = STRING_AGG(CAST(CASE d.Kind
                                      WHEN 'P' THEN N'DROP PROCEDURE IF EXISTS ' + QUOTENAME(PARSENAME(d.ObjectName, 2)) + N'.' + QUOTENAME(PARSENAME(d.ObjectName, 1)) + N';'
                                      WHEN 'V' THEN N'DROP VIEW IF EXISTS ' + QUOTENAME(PARSENAME(d.ObjectName, 2)) + N'.' + QUOTENAME(PARSENAME(d.ObjectName, 1)) + N';'
                                      WHEN 'T' THEN N'IF (OBJECT_ID(N''' + d.ObjectName + N''', N''U'') IS NOT NULL) BEGIN TRUNCATE TABLE '
                                                    + QUOTENAME(PARSENAME(d.ObjectName, 2)) + N'.' + QUOTENAME(PARSENAME(d.ObjectName, 1)) + N'; END'
                                      ELSE N'DROP TABLE IF EXISTS ' + QUOTENAME(PARSENAME(d.ObjectName, 2)) + N'.' + QUOTENAME(PARSENAME(d.ObjectName, 1)) + N';'
                                  END AS NVARCHAR(MAX)), NCHAR(10))
                         WITHIN GROUP (ORDER BY d.Seq, d.ObjectName)
        FROM #ErcotDrop AS d;

    BEGIN TRANSACTION;

    IF (@sql IS NOT NULL)
        BEGIN
            EXEC (@sql);
        END

    -- Grant post-check: every grant captured above (on an object that survives) still stands.
    SELECT @MissingGrants = STRING_AGG(CAST(CONCAT(g.StateDesc, N' ', g.PermissionName, N' ON ', g.SecurableName,
                                                   CASE WHEN g.ColumnName IS NOT NULL THEN CONCAT(N' (', g.ColumnName, N')') END,
                                                   N' TO ', g.Grantee) AS NVARCHAR(MAX)), N'; ')
        FROM #ErcotGrants AS g
        WHERE NOT EXISTS (
                SELECT 1
                    FROM sys.database_permissions AS p
                        JOIN sys.database_principals AS dp
                            ON dp.principal_id = p.grantee_principal_id
                    WHERE p.class = g.Class
                      AND p.major_id = CASE WHEN g.Class = 1 THEN OBJECT_ID(g.SecurableName) ELSE SCHEMA_ID(g.SecurableName) END
                      AND p.minor_id = CASE WHEN g.ColumnName IS NULL THEN 0 ELSE COLUMNPROPERTY(OBJECT_ID(g.SecurableName), g.ColumnName, 'ColumnId') END
                      AND dp.name COLLATE DATABASE_DEFAULT = g.Grantee
                      AND p.permission_name COLLATE DATABASE_DEFAULT = g.PermissionName
                      AND p.state_desc COLLATE DATABASE_DEFAULT = g.StateDesc
              );

    IF (@MissingGrants IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'ERCOT DropLegacy GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). Rolling back.');
            THROW 51729, @Msg, 1;
        END

    COMMIT TRANSACTION;

    PRINT N'ERCOT DropLegacy: done - objects dropped; grants intact.';
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'ERCOT DropLegacy FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing dropped.');
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH
GO

SET NOEXEC OFF;
GO
