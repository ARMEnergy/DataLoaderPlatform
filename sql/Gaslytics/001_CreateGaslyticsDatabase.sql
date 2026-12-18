USE [master];
GO

-- =====================================================================================
-- Gaslytics 001 - database, [arm] schema, loader access, tables, request ledger
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first). It starts in [master], creates [Gaslytics]
--                  if it is missing, checks its collation, then switches to [Gaslytics].
-- WHAT IT CHANGES  * database Gaslytics, COLLATE SQL_Latin1_General_CP1_CI_AS: Mako's
--                    collation (design P5, verified §12a), so Mako.DLP.merge_gaslytics
--                    compares strings across the two databases with no COLLATE clause;
--                  * schema [arm]; database user ARM\sqltask_svc in db_owner (it runs every
--                    DataLoaderPlatform loader, and is db_owner in every loader database);
--                  * the three mirror tables, their stage tables, arm.StageHold and the
--                    request ledger arm.ApiRequestBudget.
-- ORDER (§9)       Step 2: 001 -> 002 -> 003 -> 004, BEFORE the release that enables the
--                  loader. Add the database to the backup plan afterwards.
-- RE-RUNNABLE      Every object is creation-guarded; re-running never alters an existing
--                  table. A shape change needs its own hotfix (and a TVP change needs the
--                  procs that use the type dropped first).
-- REVERT           999_DropGaslyticsObjects.sql drops the arm objects (guarded). Dropping
--                  the database itself is a DBA step, by hand.
--
-- Table rules (design §7): natural-key clustered PK in vendor-sort order, key columns
-- NOT NULL and everything else nullable, no surrogate Id (Mako keeps its own), and three
-- loader columns that are never part of the TVP:
--   IsDeleted      tombstone: a key a complete, guarded read of its scope no longer
--                  returned (§6.3). Values are kept. The Mako merge turns it into a DELETE.
--   ModifiedAtUtc  stamped by arm.usp_Apply_<T> ONLY on insert, content change, tombstone
--                  or revive. Indexed: Mako.DLP.merge_gaslytics range-scans it (P6).
--   CreatedAtUtc   set on insert, never updated.
-- Strings are NVARCHAR sized at ~2x the measured maximum and never wider than the Mako
-- column (NVARCHAR(150)). Vendor instants are Central DATETIMEOFFSET(3); the loader's own
-- stamps are UTC DATETIME2(3), as the merge contract expects.
--
-- Design: docs/design/Gaslytics.md §0 (P1, P3, P5), §6.3, §7. Vendor facts:
-- docs/apis/Gaslytics.md §6.2, §7.2, §8.2.
-- =====================================================================================

IF (DB_ID(N'Gaslytics') IS NULL)
    BEGIN
        CREATE DATABASE [Gaslytics] COLLATE SQL_Latin1_General_CP1_CI_AS;
    END
GO

-- A pre-existing Gaslytics database with another collation would make every cross-database
-- comparison in Mako.DLP.merge_gaslytics fail. Stop rather than build on it.
IF (CONVERT(NVARCHAR(128), DATABASEPROPERTYEX(N'Gaslytics', 'Collation')) <> N'SQL_Latin1_General_CP1_CI_AS')
    BEGIN
        RAISERROR(N'001 refused: database Gaslytics exists with a collation other than SQL_Latin1_General_CP1_CI_AS (Mako''s). Nothing else was changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

USE [Gaslytics];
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
-- arm.PipelineFlows   endpoint pipeline-flows (legacy #65), 50 vendor fields
-- Key (G2): FlowDate, DateFrequency, NominationCycle, PipelineId, ComponentPointId,
-- LocationTypeCode - unique over 15 complete days incl. both DST days (API §6.4).
-- LocationTypeCode is '' (never NULL) on 2-6 special rows a day and is stored as ''.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.PipelineFlows', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.PipelineFlows
        (
            FlowDate                DATE              NOT NULL,
            DateFrequency           NVARCHAR(16)      NOT NULL,
            NominationCycle         NVARCHAR(4)       NOT NULL,
            PipelineId              INT               NOT NULL,
            ComponentPointId        NVARCHAR(20)      NOT NULL,
            LocationTypeCode        NVARCHAR(8)       NOT NULL,
            LastModifiedAt          DATETIMEOFFSET(3) NULL,     -- vendor lastModifiedDate (UTC), stored Central
            DateFrequencyDesc       NVARCHAR(150)     NULL,
            LegacyPointLogicPointId INT               NULL,
            LegacyPointLogicLciId   NVARCHAR(30)      NULL,
            LegacyBentekPointId     INT               NULL,
            ComponentCreateDate     DATETIME2(3)      NULL,     -- as published; zone unverified (§12 item 15)
            PipelineOperatorId      BIGINT            NULL,     -- 12 digits
            PipelineOperatorName    NVARCHAR(100)     NULL,
            PipelineName            NVARCHAR(120)     NULL,
            PointName               NVARCHAR(150)     NULL,
            MeterTypePrimary        NVARCHAR(50)      NULL,
            MeterTypeIdPrimary      INT               NULL,
            MeterTypeIdSecondary    INT               NULL,
            MeterTypeSecondary      NVARCHAR(80)      NULL,
            LocationDescription     NVARCHAR(50)      NULL,
            LocationTypeId          INT               NULL,
            FlowDirection           NVARCHAR(100)     NULL,
            FlowDirectionCode       NVARCHAR(8)       NULL,
            FlowDirectionId         INT               NULL,
            Zone                    NVARCHAR(60)      NULL,
            CompanyId               INT               NULL,
            ConnectingParty         NVARCHAR(150)     NULL,
            LocProp                 INT               NULL,
            PointIsActive           BIT               NULL,
            Domain                  NVARCHAR(50)      NULL,
            DomainId                INT               NULL,
            RegionId                INT               NULL,
            Region                  NVARCHAR(50)      NULL,
            SubregionId             INT               NULL,
            Subregion               NVARCHAR(50)      NULL,
            StateId                 INT               NULL,
            State                   NVARCHAR(50)      NULL,
            CountyId                INT               NULL,
            County                  NVARCHAR(80)      NULL,
            ProducingArea           NVARCHAR(60)      NULL,
            ProducingAreaId         INT               NULL,
            Latitude                DECIMAL(12,9)     NULL,     -- 6 dp measured, +3 headroom (§7 rule)
            Longitude               DECIMAL(12,9)     NULL,
            DesignCapacity          DECIMAL(19,6)     NULL,
            Uom                     NVARCHAR(12)      NULL,     -- MMcf/d and MMcf in one column, as published
            OperationalCapacity     DECIMAL(19,6)     NULL,
            ScheduledVolume         DECIMAL(19,6)     NULL,     -- can be negative
            Utilization             DECIMAL(28,12)    NULL,     -- 9 dp measured
            BestAvailable           BIT               NULL,
            IsDeleted               BIT               NOT NULL CONSTRAINT DF_PipelineFlows_IsDeleted DEFAULT (0),
            ModifiedAtUtc           DATETIME2(3)      NOT NULL CONSTRAINT DF_PipelineFlows_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc            DATETIME2(3)      NOT NULL CONSTRAINT DF_PipelineFlows_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_PipelineFlows PRIMARY KEY CLUSTERED
                (FlowDate, DateFrequency, NominationCycle, PipelineId, ComponentPointId, LocationTypeCode)
        )
        WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.PipelineFlows')
              AND name = N'IX_PipelineFlows_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_PipelineFlows_ModifiedAtUtc
            ON arm.PipelineFlows (ModifiedAtUtc)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.MarketBalances   endpoint market-balances-data (legacy #64), 19 vendor fields
-- Key: FlowDate, DateFrequency, GeographyPovId, Concept, Category, RowOrderRanking -
-- unique over 46 complete days and their union (API §7.3). ModelId is not part of it.
-- All five frequencies live here; Mako receives Daily only (O5).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.MarketBalances', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.MarketBalances
        (
            FlowDate          DATE              NOT NULL,
            DateFrequency     NVARCHAR(16)      NOT NULL,
            GeographyPovId    INT               NOT NULL,
            Concept           NVARCHAR(30)      NOT NULL,
            Category          NVARCHAR(80)      NOT NULL,
            RowOrderRanking   INT               NOT NULL,
            LastModifiedAt    DATETIMEOFFSET(3) NULL,
            DateFrequencyDesc NVARCHAR(150)     NULL,
            Domain            NVARCHAR(50)      NULL,
            DomainId          INT               NULL,
            Region            NVARCHAR(50)      NULL,
            RegionId          INT               NULL,
            Subregion         NVARCHAR(50)      NULL,
            SubregionId       INT               NULL,
            GeographyType     NVARCHAR(30)      NULL,
            GeographyPov      NVARCHAR(50)      NULL,
            ModelId           NVARCHAR(80)      NULL,     -- a STRING here (up to 39 chars), unlike the forecast's
            Uom               NVARCHAR(12)      NULL,
            Value             DECIMAL(19,6)     NULL,
            IsDeleted         BIT               NOT NULL CONSTRAINT DF_MarketBalances_IsDeleted DEFAULT (0),
            ModifiedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_MarketBalances_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_MarketBalances_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_MarketBalances PRIMARY KEY CLUSTERED
                (FlowDate, DateFrequency, GeographyPovId, Concept, Category, RowOrderRanking)
        )
        WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.MarketBalances')
              AND name = N'IX_MarketBalances_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_MarketBalances_ModifiedAtUtc
            ON arm.MarketBalances (ModifiedAtUtc)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.DemandForecast   endpoint modeled-demand-forecast (legacy #63), 21 vendor fields
-- Key: ForecastDate (the vintage the rows carry), FlowDate, ModelId - 8,022 = 573 x 14
-- rows per vintage (API §8.3). The vendor serves only the current vintage, so every
-- vintage captured here is the only copy anywhere.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.DemandForecast', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DemandForecast
        (
            ForecastDate      DATE              NOT NULL,
            FlowDate          DATE              NOT NULL,
            ModelId           INT               NOT NULL,     -- an INTEGER here, unlike market balances
            LastModifiedAt    DATETIMEOFFSET(3) NULL,
            DateFrequency     NVARCHAR(16)      NULL,
            DateFrequencyDesc NVARCHAR(50)      NULL,
            ModelType         NVARCHAR(60)      NULL,
            ModelTypeId       INT               NULL,
            MarketType        NVARCHAR(60)      NULL,
            MarketTypeId      INT               NULL,         -- always 2; not a discriminator
            FunctionType      NVARCHAR(50)      NULL,
            FunctionTypeId    INT               NULL,
            PointOfView       NVARCHAR(60)      NULL,
            Domain            NVARCHAR(60)      NULL,
            DomainId          INT               NULL,
            Region            NVARCHAR(60)      NULL,
            RegionId          INT               NULL,
            Subregion         NVARCHAR(60)      NULL,
            SubregionId       INT               NULL,
            Uom               NVARCHAR(12)      NULL,
            Volume            DECIMAL(19,6)     NULL,         -- <= 2 dp, can be negative
            IsDeleted         BIT               NOT NULL CONSTRAINT DF_DemandForecast_IsDeleted DEFAULT (0),
            ModifiedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_DemandForecast_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_DemandForecast_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DemandForecast PRIMARY KEY CLUSTERED (ForecastDate, FlowDate, ModelId)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DemandForecast')
              AND name = N'IX_DemandForecast_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DemandForecast_ModifiedAtUtc
            ON arm.DemandForecast (ModifiedAtUtc);
    END
GO

-- -------------------------------------------------------------------------------------
-- Stage tables (P1). One unit streams its pages here under its own LoadToken; nothing
-- reaches the mirror table until arm.usp_Apply_<T> runs once for the whole token. The
-- columns are the TVP columns of 002, in the same order. The PK repeats the natural key
-- under the token, so a key repeated across pages fails the stage call (the reader also
-- checks). arm.usp_Stage_<T> sweeps tokens older than StaleStageHours (24 h) via StagedAt.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.PipelineFlows_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.PipelineFlows_Stage
        (
            LoadToken               UNIQUEIDENTIFIER  NOT NULL,
            FlowDate                DATE              NOT NULL,
            DateFrequency           NVARCHAR(16)      NOT NULL,
            NominationCycle         NVARCHAR(4)       NOT NULL,
            PipelineId              INT               NOT NULL,
            ComponentPointId        NVARCHAR(20)      NOT NULL,
            LocationTypeCode        NVARCHAR(8)       NOT NULL,
            LastModifiedAt          DATETIMEOFFSET(3) NULL,
            DateFrequencyDesc       NVARCHAR(150)     NULL,
            LegacyPointLogicPointId INT               NULL,
            LegacyPointLogicLciId   NVARCHAR(30)      NULL,
            LegacyBentekPointId     INT               NULL,
            ComponentCreateDate     DATETIME2(3)      NULL,
            PipelineOperatorId      BIGINT            NULL,
            PipelineOperatorName    NVARCHAR(100)     NULL,
            PipelineName            NVARCHAR(120)     NULL,
            PointName               NVARCHAR(150)     NULL,
            MeterTypePrimary        NVARCHAR(50)      NULL,
            MeterTypeIdPrimary      INT               NULL,
            MeterTypeIdSecondary    INT               NULL,
            MeterTypeSecondary      NVARCHAR(80)      NULL,
            LocationDescription     NVARCHAR(50)      NULL,
            LocationTypeId          INT               NULL,
            FlowDirection           NVARCHAR(100)     NULL,
            FlowDirectionCode       NVARCHAR(8)       NULL,
            FlowDirectionId         INT               NULL,
            Zone                    NVARCHAR(60)      NULL,
            CompanyId               INT               NULL,
            ConnectingParty         NVARCHAR(150)     NULL,
            LocProp                 INT               NULL,
            PointIsActive           BIT               NULL,
            Domain                  NVARCHAR(50)      NULL,
            DomainId                INT               NULL,
            RegionId                INT               NULL,
            Region                  NVARCHAR(50)      NULL,
            SubregionId             INT               NULL,
            Subregion               NVARCHAR(50)      NULL,
            StateId                 INT               NULL,
            State                   NVARCHAR(50)      NULL,
            CountyId                INT               NULL,
            County                  NVARCHAR(80)      NULL,
            ProducingArea           NVARCHAR(60)      NULL,
            ProducingAreaId         INT               NULL,
            Latitude                DECIMAL(12,9)     NULL,
            Longitude               DECIMAL(12,9)     NULL,
            DesignCapacity          DECIMAL(19,6)     NULL,
            Uom                     NVARCHAR(12)      NULL,
            OperationalCapacity     DECIMAL(19,6)     NULL,
            ScheduledVolume         DECIMAL(19,6)     NULL,
            Utilization             DECIMAL(28,12)    NULL,
            BestAvailable           BIT               NULL,
            StagedAt                DATETIME2(3)      NOT NULL CONSTRAINT DF_PipelineFlows_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_PipelineFlows_Stage PRIMARY KEY CLUSTERED
                (LoadToken, FlowDate, DateFrequency, NominationCycle, PipelineId, ComponentPointId, LocationTypeCode)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.PipelineFlows_Stage')
              AND name = N'IX_PipelineFlows_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_PipelineFlows_Stage_StagedAt
            ON arm.PipelineFlows_Stage (StagedAt);
    END
GO

IF (OBJECT_ID(N'arm.MarketBalances_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.MarketBalances_Stage
        (
            LoadToken         UNIQUEIDENTIFIER  NOT NULL,
            FlowDate          DATE              NOT NULL,
            DateFrequency     NVARCHAR(16)      NOT NULL,
            GeographyPovId    INT               NOT NULL,
            Concept           NVARCHAR(30)      NOT NULL,
            Category          NVARCHAR(80)      NOT NULL,
            RowOrderRanking   INT               NOT NULL,
            LastModifiedAt    DATETIMEOFFSET(3) NULL,
            DateFrequencyDesc NVARCHAR(150)     NULL,
            Domain            NVARCHAR(50)      NULL,
            DomainId          INT               NULL,
            Region            NVARCHAR(50)      NULL,
            RegionId          INT               NULL,
            Subregion         NVARCHAR(50)      NULL,
            SubregionId       INT               NULL,
            GeographyType     NVARCHAR(30)      NULL,
            GeographyPov      NVARCHAR(50)      NULL,
            ModelId           NVARCHAR(80)      NULL,
            Uom               NVARCHAR(12)      NULL,
            Value             DECIMAL(19,6)     NULL,
            StagedAt          DATETIME2(3)      NOT NULL CONSTRAINT DF_MarketBalances_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_MarketBalances_Stage PRIMARY KEY CLUSTERED
                (LoadToken, FlowDate, DateFrequency, GeographyPovId, Concept, Category, RowOrderRanking)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.MarketBalances_Stage')
              AND name = N'IX_MarketBalances_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_MarketBalances_Stage_StagedAt
            ON arm.MarketBalances_Stage (StagedAt);
    END
GO

IF (OBJECT_ID(N'arm.DemandForecast_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DemandForecast_Stage
        (
            LoadToken         UNIQUEIDENTIFIER  NOT NULL,
            ForecastDate      DATE              NOT NULL,
            FlowDate          DATE              NOT NULL,
            ModelId           INT               NOT NULL,
            LastModifiedAt    DATETIMEOFFSET(3) NULL,
            DateFrequency     NVARCHAR(16)      NULL,
            DateFrequencyDesc NVARCHAR(50)      NULL,
            ModelType         NVARCHAR(60)      NULL,
            ModelTypeId       INT               NULL,
            MarketType        NVARCHAR(60)      NULL,
            MarketTypeId      INT               NULL,
            FunctionType      NVARCHAR(50)      NULL,
            FunctionTypeId    INT               NULL,
            PointOfView       NVARCHAR(60)      NULL,
            Domain            NVARCHAR(60)      NULL,
            DomainId          INT               NULL,
            Region            NVARCHAR(60)      NULL,
            RegionId          INT               NULL,
            Subregion         NVARCHAR(60)      NULL,
            SubregionId       INT               NULL,
            Uom               NVARCHAR(12)      NULL,
            Volume            DECIMAL(19,6)     NULL,
            StagedAt          DATETIME2(3)      NOT NULL CONSTRAINT DF_DemandForecast_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DemandForecast_Stage PRIMARY KEY CLUSTERED (LoadToken, ForecastDate, FlowDate, ModelId)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DemandForecast_Stage')
              AND name = N'IX_DemandForecast_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DemandForecast_Stage_StagedAt
            ON arm.DemandForecast_Stage (StagedAt);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.StageHold - one row per shrink-guard trip (§6.3 step 2, §9 runbook). The apply proc
-- rolls back, records the trip here, then raises 51603; the loader keeps that token's stage
-- rows for diagnosis instead of discarding them. arm.usp_ValidateLoad reports recent trips.
-- The stage rows themselves are still swept after StaleStageHours; this row stays as history.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.StageHold', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.StageHold
        (
            LoadToken         UNIQUEIDENTIFIER NOT NULL,
            TableName         SYSNAME          NOT NULL,
            Scope             NVARCHAR(400)    NOT NULL,
            LiveRows          INT              NOT NULL,   -- S: live rows in the scope
            StagedRows        INT              NOT NULL,   -- N: rows the read returned
            DeleteRows        INT              NOT NULL,   -- Del: live keys the read did not return
            MaxDeleteFraction DECIMAL(9,6)     NOT NULL,
            HeldAtUtc         DATETIME2(3)     NOT NULL CONSTRAINT DF_StageHold_HeldAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_StageHold PRIMARY KEY CLUSTERED (LoadToken)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.ApiRequestBudget - the request ledger (P3), shaped like sql/GridStatusIO/005. One row
-- per ledger day; the loader passes the UTC date (§5, §12 item 6). Every send - every page
-- and every retry - reserves one request through arm.usp_ReserveApiRequest (003) first, and
-- the loader FAILS CLOSED when it cannot reserve.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.ApiRequestBudget', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ApiRequestBudget
        (
            BudgetDay        DATE         NOT NULL,
            Requests         INT          NOT NULL CONSTRAINT DF_ApiRequestBudget_Requests DEFAULT (0),
            Refused          INT          NOT NULL CONSTRAINT DF_ApiRequestBudget_Refused DEFAULT (0),
            LastRequestAtUtc DATETIME2(3) NULL,
            CONSTRAINT PK_ApiRequestBudget PRIMARY KEY CLUSTERED (BudgetDay)
        );
    END
GO

SET NOEXEC OFF;
GO
