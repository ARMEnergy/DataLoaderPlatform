USE [Mako];
GO

-- =====================================================================================
-- Gaslytics - Mako + DataLoaderPlatform: SWITCH 2 of 2 - enable the merge step and run the overnight
-- catch-up (design §9 step 8.6; §8.2)
--
-- WHERE IT RUNS    ARMH-OPSDB01: Mako, then DataLoaderPlatform, then Mako. 🔒 PROD write: owner only.
-- ORDER (§9)       Step 8.6, the switch evening, after 2026-12-18_MakoGaslyticsSwitchLegacyOff.sql (8.1),
--                  H2a (8.2), H2b (8.3), H3 (8.4) and H4b (8.5). Then H5
--                  2026-12-16_MakoGaslyticsGhostSweep.sql (8.7; it refuses until the merge has caught
--                  up), the step 9 checks, and the step 10 config release.
-- WHAT IT CHANGES  1. [DataLoaderPlatform] ONE transaction: core.AdditionalProcesses
--                     'Mako.DLP.merge_gaslytics' (Gaslytics, ProcessOrder 1) Enabled 0 -> 1.
--                  2. [Mako] the catch-up (~204M flow rows into the rebuilt V1, O8): EXEC
--                     Mako.DLP.merge_gaslytics @MaxSeconds = @PerCallSeconds, @CaughtUp = @CaughtUp
--                     OUTPUT, repeated until @CaughtUp = 1 or @MaxTotalSeconds (28800, overnight) is
--                     spent. @CaughtUp NULL means a scheduled run holds the proc's applock: wait 30 s and
--                     retry. Each call commits its own batches, so stopping the script loses nothing.
--                  Prints the step before -> after, progress after every call, and the result.
-- GUARD            Refuses, changing nothing, if: a transaction is already open in this session; a
--                  row 63, 64 or 65 is missing, renamed or still active (run SwitchLegacyOff first); a
--                  script between the two switches has not completed, judged by what it leaves behind:
--                    H2b  vendor.Gaslytics_Pipeline_Flows_Old exists, vendor.Gaslytics_Pipeline_Flows_New
--                         does not, V1 has IsDLP, the legacy V2 proc carries "(Gaslytics H2b";
--                    H3   DLP.merge_gaslytics with its @CaughtUp OUTPUT parameter (a proc created before
--                         2026-12-18 lacks it: re-run sql/Gaslytics/005);
--                    H4b  vendor.v_Gaslytics_Pipeline_Flows and _V2 carry "(Gaslytics H4b)";
--                  or the step row is missing in DataLoaderPlatform.
-- NOT CAUGHT UP    When the budget ends first the script says so. That is NOT an error (O8 fallback):
--                  the scheduled step continues (900 s per run) between nights; re-run this script the
--                  next night to finish. Rows from V2 and V1 stay readable throughout.
-- RE-RUNNABLE      Yes. The step stays enabled; a caught-up merge returns after one call.
-- REVERT           2026-12-18_MakoGaslyticsSwitchBack.sql.
-- SETTINGS         @MaxTotalSeconds and @PerCallSeconds in the first batch (carried to the later
--                  batches through SESSION_CONTEXT; cleared at the end).
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 1 [Mako]. Settings and guards (read-only).
-- -------------------------------------------------------------------------------------
-- ⚠ SETTINGS
DECLARE @MaxTotalSeconds INT = 28800,  -- catch-up budget of DLP.merge_gaslytics: overnight (design §9 step 8.6)
        @PerCallSeconds  INT = 900;    -- @MaxSeconds of each call; progress is printed between calls

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX);

DECLARE @Rows TABLE
(
    Id       INT           NOT NULL PRIMARY KEY,
    Name     NVARCHAR(200) NOT NULL,
    IsActive BIT           NULL
);

INSERT INTO @Rows (Id, Name)
    VALUES (63, N'Gaslytics 14-day Ahead'),
           (64, N'Gaslytics Market Balances'),
           (65, N'Gaslytics Pipeline Flows');

-- What each script between the switches leaves behind. Kind: T table exists; NX object does NOT exist;
-- P proc exists; C column Detail exists; DF the module's text contains Detail; OP the proc has OUTPUT
-- BIT parameter Detail.
DECLARE @Need TABLE
(
    Hotfix     NVARCHAR(100) NOT NULL,
    Kind       VARCHAR(2)    NOT NULL,
    ObjectName NVARCHAR(256) NOT NULL,
    Detail     NVARCHAR(128) NULL
);

INSERT INTO @Need (Hotfix, Kind, ObjectName, Detail)
    VALUES (N'H2b 2026-12-16_MakoGaslyticsPipelineFlowsSwap.sql',    'T',  N'vendor.Gaslytics_Pipeline_Flows_Old',                   NULL),
           (N'H2b 2026-12-16_MakoGaslyticsPipelineFlowsSwap.sql',    'NX', N'vendor.Gaslytics_Pipeline_Flows_New',                   N'(still present: not swapped)'),
           (N'H2b 2026-12-16_MakoGaslyticsPipelineFlowsSwap.sql',    'C',  N'vendor.Gaslytics_Pipeline_Flows',                       N'IsDLP'),
           (N'H2b 2026-12-16_MakoGaslyticsPipelineFlowsSwap.sql',    'DF', N'staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2',   N'(Gaslytics H2b'),
           (N'H3 sql/Gaslytics/005_MergeGaslyticsToMako.sql',        'P',  N'DLP.merge_gaslytics',                                   NULL),
           (N'H3 sql/Gaslytics/005_MergeGaslyticsToMako.sql',        'OP', N'DLP.merge_gaslytics',                                   N'@CaughtUp'),
           (N'H4b 2026-12-16_MakoGaslyticsViewsPipelineFlows.sql',   'DF', N'vendor.v_Gaslytics_Pipeline_Flows',                     N'(Gaslytics H4b)'),
           (N'H4b 2026-12-16_MakoGaslyticsViewsPipelineFlows.sql',   'DF', N'vendor.v_Gaslytics_Pipeline_Flows_V2',                  N'(Gaslytics H4b)');

IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
    END

IF (@MaxTotalSeconds IS NULL OR @MaxTotalSeconds < 1 OR @PerCallSeconds IS NULL OR @PerCallSeconds < 1)
    BEGIN
        SET @Problems += N' @MaxTotalSeconds and @PerCallSeconds must be positive.';
    END

UPDATE r
    SET r.IsActive = a.IsActive
    FROM @Rows AS r
        JOIN vendor.API_Info AS a
            ON a.Id = r.Id;

SELECT @Bad = STRING_AGG(CAST(CONCAT(r.Id, N' (expected ''', r.Name, N''', found ',
                                     ISNULL(N'''' + CONVERT(NVARCHAR(200), a.Name) + N'''', N'no row'), N')') AS NVARCHAR(MAX)), N'; ')
    FROM @Rows AS r
        LEFT JOIN vendor.API_Info AS a
            ON a.Id = r.Id
    WHERE a.Id IS NULL
       OR ISNULL(CONVERT(NVARCHAR(200), a.Name), N'') COLLATE DATABASE_DEFAULT <> r.Name;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' vendor.API_Info row missing or renamed (an Id re-used?): ', LEFT(@Bad, 1500), N'.');
    END

SET @Bad = NULL;

SELECT @Bad = STRING_AGG(CONCAT(r.Id, N' ', r.Name), N'; ')
    FROM @Rows AS r
    WHERE r.IsActive = 1;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Legacy rows still active (run 2026-12-18_MakoGaslyticsSwitchLegacyOff.sql first): ', @Bad, N'.');
    END

SET @Bad = NULL;

SELECT @Bad = STRING_AGG(CAST(CONCAT(n.Hotfix, N': ', n.ObjectName, ISNULL(N' ' + n.Detail, N'')) AS NVARCHAR(MAX)), N'; ')
    FROM @Need AS n
    WHERE (n.Kind = 'T' AND OBJECT_ID(n.ObjectName, N'U') IS NULL)
       OR (n.Kind = 'NX' AND OBJECT_ID(n.ObjectName) IS NOT NULL)
       OR (n.Kind = 'P' AND OBJECT_ID(n.ObjectName, N'P') IS NULL)
       OR (n.Kind = 'C' AND COL_LENGTH(n.ObjectName, n.Detail) IS NULL)
       OR (n.Kind = 'DF'
           AND NOT EXISTS (
                   SELECT 1
                       FROM sys.sql_modules AS m
                       WHERE m.object_id = OBJECT_ID(n.ObjectName)
                         AND m.definition COLLATE DATABASE_DEFAULT LIKE N'%' + n.Detail + N'%'
               ))
       OR (n.Kind = 'OP'
           AND NOT EXISTS (
                   SELECT 1
                       FROM sys.parameters AS p
                       WHERE p.object_id = OBJECT_ID(n.ObjectName, N'P')
                         AND p.name COLLATE DATABASE_DEFAULT = n.Detail
                         AND p.is_output = 1
                         AND TYPE_NAME(p.user_type_id) = N'bit'
               ));

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Not completed yet (run the named script first, §9 steps 8.2-8.5): ', LEFT(@Bad, 2500), N'.');
    END

-- The step row, read from DataLoaderPlatform (dynamic: the database is checked first).
DROP TABLE IF EXISTS #SwitchSteps;

CREATE TABLE #SwitchSteps
(
    ProcessText  NVARCHAR(500) COLLATE DATABASE_DEFAULT NOT NULL,
    ProcessOrder SMALLINT      NOT NULL,
    Enabled      BIT           NOT NULL
);

IF (DB_ID(N'DataLoaderPlatform') IS NULL)
    BEGIN
        SET @Problems += N' Database DataLoaderPlatform is not on this server.';
    END
ELSE
    BEGIN
        INSERT INTO #SwitchSteps (ProcessText, ProcessOrder, Enabled)
            EXEC sp_executesql
                N'SELECT ap.ProcessText, ap.ProcessOrder, ap.Enabled
                      FROM DataLoaderPlatform.core.AdditionalProcesses AS ap
                          JOIN DataLoaderPlatform.core.LoaderInfo AS li
                              ON li.Id = ap.LoaderId
                      WHERE li.Name = @Loader;',
                N'@Loader NVARCHAR(150)',
                @Loader = N'Gaslytics';

        IF (NOT EXISTS (
                SELECT 1
                    FROM #SwitchSteps AS s
                    WHERE s.ProcessText = N'Mako.DLP.merge_gaslytics'
                      AND s.ProcessOrder = 1
            ))
            BEGIN
                SET @Problems += N' DataLoaderPlatform.core.AdditionalProcesses has no Gaslytics row ''Mako.DLP.merge_gaslytics'' at ProcessOrder 1 (run sql/Core/hotfixes/2026-12-16_AddGaslytics.sql).';
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'Gaslytics SwitchDlpOn refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        -- Carried to the later batches (variables do not survive GO).
        EXEC sp_set_session_context @key = N'DLPSwitch.PerCallSeconds', @value = @PerCallSeconds;
        EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_gaslytics', @value = @MaxTotalSeconds;

        PRINT N'Gaslytics SwitchDlpOn: guards passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 2 [DataLoaderPlatform]. Enable the step: ONE transaction.
-- -------------------------------------------------------------------------------------
USE [DataLoaderPlatform];
GO

SET XACT_ABORT ON;

DECLARE @ToChange INT,
        @Changed  INT,
        @Refused  BIT            = 0,
        @Report   NVARCHAR(MAX),
        @Msg      NVARCHAR(2048);

DECLARE @Steps TABLE
(
    ProcessText  NVARCHAR(500) NOT NULL PRIMARY KEY,
    ProcessOrder SMALLINT      NOT NULL,
    WasEnabled   BIT           NULL,
    NowEnabled   BIT           NULL
);

INSERT INTO @Steps (ProcessText, ProcessOrder)
    VALUES (N'Mako.DLP.merge_gaslytics', 1);

UPDATE s
    SET s.WasEnabled = ap.Enabled
    FROM @Steps AS s
        JOIN core.AdditionalProcesses AS ap
            ON  ap.ProcessText COLLATE DATABASE_DEFAULT = s.ProcessText
            AND ap.ProcessOrder = s.ProcessOrder
        JOIN core.LoaderInfo AS li
            ON  li.Id = ap.LoaderId
            AND li.Name = 'Gaslytics';

SELECT @ToChange = COUNT(*)
    FROM @Steps AS s
    WHERE s.WasEnabled = 0;

IF (@@TRANCOUNT > 0
    OR EXISTS (
            SELECT 1
                FROM @Steps AS s
                WHERE s.WasEnabled IS NULL
        ))
    BEGIN
        SET @Refused = 1;

        RAISERROR(N'Gaslytics SwitchDlpOn refused in DataLoaderPlatform, nothing changed: a transaction is open in this session, or the step row is missing.', 16, 1);
    END
ELSE IF (@ToChange > 0)
    BEGIN
        BEGIN TRY
            BEGIN TRANSACTION;

            UPDATE ap
                SET ap.Enabled = 1
                FROM core.AdditionalProcesses AS ap
                    JOIN core.LoaderInfo AS li
                        ON  li.Id = ap.LoaderId
                        AND li.Name = 'Gaslytics'
                    JOIN @Steps AS s
                        ON  s.ProcessText = ap.ProcessText COLLATE DATABASE_DEFAULT
                        AND s.ProcessOrder = ap.ProcessOrder
                WHERE ap.Enabled = 0;

            SET @Changed = @@ROWCOUNT;

            IF (@Changed <> @ToChange)
                BEGIN
                    SET @Msg = CONCAT(N'enabled ', @Changed, N' step(s) where ', @ToChange, N' were expected; rolling back.');
                    THROW 51791, @Msg, 1;
                END

            COMMIT TRANSACTION;
        END TRY
        BEGIN CATCH
            -- Only this script's own transaction can be open here: it refused to start inside one.
            IF (XACT_STATE() <> 0)
                BEGIN
                    ROLLBACK TRANSACTION;
                END

            SET @Refused = 1;
            SET @Msg = CONCAT(N'Gaslytics SwitchDlpOn FAILED enabling the step (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');

            RAISERROR(N'%s', 16, 1, @Msg);
        END CATCH
    END

UPDATE s
    SET s.NowEnabled = ap.Enabled
    FROM @Steps AS s
        JOIN core.AdditionalProcesses AS ap
            ON  ap.ProcessText COLLATE DATABASE_DEFAULT = s.ProcessText
            AND ap.ProcessOrder = s.ProcessOrder
        JOIN core.LoaderInfo AS li
            ON  li.Id = ap.LoaderId
            AND li.Name = 'Gaslytics';

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  core.AdditionalProcesses ', s.ProcessText, N' (order ', s.ProcessOrder, N')  Enabled ',
                                        ISNULL(CONVERT(NVARCHAR(1), s.WasEnabled), N'-'), N' -> ', ISNULL(CONVERT(NVARCHAR(1), s.NowEnabled), N'-'),
                                        CASE WHEN ISNULL(s.WasEnabled, 0) <> ISNULL(s.NowEnabled, 0) THEN N'   (changed)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY s.ProcessOrder)
    FROM @Steps AS s;

PRINT CONCAT(N'Gaslytics SwitchDlpOn - step before -> after:', NCHAR(10), @Report);

IF (@Refused = 1)
    BEGIN
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 3 [Mako]. The catch-up, until "caught up" or the budget is spent.
-- -------------------------------------------------------------------------------------
USE [Mako];
GO

DECLARE @PerCallSeconds INT = CONVERT(INT, SESSION_CONTEXT(N'DLPSwitch.PerCallSeconds')),
        @Seq            INT,
        @Proc           NVARCHAR(256),
        @Budget         INT,
        @Started        DATETIME2(3),
        @Elapsed        INT,
        @ThisCall       INT,
        @CaughtUp       BIT,
        @Calls          INT,
        @Waits          INT,
        @Done           BIT,
        @AllCaughtUp    BIT            = 1,
        @Failed         BIT            = 0,
        @Report         NVARCHAR(MAX),
        @Msg            NVARCHAR(2048);

-- The merge procs in ProcessOrder, each with its own budget.
DECLARE @Procs TABLE
(
    Seq      INT           NOT NULL PRIMARY KEY,
    ProcName NVARCHAR(256) NOT NULL,
    Budget   INT           NULL,
    Result   NVARCHAR(400) NULL
);

INSERT INTO @Procs (Seq, ProcName, Budget)
    VALUES (1, N'Mako.DLP.merge_gaslytics', CONVERT(INT, SESSION_CONTEXT(N'DLPSwitch.Budget.merge_gaslytics')));

IF (@PerCallSeconds IS NULL
    OR EXISTS (
            SELECT 1
                FROM @Procs AS p
                WHERE p.Budget IS NULL
        ))
    BEGIN
        SET @Failed = 1;

        RAISERROR(N'Gaslytics SwitchDlpOn: the catch-up settings are missing (this part was run on its own?). Run the whole script.', 16, 1);
    END
ELSE
    BEGIN
        BEGIN TRY
            SELECT @Seq = MIN(p.Seq)
                FROM @Procs AS p;

            WHILE (@Seq IS NOT NULL)
                BEGIN
                    SELECT @Proc = p.ProcName,
                           @Budget = p.Budget
                        FROM @Procs AS p
                        WHERE p.Seq = @Seq;

                    SET @Started = SYSUTCDATETIME();
                    SET @Calls = 0;
                    SET @Waits = 0;
                    SET @CaughtUp = NULL;
                    SET @Done = 0;

                    WHILE (@Done = 0)
                        BEGIN
                            SET @Elapsed = DATEDIFF(SECOND, @Started, SYSUTCDATETIME());

                            IF (@Elapsed >= @Budget)
                                BEGIN
                                    SET @Done = 1;
                                END
                            ELSE
                                BEGIN
                                    SET @ThisCall = CASE WHEN @Budget - @Elapsed < @PerCallSeconds THEN @Budget - @Elapsed ELSE @PerCallSeconds END;
                                    SET @CaughtUp = NULL;

                                    EXEC @Proc @MaxSeconds = @ThisCall, @CaughtUp = @CaughtUp OUTPUT;

                                    SET @Calls += 1;
                                    SET @Elapsed = DATEDIFF(SECOND, @Started, SYSUTCDATETIME());

                                    IF (@CaughtUp = 1)
                                        BEGIN
                                            SET @Done = 1;
                                            SET @Msg = CONCAT(@Proc, N': caught up after ', @Calls, N' call(s), ', @Elapsed, N' s.');
                                            RAISERROR(N'%s', 0, 1, @Msg) WITH NOWAIT;
                                        END
                                    ELSE IF (@CaughtUp IS NULL)
                                        BEGIN
                                            -- Another session (a scheduled run) holds the proc's applock.
                                            SET @Waits += 1;
                                            SET @Msg = CONCAT(@Proc, N': another session holds its applock (a scheduled run); waiting 30 s (', @Elapsed, N' of ', @Budget, N' s spent).');
                                            RAISERROR(N'%s', 0, 1, @Msg) WITH NOWAIT;

                                            WAITFOR DELAY '00:00:30';
                                        END
                                    ELSE
                                        BEGIN
                                            SET @Msg = CONCAT(@Proc, N': call ', @Calls, N' stopped with work left; ', @Elapsed, N' of ', @Budget, N' s spent.');
                                            RAISERROR(N'%s', 0, 1, @Msg) WITH NOWAIT;
                                        END
                                END
                        END

                    IF (ISNULL(@CaughtUp, 0) = 0)
                        BEGIN
                            SET @AllCaughtUp = 0;
                        END

                    UPDATE @Procs
                        SET Result = CONCAT(CASE WHEN @CaughtUp = 1 THEN N'caught up' ELSE N'NOT caught up yet' END,
                                            N' (', @Calls, N' call(s), ', @Waits, N' wait(s) on the applock, ',
                                            DATEDIFF(SECOND, @Started, SYSUTCDATETIME()), N' of ', @Budget, N' s)')
                        WHERE Seq = @Seq;

                    SELECT @Seq = MIN(p.Seq)
                        FROM @Procs AS p
                        WHERE p.Seq > @Seq;
                END
        END TRY
        BEGIN CATCH
            SET @Failed = 1;
            SET @Msg = CONCAT(N'Gaslytics SwitchDlpOn: the catch-up FAILED in ', @Proc, N' (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                              N' Batches committed before the error stay. The step IS enabled, so scheduled runs will hit the same error',
                              N' (ADDPROC_FAILED): fix the cause and re-run this script, or roll back with 2026-12-18_MakoGaslyticsSwitchBack.sql.');

            RAISERROR(N'%s', 16, 1, @Msg);

            -- The merge proc rolls its own transaction back before re-raising; one still open here is not
            -- this script's, so it is reported, not touched.
            IF (@@TRANCOUNT > 0)
                BEGIN
                    RAISERROR(N'Gaslytics SwitchDlpOn: a transaction is still open in this session; inspect it and roll it back yourself.', 16, 1);
                END
        END CATCH
    END

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  ', p.ProcName, N': ', ISNULL(p.Result, N'not run')) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY p.Seq)
    FROM @Procs AS p;

PRINT CONCAT(N'Gaslytics SwitchDlpOn - catch-up:', NCHAR(10), @Report);

IF (@Failed = 0 AND @AllCaughtUp = 1)
    BEGIN
        PRINT N'Gaslytics SwitchDlpOn done: the step is enabled and the merge has caught up. Next: H5 2026-12-16_MakoGaslyticsGhostSweep.sql (§9 step 8.7), the step 9 checks (no unexplained diffs, both pipeline views return yesterday and today, 14 rows for today''s vintage, no ADDPROC_FAILED), then the step 10 config release: Loaders:Gaslytics DailyRequestBudget 18000 and BackfillStopAtRequests 15000.';
    END
ELSE IF (@Failed = 0)
    BEGIN
        PRINT N'Gaslytics SwitchDlpOn: not caught up yet: the scheduled step continues after each loader run (900 s per run); re-run this script the next night to finish (O8). H5 (the ghost sweep) refuses until the merge has caught up.';
    END
GO

SET NOEXEC OFF;
GO

EXEC sp_set_session_context @key = N'DLPSwitch.PerCallSeconds', @value = NULL;
EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_gaslytics', @value = NULL;
GO
