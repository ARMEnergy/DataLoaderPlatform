USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H1 - Mako: the forecast and market-balances tables (design §8.5 H1, P7, P8)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only. Run between two legacy
--                  API_Loader ticks (it runs every 10 min); the balances PK rebuild holds a
--                  lock on the 2.09M-row table for about a minute.
-- ORDER (§9)       Step 6, after the >= 7-day shadow, BEFORE H4a. The legacy loader keeps
--                  running: the patched procs write the new shape.
--
-- WHAT IT CHANGES (each part re-checks its own state, so the script is re-runnable)
--   vendor.Gaslytics_14_Day_Ahead (1,680 rows)
--     1. adds ReportDate DATE, dlp_last_update DATETIME2(3), update_timestamp DATETIME
--        NOT NULL DEFAULT GETDATE(), IsDLP BIT DEFAULT 0 (existing rows 0);
--     2. backfills ReportDate once from vendor.API_Info_Log (TRY_CAST(API_Param AS DATE));
--     3. O6: deletes the 28 mislabelled re-stores (ReportDate <> forecastDate: the
--        2026-09-04 and 2026-11-21 copies of the previous vintage, D3). Refuses unless there
--        are exactly 28 and every one has a correctly-labelled twin. The 28 rows are first
--        copied to vendor.Gaslytics_14_Day_Ahead_O6Deleted;
--     4. PK (API_Log_Id, Id) -> PK_Gaslytics_14_Day_Ahead (forecastDate, flowDate, modelId);
--        key columns NOT NULL; API_Log_Id nullable. Id is already an IDENTITY (checked);
--     5. index IX_Gaslytics_14_Day_Ahead_dlp_last_update.
--   vendor.Gaslytics_Market_Balances (2.09M rows)
--     1. adds the same three DLP columns. NO ReportDate column: the view derives it
--        from flowDate (H4a; equal on every row, API §9.6, §12a);
--     2. PK (API_Log_Id, Id) -> PK_Gaslytics_Market_Balances (flowDate, dateFrequency,
--        geographyPovId, concept, category, rowOrderRanking), after re-checking it is
--        unique with no NULLs; key columns NOT NULL; API_Log_Id nullable. ⚠ SQL Server
--        prints warning 1945 (max key 911 bytes > 900) because the key strings are
--        NVARCHAR(150) - kept for type compatibility; real keys are ~120 bytes;
--     3. index IX_Gaslytics_Market_Balances_dlp_last_update.
--   staging.usp_API_Gaslytics_14_Day_Ahead_Process / _Market_Balances_Process (P8)
--     inserts only keys not already present and sets IsDLP = 0 (+ 14-day ReportDate =
--     forecastDate), so the legacy loader still writes the new key shapes - and a rollback
--     (§8.7) needs no schema revert. Patched BEFORE the PK change, so no legacy tick can hit
--     a duplicate key in between.
--
-- dlp_last_update is DATETIME2(3), not the house DATETIME (§12a): arm.ModifiedAtUtc is
-- DATETIME2(3) and DATETIME rounds to 1/300 s, which would keep "dlp_last_update <
-- ModifiedAtUtc" true and re-update rows every run.
--
-- REVERT
--   Procs: 2026-12-16_MakoGaslyticsSmallTables_Revert.sql restores both verbatim from the
--   2026-12-16 production capture. The schema changes are NOT reverted (P8 makes rollback a
--   config switch, §8.7). By hand, if ever needed: drop the new PKs and re-add
--   (API_Log_Id, Id) - only possible while no merge-written row (API_Log_Id NULL) exists;
--   re-insert the 28 rows from vendor.Gaslytics_14_Day_Ahead_O6Deleted (SET IDENTITY_INSERT).
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions. Any failure stops the whole script before anything changes.
-- -------------------------------------------------------------------------------------
DECLARE @Problems NVARCHAR(2000) = N'',
        @Bad      NVARCHAR(1000);

IF (OBJECT_ID(N'vendor.Gaslytics_14_Day_Ahead', N'U') IS NULL
    OR OBJECT_ID(N'vendor.Gaslytics_Market_Balances', N'U') IS NULL
    OR OBJECT_ID(N'vendor.API_Info_Log', N'U') IS NULL
    OR OBJECT_ID(N'staging.API_Gaslytics_14_Day_Ahead', N'U') IS NULL
    OR OBJECT_ID(N'staging.API_Gaslytics_Market_Balances', N'U') IS NULL
    OR OBJECT_ID(N'staging.usp_API_Gaslytics_14_Day_Ahead_Process', N'P') IS NULL
    OR OBJECT_ID(N'staging.usp_API_Gaslytics_Market_Balances_Process', N'P') IS NULL)
    BEGIN
        SET @Problems += N' A Gaslytics table, staging table or legacy proc is missing.';
    END

IF (ISNULL(COLUMNPROPERTY(OBJECT_ID(N'vendor.Gaslytics_14_Day_Ahead'), N'Id', 'IsIdentity'), 0) <> 1
    OR ISNULL(COLUMNPROPERTY(OBJECT_ID(N'vendor.Gaslytics_Market_Balances'), N'Id', 'IsIdentity'), 0) <> 1)
    BEGIN
        SET @Problems += N' Id is not an IDENTITY on both tables (verified 2026-12-16 that it is).';
    END

DECLARE @Expect TABLE (TableName SYSNAME NOT NULL, ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, MaxLength SMALLINT NOT NULL);

INSERT INTO @Expect (TableName, ColumnName, TypeName, MaxLength)
    VALUES (N'vendor.Gaslytics_14_Day_Ahead',    N'API_Log_Id',      N'int',      4),
           (N'vendor.Gaslytics_14_Day_Ahead',    N'forecastDate',    N'date',     3),
           (N'vendor.Gaslytics_14_Day_Ahead',    N'flowDate',        N'datetime', 8),
           (N'vendor.Gaslytics_14_Day_Ahead',    N'modelId',         N'nvarchar', 300),
           (N'vendor.Gaslytics_Market_Balances', N'API_Log_Id',      N'int',      4),
           (N'vendor.Gaslytics_Market_Balances', N'flowDate',        N'date',     3),
           (N'vendor.Gaslytics_Market_Balances', N'dateFrequency',   N'nvarchar', 300),
           (N'vendor.Gaslytics_Market_Balances', N'geographyPovId',  N'int',      4),
           (N'vendor.Gaslytics_Market_Balances', N'concept',         N'nvarchar', 300),
           (N'vendor.Gaslytics_Market_Balances', N'category',        N'nvarchar', 300),
           (N'vendor.Gaslytics_Market_Balances', N'rowOrderRanking', N'int',      4),
           (N'vendor.Gaslytics_Market_Balances', N'modelId',         N'nvarchar', 300);

SELECT @Bad = STRING_AGG(CONCAT(e.TableName, N'.', e.ColumnName), N', ')
    FROM @Expect AS e
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(e.TableName)
            AND c.name = e.ColumnName
    WHERE c.column_id IS NULL
       OR TYPE_NAME(c.user_type_id) <> e.TypeName
       OR c.max_length <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Columns differ from the 2026-12-16 catalog: ', @Bad, N'.');
    END

IF (EXISTS (
        SELECT 1
            FROM sys.sql_expression_dependencies AS d
            WHERE d.is_schema_bound_reference = 1
              AND d.referenced_id IN (OBJECT_ID(N'vendor.Gaslytics_14_Day_Ahead'), OBJECT_ID(N'vendor.Gaslytics_Market_Balances'))
    ))
    BEGIN
        SET @Problems += N' A schema-bound object references one of the tables; ALTER COLUMN would fail.';
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H1 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. New columns (both tables). Separate batch: later batches reference them.
-- -------------------------------------------------------------------------------------
IF (COL_LENGTH(N'vendor.Gaslytics_14_Day_Ahead', N'ReportDate') IS NULL)
    BEGIN
        ALTER TABLE vendor.Gaslytics_14_Day_Ahead
            ADD ReportDate DATE NULL;
    END

IF (COL_LENGTH(N'vendor.Gaslytics_14_Day_Ahead', N'dlp_last_update') IS NULL)
    BEGIN
        ALTER TABLE vendor.Gaslytics_14_Day_Ahead
            ADD dlp_last_update DATETIME2(3) NULL;
    END

IF (COL_LENGTH(N'vendor.Gaslytics_14_Day_Ahead', N'update_timestamp') IS NULL)
    BEGIN
        ALTER TABLE vendor.Gaslytics_14_Day_Ahead
            ADD update_timestamp DATETIME NOT NULL
                CONSTRAINT DF_Gaslytics_14_Day_Ahead_update_timestamp DEFAULT (GETDATE());
    END

IF (COL_LENGTH(N'vendor.Gaslytics_14_Day_Ahead', N'IsDLP') IS NULL)
    BEGIN
        ALTER TABLE vendor.Gaslytics_14_Day_Ahead
            ADD IsDLP BIT NULL
                CONSTRAINT DF_Gaslytics_14_Day_Ahead_IsDLP DEFAULT (0) WITH VALUES;
    END

IF (COL_LENGTH(N'vendor.Gaslytics_Market_Balances', N'dlp_last_update') IS NULL)
    BEGIN
        ALTER TABLE vendor.Gaslytics_Market_Balances
            ADD dlp_last_update DATETIME2(3) NULL;
    END

IF (COL_LENGTH(N'vendor.Gaslytics_Market_Balances', N'update_timestamp') IS NULL)
    BEGIN
        ALTER TABLE vendor.Gaslytics_Market_Balances
            ADD update_timestamp DATETIME NOT NULL
                CONSTRAINT DF_Gaslytics_Market_Balances_update_timestamp DEFAULT (GETDATE());
    END

IF (COL_LENGTH(N'vendor.Gaslytics_Market_Balances', N'IsDLP') IS NULL)
    BEGIN
        ALTER TABLE vendor.Gaslytics_Market_Balances
            ADD IsDLP BIT NULL
                CONSTRAINT DF_Gaslytics_Market_Balances_IsDLP DEFAULT (0) WITH VALUES;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 2. P8 patch of staging.usp_API_Gaslytics_14_Day_Ahead_Process.
-- Body: production's definition captured 2026-12-16 (sys.sql_modules), kept in its
-- original layout so it diffs against the capture. Changed lines are marked "DLP".
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE staging.usp_API_Gaslytics_14_Day_Ahead_Process
AS
BEGIN

	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 63

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC


			-- DLP 2026-12-16 (Gaslytics H1, design P8): the table is keyed on (forecastDate,
			-- flowDate, modelId). Insert only keys not already present, so a late-published
			-- previous vintage is no longer re-stored under today's date (D3); set ReportDate
			-- = forecastDate (the view reads it from the table since H4a); mark IsDLP = 0.
			INSERT INTO vendor.Gaslytics_14_Day_Ahead
			(
			    RecordDate,
			    API_Log_Id,
			    flowDate,
			    lastModifiedDate,
			    forecastDate,
			    dateFrequency,
			    dateFrequencyDesc,
			    modelId,
			    modelType,
			    modelTypeId,
			    marketType,
			    marketTypeId,
			    functionType,
			    functionTypeId,
			    pointOfView,
			    domain,
			    domainId,
			    region,
			    regionId,
			    subregion,
			    subregionId,
			    uom,
			    volume,
			    ReportDate,		-- DLP
			    IsDLP			-- DLP
			)

			SELECT	RecordDate,
					API_Log_Id,
					flowDate,
					lastModifiedDate,
					forecastDate,
					dateFrequency,
					dateFrequencyDesc,
					modelId,
					modelType,
					modelTypeId,
					marketType,
					marketTypeId,
					functionType,
					functionTypeId,
					pointOfView,
					domain,
					domainId,
					region,
					regionId,
					subregion,
					subregionId,
					uom,
					volume,
					CAST(forecastDate AS DATE),	-- DLP: ReportDate
					0							-- DLP: IsDLP
				FROM staging.API_Gaslytics_14_Day_Ahead S	-- DLP: alias S
				WHERE	API_Log_Id = @API_Log_Id
				  -- DLP: only keys not already in the table
				  AND NOT EXISTS (
						SELECT 1
							FROM vendor.Gaslytics_14_Day_Ahead G
							WHERE G.forecastDate = S.forecastDate
							  AND G.flowDate = S.flowDate
							  AND G.modelId = S.modelId
					  )


			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.API_Gaslytics_14_Day_Ahead R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())

END
GO

-- -------------------------------------------------------------------------------------
-- Part 3. P8 patch of staging.usp_API_Gaslytics_Market_Balances_Process.
-- Body: production's definition captured 2026-12-16, original layout; "DLP" marks changes.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE staging.usp_API_Gaslytics_Market_Balances_Process
AS
BEGIN

	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 64

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC


			-- DLP 2026-12-16 (Gaslytics H1, design P8): the table is keyed on (flowDate,
			-- dateFrequency, geographyPovId, concept, category, rowOrderRanking). Insert only
			-- keys not already present (DLP-written rows stay as merged), and mark IsDLP = 0.
			INSERT INTO vendor.Gaslytics_Market_Balances
			(
			    RecordDate,
			    API_Log_Id,
			    flowDate,
			    lastModifiedDate,
			    dateFrequency,
			    dateFrequencyDesc,
			    domain,
			    domainId,
			    region,
			    regionId,
			    subregion,
			    subregionId,
			    geographyType,
			    geographyPov,
			    geographyPovId,
			    modelId,
			    concept,
			    category,
			    rowOrderRanking,
			    uom,
			    value,
			    IsDLP			-- DLP
			)


			SELECT	RecordDate,
					API_Log_Id,
					flowDate,
					lastModifiedDate,
					dateFrequency,
					dateFrequencyDesc,
					domain,
					domainId,
					region,
					regionId,
					subregion,
					subregionId,
					geographyType,
					geographyPov,
					geographyPovId,
					modelId,
					concept,
					category,
					rowOrderRanking,
					uom,
					value,
					0							-- DLP: IsDLP
				FROM staging.API_Gaslytics_Market_Balances S	-- DLP: alias S
				WHERE	API_Log_Id = @API_Log_Id
				  -- DLP: only keys not already in the table
				  AND NOT EXISTS (
						SELECT 1
							FROM vendor.Gaslytics_Market_Balances G
							WHERE G.flowDate = S.flowDate
							  AND G.dateFrequency = S.dateFrequency
							  AND G.geographyPovId = S.geographyPovId
							  AND G.concept = S.concept
							  AND G.category = S.category
							  AND G.rowOrderRanking = S.rowOrderRanking
					  )


			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.API_Gaslytics_Market_Balances R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())

END
GO

-- -------------------------------------------------------------------------------------
-- Part 4. Backfill 14-day ReportDate from the legacy log (only rows still NULL; rows the
-- patched proc wrote already carry it).
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

DECLARE @Filled INT,
        @Left   INT;

UPDATE G
    SET G.ReportDate = TRY_CAST(L.API_Param AS DATE)
    FROM vendor.Gaslytics_14_Day_Ahead AS G
        JOIN vendor.API_Info_Log AS L
            ON L.Id = G.API_Log_Id
    WHERE G.ReportDate IS NULL;

SET @Filled = @@ROWCOUNT;

SELECT @Left = COUNT(*)
    FROM vendor.Gaslytics_14_Day_Ahead
    WHERE ReportDate IS NULL;

PRINT CONCAT(N'H1 part 4: ReportDate backfilled on ', @Filled, N' row(s); ', @Left, N' row(s) still NULL.');
GO

-- -------------------------------------------------------------------------------------
-- Part 5. 14-day: O6 delete + natural-key PK, one transaction.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @PkName   SYSNAME,
        @PkCols   NVARCHAR(400),
        @ToDelete INT,
        @WithTwin INT,
        @Msg      NVARCHAR(2048);

SELECT @PkName = kc.name,
       @PkCols = STRING_AGG(c.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
    FROM sys.key_constraints AS kc
        JOIN sys.index_columns AS ic
            ON  ic.object_id = kc.parent_object_id
            AND ic.index_id = kc.unique_index_id
        JOIN sys.columns AS c
            ON  c.object_id = ic.object_id
            AND c.column_id = ic.column_id
    WHERE kc.parent_object_id = OBJECT_ID(N'vendor.Gaslytics_14_Day_Ahead')
      AND kc.type = 'PK'
    GROUP BY kc.name;

IF (@PkCols = N'forecastDate,flowDate,modelId')
    BEGIN
        PRINT N'H1 part 5: vendor.Gaslytics_14_Day_Ahead is already keyed on (forecastDate, flowDate, modelId); skipped.';
    END
ELSE
    BEGIN
        BEGIN TRANSACTION;

        SELECT @ToDelete = COUNT(*)
            FROM vendor.Gaslytics_14_Day_Ahead
            WHERE ReportDate <> forecastDate;

        SELECT @WithTwin = COUNT(*)
            FROM vendor.Gaslytics_14_Day_Ahead AS g
            WHERE g.ReportDate <> g.forecastDate
              AND EXISTS (
                    SELECT 1
                        FROM vendor.Gaslytics_14_Day_Ahead AS k
                        WHERE k.forecastDate = g.forecastDate
                          AND k.flowDate = g.flowDate
                          AND k.modelId = g.modelId
                          AND k.ReportDate = k.forecastDate
                  );

        -- O6 deletes EXACTLY the 28 rows measured on 2026-12-16, each a duplicate of a correctly
        -- labelled row. Anything else (a new late-vintage re-store, a row without a twin) is
        -- for the owner to review, not for this script to delete.
        IF (@ToDelete NOT IN (0, 28) OR @WithTwin <> @ToDelete)
            BEGIN
                ROLLBACK TRANSACTION;
                SET @Msg = CONCAT(N'H1 part 5 refused: ', @ToDelete, N' row(s) have ReportDate <> forecastDate (expected 28), ',
                                  @WithTwin, N' of them with a correctly labelled twin. Nothing changed.');
                THROW 51620, @Msg, 1;
            END

        IF (@ToDelete = 28)
            BEGIN
                IF (OBJECT_ID(N'vendor.Gaslytics_14_Day_Ahead_O6Deleted', N'U') IS NOT NULL)
                    BEGIN
                        ROLLBACK TRANSACTION;
                        THROW 51621, N'H1 part 5 refused: vendor.Gaslytics_14_Day_Ahead_O6Deleted already exists; review it before deleting again. Nothing changed.', 1;
                    END

                SELECT *
                    INTO vendor.Gaslytics_14_Day_Ahead_O6Deleted
                    FROM vendor.Gaslytics_14_Day_Ahead
                    WHERE ReportDate <> forecastDate;

                DELETE FROM vendor.Gaslytics_14_Day_Ahead
                    WHERE ReportDate <> forecastDate;

                PRINT CONCAT(N'H1 part 5: deleted ', @@ROWCOUNT, N' mislabelled row(s) (copied to vendor.Gaslytics_14_Day_Ahead_O6Deleted).');
            END

        IF (EXISTS (
                SELECT 1
                    FROM vendor.Gaslytics_14_Day_Ahead
                    WHERE forecastDate IS NULL
                       OR flowDate IS NULL
                       OR modelId IS NULL
            ))
            BEGIN
                ROLLBACK TRANSACTION;
                THROW 51622, N'H1 part 5 refused: a key column (forecastDate, flowDate, modelId) is NULL. Nothing changed.', 1;
            END

        IF (EXISTS (
                SELECT 1
                    FROM vendor.Gaslytics_14_Day_Ahead
                    GROUP BY forecastDate, flowDate, modelId
                    HAVING COUNT(*) > 1
            ))
            BEGIN
                ROLLBACK TRANSACTION;
                THROW 51623, N'H1 part 5 refused: (forecastDate, flowDate, modelId) is still not unique after the O6 delete. Nothing changed.', 1;
            END

        IF (@PkName IS NOT NULL)
            BEGIN
                -- EXEC (...) accepts only literals and variables, never a function call.
                DECLARE @DropPk14 NVARCHAR(400) = N'ALTER TABLE vendor.Gaslytics_14_Day_Ahead DROP CONSTRAINT ' + QUOTENAME(@PkName) + N';';
                EXEC (@DropPk14);
            END

        EXEC (N'ALTER TABLE vendor.Gaslytics_14_Day_Ahead ALTER COLUMN forecastDate DATE NOT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_14_Day_Ahead ALTER COLUMN flowDate DATETIME NOT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_14_Day_Ahead ALTER COLUMN modelId NVARCHAR(150) NOT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_14_Day_Ahead ALTER COLUMN API_Log_Id INT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_14_Day_Ahead ADD CONSTRAINT PK_Gaslytics_14_Day_Ahead PRIMARY KEY CLUSTERED (forecastDate, flowDate, modelId);');

        COMMIT TRANSACTION;

        PRINT N'H1 part 5: vendor.Gaslytics_14_Day_Ahead re-keyed on (forecastDate, flowDate, modelId); API_Log_Id nullable.';
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vendor.Gaslytics_14_Day_Ahead')
              AND name = N'IX_Gaslytics_14_Day_Ahead_dlp_last_update'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_Gaslytics_14_Day_Ahead_dlp_last_update
            ON vendor.Gaslytics_14_Day_Ahead (dlp_last_update);
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 6. Market balances: natural-key PK, one transaction.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @PkName SYSNAME,
        @PkCols NVARCHAR(400);

SELECT @PkName = kc.name,
       @PkCols = STRING_AGG(c.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
    FROM sys.key_constraints AS kc
        JOIN sys.index_columns AS ic
            ON  ic.object_id = kc.parent_object_id
            AND ic.index_id = kc.unique_index_id
        JOIN sys.columns AS c
            ON  c.object_id = ic.object_id
            AND c.column_id = ic.column_id
    WHERE kc.parent_object_id = OBJECT_ID(N'vendor.Gaslytics_Market_Balances')
      AND kc.type = 'PK'
    GROUP BY kc.name;

IF (@PkCols = N'flowDate,dateFrequency,geographyPovId,concept,category,rowOrderRanking')
    BEGIN
        PRINT N'H1 part 6: vendor.Gaslytics_Market_Balances is already keyed on its natural key; skipped.';
    END
ELSE
    BEGIN
        BEGIN TRANSACTION;

        IF (EXISTS (
                SELECT 1
                    FROM vendor.Gaslytics_Market_Balances
                    WHERE flowDate IS NULL
                       OR dateFrequency IS NULL
                       OR geographyPovId IS NULL
                       OR concept IS NULL
                       OR category IS NULL
                       OR rowOrderRanking IS NULL
            ))
            BEGIN
                ROLLBACK TRANSACTION;
                THROW 51624, N'H1 part 6 refused: a natural-key column of vendor.Gaslytics_Market_Balances is NULL. Nothing changed.', 1;
            END

        IF (EXISTS (
                SELECT 1
                    FROM vendor.Gaslytics_Market_Balances
                    GROUP BY flowDate, dateFrequency, geographyPovId, concept, category, rowOrderRanking
                    HAVING COUNT(*) > 1
            ))
            BEGIN
                ROLLBACK TRANSACTION;
                THROW 51625, N'H1 part 6 refused: the natural key of vendor.Gaslytics_Market_Balances is not unique (it was on 2026-12-16; list the duplicates for the owner). Nothing changed.', 1;
            END

        IF (@PkName IS NOT NULL)
            BEGIN
                -- EXEC (...) accepts only literals and variables, never a function call.
                DECLARE @DropPkBal NVARCHAR(400) = N'ALTER TABLE vendor.Gaslytics_Market_Balances DROP CONSTRAINT ' + QUOTENAME(@PkName) + N';';
                EXEC (@DropPkBal);
            END

        EXEC (N'ALTER TABLE vendor.Gaslytics_Market_Balances ALTER COLUMN flowDate DATE NOT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_Market_Balances ALTER COLUMN dateFrequency NVARCHAR(150) NOT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_Market_Balances ALTER COLUMN geographyPovId INT NOT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_Market_Balances ALTER COLUMN concept NVARCHAR(150) NOT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_Market_Balances ALTER COLUMN category NVARCHAR(150) NOT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_Market_Balances ALTER COLUMN rowOrderRanking INT NOT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_Market_Balances ALTER COLUMN API_Log_Id INT NULL;');
        EXEC (N'ALTER TABLE vendor.Gaslytics_Market_Balances ADD CONSTRAINT PK_Gaslytics_Market_Balances PRIMARY KEY CLUSTERED (flowDate, dateFrequency, geographyPovId, concept, category, rowOrderRanking);');

        COMMIT TRANSACTION;

        PRINT N'H1 part 6: vendor.Gaslytics_Market_Balances re-keyed on its natural key; API_Log_Id nullable.';
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vendor.Gaslytics_Market_Balances')
              AND name = N'IX_Gaslytics_Market_Balances_dlp_last_update'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_Gaslytics_Market_Balances_dlp_last_update
            ON vendor.Gaslytics_Market_Balances (dlp_last_update);
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 7. Refresh the two views' metadata (their text is unchanged until H4a) and report.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

IF (OBJECT_ID(N'vendor.v_Gaslytics_14_Day_Ahead', N'V') IS NOT NULL)
    BEGIN
        EXEC sp_refreshview N'vendor.v_Gaslytics_14_Day_Ahead';
    END

IF (OBJECT_ID(N'vendor.v_Gaslytics_Market_Balances', N'V') IS NOT NULL)
    BEGIN
        EXEC sp_refreshview N'vendor.v_Gaslytics_Market_Balances';
    END

SELECT OBJECT_NAME(kc.parent_object_id) AS TableName,
       kc.name AS PrimaryKey,
       STRING_AGG(c.name, N', ') WITHIN GROUP (ORDER BY ic.key_ordinal) AS KeyColumns
    FROM sys.key_constraints AS kc
        JOIN sys.index_columns AS ic
            ON  ic.object_id = kc.parent_object_id
            AND ic.index_id = kc.unique_index_id
        JOIN sys.columns AS c
            ON  c.object_id = ic.object_id
            AND c.column_id = ic.column_id
    WHERE kc.type = 'PK'
      AND kc.parent_object_id IN (OBJECT_ID(N'vendor.Gaslytics_14_Day_Ahead'), OBJECT_ID(N'vendor.Gaslytics_Market_Balances'))
    GROUP BY kc.parent_object_id, kc.name;
GO

SET NOEXEC OFF;
GO
