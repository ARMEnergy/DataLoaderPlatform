USE [ERCOT];
GO

-- =====================================================================================
-- ERCOT 002 - table-valued parameter types (the stage contract)
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database ERCOT.
-- WHAT IT CHANGES  Creates one arm.<T>_Type per data table (13):
--                    ActualSystemLoad_Type, LoadForecastWeatherZone_Type,
--                    LoadForecastStudyArea_Type, WindPowerForecast_Type, SolarPowerForecast_Type,
--                    DamSettlementPointPrice_Type, DamHourlyLmp_Type, ScedLmp_Type,
--                    RtmHubZonePrice_Type, DamHubZonePrice_Type, FuelMix_Type,
--                    PriceCorrection_Type, ScedPriceCorrection_Type.
-- ORDER (§10)      Step 2, after 001 and before 003 (the stage procs take these types).
-- RE-RUNNABLE      Creation-guarded: re-running never alters an existing type. To change a
--                  type, drop the procs that use it (003), drop and recreate the type, then
--                  re-run 003 - and change the C# StagedScopeColumn list in the same release.
-- REVERT           999_DropERCOTObjects.sql.
--
-- ⚠ CONTRACT (design §8.7, tvp-contract-check). Core's StagedScopeWriter binds a TVP BY
-- POSITION, so the C# StagedScopeColumn list must match NAME + ORDER + TYPE exactly; a test
-- parses this file to pin it. Each type = its table's columns in table order, WITHOUT
-- IsDeleted, ModifiedAtUtc, CreatedAtUtc (set by SQL), LoadToken (a proc parameter) and
-- StagedAt. Header values that are not rows travel as apply scope parameters
-- (StagedScopeParameter), never as TVP columns (§0 P1):
--   annual hub/zone  DocId, FriendlyName, ConstructedName, publish time   -> @DocId, ...
--   fuel mix         lastUpdated, monthlyCapacity                         -> @LastUpdated, @MonthlyCapacityJson
--   archive docs     the documents an ASL/forecast unit loaded            -> @ArchiveDocumentsJson
-- So arm.RtmHubZonePrice.DocId, arm.DamHubZonePrice.DocId and arm.FuelMix.LastUpdated are
-- table columns that are NOT in their types.
-- Key columns are NOT NULL, so a NULL key fails at the TVP boundary as well as in the row
-- builder (§7.3). Derived columns the loader computes (HourEndingAt, PostedAt,
-- PriceCorrectionAt) ARE TVP columns; every apply cross-checks them against the SQL rule.
--
-- CLR types for the C# side:
--   DATE -> DateTime; DATETIME2(0) -> DateTime; DATETIMEOFFSET(0) -> DateTimeOffset;
--   TINYINT -> byte; BIT -> bool; BIGINT -> long; DECIMAL -> decimal;
--   VARCHAR/CHAR -> string (CHAR(1) Source: "D" data endpoint, "A" archive).
-- =====================================================================================

-- §8.1 ASL: 11 columns.
IF (TYPE_ID(N'arm.ActualSystemLoad_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.ActualSystemLoad_Type AS TABLE
        (
            OperatingDay DATE              NOT NULL,
            HourEnding   TINYINT           NOT NULL,
            DSTFlag      BIT               NOT NULL,
            HourEndingAt DATETIMEOFFSET(0) NOT NULL,
            North        DECIMAL(19,6)     NULL,
            South        DECIMAL(19,6)     NULL,
            West         DECIMAL(19,6)     NULL,
            Houston      DECIMAL(19,6)     NULL,
            Total        DECIMAL(19,6)     NULL,
            Source       CHAR(1)           NOT NULL,
            ArchiveDocId BIGINT            NULL
        );
    END
GO

-- §8.2 NP3-565-CD: 19 columns.
IF (TYPE_ID(N'arm.LoadForecastWeatherZone_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.LoadForecastWeatherZone_Type AS TABLE
        (
            PostedWall       DATETIME2(0)      NOT NULL,
            PostedRepeatFlag BIT               NOT NULL,
            DeliveryDate     DATE              NOT NULL,
            HourEnding       TINYINT           NOT NULL,
            DSTFlag          BIT               NOT NULL,
            Model            VARCHAR(8)        NOT NULL,
            PostedAt         DATETIMEOFFSET(0) NOT NULL,
            Coast            DECIMAL(19,6)     NOT NULL,
            East             DECIMAL(19,6)     NOT NULL,
            FarWest          DECIMAL(19,6)     NOT NULL,
            North            DECIMAL(19,6)     NOT NULL,
            NorthCentral     DECIMAL(19,6)     NOT NULL,
            SouthCentral     DECIMAL(19,6)     NOT NULL,
            Southern         DECIMAL(19,6)     NOT NULL,
            West             DECIMAL(19,6)     NOT NULL,
            SystemTotal      DECIMAL(19,6)     NOT NULL,
            InUseFlag        BIT               NOT NULL,
            Source           CHAR(1)           NOT NULL,
            ArchiveDocId     BIGINT            NULL
        );
    END
GO

-- §8.2 NP3-566-CD: 10 columns.
IF (TYPE_ID(N'arm.LoadForecastStudyArea_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.LoadForecastStudyArea_Type AS TABLE
        (
            PostedWall       DATETIME2(0)      NOT NULL,
            PostedRepeatFlag BIT               NOT NULL,
            DeliveryDate     DATE              NOT NULL,
            HourEnding       TINYINT           NOT NULL,
            DSTFlag          BIT               NOT NULL,
            Model            VARCHAR(8)        NOT NULL,
            PostedAt         DATETIMEOFFSET(0) NOT NULL,
            Valley           DECIMAL(19,6)     NOT NULL,
            Source           CHAR(1)           NOT NULL,
            ArchiveDocId     BIGINT            NULL
        );
    END
GO

-- §8.2 NP4-742-CD: 33 columns (6 key/posting + 25 values in API order + 2 provenance).
IF (TYPE_ID(N'arm.WindPowerForecast_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.WindPowerForecast_Type AS TABLE
        (
            PostedWall       DATETIME2(0)      NOT NULL,
            PostedRepeatFlag BIT               NOT NULL,
            DeliveryDate     DATE              NOT NULL,
            HourEnding       TINYINT           NOT NULL,
            DSTFlag          BIT               NOT NULL,
            PostedAt         DATETIMEOFFSET(0) NOT NULL,
            GenSystemWide    DECIMAL(19,6)     NULL,
            COPHSLSystemWide DECIMAL(19,6)     NULL,
            STWPFSystemWide  DECIMAL(19,6)     NULL,
            WGRPPSystemWide  DECIMAL(19,6)     NULL,
            GenPanhandle     DECIMAL(19,6)     NULL,
            COPHSLPanhandle  DECIMAL(19,6)     NULL,
            STWPFPanhandle   DECIMAL(19,6)     NULL,
            WGRPPPanhandle   DECIMAL(19,6)     NULL,
            GenCoastal       DECIMAL(19,6)     NULL,
            COPHSLCoastal    DECIMAL(19,6)     NULL,
            STWPFCoastal     DECIMAL(19,6)     NULL,
            WGRPPCoastal     DECIMAL(19,6)     NULL,
            GenSouth         DECIMAL(19,6)     NULL,
            COPHSLSouth      DECIMAL(19,6)     NULL,
            STWPFSouth       DECIMAL(19,6)     NULL,
            WGRPPSouth       DECIMAL(19,6)     NULL,
            GenWest          DECIMAL(19,6)     NULL,
            COPHSLWest       DECIMAL(19,6)     NULL,
            STWPFWest        DECIMAL(19,6)     NULL,
            WGRPPWest        DECIMAL(19,6)     NULL,
            GenNorth         DECIMAL(19,6)     NULL,
            COPHSLNorth      DECIMAL(19,6)     NULL,
            STWPFNorth       DECIMAL(19,6)     NULL,
            WGRPPNorth       DECIMAL(19,6)     NULL,
            HSLSystemWide    DECIMAL(19,6)     NULL,
            Source           CHAR(1)           NOT NULL,
            ArchiveDocId     BIGINT            NULL
        );
    END
GO

-- §8.2 NP4-745-CD: 37 columns (6 key/posting + 29 values in API order + 2 provenance).
IF (TYPE_ID(N'arm.SolarPowerForecast_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.SolarPowerForecast_Type AS TABLE
        (
            PostedWall        DATETIME2(0)      NOT NULL,
            PostedRepeatFlag  BIT               NOT NULL,
            DeliveryDate      DATE              NOT NULL,
            HourEnding        TINYINT           NOT NULL,
            DSTFlag           BIT               NOT NULL,
            PostedAt          DATETIMEOFFSET(0) NOT NULL,
            GenSystemWide     DECIMAL(19,6)     NULL,
            COPHSLSystemWide  DECIMAL(19,6)     NULL,
            STPPFSystemWide   DECIMAL(19,6)     NULL,
            PVGRPPSystemWide  DECIMAL(19,6)     NULL,
            GenCenterWest     DECIMAL(19,6)     NULL,
            COPHSLCenterWest  DECIMAL(19,6)     NULL,
            STPPFCenterWest   DECIMAL(19,6)     NULL,
            PVGRPPCenterWest  DECIMAL(19,6)     NULL,
            GenNorthWest      DECIMAL(19,6)     NULL,
            COPHSLNorthWest   DECIMAL(19,6)     NULL,
            STPPFNorthWest    DECIMAL(19,6)     NULL,
            PVGRPPNorthWest   DECIMAL(19,6)     NULL,
            GenFarWest        DECIMAL(19,6)     NULL,
            COPHSLFarWest     DECIMAL(19,6)     NULL,
            STPPFFarWest      DECIMAL(19,6)     NULL,
            PVGRPPFarWest     DECIMAL(19,6)     NULL,
            GenFarEast        DECIMAL(19,6)     NULL,
            COPHSLFarEast     DECIMAL(19,6)     NULL,
            STPPFFarEast      DECIMAL(19,6)     NULL,
            PVGRPPFarEast     DECIMAL(19,6)     NULL,
            GenSouthEast      DECIMAL(19,6)     NULL,
            COPHSLSouthEast   DECIMAL(19,6)     NULL,
            STPPFSouthEast    DECIMAL(19,6)     NULL,
            PVGRPPSouthEast   DECIMAL(19,6)     NULL,
            GenCenterEast     DECIMAL(19,6)     NULL,
            COPHSLCenterEast  DECIMAL(19,6)     NULL,
            STPPFCenterEast   DECIMAL(19,6)     NULL,
            PVGRPPCenterEast  DECIMAL(19,6)     NULL,
            HSLSystemWide     DECIMAL(19,6)     NULL,
            Source            CHAR(1)           NOT NULL,
            ArchiveDocId      BIGINT            NULL
        );
    END
GO

-- §8.3 NP4-190-CD: 5 columns.
IF (TYPE_ID(N'arm.DamSettlementPointPrice_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.DamSettlementPointPrice_Type AS TABLE
        (
            DeliveryDate    DATE          NOT NULL,
            HourEnding      TINYINT       NOT NULL,
            DSTFlag         BIT           NOT NULL,
            SettlementPoint VARCHAR(50)   NOT NULL,
            Price           DECIMAL(12,2) NOT NULL
        );
    END
GO

-- §8.3 NP4-183-CD: 5 columns.
IF (TYPE_ID(N'arm.DamHourlyLmp_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.DamHourlyLmp_Type AS TABLE
        (
            DeliveryDate DATE          NOT NULL,
            HourEnding   TINYINT       NOT NULL,
            DSTFlag      BIT           NOT NULL,
            BusName      VARCHAR(150)  NOT NULL,
            Lmp          DECIMAL(12,2) NOT NULL
        );
    END
GO

-- §8.3 NP6-788-CD: 4 columns.
IF (TYPE_ID(N'arm.ScedLmp_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.ScedLmp_Type AS TABLE
        (
            ScedTimestamp   DATETIME2(0)  NOT NULL,
            RepeatHourFlag  BIT           NOT NULL,
            SettlementPoint VARCHAR(50)   NOT NULL,
            Lmp             DECIMAL(12,2) NOT NULL
        );
    END
GO

-- §8.3 NP6-785-ER annual RTM: 7 columns (DocId is the @DocId scope parameter).
IF (TYPE_ID(N'arm.RtmHubZonePrice_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.RtmHubZonePrice_Type AS TABLE
        (
            DeliveryDate        DATE          NOT NULL,
            DeliveryHour        TINYINT       NOT NULL,
            DeliveryInterval    TINYINT       NOT NULL,
            RepeatedHourFlag    BIT           NOT NULL,
            SettlementPointName VARCHAR(50)   NOT NULL,
            SettlementPointType VARCHAR(10)   NOT NULL,
            Price               DECIMAL(12,2) NOT NULL
        );
    END
GO

-- §8.3 NP4-180-ER annual DAM: 5 columns (DocId is the @DocId scope parameter).
IF (TYPE_ID(N'arm.DamHubZonePrice_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.DamHubZonePrice_Type AS TABLE
        (
            DeliveryDate     DATE          NOT NULL,
            HourEnding       TINYINT       NOT NULL,
            RepeatedHourFlag BIT           NOT NULL,
            SettlementPoint  VARCHAR(50)   NOT NULL,
            Price            DECIMAL(12,2) NOT NULL
        );
    END
GO

-- §8.4 fuel mix: 3 columns (LastUpdated is the @LastUpdated scope parameter). GenDateTime is
-- the dashboard key VERBATIM, offset included.
IF (TYPE_ID(N'arm.FuelMix_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.FuelMix_Type AS TABLE
        (
            GenDateTime DATETIMEOFFSET(0) NOT NULL,
            Fuel        VARCHAR(40)       NOT NULL,
            Gen         DECIMAL(19,6)     NOT NULL
        );
    END
GO

-- §8.6 DAM spp / DAM eblmp / RTM spp corrections: 11 columns.
IF (TYPE_ID(N'arm.PriceCorrection_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.PriceCorrection_Type AS TABLE
        (
            Endpoint            VARCHAR(40)       NOT NULL,
            DeliveryDate        DATE              NOT NULL,
            DeliveryHour        TINYINT           NOT NULL,
            DeliveryInterval    TINYINT           NOT NULL,
            DSTFlag             BIT               NOT NULL,
            PointName           VARCHAR(150)      NOT NULL,
            PointType           VARCHAR(10)       NOT NULL,
            PriceCorrectionWall DATETIME2(0)      NOT NULL,
            PriceOriginal       DECIMAL(12,2)     NOT NULL,
            PriceCorrected      DECIMAL(12,2)     NOT NULL,
            PriceCorrectionAt   DATETIMEOFFSET(0) NULL
        );
    END
GO

-- §8.6 RTM splmp corrections: 7 columns.
IF (TYPE_ID(N'arm.ScedPriceCorrection_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.ScedPriceCorrection_Type AS TABLE
        (
            ScedTimestamp       DATETIME2(0)      NOT NULL,
            RepeatHourFlag      BIT               NOT NULL,
            SettlementPoint     VARCHAR(50)       NOT NULL,
            PriceCorrectionWall DATETIME2(0)      NOT NULL,
            LmpOriginal         DECIMAL(12,2)     NOT NULL,
            LmpCorrected        DECIMAL(12,2)     NOT NULL,
            PriceCorrectionAt   DATETIMEOFFSET(0) NULL
        );
    END
GO
