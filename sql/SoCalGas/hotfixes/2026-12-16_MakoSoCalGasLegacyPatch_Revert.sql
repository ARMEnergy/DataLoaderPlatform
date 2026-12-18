USE [Mako];
GO

-- =====================================================================================
-- SC-H1 REVERT - restores vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact
-- to its production definition as captured read-only on 2026-12-16 (scratchpad\
-- opsforecast-baseline-exact\vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact.sql,
-- hash-verified against sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- WHAT IT CHANGES  CREATE OR ALTER of the wrapper (permissions are kept). The body batch is the
--                  capture verbatim, original layout; only "CREATE" became "CREATE OR ALTER".
--                  ⚠ The restored wrapper carries the Feb 29 defect (API §2.7): a run between
--                  2027-12-01 and 2028-02-28 builds 'Feb 29 2027' and stops the proc.
-- RE-RUNNABLE      Yes. No guard: the wrapper is independent of the shared schema.
-- =====================================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER   PROCEDURE [vendor].[usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact]
AS
BEGIN
	;WITH A AS (
		SELECT	R.Id, R.API_Log_Id, R.SourceName, R.GroupName, R.SubgroupName, R.CategoryName, R.CategoryDate, R.OperationName, R.OperationValue, 
				L.API_Param, R.CategoryDate + ' ' + CAST(YEAR(TRY_CAST(L.API_Param AS DATE)) AS VARCHAR(10)) CategoryDate_Upd
			FROM vendor.Operations_Forecast_Raw R
				 JOIN vendor.API_Info_Log L ON R.API_Log_Id = L.Id
			WHERE R.SourceName = 'SoCalGas Maintenance Impact' AND R.CategoryDate NOT LIKE '%-%-%' AND L.IsProcessed = 0
	),
	B AS (
		SELECT Id, TRY_CAST(API_Param AS DATE) API_Date, CAST(CategoryDate_Upd AS DATE) CatDate
		FROM A
	)

	UPDATE R
		SET CategoryDate = CASE WHEN B.CatDate < B.API_Date THEN DATEADD(YEAR, 1, B.CatDate) ELSE B.CatDate END
		FROM B
			 JOIN vendor.Operations_Forecast_Raw R ON B.Id = R.Id

	EXEC vendor.usp_Operations_Forecast_Process_Raw 'SoCalGas Maintenance Impact'
END
GO

PRINT N'SC-H1 revert: the maintenance wrapper restored from the 2026-12-16 capture.';
GO
