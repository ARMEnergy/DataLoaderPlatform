USE [SoCalGas];
GO

-- =====================================================================================
-- SoCalGas 003 - stored procedures and the Mako-shaped views
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database SoCalGas.
-- WHAT IT CHANGES  CREATE OR ALTER of (all in [arm]):
--                    usp_Stage_DailyOpsValue / usp_Apply_DailyOpsValue / usp_Discard_DailyOpsValueStage
--                    usp_Stage_LedgerCell    / usp_Apply_LedgerCell    / usp_Discard_LedgerCellStage
--                    usp_SetVendorFloor, usp_GetVendorFloor           the Daily Operations floor (§5.3)
--                    vw_Mako_DailyOpsLatest, vw_Mako_DailyOpsVersions, vw_Mako_MaintenanceVintage (R4)
--                    usp_ValidateLoad        bounded post-run checks (§8.5)
--                    usp_ValidateIntegrity   full-history checks, on demand only
--                    usp_RestampForMako      owner-run after a rollback (§9.11)
-- ORDER (§10)      Step 2, after 001 and 002.
-- RE-RUNNABLE      CREATE OR ALTER throughout; permissions are kept.
-- REVERT           Re-run the previous version of this file, or 999 to drop everything.
--
-- The P1 contract (Core StagedScopeWriter, unchanged; design §7.4). Error numbers:
--   51600  invalid parameter                         -> fail the unit, discard the stage
--   51601  staged rows <> @ExpectedRows              -> fail the unit, discard the stage
--   51602  a staged row lies outside the scope, or the shape is wrong (a seed row or role
--          missing, a header point, a capacity cell missing)
--                                                    -> fail the unit, discard the stage
--   51603  GUARD tripped (ledger: zero events read over >= 30 days while events are open);
--          nothing changed, recorded in arm.StageHold -> fail the unit, KEEP the stage
--   51604  the apply lock was not granted in 120 s   -> fail the unit, discard the stage
--   51605  OLDER READ: the read instant is not newer than what arm already holds for the
--          scope. Not one of the writer's classified numbers, so it surfaces as an ordinary
--          failure (stage discarded).
-- Result shapes: usp_Stage_<T> one row StagedRows; usp_Apply_<T> one row Inserted, Updated,
-- Tombstoned (only CHANGES count, so a healthy re-read reports 0, 0, 0); usp_Discard_<T>Stage
-- one row DiscardedRows; validators rows of (Severity, Check, Detail).
-- Neither apply ever deletes: @MaxDeleteFraction is accepted for the contract and ignored;
-- @ShrinkExempt is ignored by the Daily Operations apply and, for the ledger apply, releases
-- the empty-event guard (the AllowEmptyLedger support setting maps to it).
-- =====================================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- =====================================================================================
-- Daily Operations
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.usp_Stage_DailyOpsValue - stage one page (140 rows) under @LoadToken. Sweeps stage rows
-- older than @StaleStageHours first.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Stage_DailyOpsValue
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.DailyOpsValue_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_DailyOpsValue: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.DailyOpsValue_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.DailyOpsValue_Stage (LoadToken, EstimateDate, RowId, ColumnRole, ColumnDate, Value, DisplayText)
        SELECT @LoadToken, r.EstimateDate, r.RowId, r.ColumnRole, r.ColumnDate, r.Value, r.DisplayText
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_DailyOpsValue - one transaction, XACT_ABORT ON, the P1 applock (§7.4).
-- Scope: one page E (@EstimateDate) as read at @SeenAt (Central) by @SeenBy (L live,
-- C correction, F fill/settled); @ContentHash = SHA-256 of the 140 cells (computed by the
-- loader, §7.3); @LastUpdatedText/@LastUpdatedAt = the page's "Last updated" stamp.
--   1. Assert (51601/51602): staged rows = @ExpectedRows; every row dated @EstimateDate; every
--      role known and ColumnDate = E + its offset; every seed RowId x every role staged.
--   2. 51605 if @SeenAt is earlier than page E's latest LastSeenAt.
--   3. No version yet, or the latest version's hash differs: insert VersionSeq = latest + 1
--      with all staged cells, stamped. "Distinct" = different from the version before, so
--      A -> B -> A stores three versions.
--   4. Otherwise move the latest version's LastSeenAt / SeenCount (and LastUpdated* if they
--      moved). ModifiedAtUtc is NOT stamped: nothing Mako carries changed.
--   5. Return Inserted (cells of a new version, else 0), Updated (1 only when LastUpdated*
--      moved on an existing version), Tombstoned 0.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_DailyOpsValue
    @LoadToken         UNIQUEIDENTIFIER,
    @EstimateDate      DATE,
    @SeenAt            DATETIMEOFFSET(0),
    @SeenBy            CHAR(1),
    @ContentHash       BINARY(32),
    @LastUpdatedText   VARCHAR(40)       = NULL,
    @LastUpdatedAt     DATETIMEOFFSET(0) = NULL,
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6)      = 0,   -- accepted for the P1 contract, ignored
    @ShrinkExempt      BIT               = 0    -- accepted for the P1 contract, ignored
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3)      = SYSUTCDATETIME(),
            @Staged     INT,
            @SeedPairs  INT,
            @SeedStaged INT,
            @LatestSeq  SMALLINT,
            @LatestHash BINARY(32),
            @LatestSeen DATETIMEOFFSET(0),
            @Inserted   INT               = 0,
            @Updated    INT               = 0,
            @Lock       INT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @EstimateDate IS NULL
        OR @SeenAt IS NULL
        OR @SeenBy IS NULL
        OR @SeenBy NOT IN ('L', 'C', 'F')
        OR @ContentHash IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 1)
        BEGIN
            THROW 51600, N'arm.usp_Apply_DailyOpsValue: invalid parameters (token, EstimateDate, SeenAt, SeenBy L/C/F, ContentHash and ExpectedRows >= 1 are required).', 1;
        END

    SET @Scope = CONCAT(N'page ', CONVERT(CHAR(10), @EstimateDate, 23), N' seen ', CONVERT(NVARCHAR(30), @SeenAt, 126), N' by ', @SeenBy);

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'SoCalGas.arm.DailyOpsValue.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_DailyOpsValue: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Preconditions ------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.DailyOpsValue_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DailyOpsValue: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.DailyOpsValue_Stage AS s
                    LEFT JOIN arm.ColumnRole AS c
                        ON c.ColumnRole = s.ColumnRole
                WHERE s.LoadToken = @LoadToken
                  AND (   s.EstimateDate <> @EstimateDate
                       OR c.ColumnRole IS NULL
                       OR s.ColumnDate <> DATEADD(DAY, c.DayOffset, s.EstimateDate))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DailyOpsValue: a staged row is dated for another page, has an unknown column role, or a column date that is not page + offset (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    SELECT @SeedPairs = COUNT(*)
        FROM arm.DailyOpsRow AS r
            CROSS JOIN arm.ColumnRole AS c;

    SELECT @SeedStaged = COUNT(*)
        FROM arm.DailyOpsValue_Stage AS s
            JOIN arm.DailyOpsRow AS r
                ON r.RowId = s.RowId
        WHERE s.LoadToken = @LoadToken;

    IF (@SeedStaged <> @SeedPairs)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DailyOpsValue: ', @SeedStaged, N' of the ', @SeedPairs,
                              N' seed (row, role) cells staged - a seed row or column is missing (layout change) (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Older read -----------------------------------------------------------------------
    SELECT TOP (1) @LatestSeq = v.VersionSeq,
                   @LatestHash = v.ContentHash
        FROM arm.DailyOpsVersion AS v WITH (UPDLOCK, HOLDLOCK)
        WHERE v.EstimateDate = @EstimateDate
        ORDER BY v.VersionSeq DESC;

    SELECT @LatestSeen = MAX(v.LastSeenAt)
        FROM arm.DailyOpsVersion AS v
        WHERE v.EstimateDate = @EstimateDate;

    IF (@LatestSeen IS NOT NULL AND @SeenAt < @LatestSeen)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DailyOpsValue: OLDER READ - page ', CONVERT(CHAR(10), @EstimateDate, 23), N' was last seen at ',
                              CONVERT(NVARCHAR(30), @LatestSeen, 126), N', after this read (', @Scope, N'). Nothing changed.');
            THROW 51605, @Msg, 1;
        END

    -- 3. New version ------------------------------------------------------------------------
    IF (@LatestSeq IS NULL OR @LatestHash <> @ContentHash)
        BEGIN
            SET @LatestSeq = ISNULL(@LatestSeq, 0) + 1;

            INSERT INTO arm.DailyOpsVersion
            (
                EstimateDate, VersionSeq, ContentHash, FirstSeenAt, LastSeenAt, SeenCount, FirstSeenBy,
                LastUpdatedText, LastUpdatedAt, ModifiedAtUtc, CreatedAtUtc
            )
                VALUES (@EstimateDate, @LatestSeq, @ContentHash, @SeenAt, @SeenAt, 1, @SeenBy,
                        @LastUpdatedText, @LastUpdatedAt, @Now, @Now);

            INSERT INTO arm.DailyOpsValue
            (
                EstimateDate, VersionSeq, RowId, ColumnRole, ColumnDate, Value, DisplayText, ModifiedAtUtc, CreatedAtUtc
            )
                SELECT s.EstimateDate, @LatestSeq, s.RowId, s.ColumnRole, s.ColumnDate, s.Value, s.DisplayText, @Now, @Now
                    FROM arm.DailyOpsValue_Stage AS s
                    WHERE s.LoadToken = @LoadToken;

            SET @Inserted = @@ROWCOUNT;
        END
    ELSE
        BEGIN
            -- 4. Same content: seen again. No ModifiedAtUtc stamp.
            SELECT @Updated = CASE
                                  WHEN EXISTS (
                                           SELECT ISNULL(@LastUpdatedText, v.LastUpdatedText) COLLATE Latin1_General_BIN2,
                                                  ISNULL(@LastUpdatedAt, v.LastUpdatedAt)
                                           EXCEPT
                                           SELECT v.LastUpdatedText, v.LastUpdatedAt
                                       ) THEN 1
                                  ELSE 0
                              END
                FROM arm.DailyOpsVersion AS v
                WHERE v.EstimateDate = @EstimateDate
                  AND v.VersionSeq = @LatestSeq;

            UPDATE v
                SET v.LastSeenAt = CASE WHEN @SeenAt > v.LastSeenAt THEN @SeenAt ELSE v.LastSeenAt END,
                    v.SeenCount = v.SeenCount + 1,
                    v.LastUpdatedText = ISNULL(@LastUpdatedText, v.LastUpdatedText),
                    v.LastUpdatedAt = ISNULL(@LastUpdatedAt, v.LastUpdatedAt)
                FROM arm.DailyOpsVersion AS v
                WHERE v.EstimateDate = @EstimateDate
                  AND v.VersionSeq = @LatestSeq;
        END

    -- 5. Finish ------------------------------------------------------------------------------
    DELETE FROM arm.DailyOpsValue_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, 0 AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_DailyOpsValueStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.DailyOpsValue_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- Maintenance ledger
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_LedgerCell
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.LedgerCell_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_LedgerCell: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.LedgerCell_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.LedgerCell_Stage
    (
        LoadToken, Kind, FlowDate, PointNo, EventId, FirmCapacity, AvailableFirmCapacity, CapacityReduction,
        EventReduction, Description
    )
        SELECT @LoadToken, r.Kind, r.FlowDate, r.PointNo, r.EventId, r.FirmCapacity, r.AvailableFirmCapacity, r.CapacityReduction,
               r.EventReduction, r.Description
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_LedgerCell - one transaction, XACT_ABORT ON, the P1 applock (§7.4).
-- Scope: FlowDate in [@From, @To] as read at @ReadAt (Central) by @ReadKind (W window,
-- P probe, H past hot, S settled/fill, A audit). Rows outside the range are never touched.
--   1. Assert (51601/51602): staged rows = @ExpectedRows; every row inside the range; exactly
--      one capacity cell per (day in range, non-header point); events well-formed and unique
--      per (FlowDate, PointNo, EventId) (the stage PK); <= 255 events a cell.
--   2. 51605 if @ReadAt <= the latest ValidFrom inside the range, or a read at @ReadAt exists.
--   3. Event guard (51603, stage KEPT): zero events staged while the range has open events and
--      spans >= 30 days. @ShrinkExempt = 1 releases it (AllowEmptyLedger, support runbook).
--   4. Capacity per (FlowDate, PointNo): open version differs (NULL-safe EXCEPT over firm,
--      available, reduction and the event count) -> close it (ValidTo = @ReadAt) and open a
--      new one; none open -> open one; equal -> nothing.
--   5. Events per key: staged and not open -> open; open and not staged -> close; open and
--      staged with another reduction or description (BIN2) -> close and open.
--   6. Insert one arm.LedgerRead row. ModifiedAtUtc is stamped only if 4 or 5 changed
--      something, or this is the first W read of its Pacific report day (the merge's vintage).
--   7. Return Inserted (versions opened), Updated (versions closed), Tombstoned 0.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_LedgerCell
    @LoadToken         UNIQUEIDENTIFIER,
    @From              DATE,
    @To                DATE,
    @ReadAt            DATETIMEOFFSET(0),
    @ReadKind          CHAR(1),
    @LastPublishedText VARCHAR(40)       = NULL,
    @LastPublishedAt   DATETIMEOFFSET(0) = NULL,
    @RunId             UNIQUEIDENTIFIER  = NULL,
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6)      = 0,   -- accepted for the P1 contract, ignored
    @ShrinkExempt      BIT               = 0    -- 1 = release the empty-event guard
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now          DATETIME2(3)  = SYSUTCDATETIME(),
            @Days         INT,
            @Points       INT,
            @Staged       INT,
            @CapStaged    INT,
            @EvStaged     INT,
            @OpenEvents   INT,
            @LatestFrom   DATETIMEOFFSET(0),
            @ReportDay    DATE,
            @CapInserted  INT           = 0,
            @CapClosed    INT           = 0,
            @EvInserted   INT           = 0,
            @EvClosed     INT           = 0,
            @EvReplaced   INT           = 0,
            @Stamp        DATETIME2(3),
            @Lock         INT,
            @Scope        NVARCHAR(400),
            @Msg          NVARCHAR(2048);

    DECLARE @Cap TABLE
    (
        FlowDate              DATE          NOT NULL,
        PointNo               TINYINT       NOT NULL,
        FirmCapacity          DECIMAL(19,3) NULL,
        AvailableFirmCapacity DECIMAL(19,3) NULL,
        CapacityReduction     DECIMAL(19,3) NULL,
        EventCount            TINYINT       NOT NULL,
        HasOpen               BIT           NOT NULL,
        PRIMARY KEY (FlowDate, PointNo)
    );

    DECLARE @Ev TABLE
    (
        FlowDate    DATE           NOT NULL,
        PointNo     TINYINT        NOT NULL,
        EventId     VARCHAR(10)    NOT NULL,
        Reduction   DECIMAL(19,3)  NOT NULL,
        Description NVARCHAR(2000) NULL,
        HasOpen     BIT            NOT NULL,
        PRIMARY KEY (FlowDate, PointNo, EventId)
    );

    IF (@LoadToken IS NULL
        OR @From IS NULL
        OR @To IS NULL
        OR @To < @From
        OR DATEDIFF(DAY, @From, @To) + 1 > 122
        OR @ReadAt IS NULL
        OR @ReadKind IS NULL
        OR @ReadKind NOT IN ('W', 'P', 'H', 'S', 'A')
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 1)
        BEGIN
            THROW 51600, N'arm.usp_Apply_LedgerCell: invalid parameters (token, From <= To spanning at most 122 days, ReadAt, ReadKind W/P/H/S/A and ExpectedRows >= 1 are required).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @Days = DATEDIFF(DAY, @From, @To) + 1;
    SET @ReportDay = CAST(@ReadAt AT TIME ZONE 'Pacific Standard Time' AS DATE);
    SET @Scope = CONCAT(N'ledger ', CONVERT(CHAR(10), @From, 23), N'..', CONVERT(CHAR(10), @To, 23), N' read ',
                        CONVERT(NVARCHAR(30), @ReadAt, 126), N' (', @ReadKind, N')');

    SELECT @Points = COUNT(*)
        FROM arm.MaintenancePoint
        WHERE IsHeader = 0;

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'SoCalGas.arm.LedgerCell.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_LedgerCell: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Preconditions ------------------------------------------------------------------
    SELECT @Staged = COUNT(*),
           @CapStaged = ISNULL(SUM(CASE WHEN s.Kind = 'C' THEN 1 ELSE 0 END), 0),
           @EvStaged = ISNULL(SUM(CASE WHEN s.Kind = 'E' THEN 1 ELSE 0 END), 0)
        FROM arm.LedgerCell_Stage AS s
        WHERE s.LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LedgerCell: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.LedgerCell_Stage AS s
                    LEFT JOIN arm.MaintenancePoint AS p
                        ON p.PointNo = s.PointNo
                WHERE s.LoadToken = @LoadToken
                  AND (   s.Kind NOT IN ('C', 'E')
                       OR s.FlowDate < @From
                       OR s.FlowDate > @To
                       OR p.PointNo IS NULL
                       OR p.IsHeader = 1
                       OR (s.Kind = 'C' AND (s.EventId <> '' OR s.EventReduction IS NOT NULL OR s.Description IS NOT NULL))
                       OR (s.Kind = 'E' AND (   s.EventId = ''
                                             OR s.EventReduction IS NULL
                                             OR s.FirmCapacity IS NOT NULL
                                             OR s.AvailableFirmCapacity IS NOT NULL
                                             OR s.CapacityReduction IS NOT NULL)))
        )
        OR @CapStaged <> @Days * @Points
        OR EXISTS (
            SELECT 1
                FROM arm.LedgerCell_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND s.Kind = 'E'
                GROUP BY s.FlowDate, s.PointNo
                HAVING COUNT(*) > 255
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LedgerCell: a staged row lies outside the range or on a header / unknown point, a capacity or event row is malformed, or the read does not hold exactly one capacity cell per day and point (',
                              @CapStaged, N' staged, ', @Days * @Points, N' expected) (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Older read -----------------------------------------------------------------------
    SELECT @LatestFrom = MAX(x.ValidFrom)
        FROM (
            SELECT c.ValidFrom
                FROM arm.LedgerCapacity AS c
                WHERE c.FlowDate BETWEEN @From AND @To
            UNION ALL
            SELECT e.ValidFrom
                FROM arm.LedgerEvent AS e
                WHERE e.FlowDate BETWEEN @From AND @To
        ) AS x;

    IF ((@LatestFrom IS NOT NULL AND @ReadAt <= @LatestFrom)
        OR EXISTS (
            SELECT 1
                FROM arm.LedgerRead
                WHERE ReadAt = @ReadAt
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LedgerCell: OLDER READ - the range already holds a version from ',
                              ISNULL(CONVERT(NVARCHAR(30), @LatestFrom, 126), N'(none)'), N', or a read at this instant exists (', @Scope, N'). Nothing changed.');
            THROW 51605, @Msg, 1;
        END

    -- 3. Event guard ------------------------------------------------------------------------
    SELECT @OpenEvents = COUNT(*)
        FROM arm.LedgerEvent AS e
        WHERE e.FlowDate BETWEEN @From AND @To
          AND e.ValidTo IS NULL;

    IF (@ShrinkExempt = 0 AND @EvStaged = 0 AND @OpenEvents > 0 AND @Days >= 30)
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.LedgerEvent', @Scope, @OpenEvents, 0, @OpenEvents, ISNULL(@MaxDeleteFraction, 0));
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_LedgerCell: EVENT GUARD (', @Scope, N'): the read holds no events while ', @OpenEvents,
                              N' are open over ', @Days, N' days. Nothing changed; stage token ', @LoadToken,
                              N' kept for diagnosis. If the vendor really cleared every event, run once with AllowEmptyLedger.');
            THROW 51603, @Msg, 1;
        END

    -- 4. Capacity ---------------------------------------------------------------------------
    INSERT INTO @Cap (FlowDate, PointNo, FirmCapacity, AvailableFirmCapacity, CapacityReduction, EventCount, HasOpen)
        SELECT c.FlowDate, c.PointNo, c.FirmCapacity, c.AvailableFirmCapacity, c.CapacityReduction,
               CAST(ISNULL(n.Events, 0) AS TINYINT),
               CASE WHEN o.FlowDate IS NULL THEN 0 ELSE 1 END
            FROM arm.LedgerCell_Stage AS c
                LEFT JOIN (
                    SELECT e.FlowDate, e.PointNo, COUNT(*) AS Events
                        FROM arm.LedgerCell_Stage AS e
                        WHERE e.LoadToken = @LoadToken
                          AND e.Kind = 'E'
                        GROUP BY e.FlowDate, e.PointNo
                ) AS n
                    ON  n.FlowDate = c.FlowDate
                    AND n.PointNo = c.PointNo
                LEFT JOIN arm.LedgerCapacity AS o
                    ON  o.FlowDate = c.FlowDate
                    AND o.PointNo = c.PointNo
                    AND o.ValidTo IS NULL
            WHERE c.LoadToken = @LoadToken
              AND c.Kind = 'C'
              AND (   o.FlowDate IS NULL
                   OR EXISTS (
                        SELECT c.FirmCapacity, c.AvailableFirmCapacity, c.CapacityReduction, CAST(ISNULL(n.Events, 0) AS TINYINT)
                        EXCEPT
                        SELECT o.FirmCapacity, o.AvailableFirmCapacity, o.CapacityReduction, o.EventCount
                      ));

    UPDATE o
        SET o.ValidTo = @ReadAt,
            o.ModifiedAtUtc = @Now
        FROM arm.LedgerCapacity AS o
            JOIN @Cap AS a
                ON  a.FlowDate = o.FlowDate
                AND a.PointNo = o.PointNo
        WHERE o.ValidTo IS NULL
          AND a.HasOpen = 1;

    SET @CapClosed = @@ROWCOUNT;

    INSERT INTO arm.LedgerCapacity
    (
        FlowDate, PointNo, ValidFrom, ValidTo, FirmCapacity, AvailableFirmCapacity, CapacityReduction, EventCount,
        ModifiedAtUtc, CreatedAtUtc
    )
        SELECT a.FlowDate, a.PointNo, @ReadAt, NULL, a.FirmCapacity, a.AvailableFirmCapacity, a.CapacityReduction, a.EventCount,
               @Now, @Now
            FROM @Cap AS a;

    SET @CapInserted = @@ROWCOUNT;

    -- 5. Events -------------------------------------------------------------------------------
    INSERT INTO @Ev (FlowDate, PointNo, EventId, Reduction, Description, HasOpen)
        SELECT s.FlowDate, s.PointNo, s.EventId, s.EventReduction, s.Description,
               CASE WHEN o.FlowDate IS NULL THEN 0 ELSE 1 END
            FROM arm.LedgerCell_Stage AS s
                LEFT JOIN arm.LedgerEvent AS o
                    ON  o.FlowDate = s.FlowDate
                    AND o.PointNo = s.PointNo
                    AND o.EventId = s.EventId
                    AND o.ValidTo IS NULL
            WHERE s.LoadToken = @LoadToken
              AND s.Kind = 'E'
              AND (   o.FlowDate IS NULL
                   OR EXISTS (
                        SELECT s.EventReduction, s.Description COLLATE Latin1_General_BIN2
                        EXCEPT
                        SELECT o.Reduction, o.Description
                      ));

    SELECT @EvReplaced = COUNT(*)
        FROM @Ev
        WHERE HasOpen = 1;

    -- Close: changed events, and open events the read no longer holds.
    UPDATE o
        SET o.ValidTo = @ReadAt,
            o.ModifiedAtUtc = @Now
        FROM arm.LedgerEvent AS o
        WHERE o.FlowDate BETWEEN @From AND @To
          AND o.ValidTo IS NULL
          AND (   EXISTS (
                    SELECT 1
                        FROM @Ev AS a
                        WHERE a.FlowDate = o.FlowDate
                          AND a.PointNo = o.PointNo
                          AND a.EventId = o.EventId
                          AND a.HasOpen = 1
                  )
               OR NOT EXISTS (
                    SELECT 1
                        FROM arm.LedgerCell_Stage AS s
                        WHERE s.LoadToken = @LoadToken
                          AND s.Kind = 'E'
                          AND s.FlowDate = o.FlowDate
                          AND s.PointNo = o.PointNo
                          AND s.EventId = o.EventId
                  ));

    SET @EvClosed = @@ROWCOUNT;

    INSERT INTO arm.LedgerEvent (FlowDate, PointNo, EventId, ValidFrom, ValidTo, Reduction, Description, ModifiedAtUtc, CreatedAtUtc)
        SELECT a.FlowDate, a.PointNo, a.EventId, @ReadAt, NULL, a.Reduction, a.Description, @Now, @Now
            FROM @Ev AS a;

    SET @EvInserted = @@ROWCOUNT;

    -- 6. The read -----------------------------------------------------------------------------
    SET @Stamp = CASE
                     WHEN @CapInserted + @EvInserted + @EvClosed > 0 THEN @Now
                     WHEN @ReadKind = 'W'
                          AND NOT EXISTS (
                                  SELECT 1
                                      FROM arm.LedgerRead AS r
                                      WHERE r.ReportDay = @ReportDay
                                        AND r.ReadKind = 'W'
                              ) THEN @Now
                     ELSE NULL
                 END;

    INSERT INTO arm.LedgerRead
    (
        ReadAt, ReadKind, ReportDay, FromDate, ToDate, LastPublishedText, LastPublishedAt, CellsChanged, EventsChanged,
        RunId, LoadToken, ModifiedAtUtc, CreatedAtUtc
    )
        VALUES (@ReadAt, @ReadKind, @ReportDay, @From, @To, @LastPublishedText, @LastPublishedAt, @CapInserted,
                @EvInserted + @EvClosed - @EvReplaced, @RunId, @LoadToken, @Stamp, @Now);

    -- 7. Finish ------------------------------------------------------------------------------
    DELETE FROM arm.LedgerCell_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @CapInserted + @EvInserted AS Inserted, @CapClosed + @EvClosed AS Updated, 0 AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_LedgerCellStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.LedgerCell_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- Vendor floor (§5.3): one row. A new probe moves ProbedAt; ModifiedAtUtc only when the floor
-- date itself moves.
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_SetVendorFloor
    @FloorDate DATE,
    @ProbedAt  DATETIMEOFFSET(0)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF (@FloorDate IS NULL OR @ProbedAt IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_SetVendorFloor: @FloorDate and @ProbedAt are required.', 1;
        END

    MERGE INTO arm.VendorFloor WITH (HOLDLOCK) AS d
    USING (SELECT CAST(1 AS TINYINT) AS Id, @FloorDate AS FloorDate, @ProbedAt AS ProbedAt) AS s
        ON d.Id = s.Id
    WHEN MATCHED THEN
        UPDATE SET
            d.ProbedAt = s.ProbedAt,
            d.ModifiedAtUtc = CASE WHEN d.FloorDate <> s.FloorDate THEN SYSUTCDATETIME() ELSE d.ModifiedAtUtc END,
            d.FloorDate = s.FloorDate
    WHEN NOT MATCHED BY TARGET THEN
        INSERT (Id, FloorDate, ProbedAt)
        VALUES (s.Id, s.FloorDate, s.ProbedAt);

    SELECT f.FloorDate, f.ProbedAt
        FROM arm.VendorFloor AS f;
END
GO

-- One row (FloorDate, ProbedAt), or no row when no floor was ever stored (=> no fill units).
CREATE OR ALTER PROCEDURE arm.usp_GetVendorFloor
AS
BEGIN
    SET NOCOUNT ON;

    SELECT f.FloorDate, f.ProbedAt
        FROM arm.VendorFloor AS f;
END
GO

-- =====================================================================================
-- R4: Mako-shaped views (§8.4). The only place arm -> Mako rules live: Mako.DLP.merge_socalgas
-- and arm.usp_CompareArmToMako (004) both read them. They emit Mako NAMES (never ids): the
-- merge resolves every name by join and refuses an unresolved one. NULL cells and rows without
-- a seed mapping produce no row. OperationValue is FLOAT (decision C). ScopeStamp is what the
-- merge's stamp rule compares with dlp_last_update (exact, DATETIME2(3) on both sides).
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- Mako source 1 ("SoCalGas Daily Operations", adopted): per page E its LATEST version.
-- ReportDate = E, ReportHour NULL, VintageAt = that version's FirstSeenAt,
-- ScopeStamp = that version's ModifiedAtUtc.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER VIEW arm.vw_Mako_DailyOpsLatest
AS
SELECT CAST('SoCalGas Daily Operations' AS VARCHAR(150)) AS SourceName,
       v.EstimateDate AS ReportDate,
       CAST(NULL AS TINYINT) AS ReportHour,
       v.FirstSeenAt AS VintageAt,
       r.MakoGroup AS GroupName,
       c.MakoCategory AS CategoryName,
       r.MakoOperation AS OperationName,
       x.ColumnDate AS CategoryDate,
       CAST(x.Value AS FLOAT) AS OperationValue,
       v.ModifiedAtUtc AS ScopeStamp,
       v.VersionSeq
    FROM arm.DailyOpsVersion AS v
        JOIN arm.DailyOpsValue AS x
            ON  x.EstimateDate = v.EstimateDate
            AND x.VersionSeq = v.VersionSeq
        JOIN arm.DailyOpsRow AS r
            ON r.RowId = x.RowId
        JOIN arm.ColumnRole AS c
            ON c.ColumnRole = x.ColumnRole
    WHERE x.Value IS NOT NULL
      AND r.MakoGroup IS NOT NULL
      AND r.MakoOperation IS NOT NULL
      AND v.VersionSeq = (
            SELECT MAX(l.VersionSeq)
                FROM arm.DailyOpsVersion AS l
                WHERE l.EstimateDate = v.EstimateDate
          );
GO

-- -------------------------------------------------------------------------------------
-- Mako source 4 ("SoCalGas Daily Operations (Hourly)", live-only): every LIVE or CORRECTION
-- version (FirstSeenBy L / C). A fill or settled version (F) is the page's final read days or
-- years later, not an intra-day vintage: it reaches source 1 through the latest version only.
-- ReportDate = E, ReportHour = the Central hour of FirstSeenAt, VintageAt = FirstSeenAt.
-- The merge inserts only versions above the legacy floor that Mako does not hold yet.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER VIEW arm.vw_Mako_DailyOpsVersions
AS
SELECT CAST('SoCalGas Daily Operations (Hourly)' AS VARCHAR(150)) AS SourceName,
       v.EstimateDate AS ReportDate,
       CAST(DATEPART(HOUR, v.FirstSeenAt) AS TINYINT) AS ReportHour,
       v.FirstSeenAt AS VintageAt,
       r.MakoGroup AS GroupName,
       c.MakoCategory AS CategoryName,
       r.MakoOperation AS OperationName,
       x.ColumnDate AS CategoryDate,
       CAST(x.Value AS FLOAT) AS OperationValue,
       v.ModifiedAtUtc AS ScopeStamp,
       v.VersionSeq
    FROM arm.DailyOpsVersion AS v
        JOIN arm.DailyOpsValue AS x
            ON  x.EstimateDate = v.EstimateDate
            AND x.VersionSeq = v.VersionSeq
        JOIN arm.DailyOpsRow AS r
            ON r.RowId = x.RowId
        JOIN arm.ColumnRole AS c
            ON c.ColumnRole = x.ColumnRole
    WHERE x.Value IS NOT NULL
      AND r.MakoGroup IS NOT NULL
      AND r.MakoOperation IS NOT NULL
      AND v.FirstSeenBy IN ('L', 'C');
GO

-- -------------------------------------------------------------------------------------
-- Mako source 5 ("SoCalGas Maintenance Impact", live-only): one vintage per Pacific report day
-- R that has a W read. T_R = the latest STAMPED read of R (any kind); the ledger as valid at T_R
-- for FlowDate in [R, R + 89] on the non-header points:
--   Available Firm Operating Capacity (Dth) = available capacity
--   Capacity Reduction (Dth)                = -reduction, only where reduction > 0
-- (the legacy's emission and sign, API §3.1). ReportDate = R, VintageAt = T_R,
-- ScopeStamp = the greatest stamp of R's reads.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER VIEW arm.vw_Mako_MaintenanceVintage
AS
SELECT CAST('SoCalGas Maintenance Impact' AS VARCHAR(150)) AS SourceName,
       d.ReportDay AS ReportDate,
       CAST(NULL AS TINYINT) AS ReportHour,
       d.VintageAt,
       p.MakoGroup AS GroupName,
       m.CategoryName,
       p.MakoOperation AS OperationName,
       c.FlowDate AS CategoryDate,
       m.OperationValue,
       d.ScopeStamp
    FROM (
        SELECT r.ReportDay,
               MAX(r.ReadAt) AS VintageAt,
               MAX(r.ModifiedAtUtc) AS ScopeStamp
            FROM arm.LedgerRead AS r
            WHERE r.ModifiedAtUtc IS NOT NULL
            GROUP BY r.ReportDay
            HAVING MAX(CASE WHEN r.ReadKind = 'W' THEN 1 ELSE 0 END) = 1
    ) AS d
        JOIN arm.LedgerCapacity AS c
            ON  c.FlowDate BETWEEN d.ReportDay AND DATEADD(DAY, 89, d.ReportDay)
            AND c.ValidFrom <= d.VintageAt
            AND (c.ValidTo IS NULL OR c.ValidTo > d.VintageAt)
        JOIN arm.MaintenancePoint AS p
            ON  p.PointNo = c.PointNo
            AND p.IsHeader = 0
            AND p.MakoGroup IS NOT NULL
            AND p.MakoOperation IS NOT NULL
        CROSS APPLY (
            VALUES (CAST('Available Firm Operating Capacity (Dth)' AS VARCHAR(150)), CAST(c.AvailableFirmCapacity AS FLOAT)),
                   (CAST('Capacity Reduction (Dth)' AS VARCHAR(150)),
                    CASE WHEN c.CapacityReduction > 0 THEN -CAST(c.CapacityReduction AS FLOAT) END)
        ) AS m (CategoryName, OperationValue)
    WHERE m.OperationValue IS NOT NULL;
GO

-- =====================================================================================
-- arm.usp_ValidateLoad - bounded post-run checks (§8.5). OBSERVATIONAL: it never fails a run,
-- and every check reads a bounded window (the Criterion rule). T = the Pacific date ("vendor
-- today"); the loader passes it from the work-unit provider's helper so both agree.
--   1. every page in [T-9, T-1] has >= 1 version, and its latest version's "Last updated" is at
--      or after 20:00 PT on E (or later), else "final possibly missed";
--   2. after 10:00 CT, page T has >= 1 version;
--   3. after 07:00 CT, a W read exists for report day T and the current capacity covers
--      [T, T+89] x the 25 non-header points;
--   4. stale stage tokens and guard trips;
--   5. unknown RowIds in versions first seen in the last 7 days (warning);
--   6. clamped cells (reductions > firm, Available 0) opened in the last 7 days, by point: INFO
--      only. The clamp is valid data on ANY point (storage 26/27 in 2014/2015/2020, and point 13,
--      Topock Sub Zone, firm 553,000, in 03/2024), so the fill reaching such months is no finding.
-- Returns (Severity, Check, Detail). Give the caller a generous timeout (120 s).
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateLoad
    @Today                     DATE = NULL,   -- Pacific "vendor today"; NULL = now
    @CheckDays                 INT  = 9,
    @FinalHourPacific          INT  = 20,
    @LiveDeadlineHourCentral   INT  = 10,
    @WindowDeadlineHourCentral INT  = 7,
    @WindowDays                INT  = 90,
    @RecentDays                INT  = 7,
    @StaleStageHours           INT  = 24,
    @MaxExamples               INT  = 10
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @NowCentral  DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
            @Count       INT,
            @Expected    INT,
            @Points      INT,
            @Examples    NVARCHAR(400),
            @StaleBefore DATETIME2(3),
            @RecentFrom  DATETIME2(3);

    IF (@Today IS NULL)
        BEGIN
            SET @Today = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pacific Standard Time' AS DATE);
        END

    IF (@CheckDays IS NULL OR @CheckDays NOT BETWEEN 1 AND 60)
        BEGIN
            SET @CheckDays = 9;
        END

    IF (@FinalHourPacific IS NULL OR @FinalHourPacific NOT BETWEEN 0 AND 23)
        BEGIN
            SET @FinalHourPacific = 20;
        END

    IF (@LiveDeadlineHourCentral IS NULL OR @LiveDeadlineHourCentral NOT BETWEEN 0 AND 23)
        BEGIN
            SET @LiveDeadlineHourCentral = 10;
        END

    IF (@WindowDeadlineHourCentral IS NULL OR @WindowDeadlineHourCentral NOT BETWEEN 0 AND 23)
        BEGIN
            SET @WindowDeadlineHourCentral = 7;
        END

    IF (@WindowDays IS NULL OR @WindowDays NOT BETWEEN 1 AND 122)
        BEGIN
            SET @WindowDays = 90;
        END

    IF (@RecentDays IS NULL OR @RecentDays NOT BETWEEN 1 AND 60)
        BEGIN
            SET @RecentDays = 7;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    IF (@MaxExamples IS NULL OR @MaxExamples < 1)
        BEGIN
            SET @MaxExamples = 10;
        END

    SET @StaleBefore = DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME());
    SET @RecentFrom = DATEADD(DAY, -@RecentDays, SYSUTCDATETIME());

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    DECLARE @Bad TABLE (D DATE NOT NULL PRIMARY KEY, Note NVARCHAR(40) NULL);

    -- ---- 1. pages [T-9, T-1]: present, and final -----------------------------------------
    INSERT INTO @Bad (D, Note)
        SELECT DATEADD(DAY, -n.n, @Today), N'no version'
            FROM (
                SELECT TOP (@CheckDays) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                    FROM sys.all_objects
            ) AS n
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.DailyOpsVersion AS v
                        WHERE v.EstimateDate = DATEADD(DAY, -n.n, @Today)
                  );

    SELECT @Count = COUNT(*)
        FROM @Bad;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONVERT(NVARCHAR(10), x.D, 23), N', ') WITHIN GROUP (ORDER BY x.D)
                FROM (
                    SELECT TOP (@MaxExamples) b.D
                        FROM @Bad AS b
                        ORDER BY b.D DESC
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'OpsPageMissing',
                        LEFT(CONCAT(@Count, N' Daily Operations page(s) in the last ', @CheckDays, N' days have no version: ', @Examples), 400));
        END

    DELETE FROM @Bad;

    INSERT INTO @Bad (D, Note)
        SELECT v.EstimateDate, ISNULL(v.LastUpdatedText, N'(no stamp)')
            FROM arm.DailyOpsVersion AS v
            WHERE v.EstimateDate BETWEEN DATEADD(DAY, -@CheckDays, @Today) AND DATEADD(DAY, -1, @Today)
              AND v.VersionSeq = (
                    SELECT MAX(l.VersionSeq)
                        FROM arm.DailyOpsVersion AS l
                        WHERE l.EstimateDate = v.EstimateDate
                  )
              AND (   v.LastUpdatedAt IS NULL
                   OR CAST(v.LastUpdatedAt AT TIME ZONE 'Pacific Standard Time' AS DATETIME2(0))
                        < DATEADD(HOUR, @FinalHourPacific, CAST(v.EstimateDate AS DATETIME2(0))));

    SELECT @Count = COUNT(*)
        FROM @Bad;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONCAT(CONVERT(NVARCHAR(10), x.D, 23), N' ', x.Note), N', ') WITHIN GROUP (ORDER BY x.D)
                FROM (
                    SELECT TOP (@MaxExamples) b.D, b.Note
                        FROM @Bad AS b
                        ORDER BY b.D DESC
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'OpsFinalPossiblyMissed',
                        LEFT(CONCAT(@Count, N' page(s) whose latest version is stamped before ', @FinalHourPacific,
                                    N':00 PT on its own day (the next correction pass stores the final): ', @Examples), 400));
        END

    DELETE FROM @Bad;

    -- ---- 2. the live page ----------------------------------------------------------------
    IF (DATEPART(HOUR, @NowCentral) >= @LiveDeadlineHourCentral
        AND @Today = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pacific Standard Time' AS DATE)
        AND NOT EXISTS (
                SELECT 1
                    FROM arm.DailyOpsVersion AS v
                    WHERE v.EstimateDate = @Today
            ))
        BEGIN
            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'OpsLivePageMissing',
                        CONCAT(N'No version of today''s page ', CONVERT(CHAR(10), @Today, 23), N' after ', @LiveDeadlineHourCentral,
                               N':00 CT; intra-day versions are being lost.'));
        END

    -- ---- 3. the maintenance window -------------------------------------------------------
    IF (DATEPART(HOUR, @NowCentral) >= @WindowDeadlineHourCentral
        AND @Today = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pacific Standard Time' AS DATE))
        BEGIN
            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.LedgerRead AS r
                        WHERE r.ReportDay = @Today
                          AND r.ReadKind = 'W'
                ))
                BEGIN
                    INSERT INTO @Findings (Severity, Check_, Detail)
                        VALUES ('WARN', 'LedgerWindowMissing',
                                CONCAT(N'No maintenance window read for report day ', CONVERT(CHAR(10), @Today, 23), N' after ',
                                       @WindowDeadlineHourCentral, N':00 CT; today''s Mako vintage will be missing.'));
                END

            SELECT @Points = COUNT(*)
                FROM arm.MaintenancePoint
                WHERE IsHeader = 0;

            SET @Expected = @Points * @WindowDays;

            SELECT @Count = COUNT(*)
                FROM arm.LedgerCapacity AS c
                WHERE c.FlowDate BETWEEN @Today AND DATEADD(DAY, @WindowDays - 1, @Today)
                  AND c.ValidTo IS NULL;

            IF (@Count < @Expected)
                BEGIN
                    INSERT INTO @Findings (Severity, Check_, Detail)
                        VALUES ('WARN', 'LedgerCoverage',
                                CONCAT(N'Current capacity covers ', @Count, N' of ', @Expected, N' cells in ', CONVERT(CHAR(10), @Today, 23), N'..',
                                       CONVERT(CHAR(10), DATEADD(DAY, @WindowDays - 1, @Today), 23), N'.'));
                END
        END

    -- ---- 4. stage tokens and guard trips ---------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(COUNT(DISTINCT s.LoadToken), N' token(s) in arm.DailyOpsValue_Stage staged before ',
                      CONVERT(CHAR(19), @StaleBefore, 120), N' UTC were never applied or discarded')
            FROM arm.DailyOpsValue_Stage AS s
            WHERE s.StagedAt < @StaleBefore
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(COUNT(DISTINCT s.LoadToken), N' token(s) in arm.LedgerCell_Stage staged before ',
                      CONVERT(CHAR(19), @StaleBefore, 120), N' UTC were never applied or discarded')
            FROM arm.LedgerCell_Stage AS s
            WHERE s.StagedAt < @StaleBefore
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold AS h
                        WHERE h.LoadToken = s.LoadToken
                          AND h.HeldAtUtc >= @StaleBefore
                  )
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'EventGuardTrip',
               LEFT(CONCAT(h.TableName, N' ', h.Scope, N': ', h.LiveRows, N' open event(s), ', h.StagedRows, N' read; token ',
                           CONVERT(NVARCHAR(36), h.LoadToken), N' held ', CONVERT(CHAR(19), h.HeldAtUtc, 120), N' UTC'), 400)
            FROM arm.StageHold AS h
            WHERE h.HeldAtUtc >= @StaleBefore;

    -- ---- 5. unknown vendor rows ------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'OpsUnknownRow',
               LEFT(CONCAT(N'Row id(s) not in arm.DailyOpsRow (stored, not sent to Mako; add to the seed): ',
                           STRING_AGG(CAST(u.RowId AS NVARCHAR(MAX)), N', ')), 400)
            FROM (
                SELECT DISTINCT x.RowId
                    FROM arm.DailyOpsValue AS x
                    WHERE x.CreatedAtUtc >= @RecentFrom
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.DailyOpsRow AS r
                                WHERE r.RowId = x.RowId
                          )
            ) AS u
            HAVING COUNT(*) > 0;

    -- ---- 6. clamped cells: valid data on any point, so information only ----------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'LedgerClamped',
               LEFT(CONCAT(SUM(p.Cells), N' clamped cell(s) (reductions > firm, Available 0; valid data, IsClamped = 1) by point: ',
                           STRING_AGG(CONCAT(CAST(p.PointNo AS NVARCHAR(MAX)), N' (', p.Cells, N')'), N', ')), 400)
            FROM (
                SELECT c.PointNo,
                       COUNT(*) AS Cells
                    FROM arm.LedgerCapacity AS c
                    WHERE c.CreatedAtUtc >= @RecentFrom
                      AND c.IsClamped = 1
                    GROUP BY c.PointNo
            ) AS p
            HAVING COUNT(*) > 0;

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity, f.Check_;
END
GO

-- =====================================================================================
-- arm.usp_ValidateIntegrity - FULL-HISTORY checks, on demand only (never per run). Same
-- (Severity, Check, Detail) shape. Version counts per page, page gaps since the vendor floor,
-- overlapping or double-open validity intervals, stage tokens.
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateIntegrity
    @Today       DATE = NULL,   -- Pacific "vendor today"; NULL = now
    @MaxExamples INT  = 20
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @From     DATE,
            @To       DATE,
            @Count    INT,
            @Examples NVARCHAR(400);

    IF (@Today IS NULL)
        BEGIN
            SET @Today = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pacific Standard Time' AS DATE);
        END

    IF (@MaxExamples IS NULL OR @MaxExamples < 1)
        BEGIN
            SET @MaxExamples = 20;
        END

    SET @To = DATEADD(DAY, -1, @Today);

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    DECLARE @Bad TABLE (D DATE NOT NULL PRIMARY KEY);

    -- ---- versions per page ------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'OpsVersionSummary',
               CONCAT(COUNT(*), N' page(s) ', CONVERT(CHAR(10), MIN(p.EstimateDate), 23), N'..', CONVERT(CHAR(10), MAX(p.EstimateDate), 23),
                      N'; versions per page min ', MIN(p.Versions), N', avg ', CAST(AVG(CAST(p.Versions AS DECIMAL(9,2))) AS DECIMAL(9,2)),
                      N', max ', MAX(p.Versions))
            FROM (
                SELECT v.EstimateDate, COUNT(*) AS Versions
                    FROM arm.DailyOpsVersion AS v
                    GROUP BY v.EstimateDate
            ) AS p
            HAVING COUNT(*) > 0;

    -- ---- page gaps from the vendor floor (else the first page) to yesterday -------------------
    SELECT @From = f.FloorDate
        FROM arm.VendorFloor AS f;

    IF (@From IS NULL)
        BEGIN
            SELECT @From = MIN(v.EstimateDate)
                FROM arm.DailyOpsVersion AS v;
        END

    IF (@From IS NOT NULL AND @From <= @To)
        BEGIN
            INSERT INTO @Bad (D)
                SELECT d.D
                    FROM (
                        SELECT TOP (DATEDIFF(DAY, @From, @To) + 1)
                               DATEADD(DAY, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1, @From) AS D
                            FROM sys.all_objects AS a
                                CROSS JOIN sys.all_objects AS b
                    ) AS d
                    WHERE NOT EXISTS (
                            SELECT 1
                                FROM arm.DailyOpsVersion AS v
                                WHERE v.EstimateDate = d.D
                          );

            SELECT @Count = COUNT(*)
                FROM @Bad;

            IF (@Count > 0)
                BEGIN
                    SELECT @Examples = STRING_AGG(CONVERT(NVARCHAR(10), x.D, 23), N', ') WITHIN GROUP (ORDER BY x.D)
                        FROM (
                            SELECT TOP (@MaxExamples) b.D
                                FROM @Bad AS b
                                ORDER BY b.D
                        ) AS x;

                    INSERT INTO @Findings (Severity, Check_, Detail)
                        VALUES ('WARN', 'OpsPageGap',
                                LEFT(CONCAT(@Count, N' page(s) between ', CONVERT(CHAR(10), @From, 23), N' and ', CONVERT(CHAR(10), @To, 23),
                                            N' have no version: ', @Examples), 400));
                END
        END

    -- ---- validity intervals: an interval must end where the next begins, and only the last may be open
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'LedgerCapacityInterval',
               LEFT(CONCAT(COUNT(*), N' capacity version(s) overlap or leave a gap before the next version of the same cell; first ',
                           CONVERT(CHAR(10), MIN(x.FlowDate), 23)), 400)
            FROM (
                SELECT c.FlowDate, c.ValidTo,
                       LEAD(c.ValidFrom) OVER (PARTITION BY c.FlowDate, c.PointNo ORDER BY c.ValidFrom) AS NextFrom
                    FROM arm.LedgerCapacity AS c
            ) AS x
            WHERE x.NextFrom IS NOT NULL
              AND (x.ValidTo IS NULL OR x.ValidTo <> x.NextFrom)
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'LedgerEventInterval',
               LEFT(CONCAT(COUNT(*), N' event version(s) overlap the next version of the same event; first ',
                           CONVERT(CHAR(10), MIN(x.FlowDate), 23)), 400)
            FROM (
                SELECT e.FlowDate, e.ValidTo,
                       LEAD(e.ValidFrom) OVER (PARTITION BY e.FlowDate, e.PointNo, e.EventId ORDER BY e.ValidFrom) AS NextFrom
                    FROM arm.LedgerEvent AS e
            ) AS x
            WHERE x.NextFrom IS NOT NULL
              AND (x.ValidTo IS NULL OR x.ValidTo > x.NextFrom)
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'LedgerSummary',
               CONCAT(COUNT(DISTINCT c.FlowDate), N' flow day(s) ', CONVERT(CHAR(10), MIN(c.FlowDate), 23), N'..',
                      CONVERT(CHAR(10), MAX(c.FlowDate), 23), N', ', COUNT(*), N' capacity version(s), ',
                      SUM(CASE WHEN c.IsClamped = 1 THEN 1 ELSE 0 END), N' clamped')
            FROM arm.LedgerCapacity AS c
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'StageTokens',
               CONCAT(N'Stage tokens present: DailyOpsValue ', (
                          SELECT COUNT(DISTINCT s.LoadToken)
                              FROM arm.DailyOpsValue_Stage AS s
                      ), N', LedgerCell ', (
                          SELECT COUNT(DISTINCT s.LoadToken)
                              FROM arm.LedgerCell_Stage AS s
                      ));

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity, f.Check_;
END
GO

-- =====================================================================================
-- arm.usp_RestampForMako - OWNER-RUN after a rollback (§9.11), a write to SoCalGas. Re-stamps
-- the Daily Operations versions of pages [@From, @To] and the stamped ledger reads of report
-- days [@From, @To], so the next Mako.DLP.merge_socalgas re-sends them (source 1 is re-adopted
-- over the legacy rewrite; source 4 skips vintages it holds; source 5 skips days at or below
-- the legacy floor). Returns the counts.
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_RestampForMako
    @From DATE,
    @To   DATE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now      DATETIME2(3) = SYSUTCDATETIME(),
            @Versions INT,
            @Reads    INT;

    IF (@From IS NULL OR @To IS NULL OR @To < @From)
        BEGIN
            THROW 51600, N'arm.usp_RestampForMako: @From <= @To are required.', 1;
        END

    BEGIN TRANSACTION;

    UPDATE v
        SET v.ModifiedAtUtc = @Now
        FROM arm.DailyOpsVersion AS v
        WHERE v.EstimateDate BETWEEN @From AND @To;

    SET @Versions = @@ROWCOUNT;

    UPDATE r
        SET r.ModifiedAtUtc = @Now
        FROM arm.LedgerRead AS r
        WHERE r.ReportDay BETWEEN @From AND @To
          AND r.ModifiedAtUtc IS NOT NULL;

    SET @Reads = @@ROWCOUNT;

    COMMIT TRANSACTION;

    SELECT @Versions AS VersionsRestamped, @Reads AS ReadsRestamped, @Now AS StampUtc;
END
GO
