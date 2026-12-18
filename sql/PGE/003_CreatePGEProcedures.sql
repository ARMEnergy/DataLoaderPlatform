USE [PGE];
GO

-- =====================================================================================
-- PGE 003 - stored procedures and the Mako-shaped views
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database PGE.
-- WHAT IT CHANGES  CREATE OR ALTER of (all in [arm]):
--                    usp_Stage_ActualValue   / usp_Apply_ActualValue   / usp_Discard_ActualValueStage
--                    usp_Stage_ForecastValue / usp_Apply_ForecastValue / usp_Discard_ForecastValueStage
--                    vw_Mako_Actual, vw_Mako_Forecast (R4)
--                    usp_ValidateLoad        bounded post-run checks (§8.4)
--                    usp_ValidateIntegrity   full-history checks, on demand only
--                    usp_RestampForMako      owner-run after a rollback (§9.7)
-- ORDER (§10)      Step 2, after 001 and 002.
-- RE-RUNNABLE      CREATE OR ALTER throughout; permissions are kept.
-- REVERT           Re-run the previous version of this file, or 999 to drop everything.
--
-- The P1 contract (Core StagedScopeWriter, unchanged; design §7.4). Error numbers:
--   51600  invalid parameter                         -> fail the unit, discard the stage
--   51601  staged rows <> @ExpectedRows              -> fail the unit, discard the stage
--   51602  a staged row lies outside the scope, or the shape is wrong (a day or seed row
--          missing, an unknown row, N/A where the row does not allow it)
--                                                    -> fail the unit, discard the stage
--   51603  SHRINK GUARD tripped (actuals only; nothing changed, recorded in arm.StageHold)
--                                                    -> fail the unit, KEEP the stage
--   51604  the apply lock was not granted in 120 s   -> fail the unit, discard the stage
--   51605  OLDER READ (forecasts): @SeenAt precedes the issue day's latest LastSeenAt. Not one of
--          the writer's classified numbers: an ordinary failure (stage discarded).
-- Result shapes: usp_Stage_<T> one row StagedRows; usp_Apply_<T> one row Inserted, Updated,
-- Tombstoned (only CHANGES count); usp_Discard_<T>Stage one row DiscardedRows; validators rows of
-- (Severity, Check, Detail). The forecast apply never deletes: @MaxDeleteFraction / @ShrinkExempt
-- are accepted for the contract and ignored there.
-- =====================================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- =====================================================================================
-- Actuals
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_ActualValue
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.ActualValue_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_ActualValue: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.ActualValue_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.ActualValue_Stage (LoadToken, Endpoint, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder)
        SELECT @LoadToken, r.Endpoint, r.GasDay, r.RowOrdinal, r.Value, r.RawToken, r.IsPlaceholder
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_ActualValue - one transaction, XACT_ABORT ON, the P1 applock (§7.4).
-- Scope: one @Endpoint x gas days [@GasDayFrom, @GasDayTo].
--   1. Assert (51601/51602): staged rows = @ExpectedRows = days x the endpoint's seed rows; every
--      row inside the scope and a known row; N/A (Value NULL) only as the 'N/A' token on a row
--      that allows it.
--   2. Shrink guard (unless @ShrinkExempt): tombstoning more than @MaxDeleteFraction of the live
--      keys (impossible while the label sequence is asserted; kept as a defence) -> 51603.
--   3. Mirror: tombstone unstaged live keys; update (and revive) keys whose (Value, RawToken BIN2,
--      IsPlaceholder) differ - NULL-safe EXCEPT; insert new keys. Identical rows are not written,
--      so ModifiedAtUtc means "changed" - the merge's contract.
--   4. Return Inserted, Updated, Tombstoned.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_ActualValue
    @LoadToken         UNIQUEIDENTIFIER,
    @Endpoint          VARCHAR(12),
    @GasDayFrom        DATE,
    @GasDayTo          DATE,
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0.01,
    @ShrinkExempt      BIT          = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3) = SYSUTCDATETIME(),
            @Rows       INT,
            @Days       INT,
            @Staged     INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT          = 0,
            @Updated    INT          = 0,
            @Tombstoned INT          = 0,
            @Lock       INT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @Endpoint IS NULL
        OR @Endpoint NOT IN ('storage', 'supplydemand')
        OR @GasDayFrom IS NULL
        OR @GasDayTo IS NULL
        OR @GasDayTo < @GasDayFrom
        OR DATEDIFF(DAY, @GasDayFrom, @GasDayTo) + 1 > 366
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 1
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1)
        BEGIN
            THROW 51600, N'arm.usp_Apply_ActualValue: invalid parameters (token, Endpoint storage/supplydemand, GasDayFrom <= GasDayTo within 366 days, ExpectedRows >= 1 and 0 <= MaxDeleteFraction <= 1 are required).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @Days = DATEDIFF(DAY, @GasDayFrom, @GasDayTo) + 1;
    SET @Scope = CONCAT(@Endpoint, N' actuals ', CONVERT(CHAR(10), @GasDayFrom, 23), N'..', CONVERT(CHAR(10), @GasDayTo, 23));

    SELECT @Rows = COUNT(*)
        FROM arm.PgeRow
        WHERE Endpoint = @Endpoint;

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'PGE.arm.ActualValue.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_ActualValue: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Preconditions ------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.ActualValue_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ActualValue: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (@Staged <> @Days * @Rows
        OR EXISTS (
                SELECT 1
                    FROM arm.ActualValue_Stage AS s
                        LEFT JOIN arm.PgeRow AS r
                            ON  r.Endpoint = s.Endpoint
                            AND r.RowOrdinal = s.RowOrdinal
                    WHERE s.LoadToken = @LoadToken
                      AND (   s.Endpoint <> @Endpoint
                           OR s.GasDay < @GasDayFrom
                           OR s.GasDay > @GasDayTo
                           OR r.RowOrdinal IS NULL
                           OR (s.Value IS NULL AND (s.RawToken <> 'N/A' OR r.AllowsNA = 0))
                           OR (s.Value IS NOT NULL AND s.RawToken = 'N/A'))
            ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ActualValue: the read is not exactly ', @Days, N' day(s) x ', @Rows,
                              N' rows inside the scope, holds an unknown row, or N/A where the row does not allow it (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Shrink guard ---------------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.ActualValue AS t
        WHERE t.Endpoint = @Endpoint
          AND t.GasDay BETWEEN @GasDayFrom AND @GasDayTo
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.ActualValue AS t
        WHERE t.Endpoint = @Endpoint
          AND t.GasDay BETWEEN @GasDayFrom AND @GasDayTo
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.ActualValue_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.Endpoint = t.Endpoint
                      AND s.GasDay = t.GasDay
                      AND s.RowOrdinal = t.RowOrdinal
              );

    IF (@ShrinkExempt = 0 AND CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live)
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.ActualValue', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_ActualValue: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    -- 3a. Tombstone -------------------------------------------------------------------------
    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.ActualValue AS t
        WHERE t.Endpoint = @Endpoint
          AND t.GasDay BETWEEN @GasDayFrom AND @GasDayTo
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.ActualValue_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.Endpoint = t.Endpoint
                      AND s.GasDay = t.GasDay
                      AND s.RowOrdinal = t.RowOrdinal
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 3b. Update / revive -------------------------------------------------------------------
    UPDATE t
        SET t.Value = s.Value,
            t.RawToken = s.RawToken,
            t.IsPlaceholder = s.IsPlaceholder,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.ActualValue AS t
            JOIN arm.ActualValue_Stage AS s
                ON  s.Endpoint = t.Endpoint
                AND s.GasDay = t.GasDay
                AND s.RowOrdinal = t.RowOrdinal
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.Value, s.RawToken COLLATE Latin1_General_BIN2, s.IsPlaceholder
                    EXCEPT
                    SELECT t.Value, t.RawToken, t.IsPlaceholder
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 3c. Insert ------------------------------------------------------------------------------
    INSERT INTO arm.ActualValue (Endpoint, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder, IsDeleted, ModifiedAtUtc, CreatedAtUtc)
        SELECT s.Endpoint, s.GasDay, s.RowOrdinal, s.Value, s.RawToken, s.IsPlaceholder, 0, @Now, @Now
            FROM arm.ActualValue_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.ActualValue AS t
                        WHERE t.Endpoint = s.Endpoint
                          AND t.GasDay = s.GasDay
                          AND t.RowOrdinal = s.RowOrdinal
                  );

    SET @Inserted = @@ROWCOUNT;

    -- 4. Finish ------------------------------------------------------------------------------
    DELETE FROM arm.ActualValue_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_ActualValueStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.ActualValue_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- Forecasts
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_ForecastValue
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.ForecastValue_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_ForecastValue: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.ForecastValue_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.ForecastValue_Stage (LoadToken, Endpoint, IssueDate, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder)
        SELECT @LoadToken, r.Endpoint, r.IssueDate, r.GasDay, r.RowOrdinal, r.Value, r.RawToken, r.IsPlaceholder
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_ForecastValue - one transaction, XACT_ABORT ON, the P1 applock (§7.4).
-- Scope: one @Endpoint x issue day @IssueDate, read at @SeenAt (Central), returning gas days up
-- to @Horizon; @ContentHash = SHA-256 over (GasDay, RowOrdinal, Value) of the published values,
-- placeholder zeros included (§7.3). @PlanNum / @PlanTimestamp* = the JSON posting identity
-- (NULL in archive mode; PG12). @ValueSource 'A' archive or 'J' JSON.
--   1. Assert (51601/51602): staged rows = @ExpectedRows = 4 x the endpoint's rows; every row
--      of @Endpoint and @IssueDate; gas days exactly @IssueDate .. @IssueDate + 3, each with
--      every seed row.
--   2. 51605 if @SeenAt precedes the issue day's latest LastSeenAt.
--   3. No version, or the latest version's hash differs -> insert VersionSeq = latest + 1 with
--      its values, stamped. Otherwise move LastSeenAt / SeenCount, and the plan identity only if
--      it moved (never overwritten with NULL) - without stamping ModifiedAtUtc.
--   4. Return Inserted (values of a new version, else 0), Updated (1 only when the plan identity
--      moved on an existing version), Tombstoned 0.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_ForecastValue
    @LoadToken         UNIQUEIDENTIFIER,
    @Endpoint          VARCHAR(12),
    @IssueDate         DATE,
    @SeenAt            DATETIMEOFFSET(0),
    @Horizon           DATE,
    @ContentHash       BINARY(32),
    @PlanNum           VARCHAR(4)        = NULL,
    @PlanTimestamp     DATETIMEOFFSET(0) = NULL,
    @PlanTimestampText VARCHAR(32)       = NULL,
    @ValueSource       CHAR(1)           = 'A',
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6)      = 0,   -- accepted for the P1 contract, ignored
    @ShrinkExempt      BIT               = 0    -- accepted for the P1 contract, ignored
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3)      = SYSUTCDATETIME(),
            @Rows       INT,
            @Staged     INT,
            @LatestSeq  SMALLINT,
            @LatestHash BINARY(32),
            @LatestSeen DATETIMEOFFSET(0),
            @Inserted   INT               = 0,
            @Updated    INT               = 0,
            @Lock       INT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @Endpoint IS NULL
        OR @Endpoint NOT IN ('storage', 'supplydemand')
        OR @IssueDate IS NULL
        OR @SeenAt IS NULL
        OR @Horizon IS NULL
        OR @Horizon < DATEADD(DAY, 3, @IssueDate)
        OR @ContentHash IS NULL
        OR @ValueSource IS NULL
        OR @ValueSource NOT IN ('A', 'J')
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 1)
        BEGIN
            THROW 51600, N'arm.usp_Apply_ForecastValue: invalid parameters (token, Endpoint storage/supplydemand, IssueDate, SeenAt, Horizon >= IssueDate + 3, ContentHash, ValueSource A/J and ExpectedRows >= 1 are required).', 1;
        END

    SET @Scope = CONCAT(@Endpoint, N' forecast issue ', CONVERT(CHAR(10), @IssueDate, 23), N' seen ', CONVERT(NVARCHAR(30), @SeenAt, 126));

    SELECT @Rows = COUNT(*)
        FROM arm.PgeRow
        WHERE Endpoint = @Endpoint;

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'PGE.arm.ForecastValue.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_ForecastValue: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Preconditions ------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.ForecastValue_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ForecastValue: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (@Staged <> 4 * @Rows
        OR EXISTS (
                SELECT 1
                    FROM arm.ForecastValue_Stage AS s
                        LEFT JOIN arm.PgeRow AS r
                            ON  r.Endpoint = s.Endpoint
                            AND r.RowOrdinal = s.RowOrdinal
                    WHERE s.LoadToken = @LoadToken
                      AND (   s.Endpoint <> @Endpoint
                           OR s.IssueDate <> @IssueDate
                           OR s.GasDay < @IssueDate
                           OR s.GasDay > DATEADD(DAY, 3, @IssueDate)
                           OR r.RowOrdinal IS NULL
                           OR (s.Value IS NULL AND (s.RawToken <> 'N/A' OR r.AllowsNA = 0))
                           OR (s.Value IS NOT NULL AND s.RawToken = 'N/A'))
            ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ForecastValue: the read is not exactly 4 gas days (issue day .. +3) x ', @Rows,
                              N' rows of this endpoint and issue day, or holds N/A where the row does not allow it (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Older read -----------------------------------------------------------------------
    SELECT TOP (1) @LatestSeq = v.VersionSeq,
                   @LatestHash = v.ContentHash
        FROM arm.ForecastVersion AS v WITH (UPDLOCK, HOLDLOCK)
        WHERE v.Endpoint = @Endpoint
          AND v.IssueDate = @IssueDate
        ORDER BY v.VersionSeq DESC;

    SELECT @LatestSeen = MAX(v.LastSeenAt)
        FROM arm.ForecastVersion AS v
        WHERE v.Endpoint = @Endpoint
          AND v.IssueDate = @IssueDate;

    IF (@LatestSeen IS NOT NULL AND @SeenAt < @LatestSeen)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ForecastValue: OLDER READ - issue day ', CONVERT(CHAR(10), @IssueDate, 23), N' was last seen at ',
                              CONVERT(NVARCHAR(30), @LatestSeen, 126), N', after this read (', @Scope, N'). Nothing changed.');
            THROW 51605, @Msg, 1;
        END

    -- 3. New version, or seen again ---------------------------------------------------------
    IF (@LatestSeq IS NULL OR @LatestHash <> @ContentHash)
        BEGIN
            SET @LatestSeq = ISNULL(@LatestSeq, 0) + 1;

            INSERT INTO arm.ForecastVersion
            (
                Endpoint, IssueDate, VersionSeq, ContentHash, FirstSeenAt, LastSeenAt, SeenCount, Horizon, ValueSource,
                PlanNum, PlanTimestamp, PlanTimestampText, ModifiedAtUtc, CreatedAtUtc
            )
                VALUES (@Endpoint, @IssueDate, @LatestSeq, @ContentHash, @SeenAt, @SeenAt, 1, @Horizon, @ValueSource,
                        @PlanNum, @PlanTimestamp, @PlanTimestampText, @Now, @Now);

            INSERT INTO arm.ForecastValue
            (
                Endpoint, IssueDate, VersionSeq, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder, ModifiedAtUtc, CreatedAtUtc
            )
                SELECT s.Endpoint, s.IssueDate, @LatestSeq, s.GasDay, s.RowOrdinal, s.Value, s.RawToken, s.IsPlaceholder, @Now, @Now
                    FROM arm.ForecastValue_Stage AS s
                    WHERE s.LoadToken = @LoadToken;

            SET @Inserted = @@ROWCOUNT;
        END
    ELSE
        BEGIN
            SELECT @Updated = CASE
                                  WHEN EXISTS (
                                           SELECT ISNULL(@PlanNum, v.PlanNum) COLLATE Latin1_General_BIN2,
                                                  ISNULL(@PlanTimestamp, v.PlanTimestamp),
                                                  ISNULL(@PlanTimestampText, v.PlanTimestampText) COLLATE Latin1_General_BIN2
                                           EXCEPT
                                           SELECT v.PlanNum, v.PlanTimestamp, v.PlanTimestampText
                                       ) THEN 1
                                  ELSE 0
                              END
                FROM arm.ForecastVersion AS v
                WHERE v.Endpoint = @Endpoint
                  AND v.IssueDate = @IssueDate
                  AND v.VersionSeq = @LatestSeq;

            UPDATE v
                SET v.LastSeenAt = CASE WHEN @SeenAt > v.LastSeenAt THEN @SeenAt ELSE v.LastSeenAt END,
                    v.SeenCount = v.SeenCount + 1,
                    v.PlanNum = ISNULL(@PlanNum, v.PlanNum),
                    v.PlanTimestamp = ISNULL(@PlanTimestamp, v.PlanTimestamp),
                    v.PlanTimestampText = ISNULL(@PlanTimestampText, v.PlanTimestampText)
                FROM arm.ForecastVersion AS v
                WHERE v.Endpoint = @Endpoint
                  AND v.IssueDate = @IssueDate
                  AND v.VersionSeq = @LatestSeq;
        END

    -- 4. Finish ------------------------------------------------------------------------------
    DELETE FROM arm.ForecastValue_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, 0 AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_ForecastValueStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.ForecastValue_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- R4: Mako-shaped views (§8.3). The only place arm -> Mako rules live: Mako.DLP.merge_pge and
-- arm.usp_CompareArmToMako (004) both read them. Mako NAMES only; placeholders, N/A, tombstones
-- and rows without a seed mapping produce no row (§5.4, §9.4). OperationValue is FLOAT.
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- Mako sources 7 ("PG&E Storage Activity Actual") and 9 ("PG&E Supply & Demand Actual"),
-- ADOPTED: one vintage per gas day. ReportDate = CategoryDate = GasDay, Category 'Actual',
-- ScopeStamp = the (endpoint, gas day)'s greatest ModifiedAtUtc over ALL its rows (a placeholder
-- filled in, or a tombstone, moves it), VintageAt = that stamp in Central.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER VIEW arm.vw_Mako_Actual
AS
SELECT CAST(CASE a.Endpoint
                WHEN 'storage' THEN 'PG&E Storage Activity Actual'
                ELSE 'PG&E Supply & Demand Actual'
            END AS VARCHAR(150)) AS SourceName,
       a.Endpoint,
       a.GasDay AS ReportDate,
       CAST(NULL AS TINYINT) AS ReportHour,
       CONVERT(DATETIMEOFFSET(0), TODATETIMEOFFSET(d.DayStamp, 0) AT TIME ZONE 'Central Standard Time') AS VintageAt,
       r.MakoGroup AS GroupName,
       CAST('Actual' AS VARCHAR(150)) AS CategoryName,
       r.MakoOperation AS OperationName,
       a.GasDay AS CategoryDate,
       CAST(a.Value AS FLOAT) AS OperationValue,
       d.DayStamp AS ScopeStamp
    FROM arm.ActualValue AS a
        JOIN arm.PgeRow AS r
            ON  r.Endpoint = a.Endpoint
            AND r.RowOrdinal = a.RowOrdinal
        CROSS APPLY (
            SELECT MAX(x.ModifiedAtUtc) AS DayStamp
                FROM arm.ActualValue AS x
                WHERE x.Endpoint = a.Endpoint
                  AND x.GasDay = a.GasDay
        ) AS d
    WHERE a.IsDeleted = 0
      AND a.IsPlaceholder = 0
      AND a.Value IS NOT NULL
      AND r.MakoGroup IS NOT NULL
      AND r.MakoOperation IS NOT NULL;
GO

-- -------------------------------------------------------------------------------------
-- Mako sources 6 ("PG&E Storage Activity Forecast") and 8 ("PG&E Supply & Demand Forecast"),
-- LIVE-ONLY: per (endpoint, issue day) its LATEST version's non-NULL, NON-PLACEHOLDER cells (no
-- forecast Imbalance row; Working / Total only where the plan is non-zero, PG5). ReportDate =
-- IssueDate, CategoryDate = GasDay, Category 'Forecast' (also for day D, as the legacy),
-- VintageAt = FirstSeenAt, ScopeStamp = that version's ModifiedAtUtc.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER VIEW arm.vw_Mako_Forecast
AS
SELECT CAST(CASE v.Endpoint
                WHEN 'storage' THEN 'PG&E Storage Activity Forecast'
                ELSE 'PG&E Supply & Demand Forecast'
            END AS VARCHAR(150)) AS SourceName,
       v.Endpoint,
       v.IssueDate AS ReportDate,
       CAST(NULL AS TINYINT) AS ReportHour,
       v.FirstSeenAt AS VintageAt,
       r.MakoGroup AS GroupName,
       CAST('Forecast' AS VARCHAR(150)) AS CategoryName,
       r.MakoOperation AS OperationName,
       f.GasDay AS CategoryDate,
       CAST(f.Value AS FLOAT) AS OperationValue,
       v.ModifiedAtUtc AS ScopeStamp,
       v.VersionSeq
    FROM arm.ForecastVersion AS v
        JOIN arm.ForecastValue AS f
            ON  f.Endpoint = v.Endpoint
            AND f.IssueDate = v.IssueDate
            AND f.VersionSeq = v.VersionSeq
        JOIN arm.PgeRow AS r
            ON  r.Endpoint = f.Endpoint
            AND r.RowOrdinal = f.RowOrdinal
    WHERE f.IsPlaceholder = 0
      AND f.Value IS NOT NULL
      AND r.MakoGroup IS NOT NULL
      AND r.MakoOperation IS NOT NULL
      AND v.VersionSeq = (
            SELECT MAX(l.VersionSeq)
                FROM arm.ForecastVersion AS l
                WHERE l.Endpoint = v.Endpoint
                  AND l.IssueDate = v.IssueDate
          );
GO

-- =====================================================================================
-- arm.usp_ValidateLoad - bounded post-run checks (§8.4). OBSERVATIONAL: never fails a run; every
-- check reads a bounded window. T = the Pacific date ("vendor today"), passed by the loader.
--   1. every gas day in [T-10, T-2] holds the endpoint's live rows (16 storage, 31 S&D);
--   2. placeholders on actual gas days older than T-5 (storage) / T-3 (S&D), within 120 days;
--   3. after 12:00 CT, issue day T has >= 1 forecast version per endpoint ("no plan captured");
--   4. INFO over the last 30 days: S&D Ending(D) = Beginning(D+1); storage Total = Working + Base;
--   5. stale stage tokens and shrink-guard trips.
-- Returns (Severity, Check, Detail). Give the caller a generous timeout (120 s).
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateLoad
    @Today                    DATE = NULL,   -- Pacific "vendor today"; NULL = now
    @CheckFromDays            INT  = 10,
    @CheckToDays              INT  = 2,
    @StoragePlaceholderDays   INT  = 5,
    @SupplyPlaceholderDays    INT  = 3,
    @PlaceholderLookbackDays  INT  = 120,
    @ForecastDeadlineHourCt   INT  = 12,
    @InvariantDays            INT  = 30,
    @StaleStageHours          INT  = 24,
    @MaxExamples              INT  = 10
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @NowCentral  DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
            @Count       INT,
            @Examples    NVARCHAR(400),
            @StaleBefore DATETIME2(3);

    IF (@Today IS NULL)
        BEGIN
            SET @Today = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pacific Standard Time' AS DATE);
        END

    IF (@CheckFromDays IS NULL OR @CheckFromDays NOT BETWEEN 1 AND 120)
        BEGIN
            SET @CheckFromDays = 10;
        END

    IF (@CheckToDays IS NULL OR @CheckToDays NOT BETWEEN 0 AND @CheckFromDays)
        BEGIN
            SET @CheckToDays = 2;
        END

    IF (@PlaceholderLookbackDays IS NULL OR @PlaceholderLookbackDays NOT BETWEEN 1 AND 400)
        BEGIN
            SET @PlaceholderLookbackDays = 120;
        END

    IF (@InvariantDays IS NULL OR @InvariantDays NOT BETWEEN 1 AND 120)
        BEGIN
            SET @InvariantDays = 30;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    IF (@MaxExamples IS NULL OR @MaxExamples < 1)
        BEGIN
            SET @MaxExamples = 10;
        END

    SET @StoragePlaceholderDays = ISNULL(@StoragePlaceholderDays, 5);
    SET @SupplyPlaceholderDays = ISNULL(@SupplyPlaceholderDays, 3);
    SET @ForecastDeadlineHourCt = ISNULL(@ForecastDeadlineHourCt, 12);
    SET @StaleBefore = DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME());

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    DECLARE @Bad TABLE (Endpoint VARCHAR(12) NOT NULL, D DATE NOT NULL, N INT NOT NULL, PRIMARY KEY (Endpoint, D));

    -- ---- 1. complete actual days ---------------------------------------------------------
    INSERT INTO @Bad (Endpoint, D, N)
        SELECT e.Endpoint, d.D, ISNULL(c.N, 0)
            FROM (
                SELECT r.Endpoint, COUNT(*) AS Rows
                    FROM arm.PgeRow AS r
                    GROUP BY r.Endpoint
            ) AS e
                CROSS JOIN (
                    SELECT TOP (@CheckFromDays - @CheckToDays + 1)
                           DATEADD(DAY, -(@CheckToDays + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1), @Today) AS D
                        FROM sys.all_objects
                ) AS d
                LEFT JOIN (
                    SELECT a.Endpoint, a.GasDay, COUNT(*) AS N
                        FROM arm.ActualValue AS a
                        WHERE a.GasDay BETWEEN DATEADD(DAY, -@CheckFromDays, @Today) AND DATEADD(DAY, -@CheckToDays, @Today)
                          AND a.IsDeleted = 0
                        GROUP BY a.Endpoint, a.GasDay
                ) AS c
                    ON  c.Endpoint = e.Endpoint
                    AND c.GasDay = d.D
            WHERE ISNULL(c.N, 0) <> e.Rows;

    SELECT @Count = COUNT(*)
        FROM @Bad;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONCAT(x.Endpoint, N' ', CONVERT(NVARCHAR(10), x.D, 23), N'=', x.N), N', ') WITHIN GROUP (ORDER BY x.D)
                FROM (
                    SELECT TOP (@MaxExamples) b.Endpoint, b.D, b.N
                        FROM @Bad AS b
                        ORDER BY b.D DESC
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'ActualDayIncomplete',
                        LEFT(CONCAT(@Count, N' (endpoint, gas day) in [T-', @CheckFromDays, N', T-', @CheckToDays,
                                    N'] without the full live row set (16 / 31): ', @Examples), 400));
        END

    DELETE FROM @Bad;

    -- ---- 2. old placeholders ---------------------------------------------------------------
    INSERT INTO @Bad (Endpoint, D, N)
        SELECT a.Endpoint, a.GasDay, COUNT(*)
            FROM arm.ActualValue AS a
            WHERE a.IsPlaceholder = 1
              AND a.IsDeleted = 0
              AND a.GasDay >= DATEADD(DAY, -@PlaceholderLookbackDays, @Today)
              AND a.GasDay < DATEADD(DAY, -CASE WHEN a.Endpoint = 'storage' THEN @StoragePlaceholderDays ELSE @SupplyPlaceholderDays END, @Today)
            GROUP BY a.Endpoint, a.GasDay;

    SELECT @Count = COUNT(*)
        FROM @Bad;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONCAT(x.Endpoint, N' ', CONVERT(NVARCHAR(10), x.D, 23), N'=', x.N), N', ') WITHIN GROUP (ORDER BY x.D)
                FROM (
                    SELECT TOP (@MaxExamples) b.Endpoint, b.D, b.N
                        FROM @Bad AS b
                        ORDER BY b.D DESC
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'ActualPlaceholderOld',
                        LEFT(CONCAT(@Count, N' (endpoint, gas day) still hold placeholders past T-', @StoragePlaceholderDays, N' (storage) / T-',
                                    @SupplyPlaceholderDays, N' (S&D); the vendor never filled them (cells): ', @Examples), 400));
        END

    DELETE FROM @Bad;

    -- ---- 3. today's plan ---------------------------------------------------------------------
    IF (DATEPART(HOUR, @NowCentral) >= @ForecastDeadlineHourCt
        AND @Today = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pacific Standard Time' AS DATE))
        BEGIN
            INSERT INTO @Findings (Severity, Check_, Detail)
                SELECT 'WARN', 'ForecastNoPlanToday',
                       CONCAT(N'No ', e.Endpoint, N' forecast version for issue day ', CONVERT(CHAR(10), @Today, 23), N' after ',
                              @ForecastDeadlineHourCt, N':00 CT; a day with no plan captured is lost for good.')
                    FROM (
                        VALUES ('storage'), ('supplydemand')
                    ) AS e (Endpoint)
                    WHERE NOT EXISTS (
                            SELECT 1
                                FROM arm.ForecastVersion AS v
                                WHERE v.Endpoint = e.Endpoint
                                  AND v.IssueDate = @Today
                          );
        END

    -- ---- 4. arithmetic invariants (information) --------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'SupplyEndingBeginning',
               LEFT(CONCAT(COUNT(*), N' S&D day(s) in the last ', @InvariantDays, N' where Ending(D) <> Beginning(D+1): ',
                           STRING_AGG(CONVERT(NVARCHAR(10), e.GasDay, 23), N', ')), 400)
            FROM arm.ActualValue AS e
                JOIN arm.ActualValue AS b
                    ON  b.Endpoint = 'supplydemand'
                    AND b.RowOrdinal = 1
                    AND b.GasDay = DATEADD(DAY, 1, e.GasDay)
                    AND b.IsDeleted = 0
                    AND b.IsPlaceholder = 0
            WHERE e.Endpoint = 'supplydemand'
              AND e.RowOrdinal = 2
              AND e.IsDeleted = 0
              AND e.IsPlaceholder = 0
              AND e.GasDay >= DATEADD(DAY, -@InvariantDays, @Today)
              AND e.Value <> b.Value
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'StorageTotalWorkingBase',
               LEFT(CONCAT(COUNT(*), N' storage day(s) in the last ', @InvariantDays, N' where Total <> Working + Base: ',
                           STRING_AGG(CONVERT(NVARCHAR(10), t.GasDay, 23), N', ')), 400)
            FROM arm.ActualValue AS t
                JOIN arm.ActualValue AS w
                    ON  w.Endpoint = 'storage'
                    AND w.GasDay = t.GasDay
                    AND w.RowOrdinal = 14
                    AND w.IsDeleted = 0
                    AND w.IsPlaceholder = 0
                JOIN arm.ActualValue AS b
                    ON  b.Endpoint = 'storage'
                    AND b.GasDay = t.GasDay
                    AND b.RowOrdinal = 15
                    AND b.IsDeleted = 0
            WHERE t.Endpoint = 'storage'
              AND t.RowOrdinal = 16
              AND t.IsDeleted = 0
              AND t.IsPlaceholder = 0
              AND t.GasDay >= DATEADD(DAY, -@InvariantDays, @Today)
              AND t.Value <> w.Value + b.Value
            HAVING COUNT(*) > 0;

    -- ---- 5. stage tokens and guard trips ------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(COUNT(DISTINCT s.LoadToken), N' token(s) in arm.ActualValue_Stage staged before ',
                      CONVERT(CHAR(19), @StaleBefore, 120), N' UTC were never applied or discarded')
            FROM arm.ActualValue_Stage AS s
            WHERE s.StagedAt < @StaleBefore
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold AS h
                        WHERE h.LoadToken = s.LoadToken
                          AND h.HeldAtUtc >= @StaleBefore
                  )
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(COUNT(DISTINCT s.LoadToken), N' token(s) in arm.ForecastValue_Stage staged before ',
                      CONVERT(CHAR(19), @StaleBefore, 120), N' UTC were never applied or discarded')
            FROM arm.ForecastValue_Stage AS s
            WHERE s.StagedAt < @StaleBefore
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'ShrinkGuardTrip',
               LEFT(CONCAT(h.TableName, N' ', h.Scope, N': S=', h.LiveRows, N' N=', h.StagedRows, N' Del=', h.DeleteRows,
                           N' (max ', h.MaxDeleteFraction, N' x S); token ', CONVERT(NVARCHAR(36), h.LoadToken),
                           N' held ', CONVERT(CHAR(19), h.HeldAtUtc, 120), N' UTC'), 400)
            FROM arm.StageHold AS h
            WHERE h.HeldAtUtc >= @StaleBefore;

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity, f.Check_;
END
GO

-- =====================================================================================
-- arm.usp_ValidateIntegrity - FULL-HISTORY checks, on demand only. Gas-day gaps per endpoint
-- from @HistoryStart (2015-01-01, S4) to T-2, the placeholder census (per endpoint, row and
-- year: the §13 item 4 census), and forecast versions per issue day.
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateIntegrity
    @Today        DATE = NULL,          -- Pacific "vendor today"; NULL = now
    @HistoryStart DATE = '2015-01-01',
    @MaxExamples  INT  = 20
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @To       DATE,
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

    SET @HistoryStart = ISNULL(@HistoryStart, '2015-01-01');
    SET @To = DATEADD(DAY, -2, @Today);

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    DECLARE @Bad TABLE (Endpoint VARCHAR(12) NOT NULL, D DATE NOT NULL, PRIMARY KEY (Endpoint, D));

    IF (@HistoryStart <= @To)
        BEGIN
            INSERT INTO @Bad (Endpoint, D)
                SELECT e.Endpoint, d.D
                    FROM (
                        VALUES ('storage'), ('supplydemand')
                    ) AS e (Endpoint)
                        CROSS JOIN (
                            SELECT TOP (DATEDIFF(DAY, @HistoryStart, @To) + 1)
                                   DATEADD(DAY, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1, @HistoryStart) AS D
                                FROM sys.all_objects AS a
                                    CROSS JOIN sys.all_objects AS b
                        ) AS d
                    WHERE NOT EXISTS (
                            SELECT 1
                                FROM arm.ActualValue AS v
                                WHERE v.Endpoint = e.Endpoint
                                  AND v.GasDay = d.D
                                  AND v.IsDeleted = 0
                          );

            SELECT @Count = COUNT(*)
                FROM @Bad;

            IF (@Count > 0)
                BEGIN
                    SELECT @Examples = STRING_AGG(CONCAT(x.Endpoint, N' ', CONVERT(NVARCHAR(10), x.D, 23)), N', ') WITHIN GROUP (ORDER BY x.D)
                        FROM (
                            SELECT TOP (@MaxExamples) b.Endpoint, b.D
                                FROM @Bad AS b
                                ORDER BY b.D
                        ) AS x;

                    INSERT INTO @Findings (Severity, Check_, Detail)
                        VALUES ('WARN', 'ActualGasDayGap',
                                LEFT(CONCAT(@Count, N' (endpoint, gas day) between ', CONVERT(CHAR(10), @HistoryStart, 23), N' and ',
                                            CONVERT(CHAR(10), @To, 23), N' have no live actual rows: ', @Examples), 400));
                END
        END

    -- Placeholder census: per endpoint, row and year (the full-history zero census, §13 item 4).
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'PlaceholderCensus',
               CONCAT(a.Endpoint, N' row ', a.RowOrdinal, N' (', r.Label, N') ', YEAR(a.GasDay), N': ', COUNT(*), N' placeholder cell(s)')
            FROM arm.ActualValue AS a
                JOIN arm.PgeRow AS r
                    ON  r.Endpoint = a.Endpoint
                    AND r.RowOrdinal = a.RowOrdinal
            WHERE a.IsPlaceholder = 1
              AND a.IsDeleted = 0
            GROUP BY a.Endpoint, a.RowOrdinal, r.Label, YEAR(a.GasDay);

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'ForecastVersionSummary',
               CONCAT(p.Endpoint, N': ', COUNT(*), N' issue day(s) ', CONVERT(CHAR(10), MIN(p.IssueDate), 23), N'..', CONVERT(CHAR(10), MAX(p.IssueDate), 23),
                      N'; versions per issue day min ', MIN(p.Versions), N', avg ', CAST(AVG(CAST(p.Versions AS DECIMAL(9,2))) AS DECIMAL(9,2)),
                      N', max ', MAX(p.Versions))
            FROM (
                SELECT v.Endpoint, v.IssueDate, COUNT(*) AS Versions
                    FROM arm.ForecastVersion AS v
                    GROUP BY v.Endpoint, v.IssueDate
            ) AS p
            GROUP BY p.Endpoint;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'Tombstones',
               CONCAT(N'arm.ActualValue: ', COUNT(*), N' tombstoned row(s)')
            FROM arm.ActualValue AS a
            WHERE a.IsDeleted = 1;

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity, f.Check_;
END
GO

-- =====================================================================================
-- arm.usp_RestampForMako - OWNER-RUN after a rollback (§9.7), a write to PGE. Re-stamps every
-- actual row of gas days [@From, @To] so the next Mako.DLP.merge_pge re-sends those days over what
-- the legacy rewrote during the rollback (sources 7 and 9). Forecasts need nothing: they resume
-- above the moved legacy floor by themselves. Returns the count.
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_RestampForMako
    @From DATE,
    @To   DATE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now  DATETIME2(3) = SYSUTCDATETIME(),
            @Rows INT;

    IF (@From IS NULL OR @To IS NULL OR @To < @From)
        BEGIN
            THROW 51600, N'arm.usp_RestampForMako: @From <= @To are required.', 1;
        END

    UPDATE a
        SET a.ModifiedAtUtc = @Now
        FROM arm.ActualValue AS a
        WHERE a.GasDay BETWEEN @From AND @To;

    SET @Rows = @@ROWCOUNT;

    SELECT @Rows AS RowsRestamped, @Now AS StampUtc;
END
GO
