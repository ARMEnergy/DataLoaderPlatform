USE [Mako];
GO

-- =====================================================================================
-- SH1 - Mako: vendor.Operations_Forecast shared schema (SoCalGas design §9.2, §9.4, §9.5, §9.10;
-- facts §13a items 1, 3, 4, 7). SHARED by SoCalGas and PGE: run ONCE, by whichever module cuts
-- over first (marker DLP_OF_SH1; PGE's runbook checks it and runs this file if absent).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only. In the legacy runner's
--                  quiet window, 00:15-04:15 Central (part 2 rewrites the whole table).
-- ORDER            SoCalGas §10 step 6 / PGE §10 step 6: SH1 -> SH2 -> SH3. Then the module's
--                  own hotfixes (SC-H1, SC-H2 / PG-H1, PG-H2). The legacy loader keeps running
--                  throughout: the patched generic proc (part 6) writes the new shape.
-- WHAT IT CHANGES  IN PLACE (the table keeps its object id, Ids and grants), ONE transaction:
--   Part 0  Read-only pre-checks against the §13a catalog; nothing changes unless all pass. The
--           vendor schema and object grants are captured for the post-check.
--   Part 1  vendor.Operations_Forecast gains ReportDate DATE, ReportHour TINYINT, VintageAt
--           DATETIMEOFFSET(0), dlp_last_update DATETIME2(3), update_timestamp DATETIME
--           (default GETDATE()), IsDLP BIT (default 0) - ALL NULL-able and never tightened (SC9):
--           Standard Edition has no metadata-only NOT NULL add (§13a item 7). The defaults are
--           added without WITH VALUES, so existing rows stay NULL and nothing is rewritten.
--   Part 2  OperationValue real -> FLOAT on the table and on vendor.Operations_Forecast_Raw
--           (decision C, §9.5). The ONLY size-of-data step: it rewrites all ~3.77M rows (132 MB).
--   Part 3  vendor.Operations_Forecast_Archive = the table's columns + ArchivedAtUtc, ArchivedReason
--           (archive before adopt, X4). In schema vendor, so it inherits the schema's SELECT grants.
--   Part 4  vendor.Operations_Forecast_Source gains ParamStyle SMALLINT, ParamHasHour BIT:
--           101 for source 1, 101 + hour for source 4, 23 for sources 2, 3, 5-9 (§13a item 4).
--   Part 5  ASSERTS the five UK_Operations_Forecast_* unique lookup indexes (§9.4, §13a item 3).
--           Creates nothing.
--   Part 6  P8: re-creates vendor.usp_Operations_Forecast_Process_Raw with QUOTED_IDENTIFIER and
--           ANSI_NULLS ON. It fills ReportDate / ReportHour / VintageAt from the log row it
--           processes and sets IsDLP = 0; one transaction per log row; lookup MERGEs WITH (HOLDLOCK);
--           and, for every source whose parameter has no hour (all but 4), it REPLACES the rows of
--           (SourceId, ReportDate) instead of appending, so a rollback keeps one vintage per day.
--           A legacy parameter is read once, so this changes nothing today.
--   Part 7  sp_refreshview on the 12 views (their column metadata follows the FLOAT change;
--           definitions and grants unchanged).
--   Part 8  Grant post-check (THROW and roll back if a captured grant is gone); marker DLP_OF_SH1.
-- If a part refuses, it raises an error, rolls back and sets NOEXEC ON: later batches compile but
-- do not run (they may print "Invalid column name" while compiling; nothing executes).
--
-- REVERT
--   Proc: 2026-12-16_MakoOperationsForecastShared1_Schema_Revert.sql restores the generic proc
--   verbatim from the 2026-12-16 capture (scratchpad\opsforecast-baseline-exact). ⚠ Only before
--   SH3 and before any merge has written: the restored proc leaves the new columns NULL.
--   Schema: not reverted by design (§9.11). The added columns, FLOAT and the archive are harmless
--   to every legacy reader. By hand, if ever needed: drop the archive table.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 0. Pre-checks - READ-ONLY. Captures the grants for Part 8.
-- -------------------------------------------------------------------------------------
DROP TABLE IF EXISTS #DLP_GrantsBefore;

CREATE TABLE #DLP_GrantsBefore
(
    Class          TINYINT       NOT NULL,
    MajorId        INT           NOT NULL,
    MinorId        INT           NOT NULL,
    GranteeId      INT           NOT NULL,
    PermissionName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    State          CHAR(1)       COLLATE DATABASE_DEFAULT NOT NULL
);

DECLARE @Objects TABLE (ObjectName NVARCHAR(256) NOT NULL PRIMARY KEY);

INSERT INTO @Objects (ObjectName)
    VALUES (N'vendor.Operations_Forecast'), (N'vendor.Operations_Forecast_Raw'), (N'vendor.Operations_Forecast_Source'),
           (N'vendor.Operations_Forecast_Group'), (N'vendor.Operations_Forecast_Subgroup'), (N'vendor.Operations_Forecast_Category'),
           (N'vendor.Operations_Forecast_Operation'), (N'vendor.usp_Operations_Forecast_Process_Raw'),
           (N'vendor.v_Operations_Forecast'), (N'vendor.v_Operations_Forecast_SoCalGas_DailyOperations'),
           (N'vendor.v_Operations_Forecast_SoCalGas_DailyOperations_Hourly'), (N'vendor.v_Operations_Forecast_SoCalGas_MaintenanceImpact'),
           (N'vendor.v_Operations_Forecast_PGE_Storage_Actual'), (N'vendor.v_Operations_Forecast_PGE_Storage_Forecast'),
           (N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Actual'), (N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Forecast'),
           (N'vendor.v_Operations_Forecast_PGE_Storage_Actual_OLD'), (N'vendor.v_Operations_Forecast_PGE_Storage_Forecast_OLD'),
           (N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Actual_OLD'), (N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Forecast_OLD');

INSERT INTO #DLP_GrantsBefore (Class, MajorId, MinorId, GranteeId, PermissionName, State)
    SELECT p.class, p.major_id, p.minor_id, p.grantee_principal_id, p.permission_name, p.state
        FROM sys.database_permissions AS p
        WHERE (p.class = 3 AND p.major_id = SCHEMA_ID(N'vendor'))
           OR (p.class = 1 AND p.major_id IN (
                    SELECT OBJECT_ID(o.ObjectName)
                        FROM @Objects AS o
                ));

DECLARE @Problems    NVARCHAR(4000) = N'',
        @Bad         NVARCHAR(2000),
        @NewCols     INT,
        @Rows        BIGINT,
        @MinuteOfDay INT            = DATEDIFF(MINUTE, CAST(CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time' AS DATE) AS DATETIME2(0)),
                                               CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time' AS DATETIME2(0)));

-- The generic proc may be absent (re-creating it after the shared legacy drop is a supported use:
-- part 6 creates it); everything else must exist.
SELECT @Bad = STRING_AGG(o.ObjectName, N', ')
    FROM @Objects AS o
    WHERE OBJECT_ID(o.ObjectName) IS NULL
      AND o.ObjectName <> N'vendor.usp_Operations_Forecast_Process_Raw';

IF (@Bad IS NOT NULL
    OR OBJECT_ID(N'vendor.API_Info', N'U') IS NULL
    OR OBJECT_ID(N'vendor.API_Info_Log', N'U') IS NULL)
    BEGIN
        SET @Problems += CONCAT(N' Missing objects: ', ISNULL(@Bad, N'vendor.API_Info or vendor.API_Info_Log'), N'.');
    END

-- The columns as read from the live catalog on 2026-12-16 (§13a item 1). OperationValue may
-- already be float on a re-run.
DECLARE @Expect TABLE (ColumnId INT NOT NULL, ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, AltType SYSNAME NOT NULL);

INSERT INTO @Expect (ColumnId, ColumnName, TypeName, AltType)
    VALUES (1, N'Id',             N'int',      N'int'),
           (2, N'API_Log_Id',     N'int',      N'int'),
           (3, N'SourceId',       N'smallint', N'smallint'),
           (4, N'GroupId',        N'smallint', N'smallint'),
           (5, N'SubgroupId',     N'smallint', N'smallint'),
           (6, N'CategoryId',     N'smallint', N'smallint'),
           (7, N'CategoryDate',   N'date',     N'date'),
           (8, N'OperationId',    N'smallint', N'smallint'),
           (9, N'OperationValue', N'real',     N'float');

SELECT @Bad = STRING_AGG(e.ColumnName, N', ')
    FROM @Expect AS e
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(N'vendor.Operations_Forecast')
            AND c.column_id = e.ColumnId
            AND c.name = e.ColumnName
    WHERE c.column_id IS NULL
       OR TYPE_NAME(c.user_type_id) NOT IN (e.TypeName, e.AltType)
       OR (e.ColumnId > 1 AND c.is_nullable = 0);

IF (@Bad IS NOT NULL OR ISNULL(COLUMNPROPERTY(OBJECT_ID(N'vendor.Operations_Forecast'), N'Id', 'IsIdentity'), 0) <> 1)
    BEGIN
        SET @Problems += CONCAT(N' vendor.Operations_Forecast differs from the 2026-12-16 catalog: ', ISNULL(@Bad, N'Id is not an IDENTITY'), N'.');
    END

SELECT @NewCols = COUNT(*)
    FROM sys.columns AS c
    WHERE c.object_id = OBJECT_ID(N'vendor.Operations_Forecast')
      AND c.name IN (N'ReportDate', N'ReportHour', N'VintageAt', N'dlp_last_update', N'update_timestamp', N'IsDLP');

IF (@NewCols NOT IN (0, 6))
    BEGIN
        SET @Problems += N' Some but not all of the six new columns exist (a partial earlier change; inspect by hand).';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND (   (c.name = N'dlp_last_update' AND (TYPE_NAME(c.user_type_id) <> N'datetime2' OR c.scale <> 3))
                   OR (c.name IN (N'ReportDate', N'ReportHour', N'VintageAt', N'dlp_last_update', N'update_timestamp', N'IsDLP')
                       AND c.is_nullable = 0))
    ))
    BEGIN
        SET @Problems += N' An existing new column is NOT NULL, or dlp_last_update is not DATETIME2(3).';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'vendor.Operations_Forecast_Raw')
              AND c.name = N'OperationValue'
              AND TYPE_NAME(c.user_type_id) NOT IN (N'real', N'float')
    ))
    BEGIN
        SET @Problems += N' vendor.Operations_Forecast_Raw.OperationValue is neither real nor float.';
    END

-- Part 5: the five unique lookup indexes must already exist (§13a item 3). Nothing is created.
SELECT @Bad = STRING_AGG(n.IndexName, N', ')
    FROM (
        VALUES (N'vendor.Operations_Forecast_Source',    N'UK_Operations_Forecast_Source_Name'),
               (N'vendor.Operations_Forecast_Group',     N'UK_Operations_Forecast_Group_Name'),
               (N'vendor.Operations_Forecast_Category',  N'UK_Operations_Forecast_Category_Name'),
               (N'vendor.Operations_Forecast_Operation', N'UK_Operations_Forecast_Operation_Name'),
               (N'vendor.Operations_Forecast_Subgroup',  N'UK_Operations_Forecast_Subgroup_GroupId_Name')
    ) AS n (TableName, IndexName)
    WHERE NOT EXISTS (
            SELECT 1
                FROM sys.indexes AS i
                WHERE i.object_id = OBJECT_ID(n.TableName)
                  AND i.name = n.IndexName
                  AND i.is_unique = 1
          );

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Missing unique lookup index(es): ', @Bad, N' (they existed on 2026-12-16; restore them first).');
    END

-- The nine sources at their verified ids (§13a item 4).
SELECT @Bad = STRING_AGG(CONCAT(n.Id, N' ', n.Name), N'; ')
    FROM (
        VALUES (1, 'SoCalGas Daily Operations'), (2, 'PG&E Storage Activity'), (3, 'PG&E Supply & Demand'),
               (4, 'SoCalGas Daily Operations (Hourly)'), (5, 'SoCalGas Maintenance Impact'),
               (6, 'PG&E Storage Activity Forecast'), (7, 'PG&E Storage Activity Actual'),
               (8, 'PG&E Supply & Demand Forecast'), (9, 'PG&E Supply & Demand Actual')
    ) AS n (Id, Name)
    WHERE NOT EXISTS (
            SELECT 1
                FROM vendor.Operations_Forecast_Source AS s
                WHERE s.Id = n.Id
                  AND s.Name = n.Name
          );

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' vendor.Operations_Forecast_Source differs from the 2026-12-16 catalog: ', @Bad, N'.');
    END

IF (EXISTS (
        SELECT 1
            FROM sys.triggers
            WHERE parent_id = OBJECT_ID(N'vendor.Operations_Forecast')
    )
    OR EXISTS (
        SELECT 1
            FROM sys.sql_expression_dependencies AS d
            WHERE d.is_schema_bound_reference = 1
              AND d.referenced_id IN (OBJECT_ID(N'vendor.Operations_Forecast'), OBJECT_ID(N'vendor.Operations_Forecast_Raw'))
    ))
    BEGIN
        SET @Problems += N' A trigger or a schema-bound object now references the table (none on 2026-12-16).';
    END

SELECT @Rows = SUM(ps.row_count)
    FROM sys.dm_db_partition_stats AS ps
    WHERE ps.object_id = OBJECT_ID(N'vendor.Operations_Forecast')
      AND ps.index_id IN (0, 1);

IF (ISNULL(@Rows, 0) < 3766194)
    BEGIN
        SET @Problems += CONCAT(N' vendor.Operations_Forecast holds ', ISNULL(@Rows, 0), N' row(s), fewer than the 3,766,194 of 2026-12-16 (append-only table).');
    END

IF (EXISTS (
        SELECT 1
            FROM sys.dm_exec_requests AS r
                CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS q
            WHERE r.session_id <> @@SPID
              AND q.dbid = DB_ID()
              AND q.objectid = OBJECT_ID(N'vendor.usp_Operations_Forecast_Process_Raw')
    ))
    BEGIN
        SET @Problems += N' The generic legacy proc is executing right now; wait for the legacy tick to finish.';
    END

IF (@MinuteOfDay NOT BETWEEN 15 AND 255)
    BEGIN
        PRINT CONCAT(N'SH1 warning: it is ', @MinuteOfDay / 60, N':', RIGHT(CONCAT(N'0', @MinuteOfDay % 60), 2),
                     N' Central; the runbook window is 00:15-04:15 (part 2 rewrites the whole table under a schema lock).');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'SH1 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT CONCAT(N'SH1: pre-checks passed (', @Rows, N' rows; ', @NewCols, N' of 6 new columns already present). Opening the transaction.');
    END
GO

-- -------------------------------------------------------------------------------------
-- Parts 1, 2, 4 (columns). Opens the ONE transaction that Part 8 commits.
-- -------------------------------------------------------------------------------------
SET XACT_ABORT ON;

DECLARE @Msg NVARCHAR(2048);

BEGIN TRY
    BEGIN TRANSACTION;

    IF (COL_LENGTH(N'vendor.Operations_Forecast', N'ReportDate') IS NULL)
        BEGIN
            ALTER TABLE vendor.Operations_Forecast
                ADD ReportDate          DATE              NULL,
                    ReportHour          TINYINT           NULL,
                    VintageAt           DATETIMEOFFSET(0) NULL,
                    dlp_last_update DATETIME2(3)      NULL,
                    update_timestamp    DATETIME          NULL CONSTRAINT DF_Operations_Forecast_update_timestamp DEFAULT (GETDATE()),
                    IsDLP               BIT               NULL CONSTRAINT DF_Operations_Forecast_IsDLP DEFAULT (0);

            PRINT N'SH1 part 1: six NULL-able columns added (metadata only).';
        END

    IF (EXISTS (
            SELECT 1
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.Operations_Forecast')
                  AND c.name = N'OperationValue'
                  AND TYPE_NAME(c.user_type_id) = N'real'
        ))
        BEGIN
            ALTER TABLE vendor.Operations_Forecast ALTER COLUMN OperationValue FLOAT NULL;

            PRINT N'SH1 part 2: vendor.Operations_Forecast.OperationValue is FLOAT.';
        END

    IF (EXISTS (
            SELECT 1
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.Operations_Forecast_Raw')
                  AND c.name = N'OperationValue'
                  AND TYPE_NAME(c.user_type_id) = N'real'
        ))
        BEGIN
            ALTER TABLE vendor.Operations_Forecast_Raw ALTER COLUMN OperationValue FLOAT NULL;

            PRINT N'SH1 part 2: vendor.Operations_Forecast_Raw.OperationValue is FLOAT.';
        END

    IF (COL_LENGTH(N'vendor.Operations_Forecast_Source', N'ParamStyle') IS NULL)
        BEGIN
            ALTER TABLE vendor.Operations_Forecast_Source
                ADD ParamStyle   SMALLINT NULL,
                    ParamHasHour BIT      NULL;

            PRINT N'SH1 part 4: ParamStyle / ParamHasHour added to vendor.Operations_Forecast_Source.';
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'SH1 parts 1-2 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Parts 3 and 4 (data). Separate batch: the archive copies the table's FINAL column list, and
-- the _Source update names the columns added above.
-- -------------------------------------------------------------------------------------
SET XACT_ABORT ON;

DECLARE @Msg NVARCHAR(2048);

IF (@@TRANCOUNT <> 1)
    BEGIN
        RAISERROR(N'SH1 part 3 refused: the SH1 transaction is not open (an earlier part failed or the script was run in pieces). Nothing further runs.', 16, 1);
        SET NOEXEC ON;
    END
GO

SET XACT_ABORT ON;

DECLARE @Msg NVARCHAR(2048);

BEGIN TRY
    -- The UNION ALL is deliberate: SELECT ... INTO from a UNION does not inherit the IDENTITY on Id,
    -- so archive inserts keep the original Ids (and a row may be archived more than once).
    IF (OBJECT_ID(N'vendor.Operations_Forecast_Archive', N'U') IS NULL)
        BEGIN
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                INTO vendor.Operations_Forecast_Archive
                FROM vendor.Operations_Forecast AS t
                WHERE 1 = 0
            UNION ALL
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                FROM vendor.Operations_Forecast AS t
                WHERE 1 = 0;

            CREATE CLUSTERED INDEX CX_Operations_Forecast_Archive
                ON vendor.Operations_Forecast_Archive (SourceId, Id, ArchivedAtUtc);

            PRINT N'SH1 part 3: vendor.Operations_Forecast_Archive created.';
        END

    IF ((
            SELECT COUNT(*)
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.Operations_Forecast_Archive')
        ) <> (
            SELECT COUNT(*) + 2
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.Operations_Forecast')
        ))
        BEGIN
            THROW 51740, N'SH1 part 3: vendor.Operations_Forecast_Archive does not have the table''s columns + 2; inspect it.', 1;
        END

    -- Explicit styles per source (§13a item 4): parse-equal to the views' TRY_CAST on all 12,914 log rows.
    EXEC (N'UPDATE s
                SET s.ParamStyle = n.ParamStyle,
                    s.ParamHasHour = n.ParamHasHour
                FROM vendor.Operations_Forecast_Source AS s
                    JOIN (
                        VALUES (1, CAST(101 AS SMALLINT), CAST(0 AS BIT)),
                               (2, 23, 0),
                               (3, 23, 0),
                               (4, 101, 1),
                               (5, 23, 0),
                               (6, 23, 0),
                               (7, 23, 0),
                               (8, 23, 0),
                               (9, 23, 0)
                    ) AS n (Id, ParamStyle, ParamHasHour)
                        ON n.Id = s.Id
                WHERE s.ParamStyle IS NULL
                   OR s.ParamStyle <> n.ParamStyle
                   OR s.ParamHasHour IS NULL
                   OR s.ParamHasHour <> n.ParamHasHour;');

    PRINT N'SH1 part 4: ParamStyle / ParamHasHour set for sources 1-9.';
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'SH1 parts 3-4 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 6. P8 patch of vendor.usp_Operations_Forecast_Process_Raw, still inside the transaction.
-- Body: production's definition captured 2026-12-16 (sys.sql_modules), kept in its original
-- layout so it diffs against the capture. Changed lines are marked "DLP". Created with
-- QUOTED_IDENTIFIER and ANSI_NULLS ON (the filtered index of SH3 requires them for writers).
-- -------------------------------------------------------------------------------------
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO


--EXEC vendor.usp_SoCalGas_DailyOperations_Process_Raw

-- DLP_OF_SH1 2026-12-16 (SoCalGas design §9.2, §9.4, §9.10 SH1 part 6, P8). See the SH1 header.
CREATE OR ALTER PROCEDURE [vendor].[usp_Operations_Forecast_Process_Raw]
	@SourceName VARCHAR(150)
AS
BEGIN
	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT,
			@ReportDate DATE,					-- DLP: the vintage, from the log row (§9.2)
			@ReportHour TINYINT,				-- DLP
			@VintageAt DATETIMEOFFSET(0),		-- DLP
			@Replace BIT						-- DLP: 1 = replace (SourceId, ReportDate), 0 = append

	SELECT @API_Id = Id
		FROM vendor.API_Info
		WHERE Name = @SourceName

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC

			BEGIN TRANSACTION	-- DLP: one transaction per log row

			-- Merge Source
			;WITH Src AS (
				SELECT DISTINCT SourceName
					FROM vendor.Operations_Forecast_Raw
					WHERE API_Log_Id = @API_Log_Id
			)

			MERGE INTO vendor.Operations_Forecast_Source WITH (HOLDLOCK) D	-- DLP: HOLDLOCK
			USING Src S ON D.Name = S.SourceName
			WHEN NOT MATCHED THEN INSERT (Name)
			VALUES (S.SourceName);

			-- Merge Groups
			;WITH Src AS (
				SELECT DISTINCT GroupName
					FROM vendor.Operations_Forecast_Raw
					WHERE API_Log_Id = @API_Log_Id
			)

			MERGE INTO vendor.Operations_Forecast_Group WITH (HOLDLOCK) D	-- DLP: HOLDLOCK
			USING Src S ON D.Name = S.GroupName
			WHEN NOT MATCHED THEN INSERT (Name)
			VALUES (S.GroupName);

			-- Merge Subgroups
			;WITH Src AS (
				SELECT DISTINCT G.Id GroupId, SubgroupName
					FROM vendor.Operations_Forecast_Raw R
						 JOIN vendor.Operations_Forecast_Group G ON R.GroupName = G.Name
					WHERE API_Log_Id = @API_Log_Id AND LEN(ISNULL(SubgroupName, '')) > 0
			)

			MERGE INTO vendor.Operations_Forecast_Subgroup WITH (HOLDLOCK) D	-- DLP: HOLDLOCK
			USING Src S ON D.Name = S.SubgroupName AND D.GroupId = S.GroupId
			WHEN NOT MATCHED THEN INSERT (GroupId, Name)
			VALUES (S.GroupId, S.SubgroupName);

			-- Merge Categories
			;WITH Src AS (
				SELECT DISTINCT CategoryName
					FROM vendor.Operations_Forecast_Raw
					WHERE API_Log_Id = @API_Log_Id
			)

			MERGE INTO vendor.Operations_Forecast_Category WITH (HOLDLOCK) D	-- DLP: HOLDLOCK
			USING Src S ON D.Name = S.CategoryName
			WHEN NOT MATCHED THEN INSERT (Name)
			VALUES (S.CategoryName);

			-- Merge Operations
			;WITH Src AS (
				SELECT DISTINCT OperationName, CASE WHEN OperationName LIKE 'Total %' THEN 1 ELSE 0 END IsTotal
					FROM vendor.Operations_Forecast_Raw
					WHERE API_Log_Id = @API_Log_Id
			)

			MERGE INTO vendor.Operations_Forecast_Operation WITH (HOLDLOCK) D	-- DLP: HOLDLOCK
			USING Src S ON D.Name = S.OperationName
			WHEN NOT MATCHED THEN INSERT (Name, IsTotal)
			VALUES (S.OperationName, S.IsTotal);

			-- DLP: the vintage of this log row. The source's explicit style (101 MM/dd/yyyy[ HH],
			-- 23 yyyy-MM-dd) equals the views' TRY_CAST on every log row (§13a item 4); an unknown
			-- source falls back to that TRY_CAST and appends, as before.
			SELECT @ReportDate = CASE
									WHEN S.ParamStyle = 101 THEN TRY_CONVERT(DATE, LEFT(L.API_Param, 10), 101)
									WHEN S.ParamStyle = 23 THEN TRY_CONVERT(DATE, LEFT(L.API_Param, 10), 23)
									WHEN L.API_Param LIKE '% %' THEN TRY_CAST(LEFT(L.API_Param, CHARINDEX(' ', L.API_Param)) AS DATE)
									ELSE TRY_CAST(L.API_Param AS DATE)
								 END,
				   @ReportHour = CASE
									WHEN S.ParamHasHour = 1 OR (S.ParamHasHour IS NULL AND L.API_Param LIKE '% %')
									THEN TRY_CAST(RIGHT(L.API_Param, LEN(L.API_Param) - CHARINDEX(' ', L.API_Param)) AS TINYINT)
								 END,
				   @VintageAt = CONVERT(DATETIMEOFFSET(0), L.RecordDate AT TIME ZONE 'Central Standard Time'),
				   @Replace = CASE WHEN S.ParamStyle IS NOT NULL AND S.ParamHasHour = 0 THEN 1 ELSE 0 END
				FROM vendor.API_Info_Log L
					 LEFT JOIN vendor.Operations_Forecast_Source S ON S.Name = @SourceName
				WHERE L.Id = @API_Log_Id

			-- DLP: replace this vintage's (SourceId, ReportDate) scope instead of appending (all but
			-- source 4), so a rollback after the switch keeps one vintage per day (§9.11).
			IF (@Replace = 1 AND @ReportDate IS NOT NULL)
				BEGIN
					DELETE D
						FROM vendor.Operations_Forecast D
						WHERE D.ReportDate = @ReportDate
						  AND D.SourceId IN (
								SELECT S.Id
									FROM vendor.Operations_Forecast_Raw R
										 JOIN vendor.Operations_Forecast_Source S ON R.SourceName = S.Name
									WHERE R.API_Log_Id = @API_Log_Id
							  )
				END

			INSERT INTO vendor.Operations_Forecast (API_Log_Id, SourceId, GroupId, SubgroupId, CategoryId, CategoryDate, OperationId, OperationValue,
													ReportDate, ReportHour, VintageAt, IsDLP)	-- DLP: vintage columns; legacy rows IsDLP = 0
			SELECT R.API_Log_Id, S.Id, G.Id, SG.Id, C.Id, CAST(R.CategoryDate AS DATE), O.Id, R.OperationValue,
				   @ReportDate, @ReportHour, @VintageAt, 0											-- DLP
				FROM vendor.Operations_Forecast_Raw R
					 JOIN vendor.Operations_Forecast_Source S ON R.SourceName = S.Name
					 JOIN vendor.Operations_Forecast_Group G ON R.GroupName = G.Name
					 JOIN vendor.Operations_Forecast_Category C ON R.CategoryName = C.Name
					 JOIN vendor.Operations_Forecast_Operation O ON R.OperationName = O.Name
					 LEFT JOIN vendor.Operations_Forecast_Subgroup SG ON R.SubgroupName = SG.Name AND G.Id = SG.GroupId
				WHERE R.API_Log_Id = @API_Log_Id

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

			COMMIT TRANSACTION	-- DLP

		END

	-- Clean up. Delete "Raw" data that's over a month old
	DELETE R
		FROM vendor.Operations_Forecast_Raw R
			 JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE A.IsProcessed = 1 AND A.RecordDate < DATEADD(MONTH, -1, GETDATE())
END
GO

-- -------------------------------------------------------------------------------------
-- Parts 7 and 8. Refresh the views, verify, post-check the grants, mark, COMMIT.
-- -------------------------------------------------------------------------------------
SET XACT_ABORT ON;

DECLARE @Msg           NVARCHAR(2048),
        @MissingGrants NVARCHAR(2000),
        @Marker        SQL_VARIANT;

BEGIN TRY
    IF (@@TRANCOUNT <> 1)
        BEGIN
            THROW 51740, N'SH1 part 8: the SH1 transaction is not open (an earlier part failed).', 1;
        END

    IF (NOT EXISTS (
            SELECT 1
                FROM sys.sql_modules AS m
                WHERE m.object_id = OBJECT_ID(N'vendor.usp_Operations_Forecast_Process_Raw')
                  AND m.definition LIKE N'%DLP_OF_SH1%'
                  AND m.uses_quoted_identifier = 1
                  AND m.uses_ansi_nulls = 1
        ))
        BEGIN
            THROW 51740, N'SH1 part 6: the patched generic proc is not in place (its CREATE failed); rolling back.', 1;
        END

    IF (COL_LENGTH(N'vendor.Operations_Forecast', N'IsDLP') IS NULL
        OR COL_LENGTH(N'vendor.Operations_Forecast_Source', N'ParamHasHour') IS NULL
        OR OBJECT_ID(N'vendor.Operations_Forecast_Archive', N'U') IS NULL
        OR EXISTS (
                SELECT 1
                    FROM sys.columns AS c
                    WHERE c.object_id IN (OBJECT_ID(N'vendor.Operations_Forecast'), OBJECT_ID(N'vendor.Operations_Forecast_Raw'))
                      AND c.name = N'OperationValue'
                      AND TYPE_NAME(c.user_type_id) <> N'float'
            )
        OR EXISTS (
                SELECT 1
                    FROM vendor.Operations_Forecast_Source AS s
                    WHERE s.Id BETWEEN 1 AND 9
                      AND s.ParamStyle IS NULL
            ))
        BEGIN
            THROW 51740, N'SH1 verify: a column, the FLOAT change, the archive or a ParamStyle is missing; rolling back.', 1;
        END

    -- Part 7: metadata of the non-schema-bound views follows the FLOAT change.
    EXEC sp_refreshview N'vendor.v_Operations_Forecast';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_SoCalGas_DailyOperations';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_SoCalGas_DailyOperations_Hourly';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_SoCalGas_MaintenanceImpact';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_PGE_Storage_Actual';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_PGE_Storage_Forecast';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Actual';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Forecast';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_PGE_Storage_Actual_OLD';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_PGE_Storage_Forecast_OLD';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Actual_OLD';
    EXEC sp_refreshview N'vendor.v_Operations_Forecast_PGE_Supply_Demand_Forecast_OLD';

    -- Part 8: every grant captured in Part 0 still exists.
    SELECT @MissingGrants = STRING_AGG(CONCAT(g.PermissionName, N' class ', g.Class, N' on ', ISNULL(OBJECT_NAME(g.MajorId), SCHEMA_NAME(g.MajorId)),
                                              N' to ', USER_NAME(g.GranteeId)), N'; ')
        FROM #DLP_GrantsBefore AS g
        WHERE NOT EXISTS (
                SELECT 1
                    FROM sys.database_permissions AS p
                    WHERE p.class = g.Class
                      AND p.major_id = g.MajorId
                      AND p.minor_id = g.MinorId
                      AND p.grantee_principal_id = g.GranteeId
                      AND p.permission_name COLLATE DATABASE_DEFAULT = g.PermissionName
                      AND p.state COLLATE DATABASE_DEFAULT = g.State
              );

    IF (@MissingGrants IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'SH1 GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). Rolling back.');
            THROW 51749, @Msg, 1;
        END

    SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'SH1 applied ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

    IF (EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
                  AND ep.minor_id = 0
                  AND ep.name = N'DLP_OF_SH1'
        ))
        BEGIN
            EXEC sp_updateextendedproperty @name = N'DLP_OF_SH1', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';
        END
    ELSE
        BEGIN
            EXEC sp_addextendedproperty @name = N'DLP_OF_SH1', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';
        END

    COMMIT TRANSACTION;

    PRINT N'SH1 done: six NULL-able columns, OperationValue FLOAT, the archive, ParamStyle, the patched generic proc; views refreshed; grants intact; marker DLP_OF_SH1 set. Next: SH2.';
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'SH1 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH
GO

SET NOEXEC OFF;
GO
