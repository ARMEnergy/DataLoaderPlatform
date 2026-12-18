USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH4 REVERT - restores staging.usp_ERCOT_DAM_Hourly_LMPs_Process, which EH4
-- (2026-12-17_MakoErcotDamLmp.sql) patches, to its production definition as captured read-only on
-- 2026-12-17 (scratchpad\probes\ERCOT\verify\defs_exact\, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER            Only to undo EH4's proc patch. Not part of the forward runbook (§9.7 keeps the
--                  patched proc for a rollback). Use this only if the patched proc itself is faulty.
-- WHAT IT CHANGES  CREATE OR ALTER of the one proc, nothing else, in one transaction. EH4's column
--                  changes stay (the three nullable DLP columns; ReportId nullable). The restored
--                  proc leaves IsDLP NULL on its writes and uses its original SET options; otherwise it
--                  behaves as today. The body is verbatim from the capture; only "CREATE" became
--                  "CREATE OR ALTER".
-- GUARD            Refuses (RAISERROR + NOEXEC), changing nothing, if a transaction is already open in
--                  the session, or unless the proc is EH4-patched (DLP_ERCOT_EH4 in its text) or
--                  already this revert's text. Post-check: the stored text must hash to this revert's
--                  text, else ROLLBACK and THROW 51739; only then COMMIT.
-- RE-RUNNABLE      Yes. EH4 can be run again afterwards; its drift guard accepts the restored text.
-- The table-level marker DLP_ERCOT_EH4 stays: the table changes it marks are not reverted.
-- The proc batch below is exactly the captured definition (only CREATE -> CREATE OR ALTER);
-- this header is its own batch so that no comment is stored in a definition.
-- =====================================================================================
GO
SET IMPLICIT_TRANSACTIONS OFF;
SET XACT_ABORT ON;

IF (@@TRANCOUNT > 0)
    BEGIN
        RAISERROR(N'EH4 revert refused: a transaction is already open in this session. Commit or roll it back, then re-run. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE IF (NOT EXISTS (
        SELECT 1
            FROM sys.sql_modules AS m
            WHERE m.object_id = OBJECT_ID(N'staging.usp_ERCOT_DAM_Hourly_LMPs_Process')
              AND (m.definition LIKE N'%DLP_ERCOT_EH4%'
                   OR HASHBYTES('SHA2_256', m.definition) = 0x3B2E4E2850DCA7D926C7D28B54F421C791816A921951CFD5C32CEF8DAAC6CD0A)
    ))
    BEGIN
        RAISERROR(N'EH4 revert refused: staging.usp_ERCOT_DAM_Hourly_LMPs_Process is missing, or neither EH4-patched nor already reverted (changed by someone else?). Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        BEGIN TRANSACTION;
    END
GO
CREATE OR ALTER PROCEDURE staging.usp_ERCOT_DAM_Hourly_LMPs_Process
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @Id INT = 0,
			@ExcelParser_Id INT = 41	

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.ExcelParser_Info_Log WHERE Id > @Id AND IsComplete = 1 AND IsProcessed = 0 AND ExcelParser_Id = @ExcelParser_Id)
		BEGIN

			SELECT TOP (1) @Id = Id
				FROM vendor.ExcelParser_Info_Log
				WHERE Id > @Id AND IsComplete = 1 AND IsProcessed = 0 AND ExcelParser_Id = @ExcelParser_Id
				ORDER BY Id ASC
			
			
			;WITH Src AS (
				SELECT	ReportId, 
						RecordDate, 
						CAST(DeliveryDate AS DATE) DeliveryDate, 
						CAST(REPLACE(HourEnding, ':00', '') AS TINYINT) HourEnding, 
						BusName, 
						DSTFlag, 
						CAST(LMP AS REAL) LMP
					FROM staging.ERCOT_DAM_Hourly_LMPs					
					WHERE	ReportId = @Id
			)

			MERGE INTO vendor.ERCOT_DAM_Hourly_LMPs D
			USING Src S ON	D.DeliveryDate = S.DeliveryDate AND
							D.HourEnding = S.HourEnding AND
							D.BusName = S.BusName AND
							D.DSTFlag = S.DSTFlag
			WHEN NOT MATCHED THEN 
				INSERT (ReportId, RecordDate, DeliveryDate, HourEnding, BusName, DSTFlag, LMP)
				VALUES (S.ReportId, S.RecordDate, S.DeliveryDate, S.HourEnding, S.BusName, S.DSTFlag, S.LMP)
			WHEN MATCHED AND ISNULL(D.LMP, -1) <> ISNULL(S.LMP, -1) THEN
				UPDATE SET LMP = S.LMP;			

			UPDATE vendor.ExcelParser_Info_Log
				SET IsProcessed = 1
				WHERE Id = @Id

		END					

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE S
		FROM staging.ERCOT_DAM_Hourly_LMPs S
				JOIN vendor.ExcelParser_Info_Log E ON S.ReportId = E.Id				 
			WHERE (E.IsProcessed = 1 AND S.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR S.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END

GO

-- -------------------------------------------------------------------------------------
-- Post-check: the proc now holds exactly this revert's text; only then COMMIT.
-- -------------------------------------------------------------------------------------
IF (@@TRANCOUNT = 0)
    BEGIN
        THROW 51739, N'EH4 revert FAILED: an error above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 1;
    END
ELSE IF (NOT EXISTS (
        SELECT 1
            FROM sys.sql_modules AS m
            WHERE m.object_id = OBJECT_ID(N'staging.usp_ERCOT_DAM_Hourly_LMPs_Process')
              AND HASHBYTES('SHA2_256', m.definition) = 0x3B2E4E2850DCA7D926C7D28B54F421C791816A921951CFD5C32CEF8DAAC6CD0A
    ))
    BEGIN
        ROLLBACK TRANSACTION;
        THROW 51739, N'EH4 revert POST-CHECK FAILED, rolled back: the stored text would differ from the capture. Was this file re-saved by an editor that strips whitespace?', 1;
    END
ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT N'EH4 revert: staging.usp_ERCOT_DAM_Hourly_LMPs_Process restored to the 2026-12-17 definition (byte-identical apart from CREATE OR ALTER).';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
