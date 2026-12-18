USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H2 REVERT - restores staging.usp_TC_Energy_NGTL_E6M3_Process to its production
-- definition as captured read-only on 2026-12-16 (scratchpad\tcenergy-baseline\
-- staging.usp_TC_Energy_NGTL_E6M3_Process.sql, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER (§10)      Only to undo H2's part 3 (the P8 patch). Not part of the forward runbook.
-- WHAT IT CHANGES  CREATE OR ALTER of the proc (permissions are kept). The body is verbatim from
--                  the capture, original layout; only "CREATE" became "CREATE OR ALTER".
--                  Token-identical to the capture; trailing whitespace and CRLF are not preserved.
-- WHAT IT DOES NOT CHANGE
--                  H2's schema changes (text columns, PublishedAt, DLP columns, nullable
--                  API_Log_Id) stay (§9.8). The restored proc works on the new shape.
--                  ⚠ It is insert-only again (a date's first row is never corrected, L24-3), stores
--                  the vendor's " " (unrestricted) as 0 (L24-1) and free text as NULL (L24-2), and
--                  leaves the text columns NULL on the rows it inserts.
-- GUARD            The first batch refuses unless the table and the proc exist; it raises an error
--                  and sets NOEXEC ON. The last batches re-check the WCSB dashboard grants and set
--                  NOEXEC OFF.
-- RE-RUNNABLE      Yes.
-- =====================================================================================

IF (OBJECT_ID(N'canada.TC_Energy_NGTL_E6M3', N'U') IS NULL
    OR OBJECT_ID(N'staging.usp_TC_Energy_NGTL_E6M3_Process', N'P') IS NULL)
    BEGIN
        RAISERROR(N'H2 revert refused: canada.TC_Energy_NGTL_E6M3 or staging.usp_TC_Energy_NGTL_E6M3_Process is missing. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER PROCEDURE [staging].[usp_TC_Energy_NGTL_E6M3_Process]
	AS
	BEGIN
		
		--RETURN;

		SET NOCOUNT ON;
		SET XACT_ABORT ON;

		DECLARE @API_Log_Id INT = 0,
				@API_Id INT = 24	

		WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
			BEGIN
				SELECT TOP (1) @API_Log_Id = Id
					FROM vendor.API_Info_Log 
					WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
					ORDER BY Id ASC			
				
				;WITH Src AS (
					SELECT RecordDate,
						   API_Log_Id,
						   CAST(scheduledDate AS DATE) scheduledDate,
						   TRY_CAST(egatCGD AS FLOAT) AS egatCGD,
						   TRY_CAST(egatCGDFT AS FLOAT) AS egatCGDFT,
						   TRY_CAST(egatCGDIT AS FLOAT) AS egatCGDIT,
						   TRY_CAST(egatNGD AS FLOAT) AS egatNGD,
						   TRY_CAST(foothillsSkCGD AS FLOAT) AS foothillsSkCGD,
						   TRY_CAST(foothillsSkCGDFT AS FLOAT) AS foothillsSkCGDFT,
						   TRY_CAST(foothillsSkCGDIT AS FLOAT) AS foothillsSkCGDIT,
						   TRY_CAST(foothillsSkNGD AS FLOAT) AS foothillsSkNGD,
						   TRY_CAST(wgatCGD AS FLOAT) AS wgatCGD,
						   TRY_CAST(wgatCGDFT AS FLOAT) AS wgatCGDFT,
						   TRY_CAST(wgatCGDIT AS FLOAT) AS wgatCGDIT,
						   TRY_CAST(wgatNGD AS FLOAT) AS wgatNGD,
						   TRY_CAST(foothillsBcCGD AS FLOAT) AS foothillsBcCGD,
						   TRY_CAST(foothillsBcCGDFT AS FLOAT) AS foothillsBcCGDFT,
						   TRY_CAST(foothillsBcCGDIT AS FLOAT) AS foothillsBcCGDIT,
						   TRY_CAST(foothillsBcNGD AS FLOAT) AS foothillsBcNGD,
						   TRY_CAST(nedaCGD AS FLOAT) AS nedaCGD,
						   TRY_CAST(nedaCGDFT AS FLOAT) AS nedaCGDFT,
						   TRY_CAST(nedaCGDIT AS FLOAT) AS nedaCGDIT,
						   TRY_CAST(nedaNGD AS FLOAT) AS nedaNGD,
						   TRY_CAST(usjrCGD AS FLOAT) AS usjrCGD,
						   TRY_CAST(usjrCGDFT AS FLOAT) AS usjrCGDFT,
						   TRY_CAST(usjrCGDIT AS FLOAT) AS usjrCGDIT,
						   TRY_CAST(usjrNGD AS FLOAT) AS usjrNGD
						FROM staging.TC_Energy_NGTL_E6M3
						WHERE	API_Log_Id = @API_Log_Id
					)

					MERGE INTO canada.TC_Energy_NGTL_E6M3 D
					USING Src S ON D.ScheduledDate = S.scheduledDate
					WHEN NOT MATCHED THEN
					INSERT
						(RecordDate, API_Log_Id, ScheduledDate, EgatCGD, EgatCGDFT, EgatCGDIT, EgatNGD, FoothillsSkCGD, FoothillsSkCGDFT, FoothillsSkCGDIT, FoothillsSkNGD,
						WgatCGD, WgatCGDFT, WgatCGDIT, WgatNGD, FoothillsBcCGD, FoothillsBcCGDFT, FoothillsBcCGDIT, FoothillsBcNGD, NedaCGD, NedaCGDFT, NedaCGDIT,
						NedaNGD, UsjrCGD, UsjrCGDFT, UsjrCGDIT, UsjrNGD)
					VALUES
						(S.RecordDate, S.API_Log_Id, S.ScheduledDate, S.EgatCGD, S.EgatCGDFT, S.EgatCGDIT, S.EgatNGD, S.FoothillsSkCGD, S.FoothillsSkCGDFT, S.FoothillsSkCGDIT, 
						S.FoothillsSkNGD, S.WgatCGD, S.WgatCGDFT, S.WgatCGDIT, S.WgatNGD, S.FoothillsBcCGD, S.FoothillsBcCGDFT, S.FoothillsBcCGDIT, S.FoothillsBcNGD, S.NedaCGD, S.NedaCGDFT, 
						S.NedaCGDIT, S.NedaNGD, S.UsjrCGD, S.UsjrCGDFT, S.UsjrCGDIT, S.UsjrNGD);

				UPDATE vendor.API_Info_Log
					SET IsProcessed = 1
					WHERE Id = @API_Log_Id

			END					

		-- Clean up. Delete "Raw" data that iss over a month old
		DELETE R
			FROM staging.TC_Energy_NGTL_E6M3 R
				 JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
			WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
	END
GO

-- -------------------------------------------------------------------------------------
-- Grant post-check (uniform across the TCEnergy hotfixes, §9.7).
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
        SET @Msg = CONCAT(N'H2 revert GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END
ELSE
    BEGIN
        PRINT N'H2 revert: staging.usp_TC_Energy_NGTL_E6M3_Process restored; WCSB dashboard grants intact.';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
