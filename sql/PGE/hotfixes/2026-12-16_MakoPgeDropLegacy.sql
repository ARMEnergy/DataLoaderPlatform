USE [Mako];
GO

-- =====================================================================================
-- PGE DropLegacy - Mako: drop the six PG&E wrapper procs (PGE design §9.6 "Later", §10 step 12)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only. NOT before 30 days after the
--                  switch.
-- WHAT IT CHANGES  DROP PROCEDURE (four active, two for the long-inactive API rows 4/5):
--                    vendor.usp_Operations_Forecast_Process_Raw_PGE_Storage_Activity_Actual
--                    vendor.usp_Operations_Forecast_Process_Raw_PGE_Storage_Activity_Forecast
--                    vendor.usp_Operations_Forecast_Process_Raw_PGE_Supply_Demand_Actual
--                    vendor.usp_Operations_Forecast_Process_Raw_PGE_Supply_Demand_Forecast
--                    vendor.usp_Operations_Forecast_Process_Raw_PGE_Storage_Activity
--                    vendor.usp_Operations_Forecast_Process_Raw_PGE_Supply_Demand
--                  Nothing else. The generic proc and the raw table go with the shared drop
--                  (2026-12-16_MakoOperationsForecastDropLegacyShared.sql); the table, lookups,
--                  views, archive and the vendor.API_Info rows (kept inactive for audit) stay.
-- GUARDS           Refuses, changing nothing, unless ALL of these hold:
--                    * the step 'Mako.DLP.merge_pge' is ENABLED in
--                      DataLoaderPlatform.core.AdditionalProcesses (the switch happened);
--                    * the six PG&E vendor.API_Info rows (ids 4, 5, 8-11 by name) are inactive;
--                    * vendor.API_Info_Log has no row for them in the last 30 days.
-- REVERT           2026-12-16_MakoPgeDropLegacy_Revert.sql re-creates all six verbatim from the
--                  2026-12-16 capture.
-- =====================================================================================

SET NOCOUNT ON;
GO

DECLARE @Problems    NVARCHAR(4000) = N'',
        @Bad         NVARCHAR(1000),
        @StepEnabled INT            = 0;

DECLARE @Names TABLE (Name VARCHAR(150) NOT NULL PRIMARY KEY);

INSERT INTO @Names (Name)
    VALUES ('PG&E Storage Activity Actual'), ('PG&E Storage Activity Forecast'),
           ('PG&E Supply & Demand Actual'), ('PG&E Supply & Demand Forecast'),
           ('PG&E Storage Activity'), ('PG&E Supply & Demand');

IF (DB_ID(N'DataLoaderPlatform') IS NULL)
    BEGIN
        SET @Problems += N' Database DataLoaderPlatform is not reachable to confirm the merge step.';
    END
ELSE
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM DataLoaderPlatform.core.AdditionalProcesses
                  WHERE ProcessText = N''Mako.DLP.merge_pge''
                    AND Enabled = 1;',
            N'@n INT OUTPUT',
            @n = @StepEnabled OUTPUT;

        IF (@StepEnabled = 0)
            BEGIN
                SET @Problems += N' The step Mako.DLP.merge_pge is not enabled (has the switch happened?).';
            END
    END

SELECT @Bad = STRING_AGG(CONCAT(a.Id, N' ', a.Name), N'; ')
    FROM vendor.API_Info AS a
        JOIN @Names AS n
            ON n.Name = a.Name
    WHERE a.IsActive = 1;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' PG&E legacy API rows are active (a rollback?): ', @Bad, N'.');
    END

SELECT @Bad = STRING_AGG(CONCAT(a.Name, N' last ', CONVERT(NVARCHAR(19), x.LastRecord, 120)), N'; ')
    FROM vendor.API_Info AS a
        JOIN @Names AS n
            ON n.Name = a.Name
        CROSS APPLY (
            SELECT MAX(l.RecordDate) AS LastRecord
                FROM vendor.API_Info_Log AS l
                WHERE l.API_Id = a.Id
        ) AS x
    WHERE x.LastRecord >= DATEADD(DAY, -30, GETDATE());

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' PG&E legacy rows logged within the last 30 days: ', @Bad, N'.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'PGE DropLegacy refused, nothing dropped:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

DROP PROCEDURE IF EXISTS vendor.usp_Operations_Forecast_Process_Raw_PGE_Storage_Activity_Actual;
DROP PROCEDURE IF EXISTS vendor.usp_Operations_Forecast_Process_Raw_PGE_Storage_Activity_Forecast;
DROP PROCEDURE IF EXISTS vendor.usp_Operations_Forecast_Process_Raw_PGE_Supply_Demand_Actual;
DROP PROCEDURE IF EXISTS vendor.usp_Operations_Forecast_Process_Raw_PGE_Supply_Demand_Forecast;
DROP PROCEDURE IF EXISTS vendor.usp_Operations_Forecast_Process_Raw_PGE_Storage_Activity;
DROP PROCEDURE IF EXISTS vendor.usp_Operations_Forecast_Process_Raw_PGE_Supply_Demand;
GO

PRINT N'PGE DropLegacy: the six PG&E wrapper procs are dropped.';
GO

SET NOEXEC OFF;
GO
