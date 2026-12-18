USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H4a REVERT - restores vendor.v_Gaslytics_14_Day_Ahead and
-- vendor.v_Gaslytics_Market_Balances to their production definitions as captured read-only
-- on 2026-12-16 (scratchpad\gaslytics-baseline\*.sql, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- WHEN             Only to undo H4a. ⚠ These definitions INNER JOIN vendor.API_Info_Log,
--                  so every row written by Mako.DLP.merge_gaslytics (API_Log_Id NULL)
--                  disappears from the views, and the 14-day view shows full vintages again
--                  (no 14-row filter). Use before the switch, or as part of a full rollback
--                  with the merge step disabled and no merged rows left.
-- WHAT IT CHANGES  CREATE OR ALTER of the two views (permissions are kept). The bodies below
--                  are verbatim from the capture, original layout; only "CREATE" became
--                  "CREATE OR ALTER".
-- RE-RUNNABLE      Yes.
-- =====================================================================================

CREATE OR ALTER VIEW vendor.v_Gaslytics_14_Day_Ahead
AS
SELECT G.Id,
       TRY_CAST(L.API_Param AS DATE) ReportDate,
       G.flowDate,
       G.lastModifiedDate,
       G.forecastDate,
       G.dateFrequency,
       G.dateFrequencyDesc,
       G.modelType,
       G.marketType,
       G.functionType,
       G.pointOfView,
       G.domain,
       G.region,
       G.subregion,
       G.uom,
       G.volume
	FROM vendor.Gaslytics_14_Day_Ahead G
		 JOIN vendor.API_Info_Log L ON G.API_Log_Id = L.Id
GO

CREATE OR ALTER VIEW vendor.v_Gaslytics_Market_Balances
AS
SELECT G.Id,
       TRY_CAST(L.API_Param AS DATE) ReportDate,
       G.flowDate,
       G.lastModifiedDate,
       G.dateFrequency,
       G.dateFrequencyDesc,
       G.domain,
       G.region,
       G.subregion,
       G.geographyType,
       G.geographyPov,
       G.concept,
       G.category,
       G.rowOrderRanking,
       G.uom,
       G.value
	FROM vendor.Gaslytics_Market_Balances G
		 JOIN vendor.API_Info_Log L ON G.API_Log_Id = L.Id
GO
