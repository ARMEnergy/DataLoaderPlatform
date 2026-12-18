USE [master];
GO

-- =====================================================================================
-- Eurostat 001 - database, [arm] schema, loader access, fact / stage / label / release tables
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first). It starts in [master], creates [Eurostat] if it
--                  is missing, checks its collation, then switches to [Eurostat].
-- WHAT IT CHANGES  * database Eurostat, COLLATE SQL_Latin1_General_CP1_CI_AS: Mako's collation
--                    (design P5, §13a item 1), so Mako.DLP.merge_eurostat and the patched
--                    legacy procs compare strings across the two databases with no COLLATE;
--                  * schema [arm]; database user ARM\sqltask_svc in db_owner (it runs every
--                    DataLoaderPlatform loader and Mako.DLP.merge_eurostat reads arm through it);
--                  * the five fact tables, named by dataset code (E7), and their _Stage tables;
--                  * arm.DimensionCode, arm.StatusLabel, arm.Dataset, arm.DatasetRelease
--                    (design §8.2) and arm.StageHold (withdrawal-guard trips, §7.5).
-- ORDER (§10)      Step 2: 001 -> 002 -> 003 -> 004, BEFORE the release that puts Eurostat in
--                  Platform:EnabledLoaders. Add the database to the backup plan afterwards.
-- RE-RUNNABLE      Every object is creation-guarded; re-running never alters an existing table.
--                  A shape change needs its own hotfix (a TVP change also needs the procs that
--                  use the type dropped first).
-- REVERT           999_DropEurostatObjects.sql drops the arm objects (guarded). Dropping the
--                  database itself is a DBA step, by hand.
--
-- Fact table rules (design §8, P5):
--   * clustered PK on the natural key = every dimension code + Period, in CUBE ORDER (the
--     order JSON-stat emits, so the stage appends and the apply merge-joins in key order);
--     key columns NOT NULL; no surrogate Id (Mako keeps its own);
--   * codes VARCHAR(20) (longest measured 11, ASI_NME_OTH); Period DATE, first of the month;
--     ObsValue DECIMAL(19,6) NULL (NULL = a status-only cell, U2); ObsFlag VARCHAR(10);
--     ConfStatus VARCHAR(4);
--   * loader columns, never in the TVP:
--       ReleaseUpdatedAt  UPDATE_DATA (Central) of the release that last changed the row
--       WithdrawnReason   Cell | Period | Code while tombstoned, else NULL (§7.5)
--       IsDeleted         tombstone; values are kept; the Mako merge turns it into a DELETE
--       ModifiedAtUtc     stamped ONLY on insert, change, tombstone, revive or label touch;
--                         indexed - the merge's composite cursor range-scans it, and the
--                         clustered key rides in the index (P6a)
--       CreatedAtUtc      set on insert, never updated.
--
-- Design: docs/design/Eurostat.md §0, §7.4, §7.5, §8. Vendor facts: docs/apis/Eurostat.md §9, §10.
-- =====================================================================================

IF (DB_ID(N'Eurostat') IS NULL)
    BEGIN
        CREATE DATABASE [Eurostat] COLLATE SQL_Latin1_General_CP1_CI_AS;
    END
GO

-- A pre-existing Eurostat database with another collation would make every cross-database
-- comparison in Mako.DLP.merge_eurostat fail. Stop rather than build on it.
IF (CONVERT(NVARCHAR(128), DATABASEPROPERTYEX(N'Eurostat', 'Collation')) <> N'SQL_Latin1_General_CP1_CI_AS')
    BEGIN
        RAISERROR(N'001 refused: database Eurostat exists with a collation other than SQL_Latin1_General_CP1_CI_AS (Mako''s). Nothing else was changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

USE [Eurostat];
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

-- =====================================================================================
-- Fact tables (design §8.1). Row counts are API §10.6 (values + status-only).
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.nrg_cb_gasm   Supply, transformation and consumption of gas (legacy #37)
-- Cube order: freq, nrg_bal, siec, unit, geo, time. 130,492 + 624 rows.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.nrg_cb_gasm', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.nrg_cb_gasm
        (
            Freq             VARCHAR(20)       NOT NULL,
            NrgBal           VARCHAR(20)       NOT NULL,
            Siec             VARCHAR(20)       NOT NULL,
            Unit             VARCHAR(20)       NOT NULL,
            Geo              VARCHAR(20)       NOT NULL,
            Period           DATE              NOT NULL,
            ObsValue         DECIMAL(19,6)     NULL,
            ObsFlag          VARCHAR(10)       NULL,
            ConfStatus       VARCHAR(4)        NULL,
            ReleaseUpdatedAt DATETIMEOFFSET(0) NOT NULL,
            WithdrawnReason  VARCHAR(6)        NULL,
            IsDeleted        BIT               NOT NULL CONSTRAINT DF_nrg_cb_gasm_IsDeleted DEFAULT (0),
            ModifiedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_nrg_cb_gasm_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_nrg_cb_gasm_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_nrg_cb_gasm PRIMARY KEY CLUSTERED (Freq, NrgBal, Siec, Unit, Geo, Period),
            CONSTRAINT CK_nrg_cb_gasm_Period CHECK (DATEPART(DAY, Period) = 1),
            CONSTRAINT CK_nrg_cb_gasm_Withdrawn CHECK (
                   (IsDeleted = 0 AND WithdrawnReason IS NULL)
                OR (IsDeleted = 1 AND WithdrawnReason IN ('Cell', 'Period', 'Code')))
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.nrg_cb_gasm')
              AND name = N'IX_nrg_cb_gasm_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_nrg_cb_gasm_ModifiedAtUtc
            ON arm.nrg_cb_gasm (ModifiedAtUtc);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.nrg_ti_gasm   Imports of natural gas by partner country (legacy #38)
-- Cube order: freq, siec, partner, unit, geo, time. 2,652,971 + 5,862 rows. PAGE.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.nrg_ti_gasm', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.nrg_ti_gasm
        (
            Freq             VARCHAR(20)       NOT NULL,
            Siec             VARCHAR(20)       NOT NULL,
            Partner          VARCHAR(20)       NOT NULL,
            Unit             VARCHAR(20)       NOT NULL,
            Geo              VARCHAR(20)       NOT NULL,
            Period           DATE              NOT NULL,
            ObsValue         DECIMAL(19,6)     NULL,
            ObsFlag          VARCHAR(10)       NULL,
            ConfStatus       VARCHAR(4)        NULL,
            ReleaseUpdatedAt DATETIMEOFFSET(0) NOT NULL,
            WithdrawnReason  VARCHAR(6)        NULL,
            IsDeleted        BIT               NOT NULL CONSTRAINT DF_nrg_ti_gasm_IsDeleted DEFAULT (0),
            ModifiedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_nrg_ti_gasm_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_nrg_ti_gasm_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_nrg_ti_gasm PRIMARY KEY CLUSTERED (Freq, Siec, Partner, Unit, Geo, Period),
            CONSTRAINT CK_nrg_ti_gasm_Period CHECK (DATEPART(DAY, Period) = 1),
            CONSTRAINT CK_nrg_ti_gasm_Withdrawn CHECK (
                   (IsDeleted = 0 AND WithdrawnReason IS NULL)
                OR (IsDeleted = 1 AND WithdrawnReason IN ('Cell', 'Period', 'Code')))
        )
        WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.nrg_ti_gasm')
              AND name = N'IX_nrg_ti_gasm_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_nrg_ti_gasm_ModifiedAtUtc
            ON arm.nrg_ti_gasm (ModifiedAtUtc)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.nrg_te_gasm   Exports of natural gas by partner country (legacy #41)
-- Cube order: freq, siec, partner, unit, geo, time. 2,465,343 + 5,944 rows. PAGE.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.nrg_te_gasm', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.nrg_te_gasm
        (
            Freq             VARCHAR(20)       NOT NULL,
            Siec             VARCHAR(20)       NOT NULL,
            Partner          VARCHAR(20)       NOT NULL,
            Unit             VARCHAR(20)       NOT NULL,
            Geo              VARCHAR(20)       NOT NULL,
            Period           DATE              NOT NULL,
            ObsValue         DECIMAL(19,6)     NULL,
            ObsFlag          VARCHAR(10)       NULL,
            ConfStatus       VARCHAR(4)        NULL,
            ReleaseUpdatedAt DATETIMEOFFSET(0) NOT NULL,
            WithdrawnReason  VARCHAR(6)        NULL,
            IsDeleted        BIT               NOT NULL CONSTRAINT DF_nrg_te_gasm_IsDeleted DEFAULT (0),
            ModifiedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_nrg_te_gasm_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_nrg_te_gasm_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_nrg_te_gasm PRIMARY KEY CLUSTERED (Freq, Siec, Partner, Unit, Geo, Period),
            CONSTRAINT CK_nrg_te_gasm_Period CHECK (DATEPART(DAY, Period) = 1),
            CONSTRAINT CK_nrg_te_gasm_Withdrawn CHECK (
                   (IsDeleted = 0 AND WithdrawnReason IS NULL)
                OR (IsDeleted = 1 AND WithdrawnReason IN ('Cell', 'Period', 'Code')))
        )
        WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.nrg_te_gasm')
              AND name = N'IX_nrg_te_gasm_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_nrg_te_gasm_ModifiedAtUtc
            ON arm.nrg_te_gasm (ModifiedAtUtc)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.nrg_cb_pem   Net electricity generation by type of fuel (legacy #40)
-- Cube order: freq, siec, unit, geo, time. 213,137 + 290 rows.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.nrg_cb_pem', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.nrg_cb_pem
        (
            Freq             VARCHAR(20)       NOT NULL,
            Siec             VARCHAR(20)       NOT NULL,
            Unit             VARCHAR(20)       NOT NULL,
            Geo              VARCHAR(20)       NOT NULL,
            Period           DATE              NOT NULL,
            ObsValue         DECIMAL(19,6)     NULL,
            ObsFlag          VARCHAR(10)       NULL,
            ConfStatus       VARCHAR(4)        NULL,
            ReleaseUpdatedAt DATETIMEOFFSET(0) NOT NULL,
            WithdrawnReason  VARCHAR(6)        NULL,
            IsDeleted        BIT               NOT NULL CONSTRAINT DF_nrg_cb_pem_IsDeleted DEFAULT (0),
            ModifiedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_nrg_cb_pem_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_nrg_cb_pem_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_nrg_cb_pem PRIMARY KEY CLUSTERED (Freq, Siec, Unit, Geo, Period),
            CONSTRAINT CK_nrg_cb_pem_Period CHECK (DATEPART(DAY, Period) = 1),
            CONSTRAINT CK_nrg_cb_pem_Withdrawn CHECK (
                   (IsDeleted = 0 AND WithdrawnReason IS NULL)
                OR (IsDeleted = 1 AND WithdrawnReason IN ('Cell', 'Period', 'Code')))
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.nrg_cb_pem')
              AND name = N'IX_nrg_cb_pem_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_nrg_cb_pem_ModifiedAtUtc
            ON arm.nrg_cb_pem (ModifiedAtUtc);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.nrg_chdd_m   Cooling and heating degree days by country (legacy #39)
-- Cube order: freq, unit, indic_nrg, geo, time. 34,224 rows (dense), rolling 46 years.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.nrg_chdd_m', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.nrg_chdd_m
        (
            Freq             VARCHAR(20)       NOT NULL,
            Unit             VARCHAR(20)       NOT NULL,
            IndicNrg         VARCHAR(20)       NOT NULL,
            Geo              VARCHAR(20)       NOT NULL,
            Period           DATE              NOT NULL,
            ObsValue         DECIMAL(19,6)     NULL,
            ObsFlag          VARCHAR(10)       NULL,
            ConfStatus       VARCHAR(4)        NULL,
            ReleaseUpdatedAt DATETIMEOFFSET(0) NOT NULL,
            WithdrawnReason  VARCHAR(6)        NULL,
            IsDeleted        BIT               NOT NULL CONSTRAINT DF_nrg_chdd_m_IsDeleted DEFAULT (0),
            ModifiedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_nrg_chdd_m_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_nrg_chdd_m_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_nrg_chdd_m PRIMARY KEY CLUSTERED (Freq, Unit, IndicNrg, Geo, Period),
            CONSTRAINT CK_nrg_chdd_m_Period CHECK (DATEPART(DAY, Period) = 1),
            CONSTRAINT CK_nrg_chdd_m_Withdrawn CHECK (
                   (IsDeleted = 0 AND WithdrawnReason IS NULL)
                OR (IsDeleted = 1 AND WithdrawnReason IN ('Cell', 'Period', 'Code')))
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.nrg_chdd_m')
              AND name = N'IX_nrg_chdd_m_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_nrg_chdd_m_ModifiedAtUtc
            ON arm.nrg_chdd_m (ModifiedAtUtc);
    END
GO

-- =====================================================================================
-- Stage tables (P1). One unit streams one release here under its own LoadToken, in batches
-- of StageBatchRows; nothing reaches the fact table until arm.usp_Apply_<ds> runs once for
-- the whole token. Columns = the TVP columns of 002, in the same order. The PK repeats the
-- natural key under the token, so a duplicate cell fails the stage call. arm.usp_Stage_<ds>
-- sweeps tokens older than StaleStageHours (24 h) via StagedAt.
-- =====================================================================================
IF (OBJECT_ID(N'arm.nrg_cb_gasm_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.nrg_cb_gasm_Stage
        (
            LoadToken  UNIQUEIDENTIFIER NOT NULL,
            Freq       VARCHAR(20)      NOT NULL,
            NrgBal     VARCHAR(20)      NOT NULL,
            Siec       VARCHAR(20)      NOT NULL,
            Unit       VARCHAR(20)      NOT NULL,
            Geo        VARCHAR(20)      NOT NULL,
            Period     DATE             NOT NULL,
            ObsValue   DECIMAL(19,6)    NULL,
            ObsFlag    VARCHAR(10)      NULL,
            ConfStatus VARCHAR(4)       NULL,
            StagedAt   DATETIME2(3)     NOT NULL CONSTRAINT DF_nrg_cb_gasm_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_nrg_cb_gasm_Stage PRIMARY KEY CLUSTERED (LoadToken, Freq, NrgBal, Siec, Unit, Geo, Period),
            CONSTRAINT CK_nrg_cb_gasm_Stage_Period CHECK (DATEPART(DAY, Period) = 1)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.nrg_cb_gasm_Stage')
              AND name = N'IX_nrg_cb_gasm_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_nrg_cb_gasm_Stage_StagedAt
            ON arm.nrg_cb_gasm_Stage (StagedAt);
    END
GO

IF (OBJECT_ID(N'arm.nrg_ti_gasm_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.nrg_ti_gasm_Stage
        (
            LoadToken  UNIQUEIDENTIFIER NOT NULL,
            Freq       VARCHAR(20)      NOT NULL,
            Siec       VARCHAR(20)      NOT NULL,
            Partner    VARCHAR(20)      NOT NULL,
            Unit       VARCHAR(20)      NOT NULL,
            Geo        VARCHAR(20)      NOT NULL,
            Period     DATE             NOT NULL,
            ObsValue   DECIMAL(19,6)    NULL,
            ObsFlag    VARCHAR(10)      NULL,
            ConfStatus VARCHAR(4)       NULL,
            StagedAt   DATETIME2(3)     NOT NULL CONSTRAINT DF_nrg_ti_gasm_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_nrg_ti_gasm_Stage PRIMARY KEY CLUSTERED (LoadToken, Freq, Siec, Partner, Unit, Geo, Period),
            CONSTRAINT CK_nrg_ti_gasm_Stage_Period CHECK (DATEPART(DAY, Period) = 1)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.nrg_ti_gasm_Stage')
              AND name = N'IX_nrg_ti_gasm_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_nrg_ti_gasm_Stage_StagedAt
            ON arm.nrg_ti_gasm_Stage (StagedAt);
    END
GO

IF (OBJECT_ID(N'arm.nrg_te_gasm_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.nrg_te_gasm_Stage
        (
            LoadToken  UNIQUEIDENTIFIER NOT NULL,
            Freq       VARCHAR(20)      NOT NULL,
            Siec       VARCHAR(20)      NOT NULL,
            Partner    VARCHAR(20)      NOT NULL,
            Unit       VARCHAR(20)      NOT NULL,
            Geo        VARCHAR(20)      NOT NULL,
            Period     DATE             NOT NULL,
            ObsValue   DECIMAL(19,6)    NULL,
            ObsFlag    VARCHAR(10)      NULL,
            ConfStatus VARCHAR(4)       NULL,
            StagedAt   DATETIME2(3)     NOT NULL CONSTRAINT DF_nrg_te_gasm_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_nrg_te_gasm_Stage PRIMARY KEY CLUSTERED (LoadToken, Freq, Siec, Partner, Unit, Geo, Period),
            CONSTRAINT CK_nrg_te_gasm_Stage_Period CHECK (DATEPART(DAY, Period) = 1)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.nrg_te_gasm_Stage')
              AND name = N'IX_nrg_te_gasm_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_nrg_te_gasm_Stage_StagedAt
            ON arm.nrg_te_gasm_Stage (StagedAt);
    END
GO

IF (OBJECT_ID(N'arm.nrg_cb_pem_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.nrg_cb_pem_Stage
        (
            LoadToken  UNIQUEIDENTIFIER NOT NULL,
            Freq       VARCHAR(20)      NOT NULL,
            Siec       VARCHAR(20)      NOT NULL,
            Unit       VARCHAR(20)      NOT NULL,
            Geo        VARCHAR(20)      NOT NULL,
            Period     DATE             NOT NULL,
            ObsValue   DECIMAL(19,6)    NULL,
            ObsFlag    VARCHAR(10)      NULL,
            ConfStatus VARCHAR(4)       NULL,
            StagedAt   DATETIME2(3)     NOT NULL CONSTRAINT DF_nrg_cb_pem_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_nrg_cb_pem_Stage PRIMARY KEY CLUSTERED (LoadToken, Freq, Siec, Unit, Geo, Period),
            CONSTRAINT CK_nrg_cb_pem_Stage_Period CHECK (DATEPART(DAY, Period) = 1)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.nrg_cb_pem_Stage')
              AND name = N'IX_nrg_cb_pem_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_nrg_cb_pem_Stage_StagedAt
            ON arm.nrg_cb_pem_Stage (StagedAt);
    END
GO

IF (OBJECT_ID(N'arm.nrg_chdd_m_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.nrg_chdd_m_Stage
        (
            LoadToken  UNIQUEIDENTIFIER NOT NULL,
            Freq       VARCHAR(20)      NOT NULL,
            Unit       VARCHAR(20)      NOT NULL,
            IndicNrg   VARCHAR(20)      NOT NULL,
            Geo        VARCHAR(20)      NOT NULL,
            Period     DATE             NOT NULL,
            ObsValue   DECIMAL(19,6)    NULL,
            ObsFlag    VARCHAR(10)      NULL,
            ConfStatus VARCHAR(4)       NULL,
            StagedAt   DATETIME2(3)     NOT NULL CONSTRAINT DF_nrg_chdd_m_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_nrg_chdd_m_Stage PRIMARY KEY CLUSTERED (LoadToken, Freq, Unit, IndicNrg, Geo, Period),
            CONSTRAINT CK_nrg_chdd_m_Stage_Period CHECK (DATEPART(DAY, Period) = 1)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.nrg_chdd_m_Stage')
              AND name = N'IX_nrg_chdd_m_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_nrg_chdd_m_Stage_StagedAt
            ON arm.nrg_chdd_m_Stage (StagedAt);
    END
GO

-- =====================================================================================
-- arm.DimensionCode (design §8.2) - every non-time code of every dataset with its EN label.
-- PER DATASET, because each dataflow references its own DSD version, so one code could carry
-- different labels in two datasets. DimensionId is the JSON-stat `id` entry exactly as the
-- vendor spells it: freq, nrg_bal, siec, partner, unit, indic_nrg, geo. Time periods are not
-- stored here. Mako.DLP.merge_eurostat reads LabelEn as the label Mako shows; the patched
-- legacy procs and H1 resolve Mako's stored labels back to codes through it (§9.5).
--   IsCurrent = 0       the code is no longer in the dataset (its label is kept)
--   PreviousLabelEn     the label before the last rename (LabelChangedAtUtc)
--   ModifiedAtUtc       stamped on insert, rename, IsCurrent or Position change
-- =====================================================================================
IF (OBJECT_ID(N'arm.DimensionCode', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DimensionCode
        (
            DatasetCode       VARCHAR(20)   NOT NULL,
            DimensionId       VARCHAR(20)   NOT NULL,
            Code              VARCHAR(20)   NOT NULL,
            LabelEn           NVARCHAR(150) NOT NULL,   -- Mako's label width
            Position          INT           NULL,       -- category position in the last release
            IsCurrent         BIT           NOT NULL CONSTRAINT DF_DimensionCode_IsCurrent DEFAULT (1),
            PreviousLabelEn   NVARCHAR(150) NULL,
            LabelChangedAtUtc DATETIME2(3)  NULL,
            FirstSeenAtUtc    DATETIME2(3)  NOT NULL CONSTRAINT DF_DimensionCode_FirstSeenAtUtc DEFAULT (SYSUTCDATETIME()),
            LastSeenAtUtc     DATETIME2(3)  NOT NULL CONSTRAINT DF_DimensionCode_LastSeenAtUtc DEFAULT (SYSUTCDATETIME()),
            ModifiedAtUtc     DATETIME2(3)  NOT NULL CONSTRAINT DF_DimensionCode_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DimensionCode PRIMARY KEY CLUSTERED (DatasetCode, DimensionId, Code)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.StatusLabel - extension.status.label per dataset (status string -> EN text).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.StatusLabel', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.StatusLabel
        (
            DatasetCode     VARCHAR(20)   NOT NULL,
            Status          VARCHAR(16)   NOT NULL,   -- flag (<= 10) + '|' + conf status (<= 4)
            LabelEn         NVARCHAR(200) NOT NULL,
            IsCurrent       BIT           NOT NULL CONSTRAINT DF_StatusLabel_IsCurrent DEFAULT (1),
            PreviousLabelEn NVARCHAR(200) NULL,
            FirstSeenAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_StatusLabel_FirstSeenAtUtc DEFAULT (SYSUTCDATETIME()),
            LastSeenAtUtc   DATETIME2(3)  NOT NULL CONSTRAINT DF_StatusLabel_LastSeenAtUtc DEFAULT (SYSUTCDATETIME()),
            ModifiedAtUtc   DATETIME2(3)  NOT NULL CONSTRAINT DF_StatusLabel_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_StatusLabel PRIMARY KEY CLUSTERED (DatasetCode, Status)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.Dataset - the loaded release of each dataset (one row each, upserted by every apply).
-- UpdateData / UpdateStructure are the release token, stored in Central; the apply refuses
-- an OLDER token than these (51605) unless @AllowOlderRelease. The C# token-lag check and
-- arm.usp_ValidateLoad read this table.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.Dataset', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.Dataset
        (
            DatasetCode     VARCHAR(20)       NOT NULL,
            TitleEn         NVARCHAR(400)     NULL,
            DimensionOrder  VARCHAR(200)      NOT NULL,   -- e.g. freq,nrg_bal,siec,unit,geo,time
            DsdVersion      VARCHAR(20)       NULL,       -- e.g. 211.0
            UpdateData      DATETIMEOFFSET(0) NOT NULL,
            UpdateStructure DATETIMEOFFSET(0) NULL,       -- NULL = annotation absent (struct=none)
            ObsCount        INT               NOT NULL,   -- valued cells = OBS_COUNT
            StatusOnlyCount INT               NOT NULL,
            PeriodOldest    DATE              NOT NULL,
            PeriodLatest    DATE              NOT NULL,
            LoadedAtUtc     DATETIME2(3)      NOT NULL,
            ModifiedAtUtc   DATETIME2(3)      NOT NULL,
            CONSTRAINT PK_Dataset PRIMARY KEY CLUSTERED (DatasetCode)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.DatasetRelease - one row per apply: the audit trail U1 leaves (counts, not values).
-- Updated INCLUDES Revived (the shared StagedScopeWriter counts Inserted + Updated +
-- Tombstoned as the changes); Tombstoned* split the tombstones by class (§7.5).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.DatasetRelease', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DatasetRelease
        (
            DatasetCode      VARCHAR(20)       NOT NULL,
            LoadedAtUtc      DATETIME2(3)      NOT NULL,
            UpdateData       DATETIMEOFFSET(0) NOT NULL,
            UpdateStructure  DATETIMEOFFSET(0) NULL,
            LoadKind         VARCHAR(10)       NOT NULL,
            DsdVersion       VARCHAR(20)       NULL,
            ObsCount         INT               NOT NULL,
            StatusOnlyCount  INT               NOT NULL,
            LiveRowsBefore   INT               NOT NULL,   -- S, the withdrawal guard's base
            Inserted         INT               NOT NULL,
            Updated          INT               NOT NULL,
            Revived          INT               NOT NULL,
            TombstonedCell   INT               NOT NULL,
            TombstonedPeriod INT               NOT NULL,
            TombstonedCode   INT               NOT NULL,
            Relabelled       INT               NOT NULL,   -- codes whose label changed
            LabelTouchedRows INT               NOT NULL,   -- live rows re-stamped for them
            RunId            UNIQUEIDENTIFIER  NULL,
            LoadToken        UNIQUEIDENTIFIER  NOT NULL,
            CONSTRAINT PK_DatasetRelease PRIMARY KEY CLUSTERED (DatasetCode, LoadedAtUtc),
            CONSTRAINT CK_DatasetRelease_LoadKind CHECK (LoadKind IN ('Release', 'Audit', 'Reload'))
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.StageHold - one row per withdrawal-guard trip (§7.5, §10 support runbook). The apply
-- rolls back, records the trip here, then raises 51603; the loader KEEPS that token's stage
-- rows for diagnosis instead of discarding them. arm.usp_ValidateLoad reports recent trips.
-- The stage rows are still swept after StaleStageHours; this row stays as history.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.StageHold', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.StageHold
        (
            LoadToken                     UNIQUEIDENTIFIER  NOT NULL,
            DatasetCode                   VARCHAR(20)       NOT NULL,
            TableName                     SYSNAME           NOT NULL,
            UpdateData                    DATETIMEOFFSET(0) NULL,
            UpdateStructure               DATETIMEOFFSET(0) NULL,
            LiveRows                      INT               NOT NULL,   -- S
            StagedRows                    INT               NOT NULL,
            WithdrawCell                  INT               NOT NULL,
            WithdrawPeriod                INT               NOT NULL,
            WithdrawCode                  INT               NOT NULL,
            MaxCellWithdrawFraction       DECIMAL(9,6)      NOT NULL,
            MaxStructuralWithdrawFraction DECIMAL(9,6)      NOT NULL,
            HeldAtUtc                     DATETIME2(3)      NOT NULL CONSTRAINT DF_StageHold_HeldAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_StageHold PRIMARY KEY CLUSTERED (LoadToken)
        );
    END
GO

SET NOEXEC OFF;
GO
