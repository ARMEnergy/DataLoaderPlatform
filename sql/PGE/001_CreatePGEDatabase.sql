USE [master];
GO

-- =====================================================================================
-- PGE 001 - database, [arm] schema, loader access, the row seed, tables
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first). It starts in [master], creates [PGE] if it is
--                  missing, checks its collation, then switches to [PGE].
-- WHAT IT CHANGES  * database PGE, COLLATE SQL_Latin1_General_CP1_CI_AS: Mako's collation (design
--                    P5), so Mako.DLP.merge_pge joins the seed names to the Mako lookups with no
--                    COLLATE clause (and 'Composite Temperature' matches 'COMPOSITE TEMPERATURE'
--                    case-insensitively, as the legacy lookup MERGE did);
--                  * schema [arm]; database user ARM\sqltask_svc in db_owner;
--                  * arm.PgeRow (47 rows: 16 storage + 31 supply & demand), seeded by a re-runnable
--                    MERGE from the verified catalog (design §8.1, §13a item 7; docs/apis/PGE.md
--                    §1.1, §2.1);
--                  * arm.ActualValue (mirror), arm.ForecastVersion + arm.ForecastValue (versions),
--                    their stage tables and arm.StageHold (§8.2, §8.4).
-- ORDER (§10)      Step 2: 001 -> 002 -> 003 -> 004, BEFORE the release that enables the loader.
--                  Add the database to the backup plan afterwards.
-- RE-RUNNABLE      Every object is creation-guarded; re-running never alters an existing table.
--                  The seed MERGE inserts missing rows and corrects changed ones; it never deletes.
-- REVERT           999_DropPGEObjects.sql drops the arm objects (guarded). Dropping the database
--                  itself is a DBA step, by hand.
--
-- Table rules (P5, §8): natural-key clustered PK, key columns NOT NULL, no surrogate Id.
--   IsDeleted      arm.ActualValue only: a key a complete read of its range no longer returned.
--   ModifiedAtUtc  stamped ONLY on a change (insert, value / token / placeholder change,
--                  tombstone, revive; a new forecast version). Mako.DLP.merge_pge walks it. Indexed.
--   CreatedAtUtc   set on insert, never updated.
-- Deviation (§0 P5): forecast versions are immutable and have no IsDeleted.
-- Endpoint is 'storage' or 'supplydemand'. Values are DECIMAL(19,4) (scale 1 measured + 3).
-- =====================================================================================

IF (DB_ID(N'PGE') IS NULL)
    BEGIN
        CREATE DATABASE [PGE] COLLATE SQL_Latin1_General_CP1_CI_AS;
    END
GO

-- A pre-existing PGE database with another collation would break the merge's name joins to the
-- Mako lookups. Stop rather than build on it.
IF (CONVERT(NVARCHAR(128), DATABASEPROPERTYEX(N'PGE', 'Collation')) <> N'SQL_Latin1_General_CP1_CI_AS')
    BEGIN
        RAISERROR(N'001 refused: database PGE exists with a collation other than SQL_Latin1_General_CP1_CI_AS (Mako''s). Nothing else was changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

USE [PGE];
GO

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF (SCHEMA_ID(N'arm') IS NULL)
    BEGIN
        EXEC (N'CREATE SCHEMA arm AUTHORIZATION dbo');
    END
GO

IF (DATABASE_PRINCIPAL_ID(N'ARM\sqltask_svc') IS NULL)
    BEGIN
        CREATE USER [ARM\sqltask_svc] FOR LOGIN [ARM\sqltask_svc];
    END
GO

IF (ISNULL(IS_ROLEMEMBER(N'db_owner', N'ARM\sqltask_svc'), 0) = 0)
    BEGIN
        ALTER ROLE [db_owner] ADD MEMBER [ARM\sqltask_svc];
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.PgeRow - the 47 archive rows by position (§8.1). Label is the VENDOR's (row 12's
-- "Pipeline Balancing Injection" under Withdrawal is its own mislabel); MakoGroup /
-- MakoOperation are the stored Mako names (VARCHAR(150), the lookups' own type):
--   S&D row 4 -> Temperature / COMPOSITE TEMPERATURE, row 31 -> TOTAL / TOTAL CUSTOMER IMBALANCE,
--   storage row 12 -> Withdrawal / Pipeline Balancing Injection (35),
--   storage row 16 -> Inventory / PG&E Total Gas in Storage (34; Balancing Gas until 2026-09-13
--   in the legacy, PG4), rows 14/15 -> Inventory / ids 108/107.
-- ActualPlaceholderRule: StorageWorking (row 14), StorageTotal (row 16), None. A whole-column
-- placeholder (every storage row but Base 0; every S&D row 0) is the row builder's rule (§5.4).
-- ForecastZeroIsPlaceholder: storage rows 13, 14, 16 (Imbalance, Working, Total; §13a item 9).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.PgeRow', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.PgeRow
        (
            Endpoint                  VARCHAR(12)   NOT NULL,
            RowOrdinal                TINYINT       NOT NULL,
            Section                   VARCHAR(20)   NOT NULL,
            Label                     NVARCHAR(80)  NOT NULL,
            Unit                      VARCHAR(8)    NOT NULL,   -- MMcf/d, MMcf, degF
            AllowsDecimal             BIT           NOT NULL,
            AllowsNA                  BIT           NOT NULL,
            ActualPlaceholderRule     VARCHAR(16)   NOT NULL,
            ForecastZeroIsPlaceholder BIT           NOT NULL,
            MakoGroup                 VARCHAR(150)  NULL,
            MakoOperation             VARCHAR(150)  NULL,
            Note                      NVARCHAR(200) NULL,
            ModifiedAtUtc             DATETIME2(3)  NOT NULL CONSTRAINT DF_PgeRow_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc              DATETIME2(3)  NOT NULL CONSTRAINT DF_PgeRow_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_PgeRow PRIMARY KEY CLUSTERED (Endpoint, RowOrdinal),
            CONSTRAINT CK_PgeRow_Endpoint CHECK (Endpoint IN ('storage', 'supplydemand')),
            CONSTRAINT CK_PgeRow_ActualPlaceholderRule CHECK (ActualPlaceholderRule IN ('None', 'StorageWorking', 'StorageTotal'))
        );
    END
GO

SET NOCOUNT ON;

MERGE INTO arm.PgeRow AS d
USING (
    VALUES
        ('storage',       1, 'Injection',     N'PG&E Core and Market Center',  'MMcf/d', 0, 0, 'None',           0, 'Injection',     'PG&E Core and Market Center',  NULL),
        ('storage',       2, 'Injection',     N'Wild Goose',                   'MMcf/d', 0, 0, 'None',           0, 'Injection',     'Wild Goose',                   NULL),
        ('storage',       3, 'Injection',     N'Lodi',                         'MMcf/d', 0, 0, 'None',           0, 'Injection',     'Lodi',                         NULL),
        ('storage',       4, 'Injection',     N'Gill Ranch',                   'MMcf/d', 0, 0, 'None',           0, 'Injection',     'Gill Ranch',                   NULL),
        ('storage',       5, 'Injection',     N'Central Valley',               'MMcf/d', 0, 0, 'None',           0, 'Injection',     'Central Valley',               NULL),
        ('storage',       6, 'Injection',     N'Pipeline Balancing Injection', 'MMcf/d', 0, 0, 'None',           0, 'Injection',     'Pipeline Balancing Injection', NULL),
        ('storage',       7, 'Withdrawal',    N'PG&E Core and Market Center',  'MMcf/d', 0, 0, 'None',           0, 'Withdrawal',    'PG&E Core and Market Center',  NULL),
        ('storage',       8, 'Withdrawal',    N'Wild Goose',                   'MMcf/d', 0, 0, 'None',           0, 'Withdrawal',    'Wild Goose',                   NULL),
        ('storage',       9, 'Withdrawal',    N'Lodi',                         'MMcf/d', 0, 0, 'None',           0, 'Withdrawal',    'Lodi',                         NULL),
        ('storage',      10, 'Withdrawal',    N'Gill Ranch',                   'MMcf/d', 0, 0, 'None',           0, 'Withdrawal',    'Gill Ranch',                   NULL),
        ('storage',      11, 'Withdrawal',    N'Central Valley',               'MMcf/d', 0, 0, 'None',           0, 'Withdrawal',    'Central Valley',               NULL),
        ('storage',      12, 'Withdrawal',    N'Pipeline Balancing Injection', 'MMcf/d', 0, 0, 'None',           0, 'Withdrawal',    'Pipeline Balancing Injection',
                                                                                                                                     N'Vendor label bug: the HTML page calls it Pipeline Balancing Withdrawal (API 1.1)'),
        ('storage',      13, 'Balancing Gas', N'Imbalance Gas in Storage',     'MMcf',   0, 0, 'None',           1, 'Balancing Gas', 'Imbalance Gas in Storage',     N'Forecast 0 = not forecast (placeholder, design 5.4)'),
        ('storage',      14, 'Inventory',     N'PG&E Working Gas in Storage',  'MMcf',   0, 0, 'StorageWorking', 1, 'Inventory',     'PG&E Working Gas in Storage',  N'Held working gas under Balancing Gas / Total until 2026-09-13 in the legacy (PG4)'),
        ('storage',      15, 'Inventory',     N'PG&E Base Gas in Storage',     'MMcf',   0, 1, 'None',           0, 'Inventory',     'PG&E Base Gas in Storage',     N'N/A for gas days <= 2026-08-24'),
        ('storage',      16, 'Inventory',     N'PG&E Total Gas in Storage',    'MMcf',   0, 1, 'StorageTotal',   1, 'Inventory',     'PG&E Total Gas in Storage',    N'= Working + Base; N/A for gas days <= 2026-08-24; Balancing Gas group in the legacy until 2026-09-13'),
        ('supplydemand',  1, 'Inventory',     N'Beginning Inventory',          'MMcf',   0, 0, 'None',           0, 'Inventory',     'Beginning Inventory',          NULL),
        ('supplydemand',  2, 'Inventory',     N'Ending Inventory',             'MMcf',   0, 0, 'None',           0, 'Inventory',     'Ending Inventory',             NULL),
        ('supplydemand',  3, 'Inventory',     N'Inventory Change',             'MMcf',   0, 0, 'None',           0, 'Inventory',     'Inventory Change',             N'No JSON field (design 13a item 2)'),
        ('supplydemand',  4, 'Temperature',   N'Composite Temperature',        'degF',   1, 0, 'None',           0, 'Temperature',   'COMPOSITE TEMPERATURE',        N'Stored in Mako upper-case'),
        ('supplydemand',  5, 'Demand',        N'On System Demand',             'MMcf/d', 0, 0, 'None',           0, 'Demand',        'On System Demand',             NULL),
        ('supplydemand',  6, 'Demand',        N'SoCal Gas (KRS)',              'MMcf/d', 0, 0, 'None',           0, 'Demand',        'SoCal Gas (KRS)',              NULL),
        ('supplydemand',  7, 'Demand',        N'Southwest Gas',                'MMcf/d', 0, 0, 'None',           0, 'Demand',        'Southwest Gas',                NULL),
        ('supplydemand',  8, 'Demand',        N'Kern River GT - HDL',          'MMcf/d', 0, 0, 'None',           0, 'Demand',        'Kern River GT - HDL',          NULL),
        ('supplydemand',  9, 'Demand',        N'Transmission Shrinkage',       'MMcf/d', 0, 0, 'None',           0, 'Demand',        'Transmission Shrinkage',       NULL),
        ('supplydemand', 10, 'Demand',        N'PG&E Storage',                 'MMcf/d', 0, 0, 'None',           0, 'Demand',        'PG&E Storage',                 NULL),
        ('supplydemand', 11, 'Demand',        N'Wild Goose Storage',           'MMcf/d', 0, 0, 'None',           0, 'Demand',        'Wild Goose Storage',           NULL),
        ('supplydemand', 12, 'Demand',        N'Central Valley Storage',       'MMcf/d', 0, 0, 'None',           0, 'Demand',        'Central Valley Storage',       NULL),
        ('supplydemand', 13, 'Demand',        N'Lodi Storage',                 'MMcf/d', 0, 0, 'None',           0, 'Demand',        'Lodi Storage',                 NULL),
        ('supplydemand', 14, 'Demand',        N'Gill Ranch Storage',           'MMcf/d', 0, 0, 'None',           0, 'Demand',        'Gill Ranch Storage',           NULL),
        ('supplydemand', 15, 'Demand',        N'TOTAL SYSTEM DEMAND',          'MMcf/d', 0, 0, 'None',           0, 'Demand',        'TOTAL SYSTEM DEMAND',          NULL),
        ('supplydemand', 16, 'Supply',        N'Gas Transmission Northwest',   'MMcf/d', 0, 0, 'None',           0, 'Supply',        'Gas Transmission Northwest',   NULL),
        ('supplydemand', 17, 'Supply',        N'Ruby',                         'MMcf/d', 0, 0, 'None',           0, 'Supply',        'Ruby',                         NULL),
        ('supplydemand', 18, 'Supply',        N'California Production',        'MMcf/d', 0, 0, 'None',           0, 'Supply',        'California Production',        NULL),
        ('supplydemand', 19, 'Supply',        N'SoCal Gas (KRS)',              'MMcf/d', 0, 0, 'None',           0, 'Supply',        'SoCal Gas (KRS)',              N'Typically -0'),
        ('supplydemand', 20, 'Supply',        N'Kern River GT - HDL',          'MMcf/d', 0, 0, 'None',           0, 'Supply',        'Kern River GT - HDL',          N'Typically -0'),
        ('supplydemand', 21, 'Supply',        N'Kern River GT Daggett',        'MMcf/d', 0, 0, 'None',           0, 'Supply',        'Kern River GT Daggett',        NULL),
        ('supplydemand', 22, 'Supply',        N'Southern Trails',              'MMcf/d', 0, 0, 'None',           0, 'Supply',        'Southern Trails',              NULL),
        ('supplydemand', 23, 'Supply',        N'El Paso Natural Gas',          'MMcf/d', 0, 0, 'None',           0, 'Supply',        'El Paso Natural Gas',          NULL),
        ('supplydemand', 24, 'Supply',        N'Transwestern',                 'MMcf/d', 0, 0, 'None',           0, 'Supply',        'Transwestern',                 NULL),
        ('supplydemand', 25, 'Supply',        N'PG&E Storage',                 'MMcf/d', 0, 0, 'None',           0, 'Supply',        'PG&E Storage',                 NULL),
        ('supplydemand', 26, 'Supply',        N'Wild Goose Storage',           'MMcf/d', 0, 0, 'None',           0, 'Supply',        'Wild Goose Storage',           NULL),
        ('supplydemand', 27, 'Supply',        N'Central Valley Storage',       'MMcf/d', 0, 0, 'None',           0, 'Supply',        'Central Valley Storage',       NULL),
        ('supplydemand', 28, 'Supply',        N'Lodi Storage',                 'MMcf/d', 0, 0, 'None',           0, 'Supply',        'Lodi Storage',                 NULL),
        ('supplydemand', 29, 'Supply',        N'Gill Ranch Storage',           'MMcf/d', 0, 0, 'None',           0, 'Supply',        'Gill Ranch Storage',           NULL),
        ('supplydemand', 30, 'Supply',        N'TOTAL SYSTEM SUPPLY',          'MMcf/d', 0, 0, 'None',           0, 'Supply',        'TOTAL SYSTEM SUPPLY',          NULL),
        ('supplydemand', 31, 'Total',         N'TOTAL CUSTOMER IMBALANCE',     'MMcf/d', 0, 0, 'None',           0, 'TOTAL',         'TOTAL CUSTOMER IMBALANCE',     N'Group stored as TOTAL in Mako')
) AS s (Endpoint, RowOrdinal, Section, Label, Unit, AllowsDecimal, AllowsNA, ActualPlaceholderRule, ForecastZeroIsPlaceholder,
        MakoGroup, MakoOperation, Note)
    ON  d.Endpoint = s.Endpoint
    AND d.RowOrdinal = s.RowOrdinal
WHEN MATCHED AND EXISTS (
        SELECT s.Section COLLATE Latin1_General_BIN2, s.Label COLLATE Latin1_General_BIN2, s.Unit COLLATE Latin1_General_BIN2,
               CAST(s.AllowsDecimal AS BIT), CAST(s.AllowsNA AS BIT), s.ActualPlaceholderRule COLLATE Latin1_General_BIN2,
               CAST(s.ForecastZeroIsPlaceholder AS BIT), s.MakoGroup COLLATE Latin1_General_BIN2, s.MakoOperation COLLATE Latin1_General_BIN2,
               s.Note COLLATE Latin1_General_BIN2
        EXCEPT
        SELECT d.Section, d.Label, d.Unit, d.AllowsDecimal, d.AllowsNA, d.ActualPlaceholderRule, d.ForecastZeroIsPlaceholder,
               d.MakoGroup, d.MakoOperation, d.Note
    ) THEN
    UPDATE SET
        d.Section = s.Section,
        d.Label = s.Label,
        d.Unit = s.Unit,
        d.AllowsDecimal = s.AllowsDecimal,
        d.AllowsNA = s.AllowsNA,
        d.ActualPlaceholderRule = s.ActualPlaceholderRule,
        d.ForecastZeroIsPlaceholder = s.ForecastZeroIsPlaceholder,
        d.MakoGroup = s.MakoGroup,
        d.MakoOperation = s.MakoOperation,
        d.Note = s.Note,
        d.ModifiedAtUtc = SYSUTCDATETIME()
WHEN NOT MATCHED BY TARGET THEN
    INSERT (Endpoint, RowOrdinal, Section, Label, Unit, AllowsDecimal, AllowsNA, ActualPlaceholderRule, ForecastZeroIsPlaceholder,
            MakoGroup, MakoOperation, Note)
    VALUES (s.Endpoint, s.RowOrdinal, s.Section, s.Label, s.Unit, s.AllowsDecimal, s.AllowsNA, s.ActualPlaceholderRule, s.ForecastZeroIsPlaceholder,
            s.MakoGroup, s.MakoOperation, s.Note);
GO

-- -------------------------------------------------------------------------------------
-- arm.ActualValue - actuals mirror (§8.2): per (endpoint, gas day, row) the archive's CURRENT
-- value. RawToken keeps the published text ('1,309', '40038', '-0', 'N/A'); Value is NULL only for
-- N/A. IsPlaceholder = the row builder's "not yet published" flag (§5.4): stored as published,
-- never sent to Mako, cleared when a later read brings the real value. ~205k rows after the fill.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.ActualValue', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ActualValue
        (
            Endpoint      VARCHAR(12)   NOT NULL,
            GasDay        DATE          NOT NULL,
            RowOrdinal    TINYINT       NOT NULL,
            Value         DECIMAL(19,4) NULL,
            RawToken      VARCHAR(16)   NOT NULL,
            IsPlaceholder BIT           NOT NULL,
            IsDeleted     BIT           NOT NULL CONSTRAINT DF_ActualValue_IsDeleted DEFAULT (0),
            ModifiedAtUtc DATETIME2(3)  NOT NULL CONSTRAINT DF_ActualValue_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_ActualValue_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ActualValue PRIMARY KEY CLUSTERED (Endpoint, GasDay, RowOrdinal),
            CONSTRAINT CK_ActualValue_Endpoint CHECK (Endpoint IN ('storage', 'supplydemand'))
        )
        WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ActualValue')
              AND name = N'IX_ActualValue_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ActualValue_ModifiedAtUtc
            ON arm.ActualValue (ModifiedAtUtc)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.ForecastVersion - one row per DISTINCT forecast version of (endpoint, issue day): a new row
-- only when the content hash differs from the issue day's latest version (§7.4). ValueSource
-- 'A' archive, 'J' JSON. PlanNum / PlanTimestamp* are NULL in archive mode; the JSON tags a version
-- with its posting identity only (PG12, pending owner confirmation - the columns exist either way).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.ForecastVersion', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ForecastVersion
        (
            Endpoint          VARCHAR(12)       NOT NULL,
            IssueDate         DATE              NOT NULL,
            VersionSeq        SMALLINT          NOT NULL,
            ContentHash       BINARY(32)        NOT NULL,
            FirstSeenAt       DATETIMEOFFSET(0) NOT NULL,   -- Central; the Mako VintageAt
            LastSeenAt        DATETIMEOFFSET(0) NOT NULL,
            SeenCount         INT               NOT NULL,
            Horizon           DATE              NOT NULL,   -- the last gas day the read returned
            ValueSource       CHAR(1)           NOT NULL,
            PlanNum           VARCHAR(4)        NULL,
            PlanTimestamp     DATETIMEOFFSET(0) NULL,
            PlanTimestampText VARCHAR(32)       NULL,
            ModifiedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_ForecastVersion_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_ForecastVersion_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ForecastVersion PRIMARY KEY CLUSTERED (Endpoint, IssueDate, VersionSeq),
            CONSTRAINT CK_ForecastVersion_Endpoint CHECK (Endpoint IN ('storage', 'supplydemand')),
            CONSTRAINT CK_ForecastVersion_ValueSource CHECK (ValueSource IN ('A', 'J')),
            CONSTRAINT CK_ForecastVersion_VersionSeq CHECK (VersionSeq >= 1)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ForecastVersion')
              AND name = N'IX_ForecastVersion_IssueDate_FirstSeenAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ForecastVersion_IssueDate_FirstSeenAt
            ON arm.ForecastVersion (IssueDate, FirstSeenAt);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ForecastVersion')
              AND name = N'IX_ForecastVersion_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ForecastVersion_ModifiedAtUtc
            ON arm.ForecastVersion (ModifiedAtUtc);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.ForecastValue - 64 (storage) or 124 (S&D) rows per version: the 4 gas days IssueDate ..
-- IssueDate + 3 x the endpoint's rows, as published (placeholder zeros included and flagged).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.ForecastValue', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ForecastValue
        (
            Endpoint      VARCHAR(12)   NOT NULL,
            IssueDate     DATE          NOT NULL,
            VersionSeq    SMALLINT      NOT NULL,
            GasDay        DATE          NOT NULL,
            RowOrdinal    TINYINT       NOT NULL,
            Value         DECIMAL(19,4) NULL,
            RawToken      VARCHAR(16)   NOT NULL,
            IsPlaceholder BIT           NOT NULL,
            ModifiedAtUtc DATETIME2(3)  NOT NULL CONSTRAINT DF_ForecastValue_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_ForecastValue_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ForecastValue PRIMARY KEY CLUSTERED (Endpoint, IssueDate, VersionSeq, GasDay, RowOrdinal),
            CONSTRAINT FK_ForecastValue_ForecastVersion FOREIGN KEY (Endpoint, IssueDate, VersionSeq)
                REFERENCES arm.ForecastVersion (Endpoint, IssueDate, VersionSeq)
        )
        WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ForecastValue')
              AND name = N'IX_ForecastValue_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ForecastValue_ModifiedAtUtc
            ON arm.ForecastValue (ModifiedAtUtc)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

-- -------------------------------------------------------------------------------------
-- Stage tables (P1): LoadToken + the TVP columns of 002, in the same order, + StagedAt.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.ActualValue_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ActualValue_Stage
        (
            LoadToken     UNIQUEIDENTIFIER NOT NULL,
            Endpoint      VARCHAR(12)      NOT NULL,
            GasDay        DATE             NOT NULL,
            RowOrdinal    TINYINT          NOT NULL,
            Value         DECIMAL(19,4)    NULL,
            RawToken      VARCHAR(16)      NOT NULL,
            IsPlaceholder BIT              NOT NULL,
            StagedAt      DATETIME2(3)     NOT NULL CONSTRAINT DF_ActualValue_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ActualValue_Stage PRIMARY KEY CLUSTERED (LoadToken, Endpoint, GasDay, RowOrdinal)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ActualValue_Stage')
              AND name = N'IX_ActualValue_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ActualValue_Stage_StagedAt
            ON arm.ActualValue_Stage (StagedAt);
    END
GO

IF (OBJECT_ID(N'arm.ForecastValue_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ForecastValue_Stage
        (
            LoadToken     UNIQUEIDENTIFIER NOT NULL,
            Endpoint      VARCHAR(12)      NOT NULL,
            IssueDate     DATE             NOT NULL,
            GasDay        DATE             NOT NULL,
            RowOrdinal    TINYINT          NOT NULL,
            Value         DECIMAL(19,4)    NULL,
            RawToken      VARCHAR(16)      NOT NULL,
            IsPlaceholder BIT              NOT NULL,
            StagedAt      DATETIME2(3)     NOT NULL CONSTRAINT DF_ForecastValue_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ForecastValue_Stage PRIMARY KEY CLUSTERED (LoadToken, Endpoint, IssueDate, GasDay, RowOrdinal)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ForecastValue_Stage')
              AND name = N'IX_ForecastValue_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ForecastValue_Stage_StagedAt
            ON arm.ForecastValue_Stage (StagedAt);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.StageHold - one row per shrink-guard trip (51603) of the actuals apply; the loader keeps
-- that token's stage rows for diagnosis.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.StageHold', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.StageHold
        (
            LoadToken         UNIQUEIDENTIFIER NOT NULL,
            TableName         SYSNAME          NOT NULL,
            Scope             NVARCHAR(400)    NOT NULL,
            LiveRows          INT              NOT NULL,
            StagedRows        INT              NOT NULL,
            DeleteRows        INT              NOT NULL,
            MaxDeleteFraction DECIMAL(9,6)     NOT NULL,
            HeldAtUtc         DATETIME2(3)     NOT NULL CONSTRAINT DF_StageHold_HeldAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_StageHold PRIMARY KEY CLUSTERED (LoadToken)
        );
    END
GO

SET NOEXEC OFF;
GO
