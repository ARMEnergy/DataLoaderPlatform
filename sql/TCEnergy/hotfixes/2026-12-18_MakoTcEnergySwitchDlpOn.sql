USE [Mako];
GO

-- =====================================================================================
-- TCEnergy - Mako + DataLoaderPlatform: SWITCH 2 of 2 - enable the merge step(s) and run the catch-ups
-- (design §10 step 8; §9.2; TC12)
--
-- WHERE IT RUNS    ARMH-OPSDB01: Mako, then DataLoaderPlatform, then Mako. 🔒 PROD write: owner only.
-- ORDER (§10)      Step 8, right after 2026-12-18_MakoTcEnergySwitchLegacyOff.sql run with the SAME
--                  @IncludeGpMmcf. Then the step 9 checks.
-- ⚠ @IncludeGpMmcf  (first batch) 1 only if gate G-T1 passed: then step 2 (#23) is enabled and caught up
--                  too. With 0 only step 1 (#16, #24, #25) is; #23 stays on the legacy (TC12).
-- WHAT IT CHANGES  1. [DataLoaderPlatform] ONE transaction: core.AdditionalProcesses (TCEnergy)
--                     'Mako.DLP.merge_tcenergy' (ProcessOrder 1) and, with @IncludeGpMmcf = 1,
--                     'Mako.DLP.merge_tcenergy_gpmmcf' (ProcessOrder 2): Enabled 0 -> 1.
--                  2. [Mako] the catch-ups, in ProcessOrder: EXEC <proc> @MaxSeconds = @PerCallSeconds,
--                     @CaughtUp = @CaughtUp OUTPUT, repeated until @CaughtUp = 1 or @MaxTotalSeconds
--                     (1800 per proc, design §10 step 8) is spent. @CaughtUp NULL means a scheduled run
--                     holds the proc's applock: wait 30 s and retry. Each call commits its own batches.
--                  Prints the steps before -> after, progress after every call, and the result.
-- GUARD            Refuses, changing nothing, if: a transaction is already open in this session; a
--                  row 16, 23, 24 or 25 is missing or renamed; a row in scope is still active (run
--                  SwitchLegacyOff first); with @IncludeGpMmcf = 0, row 23 is INACTIVE (#23 is switched,
--                  or has no writer: run with @IncludeGpMmcf = 1) or step 2 is ENABLED while row 23 is
--                  active (two writers); a merge proc is missing or has no @CaughtUp OUTPUT parameter (re-run
--                  sql/TCEnergy/005 / 006); a step row is missing in DataLoaderPlatform.
-- NOT CAUGHT UP    When a budget ends first the script says so. That is NOT an error: the scheduled
--                  steps continue after each TCEnergy run; re-run this script to finish.
-- RE-RUNNABLE      Yes. Enabled steps stay enabled; a caught-up merge returns after one call.
-- REVERT           2026-12-18_MakoTcEnergySwitchBack.sql.
-- SETTINGS         @IncludeGpMmcf, @MaxTotalSeconds and @PerCallSeconds in the first batch (carried to
--                  the later batches through SESSION_CONTEXT; cleared at the end).
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 1 [Mako]. Settings and guards (read-only).
-- -------------------------------------------------------------------------------------
-- ⚠ SETTINGS
DECLARE @IncludeGpMmcf   BIT = 0,      -- 1 only if gate G-T1 passed (§10 step 5; TC12)
        @MaxTotalSeconds INT = 1800,   -- catch-up budget PER PROC (design §10 step 8)
        @PerCallSeconds  INT = 900;    -- @MaxSeconds of each call; progress is printed between calls

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX),
        @Step2On  BIT;

SET @IncludeGpMmcf = ISNULL(@IncludeGpMmcf, 0);

DECLARE @Rows TABLE
(
    Id       INT           NOT NULL PRIMARY KEY,
    Name     NVARCHAR(200) NOT NULL,
    InScope  BIT           NOT NULL,
    IsActive BIT           NULL
);

INSERT INTO @Rows (Id, Name, InScope)
    VALUES (16, N'TC Energy Gas Day Summary', 1),
           (23, N'NGTL GP MMCF',              @IncludeGpMmcf),
           (24, N'TC Energy NGTL Transport',  1),
           (25, N'TC Energy NGTL Outages',    1);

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
    WHERE r.InScope = 1
      AND r.IsActive = 1;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Legacy rows still active (run 2026-12-18_MakoTcEnergySwitchLegacyOff.sql with the same @IncludeGpMmcf first): ', @Bad, N'.');
    END

IF (@IncludeGpMmcf = 0
    AND EXISTS (
            SELECT 1
                FROM @Rows AS r
                WHERE r.Id = 23
                  AND ISNULL(r.IsActive, 0) = 0
        ))
    BEGIN
        SET @Problems += N' Row 23 (#23) is INACTIVE but @IncludeGpMmcf = 0: #23 is switched (or half-switched, with no writer while step 2 is disabled). Run with @IncludeGpMmcf = 1, or re-activate row 23 with SwitchBack (@RollBackMainStep = 0).';
    END

SET @Bad = NULL;

SELECT @Bad = STRING_AGG(x.ProcName, N', ')
    FROM (
        VALUES (N'DLP.merge_tcenergy'), (N'DLP.merge_tcenergy_gpmmcf')
    ) AS x (ProcName)
    WHERE NOT EXISTS (
            SELECT 1
                FROM sys.parameters AS p
                WHERE p.object_id = OBJECT_ID(x.ProcName, N'P')
                  AND p.name = N'@CaughtUp'
                  AND p.is_output = 1
                  AND TYPE_NAME(p.user_type_id) = N'bit'
          );

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Missing, or without the @CaughtUp OUTPUT parameter (created before 2026-12-18): ', @Bad,
                                N' - run / re-run sql/TCEnergy/005_MergeTCEnergyToMako.sql and 006_MergeTCEnergyGpMmcfToMako.sql.');
    END

-- The step rows, read from DataLoaderPlatform (dynamic: the database is checked first).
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
                @Loader = N'TCEnergy';

        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CONCAT(N'''', x.ProcessText, N''' at ProcessOrder ', x.ProcessOrder), N', ')
            FROM (
                VALUES (N'Mako.DLP.merge_tcenergy', 1), (N'Mako.DLP.merge_tcenergy_gpmmcf', 2)
            ) AS x (ProcessText, ProcessOrder)
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM #SwitchSteps AS s
                        WHERE s.ProcessText = x.ProcessText
                          AND s.ProcessOrder = x.ProcessOrder
                  );

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' DataLoaderPlatform.core.AdditionalProcesses has no TCEnergy row ', @Bad,
                                        N' (run sql/Core/hotfixes/2026-12-16_AddTCEnergy.sql).');
            END

        SELECT @Step2On = s.Enabled
            FROM #SwitchSteps AS s
            WHERE s.ProcessText = N'Mako.DLP.merge_tcenergy_gpmmcf';

        IF (@IncludeGpMmcf = 0 AND @Step2On = 1)
            BEGIN
                SET @Problems += N' Step 2 (Mako.DLP.merge_tcenergy_gpmmcf) is ENABLED while @IncludeGpMmcf = 0: with row 23 active that is two writers on canada.NGTL_GP_MMCF. Set @IncludeGpMmcf = 1, or roll #23 back with SwitchBack.';
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'TCEnergy SwitchDlpOn refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        -- Carried to the later batches (variables do not survive GO).
        EXEC sp_set_session_context @key = N'DLPSwitch.IncludeGpMmcf', @value = @IncludeGpMmcf;
        EXEC sp_set_session_context @key = N'DLPSwitch.PerCallSeconds', @value = @PerCallSeconds;
        EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_tcenergy', @value = @MaxTotalSeconds;
        EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_tcenergy_gpmmcf', @value = @MaxTotalSeconds;

        PRINT CONCAT(N'TCEnergy SwitchDlpOn: guards passed (@IncludeGpMmcf = ', @IncludeGpMmcf, N').');
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 2 [DataLoaderPlatform]. Enable the step(s): ONE transaction.
-- -------------------------------------------------------------------------------------
USE [DataLoaderPlatform];
GO

SET XACT_ABORT ON;

DECLARE @IncludeGpMmcf BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.IncludeGpMmcf')),
        @ToChange      INT,
        @Changed       INT,
        @Refused       BIT            = 0,
        @Report        NVARCHAR(MAX),
        @Msg           NVARCHAR(2048);

DECLARE @Steps TABLE
(
    ProcessText  NVARCHAR(500) NOT NULL PRIMARY KEY,
    ProcessOrder SMALLINT      NOT NULL,
    InScope      BIT           NOT NULL,
    WasEnabled   BIT           NULL,
    NowEnabled   BIT           NULL
);

INSERT INTO @Steps (ProcessText, ProcessOrder, InScope)
    VALUES (N'Mako.DLP.merge_tcenergy',        1, 1),
           (N'Mako.DLP.merge_tcenergy_gpmmcf', 2, ISNULL(@IncludeGpMmcf, 0));

UPDATE s
    SET s.WasEnabled = ap.Enabled
    FROM @Steps AS s
        JOIN core.AdditionalProcesses AS ap
            ON  ap.ProcessText COLLATE DATABASE_DEFAULT = s.ProcessText
            AND ap.ProcessOrder = s.ProcessOrder
        JOIN core.LoaderInfo AS li
            ON  li.Id = ap.LoaderId
            AND li.Name = 'TCEnergy';

SELECT @ToChange = COUNT(*)
    FROM @Steps AS s
    WHERE s.InScope = 1
      AND s.WasEnabled = 0;

IF (@@TRANCOUNT > 0
    OR @IncludeGpMmcf IS NULL
    OR EXISTS (
            SELECT 1
                FROM @Steps AS s
                WHERE s.WasEnabled IS NULL
        ))
    BEGIN
        SET @Refused = 1;

        RAISERROR(N'TCEnergy SwitchDlpOn refused in DataLoaderPlatform, nothing changed: a transaction is open in this session, a step row is missing, or the settings are missing (run the whole script).', 16, 1);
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
                        AND li.Name = 'TCEnergy'
                    JOIN @Steps AS s
                        ON  s.ProcessText = ap.ProcessText COLLATE DATABASE_DEFAULT
                        AND s.ProcessOrder = ap.ProcessOrder
                WHERE s.InScope = 1
                  AND ap.Enabled = 0;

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
            SET @Msg = CONCAT(N'TCEnergy SwitchDlpOn FAILED enabling the step(s) (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');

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
            AND li.Name = 'TCEnergy';

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  core.AdditionalProcesses ', s.ProcessText, N' (order ', s.ProcessOrder, N')  Enabled ',
                                        ISNULL(CONVERT(NVARCHAR(1), s.WasEnabled), N'-'), N' -> ', ISNULL(CONVERT(NVARCHAR(1), s.NowEnabled), N'-'),
                                        CASE WHEN ISNULL(s.WasEnabled, 0) <> ISNULL(s.NowEnabled, 0) THEN N'   (changed)' ELSE N'' END,
                                        CASE WHEN s.InScope = 0 THEN N'   (not in scope: @IncludeGpMmcf = 0)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY s.ProcessOrder)
    FROM @Steps AS s;

PRINT CONCAT(N'TCEnergy SwitchDlpOn - steps before -> after:', NCHAR(10), @Report);

IF (@Refused = 1)
    BEGIN
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 3 [Mako]. The catch-ups, in ProcessOrder, each until "caught up" or its budget is spent.
-- -------------------------------------------------------------------------------------
USE [Mako];
GO

DECLARE @PerCallSeconds INT = CONVERT(INT, SESSION_CONTEXT(N'DLPSwitch.PerCallSeconds')),
        @IncludeGpMmcf  BIT = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.IncludeGpMmcf')),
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
    VALUES (1, N'Mako.DLP.merge_tcenergy', CONVERT(INT, SESSION_CONTEXT(N'DLPSwitch.Budget.merge_tcenergy')));

IF (@IncludeGpMmcf = 1)
    BEGIN
        INSERT INTO @Procs (Seq, ProcName, Budget)
            VALUES (2, N'Mako.DLP.merge_tcenergy_gpmmcf', CONVERT(INT, SESSION_CONTEXT(N'DLPSwitch.Budget.merge_tcenergy_gpmmcf')));
    END

IF (@PerCallSeconds IS NULL
    OR @IncludeGpMmcf IS NULL
    OR EXISTS (
            SELECT 1
                FROM @Procs AS p
                WHERE p.Budget IS NULL
        ))
    BEGIN
        SET @Failed = 1;

        RAISERROR(N'TCEnergy SwitchDlpOn: the catch-up settings are missing (this part was run on its own?). Run the whole script.', 16, 1);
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
            SET @Msg = CONCAT(N'TCEnergy SwitchDlpOn: the catch-up FAILED in ', @Proc, N' (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                              N' Batches committed before the error stay. The step IS enabled, so scheduled runs will hit the same error',
                              N' (ADDPROC_FAILED): fix the cause and re-run this script, or roll back with 2026-12-18_MakoTcEnergySwitchBack.sql.');

            RAISERROR(N'%s', 16, 1, @Msg);

            -- The merge proc rolls its own transaction back before re-raising; one still open here is not
            -- this script's, so it is reported, not touched.
            IF (@@TRANCOUNT > 0)
                BEGIN
                    RAISERROR(N'TCEnergy SwitchDlpOn: a transaction is still open in this session; inspect it and roll it back yourself.', 16, 1);
                END
        END CATCH
    END

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  ', p.ProcName, N': ', ISNULL(p.Result, N'not run')) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY p.Seq)
    FROM @Procs AS p;

PRINT CONCAT(N'TCEnergy SwitchDlpOn - catch-up:', NCHAR(10), @Report);

IF (@Failed = 0 AND @AllCaughtUp = 1)
    BEGIN
        PRINT N'TCEnergy SwitchDlpOn done: the step(s) are enabled and caught up. Next: the step 9 checks (design §10 step 9): comparison shows only classified residue (GpMmcf only on G-T1''s signed-off VERSION days), the #16 view has yesterday''s final, #23 today''s as-of, #24 today''s row, #25 FT-D in TJ; the WCSB dashboard grants are intact; no ADDPROC_FAILED; list the #24 dates neither the vendor file nor the polling covers.';
    END
ELSE IF (@Failed = 0)
    BEGIN
        PRINT N'TCEnergy SwitchDlpOn: not caught up yet: the scheduled step continues after each loader run; re-run this script to finish.';
    END

IF (@Failed = 0 AND @IncludeGpMmcf = 0)
    BEGIN
        PRINT N'TCEnergy SwitchDlpOn: #23 stays on the legacy (step 2 disabled). When gate G-T1 passes: SwitchLegacyOff, then this script, both with @IncludeGpMmcf = 1.';
    END
GO

SET NOEXEC OFF;
GO

EXEC sp_set_session_context @key = N'DLPSwitch.IncludeGpMmcf', @value = NULL;
EXEC sp_set_session_context @key = N'DLPSwitch.PerCallSeconds', @value = NULL;
EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_tcenergy', @value = NULL;
EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_tcenergy_gpmmcf', @value = NULL;
GO
