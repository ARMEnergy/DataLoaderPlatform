USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH2 REVERT - restores staging.usp_ERCOT_DAM_Settlement_Point_Prices_Process, which EH2
-- (2026-12-17_MakoErcotDamSpp.sql) patches, to its production definition as captured read-only on
-- 2026-12-17 (scratchpad\probes\ERCOT\verify\defs_exact\, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER            Only to undo EH2's proc patch. Not part of the forward runbook (§9.7 keeps the
--                  patched proc for a rollback). Use this only if the patched proc itself is faulty.
-- WHAT IT CHANGES  CREATE OR ALTER of the one proc, nothing else, in one transaction. EH2's index
--                  change stays (UX_ERCOT_DAM_Settlement_Point_Prices_Natural; the old merge index is
--                  gone), and so do its columns. The restored proc:
--                  - MERGEs on (DeliveryDate, HourEnding, SettlementPoint) again, without DSTFlag (D3).
--                    On a fall-back delivery day held with both HE 2 rows it errors (Msg 8672) or
--                    applies one hour's price to both;
--                  - has no XACT_ABORT, leaves IsDLP NULL on its writes, and sends the
--                    'ERCOT Loader Complete' email after the MERGE as it did before EH2.
--                  The body is verbatim from the capture; only "CREATE" became "CREATE OR ALTER".
-- GUARD            Refuses (RAISERROR + NOEXEC), changing nothing, if a transaction is already open in
--                  the session, or unless the proc is EH2-patched (DLP_ERCOT_EH2 in its text) or
--                  already this revert's text. Post-check: the stored text must hash to this revert's
--                  text, else ROLLBACK and THROW 51739; only then COMMIT.
-- RE-RUNNABLE      Yes. EH2 can be run again afterwards; its drift guard accepts the restored text.
-- The table-level marker DLP_ERCOT_EH2 stays: the table changes it marks are not reverted.
-- The proc batch below is exactly the captured definition (only CREATE -> CREATE OR ALTER);
-- this header is its own batch so that no comment is stored in a definition.
-- =====================================================================================
GO
SET IMPLICIT_TRANSACTIONS OFF;
SET XACT_ABORT ON;

IF (@@TRANCOUNT > 0)
    BEGIN
        RAISERROR(N'EH2 revert refused: a transaction is already open in this session. Commit or roll it back, then re-run. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE IF (NOT EXISTS (
        SELECT 1
            FROM sys.sql_modules AS m
            WHERE m.object_id = OBJECT_ID(N'staging.usp_ERCOT_DAM_Settlement_Point_Prices_Process')
              AND (m.definition LIKE N'%DLP_ERCOT_EH2%'
                   OR HASHBYTES('SHA2_256', m.definition) = 0x8B32392131400B8B3A4BA52157430A0225AACC86AE879F4D2CED1BE4A9260A8F)
    ))
    BEGIN
        RAISERROR(N'EH2 revert refused: staging.usp_ERCOT_DAM_Settlement_Point_Prices_Process is missing, or neither EH2-patched nor already reverted (changed by someone else?). Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        BEGIN TRANSACTION;
    END
GO

CREATE OR ALTER PROC [staging].[usp_ERCOT_DAM_Settlement_Point_Prices_Process]
AS 
BEGIN

DECLARE @Id INT = 0,
		@ExcelParser_Id INT = 9,
		@HasNewRecords BIT = 0

WHILE EXISTS (SELECT 1 FROM vendor.ExcelParser_Info_Log WHERE ExcelParser_Id = @ExcelParser_Id AND Id > @Id AND IsComplete = 1 AND IsProcessed = 0)
	BEGIN
		SELECT TOP 1 @Id = Id
			FROM vendor.ExcelParser_Info_Log 
			WHERE ExcelParser_Id = @ExcelParser_Id AND Id > @Id AND IsComplete = 1 AND IsProcessed = 0
			ORDER BY Id ASC
		
		;WITH S AS (
			SELECT ReportId, CAST(DeliveryDate AS DATE) DeliveryDate, CAST(REPLACE(HourEnding, ':00', '') AS TINYINT) HourEnding, SettlementPoint, CAST(SettlementPointPrice AS REAL) SettlementPointPrice, DSTFlag
				FROM staging.ERCOT_DAM_Settlement_Point_Prices
				WHERE ReportId = @Id
		)

		MERGE INTO vendor.ERCOT_DAM_Settlement_Point_Prices D
		USING S ON D.DeliveryDate = S.DeliveryDate AND D.HourEnding = S.HourEnding AND D.SettlementPoint = S.SettlementPoint
		WHEN NOT MATCHED THEN 
			INSERT (ReportId, DeliveryDate, HourEnding, SettlementPoint, SettlementPointPrice, DSTFlag)
			VALUES (S.ReportId, S.DeliveryDate, S.HourEnding, S.SettlementPoint, S.SettlementPointPrice, S.DSTFlag)
		WHEN MATCHED AND D.SettlementPointPrice <> S.SettlementPointPrice THEN
			UPDATE
				SET SettlementPointPrice = S.SettlementPointPrice;

		UPDATE vendor.ExcelParser_Info_Log
			SET IsProcessed = 1
			WHERE Id = @Id

		SET @HasNewRecords = 1		
	END

	DELETE R
		FROM staging.ERCOT_DAM_Settlement_Point_Prices R
			 JOIN vendor.ExcelParser_Info_Log E ON R.ReportId = E.Id
		WHERE E.IsProcessed = 1 AND E.ExcelParser_Id = @ExcelParser_Id AND E.RecordDate < DATEADD(MONTH, -1, GETDATE())

	IF (@HasNewRecords = 1)
		BEGIN
			EXEC email.usp_Send_Alert 'ERCOT Loader Complete'			
		END
END

GO

-- -------------------------------------------------------------------------------------
-- Post-check: the proc now holds exactly this revert's text; only then COMMIT.
-- -------------------------------------------------------------------------------------
IF (@@TRANCOUNT = 0)
    BEGIN
        THROW 51739, N'EH2 revert FAILED: an error above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 1;
    END
ELSE IF (NOT EXISTS (
        SELECT 1
            FROM sys.sql_modules AS m
            WHERE m.object_id = OBJECT_ID(N'staging.usp_ERCOT_DAM_Settlement_Point_Prices_Process')
              AND HASHBYTES('SHA2_256', m.definition) = 0x8B32392131400B8B3A4BA52157430A0225AACC86AE879F4D2CED1BE4A9260A8F
    ))
    BEGIN
        ROLLBACK TRANSACTION;
        THROW 51739, N'EH2 revert POST-CHECK FAILED, rolled back: the stored text would differ from the capture. Was this file re-saved by an editor that strips whitespace?', 1;
    END
ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT N'EH2 revert: staging.usp_ERCOT_DAM_Settlement_Point_Prices_Process restored to the 2026-12-17 definition (byte-identical apart from CREATE OR ALTER).';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
