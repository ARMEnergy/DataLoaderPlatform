USE [Mako];
GO

-- =====================================================================================
-- Eurostat - DataLoaderPlatform + Mako: SWITCH BACK (the rollback lever, design §9.7)
--
-- WHERE IT RUNS    ARMH-OPSDB01: Mako (guards), DataLoaderPlatform, then Mako. 🔒 PROD write: owner only.
-- WHEN             At any time after 2026-12-18_MakoEurostatSwitchLegacyOff.sql /
--                  2026-12-18_MakoEurostatSwitchDlpOn.sql (design §10 step 10).
-- WHAT IT CHANGES  Because of P8 (the patched legacy procs write the new shape) rollback is the
--                  reverse switch, in this order so the two writers never overlap:
--                    1. [DataLoaderPlatform] ONE transaction: core.AdditionalProcesses
--                       'Mako.DLP.merge_eurostat' Enabled 1 -> 0;
--                    2. [Mako] ONE transaction: vendor.API_Info 37-41 IsActive 0 -> 1.
--                  Never touches data or schema. A merge call already running finishes its current
--                  batches (at most its @MaxSeconds). Prints before -> after and the follow-up notes.
-- GUARD            Minimal: refuses, changing nothing, if a transaction is already open in this
--                  session, a row 37-41 is missing or carries another Name, or the step row is missing.
-- RE-RUNNABLE      Yes. With the step disabled and 37-41 active it changes nothing and reports them.
-- REVERT           Switch again: 2026-12-18_MakoEurostatSwitchLegacyOff.sql, then
--                  2026-12-18_MakoEurostatSwitchDlpOn.sql (the merge resumes from MAX(dlp_last_update),
--                  which the legacy never touches).
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 1 [Mako]. Guards (read-only).
-- -------------------------------------------------------------------------------------
DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX);

DECLARE @Rows TABLE
(
    Id   INT           NOT NULL PRIMARY KEY,
    Name NVARCHAR(200) NOT NULL
);

INSERT INTO @Rows (Id, Name)
    VALUES (37, N'Eurostat nrg_cb_gasm'),
           (38, N'Eurostat nrg_ti_gasm'),
           (39, N'Eurostat nrg_chdd_m'),
           (40, N'Eurostat nrg_cb_pem'),
           (41, N'Eurostat nrg_te_gasm');

IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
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
                @Loader = N'Eurostat';

        IF (NOT EXISTS (
                SELECT 1
                    FROM #SwitchSteps AS s
                    WHERE s.ProcessText = N'Mako.DLP.merge_eurostat'
                      AND s.ProcessOrder = 1
            ))
            BEGIN
                SET @Problems += N' DataLoaderPlatform.core.AdditionalProcesses has no Eurostat row ''Mako.DLP.merge_eurostat'' at ProcessOrder 1.';
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'Eurostat SwitchBack refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 2 [DataLoaderPlatform]. Disable the step FIRST: ONE transaction.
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
    VALUES (N'Mako.DLP.merge_eurostat', 1);

UPDATE s
    SET s.WasEnabled = ap.Enabled
    FROM @Steps AS s
        JOIN core.AdditionalProcesses AS ap
            ON  ap.ProcessText COLLATE DATABASE_DEFAULT = s.ProcessText
            AND ap.ProcessOrder = s.ProcessOrder
        JOIN core.LoaderInfo AS li
            ON  li.Id = ap.LoaderId
            AND li.Name = 'Eurostat';

SELECT @ToChange = COUNT(*)
    FROM @Steps AS s
    WHERE s.WasEnabled = 1;

IF (@@TRANCOUNT > 0
    OR EXISTS (
            SELECT 1
                FROM @Steps AS s
                WHERE s.WasEnabled IS NULL
        ))
    BEGIN
        SET @Refused = 1;

        RAISERROR(N'Eurostat SwitchBack refused in DataLoaderPlatform, nothing changed: a transaction is open in this session, or the step row is missing.', 16, 1);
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
                        AND li.Name = 'Eurostat'
                    JOIN @Steps AS s
                        ON  s.ProcessText = ap.ProcessText COLLATE DATABASE_DEFAULT
                        AND s.ProcessOrder = ap.ProcessOrder
                WHERE ap.Enabled = 1;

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
            SET @Msg = CONCAT(N'Eurostat SwitchBack FAILED disabling the step (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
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
            AND li.Name = 'Eurostat';

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  core.AdditionalProcesses ', s.ProcessText, N' (order ', s.ProcessOrder, N')  Enabled ',
                                        ISNULL(CONVERT(NVARCHAR(1), s.WasEnabled), N'-'), N' -> ', ISNULL(CONVERT(NVARCHAR(1), s.NowEnabled), N'-'),
                                        CASE WHEN ISNULL(s.WasEnabled, 0) <> ISNULL(s.NowEnabled, 0) THEN N'   (changed)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY s.ProcessOrder)
    FROM @Steps AS s;

PRINT CONCAT(N'Eurostat SwitchBack - step before -> after:', NCHAR(10), @Report);

IF (@Refused = 1)
    BEGIN
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 3 [Mako]. Re-activate the legacy rows: ONE transaction.
-- -------------------------------------------------------------------------------------
USE [Mako];
GO

SET XACT_ABORT ON;

DECLARE @ToChange INT            = 0,
        @Changed  INT,
        @Report   NVARCHAR(MAX),
        @Msg      NVARCHAR(2048);

DECLARE @Rows TABLE
(
    Id        INT           NOT NULL PRIMARY KEY,
    Name      NVARCHAR(200) NOT NULL,
    WasActive BIT           NULL,
    NowActive BIT           NULL
);

INSERT INTO @Rows (Id, Name)
    VALUES (37, N'Eurostat nrg_cb_gasm'),
           (38, N'Eurostat nrg_ti_gasm'),
           (39, N'Eurostat nrg_chdd_m'),
           (40, N'Eurostat nrg_cb_pem'),
           (41, N'Eurostat nrg_te_gasm');

-- A NULL IsActive is inactive to the legacy loader (it reads IsActive = 1), so it counts as 0 here.
UPDATE r
    SET r.WasActive = ISNULL(a.IsActive, 0)
    FROM @Rows AS r
        JOIN vendor.API_Info AS a
            ON  a.Id = r.Id
            AND CONVERT(NVARCHAR(200), a.Name) COLLATE DATABASE_DEFAULT = r.Name;

SELECT @ToChange = COUNT(*)
    FROM @Rows AS r
    WHERE r.WasActive = 0;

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
                WHERE ISNULL(a.IsActive, 0) = 0;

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

            SET @Msg = CONCAT(N'Eurostat SwitchBack FAILED re-activating the legacy rows (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                              N' Rolled back. The step is already DISABLED: nothing feeds Mako until this is fixed and the script re-run.');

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
                                        CASE WHEN ISNULL(r.WasActive, 0) <> ISNULL(r.NowActive, 0) THEN N'   (changed)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY r.Id)
    FROM @Rows AS r;

PRINT CONCAT(N'Eurostat SwitchBack - legacy rows before -> after:', NCHAR(10), @Report);

PRINT CONCAT(N'Eurostat SwitchBack: rolled back at ', CONVERT(NVARCHAR(30), SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time', 120), N' Central. Follow-up (design §9.7):', NCHAR(10),
             N'  * the legacy API_Loader writes ESTAT again at its next tick (06:05 Central), through the H1/H2-patched procs (codes, IsDLP = 0), so the views keep working;', NCHAR(10),
             N'  * a patched proc fails its run loudly (51670) on a label arm does not know yet; the loader keeps running, so arm learns the label and the next legacy run succeeds;', NCHAR(10),
             N'  * left behind: DLP-written status-only rows (the views hide them), stale flags on rows the legacy updates, and withdrawals made meanwhile (not deleted, D4);', NCHAR(10),
             N'  * H2 and H5 are not reverted; ESTAT.nrg_chdd_m_Legacy is still there if ever needed;', NCHAR(10),
             N'  * to switch again: 2026-12-18_MakoEurostatSwitchLegacyOff.sql, then 2026-12-18_MakoEurostatSwitchDlpOn.sql - the merge resumes from MAX(dlp_last_update), which the legacy never touches, so every arm change made meanwhile is merged.');
GO

SET NOEXEC OFF;
GO
