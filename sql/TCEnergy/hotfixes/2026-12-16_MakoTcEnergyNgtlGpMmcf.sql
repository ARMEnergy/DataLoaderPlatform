USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H4 - Mako: canada.NGTL_GP_MMCF (legacy #23)                    ⚠ CHANGES VALUES
-- (design §9.7 H4, P7, P8, TC8; facts §13a items 1, 2)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only. Run 13:00-16:00 Central,
--                  away from the legacy #23 ticks (05/11/17/23:xx Central).
-- ORDER (§10)      Step 6: H1 -> H2 -> H3 -> H4, after the >= 14-day shadow. Then step 7 (H6 needs
--                  this script's columns).
--
-- ⚠ IN PLACE ONLY. ARM\svc_WCSBDshBrd-Dev and -Prd hold SELECT on THIS TABLE (§13a item 1). Object
--   grants belong to the object, so the table changes only by ALTER TABLE, UPDATE and INSERT here -
--   never DROP / CREATE, sp_rename, SELECT INTO or a build-and-swap. The data transaction ends with
--   a grant check and rolls back if a grant is gone. The dashboard reads the TABLE, so it sees the
--   NULLs and the new columns (§9.9 item 6).
--
-- WHAT IT CHANGES
--   Part 0  Read-only pre-checks: objects and the §13a column catalog; no partial earlier run; no
--           schema-bound reference; the legacy proc is not executing; the grants exist.
--   Part 1  Adds dlp_last_update DATETIME2(3) NULL, update_timestamp DATETIME NOT NULL DEFAULT
--           GETDATE(), IsDLP BIT NULL DEFAULT 0 (existing rows 0), IsLegacySignConvention BIT NOT
--           NULL DEFAULT 0. ALTER COLUMN API_Log_Id, ProratedNOM and [800NOM] to NULL (metadata
--           only). IX_NGTL_GP_MMCF_dlp_last_update.
--   Part 2  canada.NGTL_GP_MMCF_Removed: the table's columns + RemovedAtUtc DATETIME2(3) +
--           RemovedReason VARCHAR(50) (TC8). Schema canada has no grants, so nobody else reads it.
--   Part 3  One transaction:
--           a. IsLegacySignConvention = 1 where ReportDate <= '2021-11-15' (as-of = gas day + 1,
--              so as-of 2021-11-15 is gas day 2021-11-14, the last old-convention day; T2).
--           b. Decision C, L23-3, ARCHIVE FIRST (TC8): the 7 single-value labels
--                ***NGTL Field Receipts, End of Day Linepack, Linepack Change (Last 24 hours),
--                Linepack Rate of Change, Linepack Target, Total OBA Account (TJ),
--                Total SD Account (TJ)
--              carry ProratedNOM = 0 AND [800NOM] = 0 on every day (CAST('' AS FLOAT) = 0). Refuses
--              unless every row of those labels is (0, 0) or already (NULL, NULL), the rows are
--              exactly 7 x the as-of days present, and >= the §13a baseline (20,342 rows on 2,906
--              days, 2026-12-16). UPDATE ... OUTPUT deleted.* INTO the archive, so the original row
--              is archived and the two columns set to NULL in one atomic statement. A re-run finds
--              no (0, 0) row and skips. ExtrapolatedVOL is never touched.
--           c. Grant post-check; COMMIT.
--   Part 4  P8: staging.usp_NGTL_GP_MMCF_Process - an empty ProratedNOM / [800NOM] cell is NULL (not
--           0); ExtrapolatedVOL keeps the legacy CAST (empty -> 0), because that column stays NOT
--           NULL and a NULL would abort the legacy batch with 515; the sign flag is
--           set, the MERGE updates only when a value changed, inserts carry IsDLP = 0. After the
--           switch this matters only for a rollback (§9.8). Runs only if Part 3 succeeded.
--   Part 5  Grant post-check and a report.
-- If a part refuses, it raises an error and sets NOEXEC ON; later batches do not run.
--
-- REVERT
--   Proc: 2026-12-16_MakoTcEnergyNgtlGpMmcf_Revert.sql restores it verbatim from the 2026-12-16
--   capture. ⚠ The restored proc writes 0 again for the 7 labels on every as-of it re-reads
--   (30 days back) and updates every matched row on every tick.
--   Values: not reverted by design (§9.8); the originals are in canada.NGTL_GP_MMCF_Removed
--   (UPDATE back from it by (ReportDate, VolumeSummary) if ever needed).
--   Schema: not reverted by design.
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

IF (OBJECT_ID(N'canada.NGTL_GP_MMCF', N'U') IS NULL
    OR OBJECT_ID(N'staging.NGTL_GP_MMCF', N'U') IS NULL
    OR OBJECT_ID(N'staging.usp_NGTL_GP_MMCF_Process', N'P') IS NULL
    OR OBJECT_ID(N'canada.V_NGTL_GP_MMCF', N'V') IS NULL
    OR OBJECT_ID(N'vendor.API_Info_Log', N'U') IS NULL)
    BEGIN
        SET @Problems += N' The #23 table, its view, its staging table, its legacy proc or vendor.API_Info_Log is missing.';
    END

IF (ISNULL(COLUMNPROPERTY(OBJECT_ID(N'canada.NGTL_GP_MMCF'), N'Id', 'IsIdentity'), 0) <> 1)
    BEGIN
        SET @Problems += N' Id is not an IDENTITY (verified 2026-12-16 that it is).';
    END

-- The legacy columns as read from the live catalog on 2026-12-16 (§13a item 1).
DECLARE @Expect TABLE (ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, MaxLength SMALLINT NOT NULL);

INSERT INTO @Expect (ColumnName, TypeName, MaxLength)
    VALUES (N'Id',              N'int',      4),
           (N'RecordDate',      N'datetime', 8),
           (N'API_Log_Id',      N'int',      4),
           (N'VolumeSummary',   N'varchar',  150),
           (N'ProratedNOM',     N'float',    8),
           (N'ExtrapolatedVOL', N'float',    8),
           (N'800NOM',          N'float',    8),
           (N'ReportDate',      N'date',     3);

SELECT @Bad = STRING_AGG(e.ColumnName, N', ')
    FROM @Expect AS e
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(N'canada.NGTL_GP_MMCF')
            AND c.name = e.ColumnName
    WHERE c.column_id IS NULL
       OR TYPE_NAME(c.user_type_id) <> e.TypeName
       OR c.max_length <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Columns differ from the 2026-12-16 catalog: ', @Bad, N'.');
    END

IF ((
        SELECT COUNT(*)
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'canada.NGTL_GP_MMCF')
              AND c.name IN (N'dlp_last_update', N'update_timestamp', N'IsDLP', N'IsLegacySignConvention')
    ) NOT IN (0, 4))
    BEGIN
        SET @Problems += N' Some but not all of the new columns exist (a partial earlier change; inspect by hand).';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'canada.NGTL_GP_MMCF')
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
              AND d.referenced_id = OBJECT_ID(N'canada.NGTL_GP_MMCF')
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
              AND q.objectid = OBJECT_ID(N'staging.usp_NGTL_GP_MMCF_Process')
    ))
    BEGIN
        SET @Problems += N' The legacy #23 proc is executing right now; wait for the legacy run to finish.';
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
        PRINT CONCAT(N'H4 warning: it is ', @HourCentral, N':xx Central; the runbook window is 13:00-16:00 (§9.7).');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H4 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'H4: pre-checks passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. New columns (one ALTER), nullability (metadata only), index. Grants are kept: ALTER
-- TABLE never re-creates the object.
-- -------------------------------------------------------------------------------------
IF (COL_LENGTH(N'canada.NGTL_GP_MMCF', N'dlp_last_update') IS NULL)
    BEGIN
        ALTER TABLE canada.NGTL_GP_MMCF
            ADD dlp_last_update    DATETIME2(3) NULL,
                update_timestamp       DATETIME     NOT NULL CONSTRAINT DF_NGTL_GP_MMCF_update_timestamp DEFAULT (GETDATE()),
                IsDLP                  BIT          NULL CONSTRAINT DF_NGTL_GP_MMCF_IsDLP DEFAULT (0) WITH VALUES,
                IsLegacySignConvention BIT          NOT NULL CONSTRAINT DF_NGTL_GP_MMCF_IsLegacySignConvention DEFAULT (0);
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'canada.NGTL_GP_MMCF'), N'API_Log_Id', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE canada.NGTL_GP_MMCF ALTER COLUMN API_Log_Id INT NULL;
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'canada.NGTL_GP_MMCF'), N'ProratedNOM', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE canada.NGTL_GP_MMCF ALTER COLUMN ProratedNOM FLOAT NULL;
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'canada.NGTL_GP_MMCF'), N'800NOM', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE canada.NGTL_GP_MMCF ALTER COLUMN [800NOM] FLOAT NULL;
    END

PRINT N'H4 part 1: DLP columns and IsLegacySignConvention in place; API_Log_Id, ProratedNOM and [800NOM] nullable.';
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'canada.NGTL_GP_MMCF')
              AND name = N'IX_NGTL_GP_MMCF_dlp_last_update'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_NGTL_GP_MMCF_dlp_last_update
            ON canada.NGTL_GP_MMCF (dlp_last_update);
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 2. Archive table: the table's columns in its order (after Part 1) + RemovedAtUtc,
-- RemovedReason. The UNION ALL is deliberate: SELECT ... INTO from a UNION does not inherit the
-- IDENTITY on Id, so OUTPUT deleted.* can store the original Ids. (A NEW table; the granted
-- table itself is never the target of SELECT INTO.)
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'canada.NGTL_GP_MMCF_Removed', N'U') IS NULL)
    BEGIN
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(50)) AS RemovedReason
            INTO canada.NGTL_GP_MMCF_Removed
            FROM canada.NGTL_GP_MMCF AS t
            WHERE 1 = 0
        UNION ALL
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(50)) AS RemovedReason
            FROM canada.NGTL_GP_MMCF AS t
            WHERE 1 = 0;
    END

IF ((
        SELECT COUNT(*)
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'canada.NGTL_GP_MMCF_Removed')
    ) <> (
        SELECT COUNT(*) + 2
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'canada.NGTL_GP_MMCF')
    ))
    BEGIN
        RAISERROR(N'H4 part 2 refused: canada.NGTL_GP_MMCF_Removed does not have the table''s columns + 2; inspect it. Nothing was changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 3. Sign flag + L23-3 fabricated zeros: guard, archive, NULL - one transaction (TC8).
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Days          INT,
        @Rows7         INT,
        @Zero          INT,
        @Null          INT,
        @Other         INT,
        @Flagged       INT,
        @Archived      INT,
        @Left          INT,
        @MissingGrants NVARCHAR(1000),
        @Msg           NVARCHAR(2048);

-- The 7 single-value labels that carry the L23-3 zeros (§13a item 1; not 9: the two tolerance
-- rows are never stored).
DECLARE @Single TABLE (VolumeSummary VARCHAR(150) NOT NULL PRIMARY KEY);

INSERT INTO @Single (VolumeSummary)
    VALUES ('***NGTL Field Receipts'),
           ('End of Day Linepack'),
           ('Linepack Change (Last 24 hours)'),
           ('Linepack Rate of Change'),
           ('Linepack Target'),
           ('Total OBA Account (TJ)'),
           ('Total SD Account (TJ)');

BEGIN TRY
    BEGIN TRANSACTION;

    -- a. The sign-convention flag (T2): as-of <= 2021-11-15 = gas day <= 2021-11-14.
    UPDATE t
        SET t.IsLegacySignConvention = 1
        FROM canada.NGTL_GP_MMCF AS t WITH (TABLOCKX, HOLDLOCK)
        WHERE t.ReportDate <= '2021-11-15'
          AND t.IsLegacySignConvention = 0;

    SET @Flagged = @@ROWCOUNT;

    -- b. L23-3.
    SELECT @Days = COUNT(DISTINCT t.ReportDate)
        FROM canada.NGTL_GP_MMCF AS t;

    SELECT @Rows7 = COUNT(*),
           @Zero = ISNULL(SUM(CASE WHEN t.ProratedNOM = 0 AND t.[800NOM] = 0 THEN 1 ELSE 0 END), 0),
           @Null = ISNULL(SUM(CASE WHEN t.ProratedNOM IS NULL AND t.[800NOM] IS NULL THEN 1 ELSE 0 END), 0)
        FROM canada.NGTL_GP_MMCF AS t
            JOIN @Single AS s
                ON s.VolumeSummary = t.VolumeSummary;

    SET @Other = @Rows7 - @Zero - @Null;

    IF (@Zero = 0 AND @Other = 0)
        BEGIN
            PRINT N'H4 part 3: no fabricated zeros left (an earlier run set them to NULL); skipped.';
        END
    ELSE
        BEGIN
            -- Every row of the 7 labels (0, 0) - or already (NULL, NULL) if the patched proc wrote
            -- it - exactly 7 per as-of day, and at least the 20,342 rows / 2,906 days of 2026-12-16.
            IF (@Other <> 0 OR @Rows7 <> 7 * @Days OR @Rows7 < 20342 OR @Days < 2906)
                BEGIN
                    SET @Msg = CONCAT(N'H4 part 3 refused: ', @Rows7, N' row(s) of the 7 labels over ', @Days, N' as-of day(s); ', @Zero,
                                      N' are (0, 0), ', @Null, N' (NULL, NULL), ', @Other,
                                      N' other. Expected no other, exactly 7 x days, and >= 20,342 rows / 2,906 days (§13a item 1). Nothing changed.');
                    THROW 51724, @Msg, 1;
                END

            UPDATE t
                SET t.ProratedNOM = NULL,
                    t.[800NOM] = NULL
                OUTPUT deleted.*, SYSUTCDATETIME(), 'L23-3 fabricated zero'
                    INTO canada.NGTL_GP_MMCF_Removed
                FROM canada.NGTL_GP_MMCF AS t
                    JOIN @Single AS s
                        ON s.VolumeSummary = t.VolumeSummary
                WHERE t.ProratedNOM = 0
                  AND t.[800NOM] = 0;

            SET @Archived = @@ROWCOUNT;

            SELECT @Left = COUNT(*)
                FROM canada.NGTL_GP_MMCF AS t
                    JOIN @Single AS s
                        ON s.VolumeSummary = t.VolumeSummary
                WHERE t.ProratedNOM = 0
                   OR t.[800NOM] = 0;

            IF (@Archived <> @Zero OR @Left <> 0)
                BEGIN
                    SET @Msg = CONCAT(N'H4 part 3 refused: archived and set to NULL ', @Archived, N' of ', @Zero, N' row(s), ', @Left,
                                      N' zero(s) left. Rolled back; nothing changed.');
                    THROW 51724, @Msg, 1;
                END
        END

    -- c. Grant post-check inside the transaction (§9.7): THIS table is granted.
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
            SET @Msg = CONCAT(N'H4 part 3: GRANT POST-CHECK FAILED (', @MissingGrants, N'). Rolled back.');
            THROW 51729, @Msg, 1;
        END

    COMMIT TRANSACTION;

    PRINT CONCAT(N'H4 part 3: IsLegacySignConvention set on ', @Flagged, N' row(s); ', ISNULL(@Archived, 0),
                 N' fabricated (0, 0) row(s) copied to canada.NGTL_GP_MMCF_Removed and set to NULL.');
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H4 part 3 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Nothing changed; the proc patch below will not run.');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 4. P8 patch of staging.usp_NGTL_GP_MMCF_Process.
-- Body: production's definition captured 2026-12-16 (sys.sql_modules), kept in its original
-- layout so it diffs against the capture. Changed lines are marked "DLP".
-- -------------------------------------------------------------------------------------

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
						CAST(NULLIF(LTRIM(RTRIM(REPLACE(M.ProratedNOM, ',', ''))), '') AS FLOAT) ProratedNOM,			-- DLP 2026-12-16 (TCEnergy H4, L23-3): an empty cell is NULL, not 0
						CAST(REPLACE(M.ExtrapolatedVOL, ',', '') AS FLOAT) ExtrapolatedVOL,	-- unchanged from production on purpose: ExtrapolatedVOL stays NOT NULL (H4 relaxes only ProratedNOM and [800NOM]), so an empty cell keeps the legacy CAST to 0 instead of a NULL that would fail with 515
						CAST(NULLIF(LTRIM(RTRIM(REPLACE(M.[800NOM], ',', ''))), '') AS FLOAT) [800NOM]					-- DLP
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
					(RecordDate, API_Log_Id, VolumeSummary, ProratedNOM, ExtrapolatedVOL, [800NOM], ReportDate,
					 IsLegacySignConvention, IsDLP)																	-- DLP
				VALUES
					(S.RecordDate, S.API_Log_Id, S.VolumeSummary, S.ProratedNOM, S.ExtrapolatedVOL, S.[800NOM], S.ReportDate,
					 CASE WHEN S.ReportDate <= '2021-11-15' THEN 1 ELSE 0 END, 0)									-- DLP: as-of <= 2021-11-15 = old sign convention (T2); IsDLP = 0
			WHEN MATCHED AND EXISTS (			-- DLP: update only when a value changed (NULL-safe)
					SELECT S.ProratedNOM, S.ExtrapolatedVOL, S.[800NOM]
					EXCEPT
					SELECT D.ProratedNOM, D.ExtrapolatedVOL, D.[800NOM]
				) THEN
				UPDATE SET	RecordDate = S.RecordDate,
							API_Log_Id = S.API_Log_Id,
							ProratedNOM = S.ProratedNOM,
							ExtrapolatedVOL = S.ExtrapolatedVOL,
							[800NOM] = S.[800NOM];		-- DLP: DLP columns / IsDLP deliberately untouched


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
-- Part 5. Grant post-check and report.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

DECLARE @MissingGrants NVARCHAR(1000),
        @Msg           NVARCHAR(2048),
        @Rows          INT,
        @Legacy        INT,
        @NullCells     INT,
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
        SET @Msg = CONCAT(N'H4 GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants now; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END

SELECT @Rows = COUNT(*),
       @Legacy = SUM(CASE WHEN IsLegacySignConvention = 1 THEN 1 ELSE 0 END),
       @NullCells = SUM(CASE WHEN ProratedNOM IS NULL THEN 1 ELSE 0 END)
    FROM canada.NGTL_GP_MMCF;

SELECT @Archived = COUNT(*)
    FROM canada.NGTL_GP_MMCF_Removed;

PRINT CONCAT(N'H4 done: canada.NGTL_GP_MMCF holds ', @Rows, N' row(s), ', @Legacy, N' flagged old-convention, ', @NullCells,
             N' with ProratedNOM NULL; ', @Archived, N' archived original(s); WCSB dashboard grants intact.');
GO

SET NOEXEC OFF;
GO
