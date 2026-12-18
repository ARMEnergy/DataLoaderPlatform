USE [Mako];
GO

-- =====================================================================================
-- SoCalGas DropLegacy - Mako: drop the two SoCalGas wrapper procs (SoCalGas design §9.10 "Later",
-- §10 step 12)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only. NOT before 30 days after the
--                  switch.
-- WHAT IT CHANGES  DROP PROCEDURE
--                    vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Daily_Operations
--                    vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact
--                  Nothing else: the generic proc and vendor.Operations_Forecast_Raw are shared
--                  and are dropped by PGE's shared drop once both modules have switched. The
--                  table, lookups, views, archive and the vendor.API_Info rows (kept inactive for
--                  audit) are never touched.
-- GUARDS           Refuses, changing nothing, unless ALL of these hold:
--                    * the step 'Mako.DLP.merge_socalgas' is ENABLED in
--                      DataLoaderPlatform.core.AdditionalProcesses (the switch happened);
--                    * vendor.API_Info rows 'SoCalGas Daily Operations', '... (Hourly)' and
--                      'SoCalGas Maintenance Impact' are inactive;
--                    * vendor.API_Info_Log has no row for them in the last 30 days.
-- REVERT           2026-12-16_MakoSoCalGasDropLegacy_Revert.sql re-creates the Daily Operations
--                  wrapper verbatim from the 2026-12-16 capture; re-run SC-H1
--                  (2026-12-16_MakoSoCalGasLegacyPatch.sql) to re-create the maintenance wrapper
--                  in its patched (Feb 29 safe) form, which is what this script dropped.
-- =====================================================================================

SET NOCOUNT ON;
GO

DECLARE @Problems    NVARCHAR(4000) = N'',
        @Bad         NVARCHAR(1000),
        @StepEnabled INT            = 0;

IF (DB_ID(N'DataLoaderPlatform') IS NULL)
    BEGIN
        SET @Problems += N' Database DataLoaderPlatform is not reachable to confirm the merge step.';
    END
ELSE
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM DataLoaderPlatform.core.AdditionalProcesses
                  WHERE ProcessText = N''Mako.DLP.merge_socalgas''
                    AND Enabled = 1;',
            N'@n INT OUTPUT',
            @n = @StepEnabled OUTPUT;

        IF (@StepEnabled = 0)
            BEGIN
                SET @Problems += N' The step Mako.DLP.merge_socalgas is not enabled (has the switch happened?).';
            END
    END

SELECT @Bad = STRING_AGG(CONCAT(a.Id, N' ', a.Name), N'; ')
    FROM vendor.API_Info AS a
    WHERE a.Name IN ('SoCalGas Daily Operations', 'SoCalGas Daily Operations (Hourly)', 'SoCalGas Maintenance Impact')
      AND a.IsActive = 1;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Legacy API rows are active again (a rollback?): ', @Bad, N'.');
    END

SELECT @Bad = STRING_AGG(CONCAT(a.Name, N' last ', CONVERT(NVARCHAR(19), x.LastRecord, 120)), N'; ')
    FROM vendor.API_Info AS a
        CROSS APPLY (
            SELECT MAX(l.RecordDate) AS LastRecord
                FROM vendor.API_Info_Log AS l
                WHERE l.API_Id = a.Id
        ) AS x
    WHERE a.Name IN ('SoCalGas Daily Operations', 'SoCalGas Daily Operations (Hourly)', 'SoCalGas Maintenance Impact')
      AND x.LastRecord >= DATEADD(DAY, -30, GETDATE());

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' The legacy rows logged within the last 30 days: ', @Bad, N'.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'SoCalGas DropLegacy refused, nothing dropped:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

DROP PROCEDURE IF EXISTS vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Daily_Operations;
DROP PROCEDURE IF EXISTS vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact;
GO

PRINT N'SoCalGas DropLegacy: the two SoCalGas wrapper procs are dropped.';
GO

SET NOEXEC OFF;
GO
