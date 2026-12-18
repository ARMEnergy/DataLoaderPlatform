USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH6 (3 of 3) - Mako: DLP.merge_ercot_dam_lmp (design §9.1, §9.2, §9.3, §9.5 EH6; P6, R2, R5;
-- ER1, ER3, ER7, ER8, ER12; facts §13a items 1, 2, 3)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads ERCOT.arm read-only). 🔒 PROD write: owner only.
-- NUMBERING        Numbered after 004 to sit with this loader's scripts, but NOT run with 001-004:
--                  it runs at the cutover, after the Mako hotfixes it depends on (ORDER below).
-- ORDER (§10)      Step 8.5, AFTER EH4 and AFTER 005_MergeERCOTToMako.sql (DLP.MergeCursor). Then
--                  EH7. The core.AdditionalProcesses row (ProcessOrder 3, registered Enabled = 0) is
--                  enabled at step 8.6, then the manual catch-up (~550 delivery days, overnight), repeated
--                  until it prints "caught up":   EXEC Mako.DLP.merge_ercot_dam_lmp @MaxSeconds = 28800;
-- WHAT IT CHANGES  ONE transaction: CREATE OR ALTER PROCEDURE DLP.merge_ercot_dam_lmp; extended property
--                  DLP_ERCOT_EH6 on it; grant post-check. Nothing else.
--
-- HOW THE PROC RUNS
--   A session applock 'DLP.merge_ercot_dam_lmp' (timeout 0) makes a second caller PRINT and skip.
--   One part: ERCOT.arm.vw_Mako_DamLmp -> vendor.ERCOT_DAM_Hourly_LMPs (250M rows, in place, NO unique
--   index, REAL LMP: ER7, ER3).
--     @lo   = DLP.MergeCursor.CursorStampUtc - @LookbackMinutes (no row: 1900-01-01)
--     @upTo = MAX(ModifiedAtUtc) of the view, fixed at the start
--     touched days = the delivery days with an arm row stamped in [@lo, @upTo], each with its DAY STAMP
--     (the day's greatest stamp; one seek of IX_DamHourlyLmp_ModifiedAtUtc, which carries the key);
--     walked by the composite cursor (day stamp, day) (R2), @BatchDays days per batch (default 1: one
--     apply stamps a whole ~475k-row day with one instant).
--     The rows at the stored cursor's own position (its day, at its stamp) are left out: the batch that
--     set the cursor read them, and an apply is one transaction with one stamp (sql/ERCOT/003), so
--     re-reading them only made every run re-read the whole last merged day.
--   Per batch, ONE transaction. A day whose stamp is NEWER than the stored cursor is read WHOLE (all of
--   its arm rows; DeliveryDate passes through the view, so a clustered range read in arm). A day at or
--   behind the cursor (R2's look-back) is read only for its arm rows stamped in [@lo, @upTo]. The target
--   is FILTERED TO THE DAY and to the batch's HourEnding range (the Mako clustered prefix (DeliveryDate,
--   HourEnding)), matched on (DeliveryDate, HourEnding, BusName, DSTFlag) inside it:
--     D  tombstone of a row Mako holds -> pre-image archived 'DELETED_UPSTREAM', DELETE
--     U  DLP row older than arm        -> UPDATE LMP, ReportId = NULL, RecordDate = now, conduit, IsDLP = 1
--     R  legacy row whose LMP differs AS REAL (NULL-safe; REAL rounding is never a difference) ->
--        pre-image archived 'REPLACED_BY_DLP', UPDATE
--     I  key Mako lacks -> INSERT (ReportId NULL, ER8; RecordDate now; every NOT NULL column supplied)
--     identical legacy rows and unchanged DLP rows are not written (R5)
--   The cursor row only moves FORWARD (a look-back day re-merged behind it does not move it back, which
--   would turn the next run's look-back into whole-day re-reads).
--   GUARD 51720 (nothing of the day is written; the proc THROWs): an LMP that would not round-trip
--   through REAL (|x| >= 131,072 or CAST(ROUND(CAST(x AS FLOAT), 2) AS REAL) <> x; §13a item 3).
-- BUDGET @MaxSeconds 600 (ER1). One conduit.Loader_Log row per day. A day's MERGE escalates to a table
--   lock on vendor.ERCOT_DAM_Hourly_LMPs for its duration (no reader seen in 35 days, §13a item 18).
-- @CaughtUp  Optional, LAST parameter, BIT = NULL OUTPUT (added 2026-12-18 for the switch
--   script hotfixes/2026-12-18_MakoErcotSwitchDlpOn.sql, which loops on it):
--     1    = the proc caught up (exactly where it PRINTs "caught up");
--     0    = it stopped with work left (the @MaxSeconds budget ran out);
--     NULL = it did nothing, because another session holds the applock 'DLP.merge_ercot_dam_lmp'
--            (it is reset to NULL on entry, so a value passed in never survives a skip).
--   A guard (51720) or any other error is still THROWn, so OUTPUT is not returned then. Callers
--   passing no parameters (core.AdditionalProcesses runs the bare name) behave exactly as before.
-- REVERT  Disable the step (core.AdditionalProcesses.Enabled = 0), then DROP PROCEDURE
--         DLP.merge_ercot_dam_lmp; (a new object: nothing to restore).
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions (read-only).
-- -------------------------------------------------------------------------------------
-- The run's start, in server local time like sys.objects.modify_date: the verify step requires the
-- proc to be modified at or after it, so a failed CREATE cannot pass on an old body.
DROP TABLE IF EXISTS #EH6Run;

CREATE TABLE #EH6Run (StartedAt DATETIME NOT NULL);

INSERT INTO #EH6Run (StartedAt)
    VALUES (GETDATE());

DROP TABLE IF EXISTS #ErcotGrants;

CREATE TABLE #ErcotGrants
(
    Class          TINYINT       NOT NULL,
    SecurableName  NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL,
    ColumnName     SYSNAME       COLLATE DATABASE_DEFAULT NULL,
    Grantee        SYSNAME       COLLATE DATABASE_DEFAULT NOT NULL,
    PermissionName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    StateDesc      NVARCHAR(60)  COLLATE DATABASE_DEFAULT NOT NULL
);

INSERT INTO #ErcotGrants (Class, SecurableName, ColumnName, Grantee, PermissionName, StateDesc)
    SELECT p.class,
           CASE WHEN p.class = 1 THEN CONCAT(OBJECT_SCHEMA_NAME(p.major_id), N'.', OBJECT_NAME(p.major_id)) ELSE SCHEMA_NAME(p.major_id) END,
           CASE WHEN p.class = 1 AND p.minor_id > 0 THEN COL_NAME(p.major_id, p.minor_id) END,
           dp.name,
           p.permission_name,
           p.state_desc
        FROM sys.database_permissions AS p
            JOIN sys.database_principals AS dp
                ON dp.principal_id = p.grantee_principal_id
        WHERE (p.class = 3 AND SCHEMA_NAME(p.major_id) IN (N'ercot', N'vendor', N'staging', N'DLP'))
           OR (p.class = 1
               AND (OBJECT_SCHEMA_NAME(p.major_id) = N'ercot'
                    OR (OBJECT_SCHEMA_NAME(p.major_id) IN (N'vendor', N'staging', N'DLP') AND OBJECT_NAME(p.major_id) LIKE N'%ERCOT%')));

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX),
        @BadCount INT;

DECLARE @Have TABLE (ColumnName SYSNAME NOT NULL);

-- A transaction already open in this session is the DBA's (this script has opened none yet; the SET
-- after the header turns IMPLICIT_TRANSACTIONS off). It would swallow the COMMIT below, so refuse and
-- leave it alone.
IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
    END

IF (NOT EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.ERCOT_DAM_Hourly_LMPs')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_ERCOT_EH4'
    )
    OR COL_LENGTH(N'vendor.ERCOT_DAM_Hourly_LMPs', N'dlp_last_update') IS NULL
    OR COLUMNPROPERTY(OBJECT_ID(N'vendor.ERCOT_DAM_Hourly_LMPs'), N'ReportId', 'AllowsNull') = 0)
    BEGIN
        SET @Problems += N' EH4 has not been applied (no DLP_ERCOT_EH4, DLP columns or NULL-able ReportId on vendor.ERCOT_DAM_Hourly_LMPs).';
    END

IF (OBJECT_ID(N'vendor.ERCOT_DAM_Hourly_LMPs_Archive', N'U') IS NULL
    OR (
            SELECT COUNT(*)
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.ERCOT_DAM_Hourly_LMPs_Archive')
        ) <> (
            SELECT COUNT(*) + 2
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.ERCOT_DAM_Hourly_LMPs')
        ))
    BEGIN
        SET @Problems += N' vendor.ERCOT_DAM_Hourly_LMPs_Archive is missing or is not the table''s columns + 2.';
    END

IF (OBJECT_ID(N'DLP.MergeCursor', N'U') IS NULL)
    BEGIN
        SET @Problems += N' DLP.MergeCursor does not exist (run 005_MergeERCOTToMako.sql first).';
    END

IF (SCHEMA_ID(N'DLP') IS NULL
    OR OBJECT_ID(N'conduit.usp_Log_Loader_Results', N'P') IS NULL
    OR TYPE_ID(N'conduit.Merge_Results') IS NULL)
    BEGIN
        SET @Problems += N' Schema DLP, conduit.usp_Log_Loader_Results or conduit.Merge_Results is missing.';
    END

IF (DB_ID(N'ERCOT') IS NULL)
    BEGIN
        SET @Problems += N' Database ERCOT does not exist (deploy sql/ERCOT/001-004 first).';
    END
ELSE
    BEGIN
        INSERT INTO @Have (ColumnName)
            EXEC sp_executesql
                N'SELECT c.name
                      FROM ERCOT.sys.views AS v
                          JOIN ERCOT.sys.schemas AS s
                              ON s.schema_id = v.schema_id
                          JOIN ERCOT.sys.columns AS c
                              ON c.object_id = v.object_id
                      WHERE s.name = N''arm''
                        AND v.name = N''vw_Mako_DamLmp'';';

        SELECT @Bad = STRING_AGG(n.ColumnName, N', ')
            FROM (
                VALUES (N'DeliveryDate'), (N'HourEnding'), (N'BusName'), (N'LMP'), (N'DSTFlag'), (N'ModifiedAtUtc'), (N'IsDeleted')
            ) AS n (ColumnName)
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM @Have AS h
                        WHERE h.ColumnName = n.ColumnName
                  );

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' ERCOT.arm.vw_Mako_DamLmp is missing or lacks: ', @Bad, N'.');
            END
    END

-- The three DLP columns the merge writes, on EVERY Mako table it writes, typed as the hotfix that adds
-- them creates them (none exists in production until that hotfix has run). Lists each missing or
-- mistyped table.column with the hotfix that adds it. (The _Archive table receives them through d.*;
-- its shape is the _Archive check above.)
SELECT @Bad = STRING_AGG(CAST(CONCAT(t.TableName, N'.', n.ColumnName, CASE WHEN c.column_id IS NOT NULL THEN CONCAT(N' is ', a.TypeName) END,
                                     N' (', t.AddedBy, N')') AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY t.AddedBy, t.TableName, n.ColumnName),
       @BadCount = COUNT(*)
    FROM (
        VALUES (N'vendor.ERCOT_DAM_Hourly_LMPs', N'EH4: hotfixes/2026-12-17_MakoErcotDamLmp.sql')
    ) AS t (TableName, AddedBy)
        CROSS JOIN (
            VALUES (N'dlp_last_update', N'datetime2(3)'),
                   (N'update_timestamp',    N'datetime'),
                   (N'IsDLP',               N'bit')
        ) AS n (ColumnName, TypeName)
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(t.TableName, N'U')
            AND c.name = n.ColumnName
        CROSS APPLY (
            SELECT CASE
                       WHEN TYPE_NAME(c.user_type_id) = N'datetime2' THEN CONCAT(N'datetime2(', c.scale, N')')
                       ELSE TYPE_NAME(c.user_type_id)
                   END AS TypeName
        ) AS a
    WHERE c.column_id IS NULL
       OR a.TypeName <> n.TypeName;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' ', @BadCount, N' DLP column(s) missing or mistyped (want dlp_last_update datetime2(3), ',
                                N'update_timestamp datetime, IsDLP bit; run the hotfix named first): ', @Bad, N'.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'EH6 merge_ercot_dam_lmp refused, nothing changed. This script runs at the switch, after its Mako hotfixes, not with 001-004. Any ''Invalid column name'' errors that follow are SQL Server compiling the skipped procedure; it is NOT created. Problems:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'EH6 merge_ercot_dam_lmp: preconditions passed.';
    END
GO

SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

-- Before the script's own BEGIN TRANSACTION: an open transaction is the DBA's, so refuse without
-- touching it.
IF (@@TRANCOUNT > 0)
    BEGIN
        RAISERROR(N'EH6 merge_ercot_dam_lmp refused: a transaction is already open in this session; commit or roll it back yourself, then re-run. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        BEGIN TRANSACTION;
    END
GO

-- DLP_ERCOT_EH6 2026-12-17 (ERCOT design 9.2): see the header of
-- sql/ERCOT/007_MergeERCOTDamLmpToMako.sql. One part: DamLmp, one delivery day per batch.
CREATE OR ALTER PROCEDURE DLP.merge_ercot_dam_lmp
    @BatchDays       INT = 1,     -- delivery days per transaction (~475k rows each)
    @MaxSeconds      INT = 600,   -- stop starting new batches after this (ER1)
    @LookbackMinutes INT = 60,    -- re-read window behind the cursor
    @CaughtUp        BIT = NULL OUTPUT  -- 1 caught up, 0 stopped with work left, NULL skipped (applock held)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- NULL unless this call decides below; a skip on the applock leaves it NULL.
    SET @CaughtUp = NULL;

    DECLARE @MergeResults conduit.Merge_Results;

    DECLARE @ProcName   SYSNAME        = N'DLP.merge_ercot_dam_lmp',
            @LoaderName VARCHAR(150)   = 'ERCOT',
            @TableName  VARCHAR(150)   = 'vendor.ERCOT_DAM_Hourly_LMPs',
            @Part       SYSNAME        = N'DamLmp',
            @started    DATETIME2(3)   = SYSUTCDATETIME(),
            @now        DATETIME,
            @nowUtc     DATETIME2(3),
            @lo         DATETIME2(3),
            @cur        DATETIME2(3),                -- the stored cursor at the start (NULL: none yet)
            @curDay     DATE,
            @keepStamp  DATETIME2(3),                -- the stored cursor as this run advances it
            @keepDay    DATE,
            @upTo       DATETIME2(3),
            @cStamp     DATETIME2(3)   = '0001-01-01',
            @cDay       DATE           = '0001-01-01',
            @nStamp     DATETIME2(3),
            @nDay       DATE,
            @dFrom      DATE,
            @dTo        DATE,
            @hFrom      TINYINT,
            @hTo        TINYINT,
            @PartDone   BIT            = 0,
            @lock       INT,
            @Batches    INT            = 0,
            @Msg        NVARCHAR(2048);

    IF (@BatchDays IS NULL OR @BatchDays < 1)
        BEGIN
            SET @BatchDays = 1;
        END

    IF (@MaxSeconds IS NULL OR @MaxSeconds < 1)
        BEGIN
            SET @MaxSeconds = 600;
        END

    IF (@LookbackMinutes IS NULL OR @LookbackMinutes < 0)
        BEGIN
            SET @LookbackMinutes = 60;
        END

    -- WholeDay = 1: the day's stamp is newer than the stored cursor, so all of its rows are read;
    -- 0: a look-back day at or behind the cursor, read only for its rows stamped in [@lo, @upTo].
    CREATE TABLE #days (Day DATE NOT NULL PRIMARY KEY, DayStamp DATETIME2(3) NOT NULL, WholeDay BIT NOT NULL, UNIQUE (DayStamp, Day));
    CREATE TABLE #batch (Day DATE NOT NULL PRIMARY KEY, DayStamp DATETIME2(3) NOT NULL, WholeDay BIT NOT NULL);

    EXEC @lock = sp_getapplock @Resource = N'DLP.merge_ercot_dam_lmp', @LockMode = 'Exclusive',
                               @LockOwner = 'Session', @LockTimeout = 0;

    IF (@lock < 0)
        BEGIN
            PRINT 'DLP.merge_ercot_dam_lmp is already running in another session; skipped.';
            RETURN;
        END

    BEGIN TRY
        SELECT @cur = c.CursorStampUtc,
               @curDay = TRY_CONVERT(DATE, c.CursorKey, 23)
            FROM DLP.MergeCursor AS c
            WHERE c.ProcName = @ProcName
              AND c.PartName = @Part;

        SET @keepStamp = @cur;
        SET @keepDay = @curDay;
        SET @lo = DATEADD(MINUTE, -@LookbackMinutes, @cur);

        IF (@lo IS NULL)
            BEGIN
                SET @lo = '1900-01-01';
            END

        SELECT @upTo = MAX(v.ModifiedAtUtc)
            FROM ERCOT.arm.vw_Mako_DamLmp AS v;

        IF (@upTo IS NOT NULL AND @upTo >= @lo)
            BEGIN
                -- The rows at the cursor's own (day, stamp) are left out: the batch that set the cursor
                -- read them (one apply = one transaction = one stamp, sql/ERCOT/003).
                INSERT INTO #days (Day, DayStamp, WholeDay)
                    SELECT v.DeliveryDate,
                           MAX(v.ModifiedAtUtc),
                           CASE WHEN @cur IS NULL OR MAX(v.ModifiedAtUtc) > @cur THEN 1 ELSE 0 END
                        FROM ERCOT.arm.vw_Mako_DamLmp AS v
                        WHERE v.ModifiedAtUtc >= @lo
                          AND v.ModifiedAtUtc <= @upTo
                          AND (@cur IS NULL OR @curDay IS NULL OR v.DeliveryDate <> @curDay OR v.ModifiedAtUtc <> @cur)
                        GROUP BY v.DeliveryDate;
            END

        WHILE (DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
            BEGIN
                TRUNCATE TABLE #batch;

                INSERT INTO #batch (Day, DayStamp, WholeDay)
                    SELECT TOP (@BatchDays) d.Day, d.DayStamp, d.WholeDay
                        FROM #days AS d
                        WHERE d.DayStamp > @cStamp
                           OR (d.DayStamp = @cStamp AND d.Day > @cDay)
                        ORDER BY d.DayStamp, d.Day;

                IF (@@ROWCOUNT = 0)
                    BEGIN
                        SET @PartDone = 1;
                        BREAK;
                    END

                SELECT @dFrom = MIN(b.Day),
                       @dTo = MAX(b.Day)
                    FROM #batch AS b;

                SELECT TOP (1) @nStamp = b.DayStamp,
                               @nDay = b.Day
                    FROM #batch AS b
                    ORDER BY b.DayStamp DESC, b.Day DESC;

                DROP TABLE IF EXISTS #s_lmp;

                -- Days NEWER than the stored cursor: all of their arm rows (a clustered range read in arm;
                -- DeliveryDate passes through). SELECT ... INTO creates #s_lmp even when no day is whole.
                SELECT CAST(v.DeliveryDate AS DATE) AS DeliveryDate,
                       CAST(v.HourEnding AS TINYINT) AS HourEnding,
                       v.BusName,
                       CAST(v.LMP AS REAL) AS LMP,
                       v.DSTFlag,
                       v.ModifiedAtUtc,
                       CAST(v.IsDeleted AS BIT) AS IsDeleted,
                       CAST(NULL AS CHAR(1)) AS Act
                    INTO #s_lmp
                    FROM ERCOT.arm.vw_Mako_DamLmp AS v
                    WHERE v.DeliveryDate >= @dFrom
                      AND v.DeliveryDate <= @dTo
                      AND v.DeliveryDate IN (
                            SELECT b.Day
                                FROM #batch AS b
                                WHERE b.WholeDay = 1
                          )
                    OPTION (RECOMPILE);

                -- Look-back days (at or behind the stored cursor): only their rows stamped in [@lo, @upTo],
                -- one seek of IX_DamHourlyLmp_ModifiedAtUtc, never the whole ~475k-row day again; and not the
                -- cursor's own (day, stamp), which the batch that set the cursor read.
                INSERT INTO #s_lmp (DeliveryDate, HourEnding, BusName, LMP, DSTFlag, ModifiedAtUtc, IsDeleted, Act)
                    SELECT CAST(v.DeliveryDate AS DATE),
                           CAST(v.HourEnding AS TINYINT),
                           v.BusName,
                           CAST(v.LMP AS REAL),
                           v.DSTFlag,
                           v.ModifiedAtUtc,
                           CAST(v.IsDeleted AS BIT),
                           NULL
                        FROM ERCOT.arm.vw_Mako_DamLmp AS v
                        WHERE v.ModifiedAtUtc >= @lo
                          AND v.ModifiedAtUtc <= @upTo
                          AND (@cur IS NULL OR @curDay IS NULL OR v.DeliveryDate <> @curDay OR v.ModifiedAtUtc <> @cur)
                          AND v.DeliveryDate IN (
                                SELECT b.Day
                                    FROM #batch AS b
                                    WHERE b.WholeDay = 0
                              )
                        OPTION (RECOMPILE);

                -- The batch's HourEnding range: with the day range, the target's clustered prefix
                -- (DeliveryDate, HourEnding), so a small look-back batch locks only the hours it touches.
                SELECT @hFrom = MIN(s.HourEnding),
                       @hTo = MAX(s.HourEnding)
                    FROM #s_lmp AS s;

                -- 51720: a value REAL cannot store as its 2-dp image (design 9.2; §13a item 3 test).
                IF (EXISTS (
                        SELECT 1
                            FROM #s_lmp AS s
                            WHERE s.IsDeleted = 0
                              AND s.LMP IS NOT NULL
                              AND (ABS(CAST(s.LMP AS FLOAT)) >= 131072E0
                                   OR CAST(ROUND(CAST(s.LMP AS FLOAT), 2) AS REAL) <> s.LMP)
                    ))
                    BEGIN
                        SET @Msg = CONCAT(N'DLP.merge_ercot_dam_lmp: delivery day ', CONVERT(CHAR(10), @nDay, 23),
                                          N' holds an LMP that does not round-trip through REAL (more than 2 decimals, or |x| >= 131,072). Nothing of that day was written.');
                        THROW 51720, @Msg, 1;
                    END

                SET @now = CURRENT_TIMESTAMP;
                SET @nowUtc = SYSUTCDATETIME();
                DELETE FROM @MergeResults;

                BEGIN TRANSACTION;

                UPDATE s
                    SET s.Act = CASE
                                    WHEN d.Id IS NULL THEN CASE WHEN s.IsDeleted = 0 THEN 'I' END
                                    WHEN s.IsDeleted = 1 THEN 'D'
                                    WHEN d.dlp_last_update IS NOT NULL THEN CASE WHEN d.dlp_last_update < s.ModifiedAtUtc THEN 'U' END
                                    WHEN EXISTS (SELECT s.LMP EXCEPT SELECT d.LMP) THEN 'R'
                                END
                    FROM #s_lmp AS s
                        LEFT JOIN (
                            SELECT t.Id, t.DeliveryDate, t.HourEnding, t.BusName, t.DSTFlag, t.LMP, t.dlp_last_update
                                FROM vendor.ERCOT_DAM_Hourly_LMPs AS t WITH (UPDLOCK, HOLDLOCK)
                                WHERE t.DeliveryDate >= @dFrom
                                  AND t.DeliveryDate <= @dTo
                                  AND t.HourEnding >= @hFrom
                                  AND t.HourEnding <= @hTo
                        ) AS d
                            ON  d.DeliveryDate = s.DeliveryDate
                            AND d.HourEnding = s.HourEnding
                            AND d.BusName = s.BusName
                            AND d.DSTFlag = s.DSTFlag
                    OPTION (RECOMPILE);

                INSERT INTO vendor.ERCOT_DAM_Hourly_LMPs_Archive
                    SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                        FROM vendor.ERCOT_DAM_Hourly_LMPs AS d
                            JOIN #s_lmp AS s
                                ON  d.DeliveryDate = s.DeliveryDate
                                AND d.HourEnding = s.HourEnding
                                AND d.BusName = s.BusName
                                AND d.DSTFlag = s.DSTFlag
                        WHERE d.DeliveryDate >= @dFrom
                          AND d.DeliveryDate <= @dTo
                          AND d.HourEnding >= @hFrom
                          AND d.HourEnding <= @hTo
                          AND s.Act IN ('D', 'R')
                        OPTION (RECOMPILE);

                WITH dst AS (
                    SELECT t.*
                        FROM vendor.ERCOT_DAM_Hourly_LMPs AS t
                        WHERE t.DeliveryDate >= @dFrom
                          AND t.DeliveryDate <= @dTo
                          AND t.HourEnding >= @hFrom
                          AND t.HourEnding <= @hTo
                          AND t.DeliveryDate IN (
                                SELECT b.Day
                                    FROM #batch AS b
                              )
                )
                MERGE INTO dst
                USING (
                    SELECT s.*
                        FROM #s_lmp AS s
                        WHERE s.Act IS NOT NULL
                ) AS src
                    ON  dst.DeliveryDate = src.DeliveryDate
                    AND dst.HourEnding = src.HourEnding
                    AND dst.BusName = src.BusName
                    AND dst.DSTFlag = src.DSTFlag
                WHEN MATCHED AND src.Act = 'D' THEN
                    DELETE
                WHEN MATCHED AND src.Act IN ('U', 'R') THEN
                    UPDATE SET
                        dst.LMP = src.LMP,
                        dst.ReportId = NULL,
                        dst.RecordDate = @now,
                        dst.dlp_last_update = src.ModifiedAtUtc,
                        dst.update_timestamp = @now,
                        dst.IsDLP = 1
                WHEN NOT MATCHED BY TARGET AND src.Act = 'I' THEN
                    INSERT (ReportId, RecordDate, DeliveryDate, HourEnding, BusName, LMP, DSTFlag,
                            dlp_last_update, update_timestamp, IsDLP)
                    VALUES (NULL, @now, src.DeliveryDate, src.HourEnding, src.BusName, src.LMP, src.DSTFlag,
                            src.ModifiedAtUtc, @now, 1)
                OUTPUT $action INTO @MergeResults (Action)
                OPTION (RECOMPILE);

                -- The cursor only moves FORWARD: a look-back day re-merged behind it must not move it back
                -- (the next run would then re-read, whole, the days it had already passed).
                IF (@keepStamp IS NULL OR @nStamp > @keepStamp OR (@nStamp = @keepStamp AND @nDay > @keepDay))
                    BEGIN
                        UPDATE DLP.MergeCursor
                            SET CursorStampUtc = @nStamp,
                                CursorKey = CONVERT(NVARCHAR(400), @nDay, 23),
                                UpdatedAtUtc = @nowUtc
                            WHERE ProcName = @ProcName
                              AND PartName = @Part;

                        IF (@@ROWCOUNT = 0)
                            BEGIN
                                INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                                    VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nDay, 23), @nowUtc);
                            END

                        SET @keepStamp = @nStamp;
                        SET @keepDay = @nDay;
                    END

                EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

                COMMIT TRANSACTION;

                SET @cStamp = @nStamp;
                SET @cDay = @nDay;
                SET @Batches += 1;
            END

        EXEC sp_releaseapplock @Resource = N'DLP.merge_ercot_dam_lmp', @LockOwner = 'Session';

        IF (@PartDone = 1)
            BEGIN
                SET @CaughtUp = 1;
                PRINT CONCAT('DLP.merge_ercot_dam_lmp: caught up (', @Batches, ' batch(es)).');
            END
        ELSE
            BEGIN
                SET @CaughtUp = 0;
                PRINT CONCAT('DLP.merge_ercot_dam_lmp: NOT caught up - the ', @MaxSeconds, ' s budget ran out after ', @Batches,
                             ' day batch(es). The next run resumes from DLP.MergeCursor.');
            END
    END TRY
    BEGIN CATCH
        IF (XACT_STATE() <> 0)
            BEGIN
                ROLLBACK TRANSACTION;
            END

        IF (APPLOCK_MODE('public', N'DLP.merge_ercot_dam_lmp', 'Session') <> 'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_ercot_dam_lmp', @LockOwner = 'Session';
            END;

        THROW;
    END CATCH
END;
GO

-- -------------------------------------------------------------------------------------
-- Verify, grant post-check, marker, COMMIT.
-- -------------------------------------------------------------------------------------
SET XACT_ABORT ON;

DECLARE @Msg           NVARCHAR(2048),
        @MissingGrants NVARCHAR(MAX),
        @Marker        SQL_VARIANT,
        @RunStarted    DATETIME;

BEGIN TRY
    IF (@@TRANCOUNT <> 1)
        BEGIN
            THROW 51738, N'EH6 merge_ercot_dam_lmp: the transaction is not open (an earlier batch failed).', 1;
        END

    IF (OBJECT_ID(N'tempdb..#ErcotGrants') IS NULL OR OBJECT_ID(N'tempdb..#EH6Run') IS NULL)
        BEGIN
            THROW 51738, N'EH6 merge_ercot_dam_lmp: #ErcotGrants or #EH6Run is missing (the script was run in pieces); rolling back.', 1;
        END

    SELECT @RunStarted = r.StartedAt
        FROM #EH6Run AS r;

    -- Re-created by THIS run (a failed CREATE OR ALTER on a re-run must not pass on the previous body).
    IF (NOT EXISTS (
            SELECT 1
                FROM sys.sql_modules AS m
                    JOIN sys.objects AS o
                        ON o.object_id = m.object_id
                WHERE m.object_id = OBJECT_ID(N'DLP.merge_ercot_dam_lmp')
                  AND m.definition LIKE N'%DLP_ERCOT_EH6%'
                  AND m.uses_quoted_identifier = 1
                  AND m.uses_ansi_nulls = 1
                  AND o.modify_date >= @RunStarted
        ))
        BEGIN
            THROW 51738, N'EH6 merge_ercot_dam_lmp: the proc was not re-created by this run (its CREATE failed); rolling back.', 1;
        END

    SELECT @MissingGrants = STRING_AGG(CAST(CONCAT(g.StateDesc, N' ', g.PermissionName, N' ON ', g.SecurableName,
                                                   CASE WHEN g.ColumnName IS NOT NULL THEN CONCAT(N' (', g.ColumnName, N')') END,
                                                   N' TO ', g.Grantee) AS NVARCHAR(MAX)), N'; ')
        FROM #ErcotGrants AS g
        WHERE NOT EXISTS (
                SELECT 1
                    FROM sys.database_permissions AS p
                        JOIN sys.database_principals AS dp
                            ON dp.principal_id = p.grantee_principal_id
                    WHERE p.class = g.Class
                      AND p.major_id = CASE WHEN g.Class = 1 THEN OBJECT_ID(g.SecurableName) ELSE SCHEMA_ID(g.SecurableName) END
                      AND p.minor_id = CASE WHEN g.ColumnName IS NULL THEN 0 ELSE COLUMNPROPERTY(OBJECT_ID(g.SecurableName), g.ColumnName, 'ColumnId') END
                      AND dp.name COLLATE DATABASE_DEFAULT = g.Grantee
                      AND p.permission_name COLLATE DATABASE_DEFAULT = g.PermissionName
                      AND p.state_desc COLLATE DATABASE_DEFAULT = g.StateDesc
              );

    IF (@MissingGrants IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'EH6 merge_ercot_dam_lmp GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). Rolling back.');
            THROW 51729, @Msg, 1;
        END

    SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'ERCOT EH6 applied ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

    IF (EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(N'DLP.merge_ercot_dam_lmp')
                  AND ep.minor_id = 0
                  AND ep.name = N'DLP_ERCOT_EH6'
        ))
        BEGIN
            EXEC sp_updateextendedproperty @name = N'DLP_ERCOT_EH6', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'DLP', @level1type = N'PROCEDURE', @level1name = N'merge_ercot_dam_lmp';
        END
    ELSE
        BEGIN
            EXEC sp_addextendedproperty @name = N'DLP_ERCOT_EH6', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'DLP', @level1type = N'PROCEDURE', @level1name = N'merge_ercot_dam_lmp';
        END

    COMMIT TRANSACTION;

    PRINT N'EH6 merge_ercot_dam_lmp done: DLP.merge_ercot_dam_lmp in place; grants intact; marker DLP_ERCOT_EH6 set. Next: EH7.';
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'EH6 merge_ercot_dam_lmp FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH
GO

SET NOEXEC OFF;
GO
