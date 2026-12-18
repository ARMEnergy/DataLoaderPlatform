USE [Mako];
GO

-- =====================================================================================
-- SH1 REVERT - restores vendor.usp_Operations_Forecast_Process_Raw to its production definition
-- as captured read-only on 2026-12-16 (scratchpad\opsforecast-baseline-exact\
-- vendor.usp_Operations_Forecast_Process_Raw.sql, hash-verified against sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- WHAT IT CHANGES  CREATE OR ALTER of the generic proc (permissions are kept). The body batch is
--                  the capture verbatim, original layout; only "CREATE" became "CREATE OR ALTER".
--                  The last batch removes the DLP_OF_SH1 marker, so SH2, SH3 and the module
--                  hotfixes refuse until SH1 is re-run.
-- WHAT IT DOES NOT CHANGE
--                  SH1's schema (the six columns, FLOAT, the archive, ParamStyle/ParamHasHour)
--                  stays: the design never reverts schema (§9.11). The restored proc appends
--                  rows with the new columns NULL (IsDLP takes its default 0).
-- RE-RUNNABLE      Yes.
-- GUARD            The first batch refuses while SH3 is in place (marker DLP_OF_SH3: the views
--                  then read ReportDate from the table, and rows the restored proc writes would
--                  show a NULL ReportDate) or while any merge-written row exists (IsDLP = 1: the
--                  restored proc would append a second vintage next to it). Revert SH3 first;
--                  after the switch use the rollback of §9.11 instead, which keeps this proc.
--                  On refusal it raises an error and sets NOEXEC ON; the last batch resets it.
-- =====================================================================================

IF (EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_SH3'
    ))
    BEGIN
        RAISERROR(N'SH1 revert refused: SH3 is in place (marker DLP_OF_SH3). Run the SH3 revert first. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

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
                RAISERROR(N'SH1 revert refused: merge-written rows (IsDLP = 1) exist; the restored proc would append beside them. Use the rollback of design §9.11 instead. Nothing changed.', 16, 1);
                SET NOEXEC ON;
            END
    END
GO

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

--EXEC vendor.usp_SoCalGas_DailyOperations_Process_Raw	

CREATE OR ALTER PROCEDURE [vendor].[usp_Operations_Forecast_Process_Raw]	
	@SourceName VARCHAR(150)
AS
BEGIN
	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT

	SELECT @API_Id = Id
		FROM vendor.API_Info
		WHERE Name = @SourceName

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN		
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC

			-- Merge Source
			;WITH Src AS (
				SELECT DISTINCT SourceName
					FROM vendor.Operations_Forecast_Raw
					WHERE API_Log_Id = @API_Log_Id
			)

			MERGE INTO vendor.Operations_Forecast_Source D
			USING Src S ON D.Name = S.SourceName
			WHEN NOT MATCHED THEN INSERT (Name)
			VALUES (S.SourceName);

			-- Merge Groups
			;WITH Src AS (
				SELECT DISTINCT GroupName
					FROM vendor.Operations_Forecast_Raw
					WHERE API_Log_Id = @API_Log_Id
			)

			MERGE INTO vendor.Operations_Forecast_Group D
			USING Src S ON D.Name = S.GroupName
			WHEN NOT MATCHED THEN INSERT (Name)
			VALUES (S.GroupName);

			-- Merge Subgroups
			;WITH Src AS (
				SELECT DISTINCT G.Id GroupId, SubgroupName
					FROM vendor.Operations_Forecast_Raw R
						 JOIN vendor.Operations_Forecast_Group G ON R.GroupName = G.Name
					WHERE API_Log_Id = @API_Log_Id AND LEN(ISNULL(SubgroupName, '')) > 0
			)

			MERGE INTO vendor.Operations_Forecast_Subgroup D
			USING Src S ON D.Name = S.SubgroupName AND D.GroupId = S.GroupId
			WHEN NOT MATCHED THEN INSERT (GroupId, Name)
			VALUES (S.GroupId, S.SubgroupName);

			-- Merge Categories
			;WITH Src AS (
				SELECT DISTINCT CategoryName
					FROM vendor.Operations_Forecast_Raw
					WHERE API_Log_Id = @API_Log_Id
			)

			MERGE INTO vendor.Operations_Forecast_Category D
			USING Src S ON D.Name = S.CategoryName
			WHEN NOT MATCHED THEN INSERT (Name)
			VALUES (S.CategoryName);

			-- Merge Operations
			;WITH Src AS (
				SELECT DISTINCT OperationName, CASE WHEN OperationName LIKE 'Total %' THEN 1 ELSE 0 END IsTotal
					FROM vendor.Operations_Forecast_Raw
					WHERE API_Log_Id = @API_Log_Id
			)

			MERGE INTO vendor.Operations_Forecast_Operation D
			USING Src S ON D.Name = S.OperationName
			WHEN NOT MATCHED THEN INSERT (Name, IsTotal)
			VALUES (S.OperationName, S.IsTotal);

			INSERT INTO vendor.Operations_Forecast (API_Log_Id, SourceId, GroupId, SubgroupId, CategoryId, CategoryDate, OperationId, OperationValue)				
			SELECT R.API_Log_Id, S.Id, G.Id, SG.Id, C.Id, CAST(R.CategoryDate AS DATE), O.Id, R.OperationValue
				FROM vendor.Operations_Forecast_Raw R
					 JOIN vendor.Operations_Forecast_Source S ON R.SourceName = S.Name
					 JOIN vendor.Operations_Forecast_Group G ON R.GroupName = G.Name
					 JOIN vendor.Operations_Forecast_Category C ON R.CategoryName = C.Name
					 JOIN vendor.Operations_Forecast_Operation O ON R.OperationName = O.Name
					 LEFT JOIN vendor.Operations_Forecast_Subgroup SG ON R.SubgroupName = SG.Name AND G.Id = SG.GroupId
				WHERE R.API_Log_Id = @API_Log_Id

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that's over a month old
	DELETE R
		FROM vendor.Operations_Forecast_Raw R
			 JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE A.IsProcessed = 1 AND A.RecordDate < DATEADD(MONTH, -1, GETDATE())
END
GO

-- The proc is no longer the SH1 version: remove the marker so SH2 / SH3 refuse until SH1 runs again.
IF (EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_SH1'
    ))
    BEGIN
        EXEC sp_dropextendedproperty @name = N'DLP_OF_SH1',
             @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';
    END

PRINT N'SH1 revert: vendor.usp_Operations_Forecast_Process_Raw restored from the 2026-12-16 capture; marker DLP_OF_SH1 removed.';
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
