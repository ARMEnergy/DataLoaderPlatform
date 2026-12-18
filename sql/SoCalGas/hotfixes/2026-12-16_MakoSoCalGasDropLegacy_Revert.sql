USE [Mako];
GO

-- =====================================================================================
-- SoCalGas DropLegacy REVERT - re-creates vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Daily_Operations
-- from its production definition as captured read-only on 2026-12-16 (scratchpad\
-- opsforecast-baseline-exact\vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Daily_Operations.sql,
-- hash-verified against sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- WHAT IT CHANGES  CREATE OR ALTER of the Daily Operations wrapper. The body batch is the capture
--                  verbatim, original layout; only "CREATE" became "CREATE OR ALTER".
--                  The MAINTENANCE wrapper is not in this file: DropLegacy dropped its SC-H1
--                  (patched, Feb 29 safe) version, so re-create it by re-running
--                  2026-12-16_MakoSoCalGasLegacyPatch.sql (idempotent).
--                  The wrappers call vendor.usp_Operations_Forecast_Process_Raw; if PGE's shared
--                  drop has removed it, re-run SH1 first (its part 6 re-creates the patched proc).
-- RE-RUNNABLE      Yes.
-- =====================================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
CREATE OR ALTER PROCEDURE [vendor].[usp_Operations_Forecast_Process_Raw_SoCalGas_Daily_Operations]
AS
BEGIN
	EXEC vendor.usp_Operations_Forecast_Process_Raw 'SoCalGas Daily Operations'
	EXEC vendor.usp_Operations_Forecast_Process_Raw 'SoCalGas Daily Operations (Hourly)'
END
GO

PRINT N'SoCalGas DropLegacy revert: the Daily Operations wrapper is back. Re-run SC-H1 for the maintenance wrapper.';
GO
