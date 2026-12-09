-- =============================================================================
-- 2026-12-08  CWG: add the CityForecast16To30 endpoint (16-30 day city forecast).
-- Server ARMH-OPSDB01, database CWG.
--
-- WHAT IT CREATES (all new; nothing existing is altered or dropped)
--   * arm.Endpoint row 'CityForecast16To30' — arm.usp_UpsertFileLog RAISERRORs on an
--     unknown endpoint name, so without it every unit of the new endpoint fails.
--   * arm.CityForecast16To30          (table, PK ProductionDate, Date, Station)
--   * arm.CityForecast16To30Tvp       (TVP type)
--   * arm.usp_BulkMergeCityForecast16To30 (merge proc)
-- The same objects are in 001/002/003; this file carries ONLY them, so production's
-- other 19 procs are not re-created from the repo as a side effect of running 003.
--
-- ORDER: run this BEFORE the release that lists "CityForecast16To30" in
-- Loaders:CWG:EnabledEndpoints — config goes live with the release.
--
-- RE-RUNNABLE: every create is guarded or CREATE OR ALTER; the endpoint insert is
-- skipped if the row exists. Expected first-run output: 1 endpoint row inserted.
-- =============================================================================
USE CWG;
GO

IF NOT EXISTS (SELECT 1 FROM arm.Endpoint WHERE [Name] = 'CityForecast16To30')
    INSERT INTO arm.Endpoint ([Name], Url)
    VALUES ('CityForecast16To30', 'https://api.commoditywx.com/v1/city16-30dfcst_{region}_{date}_{units}.csv');
GO

-- ----------------------------------------------------------------------------
-- 1b. arm.CityForecast16To30 — PK (ProductionDate, Date, Station).
--     The 16-30 day city forecast (added 2026-12-08). Same columns, types and key
--     as arm.CityForecast; [Date] runs ProductionDate+15 .. +29, so the two tables
--     never overlap and UNION ALL gives a 30-day forecast. NO dbo twin exists.
--     Units as CityForecast: northamerica °F, europe °C, nothing on the row says
--     which — join arm.Station.Country. HDD/CDD are fractional (36.5) in this file.
-- ----------------------------------------------------------------------------
IF OBJECT_ID('arm.CityForecast16To30', 'U') IS NULL
BEGIN
    CREATE TABLE arm.CityForecast16To30
    (
        ProductionDate DATE          NOT NULL,
        [Date]         DATE          NOT NULL,
        Station        VARCHAR(50)   NOT NULL,
        ForecastMin    DECIMAL(9,4)  NULL,
        ForecastMax    DECIMAL(9,4)  NULL,
        ForecastAvg    DECIMAL(9,4)  NULL,
        NormMin        DECIMAL(9,4)  NULL,
        NormMax        DECIMAL(9,4)  NULL,
        HDD            DECIMAL(9,4)  NULL,
        CDD            DECIMAL(9,4)  NULL,
        RecordHash     CHAR(32)      NULL,
        ModifiedAtUtc  DATETIME2(3)  NULL CONSTRAINT DF_CityForecast16To30_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_ARM_CityForecast16To30
            PRIMARY KEY CLUSTERED (ProductionDate, [Date], Station)
    ) ON [PRIMARY];

    CREATE NONCLUSTERED INDEX IX_ModifiedAtUtc ON arm.CityForecast16To30 (ModifiedAtUtc);
END
GO

-- ----------------------------------------------------------------------------
-- 1b. arm.CityForecast16To30Tvp → arm.usp_BulkMergeCityForecast16To30.
--     Same NAME + ORDER + TYPE contract as arm.CityForecastTvp (one C# builder
--     serves both sinks), so the two must change together.
-- ----------------------------------------------------------------------------
IF TYPE_ID('arm.CityForecast16To30Tvp') IS NULL
BEGIN
    CREATE TYPE arm.CityForecast16To30Tvp AS TABLE
    (
        ProductionDate DATE         NOT NULL,
        [Date]         DATE         NOT NULL,
        Station        VARCHAR(50)  NOT NULL,
        ForecastMin    DECIMAL(9,4) NULL,
        ForecastMax    DECIMAL(9,4) NULL,
        ForecastAvg    DECIMAL(9,4) NULL,
        NormMin        DECIMAL(9,4) NULL,
        NormMax        DECIMAL(9,4) NULL,
        HDD            DECIMAL(9,4) NULL,
        CDD            DECIMAL(9,4) NULL
    );
END
GO

-- ----------------------------------------------------------------------------
-- 1b. arm.usp_BulkMergeCityForecast16To30 — key (ProductionDate, Date, Station).
--     Identical to usp_BulkMergeCityForecast apart from the table and TVP names.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_BulkMergeCityForecast16To30
    @Records arm.CityForecast16To30Tvp READONLY
AS
BEGIN
    SET NOCOUNT ON;

    MERGE arm.CityForecast16To30 AS tgt
    USING (
        SELECT ProductionDate, [Date], Station,
               ForecastMin, ForecastMax, ForecastAvg, NormMin, NormMax, HDD, CDD,
               CONVERT(CHAR(32), HASHBYTES('MD5', CONCAT(
                   ISNULL(CONVERT(VARCHAR(40), ForecastMin), CHAR(30)), CHAR(31),
                   ISNULL(CONVERT(VARCHAR(40), ForecastMax), CHAR(30)), CHAR(31),
                   ISNULL(CONVERT(VARCHAR(40), ForecastAvg), CHAR(30)), CHAR(31),
                   ISNULL(CONVERT(VARCHAR(40), NormMin),     CHAR(30)), CHAR(31),
                   ISNULL(CONVERT(VARCHAR(40), NormMax),     CHAR(30)), CHAR(31),
                   ISNULL(CONVERT(VARCHAR(40), HDD),         CHAR(30)), CHAR(31),
                   ISNULL(CONVERT(VARCHAR(40), CDD),         CHAR(30)))), 2) AS RecordHash
        FROM (
            SELECT *, ROW_NUMBER() OVER (PARTITION BY ProductionDate, [Date], Station
                                         ORDER BY (SELECT NULL)) AS rn
            FROM @Records
        ) AS d
        WHERE d.rn = 1
    ) AS src
       ON  tgt.ProductionDate = src.ProductionDate
       AND tgt.[Date]         = src.[Date]
       AND tgt.Station        = src.Station
    WHEN MATCHED AND (tgt.RecordHash IS NULL OR tgt.RecordHash <> src.RecordHash) THEN UPDATE SET
        ForecastMin   = src.ForecastMin,
        ForecastMax   = src.ForecastMax,
        ForecastAvg   = src.ForecastAvg,
        NormMin       = src.NormMin,
        NormMax       = src.NormMax,
        HDD           = src.HDD,
        CDD           = src.CDD,
        RecordHash    = src.RecordHash,
        ModifiedAtUtc = SYSUTCDATETIME()
    WHEN NOT MATCHED BY TARGET THEN
        INSERT (ProductionDate, [Date], Station,
                ForecastMin, ForecastMax, ForecastAvg, NormMin, NormMax, HDD, CDD,
                RecordHash, ModifiedAtUtc)
        VALUES (src.ProductionDate, src.[Date], src.Station,
                src.ForecastMin, src.ForecastMax, src.ForecastAvg, src.NormMin, src.NormMax, src.HDD, src.CDD,
                src.RecordHash, SYSUTCDATETIME());

    SELECT @@ROWCOUNT AS RecordsProcessed;
END
GO

-- Verify
SELECT (SELECT COUNT(*) FROM arm.Endpoint WHERE [Name] = 'CityForecast16To30')      AS EndpointRow,
       OBJECT_ID('arm.CityForecast16To30', 'U')                                     AS TableId,
       TYPE_ID('arm.CityForecast16To30Tvp')                                         AS TvpId,
       OBJECT_ID('arm.usp_BulkMergeCityForecast16To30', 'P')                        AS ProcId;
GO
