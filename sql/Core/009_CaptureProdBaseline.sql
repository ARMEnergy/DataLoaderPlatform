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
-- nothing except re-issuing the proc. Since 2026-12-01 that is a REAL change:
-- the proc's CATCH now rolls back a failed step's transaction (see the proc's
-- header). Before that it re-issued the body production already had. On a fresh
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
-- core.usp_RunAdditionalProcesses -- production's body (captured 2026-11-27)
-- plus TWO changes, 2026-12-01:
--   1. the CATCH rolls back a step's open transaction before it logs anything;
--   2. after the LAST step, if any step failed, the proc RAISES (THROW 50001).
-- Called by the host after every loader (SqlAdditionalProcessRunner). Runs each
-- enabled core.AdditionalProcesses row for the loader in ProcessOrder and logs
-- each to core.AdditionalProcesses_Log. A failing step is logged and the next
-- one still runs. Totals land on core.LoaderRun_Summary.
--
-- Why the THROW, and why only at the end: until 2026-12-01 the proc never
-- raised, so a failed step reached nobody. The failure email and the watchdog
-- both missed it (EOX's step 1 failed on every run from 2026-11-27 without
-- anyone being told). Raising INSIDE the CATCH would stop the remaining steps
-- and skip the LoaderRun_Summary update, so the THROW comes after both. It
-- names how many steps failed and quotes the first error. The host turns it
-- into the failure email's "post-run processing" section. The loader's own
-- Success and exit code are unchanged. The watchdog's ADDPROC_FAILED signal
-- reads core.AdditionalProcesses_Log directly, so it does not depend on this
-- THROW reaching anyone.
--
-- Why the rollback: almost every Mako.dlp.merge_* step runs SET XACT_ABORT ON
-- + BEGIN TRAN. When such a step fails, control reaches this CATCH with the
-- step's transaction still open and DOOMED (XACT_STATE() = -1). Production's
-- original CATCH then UPDATEd core.AdditionalProcesses_Log, which a doomed
-- transaction refuses with error 3930. That aborted the whole batch. The real
-- error (a 547 FK violation, for Criterion from 2026-11-27) was never recorded,
-- the log row was left with EndTime NULL, the later steps never ran, and
-- LoaderRun_Summary.AddProc* was never written. The host logged only the 3930.
-- Rolling back also covers a step that LEAKS a committable transaction
-- (XACT_STATE() = 1, error 266). That step is reported as failed, so its
-- uncommitted work is discarded rather than committed half-done.
-- The host never calls this proc inside a transaction of its own, so
-- @@TRANCOUNT > 0 here can only belong to the failed step.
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
            @CountFail INT = 0,
            @ErrorMessage NVARCHAR(4000),
            @FirstFailure NVARCHAR(4000),
            @Thrown NVARCHAR(2048)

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

                -- Capture first, with the number and procedure, so the log
                -- row says WHICH error in WHICH proc (e.g. "Msg 547 ...").
                SET @ErrorMessage = LEFT(CONCAT(N'Msg ', ERROR_NUMBER(),
                                                N', Line ', ERROR_LINE(),
                                                N', Procedure ' + ERROR_PROCEDURE(),
                                                N': ', ERROR_MESSAGE()), 4000)

                -- A failed step's transaction is doomed (-1) or leaked (1);
                -- nothing can be logged until it is gone. See header.
                IF XACT_STATE() <> 0
                    ROLLBACK TRANSACTION

                UPDATE core.AdditionalProcesses_Log
                    SET EndTime = GETDATE(),
                        IsComplete = 0,
                        ErrorMessage = LEFT(@ErrorMessage, 4000)
                    WHERE Id = @LogId

                 SET @CountFail = @CountFail + 1

                IF @FirstFailure IS NULL
                    SET @FirstFailure = CONCAT(@ProcessText, N': ', @ErrorMessage)
            END CATCH

        END

    UPDATE core.LoaderRun_Summary
        SET AddProcRan = 1,
            HasAddProcErrors = @HasErrors,
            AddProcPass = @CountPass,
            AddProcFail = @CountFail,
            AddProcEndTime = GETDATE()
        WHERE LoaderRunId = @LoaderRunId AND LoaderName = @LoaderName;

    -- Every step has run and every outcome is recorded; now tell the caller.
    -- See header. 2048 is THROW's message limit.
    IF @CountFail > 0
    BEGIN
        SET @Thrown = LEFT(CONCAT(N'core.usp_RunAdditionalProcesses: ', @CountFail, N' of ',
                                  @CountPass + @CountFail, N' post-run step(s) failed for ',
                                  @LoaderName, N'. First: ', @FirstFailure), 2048);
        THROW 50001, @Thrown, 1;
    END
END
GO
