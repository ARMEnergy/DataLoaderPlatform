-- =============================================================================
-- 010_LoaderDispatcher.Tests.sql
-- Behaviour tests for sql/Core/010 (dispatcher tables, trigger and procs).
--
-- 🔒 ROLLBACK-ONLY, and still a WRITE: run on a DEV/test copy of
-- DataLoaderPlatform with 009 and 010 deployed, never on ARMH-OPSDB01 unless
-- specifically asked. One transaction, always rolled back. IDENTITY values
-- consumed inside it are not given back (gaps on DEV are expected).
--
-- XACT_ABORT is OFF on purpose: the procs under test raise errors that must be
-- caught and checked without dooming the transaction.
--
-- Output: 'PASS <n>' per scenario, then 'ALL DISPATCHER SQL TESTS PASSED'.
-- A failure THROWs 51900+<n> naming the scenario.
--
-- Single session only: the duplicate-key retry paths of usp_DispatcherRecordSlot and
-- usp_RequestLoaderRun need two sessions racing and are not reachable from here.
-- Likewise usp_IsLoaderRunning's "held by ANOTHER session -> 1" case needs two
-- sessions; it is covered by Plan 2's manual check (test 17 covers the rest).
-- =============================================================================

USE DataLoaderPlatform;
GO

SET NOCOUNT ON;
SET XACT_ABORT OFF;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;

BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @A INT, @B INT, @C INT, @D INT, @Err INT, @N INT, @Id BIGINT, @Out VARCHAR(20),
            @Old DATETIMEOFFSET(0) = '2000-01-01T00:00:00-06:00',
            @T   DATETIMEOFFSET(0) = '2026-11-02T06:00:00-06:00',
            @Old3 DATETIMEOFFSET(3) = '2000-01-01T00:00:00.000-06:00',
            @Before DATETIMEOFFSET(0), @Updated INT, @Rc INT, @Running BIT, @Running2 BIT,
            @Claimed BIT, @Id2 BIGINT, @OldPassId BIGINT,
            @LongX NVARCHAR(2000) = REPLICATE(N'x', 1995), @LongY NVARCHAR(1000) = REPLICATE(N'y', 1000);
    DECLARE @Launched TABLE (RequestId BIGINT, LoaderName NVARCHAR(200), ProcessId INT,
                             ProcessStartedAt DATETIMEOFFSET(7), StartedAt DATETIMEOFFSET(0),
                             KillAfterAt DATETIMEOFFSET(0));
    DECLARE @Q TABLE (RequestId BIGINT, LoaderId INT, LoaderName NVARCHAR(200), RunRequestTypeId TINYINT,
                      DueAt DATETIMEOFFSET(0), RequestedAt DATETIMEOFFSET(0), ScheduleSourceId TINYINT,
                      TaskName NVARCHAR(260), IsEnabled BIT, CatchUpMinutes INT);

    INSERT core.LoaderInfo (Name) VALUES ('zzDispA'); SET @A = SCOPE_IDENTITY();   -- source 1, enabled
    INSERT core.LoaderInfo (Name) VALUES ('zzDispB'); SET @B = SCOPE_IDENTITY();   -- source 2, enabled
    INSERT core.LoaderInfo (Name) VALUES ('zzDispC'); SET @C = SCOPE_IDENTITY();   -- no schedule row
    INSERT core.LoaderInfo (Name) VALUES ('zzDispD'); SET @D = SCOPE_IDENTITY();   -- disabled

    INSERT core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName) VALUES (@A, 1, N'\DLP\zz Disp-A_1');
    INSERT core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName) VALUES (@B, 2, NULL);
    INSERT core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName, IsEnabled) VALUES (@D, 1, N'\DLP\zzDispD', 0);

    -- 1. On-demand request by exact name: one Queued OnDemand row, requested by this login.
    EXEC core.usp_RequestLoaderRun @LoaderName = N'zzDispA', @Reason = N'test 1';
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE LoaderId = @A AND RunRequestTypeId = 3
                     AND RunRequestStatusId = 1 AND DueAt IS NULL AND RequestedBy = SUSER_SNAME() AND Reason = N'test 1')
        THROW 51901, '1: expected one Queued OnDemand request for zzDispA', 1;
    PRINT 'PASS 1';

    -- 2. A second request while one is Queued: 51005, and still exactly one Queued row.
    SET @Err = 0;
    BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzDispA'; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    SELECT @N = COUNT(*) FROM core.LoaderRunRequest WHERE LoaderId = @A AND RunRequestStatusId = 1;
    IF @Err <> 51005 OR @N <> 1 THROW 51902, '2: expected 51005 and one Queued row', 1;
    -- 2b. usp_DispatcherGetQueued lists the Queued request with its schedule's CatchUpMinutes.
    INSERT @Q EXEC core.usp_DispatcherGetQueued @MaxRows = 1000;
    IF NOT EXISTS (SELECT 1 FROM @Q WHERE LoaderId = @A AND RunRequestTypeId = 3 AND CatchUpMinutes = 120)
        THROW 51902, '2b: GetQueued did not list the Queued request with CatchUpMinutes 120', 1;
    -- 2c. @MaxRows NULL falls back to 10; below 1 returns no rows.
    DELETE @Q;
    INSERT @Q EXEC core.usp_DispatcherGetQueued @MaxRows = NULL;
    IF (SELECT COUNT(*) FROM @Q) > 10 THROW 51902, '2c: GetQueued @MaxRows NULL not capped at 10', 1;
    DELETE @Q;
    INSERT @Q EXEC core.usp_DispatcherGetQueued @MaxRows = 0;
    IF EXISTS (SELECT 1 FROM @Q) THROW 51902, '2d: GetQueued @MaxRows 0 returned rows', 1;
    INSERT @Q EXEC core.usp_DispatcherGetQueued @MaxRows = -5;
    IF EXISTS (SELECT 1 FROM @Q) THROW 51902, '2e: GetQueued @MaxRows -5 returned rows', 1;
    -- 2f. A loader without a schedule row: the schedule columns, CatchUpMinutes included, are NULL.
    -- (usp_RequestLoaderRun refuses such a loader, so the row is inserted directly, then closed.)
    INSERT core.LoaderRunRequest (LoaderId, RunRequestTypeId) VALUES (@C, 3);
    SET @Id = SCOPE_IDENTITY();
    INSERT @Q EXEC core.usp_DispatcherGetQueued @MaxRows = 1000;
    IF NOT EXISTS (SELECT 1 FROM @Q WHERE RequestId = @Id AND ScheduleSourceId IS NULL AND IsEnabled IS NULL
                     AND CatchUpMinutes IS NULL)
        THROW 51902, '2f: unscheduled loader''s schedule columns not NULL', 1;
    UPDATE core.LoaderRunRequest SET RunRequestStatusId = 3 WHERE RequestId = @Id;
    DELETE @Q;
    PRINT 'PASS 2';

    -- 3. Unknown name, wrong case and a trailing space are all unknown (51002).
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzNoSuchLoader'; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51002 THROW 51903, '3a: unknown name not refused with 51002', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzdispb'; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51002 THROW 51903, '3b: wrong-case name not refused with 51002', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzDispB '; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51002 THROW 51903, '3c: trailing-space name not refused with 51002', 1;
    PRINT 'PASS 3';

    -- 4. No schedule row (51003), disabled (51004), neither/both parameters (51001).
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzDispC'; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51003 THROW 51904, '4a: unscheduled loader not refused with 51003', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderId = @D; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51004 THROW 51904, '4b: disabled loader not refused with 51004', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51001 THROW 51904, '4c: no parameters not refused with 51001', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzDispB', @LoaderId = @B; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51001 THROW 51904, '4d: both parameters not refused with 51001', 1;
    PRINT 'PASS 4';

    -- 5. ProposalId from the parameter, else from SESSION_CONTEXT.
    EXEC core.usp_RequestLoaderRun @LoaderId = @B, @ProposalId = 777;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE LoaderId = @B AND RunRequestStatusId = 1 AND ProposalId = 777)
        THROW 51905, '5a: ProposalId parameter not stored', 1;
    UPDATE core.LoaderRunRequest SET RunRequestStatusId = 2 WHERE LoaderId = @B AND RunRequestStatusId = 1;
    EXEC sys.sp_set_session_context @key = N'DbaAgent.ProposalId', @value = 888;
    EXEC core.usp_RequestLoaderRun @LoaderId = @B;
    EXEC sys.sp_set_session_context @key = N'DbaAgent.ProposalId', @value = NULL;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE LoaderId = @B AND RunRequestStatusId = 1 AND ProposalId = 888)
        THROW 51905, '5b: ProposalId not taken from SESSION_CONTEXT', 1;
    UPDATE core.LoaderRunRequest SET RunRequestStatusId = 2 WHERE LoaderId = @B AND RunRequestStatusId = 1;
    PRINT 'PASS 5';

    -- 6. Trigger: ScheduleSourceChangedAt moves only when the source changes; ModifiedAt always.
    UPDATE core.LoaderSchedule SET ScheduleSourceChangedAt = @Old, ModifiedAt = @Old WHERE LoaderId = @A;
    SELECT @Before = ModifiedAt FROM core.LoaderSchedule WHERE LoaderId = @A;
    WAITFOR DELAY '00:00:01.100';
    UPDATE core.LoaderSchedule SET CatchUpMinutes = 60 WHERE LoaderId = @A;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderSchedule WHERE LoaderId = @A AND ScheduleSourceChangedAt = @Old3
                     AND ModifiedAt > @Before AND ModifiedBy = SUSER_SNAME())
        THROW 51906, '6a: non-source update moved ScheduleSourceChangedAt, or ModifiedAt/ModifiedBy not refreshed', 1;
    UPDATE core.LoaderSchedule SET ScheduleSourceId = 2 WHERE LoaderId = @A;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderSchedule WHERE LoaderId = @A AND ScheduleSourceChangedAt > @Old)
        THROW 51906, '6b: source change did not set ScheduleSourceChangedAt', 1;
    UPDATE core.LoaderSchedule SET ScheduleSourceId = 1 WHERE LoaderId = @A;
    PRINT 'PASS 6';

    -- 7. TaskName CHECKs: bad character, wrong-case prefix, prefix only, NULL on source 1.
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = N'\DLP\bad;name' WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7a: TaskName with ; accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = N'\dlp\zzDispA' WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7b: lower-case \dlp\ prefix accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = N'\DLP\' WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7c: bare \DLP\ accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = NULL WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7d: NULL TaskName on source 1 accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = N'\DLP\abc ' WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7e: TaskName with a trailing space accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = N'\DLP\Caf' + NCHAR(233) WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7f: TaskName with a non-ASCII letter accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = N'\DLP\a\b' WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7g: TaskName with a second backslash accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET CatchUpMinutes = 1441 WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7h: CatchUpMinutes 1441 accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = N'\DLP\IHS PointLogic' WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 0 OR NOT EXISTS (SELECT 1 FROM core.LoaderSchedule WHERE LoaderId = @A AND TaskName = N'\DLP\IHS PointLogic')
        THROW 51907, '7i: TaskName with an inner space refused', 1;
    PRINT 'PASS 7';

    -- 8. RecordSlot: Queued; same slot again and an earlier slot -> AlreadyHandled.
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = @T, @RunRequestTypeId = 1,
         @Detail = N'2 earlier slots folded into this one', @RequestId = @Id OUTPUT, @Outcome = @Out OUTPUT;
    IF @Out <> 'Queued' OR @Id IS NULL THROW 51908, '8a: on-time slot not Queued', 1;
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = @T, @RunRequestTypeId = 1, @RequestId = @Id OUTPUT, @Outcome = @Out OUTPUT;
    IF @Out <> 'AlreadyHandled' THROW 51908, '8b: repeated slot not AlreadyHandled', 1;
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = '2026-11-02T05:00:00-06:00', @RunRequestTypeId = 2, @RequestId = @Id OUTPUT, @Outcome = @Out OUTPUT;
    IF @Out <> 'AlreadyHandled' THROW 51908, '8c: earlier slot not AlreadyHandled', 1;
    PRINT 'PASS 8';

    -- 9. A later slot while a SLOT is Queued: the old slot is Skipped "superseded by slot <new>",
    -- the new one is Queued, and there is still exactly one Queued request.
    SELECT @Id = RequestId FROM core.LoaderRunRequest WHERE LoaderId = @B AND RunRequestStatusId = 1;
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = '2026-11-02T06:30:00-06:00', @RunRequestTypeId = 1,
         @Detail = N'2 earlier slots folded into this one', @RequestId = @Id2 OUTPUT, @Outcome = @Out OUTPUT;
    IF @Out <> 'Queued' OR @Id2 IS NULL OR @Id2 = @Id
        THROW 51909, '9a: a newer slot was not Queued over a Queued slot', 1;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND RunRequestStatusId = 3
                     AND StartedAt IS NOT NULL
                     AND Detail = N'2 earlier slots folded into this one | superseded by slot 2026-11-02 06:30 -06:00')
        THROW 51909, '9b: the old Queued slot was not Skipped as superseded', 1;
    IF (SELECT COUNT(*) FROM core.LoaderRunRequest WHERE LoaderId = @B AND RunRequestStatusId = 1) <> 1
        THROW 51909, '9c: not exactly one Queued request after superseding', 1;
    -- 9d. A skipped slot (missed) supersedes nothing: the Queued slot stays Queued.
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = '2026-11-02T06:45:00-06:00', @RunRequestTypeId = 2,
         @Skip = 1, @Detail = N'missed, outside the grace window', @Outcome = @Out OUTPUT;
    IF @Out <> 'Skipped' OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id2 AND RunRequestStatusId = 1)
        THROW 51909, '9d: a skipped slot changed the Queued slot', 1;
    -- 9e. A Queued ON-DEMAND request (zzDispA's, from scenario 1) covers the slot: Skipped "covered by request <id>".
    SELECT @Id = RequestId FROM core.LoaderRunRequest WHERE LoaderId = @A AND RunRequestStatusId = 1;
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @A, @DueAt = @T, @RunRequestTypeId = 1, @Outcome = @Out OUTPUT;
    IF @Out <> 'Skipped' OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE LoaderId = @A
         AND DueAt = @T AND RunRequestStatusId = 3 AND StartedAt IS NOT NULL
         AND Detail = CONCAT(N'covered by request ', @Id))
        THROW 51909, '9e: slot not Skipped as covered by the OnDemand request', 1;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND RunRequestStatusId = 1)
        THROW 51909, '9f: the covering OnDemand request did not stay Queued', 1;
    SET @Id = @Id2;   -- scenario 10 starts the Queued slot
    PRINT 'PASS 9';

    -- 10. Claim + RecordLaunch: Queued -> Started with its pid, kill time and LaunchRecordedAt;
    -- CompleteRequest on it -> 51012.
    EXEC core.usp_DispatcherClaimRequest @RequestId = @Id, @Claimed = @Claimed OUTPUT;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND LaunchRecordedAt IS NULL)
        THROW 51910, '10c: a claim set LaunchRecordedAt', 1;
    EXEC core.usp_DispatcherRecordLaunch @RequestId = @Id, @Succeeded = 1, @Detail = N'pid 4242',
         @ProcessId = 4242, @ProcessStartedAt = '2026-11-02T06:00:05.123-06:00',
         @KillAfterAt = '2026-11-02T07:15:05-06:00';
    IF @Claimed <> 1 OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND RunRequestStatusId = 2
                     AND ProcessId = 4242 AND StartedAt IS NOT NULL AND LaunchRecordedAt IS NOT NULL
                     AND KillAfterAt = '2026-11-02T07:15:05-06:00'
                     AND Detail = N'2 earlier slots folded into this one | pid 4242')
        THROW 51910, '10a: request not Started with pid, kill time and LaunchRecordedAt, or Detail not appended', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_DispatcherCompleteRequest @RequestId = @Id, @RunRequestStatusId = 4; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51012 THROW 51910, '10b: completing a non-Queued request not refused with 51012', 1;
    PRINT 'PASS 10';

    -- 11. Launched list, then MarkKilled removes it from the list.
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND KilledAt IS NULL)
        THROW 51911, '11a: setup', 1;
    INSERT @Launched EXEC core.usp_DispatcherGetLaunched;
    IF NOT EXISTS (SELECT 1 FROM @Launched WHERE RequestId = @Id AND ProcessId = 4242
                     AND ProcessStartedAt = '2026-11-02T06:00:05.123-06:00'
                     AND KillAfterAt = '2026-11-02T07:15:05-06:00')
        THROW 51911, '11c: GetLaunched did not list the started process with its kill time', 1;
    EXEC core.usp_DispatcherMarkKilled @RequestId = @Id, @Detail = N'killed after 75 min', @Updated = @Updated OUTPUT;
    IF @Updated <> 1 THROW 51911, '11d: MarkKilled did not report one updated row', 1;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND KilledAt IS NOT NULL
                     AND Detail = N'2 earlier slots folded into this one | pid 4242 | killed after 75 min')
        THROW 51911, '11b: MarkKilled did not record the kill', 1;
    DELETE @Launched;
    INSERT @Launched EXEC core.usp_DispatcherGetLaunched;
    IF EXISTS (SELECT 1 FROM @Launched WHERE RequestId = @Id)
        THROW 51911, '11e: GetLaunched still lists a killed process', 1;
    EXEC core.usp_DispatcherMarkKilled @RequestId = @Id, @Detail = N'again', @Updated = @Updated OUTPUT;
    IF @Updated <> 0 THROW 51911, '11f: second MarkKilled reported an update', 1;
    PRINT 'PASS 11';

    -- 12. DST fall-back: the two 01:30s are distinct slots.
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @C, @DueAt = '2026-11-01T01:30:00-05:00', @RunRequestTypeId = 1, @Skip = 1, @Detail = N'test', @Outcome = @Out OUTPUT;
    IF @Out <> 'Skipped' THROW 51912, '12a: first 01:30 not recorded', 1;
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @C, @DueAt = '2026-11-01T01:30:00-06:00', @RunRequestTypeId = 1, @Skip = 1, @Detail = N'test', @Outcome = @Out OUTPUT;
    IF @Out <> 'Skipped' THROW 51912, '12b: second 01:30 treated as the same slot', 1;
    PRINT 'PASS 12';

    -- 13. DueAt CHECK: an OnDemand row with a slot, and a Scheduled row without one, are refused.
    SET @Err = 0; BEGIN TRY INSERT core.LoaderRunRequest (LoaderId, RunRequestTypeId, DueAt) VALUES (@C, 3, @T); END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51913, '13a: OnDemand with DueAt accepted', 1;
    SET @Err = 0; BEGIN TRY INSERT core.LoaderRunRequest (LoaderId, RunRequestTypeId, RunRequestStatusId) VALUES (@C, 1, 3); END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51913, '13b: Scheduled without DueAt accepted', 1;
    PRINT 'PASS 13';

    -- 14. Pass bookkeeping.
    DECLARE @PassId BIGINT;
    EXEC core.usp_DispatcherBeginPass @HostName = N'zzHost', @AppVersion = 'zzTest', @PassId = @PassId OUTPUT;
    EXEC core.usp_DispatcherCompletePass @PassId = @PassId, @RequestsCreated = 3, @Started = 2, @Skipped = 1,
         @Failed = 0, @Killed = 1, @ErrorText = NULL;
    IF NOT EXISTS (SELECT 1 FROM core.DispatcherPass WHERE PassId = @PassId AND CompletedAt IS NOT NULL
                     AND RequestsCreated = 3 AND Started = 2 AND Skipped = 1 AND Killed = 1)
        THROW 51914, '14: pass not completed with its totals', 1;
    PRINT 'PASS 14';

    -- 15. RecordSlot refuses a request type other than 1 or 2 (51010).
    SET @Err = 0; BEGIN TRY EXEC core.usp_DispatcherRecordSlot @LoaderId = @C, @DueAt = @T, @RunRequestTypeId = 3, @Outcome = @Out OUTPUT; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51010 THROW 51915, '15: RecordSlot with type 3 not refused with 51010', 1;
    PRINT 'PASS 15';

    -- 16. CompleteRequest refuses a status other than 3 or 4 (51011): only the claim starts a request.
    SET @Err = 0; BEGIN TRY EXEC core.usp_DispatcherCompleteRequest @RequestId = 0, @RunRequestStatusId = 1; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51011 THROW 51916, '16a: CompleteRequest with status 1 not refused with 51011', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_DispatcherCompleteRequest @RequestId = 0, @RunRequestStatusId = 2; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51011 THROW 51916, '16b: CompleteRequest with status 2 (Started) not refused with 51011', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_DispatcherCompleteRequest @RequestId = 0, @RunRequestStatusId = NULL; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51011 THROW 51916, '16c: CompleteRequest with a NULL status not refused with 51011', 1;
    PRINT 'PASS 16';

    -- 17. usp_IsLoaderRunning. APPLOCK_TEST returns 1 ("can be granted") for the session
    -- that already holds the lock, so the proc reports 0 here even while zzDispA's lock is
    -- held: this single session cannot show "held by another session -> 1" (Plan 2's
    -- manual check does). It proves the proc runs, never acquires, and reports 0 for a
    -- free name. Results are captured before the release so a failure cannot leave the
    -- session lock behind.
    EXEC @Rc = sys.sp_getapplock @Resource = N'DataLoader:zzDispA', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
    EXEC core.usp_IsLoaderRunning @LoaderName = 'zzDispA', @IsRunning = @Running OUTPUT;
    EXEC sys.sp_releaseapplock @Resource = N'DataLoader:zzDispA', @LockOwner = 'Session';
    EXEC core.usp_IsLoaderRunning @LoaderName = 'zzDispNobodyHoldsThis', @IsRunning = @Running2 OUTPUT;
    IF @Rc NOT IN (0, 1) THROW 51917, '17a: could not take the app lock for the test', 1;
    IF @Running <> 0 THROW 51917, '17b: same-session lock reported as running by another session', 1;
    IF @Running2 <> 0 THROW 51917, '17c: a free loader name reported as running', 1;
    PRINT 'PASS 17';

    -- 18. ClaimRequest: Queued -> Started, StartedAt set, 'launching' appended to RecordSlot's Detail.
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = '2026-11-03T06:00:00-06:00', @RunRequestTypeId = 1,
         @Detail = N'folded', @RequestId = @Id OUTPUT, @Outcome = @Out OUTPUT;
    IF @Out <> 'Queued' THROW 51918, '18a: setup slot not Queued', 1;
    EXEC core.usp_DispatcherClaimRequest @RequestId = @Id, @Claimed = @Claimed OUTPUT;
    IF @Claimed <> 1 OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id
                     AND RunRequestStatusId = 2 AND StartedAt IS NOT NULL AND ProcessId IS NULL
                     AND Detail = N'folded | launching')
        THROW 51918, '18b: claim did not set Started with Detail ''folded | launching''', 1;
    PRINT 'PASS 18';

    -- 19. A second claim of the same request: @Claimed = 0, row unchanged.
    EXEC core.usp_DispatcherClaimRequest @RequestId = @Id, @Claimed = @Claimed OUTPUT;
    IF @Claimed <> 0 OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id
                     AND RunRequestStatusId = 2 AND Detail = N'folded | launching')
        THROW 51919, '19: second claim reported claimed, or changed the row', 1;
    PRINT 'PASS 19';

    -- 20. RecordLaunch success: pid and start time set, 'launching' replaced by @Detail.
    EXEC core.usp_DispatcherRecordLaunch @RequestId = @Id, @Succeeded = 1, @Detail = N'pid 5151 (no job)',
         @ProcessId = 5151, @ProcessStartedAt = '2026-11-03T06:00:04.1234567-06:00';
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND RunRequestStatusId = 2
                     AND ProcessId = 5151 AND ProcessStartedAt = '2026-11-03T06:00:04.1234567-06:00'
                     AND Detail = N'folded | pid 5151 (no job)')
        THROW 51920, '20: RecordLaunch success did not record pid, start time and Detail', 1;
    PRINT 'PASS 20';

    -- 21. RecordLaunch on a row that is not claimed: a Queued one, and the one already recorded -> 51014.
    EXEC core.usp_RequestLoaderRun @LoaderId = @B;
    SELECT @Id2 = RequestId FROM core.LoaderRunRequest WHERE LoaderId = @B AND RunRequestStatusId = 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_DispatcherRecordLaunch @RequestId = @Id2, @Succeeded = 1, @ProcessId = 1; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51014 OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id2 AND RunRequestStatusId = 1 AND ProcessId IS NULL)
        THROW 51921, '21a: RecordLaunch on a Queued request not refused with 51014', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_DispatcherRecordLaunch @RequestId = @Id, @Succeeded = 0, @Detail = N'x'; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51014 OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND RunRequestStatusId = 2 AND ProcessId = 5151)
        THROW 51921, '21b: second RecordLaunch on a recorded request not refused with 51014', 1;
    PRINT 'PASS 21';

    -- 22. Claim, then RecordLaunch failure -> Failed with the message, no pid.
    EXEC core.usp_DispatcherClaimRequest @RequestId = @Id2, @Claimed = @Claimed OUTPUT;
    IF @Claimed <> 1 OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id2 AND Detail = N'launching')
        THROW 51922, '22a: claim of an OnDemand request did not set Detail ''launching''', 1;
    EXEC core.usp_DispatcherRecordLaunch @RequestId = @Id2, @Succeeded = 0, @Detail = N'Win32Exception: boom',
         @ProcessId = 99, @ProcessStartedAt = '2026-11-03T06:00:00-06:00', @KillAfterAt = '2026-11-03T07:00:00-06:00';
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id2 AND RunRequestStatusId = 4
                     AND ProcessId IS NULL AND ProcessStartedAt IS NULL AND KillAfterAt IS NULL
                     AND LaunchRecordedAt IS NOT NULL AND Detail = N'Win32Exception: boom')
        THROW 51922, '22b: RecordLaunch failure did not mark the request Failed (no pid, no kill time, launch recorded)', 1;
    PRINT 'PASS 22';

    -- 23. A TASK start (no process id) is recorded exactly once: a second RecordLaunch -> 51014,
    -- row unchanged; GetLaunched does not list it (nothing to kill).
    EXEC core.usp_RequestLoaderRun @LoaderId = @B;
    SELECT @Id = RequestId FROM core.LoaderRunRequest WHERE LoaderId = @B AND RunRequestStatusId = 1;
    EXEC core.usp_DispatcherClaimRequest @RequestId = @Id, @Claimed = @Claimed OUTPUT;
    EXEC core.usp_DispatcherRecordLaunch @RequestId = @Id, @Succeeded = 1, @Detail = N'task accepted: \DLP\zzDispB';
    IF @Claimed <> 1 OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND RunRequestStatusId = 2
                     AND ProcessId IS NULL AND KillAfterAt IS NULL AND LaunchRecordedAt IS NOT NULL
                     AND Detail = N'task accepted: \DLP\zzDispB')
        THROW 51923, '23a: task start not recorded as Started with LaunchRecordedAt and no pid', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_DispatcherRecordLaunch @RequestId = @Id, @Succeeded = 0, @Detail = N'x'; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51014 OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND RunRequestStatusId = 2
                     AND Detail = N'task accepted: \DLP\zzDispB')
        THROW 51923, '23b: second RecordLaunch on a task start not refused with 51014, or the row changed', 1;
    DELETE @Launched;
    INSERT @Launched EXEC core.usp_DispatcherGetLaunched;
    IF EXISTS (SELECT 1 FROM @Launched WHERE RequestId = @Id)
        THROW 51923, '23c: GetLaunched lists a task start', 1;
    PRINT 'PASS 23';

    -- 24. RecordLaunch with @Succeeded NULL -> 51015.
    SET @Err = 0; BEGIN TRY EXEC core.usp_DispatcherRecordLaunch @RequestId = @Id, @Succeeded = NULL; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51015 THROW 51924, '24: RecordLaunch with @Succeeded NULL not refused with 51015', 1;
    PRINT 'PASS 24';

    -- 25. Detail near 2000 chars stays within 2000 through Claim and RecordLaunch, keeping the newest text.
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = '2026-11-04T06:00:00-06:00', @RunRequestTypeId = 1,
         @Detail = @LongX, @RequestId = @Id OUTPUT, @Outcome = @Out OUTPUT;
    IF @Out <> 'Queued' THROW 51925, '25a: setup slot not Queued', 1;
    EXEC core.usp_DispatcherClaimRequest @RequestId = @Id, @Claimed = @Claimed OUTPUT;
    IF @Claimed <> 1 OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id
                     AND DATALENGTH(Detail) / 2 <= 2000 AND RIGHT(Detail, 12) = N' | launching')
        THROW 51925, '25b: claim let Detail pass 2000 chars, or lost ''launching''', 1;
    EXEC core.usp_DispatcherRecordLaunch @RequestId = @Id, @Succeeded = 1, @Detail = @LongY,
         @ProcessId = 6161, @ProcessStartedAt = '2026-11-04T06:00:03.5-06:00', @KillAfterAt = '2026-11-04T07:15:03-06:00';
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id
                     AND DATALENGTH(Detail) / 2 <= 2000 AND LEFT(Detail, 1) = N'x'
                     AND RIGHT(Detail, 1003) = N' | ' + @LongY AND Detail NOT LIKE N'%launching%')
        THROW 51925, '25c: RecordLaunch let Detail pass 2000 chars, or did not keep the new text whole', 1;
    PRINT 'PASS 25';

    -- 26. CompletePass clamps @RetentionDays to 3650: a huge value purges a 2000-01-01 pass instead of
    -- overflowing DATEADD and failing the close.
    INSERT core.DispatcherPass (StartedAt, HostName) VALUES ('2000-01-01T00:00:00-06:00', N'zzOldHost');
    SET @OldPassId = SCOPE_IDENTITY();
    EXEC core.usp_DispatcherCompletePass @PassId = @PassId, @RequestsCreated = 0, @Started = 0, @Skipped = 0,
         @Failed = 0, @Killed = 0, @RetentionDays = 2147483647;
    IF EXISTS (SELECT 1 FROM core.DispatcherPass WHERE PassId = @OldPassId)
        THROW 51926, '26a: a pass older than 3650 days survived @RetentionDays = 2147483647', 1;
    IF NOT EXISTS (SELECT 1 FROM core.DispatcherPass WHERE PassId = @PassId AND CompletedAt IS NOT NULL)
        THROW 51926, '26b: the current pass was purged or not completed', 1;
    PRINT 'PASS 26';

    -- 27. Trigger: LoaderId cannot be changed (51013). Last: an error inside a trigger ALWAYS
    -- dooms the transaction (triggers run with XACT_ABORT ON), so this scenario must stay
    -- last; the CATCH still reads ERROR_NUMBER and only PRINT/ROLLBACK follow.
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET LoaderId = @C WHERE LoaderId = @D; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51013 THROW 51927, '27: UPDATE of LoaderId not refused with 51013', 1;
    PRINT 'PASS 27';

    ROLLBACK TRANSACTION;
    PRINT 'ALL DISPATCHER SQL TESTS PASSED';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    EXEC sys.sp_set_session_context @key = N'DbaAgent.ProposalId', @value = NULL;
    THROW;
END CATCH
GO
