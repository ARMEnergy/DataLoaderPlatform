USE [Mako];
GO

-- =====================================================================================
-- SH3 REVERT - restores the 12 vendor.v_Operations_Forecast* views to their production
-- definitions as captured read-only on 2026-12-16 (scratchpad\opsforecast-baseline-exact\*.sql,
-- hash-verified against sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- WHAT IT CHANGES  CREATE OR ALTER of the 12 views (permissions are kept), one batch per view:
--                  each body is the capture verbatim, original layout; only the first "CREATE"
--                  became "CREATE OR ALTER". The last batch removes the DLP_OF_SH3 marker, so the
--                  merges' hotfixes (SC-H2 / PG-H2) refuse until SH3 runs again.
-- WHAT IT DOES NOT CHANGE
--                  The three SH3 indexes stay (harmless to the legacy; drop them by hand if ever
--                  needed). SH1/SH2 schema and data stay.
-- RE-RUNNABLE      Yes.
-- GUARD            The first batch refuses while any merge-written row exists (IsDLP = 1): the
--                  restored views INNER JOIN vendor.API_Info_Log and would hide every such row
--                  (API_Log_Id NULL). After the switch use the rollback of §9.11 instead. On
--                  refusal it raises an error and sets NOEXEC ON; the last batch resets it.
-- =====================================================================================

IF (COL_LENGTH(N'vendor.Operations_Forecast', N'IsDLP') IS NOT NULL)
    BEGIN
        DECLARE @DlpRows INT;

        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM (
                      SELECT TOP (1) 1 AS One
                          FROM vendor.Operations_Forecast
                          WHERE IsDLP = 1
                  ) AS x;',
            N'@n INT OUTPUT',
            @n = @DlpRows OUTPUT;

        IF (@DlpRows > 0)
            BEGIN
                RAISERROR(N'SH3 revert refused: merge-written rows (IsDLP = 1) exist and the restored views would hide them. Use the rollback of design §9.11 instead. Nothing changed.', 16, 1);
                SET NOEXEC ON;
            END
    END
GO

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast]
AS
	SELECT	D.Id, 
			L.API_Param,
			CASE 
				WHEN L.API_Param LIKE '% %' THEN TRY_CAST(LEFT(L.API_Param, CHARINDEX(' ', L.API_Param)) AS DATE) 
				ELSE TRY_CAST(L.API_Param AS DATE)
			END ReportDate,			
			CASE 
				WHEN L.API_Param LIKE '% %' THEN TRY_CAST(RIGHT(L.API_Param, LEN(L.API_Param) - CHARINDEX(' ', L.API_Param)) AS INT) 
				ELSE NULL
			END ReportHour, 			
			S.Name "Source", G.Name "Group", SG.Name Subgroup, C.Name Category, O.Name Operation, O.IsTotal, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			LEFT JOIN vendor.Operations_Forecast_Subgroup SG ON G.Id = SG.GroupId AND D.SubgroupId = SG.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
GO

CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_SoCalGas_DailyOperations]
AS
WITH A AS (
	SELECT	D.Id, TRY_CAST(L.API_Param AS DATE) EstimateDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation, O.IsTotal, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = 'SoCalGas Daily Operations'
),
B AS (
	SELECT [Group], EstimateDate, Category, Operation, DATEDIFF(DAY, EstimateDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], EstimateDate, Operation, Category + CASE WHEN DD = 0 THEN '' ELSE CASE WHEN DD > 0 THEN ' +' ELSE ' ' END + CAST(DD AS VARCHAR(10)) END Category,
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
GO

CREATE OR ALTER   VIEW [vendor].[v_Operations_Forecast_SoCalGas_DailyOperations_Hourly]
AS
WITH A AS (
	SELECT	D.Id, TRY_CAST(RIGHT(L.API_Param, LEN(L.API_Param) - CHARINDEX(' ', L.API_Param)) AS INT) ReportHour, 
			TRY_CAST(LEFT(L.API_Param, CHARINDEX(' ', L.API_Param)) AS DATE) EstimateDate, S.NAME "Source", G.NAME "Group", C.NAME Category, O.NAME Operation, O.IsTotal, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.NAME = 'SoCalGas Daily Operations (Hourly)'
),
B AS (
	SELECT [Group], ReportHour, EstimateDate, Category, Operation, DATEDIFF(DAY, EstimateDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], ReportHour, EstimateDate, Operation, Category + CASE WHEN DD = 0 THEN '' ELSE CASE WHEN DD > 0 THEN ' +' ELSE ' ' END + CAST(DD AS VARCHAR(10)) END Category,
			OperationValue
		FROM B
)

SELECT ReportHour, EstimateDate, [Group], Operation, [Actual (Dth) -1], [Estimate (Dth)], [Forecast (Dth) +1], [Forecast (Dth) +2], [Forecast (Dth) +3]
	FROM 
(
	SELECT ReportHour, EstimateDate, [Group], Operation, OperationValue, Category
		FROM C
) Src 
PIVOT 
(
	AVG(OperationValue) FOR Category IN ([Actual (Dth) -1], [Estimate (Dth)], [Forecast (Dth) +1], [Forecast (Dth) +2], [Forecast (Dth) +3])
) P
GO


CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_SoCalGas_MaintenanceImpact]
AS
	SELECT	D.Id, TRY_CAST(L.API_Param AS DATE) ReportDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = 'SoCalGas Maintenance Impact'

GO


CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Storage_Actual]
AS

	SELECT	D.Id, TRY_CAST(L.API_Param AS DATE) ReportDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = 'PG&E Storage Activity Actual'

GO


CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Storage_Forecast]
AS
	SELECT	D.Id, TRY_CAST(L.API_Param AS DATE) ReportDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = 'PG&E Storage Activity Forecast'

GO



CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Supply_Demand_Actual]
AS
	SELECT	D.Id, TRY_CAST(L.API_Param AS DATE) ReportDate, S.Name "Source", G.Name "Group", SB.Name "Subgroup", C.Name Category, O.Name Operation, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			LEFT JOIN vendor.Operations_Forecast_Subgroup SB ON G.Id = SB.GroupId AND D.SubgroupId = SB.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = 'PG&E Supply & Demand Actual'

GO



CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Supply_Demand_Forecast]
AS

	SELECT	D.Id, TRY_CAST(L.API_Param AS DATE) ReportDate, S.Name "Source", G.Name "Group", SB.Name "Subgroup", C.Name Category, O.Name Operation, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			LEFT JOIN vendor.Operations_Forecast_Subgroup SB ON G.Id = SB.GroupId AND D.SubgroupId = SB.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = 'PG&E Supply & Demand Forecast'

GO


CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Storage_Actual_OLD]
AS
WITH A AS (
	SELECT	D.Id, TRY_CAST(L.API_Param AS DATE) ReportDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation, O.IsTotal, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = 'PG&E Storage Activity' AND C.Name LIKE 'Actual%'
),
B AS (
	SELECT [Group], ReportDate, Category, Operation, DATEDIFF(DAY, ReportDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], ReportDate, Operation, Category + CASE WHEN DD = 0 THEN '' ELSE CASE WHEN DD > 0 THEN '+' ELSE '' END + CAST(DD AS VARCHAR(10)) END Category,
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
GO


CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Storage_Forecast_OLD]
AS
WITH A AS (
	SELECT	D.Id, TRY_CAST(L.API_Param AS DATE) ReportDate, S.Name "Source", G.Name "Group", C.Name Category, O.Name Operation, O.IsTotal, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = 'PG&E Storage Activity' AND C.Name LIKE 'Forecast%'
),
B AS (
	SELECT [Group], ReportDate, Category, Operation, DATEDIFF(DAY, ReportDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], ReportDate, Operation, Category + CASE WHEN DD = 0 THEN '' ELSE CASE WHEN DD > 0 THEN '+' ELSE '' END + CAST(DD AS VARCHAR(10)) END Category,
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
GO


CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Supply_Demand_Actual_OLD]
AS
WITH A AS (
	SELECT	D.Id, TRY_CAST(L.API_Param AS DATE) ReportDate, S.Name "Source", G.Name "Group", SB.Name "Subgroup", C.Name Category, O.Name Operation, O.IsTotal, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			LEFT JOIN vendor.Operations_Forecast_Subgroup SB ON G.Id = SB.GroupId AND D.SubgroupId = SB.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = 'PG&E Supply & Demand' AND C.Name LIKE 'Actual%'
),
B AS (
	SELECT [Group], [Subgroup], ReportDate, Category, Operation, DATEDIFF(DAY, ReportDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], [Subgroup], ReportDate, Operation, Category + CASE WHEN DD = 0 THEN '' ELSE CASE WHEN DD > 0 THEN '+' ELSE '' END + CAST(DD AS VARCHAR(10)) END Category,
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
GO



CREATE OR ALTER VIEW [vendor].[v_Operations_Forecast_PGE_Supply_Demand_Forecast_OLD]
AS
WITH A AS (
	SELECT	D.Id, TRY_CAST(L.API_Param AS DATE) ReportDate, S.Name "Source", G.Name "Group", SB.Name "Subgroup", C.Name Category, O.Name Operation, O.IsTotal, 
			D.CategoryDate, D.OperationValue
		FROM vendor.Operations_Forecast D
			JOIN vendor.API_Info_Log L ON D.API_Log_Id = L.Id
			JOIN vendor.Operations_Forecast_Source S ON D.SourceId = S.Id
			JOIN vendor.Operations_Forecast_Group G ON D.GroupId = G.Id
			LEFT JOIN vendor.Operations_Forecast_Subgroup SB ON G.Id = SB.GroupId AND D.SubgroupId = SB.Id
			JOIN vendor.Operations_Forecast_Category C ON D.CategoryId = C.Id
			JOIN vendor.Operations_Forecast_Operation O ON D.OperationId = O.Id
		WHERE S.Name = 'PG&E Supply & Demand' AND C.Name LIKE 'Forecast%'
),
B AS (
	SELECT [Group], [Subgroup], ReportDate, Category, Operation, DATEDIFF(DAY, ReportDate, CategoryDate) DD, OperationValue
		FROM A
),
C AS (
	SELECT [Group], [Subgroup], ReportDate, Operation, Category + CASE WHEN DD = 0 THEN '' ELSE CASE WHEN DD > 0 THEN '+' ELSE '' END + CAST(DD AS VARCHAR(10)) END Category,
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
GO

-- The views are no longer the SH3 version: remove the marker so SC-H2 / PG-H2 refuse until SH3 runs again.
IF (EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_SH3'
    ))
    BEGIN
        EXEC sp_dropextendedproperty @name = N'DLP_OF_SH3',
             @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';
    END

PRINT N'SH3 revert: the 12 views restored from the 2026-12-16 capture; marker DLP_OF_SH3 removed; the SH3 indexes kept.';
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
