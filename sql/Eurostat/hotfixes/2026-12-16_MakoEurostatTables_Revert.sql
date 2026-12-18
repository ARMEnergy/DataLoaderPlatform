USE [Mako];
GO

-- =====================================================================================
-- Eurostat H1 REVERT - restores staging.usp_API_Eurostat_nrg_cb_gasm_Process,
-- _nrg_ti_gasm_Process, _nrg_te_gasm_Process and _nrg_cb_pem_Process to their production
-- definitions as captured read-only on 2026-12-16 (scratchpad\eurostat-baseline\*.sql, from
-- sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- WHAT IT CHANGES  CREATE OR ALTER of the four procs (permissions are kept). Bodies are
--                  verbatim from the capture, original layout; only "CREATE" became
--                  "CREATE OR ALTER". (The nrg_cb_gasm capture's cleanup targets
--                  staging.API_Eurostat_ESTAT - defect D2 - and is restored as captured.)
-- WHAT IT DOES NOT CHANGE
--                  H1's schema (code columns, UX_<table>_NaturalKey, flags, DLP columns,
--                  nullable API_Log_Id / Value) and its archive-then-delete: the design never
--                  reverts schema (P8, §9.7).
--                  ⚠ The restored procs MERGE on LABELS and insert rows WITHOUT codes, so they
--                  FAIL against H1's NOT NULL code columns, and a NULL-code row would collide in
--                  the unique index. Revert them only after reverting the schema by hand:
--                    DROP INDEX UX_<table>_NaturalKey ON ESTAT.<table>;
--                    ALTER TABLE ESTAT.<table> ALTER COLUMN <each code column> VARCHAR(20) NULL;
--                  A rollback (§9.7) keeps H1's patched procs instead.
-- RE-RUNNABLE      Yes.
-- GUARD            The first batch refuses unless NONE of the four tables still has its
--                  UX_<table>_NaturalKey and every code column that exists allows NULL. It
--                  raises an error and sets NOEXEC ON, so the CREATE OR ALTER batches below
--                  compile but do not run. The last batch sets NOEXEC OFF again.
-- =====================================================================================

IF (EXISTS (
            SELECT 1
                FROM sys.indexes AS i
                WHERE (i.object_id = OBJECT_ID(N'ESTAT.nrg_cb_gasm') AND i.name = N'UX_nrg_cb_gasm_NaturalKey')
                   OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_ti_gasm') AND i.name = N'UX_nrg_ti_gasm_NaturalKey')
                   OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_te_gasm') AND i.name = N'UX_nrg_te_gasm_NaturalKey')
                   OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_cb_pem') AND i.name = N'UX_nrg_cb_pem_NaturalKey')
        )
    OR EXISTS (
            SELECT 1
                FROM sys.columns AS c
                WHERE c.object_id IN (OBJECT_ID(N'ESTAT.nrg_cb_gasm'), OBJECT_ID(N'ESTAT.nrg_ti_gasm'),
                                      OBJECT_ID(N'ESTAT.nrg_te_gasm'), OBJECT_ID(N'ESTAT.nrg_cb_pem'))
                  AND c.name IN (N'FreqCode', N'NrgBalCode', N'SiecCode', N'PartnerCode', N'UnitCode', N'GeoCode')
                  AND c.is_nullable = 0
        ))
    BEGIN
        RAISERROR(N'H1 revert refused: H1''s code key (UX_<table>_NaturalKey and NOT NULL code columns) is still in place, and the restored label-keyed procs would fail on it. Revert that by hand first (see the header). Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER PROCEDURE [staging].[usp_API_Eurostat_nrg_cb_gasm_Process]
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 37	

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
                       nrg_bal,
                       siec,
                       unit,
                       geo,
                       LEFT(time, 4) time_year,
					   RIGHT(time, 2) time_month,
                       value
					FROM staging.API_Eurostat_nrg_cb_gasm
					WHERE API_Log_Id = @API_Log_Id
			)
			MERGE INTO ESTAT.nrg_cb_gasm D
			USING Src S ON	S.time_year = D.TimeYear AND 
							S.time_month = D.TimeMonth AND
							S.geo = D.GeopiliticalEntity AND
							S.nrg_bal = D.EnergyBalance AND
							S.unit = D.UnitOfMeasure
			WHEN NOT MATCHED THEN 
				INSERT (RecordDate, API_Log_Id, TimeFrequency, EnergyBalance, SIEC, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value)
				VALUES (S.RecordDate, S.API_Log_Id, S.freq, S.nrg_bal, S.siec, S.unit, S.geo, S.time_year, S.time_month, S.Value)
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
		FROM staging.API_Eurostat_ESTAT R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END

GO
CREATE OR ALTER PROCEDURE [staging].[usp_API_Eurostat_nrg_ti_gasm_Process]
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 38	

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC
			
			
			;WITH Src AS (			
				SELECT	DISTINCT
						RecordDate,
						API_Log_Id,
						freq,
						siec,
						partner,
						unit,
						geo,
						LEFT(time, 4) time_year,
						RIGHT(time, 2) time_month,
						value	
					FROM staging.API_Eurostat_nrg_ti_gasm
					WHERE API_Log_Id = @API_Log_Id
			)
			MERGE INTO ESTAT.nrg_ti_gasm D
			USING Src S ON	S.time_year = D.TimeYear AND 
							S.time_month = D.TimeMonth AND
							S.geo = D.GeopiliticalEntity AND
							S.partner = D.Partner AND
							S.unit = D.UnitOfMeasure AND
							S.siec = D.SIEC
			WHEN NOT MATCHED THEN
				INSERT (RecordDate, API_Log_Id, TimeFrequency, SIEC, Partner, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value)
				VALUES (S.RecordDate, S.API_Log_Id, S.freq, S.siec, S.partner, S.unit, S.geo, S.time_year, S.time_month, S.value)
			WHEN MATCHED AND S.value <> D.Value THEN
				UPDATE SET	Value = S.Value,
							RecordDate = S.RecordDate,
							API_Log_Id = S.API_Log_Id;
			

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.API_Eurostat_nrg_ti_gasm R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END
GO
CREATE OR ALTER PROCEDURE staging.usp_API_Eurostat_nrg_te_gasm_Process
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 41	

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
						siec,
						partner,
						unit,
						geo,
						LEFT(time, 4) time_year,
						RIGHT(time, 2) time_month,
						value
					FROM staging.API_Eurostat_nrg_te_gasm
					WHERE API_Log_Id = @API_Log_Id
			)
			MERGE INTO ESTAT.nrg_te_gasm D
			USING Src S ON	S.time_year = D.TimeYear AND 
							S.time_month = D.TimeMonth AND
							S.geo = D.GeopiliticalEntity AND
							S.partner = D.Partner AND
							S.unit = D.UnitOfMeasure AND 
							S.siec = D.SIEC
			WHEN NOT MATCHED THEN 
				INSERT (RecordDate, API_Log_Id, TimeFrequency, Partner, SIEC, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value)
				VALUES (S.RecordDate, S.API_Log_Id, S.freq, S.partner, S.siec, S.unit, S.geo, S.time_year, S.time_month, S.Value)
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
		FROM staging.API_Eurostat_nrg_te_gasm R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END
GO
CREATE OR ALTER PROCEDURE [staging].[usp_API_Eurostat_nrg_cb_pem_Process]
AS
BEGIN
		
	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 40	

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
                       siec,
                       unit,
                       geo,
                       LEFT(time, 4) time_year,
					   RIGHT(time, 2) time_month,
                       value
					FROM staging.API_Eurostat_nrg_cb_pem
					WHERE API_Log_Id = @API_Log_Id
			)
			MERGE INTO ESTAT.nrg_cb_pem D
			USING Src S ON	S.time_year = D.TimeYear AND 
							S.time_month = D.TimeMonth AND
							S.geo = D.GeopiliticalEntity AND
							S.siec = D.SIEC AND
							S.unit = D.UnitOfMeasure AND
							S.freq = D.TimeFrequency
			WHEN NOT MATCHED THEN 
				INSERT (RecordDate, API_Log_Id, TimeFrequency, SIEC, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value)
				VALUES (S.RecordDate, S.API_Log_Id, S.freq, S.siec, S.unit, S.geo, S.time_year, S.time_month, S.Value)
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
		FROM staging.API_Eurostat_nrg_cb_pem R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
