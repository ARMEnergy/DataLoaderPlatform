USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH5b REVERT - restores staging.usp_EP_ERCOT_LMPSROSNODENP_Process, which EH5b
-- (2026-12-17_MakoErcotScedSwap.sql) patches, to its production definition as captured read-only on
-- 2026-12-17 (scratchpad\probes\ERCOT\verify\defs_exact\, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ⚠ WHEN           ONLY after the swap itself has been undone by hand (vendor.ERCOT_LMPSROSNODENP is
--                  the pre-EH5 table again, without ReportDate). The restored proc is a plain append
--                  with no ReportDate: against the swapped table every insert fails (ReportDate is
--                  NOT NULL with no default), and any re-processed file would violate the new PK.
--                  Undoing a swap is not planned (§9.7); this script exists so the capture is
--                  complete, and it refuses while the swap is in place.
-- WHAT IT CHANGES  CREATE OR ALTER of the one proc, nothing else, in one transaction. The body is
--                  verbatim from the capture; only "CREATE" became "CREATE OR ALTER".
-- GUARD            Refuses (RAISERROR + NOEXEC), changing nothing, if a transaction is already open in
--                  the session, if vendor.ERCOT_LMPSROSNODENP has a ReportDate column (the swap is in
--                  place), or unless the proc is EH5b-patched (DLP_ERCOT_EH5b in its text) or already
--                  this revert's text. Post-check: the stored text must hash to this revert's text,
--                  else ROLLBACK and THROW 51739; only then COMMIT.
-- RE-RUNNABLE      Yes.
-- The proc batch below is exactly the captured definition (only CREATE -> CREATE OR ALTER);
-- this header is its own batch so that no comment is stored in a definition.
-- =====================================================================================
GO
SET IMPLICIT_TRANSACTIONS OFF;
SET XACT_ABORT ON;

IF (@@TRANCOUNT > 0)
    BEGIN
        RAISERROR(N'EH5b revert refused: a transaction is already open in this session. Commit or roll it back, then re-run. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE IF (COL_LENGTH(N'vendor.ERCOT_LMPSROSNODENP', N'ReportDate') IS NOT NULL)
    BEGIN
        RAISERROR(N'EH5b revert refused: vendor.ERCOT_LMPSROSNODENP is the swapped table (it has ReportDate). The legacy proc cannot write to it. Undo the swap first, deliberately. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE IF (NOT EXISTS (
        SELECT 1
            FROM sys.sql_modules AS m
            WHERE m.object_id = OBJECT_ID(N'staging.usp_EP_ERCOT_LMPSROSNODENP_Process')
              AND (m.definition LIKE N'%DLP_ERCOT_EH5b%'
                   OR HASHBYTES('SHA2_256', m.definition) = 0x128211B415F5033821CC25AD2341E3A33EE5FB71FC41952590D5265B38EB5FEF)
    ))
    BEGIN
        RAISERROR(N'EH5b revert refused: staging.usp_EP_ERCOT_LMPSROSNODENP_Process is missing, or neither EH5b-patched nor already reverted (changed by someone else?). Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        BEGIN TRANSACTION;
    END
GO
CREATE OR ALTER PROCEDURE staging.usp_EP_ERCOT_LMPSROSNODENP_Process
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @Id INT = 0,
			@ExcelParser_Id INT = 43	

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.ExcelParser_Info_Log WHERE Id > @Id AND IsComplete = 1 AND IsProcessed = 0 AND ExcelParser_Id = @ExcelParser_Id)
		BEGIN

			SELECT TOP (1) @Id = Id
				FROM vendor.ExcelParser_Info_Log
				WHERE Id > @Id AND IsComplete = 1 AND IsProcessed = 0 AND ExcelParser_Id = @ExcelParser_Id
				ORDER BY Id ASC
			
			
			INSERT INTO vendor.ERCOT_LMPSROSNODENP (ReportId, RecordDate, SCEDTimestamp, RepeatedHourFlag, SettlementPoint, LMP)			
				SELECT ReportId, RecordDate, SCEDTimestamp, RepeatedHourFlag, SettlementPoint, LMP
					FROM staging.ERCOT_LMPSROSNODENP
					WHERE ReportId = @Id

			UPDATE vendor.ExcelParser_Info_Log
				SET IsProcessed = 1
				WHERE Id = @Id

		END					

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE S
		FROM staging.ERCOT_LMPSROSNODENP S
				JOIN vendor.ExcelParser_Info_Log E ON S.ReportId = E.Id				 
			WHERE (E.IsProcessed = 1 AND S.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR S.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END

GO

-- -------------------------------------------------------------------------------------
-- Post-check: the proc now holds exactly this revert's text; only then COMMIT.
-- -------------------------------------------------------------------------------------
IF (@@TRANCOUNT = 0)
    BEGIN
        THROW 51739, N'EH5b revert FAILED: an error above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 1;
    END
ELSE IF (NOT EXISTS (
        SELECT 1
            FROM sys.sql_modules AS m
            WHERE m.object_id = OBJECT_ID(N'staging.usp_EP_ERCOT_LMPSROSNODENP_Process')
              AND HASHBYTES('SHA2_256', m.definition) = 0x128211B415F5033821CC25AD2341E3A33EE5FB71FC41952590D5265B38EB5FEF
    ))
    BEGIN
        ROLLBACK TRANSACTION;
        THROW 51739, N'EH5b revert POST-CHECK FAILED, rolled back: the stored text would differ from the capture. Was this file re-saved by an editor that strips whitespace?', 1;
    END
ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT N'EH5b revert: staging.usp_EP_ERCOT_LMPSROSNODENP_Process restored to the 2026-12-17 definition (byte-identical apart from CREATE OR ALTER).';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
