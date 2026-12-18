USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH1 REVERT - restores the five legacy procs that EH1 (2026-12-17_MakoErcotSmallTables.sql)
-- patches, to their production definitions as captured read-only on 2026-12-17
-- (scratchpad\probes\ERCOT\verify\defs_exact\<schema>.<name>.sql, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER            Only to undo EH1's proc patches. Not part of the forward runbook: the design's
--                  rollback (§9.7) disables the merge step and keeps the patched procs, which are
--                  written to serve a rollback. Use this only if a patched proc itself is faulty.
-- WHAT IT CHANGES  CREATE OR ALTER of the five procs, nothing else, in ONE transaction. EH1's TABLE
--                  changes stay (§9.7 does not revert them), and the restored procs run against them:
--                  - ASL proc: MERGE on (OperatingDay, HourEnding) again (D11). Insert-only, so a
--                    day already held is never touched; a new fall-back day still gets both HE 2 rows.
--                  - Fuel-mix proc: inserts without DSTFlag (the new default 0 applies); MERGE on
--                    GenDateTime alone, insert-only.
--                  - DAM / RTM hub/zone procs: no XACT_ABORT again, and legacy writes leave IsDLP NULL.
--                  - Historical hub/zone raw proc: compares PublishDate again and keeps IsNotFound on a
--                    DocID change (D1/D2 return: documents re-queued every run, a new DocID missed).
--                  The bodies are verbatim from the capture; only "CREATE" became "CREATE OR ALTER".
-- GUARD            Refuses (RAISERROR + NOEXEC), changing nothing, if a transaction is already open in
--                  the session, or unless each proc is either EH1-patched (its text carries
--                  DLP_ERCOT_EH1) or already this revert's text, so a proc someone else changed is
--                  never overwritten. An error in any batch rolls everything back (XACT_ABORT) and
--                  stops the rest. Post-check: each proc's stored text must hash to this revert's text,
--                  else ROLLBACK and THROW 51739; only then COMMIT.
-- RE-RUNNABLE      Yes. EH1 can be run again afterwards; its drift guard accepts the restored text.
-- The table-level marker DLP_ERCOT_EH1 stays: the table changes it marks are not reverted.
-- Each proc batch below is exactly the captured definition (only CREATE -> CREATE OR ALTER);
-- this header is its own batch so that no comment is stored in a definition.
-- =====================================================================================
GO
SET IMPLICIT_TRANSACTIONS OFF;
SET XACT_ABORT ON;

DECLARE @Bad NVARCHAR(MAX);

SELECT @Bad = STRING_AGG(e.ProcName, N', ')
    FROM (
        VALUES (N'staging.usp_ERCOT_Actual_System_Load_by_Forecast_Zone_Process', 0x58B23FED71D0688B89FBB37E224DC87AB360FF499DF9F778B27D0D0DC49300B6),
               (N'staging.usp_ERCOT_Fuel_Mix_Process', 0x88DBB2F95427981E5994E15D7620633F2DBE0EB240B3C24A4119BE638E8E3610),
               (N'staging.usp_ERCOT_DAM_Load_Zone_Hub_Prices_Process', 0x80F56C7C90FDB8F8727B0FBC44F392B67B5780895885B47F55497C7742E6A9CE),
               (N'staging.usp_ERCOT_RTM_Load_Zone_Hub_Prices_Process', 0xA5D5F92642F507F446A91C297B27941D918E578C8FFDC3D470C5BBE3CAB70B36),
               (N'vendor.usp_ERCOT_Historical_Load_Zone_And_Hub_Prices_Process_Raw', 0x525536BDD287E266A3C5B1DB25809A27C0DB0F00A3083B59749E54993DE56DAD)
    ) AS e (ProcName, RevertedSha256)
        LEFT JOIN sys.sql_modules AS m
            ON m.object_id = OBJECT_ID(e.ProcName)
    WHERE m.object_id IS NULL
       OR (m.definition NOT LIKE N'%DLP_ERCOT_EH1%'
           AND HASHBYTES('SHA2_256', m.definition) <> e.RevertedSha256);

IF (@@TRANCOUNT > 0)
    BEGIN
        RAISERROR(N'EH1 revert refused: a transaction is already open in this session. Commit or roll it back, then re-run. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE IF (@Bad IS NOT NULL)
    BEGIN
        RAISERROR(N'EH1 revert refused: missing, or neither EH1-patched nor already reverted (changed by someone else?): %s. Nothing changed.', 16, 1, @Bad);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        BEGIN TRANSACTION;
    END
GO

CREATE OR ALTER PROCEDURE [staging].[usp_ERCOT_Actual_System_Load_by_Forecast_Zone_Process]
AS
BEGIN
	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 22

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC

			;WITH Src AS (
				SELECT
						RecordDate,
						API_Log_Id,
						CAST(OperatingDay AS DATE) OperatingDay,
						CAST(REPLACE(HourEnding, ':00', '') AS INT) HourEnding,
						CAST(North AS FLOAT) North,
						CAST(South AS FLOAT) South,
						CAST(West AS FLOAT) West,
						CAST(Houston AS FLOAT) Houston,
						CAST(Total AS FLOAT) Total,
						CASE WHEN DSTFlag = 'true' THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END DSTFlag
					FROM staging.ERCOT_Actual_System_Load_by_Forecast_Zone
					WHERE API_Log_Id = @API_Log_Id
			)
			MERGE INTO ercot.Actual_System_Load_by_Forecast_Zone D
			USING Src S ON D.OperatingDay = S.OperatingDay AND D.HourEnding = S.HourEnding
			WHEN NOT MATCHED THEN 
			INSERT 
				(RecordDate, API_Log_Id, OperatingDay, HourEnding, North, South, West, Houston, Total, DSTFlag)
			VALUES
				(S.RecordDate, S.API_Log_Id, S.OperatingDay, S.HourEnding, S.North, S.South, S.West, S.Houston, S.Total, S.DSTFlag)
			WHEN MATCHED AND 
				(ISNULL(S.North, -1) <> ISNULL(D.North, -1) OR 
				ISNULL(S.South, -1) <> ISNULL(D.South, -1) OR 
				ISNULL(S.West, -1) <> ISNULL(D.West, -1) OR 
				ISNULL(S.Houston, -1) <> ISNULL(D.Houston, -1) OR 
				ISNULL(S.Total, -1) <> ISNULL(D.Total, -1) OR 
				((S.DSTFlag <> D.DSTFlag) OR (S.DSTFlag IS NULL) AND (D.DSTFlag IS NOT NULL) OR (S.DSTFlag IS NOT NULL AND D.DSTFlag IS NULL)))
			THEN UPDATE SET
				North = S.North,
				South = S.South,
				West = S.West,
				Houston = S.Houston,
				Total = S.Total,
				DSTFlag = S.DSTFlag,
				RecordDate = S.RecordDate;

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that's over a month old
	DELETE R
		FROM staging.ERCOT_Actual_System_Load_by_Forecast_Zone R
			 JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR (R.RecordDate < DATEADD(MONTH, -1, GETDATE()))
END



GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH1 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER PROCEDURE [staging].[usp_ERCOT_Fuel_Mix_Process]
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 32	

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC
			
			
			;WITH Src_Base AS (
				SELECT Id,
                       RecordDate,
                       API_Log_Id,
                       CAST(DateTime AS SMALLDATETIME) GenDateTime,
                       CAST([Coal and Lignite] AS FLOAT) CoalAndLignite,
                       CAST(Hydro AS FLOAT) Hydro,
                       CAST([Natural Gas] AS FLOAT) NaturalGas,
                       CAST(Nuclear AS FLOAT) Nuclear,
                       CAST(Other AS FLOAT) Other,
                       CAST([Power Storage] AS FLOAT) PowerStorage,
                       CAST(Solar AS FLOAT) Solar,
                       CAST(Wind AS FLOAT) Wind
					FROM staging.ERCOT_Fuel_Mix
					WHERE API_Log_Id = @API_Log_Id
			),
			Src_A AS (
				SELECT GenDateTime, MAX(Id) MaxId
					FROM Src_Base
					GROUP BY GenDateTime
			),
			Src AS (
				SELECT S.Id,
                       S.RecordDate,
                       S.API_Log_Id,
                       S.GenDateTime,
                       S.CoalAndLignite,
                       S.Hydro,
                       S.NaturalGas,
                       S.Nuclear,
                       S.Other,
                       S.PowerStorage,
                       S.Solar,
                       S.Wind
					FROM Src_Base S
					JOIN Src_A A ON S.Id = A.MaxId AND S.GenDateTime = A.GenDateTime
			)
			
			MERGE INTO ercot.Fuel_Mix D
			USING Src S ON D.GenDateTime = S.GenDateTime
			WHEN NOT MATCHED THEN 
			INSERT
				(RecordDate, API_Log_Id, GenDateTime, CoalAndLignite, Hydro, NaturalGas, Nuclear, Other, PowerStorage, Solar, Wind)
			VALUES 
				(S.RecordDate, S.API_Log_Id, S.GenDateTime, S.CoalAndLignite, S.Hydro, S.NaturalGas, S.Nuclear, S.Other, S.PowerStorage, S.Solar, S.Wind)
			WHEN MATCHED AND	(S.CoalAndLignite <> D.CoalAndLignite OR
								S.Hydro <> D.Hydro OR
								S.NaturalGas <> D.NaturalGas OR
								S.Nuclear <> D.Nuclear OR
								S.Other <> D.Other OR
								S.PowerStorage <> D.PowerStorage OR
								S.Solar <> D.Solar OR
								S.Wind <> D.Wind)
			THEN UPDATE SET CoalAndLignite = S.CoalAndLignite,
							Hydro = S.Hydro,
							NaturalGas = S.NaturalGas,
							Nuclear = S.Nuclear,
							Other = S.Other,
							PowerStorage = S.PowerStorage,
							Solar = S.Solar,
							Wind = S.Wind;			

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.ERCOT_Fuel_Mix R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END

GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH1 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO

--EXEC staging.usp_ERCOT_DAM_Load_Zone_Hub_Prices_Process

CREATE OR ALTER PROC staging.usp_ERCOT_DAM_Load_Zone_Hub_Prices_Process
AS 
BEGIN

DECLARE @Id INT = 0,
		@ExcelParser_Id INT = 8

WHILE EXISTS (SELECT 1 FROM vendor.ExcelParser_Info_Log WHERE ExcelParser_Id = @ExcelParser_Id AND Id > @Id AND IsComplete = 1 AND IsProcessed = 0)
	BEGIN
		SELECT TOP 1 @Id = Id
			FROM vendor.ExcelParser_Info_Log 
			WHERE ExcelParser_Id = @ExcelParser_Id AND Id > @Id AND IsComplete = 1 AND IsProcessed = 0
			ORDER BY Id ASC
		
		;WITH S AS (
			SELECT ReportId, CAST([Delivery Date] AS DATE) DeliveryDate, CAST(REPLACE([Hour Ending], ':00', '') AS TINYINT) HourEnding, [Repeated Hour Flag] RepeatedHourFlag, 
				   [Settlement Point] SettlementPoint, CAST([Settlement Point Price] AS REAL) SettlementPointPrice
				FROM staging.ERCOT_DAM_Load_Zone_Hub_Prices
				WHERE ReportId = @Id
		)

		MERGE INTO vendor.ERCOT_DAM_Load_Zone_Hub_Prices D
		USING S ON D.DeliveryDate = S.DeliveryDate AND D.HourEnding = S.HourEnding AND D.SettlementPoint = S.SettlementPoint AND D.RepeatedHourFlag = S.RepeatedHourFlag
		WHEN NOT MATCHED THEN 
			INSERT (ReportId, DeliveryDate, HourEnding, RepeatedHourFlag, SettlementPoint, SettlementPointPrice)
			VALUES (S.ReportId, S.DeliveryDate, S.HourEnding, S.RepeatedHourFlag, S.SettlementPoint, S.SettlementPointPrice)
		WHEN MATCHED AND D.SettlementPointPrice <> S.SettlementPointPrice THEN
			UPDATE
				SET SettlementPointPrice = S.SettlementPointPrice;

		UPDATE vendor.ExcelParser_Info_Log
			SET IsProcessed = 1
			WHERE Id = @Id			
		
	END

	DELETE R
		FROM staging.ERCOT_DAM_Load_Zone_Hub_Prices R
			 JOIN vendor.ExcelParser_Info_Log E ON R.ReportId = E.Id
		WHERE E.IsProcessed = 1 AND E.ExcelParser_Id = @ExcelParser_Id AND E.RecordDate < DATEADD(MONTH, -1, GETDATE())

END

GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH1 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO

--EXEC staging.usp_ERCOT_RTM_Load_Zone_Hub_Prices_Process

CREATE OR ALTER PROC [staging].[usp_ERCOT_RTM_Load_Zone_Hub_Prices_Process]
AS 
BEGIN

DECLARE @Id INT = 0,
		@ExcelParser_Id INT = 7

WHILE EXISTS (SELECT 1 FROM vendor.ExcelParser_Info_Log WHERE ExcelParser_Id = @ExcelParser_Id AND Id > @Id AND IsComplete = 1 AND IsProcessed = 0)
	BEGIN
		SELECT TOP 1 @Id = Id
			FROM vendor.ExcelParser_Info_Log 
			WHERE ExcelParser_Id = @ExcelParser_Id AND Id > @Id AND IsComplete = 1 AND IsProcessed = 0
			ORDER BY Id ASC
		
		;WITH S AS (
			SELECT ReportId, CAST([Delivery Date] AS DATE) DeliveryDate, CAST([Delivery Hour] AS TINYINT) DeliveryHour, CAST([Delivery Interval] AS TINYINT) DeliveryInterval, [Repeated Hour Flag] RepeatedHourFlag,
				   [Settlement Point Name] SettlementPointName, [Settlement Point Type] SettlementPointType, CAST([Settlement Point Price] AS REAL) SettlementPointPrice
				FROM staging.ERCOT_RTM_Load_Zone_Hub_Prices
				WHERE ReportId = @Id AND TRY_CAST([Delivery Date] AS DATE) IS NOT NULL
		)

		MERGE INTO vendor.ERCOT_RTM_Load_Zone_Hub_Prices D
		USING S ON D.DeliveryDate = S.DeliveryDate AND D.DeliveryHour = S.DeliveryHour AND D.DeliveryInterval = S.DeliveryInterval AND D.SettlementPointName = S.SettlementPointName 
					AND D.SettlementPointType = S.SettlementPointType AND D.RepeatedHourFlag = S.RepeatedHourFlag
		WHEN NOT MATCHED THEN 
			INSERT (ReportId, DeliveryDate, DeliveryHour, DeliveryInterval, RepeatedHourFlag, SettlementPointName,SettlementPointType, SettlementPointPrice)
			VALUES (S.ReportId, S.DeliveryDate, S.DeliveryHour, S.DeliveryInterval, S.RepeatedHourFlag, S.SettlementPointName, S.SettlementPointType, S.SettlementPointPrice)
		WHEN MATCHED AND D.SettlementPointPrice <> S.SettlementPointPrice THEN
			UPDATE
				SET SettlementPointPrice = S.SettlementPointPrice;

		UPDATE vendor.ExcelParser_Info_Log
			SET IsProcessed = 1
			WHERE Id = @Id			
		
	END

	DELETE R
		FROM staging.ERCOT_RTM_Load_Zone_Hub_Prices R
			 JOIN vendor.ExcelParser_Info_Log E ON R.ReportId = E.Id
		WHERE E.ExcelParser_Id = @ExcelParser_Id AND ((E.IsProcessed = 1 AND E.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR (E.RecordDate < DATEADD(MONTH, -1, GETDATE())))

END

GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH1 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO
--EXEC vendor.usp_ERCOT_DAM_Settlement_Point_Prices_Process_Raw

CREATE OR ALTER   PROC vendor.usp_ERCOT_Historical_Load_Zone_And_Hub_Prices_Process_Raw
	@SourceName VARCHAR(150)
AS
BEGIN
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

			;WITH S AS (
				SELECT ExpiredDate, ILMStatus, SecurityStatus, TRY_CAST(ContentSize AS INT) ContentSize, Extension, TRY_CAST(ReportTypeID AS INT) ReportTypeID, Prefix,
					   FriendlyName, ConstructedName, TRY_CAST(DocID AS INT) DocID, TRY_CAST(PublishDate AS DATETIME) PublishDate, ReportName, DUNS, DocCount
					FROM vendor.ERCOT_Documents_Info_Raw
					WHERE API_Log_Id = @API_Log_Id
			)

			MERGE INTO vendor.ERCOT_Documents_Info D
			USING S ON D.FriendlyName = S.FriendlyName AND D.ReportTypeID = S.ReportTypeID
			WHEN NOT MATCHED 
				THEN INSERT
					(API_Log_Id, ExpiredDate, ILMStatus, SecurityStatus, ContentSize, Extension, ReportTypeID, Prefix, FriendlyName, ConstructedName, DocID,
					PublishDate, ReportName, DUNS, DocCount)
				VALUES 
					(@API_Log_Id, S.ExpiredDate, S.ILMStatus, S.SecurityStatus, S.ContentSize, S.Extension, S.ReportTypeID, S.Prefix, S.FriendlyName, S.ConstructedName, S.DocID,
					S.PublishDate, S.ReportName, S.DUNS, S.DocCount)
			WHEN MATCHED AND D.PublishDate <> S.PublishDate OR 
							 D.DocID <> S.DocID
				THEN UPDATE 
					SET PublishDate = S.PublishDate,
						DocID = S.DocID,
						DateDownloaded = NULL;
				
			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that's over a month old
	DELETE R
		FROM vendor.ERCOT_Documents_Info_Raw R
			 JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE A.API_Id = @API_Id AND A.IsProcessed = 1 AND A.RecordDate < DATEADD(MONTH, -1, GETDATE())
END
GO

-- -------------------------------------------------------------------------------------
-- Post-check: every proc now holds exactly this revert's text; only then COMMIT.
-- -------------------------------------------------------------------------------------
DECLARE @Wrong NVARCHAR(MAX),
        @Msg   NVARCHAR(2048);

SELECT @Wrong = STRING_AGG(e.ProcName, N', ')
    FROM (
        VALUES (N'staging.usp_ERCOT_Actual_System_Load_by_Forecast_Zone_Process', 0x58B23FED71D0688B89FBB37E224DC87AB360FF499DF9F778B27D0D0DC49300B6),
               (N'staging.usp_ERCOT_Fuel_Mix_Process', 0x88DBB2F95427981E5994E15D7620633F2DBE0EB240B3C24A4119BE638E8E3610),
               (N'staging.usp_ERCOT_DAM_Load_Zone_Hub_Prices_Process', 0x80F56C7C90FDB8F8727B0FBC44F392B67B5780895885B47F55497C7742E6A9CE),
               (N'staging.usp_ERCOT_RTM_Load_Zone_Hub_Prices_Process', 0xA5D5F92642F507F446A91C297B27941D918E578C8FFDC3D470C5BBE3CAB70B36),
               (N'vendor.usp_ERCOT_Historical_Load_Zone_And_Hub_Prices_Process_Raw', 0x525536BDD287E266A3C5B1DB25809A27C0DB0F00A3083B59749E54993DE56DAD)
    ) AS e (ProcName, RevertedSha256)
        LEFT JOIN sys.sql_modules AS m
            ON m.object_id = OBJECT_ID(e.ProcName)
    WHERE m.object_id IS NULL
       OR HASHBYTES('SHA2_256', m.definition) <> e.RevertedSha256;

IF (@@TRANCOUNT = 0)
    BEGIN
        THROW 51739, N'EH1 revert FAILED: an error above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 1;
    END
ELSE IF (@Wrong IS NOT NULL)
    BEGIN
        ROLLBACK TRANSACTION;
        SET @Msg = CONCAT(N'EH1 revert POST-CHECK FAILED, rolled back: stored text would differ from the capture for ', @Wrong, N'. Was this file re-saved by an editor that strips whitespace?');
        THROW 51739, @Msg, 1;
    END
ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT N'EH1 revert: the five legacy procs restored to the 2026-12-17 definitions (byte-identical apart from CREATE OR ALTER).';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
