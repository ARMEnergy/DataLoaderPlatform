USE [Mako];
GO

-- =====================================================================================
-- Eurostat H2 REVERT - restores staging.usp_API_Eurostat_nrg_chdd_m_Process to its
-- production definition as captured read-only on 2026-12-16
-- (scratchpad\eurostat-baseline\staging.usp_API_Eurostat_nrg_chdd_m_Process.sql).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- WHAT IT CHANGES  CREATE OR ALTER of that one proc (permissions are kept). Body verbatim from
--                  the capture, original layout - INCLUDING its D1 defect (the MERGE compares
--                  year with month, so every run appends the whole dataset); only "CREATE"
--                  became "CREATE OR ALTER".
-- WHEN             Only if the H2 swap itself has been undone by hand (see H2's header), so that
--                  ESTAT.nrg_chdd_m is the legacy, label-keyed table again. ⚠ Against the
--                  rebuilt table the restored proc FAILS: it inserts rows without the NOT NULL
--                  code columns. A rollback (§9.7) keeps H2's patched proc instead.
-- RE-RUNNABLE      Yes.
-- GUARD            The first batch refuses while ESTAT.nrg_chdd_m has a FreqCode column (the
--                  rebuilt table). It raises an error and sets NOEXEC ON, so the CREATE OR ALTER
--                  batch compiles but does not run. The last batch sets NOEXEC OFF again.
-- =====================================================================================

IF (COL_LENGTH(N'ESTAT.nrg_chdd_m', N'FreqCode') IS NOT NULL)
    BEGIN
        RAISERROR(N'H2 revert refused: ESTAT.nrg_chdd_m is still the rebuilt, code-keyed table, and the restored proc would fail on it. Undo the swap by hand first (see H2''s header). Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER PROCEDURE staging.usp_API_Eurostat_nrg_chdd_m_Process
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 39	

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC		
			
			;WITH Src AS (			
				SELECT Id,
                       RecordDate,
                       API_Log_Id,
                       freq,
                       unit,
                       indic_nrg,
                       geo,                     
                       LEFT(time, 4) time_year,
					   RIGHT(time, 2) time_month,
                       value
					FROM staging.API_Eurostat_nrg_chdd_m
					WHERE API_Log_Id = @API_Log_Id
			)
			MERGE INTO ESTAT.nrg_chdd_m D
			USING Src S ON	S.time_year = D.TimeYear AND 
							S.time_year = D.TimeMonth AND
							S.freq = D.TimeFrequency AND
							S.geo = D.GeopiliticalEntity AND
							S.indic_nrg = D.EnergyIndicator AND
							S.unit = D.UnitOfMeasure
			WHEN NOT MATCHED THEN 
				INSERT (RecordDate, API_Log_Id, TimeFrequency, EnergyIndicator, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value)
				VALUES (S.RecordDate, S.API_Log_Id, S.freq, S.indic_nrg, S.unit, S.geo, S.time_year, S.time_month, S.Value)
			WHEN MATCHED AND S.value <> D.Value THEN
				UPDATE SET	Value = S.Value,
							API_Log_Id = S.API_Log_Id,
							RecordDate = S.RecordDate;
			

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.API_Eurostat_nrg_chdd_m R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
