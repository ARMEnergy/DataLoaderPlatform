USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH3b REVERT - restores the four legacy forecast procs that EH3b
-- (2026-12-17_MakoErcotForecastSwap.sql) patches, to their production definitions as captured
-- read-only on 2026-12-17 (scratchpad\probes\ERCOT\verify\defs_exact\, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER            Only to undo EH3b's proc patches. Not part of the forward runbook (§9.7 keeps the
--                  patched procs for a rollback). Use this only if a patched proc itself is faulty.
-- WHAT IT CHANGES  CREATE OR ALTER of the four procs, nothing else, in ONE transaction. The SWAP stays
--                  (§9.7: undoing a swap is not planned): the tables keep PostedRepeatFlag in their PK
--                  and the DLP columns. The restored procs run against them:
--                  - inserts omit PostedRepeatFlag, so it defaults to 0;
--                  - each MERGE matches on the legacy key without PostedRepeatFlag, so on a fall-back
--                    day the legacy's one hour-01 posting matches BOTH stored postings (flag 0 and 1)
--                    and overwrites the CST posting with its values (E2 returns for any day the legacy
--                    re-reads);
--                  - the Weather Zone proc's bare "<>" returns (a change to or from NULL never updates);
--                  - legacy writes leave IsDLP and dlp_last_update as they find them.
--                  The bodies are verbatim from the capture; only "CREATE" became "CREATE OR ALTER".
-- GUARD            Refuses (RAISERROR + NOEXEC), changing nothing, if a transaction is already open in
--                  the session, or unless each proc is EH3b-patched (DLP_ERCOT_EH3b in its text) or
--                  already this revert's text. An error in any batch rolls everything back (XACT_ABORT)
--                  and stops the rest. Post-check: each stored text must hash to this revert's text,
--                  else ROLLBACK and THROW 51739; only then COMMIT.
-- RE-RUNNABLE      Yes. To re-apply the patches, re-run EH3b (idempotent; its drift guard accepts
--                  the restored text).
-- The marker DLP_ERCOT_EH3b on the tables stays: the swap it marks is not reverted.
-- Each proc batch below is exactly the captured definition (only CREATE -> CREATE OR ALTER);
-- this header is its own batch so that no comment is stored in a definition.
-- =====================================================================================
GO
SET IMPLICIT_TRANSACTIONS OFF;
SET XACT_ABORT ON;

DECLARE @Bad NVARCHAR(MAX);

SELECT @Bad = STRING_AGG(e.ProcName, N', ')
    FROM (
        VALUES (N'staging.usp_ERCOT_LF_By_Model_Study_Area_Process', 0x0063B4F894257A717C67E0DF969EB87BE66E7AE49AD6D51570FF9757B9704752),
               (N'staging.usp_ERCOT_LF_By_Model_Weather_Zone_Process', 0xB009F87DAA008BFE13F3335B07F4695DF42EC69FFC248B1A630F18F0FF783F6F),
               (N'staging.usp_ERCOT_WPP_Hourly_Actual_Forecast_Geo_Process', 0x0B2DAA065E7C7747C2100E1FD2A985DDCF6031CF5A1C131A0B53FFDA76CE3531),
               (N'staging.usp_ERCOT_SPP_Hourly_Actual_Forecast_Geo_Process', 0x83DAC9FEE4AD2BA86E85C0BB6F25A461CF6220D888635BCE4DA326491F6313E5)
    ) AS e (ProcName, RevertedSha256)
        LEFT JOIN sys.sql_modules AS m
            ON m.object_id = OBJECT_ID(e.ProcName)
    WHERE m.object_id IS NULL
       OR (m.definition NOT LIKE N'%DLP_ERCOT_EH3b%'
           AND HASHBYTES('SHA2_256', m.definition) <> e.RevertedSha256);

IF (@@TRANCOUNT > 0)
    BEGIN
        RAISERROR(N'EH3b revert refused: a transaction is already open in this session. Commit or roll it back, then re-run. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE IF (@Bad IS NOT NULL)
    BEGIN
        RAISERROR(N'EH3b revert refused: missing, or neither EH3b-patched nor already reverted (changed by someone else?): %s. Nothing changed.', 16, 1, @Bad);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        BEGIN TRANSACTION;
    END
GO
CREATE OR ALTER PROCEDURE [staging].[usp_ERCOT_LF_By_Model_Study_Area_Process]
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 27	

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC
			
			;WITH Base AS (
				SELECT Id,
                       RecordDate,
                       API_Log_Id,
                       CAST(PostedDateTime AS SMALLDATETIME) PostedDateTime,
                       CAST(DeliveryDate AS DATE) DeliveryDate,
                       CAST(REPLACE(HourEnding, ':00', '') AS TINYINT) HourEnding,
                       CAST(Valley AS FLOAT) Valley,
                       Model,
                       CASE WHEN DSTFlag = 'True' THEN 1 ELSE 0 END DSTFlag
					FROM staging.ERCOT_LF_By_Model_Study_Area
					WHERE API_Log_Id = @API_Log_Id
			),
			MaxId AS (
				SELECT PostedDateTime, DeliveryDate, HourEnding, Model, DSTFlag, MAX(Id) Max_Id
					FROM Base
					GROUP BY PostedDateTime, DeliveryDate, HourEnding, Model, DSTFlag
			),
			Src AS (
				SELECT B.RecordDate,
                       B.API_Log_Id,
                       B.PostedDateTime,
                       B.DeliveryDate,
                       B.HourEnding,
                       B.Valley,
                       B.Model,
                       B.DSTFlag
					FROM Base B
						 JOIN MaxId M ON B.Id = M.Max_Id
			)
			MERGE INTO ercot.LF_By_Model_Study_Area D
			USING Src S ON D.PostedDateTime = S.PostedDateTime AND D.DeliveryDate = S.DeliveryDate AND D.HourEnding = S.HourEnding AND D.Model = S.Model AND D.DSTFlag = S.DSTFlag
			WHEN NOT MATCHED THEN 
			INSERT
				(RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding, Valley, Model, DSTFlag)
			VALUES
				(S.RecordDate, S.API_Log_Id, S.PostedDateTime, S.DeliveryDate, S.HourEnding, S.Valley, S.Model, S.DSTFlag)
			WHEN MATCHED AND	D.Valley <> S.Valley
			THEN UPDATE SET Valley = S.Valley,
							API_Log_Id = S.API_Log_Id,
							RecordDate = S.RecordDate;

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.ERCOT_LF_By_Model_Study_Area R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END

GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH3b revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER PROCEDURE staging.usp_ERCOT_LF_By_Model_Weather_Zone_Process
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 28	

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC
			;WITH Base AS (
				SELECT Id,
                       RecordDate,
                       API_Log_Id,
                       CAST(PostedDateTime AS SMALLDATETIME) PostedDateTime,
                       CAST(DeliveryDate AS DATE) DeliveryDate,
                       CAST(REPLACE(HourEnding, ':00', '') AS TINYINT) HourEnding,
                       CAST(Coast AS FLOAT) Coast,
                       CAST(East AS FLOAT) East,
                       CAST(FarWest AS FLOAT) FarWest,
                       CAST(North AS FLOAT) North,
                       CAST(NorthCentral AS FLOAT) NorthCentral,
                       CAST(SouthCentral AS FLOAT) SouthCentral,
                       CAST(Southern AS FLOAT) Southern,
                       CAST(West AS FLOAT) West,
                       CAST(SystemTotal AS FLOAT) SystemTotal,
                       Model,
                       CASE WHEN InUseFlag = 'True' THEN 1 ELSE 0 END InUseFlag,
                       CASE WHEN DSTFlag = 'True' THEN 1 ELSE 0 END DSTFlag
					FROM staging.ERCOT_LF_By_Model_Weather_Zone
					WHERE API_Log_Id = @API_Log_Id
			),
			MaxId AS (
				SELECT PostedDateTime, DeliveryDate, HourEnding, Model, DSTFlag, MAX(Id) Max_Id
					FROM Base
					GROUP BY PostedDateTime, DeliveryDate, HourEnding, Model, DSTFlag
			),
			Src AS (
				SELECT B.Id,
					   B.RecordDate,
					   B.API_Log_Id,
					   B.PostedDateTime,
					   B.DeliveryDate,
					   B.HourEnding,
					   B.Coast,
					   B.East,
					   B.FarWest,
					   B.North,
					   B.NorthCentral,
					   B.SouthCentral,
					   B.Southern,
					   B.West,
					   B.SystemTotal,
					   B.Model,
					   B.InUseFlag,
					   B.DSTFlag
					FROM Base B
						 JOIN MaxId M ON B.Id = M.Max_Id
			)

			MERGE INTO ercot.LF_By_Model_Weather_Zone D
			USING Src S ON D.PostedDateTime = S.PostedDateTime AND D.DeliveryDate = S.DeliveryDate AND D.HourEnding = S.HourEnding AND D.Model = S.Model AND D.DSTFlag = S.DSTFlag
			WHEN NOT MATCHED THEN 
			INSERT
				(RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding, Coast, East, FarWest, North, NorthCentral, SouthCentral, Southern, West, SystemTotal, 
				Model, InUseFlag, DSTFlag)
			VALUES
				(S.RecordDate, S.API_Log_Id, S.PostedDateTime, S.DeliveryDate, S.HourEnding, S.Coast, S.East, S.FarWest, S.North, S.NorthCentral, S.SouthCentral, S.Southern, S.West, S.SystemTotal, 
				S.Model, S.InUseFlag, S.DSTFlag)
			WHEN MATCHED AND	D.Coast <> S.Coast OR
								D.East <> S.East OR
								D.FarWest <> S.FarWest OR
								D.North <> S.North OR
								D.NorthCentral <> S.NorthCentral OR
								D.SouthCentral <> S.SouthCentral OR
								D.Southern <> S.Southern OR
								D.West <> S.West OR
								D.SystemTotal <> S.SystemTotal OR
								D.Model <> S.Model OR
								D.InUseFlag <> S.InUseFlag
			THEN UPDATE SET RecordDate = S.RecordDate,
							API_Log_Id = S.API_Log_Id,
							PostedDateTime = S.PostedDateTime,
							DeliveryDate = S.DeliveryDate,
							HourEnding = S.HourEnding,
							Coast = S.Coast,
							East = S.East,
							FarWest = S.FarWest,
							North = S.North,
							NorthCentral = S.NorthCentral,
							SouthCentral = S.SouthCentral,
							Southern = S.Southern,
							West = S.West,
							SystemTotal = S.SystemTotal,
							Model = S.Model,
							InUseFlag = S.InUseFlag;
			

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.ERCOT_LF_By_Model_Weather_Zone R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END

GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH3b revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER PROCEDURE staging.usp_ERCOT_WPP_Hourly_Actual_Forecast_Geo_Process
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 29	

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC
			
			
			;WITH Src_Base AS (
				SELECT	Id,
						RecordDate,
						API_Log_Id,
						CAST(PostedDateTime AS DATETIME) PostedDateTime,
						CAST(DeliveryDate AS DATE) DeliveryDate,
						CAST(HourEnding AS TINYINT) HourEnding,
						CAST(GenSystemWide AS FLOAT) GenSystemWide,
						CAST(COPHSLSystemWide AS FLOAT) COPHSLSystemWide,
						CAST(STWPFSystemWide AS FLOAT) STWPFSystemWide,
						CAST(WGRPPSystemWide AS FLOAT) WGRPPSystemWide,
						CAST(GenPanhandle AS FLOAT) GenPanhandle,
						CAST(COPHSLPanhandle AS FLOAT) COPHSLPanhandle,
						CAST(STWPFPanhandle AS FLOAT) STWPFPanhandle,
						CAST(WGRPPPanhandle AS FLOAT) WGRPPPanhandle,
						CAST(GenCoastal AS FLOAT) GenCoastal,
						CAST(COPHSLCoastal AS FLOAT) COPHSLCoastal,
						CAST(STWPFCoastal AS FLOAT) STWPFCoastal,
						CAST(WGRPPCoastal AS FLOAT) WGRPPCoastal,
						CAST(GenSouth AS FLOAT) GenSouth,
						CAST(COPHSLSouth AS FLOAT) COPHSLSouth,
						CAST(STWPFSouth AS FLOAT) STWPFSouth,
						CAST(WGRPPSouth AS FLOAT) WGRPPSouth,
						CAST(GenWest AS FLOAT) GenWest,
						CAST(COPHSLWest AS FLOAT) COPHSLWest,
						CAST(STWPFWest AS FLOAT) STWPFWest,
						CAST(WGRPPWest AS FLOAT) WGRPPWest,
						CAST(GenNorth AS FLOAT) GenNorth,
						CAST(COPHSLNorth AS FLOAT) COPHSLNorth,
						CAST(STWPFNorth AS FLOAT) STWPFNorth,
						CAST(WGRPPNorth AS FLOAT) WGRPPNorth,
						CAST(HSLSystemWide AS FLOAT) HSLSystemWide,
						CASE WHEN DSTFlag = 'True' THEN 1 ELSE 0 END DSTFlag	
					FROM staging.ERCOT_WPP_Hourly_Actual_Forecast_Geo
					WHERE	API_Log_Id = @API_Log_Id
			),
			Src_Max AS (
				SELECT PostedDateTime, DeliveryDate, HourEnding, DSTFlag, MAX(Id) Max_Id
					FROM Src_Base
					GROUP BY PostedDateTime, DeliveryDate, HourEnding, DSTFlag
			),
			Src AS (
				SELECT B.Id,
                       B.RecordDate,
                       B.API_Log_Id,
                       B.PostedDateTime,
                       B.DeliveryDate,
                       B.HourEnding,
                       B.GenSystemWide,
                       B.COPHSLSystemWide,
                       B.STWPFSystemWide,
                       B.WGRPPSystemWide,
                       B.GenPanhandle,
                       B.COPHSLPanhandle,
                       B.STWPFPanhandle,
                       B.WGRPPPanhandle,
                       B.GenCoastal,
                       B.COPHSLCoastal,
                       B.STWPFCoastal,
                       B.WGRPPCoastal,
                       B.GenSouth,
                       B.COPHSLSouth,
                       B.STWPFSouth,
                       B.WGRPPSouth,
                       B.GenWest,
                       B.COPHSLWest,
                       B.STWPFWest,
                       B.WGRPPWest,
                       B.GenNorth,
                       B.COPHSLNorth,
                       B.STWPFNorth,
                       B.WGRPPNorth,
                       B.HSLSystemWide,
                       B.DSTFlag
					FROM Src_Base B
						 JOIN Src_Max M ON B.Id = M.Max_Id
			)


			MERGE INTO ercot.WPP_Hourly_Actual_Forecast_Geo D
			USING Src S ON D.PostedDateTime = S.PostedDateTime AND D.DeliveryDate = S.DeliveryDate AND S.HourEnding = D.HourEnding AND D.DSTFlag = S.DSTFlag
			WHEN NOT MATCHED THEN 
			INSERT
				(RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding, GenSystemWide, COPHSLSystemWide, STWPFSystemWide, WGRPPSystemWide, GenPanhandle, COPHSLPanhandle, STWPFPanhandle, 
				 WGRPPPanhandle, GenCoastal, COPHSLCoastal, STWPFCoastal, WGRPPCoastal, GenSouth, COPHSLSouth, STWPFSouth, WGRPPSouth, GenWest, COPHSLWest, STWPFWest, WGRPPWest, GenNorth, COPHSLNorth, 
				 STWPFNorth, WGRPPNorth, HSLSystemWide, DSTFlag)
			VALUES
				(S.RecordDate, S.API_Log_Id, S.PostedDateTime, S.DeliveryDate, S.HourEnding, S.GenSystemWide, S.COPHSLSystemWide, S.STWPFSystemWide, S.WGRPPSystemWide, S.GenPanhandle, 
				S.COPHSLPanhandle, S.STWPFPanhandle, S.WGRPPPanhandle, S.GenCoastal, S.COPHSLCoastal, S.STWPFCoastal, S.WGRPPCoastal, S.GenSouth, S.COPHSLSouth, S.STWPFSouth, S.WGRPPSouth, 
				S.GenWest, S.COPHSLWest, S.STWPFWest, S.WGRPPWest, S.GenNorth, S.COPHSLNorth, S.STWPFNorth, S.WGRPPNorth, S.HSLSystemWide, S.DSTFlag)
			WHEN MATCHED AND	ISNULL(D.GenSystemWide, -1) <> ISNULL(S.GenSystemWide, -1) OR
								ISNULL(D.COPHSLSystemWide, -1) <> ISNULL(S.COPHSLSystemWide, -1) OR
								ISNULL(D.STWPFSystemWide, -1) <> ISNULL(S.STWPFSystemWide, -1) OR
								ISNULL(D.WGRPPSystemWide, -1) <> ISNULL(S.WGRPPSystemWide, -1) OR
								ISNULL(D.GenPanhandle, -1) <> ISNULL(S.GenPanhandle, -1) OR
								ISNULL(D.COPHSLPanhandle, -1) <> ISNULL(S.COPHSLPanhandle, -1) OR
								ISNULL(D.STWPFPanhandle, -1) <> ISNULL(S.STWPFPanhandle, -1) OR
								ISNULL(D.WGRPPPanhandle, -1) <> ISNULL(S.WGRPPPanhandle, -1) OR
								ISNULL(D.GenCoastal, -1) <> ISNULL(S.GenCoastal, -1) OR
								ISNULL(D.COPHSLCoastal, -1) <> ISNULL(S.COPHSLCoastal, -1) OR
								ISNULL(D.STWPFCoastal, -1) <> ISNULL(S.STWPFCoastal, -1) OR
								ISNULL(D.WGRPPCoastal, -1) <> ISNULL(S.WGRPPCoastal, -1) OR
								ISNULL(D.GenSouth, -1) <> ISNULL(S.GenSouth, -1) OR
								ISNULL(D.COPHSLSouth, -1) <> ISNULL(S.COPHSLSouth, -1) OR
								ISNULL(D.STWPFSouth, -1) <> ISNULL(S.STWPFSouth, -1) OR
								ISNULL(D.WGRPPSouth, -1) <> ISNULL(S.WGRPPSouth, -1) OR
								ISNULL(D.GenWest, -1) <> ISNULL(S.GenWest, -1) OR
								ISNULL(D.COPHSLWest, -1) <> ISNULL(S.COPHSLWest, -1) OR
								ISNULL(D.STWPFWest, -1) <> ISNULL(S.STWPFWest, -1) OR
								ISNULL(D.WGRPPWest, -1) <> ISNULL(S.WGRPPWest, -1) OR
								ISNULL(D.GenNorth, -1) <> ISNULL(S.GenNorth, -1) OR
								ISNULL(D.COPHSLNorth, -1) <> ISNULL(S.COPHSLNorth, -1) OR
								ISNULL(D.STWPFNorth, -1) <> ISNULL(S.STWPFNorth, -1) OR
								ISNULL(D.WGRPPNorth, -1) <> ISNULL(S.WGRPPNorth, -1) OR
								ISNULL(D.HSLSystemWide, -1) <> ISNULL(S.HSLSystemWide, -1)
				THEN UPDATE SET RecordDate = S.RecordDate,
								API_Log_Id = S.API_Log_Id,
								GenSystemWide = S.GenSystemWide,
								COPHSLSystemWide = S.COPHSLSystemWide,
								STWPFSystemWide = S.STWPFSystemWide,
								WGRPPSystemWide = S.WGRPPSystemWide,
								GenPanhandle = S.GenPanhandle,
								COPHSLPanhandle = S.COPHSLPanhandle,
								STWPFPanhandle = S.STWPFPanhandle,
								WGRPPPanhandle = S.WGRPPPanhandle,
								GenCoastal = S.GenCoastal,
								COPHSLCoastal = S.COPHSLCoastal,
								STWPFCoastal = S.STWPFCoastal,
								WGRPPCoastal = S.WGRPPCoastal,
								GenSouth = S.GenSouth,
								COPHSLSouth = S.COPHSLSouth,
								STWPFSouth = S.STWPFSouth,
								WGRPPSouth = S.WGRPPSouth,
								GenWest = S.GenWest,
								COPHSLWest = S.COPHSLWest,
								STWPFWest = S.STWPFWest,
								WGRPPWest = S.WGRPPWest,
								GenNorth = S.GenNorth,
								COPHSLNorth = S.COPHSLNorth,
								STWPFNorth = S.STWPFNorth,
								WGRPPNorth = S.WGRPPNorth,
								HSLSystemWide = S.HSLSystemWide;

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.ERCOT_WPP_Hourly_Actual_Forecast_Geo R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END

GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH3b revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER PROCEDURE staging.usp_ERCOT_SPP_Hourly_Actual_Forecast_Geo_Process
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 30	

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC
					
			;WITH Base AS (
				SELECT Id,
                       RecordDate,
                       API_Log_Id,
                       CAST(PostedDateTime AS DATETIME) PostedDateTime,
                       CAST(DeliveryDate AS DATE) DeliveryDate,
                       CAST(HourEnding AS  TINYINT) HourEnding,
                       CAST(GenSystemWide AS FLOAT) GenSystemWide,
                       CAST(COPHSLSystemWide AS FLOAT) COPHSLSystemWide,
                       CAST(STPPFSystemWide AS FLOAT) STPPFSystemWide,
                       CAST(PVGRPPSystemWide AS FLOAT) PVGRPPSystemWide,
                       CAST(GenCenterWest AS FLOAT) GenCenterWest,
                       CAST(COPHSLCenterWest AS FLOAT) COPHSLCenterWest,
                       CAST(STPPFCenterWest AS FLOAT) STPPFCenterWest,
                       CAST(PVGRPPCenterWest AS FLOAT) PVGRPPCenterWest,
                       CAST(GenNorthWest AS FLOAT) GenNorthWest,
                       CAST(COPHSLNorthWest AS FLOAT) COPHSLNorthWest,
                       CAST(STPPFNorthWest AS FLOAT) STPPFNorthWest,
                       CAST(PVGRPPNorthWest AS FLOAT) PVGRPPNorthWest,
                       CAST(GenFarWest AS FLOAT) GenFarWest,
                       CAST(COPHSLFarWest AS FLOAT) COPHSLFarWest,
                       CAST(STPPFFarWest AS FLOAT) STPPFFarWest,
                       CAST(PVGRPPFarWest AS FLOAT) PVGRPPFarWest,
                       CAST(GenFarEast AS FLOAT) GenFarEast,
                       CAST(COPHSLFarEast AS FLOAT) COPHSLFarEast,
                       CAST(STPPFFarEast AS FLOAT) STPPFFarEast,
                       CAST(PVGRPPFarEast AS FLOAT) PVGRPPFarEast,
                       CAST(GenSouthEast AS FLOAT) GenSouthEast,
                       CAST(COPHSLSouthEast AS FLOAT) COPHSLSouthEast,
                       CAST(STPPFSouthEast AS FLOAT) STPPFSouthEast,
                       CAST(PVGRPPSouthEast AS FLOAT) PVGRPPSouthEast,
                       CAST(GenCenterEast AS FLOAT) GenCenterEast,
                       CAST(COPHSLCenterEast AS FLOAT) COPHSLCenterEast,
                       CAST(STPPFCenterEast AS FLOAT) STPPFCenterEast,
                       CAST(PVGRPPCenterEast AS FLOAT) PVGRPPCenterEast,
                       CAST(HSLSystemWide AS FLOAT) HSLSystemWide,
                       CASE WHEN DSTFlag = 'True' THEN 1 ELSE 0 END DSTFlag
					FROM staging.ERCOT_SPP_Hourly_Actual_Forecast_Geo
					WHERE API_Log_Id = @API_Log_Id
			),
			MaxId AS (
				SELECT PostedDateTime, DeliveryDate, HourEnding, DSTFlag, MAX(Id) Max_Id
					FROM Base
					GROUP BY PostedDateTime, DeliveryDate, HourEnding, DSTFlag
			),
			Src AS (
				SELECT B.Id,
                       B.RecordDate,
                       B.API_Log_Id,
                       B.PostedDateTime,
                       B.DeliveryDate,
                       B.HourEnding,
                       B.GenSystemWide,
                       B.COPHSLSystemWide,
                       B.STPPFSystemWide,
                       B.PVGRPPSystemWide,
                       B.GenCenterWest,
                       B.COPHSLCenterWest,
                       B.STPPFCenterWest,
                       B.PVGRPPCenterWest,
                       B.GenNorthWest,
                       B.COPHSLNorthWest,
                       B.STPPFNorthWest,
                       B.PVGRPPNorthWest,
                       B.GenFarWest,
                       B.COPHSLFarWest,
                       B.STPPFFarWest,
                       B.PVGRPPFarWest,
                       B.GenFarEast,
                       B.COPHSLFarEast,
                       B.STPPFFarEast,
                       B.PVGRPPFarEast,
                       B.GenSouthEast,
                       B.COPHSLSouthEast,
                       B.STPPFSouthEast,
                       B.PVGRPPSouthEast,
                       B.GenCenterEast,
                       B.COPHSLCenterEast,
                       B.STPPFCenterEast,
                       B.PVGRPPCenterEast,
                       B.HSLSystemWide,
                       B.DSTFlag
					FROM Base B
						 JOIN MaxId M ON B.Id = M.Max_Id
			)

			MERGE INTO ercot.SPP_Hourly_Actual_Forecast_Geo D
			USING Src S ON D.PostedDateTime = S.PostedDateTime AND D.DeliveryDate = S.DeliveryDate AND D.HourEnding = S.HourEnding AND D.DSTFlag = S.DSTFlag
			WHEN NOT MATCHED THEN 
			INSERT
			(
				RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding, GenSystemWide, COPHSLSystemWide, STPPFSystemWide, PVGRPPSystemWide, GenCenterWest, 
				COPHSLCenterWest, STPPFCenterWest, PVGRPPCenterWest, GenNorthWest, COPHSLNorthWest, STPPFNorthWest, PVGRPPNorthWest, GenFarWest, COPHSLFarWest, STPPFFarWest, 
				PVGRPPFarWest, GenFarEast, COPHSLFarEast, STPPFFarEast, PVGRPPFarEast, GenSouthEast, COPHSLSouthEast, STPPFSouthEast, PVGRPPSouthEast, GenCenterEast, 
				COPHSLCenterEast, STPPFCenterEast, PVGRPPCenterEast, HSLSystemWide, DSTFlag
			)
			VALUES
			(
				S.RecordDate, S. API_Log_Id, S. PostedDateTime, S. DeliveryDate, S. HourEnding, S. GenSystemWide, S. COPHSLSystemWide, S. STPPFSystemWide, S. PVGRPPSystemWide, S. GenCenterWest,
				S.COPHSLCenterWest, S. STPPFCenterWest, S. PVGRPPCenterWest, S. GenNorthWest, S. COPHSLNorthWest, S. STPPFNorthWest, S. PVGRPPNorthWest, S. GenFarWest, S. COPHSLFarWest, S. STPPFFarWest,
				S.PVGRPPFarWest, S. GenFarEast, S. COPHSLFarEast, S. STPPFFarEast, S. PVGRPPFarEast, S. GenSouthEast, S. COPHSLSouthEast, S. STPPFSouthEast, S. PVGRPPSouthEast, S. GenCenterEast,
				S.COPHSLCenterEast, S. STPPFCenterEast, S. PVGRPPCenterEast, S. HSLSystemWide, S. DSTFlag
			)
			WHEN MATCHED AND	ISNULL(D.GenSystemWide, -1) <> ISNULL(S.GenSystemWide, -1) OR
								ISNULL(D.COPHSLSystemWide, -1) <> ISNULL(S.COPHSLSystemWide, -1) OR
								ISNULL(D.STPPFSystemWide, -1) <> ISNULL(S.STPPFSystemWide, -1) OR
								ISNULL(D.PVGRPPSystemWide, -1) <> ISNULL(S.PVGRPPSystemWide, -1) OR
								ISNULL(D.GenCenterWest, -1) <> ISNULL(S.GenCenterWest, -1) OR
								ISNULL(D.COPHSLCenterWest, -1) <> ISNULL(S.COPHSLCenterWest, -1) OR
								ISNULL(D.STPPFCenterWest, -1) <> ISNULL(S.STPPFCenterWest, -1) OR
								ISNULL(D.PVGRPPCenterWest, -1) <> ISNULL(S.PVGRPPCenterWest, -1) OR
								ISNULL(D.GenNorthWest, -1) <> ISNULL(S.GenNorthWest, -1) OR
								ISNULL(D.COPHSLNorthWest, -1) <> ISNULL(S.COPHSLNorthWest, -1) OR
								ISNULL(D.STPPFNorthWest, -1) <> ISNULL(S.STPPFNorthWest, -1) OR
								ISNULL(D.PVGRPPNorthWest, -1) <> ISNULL(S.PVGRPPNorthWest, -1) OR
								ISNULL(D.GenFarWest, -1) <> ISNULL(S.GenFarWest, -1) OR
								ISNULL(D.COPHSLFarWest, -1) <> ISNULL(S.COPHSLFarWest, -1) OR
								ISNULL(D.STPPFFarWest, -1) <> ISNULL(S.STPPFFarWest, -1) OR
								ISNULL(D.PVGRPPFarWest, -1) <> ISNULL(S.PVGRPPFarWest, -1) OR
								ISNULL(D.GenFarEast, -1) <> ISNULL(S.GenFarEast, -1) OR
								ISNULL(D.COPHSLFarEast, -1) <> ISNULL(S.COPHSLFarEast, -1) OR
								ISNULL(D.STPPFFarEast, -1) <> ISNULL(S.STPPFFarEast, -1) OR
								ISNULL(D.PVGRPPFarEast, -1) <> ISNULL(S.PVGRPPFarEast, -1) OR
								ISNULL(D.GenSouthEast, -1) <> ISNULL(S.GenSouthEast, -1) OR
								ISNULL(D.COPHSLSouthEast, -1) <> ISNULL(S.COPHSLSouthEast, -1) OR
								ISNULL(D.STPPFSouthEast, -1) <> ISNULL(S.STPPFSouthEast, -1) OR
								ISNULL(D.PVGRPPSouthEast, -1) <> ISNULL(S.PVGRPPSouthEast, -1) OR
								ISNULL(D.GenCenterEast, -1) <> ISNULL(S.GenCenterEast, -1) OR
								ISNULL(D.COPHSLCenterEast, -1) <> ISNULL(S.COPHSLCenterEast, -1) OR
								ISNULL(D.STPPFCenterEast, -1) <> ISNULL(S.STPPFCenterEast, -1) OR
								ISNULL(D.PVGRPPCenterEast, -1) <> ISNULL(S.PVGRPPCenterEast, -1) OR
								ISNULL(D.HSLSystemWide, -1) <> ISNULL(S.HSLSystemWide, -1) 
			THEN UPDATE SET RecordDate = S.RecordDate,
							API_Log_Id = S.API_Log_Id,
							GenSystemWide = S.GenSystemWide,
							COPHSLSystemWide = S.COPHSLSystemWide,
							STPPFSystemWide = S.STPPFSystemWide,
							PVGRPPSystemWide = S.PVGRPPSystemWide,
							GenCenterWest = S.GenCenterWest,
							COPHSLCenterWest = S.COPHSLCenterWest,
							STPPFCenterWest = S.STPPFCenterWest,
							PVGRPPCenterWest = S.PVGRPPCenterWest,
							GenNorthWest = S.GenNorthWest,
							COPHSLNorthWest = S.COPHSLNorthWest,
							STPPFNorthWest = S.STPPFNorthWest,
							PVGRPPNorthWest = S.PVGRPPNorthWest,
							GenFarWest = S.GenFarWest,
							COPHSLFarWest = S.COPHSLFarWest,
							STPPFFarWest = S.STPPFFarWest,
							PVGRPPFarWest = S.PVGRPPFarWest,
							GenFarEast = S.GenFarEast,
							COPHSLFarEast = S.COPHSLFarEast,
							STPPFFarEast = S.STPPFFarEast,
							PVGRPPFarEast = S.PVGRPPFarEast,
							GenSouthEast = S.GenSouthEast,
							COPHSLSouthEast = S.COPHSLSouthEast,
							STPPFSouthEast = S.STPPFSouthEast,
							PVGRPPSouthEast = S.PVGRPPSouthEast,
							GenCenterEast = S.GenCenterEast,
							COPHSLCenterEast = S.COPHSLCenterEast,
							STPPFCenterEast = S.STPPFCenterEast,
							PVGRPPCenterEast = S.PVGRPPCenterEast,
							HSLSystemWide = S.HSLSystemWide;

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.ERCOT_SPP_Hourly_Actual_Forecast_Geo R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END

GO

-- -------------------------------------------------------------------------------------
-- Post-check: every proc now holds exactly this revert's text; only then COMMIT.
-- -------------------------------------------------------------------------------------
DECLARE @Wrong NVARCHAR(MAX),
        @Msg   NVARCHAR(2048);

SELECT @Wrong = STRING_AGG(e.ProcName, N', ')
    FROM (
        VALUES (N'staging.usp_ERCOT_LF_By_Model_Study_Area_Process', 0x0063B4F894257A717C67E0DF969EB87BE66E7AE49AD6D51570FF9757B9704752),
               (N'staging.usp_ERCOT_LF_By_Model_Weather_Zone_Process', 0xB009F87DAA008BFE13F3335B07F4695DF42EC69FFC248B1A630F18F0FF783F6F),
               (N'staging.usp_ERCOT_WPP_Hourly_Actual_Forecast_Geo_Process', 0x0B2DAA065E7C7747C2100E1FD2A985DDCF6031CF5A1C131A0B53FFDA76CE3531),
               (N'staging.usp_ERCOT_SPP_Hourly_Actual_Forecast_Geo_Process', 0x83DAC9FEE4AD2BA86E85C0BB6F25A461CF6220D888635BCE4DA326491F6313E5)
    ) AS e (ProcName, RevertedSha256)
        LEFT JOIN sys.sql_modules AS m
            ON m.object_id = OBJECT_ID(e.ProcName)
    WHERE m.object_id IS NULL
       OR HASHBYTES('SHA2_256', m.definition) <> e.RevertedSha256;

IF (@@TRANCOUNT = 0)
    BEGIN
        THROW 51739, N'EH3b revert FAILED: an error above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 1;
    END
ELSE IF (@Wrong IS NOT NULL)
    BEGIN
        ROLLBACK TRANSACTION;
        SET @Msg = CONCAT(N'EH3b revert POST-CHECK FAILED, rolled back: stored text would differ from the capture for ', @Wrong, N'. Was this file re-saved by an editor that strips whitespace?');
        THROW 51739, @Msg, 1;
    END
ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT N'EH3b revert: the four forecast procs restored to the 2026-12-17 definitions (byte-identical apart from CREATE OR ALTER).';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
