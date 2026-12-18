USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H1 REVERT - restores staging.usp_TC_Energy_Gas_Day_Summary_Process to its production
-- definition as captured read-only on 2026-12-16 (scratchpad\tcenergy-baseline\
-- staging.usp_TC_Energy_Gas_Day_Summary_Process.sql, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER (§10)      Only to undo H1's part 5 (the P8 patch). Not part of the forward runbook.
-- WHAT IT CHANGES  CREATE OR ALTER of the proc (permissions are kept). The body is verbatim from
--                  the capture, original layout including the comment lines stored ahead of
--                  CREATE; only "CREATE" became "CREATE OR ALTER". Token-identical to the capture;
--                  trailing whitespace and CRLF line ends are not preserved.
-- WHAT IT DOES NOT CHANGE
--                  H1's schema changes (new columns, UX index, nullable API_Log_Id) and its
--                  archived deletion stay: the design never reverts schema (§9.8). The restored
--                  proc works on the new shape (every new column is nullable or defaulted).
--                  ⚠ It writes the 16 fabricated zeros (L16-2) again for every gas day it
--                  re-reads, and sets IsDLP / IsLegacySignConvention only by their defaults (0).
-- GUARD            The first batch refuses unless the table and the proc exist; it raises an
--                  error and sets NOEXEC ON. The last batches re-check the WCSB dashboard grants
--                  and set NOEXEC OFF.
-- RE-RUNNABLE      Yes.
-- =====================================================================================

IF (OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary', N'U') IS NULL
    OR OBJECT_ID(N'staging.usp_TC_Energy_Gas_Day_Summary_Process', N'P') IS NULL)
    BEGIN
        RAISERROR(N'H1 revert refused: vendor.TC_Energy_Gas_Day_Summary or staging.usp_TC_Energy_Gas_Day_Summary_Process is missing. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
GO



--EXEC staging.usp_TC_Energy_Gas_Day_Summary_Process

CREATE OR ALTER PROCEDURE [staging].[usp_TC_Energy_Gas_Day_Summary_Process]
AS
BEGIN
	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 16,
			@Convertion FLOAT = 35.3147 -- cubic meters to cubic feet



	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC

			;WITH Src AS (
				SELECT	S.API_Log_Id, S.RecordDate, S.[Group], S.Category, TRY_CAST(L.API_Param AS DATE) ReportDate,
						CAST(CASE WHEN S.Category IN ('TotalSDAccount', 'TotalOBAAccount', 'ToleranceMin', 'ToleranceMax') THEN S.Value ELSE S.Value * @Convertion END AS FLOAT) Value
					FROM staging.TC_Energy_Gas_Day_Summary S
						 JOIN vendor.API_Info_Log L ON S.API_Log_Id = L.Id	
					WHERE S.API_Log_Id = @API_Log_Id
			)

			MERGE INTO vendor.TC_Energy_Gas_Day_Summary D
			USING Src S ON	D.ReportDate = S.ReportDate AND 
							D.[Group] = S.[Group] AND 
							D.Category = S.Category
			WHEN NOT MATCHED THEN 
				INSERT (API_Log_Id, ReportDate, RecordDate, [Group], Category, Value)
				VALUES (S.API_Log_Id, S.ReportDate, S.RecordDate, S.[Group], S.Category, S.Value)
			WHEN MATCHED AND D.Value <> S.Value THEN 
				UPDATE
					SET Value = S.Value,
						RecordDate = S.RecordDate;

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that's over a month old
	DELETE R
		FROM staging.TC_Energy_Gas_Day_Summary R
			 JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE A.IsProcessed = 1 AND R.RecordDate < DATEADD(MONTH, -1, GETDATE())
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
        SET @Msg = CONCAT(N'H1 revert GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END
ELSE
    BEGIN
        PRINT N'H1 revert: staging.usp_TC_Energy_Gas_Day_Summary_Process restored; WCSB dashboard grants intact.';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
