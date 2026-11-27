-- =============================================================================
-- 009_CaptureProdBaseline.sql
-- Objects that exist in production (ARMH-OPSDB01/DataLoaderPlatform) but were
-- never in the repo. Captured from the live catalog on 2026-11-27 (read-only).
--
--   core.LoaderRun.LoaderRunId     identity column prod added to the 001 table
--   core.LoaderRun_Summary         one row per loader run (Central times)
--   core.LoaderInfo                loader id <-> name (FK target for 010)
--   core.AdditionalProcesses       post-run steps per loader
--   core.AdditionalProcesses_Log   one row per step per run
--   core.usp_RunAdditionalProcesses  the REAL body (005 only ever had a stub)
--
-- Every table is creation-guarded, so on production this script changes
-- nothing except re-issuing the proc with the body it already has. On a fresh
-- or DEV database it builds the tables the dispatcher (010) and the watchdog
-- read. BUT in this repo NOTHING writes core.LoaderRun_Summary: production's
-- own usp_BeginLoadLog / usp_CompleteLoaderRun fill it and are not captured
-- (sql/Core/002 has older versions). So on DEV the watchdog sees no runs and
-- the proc's two LoaderRun_Summary UPDATEs match nothing.
--
-- On production, re-issuing usp_RunAdditionalProcesses takes a schema lock and
-- waits behind any running post-run chain (up to 30 min for Platts), so run
-- this outside loader windows.
--
-- Run AFTER 001-008. Idempotent / re-runnable.
-- =============================================================================

USE DataLoaderPlatform;
GO

SET ANSI_NULLS ON;
GO
SET QUOTED_IDENTIFIER ON;
GO

-- On a DEV table with rows this rewrites the table and the new ids will not
-- match existing summary/log rows; harmless.
IF COL_LENGTH('core.LoaderRun', 'LoaderRunId') IS NULL
    ALTER TABLE core.LoaderRun ADD LoaderRunId INT IDENTITY(1, 1) NOT NULL;
GO

-- The PK is named here but system-named on prod, deliberately.
IF OBJECT_ID('core.LoaderRun_Summary', 'U') IS NULL
BEGIN
    CREATE TABLE core.LoaderRun_Summary
    (
        Id               INT          IDENTITY(1, 1) NOT NULL,
        LoaderRunId      INT          NOT NULL CONSTRAINT PK_LoaderRun_Summary PRIMARY KEY CLUSTERED,
        LoaderName       VARCHAR(150) NULL,
        StartTime        DATETIME     NULL,   -- US Central (prod's usp_CompleteLoaderRun converts)
        EndTime          DATETIME     NULL,
        Success          BIT          NULL,
        UnitsPass        INT          NULL,
        UnitsFail        INT          NULL,
        UnitsTotal       INT          NULL,
        TotalRecords     INT          NULL,
        HasErrors        BIT          NULL,
        AddProcRan       BIT          NULL,
        HasAddProcErrors BIT          NULL,
        AddProcPass      INT          NULL,
        AddProcFail      INT          NULL,
        AddProcStartTime DATETIME     NULL,
        AddProcEndTime   DATETIME     NULL
    );
END
GO

IF OBJECT_ID('core.LoaderInfo', 'U') IS NULL
BEGIN
    CREATE TABLE core.LoaderInfo
    (
        Id          INT           IDENTITY(1, 1) NOT NULL CONSTRAINT PK_LoaderInfo PRIMARY KEY CLUSTERED,
        Name        VARCHAR(150)  NOT NULL CONSTRAINT UK_LoaderInfo_Name UNIQUE,
        Description VARCHAR(1500) NULL
    );
END
GO

-- Names only; ids are whatever IDENTITY gives on this server. Every consumer
-- looks a loader up BY NAME. A no-op on production (all 26 verified present 2026-11-27).
INSERT core.LoaderInfo (Name)
SELECT n.Name
  FROM (VALUES ('Platts'), ('Criterion'), ('IHSPointLogic'), ('EOX'), ('OPIS'), ('AGSI'),
               ('EvolutionMarkets'), ('ICE'), ('OilX'), ('CWG'), ('Argus'), ('IIR'), ('NGX'),
               ('NGI'), ('ModernCommodities'), ('Marex'), ('CME'), ('EnergyAspects'), ('Vulcan'),
               ('StormVista'), ('Genscape'), ('EIA'), ('NUCORE'), ('GridStatusIO'), ('PJM'), ('MISO'))
       AS n (Name)
 WHERE NOT EXISTS (SELECT 1 FROM core.LoaderInfo AS li WHERE li.Name = n.Name);
GO

-- Prod also has a redundant unique index UC_AdditionalProcesses_LoaderId_ProcessOrder
-- on the PK columns; deliberately not recreated.
IF OBJECT_ID('core.AdditionalProcesses', 'U') IS NULL
BEGIN
    CREATE TABLE core.AdditionalProcesses
    (
        Id           INT           IDENTITY(1, 1) NOT NULL,
        LoaderId     INT           NOT NULL
            CONSTRAINT FK_AdditionalProcesses_LoaderInfo REFERENCES core.LoaderInfo (Id),
        ProcessText  NVARCHAR(500) NOT NULL,
        ProcessOrder SMALLINT      NOT NULL,
        Enabled      BIT           NOT NULL CONSTRAINT DF_AdditionalProcesses_Enabled DEFAULT (1),
        CONSTRAINT PK_AdditionalProcesses PRIMARY KEY CLUSTERED (LoaderId, ProcessOrder)
    );
END
GO

IF OBJECT_ID('core.AdditionalProcesses_Log', 'U') IS NULL
BEGIN
    CREATE TABLE core.AdditionalProcesses_Log
    (
        Id           INT            IDENTITY(1, 1) NOT NULL,
        LoaderRunId  INT            NULL,
        APId         INT            NULL,
        StartTime    DATETIME       NULL,
        EndTime      DATETIME       NULL,
        IsComplete   BIT            NULL,
        ErrorMessage NVARCHAR(4000) NULL
    );
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_RunAdditionalProcesses -- production's body, verbatim (2026-11-27).
-- Called by the host after every loader (SqlAdditionalProcessRunner). Runs each
-- enabled core.AdditionalProcesses row for the loader in ProcessOrder, logs
-- each to core.AdditionalProcesses_Log, and never raises: a failing step is
-- logged and the next one still runs. Totals land on core.LoaderRun_Summary.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_RunAdditionalProcesses
    @LoaderName VARCHAR(150),
    @RunId      UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @LoaderRunId INT,
            @LoaderId INT,
            @ProcessOrder SMALLINT,
            @ProcessText NVARCHAR(500),
            @APId INT,
            @LogId INT,
            @SQL NVARCHAR(MAX),
            @HasErrors BIT = 0,
            @CountPass INT = 0,
            @CountFail INT = 0

    SELECT @LoaderRunId = LoaderRunId
        FROM core.LoaderRun
        WHERE RunId = @RunId

    SELECT @LoaderId = Id
        FROM core.LoaderInfo
        WHERE Name = @LoaderName

    UPDATE core.LoaderRun_Summary
        SET AddProcStartTime = GETDATE()
        WHERE LoaderRunId = @LoaderRunId AND LoaderName = @LoaderName

    SET @ProcessOrder = 0
    WHILE EXISTS (SELECT TOP (1) 1 FROM core.AdditionalProcesses WHERE LoaderId = @LoaderId AND ProcessOrder > @ProcessOrder AND Enabled = 1)
        BEGIN
            SET @ProcessText = NULL
            SET @APId = NULL
            SELECT TOP (1)  @ProcessOrder = ProcessOrder,
                            @ProcessText = ProcessText,
                            @APId = Id
                FROM core.AdditionalProcesses
                WHERE ProcessOrder > @ProcessOrder AND LoaderId = @LoaderId AND Enabled = 1
                ORDER BY ProcessOrder ASC

            INSERT INTO core.AdditionalProcesses_Log (LoaderRunId, APId, StartTime)
                VALUES (@LoaderRunId, @APId, GETDATE())

            SET @LogId = SCOPE_IDENTITY()

            BEGIN TRY
                SET @SQL = 'EXEC ' + @ProcessText
                EXEC (@SQL)

                UPDATE core.AdditionalProcesses_Log
                    SET EndTime = GETDATE(),
                        IsComplete = 1
                    WHERE Id = @LogId

                SET @CountPass = @CountPass + 1
            END TRY
            BEGIN CATCH
                SET @HasErrors = 1

                DECLARE @ErrorMessage NVARCHAR(4000)

                SET @ErrorMessage = ERROR_MESSAGE()

                UPDATE core.AdditionalProcesses_Log
                    SET EndTime = GETDATE(),
                        IsComplete = 0,
                        ErrorMessage = LEFT(@ErrorMessage, 4000)
                    WHERE Id = @LogId

                 SET @CountFail = @CountFail + 1
            END CATCH

        END

    UPDATE core.LoaderRun_Summary
        SET AddProcRan = 1,
            HasAddProcErrors = @HasErrors,
            AddProcPass = @CountPass,
            AddProcFail = @CountFail,
            AddProcEndTime = GETDATE()
        WHERE LoaderRunId = @LoaderRunId AND LoaderName = @LoaderName

END
GO
