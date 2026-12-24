USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H1 - Mako: vendor.TC_Energy_Gas_Day_Summary (legacy #16)        ⚠ DELETES
-- (design §9.7 H1, P7, P8, TC8; facts §13a item 1)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only. Run 13:00-16:00 Central,
--                  away from the legacy #16 ticks (04:xx and 08:xx Central).
-- ORDER (§10)      Step 6, after the >= 14-day shadow: H1 -> H2 -> H3 -> H4. Then step 7
--                  (H5, H6, H7, H7b). The legacy loader keeps running: the patched proc writes
--                  the new shape, so rollback (§9.8) is a config switch.
--
-- WHAT IT CHANGES - IN PLACE (the table keeps its object id, Ids and grants; nothing is renamed,
-- swapped, dropped or re-created):
--   Part 0  Read-only pre-checks; nothing changes unless all pass: objects and the §13a column
--           catalog; no partial earlier run; no schema-bound reference; the legacy proc is not
--           executing; the WCSB dashboard grants exist (checked again at the end).
--   Part 1  Adds dlp_last_update DATETIME2(3) NULL (DATETIME would round to 1/300 s and
--           re-update rows every run), update_timestamp DATETIME NOT NULL DEFAULT GETDATE(),
--           IsDLP BIT NULL DEFAULT 0 (existing rows 0), IsLegacySignConvention BIT NOT NULL
--           DEFAULT 0 (the table holds no old-convention day: it starts at gas day 2021-11-15).
--           Makes API_Log_Id nullable (merge-written rows carry NULL).
--   Part 2  vendor.TC_Energy_Gas_Day_Summary_Removed: the table's columns + RemovedAtUtc
--           DATETIME2(3) + RemovedReason VARCHAR(50) (TC8, the Eurostat E4 precedent). It sits in
--           schema vendor and so inherits that schema's SELECT grants - harmless, documented.
--   Part 3  Decision C, L16-2, ARCHIVE FIRST (TC8), one transaction: the fabricated zeros -
--           [Group] Eight / Prorated x FieldReceipts, EndDayLinepack, LinepackRateOfChange,
--           LinepackTarget, TotalSDAccount, TotalOBAAccount, ToleranceMin, ToleranceMax (16 pairs
--           a day). Refuses unless EVERY candidate has Value = 0 AND the count is exactly 16 x the
--           gas days present AND >= the §13a baseline (29,712 rows on 1,857 days, 2026-12-16).
--           DELETE ... OUTPUT deleted.* INTO the archive, so archive and delete are one atomic
--           statement. A re-run finds 0 candidates and skips.
--   Part 4  UNIQUE NONCLUSTERED UX_TC_Energy_Gas_Day_Summary_NaturalKey (ReportDate, [Group],
--           Category) - 0 duplicates (API §3.6); refuses on a duplicate. The clustered PK
--           PK_TC_Energy_Gas_Day_Summary (ReportDate, Group, Category, Id) is unchanged (E6).
--           IX_TC_Energy_Gas_Day_Summary_dlp_last_update.
--   Part 5  P8: staging.usp_TC_Energy_Gas_Day_Summary_Process skips the 16 absent pairs, sets
--           IsLegacySignConvention, inserts with IsDLP = 0 and leaves the DLP columns alone.
--           Runs only if Part 3 succeeded (or had already run).
--   Part 6  Grant post-check: ARM\svc_WCSBDshBrd-Dev and -Prd must still hold SELECT on
--           canada.NGTL_GP_MMCF and canada.V_TC_Energy_NGTL_Outages (this script touches
--           neither; the check is uniform across the TCEnergy hotfixes). Report.
-- If a part refuses, it raises an error and sets NOEXEC ON: later batches compile but do not run
-- (they may print "Invalid column name" while compiling; nothing executes).
--
-- REVERT
--   Proc: 2026-12-16_MakoTcEnergyGasDaySummary_Revert.sql restores it verbatim from the
--   2026-12-16 capture (scratchpad\tcenergy-baseline). ⚠ The restored proc writes the 16
--   fabricated zeros again for every day it re-reads.
--   Schema: not reverted by design (§9.8). By hand, if ever needed: DROP INDEX
--   UX_TC_Energy_Gas_Day_Summary_NaturalKey; the added columns are harmless to legacy readers.
--   Deleted rows: re-insert from vendor.TC_Energy_Gas_Day_Summary_Removed (every column but
--   RemovedAtUtc / RemovedReason; SET IDENTITY_INSERT ON keeps their Ids).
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

IF (OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary', N'U') IS NULL
    OR OBJECT_ID(N'staging.TC_Energy_Gas_Day_Summary', N'U') IS NULL
    OR OBJECT_ID(N'staging.usp_TC_Energy_Gas_Day_Summary_Process', N'P') IS NULL
    OR OBJECT_ID(N'vendor.v_TC_Energy_Gas_Day_Summary', N'V') IS NULL
    OR OBJECT_ID(N'vendor.API_Info_Log', N'U') IS NULL)
    BEGIN
        SET @Problems += N' The #16 table, its view, its staging table, its legacy proc or vendor.API_Info_Log is missing.';
    END

IF (ISNULL(COLUMNPROPERTY(OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary'), N'Id', 'IsIdentity'), 0) <> 1)
    BEGIN
        SET @Problems += N' Id is not an IDENTITY (verified 2026-12-16 that it is).';
    END

-- The legacy columns as read from the live catalog on 2026-12-16 (§13a item 1).
DECLARE @Expect TABLE (ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, MaxLength SMALLINT NOT NULL);

INSERT INTO @Expect (ColumnName, TypeName, MaxLength)
    VALUES (N'Id',         N'int',      4),
           (N'API_Log_Id', N'int',      4),
           (N'ReportDate', N'date',     3),
           (N'RecordDate', N'datetime', 8),
           (N'Group',      N'varchar',  150),
           (N'Category',   N'varchar',  150),
           (N'Value',      N'float',    8);

SELECT @Bad = STRING_AGG(e.ColumnName, N', ')
    FROM @Expect AS e
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary')
            AND c.name = e.ColumnName
    WHERE c.column_id IS NULL
       OR TYPE_NAME(c.user_type_id) <> e.TypeName
       OR c.max_length <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Columns differ from the 2026-12-16 catalog: ', @Bad, N'.');
    END

-- The four columns Part 1 adds: all present (a re-run) or none (a first run), never some.
IF ((
        SELECT COUNT(*)
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary')
              AND c.name IN (N'dlp_last_update', N'update_timestamp', N'IsDLP', N'IsLegacySignConvention')
    ) NOT IN (0, 4))
    BEGIN
        SET @Problems += N' Some but not all of the new columns exist (a partial earlier change; inspect by hand).';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary')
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
              AND d.referenced_id = OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary')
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
              AND q.objectid = OBJECT_ID(N'staging.usp_TC_Energy_Gas_Day_Summary_Process')
    ))
    BEGIN
        SET @Problems += N' The legacy #16 proc is executing right now; wait for the legacy run to finish.';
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
                                N'); restore them (re-capture per §10 step 1) before running any TCEnergy hotfix.');
    END

IF (@HourCentral NOT BETWEEN 13 AND 15)
    BEGIN
        PRINT CONCAT(N'H1 warning: it is ', @HourCentral, N':xx Central; the runbook window is 13:00-16:00 (§9.7).');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H1 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'H1: pre-checks passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. New columns (one ALTER, so they arrive together) and API_Log_Id nullable.
-- -------------------------------------------------------------------------------------
IF (COL_LENGTH(N'vendor.TC_Energy_Gas_Day_Summary', N'dlp_last_update') IS NULL)
    BEGIN
        ALTER TABLE vendor.TC_Energy_Gas_Day_Summary
            ADD dlp_last_update    DATETIME2(3) NULL,
                update_timestamp       DATETIME     NOT NULL CONSTRAINT DF_TC_Energy_Gas_Day_Summary_update_timestamp DEFAULT (GETDATE()),
                IsDLP                  BIT          NULL CONSTRAINT DF_TC_Energy_Gas_Day_Summary_IsDLP DEFAULT (0) WITH VALUES,
                IsLegacySignConvention BIT          NOT NULL CONSTRAINT DF_TC_Energy_Gas_Day_Summary_IsLegacySignConvention DEFAULT (0);
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary'), N'API_Log_Id', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE vendor.TC_Energy_Gas_Day_Summary ALTER COLUMN API_Log_Id INT NULL;
    END

PRINT N'H1 part 1: DLP columns and IsLegacySignConvention in place; API_Log_Id nullable.';
GO

-- -------------------------------------------------------------------------------------
-- Part 2. Archive table: the table's columns in its order (after Part 1) + RemovedAtUtc,
-- RemovedReason. The UNION ALL is deliberate: SELECT ... INTO from a UNION does not inherit the
-- IDENTITY on Id, so DELETE ... OUTPUT deleted.* can store the original Ids.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary_Removed', N'U') IS NULL)
    BEGIN
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(50)) AS RemovedReason
            INTO vendor.TC_Energy_Gas_Day_Summary_Removed
            FROM vendor.TC_Energy_Gas_Day_Summary AS t
            WHERE 1 = 0
        UNION ALL
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(50)) AS RemovedReason
            FROM vendor.TC_Energy_Gas_Day_Summary AS t
            WHERE 1 = 0;
    END

IF ((
        SELECT COUNT(*)
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary_Removed')
    ) <> (
        SELECT COUNT(*) + 2
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary')
    ))
    BEGIN
        RAISERROR(N'H1 part 2 refused: vendor.TC_Energy_Gas_Day_Summary_Removed does not have the table''s columns + 2; inspect it. Nothing was deleted.', 16, 1);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 3. L16-2 fabricated zeros: guard, archive, delete - one transaction (TC8).
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Days          INT,
        @Candidates    INT,
        @NonZero       INT,
        @Archived      INT,
        @Left          INT,
        @MissingGrants NVARCHAR(1000),
        @Msg           NVARCHAR(2048);

-- The 16 pairs: the 8 fields absent from the eight / prorated blocks (§13a item 1).
DECLARE @Absent TABLE ([Group] VARCHAR(150) NOT NULL, Category VARCHAR(150) NOT NULL, PRIMARY KEY ([Group], Category));

INSERT INTO @Absent ([Group], Category)
    SELECT g.G, c.C
        FROM (
            VALUES ('Eight'), ('Prorated')
        ) AS g (G)
            CROSS JOIN (
                VALUES ('FieldReceipts'), ('EndDayLinepack'), ('LinepackRateOfChange'), ('LinepackTarget'),
                       ('TotalSDAccount'), ('TotalOBAAccount'), ('ToleranceMin'), ('ToleranceMax')
            ) AS c (C);

BEGIN TRY
    BEGIN TRANSACTION;

    SELECT @Days = COUNT(DISTINCT t.ReportDate)
        FROM vendor.TC_Energy_Gas_Day_Summary AS t WITH (TABLOCKX, HOLDLOCK);

    SELECT @Candidates = COUNT(*),
           @NonZero = ISNULL(SUM(CASE WHEN t.Value = 0 THEN 0 ELSE 1 END), 0)
        FROM vendor.TC_Energy_Gas_Day_Summary AS t
            JOIN @Absent AS a
                ON  a.[Group] = t.[Group]
                AND a.Category = t.Category;

    IF (@Candidates = 0)
        BEGIN
            COMMIT TRANSACTION;
            PRINT N'H1 part 3: no fabricated zeros left (an earlier run removed them); skipped.';
        END
    ELSE
        BEGIN
            -- Every candidate exactly 0, exactly 16 per gas day present, and at least the
            -- 29,712 rows / 1,857 days measured on 2026-12-16 (the legacy adds 16 a day since).
            IF (@NonZero <> 0 OR @Candidates <> 16 * @Days OR @Candidates < 29712 OR @Days < 1857)
                BEGIN
                    SET @Msg = CONCAT(N'H1 part 3 refused: ', @Candidates, N' candidate row(s), ', @NonZero, N' of them not 0, over ', @Days,
                                      N' gas day(s); expected every one 0, exactly 16 x days, and >= 29,712 rows / 1,857 days (§13a item 1). Nothing was deleted.');
                    THROW 51720, @Msg, 1;
                END

            DELETE t
                OUTPUT deleted.*, SYSUTCDATETIME(), 'L16-2 fabricated zero'
                    INTO vendor.TC_Energy_Gas_Day_Summary_Removed
                FROM vendor.TC_Energy_Gas_Day_Summary AS t
                    JOIN @Absent AS a
                        ON  a.[Group] = t.[Group]
                        AND a.Category = t.Category;

            SET @Archived = @@ROWCOUNT;

            SELECT @Left = COUNT(*)
                FROM vendor.TC_Energy_Gas_Day_Summary AS t
                    JOIN @Absent AS a
                        ON  a.[Group] = t.[Group]
                        AND a.Category = t.Category;

            IF (@Archived <> @Candidates OR @Left <> 0)
                BEGIN
                    SET @Msg = CONCAT(N'H1 part 3 refused: archived/deleted ', @Archived, N' of ', @Candidates, N' candidate(s), ', @Left,
                                      N' left. Rolled back; nothing was deleted.');
                    THROW 51720, @Msg, 1;
                END

            -- Grant post-check inside the transaction (§9.7).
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
                    SET @Msg = CONCAT(N'H1 part 3: GRANT POST-CHECK FAILED (', @MissingGrants, N'). Rolled back.');
                    THROW 51729, @Msg, 1;
                END

            COMMIT TRANSACTION;

            PRINT CONCAT(N'H1 part 3: ', @Archived, N' fabricated zero(s) over ', @Days,
                         N' gas day(s) copied to vendor.TC_Energy_Gas_Day_Summary_Removed and deleted.');
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H1 part 3 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Nothing was deleted; later parts will not run.');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 4. Natural-key uniqueness (UNIQUE NONCLUSTERED; the clustered PK is unchanged) and the
-- conduit index.
-- -------------------------------------------------------------------------------------
IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary')
              AND name = N'UX_TC_Energy_Gas_Day_Summary_NaturalKey'
    ))
    BEGIN
        IF (EXISTS (
                SELECT 1
                    FROM vendor.TC_Energy_Gas_Day_Summary
                    GROUP BY ReportDate, [Group], Category
                    HAVING COUNT(*) > 1
            ))
            BEGIN
                RAISERROR(N'H1 part 4 refused: (ReportDate, Group, Category) is not unique (it was on 2026-12-16, API §3.6); list the duplicates for the owner. The proc patch below will not run.', 16, 1);
                SET NOEXEC ON;
            END
        ELSE
            BEGIN
                CREATE UNIQUE NONCLUSTERED INDEX UX_TC_Energy_Gas_Day_Summary_NaturalKey
                    ON vendor.TC_Energy_Gas_Day_Summary (ReportDate, [Group], Category);

                PRINT N'H1 part 4: UX_TC_Energy_Gas_Day_Summary_NaturalKey created.';
            END
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary')
              AND name = N'IX_TC_Energy_Gas_Day_Summary_dlp_last_update'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_TC_Energy_Gas_Day_Summary_dlp_last_update
            ON vendor.TC_Energy_Gas_Day_Summary (dlp_last_update);
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 5. P8 patch of staging.usp_TC_Energy_Gas_Day_Summary_Process.
-- Body: production's definition captured 2026-12-16 (sys.sql_modules), kept in its original
-- layout so it diffs against the capture. Changed lines are marked "DLP".
-- -------------------------------------------------------------------------------------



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
					  -- DLP 2026-12-16 (TCEnergy H1, design L16-2, P8): the 8 fields absent from the
					  -- eight/prorated blocks are not zeros. Skip the 16 pairs the C# class fabricates.
					  AND NOT (S.[Group] IN ('Eight', 'Prorated')
					           AND S.Category IN ('FieldReceipts', 'EndDayLinepack', 'LinepackRateOfChange', 'LinepackTarget',
					                              'TotalSDAccount', 'TotalOBAAccount', 'ToleranceMin', 'ToleranceMax'))
			)

			MERGE INTO vendor.TC_Energy_Gas_Day_Summary D
			USING Src S ON	D.ReportDate = S.ReportDate AND
							D.[Group] = S.[Group] AND
							D.Category = S.Category
			WHEN NOT MATCHED THEN
				INSERT (API_Log_Id, ReportDate, RecordDate, [Group], Category, Value, IsLegacySignConvention, IsDLP)	-- DLP: flag + IsDLP
				VALUES (S.API_Log_Id, S.ReportDate, S.RecordDate, S.[Group], S.Category, S.Value,
						CASE WHEN S.ReportDate < '2021-11-15' THEN 1 ELSE 0 END, 0)				-- DLP: ReportDate is the gas day here; IsDLP = 0
			WHEN MATCHED AND D.Value <> S.Value THEN
				UPDATE
					SET Value = S.Value,
						RecordDate = S.RecordDate;	-- DLP: dlp_last_update / update_timestamp / IsDLP deliberately untouched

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
-- Part 6. Grant post-check and report.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

DECLARE @MissingGrants NVARCHAR(1000),
        @Msg           NVARCHAR(2048),
        @Rows          INT,
        @Days          INT,
        @Archived      INT;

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
        SET @Msg = CONCAT(N'H1 GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants now; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END

SELECT @Rows = COUNT(*),
       @Days = COUNT(DISTINCT ReportDate)
    FROM vendor.TC_Energy_Gas_Day_Summary;

SELECT @Archived = COUNT(*)
    FROM vendor.TC_Energy_Gas_Day_Summary_Removed;

PRINT CONCAT(N'H1 done: vendor.TC_Energy_Gas_Day_Summary holds ', @Rows, N' row(s) over ', @Days, N' gas day(s); ',
             @Archived, N' row(s) in the _Removed archive; WCSB dashboard grants intact.');
GO

SET NOEXEC OFF;
GO
