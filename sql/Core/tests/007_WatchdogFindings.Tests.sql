USE [DataLoaderPlatform];
GO
-- =============================================================================
-- 007_WatchdogFindings.Tests.sql
-- Behaviour tests for core.usp_RecordWatchdogPass (sql/Core/007). The proc's
-- closure rules cannot be exercised by `dotnet test` (no SQL Server in the
-- test run), so this script is their test surface.
--
-- 🔒 ROLLBACK-ONLY. Everything runs in ONE batch inside ONE transaction that
-- is always rolled back, success or failure. It still takes locks and runs the
-- proc's writes inside that transaction, so it is a WRITE for the purposes of
-- CLAUDE.md's production rule: run it on a DEV/test copy of DataLoaderPlatform
-- with 007 deployed, never on ARMH-OPSDB01 unless specifically asked.
--
-- Scenario 28 also DROPS CK_WatchdogFinding_ResolutionReason inside the same
-- transaction (the final ROLLBACK restores it), so it holds a schema lock on
-- core.WatchdogFinding until the script ends.
--
-- Note the proc closes EVERY open finding of a checked signal that a pass does
-- not report — real ones included. That is fine here (all rolled back), and is
-- why every assertion filters to this script's own 'zzTest' keys.
--
-- Output: one 'PASS <n>' line per scenario, then 'ALL WATCHDOG PROC TESTS
-- PASSED'. Any failure THROWs 50000+<n> naming the scenario.
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @F core.WatchdogFindingType;
    DECLARE @H core.WatchdogResolutionHintType;
    DECLARE @PassId BIGINT, @Ret NVARCHAR(400), @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @All VARCHAR(200) = 'OVERDUE,MISCONFIGURED,STUCK,FAILED,DEGRADED';
    DECLARE @First DATETIME2(3), @PrevPass BIGINT;

    DECLARE @StuckOpen   UNIQUEIDENTIFIER = NEWID();   -- core.LoaderRun row stays open
    DECLARE @StuckClosed UNIQUEIDENTIFIER = NEWID();   -- core.LoaderRun row completes
    DECLARE @FailHealed  UNIQUEIDENTIFIER = NEWID();
    DECLARE @FailAged    UNIQUEIDENTIFIER = NEWID();
    DECLARE @FailInWin   UNIQUEIDENTIFIER = NEWID();
    DECLARE @FailSupp    UNIQUEIDENTIFIER = NEWID();

    DECLARE @kStuckOpen   NVARCHAR(300) = N'STUCK|'  + CONVERT(NVARCHAR(36), @StuckOpen);
    DECLARE @kStuckClosed NVARCHAR(300) = N'STUCK|'  + CONVERT(NVARCHAR(36), @StuckClosed);
    DECLARE @kFailHealed  NVARCHAR(300) = N'FAILED|' + CONVERT(NVARCHAR(36), @FailHealed);
    DECLARE @kFailAged    NVARCHAR(300) = N'FAILED|' + CONVERT(NVARCHAR(36), @FailAged);
    DECLARE @kFailInWin   NVARCHAR(300) = N'FAILED|' + CONVERT(NVARCHAR(36), @FailInWin);
    DECLARE @kFailSupp    NVARCHAR(300) = N'FAILED|' + CONVERT(NVARCHAR(36), @FailSupp);

    INSERT core.LoaderRun (RunId, StartedAtUtc, CompletedAtUtc, Success, HostName)
    VALUES (@StuckOpen,   DATEADD(HOUR, -8, @Now), NULL, NULL, N'zzTest'),
           (@StuckClosed, DATEADD(HOUR, -8, @Now), NULL, NULL, N'zzTest');

    ---------------------------------------------------------------------------
    -- 1. Overdue for 3 consecutive passes -> one open row, DetectionCount 3,
    --    FirstDetectedAtUtc unchanged.  (+ 9: identical input never makes a
    --    second open row.)
    ---------------------------------------------------------------------------
    INSERT @F VALUES (N'OVERDUE|zzTest_A', 'OVERDUE', N'zzTest_A', NULL, 'Critical', N'zzTest_A overdue', N'{"neverRun":true}', 0);

    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    IF @@TRANCOUNT <> 1 THROW 50099, 'proc left the test transaction', 1;
    SELECT @First = FirstDetectedAtUtc FROM core.WatchdogFinding WHERE FindingKey = N'OVERDUE|zzTest_A' AND ResolvedAtUtc IS NULL;
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF (SELECT COUNT(*) FROM core.WatchdogFinding WHERE FindingKey = N'OVERDUE|zzTest_A') <> 1
        THROW 50001, '1: expected exactly one row for OVERDUE|zzTest_A', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding
                   WHERE FindingKey = N'OVERDUE|zzTest_A' AND ResolvedAtUtc IS NULL
                     AND DetectionCount = 3 AND FirstDetectedAtUtc = @First AND LastPassId = @PassId)
        THROW 50001, '1: expected open, DetectionCount = 3, FirstDetectedAtUtc unchanged', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogPass WHERE PassId = @PassId AND CompletedAtUtc IS NOT NULL
                     AND OpenCount = (SELECT COUNT(*) FROM core.WatchdogFinding WHERE ResolvedAtUtc IS NULL))
        THROW 50001, '1: pass row not completed or OpenCount wrong', 1;
    PRINT 'PASS 1 + 9 (repeat detection, idempotent per key, pass row completed)';

    ---------------------------------------------------------------------------
    -- 2. Overdue loader ran; next pass is clean -> closed NotDetected.
    ---------------------------------------------------------------------------
    DELETE @F;
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding
                   WHERE FindingKey = N'OVERDUE|zzTest_A' AND ResolutionReason = 'NotDetected' AND ResolvedPassId = @PassId)
        THROW 50002, '2: expected OVERDUE|zzTest_A closed NotDetected', 1;
    PRINT 'PASS 2 (cleared -> NotDetected)';

    ---------------------------------------------------------------------------
    -- 3. Stuck query throws while a STUCK finding is open -> STUCK untouched,
    --    DEGRADED|STUCK_QUERY opened, pass Status = Degraded.
    ---------------------------------------------------------------------------
    INSERT @F VALUES (@kStuckOpen,   'STUCK', NULL, @StuckOpen,   'Warning', N'stuck', N'{}', 0),
                     (@kStuckClosed, 'STUCK', NULL, @StuckClosed, 'Warning', N'stuck', N'{}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    SET @PrevPass = @PassId;

    DELETE @F;
    INSERT @F VALUES (N'DEGRADED|STUCK_QUERY', 'DEGRADED', NULL, NULL, 'Critical', N'stuck runs (x)', N'{"checkCode":"STUCK_QUERY"}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Degraded', 'OVERDUE,MISCONFIGURED,FAILED,DEGRADED', 'STUCK', NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = @kStuckOpen AND ResolvedAtUtc IS NULL AND LastPassId = @PrevPass AND DetectionCount = 1)
        THROW 50003, '3: STUCK finding must be untouched while STUCK is degraded', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'DEGRADED|STUCK_QUERY' AND ResolvedAtUtc IS NULL)
        THROW 50003, '3: DEGRADED|STUCK_QUERY must be open', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogPass WHERE PassId = @PassId AND Status = 'Degraded' AND SignalsDegraded = 'STUCK')
        THROW 50003, '3: pass must be Degraded with SignalsDegraded = STUCK', 1;
    PRINT 'PASS 3 (degraded signal resolves nothing)';

    ---------------------------------------------------------------------------
    -- 4. Next pass, stuck query works and the run is still open -> DEGRADED
    --    closed NotDetected, STUCK still open.
    ---------------------------------------------------------------------------
    DELETE @F;
    INSERT @F VALUES (@kStuckOpen,   'STUCK', NULL, @StuckOpen,   'Warning', N'stuck', N'{}', 0),
                     (@kStuckClosed, 'STUCK', NULL, @StuckClosed, 'Warning', N'stuck', N'{}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'DEGRADED|STUCK_QUERY' AND ResolutionReason = 'NotDetected')
        THROW 50004, '4: DEGRADED|STUCK_QUERY must close NotDetected', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = @kStuckOpen AND ResolvedAtUtc IS NULL AND DetectionCount = 2)
        THROW 50004, '4: STUCK must still be open with DetectionCount = 2', 1;
    PRINT 'PASS 4 (check recovered -> DEGRADED closed, STUCK still open)';

    ---------------------------------------------------------------------------
    -- 4b. STUCK leaves the look-back: still-open run -> AgedOutUnresolved;
    --     run that completed -> NotDetected.
    ---------------------------------------------------------------------------
    UPDATE core.LoaderRun SET CompletedAtUtc = @Now, Success = 1 WHERE RunId = @StuckClosed;
    DELETE @F;
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = @kStuckOpen AND ResolutionReason = 'AgedOutUnresolved')
        THROW 50014, '4b: still-open run must close AgedOutUnresolved, never NotDetected', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = @kStuckClosed AND ResolutionReason = 'NotDetected')
        THROW 50014, '4b: completed run must close NotDetected', 1;
    PRINT 'PASS 4b (STUCK aged out vs fixed)';

    ---------------------------------------------------------------------------
    -- 5 / 6 / 6b. FAILED: hinted SelfHealed; no hint -> AgedOutUnresolved (never
    --  claim a fix nobody confirmed); healed while still in the window (arrives
    --  as a suppressed row) -> the open row closes SelfHealed, no second row.
    ---------------------------------------------------------------------------
    INSERT @F VALUES (@kFailHealed, 'FAILED', N'zzTest_A', @FailHealed, 'Warning', N'f', N'{}', 0),
                     (@kFailAged,   'FAILED', N'zzTest_A', @FailAged,   'Warning', N'f', N'{}', 0),
                     (@kFailInWin,  'FAILED', N'zzTest_A', @FailInWin,  'Warning', N'f', N'{}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    DELETE @F;
    INSERT @F VALUES (@kFailInWin, 'FAILED', N'zzTest_A', @FailInWin, 'Info', N'f', N'{}', 1);
    INSERT @H VALUES (@kFailHealed, 'SelfHealed'),
                     (@kFailAged,   'LoaderDisabled');      -- nonsense for FAILED: must be ignored
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    DELETE @H;

    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = @kFailHealed AND ResolutionReason = 'SelfHealed')
        THROW 50005, '5: hinted FAILED must close SelfHealed', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = @kFailAged AND ResolutionReason = 'AgedOutUnresolved')
        THROW 50006, '6: FAILED with no valid hint must close AgedOutUnresolved', 1;
    IF (SELECT COUNT(*) FROM core.WatchdogFinding WHERE FindingKey = @kFailInWin) <> 1
       OR NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = @kFailInWin
                      AND ResolutionReason = 'SelfHealed' AND Severity = 'Warning')
        THROW 50016, '6b: open FAILED arriving suppressed must close SelfHealed in place (one row, severity kept)', 1;
    PRINT 'PASS 5 + 6 + 6b (FAILED closure reasons)';

    ---------------------------------------------------------------------------
    -- 7. Already self-healed when first seen -> inserted resolved, Info,
    --    SelfHealed. Seen suppressed again next pass -> still ONE row.
    ---------------------------------------------------------------------------
    DELETE @F;
    INSERT @F VALUES (@kFailSupp, 'FAILED', N'zzTest_A', @FailSupp, 'Info', N'f', N'{}', 1);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF (SELECT COUNT(*) FROM core.WatchdogFinding WHERE FindingKey = @kFailSupp) <> 1
        THROW 50007, '7: a suppressed failure seen on two passes must be recorded once', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = @kFailSupp AND Severity = 'Info'
                   AND ResolutionReason = 'SelfHealed' AND ResolvedAtUtc = FirstDetectedAtUtc)
        THROW 50007, '7: expected resolved-on-insert, Info, SelfHealed', 1;
    PRINT 'PASS 7 (suppressed recorded once, already resolved)';

    ---------------------------------------------------------------------------
    -- 8. OVERDUE open, loader disabled -> LoaderDisabled; removed -> ConfigRemoved;
    --    a FAILED-only hint on OVERDUE is ignored -> NotDetected.
    ---------------------------------------------------------------------------
    DELETE @F;
    INSERT @F VALUES (N'OVERDUE|zzTest_B', 'OVERDUE', N'zzTest_B', NULL, 'Critical', N'b', N'{}', 0),
                     (N'OVERDUE|zzTest_C', 'OVERDUE', N'zzTest_C', NULL, 'Critical', N'c', N'{}', 0),
                     (N'MISCONFIGURED|zzTest_D', 'MISCONFIGURED', N'zzTest_D', NULL, 'Warning', N'd', N'{}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    DELETE @F;
    INSERT @H VALUES (N'OVERDUE|zzTest_B', 'LoaderDisabled'),
                     (N'OVERDUE|zzTest_C', 'SelfHealed'),
                     (N'MISCONFIGURED|zzTest_D', 'ConfigRemoved');
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    DELETE @H;

    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'OVERDUE|zzTest_B' AND ResolutionReason = 'LoaderDisabled')
        THROW 50008, '8: expected LoaderDisabled', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'OVERDUE|zzTest_C' AND ResolutionReason = 'NotDetected')
        THROW 50008, '8: a hint invalid for OVERDUE must fall back to NotDetected', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'MISCONFIGURED|zzTest_D' AND ResolutionReason = 'ConfigRemoved')
        THROW 50008, '8: expected ConfigRemoved', 1;
    PRINT 'PASS 8 (LoaderDisabled / ConfigRemoved / invalid hint ignored)';

    ---------------------------------------------------------------------------
    -- 13. A signal listed as BOTH checked and degraded counts as degraded:
    --     its open findings must not close. (This is how NO_LOADERS_CONFIGURED
    --     protects OVERDUE even if a caller lists it in both.)
    ---------------------------------------------------------------------------
    DELETE @F;
    INSERT @F VALUES (N'OVERDUE|zzTest_F', 'OVERDUE', N'zzTest_F', NULL, 'Critical', N'f', N'{}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    DELETE @F;
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Degraded', @All, 'OVERDUE,MISCONFIGURED', NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'OVERDUE|zzTest_F' AND ResolvedAtUtc IS NULL)
        THROW 50013, '13: a signal both checked and degraded must close nothing', 1;
    PRINT 'PASS 13 (degraded wins over checked)';

    ---------------------------------------------------------------------------
    -- 12. Primary history query failed: Status Failed, nothing checked ->
    --     nothing closes; DEGRADED|HISTORY_QUERY opened.
    ---------------------------------------------------------------------------
    INSERT @F VALUES (N'OVERDUE|zzTest_E', 'OVERDUE', N'zzTest_E', NULL, 'Critical', N'e', N'{}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    DELETE @F;
    INSERT @F VALUES (N'DEGRADED|HISTORY_QUERY', 'DEGRADED', NULL, NULL, 'Critical', N'run history (x)', N'{"checkCode":"HISTORY_QUERY"}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Failed', '', @All, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'OVERDUE|zzTest_E' AND ResolvedAtUtc IS NULL)
        THROW 50012, '12: a Failed pass must close nothing', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'DEGRADED|HISTORY_QUERY' AND ResolvedAtUtc IS NULL)
        THROW 50012, '12: DEGRADED|HISTORY_QUERY must be open', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogPass WHERE PassId = @PassId AND Status = 'Failed' AND SignalsChecked = '')
        THROW 50012, '12: pass row must be Failed with SignalsChecked empty', 1;
    PRINT 'PASS 12 (Failed pass is a heartbeat that closes nothing)';

    ---------------------------------------------------------------------------
    -- 14-19. Dispatcher signals (2026-11-27). DISPATCH_FAILED closes like FAILED:
    --  SelfHealed on hint, otherwise AgedOutUnresolved (a LoaderDisabled hint is
    --  nonsense for it and is ignored). A suppressed one never seen before is
    --  inserted already resolved, once. DISPATCHER_SILENT closes NotDetected.
    --  The CHECK must accept both codes (the first pass below inserts them).
    ---------------------------------------------------------------------------
    DECLARE @DispSignals VARCHAR(200) = 'DISPATCH_FAILED,DISPATCHER_SILENT';

    DELETE @F;
    INSERT @F VALUES (N'DISPATCH_FAILED|zzTest_heal',   'DISPATCH_FAILED',   N'zzTest_A', NULL, 'Warning', N'df', N'{}', 0),
                     (N'DISPATCH_FAILED|zzTest_aged',   'DISPATCH_FAILED',   N'zzTest_A', NULL, 'Warning', N'df', N'{}', 0),
                     (N'DISPATCH_FAILED|zzTest_disab',  'DISPATCH_FAILED',   N'zzTest_A', NULL, 'Warning', N'df', N'{}', 0),
                     (N'DISPATCHER_SILENT|zzTest_sil',  'DISPATCHER_SILENT', NULL,        NULL, 'Critical', N'ds', N'{}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @DispSignals, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF (SELECT COUNT(*) FROM core.WatchdogFinding
         WHERE FindingKey LIKE N'DISPATCH%|zzTest[_]%' AND ResolvedAtUtc IS NULL) <> 4
        THROW 50021, '19: the CHECK must accept DISPATCH_FAILED and DISPATCHER_SILENT (4 open rows expected)', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'DISPATCHER_SILENT|zzTest_sil' AND Signal = 'DISPATCHER_SILENT' AND ResolvedAtUtc IS NULL)
        THROW 50021, '19: DISPATCHER_SILENT row must be open', 1;
    PRINT 'PASS 19 (CHECK accepts DISPATCHER_SILENT / DISPATCH_FAILED)';

    DELETE @F;
    DELETE @H;
    INSERT @H VALUES (N'DISPATCH_FAILED|zzTest_heal',  'SelfHealed'),
                     (N'DISPATCH_FAILED|zzTest_disab', 'LoaderDisabled');   -- nonsense for DISPATCH_FAILED: ignored
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @DispSignals, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    DELETE @H;

    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'DISPATCH_FAILED|zzTest_heal' AND ResolutionReason = 'SelfHealed')
        THROW 50022, '14: hinted DISPATCH_FAILED must close SelfHealed', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'DISPATCH_FAILED|zzTest_aged' AND ResolutionReason = 'AgedOutUnresolved')
        THROW 50023, '15: DISPATCH_FAILED with no hint must close AgedOutUnresolved', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'DISPATCH_FAILED|zzTest_disab' AND ResolutionReason = 'AgedOutUnresolved')
        THROW 50024, '16: DISPATCH_FAILED hinted LoaderDisabled must close AgedOutUnresolved', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'DISPATCHER_SILENT|zzTest_sil' AND ResolutionReason = 'NotDetected')
        THROW 50026, '18: DISPATCHER_SILENT not re-detected must close NotDetected', 1;
    PRINT 'PASS 14 + 15 + 16 + 18 (DISPATCH_FAILED like FAILED; DISPATCHER_SILENT NotDetected)';

    -- 17. Suppressed, never seen before -> inserted already resolved, exactly one row.
    DELETE @F;
    INSERT @F VALUES (N'DISPATCH_FAILED|zzTest_supp', 'DISPATCH_FAILED', N'zzTest_A', NULL, 'Info', N'df', N'{}', 1);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @DispSignals, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF (SELECT COUNT(*) FROM core.WatchdogFinding WHERE FindingKey = N'DISPATCH_FAILED|zzTest_supp') <> 1
        THROW 50025, '17: a suppressed DISPATCH_FAILED must be recorded exactly once', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'DISPATCH_FAILED|zzTest_supp'
                   AND ResolvedAtUtc IS NOT NULL AND ResolvedAtUtc = FirstDetectedAtUtc AND ResolutionReason = 'SelfHealed')
        THROW 50025, '17: expected inserted already resolved (SelfHealed)', 1;
    PRINT 'PASS 17 (suppressed DISPATCH_FAILED inserted resolved, once)';

    ---------------------------------------------------------------------------
    -- 20-22. ADDPROC_FAILED (2026-12-01) closes like FAILED. The CHECK must
    --  accept it. A suppressed row for an OPEN key (a later attempt of the step
    --  succeeded) closes it SelfHealed (step 2b). Not re-detected with no hint,
    --  it closes AgedOutUnresolved, never NotDetected.
    ---------------------------------------------------------------------------
    DECLARE @ApSignals VARCHAR(200) = 'ADDPROC_FAILED';

    DELETE @F;
    INSERT @F VALUES (N'ADDPROC_FAILED|zzTest_A|1', 'ADDPROC_FAILED', N'zzTest_A', NULL, 'Warning', N'ap', N'{}', 0),
                     (N'ADDPROC_FAILED|zzTest_A|2', 'ADDPROC_FAILED', N'zzTest_A', NULL, 'Warning', N'ap', N'{}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @ApSignals, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF (SELECT COUNT(*) FROM core.WatchdogFinding
         WHERE FindingKey LIKE N'ADDPROC[_]FAILED|zzTest[_]A|%' AND ResolvedAtUtc IS NULL) <> 2
        THROW 50027, '20: the CHECK must accept ADDPROC_FAILED (2 open rows expected)', 1;
    PRINT 'PASS 20 (CHECK accepts ADDPROC_FAILED)';

    -- Step 1 healed (suppressed row); step 2 simply no longer detected.
    DELETE @F;
    INSERT @F VALUES (N'ADDPROC_FAILED|zzTest_A|1', 'ADDPROC_FAILED', N'zzTest_A', NULL, 'Info', N'ap healed', N'{}', 1);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @ApSignals, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'ADDPROC_FAILED|zzTest_A|1' AND ResolutionReason = 'SelfHealed')
        THROW 50028, '21: a suppressed ADDPROC_FAILED for an open key must close it SelfHealed', 1;
    IF NOT EXISTS (SELECT 1 FROM core.WatchdogFinding WHERE FindingKey = N'ADDPROC_FAILED|zzTest_A|2' AND ResolutionReason = 'AgedOutUnresolved')
        THROW 50029, '22: ADDPROC_FAILED not re-detected with no hint must close AgedOutUnresolved', 1;
    PRINT 'PASS 21 + 22 (ADDPROC_FAILED closes like FAILED)';

    ---------------------------------------------------------------------------
    -- 23-28. LoadedLater (2026-12-16, step 2e). A FAILED finding closed
    --  AgedOutUnresolved on an EARLIER pass is re-closed LoadedLater on a hint,
    --  by the hinting pass, with the age-out kept in DetailJson (23). Nothing
    --  changes while FAILED is degraded (24), for a SelfHealed row or another
    --  signal (25), or for a key detected this pass (27). An OPEN finding hinted
    --  LoadedLater closes AgedOutUnresolved and is not re-closed that same pass
    --  (26). Without LoadedLater in the CHECK, 2e does nothing and the pass still
    --  records (28). Test 23 also proves the CHECK accepts LoadedLater.
    ---------------------------------------------------------------------------
    DECLARE @LlHealed UNIQUEIDENTIFIER = NEWID();
    DECLARE @LlBlind  UNIQUEIDENTIFIER = NEWID();
    DECLARE @LlOpen   UNIQUEIDENTIFIER = NEWID();
    DECLARE @LlSeen   UNIQUEIDENTIFIER = NEWID();
    DECLARE @kLlHealed NVARCHAR(300) = N'FAILED|' + CONVERT(NVARCHAR(36), @LlHealed);
    DECLARE @kLlBlind  NVARCHAR(300) = N'FAILED|' + CONVERT(NVARCHAR(36), @LlBlind);
    DECLARE @kLlOpen   NVARCHAR(300) = N'FAILED|' + CONVERT(NVARCHAR(36), @LlOpen);
    DECLARE @kLlSeen   NVARCHAR(300) = N'FAILED|' + CONVERT(NVARCHAR(36), @LlSeen);
    DECLARE @AgedPass BIGINT;
    DECLARE @AgedAt DATETIME2(3);
    DECLARE @NoFailed VARCHAR(200) = 'OVERDUE,MISCONFIGURED,STUCK,DEGRADED';
    -- DISPATCH_FAILED checked too, so test 25 proves 2e's w.Signal = 'FAILED'
    -- rather than the @Checked join (every zzTest DISPATCH row is closed by now).
    DECLARE @AllAndDispatch VARCHAR(200) = @All + ',DISPATCH_FAILED';

    -- Open three FAILED findings, then let them leave the window un-hinted.
    DELETE @F;
    DELETE @H;
    INSERT @F VALUES (@kLlHealed, 'FAILED', N'zzTest_A', @LlHealed, 'Warning', N'f', N'{"keep":"x"}', 0),
                     (@kLlBlind,  'FAILED', N'zzTest_A', @LlBlind,  'Warning', N'f', N'{}', 0),
                     (@kLlSeen,   'FAILED', N'zzTest_A', @LlSeen,   'Warning', N'f', N'{}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    DELETE @F;
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    SET @AgedPass = @PassId;
    SELECT @AgedAt = ResolvedAtUtc
        FROM core.WatchdogFinding
        WHERE FindingKey = @kLlHealed;

    IF ((SELECT COUNT(*)
             FROM core.WatchdogFinding
             WHERE FindingKey IN (@kLlHealed, @kLlBlind, @kLlSeen)
               AND ResolutionReason = 'AgedOutUnresolved'
               AND ResolvedPassId = @AgedPass) <> 3)
        BEGIN
            THROW 50030, '23: setup: three FAILED findings must have closed AgedOutUnresolved', 1;
        END

    -- 24. Hinted while FAILED is degraded: nothing changes.
    INSERT @H VALUES (@kLlBlind, 'LoadedLater');
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Degraded', @NoFailed, 'FAILED', NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    DELETE @H;

    IF (NOT EXISTS (
            SELECT 1
                FROM core.WatchdogFinding
                WHERE FindingKey = @kLlBlind
                  AND ResolutionReason = 'AgedOutUnresolved'
                  AND ResolvedPassId = @AgedPass
        ))
        BEGIN
            THROW 50031, '24: a LoadedLater hint must change nothing while FAILED is degraded', 1;
        END
    PRINT 'PASS 24 (LoadedLater ignored while FAILED is degraded)';

    -- 23 + 25 + 27. Hinted with FAILED checked. @kLlSeen is ALSO detected this
    -- pass, so its closed row must stay as it is (2c opens a new row for it).
    -- @kFailHealed is SelfHealed (5) and DISPATCH_FAILED|zzTest_aged is
    -- AgedOutUnresolved under another signal (15): both must stay as they are.
    INSERT @F VALUES (@kLlSeen, 'FAILED', N'zzTest_A', @LlSeen, 'Warning', N'f', N'{}', 0);
    INSERT @H VALUES (@kLlHealed, 'LoadedLater'),
                     (@kLlSeen,   'LoadedLater'),
                     (@kFailHealed, 'LoadedLater'),
                     (N'DISPATCH_FAILED|zzTest_aged', 'LoadedLater');
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @AllAndDispatch, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    DELETE @H;
    DELETE @F;

    IF ((SELECT COUNT(*)
             FROM core.WatchdogFinding
             WHERE FindingKey = @kLlHealed) <> 1)
        BEGIN
            THROW 50032, '23: LoadedLater must update the row in place, not add one', 1;
        END
    IF (NOT EXISTS (
            SELECT 1
                FROM core.WatchdogFinding
                WHERE FindingKey = @kLlHealed
                  AND ResolutionReason = 'LoadedLater'
                  AND ResolvedPassId = @PassId
                  AND ResolvedAtUtc IS NOT NULL
                  AND JSON_VALUE(DetailJson, '$.agedOutPassId') = CONVERT(NVARCHAR(20), @AgedPass)
                  AND JSON_VALUE(DetailJson, '$.agedOutAtUtc') = CONVERT(VARCHAR(23), @AgedAt, 126) + 'Z'
                  AND JSON_VALUE(DetailJson, '$.keep') = N'x'
        ))
        BEGIN
            THROW 50032, '23: expected LoadedLater by this pass, age-out kept in DetailJson, original detail kept', 1;
        END
    PRINT 'PASS 23 (AgedOutUnresolved FAILED re-closed LoadedLater, history kept)';

    IF (NOT EXISTS (
            SELECT 1
                FROM core.WatchdogFinding
                WHERE FindingKey = @kFailHealed
                  AND ResolutionReason = 'SelfHealed'
        ))
        BEGIN
            THROW 50033, '25: a SelfHealed FAILED row must ignore a LoadedLater hint', 1;
        END
    IF (NOT EXISTS (
            SELECT 1
                FROM core.WatchdogFinding
                WHERE FindingKey = N'DISPATCH_FAILED|zzTest_aged'
                  AND ResolutionReason = 'AgedOutUnresolved'
        ))
        BEGIN
            THROW 50033, '25: LoadedLater applies to FAILED only', 1;
        END
    PRINT 'PASS 25 (LoadedLater touches AgedOutUnresolved FAILED rows only)';

    IF (NOT EXISTS (
            SELECT 1
                FROM core.WatchdogFinding
                WHERE FindingKey = @kLlSeen
                  AND ResolvedAtUtc IS NOT NULL
                  AND ResolutionReason = 'AgedOutUnresolved'
                  AND ResolvedPassId = @AgedPass
        ))
        BEGIN
            THROW 50034, '27: a key detected this pass must not be re-closed LoadedLater', 1;
        END
    PRINT 'PASS 27 (LoadedLater skips a key detected this pass)';

    -- 26. An OPEN finding hinted LoadedLater closes AgedOutUnresolved this pass,
    -- and only a LATER pass may re-close it LoadedLater.
    INSERT @F VALUES (@kLlOpen, 'FAILED', N'zzTest_A', @LlOpen, 'Warning', N'f', N'{}', 0);
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    DELETE @F;
    INSERT @H VALUES (@kLlOpen, 'LoadedLater');
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;

    IF (NOT EXISTS (
            SELECT 1
                FROM core.WatchdogFinding
                WHERE FindingKey = @kLlOpen
                  AND ResolutionReason = 'AgedOutUnresolved'
                  AND ResolvedPassId = @PassId
        ))
        BEGIN
            THROW 50035, '26: an OPEN finding hinted LoadedLater must close AgedOutUnresolved first', 1;
        END

    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    DELETE @H;

    IF (NOT EXISTS (
            SELECT 1
                FROM core.WatchdogFinding
                WHERE FindingKey = @kLlOpen
                  AND ResolutionReason = 'LoadedLater'
                  AND ResolvedPassId = @PassId
        ))
        BEGIN
            THROW 50035, '26: on the NEXT pass the same hint must re-close it LoadedLater', 1;
        END
    PRINT 'PASS 26 (open finding: AgedOutUnresolved first, LoadedLater only on a later pass)';

    -- 28. Guard: on a table whose CHECK lacks LoadedLater (here: dropped inside
    -- this transaction, which the final ROLLBACK restores), step 2e does nothing
    -- and the pass still records. Without the guard this pass would fail.
    ALTER TABLE core.WatchdogFinding DROP CONSTRAINT CK_WatchdogFinding_ResolutionReason;
    INSERT @H VALUES (@kLlBlind, 'LoadedLater');
    EXEC core.usp_RecordWatchdogPass @Now, N'zzTest', 'Complete', @All, NULL, NULL, @F, @H, @PassId OUTPUT, @Ret OUTPUT;
    DELETE @H;

    IF (NOT EXISTS (
            SELECT 1
                FROM core.WatchdogFinding
                WHERE FindingKey = @kLlBlind
                  AND ResolutionReason = 'AgedOutUnresolved'
                  AND ResolvedPassId = @AgedPass
        ))
        BEGIN
            THROW 50036, '28: without LoadedLater in the CHECK, step 2e must do nothing', 1;
        END
    IF (NOT EXISTS (
            SELECT 1
                FROM core.WatchdogPass
                WHERE PassId = @PassId
                  AND CompletedAtUtc IS NOT NULL
        ))
        BEGIN
            THROW 50036, '28: the pass must still record when step 2e is skipped', 1;
        END
    PRINT 'PASS 28 (step 2e waits for the CHECK; the pass still records)';

    -- The view exposes exactly the open rows.
    IF EXISTS (SELECT 1 FROM core.vw_WatchdogFinding_Open v
               JOIN core.WatchdogFinding w ON w.FindingId = v.FindingId
               WHERE w.ResolvedAtUtc IS NOT NULL)
        THROW 50020, 'view: returned a resolved finding', 1;
    PRINT 'PASS view';

    IF @Ret IS NOT NULL PRINT CONCAT('NOTE retention reported: ', @Ret);

    ROLLBACK TRANSACTION;
    PRINT 'ALL WATCHDOG PROC TESTS PASSED (rolled back)';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO
