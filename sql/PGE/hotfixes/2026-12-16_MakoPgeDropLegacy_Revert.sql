USE [Mako];
GO

-- =====================================================================================
-- PGE DropLegacy REVERT - re-creates the six PG&E wrapper procs from their production definitions
-- as captured read-only on 2026-12-16 (scratchpad\opsforecast-baseline-exact\
-- vendor.usp_Operations_Forecast_Process_Raw_PGE_*.sql, hash-verified against sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- WHAT IT CHANGES  CREATE OR ALTER of the six wrappers, one batch each: the capture verbatim,
--                  original layout; only the first "CREATE" became "CREATE OR ALTER". None of
--                  them was ever patched, so the capture is exactly what DropLegacy removed.
--                  They call vendor.usp_Operations_Forecast_Process_Raw; if the shared drop has
--                  removed it, restore that first (see the shared drop's REVERT).
-- RE-RUNNABLE      Yes.
-- =====================================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER PROCEDURE [vendor].[usp_Operations_Forecast_Process_Raw_PGE_Storage_Activity_Actual]
AS
BEGIN
	EXEC vendor.usp_Operations_Forecast_Process_Raw 'PG&E Storage Activity Actual'
END
GO

CREATE OR ALTER PROCEDURE [vendor].[usp_Operations_Forecast_Process_Raw_PGE_Storage_Activity_Forecast]
AS
BEGIN
	EXEC vendor.usp_Operations_Forecast_Process_Raw 'PG&E Storage Activity Forecast'
END
GO

CREATE OR ALTER PROCEDURE [vendor].[usp_Operations_Forecast_Process_Raw_PGE_Supply_Demand_Actual]
AS
BEGIN
	EXEC vendor.usp_Operations_Forecast_Process_Raw 'PG&E Supply & Demand Actual'
END
GO


CREATE OR ALTER PROCEDURE [vendor].[usp_Operations_Forecast_Process_Raw_PGE_Supply_Demand_Forecast]
AS
BEGIN
	EXEC vendor.usp_Operations_Forecast_Process_Raw 'PG&E Supply & Demand Forecast'
END
GO
CREATE OR ALTER PROCEDURE vendor.usp_Operations_Forecast_Process_Raw_PGE_Storage_Activity
AS
BEGIN
	EXEC vendor.usp_Operations_Forecast_Process_Raw 'PG&E Storage Activity'
END
GO
CREATE OR ALTER PROCEDURE [vendor].[usp_Operations_Forecast_Process_Raw_PGE_Supply_Demand]
AS
BEGIN
	EXEC vendor.usp_Operations_Forecast_Process_Raw 'PG&E Supply & Demand'
END
GO

PRINT N'PGE DropLegacy revert: the six PG&E wrapper procs are back.';
GO
