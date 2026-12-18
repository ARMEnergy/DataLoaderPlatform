USE [Mako];
GO

-- =====================================================================================
-- SH3 - Mako: vendor.Operations_Forecast indexes and the 12 views (SoCalGas design §9.3, §9.6,
-- §9.9, §9.10 SH3; facts §13a items 1, 4). SHARED: run once, by whichever module cuts over first
-- (marker DLP_OF_SH3).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only. Quiet window, 00:15-04:15
--                  Central: the index builds are OFFLINE on Standard Edition and each blocks the
--                  legacy writer for its duration.
-- ORDER            SoCalGas / PGE §10 step 6: after SH2 (refuses without DLP_OF_SH2). Then the
--                  module merges (SC-H2 / PG-H2), which name these indexes and columns.
-- WHAT IT CHANGES
--   Part 0  Read-only pre-checks; the 12 views' columns and the grants are captured.
--   Part 1  Indexes, each its own statement, creation-guarded:
--             IX_Operations_Forecast_SourceConduit (SourceId, dlp_last_update) - each merge's
--               watermark over its own SourceIds is one seek (§9.3 item 5);
--             IX_Operations_Forecast_Scope (SourceId, IsDLP, ReportDate, VintageAt) - the
--               legacy-overlap floors and the scope filters (§9.6);
--             UX_Operations_Forecast_DLP UNIQUE (SourceId, ReportDate, VintageAt, GroupId,
--               CategoryId, OperationId, CategoryDate) WHERE IsDLP = 1 - the uniqueness guard for
--               merge-written rows (§9.6). Filtered: every writer needs QUOTED_IDENTIFIER and
--               ANSI_NULLS ON - the generic proc (SH1) and both merges are created with them.
--   Part 2  ONE transaction holding a shared lock on vendor.Operations_Forecast (no row can arrive
--           between the counts): count every view, CREATE OR ALTER all 12 (definitions below;
--           permissions kept), count again - each count must be unchanged - check the columns
--           (the original ones keep name, order and type; VintageAt is appended as the last column
--           of the seven views that gain it), check the grants, set marker DLP_OF_SH3, COMMIT.
--           All 12 views: the vendor.API_Info_Log join is REMOVED; ReportDate / ReportHour come
--           from the table (SH2 made them equal to the old parse on every row, §13a item 4).
--             v_Operations_Forecast                API_Param rebuilt from ReportDate, ReportHour and
--                                                  the source's ParamStyle / ParamHasHour (byte for
--                                                  byte); VintageAt appended
--             v_..._SoCalGas_DailyOperations       EstimateDate = ReportDate; nothing else
--             v_..._SoCalGas_DailyOperations_Hourly EstimateDate = ReportDate; VintageAt appended AND
--                                                  part of the pivot's grouping (two versions in one
--                                                  Central hour are two rows, never averaged, SC2)
--             v_..._SoCalGas_MaintenanceImpact     VintageAt appended
--             v_..._PGE_* (4)                      VintageAt appended
--             v_..._PGE_*_OLD (4)                  the join removed only (dead sources 2/3, PG10)
-- If a part refuses, it raises an error, rolls back and sets NOEXEC ON.
--
-- REVERT  2026-12-16_MakoOperationsForecastShared3_IndexesViews_Revert.sql restores all 12 views
--         verbatim from the 2026-12-16 capture and removes the marker. ⚠ The restored views INNER
--         JOIN vendor.API_Info_Log, so they hide every merge-written row (API_Log_Id NULL): revert
--         only before a merge has written (the revert refuses otherwise). The indexes stay
--         (harmless to the legacy; drop them by hand if ever needed).
-- =====================================================================================

SET NOCOUNT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 0. Pre-checks - READ-ONLY.
-- -------------------------------------------------------------------------------------
DROP TABLE IF EXISTS #DLP_GrantsBefore;
DROP TABLE IF EXISTS #DLP_Views;

CREATE TABLE #DLP_GrantsBefore
(
    Class          TINYINT       NOT NULL,
    MajorId        INT           NOT NULL,
    MinorId        INT           NOT NULL,
    GranteeId      INT           NOT NULL,
    PermissionName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    State          CHAR(1)       COLLATE DATABASE_DEFAULT NOT NULL
);

-- The 12 views; Appends = 1 for the seven that gain VintageAt as their last column.
CREATE TABLE #DLP_Views
(
    ViewName NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY,
    Appends  BIT           NOT NULL
);

INSERT INTO #DLP_Views (ViewName, Appends)
    VALUES (N'vendor.v_Operations_Forecast',                                 1),
           (N'vendor.v_Operations_Forecast_SoCalGas_DailyOperations',        0),
           (N'vendor.v_Operations_Forecast_SoCalGas_DailyOperations_Hourly', 1),
           (N'vendor.v_Operations_Forecast_SoCalGas_MaintenanceImpact',      1),
           (N'vendor.v_Operations_Forecast_PGE_Storage_Actual',              1),
           (N'vendor.v_Operations_Forecast_PGE_Storage_Forecast',            1),
           (N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Actual',        1),
           (N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Forecast',      1),
           (N'vendor.v_Operations_Forecast_PGE_Storage_Actual_OLD',          0),
           (N'vendor.v_Operations_Forecast_PGE_Storage_Forecast_OLD',        0),
           (N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Actual_OLD',    0),
           (N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Forecast_OLD',  0);

INSERT INTO #DLP_GrantsBefore (Class, MajorId, MinorId, GranteeId, PermissionName, State)
    SELECT p.class, p.major_id, p.minor_id, p.grantee_principal_id, p.permission_name, p.state
        FROM sys.database_permissions AS p
        WHERE (p.class = 3 AND p.major_id = SCHEMA_ID(N'vendor'))
           OR (p.class = 1 AND p.major_id = OBJECT_ID(N'vendor.Operations_Forecast'))
           OR (p.class = 1 AND p.major_id IN (
                    SELECT OBJECT_ID(v.ViewName)
                        FROM #DLP_Views AS v
                ));

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(2000);

IF (NOT EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_SH2'
    ))
    BEGIN
        SET @Problems += N' SH2 has not completed (no marker DLP_OF_SH2).';
    END

SELECT @Bad = STRING_AGG(v.ViewName, N', ')
    FROM #DLP_Views AS v
    WHERE OBJECT_ID(v.ViewName, N'V') IS NULL;

IF (@Bad IS NOT NULL OR OBJECT_ID(N'vendor.Operations_Forecast_Source', N'U') IS NULL)
    BEGIN
        SET @Problems += CONCAT(N' Missing view(s): ', ISNULL(@Bad, N'(source lookup)'), N'.');
    END

IF (COL_LENGTH(N'vendor.Operations_Forecast_Source', N'ParamStyle') IS NULL
    OR COL_LENGTH(N'vendor.Operations_Forecast', N'VintageAt') IS NULL)
    BEGIN
        SET @Problems += N' The SH1 columns are missing.';
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'SH3 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'SH3: pre-checks passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. Indexes (offline). Each statement is atomic; a re-run skips what exists.
-- -------------------------------------------------------------------------------------
IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND name = N'IX_Operations_Forecast_SourceConduit'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_Operations_Forecast_SourceConduit
            ON vendor.Operations_Forecast (SourceId, dlp_last_update);

        PRINT N'SH3 part 1: IX_Operations_Forecast_SourceConduit created.';
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND name = N'IX_Operations_Forecast_Scope'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_Operations_Forecast_Scope
            ON vendor.Operations_Forecast (SourceId, IsDLP, ReportDate, VintageAt);

        PRINT N'SH3 part 1: IX_Operations_Forecast_Scope created.';
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND name = N'UX_Operations_Forecast_DLP'
    ))
    BEGIN
        CREATE UNIQUE NONCLUSTERED INDEX UX_Operations_Forecast_DLP
            ON vendor.Operations_Forecast (SourceId, ReportDate, VintageAt, GroupId, CategoryId, OperationId, CategoryDate)
            WHERE IsDLP = 1;

        PRINT N'SH3 part 1: UX_Operations_Forecast_DLP created.';
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND name IN (N'IX_Operations_Forecast_SourceConduit', N'IX_Operations_Forecast_Scope', N'UX_Operations_Forecast_DLP')
            HAVING COUNT(*) = 3
    ))
    BEGIN
        RAISERROR(N'SH3 part 1: one of the three indexes is missing after creation; the views will not change.', 16, 1);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 2. The 12 views, one transaction. Each definition is built in a variable and run with
-- EXEC (@v) (EXEC (...) takes only literals and variables), so all commit or none does.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

DECLARE @v             NVARCHAR(MAX),
        @sql           NVARCHAR(MAX),
        @ViewName      NVARCHAR(256),
        @Count         BIGINT,
        @Bad           NVARCHAR(2000),
        @MissingGrants NVARCHAR(2000),
        @Marker        SQL_VARIANT,
        @Msg           NVARCHAR(2048),
        @Lock          INT;

DECLARE @Counts TABLE
(
    ViewName NVARCHAR(256) NOT NULL PRIMARY KEY,
    Before   BIGINT        NULL,
    After    BIGINT        NULL
);

DECLARE @ColsBefore TABLE
(
    ViewName   NVARCHAR(256) NOT NULL,
    ColumnId   INT           NOT NULL,
    ColumnName SYSNAME       NOT NULL,
    TypeName   SYSNAME       NOT NULL,
    MaxLength  SMALLINT      NOT NULL,
    PRIMARY KEY (ViewName, ColumnId)
);

BEGIN TRY
    BEGIN TRANSACTION;

    -- No legacy row can arrive while the counts are taken (the legacy writer waits).
    SELECT TOP (1) @Lock = d.Id
        FROM vendor.Operations_Forecast AS d WITH (TABLOCK, HOLDLOCK);

    INSERT INTO @ColsBefore (ViewName, ColumnId, ColumnName, TypeName, MaxLength)
        SELECT v.ViewName, c.column_id, c.name, TYPE_NAME(c.user_type_id), c.max_length
            FROM #DLP_Views AS v
                JOIN sys.columns AS c
                    ON c.object_id = OBJECT_ID(v.ViewName)
            WHERE c.name <> N'VintageAt';

    DECLARE view_cur CURSOR LOCAL FAST_FORWARD FOR
        SELECT v.ViewName
            FROM #DLP_Views AS v;

    OPEN view_cur;

    FETCH NEXT FROM view_cur
        INTO @ViewName;

    WHILE (@@FETCH_STATUS = 0)
        BEGIN
            SET @sql = N'SELECT @out = COUNT_BIG(*)
    FROM ' + @ViewName + N';';
            EXEC sp_executesql @sql, N'@out BIGINT OUTPUT', @out = @Count OUTPUT;

            INSERT INTO @Counts (ViewName, Before)
                VALUES (@ViewName, @Count);

            FETCH NEXT FROM view_cur
                INTO @ViewName;
        END

    CLOSE view_cur;

    -- ---- the definitions ------------------------------------------------------------------
    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9): no vendor.API_Info_Log join. ReportDate / ReportHour are
-- the table''s own columns (SH2); API_Param is rebuilt from them and the source''s ParamStyle /
-- ParamHasHour byte for byte; VintageAt is appended as the last column.
	SELECT	D.Id,
			CAST(CASE
					WHEN S.ParamStyle = 101 AND S.ParamHasHour = 1 THEN CONVERT(VARCHAR(10), D.ReportDate, 101) + '' '' + RIGHT(''0'' + CAST(D.ReportHour AS VARCHAR(3)), 2)
					WHEN S.ParamStyle = 101 THEN CONVERT(VARCHAR(10), D.ReportDate, 101)
					WHEN S.ParamStyle = 23 THEN CONVERT(VARCHAR(10), D.ReportDate, 23)
				 END AS VARCHAR(50)) API_Param,
			D.ReportDate,
			CAST(D.ReportHour AS INT) ReportHour,
			S.Name "Source", G.Name "Group", SG.Name Subgroup, C.Name Category, O.Name Operation, O.IsTotal,
			D.CategoryDate, D.OperationValue, D.VintageAt
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			LEFT JOIN vendor.Operations_Forecast_Subgroup SG ON G.Id = SG.GroupId AND D.SubgroupId = SG.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_SoCalGas_DailyOperations]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9): no vendor.API_Info_Log join; EstimateDate = ReportDate.
-- Source 1 holds one vintage per page, so the AVG sees one value.
WITH A AS (
	SELECT	D.Id, D.ReportDate EstimateDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation, O.IsTotal,
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = ''SoCalGas Daily Operations''
),
B AS (
	SELECT [Group], EstimateDate, Category, Operation, DATEDIFF(DAY, EstimateDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], EstimateDate, Operation, Category + CASE WHEN DD = 0 THEN '''' ELSE CASE WHEN DD > 0 THEN '' +'' ELSE '' '' END + CAST(DD AS VARCHAR(10)) END Category,
			OperationValue
		FROM B
)

SELECT EstimateDate, [Group], Operation, [Actual (Dth) -1], [Estimate (Dth)], [Forecast (Dth) +1], [Forecast (Dth) +2], [Forecast (Dth) +3]
	FROM
(
	SELECT EstimateDate, [Group], Operation, OperationValue, Category
		FROM C
) Src
PIVOT
(
	AVG(OperationValue) FOR Category IN ([Actual (Dth) -1], [Estimate (Dth)], [Forecast (Dth) +1], [Forecast (Dth) +2], [Forecast (Dth) +3])
) P
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_SoCalGas_DailyOperations_Hourly]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9, SC2): no vendor.API_Info_Log join. EstimateDate = ReportDate
-- (the page date for merge-written rows); ReportHour from the column; VintageAt appended AND part of the
-- pivot grouping, so two versions first seen in one Central hour are two rows, never averaged. A legacy
-- vintage is one log row = one VintageAt, so legacy rows keep their grain.
WITH A AS (
	SELECT	D.Id, CAST(D.ReportHour AS INT) ReportHour,
			D.ReportDate EstimateDate, S.NAME "Source", G.NAME "Group", C.NAME Category, O.NAME Operation, O.IsTotal,
			D.CategoryDate, D.OperationValue, D.VintageAt
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.NAME = ''SoCalGas Daily Operations (Hourly)''
),
B AS (
	SELECT [Group], ReportHour, EstimateDate, Category, Operation, DATEDIFF(DAY, EstimateDate, CategoryDate) DD, OperationValue, VintageAt
		FROM A
),
C AS (
	SELECT [Group], ReportHour, EstimateDate, Operation, Category + CASE WHEN DD = 0 THEN '''' ELSE CASE WHEN DD > 0 THEN '' +'' ELSE '' '' END + CAST(DD AS VARCHAR(10)) END Category,
			OperationValue, VintageAt
		FROM B
)

SELECT ReportHour, EstimateDate, [Group], Operation, [Actual (Dth) -1], [Estimate (Dth)], [Forecast (Dth) +1], [Forecast (Dth) +2], [Forecast (Dth) +3], VintageAt
	FROM
(
	SELECT ReportHour, EstimateDate, [Group], Operation, OperationValue, Category, VintageAt
		FROM C
) Src
PIVOT
(
	AVG(OperationValue) FOR Category IN ([Actual (Dth) -1], [Estimate (Dth)], [Forecast (Dth) +1], [Forecast (Dth) +2], [Forecast (Dth) +3])
) P
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_SoCalGas_MaintenanceImpact]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9): no vendor.API_Info_Log join; VintageAt appended.
	SELECT	D.Id, D.ReportDate ReportDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation,
			D.CategoryDate, D.OperationValue, D.VintageAt
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = ''SoCalGas Maintenance Impact''
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Storage_Actual]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9, PGE §9.1): no vendor.API_Info_Log join; VintageAt appended.
	SELECT	D.Id, D.ReportDate ReportDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation,
			D.CategoryDate, D.OperationValue, D.VintageAt
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = ''PG&E Storage Activity Actual''
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Storage_Forecast]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9, PGE §9.1): no vendor.API_Info_Log join; VintageAt appended.
	SELECT	D.Id, D.ReportDate ReportDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation,
			D.CategoryDate, D.OperationValue, D.VintageAt
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = ''PG&E Storage Activity Forecast''
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Supply_Demand_Actual]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9, PGE §9.1): no vendor.API_Info_Log join; VintageAt appended.
	SELECT	D.Id, D.ReportDate ReportDate, S.Name "Source", G.Name "Group", SB.Name "Subgroup", C.Name Category, O.Name Operation,
			D.CategoryDate, D.OperationValue, D.VintageAt
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			LEFT JOIN vendor.Operations_Forecast_Subgroup SB ON G.Id = SB.GroupId AND D.SubgroupId = SB.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = ''PG&E Supply & Demand Actual''
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Supply_Demand_Forecast]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9, PGE §9.1): no vendor.API_Info_Log join; VintageAt appended.
	SELECT	D.Id, D.ReportDate ReportDate, S.Name "Source", G.Name "Group", SB.Name "Subgroup", C.Name Category, O.Name Operation,
			D.CategoryDate, D.OperationValue, D.VintageAt
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			LEFT JOIN vendor.Operations_Forecast_Subgroup SB ON G.Id = SB.GroupId AND D.SubgroupId = SB.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = ''PG&E Supply & Demand Forecast''
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Storage_Actual_OLD]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9, PGE PG10): no vendor.API_Info_Log join; nothing else.
WITH A AS (
	SELECT	D.Id, D.ReportDate ReportDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation, O.IsTotal,
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = ''PG&E Storage Activity'' AND C.Name LIKE ''Actual%''
),
B AS (
	SELECT [Group], ReportDate, Category, Operation, DATEDIFF(DAY, ReportDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], ReportDate, Operation, Category + CASE WHEN DD = 0 THEN '''' ELSE CASE WHEN DD > 0 THEN ''+'' ELSE '''' END + CAST(DD AS VARCHAR(10)) END Category,
			OperationValue
		FROM B
)

SELECT ReportDate, [Group], Operation, [Actual-4], [Actual-3], [Actual-2]
	FROM
(
	SELECT ReportDate, [Group], Operation, OperationValue, Category
		FROM C
) Src
PIVOT
(
	AVG(OperationValue) FOR Category IN ([Actual-4], [Actual-3], [Actual-2])
) P
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Storage_Forecast_OLD]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9, PGE PG10): no vendor.API_Info_Log join; nothing else.
WITH A AS (
	SELECT	D.Id, D.ReportDate ReportDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation, O.IsTotal,
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = ''PG&E Storage Activity'' AND C.Name LIKE ''Forecast%''
),
B AS (
	SELECT [Group], ReportDate, Category, Operation, DATEDIFF(DAY, ReportDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], ReportDate, Operation, Category + CASE WHEN DD = 0 THEN '''' ELSE CASE WHEN DD > 0 THEN ''+'' ELSE '''' END + CAST(DD AS VARCHAR(10)) END Category,
			OperationValue
		FROM B
)

SELECT ReportDate, [Group], Operation, [Forecast-1], [Forecast], [Forecast+1], [Forecast+2]
	FROM
(
	SELECT ReportDate, [Group], Operation, OperationValue, Category
		FROM C
) Src
PIVOT
(
	AVG(OperationValue) FOR Category IN ([Forecast-1], [Forecast], [Forecast+1], [Forecast+2])
) P
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Supply_Demand_Actual_OLD]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9, PGE PG10): no vendor.API_Info_Log join; nothing else.
WITH A AS (
	SELECT	D.Id, D.ReportDate ReportDate, S.Name "Source", G.Name "Group", SB.Name "Subgroup", C.Name Category, O.Name Operation, O.IsTotal,
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			LEFT JOIN vendor.Operations_Forecast_Subgroup SB ON G.Id = SB.GroupId AND D.SubgroupId = SB.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = ''PG&E Supply & Demand'' AND C.Name LIKE ''Actual%''
),
B AS (
	SELECT [Group], [Subgroup], ReportDate, Category, Operation, DATEDIFF(DAY, ReportDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], [Subgroup], ReportDate, Operation, Category + CASE WHEN DD = 0 THEN '''' ELSE CASE WHEN DD > 0 THEN ''+'' ELSE '''' END + CAST(DD AS VARCHAR(10)) END Category,
			OperationValue
		FROM B
)

SELECT ReportDate, [Group], [Subgroup], Operation, [Actual-3], [Actual-2], [Actual-1], [Actual]
	FROM
(
	SELECT ReportDate, [Group], [Subgroup], Operation, OperationValue, Category
		FROM C
) Src
PIVOT
(
	AVG(OperationValue) FOR Category IN ([Actual-3], [Actual-2], [Actual-1], [Actual])
) P
';
    EXEC (@v);

    SET @v = N'
CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Supply_Demand_Forecast_OLD]
AS
-- DLP_OF_SH3 2026-12-16 (SoCalGas design §9.9, PGE PG10): no vendor.API_Info_Log join; nothing else.
WITH A AS (
	SELECT	D.Id, D.ReportDate ReportDate, S.Name "Source", G.Name "Group", SB.Name "Subgroup", C.Name Category, O.Name Operation, O.IsTotal,
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			LEFT JOIN vendor.Operations_Forecast_Subgroup SB ON G.Id = SB.GroupId AND D.SubgroupId = SB.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = ''PG&E Supply & Demand'' AND C.Name LIKE ''Forecast%''
),
B AS (
	SELECT [Group], [Subgroup], ReportDate, Category, Operation, DATEDIFF(DAY, ReportDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], [Subgroup], ReportDate, Operation, Category + CASE WHEN DD = 0 THEN '''' ELSE CASE WHEN DD > 0 THEN ''+'' ELSE '''' END + CAST(DD AS VARCHAR(10)) END Category,
			OperationValue
		FROM B
)

SELECT ReportDate, [Group], [Subgroup], Operation, [Forecast], [Forecast+1], [Forecast+2], [Forecast+3]
	FROM
(
	SELECT ReportDate, [Group], [Subgroup], Operation, OperationValue, Category
		FROM C
) Src
PIVOT
(
	AVG(OperationValue) FOR Category IN ([Forecast], [Forecast+1], [Forecast+2], [Forecast+3])
) P
';
    EXEC (@v);

    -- ---- post-check 1: row counts unchanged ------------------------------------------------
    OPEN view_cur;

    FETCH NEXT FROM view_cur
        INTO @ViewName;

    WHILE (@@FETCH_STATUS = 0)
        BEGIN
            SET @sql = N'SELECT @out = COUNT_BIG(*)
    FROM ' + @ViewName + N';';
            EXEC sp_executesql @sql, N'@out BIGINT OUTPUT', @out = @Count OUTPUT;

            UPDATE @Counts
                SET After = @Count
                WHERE ViewName = @ViewName;

            FETCH NEXT FROM view_cur
                INTO @ViewName;
        END

    CLOSE view_cur;
    DEALLOCATE view_cur;

    SELECT @Bad = STRING_AGG(CONCAT(c.ViewName, N' ', c.Before, N' -> ', c.After), N'; ')
        FROM @Counts AS c
        WHERE c.After IS NULL
           OR c.After <> c.Before;

    IF (@Bad IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'SH3 post-check FAILED: a view''s row count changed (', LEFT(@Bad, 1500), N'). Rolling back.');
            THROW 51741, @Msg, 1;
        END

    -- ---- post-check 2: original columns kept; VintageAt appended where expected ---------------
    SELECT @Bad = STRING_AGG(CONCAT(b.ViewName, N'#', b.ColumnId, N' ', b.ColumnName), N', ')
        FROM @ColsBefore AS b
            LEFT JOIN sys.columns AS c
                ON  c.object_id = OBJECT_ID(b.ViewName)
                AND c.column_id = b.ColumnId
        WHERE c.column_id IS NULL
           OR c.name <> b.ColumnName
           OR TYPE_NAME(c.user_type_id) <> b.TypeName
           OR c.max_length <> b.MaxLength;

    IF (@Bad IS NULL)
        BEGIN
            SELECT @Bad = STRING_AGG(v.ViewName, N', ')
                FROM #DLP_Views AS v
                WHERE (
                        SELECT COUNT(*)
                            FROM sys.columns AS c
                            WHERE c.object_id = OBJECT_ID(v.ViewName)
                      ) <> (
                        SELECT COUNT(*)
                            FROM @ColsBefore AS b
                            WHERE b.ViewName = v.ViewName
                      ) + v.Appends
                   OR (v.Appends = 1
                       AND NOT EXISTS (
                               SELECT 1
                                   FROM sys.columns AS c
                                   WHERE c.object_id = OBJECT_ID(v.ViewName)
                                     AND c.name = N'VintageAt'
                                     AND TYPE_NAME(c.user_type_id) = N'datetimeoffset'
                                     AND c.column_id = (
                                            SELECT MAX(x.column_id)
                                                FROM sys.columns AS x
                                                WHERE x.object_id = c.object_id
                                         )
                           ));
        END

    IF (@Bad IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'SH3 post-check FAILED: a view''s columns changed (', LEFT(@Bad, 1500), N'). Rolling back.');
            THROW 51742, @Msg, 1;
        END

    -- ---- post-check 3: grants ------------------------------------------------------------------
    SELECT @MissingGrants = STRING_AGG(CONCAT(g.PermissionName, N' class ', g.Class, N' on ', ISNULL(OBJECT_NAME(g.MajorId), SCHEMA_NAME(g.MajorId)),
                                              N' to ', USER_NAME(g.GranteeId)), N'; ')
        FROM #DLP_GrantsBefore AS g
        WHERE NOT EXISTS (
                SELECT 1
                    FROM sys.database_permissions AS p
                    WHERE p.class = g.Class
                      AND p.major_id = g.MajorId
                      AND p.minor_id = g.MinorId
                      AND p.grantee_principal_id = g.GranteeId
                      AND p.permission_name COLLATE DATABASE_DEFAULT = g.PermissionName
                      AND p.state COLLATE DATABASE_DEFAULT = g.State
              );

    IF (@MissingGrants IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'SH3 GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). Rolling back.');
            THROW 51749, @Msg, 1;
        END

    SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'SH3 applied ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

    IF (EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
                  AND ep.minor_id = 0
                  AND ep.name = N'DLP_OF_SH3'
        ))
        BEGIN
            EXEC sp_updateextendedproperty @name = N'DLP_OF_SH3', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';
        END
    ELSE
        BEGIN
            EXEC sp_addextendedproperty @name = N'DLP_OF_SH3', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';
        END

    COMMIT TRANSACTION;

    SELECT c.ViewName, c.Before AS RowsBefore, c.After AS RowsAfter
        FROM @Counts AS c
        ORDER BY c.ViewName;

    PRINT N'SH3 done: three indexes; 12 views without the API_Info_Log join (VintageAt appended on seven); row counts and columns unchanged; grants intact; marker DLP_OF_SH3 set.';
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    IF (CURSOR_STATUS('local', 'view_cur') >= -1)
        BEGIN
            DEALLOCATE view_cur;
        END

    SET @Msg = CONCAT(N'SH3 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' No view changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH
GO

SET NOEXEC OFF;
GO
