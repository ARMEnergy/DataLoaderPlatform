USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH3a - Mako: build the four forecast tables' replacements <table>_New
-- (design §9.5 EH3 step (1)-(2), §9.4, §9.9 item 1, E2, ER4; P7; facts §13a items 1, 4, 17, 18)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only, off-hours. Long-running and
--                  RESUMABLE: cancel at any time; each (table, posted month) is its own transaction.
--                  ⚠ After a cancel, reconnect, or re-run in the same window: an SSMS cancel skips
--                  CATCH, so the session may keep the build applock and IDENTITY_INSERT ON for a _New
--                  table; Part 0 undoes both (this session's own only). If the cancel left the
--                  month's transaction open, Part 0 refuses and leaves it alone: ROLLBACK it yourself
--                  (or reconnect), then re-run.
-- ORDER (§10)      Step 7 (may span nights; the legacy keeps writing the old tables meanwhile, so
--                  re-run it up to the switch), and once more at step 8.4 after vendor.API_Info 27-30
--                  are inactive. Then EH3b (the swap), which refuses until every month reconciles.
-- SIZE             LFSA 20.1M, LFWZ 39.4M, WPP 5.7M, solar 5.7M rows; the sources reserve 8.3 GB
--                  uncompressed; _New is PAGE compressed. F:\ had 313 GB free (§13a item 17); a
--                  pre-grow of the Mako data file is the DBA's option.
--
-- WHAT IT CHANGES  (nothing in the four live tables or their views; the new tables are invisible to
--                  readers until EH3b)
--   Part 0  Read-only pre-checks: the four tables match the 2026-12-17 catalog EXACTLY (they have not
--           been swapped), their PKs have the captured names and keys; no trigger or schema-bound
--           object on them or their _New; no transaction already open in the session (one that is,
--           is left alone); grants captured; a session applock 'Mako.ercot.ERCOT_Forecast_Build' stops two
--           copies (or EH3b) running at once.
--   Part 1  <table>_New: the legacy columns in order and type (API_Log_Id NULL-able), THEN, appended
--           after the last legacy column (the LFWZ / WPP / solar tables have SELECT * readers,
--           §13a item 18): PostedRepeatFlag BIT NOT NULL DEFAULT 0, dlp_last_update
--           DATETIME2(3), update_timestamp DATETIME, IsDLP BIT. Id IDENTITY (values preserved;
--           EH3b reseeds above the legacy's). Clustered PK = the legacy PK with PostedRepeatFlag
--           after PostedDateTime, named <legacy PK name>_New (LFSA's legacy PK is
--           PK_Seven_Day_Load_Forecast); EH3b renames it to the legacy name. DATA_COMPRESSION = PAGE.
--           <table>_Archive: _New's columns + ArchivedAtUtc, ArchivedReason (PostedRepeatFlag
--           NULL-able there: NULL = unknown).
--   Part 2  Populate, per table, per posted month (oldest first), resumable: a month whose legacy
--           count already equals its _New count + its archived count is skipped. Otherwise, ONE
--           transaction, reading the legacy month WITH (HOLDLOCK):
--             rows posted in the fall-back day's 01:00-01:59 (first Sunday of November) are NOT
--             copied: they go to <table>_Archive with ArchivedReason 'FALLBACK_AMBIGUOUS' and
--             PostedRepeatFlag NULL - the legacy cannot say which posting (CDT or CST) a row is, and
--             Mako.DLP.merge_ercot re-inserts both postings from arm (E2);
--             every other legacy row not yet in _New is copied with its Id (IDENTITY_INSERT),
--             PostedRepeatFlag 0, IsDLP 0, dlp_last_update NULL (a legacy row, R5);
--             then legacy month = _New month + archived month, or the month rolls back (THROW 51732).
--           Once every month of a table reconciles: VALUE RE-SYNC of the last @ResyncDays (15) posted
--           days. A reconciled month is skipped on later runs, so a legacy UPDATE to a row copied
--           earlier would otherwise be lost at the swap; every copied row of those days whose legacy
--           values differ (NULL-safe EXCEPT over RecordDate, API_Log_Id and the value columns) is
--           updated to them. The final pass (§10 step 8.4, legacy inactive) makes _New exact.
--   Part 3  Report; grant post-check (THROW 51729); marker DLP_ERCOT_EH3a on each _New whose months
--           were all reconciled in this run; release the applock.
-- SETTINGS         @MaxMinutes / @Run* / @ResyncDays in Part 0 (budget across all four tables; which
--                  tables; the re-synced posted days).
-- REVERT           Nothing reads these tables before EH3b. To discard the build: DROP TABLE the four
--                  <table>_New and the four <table>_Archive (they are empty of anything but copies).
-- ⚠ GATE           The merge re-inserts the fall-back hour's postings from arm, so EH3b refuses to
--                  swap a table unless arm already holds PostedRepeatFlag = 1 postings for every
--                  fall-back day in the legacy range (§10 step 5).
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 0. Settings, pre-checks (READ-ONLY), grants, the build applock.
-- -------------------------------------------------------------------------------------
DECLARE @MaxMinutes INT = NULL,   -- stop starting new months after this many minutes; NULL = no limit
        @RunLfsa    BIT = 1,      -- ercot.LF_By_Model_Study_Area
        @RunLfwz    BIT = 1,      -- ercot.LF_By_Model_Weather_Zone
        @RunWpp     BIT = 1,      -- ercot.WPP_Hourly_Actual_Forecast_Geo
        @RunSolar   BIT = 1,      -- ercot.SPP_Hourly_Actual_Forecast_Geo
        @ResyncDays INT = 15;     -- posted days re-synced to legacy values once a table reconciles

-- After an SSMS cancel (CATCH does not run) this session may still have IDENTITY_INSERT ON for a _New
-- table and hold the build applock: undo both first. Both are this session's own; another session's
-- applock is never touched (APPLOCK_MODE sees only this session's).
IF (OBJECT_ID(N'ercot.LF_By_Model_Study_Area_New', N'U') IS NOT NULL)
    BEGIN
        SET IDENTITY_INSERT ercot.LF_By_Model_Study_Area_New OFF;
    END

IF (OBJECT_ID(N'ercot.LF_By_Model_Weather_Zone_New', N'U') IS NOT NULL)
    BEGIN
        SET IDENTITY_INSERT ercot.LF_By_Model_Weather_Zone_New OFF;
    END

IF (OBJECT_ID(N'ercot.WPP_Hourly_Actual_Forecast_Geo_New', N'U') IS NOT NULL)
    BEGIN
        SET IDENTITY_INSERT ercot.WPP_Hourly_Actual_Forecast_Geo_New OFF;
    END

IF (OBJECT_ID(N'ercot.SPP_Hourly_Actual_Forecast_Geo_New', N'U') IS NOT NULL)
    BEGIN
        SET IDENTITY_INSERT ercot.SPP_Hourly_Actual_Forecast_Geo_New OFF;
    END

DECLARE @Releases INT = 0;

WHILE (APPLOCK_MODE(N'public', N'Mako.ercot.ERCOT_Forecast_Build', N'Session') <> N'NoLock' AND @Releases < 50)
    BEGIN
        EXEC sp_releaseapplock @Resource = N'Mako.ercot.ERCOT_Forecast_Build', @LockOwner = 'Session';

        SET @Releases += 1;
    END

DROP TABLE IF EXISTS #EH3aSettings;

CREATE TABLE #EH3aSettings
(
    MaxMinutes INT          NULL,
    StartedAt  DATETIME2(0) NOT NULL,
    RunLfsa    BIT          NOT NULL,
    RunLfwz    BIT          NOT NULL,
    RunWpp     BIT          NOT NULL,
    RunSolar   BIT          NOT NULL,
    ResyncDays INT          NOT NULL
);

INSERT INTO #EH3aSettings (MaxMinutes, StartedAt, RunLfsa, RunLfwz, RunWpp, RunSolar, ResyncDays)
    VALUES (@MaxMinutes, SYSDATETIME(), @RunLfsa, @RunLfwz, @RunWpp, @RunSolar,
            CASE WHEN @ResyncDays IS NULL OR @ResyncDays < 0 THEN 15 ELSE @ResyncDays END);

DROP TABLE IF EXISTS #EH3aComplete;

CREATE TABLE #EH3aComplete (TableName NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY);

DROP TABLE IF EXISTS #ErcotGrants;

CREATE TABLE #ErcotGrants
(
    Class          TINYINT       NOT NULL,
    SecurableName  NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL,
    ColumnName     SYSNAME       COLLATE DATABASE_DEFAULT NULL,
    Grantee        SYSNAME       COLLATE DATABASE_DEFAULT NOT NULL,
    PermissionName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    StateDesc      NVARCHAR(60)  COLLATE DATABASE_DEFAULT NOT NULL
);

INSERT INTO #ErcotGrants (Class, SecurableName, ColumnName, Grantee, PermissionName, StateDesc)
    SELECT p.class,
           CASE WHEN p.class = 1 THEN CONCAT(OBJECT_SCHEMA_NAME(p.major_id), N'.', OBJECT_NAME(p.major_id)) ELSE SCHEMA_NAME(p.major_id) END,
           CASE WHEN p.class = 1 AND p.minor_id > 0 THEN COL_NAME(p.major_id, p.minor_id) END,
           dp.name,
           p.permission_name,
           p.state_desc
        FROM sys.database_permissions AS p
            JOIN sys.database_principals AS dp
                ON dp.principal_id = p.grantee_principal_id
        WHERE (p.class = 3 AND SCHEMA_NAME(p.major_id) IN (N'ercot', N'vendor', N'staging', N'DLP'))
           OR (p.class = 1
               AND (OBJECT_SCHEMA_NAME(p.major_id) = N'ercot'
                    OR (OBJECT_SCHEMA_NAME(p.major_id) IN (N'vendor', N'staging', N'DLP') AND OBJECT_NAME(p.major_id) LIKE N'%ERCOT%')));

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX),
        @Lock     INT;

-- A transaction already open in this session (the DBA's, or a cancelled month's; the SET after the
-- header turns IMPLICIT_TRANSACTIONS off) would make every month's COMMIT a no-op. Refuse and leave it
-- alone: whoever owns it commits or rolls it back.
IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
    END

-- EH3b renames the four tables and their _New: a trigger would stay behind on the renamed-away table,
-- and a schema-bound object blocks the rename (none on 2026-12-17). Refuse now rather than at the swap.
SET @Bad = NULL;

SELECT @Bad = STRING_AGG(n.ObjectName, N', ')
    FROM (
        VALUES (N'ercot.LF_By_Model_Study_Area'), (N'ercot.LF_By_Model_Study_Area_New'),
               (N'ercot.LF_By_Model_Weather_Zone'), (N'ercot.LF_By_Model_Weather_Zone_New'),
               (N'ercot.WPP_Hourly_Actual_Forecast_Geo'), (N'ercot.WPP_Hourly_Actual_Forecast_Geo_New'),
               (N'ercot.SPP_Hourly_Actual_Forecast_Geo'), (N'ercot.SPP_Hourly_Actual_Forecast_Geo_New')
    ) AS n (ObjectName)
    WHERE OBJECT_ID(n.ObjectName, N'U') IS NOT NULL
      AND (EXISTS (
                SELECT 1
                    FROM sys.sql_expression_dependencies AS d
                    WHERE d.is_schema_bound_reference = 1
                      AND d.referenced_id = OBJECT_ID(n.ObjectName, N'U')
            )
           OR EXISTS (
                SELECT 1
                    FROM sys.triggers AS tr
                    WHERE tr.parent_id = OBJECT_ID(n.ObjectName, N'U')
            ));

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' A trigger or a schema-bound object references (none on 2026-12-17): ', @Bad, N'.');
    END

SET @Bad = NULL;

IF (OBJECT_ID(N'ercot.LF_By_Model_Study_Area_Old', N'U') IS NOT NULL
    OR OBJECT_ID(N'ercot.LF_By_Model_Weather_Zone_Old', N'U') IS NOT NULL
    OR OBJECT_ID(N'ercot.WPP_Hourly_Actual_Forecast_Geo_Old', N'U') IS NOT NULL
    OR OBJECT_ID(N'ercot.SPP_Hourly_Actual_Forecast_Geo_Old', N'U') IS NOT NULL)
    BEGIN
        SET @Problems += N' An ercot.*_Old forecast table exists: EH3b has run (or partly run); there is nothing to build.';
    END

-- The legacy columns, EXACTLY (raw\01b). _New is created with this list, so a drift would copy wrongly.
DECLARE @Expect TABLE
(
    TableName  NVARCHAR(256) NOT NULL,
    Ord        INT           NOT NULL,
    ColumnName SYSNAME       NOT NULL,
    TypeName   SYSNAME       NOT NULL,
    MaxLength  SMALLINT      NOT NULL,
    PRIMARY KEY (TableName, Ord)
);

INSERT INTO @Expect (TableName, Ord, ColumnName, TypeName, MaxLength)
    VALUES (N'ercot.LF_By_Model_Study_Area',   1, N'Id',             N'int',            4),
           (N'ercot.LF_By_Model_Study_Area',   2, N'RecordDate',     N'datetime',       8),
           (N'ercot.LF_By_Model_Study_Area',   3, N'API_Log_Id',     N'int',            4),
           (N'ercot.LF_By_Model_Study_Area',   4, N'PostedDateTime', N'smalldatetime',  4),
           (N'ercot.LF_By_Model_Study_Area',   5, N'DeliveryDate',   N'date',           3),
           (N'ercot.LF_By_Model_Study_Area',   6, N'HourEnding',     N'tinyint',        1),
           (N'ercot.LF_By_Model_Study_Area',   7, N'Valley',         N'float',          8),
           (N'ercot.LF_By_Model_Study_Area',   8, N'Model',          N'varchar',       50),
           (N'ercot.LF_By_Model_Study_Area',   9, N'DSTFlag',        N'bit',            1),
           (N'ercot.LF_By_Model_Weather_Zone', 1, N'Id',             N'int',            4),
           (N'ercot.LF_By_Model_Weather_Zone', 2, N'RecordDate',     N'datetime',       8),
           (N'ercot.LF_By_Model_Weather_Zone', 3, N'API_Log_Id',     N'int',            4),
           (N'ercot.LF_By_Model_Weather_Zone', 4, N'PostedDateTime', N'smalldatetime',  4),
           (N'ercot.LF_By_Model_Weather_Zone', 5, N'DeliveryDate',   N'date',           3),
           (N'ercot.LF_By_Model_Weather_Zone', 6, N'HourEnding',     N'tinyint',        1),
           (N'ercot.LF_By_Model_Weather_Zone', 7, N'Coast',          N'float',          8),
           (N'ercot.LF_By_Model_Weather_Zone', 8, N'East',           N'float',          8),
           (N'ercot.LF_By_Model_Weather_Zone', 9, N'FarWest',        N'float',          8),
           (N'ercot.LF_By_Model_Weather_Zone',10, N'North',          N'float',          8),
           (N'ercot.LF_By_Model_Weather_Zone',11, N'NorthCentral',   N'float',          8),
           (N'ercot.LF_By_Model_Weather_Zone',12, N'SouthCentral',   N'float',          8),
           (N'ercot.LF_By_Model_Weather_Zone',13, N'Southern',       N'float',          8),
           (N'ercot.LF_By_Model_Weather_Zone',14, N'West',           N'float',          8),
           (N'ercot.LF_By_Model_Weather_Zone',15, N'SystemTotal',    N'float',          8),
           (N'ercot.LF_By_Model_Weather_Zone',16, N'Model',          N'varchar',       50),
           (N'ercot.LF_By_Model_Weather_Zone',17, N'InUseFlag',      N'bit',            1),
           (N'ercot.LF_By_Model_Weather_Zone',18, N'DSTFlag',        N'bit',            1);

-- WPP and solar: Id, RecordDate, API_Log_Id, PostedDateTime (datetime), DeliveryDate, HourEnding,
-- the value columns in the verbatim order of A_catalog §1.2 (all float), DSTFlag.
INSERT INTO @Expect (TableName, Ord, ColumnName, TypeName, MaxLength)
    SELECT p.TableName, h.Ord, h.ColumnName, h.TypeName, h.MaxLength
        FROM (
            VALUES (N'ercot.WPP_Hourly_Actual_Forecast_Geo'), (N'ercot.SPP_Hourly_Actual_Forecast_Geo')
        ) AS p (TableName)
            CROSS JOIN (
                VALUES (1, N'Id', N'int', 4), (2, N'RecordDate', N'datetime', 8), (3, N'API_Log_Id', N'int', 4),
                       (4, N'PostedDateTime', N'datetime', 8), (5, N'DeliveryDate', N'date', 3), (6, N'HourEnding', N'tinyint', 1)
            ) AS h (Ord, ColumnName, TypeName, MaxLength);

INSERT INTO @Expect (TableName, Ord, ColumnName, TypeName, MaxLength)
    SELECT N'ercot.WPP_Hourly_Actual_Forecast_Geo', 6 + 4 * (r.I - 1) + m.J, m.M + r.R, N'float', 8
        FROM (
            VALUES (1, N'SystemWide'), (2, N'Panhandle'), (3, N'Coastal'), (4, N'South'), (5, N'West'), (6, N'North')
        ) AS r (I, R)
            CROSS JOIN (
                VALUES (1, N'Gen'), (2, N'COPHSL'), (3, N'STWPF'), (4, N'WGRPP')
            ) AS m (J, M);

INSERT INTO @Expect (TableName, Ord, ColumnName, TypeName, MaxLength)
    VALUES (N'ercot.WPP_Hourly_Actual_Forecast_Geo', 31, N'HSLSystemWide', N'float', 8),
           (N'ercot.WPP_Hourly_Actual_Forecast_Geo', 32, N'DSTFlag',       N'bit',   1);

INSERT INTO @Expect (TableName, Ord, ColumnName, TypeName, MaxLength)
    SELECT N'ercot.SPP_Hourly_Actual_Forecast_Geo', 6 + 4 * (r.I - 1) + m.J, m.M + r.R, N'float', 8
        FROM (
            VALUES (1, N'SystemWide'), (2, N'CenterWest'), (3, N'NorthWest'), (4, N'FarWest'), (5, N'FarEast'), (6, N'SouthEast'), (7, N'CenterEast')
        ) AS r (I, R)
            CROSS JOIN (
                VALUES (1, N'Gen'), (2, N'COPHSL'), (3, N'STPPF'), (4, N'PVGRPP')
            ) AS m (J, M);

INSERT INTO @Expect (TableName, Ord, ColumnName, TypeName, MaxLength)
    VALUES (N'ercot.SPP_Hourly_Actual_Forecast_Geo', 35, N'HSLSystemWide', N'float', 8),
           (N'ercot.SPP_Hourly_Actual_Forecast_Geo', 36, N'DSTFlag',       N'bit',   1);

SELECT @Bad = STRING_AGG(CAST(CONCAT(ISNULL(e.TableName, a.TableName), N' #', ISNULL(e.Ord, a.Ord), N' ', ISNULL(e.ColumnName, a.ColumnName)) AS NVARCHAR(MAX)), N', ')
    FROM @Expect AS e
        FULL JOIN (
            SELECT t.TableName,
                   ROW_NUMBER() OVER (PARTITION BY t.TableName ORDER BY c.column_id) AS Ord,
                   c.name AS ColumnName,
                   TYPE_NAME(c.user_type_id) AS TypeName,
                   c.max_length AS MaxLength
                FROM (
                    VALUES (N'ercot.LF_By_Model_Study_Area'), (N'ercot.LF_By_Model_Weather_Zone'),
                           (N'ercot.WPP_Hourly_Actual_Forecast_Geo'), (N'ercot.SPP_Hourly_Actual_Forecast_Geo')
                ) AS t (TableName)
                    JOIN sys.columns AS c
                        ON c.object_id = OBJECT_ID(t.TableName)
        ) AS a
            ON  a.TableName = e.TableName
            AND a.Ord = e.Ord
    WHERE e.Ord IS NULL
       OR a.Ord IS NULL
       OR a.ColumnName <> e.ColumnName
       OR a.TypeName <> e.TypeName
       OR a.MaxLength <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' A forecast table differs from the 2026-12-17 catalog (name/order/type): ', LEFT(@Bad, 800), N'.');
    END

-- The legacy PKs, by captured name and key (raw\02): EH3b renames them.
SET @Bad = NULL;

SELECT @Bad = STRING_AGG(k.PkName, N', ')
    FROM (
        VALUES (N'ercot.LF_By_Model_Study_Area',          N'PK_Seven_Day_Load_Forecast',              N'PostedDateTime,DeliveryDate,HourEnding,Model,DSTFlag'),
               (N'ercot.LF_By_Model_Weather_Zone',        N'PK_ERCOT_LF_By_Model_Weather_Zone',       N'PostedDateTime,DeliveryDate,HourEnding,Model,DSTFlag'),
               (N'ercot.WPP_Hourly_Actual_Forecast_Geo',  N'PK_ERCOT_WPP_Hourly_Actual_Forecast_Geo', N'PostedDateTime,DeliveryDate,HourEnding,DSTFlag'),
               (N'ercot.SPP_Hourly_Actual_Forecast_Geo',  N'PK_ERCOT_SPP_Hourly_Actual_Forecast_Geo', N'PostedDateTime,DeliveryDate,HourEnding,DSTFlag')
    ) AS k (TableName, PkName, KeyList)
    WHERE ISNULL((
            SELECT STRING_AGG(c.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                FROM sys.indexes AS i
                    JOIN sys.index_columns AS ic
                        ON  ic.object_id = i.object_id
                        AND ic.index_id = i.index_id
                        AND ic.key_ordinal > 0
                    JOIN sys.columns AS c
                        ON  c.object_id = ic.object_id
                        AND c.column_id = ic.column_id
                WHERE i.object_id = OBJECT_ID(k.TableName)
                  AND i.name = k.PkName
                  AND i.is_primary_key = 1
                  AND i.type = 1
          ), N'') <> k.KeyList;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Not the captured clustered PK (name and key): ', @Bad, N'.');
    END

-- A _New left by an earlier run must have this script's shape.
SET @Bad = NULL;

SELECT @Bad = STRING_AGG(n.NewName, N', ')
    FROM (
        VALUES (N'ercot.LF_By_Model_Study_Area_New',         N'ercot.LF_By_Model_Study_Area',         N'PK_Seven_Day_Load_Forecast_New'),
               (N'ercot.LF_By_Model_Weather_Zone_New',       N'ercot.LF_By_Model_Weather_Zone',       N'PK_ERCOT_LF_By_Model_Weather_Zone_New'),
               (N'ercot.WPP_Hourly_Actual_Forecast_Geo_New', N'ercot.WPP_Hourly_Actual_Forecast_Geo', N'PK_ERCOT_WPP_Hourly_Actual_Forecast_Geo_New'),
               (N'ercot.SPP_Hourly_Actual_Forecast_Geo_New', N'ercot.SPP_Hourly_Actual_Forecast_Geo', N'PK_ERCOT_SPP_Hourly_Actual_Forecast_Geo_New')
    ) AS n (NewName, LegacyName, PkName)
    WHERE OBJECT_ID(n.NewName, N'U') IS NOT NULL
      AND (COL_LENGTH(n.NewName, N'PostedRepeatFlag') IS NULL
           OR COL_LENGTH(n.NewName, N'IsDLP') IS NULL
           OR OBJECT_ID(N'ercot.' + QUOTENAME(n.PkName), N'PK') IS NULL
           OR (
                SELECT COUNT(*)
                    FROM sys.columns AS c
                    WHERE c.object_id = OBJECT_ID(n.NewName)
              ) <> (
                SELECT COUNT(*) + 4
                    FROM sys.columns AS c
                    WHERE c.object_id = OBJECT_ID(n.LegacyName)
              ));

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' An existing _New has another shape (inspect or drop it): ', @Bad, N'.');
    END

IF (OBJECT_ID(N'ercot.LF_By_Model_Study_Area', N'U') IS NULL
    OR OBJECT_ID(N'ercot.LF_By_Model_Weather_Zone', N'U') IS NULL
    OR OBJECT_ID(N'ercot.WPP_Hourly_Actual_Forecast_Geo', N'U') IS NULL
    OR OBJECT_ID(N'ercot.SPP_Hourly_Actual_Forecast_Geo', N'U') IS NULL)
    BEGIN
        SET @Problems += N' A forecast table is missing.';
    END

IF (@Problems = N'')
    BEGIN
        EXEC @Lock = sp_getapplock @Resource = N'Mako.ercot.ERCOT_Forecast_Build', @LockMode = 'Exclusive',
                                   @LockOwner = 'Session', @LockTimeout = 0;

        IF (@Lock < 0)
            BEGIN
                SET @Problems += N' Another session holds the build lock (EH3a or EH3b is running).';
            END
    END

IF (@Problems <> N'')
    BEGIN
        IF (APPLOCK_MODE(N'public', N'Mako.ercot.ERCOT_Forecast_Build', N'Session') <> N'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'Mako.ercot.ERCOT_Forecast_Build', @LockOwner = 'Session';
            END

        RAISERROR(N'EH3a refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'EH3a: pre-checks passed; build lock held.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. The four _New tables and their archives (each statement autocommits; idempotent).
-- -------------------------------------------------------------------------------------
DECLARE @Msg NVARCHAR(2048);

BEGIN TRY
    IF (OBJECT_ID(N'ercot.LF_By_Model_Study_Area_New', N'U') IS NULL)
        BEGIN
            CREATE TABLE ercot.LF_By_Model_Study_Area_New
            (
                Id                  INT           IDENTITY(1, 1) NOT NULL,
                RecordDate          DATETIME      NOT NULL,
                API_Log_Id          INT           NULL,
                PostedDateTime      SMALLDATETIME NOT NULL,
                DeliveryDate        DATE          NOT NULL,
                HourEnding          TINYINT       NOT NULL,
                Valley              FLOAT         NOT NULL,
                Model               VARCHAR(50)   NOT NULL,
                DSTFlag             BIT           NOT NULL,
                PostedRepeatFlag    BIT           NOT NULL CONSTRAINT DF_ERCOT_LF_By_Model_Study_Area_PostedRepeatFlag DEFAULT (0),
                dlp_last_update DATETIME2(3)  NULL,
                update_timestamp    DATETIME      NULL,
                IsDLP               BIT           NULL,
                -- Renamed to PK_Seven_Day_Load_Forecast by EH3b, after the legacy PK is renamed away.
                CONSTRAINT PK_Seven_Day_Load_Forecast_New PRIMARY KEY CLUSTERED
                    (PostedDateTime, PostedRepeatFlag, DeliveryDate, HourEnding, Model, DSTFlag)
            )
            WITH (DATA_COMPRESSION = PAGE);
        END

    IF (OBJECT_ID(N'ercot.LF_By_Model_Weather_Zone_New', N'U') IS NULL)
        BEGIN
            CREATE TABLE ercot.LF_By_Model_Weather_Zone_New
            (
                Id                  INT           IDENTITY(1, 1) NOT NULL,
                RecordDate          DATETIME      NOT NULL,
                API_Log_Id          INT           NULL,
                PostedDateTime      SMALLDATETIME NOT NULL,
                DeliveryDate        DATE          NOT NULL,
                HourEnding          TINYINT       NOT NULL,
                Coast               FLOAT         NOT NULL,
                East                FLOAT         NOT NULL,
                FarWest             FLOAT         NOT NULL,
                North               FLOAT         NOT NULL,
                NorthCentral        FLOAT         NOT NULL,
                SouthCentral        FLOAT         NOT NULL,
                Southern            FLOAT         NOT NULL,
                West                FLOAT         NOT NULL,
                SystemTotal         FLOAT         NOT NULL,
                Model               VARCHAR(50)   NOT NULL,
                InUseFlag           BIT           NOT NULL,
                DSTFlag             BIT           NOT NULL,
                PostedRepeatFlag    BIT           NOT NULL CONSTRAINT DF_ERCOT_LF_By_Model_Weather_Zone_PostedRepeatFlag DEFAULT (0),
                dlp_last_update DATETIME2(3)  NULL,
                update_timestamp    DATETIME      NULL,
                IsDLP               BIT           NULL,
                CONSTRAINT PK_ERCOT_LF_By_Model_Weather_Zone_New PRIMARY KEY CLUSTERED
                    (PostedDateTime, PostedRepeatFlag, DeliveryDate, HourEnding, Model, DSTFlag)
            )
            WITH (DATA_COMPRESSION = PAGE);
        END

    IF (OBJECT_ID(N'ercot.WPP_Hourly_Actual_Forecast_Geo_New', N'U') IS NULL)
        BEGIN
            CREATE TABLE ercot.WPP_Hourly_Actual_Forecast_Geo_New
            (
                Id                  INT          IDENTITY(1, 1) NOT NULL,
                RecordDate          DATETIME     NOT NULL,
                API_Log_Id          INT          NULL,
                PostedDateTime      DATETIME     NOT NULL,
                DeliveryDate        DATE         NOT NULL,
                HourEnding          TINYINT      NOT NULL,
                GenSystemWide       FLOAT        NULL,
                COPHSLSystemWide    FLOAT        NULL,
                STWPFSystemWide     FLOAT        NULL,
                WGRPPSystemWide     FLOAT        NULL,
                GenPanhandle        FLOAT        NULL,
                COPHSLPanhandle     FLOAT        NULL,
                STWPFPanhandle      FLOAT        NULL,
                WGRPPPanhandle      FLOAT        NULL,
                GenCoastal          FLOAT        NULL,
                COPHSLCoastal       FLOAT        NULL,
                STWPFCoastal        FLOAT        NULL,
                WGRPPCoastal        FLOAT        NULL,
                GenSouth            FLOAT        NULL,
                COPHSLSouth         FLOAT        NULL,
                STWPFSouth          FLOAT        NULL,
                WGRPPSouth          FLOAT        NULL,
                GenWest             FLOAT        NULL,
                COPHSLWest          FLOAT        NULL,
                STWPFWest           FLOAT        NULL,
                WGRPPWest           FLOAT        NULL,
                GenNorth            FLOAT        NULL,
                COPHSLNorth         FLOAT        NULL,
                STWPFNorth          FLOAT        NULL,
                WGRPPNorth          FLOAT        NULL,
                HSLSystemWide       FLOAT        NULL,
                DSTFlag             BIT          NOT NULL,
                PostedRepeatFlag    BIT          NOT NULL CONSTRAINT DF_ERCOT_WPP_Hourly_Actual_Forecast_Geo_PostedRepeatFlag DEFAULT (0),
                dlp_last_update DATETIME2(3) NULL,
                update_timestamp    DATETIME     NULL,
                IsDLP               BIT          NULL,
                CONSTRAINT PK_ERCOT_WPP_Hourly_Actual_Forecast_Geo_New PRIMARY KEY CLUSTERED
                    (PostedDateTime, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag)
            )
            WITH (DATA_COMPRESSION = PAGE);
        END

    IF (OBJECT_ID(N'ercot.SPP_Hourly_Actual_Forecast_Geo_New', N'U') IS NULL)
        BEGIN
            CREATE TABLE ercot.SPP_Hourly_Actual_Forecast_Geo_New
            (
                Id                  INT          IDENTITY(1, 1) NOT NULL,
                RecordDate          DATETIME     NOT NULL,
                API_Log_Id          INT          NULL,
                PostedDateTime      DATETIME     NOT NULL,
                DeliveryDate        DATE         NOT NULL,
                HourEnding          TINYINT      NOT NULL,
                GenSystemWide       FLOAT        NULL,
                COPHSLSystemWide    FLOAT        NULL,
                STPPFSystemWide     FLOAT        NULL,
                PVGRPPSystemWide    FLOAT        NULL,
                GenCenterWest       FLOAT        NULL,
                COPHSLCenterWest    FLOAT        NULL,
                STPPFCenterWest     FLOAT        NULL,
                PVGRPPCenterWest    FLOAT        NULL,
                GenNorthWest        FLOAT        NULL,
                COPHSLNorthWest     FLOAT        NULL,
                STPPFNorthWest      FLOAT        NULL,
                PVGRPPNorthWest     FLOAT        NULL,
                GenFarWest          FLOAT        NULL,
                COPHSLFarWest       FLOAT        NULL,
                STPPFFarWest        FLOAT        NULL,
                PVGRPPFarWest       FLOAT        NULL,
                GenFarEast          FLOAT        NULL,
                COPHSLFarEast       FLOAT        NULL,
                STPPFFarEast        FLOAT        NULL,
                PVGRPPFarEast       FLOAT        NULL,
                GenSouthEast        FLOAT        NULL,
                COPHSLSouthEast     FLOAT        NULL,
                STPPFSouthEast      FLOAT        NULL,
                PVGRPPSouthEast     FLOAT        NULL,
                GenCenterEast       FLOAT        NULL,
                COPHSLCenterEast    FLOAT        NULL,
                STPPFCenterEast     FLOAT        NULL,
                PVGRPPCenterEast    FLOAT        NULL,
                HSLSystemWide       FLOAT        NULL,
                DSTFlag             BIT          NOT NULL,
                PostedRepeatFlag    BIT          NOT NULL CONSTRAINT DF_ERCOT_SPP_Hourly_Actual_Forecast_Geo_PostedRepeatFlag DEFAULT (0),
                dlp_last_update DATETIME2(3) NULL,
                update_timestamp    DATETIME     NULL,
                IsDLP               BIT          NULL,
                CONSTRAINT PK_ERCOT_SPP_Hourly_Actual_Forecast_Geo_New PRIMARY KEY CLUSTERED
                    (PostedDateTime, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag)
            )
            WITH (DATA_COMPRESSION = PAGE);
        END

    PRINT N'EH3a part 1: the four _New tables exist.';
END TRY
BEGIN CATCH
    IF (APPLOCK_MODE(N'public', N'Mako.ercot.ERCOT_Forecast_Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.ercot.ERCOT_Forecast_Build', @LockOwner = 'Session';
        END

    SET @Msg = CONCAT(N'EH3a part 1 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- Archives: _New's columns + 2 (UNION ALL: Id loses its IDENTITY). PostedRepeatFlag NULL-able there,
-- because an ambiguous legacy fall-back row has no known flag. Separate batch: names _New's columns.
DECLARE @Msg NVARCHAR(2048);

BEGIN TRY
    IF (OBJECT_ID(N'ercot.LF_By_Model_Study_Area_Archive', N'U') IS NULL)
        BEGIN
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                INTO ercot.LF_By_Model_Study_Area_Archive
                FROM ercot.LF_By_Model_Study_Area_New AS t
                WHERE 1 = 0
            UNION ALL
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                FROM ercot.LF_By_Model_Study_Area_New AS t
                WHERE 1 = 0;

            ALTER TABLE ercot.LF_By_Model_Study_Area_Archive ALTER COLUMN PostedRepeatFlag BIT NULL;

            CREATE CLUSTERED INDEX CX_LF_By_Model_Study_Area_Archive
                ON ercot.LF_By_Model_Study_Area_Archive (Id, ArchivedAtUtc);
        END

    IF (OBJECT_ID(N'ercot.LF_By_Model_Weather_Zone_Archive', N'U') IS NULL)
        BEGIN
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                INTO ercot.LF_By_Model_Weather_Zone_Archive
                FROM ercot.LF_By_Model_Weather_Zone_New AS t
                WHERE 1 = 0
            UNION ALL
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                FROM ercot.LF_By_Model_Weather_Zone_New AS t
                WHERE 1 = 0;

            ALTER TABLE ercot.LF_By_Model_Weather_Zone_Archive ALTER COLUMN PostedRepeatFlag BIT NULL;

            CREATE CLUSTERED INDEX CX_LF_By_Model_Weather_Zone_Archive
                ON ercot.LF_By_Model_Weather_Zone_Archive (Id, ArchivedAtUtc);
        END

    IF (OBJECT_ID(N'ercot.WPP_Hourly_Actual_Forecast_Geo_Archive', N'U') IS NULL)
        BEGIN
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                INTO ercot.WPP_Hourly_Actual_Forecast_Geo_Archive
                FROM ercot.WPP_Hourly_Actual_Forecast_Geo_New AS t
                WHERE 1 = 0
            UNION ALL
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                FROM ercot.WPP_Hourly_Actual_Forecast_Geo_New AS t
                WHERE 1 = 0;

            ALTER TABLE ercot.WPP_Hourly_Actual_Forecast_Geo_Archive ALTER COLUMN PostedRepeatFlag BIT NULL;

            CREATE CLUSTERED INDEX CX_WPP_Hourly_Actual_Forecast_Geo_Archive
                ON ercot.WPP_Hourly_Actual_Forecast_Geo_Archive (Id, ArchivedAtUtc);
        END

    IF (OBJECT_ID(N'ercot.SPP_Hourly_Actual_Forecast_Geo_Archive', N'U') IS NULL)
        BEGIN
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                INTO ercot.SPP_Hourly_Actual_Forecast_Geo_Archive
                FROM ercot.SPP_Hourly_Actual_Forecast_Geo_New AS t
                WHERE 1 = 0
            UNION ALL
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                FROM ercot.SPP_Hourly_Actual_Forecast_Geo_New AS t
                WHERE 1 = 0;

            ALTER TABLE ercot.SPP_Hourly_Actual_Forecast_Geo_Archive ALTER COLUMN PostedRepeatFlag BIT NULL;

            CREATE CLUSTERED INDEX CX_SPP_Hourly_Actual_Forecast_Geo_Archive
                ON ercot.SPP_Hourly_Actual_Forecast_Geo_Archive (Id, ArchivedAtUtc);
        END

    IF (EXISTS (
            SELECT 1
                FROM (
                    VALUES (N'ercot.LF_By_Model_Study_Area'), (N'ercot.LF_By_Model_Weather_Zone'),
                           (N'ercot.WPP_Hourly_Actual_Forecast_Geo'), (N'ercot.SPP_Hourly_Actual_Forecast_Geo')
                ) AS t (TableName)
                WHERE (
                        SELECT COUNT(*)
                            FROM sys.columns AS c
                            WHERE c.object_id = OBJECT_ID(t.TableName + N'_Archive')
                      ) <> (
                        SELECT COUNT(*) + 2
                            FROM sys.columns AS c
                            WHERE c.object_id = OBJECT_ID(t.TableName + N'_New')
                      )
        ))
        BEGIN
            THROW 51732, N'EH3a part 1: an _Archive does not have its _New''s columns + 2; inspect it.', 1;
        END

    PRINT N'EH3a part 1: the four _Archive tables exist.';
END TRY
BEGIN CATCH
    IF (APPLOCK_MODE(N'public', N'Mako.ercot.ERCOT_Forecast_Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.ercot.ERCOT_Forecast_Build', @LockOwner = 'Session';
        END

    SET @Msg = CONCAT(N'EH3a part 1 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 2a. Populate ercot.LF_By_Model_Study_Area_New (postings at HH:30; fall-back pair at 01:30).
-- The fall-back day F = the first Sunday of November: DATEDIFF from 1900-01-07 (a Sunday) mod 7 is
-- 0 on a Sunday, whatever DATEFIRST says.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @MaxMinutes INT,
        @Run        BIT,
        @Started    DATETIME2(0),
        @First      DATE,
        @Last       DATE,
        @Month      DATE,
        @MonthEnd   DATE,
        @F          DATE,
        @FbLo       DATETIME,
        @FbHi       DATETIME,
        @L          BIGINT,
        @N          BIGINT,
        @A          BIGINT,
        @Ins        BIGINT,
        @Arc        BIGINT,
        @Built      INT          = 0,
        @ResyncDays INT,
        @ResyncFrom DATE,
        @Synced     BIGINT,
        @Msg        NVARCHAR(2048);

SELECT @MaxMinutes = s.MaxMinutes,
       @Run = s.RunLfsa,
       @Started = s.StartedAt,
       @ResyncDays = s.ResyncDays
    FROM #EH3aSettings AS s;

BEGIN TRY
    IF (@Run = 0)
        BEGIN
            PRINT N'EH3a LFSA: skipped (@RunLfsa = 0).';
        END
    ELSE
        BEGIN
            SELECT @First = CAST(MIN(l.PostedDateTime) AS DATE),
                   @Last = CAST(MAX(l.PostedDateTime) AS DATE)
                FROM ercot.LF_By_Model_Study_Area AS l;

            SET @Month = DATEFROMPARTS(YEAR(@First), MONTH(@First), 1);

            WHILE (@Month <= @Last
                   AND (@MaxMinutes IS NULL OR DATEDIFF(MINUTE, @Started, SYSDATETIME()) < @MaxMinutes))
                BEGIN
                    SET @MonthEnd = DATEADD(MONTH, 1, @Month);

                    IF (MONTH(@Month) = 11)
                        BEGIN
                            SET @F = DATEADD(DAY, (7 - DATEDIFF(DAY, '19000107', @Month) % 7) % 7, @Month);
                            SET @FbLo = DATEADD(HOUR, 1, CAST(@F AS DATETIME));
                            SET @FbHi = DATEADD(HOUR, 2, CAST(@F AS DATETIME));
                        END
                    ELSE
                        BEGIN
                            SET @FbLo = '19000101';
                            SET @FbHi = '19000101';
                        END

                    SELECT @L = COUNT_BIG(*)
                        FROM ercot.LF_By_Model_Study_Area AS l
                        WHERE l.PostedDateTime >= @Month
                          AND l.PostedDateTime < @MonthEnd;

                    SELECT @N = COUNT_BIG(*)
                        FROM ercot.LF_By_Model_Study_Area_New AS n
                        WHERE n.PostedDateTime >= @Month
                          AND n.PostedDateTime < @MonthEnd;

                    SELECT @A = COUNT_BIG(*)
                        FROM ercot.LF_By_Model_Study_Area_Archive AS a
                        WHERE a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                          AND a.PostedDateTime >= @Month
                          AND a.PostedDateTime < @MonthEnd;

                    IF (@L <> @N + @A)
                        BEGIN
                            BEGIN TRANSACTION;

                            INSERT INTO ercot.LF_By_Model_Study_Area_Archive
                                (Id, RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding, Valley, Model, DSTFlag,
                                 PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP, ArchivedAtUtc, ArchivedReason)
                                SELECT l.Id, l.RecordDate, l.API_Log_Id, l.PostedDateTime, l.DeliveryDate, l.HourEnding, l.Valley, l.Model, l.DSTFlag,
                                       NULL, NULL, NULL, 0, SYSUTCDATETIME(), 'FALLBACK_AMBIGUOUS'
                                    FROM ercot.LF_By_Model_Study_Area AS l WITH (HOLDLOCK)
                                    WHERE l.PostedDateTime >= @FbLo
                                      AND l.PostedDateTime < @FbHi
                                      AND NOT EXISTS (
                                            SELECT 1
                                                FROM ercot.LF_By_Model_Study_Area_Archive AS a
                                                WHERE a.Id = l.Id
                                                  AND a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                                          );

                            SET @Arc = @@ROWCOUNT;

                            SET IDENTITY_INSERT ercot.LF_By_Model_Study_Area_New ON;

                            INSERT INTO ercot.LF_By_Model_Study_Area_New
                                (Id, RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding, Valley, Model, DSTFlag,
                                 PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP)
                                SELECT l.Id, l.RecordDate, l.API_Log_Id, l.PostedDateTime, l.DeliveryDate, l.HourEnding, l.Valley, l.Model, l.DSTFlag,
                                       0, NULL, NULL, 0
                                    FROM ercot.LF_By_Model_Study_Area AS l WITH (HOLDLOCK)
                                    WHERE l.PostedDateTime >= @Month
                                      AND l.PostedDateTime < @MonthEnd
                                      AND NOT (l.PostedDateTime >= @FbLo AND l.PostedDateTime < @FbHi)
                                      AND NOT EXISTS (
                                            SELECT 1
                                                FROM ercot.LF_By_Model_Study_Area_New AS n
                                                WHERE n.PostedDateTime = l.PostedDateTime
                                                  AND n.PostedRepeatFlag = 0
                                                  AND n.DeliveryDate = l.DeliveryDate
                                                  AND n.HourEnding = l.HourEnding
                                                  AND n.Model = l.Model
                                                  AND n.DSTFlag = l.DSTFlag
                                          );

                            SET @Ins = @@ROWCOUNT;

                            SET IDENTITY_INSERT ercot.LF_By_Model_Study_Area_New OFF;

                            SELECT @L = COUNT_BIG(*)
                                FROM ercot.LF_By_Model_Study_Area AS l
                                WHERE l.PostedDateTime >= @Month
                                  AND l.PostedDateTime < @MonthEnd;

                            SELECT @N = COUNT_BIG(*)
                                FROM ercot.LF_By_Model_Study_Area_New AS n
                                WHERE n.PostedDateTime >= @Month
                                  AND n.PostedDateTime < @MonthEnd;

                            SELECT @A = COUNT_BIG(*)
                                FROM ercot.LF_By_Model_Study_Area_Archive AS a
                                WHERE a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                                  AND a.PostedDateTime >= @Month
                                  AND a.PostedDateTime < @MonthEnd;

                            IF (@L <> @N + @A)
                                BEGIN
                                    SET @Msg = CONCAT(N'EH3a LFSA: posted month ', CONVERT(CHAR(7), @Month, 23), N' does not reconcile (legacy ', @L,
                                                      N', _New ', @N, N', archived ', @A, N'). Rolled back.');
                                    THROW 51732, @Msg, 1;
                                END

                            COMMIT TRANSACTION;

                            SET @Built += 1;
                            SET @Msg = CONCAT(N'EH3a LFSA: ', CONVERT(CHAR(7), @Month, 23), N' copied ', @Ins, N', archived ', @Arc, N' fall-back row(s).');
                            RAISERROR(@Msg, 0, 1) WITH NOWAIT;
                        END

                    SET @Month = @MonthEnd;
                END

            IF (@Month > @Last)
                BEGIN
                    -- Value re-sync (§10 step 8.4). A month whose counts reconcile is skipped on later
                    -- runs, so a legacy UPDATE to a row copied earlier would be lost at the swap. The
                    -- legacy rewrites only recent postings: re-copy the last @ResyncDays posted days
                    -- wherever a NULL-safe EXCEPT shows a difference (archived fall-back rows have no
                    -- PostedRepeatFlag = 0 copy, so they never match).
                    SET @ResyncFrom = DATEADD(DAY, -@ResyncDays, @Last);

                    UPDATE n
                        SET n.RecordDate = l.RecordDate,
                            n.API_Log_Id = l.API_Log_Id,
                            n.Valley = l.Valley
                        FROM ercot.LF_By_Model_Study_Area_New AS n
                            JOIN ercot.LF_By_Model_Study_Area AS l
                                ON  l.PostedDateTime = n.PostedDateTime
                                AND l.DeliveryDate = n.DeliveryDate
                                AND l.HourEnding = n.HourEnding
                                AND l.Model = n.Model
                                AND l.DSTFlag = n.DSTFlag
                        WHERE n.PostedDateTime >= @ResyncFrom
                          AND n.PostedRepeatFlag = 0
                          AND l.PostedDateTime >= @ResyncFrom
                          AND EXISTS (
                                SELECT l.RecordDate, l.API_Log_Id, l.Valley
                                EXCEPT
                                SELECT n.RecordDate, n.API_Log_Id, n.Valley
                              )
                        OPTION (RECOMPILE);

                    SET @Synced = @@ROWCOUNT;

                    INSERT INTO #EH3aComplete (TableName)
                        VALUES (N'ercot.LF_By_Model_Study_Area_New');

                    PRINT CONCAT(N'EH3a LFSA: every posted month reconciles (', @Built, N' month(s) built in this run); ', @Synced,
                                 N' copied row(s) of the last ', @ResyncDays, N' posted days re-synced to changed legacy values.');
                END
            ELSE
                BEGIN
                    PRINT CONCAT(N'EH3a LFSA: stopped at the ', @MaxMinutes, N'-minute budget before ', CONVERT(CHAR(7), @Month, 23), N'; re-run to resume.');
                END
        END
END TRY
BEGIN CATCH
    SET @Msg = CONCAT(N'EH3a LFSA FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET IDENTITY_INSERT ercot.LF_By_Model_Study_Area_New OFF;

    IF (APPLOCK_MODE(N'public', N'Mako.ercot.ERCOT_Forecast_Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.ercot.ERCOT_Forecast_Build', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 2b. Populate ercot.LF_By_Model_Weather_Zone_New (same rules as 2a).
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @MaxMinutes INT,
        @Run        BIT,
        @Started    DATETIME2(0),
        @First      DATE,
        @Last       DATE,
        @Month      DATE,
        @MonthEnd   DATE,
        @F          DATE,
        @FbLo       DATETIME,
        @FbHi       DATETIME,
        @L          BIGINT,
        @N          BIGINT,
        @A          BIGINT,
        @Ins        BIGINT,
        @Arc        BIGINT,
        @Built      INT          = 0,
        @ResyncDays INT,
        @ResyncFrom DATE,
        @Synced     BIGINT,
        @Msg        NVARCHAR(2048);

SELECT @MaxMinutes = s.MaxMinutes,
       @Run = s.RunLfwz,
       @Started = s.StartedAt,
       @ResyncDays = s.ResyncDays
    FROM #EH3aSettings AS s;

BEGIN TRY
    IF (@Run = 0)
        BEGIN
            PRINT N'EH3a LFWZ: skipped (@RunLfwz = 0).';
        END
    ELSE
        BEGIN
            SELECT @First = CAST(MIN(l.PostedDateTime) AS DATE),
                   @Last = CAST(MAX(l.PostedDateTime) AS DATE)
                FROM ercot.LF_By_Model_Weather_Zone AS l;

            SET @Month = DATEFROMPARTS(YEAR(@First), MONTH(@First), 1);

            WHILE (@Month <= @Last
                   AND (@MaxMinutes IS NULL OR DATEDIFF(MINUTE, @Started, SYSDATETIME()) < @MaxMinutes))
                BEGIN
                    SET @MonthEnd = DATEADD(MONTH, 1, @Month);

                    IF (MONTH(@Month) = 11)
                        BEGIN
                            SET @F = DATEADD(DAY, (7 - DATEDIFF(DAY, '19000107', @Month) % 7) % 7, @Month);
                            SET @FbLo = DATEADD(HOUR, 1, CAST(@F AS DATETIME));
                            SET @FbHi = DATEADD(HOUR, 2, CAST(@F AS DATETIME));
                        END
                    ELSE
                        BEGIN
                            SET @FbLo = '19000101';
                            SET @FbHi = '19000101';
                        END

                    SELECT @L = COUNT_BIG(*)
                        FROM ercot.LF_By_Model_Weather_Zone AS l
                        WHERE l.PostedDateTime >= @Month
                          AND l.PostedDateTime < @MonthEnd;

                    SELECT @N = COUNT_BIG(*)
                        FROM ercot.LF_By_Model_Weather_Zone_New AS n
                        WHERE n.PostedDateTime >= @Month
                          AND n.PostedDateTime < @MonthEnd;

                    SELECT @A = COUNT_BIG(*)
                        FROM ercot.LF_By_Model_Weather_Zone_Archive AS a
                        WHERE a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                          AND a.PostedDateTime >= @Month
                          AND a.PostedDateTime < @MonthEnd;

                    IF (@L <> @N + @A)
                        BEGIN
                            BEGIN TRANSACTION;

                            INSERT INTO ercot.LF_By_Model_Weather_Zone_Archive
                                (Id, RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding,
                                 Coast, East, FarWest, North, NorthCentral, SouthCentral, Southern, West, SystemTotal, Model, InUseFlag, DSTFlag,
                                 PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP, ArchivedAtUtc, ArchivedReason)
                                SELECT l.Id, l.RecordDate, l.API_Log_Id, l.PostedDateTime, l.DeliveryDate, l.HourEnding,
                                       l.Coast, l.East, l.FarWest, l.North, l.NorthCentral, l.SouthCentral, l.Southern, l.West, l.SystemTotal, l.Model, l.InUseFlag, l.DSTFlag,
                                       NULL, NULL, NULL, 0, SYSUTCDATETIME(), 'FALLBACK_AMBIGUOUS'
                                    FROM ercot.LF_By_Model_Weather_Zone AS l WITH (HOLDLOCK)
                                    WHERE l.PostedDateTime >= @FbLo
                                      AND l.PostedDateTime < @FbHi
                                      AND NOT EXISTS (
                                            SELECT 1
                                                FROM ercot.LF_By_Model_Weather_Zone_Archive AS a
                                                WHERE a.Id = l.Id
                                                  AND a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                                          );

                            SET @Arc = @@ROWCOUNT;

                            SET IDENTITY_INSERT ercot.LF_By_Model_Weather_Zone_New ON;

                            INSERT INTO ercot.LF_By_Model_Weather_Zone_New
                                (Id, RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding,
                                 Coast, East, FarWest, North, NorthCentral, SouthCentral, Southern, West, SystemTotal, Model, InUseFlag, DSTFlag,
                                 PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP)
                                SELECT l.Id, l.RecordDate, l.API_Log_Id, l.PostedDateTime, l.DeliveryDate, l.HourEnding,
                                       l.Coast, l.East, l.FarWest, l.North, l.NorthCentral, l.SouthCentral, l.Southern, l.West, l.SystemTotal, l.Model, l.InUseFlag, l.DSTFlag,
                                       0, NULL, NULL, 0
                                    FROM ercot.LF_By_Model_Weather_Zone AS l WITH (HOLDLOCK)
                                    WHERE l.PostedDateTime >= @Month
                                      AND l.PostedDateTime < @MonthEnd
                                      AND NOT (l.PostedDateTime >= @FbLo AND l.PostedDateTime < @FbHi)
                                      AND NOT EXISTS (
                                            SELECT 1
                                                FROM ercot.LF_By_Model_Weather_Zone_New AS n
                                                WHERE n.PostedDateTime = l.PostedDateTime
                                                  AND n.PostedRepeatFlag = 0
                                                  AND n.DeliveryDate = l.DeliveryDate
                                                  AND n.HourEnding = l.HourEnding
                                                  AND n.Model = l.Model
                                                  AND n.DSTFlag = l.DSTFlag
                                          );

                            SET @Ins = @@ROWCOUNT;

                            SET IDENTITY_INSERT ercot.LF_By_Model_Weather_Zone_New OFF;

                            SELECT @L = COUNT_BIG(*)
                                FROM ercot.LF_By_Model_Weather_Zone AS l
                                WHERE l.PostedDateTime >= @Month
                                  AND l.PostedDateTime < @MonthEnd;

                            SELECT @N = COUNT_BIG(*)
                                FROM ercot.LF_By_Model_Weather_Zone_New AS n
                                WHERE n.PostedDateTime >= @Month
                                  AND n.PostedDateTime < @MonthEnd;

                            SELECT @A = COUNT_BIG(*)
                                FROM ercot.LF_By_Model_Weather_Zone_Archive AS a
                                WHERE a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                                  AND a.PostedDateTime >= @Month
                                  AND a.PostedDateTime < @MonthEnd;

                            IF (@L <> @N + @A)
                                BEGIN
                                    SET @Msg = CONCAT(N'EH3a LFWZ: posted month ', CONVERT(CHAR(7), @Month, 23), N' does not reconcile (legacy ', @L,
                                                      N', _New ', @N, N', archived ', @A, N'). Rolled back.');
                                    THROW 51732, @Msg, 1;
                                END

                            COMMIT TRANSACTION;

                            SET @Built += 1;
                            SET @Msg = CONCAT(N'EH3a LFWZ: ', CONVERT(CHAR(7), @Month, 23), N' copied ', @Ins, N', archived ', @Arc, N' fall-back row(s).');
                            RAISERROR(@Msg, 0, 1) WITH NOWAIT;
                        END

                    SET @Month = @MonthEnd;
                END

            IF (@Month > @Last)
                BEGIN
                    -- Value re-sync (§10 step 8.4), as in Part 2a.
                    SET @ResyncFrom = DATEADD(DAY, -@ResyncDays, @Last);

                    UPDATE n
                        SET n.RecordDate = l.RecordDate,
                            n.API_Log_Id = l.API_Log_Id,
                            n.Coast = l.Coast,
                            n.East = l.East,
                            n.FarWest = l.FarWest,
                            n.North = l.North,
                            n.NorthCentral = l.NorthCentral,
                            n.SouthCentral = l.SouthCentral,
                            n.Southern = l.Southern,
                            n.West = l.West,
                            n.SystemTotal = l.SystemTotal,
                            n.InUseFlag = l.InUseFlag
                        FROM ercot.LF_By_Model_Weather_Zone_New AS n
                            JOIN ercot.LF_By_Model_Weather_Zone AS l
                                ON  l.PostedDateTime = n.PostedDateTime
                                AND l.DeliveryDate = n.DeliveryDate
                                AND l.HourEnding = n.HourEnding
                                AND l.Model = n.Model
                                AND l.DSTFlag = n.DSTFlag
                        WHERE n.PostedDateTime >= @ResyncFrom
                          AND n.PostedRepeatFlag = 0
                          AND l.PostedDateTime >= @ResyncFrom
                          AND EXISTS (
                                SELECT l.RecordDate, l.API_Log_Id, l.Coast, l.East, l.FarWest, l.North, l.NorthCentral, l.SouthCentral,
                                       l.Southern, l.West, l.SystemTotal, l.InUseFlag
                                EXCEPT
                                SELECT n.RecordDate, n.API_Log_Id, n.Coast, n.East, n.FarWest, n.North, n.NorthCentral, n.SouthCentral,
                                       n.Southern, n.West, n.SystemTotal, n.InUseFlag
                              )
                        OPTION (RECOMPILE);

                    SET @Synced = @@ROWCOUNT;

                    INSERT INTO #EH3aComplete (TableName)
                        VALUES (N'ercot.LF_By_Model_Weather_Zone_New');

                    PRINT CONCAT(N'EH3a LFWZ: every posted month reconciles (', @Built, N' month(s) built in this run); ', @Synced,
                                 N' copied row(s) of the last ', @ResyncDays, N' posted days re-synced to changed legacy values.');
                END
            ELSE
                BEGIN
                    PRINT CONCAT(N'EH3a LFWZ: stopped at the ', @MaxMinutes, N'-minute budget before ', CONVERT(CHAR(7), @Month, 23), N'; re-run to resume.');
                END
        END
END TRY
BEGIN CATCH
    SET @Msg = CONCAT(N'EH3a LFWZ FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET IDENTITY_INSERT ercot.LF_By_Model_Weather_Zone_New OFF;

    IF (APPLOCK_MODE(N'public', N'Mako.ercot.ERCOT_Forecast_Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.ercot.ERCOT_Forecast_Build', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 2c. Populate ercot.WPP_Hourly_Actual_Forecast_Geo_New (postings ~HH:55 with seconds; the
-- fall-back pair at ~01:55 - archived even where the seconds differ, because the legacy cannot say
-- which second is the CDT posting, §13a item 4).
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @MaxMinutes INT,
        @Run        BIT,
        @Started    DATETIME2(0),
        @First      DATE,
        @Last       DATE,
        @Month      DATE,
        @MonthEnd   DATE,
        @F          DATE,
        @FbLo       DATETIME,
        @FbHi       DATETIME,
        @L          BIGINT,
        @N          BIGINT,
        @A          BIGINT,
        @Ins        BIGINT,
        @Arc        BIGINT,
        @Built      INT          = 0,
        @ResyncDays INT,
        @ResyncFrom DATE,
        @Synced     BIGINT,
        @Msg        NVARCHAR(2048);

SELECT @MaxMinutes = s.MaxMinutes,
       @Run = s.RunWpp,
       @Started = s.StartedAt,
       @ResyncDays = s.ResyncDays
    FROM #EH3aSettings AS s;

BEGIN TRY
    IF (@Run = 0)
        BEGIN
            PRINT N'EH3a WPP: skipped (@RunWpp = 0).';
        END
    ELSE
        BEGIN
            SELECT @First = CAST(MIN(l.PostedDateTime) AS DATE),
                   @Last = CAST(MAX(l.PostedDateTime) AS DATE)
                FROM ercot.WPP_Hourly_Actual_Forecast_Geo AS l;

            SET @Month = DATEFROMPARTS(YEAR(@First), MONTH(@First), 1);

            WHILE (@Month <= @Last
                   AND (@MaxMinutes IS NULL OR DATEDIFF(MINUTE, @Started, SYSDATETIME()) < @MaxMinutes))
                BEGIN
                    SET @MonthEnd = DATEADD(MONTH, 1, @Month);

                    IF (MONTH(@Month) = 11)
                        BEGIN
                            SET @F = DATEADD(DAY, (7 - DATEDIFF(DAY, '19000107', @Month) % 7) % 7, @Month);
                            SET @FbLo = DATEADD(HOUR, 1, CAST(@F AS DATETIME));
                            SET @FbHi = DATEADD(HOUR, 2, CAST(@F AS DATETIME));
                        END
                    ELSE
                        BEGIN
                            SET @FbLo = '19000101';
                            SET @FbHi = '19000101';
                        END

                    SELECT @L = COUNT_BIG(*)
                        FROM ercot.WPP_Hourly_Actual_Forecast_Geo AS l
                        WHERE l.PostedDateTime >= @Month
                          AND l.PostedDateTime < @MonthEnd;

                    SELECT @N = COUNT_BIG(*)
                        FROM ercot.WPP_Hourly_Actual_Forecast_Geo_New AS n
                        WHERE n.PostedDateTime >= @Month
                          AND n.PostedDateTime < @MonthEnd;

                    SELECT @A = COUNT_BIG(*)
                        FROM ercot.WPP_Hourly_Actual_Forecast_Geo_Archive AS a
                        WHERE a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                          AND a.PostedDateTime >= @Month
                          AND a.PostedDateTime < @MonthEnd;

                    IF (@L <> @N + @A)
                        BEGIN
                            BEGIN TRANSACTION;

                            INSERT INTO ercot.WPP_Hourly_Actual_Forecast_Geo_Archive
                                (Id, RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding,
                                 GenSystemWide, COPHSLSystemWide, STWPFSystemWide, WGRPPSystemWide, GenPanhandle, COPHSLPanhandle, STWPFPanhandle, WGRPPPanhandle,
                                 GenCoastal, COPHSLCoastal, STWPFCoastal, WGRPPCoastal, GenSouth, COPHSLSouth, STWPFSouth, WGRPPSouth,
                                 GenWest, COPHSLWest, STWPFWest, WGRPPWest, GenNorth, COPHSLNorth, STWPFNorth, WGRPPNorth, HSLSystemWide, DSTFlag,
                                 PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP, ArchivedAtUtc, ArchivedReason)
                                SELECT l.Id, l.RecordDate, l.API_Log_Id, l.PostedDateTime, l.DeliveryDate, l.HourEnding,
                                       l.GenSystemWide, l.COPHSLSystemWide, l.STWPFSystemWide, l.WGRPPSystemWide, l.GenPanhandle, l.COPHSLPanhandle, l.STWPFPanhandle, l.WGRPPPanhandle,
                                       l.GenCoastal, l.COPHSLCoastal, l.STWPFCoastal, l.WGRPPCoastal, l.GenSouth, l.COPHSLSouth, l.STWPFSouth, l.WGRPPSouth,
                                       l.GenWest, l.COPHSLWest, l.STWPFWest, l.WGRPPWest, l.GenNorth, l.COPHSLNorth, l.STWPFNorth, l.WGRPPNorth, l.HSLSystemWide, l.DSTFlag,
                                       NULL, NULL, NULL, 0, SYSUTCDATETIME(), 'FALLBACK_AMBIGUOUS'
                                    FROM ercot.WPP_Hourly_Actual_Forecast_Geo AS l WITH (HOLDLOCK)
                                    WHERE l.PostedDateTime >= @FbLo
                                      AND l.PostedDateTime < @FbHi
                                      AND NOT EXISTS (
                                            SELECT 1
                                                FROM ercot.WPP_Hourly_Actual_Forecast_Geo_Archive AS a
                                                WHERE a.Id = l.Id
                                                  AND a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                                          );

                            SET @Arc = @@ROWCOUNT;

                            SET IDENTITY_INSERT ercot.WPP_Hourly_Actual_Forecast_Geo_New ON;

                            INSERT INTO ercot.WPP_Hourly_Actual_Forecast_Geo_New
                                (Id, RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding,
                                 GenSystemWide, COPHSLSystemWide, STWPFSystemWide, WGRPPSystemWide, GenPanhandle, COPHSLPanhandle, STWPFPanhandle, WGRPPPanhandle,
                                 GenCoastal, COPHSLCoastal, STWPFCoastal, WGRPPCoastal, GenSouth, COPHSLSouth, STWPFSouth, WGRPPSouth,
                                 GenWest, COPHSLWest, STWPFWest, WGRPPWest, GenNorth, COPHSLNorth, STWPFNorth, WGRPPNorth, HSLSystemWide, DSTFlag,
                                 PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP)
                                SELECT l.Id, l.RecordDate, l.API_Log_Id, l.PostedDateTime, l.DeliveryDate, l.HourEnding,
                                       l.GenSystemWide, l.COPHSLSystemWide, l.STWPFSystemWide, l.WGRPPSystemWide, l.GenPanhandle, l.COPHSLPanhandle, l.STWPFPanhandle, l.WGRPPPanhandle,
                                       l.GenCoastal, l.COPHSLCoastal, l.STWPFCoastal, l.WGRPPCoastal, l.GenSouth, l.COPHSLSouth, l.STWPFSouth, l.WGRPPSouth,
                                       l.GenWest, l.COPHSLWest, l.STWPFWest, l.WGRPPWest, l.GenNorth, l.COPHSLNorth, l.STWPFNorth, l.WGRPPNorth, l.HSLSystemWide, l.DSTFlag,
                                       0, NULL, NULL, 0
                                    FROM ercot.WPP_Hourly_Actual_Forecast_Geo AS l WITH (HOLDLOCK)
                                    WHERE l.PostedDateTime >= @Month
                                      AND l.PostedDateTime < @MonthEnd
                                      AND NOT (l.PostedDateTime >= @FbLo AND l.PostedDateTime < @FbHi)
                                      AND NOT EXISTS (
                                            SELECT 1
                                                FROM ercot.WPP_Hourly_Actual_Forecast_Geo_New AS n
                                                WHERE n.PostedDateTime = l.PostedDateTime
                                                  AND n.PostedRepeatFlag = 0
                                                  AND n.DeliveryDate = l.DeliveryDate
                                                  AND n.HourEnding = l.HourEnding
                                                  AND n.DSTFlag = l.DSTFlag
                                          );

                            SET @Ins = @@ROWCOUNT;

                            SET IDENTITY_INSERT ercot.WPP_Hourly_Actual_Forecast_Geo_New OFF;

                            SELECT @L = COUNT_BIG(*)
                                FROM ercot.WPP_Hourly_Actual_Forecast_Geo AS l
                                WHERE l.PostedDateTime >= @Month
                                  AND l.PostedDateTime < @MonthEnd;

                            SELECT @N = COUNT_BIG(*)
                                FROM ercot.WPP_Hourly_Actual_Forecast_Geo_New AS n
                                WHERE n.PostedDateTime >= @Month
                                  AND n.PostedDateTime < @MonthEnd;

                            SELECT @A = COUNT_BIG(*)
                                FROM ercot.WPP_Hourly_Actual_Forecast_Geo_Archive AS a
                                WHERE a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                                  AND a.PostedDateTime >= @Month
                                  AND a.PostedDateTime < @MonthEnd;

                            IF (@L <> @N + @A)
                                BEGIN
                                    SET @Msg = CONCAT(N'EH3a WPP: posted month ', CONVERT(CHAR(7), @Month, 23), N' does not reconcile (legacy ', @L,
                                                      N', _New ', @N, N', archived ', @A, N'). Rolled back.');
                                    THROW 51732, @Msg, 1;
                                END

                            COMMIT TRANSACTION;

                            SET @Built += 1;
                            SET @Msg = CONCAT(N'EH3a WPP: ', CONVERT(CHAR(7), @Month, 23), N' copied ', @Ins, N', archived ', @Arc, N' fall-back row(s).');
                            RAISERROR(@Msg, 0, 1) WITH NOWAIT;
                        END

                    SET @Month = @MonthEnd;
                END

            IF (@Month > @Last)
                BEGIN
                    -- Value re-sync (§10 step 8.4), as in Part 2a.
                    SET @ResyncFrom = DATEADD(DAY, -@ResyncDays, @Last);

                    UPDATE n
                        SET n.RecordDate = l.RecordDate,
                            n.API_Log_Id = l.API_Log_Id,
                            n.GenSystemWide = l.GenSystemWide,
                            n.COPHSLSystemWide = l.COPHSLSystemWide,
                            n.STWPFSystemWide = l.STWPFSystemWide,
                            n.WGRPPSystemWide = l.WGRPPSystemWide,
                            n.GenPanhandle = l.GenPanhandle,
                            n.COPHSLPanhandle = l.COPHSLPanhandle,
                            n.STWPFPanhandle = l.STWPFPanhandle,
                            n.WGRPPPanhandle = l.WGRPPPanhandle,
                            n.GenCoastal = l.GenCoastal,
                            n.COPHSLCoastal = l.COPHSLCoastal,
                            n.STWPFCoastal = l.STWPFCoastal,
                            n.WGRPPCoastal = l.WGRPPCoastal,
                            n.GenSouth = l.GenSouth,
                            n.COPHSLSouth = l.COPHSLSouth,
                            n.STWPFSouth = l.STWPFSouth,
                            n.WGRPPSouth = l.WGRPPSouth,
                            n.GenWest = l.GenWest,
                            n.COPHSLWest = l.COPHSLWest,
                            n.STWPFWest = l.STWPFWest,
                            n.WGRPPWest = l.WGRPPWest,
                            n.GenNorth = l.GenNorth,
                            n.COPHSLNorth = l.COPHSLNorth,
                            n.STWPFNorth = l.STWPFNorth,
                            n.WGRPPNorth = l.WGRPPNorth,
                            n.HSLSystemWide = l.HSLSystemWide
                        FROM ercot.WPP_Hourly_Actual_Forecast_Geo_New AS n
                            JOIN ercot.WPP_Hourly_Actual_Forecast_Geo AS l
                                ON  l.PostedDateTime = n.PostedDateTime
                                AND l.DeliveryDate = n.DeliveryDate
                                AND l.HourEnding = n.HourEnding
                                AND l.DSTFlag = n.DSTFlag
                        WHERE n.PostedDateTime >= @ResyncFrom
                          AND n.PostedRepeatFlag = 0
                          AND l.PostedDateTime >= @ResyncFrom
                          AND EXISTS (
                                SELECT l.RecordDate, l.API_Log_Id,
                                       l.GenSystemWide, l.COPHSLSystemWide, l.STWPFSystemWide, l.WGRPPSystemWide, l.GenPanhandle, l.COPHSLPanhandle, l.STWPFPanhandle, l.WGRPPPanhandle,
                                       l.GenCoastal, l.COPHSLCoastal, l.STWPFCoastal, l.WGRPPCoastal, l.GenSouth, l.COPHSLSouth, l.STWPFSouth, l.WGRPPSouth,
                                       l.GenWest, l.COPHSLWest, l.STWPFWest, l.WGRPPWest, l.GenNorth, l.COPHSLNorth, l.STWPFNorth, l.WGRPPNorth, l.HSLSystemWide
                                EXCEPT
                                SELECT n.RecordDate, n.API_Log_Id,
                                       n.GenSystemWide, n.COPHSLSystemWide, n.STWPFSystemWide, n.WGRPPSystemWide, n.GenPanhandle, n.COPHSLPanhandle, n.STWPFPanhandle, n.WGRPPPanhandle,
                                       n.GenCoastal, n.COPHSLCoastal, n.STWPFCoastal, n.WGRPPCoastal, n.GenSouth, n.COPHSLSouth, n.STWPFSouth, n.WGRPPSouth,
                                       n.GenWest, n.COPHSLWest, n.STWPFWest, n.WGRPPWest, n.GenNorth, n.COPHSLNorth, n.STWPFNorth, n.WGRPPNorth, n.HSLSystemWide
                              )
                        OPTION (RECOMPILE);

                    SET @Synced = @@ROWCOUNT;

                    INSERT INTO #EH3aComplete (TableName)
                        VALUES (N'ercot.WPP_Hourly_Actual_Forecast_Geo_New');

                    PRINT CONCAT(N'EH3a WPP: every posted month reconciles (', @Built, N' month(s) built in this run); ', @Synced,
                                 N' copied row(s) of the last ', @ResyncDays, N' posted days re-synced to changed legacy values.');
                END
            ELSE
                BEGIN
                    PRINT CONCAT(N'EH3a WPP: stopped at the ', @MaxMinutes, N'-minute budget before ', CONVERT(CHAR(7), @Month, 23), N'; re-run to resume.');
                END
        END
END TRY
BEGIN CATCH
    SET @Msg = CONCAT(N'EH3a WPP FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET IDENTITY_INSERT ercot.WPP_Hourly_Actual_Forecast_Geo_New OFF;

    IF (APPLOCK_MODE(N'public', N'Mako.ercot.ERCOT_Forecast_Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.ercot.ERCOT_Forecast_Build', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 2d. Populate ercot.SPP_Hourly_Actual_Forecast_Geo_New (solar; same rules as 2c).
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @MaxMinutes INT,
        @Run        BIT,
        @Started    DATETIME2(0),
        @First      DATE,
        @Last       DATE,
        @Month      DATE,
        @MonthEnd   DATE,
        @F          DATE,
        @FbLo       DATETIME,
        @FbHi       DATETIME,
        @L          BIGINT,
        @N          BIGINT,
        @A          BIGINT,
        @Ins        BIGINT,
        @Arc        BIGINT,
        @Built      INT          = 0,
        @ResyncDays INT,
        @ResyncFrom DATE,
        @Synced     BIGINT,
        @Msg        NVARCHAR(2048);

SELECT @MaxMinutes = s.MaxMinutes,
       @Run = s.RunSolar,
       @Started = s.StartedAt,
       @ResyncDays = s.ResyncDays
    FROM #EH3aSettings AS s;

BEGIN TRY
    IF (@Run = 0)
        BEGIN
            PRINT N'EH3a solar: skipped (@RunSolar = 0).';
        END
    ELSE
        BEGIN
            SELECT @First = CAST(MIN(l.PostedDateTime) AS DATE),
                   @Last = CAST(MAX(l.PostedDateTime) AS DATE)
                FROM ercot.SPP_Hourly_Actual_Forecast_Geo AS l;

            SET @Month = DATEFROMPARTS(YEAR(@First), MONTH(@First), 1);

            WHILE (@Month <= @Last
                   AND (@MaxMinutes IS NULL OR DATEDIFF(MINUTE, @Started, SYSDATETIME()) < @MaxMinutes))
                BEGIN
                    SET @MonthEnd = DATEADD(MONTH, 1, @Month);

                    IF (MONTH(@Month) = 11)
                        BEGIN
                            SET @F = DATEADD(DAY, (7 - DATEDIFF(DAY, '19000107', @Month) % 7) % 7, @Month);
                            SET @FbLo = DATEADD(HOUR, 1, CAST(@F AS DATETIME));
                            SET @FbHi = DATEADD(HOUR, 2, CAST(@F AS DATETIME));
                        END
                    ELSE
                        BEGIN
                            SET @FbLo = '19000101';
                            SET @FbHi = '19000101';
                        END

                    SELECT @L = COUNT_BIG(*)
                        FROM ercot.SPP_Hourly_Actual_Forecast_Geo AS l
                        WHERE l.PostedDateTime >= @Month
                          AND l.PostedDateTime < @MonthEnd;

                    SELECT @N = COUNT_BIG(*)
                        FROM ercot.SPP_Hourly_Actual_Forecast_Geo_New AS n
                        WHERE n.PostedDateTime >= @Month
                          AND n.PostedDateTime < @MonthEnd;

                    SELECT @A = COUNT_BIG(*)
                        FROM ercot.SPP_Hourly_Actual_Forecast_Geo_Archive AS a
                        WHERE a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                          AND a.PostedDateTime >= @Month
                          AND a.PostedDateTime < @MonthEnd;

                    IF (@L <> @N + @A)
                        BEGIN
                            BEGIN TRANSACTION;

                            INSERT INTO ercot.SPP_Hourly_Actual_Forecast_Geo_Archive
                                (Id, RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding,
                                 GenSystemWide, COPHSLSystemWide, STPPFSystemWide, PVGRPPSystemWide, GenCenterWest, COPHSLCenterWest, STPPFCenterWest, PVGRPPCenterWest,
                                 GenNorthWest, COPHSLNorthWest, STPPFNorthWest, PVGRPPNorthWest, GenFarWest, COPHSLFarWest, STPPFFarWest, PVGRPPFarWest,
                                 GenFarEast, COPHSLFarEast, STPPFFarEast, PVGRPPFarEast, GenSouthEast, COPHSLSouthEast, STPPFSouthEast, PVGRPPSouthEast,
                                 GenCenterEast, COPHSLCenterEast, STPPFCenterEast, PVGRPPCenterEast, HSLSystemWide, DSTFlag,
                                 PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP, ArchivedAtUtc, ArchivedReason)
                                SELECT l.Id, l.RecordDate, l.API_Log_Id, l.PostedDateTime, l.DeliveryDate, l.HourEnding,
                                       l.GenSystemWide, l.COPHSLSystemWide, l.STPPFSystemWide, l.PVGRPPSystemWide, l.GenCenterWest, l.COPHSLCenterWest, l.STPPFCenterWest, l.PVGRPPCenterWest,
                                       l.GenNorthWest, l.COPHSLNorthWest, l.STPPFNorthWest, l.PVGRPPNorthWest, l.GenFarWest, l.COPHSLFarWest, l.STPPFFarWest, l.PVGRPPFarWest,
                                       l.GenFarEast, l.COPHSLFarEast, l.STPPFFarEast, l.PVGRPPFarEast, l.GenSouthEast, l.COPHSLSouthEast, l.STPPFSouthEast, l.PVGRPPSouthEast,
                                       l.GenCenterEast, l.COPHSLCenterEast, l.STPPFCenterEast, l.PVGRPPCenterEast, l.HSLSystemWide, l.DSTFlag,
                                       NULL, NULL, NULL, 0, SYSUTCDATETIME(), 'FALLBACK_AMBIGUOUS'
                                    FROM ercot.SPP_Hourly_Actual_Forecast_Geo AS l WITH (HOLDLOCK)
                                    WHERE l.PostedDateTime >= @FbLo
                                      AND l.PostedDateTime < @FbHi
                                      AND NOT EXISTS (
                                            SELECT 1
                                                FROM ercot.SPP_Hourly_Actual_Forecast_Geo_Archive AS a
                                                WHERE a.Id = l.Id
                                                  AND a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                                          );

                            SET @Arc = @@ROWCOUNT;

                            SET IDENTITY_INSERT ercot.SPP_Hourly_Actual_Forecast_Geo_New ON;

                            INSERT INTO ercot.SPP_Hourly_Actual_Forecast_Geo_New
                                (Id, RecordDate, API_Log_Id, PostedDateTime, DeliveryDate, HourEnding,
                                 GenSystemWide, COPHSLSystemWide, STPPFSystemWide, PVGRPPSystemWide, GenCenterWest, COPHSLCenterWest, STPPFCenterWest, PVGRPPCenterWest,
                                 GenNorthWest, COPHSLNorthWest, STPPFNorthWest, PVGRPPNorthWest, GenFarWest, COPHSLFarWest, STPPFFarWest, PVGRPPFarWest,
                                 GenFarEast, COPHSLFarEast, STPPFFarEast, PVGRPPFarEast, GenSouthEast, COPHSLSouthEast, STPPFSouthEast, PVGRPPSouthEast,
                                 GenCenterEast, COPHSLCenterEast, STPPFCenterEast, PVGRPPCenterEast, HSLSystemWide, DSTFlag,
                                 PostedRepeatFlag, dlp_last_update, update_timestamp, IsDLP)
                                SELECT l.Id, l.RecordDate, l.API_Log_Id, l.PostedDateTime, l.DeliveryDate, l.HourEnding,
                                       l.GenSystemWide, l.COPHSLSystemWide, l.STPPFSystemWide, l.PVGRPPSystemWide, l.GenCenterWest, l.COPHSLCenterWest, l.STPPFCenterWest, l.PVGRPPCenterWest,
                                       l.GenNorthWest, l.COPHSLNorthWest, l.STPPFNorthWest, l.PVGRPPNorthWest, l.GenFarWest, l.COPHSLFarWest, l.STPPFFarWest, l.PVGRPPFarWest,
                                       l.GenFarEast, l.COPHSLFarEast, l.STPPFFarEast, l.PVGRPPFarEast, l.GenSouthEast, l.COPHSLSouthEast, l.STPPFSouthEast, l.PVGRPPSouthEast,
                                       l.GenCenterEast, l.COPHSLCenterEast, l.STPPFCenterEast, l.PVGRPPCenterEast, l.HSLSystemWide, l.DSTFlag,
                                       0, NULL, NULL, 0
                                    FROM ercot.SPP_Hourly_Actual_Forecast_Geo AS l WITH (HOLDLOCK)
                                    WHERE l.PostedDateTime >= @Month
                                      AND l.PostedDateTime < @MonthEnd
                                      AND NOT (l.PostedDateTime >= @FbLo AND l.PostedDateTime < @FbHi)
                                      AND NOT EXISTS (
                                            SELECT 1
                                                FROM ercot.SPP_Hourly_Actual_Forecast_Geo_New AS n
                                                WHERE n.PostedDateTime = l.PostedDateTime
                                                  AND n.PostedRepeatFlag = 0
                                                  AND n.DeliveryDate = l.DeliveryDate
                                                  AND n.HourEnding = l.HourEnding
                                                  AND n.DSTFlag = l.DSTFlag
                                          );

                            SET @Ins = @@ROWCOUNT;

                            SET IDENTITY_INSERT ercot.SPP_Hourly_Actual_Forecast_Geo_New OFF;

                            SELECT @L = COUNT_BIG(*)
                                FROM ercot.SPP_Hourly_Actual_Forecast_Geo AS l
                                WHERE l.PostedDateTime >= @Month
                                  AND l.PostedDateTime < @MonthEnd;

                            SELECT @N = COUNT_BIG(*)
                                FROM ercot.SPP_Hourly_Actual_Forecast_Geo_New AS n
                                WHERE n.PostedDateTime >= @Month
                                  AND n.PostedDateTime < @MonthEnd;

                            SELECT @A = COUNT_BIG(*)
                                FROM ercot.SPP_Hourly_Actual_Forecast_Geo_Archive AS a
                                WHERE a.ArchivedReason = 'FALLBACK_AMBIGUOUS'
                                  AND a.PostedDateTime >= @Month
                                  AND a.PostedDateTime < @MonthEnd;

                            IF (@L <> @N + @A)
                                BEGIN
                                    SET @Msg = CONCAT(N'EH3a solar: posted month ', CONVERT(CHAR(7), @Month, 23), N' does not reconcile (legacy ', @L,
                                                      N', _New ', @N, N', archived ', @A, N'). Rolled back.');
                                    THROW 51732, @Msg, 1;
                                END

                            COMMIT TRANSACTION;

                            SET @Built += 1;
                            SET @Msg = CONCAT(N'EH3a solar: ', CONVERT(CHAR(7), @Month, 23), N' copied ', @Ins, N', archived ', @Arc, N' fall-back row(s).');
                            RAISERROR(@Msg, 0, 1) WITH NOWAIT;
                        END

                    SET @Month = @MonthEnd;
                END

            IF (@Month > @Last)
                BEGIN
                    -- Value re-sync (§10 step 8.4), as in Part 2a.
                    SET @ResyncFrom = DATEADD(DAY, -@ResyncDays, @Last);

                    UPDATE n
                        SET n.RecordDate = l.RecordDate,
                            n.API_Log_Id = l.API_Log_Id,
                            n.GenSystemWide = l.GenSystemWide,
                            n.COPHSLSystemWide = l.COPHSLSystemWide,
                            n.STPPFSystemWide = l.STPPFSystemWide,
                            n.PVGRPPSystemWide = l.PVGRPPSystemWide,
                            n.GenCenterWest = l.GenCenterWest,
                            n.COPHSLCenterWest = l.COPHSLCenterWest,
                            n.STPPFCenterWest = l.STPPFCenterWest,
                            n.PVGRPPCenterWest = l.PVGRPPCenterWest,
                            n.GenNorthWest = l.GenNorthWest,
                            n.COPHSLNorthWest = l.COPHSLNorthWest,
                            n.STPPFNorthWest = l.STPPFNorthWest,
                            n.PVGRPPNorthWest = l.PVGRPPNorthWest,
                            n.GenFarWest = l.GenFarWest,
                            n.COPHSLFarWest = l.COPHSLFarWest,
                            n.STPPFFarWest = l.STPPFFarWest,
                            n.PVGRPPFarWest = l.PVGRPPFarWest,
                            n.GenFarEast = l.GenFarEast,
                            n.COPHSLFarEast = l.COPHSLFarEast,
                            n.STPPFFarEast = l.STPPFFarEast,
                            n.PVGRPPFarEast = l.PVGRPPFarEast,
                            n.GenSouthEast = l.GenSouthEast,
                            n.COPHSLSouthEast = l.COPHSLSouthEast,
                            n.STPPFSouthEast = l.STPPFSouthEast,
                            n.PVGRPPSouthEast = l.PVGRPPSouthEast,
                            n.GenCenterEast = l.GenCenterEast,
                            n.COPHSLCenterEast = l.COPHSLCenterEast,
                            n.STPPFCenterEast = l.STPPFCenterEast,
                            n.PVGRPPCenterEast = l.PVGRPPCenterEast,
                            n.HSLSystemWide = l.HSLSystemWide
                        FROM ercot.SPP_Hourly_Actual_Forecast_Geo_New AS n
                            JOIN ercot.SPP_Hourly_Actual_Forecast_Geo AS l
                                ON  l.PostedDateTime = n.PostedDateTime
                                AND l.DeliveryDate = n.DeliveryDate
                                AND l.HourEnding = n.HourEnding
                                AND l.DSTFlag = n.DSTFlag
                        WHERE n.PostedDateTime >= @ResyncFrom
                          AND n.PostedRepeatFlag = 0
                          AND l.PostedDateTime >= @ResyncFrom
                          AND EXISTS (
                                SELECT l.RecordDate, l.API_Log_Id,
                                       l.GenSystemWide, l.COPHSLSystemWide, l.STPPFSystemWide, l.PVGRPPSystemWide, l.GenCenterWest, l.COPHSLCenterWest, l.STPPFCenterWest, l.PVGRPPCenterWest,
                                       l.GenNorthWest, l.COPHSLNorthWest, l.STPPFNorthWest, l.PVGRPPNorthWest, l.GenFarWest, l.COPHSLFarWest, l.STPPFFarWest, l.PVGRPPFarWest,
                                       l.GenFarEast, l.COPHSLFarEast, l.STPPFFarEast, l.PVGRPPFarEast, l.GenSouthEast, l.COPHSLSouthEast, l.STPPFSouthEast, l.PVGRPPSouthEast,
                                       l.GenCenterEast, l.COPHSLCenterEast, l.STPPFCenterEast, l.PVGRPPCenterEast, l.HSLSystemWide
                                EXCEPT
                                SELECT n.RecordDate, n.API_Log_Id,
                                       n.GenSystemWide, n.COPHSLSystemWide, n.STPPFSystemWide, n.PVGRPPSystemWide, n.GenCenterWest, n.COPHSLCenterWest, n.STPPFCenterWest, n.PVGRPPCenterWest,
                                       n.GenNorthWest, n.COPHSLNorthWest, n.STPPFNorthWest, n.PVGRPPNorthWest, n.GenFarWest, n.COPHSLFarWest, n.STPPFFarWest, n.PVGRPPFarWest,
                                       n.GenFarEast, n.COPHSLFarEast, n.STPPFFarEast, n.PVGRPPFarEast, n.GenSouthEast, n.COPHSLSouthEast, n.STPPFSouthEast, n.PVGRPPSouthEast,
                                       n.GenCenterEast, n.COPHSLCenterEast, n.STPPFCenterEast, n.PVGRPPCenterEast, n.HSLSystemWide
                              )
                        OPTION (RECOMPILE);

                    SET @Synced = @@ROWCOUNT;

                    INSERT INTO #EH3aComplete (TableName)
                        VALUES (N'ercot.SPP_Hourly_Actual_Forecast_Geo_New');

                    PRINT CONCAT(N'EH3a solar: every posted month reconciles (', @Built, N' month(s) built in this run); ', @Synced,
                                 N' copied row(s) of the last ', @ResyncDays, N' posted days re-synced to changed legacy values.');
                END
            ELSE
                BEGIN
                    PRINT CONCAT(N'EH3a solar: stopped at the ', @MaxMinutes, N'-minute budget before ', CONVERT(CHAR(7), @Month, 23), N'; re-run to resume.');
                END
        END
END TRY
BEGIN CATCH
    SET @Msg = CONCAT(N'EH3a solar FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET IDENTITY_INSERT ercot.SPP_Hourly_Actual_Forecast_Geo_New OFF;

    IF (APPLOCK_MODE(N'public', N'Mako.ercot.ERCOT_Forecast_Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.ercot.ERCOT_Forecast_Build', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 3. Report, grant post-check, marker on the completed _New tables, release the lock.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

DECLARE @MissingGrants NVARCHAR(MAX),
        @Msg           NVARCHAR(2048),
        @Marker        SQL_VARIANT,
        @mt            SYSNAME;

BEGIN TRY
    SELECT ps.TableName,
           SUM(ps.row_count) AS RowsNow
        FROM (
            SELECT CONCAT(OBJECT_SCHEMA_NAME(s.object_id), N'.', OBJECT_NAME(s.object_id)) AS TableName, s.row_count
                FROM sys.dm_db_partition_stats AS s
                WHERE s.index_id IN (0, 1)
                  AND s.object_id IN (
                        OBJECT_ID(N'ercot.LF_By_Model_Study_Area'), OBJECT_ID(N'ercot.LF_By_Model_Study_Area_New'), OBJECT_ID(N'ercot.LF_By_Model_Study_Area_Archive'),
                        OBJECT_ID(N'ercot.LF_By_Model_Weather_Zone'), OBJECT_ID(N'ercot.LF_By_Model_Weather_Zone_New'), OBJECT_ID(N'ercot.LF_By_Model_Weather_Zone_Archive'),
                        OBJECT_ID(N'ercot.WPP_Hourly_Actual_Forecast_Geo'), OBJECT_ID(N'ercot.WPP_Hourly_Actual_Forecast_Geo_New'), OBJECT_ID(N'ercot.WPP_Hourly_Actual_Forecast_Geo_Archive'),
                        OBJECT_ID(N'ercot.SPP_Hourly_Actual_Forecast_Geo'), OBJECT_ID(N'ercot.SPP_Hourly_Actual_Forecast_Geo_New'), OBJECT_ID(N'ercot.SPP_Hourly_Actual_Forecast_Geo_Archive')
                      )
        ) AS ps
        GROUP BY ps.TableName
        ORDER BY ps.TableName;

    IF (OBJECT_ID(N'tempdb..#ErcotGrants') IS NULL)
        BEGIN
            THROW 51732, N'EH3a part 3: #ErcotGrants is missing (the script was run in pieces).', 1;
        END

    SELECT @MissingGrants = STRING_AGG(CAST(CONCAT(g.StateDesc, N' ', g.PermissionName, N' ON ', g.SecurableName,
                                                   CASE WHEN g.ColumnName IS NOT NULL THEN CONCAT(N' (', g.ColumnName, N')') END,
                                                   N' TO ', g.Grantee) AS NVARCHAR(MAX)), N'; ')
        FROM #ErcotGrants AS g
        WHERE NOT EXISTS (
                SELECT 1
                    FROM sys.database_permissions AS p
                        JOIN sys.database_principals AS dp
                            ON dp.principal_id = p.grantee_principal_id
                    WHERE p.class = g.Class
                      AND p.major_id = CASE WHEN g.Class = 1 THEN OBJECT_ID(g.SecurableName) ELSE SCHEMA_ID(g.SecurableName) END
                      AND p.minor_id = CASE WHEN g.ColumnName IS NULL THEN 0 ELSE COLUMNPROPERTY(OBJECT_ID(g.SecurableName), g.ColumnName, 'ColumnId') END
                      AND dp.name COLLATE DATABASE_DEFAULT = g.Grantee
                      AND p.permission_name COLLATE DATABASE_DEFAULT = g.PermissionName
                      AND p.state_desc COLLATE DATABASE_DEFAULT = g.StateDesc
              );

    IF (@MissingGrants IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'EH3a GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). This script granted or revoked nothing; investigate.');
            THROW 51729, @Msg, 1;
        END

    -- Marker on each _New whose posted months all reconciled in this run.
    SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'ERCOT EH3a reconciled ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

    DECLARE MarkTables CURSOR LOCAL FAST_FORWARD FOR
        SELECT PARSENAME(c.TableName, 1)
            FROM #EH3aComplete AS c;

    OPEN MarkTables;

    FETCH NEXT FROM MarkTables INTO @mt;

    WHILE (@@FETCH_STATUS = 0)
        BEGIN
            IF (EXISTS (
                    SELECT 1
                        FROM sys.extended_properties AS ep
                        WHERE ep.class = 1
                          AND ep.major_id = OBJECT_ID(N'ercot.' + QUOTENAME(@mt))
                          AND ep.minor_id = 0
                          AND ep.name = N'DLP_ERCOT_EH3a'
                ))
                BEGIN
                    EXEC sp_updateextendedproperty @name = N'DLP_ERCOT_EH3a', @value = @Marker,
                         @level0type = N'SCHEMA', @level0name = N'ercot', @level1type = N'TABLE', @level1name = @mt;
                END
            ELSE
                BEGIN
                    EXEC sp_addextendedproperty @name = N'DLP_ERCOT_EH3a', @value = @Marker,
                         @level0type = N'SCHEMA', @level0name = N'ercot', @level1type = N'TABLE', @level1name = @mt;
                END

            FETCH NEXT FROM MarkTables INTO @mt;
        END

    CLOSE MarkTables;
    DEALLOCATE MarkTables;

    PRINT N'EH3a: run finished; grants intact. Re-run until every table prints "every posted month reconciles", then run EH3b.';
END TRY
BEGIN CATCH
    IF (CURSOR_STATUS('local', 'MarkTables') >= -1)
        BEGIN
            DEALLOCATE MarkTables;
        END

    SET @Msg = CONCAT(N'EH3a part 3 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH

IF (APPLOCK_MODE(N'public', N'Mako.ercot.ERCOT_Forecast_Build', N'Session') <> N'NoLock')
    BEGIN
        EXEC sp_releaseapplock @Resource = N'Mako.ercot.ERCOT_Forecast_Build', @LockOwner = 'Session';
    END
GO

SET NOEXEC OFF;
GO
