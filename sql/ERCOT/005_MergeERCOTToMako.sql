USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH6 (1 of 3) - Mako: DLP.MergeCursor and DLP.merge_ercot
-- (design §9.1, §9.2, §9.3, §9.5 EH6; P6, R2, R5; ER1, ER3, ER8, ER12; facts §13a items 1, 2, 3)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads ERCOT.arm read-only). 🔒 PROD write: owner only.
-- NUMBERING        Numbered after 004 to sit with this loader's scripts, but NOT run with 001-004:
--                  it runs at the cutover, after the Mako hotfixes it depends on (ORDER below).
-- ORDER (§10)      Step 8.5, AFTER EH1, EH2 and EH3b (CREATE PROCEDURE fails on a column a table
--                  lacks) and BEFORE the other two EH6 scripts (this one creates DLP.MergeCursor).
--                  Then EH7. The core.AdditionalProcesses row (ProcessOrder 1, registered Enabled = 0
--                  by sql/Core/hotfixes/<date>_AddERCOT.sql) is enabled at step 8.6, then the manual
--                  catch-up:  EXEC Mako.DLP.merge_ercot @MaxSeconds = 3600;  until it prints "caught up".
-- WHAT IT CHANGES  ONE transaction: CREATE TABLE DLP.MergeCursor (if absent; the DLP schema's first
--                  table); CREATE OR ALTER PROCEDURE DLP.merge_ercot; extended property DLP_ERCOT_EH6 on
--                  both; grant post-check. Nothing else.
--
-- HOW THE PROC RUNS
--   Called with no arguments by core.usp_RunAdditionalProcesses after every ERCOT run. A session
--   applock 'DLP.merge_ercot' (timeout 0) makes a second caller PRINT and skip.
--   Parts, small first: ASL -> fuel mix -> DAM SPP -> DAM hub/zone -> RTM hub/zone -> LFSA -> LFWZ ->
--   WPP -> solar -> price corrections -> SCED price corrections. Per part (R2 + R5):
--     @lo   = DLP.MergeCursor.CursorStampUtc - @LookbackMinutes (no row: 1900-01-01); the cursor table,
--             not MAX(dlp_last_update), is the watermark (R5), so identical legacy rows need no stamp
--     @upTo = MAX(ModifiedAtUtc) of the part's ERCOT.arm.vw_Mako_* view, fixed at the start
--     The composite cursor (ModifiedAtUtc, scope) walks the view in stamp order. A WINDOW of about
--     @BatchRows x 10 rows (whole stamp groups, read in index order) is summarised into (stamp, scope,
--     rows) pairs; a BATCH is the next run of pairs holding <= @BatchRows rows (at least one pair), so
--     a single apply that stamped far more rows than @BatchRows with one instant (a DAM day, an annual
--     hub/zone document, a correction month) is split by its scope, never ridden along whole. The
--     scope is the Mako clustered / unique prefix: OperatingDay, GenDateTime, DeliveryDate,
--     PostedDateTime or ScedTimestamp. Every read of a batch seeks the arm table's
--     IX_<T>_ModifiedAtUtc through the view (the LF / WPP / solar views expand inline functions,
--     sql/ERCOT/003); the scope is a residual on that index's key columns. Fuel mix is the one
--     exception: vw_Mako_FuelMix aggregates, so its cursor walks ERCOT.arm.FuelMix directly and the
--     view is read only for the batch's intervals.
--   Per batch, ONE transaction:
--     the view rows of the batch, CAST to the TARGET's types, are classified against the target
--     (read WITH (UPDLOCK, HOLDLOCK) so nothing changes until COMMIT):
--       D  tombstone (IsDeleted = 1) of a row Mako holds        -> pre-image archived 'DELETED_UPSTREAM', DELETE
--       U  Mako row written by DLP (dlp_last_update set) older than arm's ModifiedAtUtc -> UPDATE
--       R  legacy row (dlp_last_update NULL) whose mapped values differ, compared in the target's
--          types with a NULL-safe EXCEPT (so REAL rounding is never a difference) -> pre-image archived
--          'REPLACED_BY_DLP', UPDATE (R5)
--       I  key Mako lacks                                       -> INSERT, every NOT NULL column supplied
--       anything else (an identical legacy row, an unchanged DLP row) is not written
--     Every statement on the target (that classification read, the archive insert and the MERGE's
--     target CTE) is bounded by the batch's MIN..MAX scope value, typed as the target's scope column,
--     with OPTION (RECOMPILE): a range seek on the clustered / unique prefix. Key equality alone let a
--     hash plan scan and U-lock a whole 20-40M-row table for every batch.
--     MERGE into a target CTE FILTERED TO THE BATCH'S SCOPE values, so no branch reaches outside it;
--     UPDATE / INSERT set dlp_last_update = ModifiedAtUtc, update_timestamp = now, IsDLP = 1,
--     RecordDate = now ONLY where the table has it (ASL, LF x2, WPP, solar, fuel mix), API_Log_Id /
--     ReportId = NULL where it has them (ER8); the cursor row moves to the batch's last pair;
--     conduit.usp_Log_Loader_Results 'ERCOT', <table>, @MergeResults; COMMIT.
--   GUARDS (nothing of the batch is written; the part stops, the other parts still run, and the proc
--   THROWs at the end with the first number):
--     51720  a REAL price (DAM SPP, DAM / RTM hub/zone) that does not round-trip: |x| >= 131,072 or
--            CAST(ROUND(CAST(x AS FLOAT), 2) AS REAL) <> x (the §13a item 3 test, applied to the value
--            as the target will store it)
--     51721  an LF posting the SMALLDATETIME cast cannot hold: arm PostedWall seconds >= 30 (rounds to
--            the next minute), or another arm posting within 30 s of the same minute (key collision).
--            Seconds 1-29 round down to what the legacy stored and pass (2026-12-23: 608 LFWZ postings
--            of 2023-12-11..2024-03-16 are stamped HH:30:01 / :02). Read from
--            ERCOT.arm.LoadForecastStudyArea / LoadForecastWeatherZone (design §8.2)
--     51722  a fuel-mix interval whose arm GenDateTime has non-zero seconds: the target key is
--            SMALLDATETIME and the view matches the batch on CONVERT(DATETIME2(3), <SMALLDATETIME>),
--            so it would silently never match (the cursor moving past it), and two stamps in one
--            minute would collide in the MERGE (8672)
--   BUDGET @MaxSeconds 300 (ER1: 300 + 300 + 600 of the 1,800 s chain). One conduit.Loader_Log row per
--   batch. A batch may escalate to a table lock; readers of the eleven views wait for it (no hints).
-- ERRORS  Re-thrown; surfaces as ADDPROC_FAILED and in the run's failure email; the loader's own
--   success is never changed (§9.2).
-- @CaughtUp  Optional, LAST parameter, BIT = NULL OUTPUT (added 2026-12-18 for the switch
--   script hotfixes/2026-12-18_MakoErcotSwitchDlpOn.sql, which loops on it):
--     1    = the proc caught up (exactly where it PRINTs "caught up");
--     0    = it stopped with work left (the @MaxSeconds budget ran out);
--     NULL = it did nothing, because another session holds the applock 'DLP.merge_ercot' (it is
--            reset to NULL on entry, so a value passed in never survives a skip).
--   A guard (51720-51722) or any other error is still THROWn, so OUTPUT is not returned then.
--   Callers passing no parameters (core.AdditionalProcesses runs the bare name) behave exactly as
--   before.
-- REVERT  Disable the step (core.AdditionalProcesses.Enabled = 0), then DROP PROCEDURE DLP.merge_ercot;
--         DLP.MergeCursor is dropped only after all three procs are (new objects: nothing to restore).
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions (read-only). A refusal sets NOEXEC ON: the batches below compile but do not run.
-- -------------------------------------------------------------------------------------
-- The run's start, in server local time like sys.objects.modify_date: the verify step requires the
-- proc to be modified at or after it, so a failed CREATE cannot pass on an old body.
DROP TABLE IF EXISTS #EH6Run;

CREATE TABLE #EH6Run (StartedAt DATETIME NOT NULL);

INSERT INTO #EH6Run (StartedAt)
    VALUES (GETDATE());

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
        WHERE (p.class = 3 AND SCHEMA_NAME(p.major_id) IN (N'ercot', N'vendor', N'staging', N'DLP'))
           OR (p.class = 1
               AND (OBJECT_SCHEMA_NAME(p.major_id) = N'ercot'
                    OR (OBJECT_SCHEMA_NAME(p.major_id) IN (N'vendor', N'staging', N'DLP') AND OBJECT_NAME(p.major_id) LIKE N'%ERCOT%')));

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX),
        @n        INT;

-- A transaction already open in this session is the DBA's (this script has opened none yet; the SET
-- after the header turns IMPLICIT_TRANSACTIONS off). It would swallow the COMMIT below, so refuse and
-- leave it alone.
IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
    END

-- The hotfixes this proc depends on.
SELECT @Bad = STRING_AGG(CONCAT(m.TableName, N' (', m.Marker, N')'), N', ')
    FROM (
        VALUES (N'ercot.Actual_System_Load_by_Forecast_Zone', N'DLP_ERCOT_EH1'),
               (N'ercot.Fuel_Mix',                            N'DLP_ERCOT_EH1'),
               (N'vendor.ERCOT_DAM_Load_Zone_Hub_Prices',     N'DLP_ERCOT_EH1'),
               (N'vendor.ERCOT_RTM_Load_Zone_Hub_Prices',     N'DLP_ERCOT_EH1'),
               (N'vendor.ERCOT_Price_Corrections',            N'DLP_ERCOT_EH1'),
               (N'vendor.ERCOT_SCED_Price_Corrections',       N'DLP_ERCOT_EH1'),
               (N'vendor.ERCOT_DAM_Settlement_Point_Prices',  N'DLP_ERCOT_EH2'),
               (N'ercot.LF_By_Model_Study_Area',              N'DLP_ERCOT_EH3b'),
               (N'ercot.LF_By_Model_Weather_Zone',            N'DLP_ERCOT_EH3b'),
               (N'ercot.WPP_Hourly_Actual_Forecast_Geo',      N'DLP_ERCOT_EH3b'),
               (N'ercot.SPP_Hourly_Actual_Forecast_Geo',      N'DLP_ERCOT_EH3b')
    ) AS m (TableName, Marker)
    WHERE NOT EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(m.TableName)
                  AND ep.minor_id = 0
                  AND ep.name = m.Marker
          );

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Hotfix not applied (run EH1, EH2 and EH3b first): ', @Bad, N'.');
    END

-- Each target's archive is exactly its columns + 2 (the proc writes INSERT ... SELECT d.*, ...).
SET @Bad = NULL;

SELECT @Bad = STRING_AGG(t.TableName, N', ')
    FROM (
        VALUES (N'ercot.Actual_System_Load_by_Forecast_Zone'), (N'ercot.Fuel_Mix'), (N'vendor.ERCOT_DAM_Settlement_Point_Prices'),
               (N'vendor.ERCOT_DAM_Load_Zone_Hub_Prices'), (N'vendor.ERCOT_RTM_Load_Zone_Hub_Prices'), (N'ercot.LF_By_Model_Study_Area'),
               (N'ercot.LF_By_Model_Weather_Zone'), (N'ercot.WPP_Hourly_Actual_Forecast_Geo'), (N'ercot.SPP_Hourly_Actual_Forecast_Geo'),
               (N'vendor.ERCOT_Price_Corrections'), (N'vendor.ERCOT_SCED_Price_Corrections')
    ) AS t (TableName)
    WHERE OBJECT_ID(t.TableName + N'_Archive', N'U') IS NULL
       OR (
            SELECT COUNT(*)
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(t.TableName + N'_Archive')
          ) <> (
            SELECT COUNT(*) + 2
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(t.TableName)
          );

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Missing or mis-shaped _Archive for: ', @Bad, N'.');
    END

-- The NULL-ability the INSERT branches rely on (no table has a DEFAULT, §13a item 1).
IF (COLUMNPROPERTY(OBJECT_ID(N'ercot.Actual_System_Load_by_Forecast_Zone'), N'API_Log_Id', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'ercot.Fuel_Mix'), N'API_Log_Id', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'ercot.LF_By_Model_Study_Area'), N'API_Log_Id', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'ercot.LF_By_Model_Weather_Zone'), N'API_Log_Id', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'ercot.WPP_Hourly_Actual_Forecast_Geo'), N'API_Log_Id', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'ercot.SPP_Hourly_Actual_Forecast_Geo'), N'API_Log_Id', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'vendor.ERCOT_DAM_Settlement_Point_Prices'), N'ReportId', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'vendor.ERCOT_DAM_Load_Zone_Hub_Prices'), N'ReportId', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'vendor.ERCOT_RTM_Load_Zone_Hub_Prices'), N'ReportId', 'AllowsNull') = 0)
    BEGIN
        SET @Problems += N' API_Log_Id / ReportId is still NOT NULL on a target (run EH1, EH2, EH3b).';
    END

IF (SCHEMA_ID(N'DLP') IS NULL
    OR OBJECT_ID(N'conduit.usp_Log_Loader_Results', N'P') IS NULL
    OR TYPE_ID(N'conduit.Merge_Results') IS NULL)
    BEGIN
        SET @Problems += N' Schema DLP, conduit.usp_Log_Loader_Results or conduit.Merge_Results is missing.';
    END

IF (OBJECT_ID(N'DLP.MergeCursor', N'U') IS NOT NULL
    AND (COL_LENGTH(N'DLP.MergeCursor', N'CursorStampUtc') IS NULL
         OR COL_LENGTH(N'DLP.MergeCursor', N'CursorKey') IS NULL
         OR COL_LENGTH(N'DLP.MergeCursor', N'UpdatedAtUtc') IS NULL
         OR OBJECT_ID(N'DLP.PK_MergeCursor', N'PK') IS NULL))
    BEGIN
        SET @Problems += N' DLP.MergeCursor exists with another shape (inspect it).';
    END

-- The ERCOT contract: each view exposes the Mako columns by Mako name, plus ModifiedAtUtc and
-- IsDeleted (design §9.3; written by the 003 of the ERCOT database).
DECLARE @Contract TABLE (ViewName SYSNAME NOT NULL, ColumnName SYSNAME NOT NULL, PRIMARY KEY (ViewName, ColumnName));
DECLARE @Have TABLE (ViewName SYSNAME NOT NULL, ColumnName SYSNAME NOT NULL);

INSERT INTO @Contract (ViewName, ColumnName)
    SELECT v.ViewName, LTRIM(RTRIM(s.value))
        FROM (
            VALUES (N'vw_Mako_ActualSystemLoad',    N'OperatingDay,HourEnding,North,South,West,Houston,Total,DSTFlag'),
                   (N'vw_Mako_FuelMix',             N'GenDateTime,CoalAndLignite,Hydro,NaturalGas,Nuclear,Other,PowerStorage,Solar,Wind,DSTFlag,PowerStorageCharging,PowerStorageDischarging'),
                   (N'vw_Mako_DamSpp',              N'DeliveryDate,HourEnding,SettlementPoint,SettlementPointPrice,DSTFlag'),
                   (N'vw_Mako_DamHubZone',          N'DeliveryDate,HourEnding,RepeatedHourFlag,SettlementPoint,SettlementPointPrice'),
                   (N'vw_Mako_RtmHubZone',          N'DeliveryDate,DeliveryHour,DeliveryInterval,RepeatedHourFlag,SettlementPointName,SettlementPointType,SettlementPointPrice'),
                   (N'vw_Mako_LfStudyArea',         N'PostedDateTime,DeliveryDate,HourEnding,Valley,Model,DSTFlag,PostedRepeatFlag'),
                   (N'vw_Mako_LfWeatherZone',       N'PostedDateTime,DeliveryDate,HourEnding,Coast,East,FarWest,North,NorthCentral,SouthCentral,Southern,West,SystemTotal,Model,InUseFlag,DSTFlag,PostedRepeatFlag'),
                   (N'vw_Mako_Wpp',                 N'PostedDateTime,DeliveryDate,HourEnding,GenSystemWide,COPHSLSystemWide,STWPFSystemWide,WGRPPSystemWide,GenPanhandle,COPHSLPanhandle,STWPFPanhandle,WGRPPPanhandle,GenCoastal,COPHSLCoastal,STWPFCoastal,WGRPPCoastal,GenSouth,COPHSLSouth,STWPFSouth,WGRPPSouth,GenWest,COPHSLWest,STWPFWest,WGRPPWest,GenNorth,COPHSLNorth,STWPFNorth,WGRPPNorth,HSLSystemWide,DSTFlag,PostedRepeatFlag'),
                   (N'vw_Mako_SppGeo',              N'PostedDateTime,DeliveryDate,HourEnding,GenSystemWide,COPHSLSystemWide,STPPFSystemWide,PVGRPPSystemWide,GenCenterWest,COPHSLCenterWest,STPPFCenterWest,PVGRPPCenterWest,GenNorthWest,COPHSLNorthWest,STPPFNorthWest,PVGRPPNorthWest,GenFarWest,COPHSLFarWest,STPPFFarWest,PVGRPPFarWest,GenFarEast,COPHSLFarEast,STPPFFarEast,PVGRPPFarEast,GenSouthEast,COPHSLSouthEast,STPPFSouthEast,PVGRPPSouthEast,GenCenterEast,COPHSLCenterEast,STPPFCenterEast,PVGRPPCenterEast,HSLSystemWide,DSTFlag,PostedRepeatFlag'),
                   (N'vw_Mako_PriceCorrection',     N'Endpoint,DeliveryDate,DeliveryHour,DeliveryInterval,DSTFlag,PointName,PointType,PriceCorrectionWall,PriceOriginal,PriceCorrected,PriceCorrectionAt'),
                   (N'vw_Mako_ScedPriceCorrection', N'ScedTimestamp,RepeatHourFlag,SettlementPoint,PriceCorrectionWall,LmpOriginal,LmpCorrected,PriceCorrectionAt')
        ) AS v (ViewName, ColumnList)
            CROSS APPLY STRING_SPLIT(v.ColumnList + N',ModifiedAtUtc,IsDeleted', N',') AS s;

IF (DB_ID(N'ERCOT') IS NULL)
    BEGIN
        SET @Problems += N' Database ERCOT does not exist (deploy sql/ERCOT/001-004 first).';
    END
ELSE
    BEGIN
        INSERT INTO @Have (ViewName, ColumnName)
            EXEC sp_executesql
                N'SELECT v.name, c.name
                      FROM ERCOT.sys.views AS v
                          JOIN ERCOT.sys.schemas AS s
                              ON s.schema_id = v.schema_id
                          JOIN ERCOT.sys.columns AS c
                              ON c.object_id = v.object_id
                      WHERE s.name = N''arm''
                        AND v.name LIKE N''vw[_]Mako[_]%'';';

        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CAST(CONCAT(c.ViewName, N'.', c.ColumnName) AS NVARCHAR(MAX)), N', ')
            FROM @Contract AS c
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM @Have AS h
                        WHERE h.ViewName = c.ViewName
                          AND h.ColumnName = c.ColumnName
                  );

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' ERCOT.arm views lack contract columns: ', LEFT(@Bad, 1200), N'.');
            END

        -- Two base tables are read directly: the arm LF tables' PostedWall (guard 51721; no view
        -- exposes it) and arm.FuelMix (GenDateTime, ModifiedAtUtc) for the fuel-mix cursor (its view
        -- aggregates and cannot seek). Names as in sql/ERCOT/001.
        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM ERCOT.sys.columns AS c
                      JOIN ERCOT.sys.tables AS t
                          ON t.object_id = c.object_id
                      JOIN ERCOT.sys.schemas AS s
                          ON s.schema_id = t.schema_id
                  WHERE s.name = N''arm''
                    AND ((t.name IN (N''LoadForecastStudyArea'', N''LoadForecastWeatherZone'') AND c.name IN (N''PostedWall'', N''ModifiedAtUtc''))
                      OR (t.name = N''FuelMix'' AND c.name IN (N''GenDateTime'', N''ModifiedAtUtc'')));',
            N'@n INT OUTPUT',
            @n = @n OUTPUT;

        IF (@n <> 6)
            BEGIN
                SET @Problems += N' ERCOT.arm.LoadForecastStudyArea / LoadForecastWeatherZone (PostedWall, ModifiedAtUtc) or arm.FuelMix (GenDateTime, ModifiedAtUtc) are missing.';
            END
    END

-- The three DLP columns the merge writes, on EVERY Mako table it writes, typed as the hotfix that adds
-- them creates them (none exists in production until that hotfix has run). Lists each missing or
-- mistyped table.column with the hotfix that adds it. (The <table>_Archive tables receive them through
-- d.*; their shape is the _Archive check above.)
SELECT @Bad = STRING_AGG(CAST(CONCAT(t.TableName, N'.', n.ColumnName, CASE WHEN c.column_id IS NOT NULL THEN CONCAT(N' is ', a.TypeName) END,
                                     N' (', t.AddedBy, N')') AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY t.AddedBy, t.TableName, n.ColumnName),
       @n = COUNT(*)
    FROM (
        VALUES (N'ercot.Actual_System_Load_by_Forecast_Zone', N'EH1: hotfixes/2026-12-17_MakoErcotSmallTables.sql'),
               (N'ercot.Fuel_Mix',                            N'EH1: hotfixes/2026-12-17_MakoErcotSmallTables.sql'),
               (N'vendor.ERCOT_DAM_Load_Zone_Hub_Prices',     N'EH1: hotfixes/2026-12-17_MakoErcotSmallTables.sql'),
               (N'vendor.ERCOT_RTM_Load_Zone_Hub_Prices',     N'EH1: hotfixes/2026-12-17_MakoErcotSmallTables.sql'),
               (N'vendor.ERCOT_Price_Corrections',            N'EH1: hotfixes/2026-12-17_MakoErcotSmallTables.sql'),
               (N'vendor.ERCOT_SCED_Price_Corrections',       N'EH1: hotfixes/2026-12-17_MakoErcotSmallTables.sql'),
               (N'vendor.ERCOT_DAM_Settlement_Point_Prices',  N'EH2: hotfixes/2026-12-17_MakoErcotDamSpp.sql'),
               (N'ercot.LF_By_Model_Study_Area',              N'EH3a/EH3b: hotfixes/2026-12-17_MakoErcotForecastBuild.sql + hotfixes/2026-12-17_MakoErcotForecastSwap.sql'),
               (N'ercot.LF_By_Model_Weather_Zone',            N'EH3a/EH3b: hotfixes/2026-12-17_MakoErcotForecastBuild.sql + hotfixes/2026-12-17_MakoErcotForecastSwap.sql'),
               (N'ercot.WPP_Hourly_Actual_Forecast_Geo',      N'EH3a/EH3b: hotfixes/2026-12-17_MakoErcotForecastBuild.sql + hotfixes/2026-12-17_MakoErcotForecastSwap.sql'),
               (N'ercot.SPP_Hourly_Actual_Forecast_Geo',      N'EH3a/EH3b: hotfixes/2026-12-17_MakoErcotForecastBuild.sql + hotfixes/2026-12-17_MakoErcotForecastSwap.sql')
    ) AS t (TableName, AddedBy)
        CROSS JOIN (
            VALUES (N'dlp_last_update', N'datetime2(3)'),
                   (N'update_timestamp',    N'datetime'),
                   (N'IsDLP',               N'bit')
        ) AS n (ColumnName, TypeName)
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(t.TableName, N'U')
            AND c.name = n.ColumnName
        CROSS APPLY (
            SELECT CASE
                       WHEN TYPE_NAME(c.user_type_id) = N'datetime2' THEN CONCAT(N'datetime2(', c.scale, N')')
                       ELSE TYPE_NAME(c.user_type_id)
                   END AS TypeName
        ) AS a
    WHERE c.column_id IS NULL
       OR a.TypeName <> n.TypeName;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' ', @n, N' DLP column(s) missing or mistyped (want dlp_last_update datetime2(3), ',
                                N'update_timestamp datetime, IsDLP bit; run the hotfix named first): ', @Bad, N'.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'EH6 merge_ercot refused, nothing changed. This script runs at the switch, after its Mako hotfixes, not with 001-004. Any ''Invalid column name'' errors that follow are SQL Server compiling the skipped procedure; it is NOT created. Problems:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'EH6 merge_ercot: preconditions passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- DLP.MergeCursor (design §9.2). Opens the ONE transaction that the last batch commits.
-- -------------------------------------------------------------------------------------
SET XACT_ABORT ON;

DECLARE @Msg NVARCHAR(2048);

-- Before the script's own BEGIN TRANSACTION: an open transaction is the DBA's, so refuse without
-- touching it (RETURN ends this batch; NOEXEC keeps the later ones from running).
IF (@@TRANCOUNT > 0)
    BEGIN
        RAISERROR(N'EH6 merge_ercot refused: a transaction is already open in this session; commit or roll it back yourself, then re-run. Nothing changed.', 16, 1);
        SET NOEXEC ON;
        RETURN;
    END

BEGIN TRY
    BEGIN TRANSACTION;

    IF (OBJECT_ID(N'DLP.MergeCursor', N'U') IS NULL)
        BEGIN
            -- One row per (merge proc, part): the composite cursor of the last committed batch.
            -- Written only by DLP.merge_ercot, DLP.merge_ercot_sced and DLP.merge_ercot_dam_lmp, in the
            -- same transaction as the batch. CursorKey is informational: a restart resumes from
            -- CursorStampUtc - @LookbackMinutes and re-merges as no-ops.
            CREATE TABLE DLP.MergeCursor
            (
                ProcName       SYSNAME       NOT NULL,
                PartName       SYSNAME       NOT NULL,
                CursorStampUtc DATETIME2(3)  NOT NULL,
                CursorKey      NVARCHAR(400) NULL,
                UpdatedAtUtc   DATETIME2(3)  NOT NULL,
                CONSTRAINT PK_MergeCursor PRIMARY KEY CLUSTERED (ProcName, PartName)
            );

            PRINT N'EH6: DLP.MergeCursor created.';
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'EH6 merge_ercot FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF (@@TRANCOUNT <> 1)
    BEGIN
        IF (@@TRANCOUNT > 0)
            BEGIN
                ROLLBACK TRANSACTION;
            END

        RAISERROR(N'EH6 merge_ercot refused: the transaction is not open (an earlier batch failed).', 16, 1);
        SET NOEXEC ON;
    END
GO

-- DLP_ERCOT_EH6 2026-12-17 (ERCOT design 9.2): see the header of
-- sql/ERCOT/005_MergeERCOTToMako.sql. Parts: ASL, FuelMix, DamSpp, DamHubZone, RtmHubZone,
-- LfStudyArea, LfWeatherZone, Wpp, SppGeo, PriceCorrection, ScedPriceCorrection.
CREATE OR ALTER PROCEDURE DLP.merge_ercot
    @BatchRows       INT = 100000,   -- arm rows per transaction (whole (stamp, scope) pairs)
    @MaxSeconds      INT = 300,      -- stop starting new batches after this (ER1)
    @LookbackMinutes INT = 60,       -- re-read window behind each part's cursor
    @CaughtUp        BIT = NULL OUTPUT  -- 1 caught up, 0 stopped with work left, NULL skipped (applock held)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- NULL unless this call decides below; a skip on the applock leaves it NULL.
    SET @CaughtUp = NULL;

    DECLARE @MergeResults conduit.Merge_Results;

    DECLARE @ProcName   SYSNAME        = N'DLP.merge_ercot',
            @LoaderName VARCHAR(150)   = 'ERCOT',
            @TableName  VARCHAR(150),
            @Part       SYSNAME,
            @started    DATETIME2(3)   = SYSUTCDATETIME(),
            @now        DATETIME,
            @nowUtc     DATETIME2(3),
            @WindowRows INT,
            @lo         DATETIME2(3),
            @upTo       DATETIME2(3),
            @wFrom      DATETIME2(3),
            @wTo        DATETIME2(3),
            @cStamp     DATETIME2(3),
            @cScope     DATETIME2(3),
            @nStamp     DATETIME2(3),
            @nScope     DATETIME2(3),
            @bMin       DATETIME2(3),
            @bMax       DATETIME2(3),
            -- The batch's scope range, typed as the TARGET's scope column, so every statement on the
            -- target is a range seek (an implicit conversion of the column would not be):
            @dMin       DATE,                        -- OperatingDay / DeliveryDate
            @dMax       DATE,
            @sdMin      SMALLDATETIME,               -- fuel mix GenDateTime, LF PostedDateTime
            @sdMax      SMALLDATETIME,
            @dtMin      DATETIME,                    -- WPP / solar PostedDateTime
            @dtMax      DATETIME,
            @d2Min      DATETIME2(0),                -- SCED price corrections ScedTimestamp
            @d2Max      DATETIME2(0),
            @PartDone   BIT,
            @NeedWindow BIT,
            @lock       INT,
            @Batches    INT            = 0,
            @Pending    BIT            = 0,
            @ErrNo      INT,
            @Errors     NVARCHAR(2048) = N'';

    IF (@BatchRows IS NULL OR @BatchRows < 1)
        BEGIN
            SET @BatchRows = 100000;
        END

    IF (@MaxSeconds IS NULL OR @MaxSeconds < 1)
        BEGIN
            SET @MaxSeconds = 300;
        END

    IF (@LookbackMinutes IS NULL OR @LookbackMinutes < 0)
        BEGIN
            SET @LookbackMinutes = 60;
        END

    SET @WindowRows = CASE WHEN @BatchRows > 200000000 THEN 2000000000 ELSE @BatchRows * 10 END;

    -- The current window summarised as (stamp, scope, rows), and the current batch's pairs.
    CREATE TABLE #ss (Stamp DATETIME2(3) NOT NULL, Scope DATETIME2(3) NOT NULL, N BIGINT NOT NULL, PRIMARY KEY (Stamp, Scope));
    CREATE TABLE #bp (Stamp DATETIME2(3) NOT NULL, Scope DATETIME2(3) NOT NULL, N BIGINT NOT NULL, PRIMARY KEY (Stamp, Scope));

    -- One run at a time; a second caller skips. Session-owned: it spans the per-batch transactions.
    EXEC @lock = sp_getapplock @Resource = N'DLP.merge_ercot', @LockMode = 'Exclusive',
                               @LockOwner = 'Session', @LockTimeout = 0;

    IF (@lock < 0)
        BEGIN
            PRINT 'DLP.merge_ercot is already running in another session; skipped.';
            RETURN;
        END

    BEGIN TRY

    -- =================================================================================
    -- Part 1: ASL -> ercot.Actual_System_Load_by_Forecast_Zone. Key (OperatingDay, HourEnding,
    -- DSTFlag) = UX_..._DST (EH1). Scope OperatingDay.
    -- =================================================================================
    SET @Part = N'ASL';
    SET @TableName = 'ercot.Actual_System_Load_by_Forecast_Zone';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM ERCOT.arm.vw_Mako_ActualSystemLoad AS v;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                FROM ERCOT.arm.vw_Mako_ActualSystemLoad AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @upTo
                                ORDER BY v.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.OperatingDay), COUNT_BIG(*)
                            FROM ERCOT.arm.vw_Mako_ActualSystemLoad AS v
                            WHERE v.ModifiedAtUtc >= @wFrom
                              AND v.ModifiedAtUtc <= @wTo
                            GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.OperatingDay);

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            DROP TABLE IF EXISTS #s_asl;

            SELECT CAST(v.OperatingDay AS DATE) AS OperatingDay,
                   CAST(v.HourEnding AS TINYINT) AS HourEnding,
                   CAST(v.North AS FLOAT) AS North,
                   CAST(v.South AS FLOAT) AS South,
                   CAST(v.West AS FLOAT) AS West,
                   CAST(v.Houston AS FLOAT) AS Houston,
                   CAST(v.Total AS FLOAT) AS Total,
                   CAST(v.DSTFlag AS BIT) AS DSTFlag,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_asl
                FROM ERCOT.arm.vw_Mako_ActualSystemLoad AS v
                WHERE v.ModifiedAtUtc >= @bMin
                  AND v.ModifiedAtUtc <= @bMax
                  AND EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Stamp = v.ModifiedAtUtc
                              AND b.Scope = CONVERT(DATETIME2(3), v.OperatingDay)
                      );

            SELECT @dMin = MIN(s.OperatingDay),
                   @dMax = MAX(s.OperatingDay)
                FROM #s_asl AS s;

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.North, s.South, s.West, s.Houston, s.Total
                                             EXCEPT
                                             SELECT d.North, d.South, d.West, d.Houston, d.Total) THEN 'R'
                            END
                FROM #s_asl AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM ercot.Actual_System_Load_by_Forecast_Zone AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.OperatingDay >= @dMin
                              AND t.OperatingDay <= @dMax
                    ) AS d
                        ON  d.OperatingDay = s.OperatingDay
                        AND d.HourEnding = s.HourEnding
                        AND d.DSTFlag = s.DSTFlag
                OPTION (RECOMPILE);

            INSERT INTO ercot.Actual_System_Load_by_Forecast_Zone_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM ercot.Actual_System_Load_by_Forecast_Zone AS d
                        JOIN #s_asl AS s
                            ON  d.OperatingDay = s.OperatingDay
                            AND d.HourEnding = s.HourEnding
                            AND d.DSTFlag = s.DSTFlag
                    WHERE d.OperatingDay >= @dMin
                      AND d.OperatingDay <= @dMax
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM ercot.Actual_System_Load_by_Forecast_Zone AS t
                    WHERE t.OperatingDay >= @dMin
                      AND t.OperatingDay <= @dMax
                      AND t.OperatingDay IN (
                            SELECT s.OperatingDay
                                FROM #s_asl AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_asl AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.OperatingDay = src.OperatingDay
                AND dst.HourEnding = src.HourEnding
                AND dst.DSTFlag = src.DSTFlag
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.North = src.North,
                    dst.South = src.South,
                    dst.West = src.West,
                    dst.Houston = src.Houston,
                    dst.Total = src.Total,
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (RecordDate, API_Log_Id, OperatingDay, HourEnding, North, South, West, Houston, Total, DSTFlag,
                        dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.OperatingDay, src.HourEnding, src.North, src.South, src.West, src.Houston, src.Total, src.DSTFlag,
                        src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 2: fuel mix -> ercot.Fuel_Mix. Key (GenDateTime, DSTFlag) = PK (EH1). Scope GenDateTime.
    -- A fuel absent from an interval is NULL (ER9).
    -- vw_Mako_FuelMix pivots (its ModifiedAtUtc is the MAX over an interval's fuel rows), so no
    -- predicate on it can seek. The cursor therefore walks the BASE table ERCOT.arm.FuelMix on
    -- IX_FuelMix_ModifiedAtUtc (ModifiedAtUtc, GenDateTime, Fuel), with the interval's Central
    -- wall clock as the scope (both fall-back occurrences share it), and the view is read only for
    -- the batch's intervals (whole intervals; the mapping stays in the view, R4). Batch sizes count
    -- arm fuel rows (about ten per Mako row).
    -- =================================================================================
    SET @Part = N'FuelMix';
    SET @TableName = 'ercot.Fuel_Mix';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(m.ModifiedAtUtc)
        FROM ERCOT.arm.FuelMix AS m;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) m.ModifiedAtUtc
                                FROM ERCOT.arm.FuelMix AS m
                                WHERE m.ModifiedAtUtc >= @wFrom
                                  AND m.ModifiedAtUtc <= @upTo
                                ORDER BY m.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    -- Scope = the stamp's Central wall clock (CONVERT of a DATETIMEOFFSET keeps its local time).
                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT m.ModifiedAtUtc, CONVERT(DATETIME2(3), CONVERT(DATETIME2(0), m.GenDateTime)), COUNT_BIG(*)
                            FROM ERCOT.arm.FuelMix AS m
                            WHERE m.ModifiedAtUtc >= @wFrom
                              AND m.ModifiedAtUtc <= @wTo
                            GROUP BY m.ModifiedAtUtc, CONVERT(DATETIME2(3), CONVERT(DATETIME2(0), m.GenDateTime));

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            -- 51722: the target key GenDateTime is SMALLDATETIME and the view is matched to the batch on
            -- CONVERT(DATETIME2(3), <SMALLDATETIME>), so an interval whose arm stamp has non-zero seconds
            -- would silently never match (and the cursor would move past it), and two stamps in one
            -- minute would reach the MERGE as one key (8672). Refuse the batch instead (design 9.3).
            IF (EXISTS (
                    SELECT 1
                        FROM #bp AS b
                        WHERE DATEPART(SECOND, b.Scope) <> 0
                ))
                BEGIN
                    SET @ErrNo = ISNULL(@ErrNo, 51722);
                    SET @Errors = LEFT(CONCAT(@Errors, N' ', @TableName, N': an arm GenDateTime has non-zero seconds (the SMALLDATETIME key would not hold it); the part stopped before that batch.'), 2000);
                    BREAK;
                END

            DROP TABLE IF EXISTS #s_fm;

            SELECT CAST(v.GenDateTime AS SMALLDATETIME) AS GenDateTime,
                   CAST(v.CoalAndLignite AS FLOAT) AS CoalAndLignite,
                   CAST(v.Hydro AS FLOAT) AS Hydro,
                   CAST(v.NaturalGas AS FLOAT) AS NaturalGas,
                   CAST(v.Nuclear AS FLOAT) AS Nuclear,
                   CAST(v.Other AS FLOAT) AS Other,
                   CAST(v.PowerStorage AS FLOAT) AS PowerStorage,
                   CAST(v.Solar AS FLOAT) AS Solar,
                   CAST(v.Wind AS FLOAT) AS Wind,
                   CAST(v.DSTFlag AS BIT) AS DSTFlag,
                   CAST(v.PowerStorageCharging AS FLOAT) AS PowerStorageCharging,
                   CAST(v.PowerStorageDischarging AS FLOAT) AS PowerStorageDischarging,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_fm
                FROM ERCOT.arm.vw_Mako_FuelMix AS v
                WHERE EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Scope = CONVERT(DATETIME2(3), v.GenDateTime)
                      );

            SELECT @sdMin = MIN(s.GenDateTime),
                   @sdMax = MAX(s.GenDateTime)
                FROM #s_fm AS s;

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.CoalAndLignite, s.Hydro, s.NaturalGas, s.Nuclear, s.Other, s.PowerStorage, s.Solar, s.Wind,
                                                    s.PowerStorageCharging, s.PowerStorageDischarging
                                             EXCEPT
                                             SELECT d.CoalAndLignite, d.Hydro, d.NaturalGas, d.Nuclear, d.Other, d.PowerStorage, d.Solar, d.Wind,
                                                    d.PowerStorageCharging, d.PowerStorageDischarging) THEN 'R'
                            END
                FROM #s_fm AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM ercot.Fuel_Mix AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.GenDateTime >= @sdMin
                              AND t.GenDateTime <= @sdMax
                    ) AS d
                        ON  d.GenDateTime = s.GenDateTime
                        AND d.DSTFlag = s.DSTFlag
                OPTION (RECOMPILE);

            INSERT INTO ercot.Fuel_Mix_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM ercot.Fuel_Mix AS d
                        JOIN #s_fm AS s
                            ON  d.GenDateTime = s.GenDateTime
                            AND d.DSTFlag = s.DSTFlag
                    WHERE d.GenDateTime >= @sdMin
                      AND d.GenDateTime <= @sdMax
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM ercot.Fuel_Mix AS t
                    WHERE t.GenDateTime >= @sdMin
                      AND t.GenDateTime <= @sdMax
                      AND t.GenDateTime IN (
                            SELECT s.GenDateTime
                                FROM #s_fm AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_fm AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.GenDateTime = src.GenDateTime
                AND dst.DSTFlag = src.DSTFlag
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.CoalAndLignite = src.CoalAndLignite,
                    dst.Hydro = src.Hydro,
                    dst.NaturalGas = src.NaturalGas,
                    dst.Nuclear = src.Nuclear,
                    dst.Other = src.Other,
                    dst.PowerStorage = src.PowerStorage,
                    dst.Solar = src.Solar,
                    dst.Wind = src.Wind,
                    dst.PowerStorageCharging = src.PowerStorageCharging,
                    dst.PowerStorageDischarging = src.PowerStorageDischarging,
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (RecordDate, API_Log_Id, GenDateTime, CoalAndLignite, Hydro, NaturalGas, Nuclear, Other, PowerStorage, Solar, Wind,
                        DSTFlag, PowerStorageCharging, PowerStorageDischarging, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.GenDateTime, src.CoalAndLignite, src.Hydro, src.NaturalGas, src.Nuclear, src.Other, src.PowerStorage, src.Solar, src.Wind,
                        src.DSTFlag, src.PowerStorageCharging, src.PowerStorageDischarging, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 3: DAM SPP -> vendor.ERCOT_DAM_Settlement_Point_Prices. Key (DeliveryDate, HourEnding,
    -- SettlementPoint, DSTFlag) = UX_..._Natural (EH2). Scope DeliveryDate. REAL price: guard 51720.
    -- No RecordDate on this table.
    -- =================================================================================
    SET @Part = N'DamSpp';
    SET @TableName = 'vendor.ERCOT_DAM_Settlement_Point_Prices';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM ERCOT.arm.vw_Mako_DamSpp AS v;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                FROM ERCOT.arm.vw_Mako_DamSpp AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @upTo
                                ORDER BY v.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.DeliveryDate), COUNT_BIG(*)
                            FROM ERCOT.arm.vw_Mako_DamSpp AS v
                            WHERE v.ModifiedAtUtc >= @wFrom
                              AND v.ModifiedAtUtc <= @wTo
                            GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.DeliveryDate);

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            DROP TABLE IF EXISTS #s_spp;

            SELECT CAST(v.DeliveryDate AS DATE) AS DeliveryDate,
                   CAST(v.HourEnding AS TINYINT) AS HourEnding,
                   v.SettlementPoint,
                   CAST(v.SettlementPointPrice AS REAL) AS SettlementPointPrice,
                   v.DSTFlag,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_spp
                FROM ERCOT.arm.vw_Mako_DamSpp AS v
                WHERE v.ModifiedAtUtc >= @bMin
                  AND v.ModifiedAtUtc <= @bMax
                  AND EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Stamp = v.ModifiedAtUtc
                              AND b.Scope = CONVERT(DATETIME2(3), v.DeliveryDate)
                      );

            SELECT @dMin = MIN(s.DeliveryDate),
                   @dMax = MAX(s.DeliveryDate)
                FROM #s_spp AS s;

            IF (EXISTS (
                    SELECT 1
                        FROM #s_spp AS s
                        WHERE s.IsDeleted = 0
                          AND s.SettlementPointPrice IS NOT NULL
                          AND (ABS(CAST(s.SettlementPointPrice AS FLOAT)) >= 131072E0
                               OR CAST(ROUND(CAST(s.SettlementPointPrice AS FLOAT), 2) AS REAL) <> s.SettlementPointPrice)
                ))
                BEGIN
                    SET @ErrNo = ISNULL(@ErrNo, 51720);
                    SET @Errors = LEFT(CONCAT(@Errors, N' ', @TableName, N': a price does not round-trip through REAL (more than 2 decimals, or |x| >= 131,072); the part stopped before that batch.'), 2000);
                    BREAK;
                END

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.SettlementPointPrice EXCEPT SELECT d.SettlementPointPrice) THEN 'R'
                            END
                FROM #s_spp AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM vendor.ERCOT_DAM_Settlement_Point_Prices AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.DeliveryDate >= @dMin
                              AND t.DeliveryDate <= @dMax
                    ) AS d
                        ON  d.DeliveryDate = s.DeliveryDate
                        AND d.HourEnding = s.HourEnding
                        AND d.SettlementPoint = s.SettlementPoint
                        AND d.DSTFlag = s.DSTFlag
                OPTION (RECOMPILE);

            INSERT INTO vendor.ERCOT_DAM_Settlement_Point_Prices_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM vendor.ERCOT_DAM_Settlement_Point_Prices AS d
                        JOIN #s_spp AS s
                            ON  d.DeliveryDate = s.DeliveryDate
                            AND d.HourEnding = s.HourEnding
                            AND d.SettlementPoint = s.SettlementPoint
                            AND d.DSTFlag = s.DSTFlag
                    WHERE d.DeliveryDate >= @dMin
                      AND d.DeliveryDate <= @dMax
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM vendor.ERCOT_DAM_Settlement_Point_Prices AS t
                    WHERE t.DeliveryDate >= @dMin
                      AND t.DeliveryDate <= @dMax
                      AND t.DeliveryDate IN (
                            SELECT s.DeliveryDate
                                FROM #s_spp AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_spp AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.DeliveryDate = src.DeliveryDate
                AND dst.HourEnding = src.HourEnding
                AND dst.SettlementPoint = src.SettlementPoint
                AND dst.DSTFlag = src.DSTFlag
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.SettlementPointPrice = src.SettlementPointPrice,
                    dst.ReportId = NULL,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (ReportId, DeliveryDate, HourEnding, SettlementPoint, SettlementPointPrice, DSTFlag,
                        dlp_last_update, update_timestamp, IsDLP)
                VALUES (NULL, src.DeliveryDate, src.HourEnding, src.SettlementPoint, src.SettlementPointPrice, src.DSTFlag,
                        src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 4: DAM hub/zone (annual MIS) -> vendor.ERCOT_DAM_Load_Zone_Hub_Prices. Key (DeliveryDate,
    -- HourEnding, SettlementPoint, RepeatedHourFlag) = IDX_..._Merge (unique). Scope DeliveryDate.
    -- REAL price: guard 51720. No RecordDate.
    -- =================================================================================
    SET @Part = N'DamHubZone';
    SET @TableName = 'vendor.ERCOT_DAM_Load_Zone_Hub_Prices';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM ERCOT.arm.vw_Mako_DamHubZone AS v;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                FROM ERCOT.arm.vw_Mako_DamHubZone AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @upTo
                                ORDER BY v.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.DeliveryDate), COUNT_BIG(*)
                            FROM ERCOT.arm.vw_Mako_DamHubZone AS v
                            WHERE v.ModifiedAtUtc >= @wFrom
                              AND v.ModifiedAtUtc <= @wTo
                            GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.DeliveryDate);

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            DROP TABLE IF EXISTS #s_dhz;

            SELECT CAST(v.DeliveryDate AS DATE) AS DeliveryDate,
                   CAST(v.HourEnding AS TINYINT) AS HourEnding,
                   v.RepeatedHourFlag,
                   v.SettlementPoint,
                   CAST(v.SettlementPointPrice AS REAL) AS SettlementPointPrice,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_dhz
                FROM ERCOT.arm.vw_Mako_DamHubZone AS v
                WHERE v.ModifiedAtUtc >= @bMin
                  AND v.ModifiedAtUtc <= @bMax
                  AND EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Stamp = v.ModifiedAtUtc
                              AND b.Scope = CONVERT(DATETIME2(3), v.DeliveryDate)
                      );

            SELECT @dMin = MIN(s.DeliveryDate),
                   @dMax = MAX(s.DeliveryDate)
                FROM #s_dhz AS s;

            IF (EXISTS (
                    SELECT 1
                        FROM #s_dhz AS s
                        WHERE s.IsDeleted = 0
                          AND s.SettlementPointPrice IS NOT NULL
                          AND (ABS(CAST(s.SettlementPointPrice AS FLOAT)) >= 131072E0
                               OR CAST(ROUND(CAST(s.SettlementPointPrice AS FLOAT), 2) AS REAL) <> s.SettlementPointPrice)
                ))
                BEGIN
                    SET @ErrNo = ISNULL(@ErrNo, 51720);
                    SET @Errors = LEFT(CONCAT(@Errors, N' ', @TableName, N': a price does not round-trip through REAL (more than 2 decimals, or |x| >= 131,072); the part stopped before that batch.'), 2000);
                    BREAK;
                END

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.SettlementPointPrice EXCEPT SELECT d.SettlementPointPrice) THEN 'R'
                            END
                FROM #s_dhz AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM vendor.ERCOT_DAM_Load_Zone_Hub_Prices AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.DeliveryDate >= @dMin
                              AND t.DeliveryDate <= @dMax
                    ) AS d
                        ON  d.DeliveryDate = s.DeliveryDate
                        AND d.HourEnding = s.HourEnding
                        AND d.SettlementPoint = s.SettlementPoint
                        AND d.RepeatedHourFlag = s.RepeatedHourFlag
                OPTION (RECOMPILE);

            INSERT INTO vendor.ERCOT_DAM_Load_Zone_Hub_Prices_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM vendor.ERCOT_DAM_Load_Zone_Hub_Prices AS d
                        JOIN #s_dhz AS s
                            ON  d.DeliveryDate = s.DeliveryDate
                            AND d.HourEnding = s.HourEnding
                            AND d.SettlementPoint = s.SettlementPoint
                            AND d.RepeatedHourFlag = s.RepeatedHourFlag
                    WHERE d.DeliveryDate >= @dMin
                      AND d.DeliveryDate <= @dMax
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM vendor.ERCOT_DAM_Load_Zone_Hub_Prices AS t
                    WHERE t.DeliveryDate >= @dMin
                      AND t.DeliveryDate <= @dMax
                      AND t.DeliveryDate IN (
                            SELECT s.DeliveryDate
                                FROM #s_dhz AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_dhz AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.DeliveryDate = src.DeliveryDate
                AND dst.HourEnding = src.HourEnding
                AND dst.SettlementPoint = src.SettlementPoint
                AND dst.RepeatedHourFlag = src.RepeatedHourFlag
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.SettlementPointPrice = src.SettlementPointPrice,
                    dst.ReportId = NULL,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (ReportId, DeliveryDate, HourEnding, RepeatedHourFlag, SettlementPoint, SettlementPointPrice,
                        dlp_last_update, update_timestamp, IsDLP)
                VALUES (NULL, src.DeliveryDate, src.HourEnding, src.RepeatedHourFlag, src.SettlementPoint, src.SettlementPointPrice,
                        src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 5: RTM hub/zone (annual MIS) -> vendor.ERCOT_RTM_Load_Zone_Hub_Prices. Key (DeliveryDate,
    -- DeliveryHour, DeliveryInterval, SettlementPointName, SettlementPointType, RepeatedHourFlag) =
    -- IDX_..._Merge (unique). Scope DeliveryDate. REAL price: guard 51720. No RecordDate.
    -- =================================================================================
    SET @Part = N'RtmHubZone';
    SET @TableName = 'vendor.ERCOT_RTM_Load_Zone_Hub_Prices';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM ERCOT.arm.vw_Mako_RtmHubZone AS v;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                FROM ERCOT.arm.vw_Mako_RtmHubZone AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @upTo
                                ORDER BY v.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.DeliveryDate), COUNT_BIG(*)
                            FROM ERCOT.arm.vw_Mako_RtmHubZone AS v
                            WHERE v.ModifiedAtUtc >= @wFrom
                              AND v.ModifiedAtUtc <= @wTo
                            GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.DeliveryDate);

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            DROP TABLE IF EXISTS #s_rhz;

            SELECT CAST(v.DeliveryDate AS DATE) AS DeliveryDate,
                   CAST(v.DeliveryHour AS TINYINT) AS DeliveryHour,
                   CAST(v.DeliveryInterval AS TINYINT) AS DeliveryInterval,
                   v.RepeatedHourFlag,
                   v.SettlementPointName,
                   v.SettlementPointType,
                   CAST(v.SettlementPointPrice AS REAL) AS SettlementPointPrice,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_rhz
                FROM ERCOT.arm.vw_Mako_RtmHubZone AS v
                WHERE v.ModifiedAtUtc >= @bMin
                  AND v.ModifiedAtUtc <= @bMax
                  AND EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Stamp = v.ModifiedAtUtc
                              AND b.Scope = CONVERT(DATETIME2(3), v.DeliveryDate)
                      );

            SELECT @dMin = MIN(s.DeliveryDate),
                   @dMax = MAX(s.DeliveryDate)
                FROM #s_rhz AS s;

            IF (EXISTS (
                    SELECT 1
                        FROM #s_rhz AS s
                        WHERE s.IsDeleted = 0
                          AND s.SettlementPointPrice IS NOT NULL
                          AND (ABS(CAST(s.SettlementPointPrice AS FLOAT)) >= 131072E0
                               OR CAST(ROUND(CAST(s.SettlementPointPrice AS FLOAT), 2) AS REAL) <> s.SettlementPointPrice)
                ))
                BEGIN
                    SET @ErrNo = ISNULL(@ErrNo, 51720);
                    SET @Errors = LEFT(CONCAT(@Errors, N' ', @TableName, N': a price does not round-trip through REAL (more than 2 decimals, or |x| >= 131,072); the part stopped before that batch.'), 2000);
                    BREAK;
                END

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.SettlementPointPrice EXCEPT SELECT d.SettlementPointPrice) THEN 'R'
                            END
                FROM #s_rhz AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM vendor.ERCOT_RTM_Load_Zone_Hub_Prices AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.DeliveryDate >= @dMin
                              AND t.DeliveryDate <= @dMax
                    ) AS d
                        ON  d.DeliveryDate = s.DeliveryDate
                        AND d.DeliveryHour = s.DeliveryHour
                        AND d.DeliveryInterval = s.DeliveryInterval
                        AND d.SettlementPointName = s.SettlementPointName
                        AND d.SettlementPointType = s.SettlementPointType
                        AND d.RepeatedHourFlag = s.RepeatedHourFlag
                OPTION (RECOMPILE);

            INSERT INTO vendor.ERCOT_RTM_Load_Zone_Hub_Prices_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM vendor.ERCOT_RTM_Load_Zone_Hub_Prices AS d
                        JOIN #s_rhz AS s
                            ON  d.DeliveryDate = s.DeliveryDate
                            AND d.DeliveryHour = s.DeliveryHour
                            AND d.DeliveryInterval = s.DeliveryInterval
                            AND d.SettlementPointName = s.SettlementPointName
                            AND d.SettlementPointType = s.SettlementPointType
                            AND d.RepeatedHourFlag = s.RepeatedHourFlag
                    WHERE d.DeliveryDate >= @dMin
                      AND d.DeliveryDate <= @dMax
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM vendor.ERCOT_RTM_Load_Zone_Hub_Prices AS t
                    WHERE t.DeliveryDate >= @dMin
                      AND t.DeliveryDate <= @dMax
                      AND t.DeliveryDate IN (
                            SELECT s.DeliveryDate
                                FROM #s_rhz AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_rhz AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.DeliveryDate = src.DeliveryDate
                AND dst.DeliveryHour = src.DeliveryHour
                AND dst.DeliveryInterval = src.DeliveryInterval
                AND dst.SettlementPointName = src.SettlementPointName
                AND dst.SettlementPointType = src.SettlementPointType
                AND dst.RepeatedHourFlag = src.RepeatedHourFlag
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.SettlementPointPrice = src.SettlementPointPrice,
                    dst.ReportId = NULL,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (ReportId, DeliveryDate, DeliveryHour, DeliveryInterval, RepeatedHourFlag, SettlementPointName, SettlementPointType,
                        SettlementPointPrice, dlp_last_update, update_timestamp, IsDLP)
                VALUES (NULL, src.DeliveryDate, src.DeliveryHour, src.DeliveryInterval, src.RepeatedHourFlag, src.SettlementPointName, src.SettlementPointType,
                        src.SettlementPointPrice, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 6: LFSA -> ercot.LF_By_Model_Study_Area. Key = the PK (PostedDateTime, PostedRepeatFlag,
    -- DeliveryDate, HourEnding, Model, DSTFlag) (EH3b). Scope PostedDateTime. Guard 51721.
    -- =================================================================================
    SET @Part = N'LfStudyArea';
    SET @TableName = 'ercot.LF_By_Model_Study_Area';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM ERCOT.arm.vw_Mako_LfStudyArea AS v;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                FROM ERCOT.arm.vw_Mako_LfStudyArea AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @upTo
                                ORDER BY v.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.PostedDateTime), COUNT_BIG(*)
                            FROM ERCOT.arm.vw_Mako_LfStudyArea AS v
                            WHERE v.ModifiedAtUtc >= @wFrom
                              AND v.ModifiedAtUtc <= @wTo
                            GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.PostedDateTime);

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            -- 51721: a posting the SMALLDATETIME cast cannot hold (design 9.3). Seconds 1-29 round DOWN
            -- to the posting's own minute, which is what the legacy stored (2026-12-23: ERCOT stamped
            -- 608 LFWZ postings of 2023-12-11..2024-03-16 at HH:30:01 / :02, and Mako holds each at
            -- HH:30:00 with the same 1,344 rows). Refused: seconds >= 30 (the cast moves the posting
            -- to the next minute) and another arm posting within 30 s of the same minute (two postings
            -- would collide on one target key). Checked once per DISTINCT posting, the neighbour test
            -- as two PK range seeks (below / above it) so it never reads the posting's own rows.
            IF (EXISTS (
                    SELECT 1
                        FROM (
                            SELECT DISTINCT a.PostedWall, a.PostedRepeatFlag
                                FROM ERCOT.arm.LoadForecastStudyArea AS a
                                WHERE a.ModifiedAtUtc >= @bMin
                                  AND a.ModifiedAtUtc <= @bMax
                                  AND DATEPART(SECOND, a.PostedWall) <> 0
                        ) AS p
                        WHERE DATEPART(SECOND, p.PostedWall) >= 30
                           OR EXISTS (
                                SELECT 1
                                    FROM ERCOT.arm.LoadForecastStudyArea AS o
                                    WHERE o.PostedWall >= DATEADD(SECOND, -30 - DATEPART(SECOND, p.PostedWall), p.PostedWall)
                                      AND o.PostedWall < p.PostedWall
                                      AND o.PostedRepeatFlag = p.PostedRepeatFlag
                              )
                           OR EXISTS (
                                SELECT 1
                                    FROM ERCOT.arm.LoadForecastStudyArea AS o
                                    WHERE o.PostedWall > p.PostedWall
                                      AND o.PostedWall < DATEADD(SECOND, 30 - DATEPART(SECOND, p.PostedWall), p.PostedWall)
                                      AND o.PostedRepeatFlag = p.PostedRepeatFlag
                              )
                ))
                BEGIN
                    SET @ErrNo = ISNULL(@ErrNo, 51721);
                    SET @Errors = LEFT(CONCAT(@Errors, N' ', @TableName, N': an arm PostedWall has seconds >= 30 or shares its minute with another posting (SMALLDATETIME cannot hold it); the part stopped before that batch.'), 2000);
                    BREAK;
                END

            DROP TABLE IF EXISTS #s_lfsa;

            SELECT CAST(v.PostedDateTime AS SMALLDATETIME) AS PostedDateTime,
                   CAST(v.PostedRepeatFlag AS BIT) AS PostedRepeatFlag,
                   CAST(v.DeliveryDate AS DATE) AS DeliveryDate,
                   CAST(v.HourEnding AS TINYINT) AS HourEnding,
                   CAST(v.Valley AS FLOAT) AS Valley,
                   v.Model,
                   CAST(v.DSTFlag AS BIT) AS DSTFlag,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_lfsa
                FROM ERCOT.arm.vw_Mako_LfStudyArea AS v
                WHERE v.ModifiedAtUtc >= @bMin
                  AND v.ModifiedAtUtc <= @bMax
                  AND EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Stamp = v.ModifiedAtUtc
                              AND b.Scope = CONVERT(DATETIME2(3), v.PostedDateTime)
                      );

            SELECT @sdMin = MIN(s.PostedDateTime),
                   @sdMax = MAX(s.PostedDateTime)
                FROM #s_lfsa AS s;

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.Valley EXCEPT SELECT d.Valley) THEN 'R'
                            END
                FROM #s_lfsa AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM ercot.LF_By_Model_Study_Area AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.PostedDateTime >= @sdMin
                              AND t.PostedDateTime <= @sdMax
                    ) AS d
                        ON  d.PostedDateTime = s.PostedDateTime
                        AND d.PostedRepeatFlag = s.PostedRepeatFlag
                        AND d.DeliveryDate = s.DeliveryDate
                        AND d.HourEnding = s.HourEnding
                        AND d.Model = s.Model
                        AND d.DSTFlag = s.DSTFlag
                OPTION (RECOMPILE);

            INSERT INTO ercot.LF_By_Model_Study_Area_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM ercot.LF_By_Model_Study_Area AS d
                        JOIN #s_lfsa AS s
                            ON  d.PostedDateTime = s.PostedDateTime
                            AND d.PostedRepeatFlag = s.PostedRepeatFlag
                            AND d.DeliveryDate = s.DeliveryDate
                            AND d.HourEnding = s.HourEnding
                            AND d.Model = s.Model
                            AND d.DSTFlag = s.DSTFlag
                    WHERE d.PostedDateTime >= @sdMin
                      AND d.PostedDateTime <= @sdMax
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM ercot.LF_By_Model_Study_Area AS t
                    WHERE t.PostedDateTime >= @sdMin
                      AND t.PostedDateTime <= @sdMax
                      AND t.PostedDateTime IN (
                            SELECT s.PostedDateTime
                                FROM #s_lfsa AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_lfsa AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.PostedDateTime = src.PostedDateTime
                AND dst.PostedRepeatFlag = src.PostedRepeatFlag
                AND dst.DeliveryDate = src.DeliveryDate
                AND dst.HourEnding = src.HourEnding
                AND dst.Model = src.Model
                AND dst.DSTFlag = src.DSTFlag
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.Valley = src.Valley,
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding, Valley, Model, DSTFlag, PostedRepeatFlag,
                        dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.PostedDateTime, src.DeliveryDate, src.HourEnding, src.Valley, src.Model, src.DSTFlag, src.PostedRepeatFlag,
                        src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 7: LFWZ -> ercot.LF_By_Model_Weather_Zone. Key = the PK (as LFSA). Scope PostedDateTime.
    -- Guard 51721.
    -- =================================================================================
    SET @Part = N'LfWeatherZone';
    SET @TableName = 'ercot.LF_By_Model_Weather_Zone';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM ERCOT.arm.vw_Mako_LfWeatherZone AS v;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                FROM ERCOT.arm.vw_Mako_LfWeatherZone AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @upTo
                                ORDER BY v.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.PostedDateTime), COUNT_BIG(*)
                            FROM ERCOT.arm.vw_Mako_LfWeatherZone AS v
                            WHERE v.ModifiedAtUtc >= @wFrom
                              AND v.ModifiedAtUtc <= @wTo
                            GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.PostedDateTime);

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            -- 51721: as LFSA (Part 6) - seconds 1-29 round down to the legacy's own minute.
            IF (EXISTS (
                    SELECT 1
                        FROM (
                            SELECT DISTINCT a.PostedWall, a.PostedRepeatFlag
                                FROM ERCOT.arm.LoadForecastWeatherZone AS a
                                WHERE a.ModifiedAtUtc >= @bMin
                                  AND a.ModifiedAtUtc <= @bMax
                                  AND DATEPART(SECOND, a.PostedWall) <> 0
                        ) AS p
                        WHERE DATEPART(SECOND, p.PostedWall) >= 30
                           OR EXISTS (
                                SELECT 1
                                    FROM ERCOT.arm.LoadForecastWeatherZone AS o
                                    WHERE o.PostedWall >= DATEADD(SECOND, -30 - DATEPART(SECOND, p.PostedWall), p.PostedWall)
                                      AND o.PostedWall < p.PostedWall
                                      AND o.PostedRepeatFlag = p.PostedRepeatFlag
                              )
                           OR EXISTS (
                                SELECT 1
                                    FROM ERCOT.arm.LoadForecastWeatherZone AS o
                                    WHERE o.PostedWall > p.PostedWall
                                      AND o.PostedWall < DATEADD(SECOND, 30 - DATEPART(SECOND, p.PostedWall), p.PostedWall)
                                      AND o.PostedRepeatFlag = p.PostedRepeatFlag
                              )
                ))
                BEGIN
                    SET @ErrNo = ISNULL(@ErrNo, 51721);
                    SET @Errors = LEFT(CONCAT(@Errors, N' ', @TableName, N': an arm PostedWall has seconds >= 30 or shares its minute with another posting (SMALLDATETIME cannot hold it); the part stopped before that batch.'), 2000);
                    BREAK;
                END

            DROP TABLE IF EXISTS #s_lfwz;

            SELECT CAST(v.PostedDateTime AS SMALLDATETIME) AS PostedDateTime,
                   CAST(v.PostedRepeatFlag AS BIT) AS PostedRepeatFlag,
                   CAST(v.DeliveryDate AS DATE) AS DeliveryDate,
                   CAST(v.HourEnding AS TINYINT) AS HourEnding,
                   CAST(v.Coast AS FLOAT) AS Coast,
                   CAST(v.East AS FLOAT) AS East,
                   CAST(v.FarWest AS FLOAT) AS FarWest,
                   CAST(v.North AS FLOAT) AS North,
                   CAST(v.NorthCentral AS FLOAT) AS NorthCentral,
                   CAST(v.SouthCentral AS FLOAT) AS SouthCentral,
                   CAST(v.Southern AS FLOAT) AS Southern,
                   CAST(v.West AS FLOAT) AS West,
                   CAST(v.SystemTotal AS FLOAT) AS SystemTotal,
                   v.Model,
                   CAST(v.InUseFlag AS BIT) AS InUseFlag,
                   CAST(v.DSTFlag AS BIT) AS DSTFlag,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_lfwz
                FROM ERCOT.arm.vw_Mako_LfWeatherZone AS v
                WHERE v.ModifiedAtUtc >= @bMin
                  AND v.ModifiedAtUtc <= @bMax
                  AND EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Stamp = v.ModifiedAtUtc
                              AND b.Scope = CONVERT(DATETIME2(3), v.PostedDateTime)
                      );

            SELECT @sdMin = MIN(s.PostedDateTime),
                   @sdMax = MAX(s.PostedDateTime)
                FROM #s_lfwz AS s;

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.Coast, s.East, s.FarWest, s.North, s.NorthCentral, s.SouthCentral, s.Southern, s.West, s.SystemTotal, s.InUseFlag
                                             EXCEPT
                                             SELECT d.Coast, d.East, d.FarWest, d.North, d.NorthCentral, d.SouthCentral, d.Southern, d.West, d.SystemTotal, d.InUseFlag) THEN 'R'
                            END
                FROM #s_lfwz AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM ercot.LF_By_Model_Weather_Zone AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.PostedDateTime >= @sdMin
                              AND t.PostedDateTime <= @sdMax
                    ) AS d
                        ON  d.PostedDateTime = s.PostedDateTime
                        AND d.PostedRepeatFlag = s.PostedRepeatFlag
                        AND d.DeliveryDate = s.DeliveryDate
                        AND d.HourEnding = s.HourEnding
                        AND d.Model = s.Model
                        AND d.DSTFlag = s.DSTFlag
                OPTION (RECOMPILE);

            INSERT INTO ercot.LF_By_Model_Weather_Zone_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM ercot.LF_By_Model_Weather_Zone AS d
                        JOIN #s_lfwz AS s
                            ON  d.PostedDateTime = s.PostedDateTime
                            AND d.PostedRepeatFlag = s.PostedRepeatFlag
                            AND d.DeliveryDate = s.DeliveryDate
                            AND d.HourEnding = s.HourEnding
                            AND d.Model = s.Model
                            AND d.DSTFlag = s.DSTFlag
                    WHERE d.PostedDateTime >= @sdMin
                      AND d.PostedDateTime <= @sdMax
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM ercot.LF_By_Model_Weather_Zone AS t
                    WHERE t.PostedDateTime >= @sdMin
                      AND t.PostedDateTime <= @sdMax
                      AND t.PostedDateTime IN (
                            SELECT s.PostedDateTime
                                FROM #s_lfwz AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_lfwz AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.PostedDateTime = src.PostedDateTime
                AND dst.PostedRepeatFlag = src.PostedRepeatFlag
                AND dst.DeliveryDate = src.DeliveryDate
                AND dst.HourEnding = src.HourEnding
                AND dst.Model = src.Model
                AND dst.DSTFlag = src.DSTFlag
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.Coast = src.Coast,
                    dst.East = src.East,
                    dst.FarWest = src.FarWest,
                    dst.North = src.North,
                    dst.NorthCentral = src.NorthCentral,
                    dst.SouthCentral = src.SouthCentral,
                    dst.Southern = src.Southern,
                    dst.West = src.West,
                    dst.SystemTotal = src.SystemTotal,
                    dst.InUseFlag = src.InUseFlag,
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding,
                        Coast, East, FarWest, North, NorthCentral, SouthCentral, Southern, West, SystemTotal, Model, InUseFlag, DSTFlag,
                        PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.PostedDateTime, src.DeliveryDate, src.HourEnding,
                        src.Coast, src.East, src.FarWest, src.North, src.NorthCentral, src.SouthCentral, src.Southern, src.West, src.SystemTotal, src.Model, src.InUseFlag, src.DSTFlag,
                        src.PostedRepeatFlag, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 8: WPP -> ercot.WPP_Hourly_Actual_Forecast_Geo. Key = the PK (PostedDateTime,
    -- PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag) (EH3b). Scope PostedDateTime (DATETIME:
    -- exact for whole-second postings).
    -- =================================================================================
    SET @Part = N'Wpp';
    SET @TableName = 'ercot.WPP_Hourly_Actual_Forecast_Geo';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM ERCOT.arm.vw_Mako_Wpp AS v;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                FROM ERCOT.arm.vw_Mako_Wpp AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @upTo
                                ORDER BY v.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.PostedDateTime), COUNT_BIG(*)
                            FROM ERCOT.arm.vw_Mako_Wpp AS v
                            WHERE v.ModifiedAtUtc >= @wFrom
                              AND v.ModifiedAtUtc <= @wTo
                            GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.PostedDateTime);

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            DROP TABLE IF EXISTS #s_wpp;

            SELECT CAST(v.PostedDateTime AS DATETIME) AS PostedDateTime,
                   CAST(v.PostedRepeatFlag AS BIT) AS PostedRepeatFlag,
                   CAST(v.DeliveryDate AS DATE) AS DeliveryDate,
                   CAST(v.HourEnding AS TINYINT) AS HourEnding,
                   CAST(v.GenSystemWide AS FLOAT) AS GenSystemWide,
                   CAST(v.COPHSLSystemWide AS FLOAT) AS COPHSLSystemWide,
                   CAST(v.STWPFSystemWide AS FLOAT) AS STWPFSystemWide,
                   CAST(v.WGRPPSystemWide AS FLOAT) AS WGRPPSystemWide,
                   CAST(v.GenPanhandle AS FLOAT) AS GenPanhandle,
                   CAST(v.COPHSLPanhandle AS FLOAT) AS COPHSLPanhandle,
                   CAST(v.STWPFPanhandle AS FLOAT) AS STWPFPanhandle,
                   CAST(v.WGRPPPanhandle AS FLOAT) AS WGRPPPanhandle,
                   CAST(v.GenCoastal AS FLOAT) AS GenCoastal,
                   CAST(v.COPHSLCoastal AS FLOAT) AS COPHSLCoastal,
                   CAST(v.STWPFCoastal AS FLOAT) AS STWPFCoastal,
                   CAST(v.WGRPPCoastal AS FLOAT) AS WGRPPCoastal,
                   CAST(v.GenSouth AS FLOAT) AS GenSouth,
                   CAST(v.COPHSLSouth AS FLOAT) AS COPHSLSouth,
                   CAST(v.STWPFSouth AS FLOAT) AS STWPFSouth,
                   CAST(v.WGRPPSouth AS FLOAT) AS WGRPPSouth,
                   CAST(v.GenWest AS FLOAT) AS GenWest,
                   CAST(v.COPHSLWest AS FLOAT) AS COPHSLWest,
                   CAST(v.STWPFWest AS FLOAT) AS STWPFWest,
                   CAST(v.WGRPPWest AS FLOAT) AS WGRPPWest,
                   CAST(v.GenNorth AS FLOAT) AS GenNorth,
                   CAST(v.COPHSLNorth AS FLOAT) AS COPHSLNorth,
                   CAST(v.STWPFNorth AS FLOAT) AS STWPFNorth,
                   CAST(v.WGRPPNorth AS FLOAT) AS WGRPPNorth,
                   CAST(v.HSLSystemWide AS FLOAT) AS HSLSystemWide,
                   CAST(v.DSTFlag AS BIT) AS DSTFlag,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_wpp
                FROM ERCOT.arm.vw_Mako_Wpp AS v
                WHERE v.ModifiedAtUtc >= @bMin
                  AND v.ModifiedAtUtc <= @bMax
                  AND EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Stamp = v.ModifiedAtUtc
                              AND b.Scope = CONVERT(DATETIME2(3), v.PostedDateTime)
                      );

            SELECT @dtMin = MIN(s.PostedDateTime),
                   @dtMax = MAX(s.PostedDateTime)
                FROM #s_wpp AS s;

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.GenSystemWide, s.COPHSLSystemWide, s.STWPFSystemWide, s.WGRPPSystemWide, s.GenPanhandle, s.COPHSLPanhandle,
                                                    s.STWPFPanhandle, s.WGRPPPanhandle, s.GenCoastal, s.COPHSLCoastal, s.STWPFCoastal, s.WGRPPCoastal, s.GenSouth,
                                                    s.COPHSLSouth, s.STWPFSouth, s.WGRPPSouth, s.GenWest, s.COPHSLWest, s.STWPFWest, s.WGRPPWest, s.GenNorth,
                                                    s.COPHSLNorth, s.STWPFNorth, s.WGRPPNorth, s.HSLSystemWide
                                             EXCEPT
                                             SELECT d.GenSystemWide, d.COPHSLSystemWide, d.STWPFSystemWide, d.WGRPPSystemWide, d.GenPanhandle, d.COPHSLPanhandle,
                                                    d.STWPFPanhandle, d.WGRPPPanhandle, d.GenCoastal, d.COPHSLCoastal, d.STWPFCoastal, d.WGRPPCoastal, d.GenSouth,
                                                    d.COPHSLSouth, d.STWPFSouth, d.WGRPPSouth, d.GenWest, d.COPHSLWest, d.STWPFWest, d.WGRPPWest, d.GenNorth,
                                                    d.COPHSLNorth, d.STWPFNorth, d.WGRPPNorth, d.HSLSystemWide) THEN 'R'
                            END
                FROM #s_wpp AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM ercot.WPP_Hourly_Actual_Forecast_Geo AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.PostedDateTime >= @dtMin
                              AND t.PostedDateTime <= @dtMax
                    ) AS d
                        ON  d.PostedDateTime = s.PostedDateTime
                        AND d.PostedRepeatFlag = s.PostedRepeatFlag
                        AND d.DeliveryDate = s.DeliveryDate
                        AND d.HourEnding = s.HourEnding
                        AND d.DSTFlag = s.DSTFlag
                OPTION (RECOMPILE);

            INSERT INTO ercot.WPP_Hourly_Actual_Forecast_Geo_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM ercot.WPP_Hourly_Actual_Forecast_Geo AS d
                        JOIN #s_wpp AS s
                            ON  d.PostedDateTime = s.PostedDateTime
                            AND d.PostedRepeatFlag = s.PostedRepeatFlag
                            AND d.DeliveryDate = s.DeliveryDate
                            AND d.HourEnding = s.HourEnding
                            AND d.DSTFlag = s.DSTFlag
                    WHERE d.PostedDateTime >= @dtMin
                      AND d.PostedDateTime <= @dtMax
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM ercot.WPP_Hourly_Actual_Forecast_Geo AS t
                    WHERE t.PostedDateTime >= @dtMin
                      AND t.PostedDateTime <= @dtMax
                      AND t.PostedDateTime IN (
                            SELECT s.PostedDateTime
                                FROM #s_wpp AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_wpp AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.PostedDateTime = src.PostedDateTime
                AND dst.PostedRepeatFlag = src.PostedRepeatFlag
                AND dst.DeliveryDate = src.DeliveryDate
                AND dst.HourEnding = src.HourEnding
                AND dst.DSTFlag = src.DSTFlag
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.GenSystemWide = src.GenSystemWide,
                    dst.COPHSLSystemWide = src.COPHSLSystemWide,
                    dst.STWPFSystemWide = src.STWPFSystemWide,
                    dst.WGRPPSystemWide = src.WGRPPSystemWide,
                    dst.GenPanhandle = src.GenPanhandle,
                    dst.COPHSLPanhandle = src.COPHSLPanhandle,
                    dst.STWPFPanhandle = src.STWPFPanhandle,
                    dst.WGRPPPanhandle = src.WGRPPPanhandle,
                    dst.GenCoastal = src.GenCoastal,
                    dst.COPHSLCoastal = src.COPHSLCoastal,
                    dst.STWPFCoastal = src.STWPFCoastal,
                    dst.WGRPPCoastal = src.WGRPPCoastal,
                    dst.GenSouth = src.GenSouth,
                    dst.COPHSLSouth = src.COPHSLSouth,
                    dst.STWPFSouth = src.STWPFSouth,
                    dst.WGRPPSouth = src.WGRPPSouth,
                    dst.GenWest = src.GenWest,
                    dst.COPHSLWest = src.COPHSLWest,
                    dst.STWPFWest = src.STWPFWest,
                    dst.WGRPPWest = src.WGRPPWest,
                    dst.GenNorth = src.GenNorth,
                    dst.COPHSLNorth = src.COPHSLNorth,
                    dst.STWPFNorth = src.STWPFNorth,
                    dst.WGRPPNorth = src.WGRPPNorth,
                    dst.HSLSystemWide = src.HSLSystemWide,
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding,
                        GenSystemWide, COPHSLSystemWide, STWPFSystemWide, WGRPPSystemWide, GenPanhandle, COPHSLPanhandle, STWPFPanhandle, WGRPPPanhandle,
                        GenCoastal, COPHSLCoastal, STWPFCoastal, WGRPPCoastal, GenSouth, COPHSLSouth, STWPFSouth, WGRPPSouth,
                        GenWest, COPHSLWest, STWPFWest, WGRPPWest, GenNorth, COPHSLNorth, STWPFNorth, WGRPPNorth, HSLSystemWide, DSTFlag,
                        PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.PostedDateTime, src.DeliveryDate, src.HourEnding,
                        src.GenSystemWide, src.COPHSLSystemWide, src.STWPFSystemWide, src.WGRPPSystemWide, src.GenPanhandle, src.COPHSLPanhandle, src.STWPFPanhandle, src.WGRPPPanhandle,
                        src.GenCoastal, src.COPHSLCoastal, src.STWPFCoastal, src.WGRPPCoastal, src.GenSouth, src.COPHSLSouth, src.STWPFSouth, src.WGRPPSouth,
                        src.GenWest, src.COPHSLWest, src.STWPFWest, src.WGRPPWest, src.GenNorth, src.COPHSLNorth, src.STWPFNorth, src.WGRPPNorth, src.HSLSystemWide, src.DSTFlag,
                        src.PostedRepeatFlag, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 9: solar -> ercot.SPP_Hourly_Actual_Forecast_Geo. Key = the PK (as WPP). Scope
    -- PostedDateTime.
    -- =================================================================================
    SET @Part = N'SppGeo';
    SET @TableName = 'ercot.SPP_Hourly_Actual_Forecast_Geo';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM ERCOT.arm.vw_Mako_SppGeo AS v;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                FROM ERCOT.arm.vw_Mako_SppGeo AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @upTo
                                ORDER BY v.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.PostedDateTime), COUNT_BIG(*)
                            FROM ERCOT.arm.vw_Mako_SppGeo AS v
                            WHERE v.ModifiedAtUtc >= @wFrom
                              AND v.ModifiedAtUtc <= @wTo
                            GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.PostedDateTime);

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            DROP TABLE IF EXISTS #s_sol;

            SELECT CAST(v.PostedDateTime AS DATETIME) AS PostedDateTime,
                   CAST(v.PostedRepeatFlag AS BIT) AS PostedRepeatFlag,
                   CAST(v.DeliveryDate AS DATE) AS DeliveryDate,
                   CAST(v.HourEnding AS TINYINT) AS HourEnding,
                   CAST(v.GenSystemWide AS FLOAT) AS GenSystemWide,
                   CAST(v.COPHSLSystemWide AS FLOAT) AS COPHSLSystemWide,
                   CAST(v.STPPFSystemWide AS FLOAT) AS STPPFSystemWide,
                   CAST(v.PVGRPPSystemWide AS FLOAT) AS PVGRPPSystemWide,
                   CAST(v.GenCenterWest AS FLOAT) AS GenCenterWest,
                   CAST(v.COPHSLCenterWest AS FLOAT) AS COPHSLCenterWest,
                   CAST(v.STPPFCenterWest AS FLOAT) AS STPPFCenterWest,
                   CAST(v.PVGRPPCenterWest AS FLOAT) AS PVGRPPCenterWest,
                   CAST(v.GenNorthWest AS FLOAT) AS GenNorthWest,
                   CAST(v.COPHSLNorthWest AS FLOAT) AS COPHSLNorthWest,
                   CAST(v.STPPFNorthWest AS FLOAT) AS STPPFNorthWest,
                   CAST(v.PVGRPPNorthWest AS FLOAT) AS PVGRPPNorthWest,
                   CAST(v.GenFarWest AS FLOAT) AS GenFarWest,
                   CAST(v.COPHSLFarWest AS FLOAT) AS COPHSLFarWest,
                   CAST(v.STPPFFarWest AS FLOAT) AS STPPFFarWest,
                   CAST(v.PVGRPPFarWest AS FLOAT) AS PVGRPPFarWest,
                   CAST(v.GenFarEast AS FLOAT) AS GenFarEast,
                   CAST(v.COPHSLFarEast AS FLOAT) AS COPHSLFarEast,
                   CAST(v.STPPFFarEast AS FLOAT) AS STPPFFarEast,
                   CAST(v.PVGRPPFarEast AS FLOAT) AS PVGRPPFarEast,
                   CAST(v.GenSouthEast AS FLOAT) AS GenSouthEast,
                   CAST(v.COPHSLSouthEast AS FLOAT) AS COPHSLSouthEast,
                   CAST(v.STPPFSouthEast AS FLOAT) AS STPPFSouthEast,
                   CAST(v.PVGRPPSouthEast AS FLOAT) AS PVGRPPSouthEast,
                   CAST(v.GenCenterEast AS FLOAT) AS GenCenterEast,
                   CAST(v.COPHSLCenterEast AS FLOAT) AS COPHSLCenterEast,
                   CAST(v.STPPFCenterEast AS FLOAT) AS STPPFCenterEast,
                   CAST(v.PVGRPPCenterEast AS FLOAT) AS PVGRPPCenterEast,
                   CAST(v.HSLSystemWide AS FLOAT) AS HSLSystemWide,
                   CAST(v.DSTFlag AS BIT) AS DSTFlag,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_sol
                FROM ERCOT.arm.vw_Mako_SppGeo AS v
                WHERE v.ModifiedAtUtc >= @bMin
                  AND v.ModifiedAtUtc <= @bMax
                  AND EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Stamp = v.ModifiedAtUtc
                              AND b.Scope = CONVERT(DATETIME2(3), v.PostedDateTime)
                      );

            SELECT @dtMin = MIN(s.PostedDateTime),
                   @dtMax = MAX(s.PostedDateTime)
                FROM #s_sol AS s;

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.GenSystemWide, s.COPHSLSystemWide, s.STPPFSystemWide, s.PVGRPPSystemWide, s.GenCenterWest, s.COPHSLCenterWest,
                                                    s.STPPFCenterWest, s.PVGRPPCenterWest, s.GenNorthWest, s.COPHSLNorthWest, s.STPPFNorthWest, s.PVGRPPNorthWest,
                                                    s.GenFarWest, s.COPHSLFarWest, s.STPPFFarWest, s.PVGRPPFarWest, s.GenFarEast, s.COPHSLFarEast, s.STPPFFarEast,
                                                    s.PVGRPPFarEast, s.GenSouthEast, s.COPHSLSouthEast, s.STPPFSouthEast, s.PVGRPPSouthEast, s.GenCenterEast,
                                                    s.COPHSLCenterEast, s.STPPFCenterEast, s.PVGRPPCenterEast, s.HSLSystemWide
                                             EXCEPT
                                             SELECT d.GenSystemWide, d.COPHSLSystemWide, d.STPPFSystemWide, d.PVGRPPSystemWide, d.GenCenterWest, d.COPHSLCenterWest,
                                                    d.STPPFCenterWest, d.PVGRPPCenterWest, d.GenNorthWest, d.COPHSLNorthWest, d.STPPFNorthWest, d.PVGRPPNorthWest,
                                                    d.GenFarWest, d.COPHSLFarWest, d.STPPFFarWest, d.PVGRPPFarWest, d.GenFarEast, d.COPHSLFarEast, d.STPPFFarEast,
                                                    d.PVGRPPFarEast, d.GenSouthEast, d.COPHSLSouthEast, d.STPPFSouthEast, d.PVGRPPSouthEast, d.GenCenterEast,
                                                    d.COPHSLCenterEast, d.STPPFCenterEast, d.PVGRPPCenterEast, d.HSLSystemWide) THEN 'R'
                            END
                FROM #s_sol AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM ercot.SPP_Hourly_Actual_Forecast_Geo AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.PostedDateTime >= @dtMin
                              AND t.PostedDateTime <= @dtMax
                    ) AS d
                        ON  d.PostedDateTime = s.PostedDateTime
                        AND d.PostedRepeatFlag = s.PostedRepeatFlag
                        AND d.DeliveryDate = s.DeliveryDate
                        AND d.HourEnding = s.HourEnding
                        AND d.DSTFlag = s.DSTFlag
                OPTION (RECOMPILE);

            INSERT INTO ercot.SPP_Hourly_Actual_Forecast_Geo_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM ercot.SPP_Hourly_Actual_Forecast_Geo AS d
                        JOIN #s_sol AS s
                            ON  d.PostedDateTime = s.PostedDateTime
                            AND d.PostedRepeatFlag = s.PostedRepeatFlag
                            AND d.DeliveryDate = s.DeliveryDate
                            AND d.HourEnding = s.HourEnding
                            AND d.DSTFlag = s.DSTFlag
                    WHERE d.PostedDateTime >= @dtMin
                      AND d.PostedDateTime <= @dtMax
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM ercot.SPP_Hourly_Actual_Forecast_Geo AS t
                    WHERE t.PostedDateTime >= @dtMin
                      AND t.PostedDateTime <= @dtMax
                      AND t.PostedDateTime IN (
                            SELECT s.PostedDateTime
                                FROM #s_sol AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_sol AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.PostedDateTime = src.PostedDateTime
                AND dst.PostedRepeatFlag = src.PostedRepeatFlag
                AND dst.DeliveryDate = src.DeliveryDate
                AND dst.HourEnding = src.HourEnding
                AND dst.DSTFlag = src.DSTFlag
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.GenSystemWide = src.GenSystemWide,
                    dst.COPHSLSystemWide = src.COPHSLSystemWide,
                    dst.STPPFSystemWide = src.STPPFSystemWide,
                    dst.PVGRPPSystemWide = src.PVGRPPSystemWide,
                    dst.GenCenterWest = src.GenCenterWest,
                    dst.COPHSLCenterWest = src.COPHSLCenterWest,
                    dst.STPPFCenterWest = src.STPPFCenterWest,
                    dst.PVGRPPCenterWest = src.PVGRPPCenterWest,
                    dst.GenNorthWest = src.GenNorthWest,
                    dst.COPHSLNorthWest = src.COPHSLNorthWest,
                    dst.STPPFNorthWest = src.STPPFNorthWest,
                    dst.PVGRPPNorthWest = src.PVGRPPNorthWest,
                    dst.GenFarWest = src.GenFarWest,
                    dst.COPHSLFarWest = src.COPHSLFarWest,
                    dst.STPPFFarWest = src.STPPFFarWest,
                    dst.PVGRPPFarWest = src.PVGRPPFarWest,
                    dst.GenFarEast = src.GenFarEast,
                    dst.COPHSLFarEast = src.COPHSLFarEast,
                    dst.STPPFFarEast = src.STPPFFarEast,
                    dst.PVGRPPFarEast = src.PVGRPPFarEast,
                    dst.GenSouthEast = src.GenSouthEast,
                    dst.COPHSLSouthEast = src.COPHSLSouthEast,
                    dst.STPPFSouthEast = src.STPPFSouthEast,
                    dst.PVGRPPSouthEast = src.PVGRPPSouthEast,
                    dst.GenCenterEast = src.GenCenterEast,
                    dst.COPHSLCenterEast = src.COPHSLCenterEast,
                    dst.STPPFCenterEast = src.STPPFCenterEast,
                    dst.PVGRPPCenterEast = src.PVGRPPCenterEast,
                    dst.HSLSystemWide = src.HSLSystemWide,
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding,
                        GenSystemWide, COPHSLSystemWide, STPPFSystemWide, PVGRPPSystemWide, GenCenterWest, COPHSLCenterWest, STPPFCenterWest, PVGRPPCenterWest,
                        GenNorthWest, COPHSLNorthWest, STPPFNorthWest, PVGRPPNorthWest, GenFarWest, COPHSLFarWest, STPPFFarWest, PVGRPPFarWest,
                        GenFarEast, COPHSLFarEast, STPPFFarEast, PVGRPPFarEast, GenSouthEast, COPHSLSouthEast, STPPFSouthEast, PVGRPPSouthEast,
                        GenCenterEast, COPHSLCenterEast, STPPFCenterEast, PVGRPPCenterEast, HSLSystemWide, DSTFlag,
                        PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.PostedDateTime, src.DeliveryDate, src.HourEnding,
                        src.GenSystemWide, src.COPHSLSystemWide, src.STPPFSystemWide, src.PVGRPPSystemWide, src.GenCenterWest, src.COPHSLCenterWest, src.STPPFCenterWest, src.PVGRPPCenterWest,
                        src.GenNorthWest, src.COPHSLNorthWest, src.STPPFNorthWest, src.PVGRPPNorthWest, src.GenFarWest, src.COPHSLFarWest, src.STPPFFarWest, src.PVGRPPFarWest,
                        src.GenFarEast, src.COPHSLFarEast, src.STPPFFarEast, src.PVGRPPFarEast, src.GenSouthEast, src.COPHSLSouthEast, src.STPPFSouthEast, src.PVGRPPSouthEast,
                        src.GenCenterEast, src.COPHSLCenterEast, src.STPPFCenterEast, src.PVGRPPCenterEast, src.HSLSystemWide, src.DSTFlag,
                        src.PostedRepeatFlag, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 10: price corrections (DAM spp / eblmp, RTM spp) -> vendor.ERCOT_Price_Corrections (EH1).
    -- Key = the PK (DeliveryDate, Endpoint, DeliveryHour, DeliveryInterval, DSTFlag, PointName,
    -- PointType, PriceCorrectionWall). Scope DeliveryDate. FLOAT prices; DLP rows only.
    -- =================================================================================
    SET @Part = N'PriceCorrection';
    SET @TableName = 'vendor.ERCOT_Price_Corrections';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM ERCOT.arm.vw_Mako_PriceCorrection AS v;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                FROM ERCOT.arm.vw_Mako_PriceCorrection AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @upTo
                                ORDER BY v.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.DeliveryDate), COUNT_BIG(*)
                            FROM ERCOT.arm.vw_Mako_PriceCorrection AS v
                            WHERE v.ModifiedAtUtc >= @wFrom
                              AND v.ModifiedAtUtc <= @wTo
                            GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.DeliveryDate);

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            DROP TABLE IF EXISTS #s_pc;

            SELECT v.Endpoint,
                   CAST(v.DeliveryDate AS DATE) AS DeliveryDate,
                   CAST(v.DeliveryHour AS TINYINT) AS DeliveryHour,
                   CAST(v.DeliveryInterval AS TINYINT) AS DeliveryInterval,
                   CAST(v.DSTFlag AS BIT) AS DSTFlag,
                   v.PointName,
                   v.PointType,
                   CAST(v.PriceCorrectionWall AS DATETIME2(0)) AS PriceCorrectionWall,
                   CAST(v.PriceOriginal AS FLOAT) AS PriceOriginal,
                   CAST(v.PriceCorrected AS FLOAT) AS PriceCorrected,
                   CAST(v.PriceCorrectionAt AS DATETIMEOFFSET(0)) AS PriceCorrectionAt,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_pc
                FROM ERCOT.arm.vw_Mako_PriceCorrection AS v
                WHERE v.ModifiedAtUtc >= @bMin
                  AND v.ModifiedAtUtc <= @bMax
                  AND EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Stamp = v.ModifiedAtUtc
                              AND b.Scope = CONVERT(DATETIME2(3), v.DeliveryDate)
                      );

            SELECT @dMin = MIN(s.DeliveryDate),
                   @dMax = MAX(s.DeliveryDate)
                FROM #s_pc AS s;

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.PriceOriginal, s.PriceCorrected, s.PriceCorrectionAt
                                             EXCEPT
                                             SELECT d.PriceOriginal, d.PriceCorrected, d.PriceCorrectionAt) THEN 'R'
                            END
                FROM #s_pc AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM vendor.ERCOT_Price_Corrections AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.DeliveryDate >= @dMin
                              AND t.DeliveryDate <= @dMax
                    ) AS d
                        ON  d.DeliveryDate = s.DeliveryDate
                        AND d.Endpoint = s.Endpoint
                        AND d.DeliveryHour = s.DeliveryHour
                        AND d.DeliveryInterval = s.DeliveryInterval
                        AND d.DSTFlag = s.DSTFlag
                        AND d.PointName = s.PointName
                        AND d.PointType = s.PointType
                        AND d.PriceCorrectionWall = s.PriceCorrectionWall
                OPTION (RECOMPILE);

            INSERT INTO vendor.ERCOT_Price_Corrections_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM vendor.ERCOT_Price_Corrections AS d
                        JOIN #s_pc AS s
                            ON  d.DeliveryDate = s.DeliveryDate
                            AND d.Endpoint = s.Endpoint
                            AND d.DeliveryHour = s.DeliveryHour
                            AND d.DeliveryInterval = s.DeliveryInterval
                            AND d.DSTFlag = s.DSTFlag
                            AND d.PointName = s.PointName
                            AND d.PointType = s.PointType
                            AND d.PriceCorrectionWall = s.PriceCorrectionWall
                    WHERE d.DeliveryDate >= @dMin
                      AND d.DeliveryDate <= @dMax
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM vendor.ERCOT_Price_Corrections AS t
                    WHERE t.DeliveryDate >= @dMin
                      AND t.DeliveryDate <= @dMax
                      AND t.DeliveryDate IN (
                            SELECT s.DeliveryDate
                                FROM #s_pc AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_pc AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.DeliveryDate = src.DeliveryDate
                AND dst.Endpoint = src.Endpoint
                AND dst.DeliveryHour = src.DeliveryHour
                AND dst.DeliveryInterval = src.DeliveryInterval
                AND dst.DSTFlag = src.DSTFlag
                AND dst.PointName = src.PointName
                AND dst.PointType = src.PointType
                AND dst.PriceCorrectionWall = src.PriceCorrectionWall
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.PriceOriginal = src.PriceOriginal,
                    dst.PriceCorrected = src.PriceCorrected,
                    dst.PriceCorrectionAt = src.PriceCorrectionAt,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (Endpoint, DeliveryDate, DeliveryHour, DeliveryInterval, DSTFlag, PointName, PointType, PriceCorrectionWall,
                        PriceOriginal, PriceCorrected, PriceCorrectionAt, dlp_last_update, update_timestamp, IsDLP)
                VALUES (src.Endpoint, src.DeliveryDate, src.DeliveryHour, src.DeliveryInterval, src.DSTFlag, src.PointName, src.PointType, src.PriceCorrectionWall,
                        src.PriceOriginal, src.PriceCorrected, src.PriceCorrectionAt, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 11: SCED price corrections (RTM splmp) -> vendor.ERCOT_SCED_Price_Corrections (EH1). Key =
    -- the PK (ScedTimestamp, RepeatHourFlag, SettlementPoint, PriceCorrectionWall). Scope ScedTimestamp.
    -- =================================================================================
    SET @Part = N'ScedPriceCorrection';
    SET @TableName = 'vendor.ERCOT_SCED_Price_Corrections';
    SET @lo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
        FROM DLP.MergeCursor AS c
        WHERE c.ProcName = @ProcName
          AND c.PartName = @Part;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM ERCOT.arm.vw_Mako_ScedPriceCorrection AS v;

    SET @wFrom = @lo;
    SET @NeedWindow = 1;
    SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            IF (@NeedWindow = 1)
                BEGIN
                    SET @wTo = NULL;

                    SELECT @wTo = MAX(t.ModifiedAtUtc)
                        FROM (
                            SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                FROM ERCOT.arm.vw_Mako_ScedPriceCorrection AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @upTo
                                ORDER BY v.ModifiedAtUtc
                        ) AS t;

                    IF (@wTo IS NULL)
                        BEGIN
                            SET @PartDone = 1;
                            BREAK;
                        END

                    TRUNCATE TABLE #ss;

                    INSERT INTO #ss (Stamp, Scope, N)
                        SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.ScedTimestamp), COUNT_BIG(*)
                            FROM ERCOT.arm.vw_Mako_ScedPriceCorrection AS v
                            WHERE v.ModifiedAtUtc >= @wFrom
                              AND v.ModifiedAtUtc <= @wTo
                            GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.ScedTimestamp);

                    SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                    SET @cStamp = '0001-01-01';
                    SET @cScope = '0001-01-01';
                    SET @NeedWindow = 0;
                END

            TRUNCATE TABLE #bp;

            INSERT INTO #bp (Stamp, Scope, N)
                SELECT x.Stamp, x.Scope, x.N
                    FROM (
                        SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                               SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                            FROM #ss AS s
                            WHERE s.Stamp > @cStamp
                               OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                            ORDER BY s.Stamp, s.Scope
                    ) AS x
                    WHERE x.RunN <= @BatchRows
                       OR x.RunN = x.N;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @NeedWindow = 1;
                    CONTINUE;
                END

            SELECT @bMin = MIN(b.Stamp),
                   @bMax = MAX(b.Stamp)
                FROM #bp AS b;

            SELECT TOP (1) @nStamp = b.Stamp,
                           @nScope = b.Scope
                FROM #bp AS b
                ORDER BY b.Stamp DESC, b.Scope DESC;

            DROP TABLE IF EXISTS #s_spc;

            SELECT CAST(v.ScedTimestamp AS DATETIME2(0)) AS ScedTimestamp,
                   CAST(v.RepeatHourFlag AS BIT) AS RepeatHourFlag,
                   v.SettlementPoint,
                   CAST(v.PriceCorrectionWall AS DATETIME2(0)) AS PriceCorrectionWall,
                   CAST(v.LmpOriginal AS FLOAT) AS LmpOriginal,
                   CAST(v.LmpCorrected AS FLOAT) AS LmpCorrected,
                   CAST(v.PriceCorrectionAt AS DATETIMEOFFSET(0)) AS PriceCorrectionAt,
                   v.ModifiedAtUtc,
                   CAST(v.IsDeleted AS BIT) AS IsDeleted,
                   CAST(NULL AS CHAR(1)) AS Act
                INTO #s_spc
                FROM ERCOT.arm.vw_Mako_ScedPriceCorrection AS v
                WHERE v.ModifiedAtUtc >= @bMin
                  AND v.ModifiedAtUtc <= @bMax
                  AND EXISTS (
                        SELECT 1
                            FROM #bp AS b
                            WHERE b.Stamp = v.ModifiedAtUtc
                              AND b.Scope = CONVERT(DATETIME2(3), v.ScedTimestamp)
                      );

            SELECT @d2Min = MIN(s.ScedTimestamp),
                   @d2Max = MAX(s.ScedTimestamp)
                FROM #s_spc AS s;

            SET @now = CURRENT_TIMESTAMP;
            SET @nowUtc = SYSUTCDATETIME();
            DELETE FROM @MergeResults;

            BEGIN TRANSACTION;

            UPDATE s
                SET s.Act = CASE
                                WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                WHEN s.IsDeleted = 1 THEN 'D'
                                WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                WHEN EXISTS (SELECT s.LmpOriginal, s.LmpCorrected, s.PriceCorrectionAt
                                             EXCEPT
                                             SELECT d.LmpOriginal, d.LmpCorrected, d.PriceCorrectionAt) THEN 'R'
                            END
                FROM #s_spc AS s
                    LEFT JOIN (
                        SELECT t.*
                            FROM vendor.ERCOT_SCED_Price_Corrections AS t WITH (UPDLOCK, HOLDLOCK)
                            WHERE t.ScedTimestamp >= @d2Min
                              AND t.ScedTimestamp <= @d2Max
                    ) AS d
                        ON  d.ScedTimestamp = s.ScedTimestamp
                        AND d.RepeatHourFlag = s.RepeatHourFlag
                        AND d.SettlementPoint = s.SettlementPoint
                        AND d.PriceCorrectionWall = s.PriceCorrectionWall
                OPTION (RECOMPILE);

            INSERT INTO vendor.ERCOT_SCED_Price_Corrections_Archive
                SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                    FROM vendor.ERCOT_SCED_Price_Corrections AS d
                        JOIN #s_spc AS s
                            ON  d.ScedTimestamp = s.ScedTimestamp
                            AND d.RepeatHourFlag = s.RepeatHourFlag
                            AND d.SettlementPoint = s.SettlementPoint
                            AND d.PriceCorrectionWall = s.PriceCorrectionWall
                    WHERE d.ScedTimestamp >= @d2Min
                      AND d.ScedTimestamp <= @d2Max
                      AND s.Act IN ('D', 'R')
                    OPTION (RECOMPILE);

            WITH dst AS (
                SELECT t.*
                    FROM vendor.ERCOT_SCED_Price_Corrections AS t
                    WHERE t.ScedTimestamp >= @d2Min
                      AND t.ScedTimestamp <= @d2Max
                      AND t.ScedTimestamp IN (
                            SELECT s.ScedTimestamp
                                FROM #s_spc AS s
                          )
            )
            MERGE INTO dst
            USING (
                SELECT s.*
                    FROM #s_spc AS s
                    WHERE s.Act IS NOT NULL
            ) AS src
                ON  dst.ScedTimestamp = src.ScedTimestamp
                AND dst.RepeatHourFlag = src.RepeatHourFlag
                AND dst.SettlementPoint = src.SettlementPoint
                AND dst.PriceCorrectionWall = src.PriceCorrectionWall
            WHEN MATCHED AND src.Act = 'D' THEN
                DELETE
            WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                UPDATE SET
                    dst.LmpOriginal = src.LmpOriginal,
                    dst.LmpCorrected = src.LmpCorrected,
                    dst.PriceCorrectionAt = src.PriceCorrectionAt,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                INSERT (ScedTimestamp, RepeatHourFlag, SettlementPoint, PriceCorrectionWall, LmpOriginal, LmpCorrected, PriceCorrectionAt,
                        dlp_last_update, update_timestamp, IsDLP)
                VALUES (src.ScedTimestamp, src.RepeatHourFlag, src.SettlementPoint, src.PriceCorrectionWall, src.LmpOriginal, src.LmpCorrected, src.PriceCorrectionAt,
                        src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            OPTION (RECOMPILE);

            UPDATE DLP.MergeCursor
                SET CursorStampUtc = @nStamp,
                    CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                    UpdatedAtUtc = @nowUtc
                WHERE ProcName = @ProcName
                  AND PartName = @Part;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                        VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                END

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @cStamp = @nStamp;
            SET @cScope = @nScope;
            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    EXEC sp_releaseapplock @Resource = N'DLP.merge_ercot', @LockOwner = 'Session';

    IF (@Pending = 0 AND @ErrNo IS NULL)
        BEGIN
            SET @CaughtUp = 1;
            PRINT CONCAT('DLP.merge_ercot: caught up (', @Batches, ' batch(es)).');
        END
    ELSE IF (@ErrNo IS NULL)
        BEGIN
            SET @CaughtUp = 0;
            PRINT CONCAT('DLP.merge_ercot: NOT caught up - the ', @MaxSeconds, ' s budget ran out after ', @Batches,
                         ' batch(es). The next run resumes from DLP.MergeCursor.');
        END

    END TRY
    BEGIN CATCH
        -- Roll back first (with XACT_ABORT ON the transaction is doomed), release the lock, re-raise:
        -- the chain logs it as this step's failure.
        IF (XACT_STATE() <> 0)
            BEGIN
                ROLLBACK TRANSACTION;
            END

        IF (APPLOCK_MODE('public', N'DLP.merge_ercot', 'Session') <> 'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_ercot', @LockOwner = 'Session';
            END;

        THROW;
    END CATCH

    -- A guard stopped a part (51720 / 51721 / 51722): the other parts ran; nothing of the refused batch was written.
    IF (@ErrNo IS NOT NULL)
        BEGIN
            SET @Errors = CONCAT(N'DLP.merge_ercot:', @Errors);
            THROW @ErrNo, @Errors, 1;
        END
END;
GO

-- -------------------------------------------------------------------------------------
-- Verify, grant post-check, markers, COMMIT.
-- -------------------------------------------------------------------------------------
SET XACT_ABORT ON;

DECLARE @Msg           NVARCHAR(2048),
        @MissingGrants NVARCHAR(MAX),
        @Marker        SQL_VARIANT,
        @RunStarted    DATETIME;

BEGIN TRY
    IF (@@TRANCOUNT <> 1)
        BEGIN
            THROW 51738, N'EH6 merge_ercot: the transaction is not open (an earlier batch failed).', 1;
        END

    IF (OBJECT_ID(N'tempdb..#ErcotGrants') IS NULL OR OBJECT_ID(N'tempdb..#EH6Run') IS NULL)
        BEGIN
            THROW 51738, N'EH6 merge_ercot: #ErcotGrants or #EH6Run is missing (the script was run in pieces); rolling back.', 1;
        END

    SELECT @RunStarted = r.StartedAt
        FROM #EH6Run AS r;

    -- DLP.merge_ercot was re-created by THIS run (a failed CREATE OR ALTER on a re-run must not pass on the
    -- previous body). DLP.MergeCursor is created only when absent, so it only has to exist.
    IF (OBJECT_ID(N'DLP.MergeCursor', N'U') IS NULL
        OR NOT EXISTS (
                SELECT 1
                    FROM sys.sql_modules AS m
                        JOIN sys.objects AS o
                            ON o.object_id = m.object_id
                    WHERE m.object_id = OBJECT_ID(N'DLP.merge_ercot')
                      AND m.definition LIKE N'%DLP_ERCOT_EH6%'
                      AND m.uses_quoted_identifier = 1
                      AND m.uses_ansi_nulls = 1
                      AND o.modify_date >= @RunStarted
            ))
        BEGIN
            THROW 51738, N'EH6 merge_ercot: DLP.MergeCursor is missing or DLP.merge_ercot was not re-created by this run (its CREATE failed); rolling back.', 1;
        END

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
            SET @Msg = CONCAT(N'EH6 merge_ercot GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). Rolling back.');
            THROW 51729, @Msg, 1;
        END

    SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'ERCOT EH6 applied ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

    IF (EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(N'DLP.MergeCursor')
                  AND ep.minor_id = 0
                  AND ep.name = N'DLP_ERCOT_EH6'
        ))
        BEGIN
            EXEC sp_updateextendedproperty @name = N'DLP_ERCOT_EH6', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'DLP', @level1type = N'TABLE', @level1name = N'MergeCursor';
        END
    ELSE
        BEGIN
            EXEC sp_addextendedproperty @name = N'DLP_ERCOT_EH6', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'DLP', @level1type = N'TABLE', @level1name = N'MergeCursor';
        END

    IF (EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(N'DLP.merge_ercot')
                  AND ep.minor_id = 0
                  AND ep.name = N'DLP_ERCOT_EH6'
        ))
        BEGIN
            EXEC sp_updateextendedproperty @name = N'DLP_ERCOT_EH6', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'DLP', @level1type = N'PROCEDURE', @level1name = N'merge_ercot';
        END
    ELSE
        BEGIN
            EXEC sp_addextendedproperty @name = N'DLP_ERCOT_EH6', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'DLP', @level1type = N'PROCEDURE', @level1name = N'merge_ercot';
        END

    COMMIT TRANSACTION;

    PRINT N'EH6 merge_ercot done: DLP.MergeCursor and DLP.merge_ercot in place; grants intact; marker DLP_ERCOT_EH6 set. Next: the SCED and DAM LMP merge scripts, then EH7.';
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'EH6 merge_ercot FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH
GO

SET NOEXEC OFF;
GO
