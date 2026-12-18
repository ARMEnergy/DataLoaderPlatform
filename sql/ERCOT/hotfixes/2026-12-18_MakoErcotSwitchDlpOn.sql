USE [Mako];
GO

-- =====================================================================================
-- ERCOT - Mako + DataLoaderPlatform: SWITCH 2 of 2 - enable the three merge steps and run the catch-ups
-- (design §10 step 8.6; §9.1, §9.2; ER1)
--
-- WHERE IT RUNS    ARMH-OPSDB01: Mako, then DataLoaderPlatform, then Mako. 🔒 PROD write: owner only.
-- ORDER (§10)      Step 8.6, after 2026-12-18_MakoErcotSwitchLegacyOff.sql has finished all three stages
--                  (8.1-8.3), the final EH3a / EH5a passes, EH3b, EH5b (8.4), the three EH6 scripts and
--                  EH7 (8.5). Then the step 9 checks.
-- WHAT IT CHANGES  1. [DataLoaderPlatform] ONE transaction: core.AdditionalProcesses (ERCOT)
--                     'Mako.DLP.merge_ercot' (1), 'Mako.DLP.merge_ercot_sced' (2) and
--                     'Mako.DLP.merge_ercot_dam_lmp' (3): Enabled 0 -> 1.
--                  2. [Mako] the catch-ups, in ProcessOrder: EXEC <proc> @MaxSeconds = @PerCallSeconds,
--                     @CaughtUp = @CaughtUp OUTPUT, repeated until @CaughtUp = 1 or the proc's budget is
--                     spent - merge_ercot 3600 s, merge_ercot_sced and merge_ercot_dam_lmp 28800 s each
--                     (design §10 step 8.6: 3600 and "overnight"). ⚠ They run one after another: up to
--                     17 h in all. Lower the budgets to split the work across nights - a re-run skips
--                     what has caught up. @CaughtUp NULL means a scheduled run holds that proc's applock:
--                     wait 30 s and retry. Each call commits its own batches and moves DLP.MergeCursor,
--                     so stopping the script loses nothing.
--                  Prints the steps before -> after, progress after every call, and the result.
-- GUARD            Refuses, changing nothing, if: a transaction is already open in this session; one
--                  of the seventeen legacy rows (API_Info 12, 13, 14, 22, 27-30, 32, 42, 44;
--                  FileDownloader_Info 1; ExcelParser_Info 7, 8, 9, 41, 43) is missing, not the expected
--                  one, or still active (finish SwitchLegacyOff first); a script between the switches
--                  has not completed, judged by its markers: EH3b DLP_ERCOT_EH3b on the four forecast
--                  tables, EH5b DLP_ERCOT_EH5b on vendor.ERCOT_LMPSROSNODENP, EH6 DLP_ERCOT_EH6 on
--                  DLP.MergeCursor and the three procs (each with its @CaughtUp OUTPUT parameter: procs
--                  created before 2026-12-18 lack it - re-run sql/ERCOT/005-007), EH7 DLP_ERCOT_EH7 on
--                  the thirteen views; or a step row is missing in DataLoaderPlatform.
-- NOT CAUGHT UP    When a budget ends first the script says so. That is NOT an error: the scheduled
--                  steps continue after each ERCOT run (300 / 300 / 600 s); re-run this script to finish.
-- RE-RUNNABLE      Yes. Enabled steps stay enabled; a caught-up merge returns after one call.
-- REVERT           2026-12-18_MakoErcotSwitchBack.sql (per step).
-- SETTINGS         The three budgets and @PerCallSeconds in the first batch (carried to the later batches
--                  through SESSION_CONTEXT; cleared at the end).
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 1 [Mako]. Settings and guards (read-only).
-- -------------------------------------------------------------------------------------
-- ⚠ SETTINGS
DECLARE @BudgetMergeErcot       INT = 3600,    -- DLP.merge_ercot (design §10 step 8.6)
        @BudgetMergeErcotSced   INT = 28800,   -- DLP.merge_ercot_sced: overnight
        @BudgetMergeErcotDamLmp INT = 28800,   -- DLP.merge_ercot_dam_lmp: overnight
        @PerCallSeconds         INT = 900;     -- @MaxSeconds of each call; progress is printed between calls

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX);

IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
    END

IF (ISNULL(@BudgetMergeErcot, 0) < 1 OR ISNULL(@BudgetMergeErcotSced, 0) < 1 OR ISNULL(@BudgetMergeErcotDamLmp, 0) < 1 OR ISNULL(@PerCallSeconds, 0) < 1)
    BEGIN
        SET @Problems += N' The three budgets and @PerCallSeconds must be positive.';
    END

-- The legacy relay: every row must be the expected one and inactive.
DROP TABLE IF EXISTS #ErcotLegacy;

CREATE TABLE #ErcotLegacy
(
    Kind      VARCHAR(3)    COLLATE DATABASE_DEFAULT NOT NULL,   -- API vendor.API_Info, FD download.FileDownloader_Info, EP vendor.ExcelParser_Info
    Id        INT           NOT NULL,
    Name      NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,       -- expected; NULL for FD (guarded by "ERCOT")
    Found     BIT           NOT NULL,
    FoundName NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    NameOk    BIT           NOT NULL,
    IsActive  BIT           NULL,
    PRIMARY KEY (Kind, Id)
);

INSERT INTO #ErcotLegacy (Kind, Id, Name, Found, NameOk)
    VALUES ('API', 12, N'ERCOT Historical RTM Load Zone and Hub Prices', 0, 0),
           ('API', 13, N'ERCOT Historical DAM Load Zone and Hub Prices', 0, 0),
           ('API', 14, N'ERCOT DAM Settlement Point Prices',             0, 0),
           ('API', 22, N'ERCOT Actual System Load by Forecast Zone',     0, 0),
           ('API', 27, N'ERCOT LF By Model & Study Area',                0, 0),
           ('API', 28, N'ERCOT LF By Model & Weather Zone',              0, 0),
           ('API', 29, N'ERCOT WPP Hourly Actual Forcast Geo',           0, 0),
           ('API', 30, N'ERCOT SPP Hourly Actual Forcast Geo',           0, 0),
           ('API', 32, N'ERCOT Fuel Mix',                                0, 0),
           ('API', 42, N'ERCOT DAM Hourly LMPs',                         0, 0),
           ('API', 44, N'ERCOT LMPSROSNODENP',                           0, 0),
           ('FD',  1,  N'ERCOT Documents',                                0, 0),
           ('EP',  7,  N'Historical RTM Load Zone and Hub Prices',       0, 0),
           ('EP',  8,  N'Historical DAM Load Zone and Hub Prices',       0, 0),
           ('EP',  9,  N'DAM Settlement Point Prices',                   0, 0),
           ('EP',  41, N'DAM Hourly LMPs',                               0, 0),
           ('EP',  43, N'ERCOT LMPSROSNODENP',                           0, 0);

UPDATE l
    SET l.Found = 1,
        l.FoundName = CONVERT(NVARCHAR(200), a.Name),
        l.IsActive = ISNULL(a.IsActive, 0)
    FROM #ErcotLegacy AS l
        JOIN vendor.API_Info AS a
            ON a.Id = l.Id
    WHERE l.Kind = 'API';

UPDATE l
    SET l.Found = 1,
        l.FoundName = CONVERT(NVARCHAR(200), f.Name),
        l.NameOk = CASE WHEN f.Name = N'ERCOT Documents' THEN 1 ELSE 0 END,
        l.IsActive = ISNULL(f.IsActive, 0)
    FROM #ErcotLegacy AS l
        JOIN download.FileDownloader_Info AS f
            ON f.Id = l.Id
    WHERE l.Kind = 'FD';

IF (OBJECT_ID(N'vendor.ExcelParser_Info', N'U') IS NULL
    OR COL_LENGTH(N'vendor.ExcelParser_Info', N'Name') IS NULL
    OR COL_LENGTH(N'vendor.ExcelParser_Info', N'IsActive') IS NULL)
    BEGIN
        SET @Problems += N' vendor.ExcelParser_Info or its Name / IsActive column is missing: the ExcelParser rows cannot be guarded.';
    END
ELSE
    BEGIN
        EXEC sp_executesql
            N'UPDATE l
                  SET l.Found = 1,
                      l.FoundName = CONVERT(NVARCHAR(200), e.Name),
                      l.IsActive = ISNULL(e.IsActive, 0)
                  FROM #ErcotLegacy AS l
                      JOIN vendor.ExcelParser_Info AS e
                          ON e.Id = l.Id
                  WHERE l.Kind = ''EP'';';
    END

UPDATE #ErcotLegacy
    SET NameOk = 1
    WHERE Kind IN ('API', 'EP')
      AND Found = 1
      AND FoundName = Name;

SELECT @Bad = STRING_AGG(CAST(CONCAT(l.Kind, N' ', l.Id,
                                     CASE
                                         WHEN l.Found = 0 THEN N' (no row)'
                                         WHEN l.Kind = 'FD' THEN CONCAT(N' (''', l.FoundName, N''': neither its Name, ListTable nor UpdateTable mentions ERCOT)')
                                         ELSE CONCAT(N' (expected ''', l.Name, N''', found ''', l.FoundName, N''')')
                                     END) AS NVARCHAR(MAX)), N'; ')
    FROM #ErcotLegacy AS l
    WHERE l.NameOk = 0;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Legacy row missing or not the expected one (an Id re-used?): ', LEFT(@Bad, 1500), N'.');
    END

SET @Bad = NULL;

SELECT @Bad = STRING_AGG(CONCAT(l.Kind, N' ', l.Id), N', ')
    FROM #ErcotLegacy AS l
    WHERE l.IsActive = 1;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Legacy rows still active (run 2026-12-18_MakoErcotSwitchLegacyOff.sql until all three stages are done): ', @Bad, N'.');
    END

-- The scripts between the switches, by their markers.
SET @Bad = NULL;

SELECT @Bad = STRING_AGG(CAST(CONCAT(m.Hotfix, N': ', m.ObjectName, N' (', m.Marker, N')') AS NVARCHAR(MAX)), N'; ')
    FROM (
        VALUES (N'EH3b 2026-12-17_MakoErcotForecastSwap.sql', N'ercot.LF_By_Model_Study_Area',                 N'DLP_ERCOT_EH3b'),
               (N'EH3b 2026-12-17_MakoErcotForecastSwap.sql', N'ercot.LF_By_Model_Weather_Zone',               N'DLP_ERCOT_EH3b'),
               (N'EH3b 2026-12-17_MakoErcotForecastSwap.sql', N'ercot.WPP_Hourly_Actual_Forecast_Geo',         N'DLP_ERCOT_EH3b'),
               (N'EH3b 2026-12-17_MakoErcotForecastSwap.sql', N'ercot.SPP_Hourly_Actual_Forecast_Geo',         N'DLP_ERCOT_EH3b'),
               (N'EH5b 2026-12-17_MakoErcotScedSwap.sql',     N'vendor.ERCOT_LMPSROSNODENP',                   N'DLP_ERCOT_EH5b'),
               (N'EH6 sql/ERCOT/005_MergeERCOTToMako.sql',     N'DLP.MergeCursor',                              N'DLP_ERCOT_EH6'),
               (N'EH6 sql/ERCOT/005_MergeERCOTToMako.sql',     N'DLP.merge_ercot',                              N'DLP_ERCOT_EH6'),
               (N'EH6 sql/ERCOT/006_MergeERCOTScedToMako.sql', N'DLP.merge_ercot_sced',                         N'DLP_ERCOT_EH6'),
               (N'EH6 sql/ERCOT/007_MergeERCOTDamLmpToMako.sql', N'DLP.merge_ercot_dam_lmp',                    N'DLP_ERCOT_EH6'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'ercot.V_Actual_System_Load_by_Forecast_Zone',  N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'ercot.V_LF_By_Model_Study_Area',               N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'ercot.V_LF_By_Model_Weather_Zone',             N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'ercot.V_WPP_Hourly_Actual_Forecast_Geo',       N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'ercot.V_SPP_Hourly_Actual_Forecast_Geo',       N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'ercot.V_Fuel_Mix',                             N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'vendor.v_ERCOT_DAM_Settlement_Point_Prices',   N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'vendor.v_ERCOT_DAM_Load_Zone_Hub_Prices',      N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'vendor.v_ERCOT_RTM_Load_Zone_Hub_Prices',      N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'vendor.v_ERCOT_DAM_Hourly_LMPs',               N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'vendor.v_ERCOT_LMPSROSNODENP',                 N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'vendor.v_ERCOT_Price_Corrections',             N'DLP_ERCOT_EH7'),
               (N'EH7 2026-12-17_MakoErcotViews.sql',         N'vendor.v_ERCOT_SCED_Price_Corrections',        N'DLP_ERCOT_EH7')
    ) AS m (Hotfix, ObjectName, Marker)
    WHERE NOT EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(m.ObjectName)
                  AND ep.minor_id = 0
                  AND ep.name = m.Marker
          );

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Not completed yet (run the named script first, §10 steps 8.4-8.5): ', LEFT(@Bad, 2500), N'.');
    END

SET @Bad = NULL;

SELECT @Bad = STRING_AGG(x.ProcName, N', ')
    FROM (
        VALUES (N'DLP.merge_ercot'), (N'DLP.merge_ercot_sced'), (N'DLP.merge_ercot_dam_lmp')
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
                                N' - re-run sql/ERCOT/005_MergeERCOTToMako.sql, 006_MergeERCOTScedToMako.sql and 007_MergeERCOTDamLmpToMako.sql.');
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
                @Loader = N'ERCOT';

        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CONCAT(N'''', x.ProcessText, N''' at ProcessOrder ', x.ProcessOrder), N', ')
            FROM (
                VALUES (N'Mako.DLP.merge_ercot', 1), (N'Mako.DLP.merge_ercot_sced', 2), (N'Mako.DLP.merge_ercot_dam_lmp', 3)
            ) AS x (ProcessText, ProcessOrder)
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM #SwitchSteps AS s
                        WHERE s.ProcessText = x.ProcessText
                          AND s.ProcessOrder = x.ProcessOrder
                  );

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' DataLoaderPlatform.core.AdditionalProcesses has no ERCOT row ', @Bad,
                                        N' (run sql/Core/hotfixes/2026-12-17_AddERCOT.sql).');
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'ERCOT SwitchDlpOn refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        -- Carried to the later batches (variables do not survive GO).
        EXEC sp_set_session_context @key = N'DLPSwitch.PerCallSeconds', @value = @PerCallSeconds;
        EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_ercot', @value = @BudgetMergeErcot;
        EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_ercot_sced', @value = @BudgetMergeErcotSced;
        EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_ercot_dam_lmp', @value = @BudgetMergeErcotDamLmp;

        PRINT N'ERCOT SwitchDlpOn: guards passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 2 [DataLoaderPlatform]. Enable the three steps: ONE transaction.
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
    VALUES (N'Mako.DLP.merge_ercot',         1),
           (N'Mako.DLP.merge_ercot_sced',    2),
           (N'Mako.DLP.merge_ercot_dam_lmp', 3);

UPDATE s
    SET s.WasEnabled = ap.Enabled
    FROM @Steps AS s
        JOIN core.AdditionalProcesses AS ap
            ON  ap.ProcessText COLLATE DATABASE_DEFAULT = s.ProcessText
            AND ap.ProcessOrder = s.ProcessOrder
        JOIN core.LoaderInfo AS li
            ON  li.Id = ap.LoaderId
            AND li.Name = 'ERCOT';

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

        RAISERROR(N'ERCOT SwitchDlpOn refused in DataLoaderPlatform, nothing changed: a transaction is open in this session, or a step row is missing.', 16, 1);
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
                        AND li.Name = 'ERCOT'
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
            SET @Msg = CONCAT(N'ERCOT SwitchDlpOn FAILED enabling the steps (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');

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
            AND li.Name = 'ERCOT';

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  core.AdditionalProcesses ', s.ProcessText, N' (order ', s.ProcessOrder, N')  Enabled ',
                                        ISNULL(CONVERT(NVARCHAR(1), s.WasEnabled), N'-'), N' -> ', ISNULL(CONVERT(NVARCHAR(1), s.NowEnabled), N'-'),
                                        CASE WHEN ISNULL(s.WasEnabled, 0) <> ISNULL(s.NowEnabled, 0) THEN N'   (changed)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY s.ProcessOrder)
    FROM @Steps AS s;

PRINT CONCAT(N'ERCOT SwitchDlpOn - steps before -> after:', NCHAR(10), @Report);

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
    VALUES (1, N'Mako.DLP.merge_ercot',         CONVERT(INT, SESSION_CONTEXT(N'DLPSwitch.Budget.merge_ercot'))),
           (2, N'Mako.DLP.merge_ercot_sced',    CONVERT(INT, SESSION_CONTEXT(N'DLPSwitch.Budget.merge_ercot_sced'))),
           (3, N'Mako.DLP.merge_ercot_dam_lmp', CONVERT(INT, SESSION_CONTEXT(N'DLPSwitch.Budget.merge_ercot_dam_lmp')));

IF (@PerCallSeconds IS NULL
    OR EXISTS (
            SELECT 1
                FROM @Procs AS p
                WHERE p.Budget IS NULL
        ))
    BEGIN
        SET @Failed = 1;

        RAISERROR(N'ERCOT SwitchDlpOn: the catch-up settings are missing (this part was run on its own?). Run the whole script.', 16, 1);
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
            SET @Msg = CONCAT(N'ERCOT SwitchDlpOn: the catch-up FAILED in ', @Proc, N' (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                              N' Batches committed before the error stay (DLP.MergeCursor moved with them). The steps ARE enabled, so scheduled runs will hit the same error',
                              N' (ADDPROC_FAILED): fix the cause and re-run this script, or roll that step back with 2026-12-18_MakoErcotSwitchBack.sql.');

            RAISERROR(N'%s', 16, 1, @Msg);

            -- The merge proc rolls its own transaction back before re-raising; one still open here is not
            -- this script's, so it is reported, not touched.
            IF (@@TRANCOUNT > 0)
                BEGIN
                    RAISERROR(N'ERCOT SwitchDlpOn: a transaction is still open in this session; inspect it and roll it back yourself.', 16, 1);
                END
        END CATCH
    END

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  ', p.ProcName, N': ', ISNULL(p.Result, N'not run')) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY p.Seq)
    FROM @Procs AS p;

PRINT CONCAT(N'ERCOT SwitchDlpOn - catch-ups:', NCHAR(10), @Report);

IF (@Failed = 0 AND @AllCaughtUp = 1)
    BEGIN
        PRINT N'ERCOT SwitchDlpOn done: the three steps are enabled and caught up. Next: the step 9 checks (design §10 step 9): classified residue only; each §5.11 refill present in Mako; today''s DAM day in both DAM views after 12:45; no ADDPROC_FAILED; grants intact; tell the ''ERCOT Loader Complete'' recipients that it has stopped (E5) and the owner of ARM\ARM-Power_svc. Step 10: download.FileDownloader_Info Id 1 stays inactive (docs/runbooks/filedownloader.md).';
    END
ELSE IF (@Failed = 0)
    BEGIN
        PRINT N'ERCOT SwitchDlpOn: not caught up yet: the scheduled steps continue after each loader run; re-run this script (another night) to finish.';
    END
GO

SET NOEXEC OFF;
GO

DROP TABLE IF EXISTS #ErcotLegacy;

EXEC sp_set_session_context @key = N'DLPSwitch.PerCallSeconds', @value = NULL;
EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_ercot', @value = NULL;
EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_ercot_sced', @value = NULL;
EXEC sp_set_session_context @key = N'DLPSwitch.Budget.merge_ercot_dam_lmp', @value = NULL;
GO
