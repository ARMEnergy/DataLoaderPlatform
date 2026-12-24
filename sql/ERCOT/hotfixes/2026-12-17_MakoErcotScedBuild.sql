USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH5a - Mako: build vendor.ERCOT_LMPSROSNODENP_New, keyed (design §9.5 EH5 steps (1)-(2), §9.4,
-- ER6, ER8; P7; facts §13a items 1, 2, 17, 20; A_catalog "What changes in the design" item 5)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only, off-hours. Long-running and
--                  RESUMABLE: cancel at any time; each ReportId chunk is its own transaction.
--                  ⚠ After a cancel, reconnect, or re-run in the same window: an SSMS cancel skips
--                  CATCH, so the session may keep the build applock and IDENTITY_INSERT ON for _New;
--                  Part 0 undoes both (this session's own only). If the cancel left the chunk's
--                  transaction open, Part 0 refuses and leaves it alone: ROLLBACK it yourself (or
--                  reconnect), then re-run.
-- ORDER (§10)      Step 7 (may span nights; the legacy keeps appending meanwhile, so re-run it up to the
--                  switch), and a FINAL pass at step 8.4 after vendor.API_Info 44 and ExcelParser 43 are
--                  inactive, with @TailReportIds = 0 and @Recheck = 1. Then EH5b (the swap), which
--                  refuses until every SCED month reconciles.
-- SIZE             160.5M rows, 9.1 GB uncompressed in the source; _New is PAGE compressed. F:\ had
--                  313 GB free (§13a item 17).
--
-- WHAT IT CHANGES  (nothing in vendor.ERCOT_LMPSROSNODENP or its view; the new tables are invisible to
--                  readers until EH5b)
--   Part 0  Read-only pre-checks: the table matches the 2026-12-17 catalog EXACTLY (not yet swapped),
--           its PK is PK_ERCOT_LMPSROSNODENP (ReportId, Id); no trigger or schema-bound object on it
--           or on _New; no transaction already open in the session (one that is, is left alone); grants
--           captured; a session applock 'Mako.vendor.ERCOT_LMPSROSNODENP.Build' stops two copies (or
--           EH5b) running at once.
--   Part 1  vendor.ERCOT_LMPSROSNODENP_New: the legacy columns in order and type, with the three key
--           columns NOT NULL and ReportId NULL-able (ER8), THEN appended ReportDate VARCHAR(50) NOT
--           NULL and the DLP columns (dlp_last_update DATETIME2(3), update_timestamp DATETIME,
--           IsDLP BIT). Clustered PK_ERCOT_LMPSROSNODENP_New (SCEDTimestamp, RepeatedHourFlag,
--           SettlementPoint) - the verified key (0 duplicates and 0 NULLs over 160.5M rows, §13a
--           item 2) - DATA_COMPRESSION = PAGE; EH5b renames it to PK_ERCOT_LMPSROSNODENP.
--           vendor.ERCOT_LMPSROSNODENP_Archive: _New's columns + ArchivedAtUtc, ArchivedReason (keys
--           and ReportDate NULL-able there). vendor.ERCOT_LMPSROSNODENP_Build: one row per chunk.
--   Part 2  Populate by ReportId range (the legacy clustered key; SCED time has no index), oldest
--           first, @ChunkReportIds ids per transaction. Per chunk, every legacy row not copied or
--           archived yet:
--             a NULL key column                          -> archive 'UNKEYED';
--             a key already in _New under another Id,
--             or not the lowest Id of its key in the chunk -> archive 'DUPLICATE' (the lowest Id is kept);
--             otherwise                                  -> _New with its Id (IDENTITY_INSERT), IsDLP 0,
--                                                           dlp_last_update NULL (a legacy row, R5).
--           ReportDate comes from vendor.ExcelParser_Info_Log.ReportDate (the only time the log is
--           read); it is cross-checked against CONVERT(varchar(19), SCEDTimestamp, 120) and every
--           mismatch is COUNTED (equal in 30/30 files, §13a item 1). A row whose log row is missing
--           (none on 2026-12-17) takes the computed value and is counted as NoLogRow.
--           The newest @TailReportIds ids are left for a later pass (a file may still be loading).
--           @Recheck = 1 first re-counts every built chunk and re-processes the ones whose legacy
--           count changed (a file processed out of order).
--   Part 3  Report; grant post-check (THROW 51729); marker DLP_ERCOT_EH5a on _New; release the lock.
-- REVERT           Nothing reads these tables before EH5b. To discard the build: DROP TABLE
--                  vendor.ERCOT_LMPSROSNODENP_New, vendor.ERCOT_LMPSROSNODENP_Archive,
--                  vendor.ERCOT_LMPSROSNODENP_Build.
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 0. Settings, pre-checks (READ-ONLY), grants, the build applock.
-- -------------------------------------------------------------------------------------
DECLARE @ChunkReportIds INT = 1000,   -- ReportId values per transaction (~1,000 SCED files, ~1.1M rows)
        @TailReportIds  INT = 600,    -- leave the newest ids for a later pass; 0 for the final pass
        @Recheck        BIT = 0,      -- 1 = re-count every built chunk first (the final pass)
        @MaxMinutes     INT = NULL;   -- stop starting new chunks after this; NULL = no limit

-- After an SSMS cancel (CATCH does not run) this session may still have IDENTITY_INSERT ON for _New
-- and hold the build applock: undo both first. Both are this session's own; another session's applock
-- is never touched (APPLOCK_MODE sees only this session's).
IF (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_New', N'U') IS NOT NULL)
    BEGIN
        SET IDENTITY_INSERT vendor.ERCOT_LMPSROSNODENP_New OFF;
    END

DECLARE @Releases INT = 0;

WHILE (APPLOCK_MODE(N'public', N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', N'Session') <> N'NoLock' AND @Releases < 50)
    BEGIN
        EXEC sp_releaseapplock @Resource = N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', @LockOwner = 'Session';

        SET @Releases += 1;
    END

DROP TABLE IF EXISTS #EH5aSettings;

CREATE TABLE #EH5aSettings
(
    ChunkReportIds INT          NOT NULL,
    TailReportIds  INT          NOT NULL,
    Recheck        BIT          NOT NULL,
    MaxMinutes     INT          NULL,
    StartedAt      DATETIME2(0) NOT NULL,
    Complete       BIT          NOT NULL
);

INSERT INTO #EH5aSettings (ChunkReportIds, TailReportIds, Recheck, MaxMinutes, StartedAt, Complete)
    VALUES (CASE WHEN @ChunkReportIds < 1 THEN 1000 ELSE @ChunkReportIds END,
            CASE WHEN @TailReportIds < 0 THEN 0 ELSE @TailReportIds END,
            @Recheck, @MaxMinutes, SYSDATETIME(), 0);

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
        @Lock     INT;

-- A transaction already open in this session (the DBA's, or a cancelled chunk's; the SET after the
-- header turns IMPLICIT_TRANSACTIONS off) would make every chunk's COMMIT a no-op. Refuse and leave it
-- alone: whoever owns it commits or rolls it back.
IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
    END

-- EH5b renames the table and its _New: a trigger would stay behind on the renamed-away table, and a
-- schema-bound object blocks the rename (none on 2026-12-17). Refuse now rather than at the swap.
IF (EXISTS (
        SELECT 1
            FROM sys.sql_expression_dependencies AS d
            WHERE d.is_schema_bound_reference = 1
              AND d.referenced_id IN (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP'), OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_New'))
    )
    OR EXISTS (
        SELECT 1
            FROM sys.triggers
            WHERE parent_id IN (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP'), OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_New'))
    ))
    BEGIN
        SET @Problems += N' A trigger or a schema-bound object references vendor.ERCOT_LMPSROSNODENP or its _New (none on 2026-12-17).';
    END

IF (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP', N'U') IS NULL
    OR OBJECT_ID(N'vendor.ExcelParser_Info_Log', N'U') IS NULL)
    BEGIN
        SET @Problems += N' vendor.ERCOT_LMPSROSNODENP or vendor.ExcelParser_Info_Log is missing.';
    END

IF (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_Old', N'U') IS NOT NULL
    OR COL_LENGTH(N'vendor.ERCOT_LMPSROSNODENP', N'ReportDate') IS NOT NULL)
    BEGIN
        SET @Problems += N' vendor.ERCOT_LMPSROSNODENP is already the rebuilt table (EH5b has run); there is nothing to build.';
    END

-- The legacy columns, EXACTLY (raw\01b).
SELECT @Bad = STRING_AGG(CAST(CONCAT(N'#', ISNULL(e.Ord, a.Ord), N' ', ISNULL(e.ColumnName, a.ColumnName)) AS NVARCHAR(MAX)), N', ')
    FROM (
        VALUES (1, N'Id',               N'int',        4),
               (2, N'ReportId',         N'int',        4),
               (3, N'RecordDate',       N'datetime',   8),
               (4, N'SCEDTimestamp',    N'datetime',   8),
               (5, N'RepeatedHourFlag', N'varchar',   10),
               (6, N'SettlementPoint',  N'varchar',  150),
               (7, N'LMP',              N'float',      8)
    ) AS e (Ord, ColumnName, TypeName, MaxLength)
        FULL JOIN (
            SELECT ROW_NUMBER() OVER (ORDER BY c.column_id) AS Ord, c.name AS ColumnName, TYPE_NAME(c.user_type_id) AS TypeName, c.max_length AS MaxLength
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP')
        ) AS a
            ON a.Ord = e.Ord
    WHERE e.Ord IS NULL
       OR a.Ord IS NULL
       OR a.ColumnName <> e.ColumnName
       OR a.TypeName <> e.TypeName
       OR a.MaxLength <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' vendor.ERCOT_LMPSROSNODENP differs from the 2026-12-17 catalog: ', LEFT(@Bad, 600), N'.');
    END

IF (ISNULL((
        SELECT STRING_AGG(c.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
            FROM sys.indexes AS i
                JOIN sys.index_columns AS ic
                    ON  ic.object_id = i.object_id
                    AND ic.index_id = i.index_id
                    AND ic.key_ordinal > 0
                JOIN sys.columns AS c
                    ON  c.object_id = ic.object_id
                    AND c.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP')
              AND i.name = N'PK_ERCOT_LMPSROSNODENP'
              AND i.is_primary_key = 1
              AND i.type = 1
    ), N'') <> N'ReportId,Id')
    BEGIN
        SET @Problems += N' vendor.ERCOT_LMPSROSNODENP is not clustered on PK_ERCOT_LMPSROSNODENP (ReportId, Id).';
    END

IF (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_New', N'U') IS NOT NULL
    AND (COL_LENGTH(N'vendor.ERCOT_LMPSROSNODENP_New', N'ReportDate') IS NULL
         OR COL_LENGTH(N'vendor.ERCOT_LMPSROSNODENP_New', N'IsDLP') IS NULL
         OR OBJECT_ID(N'vendor.PK_ERCOT_LMPSROSNODENP_New', N'PK') IS NULL))
    BEGIN
        SET @Problems += N' An existing vendor.ERCOT_LMPSROSNODENP_New has another shape (inspect or drop it).';
    END

IF (@Problems = N'')
    BEGIN
        EXEC @Lock = sp_getapplock @Resource = N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', @LockMode = 'Exclusive',
                                   @LockOwner = 'Session', @LockTimeout = 0;

        IF (@Lock < 0)
            BEGIN
                SET @Problems += N' Another session holds the build lock (EH5a or EH5b is running).';
            END
    END

IF (@Problems <> N'')
    BEGIN
        IF (APPLOCK_MODE(N'public', N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', N'Session') <> N'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', @LockOwner = 'Session';
            END

        RAISERROR(N'EH5a refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'EH5a: pre-checks passed; build lock held.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. The new table, its archive and the chunk log (each statement autocommits; idempotent).
-- -------------------------------------------------------------------------------------
DECLARE @Msg NVARCHAR(2048);

BEGIN TRY
    IF (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_New', N'U') IS NULL)
        BEGIN
            CREATE TABLE vendor.ERCOT_LMPSROSNODENP_New
            (
                Id                  INT          IDENTITY(1, 1) NOT NULL,
                ReportId            INT          NULL,       -- ER8: NULL on DLP rows
                RecordDate          DATETIME     NOT NULL,
                SCEDTimestamp       DATETIME     NOT NULL,
                RepeatedHourFlag    VARCHAR(10)  NOT NULL,   -- 'N' / 'Y'
                SettlementPoint     VARCHAR(150) NOT NULL,
                LMP                 FLOAT        NULL,
                ReportDate          VARCHAR(50)  NOT NULL,   -- the SCED file's time, yyyy-MM-dd HH:mm:ss
                dlp_last_update DATETIME2(3) NULL,
                update_timestamp    DATETIME     NULL,
                IsDLP               BIT          NULL,
                -- Renamed to PK_ERCOT_LMPSROSNODENP by EH5b, after the legacy PK is renamed away.
                CONSTRAINT PK_ERCOT_LMPSROSNODENP_New PRIMARY KEY CLUSTERED (SCEDTimestamp, RepeatedHourFlag, SettlementPoint)
            )
            WITH (DATA_COMPRESSION = PAGE);
        END

    IF (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_Build', N'U') IS NULL)
        BEGIN
            CREATE TABLE vendor.ERCOT_LMPSROSNODENP_Build
            (
                ReportIdFrom       INT          NOT NULL,
                ReportIdTo         INT          NOT NULL,
                LegacyRows         BIGINT       NOT NULL,   -- legacy rows in the range when last built
                Inserted           BIGINT       NOT NULL,   -- cumulative over passes
                Duplicates         BIGINT       NOT NULL,
                Unkeyed            BIGINT       NOT NULL,
                NoLogRow           BIGINT       NOT NULL,
                ReportDateMismatch BIGINT       NOT NULL,
                BuiltAtUtc         DATETIME2(3) NOT NULL,
                CONSTRAINT PK_ERCOT_LMPSROSNODENP_Build PRIMARY KEY CLUSTERED (ReportIdFrom)
            );
        END

    PRINT N'EH5a part 1: vendor.ERCOT_LMPSROSNODENP_New and the chunk log exist.';
END TRY
BEGIN CATCH
    IF (APPLOCK_MODE(N'public', N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', @LockOwner = 'Session';
        END

    SET @Msg = CONCAT(N'EH5a part 1 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- The archive: _New's columns + 2 (UNION ALL: Id loses its IDENTITY); an UNKEYED row has NULL keys,
-- so the key columns and ReportDate are NULL-able there. Separate batch: it names _New's columns.
DECLARE @Msg NVARCHAR(2048);

BEGIN TRY
    IF (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_Archive', N'U') IS NULL)
        BEGIN
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                INTO vendor.ERCOT_LMPSROSNODENP_Archive
                FROM vendor.ERCOT_LMPSROSNODENP_New AS t
                WHERE 1 = 0
            UNION ALL
            SELECT t.*, CAST(NULL AS DATETIME2(3)) AS ArchivedAtUtc, CAST(NULL AS VARCHAR(50)) AS ArchivedReason
                FROM vendor.ERCOT_LMPSROSNODENP_New AS t
                WHERE 1 = 0;

            ALTER TABLE vendor.ERCOT_LMPSROSNODENP_Archive ALTER COLUMN SCEDTimestamp DATETIME NULL;
            ALTER TABLE vendor.ERCOT_LMPSROSNODENP_Archive ALTER COLUMN RepeatedHourFlag VARCHAR(10) NULL;
            ALTER TABLE vendor.ERCOT_LMPSROSNODENP_Archive ALTER COLUMN SettlementPoint VARCHAR(150) NULL;
            ALTER TABLE vendor.ERCOT_LMPSROSNODENP_Archive ALTER COLUMN ReportDate VARCHAR(50) NULL;

            CREATE CLUSTERED INDEX CX_ERCOT_LMPSROSNODENP_Archive
                ON vendor.ERCOT_LMPSROSNODENP_Archive (Id, ArchivedAtUtc);
        END

    IF ((
            SELECT COUNT(*)
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_Archive')
        ) <> (
            SELECT COUNT(*) + 2
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_New')
        ))
        BEGIN
            THROW 51735, N'EH5a part 1: vendor.ERCOT_LMPSROSNODENP_Archive does not have _New''s columns + 2; inspect it.', 1;
        END

    PRINT N'EH5a part 1: vendor.ERCOT_LMPSROSNODENP_Archive exists.';
END TRY
BEGIN CATCH
    IF (APPLOCK_MODE(N'public', N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', @LockOwner = 'Session';
        END

    SET @Msg = CONCAT(N'EH5a part 1 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 2. Populate, one ReportId chunk per transaction.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @ChunkReportIds INT,
        @TailReportIds  INT,
        @Recheck        BIT,
        @MaxMinutes     INT,
        @Started        DATETIME2(0),
        @MinRid         INT,
        @MaxRid         INT,
        @SafeHi         INT,
        @Next           INT,
        @Lo             INT,
        @Hi             INT,
        @IsRecheck      BIT,
        @Legacy         BIGINT,
        @TsLo           DATETIME,
        @TsHi           DATETIME,
        @Ins            BIGINT,
        @Dup            BIGINT,
        @Unk            BIGINT,
        @NoLog          BIGINT,
        @Mismatch       BIGINT,
        @Chunks         INT    = 0,
        @Msg            NVARCHAR(2048);

-- One chunk's rows not yet copied or archived. Collations follow the database (temp tables do not).
DROP TABLE IF EXISTS #c;
DROP TABLE IF EXISTS #recheck;

CREATE TABLE #c
(
    Id               INT          NOT NULL PRIMARY KEY,
    ReportId         INT          NOT NULL,
    RecordDate       DATETIME     NOT NULL,
    SCEDTimestamp    DATETIME     NULL,
    RepeatedHourFlag VARCHAR(10)  COLLATE DATABASE_DEFAULT NULL,
    SettlementPoint  VARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
    LMP              FLOAT        NULL,
    LogReportDate    VARCHAR(50)  COLLATE DATABASE_DEFAULT NULL,
    NewId            INT          NULL,      -- the Id already in _New under this key, if any
    Disp             CHAR(1)      NULL       -- I = insert, D = duplicate, U = unkeyed, S = already copied
);

-- Chunks to re-process (@Recheck = 1): built ranges whose legacy count changed.
CREATE TABLE #recheck (ReportIdFrom INT NOT NULL PRIMARY KEY, ReportIdTo INT NOT NULL);

SELECT @ChunkReportIds = s.ChunkReportIds,
       @TailReportIds = s.TailReportIds,
       @Recheck = s.Recheck,
       @MaxMinutes = s.MaxMinutes,
       @Started = s.StartedAt
    FROM #EH5aSettings AS s;

BEGIN TRY
    SELECT @MinRid = MIN(s.ReportId),
           @MaxRid = MAX(s.ReportId)
        FROM vendor.ERCOT_LMPSROSNODENP AS s;

    SET @SafeHi = @MaxRid - @TailReportIds;

    IF (@Recheck = 1)
        BEGIN
            RAISERROR(N'EH5a: re-counting every built chunk (read-only scan of the legacy table)...', 0, 1) WITH NOWAIT;

            INSERT INTO #recheck (ReportIdFrom, ReportIdTo)
                SELECT b.ReportIdFrom, b.ReportIdTo
                    FROM vendor.ERCOT_LMPSROSNODENP_Build AS b
                        LEFT JOIN (
                            SELECT bb.ReportIdFrom, COUNT_BIG(*) AS C
                                FROM vendor.ERCOT_LMPSROSNODENP_Build AS bb
                                    JOIN vendor.ERCOT_LMPSROSNODENP AS s
                                        ON  s.ReportId >= bb.ReportIdFrom
                                        AND s.ReportId <= bb.ReportIdTo
                                GROUP BY bb.ReportIdFrom
                        ) AS n
                            ON n.ReportIdFrom = b.ReportIdFrom
                    WHERE ISNULL(n.C, 0) <> b.LegacyRows;

            SET @Msg = CONCAT(N'EH5a: ', @@ROWCOUNT, N' built chunk(s) changed since they were built; re-processing them first.');
            RAISERROR(@Msg, 0, 1) WITH NOWAIT;
        END

    SELECT @Next = ISNULL(MAX(b.ReportIdTo) + 1, @MinRid)
        FROM vendor.ERCOT_LMPSROSNODENP_Build AS b;

    WHILE (@MaxMinutes IS NULL OR DATEDIFF(MINUTE, @Started, SYSDATETIME()) < @MaxMinutes)
        BEGIN
            -- The next chunk: a changed built chunk first, then the next new range up to @SafeHi.
            SET @Lo = NULL;

            SELECT TOP (1) @Lo = r.ReportIdFrom,
                           @Hi = r.ReportIdTo
                FROM #recheck AS r
                ORDER BY r.ReportIdFrom;

            IF (@Lo IS NOT NULL)
                BEGIN
                    SET @IsRecheck = 1;

                    DELETE FROM #recheck
                        WHERE ReportIdFrom = @Lo;
                END
            ELSE IF (@Next IS NOT NULL AND @Next <= @SafeHi)
                BEGIN
                    SET @IsRecheck = 0;
                    SET @Lo = @Next;
                    SET @Hi = CASE WHEN @Next + @ChunkReportIds - 1 > @SafeHi THEN @SafeHi ELSE @Next + @ChunkReportIds - 1 END;
                END
            ELSE
                BEGIN
                    BREAK;
                END

            TRUNCATE TABLE #c;

            -- The chunk's SCED time range, from the same read as its count: the join to _New below is
            -- bounded by it (a range seek on _New's clustered PK), so a later chunk does not rescan a
            -- _New that grows with every chunk. NULL when the chunk has only unkeyed rows (no match).
            SELECT @Legacy = COUNT_BIG(*),
                   @TsLo = MIN(s.SCEDTimestamp),
                   @TsHi = MAX(s.SCEDTimestamp)
                FROM vendor.ERCOT_LMPSROSNODENP AS s
                WHERE s.ReportId >= @Lo
                  AND s.ReportId <= @Hi;

            INSERT INTO #c (Id, ReportId, RecordDate, SCEDTimestamp, RepeatedHourFlag, SettlementPoint, LMP, LogReportDate, NewId)
                SELECT s.Id, s.ReportId, s.RecordDate, s.SCEDTimestamp, s.RepeatedHourFlag, s.SettlementPoint, s.LMP, l.ReportDate, n.Id
                    FROM vendor.ERCOT_LMPSROSNODENP AS s
                        LEFT JOIN vendor.ExcelParser_Info_Log AS l
                            ON l.Id = s.ReportId
                        LEFT JOIN (
                            SELECT x.Id, x.SCEDTimestamp, x.RepeatedHourFlag, x.SettlementPoint
                                FROM vendor.ERCOT_LMPSROSNODENP_New AS x
                                WHERE x.SCEDTimestamp >= @TsLo
                                  AND x.SCEDTimestamp <= @TsHi
                        ) AS n
                            ON  n.SCEDTimestamp = s.SCEDTimestamp
                            AND n.RepeatedHourFlag = s.RepeatedHourFlag
                            AND n.SettlementPoint = s.SettlementPoint
                    WHERE s.ReportId >= @Lo
                      AND s.ReportId <= @Hi
                      AND NOT EXISTS (
                            SELECT 1
                                FROM vendor.ERCOT_LMPSROSNODENP_Archive AS a
                                WHERE a.Id = s.Id
                                  AND a.ArchivedReason IN ('DUPLICATE', 'UNKEYED')
                          )
                    OPTION (RECOMPILE);

            -- Classify: already copied, unkeyed, duplicate of a copied row, then within the chunk.
            UPDATE #c
                SET Disp = CASE
                               WHEN NewId = Id THEN 'S'
                               WHEN SCEDTimestamp IS NULL OR RepeatedHourFlag IS NULL OR SettlementPoint IS NULL THEN 'U'
                               WHEN NewId IS NOT NULL THEN 'D'
                           END;

            WITH r AS (
                SELECT c.Disp,
                       ROW_NUMBER() OVER (PARTITION BY c.SCEDTimestamp, c.RepeatedHourFlag, c.SettlementPoint ORDER BY c.Id) AS Rn
                    FROM #c AS c
                    WHERE c.Disp IS NULL
            )
            UPDATE r
                SET Disp = CASE WHEN Rn = 1 THEN 'I' ELSE 'D' END;

            SELECT @Dup = SUM(CASE WHEN c.Disp = 'D' THEN 1 ELSE 0 END),
                   @Unk = SUM(CASE WHEN c.Disp = 'U' THEN 1 ELSE 0 END),
                   @NoLog = SUM(CASE WHEN c.Disp = 'I' AND c.LogReportDate IS NULL THEN 1 ELSE 0 END),
                   @Mismatch = SUM(CASE
                                       WHEN c.Disp = 'I'
                                        AND c.LogReportDate IS NOT NULL
                                        AND c.LogReportDate <> CONVERT(VARCHAR(19), c.SCEDTimestamp, 120) THEN 1
                                       ELSE 0
                                   END)
                FROM #c AS c;

            BEGIN TRANSACTION;

            INSERT INTO vendor.ERCOT_LMPSROSNODENP_Archive
                (Id, ReportId, RecordDate, SCEDTimestamp, RepeatedHourFlag, SettlementPoint, LMP, ReportDate,
                 dlp_last_update, update_timestamp, IsDLP, ArchivedAtUtc, ArchivedReason)
                SELECT c.Id, c.ReportId, c.RecordDate, c.SCEDTimestamp, c.RepeatedHourFlag, c.SettlementPoint, c.LMP,
                       ISNULL(c.LogReportDate, CONVERT(VARCHAR(19), c.SCEDTimestamp, 120)),
                       NULL, NULL, 0, SYSUTCDATETIME(), CASE WHEN c.Disp = 'U' THEN 'UNKEYED' ELSE 'DUPLICATE' END
                    FROM #c AS c
                    WHERE c.Disp IN ('D', 'U');

            SET IDENTITY_INSERT vendor.ERCOT_LMPSROSNODENP_New ON;

            INSERT INTO vendor.ERCOT_LMPSROSNODENP_New
                (Id, ReportId, RecordDate, SCEDTimestamp, RepeatedHourFlag, SettlementPoint, LMP, ReportDate,
                 dlp_last_update, update_timestamp, IsDLP)
                SELECT c.Id, c.ReportId, c.RecordDate, c.SCEDTimestamp, c.RepeatedHourFlag, c.SettlementPoint, c.LMP,
                       ISNULL(c.LogReportDate, CONVERT(VARCHAR(19), c.SCEDTimestamp, 120)),
                       NULL, NULL, 0
                    FROM #c AS c
                    WHERE c.Disp = 'I';

            SET @Ins = @@ROWCOUNT;

            SET IDENTITY_INSERT vendor.ERCOT_LMPSROSNODENP_New OFF;

            IF (@IsRecheck = 1)
                BEGIN
                    UPDATE vendor.ERCOT_LMPSROSNODENP_Build
                        SET LegacyRows = @Legacy,
                            Inserted += @Ins,
                            Duplicates += ISNULL(@Dup, 0),
                            Unkeyed += ISNULL(@Unk, 0),
                            NoLogRow += ISNULL(@NoLog, 0),
                            ReportDateMismatch += ISNULL(@Mismatch, 0),
                            BuiltAtUtc = SYSUTCDATETIME()
                        WHERE ReportIdFrom = @Lo;
                END
            ELSE
                BEGIN
                    INSERT INTO vendor.ERCOT_LMPSROSNODENP_Build
                        (ReportIdFrom, ReportIdTo, LegacyRows, Inserted, Duplicates, Unkeyed, NoLogRow, ReportDateMismatch, BuiltAtUtc)
                        VALUES (@Lo, @Hi, @Legacy, @Ins, ISNULL(@Dup, 0), ISNULL(@Unk, 0), ISNULL(@NoLog, 0), ISNULL(@Mismatch, 0), SYSUTCDATETIME());

                    SET @Next = @Hi + 1;
                END

            COMMIT TRANSACTION;

            SET @Chunks += 1;

            IF (@Chunks % 10 = 1 OR @IsRecheck = 1 OR ISNULL(@Dup, 0) + ISNULL(@Unk, 0) + ISNULL(@NoLog, 0) + ISNULL(@Mismatch, 0) > 0)
                BEGIN
                    SET @Msg = CONCAT(N'EH5a: ReportId ', @Lo, N'..', @Hi, CASE WHEN @IsRecheck = 1 THEN N' (re-check)' ELSE N'' END,
                                      N': legacy ', @Legacy, N', inserted ', @Ins, N', duplicates ', ISNULL(@Dup, 0), N', unkeyed ', ISNULL(@Unk, 0),
                                      N', no log row ', ISNULL(@NoLog, 0), N', ReportDate mismatches ', ISNULL(@Mismatch, 0), N'.');
                    RAISERROR(@Msg, 0, 1) WITH NOWAIT;
                END
        END

    IF (NOT EXISTS (
            SELECT 1
                FROM #recheck
        )
        AND (@Next IS NULL OR @Next > @SafeHi))
        BEGIN
            UPDATE #EH5aSettings
                SET Complete = CASE WHEN @TailReportIds = 0 THEN 1 ELSE 0 END;

            PRINT CONCAT(N'EH5a: built up to ReportId ', @SafeHi, N' (', @Chunks, N' chunk(s) this run)',
                         CASE WHEN @TailReportIds = 0 THEN N'; nothing left to copy.' ELSE CONCAT(N'; the newest ', @TailReportIds, N' ids are left for a later pass.') END);
        END
    ELSE
        BEGIN
            PRINT CONCAT(N'EH5a: stopped at the ', @MaxMinutes, N'-minute budget after ', @Chunks, N' chunk(s); re-run to resume.');
        END
END TRY
BEGIN CATCH
    SET @Msg = CONCAT(N'EH5a populate FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET IDENTITY_INSERT vendor.ERCOT_LMPSROSNODENP_New OFF;

    IF (APPLOCK_MODE(N'public', N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 3. Report, grant post-check, marker, release the lock.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

DECLARE @MissingGrants NVARCHAR(MAX),
        @Msg           NVARCHAR(2048),
        @Marker        SQL_VARIANT;

BEGIN TRY
    SELECT COUNT(*) AS Chunks,
           MIN(b.ReportIdFrom) AS FirstReportId,
           MAX(b.ReportIdTo) AS LastReportId,
           SUM(b.LegacyRows) AS LegacyRows,
           SUM(b.Inserted) AS Inserted,
           SUM(b.Duplicates) AS ArchivedDuplicate,
           SUM(b.Unkeyed) AS ArchivedUnkeyed,
           SUM(b.NoLogRow) AS NoLogRow,
           SUM(b.ReportDateMismatch) AS ReportDateMismatch
        FROM vendor.ERCOT_LMPSROSNODENP_Build AS b;

    IF (OBJECT_ID(N'tempdb..#ErcotGrants') IS NULL)
        BEGIN
            THROW 51735, N'EH5a part 3: #ErcotGrants is missing (the script was run in pieces).', 1;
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
            SET @Msg = CONCAT(N'EH5a GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). This script granted or revoked nothing; investigate.');
            THROW 51729, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM #EH5aSettings
                WHERE Complete = 1
        ))
        BEGIN
            SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'ERCOT EH5a final pass ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

            IF (EXISTS (
                    SELECT 1
                        FROM sys.extended_properties AS ep
                        WHERE ep.class = 1
                          AND ep.major_id = OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_New')
                          AND ep.minor_id = 0
                          AND ep.name = N'DLP_ERCOT_EH5a'
                ))
                BEGIN
                    EXEC sp_updateextendedproperty @name = N'DLP_ERCOT_EH5a', @value = @Marker,
                         @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'ERCOT_LMPSROSNODENP_New';
                END
            ELSE
                BEGIN
                    EXEC sp_addextendedproperty @name = N'DLP_ERCOT_EH5a', @value = @Marker,
                         @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'ERCOT_LMPSROSNODENP_New';
                END

            PRINT N'EH5a: final pass complete; marker DLP_ERCOT_EH5a set. Next: EH5b.';
        END
    ELSE
        BEGIN
            PRINT N'EH5a: run finished; grants intact. The final pass (@TailReportIds = 0, @Recheck = 1) comes at the switch.';
        END
END TRY
BEGIN CATCH
    SET @Msg = CONCAT(N'EH5a part 3 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH

IF (APPLOCK_MODE(N'public', N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', N'Session') <> N'NoLock')
    BEGIN
        EXEC sp_releaseapplock @Resource = N'Mako.vendor.ERCOT_LMPSROSNODENP.Build', @LockOwner = 'Session';
    END
GO

SET NOEXEC OFF;
GO
