USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH6 (2 of 3) - Mako: DLP.merge_ercot_sced (design §9.1, §9.2, §9.3, §9.5 EH6; P6, R2, R5;
-- ER1, ER6, ER8, ER12; facts §13a items 1, 2)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads ERCOT.arm read-only). 🔒 PROD write: owner only.
-- NUMBERING        Numbered after 004 to sit with this loader's scripts, but NOT run with 001-004:
--                  it runs at the cutover, after the Mako hotfixes it depends on (ORDER below).
-- ORDER (§10)      Step 8.5, AFTER EH5b (the keyed table with ReportDate) and AFTER
--                  005_MergeERCOTToMako.sql (which creates DLP.MergeCursor). Then EH7. The
--                  core.AdditionalProcesses row (ProcessOrder 2, registered Enabled = 0) is enabled at
--                  step 8.6, then the manual catch-up (~500 SCED days, overnight), repeated until it prints
--                  "caught up":   EXEC Mako.DLP.merge_ercot_sced @MaxSeconds = 28800;
-- WHAT IT CHANGES  ONE transaction: CREATE OR ALTER PROCEDURE DLP.merge_ercot_sced; extended property
--                  DLP_ERCOT_EH6 on it; grant post-check. Nothing else.
--
-- HOW THE PROC RUNS  As DLP.merge_ercot (see that script's header), with one part:
--   ERCOT.arm.vw_Mako_Sced -> vendor.ERCOT_LMPSROSNODENP, keyed (SCEDTimestamp, RepeatedHourFlag,
--   SettlementPoint) = PK_ERCOT_LMPSROSNODENP (EH5b). The view expands arm.fn_Mako_Sced inline, so
--   the cursor seeks IX_ScedLmp_ModifiedAtUtc; scope = SCEDTimestamp, so a batch is a set of whole SCED
--   runs (~1,100 rows each) and a day's apply (~340k rows, one stamp) is split into ~100k-row batches.
--   Every statement on the target (the classification read WITH (UPDLOCK, HOLDLOCK), the archive
--   insert and the MERGE's target CTE) is bounded by the batch's MIN..MAX SCEDTimestamp, a range seek on
--   the clustered PK, with OPTION (RECOMPILE): key equality alone let a hash plan scan and U-lock the
--   whole 160M-row table for every batch.
--     D  tombstone of a row Mako holds -> pre-image archived 'DELETED_UPSTREAM', DELETE
--     U  DLP row older than arm        -> UPDATE LMP, ReportId = NULL, RecordDate = now, conduit, IsDLP = 1
--     R  legacy row whose LMP differs (FLOAT, NULL-safe) -> pre-image archived 'REPLACED_BY_DLP', UPDATE
--     I  key Mako lacks (the 23 lost intervals, the 8 repeated-hour runs, §13a) -> INSERT with
--        ReportDate (the view's CONVERT(varchar(19), SCEDTimestamp, 120)) and ReportId NULL (ER8)
--   ReportDate is a function of the key, so an UPDATE never touches it: legacy rows keep the
--   ExcelParser log's value (§9.9 item 5).
--   No REAL column here (LMP is FLOAT), so guard 51720 does not apply.
-- BUDGET @MaxSeconds 300 (ER1). One conduit.Loader_Log row per batch.
-- @CaughtUp  Optional, LAST parameter, BIT = NULL OUTPUT (added 2026-12-18 for the switch
--   script hotfixes/2026-12-18_MakoErcotSwitchDlpOn.sql, which loops on it):
--     1    = the proc caught up (exactly where it PRINTs "caught up");
--     0    = it stopped with work left (the @MaxSeconds budget ran out);
--     NULL = it did nothing, because another session holds the applock 'DLP.merge_ercot_sced'
--            (it is reset to NULL on entry, so a value passed in never survives a skip).
--   An error is still THROWn, so OUTPUT is not returned then. Callers passing no parameters
--   (core.AdditionalProcesses runs the bare name) behave exactly as before.
-- REVERT  Disable the step (core.AdditionalProcesses.Enabled = 0), then DROP PROCEDURE
--         DLP.merge_ercot_sced; (a new object: nothing to restore).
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
              AND ep.major_id = OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_ERCOT_EH5b'
    )
    OR COL_LENGTH(N'vendor.ERCOT_LMPSROSNODENP', N'ReportDate') IS NULL
    OR COLUMNPROPERTY(OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP'), N'ReportId', 'AllowsNull') = 0)
    BEGIN
        SET @Problems += N' EH5b has not been applied (no DLP_ERCOT_EH5b, ReportDate or NULL-able ReportId on vendor.ERCOT_LMPSROSNODENP).';
    END

IF (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_Archive', N'U') IS NULL
    OR (
            SELECT COUNT(*)
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_Archive')
        ) <> (
            SELECT COUNT(*) + 2
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP')
        ))
    BEGIN
        SET @Problems += N' vendor.ERCOT_LMPSROSNODENP_Archive is missing or is not the table''s columns + 2.';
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
                        AND v.name = N''vw_Mako_Sced'';';

        SELECT @Bad = STRING_AGG(n.ColumnName, N', ')
            FROM (
                VALUES (N'SCEDTimestamp'), (N'RepeatedHourFlag'), (N'SettlementPoint'), (N'LMP'), (N'ReportDate'), (N'ModifiedAtUtc'), (N'IsDeleted')
            ) AS n (ColumnName)
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM @Have AS h
                        WHERE h.ColumnName = n.ColumnName
                  );

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' ERCOT.arm.vw_Mako_Sced is missing or lacks: ', @Bad, N'.');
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
        VALUES (N'vendor.ERCOT_LMPSROSNODENP', N'EH5a/EH5b: hotfixes/2026-12-17_MakoErcotScedBuild.sql + hotfixes/2026-12-17_MakoErcotScedSwap.sql')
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
        RAISERROR(N'EH6 merge_ercot_sced refused, nothing changed. This script runs at the switch, after its Mako hotfixes, not with 001-004. Any ''Invalid column name'' errors that follow are SQL Server compiling the skipped procedure; it is NOT created. Problems:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'EH6 merge_ercot_sced: preconditions passed.';
    END
GO

SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

-- Before the script's own BEGIN TRANSACTION: an open transaction is the DBA's, so refuse without
-- touching it.
IF (@@TRANCOUNT > 0)
    BEGIN
        RAISERROR(N'EH6 merge_ercot_sced refused: a transaction is already open in this session; commit or roll it back yourself, then re-run. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        BEGIN TRANSACTION;
    END
GO

-- DLP_ERCOT_EH6 2026-12-17 (ERCOT design 9.2): see the header of
-- sql/ERCOT/006_MergeERCOTScedToMako.sql. One part: Sced.
CREATE OR ALTER PROCEDURE DLP.merge_ercot_sced
    @BatchRows       INT = 100000,   -- arm rows per transaction (whole SCED runs)
    @MaxSeconds      INT = 300,      -- stop starting new batches after this (ER1)
    @LookbackMinutes INT = 60,       -- re-read window behind the cursor
    @CaughtUp        BIT = NULL OUTPUT  -- 1 caught up, 0 stopped with work left, NULL skipped (applock held)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- NULL unless this call decides below; a skip on the applock leaves it NULL.
    SET @CaughtUp = NULL;

    DECLARE @MergeResults conduit.Merge_Results;

    DECLARE @ProcName   SYSNAME        = N'DLP.merge_ercot_sced',
            @LoaderName VARCHAR(150)   = 'ERCOT',
            @TableName  VARCHAR(150)   = 'vendor.ERCOT_LMPSROSNODENP',
            @Part       SYSNAME        = N'Sced',
            @started    DATETIME2(3)   = SYSUTCDATETIME(),
            @now        DATETIME,
            @nowUtc     DATETIME2(3),
            @WindowRows INT,
            @lo         DATETIME2(3),
            @upTo       DATETIME2(3),
            @wFrom      DATETIME2(3),
            @wTo        DATETIME2(3),
            @cStamp     DATETIME2(3),
            @cScope     DATETIME2(3),
            @nStamp     DATETIME2(3),
            @nScope     DATETIME2(3),
            @bMin       DATETIME2(3),
            @bMax       DATETIME2(3),
            @tMin       DATETIME,                    -- the batch's SCEDTimestamp range (the target's type)
            @tMax       DATETIME,
            @PartDone   BIT,
            @NeedWindow BIT,
            @lock       INT,
            @Batches    INT            = 0;

    IF (@BatchRows IS NULL OR @BatchRows < 1)
        BEGIN
            SET @BatchRows = 100000;
        END

    IF (@MaxSeconds IS NULL OR @MaxSeconds < 1)
        BEGIN
            SET @MaxSeconds = 300;
        END

    IF (@LookbackMinutes IS NULL OR @LookbackMinutes < 0)
        BEGIN
            SET @LookbackMinutes = 60;
        END

    SET @WindowRows = CASE WHEN @BatchRows > 200000000 THEN 2000000000 ELSE @BatchRows * 10 END;

    CREATE TABLE #ss (Stamp DATETIME2(3) NOT NULL, Scope DATETIME2(3) NOT NULL, N BIGINT NOT NULL, PRIMARY KEY (Stamp, Scope));
    CREATE TABLE #bp (Stamp DATETIME2(3) NOT NULL, Scope DATETIME2(3) NOT NULL, N BIGINT NOT NULL, PRIMARY KEY (Stamp, Scope));

    EXEC @lock = sp_getapplock @Resource = N'DLP.merge_ercot_sced', @LockMode = 'Exclusive',
                               @LockOwner = 'Session', @LockTimeout = 0;

    IF (@lock < 0)
        BEGIN
            PRINT 'DLP.merge_ercot_sced is already running in another session; skipped.';
            RETURN;
        END

    BEGIN TRY
        SET @lo = NULL;

        SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, c.CursorStampUtc)
            FROM DLP.MergeCursor AS c
            WHERE c.ProcName = @ProcName
              AND c.PartName = @Part;

        IF (@lo IS NULL)
            BEGIN
                SET @lo = '1900-01-01';
            END

        SELECT @upTo = MAX(v.ModifiedAtUtc)
            FROM ERCOT.arm.vw_Mako_Sced AS v;

        SET @wFrom = @lo;
        SET @NeedWindow = 1;
        SET @PartDone = CASE WHEN @upTo IS NULL OR @upTo < @lo THEN 1 ELSE 0 END;

        WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
            BEGIN
                IF (@NeedWindow = 1)
                    BEGIN
                        SET @wTo = NULL;

                        SELECT @wTo = MAX(t.ModifiedAtUtc)
                            FROM (
                                SELECT TOP (@WindowRows) v.ModifiedAtUtc
                                    FROM ERCOT.arm.vw_Mako_Sced AS v
                                    WHERE v.ModifiedAtUtc >= @wFrom
                                      AND v.ModifiedAtUtc <= @upTo
                                    ORDER BY v.ModifiedAtUtc
                            ) AS t;

                        IF (@wTo IS NULL)
                            BEGIN
                                SET @PartDone = 1;
                                BREAK;
                            END

                        TRUNCATE TABLE #ss;

                        INSERT INTO #ss (Stamp, Scope, N)
                            SELECT v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.SCEDTimestamp), COUNT_BIG(*)
                                FROM ERCOT.arm.vw_Mako_Sced AS v
                                WHERE v.ModifiedAtUtc >= @wFrom
                                  AND v.ModifiedAtUtc <= @wTo
                                GROUP BY v.ModifiedAtUtc, CONVERT(DATETIME2(3), v.SCEDTimestamp);

                        SET @wFrom = DATEADD(MILLISECOND, 1, @wTo);
                        SET @cStamp = '0001-01-01';
                        SET @cScope = '0001-01-01';
                        SET @NeedWindow = 0;
                    END

                TRUNCATE TABLE #bp;

                INSERT INTO #bp (Stamp, Scope, N)
                    SELECT x.Stamp, x.Scope, x.N
                        FROM (
                            SELECT TOP (@BatchRows) s.Stamp, s.Scope, s.N,
                                   SUM(s.N) OVER (ORDER BY s.Stamp, s.Scope ROWS UNBOUNDED PRECEDING) AS RunN
                                FROM #ss AS s
                                WHERE s.Stamp > @cStamp
                                   OR (s.Stamp = @cStamp AND s.Scope > @cScope)
                                ORDER BY s.Stamp, s.Scope
                        ) AS x
                        WHERE x.RunN <= @BatchRows
                           OR x.RunN = x.N;

                IF (@@ROWCOUNT = 0)
                    BEGIN
                        SET @NeedWindow = 1;
                        CONTINUE;
                    END

                SELECT @bMin = MIN(b.Stamp),
                       @bMax = MAX(b.Stamp)
                    FROM #bp AS b;

                SELECT TOP (1) @nStamp = b.Stamp,
                               @nScope = b.Scope
                    FROM #bp AS b
                    ORDER BY b.Stamp DESC, b.Scope DESC;

                DROP TABLE IF EXISTS #s_sced;

                SELECT CAST(v.SCEDTimestamp AS DATETIME) AS SCEDTimestamp,
                       v.RepeatedHourFlag,
                       v.SettlementPoint,
                       CAST(v.LMP AS FLOAT) AS LMP,
                       v.ReportDate,
                       v.ModifiedAtUtc,
                       CAST(v.IsDeleted AS BIT) AS IsDeleted,
                       CAST(NULL AS CHAR(1)) AS Act
                    INTO #s_sced
                    FROM ERCOT.arm.vw_Mako_Sced AS v
                    WHERE v.ModifiedAtUtc >= @bMin
                      AND v.ModifiedAtUtc <= @bMax
                      AND EXISTS (
                            SELECT 1
                                FROM #bp AS b
                                WHERE b.Stamp = v.ModifiedAtUtc
                                  AND b.Scope = CONVERT(DATETIME2(3), v.SCEDTimestamp)
                          );

                -- The batch's SCED time range: every statement on the target below is bounded by it (a
                -- range seek on PK_ERCOT_LMPSROSNODENP), not only by key equality.
                SELECT @tMin = MIN(s.SCEDTimestamp),
                       @tMax = MAX(s.SCEDTimestamp)
                    FROM #s_sced AS s;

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
                    FROM #s_sced AS s
                        LEFT JOIN (
                            SELECT t.*
                                FROM vendor.ERCOT_LMPSROSNODENP AS t WITH (UPDLOCK, HOLDLOCK)
                                WHERE t.SCEDTimestamp >= @tMin
                                  AND t.SCEDTimestamp <= @tMax
                        ) AS d
                            ON  d.SCEDTimestamp = s.SCEDTimestamp
                            AND d.RepeatedHourFlag = s.RepeatedHourFlag
                            AND d.SettlementPoint = s.SettlementPoint
                    OPTION (RECOMPILE);

                INSERT INTO vendor.ERCOT_LMPSROSNODENP_Archive
                    SELECT d.*, @nowUtc, CASE WHEN s.Act = 'D' THEN 'DELETED_UPSTREAM' ELSE 'REPLACED_BY_DLP' END
                        FROM vendor.ERCOT_LMPSROSNODENP AS d
                            JOIN #s_sced AS s
                                ON  d.SCEDTimestamp = s.SCEDTimestamp
                                AND d.RepeatedHourFlag = s.RepeatedHourFlag
                                AND d.SettlementPoint = s.SettlementPoint
                        WHERE d.SCEDTimestamp >= @tMin
                          AND d.SCEDTimestamp <= @tMax
                          AND s.Act IN ('D', 'R')
                        OPTION (RECOMPILE);

                WITH dst AS (
                    SELECT t.*
                        FROM vendor.ERCOT_LMPSROSNODENP AS t
                        WHERE t.SCEDTimestamp >= @tMin
                          AND t.SCEDTimestamp <= @tMax
                          AND t.SCEDTimestamp IN (
                                SELECT s.SCEDTimestamp
                                    FROM #s_sced AS s
                              )
                )
                MERGE INTO dst
                USING (
                    SELECT s.*
                        FROM #s_sced AS s
                        WHERE s.Act IS NOT NULL
                ) AS src
                    ON  dst.SCEDTimestamp = src.SCEDTimestamp
                    AND dst.RepeatedHourFlag = src.RepeatedHourFlag
                    AND dst.SettlementPoint = src.SettlementPoint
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
                    INSERT (ReportId, RecordDate, SCEDTimestamp, RepeatedHourFlag, SettlementPoint, LMP, ReportDate,
                            dlp_last_update, update_timestamp, IsDLP)
                    VALUES (NULL, @now, src.SCEDTimestamp, src.RepeatedHourFlag, src.SettlementPoint, src.LMP, src.ReportDate,
                            src.ModifiedAtUtc, @now, 1)
                OUTPUT $action INTO @MergeResults (Action)
                OPTION (RECOMPILE);

                UPDATE DLP.MergeCursor
                    SET CursorStampUtc = @nStamp,
                        CursorKey = CONVERT(NVARCHAR(400), @nScope, 121),
                        UpdatedAtUtc = @nowUtc
                    WHERE ProcName = @ProcName
                      AND PartName = @Part;

                IF (@@ROWCOUNT = 0)
                    BEGIN
                        INSERT INTO DLP.MergeCursor (ProcName, PartName, CursorStampUtc, CursorKey, UpdatedAtUtc)
                            VALUES (@ProcName, @Part, @nStamp, CONVERT(NVARCHAR(400), @nScope, 121), @nowUtc);
                    END

                EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

                COMMIT TRANSACTION;

                SET @cStamp = @nStamp;
                SET @cScope = @nScope;
                SET @Batches += 1;
            END

        EXEC sp_releaseapplock @Resource = N'DLP.merge_ercot_sced', @LockOwner = 'Session';

        IF (@PartDone = 1)
            BEGIN
                SET @CaughtUp = 1;
                PRINT CONCAT('DLP.merge_ercot_sced: caught up (', @Batches, ' batch(es)).');
            END
        ELSE
            BEGIN
                SET @CaughtUp = 0;
                PRINT CONCAT('DLP.merge_ercot_sced: NOT caught up - the ', @MaxSeconds, ' s budget ran out after ', @Batches,
                             ' batch(es). The next run resumes from DLP.MergeCursor.');
            END
    END TRY
    BEGIN CATCH
        IF (XACT_STATE() <> 0)
            BEGIN
                ROLLBACK TRANSACTION;
            END

        IF (APPLOCK_MODE('public', N'DLP.merge_ercot_sced', 'Session') <> 'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_ercot_sced', @LockOwner = 'Session';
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
            THROW 51738, N'EH6 merge_ercot_sced: the transaction is not open (an earlier batch failed).', 1;
        END

    IF (OBJECT_ID(N'tempdb..#ErcotGrants') IS NULL OR OBJECT_ID(N'tempdb..#EH6Run') IS NULL)
        BEGIN
            THROW 51738, N'EH6 merge_ercot_sced: #ErcotGrants or #EH6Run is missing (the script was run in pieces); rolling back.', 1;
        END

    SELECT @RunStarted = r.StartedAt
        FROM #EH6Run AS r;

    -- Re-created by THIS run (a failed CREATE OR ALTER on a re-run must not pass on the previous body).
    IF (NOT EXISTS (
            SELECT 1
                FROM sys.sql_modules AS m
                    JOIN sys.objects AS o
                        ON o.object_id = m.object_id
                WHERE m.object_id = OBJECT_ID(N'DLP.merge_ercot_sced')
                  AND m.definition LIKE N'%DLP_ERCOT_EH6%'
                  AND m.uses_quoted_identifier = 1
                  AND m.uses_ansi_nulls = 1
                  AND o.modify_date >= @RunStarted
        ))
        BEGIN
            THROW 51738, N'EH6 merge_ercot_sced: the proc was not re-created by this run (its CREATE failed); rolling back.', 1;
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
            SET @Msg = CONCAT(N'EH6 merge_ercot_sced GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). Rolling back.');
            THROW 51729, @Msg, 1;
        END

    SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'ERCOT EH6 applied ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

    IF (EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(N'DLP.merge_ercot_sced')
                  AND ep.minor_id = 0
                  AND ep.name = N'DLP_ERCOT_EH6'
        ))
        BEGIN
            EXEC sp_updateextendedproperty @name = N'DLP_ERCOT_EH6', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'DLP', @level1type = N'PROCEDURE', @level1name = N'merge_ercot_sced';
        END
    ELSE
        BEGIN
            EXEC sp_addextendedproperty @name = N'DLP_ERCOT_EH6', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'DLP', @level1type = N'PROCEDURE', @level1name = N'merge_ercot_sced';
        END

    COMMIT TRANSACTION;

    PRINT N'EH6 merge_ercot_sced done: DLP.merge_ercot_sced in place; grants intact; marker DLP_ERCOT_EH6 set.';
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'EH6 merge_ercot_sced FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH
GO

SET NOEXEC OFF;
GO
