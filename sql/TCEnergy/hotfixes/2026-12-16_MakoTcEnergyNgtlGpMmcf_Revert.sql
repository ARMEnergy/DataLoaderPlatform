USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H4 REVERT - restores staging.usp_NGTL_GP_MMCF_Process to its production definition as
-- captured read-only on 2026-12-16 (scratchpad\tcenergy-baseline\staging.usp_NGTL_GP_MMCF_Process.sql,
-- from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER (§10)      Only to undo H4's part 4 (the P8 patch). Not part of the forward runbook.
-- WHAT IT CHANGES  CREATE OR ALTER of the proc (permissions are kept). The body is verbatim from
--                  the capture, original layout including the blank line stored ahead of CREATE;
--                  only "CREATE" became "CREATE OR ALTER". Token-identical to the capture;
--                  trailing whitespace and CRLF line ends are not preserved.
-- WHAT IT DOES NOT CHANGE
--                  H4's schema changes, the sign flag and the NULLed L23-3 cells stay (§9.8); the
--                  originals are in canada.NGTL_GP_MMCF_Removed. The restored proc works on the new
--                  shape (new columns are nullable or defaulted).
--                  ⚠ It writes 0 again into ProratedNOM / [800NOM] of the 7 single-value labels for
--                  every as-of it re-reads (30 days back), updates every matched row on every tick,
--                  and leaves IsLegacySignConvention at its default (0) on new rows (correct: new
--                  as-of dates are all after 2021-11-15). The WCSB dashboard reads this table.
-- GUARD            The first batch refuses unless the table and the proc exist; it raises an error
--                  and sets NOEXEC ON. The last batches re-check the WCSB dashboard grants and set
--                  NOEXEC OFF.
-- RE-RUNNABLE      Yes.
-- =====================================================================================

IF (OBJECT_ID(N'canada.NGTL_GP_MMCF', N'U') IS NULL
    OR OBJECT_ID(N'staging.usp_NGTL_GP_MMCF_Process', N'P') IS NULL)
    BEGIN
        RAISERROR(N'H4 revert refused: canada.NGTL_GP_MMCF or staging.usp_NGTL_GP_MMCF_Process is missing. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER PROCEDURE [staging].[usp_NGTL_GP_MMCF_Process]
AS
BEGIN
	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 23	

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC
			
			;WITH Src AS (
				SELECT	L.RecordDate,
						M.API_Log_Id,		
						CASE 
							WHEN L.API_Param LIKE '% %' THEN TRY_CAST(LEFT(L.API_Param, CHARINDEX(' ', L.API_Param)) AS DATE) 
							ELSE TRY_CAST(L.API_Param AS DATE)
						END ReportDate,
						M.VolumeSummary,
						CAST(REPLACE(M.ProratedNOM, ',', '') AS FLOAT) ProratedNOM,
						CAST(REPLACE(M.ExtrapolatedVOL, ',', '') AS FLOAT) ExtrapolatedVOL,
						CAST(REPLACE(M.[800NOM], ',', '') AS FLOAT) [800NOM]
					FROM staging.NGTL_GP_MMCF M
						 JOIN vendor.API_Info_Log L ON M.API_Log_Id = L.Id
					WHERE	M.API_Log_Id = @API_Log_Id AND 
							M.VolumeSummary NOT IN (
								'Tolerance Last Changed',
								'Tolerance'
							)
			)

			MERGE INTO canada.NGTL_GP_MMCF D 
			USING Src S ON D.ReportDate = S.ReportDate AND D.VolumeSummary = S.VolumeSummary
			WHEN NOT MATCHED THEN 
				INSERT
					(RecordDate, API_Log_Id, VolumeSummary, ProratedNOM, ExtrapolatedVOL, [800NOM], ReportDate)
				VALUES
					(S.RecordDate, S.API_Log_Id, S.VolumeSummary, S.ProratedNOM, S.ExtrapolatedVOL, S.[800NOM], S.ReportDate)
			WHEN MATCHED THEN 
				UPDATE SET	RecordDate = S.RecordDate,
							API_Log_Id = S.API_Log_Id,
							ProratedNOM = S.ProratedNOM,
							ExtrapolatedVOL = S.ExtrapolatedVOL,
							[800NOM] = S.[800NOM];


			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that's over a month old
	DELETE R
		FROM staging.NGTL_GP_MMCF R
			 JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
END
GO

-- -------------------------------------------------------------------------------------
-- Grant post-check (§9.7): THIS proc writes the granted table.
-- -------------------------------------------------------------------------------------
DECLARE @MissingGrants NVARCHAR(1000),
        @Msg           NVARCHAR(2048);

SELECT @MissingGrants = STRING_AGG(CONCAT(g.PrincipalName, N' SELECT on ', g.ObjectName), N'; ')
    FROM (
        VALUES (N'ARM\svc_WCSBDshBrd-Dev', N'canada.NGTL_GP_MMCF'),
               (N'ARM\svc_WCSBDshBrd-Prd', N'canada.NGTL_GP_MMCF'),
               (N'ARM\svc_WCSBDshBrd-Dev', N'canada.V_TC_Energy_NGTL_Outages'),
               (N'ARM\svc_WCSBDshBrd-Prd', N'canada.V_TC_Energy_NGTL_Outages')
    ) AS g (PrincipalName, ObjectName)
    WHERE NOT EXISTS (
            SELECT 1
                FROM sys.database_permissions AS p
                    JOIN sys.database_principals AS dp
                        ON dp.principal_id = p.grantee_principal_id
                WHERE p.class = 1
                  AND p.major_id = OBJECT_ID(g.ObjectName)
                  AND p.minor_id = 0
                  AND p.permission_name = N'SELECT'
                  AND p.state IN ('G', 'W')
                  AND dp.name COLLATE DATABASE_DEFAULT = g.PrincipalName
          );

IF (@MissingGrants IS NOT NULL)
    BEGIN
        SET @Msg = CONCAT(N'H4 revert GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END
ELSE
    BEGIN
        PRINT N'H4 revert: staging.usp_NGTL_GP_MMCF_Process restored; WCSB dashboard grants intact.';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
