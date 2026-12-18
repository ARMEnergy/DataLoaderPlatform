USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H2 - Mako: canada.TC_Energy_NGTL_E6M3 (legacy #24)
-- (design §9.7 H2, P7, P8, TC3, TC5; facts §13a items 1, 10, 11)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only. Run 13:00-16:00 Central,
--                  away from the legacy #24 tick (05:07 Central).
-- ORDER (§10)      Step 6: H1 -> H2 -> H3 -> H4, after the >= 14-day shadow. Then step 7.
--
-- WHAT IT CHANGES - IN PLACE (object id, Ids and permissions kept; nothing renamed, swapped,
-- dropped or re-created):
--   Part 0  Read-only pre-checks: objects and the §13a column catalog (24 float values); no
--           partial earlier run; no schema-bound reference; the legacy proc is not executing;
--           the WCSB dashboard grants exist.
--   Part 1  Adds dlp_last_update DATETIME2(3) NULL, update_timestamp DATETIME NOT NULL DEFAULT
--           GETDATE(), IsDLP BIT NULL DEFAULT 0 (existing rows 0), PublishedAt DATETIMEOFFSET(0)
--           NULL and the 12 text columns <Area>CGDText / <Area>NGDText NVARCHAR(200) NULL (the
--           longest value is 62 characters, §13a item 11). Makes API_Log_Id nullable.
--           IX_TC_Energy_NGTL_E6M3_dlp_last_update.
--   Part 2  NO VALUE CHANGE here. The switch catch-up merge corrects history from the vendor's
--           history file for the dates it holds (TC5); dates neither the file nor the polling
--           holds keep their legacy values (L24-1 zeros included) and are reported (§13 item 18).
--   Part 3  P8: staging.usp_TC_Energy_NGTL_E6M3_Process - a blank or NBSP-only value becomes NULL
--           (not 0, L24-1); a leading number is parsed ("331 (...)" -> 331, L24-2); the 12 text
--           columns are filled with the canonical text ('' = blank = unrestricted, TC3); the
--           MERGE updates on change (no longer insert-only, L24-3); inserts carry IsDLP = 0; the
--           DLP columns and PublishedAt are never touched by the legacy proc.
--   Part 4  Grant post-check (ARM\svc_WCSBDshBrd-Dev / -Prd SELECT on canada.NGTL_GP_MMCF and
--           canada.V_TC_Energy_NGTL_Outages) and a report.
-- The canonical-text rule in the patched proc is the design's §7.3 grammar, in T-SQL: NBSP, tab,
-- CR and LF -> space; whitespace runs collapsed; trimmed. 'Unrestricted' (any case) and '' are
-- unrestricted. A number = the whole text, or the text before " (" when it ends with ")".
-- If a part refuses, it raises an error and sets NOEXEC ON; later batches do not run.
--
-- REVERT
--   Proc: 2026-12-16_MakoTcEnergyNgtlE6M3_Revert.sql restores it verbatim from the 2026-12-16
--   capture (insert-only, ' ' -> 0 again).
--   Schema: not reverted by design (§9.8); the new columns are nullable / defaulted, and the view
--   shows them only after H7.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 0. Pre-checks - READ-ONLY.
-- -------------------------------------------------------------------------------------
DECLARE @Problems      NVARCHAR(4000) = N'',
        @Bad           NVARCHAR(2000),
        @MissingGrants NVARCHAR(1000),
        @HourCentral   INT            = DATEPART(HOUR, SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time');

IF (OBJECT_ID(N'canada.TC_Energy_NGTL_E6M3', N'U') IS NULL
    OR OBJECT_ID(N'staging.TC_Energy_NGTL_E6M3', N'U') IS NULL
    OR OBJECT_ID(N'staging.usp_TC_Energy_NGTL_E6M3_Process', N'P') IS NULL
    OR OBJECT_ID(N'canada.V_TC_Energy_NGTL_Transport', N'V') IS NULL
    OR OBJECT_ID(N'vendor.API_Info_Log', N'U') IS NULL)
    BEGIN
        SET @Problems += N' The #24 table, its view, its staging table, its legacy proc or vendor.API_Info_Log is missing.';
    END

IF (ISNULL(COLUMNPROPERTY(OBJECT_ID(N'canada.TC_Energy_NGTL_E6M3'), N'Id', 'IsIdentity'), 0) <> 1)
    BEGIN
        SET @Problems += N' Id is not an IDENTITY (verified 2026-12-16 that it is).';
    END

-- The legacy columns as read from the live catalog on 2026-12-16 (§13a item 1).
DECLARE @Expect TABLE (ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, MaxLength SMALLINT NOT NULL);

INSERT INTO @Expect (ColumnName, TypeName, MaxLength)
    VALUES (N'Id',            N'int',      4),
           (N'RecordDate',    N'datetime', 8),
           (N'API_Log_Id',    N'int',      4),
           (N'ScheduledDate', N'date',     3);

INSERT INTO @Expect (ColumnName, TypeName, MaxLength)
    SELECT a.A + m.M, N'float', 8
        FROM (
            VALUES (N'Egat'), (N'FoothillsSk'), (N'Wgat'), (N'FoothillsBc'), (N'Neda'), (N'Usjr')
        ) AS a (A)
            CROSS JOIN (
                VALUES (N'CGD'), (N'CGDFT'), (N'CGDIT'), (N'NGD')
            ) AS m (M);

SELECT @Bad = STRING_AGG(e.ColumnName, N', ')
    FROM @Expect AS e
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(N'canada.TC_Energy_NGTL_E6M3')
            AND c.name = e.ColumnName
    WHERE c.column_id IS NULL
       OR TYPE_NAME(c.user_type_id) <> e.TypeName
       OR c.max_length <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Columns differ from the 2026-12-16 catalog: ', @Bad, N'.');
    END

-- The 16 columns Part 1 adds: all present (a re-run) or none (a first run), never some.
IF ((
        SELECT COUNT(*)
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'canada.TC_Energy_NGTL_E6M3')
              AND c.name IN (N'dlp_last_update', N'update_timestamp', N'IsDLP', N'PublishedAt',
                             N'EgatCGDText', N'EgatNGDText', N'FoothillsSkCGDText', N'FoothillsSkNGDText',
                             N'WgatCGDText', N'WgatNGDText', N'FoothillsBcCGDText', N'FoothillsBcNGDText',
                             N'NedaCGDText', N'NedaNGDText', N'UsjrCGDText', N'UsjrNGDText')
    ) NOT IN (0, 16))
    BEGIN
        SET @Problems += N' Some but not all of the new columns exist (a partial earlier change; inspect by hand).';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'canada.TC_Energy_NGTL_E6M3')
              AND c.name = N'dlp_last_update'
              AND (TYPE_NAME(c.user_type_id) <> N'datetime2' OR c.scale <> 3)
    ))
    BEGIN
        SET @Problems += N' An existing dlp_last_update is not DATETIME2(3).';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.sql_expression_dependencies AS d
            WHERE d.is_schema_bound_reference = 1
              AND d.referenced_id = OBJECT_ID(N'canada.TC_Energy_NGTL_E6M3')
    ))
    BEGIN
        SET @Problems += N' A schema-bound object references the table; ALTER COLUMN would fail.';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.dm_exec_requests AS r
                CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS q
            WHERE r.session_id <> @@SPID
              AND q.dbid = DB_ID()
              AND q.objectid = OBJECT_ID(N'staging.usp_TC_Energy_NGTL_E6M3_Process')
    ))
    BEGIN
        SET @Problems += N' The legacy #24 proc is executing right now; wait for the legacy run to finish.';
    END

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
        SET @Problems += CONCAT(N' The WCSB dashboard grants are ALREADY missing before this script (', @MissingGrants,
                                N'); restore them before running any TCEnergy hotfix.');
    END

IF (@HourCentral NOT BETWEEN 13 AND 15)
    BEGIN
        PRINT CONCAT(N'H2 warning: it is ', @HourCentral, N':xx Central; the runbook window is 13:00-16:00 (§9.7).');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H2 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'H2: pre-checks passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. New columns (one ALTER, so they arrive together), API_Log_Id nullable, index.
-- -------------------------------------------------------------------------------------
IF (COL_LENGTH(N'canada.TC_Energy_NGTL_E6M3', N'dlp_last_update') IS NULL)
    BEGIN
        ALTER TABLE canada.TC_Energy_NGTL_E6M3
            ADD EgatCGDText         NVARCHAR(200)     NULL,
                EgatNGDText         NVARCHAR(200)     NULL,
                FoothillsSkCGDText  NVARCHAR(200)     NULL,
                FoothillsSkNGDText  NVARCHAR(200)     NULL,
                WgatCGDText         NVARCHAR(200)     NULL,
                WgatNGDText         NVARCHAR(200)     NULL,
                FoothillsBcCGDText  NVARCHAR(200)     NULL,
                FoothillsBcNGDText  NVARCHAR(200)     NULL,
                NedaCGDText         NVARCHAR(200)     NULL,
                NedaNGDText         NVARCHAR(200)     NULL,
                UsjrCGDText         NVARCHAR(200)     NULL,
                UsjrNGDText         NVARCHAR(200)     NULL,
                PublishedAt         DATETIMEOFFSET(0) NULL,
                dlp_last_update DATETIME2(3)      NULL,
                update_timestamp    DATETIME          NOT NULL CONSTRAINT DF_TC_Energy_NGTL_E6M3_update_timestamp DEFAULT (GETDATE()),
                IsDLP               BIT               NULL CONSTRAINT DF_TC_Energy_NGTL_E6M3_IsDLP DEFAULT (0) WITH VALUES;
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'canada.TC_Energy_NGTL_E6M3'), N'API_Log_Id', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE canada.TC_Energy_NGTL_E6M3 ALTER COLUMN API_Log_Id INT NULL;
    END

PRINT N'H2 part 1: text columns, PublishedAt and DLP columns in place; API_Log_Id nullable.';
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'canada.TC_Energy_NGTL_E6M3')
              AND name = N'IX_TC_Energy_NGTL_E6M3_dlp_last_update'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_TC_Energy_NGTL_E6M3_dlp_last_update
            ON canada.TC_Energy_NGTL_E6M3 (dlp_last_update);
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 3. P8 patch of staging.usp_TC_Energy_NGTL_E6M3_Process.
-- Body: production's definition captured 2026-12-16 (sys.sql_modules), kept in its original
-- layout so it diffs against the capture. The Src CTE and the MERGE are replaced; changed lines
-- are marked "DLP".
-- -------------------------------------------------------------------------------------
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

				-- DLP 2026-12-16 (TCEnergy H2, design L24-1, L24-2, L24-3, TC3, P8): parse every cell with
				-- the §7.3 grammar instead of TRY_CAST(x AS FLOAT), which turned the vendor's " "
				-- (unrestricted) into 0 and free text into NULL; keep the canonical text of CGD/NGD.
				;WITH Cells AS (
					SELECT RecordDate,
						   API_Log_Id,
						   CAST(scheduledDate AS DATE) scheduledDate,
						   C.Col,
						   C.Raw
						FROM staging.TC_Energy_NGTL_E6M3
							 CROSS APPLY (VALUES ('EgatCGD', egatCGD), ('EgatCGDFT', egatCGDFT), ('EgatCGDIT', egatCGDIT), ('EgatNGD', egatNGD),
												 ('FoothillsSkCGD', foothillsSkCGD), ('FoothillsSkCGDFT', foothillsSkCGDFT), ('FoothillsSkCGDIT', foothillsSkCGDIT), ('FoothillsSkNGD', foothillsSkNGD),
												 ('WgatCGD', wgatCGD), ('WgatCGDFT', wgatCGDFT), ('WgatCGDIT', wgatCGDIT), ('WgatNGD', wgatNGD),
												 ('FoothillsBcCGD', foothillsBcCGD), ('FoothillsBcCGDFT', foothillsBcCGDFT), ('FoothillsBcCGDIT', foothillsBcCGDIT), ('FoothillsBcNGD', foothillsBcNGD),
												 ('NedaCGD', nedaCGD), ('NedaCGDFT', nedaCGDFT), ('NedaCGDIT', nedaCGDIT), ('NedaNGD', nedaNGD),
												 ('UsjrCGD', usjrCGD), ('UsjrCGDFT', usjrCGDFT), ('UsjrCGDIT', usjrCGDIT), ('UsjrNGD', usjrNGD)) C (Col, Raw)
						WHERE	API_Log_Id = @API_Log_Id
					),
				Parsed AS (
					SELECT X.RecordDate,
						   X.API_Log_Id,
						   X.scheduledDate,
						   X.Col,
						   K.Txt,
						   CASE
								WHEN K.Txt IS NULL OR K.Txt = N'' OR UPPER(K.Txt) = N'UNRESTRICTED' THEN NULL					-- blank = unrestricted: NULL, not 0
								WHEN P.Lead LIKE N'%[0-9]%' AND P.Lead NOT LIKE N'%[^0-9.-]%' THEN CAST(TRY_CAST(P.Lead AS DECIMAL(12,3)) AS FLOAT)	-- "331" or "331 (...)"
								ELSE NULL																						-- other text: "Firm Only", "0% IT"
						   END Num
						FROM Cells X
							 -- canonical text: NBSP/tab/CR/LF -> space, runs collapsed (BIN2 so the marker characters compare by code point), trimmed
							 CROSS APPLY (SELECT LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
												X.Raw COLLATE Latin1_General_BIN2, NCHAR(160), N' '), NCHAR(9), N' '), NCHAR(13), N' '), NCHAR(10), N' '),
												N' ', N' ' + NCHAR(1)), NCHAR(1) + N' ', N''), NCHAR(1), N''))) Txt) K
							 CROSS APPLY (SELECT CASE WHEN CHARINDEX(N' (', K.Txt) > 1 AND RIGHT(K.Txt, 1) = N')' THEN LEFT(K.Txt, CHARINDEX(N' (', K.Txt) - 1) ELSE K.Txt END Lead) P
					),
				Src AS (
					SELECT RecordDate,
						   API_Log_Id,
						   scheduledDate,
						   MAX(CASE WHEN Col = 'EgatCGD' THEN Num END) AS EgatCGD,
						   MAX(CASE WHEN Col = 'EgatCGDFT' THEN Num END) AS EgatCGDFT,
						   MAX(CASE WHEN Col = 'EgatCGDIT' THEN Num END) AS EgatCGDIT,
						   MAX(CASE WHEN Col = 'EgatNGD' THEN Num END) AS EgatNGD,
						   MAX(CASE WHEN Col = 'FoothillsSkCGD' THEN Num END) AS FoothillsSkCGD,
						   MAX(CASE WHEN Col = 'FoothillsSkCGDFT' THEN Num END) AS FoothillsSkCGDFT,
						   MAX(CASE WHEN Col = 'FoothillsSkCGDIT' THEN Num END) AS FoothillsSkCGDIT,
						   MAX(CASE WHEN Col = 'FoothillsSkNGD' THEN Num END) AS FoothillsSkNGD,
						   MAX(CASE WHEN Col = 'WgatCGD' THEN Num END) AS WgatCGD,
						   MAX(CASE WHEN Col = 'WgatCGDFT' THEN Num END) AS WgatCGDFT,
						   MAX(CASE WHEN Col = 'WgatCGDIT' THEN Num END) AS WgatCGDIT,
						   MAX(CASE WHEN Col = 'WgatNGD' THEN Num END) AS WgatNGD,
						   MAX(CASE WHEN Col = 'FoothillsBcCGD' THEN Num END) AS FoothillsBcCGD,
						   MAX(CASE WHEN Col = 'FoothillsBcCGDFT' THEN Num END) AS FoothillsBcCGDFT,
						   MAX(CASE WHEN Col = 'FoothillsBcCGDIT' THEN Num END) AS FoothillsBcCGDIT,
						   MAX(CASE WHEN Col = 'FoothillsBcNGD' THEN Num END) AS FoothillsBcNGD,
						   MAX(CASE WHEN Col = 'NedaCGD' THEN Num END) AS NedaCGD,
						   MAX(CASE WHEN Col = 'NedaCGDFT' THEN Num END) AS NedaCGDFT,
						   MAX(CASE WHEN Col = 'NedaCGDIT' THEN Num END) AS NedaCGDIT,
						   MAX(CASE WHEN Col = 'NedaNGD' THEN Num END) AS NedaNGD,
						   MAX(CASE WHEN Col = 'UsjrCGD' THEN Num END) AS UsjrCGD,
						   MAX(CASE WHEN Col = 'UsjrCGDFT' THEN Num END) AS UsjrCGDFT,
						   MAX(CASE WHEN Col = 'UsjrCGDIT' THEN Num END) AS UsjrCGDIT,
						   MAX(CASE WHEN Col = 'UsjrNGD' THEN Num END) AS UsjrNGD,
						   MAX(CASE WHEN Col = 'EgatCGD' THEN Txt END) AS EgatCGDText,
						   MAX(CASE WHEN Col = 'EgatNGD' THEN Txt END) AS EgatNGDText,
						   MAX(CASE WHEN Col = 'FoothillsSkCGD' THEN Txt END) AS FoothillsSkCGDText,
						   MAX(CASE WHEN Col = 'FoothillsSkNGD' THEN Txt END) AS FoothillsSkNGDText,
						   MAX(CASE WHEN Col = 'WgatCGD' THEN Txt END) AS WgatCGDText,
						   MAX(CASE WHEN Col = 'WgatNGD' THEN Txt END) AS WgatNGDText,
						   MAX(CASE WHEN Col = 'FoothillsBcCGD' THEN Txt END) AS FoothillsBcCGDText,
						   MAX(CASE WHEN Col = 'FoothillsBcNGD' THEN Txt END) AS FoothillsBcNGDText,
						   MAX(CASE WHEN Col = 'NedaCGD' THEN Txt END) AS NedaCGDText,
						   MAX(CASE WHEN Col = 'NedaNGD' THEN Txt END) AS NedaNGDText,
						   MAX(CASE WHEN Col = 'UsjrCGD' THEN Txt END) AS UsjrCGDText,
						   MAX(CASE WHEN Col = 'UsjrNGD' THEN Txt END) AS UsjrNGDText
						FROM Parsed
						GROUP BY RecordDate, API_Log_Id, scheduledDate
					)

					MERGE INTO canada.TC_Energy_NGTL_E6M3 D
					USING Src S ON D.ScheduledDate = S.scheduledDate
					WHEN NOT MATCHED THEN
					INSERT
						(RecordDate, API_Log_Id, ScheduledDate, EgatCGD, EgatCGDFT, EgatCGDIT, EgatNGD, FoothillsSkCGD, FoothillsSkCGDFT, FoothillsSkCGDIT, FoothillsSkNGD,
						WgatCGD, WgatCGDFT, WgatCGDIT, WgatNGD, FoothillsBcCGD, FoothillsBcCGDFT, FoothillsBcCGDIT, FoothillsBcNGD, NedaCGD, NedaCGDFT, NedaCGDIT,
						NedaNGD, UsjrCGD, UsjrCGDFT, UsjrCGDIT, UsjrNGD,
						EgatCGDText, EgatNGDText, FoothillsSkCGDText, FoothillsSkNGDText, WgatCGDText, WgatNGDText,			-- DLP: text columns
						FoothillsBcCGDText, FoothillsBcNGDText, NedaCGDText, NedaNGDText, UsjrCGDText, UsjrNGDText,			-- DLP
						IsDLP)																								-- DLP
					VALUES
						(S.RecordDate, S.API_Log_Id, S.ScheduledDate, S.EgatCGD, S.EgatCGDFT, S.EgatCGDIT, S.EgatNGD, S.FoothillsSkCGD, S.FoothillsSkCGDFT, S.FoothillsSkCGDIT,
						S.FoothillsSkNGD, S.WgatCGD, S.WgatCGDFT, S.WgatCGDIT, S.WgatNGD, S.FoothillsBcCGD, S.FoothillsBcCGDFT, S.FoothillsBcCGDIT, S.FoothillsBcNGD, S.NedaCGD, S.NedaCGDFT,
						S.NedaCGDIT, S.NedaNGD, S.UsjrCGD, S.UsjrCGDFT, S.UsjrCGDIT, S.UsjrNGD,
						S.EgatCGDText, S.EgatNGDText, S.FoothillsSkCGDText, S.FoothillsSkNGDText, S.WgatCGDText, S.WgatNGDText,			-- DLP
						S.FoothillsBcCGDText, S.FoothillsBcNGDText, S.NedaCGDText, S.NedaNGDText, S.UsjrCGDText, S.UsjrNGDText,			-- DLP
						0)																												-- DLP: IsDLP = 0
					WHEN MATCHED AND EXISTS (			-- DLP: update on change (was insert-only, L24-3); NULL-safe
							SELECT S.EgatCGD, S.EgatCGDFT, S.EgatCGDIT, S.EgatNGD, S.FoothillsSkCGD, S.FoothillsSkCGDFT, S.FoothillsSkCGDIT, S.FoothillsSkNGD,
								   S.WgatCGD, S.WgatCGDFT, S.WgatCGDIT, S.WgatNGD, S.FoothillsBcCGD, S.FoothillsBcCGDFT, S.FoothillsBcCGDIT, S.FoothillsBcNGD,
								   S.NedaCGD, S.NedaCGDFT, S.NedaCGDIT, S.NedaNGD, S.UsjrCGD, S.UsjrCGDFT, S.UsjrCGDIT, S.UsjrNGD,
								   S.EgatCGDText COLLATE Latin1_General_BIN2, S.EgatNGDText COLLATE Latin1_General_BIN2,
								   S.FoothillsSkCGDText COLLATE Latin1_General_BIN2, S.FoothillsSkNGDText COLLATE Latin1_General_BIN2,
								   S.WgatCGDText COLLATE Latin1_General_BIN2, S.WgatNGDText COLLATE Latin1_General_BIN2,
								   S.FoothillsBcCGDText COLLATE Latin1_General_BIN2, S.FoothillsBcNGDText COLLATE Latin1_General_BIN2,
								   S.NedaCGDText COLLATE Latin1_General_BIN2, S.NedaNGDText COLLATE Latin1_General_BIN2,
								   S.UsjrCGDText COLLATE Latin1_General_BIN2, S.UsjrNGDText COLLATE Latin1_General_BIN2
							EXCEPT
							SELECT D.EgatCGD, D.EgatCGDFT, D.EgatCGDIT, D.EgatNGD, D.FoothillsSkCGD, D.FoothillsSkCGDFT, D.FoothillsSkCGDIT, D.FoothillsSkNGD,
								   D.WgatCGD, D.WgatCGDFT, D.WgatCGDIT, D.WgatNGD, D.FoothillsBcCGD, D.FoothillsBcCGDFT, D.FoothillsBcCGDIT, D.FoothillsBcNGD,
								   D.NedaCGD, D.NedaCGDFT, D.NedaCGDIT, D.NedaNGD, D.UsjrCGD, D.UsjrCGDFT, D.UsjrCGDIT, D.UsjrNGD,
								   D.EgatCGDText, D.EgatNGDText, D.FoothillsSkCGDText, D.FoothillsSkNGDText, D.WgatCGDText, D.WgatNGDText,
								   D.FoothillsBcCGDText, D.FoothillsBcNGDText, D.NedaCGDText, D.NedaNGDText, D.UsjrCGDText, D.UsjrNGDText
						) THEN
					UPDATE SET																						-- DLP: DLP columns / PublishedAt untouched
						RecordDate = S.RecordDate, API_Log_Id = S.API_Log_Id,
						EgatCGD = S.EgatCGD, EgatCGDFT = S.EgatCGDFT, EgatCGDIT = S.EgatCGDIT, EgatNGD = S.EgatNGD,
						FoothillsSkCGD = S.FoothillsSkCGD, FoothillsSkCGDFT = S.FoothillsSkCGDFT, FoothillsSkCGDIT = S.FoothillsSkCGDIT, FoothillsSkNGD = S.FoothillsSkNGD,
						WgatCGD = S.WgatCGD, WgatCGDFT = S.WgatCGDFT, WgatCGDIT = S.WgatCGDIT, WgatNGD = S.WgatNGD,
						FoothillsBcCGD = S.FoothillsBcCGD, FoothillsBcCGDFT = S.FoothillsBcCGDFT, FoothillsBcCGDIT = S.FoothillsBcCGDIT, FoothillsBcNGD = S.FoothillsBcNGD,
						NedaCGD = S.NedaCGD, NedaCGDFT = S.NedaCGDFT, NedaCGDIT = S.NedaCGDIT, NedaNGD = S.NedaNGD,
						UsjrCGD = S.UsjrCGD, UsjrCGDFT = S.UsjrCGDFT, UsjrCGDIT = S.UsjrCGDIT, UsjrNGD = S.UsjrNGD,
						EgatCGDText = S.EgatCGDText, EgatNGDText = S.EgatNGDText, FoothillsSkCGDText = S.FoothillsSkCGDText, FoothillsSkNGDText = S.FoothillsSkNGDText,
						WgatCGDText = S.WgatCGDText, WgatNGDText = S.WgatNGDText, FoothillsBcCGDText = S.FoothillsBcCGDText, FoothillsBcNGDText = S.FoothillsBcNGDText,
						NedaCGDText = S.NedaCGDText, NedaNGDText = S.NedaNGDText, UsjrCGDText = S.UsjrCGDText, UsjrNGDText = S.UsjrNGDText;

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
-- Part 4. Grant post-check and report.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

DECLARE @MissingGrants NVARCHAR(1000),
        @Msg           NVARCHAR(2048),
        @Rows          INT;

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
        SET @Msg = CONCAT(N'H2 GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants now; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END

SELECT @Rows = COUNT(*)
    FROM canada.TC_Energy_NGTL_E6M3;

PRINT CONCAT(N'H2 done: canada.TC_Energy_NGTL_E6M3 holds ', @Rows, N' row(s), values unchanged; legacy proc patched; WCSB dashboard grants intact.');
GO

SET NOEXEC OFF;
GO
