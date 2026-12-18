USE [Mako];
GO

-- =====================================================================================
-- TCEnergy - DataLoaderPlatform + Mako: SWITCH BACK (the rollback lever, design §9.8; TC12)
--
-- WHERE IT RUNS    ARMH-OPSDB01: Mako (guards), DataLoaderPlatform, then Mako. 🔒 PROD write: owner only.
-- WHEN             At any time after 2026-12-18_MakoTcEnergySwitchLegacyOff.sql /
--                  2026-12-18_MakoTcEnergySwitchDlpOn.sql (design §10 step 10).
-- ⚠ SCOPE          (first batch) Each step rolls back alone (TC12):
--                    @RollBackMainStep   = 1: step 1 'Mako.DLP.merge_tcenergy' (#16, #24, #25) and
--                                             vendor.API_Info 16, 24, 25;
--                    @RollBackGpMmcfStep = 1: step 2 'Mako.DLP.merge_tcenergy_gpmmcf' (#23) and
--                                             vendor.API_Info 23.
--                  Both are 1 by default (a full rollback).
-- WHAT IT CHANGES  Because of P8 (the patched legacy procs write the new shapes) rollback is the reverse
--                  switch, in this order so the two writers never overlap:
--                    1. [DataLoaderPlatform] ONE transaction: the step(s) in scope Enabled 1 -> 0;
--                    2. [Mako] ONE transaction: their vendor.API_Info rows IsActive 0 -> 1.
--                  Never touches data or schema. A merge call already running finishes its current
--                  batches (at most its @MaxSeconds). Prints before -> after and the follow-up notes.
-- GUARD            Minimal: refuses, changing nothing, if a transaction is already open in this
--                  session, a row 16, 23, 24 or 25 is missing or carries another Name, a step row is
--                  missing, or neither scope is selected.
-- RE-RUNNABLE      Yes. With the steps in scope disabled and their rows active it changes nothing.
-- REVERT           Switch again: 2026-12-18_MakoTcEnergySwitchLegacyOff.sql, then
--                  2026-12-18_MakoTcEnergySwitchDlpOn.sql (the merges resume from MAX(dlp_last_update),
--                  which the legacy procs never touch).
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 1 [Mako]. Scope and guards (read-only).
-- -------------------------------------------------------------------------------------
-- ⚠ SCOPE
DECLARE @RollBackMainStep   BIT = 1,   -- step 1 + API_Info 16, 24, 25
        @RollBackGpMmcfStep BIT = 1;   -- step 2 + API_Info 23

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX);

SET @RollBackMainStep = ISNULL(@RollBackMainStep, 0);
SET @RollBackGpMmcfStep = ISNULL(@RollBackGpMmcfStep, 0);

DECLARE @Rows TABLE
(
    Id   INT           NOT NULL PRIMARY KEY,
    Name NVARCHAR(200) NOT NULL
);

INSERT INTO @Rows (Id, Name)
    VALUES (16, N'TC Energy Gas Day Summary'),
           (23, N'NGTL GP MMCF'),
           (24, N'TC Energy NGTL Transport'),
           (25, N'TC Energy NGTL Outages');

IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
    END

IF (@RollBackMainStep = 0 AND @RollBackGpMmcfStep = 0)
    BEGIN
        SET @Problems += N' Neither @RollBackMainStep nor @RollBackGpMmcfStep is 1.';
    END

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
                SET @Problems += CONCAT(N' DataLoaderPlatform.core.AdditionalProcesses has no TCEnergy row ', @Bad, N'.');
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'TCEnergy SwitchBack refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        -- Carried to the later batches (variables do not survive GO).
        EXEC sp_set_session_context @key = N'DLPSwitch.RollBackMainStep', @value = @RollBackMainStep;
        EXEC sp_set_session_context @key = N'DLPSwitch.RollBackGpMmcfStep', @value = @RollBackGpMmcfStep;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 2 [DataLoaderPlatform]. Disable the step(s) in scope FIRST: ONE transaction.
-- -------------------------------------------------------------------------------------
USE [DataLoaderPlatform];
GO

SET XACT_ABORT ON;

DECLARE @RollBackMainStep   BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.RollBackMainStep')),
        @RollBackGpMmcfStep BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.RollBackGpMmcfStep')),
        @ToChange           INT,
        @Changed            INT,
        @Refused            BIT            = 0,
        @Report             NVARCHAR(MAX),
        @Msg                NVARCHAR(2048);

DECLARE @Steps TABLE
(
    ProcessText  NVARCHAR(500) NOT NULL PRIMARY KEY,
    ProcessOrder SMALLINT      NOT NULL,
    InScope      BIT           NOT NULL,
    WasEnabled   BIT           NULL,
    NowEnabled   BIT           NULL
);

INSERT INTO @Steps (ProcessText, ProcessOrder, InScope)
    VALUES (N'Mako.DLP.merge_tcenergy',        1, ISNULL(@RollBackMainStep, 0)),
           (N'Mako.DLP.merge_tcenergy_gpmmcf', 2, ISNULL(@RollBackGpMmcfStep, 0));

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
      AND s.WasEnabled = 1;

IF (@@TRANCOUNT > 0
    OR @RollBackMainStep IS NULL
    OR @RollBackGpMmcfStep IS NULL
    OR EXISTS (
            SELECT 1
                FROM @Steps AS s
                WHERE s.WasEnabled IS NULL
        ))
    BEGIN
        SET @Refused = 1;

        RAISERROR(N'TCEnergy SwitchBack refused in DataLoaderPlatform, nothing changed: a transaction is open in this session, a step row is missing, or the scope settings are missing (run the whole script).', 16, 1);
    END
ELSE IF (@ToChange > 0)
    BEGIN
        BEGIN TRY
            BEGIN TRANSACTION;

            UPDATE ap
                SET ap.Enabled = 0
                FROM core.AdditionalProcesses AS ap
                    JOIN core.LoaderInfo AS li
                        ON  li.Id = ap.LoaderId
                        AND li.Name = 'TCEnergy'
                    JOIN @Steps AS s
                        ON  s.ProcessText = ap.ProcessText COLLATE DATABASE_DEFAULT
                        AND s.ProcessOrder = ap.ProcessOrder
                WHERE s.InScope = 1
                  AND ap.Enabled = 1;

            SET @Changed = @@ROWCOUNT;

            IF (@Changed <> @ToChange)
                BEGIN
                    SET @Msg = CONCAT(N'disabled ', @Changed, N' step(s) where ', @ToChange, N' were expected; rolling back.');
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
            SET @Msg = CONCAT(N'TCEnergy SwitchBack FAILED disabling the step(s) (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                              N' Rolled back; nothing changed, and the legacy rows were NOT re-activated.');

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
                                        CASE WHEN s.InScope = 0 THEN N'   (not in scope)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY s.ProcessOrder)
    FROM @Steps AS s;

PRINT CONCAT(N'TCEnergy SwitchBack - steps before -> after:', NCHAR(10), @Report);

IF (@Refused = 1)
    BEGIN
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 3 [Mako]. Re-activate the legacy rows in scope: ONE transaction.
-- -------------------------------------------------------------------------------------
USE [Mako];
GO

SET XACT_ABORT ON;

DECLARE @RollBackMainStep   BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.RollBackMainStep')),
        @RollBackGpMmcfStep BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.RollBackGpMmcfStep')),
        @ToChange           INT            = 0,
        @Changed            INT,
        @Report             NVARCHAR(MAX),
        @Msg                NVARCHAR(2048);

DECLARE @Rows TABLE
(
    Id        INT           NOT NULL PRIMARY KEY,
    Name      NVARCHAR(200) NOT NULL,
    InScope   BIT           NOT NULL,
    WasActive BIT           NULL,
    NowActive BIT           NULL
);

INSERT INTO @Rows (Id, Name, InScope)
    VALUES (16, N'TC Energy Gas Day Summary', ISNULL(@RollBackMainStep, 0)),
           (23, N'NGTL GP MMCF',              ISNULL(@RollBackGpMmcfStep, 0)),
           (24, N'TC Energy NGTL Transport',  ISNULL(@RollBackMainStep, 0)),
           (25, N'TC Energy NGTL Outages',    ISNULL(@RollBackMainStep, 0));

-- A NULL IsActive is inactive to the legacy loader (it reads IsActive = 1), so it counts as 0 here.
UPDATE r
    SET r.WasActive = ISNULL(a.IsActive, 0)
    FROM @Rows AS r
        JOIN vendor.API_Info AS a
            ON  a.Id = r.Id
            AND CONVERT(NVARCHAR(200), a.Name) COLLATE DATABASE_DEFAULT = r.Name;

SELECT @ToChange = COUNT(*)
    FROM @Rows AS r
    WHERE r.InScope = 1
      AND r.WasActive = 0;

IF (@ToChange > 0)
    BEGIN
        BEGIN TRY
            BEGIN TRANSACTION;

            UPDATE a
                SET a.IsActive = 1
                FROM vendor.API_Info AS a
                    JOIN @Rows AS r
                        ON  r.Id = a.Id
                        AND r.Name = CONVERT(NVARCHAR(200), a.Name) COLLATE DATABASE_DEFAULT
                WHERE r.InScope = 1
                  AND ISNULL(a.IsActive, 0) = 0;

            SET @Changed = @@ROWCOUNT;

            IF (@Changed <> @ToChange)
                BEGIN
                    SET @Msg = CONCAT(N're-activated ', @Changed, N' row(s) where ', @ToChange, N' were expected; rolling back.');
                    THROW 51790, @Msg, 1;
                END

            COMMIT TRANSACTION;
        END TRY
        BEGIN CATCH
            -- Only this script's own transaction can be open here: part 1 refused to start inside one.
            IF (XACT_STATE() <> 0)
                BEGIN
                    ROLLBACK TRANSACTION;
                END

            SET @Msg = CONCAT(N'TCEnergy SwitchBack FAILED re-activating the legacy rows (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                              N' Rolled back. The step(s) are already DISABLED: nothing feeds those Mako tables until this is fixed and the script re-run.');

            RAISERROR(N'%s', 16, 1, @Msg);
        END CATCH
    END

UPDATE r
    SET r.NowActive = a.IsActive
    FROM @Rows AS r
        JOIN vendor.API_Info AS a
            ON a.Id = r.Id;

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  vendor.API_Info ', r.Id, N'  ', r.Name, N'  IsActive ',
                                        ISNULL(CONVERT(NVARCHAR(1), r.WasActive), N'-'), N' -> ', ISNULL(CONVERT(NVARCHAR(1), r.NowActive), N'-'),
                                        CASE WHEN ISNULL(r.WasActive, 0) <> ISNULL(r.NowActive, 0) THEN N'   (changed)' ELSE N'' END,
                                        CASE WHEN r.InScope = 0 THEN N'   (not in scope)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY r.Id)
    FROM @Rows AS r;

PRINT CONCAT(N'TCEnergy SwitchBack - legacy rows before -> after:', NCHAR(10), @Report);

PRINT CONCAT(N'TCEnergy SwitchBack: rolled back at ', CONVERT(NVARCHAR(30), SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time', 120), N' Central. Follow-up (design §9.8):', NCHAR(10),
             N'  * the patched legacy procs write the new shapes, so the views keep working and no schema is reverted;', NCHAR(10),
             N'  * DLP-written rows stay; the legacy updates them inside its window. #24 is again read once a day at 05:07;', NCHAR(10),
             N'  * the flagged pre-2021-11-15 #16 rows stay; H1''s deletion, H3''s x28.3 and H4''s NULLs are corrections and are NOT reverted (the _Removed archives hold the originals);', NCHAR(10),
             N'  * to switch again: SwitchLegacyOff, then SwitchDlpOn (same @IncludeGpMmcf) - the merges resume from MAX(dlp_last_update), which the legacy procs never touch.');
GO

SET NOEXEC OFF;
GO

EXEC sp_set_session_context @key = N'DLPSwitch.RollBackMainStep', @value = NULL;
EXEC sp_set_session_context @key = N'DLPSwitch.RollBackGpMmcfStep', @value = NULL;
GO
