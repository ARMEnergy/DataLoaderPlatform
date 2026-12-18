USE [Mako];
GO

-- =====================================================================================
-- ERCOT - DataLoaderPlatform + Mako: SWITCH BACK (the rollback lever, design §9.7: per step, downstream
-- first)
--
-- WHERE IT RUNS    ARMH-OPSDB01: Mako (guards), DataLoaderPlatform, then Mako. 🔒 PROD write: owner only.
-- WHEN             At any time after 2026-12-18_MakoErcotSwitchLegacyOff.sql /
--                  2026-12-18_MakoErcotSwitchDlpOn.sql (design §10 step 11).
-- ⚠ SCOPE          (first batch) Each step rolls back alone (§9.7):
--                    @RollBackStep1 = 1: 'Mako.DLP.merge_ercot'         + API_Info 12, 13, 14, 22, 27, 28, 29,
--                                        30, 32 + ExcelParser 7, 8, 9 + FileDownloader source 1;
--                    @RollBackStep2 = 1: 'Mako.DLP.merge_ercot_sced'    + API_Info 44 + ExcelParser 43 +
--                                        FileDownloader source 1;
--                    @RollBackStep3 = 1: 'Mako.DLP.merge_ercot_dam_lmp' + API_Info 42 + ExcelParser 41 +
--                                        FileDownloader source 1.
--                  All three are 1 by default (a full rollback).
-- WHAT IT CHANGES  Because of P8 (the patched procs write the new shapes) rollback is the reverse switch,
--                  DOWNSTREAM FIRST, so a queued document is never downloaded with nothing to parse it:
--                    1. [DataLoaderPlatform] ONE transaction: the step(s) in scope Enabled 1 -> 0;
--                    2. [Mako] ONE transaction, in this order: vendor.ExcelParser_Info rows IsActive -> 1,
--                       then download.FileDownloader_Info Id 1 -> 1, then vendor.API_Info rows -> 1.
--                  Never touches data or schema (the swaps, the DAM SPP index and the fuel-mix key stay).
--                  A merge call already running finishes its current batches (at most its @MaxSeconds).
--                  Prints before -> after and the follow-up notes.
-- GUARD            Minimal: refuses, changing nothing, if a transaction is already open in this session,
--                  no step is selected, one of the seventeen legacy rows is missing or not the expected
--                  one (API_Info / ExcelParser by Id AND Name; FileDownloader_Info Id 1 by Id AND "ERCOT"
--                  in its Name, ListTable or UpdateTable), or a step row is missing.
-- RE-RUNNABLE      Yes. With the steps in scope disabled and their rows active it changes nothing.
-- REVERT           Switch again: 2026-12-18_MakoErcotSwitchLegacyOff.sql (its three stages), then
--                  2026-12-18_MakoErcotSwitchDlpOn.sql. The merges resume from DLP.MergeCursor, which the
--                  legacy never touches.
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 1 [Mako]. Scope and guards (read-only).
-- -------------------------------------------------------------------------------------
-- ⚠ SCOPE
DECLARE @RollBackStep1 BIT = 1,   -- merge_ercot + API 12-14, 22, 27-30, 32 + ExcelParser 7, 8, 9
        @RollBackStep2 BIT = 1,   -- merge_ercot_sced + API 44 + ExcelParser 43
        @RollBackStep3 BIT = 1;   -- merge_ercot_dam_lmp + API 42 + ExcelParser 41

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX);

SET @RollBackStep1 = ISNULL(@RollBackStep1, 0);
SET @RollBackStep2 = ISNULL(@RollBackStep2, 0);
SET @RollBackStep3 = ISNULL(@RollBackStep3, 0);

IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
    END

IF (@RollBackStep1 = 0 AND @RollBackStep2 = 0 AND @RollBackStep3 = 0)
    BEGIN
        SET @Problems += N' No step is selected (@RollBackStep1 / 2 / 3 are all 0).';
    END

DROP TABLE IF EXISTS #ErcotLegacy;

CREATE TABLE #ErcotLegacy
(
    Kind      VARCHAR(3)    COLLATE DATABASE_DEFAULT NOT NULL,   -- API vendor.API_Info, FD download.FileDownloader_Info, EP vendor.ExcelParser_Info
    Id        INT           NOT NULL,
    Name      NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,       -- expected; NULL for FD (guarded by "ERCOT")
    Found     BIT           NOT NULL,
    FoundName NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    NameOk    BIT           NOT NULL,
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
        l.FoundName = CONVERT(NVARCHAR(200), a.Name)
    FROM #ErcotLegacy AS l
        JOIN vendor.API_Info AS a
            ON a.Id = l.Id
    WHERE l.Kind = 'API';

UPDATE l
    SET l.Found = 1,
        l.FoundName = CONVERT(NVARCHAR(200), f.Name),
        l.NameOk = CASE WHEN f.Name = N'ERCOT Documents' THEN 1 ELSE 0 END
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
                      l.FoundName = CONVERT(NVARCHAR(200), e.Name)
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
                SET @Problems += CONCAT(N' DataLoaderPlatform.core.AdditionalProcesses has no ERCOT row ', @Bad, N'.');
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'ERCOT SwitchBack refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        -- Carried to the later batches (variables do not survive GO).
        EXEC sp_set_session_context @key = N'DLPSwitch.RollBackStep1', @value = @RollBackStep1;
        EXEC sp_set_session_context @key = N'DLPSwitch.RollBackStep2', @value = @RollBackStep2;
        EXEC sp_set_session_context @key = N'DLPSwitch.RollBackStep3', @value = @RollBackStep3;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 2 [DataLoaderPlatform]. Disable the step(s) in scope FIRST: ONE transaction.
-- -------------------------------------------------------------------------------------
USE [DataLoaderPlatform];
GO

SET XACT_ABORT ON;

DECLARE @RollBackStep1 BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.RollBackStep1')),
        @RollBackStep2 BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.RollBackStep2')),
        @RollBackStep3 BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.RollBackStep3')),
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
    VALUES (N'Mako.DLP.merge_ercot',         1, ISNULL(@RollBackStep1, 0)),
           (N'Mako.DLP.merge_ercot_sced',    2, ISNULL(@RollBackStep2, 0)),
           (N'Mako.DLP.merge_ercot_dam_lmp', 3, ISNULL(@RollBackStep3, 0));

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
    WHERE s.InScope = 1
      AND s.WasEnabled = 1;

IF (@@TRANCOUNT > 0
    OR @RollBackStep1 IS NULL
    OR @RollBackStep2 IS NULL
    OR @RollBackStep3 IS NULL
    OR EXISTS (
            SELECT 1
                FROM @Steps AS s
                WHERE s.WasEnabled IS NULL
        ))
    BEGIN
        SET @Refused = 1;

        RAISERROR(N'ERCOT SwitchBack refused in DataLoaderPlatform, nothing changed: a transaction is open in this session, a step row is missing, or the scope settings are missing (run the whole script).', 16, 1);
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
                        AND li.Name = 'ERCOT'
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
            SET @Msg = CONCAT(N'ERCOT SwitchBack FAILED disabling the step(s) (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                              N' Rolled back; nothing changed, and the legacy relay was NOT re-activated.');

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
                                        CASE WHEN ISNULL(s.WasEnabled, 0) <> ISNULL(s.NowEnabled, 0) THEN N'   (changed)' ELSE N'' END,
                                        CASE WHEN s.InScope = 0 THEN N'   (not in scope)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY s.ProcessOrder)
    FROM @Steps AS s;

PRINT CONCAT(N'ERCOT SwitchBack - steps before -> after:', NCHAR(10), @Report);

IF (@Refused = 1)
    BEGIN
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 3 [Mako]. Re-activate the relay rows in scope, DOWNSTREAM FIRST: ONE transaction.
-- -------------------------------------------------------------------------------------
USE [Mako];
GO

SET XACT_ABORT ON;

DECLARE @RollBackStep1 BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.RollBackStep1')),
        @RollBackStep2 BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.RollBackStep2')),
        @RollBackStep3 BIT            = CONVERT(BIT, SESSION_CONTEXT(N'DLPSwitch.RollBackStep3')),
        @Expected      INT            = 0,
        @ChangedEp     INT            = 0,
        @ChangedFd     INT            = 0,
        @ChangedApi    INT            = 0,
        @Report        NVARCHAR(MAX),
        @Msg           NVARCHAR(2048);

DROP TABLE IF EXISTS #ErcotRelay;

CREATE TABLE #ErcotRelay
(
    Kind      VARCHAR(3)    COLLATE DATABASE_DEFAULT NOT NULL,   -- API, FD, EP (as in part 1)
    Id        INT           NOT NULL,
    Name      NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,       -- expected; NULL for FD
    Step      TINYINT       NULL,                                -- the merge step it belongs to; NULL = FD (every step)
    InScope   BIT           NOT NULL,
    WasActive BIT           NULL,
    NowActive BIT           NULL,
    PRIMARY KEY (Kind, Id)
);

INSERT INTO #ErcotRelay (Kind, Id, Name, Step, InScope)
    VALUES ('API', 12, N'ERCOT Historical RTM Load Zone and Hub Prices', 1,    0),
           ('API', 13, N'ERCOT Historical DAM Load Zone and Hub Prices', 1,    0),
           ('API', 14, N'ERCOT DAM Settlement Point Prices',             1,    0),
           ('API', 22, N'ERCOT Actual System Load by Forecast Zone',     1,    0),
           ('API', 27, N'ERCOT LF By Model & Study Area',                1,    0),
           ('API', 28, N'ERCOT LF By Model & Weather Zone',              1,    0),
           ('API', 29, N'ERCOT WPP Hourly Actual Forcast Geo',           1,    0),
           ('API', 30, N'ERCOT SPP Hourly Actual Forcast Geo',           1,    0),
           ('API', 32, N'ERCOT Fuel Mix',                                1,    0),
           ('API', 44, N'ERCOT LMPSROSNODENP',                           2,    0),
           ('API', 42, N'ERCOT DAM Hourly LMPs',                         3,    0),
           ('FD',  1,  N'ERCOT Documents',                                NULL, 0),
           ('EP',  7,  N'Historical RTM Load Zone and Hub Prices',       1,    0),
           ('EP',  8,  N'Historical DAM Load Zone and Hub Prices',       1,    0),
           ('EP',  9,  N'DAM Settlement Point Prices',                   1,    0),
           ('EP',  43, N'ERCOT LMPSROSNODENP',                           2,    0),
           ('EP',  41, N'DAM Hourly LMPs',                               3,    0);

UPDATE #ErcotRelay
    SET InScope = CASE
                      WHEN Step IS NULL THEN CASE WHEN ISNULL(@RollBackStep1, 0) = 1 OR ISNULL(@RollBackStep2, 0) = 1 OR ISNULL(@RollBackStep3, 0) = 1 THEN 1 ELSE 0 END
                      WHEN Step = 1 THEN ISNULL(@RollBackStep1, 0)
                      WHEN Step = 2 THEN ISNULL(@RollBackStep2, 0)
                      ELSE ISNULL(@RollBackStep3, 0)
                  END;

-- A NULL IsActive is inactive to the legacy apps (they read IsActive = 1), so it counts as 0 here.
UPDATE l
    SET l.WasActive = ISNULL(a.IsActive, 0)
    FROM #ErcotRelay AS l
        JOIN vendor.API_Info AS a
            ON  a.Id = l.Id
            AND CONVERT(NVARCHAR(200), a.Name) COLLATE DATABASE_DEFAULT = l.Name
    WHERE l.Kind = 'API';

UPDATE l
    SET l.WasActive = ISNULL(f.IsActive, 0)
    FROM #ErcotRelay AS l
        JOIN download.FileDownloader_Info AS f
            ON f.Id = l.Id
    WHERE l.Kind = 'FD'
      AND f.Name = N'ERCOT Documents';

EXEC sp_executesql
    N'UPDATE l
          SET l.WasActive = ISNULL(e.IsActive, 0)
          FROM #ErcotRelay AS l
              JOIN vendor.ExcelParser_Info AS e
                  ON  e.Id = l.Id
                  AND CONVERT(NVARCHAR(200), e.Name) COLLATE DATABASE_DEFAULT = l.Name
          WHERE l.Kind = ''EP'';';

SELECT @Expected = COUNT(*)
    FROM #ErcotRelay AS l
    WHERE l.InScope = 1
      AND l.WasActive = 0;

IF (@Expected > 0)
    BEGIN
        BEGIN TRY
            BEGIN TRANSACTION;

            -- 1. ExcelParser (the most downstream).
            EXEC sp_executesql
                N'UPDATE e
                      SET e.IsActive = 1
                      FROM vendor.ExcelParser_Info AS e
                          JOIN #ErcotRelay AS l
                              ON  l.Kind = ''EP''
                              AND l.Id = e.Id
                              AND l.Name = CONVERT(NVARCHAR(200), e.Name) COLLATE DATABASE_DEFAULT
                      WHERE l.InScope = 1
                        AND ISNULL(e.IsActive, 0) = 0;

                  SET @n = @@ROWCOUNT;',
                N'@n INT OUTPUT',
                @n = @ChangedEp OUTPUT;

            -- 2. FileDownloader source 1.
            UPDATE f
                SET f.IsActive = 1
                FROM download.FileDownloader_Info AS f
                    JOIN #ErcotRelay AS l
                        ON  l.Kind = 'FD'
                        AND l.Id = f.Id
                WHERE l.InScope = 1
                  AND ISNULL(f.IsActive, 0) = 0
                  AND f.Name = N'ERCOT Documents';

            SET @ChangedFd = @@ROWCOUNT;

            -- 3. The API_Info rows (the most upstream).
            UPDATE a
                SET a.IsActive = 1
                FROM vendor.API_Info AS a
                    JOIN #ErcotRelay AS l
                        ON  l.Kind = 'API'
                        AND l.Id = a.Id
                        AND l.Name = CONVERT(NVARCHAR(200), a.Name) COLLATE DATABASE_DEFAULT
                WHERE l.InScope = 1
                  AND ISNULL(a.IsActive, 0) = 0;

            SET @ChangedApi = @@ROWCOUNT;

            IF (@ChangedEp + @ChangedFd + @ChangedApi <> @Expected)
                BEGIN
                    SET @Msg = CONCAT(N're-activated ', @ChangedEp + @ChangedFd + @ChangedApi, N' row(s) where ', @Expected, N' were expected; rolling back.');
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

            SET @Msg = CONCAT(N'ERCOT SwitchBack FAILED re-activating the legacy relay (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                              N' Rolled back. The step(s) are already DISABLED: nothing feeds those ERCOT tables until this is fixed and the script re-run.');

            RAISERROR(N'%s', 16, 1, @Msg);
        END CATCH
    END

UPDATE l
    SET l.NowActive = ISNULL(a.IsActive, 0)
    FROM #ErcotRelay AS l
        JOIN vendor.API_Info AS a
            ON a.Id = l.Id
    WHERE l.Kind = 'API';

UPDATE l
    SET l.NowActive = ISNULL(f.IsActive, 0)
    FROM #ErcotRelay AS l
        JOIN download.FileDownloader_Info AS f
            ON f.Id = l.Id
    WHERE l.Kind = 'FD';

EXEC sp_executesql
    N'UPDATE l
          SET l.NowActive = ISNULL(e.IsActive, 0)
          FROM #ErcotRelay AS l
              JOIN vendor.ExcelParser_Info AS e
                  ON e.Id = l.Id
          WHERE l.Kind = ''EP'';';

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  ',
                                        CASE l.Kind WHEN 'API' THEN N'vendor.API_Info ' WHEN 'FD' THEN N'download.FileDownloader_Info ' ELSE N'vendor.ExcelParser_Info ' END,
                                        l.Id, N'  ', ISNULL(l.Name, N'(FileDownloader source 1)'), N'  IsActive ',
                                        ISNULL(CONVERT(NVARCHAR(1), l.WasActive), N'-'), N' -> ', ISNULL(CONVERT(NVARCHAR(1), l.NowActive), N'-'),
                                        CASE WHEN ISNULL(l.WasActive, 0) <> ISNULL(l.NowActive, 0) THEN N'   (changed)' ELSE N'' END,
                                        CASE WHEN l.InScope = 0 THEN N'   (not in scope)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY CASE l.Kind WHEN 'EP' THEN 1 WHEN 'FD' THEN 2 ELSE 3 END, l.Id)
    FROM #ErcotRelay AS l;

PRINT CONCAT(N'ERCOT SwitchBack - legacy relay before -> after (downstream first):', NCHAR(10), @Report);

PRINT CONCAT(N'ERCOT SwitchBack: rolled back at ', CONVERT(NVARCHAR(30), SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time', 120), N' Central. Follow-up (design §9.7):', NCHAR(10),
             N'  * DLP rows stay; the patched procs write the new shapes (PostedRepeatFlag = 0, DSTFlag-keyed DAM SPP, keyed SCED), so the views keep working;', NCHAR(10),
             N'  * MIS keeps 31 days (DAM) and 5 days (SCED) of documents, so the legacy can only reach back that far; DLP rows cover the earlier days;', NCHAR(10),
             N'  * the ''ERCOT Loader Complete'' email returns with the legacy DAM SPP proc (EH2: after a successful MERGE only);', NCHAR(10),
             N'  * NOT reverted: the swaps (EH3, EH5), the DAM SPP index (EH2), the fuel-mix key (EH1); undoing a swap is possible only while its _Old table exists;', NCHAR(10),
             N'  * FileDownloader source 1 is active again: whichever FileDownloader is live picks it up (docs/runbooks/filedownloader.md);', NCHAR(10),
             N'  * to switch again: 2026-12-18_MakoErcotSwitchLegacyOff.sql (its three stages), then 2026-12-18_MakoErcotSwitchDlpOn.sql - the merges resume from DLP.MergeCursor, which the legacy never touches.');
GO

SET NOEXEC OFF;
GO

DROP TABLE IF EXISTS #ErcotLegacy;
DROP TABLE IF EXISTS #ErcotRelay;

EXEC sp_set_session_context @key = N'DLPSwitch.RollBackStep1', @value = NULL;
EXEC sp_set_session_context @key = N'DLPSwitch.RollBackStep2', @value = NULL;
EXEC sp_set_session_context @key = N'DLPSwitch.RollBackStep3', @value = NULL;
GO
