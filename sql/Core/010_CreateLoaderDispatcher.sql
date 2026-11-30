-- =============================================================================
-- 010_CreateLoaderDispatcher.sql
-- Database side of the loader dispatcher (DataLoader.Host.exe --dispatch).
-- Spec: docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md
--
--   core.RunRequestType / RunRequestStatus / ScheduleSource   lookups (fixed ids)
--   core.LoaderSchedule        one row per schedulable loader (+ audit trigger)
--   core.LoaderScheduleCron    one row per cron line (Central wall clock)
--   core.LoaderRunRequest      every start: Scheduled, CatchUp, OnDemand
--   core.DispatcherPass        one row per dispatcher pass (heartbeat)
--   core.usp_RequestLoaderRun  the ONLY way in for other systems (DbaAgent)
--   core.usp_Dispatcher*       what DataLoader.Host.exe --dispatch calls:
--     BeginPass, GetSchedules, RecordSlot, GetQueued, CompleteRequest (a decision
--     made before any side effect), ClaimRequest + RecordLaunch (a start: claim
--     first, start, then record what was started), GetLaunched, MarkKilled,
--     CompletePass
--   core.usp_IsLoaderRunning   APPLOCK_TEST on a loader's lock, never acquires
--
-- ⚠ TIMES ARE US CENTRAL datetimeoffset (-06:00 CST / -05:00 CDT), (0) except
-- ScheduleSourceChangedAt (3: whole seconds could land past a slot due in the same
-- second) and ProcessStartedAt (7: full Process.StartTime precision, compared
-- exactly). The offset is what keeps the repeated 01:00-02:00 hour on the fall-back day unambiguous;
-- comparisons and indexes use the instant. Older core tables keep their own
-- conventions (core.LoaderRun is UTC, core.LoaderRun_Summary is Central DATETIME).
--
-- THROW numbers 51000-51099, used so far:
--   51001-51005 usp_RequestLoaderRun        51010 usp_DispatcherRecordSlot
--   51011-51012 usp_DispatcherCompleteRequest
--   51013       trg_LoaderSchedule_Audit (LoaderId changed)
--   51014-51015 usp_DispatcherRecordLaunch
-- No grants here: DbaAgent's action/90_permissions.sql
-- grants EXECUTE on core.usp_RequestLoaderRun to DBExecutor; DBAgent reads through
-- db_datareader.
--
-- Requires 009 (core.LoaderInfo). Additive, creation-guarded, re-runnable.
--
-- SET options: core.LoaderRunRequest carries filtered indexes, so creating or
-- modifying it needs ANSI_NULLS, QUOTED_IDENTIFIER, ANSI_PADDING, ANSI_WARNINGS,
-- ARITHABORT and CONCAT_NULL_YIELDS_NULL ON and NUMERIC_ROUNDABORT OFF. An ad-hoc
-- INSERT/UPDATE on core.LoaderRunRequest from sqlcmd without -I, or from anything
-- not running with these options, fails with error 1934: go through the procs.
-- Tables are creation-guarded, so a column or constraint added after the first
-- deploy needs its own guarded ALTER block here.
-- =============================================================================

USE DataLoaderPlatform;
GO

SET ANSI_NULLS ON;
GO
SET QUOTED_IDENTIFIER ON;
GO
SET ANSI_PADDING ON;
GO
SET ANSI_WARNINGS ON;
GO
SET ARITHABORT ON;
GO
SET CONCAT_NULL_YIELDS_NULL ON;
GO
SET NUMERIC_ROUNDABORT OFF;
GO

-- ----------------------------------------------------------------------------
-- Lookups. Ids are referenced by code (DispatcherIds.cs) -- never renumber.
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.RunRequestType', 'U') IS NULL
    CREATE TABLE core.RunRequestType
    (
        RunRequestTypeId TINYINT      NOT NULL CONSTRAINT PK_RunRequestType PRIMARY KEY,
        Code             VARCHAR(20)  NOT NULL CONSTRAINT UQ_RunRequestType_Code UNIQUE,
        Description      VARCHAR(200) NOT NULL
    );
GO
MERGE core.RunRequestType AS t
USING (VALUES (1, 'Scheduled', 'A cron slot came due on time'),
              (2, 'CatchUp',   'A missed slot, run late within CatchUpMinutes or recorded as skipped'),
              (3, 'OnDemand',  'Requested through core.usp_RequestLoaderRun (DbaAgent RERUN_LOADER, or a person)'))
      AS s (Id, Code, Description)
   ON t.RunRequestTypeId = s.Id
WHEN MATCHED AND (t.Code <> s.Code OR t.Description <> s.Description)
    THEN UPDATE SET Code = s.Code, Description = s.Description
WHEN NOT MATCHED BY TARGET
    THEN INSERT (RunRequestTypeId, Code, Description) VALUES (s.Id, s.Code, s.Description);
GO

IF OBJECT_ID('core.RunRequestStatus', 'U') IS NULL
    CREATE TABLE core.RunRequestStatus
    (
        RunRequestStatusId TINYINT      NOT NULL CONSTRAINT PK_RunRequestStatus PRIMARY KEY,
        Code               VARCHAR(20)  NOT NULL CONSTRAINT UQ_RunRequestStatus_Code UNIQUE,
        Description        VARCHAR(200) NOT NULL
    );
GO
MERGE core.RunRequestStatus AS t
USING (VALUES (1, 'Queued',  'Waiting for the dispatcher'),
              (2, 'Started', 'The dispatcher started it (process or task); NOT a statement that the load worked'),
              (3, 'Skipped', 'Not started; the reason is in Detail'),
              (4, 'Failed',  'The dispatcher tried to start it and could not; never retried automatically'))
      AS s (Id, Code, Description)
   ON t.RunRequestStatusId = s.Id
WHEN MATCHED AND (t.Code <> s.Code OR t.Description <> s.Description)
    THEN UPDATE SET Code = s.Code, Description = s.Description
WHEN NOT MATCHED BY TARGET
    THEN INSERT (RunRequestStatusId, Code, Description) VALUES (s.Id, s.Code, s.Description);
GO

IF OBJECT_ID('core.ScheduleSource', 'U') IS NULL
    CREATE TABLE core.ScheduleSource
    (
        ScheduleSourceId TINYINT      NOT NULL CONSTRAINT PK_ScheduleSource PRIMARY KEY,
        Code             VARCHAR(20)  NOT NULL CONSTRAINT UQ_ScheduleSource_Code UNIQUE,
        Description      VARCHAR(200) NOT NULL
    );
GO
MERGE core.ScheduleSource AS t
USING (VALUES (1, 'TaskScheduler', 'The \DLP\ task''s own trigger runs it; the dispatcher only starts its OnDemand requests, through the task'),
              (2, 'Dispatcher',    'The dispatcher runs it from core.LoaderScheduleCron, via <Name>.cmd'))
      AS s (Id, Code, Description)
   ON t.ScheduleSourceId = s.Id
WHEN MATCHED AND (t.Code <> s.Code OR t.Description <> s.Description)
    THEN UPDATE SET Code = s.Code, Description = s.Description
WHEN NOT MATCHED BY TARGET
    THEN INSERT (ScheduleSourceId, Code, Description) VALUES (s.Id, s.Code, s.Description);
GO

-- ----------------------------------------------------------------------------
-- core.LoaderSchedule
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.LoaderSchedule', 'U') IS NULL
    CREATE TABLE core.LoaderSchedule
    (
        LoaderId                INT               NOT NULL
            CONSTRAINT PK_LoaderSchedule PRIMARY KEY
            CONSTRAINT FK_LoaderSchedule_LoaderInfo REFERENCES core.LoaderInfo (Id),
        ScheduleSourceId        TINYINT           NOT NULL
            CONSTRAINT DF_LoaderSchedule_ScheduleSourceId DEFAULT (1)
            CONSTRAINT FK_LoaderSchedule_ScheduleSource REFERENCES core.ScheduleSource (ScheduleSourceId),
        -- Set by trg_LoaderSchedule_Audit whenever ScheduleSourceId changes. The
        -- dispatcher never catches up a slot at or before it. Millisecond precision
        -- on purpose: rounding to whole seconds could push the flip time past a slot
        -- that is due in the same second.
        ScheduleSourceChangedAt DATETIMEOFFSET(3) NOT NULL
            CONSTRAINT DF_LoaderSchedule_ScheduleSourceChangedAt DEFAULT (SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'),
        TaskName                NVARCHAR(260)     NULL,
        CatchUpMinutes          INT               NOT NULL CONSTRAINT DF_LoaderSchedule_CatchUpMinutes DEFAULT (120),
        IsEnabled               BIT               NOT NULL CONSTRAINT DF_LoaderSchedule_IsEnabled DEFAULT (1),
        ModifiedBy              SYSNAME           NOT NULL CONSTRAINT DF_LoaderSchedule_ModifiedBy DEFAULT (SUSER_SNAME()),
        ModifiedAt              DATETIMEOFFSET(0) NOT NULL
            CONSTRAINT DF_LoaderSchedule_ModifiedAt DEFAULT (SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'),
        CONSTRAINT CK_LoaderSchedule_CatchUpMinutes CHECK (CatchUpMinutes BETWEEN 0 AND 1440),
        CONSTRAINT CK_LoaderSchedule_TaskNameRequired CHECK (ScheduleSourceId <> 1 OR TaskName IS NOT NULL),
        -- \DLP\ prefix (case-sensitive), then 1+ of letters, digits, space, _ and -.
        -- The dispatcher validates again before every start.
        CONSTRAINT CK_LoaderSchedule_TaskName CHECK (
            TaskName IS NULL
            OR (    LEN(TaskName) > 5
                AND LEFT(TaskName COLLATE Latin1_General_BIN2, 5) = N'\DLP\' COLLATE Latin1_General_BIN2
                AND SUBSTRING(TaskName, 6, 260) COLLATE Latin1_General_BIN2 NOT LIKE N'%[^A-Za-z0-9 _-]%'
                AND RIGHT(TaskName, 1) <> N' '))
    );
GO

CREATE OR ALTER TRIGGER core.trg_LoaderSchedule_Audit
ON core.LoaderSchedule
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    -- The UPDATE below re-fires this trigger when RECURSIVE_TRIGGERS is ON; the
    -- nest-level check stops that loop whatever the database option says.
    IF TRIGGER_NESTLEVEL(@@PROCID, 'AFTER', 'DML') > 1 RETURN;
    -- LoaderId is the join key below (and the primary key): changing it would
    -- make the audit join match nothing, silently.
    -- ANY UPDATE whose SET list names LoaderId is refused: UPDATE() is true even for
    -- a same-value or zero-row update, so scripts must never put LoaderId in a SET list.
    IF UPDATE(LoaderId)
        THROW 51013, N'core.LoaderSchedule.LoaderId cannot be changed; delete and re-insert the row.', 1;
    IF NOT EXISTS (SELECT 1 FROM inserted) RETURN;

    DECLARE @Now DATETIMEOFFSET(3) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time';

    UPDATE s
       SET ModifiedBy = SUSER_SNAME(),
           ModifiedAt = @Now,
           ScheduleSourceChangedAt = CASE WHEN i.ScheduleSourceId <> d.ScheduleSourceId
                                          THEN @Now ELSE i.ScheduleSourceChangedAt END
      FROM core.LoaderSchedule AS s
      JOIN inserted AS i ON i.LoaderId = s.LoaderId
      JOIN deleted  AS d ON d.LoaderId = s.LoaderId;
END
GO

-- ----------------------------------------------------------------------------
-- core.LoaderScheduleCron -- 5-field cron, US Central WALL CLOCK all year.
-- Validated by the dispatcher (Cronos); a bad line is skipped and reported.
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.LoaderScheduleCron', 'U') IS NULL
    CREATE TABLE core.LoaderScheduleCron
    (
        LoaderScheduleCronId INT          IDENTITY(1, 1) NOT NULL CONSTRAINT PK_LoaderScheduleCron PRIMARY KEY,
        LoaderId             INT          NOT NULL
            CONSTRAINT FK_LoaderScheduleCron_LoaderSchedule REFERENCES core.LoaderSchedule (LoaderId),
        CronExpression       VARCHAR(100) NOT NULL,
        CONSTRAINT UQ_LoaderScheduleCron UNIQUE (LoaderId, CronExpression)
    );
GO

-- ----------------------------------------------------------------------------
-- core.LoaderRunRequest
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.LoaderRunRequest', 'U') IS NULL
    CREATE TABLE core.LoaderRunRequest
    (
        RequestId          BIGINT            IDENTITY(1, 1) NOT NULL CONSTRAINT PK_LoaderRunRequest PRIMARY KEY,
        LoaderId           INT               NOT NULL
            CONSTRAINT FK_LoaderRunRequest_LoaderInfo REFERENCES core.LoaderInfo (Id),
        RunRequestTypeId   TINYINT           NOT NULL
            CONSTRAINT FK_LoaderRunRequest_RunRequestType REFERENCES core.RunRequestType (RunRequestTypeId),
        RunRequestStatusId TINYINT           NOT NULL
            CONSTRAINT DF_LoaderRunRequest_RunRequestStatusId DEFAULT (1)
            CONSTRAINT FK_LoaderRunRequest_RunRequestStatus REFERENCES core.RunRequestStatus (RunRequestStatusId),
        DueAt              DATETIMEOFFSET(0) NULL,   -- the cron slot (Scheduled/CatchUp); NULL for OnDemand
        Reason             NVARCHAR(1000)    NULL,
        RequestedBy        SYSNAME           NOT NULL CONSTRAINT DF_LoaderRunRequest_RequestedBy DEFAULT (SUSER_SNAME()),
        RequestedAt        DATETIMEOFFSET(0) NOT NULL
            CONSTRAINT DF_LoaderRunRequest_RequestedAt DEFAULT (SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'),
        ProposalId         BIGINT            NULL,   -- DBAdmin.action.Proposal.ProposalId; no FK (other database)
        StartedAt          DATETIMEOFFSET(0) NULL,   -- when it was started, skipped or failed
        Detail             NVARCHAR(2000)    NULL,
        ProcessId          INT               NULL,   -- the launcher process (source 2 only)
        -- Process.StartTime at full precision, converted to Central; the dispatcher
        -- compares it EXACTLY to detect process-id reuse.
        ProcessStartedAt   DATETIMEOFFSET(7) NULL,
        KilledAt           DATETIMEOFFSET(0) NULL,   -- set when the dispatcher killed it at its run deadline
        -- Set once by usp_DispatcherRecordLaunch, on success AND failure: what was started is
        -- recorded. (ProcessId cannot say so: a task start has none.) NULL on a Started row =
        -- claimed, then the dispatcher lost track before recording; it is never launched again.
        LaunchRecordedAt   DATETIMEOFFSET(0) NULL,
        -- Fixed at launch: start + run deadline + post-run chain budget (AdditionalProcessesTimeoutSeconds) + KillGraceMinutes as configured THEN. The
        -- run-deadline kill uses it; NULL = launched without a deadline, never killed.
        KillAfterAt        DATETIMEOFFSET(0) NULL,
        CONSTRAINT CK_LoaderRunRequest_DueAt CHECK (
               (RunRequestTypeId = 3 AND DueAt IS NULL)
            OR (RunRequestTypeId IN (1, 2) AND DueAt IS NOT NULL))
    );
GO
-- Columns added after the table's first version (a DEV copy may hold that version).
IF COL_LENGTH('core.LoaderRunRequest', 'LaunchRecordedAt') IS NULL
    ALTER TABLE core.LoaderRunRequest ADD LaunchRecordedAt DATETIMEOFFSET(0) NULL;
GO
IF COL_LENGTH('core.LoaderRunRequest', 'KillAfterAt') IS NULL
    ALTER TABLE core.LoaderRunRequest ADD KillAfterAt DATETIMEOFFSET(0) NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.LoaderRunRequest') AND name = 'UX_LoaderRunRequest_Slot')
    -- A slot is handled at most once, even across a crash and a retry.
    CREATE UNIQUE INDEX UX_LoaderRunRequest_Slot
        ON core.LoaderRunRequest (LoaderId, DueAt) WHERE DueAt IS NOT NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.LoaderRunRequest') AND name = 'UX_LoaderRunRequest_OneQueued')
    -- At most one Queued request per loader.
    CREATE UNIQUE INDEX UX_LoaderRunRequest_OneQueued
        ON core.LoaderRunRequest (LoaderId) WHERE RunRequestStatusId = 1;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.LoaderRunRequest') AND name = 'IX_LoaderRunRequest_Queue')
    CREATE INDEX IX_LoaderRunRequest_Queue
        ON core.LoaderRunRequest (RunRequestStatusId, RequestedAt);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.LoaderRunRequest') AND name = 'IX_LoaderRunRequest_History')
    CREATE INDEX IX_LoaderRunRequest_History
        ON core.LoaderRunRequest (LoaderId, RequestedAt DESC);
GO
-- An earlier version of this index (filtered without LaunchRecordedAt, no KillAfterAt) is
-- replaced; the current one is left alone.
IF EXISTS (SELECT 1 FROM sys.indexes AS i
            WHERE i.object_id = OBJECT_ID('core.LoaderRunRequest') AND i.name = 'IX_LoaderRunRequest_Launched'
              AND (   i.filter_definition NOT LIKE N'%LaunchRecordedAt%'
                   OR NOT EXISTS (SELECT 1 FROM sys.index_columns AS ic
                                    JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                                   WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id
                                     AND c.name = 'KillAfterAt')))
    DROP INDEX IX_LoaderRunRequest_Launched ON core.LoaderRunRequest;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.LoaderRunRequest') AND name = 'IX_LoaderRunRequest_Launched')
    -- Serves usp_DispatcherGetLaunched: started, launch recorded, not killed, with a process id.
    CREATE INDEX IX_LoaderRunRequest_Launched
        ON core.LoaderRunRequest (StartedAt) INCLUDE (ProcessId, ProcessStartedAt, LoaderId, KillAfterAt)
        WHERE RunRequestStatusId = 2 AND KilledAt IS NULL AND ProcessId IS NOT NULL AND LaunchRecordedAt IS NOT NULL;
GO

-- ----------------------------------------------------------------------------
-- core.DispatcherPass -- MAX(StartedAt) is the dispatcher heartbeat.
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.DispatcherPass', 'U') IS NULL
    CREATE TABLE core.DispatcherPass
    (
        PassId          BIGINT            IDENTITY(1, 1) NOT NULL CONSTRAINT PK_DispatcherPass PRIMARY KEY,
        StartedAt       DATETIMEOFFSET(0) NOT NULL,
        CompletedAt     DATETIMEOFFSET(0) NULL,
        HostName        NVARCHAR(128)     NOT NULL,
        AppVersion      VARCHAR(50)       NULL,   -- the Releases\ folder name
        RequestsCreated INT               NOT NULL CONSTRAINT DF_DispatcherPass_RequestsCreated DEFAULT (0),
        Started         INT               NOT NULL CONSTRAINT DF_DispatcherPass_Started DEFAULT (0),
        Skipped         INT               NOT NULL CONSTRAINT DF_DispatcherPass_Skipped DEFAULT (0),
        Failed          INT               NOT NULL CONSTRAINT DF_DispatcherPass_Failed DEFAULT (0),
        Killed          INT               NOT NULL CONSTRAINT DF_DispatcherPass_Killed DEFAULT (0),
        ErrorText       NVARCHAR(2000)    NULL
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.DispatcherPass') AND name = 'IX_DispatcherPass_StartedAt')
    CREATE INDEX IX_DispatcherPass_StartedAt ON core.DispatcherPass (StartedAt) INCLUDE (CompletedAt);
GO

-- ----------------------------------------------------------------------------
-- core.usp_RequestLoaderRun -- queue an on-demand run. The only entry point for
-- other systems. Returns the new request as one result set.
--   51001 neither or both of @LoaderName/@LoaderId
--   51002 unknown loader (name compared exactly: binary, same length)
--   51003 the loader has no core.LoaderSchedule row
--   51004 the loader's schedule is disabled
--   51005 the loader already has a Queued request (or kept colliding with one)
-- Does NOT check whether the loader is running (the dispatcher does).
-- Do NOT call it inside a transaction: SNAPSHOT isolation or an outer transaction
-- breaks the duplicate-key retry.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_RequestLoaderRun
    @LoaderName NVARCHAR(150)  = NULL,
    @LoaderId   INT            = NULL,
    @Reason     NVARCHAR(1000) = NULL,
    @ProposalId BIGINT         = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT OFF;   -- proc-scoped: the duplicate-key retry works even if the caller has XACT_ABORT ON

    DECLARE @Msg NVARCHAR(2048), @Id INT, @Name VARCHAR(150), @HasSchedule BIT = 0,
            @IsEnabled BIT, @NewId BIGINT, @Existing BIGINT, @Attempt INT = 0;

    IF (@LoaderName IS NULL AND @LoaderId IS NULL) OR (@LoaderName IS NOT NULL AND @LoaderId IS NOT NULL)
        THROW 51001, N'core.usp_RequestLoaderRun: pass exactly one of @LoaderName or @LoaderId.', 1;

    IF @LoaderName IS NOT NULL
        SELECT @Id = li.Id, @Name = li.Name
          FROM core.LoaderInfo AS li
         WHERE li.Name COLLATE Latin1_General_BIN2 = @LoaderName COLLATE Latin1_General_BIN2
           -- '=' ignores trailing spaces even in BIN2; the length check does not.
           AND DATALENGTH(li.Name) = DATALENGTH(CAST(@LoaderName AS VARCHAR(150)));
    ELSE
        SELECT @Id = li.Id, @Name = li.Name FROM core.LoaderInfo AS li WHERE li.Id = @LoaderId;

    IF @Id IS NULL
    BEGIN
        SET @Msg = CONCAT(N'core.usp_RequestLoaderRun: unknown loader ''',
                          COALESCE(@LoaderName, CAST(@LoaderId AS NVARCHAR(20))), N'''.');
        THROW 51002, @Msg, 1;
    END

    SELECT @HasSchedule = 1, @IsEnabled = s.IsEnabled
      FROM core.LoaderSchedule AS s
     WHERE s.LoaderId = @Id;

    IF @HasSchedule = 0
    BEGIN
        SET @Msg = CONCAT(N'core.usp_RequestLoaderRun: loader ''', @Name,
                          N''' has no core.LoaderSchedule row, so it cannot be run on demand.');
        THROW 51003, @Msg, 1;
    END

    IF @IsEnabled = 0
    BEGIN
        SET @Msg = CONCAT(N'core.usp_RequestLoaderRun: loader ''', @Name,
                          N''' is disabled in core.LoaderSchedule (IsEnabled = 0).');
        THROW 51004, @Msg, 1;
    END

    SET @ProposalId = COALESCE(@ProposalId, TRY_CAST(SESSION_CONTEXT(N'DbaAgent.ProposalId') AS BIGINT));

    -- Two attempts: if the queued request that blocked the insert was completed
    -- between the insert and the read, the second attempt can succeed.
    WHILE @NewId IS NULL AND @Attempt < 2
    BEGIN
        SET @Attempt += 1;
        BEGIN TRY
            INSERT core.LoaderRunRequest (LoaderId, RunRequestTypeId, RunRequestStatusId, Reason, RequestedBy, ProposalId)
            VALUES (@Id, 3, 1, @Reason, SUSER_SNAME(), @ProposalId);
            SET @NewId = SCOPE_IDENTITY();
        END TRY
        BEGIN CATCH
            IF XACT_STATE() = -1 THROW;
            IF ERROR_NUMBER() NOT IN (2601, 2627) THROW;

            SET @Existing = NULL;
            SELECT @Existing = r.RequestId
              FROM core.LoaderRunRequest AS r
             WHERE r.LoaderId = @Id AND r.RunRequestStatusId = 1;

            IF @Existing IS NOT NULL
            BEGIN
                SET @Msg = CONCAT(N'core.usp_RequestLoaderRun: loader ''', @Name,
                                  N''' already has a queued request (RequestId ', @Existing,
                                  N'). The dispatcher starts it within 5 minutes.');
                THROW 51005, @Msg, 1;
            END
            -- @Existing IS NULL: it was completed in between -> loop and try again.
        END CATCH
    END;

    IF @NewId IS NULL
    BEGIN
        SET @Msg = CONCAT(N'core.usp_RequestLoaderRun: loader ''', @Name,
                          N''' kept colliding with a queued request; try again.');
        THROW 51005, @Msg, 1;
    END

    SELECT r.RequestId, li.Name AS LoaderName, t.Code AS RequestType, st.Code AS Status,
           r.Reason, r.RequestedBy, r.RequestedAt, r.ProposalId
      FROM core.LoaderRunRequest AS r
      JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
      JOIN core.RunRequestType   AS t  ON t.RunRequestTypeId = r.RunRequestTypeId
      JOIN core.RunRequestStatus AS st ON st.RunRequestStatusId = r.RunRequestStatusId
     WHERE r.RequestId = @NewId;
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherBeginPass -- after the caller holds DataLoader:Dispatcher.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherBeginPass
    @HostName   NVARCHAR(128),
    @AppVersion VARCHAR(50) = NULL,
    @PassId     BIGINT      OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT core.DispatcherPass (StartedAt, HostName, AppVersion)
    VALUES (SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time', @HostName, @AppVersion);
    SET @PassId = SCOPE_IDENTITY();
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherGetSchedules -- two result sets:
--   1. every ENABLED schedule row, with the latest handled slot and any Queued request
--   2. the cron lines of enabled Dispatcher-source (2) loaders
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherGetSchedules
AS
BEGIN
    SET NOCOUNT ON;

    SELECT s.LoaderId, li.Name AS LoaderName, s.ScheduleSourceId, s.TaskName, s.CatchUpMinutes,
           s.ScheduleSourceChangedAt,
           (SELECT MAX(r.DueAt) FROM core.LoaderRunRequest AS r
             WHERE r.LoaderId = s.LoaderId AND r.DueAt IS NOT NULL)        AS LastDueAt,
           (SELECT TOP (1) r.RequestId FROM core.LoaderRunRequest AS r
             WHERE r.LoaderId = s.LoaderId AND r.RunRequestStatusId = 1)    AS QueuedRequestId
      FROM core.LoaderSchedule AS s
      JOIN core.LoaderInfo     AS li ON li.Id = s.LoaderId
     WHERE s.IsEnabled = 1
     ORDER BY li.Name;

    SELECT c.LoaderScheduleCronId, c.LoaderId, c.CronExpression
      FROM core.LoaderScheduleCron AS c
      JOIN core.LoaderSchedule     AS s ON s.LoaderId = c.LoaderId
     WHERE s.IsEnabled = 1 AND s.ScheduleSourceId = 2
     ORDER BY c.LoaderId, c.LoaderScheduleCronId;
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherRecordSlot -- record one cron slot for one loader.
-- @Outcome: 'Queued' | 'Skipped' | 'AlreadyHandled' | 'Retry'.
--   'Retry' = two duplicate-key collisions in a row: nothing was written, the
--   caller counts it as an error and the next pass recomputes the slot.
-- Callers must NOT wrap this in a transaction: XACT_ABORT ON or SNAPSHOT
-- isolation break the duplicate-key retry.
--   * a slot at or before the latest one already recorded -> AlreadyHandled
--     (also on a duplicate-key race: the unique slot index is the backstop)
--   * @Skip = 1 (missed outside the grace window) -> Skipped with @Detail
--   * the loader has a Queued ON-DEMAND request -> Skipped "covered by request <id>"
--   * the loader has a Queued SLOT (left by an earlier pass, e.g. while the loader
--     was running) -> that old slot becomes Skipped, Detail + "superseded by slot
--     <new DueAt yyyy-MM-dd HH:mm zzz>", and the new slot is Queued. The old row
--     leaves Queued BEFORE the insert (UX_LoaderRunRequest_OneQueued). If the insert
--     then collides with a request queued in between, the retry records the new
--     slot as covered by that request.
--   * otherwise -> Queued
--   51010 @RunRequestTypeId is not 1 or 2
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherRecordSlot
    @LoaderId         INT,
    @DueAt            DATETIMEOFFSET(0),
    @RunRequestTypeId TINYINT,
    @Skip             BIT            = 0,
    @Detail           NVARCHAR(2000) = NULL,
    @RequestId        BIGINT         = NULL OUTPUT,
    @Outcome          VARCHAR(20)    = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT OFF;   -- proc-scoped: the duplicate-key retry works even if the caller has XACT_ABORT ON

    IF @RunRequestTypeId NOT IN (1, 2)
        THROW 51010, N'core.usp_DispatcherRecordSlot: @RunRequestTypeId must be 1 (Scheduled) or 2 (CatchUp).', 1;

    DECLARE @Now DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
            @Queued BIGINT, @QueuedDueAt DATETIMEOFFSET(0), @Status TINYINT, @Text NVARCHAR(2000),
            @Attempt INT = 0,
            -- 'superseded by slot 2026-11-02 06:30 -06:00': style 120 starts 'yyyy-mm-dd hh:mi'.
            @Superseded NVARCHAR(60) = CONCAT(N'superseded by slot ', CONVERT(NVARCHAR(16), @DueAt, 120),
                                              N' ', DATENAME(TZOFFSET, @DueAt));

    SELECT @RequestId = NULL, @Outcome = NULL;

    WHILE @Attempt < 2
    BEGIN
        SET @Attempt += 1;

        IF EXISTS (SELECT 1 FROM core.LoaderRunRequest
                    WHERE LoaderId = @LoaderId AND DueAt IS NOT NULL AND DueAt >= @DueAt)
        BEGIN
            SET @Outcome = 'AlreadyHandled';
            RETURN;
        END

        SELECT @Queued = NULL, @QueuedDueAt = NULL;
        SELECT @Queued = RequestId, @QueuedDueAt = DueAt FROM core.LoaderRunRequest
         WHERE LoaderId = @LoaderId AND RunRequestStatusId = 1;

        IF @Skip = 1
            SELECT @Status = 3, @Text = @Detail;
        ELSE IF @Queued IS NOT NULL AND @QueuedDueAt IS NULL
            SELECT @Status = 3,
                   @Text = LEFT(CONCAT(N'covered by request ', @Queued,
                                       CASE WHEN @Detail IS NULL THEN N'' ELSE N'; ' + @Detail END), 2000);
        ELSE
            SELECT @Status = 1, @Text = @Detail;

        BEGIN TRY
            -- A Queued slot is superseded by this newer one: it leaves Queued first, or the
            -- insert below would collide with it on UX_LoaderRunRequest_OneQueued. Zero rows
            -- (it was claimed or completed meanwhile) is fine.
            IF @Status = 1 AND @Queued IS NOT NULL
                UPDATE core.LoaderRunRequest
                   SET RunRequestStatusId = 3,
                       StartedAt          = @Now,
                       Detail             = CASE WHEN Detail IS NULL THEN @Superseded
                                                 ELSE CONCAT(LEFT(Detail, 2000 - 3 - DATALENGTH(@Superseded) / 2),
                                                             N' | ', @Superseded) END
                 WHERE RequestId = @Queued
                   AND RunRequestStatusId = 1;

            INSERT core.LoaderRunRequest
                (LoaderId, RunRequestTypeId, RunRequestStatusId, DueAt, RequestedBy, StartedAt, Detail)
            VALUES
                (@LoaderId, @RunRequestTypeId, @Status, @DueAt, N'Dispatcher',
                 CASE WHEN @Status = 3 THEN @Now END, @Text);

            SET @RequestId = SCOPE_IDENTITY();
            SET @Outcome = CASE @Status WHEN 1 THEN 'Queued' ELSE 'Skipped' END;
            RETURN;
        END TRY
        BEGIN CATCH
            -- Duplicate slot: someone recorded it first -> loop and report AlreadyHandled.
            -- A Queued request appeared between the read and the insert -> loop and
            -- record the slot as covered. Anything else is a real error.
            IF XACT_STATE() = -1 THROW;
            IF ERROR_NUMBER() NOT IN (2601, 2627) THROW;
        END CATCH
    END;

    SET @Outcome = 'Retry';
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherGetQueued -- oldest first, at most @MaxRows.
-- @MaxRows NULL -> 10; below 1 -> no rows (an empty result set, same columns).
-- The schedule columns (ScheduleSourceId, TaskName, IsEnabled, CatchUpMinutes) are
-- NULL when the loader has no core.LoaderSchedule row. The dispatcher skips a
-- Queued SLOT whose DueAt + CatchUpMinutes has passed rather than start it late.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherGetQueued
    @MaxRows INT = 10
AS
BEGIN
    SET NOCOUNT ON;
    IF @MaxRows IS NULL SET @MaxRows = 10;
    IF @MaxRows < 1 SET @MaxRows = 0;
    SELECT TOP (@MaxRows)
           r.RequestId, r.LoaderId, li.Name AS LoaderName, r.RunRequestTypeId, r.DueAt, r.RequestedAt,
           s.ScheduleSourceId, s.TaskName, s.IsEnabled, s.CatchUpMinutes
      FROM core.LoaderRunRequest AS r
      JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
      LEFT JOIN core.LoaderSchedule AS s ON s.LoaderId = r.LoaderId
     WHERE r.RunRequestStatusId = 1
     ORDER BY r.RequestedAt, r.RequestId;
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherCompleteRequest -- Queued -> Skipped | Failed.
-- For a decision made BEFORE any side effect (no schedule, disabled, missed, already
-- running, bad or busy task). Only usp_DispatcherClaimRequest can make a request
-- Started; what was started is then recorded by usp_DispatcherRecordLaunch.
--   51011 @RunRequestStatusId is not 3 or 4
--   51012 the request is not Queued (already completed, or no such id)
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherCompleteRequest
    @RequestId          BIGINT,
    @RunRequestStatusId TINYINT,
    @Detail             NVARCHAR(1000) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Msg NVARCHAR(2048);

    IF @RunRequestStatusId IS NULL OR @RunRequestStatusId NOT IN (3, 4)
        THROW 51011, N'core.usp_DispatcherCompleteRequest: @RunRequestStatusId must be 3 (Skipped) or 4 (Failed); only usp_DispatcherClaimRequest starts a request.', 1;

    UPDATE core.LoaderRunRequest
       SET RunRequestStatusId = @RunRequestStatusId,
           StartedAt          = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
           -- APPEND to what RecordSlot wrote; trim the OLD text so the newest survives.
           Detail             = CASE WHEN @Detail IS NULL THEN Detail
                                     WHEN Detail IS NULL THEN LEFT(@Detail, 2000)
                                     ELSE CONCAT(LEFT(Detail, 2000 - 3 - DATALENGTH(@Detail) / 2), N' | ', @Detail) END
     WHERE RequestId = @RequestId
       AND RunRequestStatusId = 1;

    IF @@ROWCOUNT = 0
    BEGIN
        SET @Msg = CONCAT(N'core.usp_DispatcherCompleteRequest: request ', @RequestId, N' is not Queued.');
        THROW 51012, @Msg, 1;
    END
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherClaimRequest -- Queued -> Started, BEFORE the dispatcher
-- runs a task or launches a process. Detail gets 'launching' (appended to what
-- RecordSlot wrote) until usp_DispatcherRecordLaunch replaces it.
-- @Claimed = 0: the request is no longer Queued (completed elsewhere): start nothing.
-- Claiming first means a crash, or a failed write, between the start and the
-- record leaves the request Started 'launching' -- never Queued, so it is never
-- launched twice.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherClaimRequest
    @RequestId BIGINT,
    @Claimed   BIT OUTPUT
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE core.LoaderRunRequest
       SET RunRequestStatusId = 2,
           StartedAt          = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
           Detail             = CASE WHEN Detail IS NULL THEN N'launching'
                                     ELSE CONCAT(LEFT(Detail, 2000 - 3 - 9), N' | launching') END
     WHERE RequestId = @RequestId
       AND RunRequestStatusId = 1;

    SET @Claimed = CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END;
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherRecordLaunch -- what happened after usp_DispatcherClaimRequest.
-- Only a claimed, unrecorded row is touched: Started, LaunchRecordedAt IS NULL,
-- KilledAt IS NULL. It stamps LaunchRecordedAt on success AND failure, so a launch is
-- recorded exactly once -- a task start (no process id) included.
--   @Succeeded = 1: ProcessId/ProcessStartedAt are set (NULL for a task start),
--                   KillAfterAt = @KillAfterAt (NULL: never killed), and the
--                   trailing 'launching' in Detail is replaced by @Detail
--   @Succeeded = 0: -> Failed (4), 'launching' replaced by @Detail; no process, no kill time
--   @Detail: the caller sends at most 1000 chars; Detail stays within 2000 (the old text
--            is trimmed so the new survives)
--   51014 no claimed, unrecorded row matched (not claimed, already recorded, or killed)
--   51015 @Succeeded is NULL
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherRecordLaunch
    @RequestId        BIGINT,
    @Succeeded        BIT,
    @Detail           NVARCHAR(1000)    = NULL,
    @ProcessId        INT               = NULL,
    @ProcessStartedAt DATETIMEOFFSET(7) = NULL,
    @KillAfterAt      DATETIMEOFFSET(0) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Msg NVARCHAR(2048),
            @Now DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time';

    IF @Succeeded IS NULL
        THROW 51015, N'core.usp_DispatcherRecordLaunch: @Succeeded must be 0 or 1.', 1;

    UPDATE r
       SET RunRequestStatusId = CASE WHEN @Succeeded = 1 THEN 2 ELSE 4 END,
           ProcessId          = CASE WHEN @Succeeded = 1 THEN @ProcessId END,
           ProcessStartedAt   = CASE WHEN @Succeeded = 1 THEN @ProcessStartedAt END,
           KillAfterAt        = CASE WHEN @Succeeded = 1 THEN @KillAfterAt END,
           LaunchRecordedAt   = @Now,
           Detail             = CASE WHEN @Detail IS NULL THEN b.Base
                                     WHEN b.Base IS NULL THEN LEFT(@Detail, 2000)
                                     ELSE CONCAT(LEFT(b.Base, 2000 - 3 - DATALENGTH(@Detail) / 2), N' | ', @Detail) END
      FROM core.LoaderRunRequest AS r
     CROSS APPLY (SELECT Base = CASE WHEN r.Detail = N'launching' THEN NULL
                                     WHEN RIGHT(r.Detail, 12) = N' | launching'
                                          THEN LEFT(r.Detail, DATALENGTH(r.Detail) / 2 - 12)
                                     ELSE r.Detail END) AS b
     WHERE r.RequestId = @RequestId
       AND r.RunRequestStatusId = 2
       AND r.LaunchRecordedAt IS NULL
       AND r.KilledAt IS NULL;

    IF @@ROWCOUNT = 0
    BEGIN
        SET @Msg = CONCAT(N'core.usp_DispatcherRecordLaunch: request ', @RequestId,
                          N' is not a claimed request (Started, launch not yet recorded, not killed).');
        THROW 51014, @Msg, 1;
    END
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherGetLaunched -- processes the dispatcher started (launch
-- recorded, with a process id) that it has not killed, started within
-- @LookbackHours. Input to the run-deadline kill, which acts on each row's
-- KillAfterAt (fixed at launch; NULL = never killed).
-- The caller passes @LookbackHours >= the largest run deadline + kill grace (in
-- hours, rounded up), and at least 48: a process started earlier than the lookback
-- is never returned, so it is never killed.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherGetLaunched
    @LookbackHours INT = 48
AS
BEGIN
    SET NOCOUNT ON;
    SELECT r.RequestId, li.Name AS LoaderName, r.ProcessId, r.ProcessStartedAt, r.StartedAt, r.KillAfterAt
      FROM core.LoaderRunRequest AS r
      JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
     WHERE r.RunRequestStatusId = 2
       AND r.LaunchRecordedAt IS NOT NULL
       AND r.ProcessId IS NOT NULL
       AND r.KilledAt IS NULL
       AND r.StartedAt >= DATEADD(HOUR, -@LookbackHours, SYSDATETIMEOFFSET());
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherMarkKilled
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherMarkKilled
    @RequestId BIGINT,
    @Detail    NVARCHAR(1000),
    @Updated   INT = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE core.LoaderRunRequest
       SET KilledAt = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
           Detail   = CASE WHEN @Detail IS NULL THEN Detail
                           WHEN Detail IS NULL THEN LEFT(@Detail, 2000)
                           ELSE CONCAT(LEFT(Detail, 2000 - 3 - DATALENGTH(@Detail) / 2), N' | ', @Detail) END
     WHERE RequestId = @RequestId
       AND KilledAt IS NULL;
    SET @Updated = @@ROWCOUNT;
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherCompletePass -- totals, then purge old passes (bounded).
-- @RetentionDays is clamped to 1-3650 (NULL -> 1), a backstop for the C# range
-- check: a huge value would otherwise overflow DATEADD and fail the close.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherCompletePass
    @PassId          BIGINT,
    @RequestsCreated INT,
    @Started         INT,
    @Skipped         INT,
    @Failed          INT,
    @Killed          INT,
    @ErrorText       NVARCHAR(2000) = NULL,
    @RetentionDays   INT            = 30
AS
BEGIN
    SET NOCOUNT ON;
    IF @RetentionDays IS NULL OR @RetentionDays < 1 SET @RetentionDays = 1;
    IF @RetentionDays > 3650 SET @RetentionDays = 3650;

    UPDATE core.DispatcherPass
       SET CompletedAt     = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
           RequestsCreated = @RequestsCreated,
           Started         = @Started,
           Skipped         = @Skipped,
           Failed          = @Failed,
           Killed          = @Killed,
           ErrorText       = LEFT(@ErrorText, 2000)
     WHERE PassId = @PassId;

    DELETE TOP (1000) FROM core.DispatcherPass
     WHERE StartedAt < DATEADD(DAY, -@RetentionDays, SYSDATETIMEOFFSET())
       AND PassId <> @PassId;
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_IsLoaderRunning -- is a loader's DataLoader:<name> app lock held?
-- NEVER acquires. The resource name and the 'public' principal must match
-- core.usp_TryAcquireLoaderLock (sql/Core/003). APPLOCK_TEST returns 0 when the
-- lock cannot be granted to this session, i.e. another session holds it.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_IsLoaderRunning
    @LoaderName VARCHAR(150),
    @IsRunning  BIT OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET @IsRunning = CASE WHEN APPLOCK_TEST('public', N'DataLoader:' + @LoaderName, 'Exclusive', 'Session') = 0
                          THEN 1 ELSE 0 END;
END
GO
