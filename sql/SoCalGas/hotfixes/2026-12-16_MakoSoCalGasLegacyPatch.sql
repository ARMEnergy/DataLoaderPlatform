USE [Mako];
GO

-- =====================================================================================
-- SC-H1 - Mako: SoCalGas legacy patch (SoCalGas design §9.4, §9.10 SC-H1, P8, defect 8;
-- facts §13a items 1, 6)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (part 2 reads SoCalGas.arm read-only). 🔒 PROD write:
--                  owner / DBA only. Any time away from the 04:15 CT maintenance tick.
-- ORDER (§10)      Step 7, after the shared SH1-SH3 (step 6) and after sql/SoCalGas 001-004
--                  (step 2): SC-H1 -> SC-H2. SC-H3 follows at the switch (step 8).
-- WHAT IT CHANGES
--   Part 1  P8 + defect 8: CREATE OR ALTER vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_
--           Maintenance_Impact. The year of a 'Mon dd' header is chosen by comparing (month, day)
--           with the run date (the log row's API_Param, yyyy-MM-dd) and the date is built with
--           DATEFROMPARTS, never by appending a year to 'Mon dd' (which builds 'Feb 29 2027' for a
--           run between 2027-12-01 and 2028-02-28 and stops the whole proc, API §2.7). Every other
--           day gives exactly the old result (the next occurrence of (month, day) on or after the
--           run date). Body: the 2026-12-16 capture, original layout; changed lines marked "DLP".
--   Part 2  READ-ONLY assertion: every Mako name the SoCalGas seeds emit resolves in the lookups -
--           the three source names, every DailyOpsRow / MaintenancePoint MakoGroup and MakoOperation,
--           every ColumnRole.MakoCategory and the two maintenance categories (§9.4: the merge never
--           inserts a lookup). Lists the missing and THROWs 51743. All resolve today (§13a item 6).
-- REVERT  2026-12-16_MakoSoCalGasLegacyPatch_Revert.sql restores the wrapper verbatim from the
--         2026-12-16 capture (Feb 29 bug included). Part 2 changes nothing.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- The wrapper itself may be absent (re-creating it after DropLegacy is a supported use); the
-- generic proc and the raw table it feeds must exist.
IF (OBJECT_ID(N'vendor.usp_Operations_Forecast_Process_Raw', N'P') IS NULL
    OR OBJECT_ID(N'vendor.Operations_Forecast_Raw', N'U') IS NULL)
    BEGIN
        RAISERROR(N'SC-H1 refused: the generic proc or the raw table is missing (dropped by the shared legacy drop? re-run SH1 first). Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. The patched wrapper (QUOTED_IDENTIFIER / ANSI_NULLS ON, as all 21 modules are).
-- -------------------------------------------------------------------------------------
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO


CREATE OR ALTER   PROCEDURE [vendor].[usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact]
AS
BEGIN
	-- DLP 2026-12-16 (SoCalGas SC-H1, design §9.10, defect 8): the year is chosen by comparing (month, day)
	-- with the run date and the date is built with DATEFROMPARTS, never by appending a year to 'Mon dd'.
	;WITH A AS (
		SELECT	R.Id, TRY_CONVERT(DATE, LEFT(L.API_Param, 10), 23) API_Date,											-- DLP
				CASE WHEN P.Pos > 0 AND (P.Pos - 1) % 3 = 0 THEN (P.Pos + 2) / 3 END Mon,							-- DLP
				TRY_CAST(SUBSTRING(LTRIM(R.CategoryDate), 5, 2) AS INT) Dd											-- DLP
			FROM vendor.Operations_Forecast_Raw R
				 JOIN vendor.API_Info_Log L ON R.API_Log_Id = L.Id
				 CROSS APPLY (SELECT CHARINDEX(LEFT(LTRIM(R.CategoryDate), 3), 'JanFebMarAprMayJunJulAugSepOctNovDec') Pos) P	-- DLP
			WHERE R.SourceName = 'SoCalGas Maintenance Impact' AND R.CategoryDate NOT LIKE '%-%-%' AND L.IsProcessed = 0
	),
	Y AS (																										-- DLP
		SELECT Id, Mon, Dd,
			   YEAR(API_Date) + CASE WHEN Mon < MONTH(API_Date) OR (Mon = MONTH(API_Date) AND Dd < DAY(API_Date)) THEN 1 ELSE 0 END Yr
		FROM A
		WHERE API_Date IS NOT NULL AND Mon BETWEEN 1 AND 12 AND Dd BETWEEN 1 AND 31
	),
	B AS (
		SELECT Id, CASE WHEN Dd <= DAY(EOMONTH(DATEFROMPARTS(Yr, Mon, 1))) THEN DATEFROMPARTS(Yr, Mon, Dd) END CatDate	-- DLP
		FROM Y
	)

	UPDATE R
		SET CategoryDate = CONVERT(VARCHAR(10), B.CatDate, 23)													-- DLP: same yyyy-mm-dd text as before
		FROM B
			 JOIN vendor.Operations_Forecast_Raw R ON B.Id = R.Id
		WHERE B.CatDate IS NOT NULL																				-- DLP

	EXEC vendor.usp_Operations_Forecast_Process_Raw 'SoCalGas Maintenance Impact'
END
GO

-- -------------------------------------------------------------------------------------
-- Part 2. Every SoCalGas seed name resolves in the Mako lookups (read-only).
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

DECLARE @Missing NVARCHAR(MAX),
        @Msg     NVARCHAR(2048);

IF (DB_ID(N'SoCalGas') IS NULL)
    BEGIN
        THROW 51743, N'SC-H1 part 2: database SoCalGas does not exist (deploy sql/SoCalGas 001-004 first, §10 step 2). The wrapper patch above is in place.', 1;
    END

EXEC sp_executesql
    N'SELECT @out = STRING_AGG(CAST(CONCAT(n.Kind, N'': '', n.Name) AS NVARCHAR(MAX)), N''; '')
          FROM (
              SELECT ''Source'' AS Kind, s.Name
                  FROM (
                      VALUES (CAST(''SoCalGas Daily Operations'' AS VARCHAR(150))),
                             (CAST(''SoCalGas Daily Operations (Hourly)'' AS VARCHAR(150))),
                             (CAST(''SoCalGas Maintenance Impact'' AS VARCHAR(150)))
                  ) AS s (Name)
                  WHERE NOT EXISTS (
                          SELECT 1
                              FROM vendor.Operations_Forecast_Source AS x
                              WHERE x.Name = s.Name
                        )
              UNION
              SELECT ''Group'', g.Name
                  FROM (
                      SELECT r.MakoGroup AS Name
                          FROM SoCalGas.arm.DailyOpsRow AS r
                          WHERE r.MakoGroup IS NOT NULL
                      UNION
                      SELECT p.MakoGroup
                          FROM SoCalGas.arm.MaintenancePoint AS p
                          WHERE p.MakoGroup IS NOT NULL
                  ) AS g
                  WHERE NOT EXISTS (
                          SELECT 1
                              FROM vendor.Operations_Forecast_Group AS x
                              WHERE x.Name = g.Name
                        )
              UNION
              SELECT ''Category'', c.Name
                  FROM (
                      SELECT r.MakoCategory AS Name
                          FROM SoCalGas.arm.ColumnRole AS r
                      UNION
                      SELECT CAST(''Available Firm Operating Capacity (Dth)'' AS VARCHAR(150))
                      UNION
                      SELECT CAST(''Capacity Reduction (Dth)'' AS VARCHAR(150))
                  ) AS c
                  WHERE NOT EXISTS (
                          SELECT 1
                              FROM vendor.Operations_Forecast_Category AS x
                              WHERE x.Name = c.Name
                        )
              UNION
              SELECT ''Operation'', o.Name
                  FROM (
                      SELECT r.MakoOperation AS Name
                          FROM SoCalGas.arm.DailyOpsRow AS r
                          WHERE r.MakoOperation IS NOT NULL
                      UNION
                      SELECT p.MakoOperation
                          FROM SoCalGas.arm.MaintenancePoint AS p
                          WHERE p.MakoOperation IS NOT NULL
                  ) AS o
                  WHERE NOT EXISTS (
                          SELECT 1
                              FROM vendor.Operations_Forecast_Operation AS x
                              WHERE x.Name = o.Name
                        )
          ) AS n;',
    N'@out NVARCHAR(MAX) OUTPUT',
    @out = @Missing OUTPUT;

IF (@Missing IS NOT NULL)
    BEGIN
        SET @Msg = CONCAT(N'SC-H1 part 2: SoCalGas seed name(s) missing from the Mako lookups - add them with an owner seed hotfix (the merge never inserts a lookup): ',
                          LEFT(@Missing, 1700));
        THROW 51743, @Msg, 1;
    END

PRINT N'SC-H1 done: the maintenance wrapper builds dates with DATEFROMPARTS; every SoCalGas seed name resolves in the Mako lookups. Next: SC-H2.';
GO

SET NOEXEC OFF;
GO
