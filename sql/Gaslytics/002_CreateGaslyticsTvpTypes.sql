USE [Gaslytics];
GO

-- =====================================================================================
-- Gaslytics 002 - table-valued parameter types (the stage contract)
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database Gaslytics.
-- WHAT IT CHANGES  Creates arm.PipelineFlows_Type, arm.MarketBalances_Type and
--                  arm.DemandForecast_Type.
-- ORDER (§9)       Step 2, after 001 and before 003 (the stage procs take these types).
-- RE-RUNNABLE      Creation-guarded: re-running never alters an existing type. To change
--                  a type, drop the procs that use it (003), drop and recreate the type,
--                  then re-run 003 - and change the C# row builder in the same release.
-- REVERT           999_DropGaslyticsObjects.sql.
--
-- ⚠ CONTRACT. Each type holds exactly the vendor columns of its arm table, in table order
-- (key columns first, in PK order, then the rest in vendor field order), with the same
-- types. It never carries IsDeleted, ModifiedAtUtc, CreatedAtUtc, LoadToken or StagedAt:
-- the token is a proc parameter and the stamps are set by SQL. The C# DataTable must match
-- NAME + ORDER + TYPE exactly; a test parses this file to pin it (design §7.4, §11).
-- Key columns are NOT NULL, so a NULL key fails at the TVP boundary as well as in the
-- row builder (§4.6).
-- =====================================================================================

-- pipeline-flows: 50 columns
IF (TYPE_ID(N'arm.PipelineFlows_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.PipelineFlows_Type AS TABLE
        (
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
            BestAvailable           BIT               NULL
        );
    END
GO

-- market-balances-data: 19 columns
IF (TYPE_ID(N'arm.MarketBalances_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.MarketBalances_Type AS TABLE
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
            ModelId           NVARCHAR(80)      NULL,
            Uom               NVARCHAR(12)      NULL,
            Value             DECIMAL(19,6)     NULL
        );
    END
GO

-- modeled-demand-forecast: 21 columns
IF (TYPE_ID(N'arm.DemandForecast_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.DemandForecast_Type AS TABLE
        (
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
            Volume            DECIMAL(19,6)     NULL
        );
    END
GO
