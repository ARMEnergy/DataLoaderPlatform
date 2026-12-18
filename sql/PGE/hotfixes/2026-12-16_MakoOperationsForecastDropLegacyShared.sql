USE [Mako];
GO

-- =====================================================================================
-- Shared legacy drop - Mako: drop the generic legacy proc and the raw staging table
-- (PGE design §9.6 "Later, shared", X3: owned by PGE, the last module to switch)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only. Last of all: after BOTH module
--                  switches, both DropLegacy scripts, and 30 quiet days.
-- WHAT IT CHANGES  DROP PROCEDURE vendor.usp_Operations_Forecast_Process_Raw;
--                  DROP TABLE vendor.Operations_Forecast_Raw (transient: the legacy proc deleted
--                  its processed rows after a month).
--                  NEVER touches vendor.Operations_Forecast, its lookups, the 12 views or
--                  vendor.Operations_Forecast_Archive.
-- GUARDS           Refuses, changing nothing, unless ALL of these hold:
--                    * BOTH steps 'Mako.DLP.merge_socalgas' and 'Mako.DLP.merge_pge' are ENABLED
--                      in DataLoaderPlatform.core.AdditionalProcesses;
--                    * vendor.API_Info_Log has no row for API ids 3, 6, 7, 8, 9, 10, 11 in the
--                      last 30 days, and those vendor.API_Info rows are inactive;
--                    * no other module still references either object (the eight wrappers must
--                      already be gone: run both DropLegacy scripts first).
-- REVERT           By hand, in this order:
--                    1. re-create the raw table (its 2026-12-16 shape, SoCalGas §13a item 1, with
--                       OperationValue FLOAT after SH1):
--                         CREATE TABLE vendor.Operations_Forecast_Raw
--                         (
--                             Id INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Operations_Forecast_Raw PRIMARY KEY,
--                             API_Log_Id INT, SourceName VARCHAR(150), GroupName VARCHAR(150),
--                             SubgroupName VARCHAR(150), CategoryName VARCHAR(150), CategoryDate VARCHAR(150),
--                             OperationName VARCHAR(150), OperationValue FLOAT
--                         );
--                    2. re-run SH1 (2026-12-16_MakoOperationsForecastShared1_Schema.sql): idempotent;
--                       its part 6 re-creates the patched generic proc;
--                    3. the DropLegacy reverts / SC-H1 for the wrappers.
-- =====================================================================================

SET NOCOUNT ON;
GO

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(2000),
        @Enabled  INT            = 0;

DECLARE @Names TABLE (Name VARCHAR(150) NOT NULL PRIMARY KEY);

INSERT INTO @Names (Name)
    VALUES ('SoCalGas Daily Operations'), ('SoCalGas Daily Operations (Hourly)'), ('SoCalGas Maintenance Impact'),
           ('PG&E Storage Activity Actual'), ('PG&E Storage Activity Forecast'),
           ('PG&E Supply & Demand Actual'), ('PG&E Supply & Demand Forecast');

IF (DB_ID(N'DataLoaderPlatform') IS NULL)
    BEGIN
        SET @Problems += N' Database DataLoaderPlatform is not reachable to confirm the merge steps.';
    END
ELSE
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(DISTINCT ProcessText)
                  FROM DataLoaderPlatform.core.AdditionalProcesses
                  WHERE ProcessText IN (N''Mako.DLP.merge_socalgas'', N''Mako.DLP.merge_pge'')
                    AND Enabled = 1;',
            N'@n INT OUTPUT',
            @n = @Enabled OUTPUT;

        IF (@Enabled <> 2)
            BEGIN
                SET @Problems += N' Both steps Mako.DLP.merge_socalgas and Mako.DLP.merge_pge must be enabled (both modules switched).';
            END
    END

IF ((
        SELECT COUNT(*)
            FROM vendor.API_Info AS a
                JOIN @Names AS n
                    ON n.Name = a.Name
    ) <> 7)
    BEGIN
        SET @Problems += N' The seven legacy vendor.API_Info rows (ids 3, 6-11) do not all resolve by name.';
    END

SELECT @Bad = STRING_AGG(CONCAT(a.Id, N' ', a.Name), N'; ')
    FROM vendor.API_Info AS a
        JOIN @Names AS n
            ON n.Name = a.Name
    WHERE a.IsActive = 1;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Legacy API rows are active: ', @Bad, N'.');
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
        SET @Problems += CONCAT(N' Legacy rows logged within the last 30 days: ', @Bad, N'.');
    END

SELECT @Bad = STRING_AGG(CONCAT(OBJECT_SCHEMA_NAME(d.referencing_id), N'.', OBJECT_NAME(d.referencing_id)), N', ')
    FROM sys.sql_expression_dependencies AS d
    WHERE d.referenced_id IN (OBJECT_ID(N'vendor.usp_Operations_Forecast_Process_Raw'), OBJECT_ID(N'vendor.Operations_Forecast_Raw'))
      AND d.referencing_id NOT IN (OBJECT_ID(N'vendor.usp_Operations_Forecast_Process_Raw'));

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Still referenced by: ', @Bad, N' (run both DropLegacy scripts first).');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'Shared legacy drop refused, nothing dropped:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

DROP PROCEDURE IF EXISTS vendor.usp_Operations_Forecast_Process_Raw;
GO

DROP TABLE IF EXISTS vendor.Operations_Forecast_Raw;
GO

PRINT N'Shared legacy drop: vendor.usp_Operations_Forecast_Process_Raw and vendor.Operations_Forecast_Raw are dropped.';
GO

SET NOEXEC OFF;
GO
