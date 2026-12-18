USE [Eurostat];
GO

-- =====================================================================================
-- Eurostat 003 - stored procedures
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database Eurostat.
-- WHAT IT CHANGES  CREATE OR ALTER of (all in [arm]), for <ds> in nrg_cb_gasm, nrg_ti_gasm,
--                  nrg_te_gasm, nrg_cb_pem, nrg_chdd_m:
--                    usp_Stage_<ds>          stage one batch of cells under a LoadToken (P1)
--                    usp_Apply_<ds>          make the table equal to the staged release (§7.4),
--                                            with the withdrawal guard (§7.5)
--                    usp_Discard_<ds>Stage   drop a token's stage rows
--                    usp_ValidateLoad        bounded post-run checks (§8.3)
--                    usp_ValidateIntegrity   full checks, on demand only
-- ORDER (§10)      Step 2, after 001 and 002.
-- RE-RUNNABLE      CREATE OR ALTER throughout; permissions are kept.
-- REVERT           Re-run the previous version of this file, or 999 to drop everything.
--
-- The shared Core StagedScopeWriter drives these procs exactly as it drives Gaslytics':
--   Stage  @LoadToken, @Records <TVP> READONLY, @StaleStageHours -> one row: StagedRows INT
--   Apply  bound BY NAME. The writer always sends @LoadToken, @ExpectedRows (= rows it staged),
--          @MaxDeleteFraction DECIMAL(9,6) and @ShrinkExempt BIT; everything else is a scope
--          parameter the module passes (see the apply's header below).
--          -> one row: Inserted, Updated, Tombstoned, Revived, Relabelled, TombstonedCell,
--             TombstonedPeriod, TombstonedCode, LabelTouchedRows. The writer reads the first
--             three; Updated INCLUDES Revived, so Inserted + Updated + Tombstoned is exactly
--             the change count (§7.2 step 8). Only CHANGES are counted: a re-read reports 0.
--   Discard @LoadToken -> one row: DiscardedRows INT
--
-- Error numbers (CODER: the writer maps 51600-51604 itself; 51605 is Eurostat's own):
--   51600  invalid parameter, or nothing staged for an empty table   -> fail, DISCARD stage
--   51601  staged rows <> @ExpectedRows, or valued rows <>
--          @ExpectedValues (or the post-apply live count is off)     -> fail, DISCARD stage
--   51602  a staged row is outside the release: a code missing from
--          @Codes for its dimension, or a period outside
--          [@PeriodOldest, @PeriodLatest]                            -> fail, DISCARD stage
--   51603  WITHDRAWAL GUARD tripped (nothing changed)                -> fail, KEEP stage
--                                                                       (arm.StageHold row)
--   51604  the apply lock was not granted in 120 s                   -> fail, DISCARD stage
--   51605  the release is OLDER than arm.Dataset's tokens            -> fail, DISCARD stage.
--          Not in the writer's map, so it surfaces as a plain SqlException, which the writer
--          also discards. The C# names AllowOlderReleaseFor in its message (§10 runbook).
--
-- Usage note: the discard of a 2.66M-row ti/te token can outlast the writer's 60 s default
-- DiscardCommandTimeoutSeconds; a timed-out discard is swept after StaleStageHours anyway.
-- =====================================================================================

-- =====================================================================================
-- nrg_cb_gasm   dimensions freq, nrg_bal, siec, unit, geo (+ time)
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.usp_Stage_nrg_cb_gasm - insert one batch (<= StageBatchRows, 50,000) under @LoadToken.
-- Sweeps stage rows older than @StaleStageHours first (tokens a crashed run never applied or
-- discarded, and withdrawal-guard tokens kept for diagnosis).
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Stage_nrg_cb_gasm
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.nrg_cb_gasm_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_nrg_cb_gasm: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.nrg_cb_gasm_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.nrg_cb_gasm_Stage (LoadToken, Freq, NrgBal, Siec, Unit, Geo, Period, ObsValue, ObsFlag, ConfStatus)
        SELECT @LoadToken, r.Freq, r.NrgBal, r.Siec, r.Unit, r.Geo, r.Period, r.ObsValue, r.ObsFlag, r.ConfStatus
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_nrg_cb_gasm - one transaction, XACT_ABORT ON (design §7.4). The scope is the
-- WHOLE table: after it commits, the live rows are exactly the staged release.
--
-- Parameters (all bound by name; the module passes everything except the writer's four):
--   @LoadToken, @ExpectedRows        from the writer (@ExpectedRows = rows it staged)
--   @ExpectedValues                  staged rows with a value = the payload's OBS_COUNT
--   @UpdateData, @UpdateStructure    the release token as instants (any offset; stored in
--                                    Central). @UpdateStructure NULL = annotation absent
--   @PeriodOldest, @PeriodLatest     the MIN and MAX `time` category of the payload, as the
--                                    first day of the month
--   @DsdVersion, @TitleEn            extension.datastructure.version, the dataset label
--   @Codes                           every non-time code of the payload with its EN label and
--                                    category position (DimensionId = the JSON-stat id)
--   @StatusLabels                    extension.status.label (may be empty: chdd has none)
--   @LoadKind                        Release | Audit | Reload
--   @RunId                           the platform run id, recorded in arm.DatasetRelease
--   @MaxDeleteFraction               the CELL cap (writer's shared name, default 0.01);
--   @MaxCellWithdrawFraction         ... or the same cap under the design's name, which wins
--                                    when it is not NULL
--   @MaxStructuralWithdrawFraction   the Period + Code cap (default 0.10)
--   @ShrinkExempt                    must be 0: Eurostat has no exempt scope; caps are raised
--                                    by a config release instead (§7.5)
--   @AllowOlderRelease               1 = accept a token older than arm.Dataset's
--
--   1. Assert: staged rows = @ExpectedRows and valued rows = @ExpectedValues (51601); every
--      staged code is in @Codes for its dimension and every period in the bounds (51602).
--   2. Release order: an older (UpdateData, UpdateStructure) than arm.Dataset's -> 51605.
--      Equal tokens pass (an audit or an epoch reload).
--   3. Withdrawal guard: S = live rows. Each live key not staged is Period (outside the
--      bounds), else Code (one of its codes is missing from @Codes), else Cell. THROW 51603,
--      changing nothing, if nothing is staged while S > 0, Cell > cell cap x S, or
--      Period + Code > structural cap x S. A first load (S = 0) is not guarded.
--   4. Tombstone (values kept, WithdrawnReason set), update + revive (NULL-safe EXCEPT over
--      ObsValue, ObsFlag, ConfStatus; flags compare case-sensitively; a flag-only change IS a
--      change), insert. Identical rows are not touched, so ModifiedAtUtc means "changed".
--   5. Labels: rename -> PreviousLabelEn, LabelChangedAtUtc, AND the label touch: every live
--      row carrying a renamed code is stamped, so the Mako merge carries the rename (P6b).
--      Codes missing from @Codes -> IsCurrent = 0; back -> 1. Status labels the same way,
--      without a touch.
--   6. Upsert arm.Dataset, insert arm.DatasetRelease; 7. delete the token's stage rows.
-- Applies to this table are serialised by a transaction-owned applock.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_nrg_cb_gasm
    @LoadToken                     UNIQUEIDENTIFIER,
    @ExpectedRows                  INT,
    @ExpectedValues                INT,
    @UpdateData                    DATETIMEOFFSET(0),
    @UpdateStructure               DATETIMEOFFSET(0)      = NULL,
    @PeriodOldest                  DATE,
    @PeriodLatest                  DATE,
    @DsdVersion                    VARCHAR(20)            = NULL,
    @TitleEn                       NVARCHAR(400)          = NULL,
    @Codes                         arm.DimensionCode_Type READONLY,
    @StatusLabels                  arm.StatusLabel_Type   READONLY,
    @LoadKind                      VARCHAR(10)            = 'Release',
    @RunId                         UNIQUEIDENTIFIER       = NULL,
    @MaxDeleteFraction             DECIMAL(9,6)           = 0.01,
    @MaxCellWithdrawFraction       DECIMAL(9,6)           = NULL,
    @MaxStructuralWithdrawFraction DECIMAL(9,6)           = 0.10,
    @ShrinkExempt                  BIT                    = 0,
    @AllowOlderRelease             BIT                    = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Dataset        VARCHAR(20)       = 'nrg_cb_gasm',
            @DimensionOrder VARCHAR(200)      = 'freq,nrg_bal,siec,unit,geo,time',
            @Now            DATETIME2(3)      = SYSUTCDATETIME(),
            @UpdateDataCt   DATETIMEOFFSET(0),
            @UpdateStructCt DATETIMEOFFSET(0),
            @CellCap        DECIMAL(9,6),
            @StoredData     DATETIMEOFFSET(0),
            @StoredStruct   DATETIMEOFFSET(0),
            @Staged         INT,
            @StagedValues   INT,
            @Live           INT,
            @LiveAfter      INT,
            @WCell          INT               = 0,
            @WPeriod        INT               = 0,
            @WCode          INT               = 0,
            @Inserted       INT               = 0,
            @Updated        INT               = 0,
            @Revived        INT               = 0,
            @Tombstoned     INT               = 0,
            @Relabelled     INT               = 0,
            @Touched        INT               = 0,
            @Lock           INT,
            @Msg            NVARCHAR(2048);

    DECLARE @Dims TABLE (DimensionId VARCHAR(20) NOT NULL PRIMARY KEY);

    DECLARE @Relabel TABLE
    (
        DimensionId VARCHAR(20) NOT NULL,
        Code        VARCHAR(20) NOT NULL,
        PRIMARY KEY (DimensionId, Code)
    );

    INSERT INTO @Dims (DimensionId)
        VALUES ('freq'), ('nrg_bal'), ('siec'), ('unit'), ('geo');

    SET @CellCap = ISNULL(@MaxCellWithdrawFraction, @MaxDeleteFraction);
    SET @AllowOlderRelease = ISNULL(@AllowOlderRelease, 0);

    IF (@LoadToken IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @ExpectedValues IS NULL
        OR @ExpectedValues < 0
        OR @ExpectedValues > @ExpectedRows
        OR @UpdateData IS NULL
        OR @PeriodOldest IS NULL
        OR @PeriodLatest IS NULL
        OR @PeriodOldest > @PeriodLatest
        OR DATEPART(DAY, @PeriodOldest) <> 1
        OR DATEPART(DAY, @PeriodLatest) <> 1
        OR @LoadKind IS NULL
        OR @LoadKind NOT IN ('Release', 'Audit', 'Reload')
        OR @CellCap IS NULL
        OR @CellCap < 0
        OR @CellCap > 1
        OR @MaxStructuralWithdrawFraction IS NULL
        OR @MaxStructuralWithdrawFraction < 0
        OR @MaxStructuralWithdrawFraction > 1
        OR ISNULL(@ShrinkExempt, 0) <> 0)
        BEGIN
            THROW 51600, N'arm.usp_Apply_nrg_cb_gasm: invalid parameters (token, 0 <= ExpectedValues <= ExpectedRows, UpdateData, and PeriodOldest <= PeriodLatest as first-of-month dates are required; LoadKind Release|Audit|Reload; 0 <= each cap <= 1; ShrinkExempt must be 0). Nothing changed.', 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM @Codes AS c
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Dims AS d
                            WHERE d.DimensionId = c.DimensionId
                    )
        )
        OR EXISTS (
            SELECT 1
                FROM @Dims AS d
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Codes AS c
                            WHERE c.DimensionId = d.DimensionId
                    )
        ))
        BEGIN
            THROW 51600, N'arm.usp_Apply_nrg_cb_gasm: @Codes must hold at least one code for each of freq, nrg_bal, siec, unit, geo and no other dimension (time is not passed). Nothing changed.', 1;
        END

    SET @UpdateDataCt = @UpdateData AT TIME ZONE 'Central Standard Time';
    SET @UpdateStructCt = @UpdateStructure AT TIME ZONE 'Central Standard Time';

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'Eurostat.arm.nrg_cb_gasm.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_nrg_cb_gasm: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Assertions ------------------------------------------------------------------------
    SELECT @Staged = COUNT(*),
           @StagedValues = COUNT(s.ObsValue)
        FROM arm.nrg_cb_gasm_Stage AS s
        WHERE s.LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows OR @StagedValues <> @ExpectedValues)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_cb_gasm: token ', @LoadToken, N' has ', @Staged, N' row(s) / ', @StagedValues,
                              N' value(s) staged but ', @ExpectedRows, N' / ', @ExpectedValues, N' were expected. Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.nrg_cb_gasm_Stage AS s
                    LEFT JOIN @Codes AS c1
                        ON  c1.DimensionId = 'freq'
                        AND c1.Code = s.Freq
                    LEFT JOIN @Codes AS c2
                        ON  c2.DimensionId = 'nrg_bal'
                        AND c2.Code = s.NrgBal
                    LEFT JOIN @Codes AS c3
                        ON  c3.DimensionId = 'siec'
                        AND c3.Code = s.Siec
                    LEFT JOIN @Codes AS c4
                        ON  c4.DimensionId = 'unit'
                        AND c4.Code = s.Unit
                    LEFT JOIN @Codes AS c5
                        ON  c5.DimensionId = 'geo'
                        AND c5.Code = s.Geo
                WHERE s.LoadToken = @LoadToken
                  AND (   s.Period < @PeriodOldest
                       OR s.Period > @PeriodLatest
                       OR c1.Code IS NULL
                       OR c2.Code IS NULL
                       OR c3.Code IS NULL
                       OR c4.Code IS NULL
                       OR c5.Code IS NULL)
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_cb_gasm: a row staged under token ', @LoadToken, N' has a code missing from @Codes or a period outside ',
                              CONVERT(CHAR(7), @PeriodOldest, 23), N'..', CONVERT(CHAR(7), @PeriodLatest, 23), N'. Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Release order -----------------------------------------------------------------------
    SELECT @StoredData = d.UpdateData,
           @StoredStruct = d.UpdateStructure
        FROM arm.Dataset AS d
        WHERE d.DatasetCode = @Dataset;

    IF (@AllowOlderRelease = 0
        AND (   @UpdateData < @StoredData
             OR (@UpdateStructure IS NOT NULL AND @StoredStruct IS NOT NULL AND @UpdateStructure < @StoredStruct)))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_cb_gasm: release data=', CONVERT(NVARCHAR(40), @UpdateDataCt, 126),
                              N' struct=', ISNULL(CONVERT(NVARCHAR(40), @UpdateStructCt, 126), N'none'),
                              N' is OLDER than the loaded release (data=', CONVERT(NVARCHAR(40), @StoredData, 126),
                              N' struct=', ISNULL(CONVERT(NVARCHAR(40), @StoredStruct, 126), N'none'), N'). Nothing changed.');
            THROW 51605, @Msg, 1;
        END

    -- 3. Withdrawal guard (§7.5) -------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.nrg_cb_gasm AS t
        WHERE t.IsDeleted = 0;

    SELECT @WPeriod = ISNULL(SUM(CASE WHEN w.Reason = 'Period' THEN 1 ELSE 0 END), 0),
           @WCode = ISNULL(SUM(CASE WHEN w.Reason = 'Code' THEN 1 ELSE 0 END), 0),
           @WCell = ISNULL(SUM(CASE WHEN w.Reason = 'Cell' THEN 1 ELSE 0 END), 0)
        FROM (
            SELECT CASE
                       WHEN t.Period < @PeriodOldest OR t.Period > @PeriodLatest THEN 'Period'
                       WHEN c1.Code IS NULL OR c2.Code IS NULL OR c3.Code IS NULL OR c4.Code IS NULL OR c5.Code IS NULL THEN 'Code'
                       ELSE 'Cell'
                   END AS Reason
                FROM arm.nrg_cb_gasm AS t
                    LEFT JOIN @Codes AS c1
                        ON  c1.DimensionId = 'freq'
                        AND c1.Code = t.Freq
                    LEFT JOIN @Codes AS c2
                        ON  c2.DimensionId = 'nrg_bal'
                        AND c2.Code = t.NrgBal
                    LEFT JOIN @Codes AS c3
                        ON  c3.DimensionId = 'siec'
                        AND c3.Code = t.Siec
                    LEFT JOIN @Codes AS c4
                        ON  c4.DimensionId = 'unit'
                        AND c4.Code = t.Unit
                    LEFT JOIN @Codes AS c5
                        ON  c5.DimensionId = 'geo'
                        AND c5.Code = t.Geo
                WHERE t.IsDeleted = 0
                  AND NOT EXISTS (
                        SELECT 1
                            FROM arm.nrg_cb_gasm_Stage AS s
                            WHERE s.LoadToken = @LoadToken
                              AND s.Freq = t.Freq
                              AND s.NrgBal = t.NrgBal
                              AND s.Siec = t.Siec
                              AND s.Unit = t.Unit
                              AND s.Geo = t.Geo
                              AND s.Period = t.Period
                      )
        ) AS w;

    IF (@Live > 0
        AND (   @Staged = 0
             OR CAST(@WCell AS DECIMAL(19,6)) > @CellCap * @Live
             OR CAST(@WPeriod + @WCode AS DECIMAL(19,6)) > @MaxStructuralWithdrawFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, DatasetCode, TableName, UpdateData, UpdateStructure, LiveRows, StagedRows,
                                               WithdrawCell, WithdrawPeriod, WithdrawCode, MaxCellWithdrawFraction, MaxStructuralWithdrawFraction)
                        VALUES (@LoadToken, @Dataset, N'arm.nrg_cb_gasm', @UpdateDataCt, @UpdateStructCt, @Live, @Staged,
                                @WCell, @WPeriod, @WCode, @CellCap, @MaxStructuralWithdrawFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_cb_gasm: WITHDRAWAL GUARD: S=', @Live, N' live row(s), ', @Staged, N' staged; the release would tombstone Cell=',
                              @WCell, N' (max ', @CellCap, N' x S), Period=', @WPeriod, N' + Code=', @WCode, N' (max ',
                              @MaxStructuralWithdrawFraction, N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    IF (@Staged = 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51600, N'arm.usp_Apply_nrg_cb_gasm: nothing is staged and the table is empty; a Eurostat release always has cells (§4.2). Nothing changed.', 1;
        END

    -- 4a. Tombstone live keys the release no longer has, by class (values are kept) --------
    UPDATE t
        SET t.IsDeleted = 1,
            t.WithdrawnReason = CASE
                                    WHEN t.Period < @PeriodOldest OR t.Period > @PeriodLatest THEN 'Period'
                                    WHEN c1.Code IS NULL OR c2.Code IS NULL OR c3.Code IS NULL OR c4.Code IS NULL OR c5.Code IS NULL THEN 'Code'
                                    ELSE 'Cell'
                                END,
            t.ReleaseUpdatedAt = @UpdateDataCt,
            t.ModifiedAtUtc = @Now
        FROM arm.nrg_cb_gasm AS t
            LEFT JOIN @Codes AS c1
                ON  c1.DimensionId = 'freq'
                AND c1.Code = t.Freq
            LEFT JOIN @Codes AS c2
                ON  c2.DimensionId = 'nrg_bal'
                AND c2.Code = t.NrgBal
            LEFT JOIN @Codes AS c3
                ON  c3.DimensionId = 'siec'
                AND c3.Code = t.Siec
            LEFT JOIN @Codes AS c4
                ON  c4.DimensionId = 'unit'
                AND c4.Code = t.Unit
            LEFT JOIN @Codes AS c5
                ON  c5.DimensionId = 'geo'
                AND c5.Code = t.Geo
        WHERE t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.nrg_cb_gasm_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.Freq = t.Freq
                      AND s.NrgBal = t.NrgBal
                      AND s.Siec = t.Siec
                      AND s.Unit = t.Unit
                      AND s.Geo = t.Geo
                      AND s.Period = t.Period
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 4b. Update changed rows; revive tombstoned keys the release has again ------------------
    SELECT @Revived = COUNT(*)
        FROM arm.nrg_cb_gasm AS t
            JOIN arm.nrg_cb_gasm_Stage AS s
                ON  s.Freq = t.Freq
                AND s.NrgBal = t.NrgBal
                AND s.Siec = t.Siec
                AND s.Unit = t.Unit
                AND s.Geo = t.Geo
                AND s.Period = t.Period
        WHERE s.LoadToken = @LoadToken
          AND t.IsDeleted = 1;

    UPDATE t
        SET t.ObsValue = s.ObsValue,
            t.ObsFlag = s.ObsFlag,
            t.ConfStatus = s.ConfStatus,
            t.ReleaseUpdatedAt = @UpdateDataCt,
            t.IsDeleted = 0,
            t.WithdrawnReason = NULL,
            t.ModifiedAtUtc = @Now
        FROM arm.nrg_cb_gasm AS t
            JOIN arm.nrg_cb_gasm_Stage AS s
                ON  s.Freq = t.Freq
                AND s.NrgBal = t.NrgBal
                AND s.Siec = t.Siec
                AND s.Unit = t.Unit
                AND s.Geo = t.Geo
                AND s.Period = t.Period
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    -- EXCEPT treats NULL = NULL: a NULL-safe "values differ". BIN2 makes a
                    -- case-only flag change a change.
                    SELECT s.ObsValue, s.ObsFlag COLLATE Latin1_General_BIN2, s.ConfStatus COLLATE Latin1_General_BIN2
                    EXCEPT
                    SELECT t.ObsValue, t.ObsFlag, t.ConfStatus
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 4c. Insert new keys ----------------------------------------------------------------------
    INSERT INTO arm.nrg_cb_gasm
    (
        Freq, NrgBal, Siec, Unit, Geo, Period, ObsValue, ObsFlag, ConfStatus,
        ReleaseUpdatedAt, WithdrawnReason, IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.Freq, s.NrgBal, s.Siec, s.Unit, s.Geo, s.Period, s.ObsValue, s.ObsFlag, s.ConfStatus,
               @UpdateDataCt, NULL, 0, @Now, @Now
            FROM arm.nrg_cb_gasm_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.nrg_cb_gasm AS t
                        WHERE t.Freq = s.Freq
                          AND t.NrgBal = s.NrgBal
                          AND t.Siec = s.Siec
                          AND t.Unit = s.Unit
                          AND t.Geo = s.Geo
                          AND t.Period = s.Period
                  );

    SET @Inserted = @@ROWCOUNT;

    -- Invariant: the live rows are now exactly the staged release.
    SELECT @LiveAfter = COUNT(*)
        FROM arm.nrg_cb_gasm AS t
        WHERE t.IsDeleted = 0;

    IF (@LiveAfter <> @Staged)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_cb_gasm: after the merge ', @LiveAfter, N' row(s) are live but ', @Staged,
                              N' were staged (token ', @LoadToken, N'). Rolled back; nothing changed.');
            THROW 51601, @Msg, 1;
        END

    -- 5. Labels ----------------------------------------------------------------------------------
    -- 5a. Renames (captured for the label touch).
    UPDATE d
        SET d.PreviousLabelEn = d.LabelEn,
            d.LabelEn = c.LabelEn,
            d.LabelChangedAtUtc = @Now,
            d.Position = c.Position,
            d.IsCurrent = 1,
            d.LastSeenAtUtc = @Now,
            d.ModifiedAtUtc = @Now
        OUTPUT inserted.DimensionId, inserted.Code
            INTO @Relabel (DimensionId, Code)
        FROM arm.DimensionCode AS d
            JOIN @Codes AS c
                ON  c.DimensionId = d.DimensionId
                AND c.Code = d.Code
        WHERE d.DatasetCode = @Dataset
          AND d.LabelEn COLLATE Latin1_General_BIN2 <> c.LabelEn COLLATE Latin1_General_BIN2;

    SET @Relabelled = @@ROWCOUNT;

    -- 5b. Same label: current again, position, last seen (ModifiedAtUtc only on a change).
    UPDATE d
        SET d.ModifiedAtUtc = CASE
                                  WHEN d.IsCurrent = 0 OR d.Position IS NULL OR d.Position <> c.Position THEN @Now
                                  ELSE d.ModifiedAtUtc
                              END,
            d.IsCurrent = 1,
            d.Position = c.Position,
            d.LastSeenAtUtc = @Now
        FROM arm.DimensionCode AS d
            JOIN @Codes AS c
                ON  c.DimensionId = d.DimensionId
                AND c.Code = d.Code
        WHERE d.DatasetCode = @Dataset
          AND d.LabelEn COLLATE Latin1_General_BIN2 = c.LabelEn COLLATE Latin1_General_BIN2;

    -- 5c. New codes.
    INSERT INTO arm.DimensionCode (DatasetCode, DimensionId, Code, LabelEn, Position, IsCurrent, PreviousLabelEn,
                                   LabelChangedAtUtc, FirstSeenAtUtc, LastSeenAtUtc, ModifiedAtUtc)
        SELECT @Dataset, c.DimensionId, c.Code, c.LabelEn, c.Position, 1, NULL, NULL, @Now, @Now, @Now
            FROM @Codes AS c
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.DimensionCode AS d
                        WHERE d.DatasetCode = @Dataset
                          AND d.DimensionId = c.DimensionId
                          AND d.Code = c.Code
                  );

    -- 5d. Codes that left the dataset (their label is kept).
    UPDATE d
        SET d.IsCurrent = 0,
            d.ModifiedAtUtc = @Now
        FROM arm.DimensionCode AS d
        WHERE d.DatasetCode = @Dataset
          AND d.IsCurrent = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM @Codes AS c
                    WHERE c.DimensionId = d.DimensionId
                      AND c.Code = d.Code
              );

    -- 5e. Label touch (P6b): stamp every live row that carries a renamed code.
    IF (@Relabelled > 0)
        BEGIN
            UPDATE t
                SET t.ModifiedAtUtc = @Now
                FROM arm.nrg_cb_gasm AS t
                    LEFT JOIN @Relabel AS r1
                        ON  r1.DimensionId = 'freq'
                        AND r1.Code = t.Freq
                    LEFT JOIN @Relabel AS r2
                        ON  r2.DimensionId = 'nrg_bal'
                        AND r2.Code = t.NrgBal
                    LEFT JOIN @Relabel AS r3
                        ON  r3.DimensionId = 'siec'
                        AND r3.Code = t.Siec
                    LEFT JOIN @Relabel AS r4
                        ON  r4.DimensionId = 'unit'
                        AND r4.Code = t.Unit
                    LEFT JOIN @Relabel AS r5
                        ON  r5.DimensionId = 'geo'
                        AND r5.Code = t.Geo
                WHERE t.IsDeleted = 0
                  AND (   r1.Code IS NOT NULL
                       OR r2.Code IS NOT NULL
                       OR r3.Code IS NOT NULL
                       OR r4.Code IS NOT NULL
                       OR r5.Code IS NOT NULL);

            SET @Touched = @@ROWCOUNT;
        END

    -- 5f. Status labels (no touch).
    UPDATE sl
        SET sl.PreviousLabelEn = sl.LabelEn,
            sl.LabelEn = x.LabelEn,
            sl.IsCurrent = 1,
            sl.LastSeenAtUtc = @Now,
            sl.ModifiedAtUtc = @Now
        FROM arm.StatusLabel AS sl
            JOIN @StatusLabels AS x
                ON x.Status = sl.Status
        WHERE sl.DatasetCode = @Dataset
          AND sl.LabelEn COLLATE Latin1_General_BIN2 <> x.LabelEn COLLATE Latin1_General_BIN2;

    UPDATE sl
        SET sl.ModifiedAtUtc = CASE
                                   WHEN sl.IsCurrent = 0 THEN @Now
                                   ELSE sl.ModifiedAtUtc
                               END,
            sl.IsCurrent = 1,
            sl.LastSeenAtUtc = @Now
        FROM arm.StatusLabel AS sl
            JOIN @StatusLabels AS x
                ON x.Status = sl.Status
        WHERE sl.DatasetCode = @Dataset
          AND sl.LabelEn COLLATE Latin1_General_BIN2 = x.LabelEn COLLATE Latin1_General_BIN2;

    INSERT INTO arm.StatusLabel (DatasetCode, Status, LabelEn, IsCurrent, PreviousLabelEn, FirstSeenAtUtc, LastSeenAtUtc, ModifiedAtUtc)
        SELECT @Dataset, x.Status, x.LabelEn, 1, NULL, @Now, @Now, @Now
            FROM @StatusLabels AS x
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.StatusLabel AS sl
                        WHERE sl.DatasetCode = @Dataset
                          AND sl.Status = x.Status
                  );

    UPDATE sl
        SET sl.IsCurrent = 0,
            sl.ModifiedAtUtc = @Now
        FROM arm.StatusLabel AS sl
        WHERE sl.DatasetCode = @Dataset
          AND sl.IsCurrent = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM @StatusLabels AS x
                    WHERE x.Status = sl.Status
              );

    -- 6. The loaded release and its audit row ------------------------------------------------
    UPDATE arm.Dataset
        SET TitleEn = ISNULL(@TitleEn, TitleEn),
            DimensionOrder = @DimensionOrder,
            DsdVersion = ISNULL(@DsdVersion, DsdVersion),
            UpdateData = @UpdateDataCt,
            UpdateStructure = @UpdateStructCt,
            ObsCount = @StagedValues,
            StatusOnlyCount = @Staged - @StagedValues,
            PeriodOldest = @PeriodOldest,
            PeriodLatest = @PeriodLatest,
            LoadedAtUtc = @Now,
            ModifiedAtUtc = @Now
        WHERE DatasetCode = @Dataset;

    IF (@@ROWCOUNT = 0)
        BEGIN
            INSERT INTO arm.Dataset (DatasetCode, TitleEn, DimensionOrder, DsdVersion, UpdateData, UpdateStructure, ObsCount,
                                     StatusOnlyCount, PeriodOldest, PeriodLatest, LoadedAtUtc, ModifiedAtUtc)
                VALUES (@Dataset, @TitleEn, @DimensionOrder, @DsdVersion, @UpdateDataCt, @UpdateStructCt, @StagedValues,
                        @Staged - @StagedValues, @PeriodOldest, @PeriodLatest, @Now, @Now);
        END

    INSERT INTO arm.DatasetRelease (DatasetCode, LoadedAtUtc, UpdateData, UpdateStructure, LoadKind, DsdVersion, ObsCount,
                                    StatusOnlyCount, LiveRowsBefore, Inserted, Updated, Revived, TombstonedCell,
                                    TombstonedPeriod, TombstonedCode, Relabelled, LabelTouchedRows, RunId, LoadToken)
        VALUES (@Dataset, @Now, @UpdateDataCt, @UpdateStructCt, @LoadKind, @DsdVersion, @StagedValues,
                @Staged - @StagedValues, @Live, @Inserted, @Updated, @Revived, @WCell,
                @WPeriod, @WCode, @Relabelled, @Touched, @RunId, @LoadToken);

    -- 7. Finish ------------------------------------------------------------------------------------
    DELETE FROM arm.nrg_cb_gasm_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned, @Revived AS Revived,
           @Relabelled AS Relabelled, @WCell AS TombstonedCell, @WPeriod AS TombstonedPeriod, @WCode AS TombstonedCode,
           @Touched AS LabelTouchedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_nrg_cb_gasmStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.nrg_cb_gasm_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- nrg_ti_gasm   dimensions freq, siec, partner, unit, geo (+ time). Same contract as
-- arm.usp_Apply_nrg_cb_gasm.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_nrg_ti_gasm
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.nrg_ti_gasm_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_nrg_ti_gasm: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.nrg_ti_gasm_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.nrg_ti_gasm_Stage (LoadToken, Freq, Siec, Partner, Unit, Geo, Period, ObsValue, ObsFlag, ConfStatus)
        SELECT @LoadToken, r.Freq, r.Siec, r.Partner, r.Unit, r.Geo, r.Period, r.ObsValue, r.ObsFlag, r.ConfStatus
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_nrg_ti_gasm
    @LoadToken                     UNIQUEIDENTIFIER,
    @ExpectedRows                  INT,
    @ExpectedValues                INT,
    @UpdateData                    DATETIMEOFFSET(0),
    @UpdateStructure               DATETIMEOFFSET(0)      = NULL,
    @PeriodOldest                  DATE,
    @PeriodLatest                  DATE,
    @DsdVersion                    VARCHAR(20)            = NULL,
    @TitleEn                       NVARCHAR(400)          = NULL,
    @Codes                         arm.DimensionCode_Type READONLY,
    @StatusLabels                  arm.StatusLabel_Type   READONLY,
    @LoadKind                      VARCHAR(10)            = 'Release',
    @RunId                         UNIQUEIDENTIFIER       = NULL,
    @MaxDeleteFraction             DECIMAL(9,6)           = 0.01,
    @MaxCellWithdrawFraction       DECIMAL(9,6)           = NULL,
    @MaxStructuralWithdrawFraction DECIMAL(9,6)           = 0.10,
    @ShrinkExempt                  BIT                    = 0,
    @AllowOlderRelease             BIT                    = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Dataset        VARCHAR(20)       = 'nrg_ti_gasm',
            @DimensionOrder VARCHAR(200)      = 'freq,siec,partner,unit,geo,time',
            @Now            DATETIME2(3)      = SYSUTCDATETIME(),
            @UpdateDataCt   DATETIMEOFFSET(0),
            @UpdateStructCt DATETIMEOFFSET(0),
            @CellCap        DECIMAL(9,6),
            @StoredData     DATETIMEOFFSET(0),
            @StoredStruct   DATETIMEOFFSET(0),
            @Staged         INT,
            @StagedValues   INT,
            @Live           INT,
            @LiveAfter      INT,
            @WCell          INT               = 0,
            @WPeriod        INT               = 0,
            @WCode          INT               = 0,
            @Inserted       INT               = 0,
            @Updated        INT               = 0,
            @Revived        INT               = 0,
            @Tombstoned     INT               = 0,
            @Relabelled     INT               = 0,
            @Touched        INT               = 0,
            @Lock           INT,
            @Msg            NVARCHAR(2048);

    DECLARE @Dims TABLE (DimensionId VARCHAR(20) NOT NULL PRIMARY KEY);

    DECLARE @Relabel TABLE
    (
        DimensionId VARCHAR(20) NOT NULL,
        Code        VARCHAR(20) NOT NULL,
        PRIMARY KEY (DimensionId, Code)
    );

    INSERT INTO @Dims (DimensionId)
        VALUES ('freq'), ('siec'), ('partner'), ('unit'), ('geo');

    SET @CellCap = ISNULL(@MaxCellWithdrawFraction, @MaxDeleteFraction);
    SET @AllowOlderRelease = ISNULL(@AllowOlderRelease, 0);

    IF (@LoadToken IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @ExpectedValues IS NULL
        OR @ExpectedValues < 0
        OR @ExpectedValues > @ExpectedRows
        OR @UpdateData IS NULL
        OR @PeriodOldest IS NULL
        OR @PeriodLatest IS NULL
        OR @PeriodOldest > @PeriodLatest
        OR DATEPART(DAY, @PeriodOldest) <> 1
        OR DATEPART(DAY, @PeriodLatest) <> 1
        OR @LoadKind IS NULL
        OR @LoadKind NOT IN ('Release', 'Audit', 'Reload')
        OR @CellCap IS NULL
        OR @CellCap < 0
        OR @CellCap > 1
        OR @MaxStructuralWithdrawFraction IS NULL
        OR @MaxStructuralWithdrawFraction < 0
        OR @MaxStructuralWithdrawFraction > 1
        OR ISNULL(@ShrinkExempt, 0) <> 0)
        BEGIN
            THROW 51600, N'arm.usp_Apply_nrg_ti_gasm: invalid parameters (token, 0 <= ExpectedValues <= ExpectedRows, UpdateData, and PeriodOldest <= PeriodLatest as first-of-month dates are required; LoadKind Release|Audit|Reload; 0 <= each cap <= 1; ShrinkExempt must be 0). Nothing changed.', 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM @Codes AS c
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Dims AS d
                            WHERE d.DimensionId = c.DimensionId
                    )
        )
        OR EXISTS (
            SELECT 1
                FROM @Dims AS d
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Codes AS c
                            WHERE c.DimensionId = d.DimensionId
                    )
        ))
        BEGIN
            THROW 51600, N'arm.usp_Apply_nrg_ti_gasm: @Codes must hold at least one code for each of freq, siec, partner, unit, geo and no other dimension (time is not passed). Nothing changed.', 1;
        END

    SET @UpdateDataCt = @UpdateData AT TIME ZONE 'Central Standard Time';
    SET @UpdateStructCt = @UpdateStructure AT TIME ZONE 'Central Standard Time';

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'Eurostat.arm.nrg_ti_gasm.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_nrg_ti_gasm: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Assertions ------------------------------------------------------------------------
    SELECT @Staged = COUNT(*),
           @StagedValues = COUNT(s.ObsValue)
        FROM arm.nrg_ti_gasm_Stage AS s
        WHERE s.LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows OR @StagedValues <> @ExpectedValues)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_ti_gasm: token ', @LoadToken, N' has ', @Staged, N' row(s) / ', @StagedValues,
                              N' value(s) staged but ', @ExpectedRows, N' / ', @ExpectedValues, N' were expected. Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.nrg_ti_gasm_Stage AS s
                    LEFT JOIN @Codes AS c1
                        ON  c1.DimensionId = 'freq'
                        AND c1.Code = s.Freq
                    LEFT JOIN @Codes AS c2
                        ON  c2.DimensionId = 'siec'
                        AND c2.Code = s.Siec
                    LEFT JOIN @Codes AS c3
                        ON  c3.DimensionId = 'partner'
                        AND c3.Code = s.Partner
                    LEFT JOIN @Codes AS c4
                        ON  c4.DimensionId = 'unit'
                        AND c4.Code = s.Unit
                    LEFT JOIN @Codes AS c5
                        ON  c5.DimensionId = 'geo'
                        AND c5.Code = s.Geo
                WHERE s.LoadToken = @LoadToken
                  AND (   s.Period < @PeriodOldest
                       OR s.Period > @PeriodLatest
                       OR c1.Code IS NULL
                       OR c2.Code IS NULL
                       OR c3.Code IS NULL
                       OR c4.Code IS NULL
                       OR c5.Code IS NULL)
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_ti_gasm: a row staged under token ', @LoadToken, N' has a code missing from @Codes or a period outside ',
                              CONVERT(CHAR(7), @PeriodOldest, 23), N'..', CONVERT(CHAR(7), @PeriodLatest, 23), N'. Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Release order -----------------------------------------------------------------------
    SELECT @StoredData = d.UpdateData,
           @StoredStruct = d.UpdateStructure
        FROM arm.Dataset AS d
        WHERE d.DatasetCode = @Dataset;

    IF (@AllowOlderRelease = 0
        AND (   @UpdateData < @StoredData
             OR (@UpdateStructure IS NOT NULL AND @StoredStruct IS NOT NULL AND @UpdateStructure < @StoredStruct)))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_ti_gasm: release data=', CONVERT(NVARCHAR(40), @UpdateDataCt, 126),
                              N' struct=', ISNULL(CONVERT(NVARCHAR(40), @UpdateStructCt, 126), N'none'),
                              N' is OLDER than the loaded release (data=', CONVERT(NVARCHAR(40), @StoredData, 126),
                              N' struct=', ISNULL(CONVERT(NVARCHAR(40), @StoredStruct, 126), N'none'), N'). Nothing changed.');
            THROW 51605, @Msg, 1;
        END

    -- 3. Withdrawal guard (§7.5) -------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.nrg_ti_gasm AS t
        WHERE t.IsDeleted = 0;

    SELECT @WPeriod = ISNULL(SUM(CASE WHEN w.Reason = 'Period' THEN 1 ELSE 0 END), 0),
           @WCode = ISNULL(SUM(CASE WHEN w.Reason = 'Code' THEN 1 ELSE 0 END), 0),
           @WCell = ISNULL(SUM(CASE WHEN w.Reason = 'Cell' THEN 1 ELSE 0 END), 0)
        FROM (
            SELECT CASE
                       WHEN t.Period < @PeriodOldest OR t.Period > @PeriodLatest THEN 'Period'
                       WHEN c1.Code IS NULL OR c2.Code IS NULL OR c3.Code IS NULL OR c4.Code IS NULL OR c5.Code IS NULL THEN 'Code'
                       ELSE 'Cell'
                   END AS Reason
                FROM arm.nrg_ti_gasm AS t
                    LEFT JOIN @Codes AS c1
                        ON  c1.DimensionId = 'freq'
                        AND c1.Code = t.Freq
                    LEFT JOIN @Codes AS c2
                        ON  c2.DimensionId = 'siec'
                        AND c2.Code = t.Siec
                    LEFT JOIN @Codes AS c3
                        ON  c3.DimensionId = 'partner'
                        AND c3.Code = t.Partner
                    LEFT JOIN @Codes AS c4
                        ON  c4.DimensionId = 'unit'
                        AND c4.Code = t.Unit
                    LEFT JOIN @Codes AS c5
                        ON  c5.DimensionId = 'geo'
                        AND c5.Code = t.Geo
                WHERE t.IsDeleted = 0
                  AND NOT EXISTS (
                        SELECT 1
                            FROM arm.nrg_ti_gasm_Stage AS s
                            WHERE s.LoadToken = @LoadToken
                              AND s.Freq = t.Freq
                              AND s.Siec = t.Siec
                              AND s.Partner = t.Partner
                              AND s.Unit = t.Unit
                              AND s.Geo = t.Geo
                              AND s.Period = t.Period
                      )
        ) AS w;

    IF (@Live > 0
        AND (   @Staged = 0
             OR CAST(@WCell AS DECIMAL(19,6)) > @CellCap * @Live
             OR CAST(@WPeriod + @WCode AS DECIMAL(19,6)) > @MaxStructuralWithdrawFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, DatasetCode, TableName, UpdateData, UpdateStructure, LiveRows, StagedRows,
                                               WithdrawCell, WithdrawPeriod, WithdrawCode, MaxCellWithdrawFraction, MaxStructuralWithdrawFraction)
                        VALUES (@LoadToken, @Dataset, N'arm.nrg_ti_gasm', @UpdateDataCt, @UpdateStructCt, @Live, @Staged,
                                @WCell, @WPeriod, @WCode, @CellCap, @MaxStructuralWithdrawFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_ti_gasm: WITHDRAWAL GUARD: S=', @Live, N' live row(s), ', @Staged, N' staged; the release would tombstone Cell=',
                              @WCell, N' (max ', @CellCap, N' x S), Period=', @WPeriod, N' + Code=', @WCode, N' (max ',
                              @MaxStructuralWithdrawFraction, N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    IF (@Staged = 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51600, N'arm.usp_Apply_nrg_ti_gasm: nothing is staged and the table is empty; a Eurostat release always has cells (§4.2). Nothing changed.', 1;
        END

    -- 4a. Tombstone live keys the release no longer has, by class (values are kept) --------
    UPDATE t
        SET t.IsDeleted = 1,
            t.WithdrawnReason = CASE
                                    WHEN t.Period < @PeriodOldest OR t.Period > @PeriodLatest THEN 'Period'
                                    WHEN c1.Code IS NULL OR c2.Code IS NULL OR c3.Code IS NULL OR c4.Code IS NULL OR c5.Code IS NULL THEN 'Code'
                                    ELSE 'Cell'
                                END,
            t.ReleaseUpdatedAt = @UpdateDataCt,
            t.ModifiedAtUtc = @Now
        FROM arm.nrg_ti_gasm AS t
            LEFT JOIN @Codes AS c1
                ON  c1.DimensionId = 'freq'
                AND c1.Code = t.Freq
            LEFT JOIN @Codes AS c2
                ON  c2.DimensionId = 'siec'
                AND c2.Code = t.Siec
            LEFT JOIN @Codes AS c3
                ON  c3.DimensionId = 'partner'
                AND c3.Code = t.Partner
            LEFT JOIN @Codes AS c4
                ON  c4.DimensionId = 'unit'
                AND c4.Code = t.Unit
            LEFT JOIN @Codes AS c5
                ON  c5.DimensionId = 'geo'
                AND c5.Code = t.Geo
        WHERE t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.nrg_ti_gasm_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.Freq = t.Freq
                      AND s.Siec = t.Siec
                      AND s.Partner = t.Partner
                      AND s.Unit = t.Unit
                      AND s.Geo = t.Geo
                      AND s.Period = t.Period
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 4b. Update changed rows; revive tombstoned keys the release has again ------------------
    SELECT @Revived = COUNT(*)
        FROM arm.nrg_ti_gasm AS t
            JOIN arm.nrg_ti_gasm_Stage AS s
                ON  s.Freq = t.Freq
                AND s.Siec = t.Siec
                AND s.Partner = t.Partner
                AND s.Unit = t.Unit
                AND s.Geo = t.Geo
                AND s.Period = t.Period
        WHERE s.LoadToken = @LoadToken
          AND t.IsDeleted = 1;

    UPDATE t
        SET t.ObsValue = s.ObsValue,
            t.ObsFlag = s.ObsFlag,
            t.ConfStatus = s.ConfStatus,
            t.ReleaseUpdatedAt = @UpdateDataCt,
            t.IsDeleted = 0,
            t.WithdrawnReason = NULL,
            t.ModifiedAtUtc = @Now
        FROM arm.nrg_ti_gasm AS t
            JOIN arm.nrg_ti_gasm_Stage AS s
                ON  s.Freq = t.Freq
                AND s.Siec = t.Siec
                AND s.Partner = t.Partner
                AND s.Unit = t.Unit
                AND s.Geo = t.Geo
                AND s.Period = t.Period
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.ObsValue, s.ObsFlag COLLATE Latin1_General_BIN2, s.ConfStatus COLLATE Latin1_General_BIN2
                    EXCEPT
                    SELECT t.ObsValue, t.ObsFlag, t.ConfStatus
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 4c. Insert new keys ----------------------------------------------------------------------
    INSERT INTO arm.nrg_ti_gasm
    (
        Freq, Siec, Partner, Unit, Geo, Period, ObsValue, ObsFlag, ConfStatus,
        ReleaseUpdatedAt, WithdrawnReason, IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.Freq, s.Siec, s.Partner, s.Unit, s.Geo, s.Period, s.ObsValue, s.ObsFlag, s.ConfStatus,
               @UpdateDataCt, NULL, 0, @Now, @Now
            FROM arm.nrg_ti_gasm_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.nrg_ti_gasm AS t
                        WHERE t.Freq = s.Freq
                          AND t.Siec = s.Siec
                          AND t.Partner = s.Partner
                          AND t.Unit = s.Unit
                          AND t.Geo = s.Geo
                          AND t.Period = s.Period
                  );

    SET @Inserted = @@ROWCOUNT;

    SELECT @LiveAfter = COUNT(*)
        FROM arm.nrg_ti_gasm AS t
        WHERE t.IsDeleted = 0;

    IF (@LiveAfter <> @Staged)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_ti_gasm: after the merge ', @LiveAfter, N' row(s) are live but ', @Staged,
                              N' were staged (token ', @LoadToken, N'). Rolled back; nothing changed.');
            THROW 51601, @Msg, 1;
        END

    -- 5. Labels ----------------------------------------------------------------------------------
    UPDATE d
        SET d.PreviousLabelEn = d.LabelEn,
            d.LabelEn = c.LabelEn,
            d.LabelChangedAtUtc = @Now,
            d.Position = c.Position,
            d.IsCurrent = 1,
            d.LastSeenAtUtc = @Now,
            d.ModifiedAtUtc = @Now
        OUTPUT inserted.DimensionId, inserted.Code
            INTO @Relabel (DimensionId, Code)
        FROM arm.DimensionCode AS d
            JOIN @Codes AS c
                ON  c.DimensionId = d.DimensionId
                AND c.Code = d.Code
        WHERE d.DatasetCode = @Dataset
          AND d.LabelEn COLLATE Latin1_General_BIN2 <> c.LabelEn COLLATE Latin1_General_BIN2;

    SET @Relabelled = @@ROWCOUNT;

    UPDATE d
        SET d.ModifiedAtUtc = CASE
                                  WHEN d.IsCurrent = 0 OR d.Position IS NULL OR d.Position <> c.Position THEN @Now
                                  ELSE d.ModifiedAtUtc
                              END,
            d.IsCurrent = 1,
            d.Position = c.Position,
            d.LastSeenAtUtc = @Now
        FROM arm.DimensionCode AS d
            JOIN @Codes AS c
                ON  c.DimensionId = d.DimensionId
                AND c.Code = d.Code
        WHERE d.DatasetCode = @Dataset
          AND d.LabelEn COLLATE Latin1_General_BIN2 = c.LabelEn COLLATE Latin1_General_BIN2;

    INSERT INTO arm.DimensionCode (DatasetCode, DimensionId, Code, LabelEn, Position, IsCurrent, PreviousLabelEn,
                                   LabelChangedAtUtc, FirstSeenAtUtc, LastSeenAtUtc, ModifiedAtUtc)
        SELECT @Dataset, c.DimensionId, c.Code, c.LabelEn, c.Position, 1, NULL, NULL, @Now, @Now, @Now
            FROM @Codes AS c
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.DimensionCode AS d
                        WHERE d.DatasetCode = @Dataset
                          AND d.DimensionId = c.DimensionId
                          AND d.Code = c.Code
                  );

    UPDATE d
        SET d.IsCurrent = 0,
            d.ModifiedAtUtc = @Now
        FROM arm.DimensionCode AS d
        WHERE d.DatasetCode = @Dataset
          AND d.IsCurrent = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM @Codes AS c
                    WHERE c.DimensionId = d.DimensionId
                      AND c.Code = d.Code
              );

    IF (@Relabelled > 0)
        BEGIN
            UPDATE t
                SET t.ModifiedAtUtc = @Now
                FROM arm.nrg_ti_gasm AS t
                    LEFT JOIN @Relabel AS r1
                        ON  r1.DimensionId = 'freq'
                        AND r1.Code = t.Freq
                    LEFT JOIN @Relabel AS r2
                        ON  r2.DimensionId = 'siec'
                        AND r2.Code = t.Siec
                    LEFT JOIN @Relabel AS r3
                        ON  r3.DimensionId = 'partner'
                        AND r3.Code = t.Partner
                    LEFT JOIN @Relabel AS r4
                        ON  r4.DimensionId = 'unit'
                        AND r4.Code = t.Unit
                    LEFT JOIN @Relabel AS r5
                        ON  r5.DimensionId = 'geo'
                        AND r5.Code = t.Geo
                WHERE t.IsDeleted = 0
                  AND (   r1.Code IS NOT NULL
                       OR r2.Code IS NOT NULL
                       OR r3.Code IS NOT NULL
                       OR r4.Code IS NOT NULL
                       OR r5.Code IS NOT NULL);

            SET @Touched = @@ROWCOUNT;
        END

    UPDATE sl
        SET sl.PreviousLabelEn = sl.LabelEn,
            sl.LabelEn = x.LabelEn,
            sl.IsCurrent = 1,
            sl.LastSeenAtUtc = @Now,
            sl.ModifiedAtUtc = @Now
        FROM arm.StatusLabel AS sl
            JOIN @StatusLabels AS x
                ON x.Status = sl.Status
        WHERE sl.DatasetCode = @Dataset
          AND sl.LabelEn COLLATE Latin1_General_BIN2 <> x.LabelEn COLLATE Latin1_General_BIN2;

    UPDATE sl
        SET sl.ModifiedAtUtc = CASE
                                   WHEN sl.IsCurrent = 0 THEN @Now
                                   ELSE sl.ModifiedAtUtc
                               END,
            sl.IsCurrent = 1,
            sl.LastSeenAtUtc = @Now
        FROM arm.StatusLabel AS sl
            JOIN @StatusLabels AS x
                ON x.Status = sl.Status
        WHERE sl.DatasetCode = @Dataset
          AND sl.LabelEn COLLATE Latin1_General_BIN2 = x.LabelEn COLLATE Latin1_General_BIN2;

    INSERT INTO arm.StatusLabel (DatasetCode, Status, LabelEn, IsCurrent, PreviousLabelEn, FirstSeenAtUtc, LastSeenAtUtc, ModifiedAtUtc)
        SELECT @Dataset, x.Status, x.LabelEn, 1, NULL, @Now, @Now, @Now
            FROM @StatusLabels AS x
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.StatusLabel AS sl
                        WHERE sl.DatasetCode = @Dataset
                          AND sl.Status = x.Status
                  );

    UPDATE sl
        SET sl.IsCurrent = 0,
            sl.ModifiedAtUtc = @Now
        FROM arm.StatusLabel AS sl
        WHERE sl.DatasetCode = @Dataset
          AND sl.IsCurrent = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM @StatusLabels AS x
                    WHERE x.Status = sl.Status
              );

    -- 6. The loaded release and its audit row ------------------------------------------------
    UPDATE arm.Dataset
        SET TitleEn = ISNULL(@TitleEn, TitleEn),
            DimensionOrder = @DimensionOrder,
            DsdVersion = ISNULL(@DsdVersion, DsdVersion),
            UpdateData = @UpdateDataCt,
            UpdateStructure = @UpdateStructCt,
            ObsCount = @StagedValues,
            StatusOnlyCount = @Staged - @StagedValues,
            PeriodOldest = @PeriodOldest,
            PeriodLatest = @PeriodLatest,
            LoadedAtUtc = @Now,
            ModifiedAtUtc = @Now
        WHERE DatasetCode = @Dataset;

    IF (@@ROWCOUNT = 0)
        BEGIN
            INSERT INTO arm.Dataset (DatasetCode, TitleEn, DimensionOrder, DsdVersion, UpdateData, UpdateStructure, ObsCount,
                                     StatusOnlyCount, PeriodOldest, PeriodLatest, LoadedAtUtc, ModifiedAtUtc)
                VALUES (@Dataset, @TitleEn, @DimensionOrder, @DsdVersion, @UpdateDataCt, @UpdateStructCt, @StagedValues,
                        @Staged - @StagedValues, @PeriodOldest, @PeriodLatest, @Now, @Now);
        END

    INSERT INTO arm.DatasetRelease (DatasetCode, LoadedAtUtc, UpdateData, UpdateStructure, LoadKind, DsdVersion, ObsCount,
                                    StatusOnlyCount, LiveRowsBefore, Inserted, Updated, Revived, TombstonedCell,
                                    TombstonedPeriod, TombstonedCode, Relabelled, LabelTouchedRows, RunId, LoadToken)
        VALUES (@Dataset, @Now, @UpdateDataCt, @UpdateStructCt, @LoadKind, @DsdVersion, @StagedValues,
                @Staged - @StagedValues, @Live, @Inserted, @Updated, @Revived, @WCell,
                @WPeriod, @WCode, @Relabelled, @Touched, @RunId, @LoadToken);

    -- 7. Finish ------------------------------------------------------------------------------------
    DELETE FROM arm.nrg_ti_gasm_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned, @Revived AS Revived,
           @Relabelled AS Relabelled, @WCell AS TombstonedCell, @WPeriod AS TombstonedPeriod, @WCode AS TombstonedCode,
           @Touched AS LabelTouchedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_nrg_ti_gasmStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.nrg_ti_gasm_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- nrg_te_gasm   dimensions freq, siec, partner, unit, geo (+ time). Same contract as
-- arm.usp_Apply_nrg_cb_gasm.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_nrg_te_gasm
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.nrg_te_gasm_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_nrg_te_gasm: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.nrg_te_gasm_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.nrg_te_gasm_Stage (LoadToken, Freq, Siec, Partner, Unit, Geo, Period, ObsValue, ObsFlag, ConfStatus)
        SELECT @LoadToken, r.Freq, r.Siec, r.Partner, r.Unit, r.Geo, r.Period, r.ObsValue, r.ObsFlag, r.ConfStatus
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_nrg_te_gasm
    @LoadToken                     UNIQUEIDENTIFIER,
    @ExpectedRows                  INT,
    @ExpectedValues                INT,
    @UpdateData                    DATETIMEOFFSET(0),
    @UpdateStructure               DATETIMEOFFSET(0)      = NULL,
    @PeriodOldest                  DATE,
    @PeriodLatest                  DATE,
    @DsdVersion                    VARCHAR(20)            = NULL,
    @TitleEn                       NVARCHAR(400)          = NULL,
    @Codes                         arm.DimensionCode_Type READONLY,
    @StatusLabels                  arm.StatusLabel_Type   READONLY,
    @LoadKind                      VARCHAR(10)            = 'Release',
    @RunId                         UNIQUEIDENTIFIER       = NULL,
    @MaxDeleteFraction             DECIMAL(9,6)           = 0.01,
    @MaxCellWithdrawFraction       DECIMAL(9,6)           = NULL,
    @MaxStructuralWithdrawFraction DECIMAL(9,6)           = 0.10,
    @ShrinkExempt                  BIT                    = 0,
    @AllowOlderRelease             BIT                    = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Dataset        VARCHAR(20)       = 'nrg_te_gasm',
            @DimensionOrder VARCHAR(200)      = 'freq,siec,partner,unit,geo,time',
            @Now            DATETIME2(3)      = SYSUTCDATETIME(),
            @UpdateDataCt   DATETIMEOFFSET(0),
            @UpdateStructCt DATETIMEOFFSET(0),
            @CellCap        DECIMAL(9,6),
            @StoredData     DATETIMEOFFSET(0),
            @StoredStruct   DATETIMEOFFSET(0),
            @Staged         INT,
            @StagedValues   INT,
            @Live           INT,
            @LiveAfter      INT,
            @WCell          INT               = 0,
            @WPeriod        INT               = 0,
            @WCode          INT               = 0,
            @Inserted       INT               = 0,
            @Updated        INT               = 0,
            @Revived        INT               = 0,
            @Tombstoned     INT               = 0,
            @Relabelled     INT               = 0,
            @Touched        INT               = 0,
            @Lock           INT,
            @Msg            NVARCHAR(2048);

    DECLARE @Dims TABLE (DimensionId VARCHAR(20) NOT NULL PRIMARY KEY);

    DECLARE @Relabel TABLE
    (
        DimensionId VARCHAR(20) NOT NULL,
        Code        VARCHAR(20) NOT NULL,
        PRIMARY KEY (DimensionId, Code)
    );

    INSERT INTO @Dims (DimensionId)
        VALUES ('freq'), ('siec'), ('partner'), ('unit'), ('geo');

    SET @CellCap = ISNULL(@MaxCellWithdrawFraction, @MaxDeleteFraction);
    SET @AllowOlderRelease = ISNULL(@AllowOlderRelease, 0);

    IF (@LoadToken IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @ExpectedValues IS NULL
        OR @ExpectedValues < 0
        OR @ExpectedValues > @ExpectedRows
        OR @UpdateData IS NULL
        OR @PeriodOldest IS NULL
        OR @PeriodLatest IS NULL
        OR @PeriodOldest > @PeriodLatest
        OR DATEPART(DAY, @PeriodOldest) <> 1
        OR DATEPART(DAY, @PeriodLatest) <> 1
        OR @LoadKind IS NULL
        OR @LoadKind NOT IN ('Release', 'Audit', 'Reload')
        OR @CellCap IS NULL
        OR @CellCap < 0
        OR @CellCap > 1
        OR @MaxStructuralWithdrawFraction IS NULL
        OR @MaxStructuralWithdrawFraction < 0
        OR @MaxStructuralWithdrawFraction > 1
        OR ISNULL(@ShrinkExempt, 0) <> 0)
        BEGIN
            THROW 51600, N'arm.usp_Apply_nrg_te_gasm: invalid parameters (token, 0 <= ExpectedValues <= ExpectedRows, UpdateData, and PeriodOldest <= PeriodLatest as first-of-month dates are required; LoadKind Release|Audit|Reload; 0 <= each cap <= 1; ShrinkExempt must be 0). Nothing changed.', 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM @Codes AS c
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Dims AS d
                            WHERE d.DimensionId = c.DimensionId
                    )
        )
        OR EXISTS (
            SELECT 1
                FROM @Dims AS d
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Codes AS c
                            WHERE c.DimensionId = d.DimensionId
                    )
        ))
        BEGIN
            THROW 51600, N'arm.usp_Apply_nrg_te_gasm: @Codes must hold at least one code for each of freq, siec, partner, unit, geo and no other dimension (time is not passed). Nothing changed.', 1;
        END

    SET @UpdateDataCt = @UpdateData AT TIME ZONE 'Central Standard Time';
    SET @UpdateStructCt = @UpdateStructure AT TIME ZONE 'Central Standard Time';

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'Eurostat.arm.nrg_te_gasm.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_nrg_te_gasm: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Assertions ------------------------------------------------------------------------
    SELECT @Staged = COUNT(*),
           @StagedValues = COUNT(s.ObsValue)
        FROM arm.nrg_te_gasm_Stage AS s
        WHERE s.LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows OR @StagedValues <> @ExpectedValues)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_te_gasm: token ', @LoadToken, N' has ', @Staged, N' row(s) / ', @StagedValues,
                              N' value(s) staged but ', @ExpectedRows, N' / ', @ExpectedValues, N' were expected. Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.nrg_te_gasm_Stage AS s
                    LEFT JOIN @Codes AS c1
                        ON  c1.DimensionId = 'freq'
                        AND c1.Code = s.Freq
                    LEFT JOIN @Codes AS c2
                        ON  c2.DimensionId = 'siec'
                        AND c2.Code = s.Siec
                    LEFT JOIN @Codes AS c3
                        ON  c3.DimensionId = 'partner'
                        AND c3.Code = s.Partner
                    LEFT JOIN @Codes AS c4
                        ON  c4.DimensionId = 'unit'
                        AND c4.Code = s.Unit
                    LEFT JOIN @Codes AS c5
                        ON  c5.DimensionId = 'geo'
                        AND c5.Code = s.Geo
                WHERE s.LoadToken = @LoadToken
                  AND (   s.Period < @PeriodOldest
                       OR s.Period > @PeriodLatest
                       OR c1.Code IS NULL
                       OR c2.Code IS NULL
                       OR c3.Code IS NULL
                       OR c4.Code IS NULL
                       OR c5.Code IS NULL)
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_te_gasm: a row staged under token ', @LoadToken, N' has a code missing from @Codes or a period outside ',
                              CONVERT(CHAR(7), @PeriodOldest, 23), N'..', CONVERT(CHAR(7), @PeriodLatest, 23), N'. Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Release order -----------------------------------------------------------------------
    SELECT @StoredData = d.UpdateData,
           @StoredStruct = d.UpdateStructure
        FROM arm.Dataset AS d
        WHERE d.DatasetCode = @Dataset;

    IF (@AllowOlderRelease = 0
        AND (   @UpdateData < @StoredData
             OR (@UpdateStructure IS NOT NULL AND @StoredStruct IS NOT NULL AND @UpdateStructure < @StoredStruct)))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_te_gasm: release data=', CONVERT(NVARCHAR(40), @UpdateDataCt, 126),
                              N' struct=', ISNULL(CONVERT(NVARCHAR(40), @UpdateStructCt, 126), N'none'),
                              N' is OLDER than the loaded release (data=', CONVERT(NVARCHAR(40), @StoredData, 126),
                              N' struct=', ISNULL(CONVERT(NVARCHAR(40), @StoredStruct, 126), N'none'), N'). Nothing changed.');
            THROW 51605, @Msg, 1;
        END

    -- 3. Withdrawal guard (§7.5) -------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.nrg_te_gasm AS t
        WHERE t.IsDeleted = 0;

    SELECT @WPeriod = ISNULL(SUM(CASE WHEN w.Reason = 'Period' THEN 1 ELSE 0 END), 0),
           @WCode = ISNULL(SUM(CASE WHEN w.Reason = 'Code' THEN 1 ELSE 0 END), 0),
           @WCell = ISNULL(SUM(CASE WHEN w.Reason = 'Cell' THEN 1 ELSE 0 END), 0)
        FROM (
            SELECT CASE
                       WHEN t.Period < @PeriodOldest OR t.Period > @PeriodLatest THEN 'Period'
                       WHEN c1.Code IS NULL OR c2.Code IS NULL OR c3.Code IS NULL OR c4.Code IS NULL OR c5.Code IS NULL THEN 'Code'
                       ELSE 'Cell'
                   END AS Reason
                FROM arm.nrg_te_gasm AS t
                    LEFT JOIN @Codes AS c1
                        ON  c1.DimensionId = 'freq'
                        AND c1.Code = t.Freq
                    LEFT JOIN @Codes AS c2
                        ON  c2.DimensionId = 'siec'
                        AND c2.Code = t.Siec
                    LEFT JOIN @Codes AS c3
                        ON  c3.DimensionId = 'partner'
                        AND c3.Code = t.Partner
                    LEFT JOIN @Codes AS c4
                        ON  c4.DimensionId = 'unit'
                        AND c4.Code = t.Unit
                    LEFT JOIN @Codes AS c5
                        ON  c5.DimensionId = 'geo'
                        AND c5.Code = t.Geo
                WHERE t.IsDeleted = 0
                  AND NOT EXISTS (
                        SELECT 1
                            FROM arm.nrg_te_gasm_Stage AS s
                            WHERE s.LoadToken = @LoadToken
                              AND s.Freq = t.Freq
                              AND s.Siec = t.Siec
                              AND s.Partner = t.Partner
                              AND s.Unit = t.Unit
                              AND s.Geo = t.Geo
                              AND s.Period = t.Period
                      )
        ) AS w;

    IF (@Live > 0
        AND (   @Staged = 0
             OR CAST(@WCell AS DECIMAL(19,6)) > @CellCap * @Live
             OR CAST(@WPeriod + @WCode AS DECIMAL(19,6)) > @MaxStructuralWithdrawFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, DatasetCode, TableName, UpdateData, UpdateStructure, LiveRows, StagedRows,
                                               WithdrawCell, WithdrawPeriod, WithdrawCode, MaxCellWithdrawFraction, MaxStructuralWithdrawFraction)
                        VALUES (@LoadToken, @Dataset, N'arm.nrg_te_gasm', @UpdateDataCt, @UpdateStructCt, @Live, @Staged,
                                @WCell, @WPeriod, @WCode, @CellCap, @MaxStructuralWithdrawFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_te_gasm: WITHDRAWAL GUARD: S=', @Live, N' live row(s), ', @Staged, N' staged; the release would tombstone Cell=',
                              @WCell, N' (max ', @CellCap, N' x S), Period=', @WPeriod, N' + Code=', @WCode, N' (max ',
                              @MaxStructuralWithdrawFraction, N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    IF (@Staged = 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51600, N'arm.usp_Apply_nrg_te_gasm: nothing is staged and the table is empty; a Eurostat release always has cells (§4.2). Nothing changed.', 1;
        END

    -- 4a. Tombstone live keys the release no longer has, by class (values are kept) --------
    UPDATE t
        SET t.IsDeleted = 1,
            t.WithdrawnReason = CASE
                                    WHEN t.Period < @PeriodOldest OR t.Period > @PeriodLatest THEN 'Period'
                                    WHEN c1.Code IS NULL OR c2.Code IS NULL OR c3.Code IS NULL OR c4.Code IS NULL OR c5.Code IS NULL THEN 'Code'
                                    ELSE 'Cell'
                                END,
            t.ReleaseUpdatedAt = @UpdateDataCt,
            t.ModifiedAtUtc = @Now
        FROM arm.nrg_te_gasm AS t
            LEFT JOIN @Codes AS c1
                ON  c1.DimensionId = 'freq'
                AND c1.Code = t.Freq
            LEFT JOIN @Codes AS c2
                ON  c2.DimensionId = 'siec'
                AND c2.Code = t.Siec
            LEFT JOIN @Codes AS c3
                ON  c3.DimensionId = 'partner'
                AND c3.Code = t.Partner
            LEFT JOIN @Codes AS c4
                ON  c4.DimensionId = 'unit'
                AND c4.Code = t.Unit
            LEFT JOIN @Codes AS c5
                ON  c5.DimensionId = 'geo'
                AND c5.Code = t.Geo
        WHERE t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.nrg_te_gasm_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.Freq = t.Freq
                      AND s.Siec = t.Siec
                      AND s.Partner = t.Partner
                      AND s.Unit = t.Unit
                      AND s.Geo = t.Geo
                      AND s.Period = t.Period
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 4b. Update changed rows; revive tombstoned keys the release has again ------------------
    SELECT @Revived = COUNT(*)
        FROM arm.nrg_te_gasm AS t
            JOIN arm.nrg_te_gasm_Stage AS s
                ON  s.Freq = t.Freq
                AND s.Siec = t.Siec
                AND s.Partner = t.Partner
                AND s.Unit = t.Unit
                AND s.Geo = t.Geo
                AND s.Period = t.Period
        WHERE s.LoadToken = @LoadToken
          AND t.IsDeleted = 1;

    UPDATE t
        SET t.ObsValue = s.ObsValue,
            t.ObsFlag = s.ObsFlag,
            t.ConfStatus = s.ConfStatus,
            t.ReleaseUpdatedAt = @UpdateDataCt,
            t.IsDeleted = 0,
            t.WithdrawnReason = NULL,
            t.ModifiedAtUtc = @Now
        FROM arm.nrg_te_gasm AS t
            JOIN arm.nrg_te_gasm_Stage AS s
                ON  s.Freq = t.Freq
                AND s.Siec = t.Siec
                AND s.Partner = t.Partner
                AND s.Unit = t.Unit
                AND s.Geo = t.Geo
                AND s.Period = t.Period
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.ObsValue, s.ObsFlag COLLATE Latin1_General_BIN2, s.ConfStatus COLLATE Latin1_General_BIN2
                    EXCEPT
                    SELECT t.ObsValue, t.ObsFlag, t.ConfStatus
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 4c. Insert new keys ----------------------------------------------------------------------
    INSERT INTO arm.nrg_te_gasm
    (
        Freq, Siec, Partner, Unit, Geo, Period, ObsValue, ObsFlag, ConfStatus,
        ReleaseUpdatedAt, WithdrawnReason, IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.Freq, s.Siec, s.Partner, s.Unit, s.Geo, s.Period, s.ObsValue, s.ObsFlag, s.ConfStatus,
               @UpdateDataCt, NULL, 0, @Now, @Now
            FROM arm.nrg_te_gasm_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.nrg_te_gasm AS t
                        WHERE t.Freq = s.Freq
                          AND t.Siec = s.Siec
                          AND t.Partner = s.Partner
                          AND t.Unit = s.Unit
                          AND t.Geo = s.Geo
                          AND t.Period = s.Period
                  );

    SET @Inserted = @@ROWCOUNT;

    SELECT @LiveAfter = COUNT(*)
        FROM arm.nrg_te_gasm AS t
        WHERE t.IsDeleted = 0;

    IF (@LiveAfter <> @Staged)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_te_gasm: after the merge ', @LiveAfter, N' row(s) are live but ', @Staged,
                              N' were staged (token ', @LoadToken, N'). Rolled back; nothing changed.');
            THROW 51601, @Msg, 1;
        END

    -- 5. Labels ----------------------------------------------------------------------------------
    UPDATE d
        SET d.PreviousLabelEn = d.LabelEn,
            d.LabelEn = c.LabelEn,
            d.LabelChangedAtUtc = @Now,
            d.Position = c.Position,
            d.IsCurrent = 1,
            d.LastSeenAtUtc = @Now,
            d.ModifiedAtUtc = @Now
        OUTPUT inserted.DimensionId, inserted.Code
            INTO @Relabel (DimensionId, Code)
        FROM arm.DimensionCode AS d
            JOIN @Codes AS c
                ON  c.DimensionId = d.DimensionId
                AND c.Code = d.Code
        WHERE d.DatasetCode = @Dataset
          AND d.LabelEn COLLATE Latin1_General_BIN2 <> c.LabelEn COLLATE Latin1_General_BIN2;

    SET @Relabelled = @@ROWCOUNT;

    UPDATE d
        SET d.ModifiedAtUtc = CASE
                                  WHEN d.IsCurrent = 0 OR d.Position IS NULL OR d.Position <> c.Position THEN @Now
                                  ELSE d.ModifiedAtUtc
                              END,
            d.IsCurrent = 1,
            d.Position = c.Position,
            d.LastSeenAtUtc = @Now
        FROM arm.DimensionCode AS d
            JOIN @Codes AS c
                ON  c.DimensionId = d.DimensionId
                AND c.Code = d.Code
        WHERE d.DatasetCode = @Dataset
          AND d.LabelEn COLLATE Latin1_General_BIN2 = c.LabelEn COLLATE Latin1_General_BIN2;

    INSERT INTO arm.DimensionCode (DatasetCode, DimensionId, Code, LabelEn, Position, IsCurrent, PreviousLabelEn,
                                   LabelChangedAtUtc, FirstSeenAtUtc, LastSeenAtUtc, ModifiedAtUtc)
        SELECT @Dataset, c.DimensionId, c.Code, c.LabelEn, c.Position, 1, NULL, NULL, @Now, @Now, @Now
            FROM @Codes AS c
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.DimensionCode AS d
                        WHERE d.DatasetCode = @Dataset
                          AND d.DimensionId = c.DimensionId
                          AND d.Code = c.Code
                  );

    UPDATE d
        SET d.IsCurrent = 0,
            d.ModifiedAtUtc = @Now
        FROM arm.DimensionCode AS d
        WHERE d.DatasetCode = @Dataset
          AND d.IsCurrent = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM @Codes AS c
                    WHERE c.DimensionId = d.DimensionId
                      AND c.Code = d.Code
              );

    IF (@Relabelled > 0)
        BEGIN
            UPDATE t
                SET t.ModifiedAtUtc = @Now
                FROM arm.nrg_te_gasm AS t
                    LEFT JOIN @Relabel AS r1
                        ON  r1.DimensionId = 'freq'
                        AND r1.Code = t.Freq
                    LEFT JOIN @Relabel AS r2
                        ON  r2.DimensionId = 'siec'
                        AND r2.Code = t.Siec
                    LEFT JOIN @Relabel AS r3
                        ON  r3.DimensionId = 'partner'
                        AND r3.Code = t.Partner
                    LEFT JOIN @Relabel AS r4
                        ON  r4.DimensionId = 'unit'
                        AND r4.Code = t.Unit
                    LEFT JOIN @Relabel AS r5
                        ON  r5.DimensionId = 'geo'
                        AND r5.Code = t.Geo
                WHERE t.IsDeleted = 0
                  AND (   r1.Code IS NOT NULL
                       OR r2.Code IS NOT NULL
                       OR r3.Code IS NOT NULL
                       OR r4.Code IS NOT NULL
                       OR r5.Code IS NOT NULL);

            SET @Touched = @@ROWCOUNT;
        END

    UPDATE sl
        SET sl.PreviousLabelEn = sl.LabelEn,
            sl.LabelEn = x.LabelEn,
            sl.IsCurrent = 1,
            sl.LastSeenAtUtc = @Now,
            sl.ModifiedAtUtc = @Now
        FROM arm.StatusLabel AS sl
            JOIN @StatusLabels AS x
                ON x.Status = sl.Status
        WHERE sl.DatasetCode = @Dataset
          AND sl.LabelEn COLLATE Latin1_General_BIN2 <> x.LabelEn COLLATE Latin1_General_BIN2;

    UPDATE sl
        SET sl.ModifiedAtUtc = CASE
                                   WHEN sl.IsCurrent = 0 THEN @Now
                                   ELSE sl.ModifiedAtUtc
                               END,
            sl.IsCurrent = 1,
            sl.LastSeenAtUtc = @Now
        FROM arm.StatusLabel AS sl
            JOIN @StatusLabels AS x
                ON x.Status = sl.Status
        WHERE sl.DatasetCode = @Dataset
          AND sl.LabelEn COLLATE Latin1_General_BIN2 = x.LabelEn COLLATE Latin1_General_BIN2;

    INSERT INTO arm.StatusLabel (DatasetCode, Status, LabelEn, IsCurrent, PreviousLabelEn, FirstSeenAtUtc, LastSeenAtUtc, ModifiedAtUtc)
        SELECT @Dataset, x.Status, x.LabelEn, 1, NULL, @Now, @Now, @Now
            FROM @StatusLabels AS x
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.StatusLabel AS sl
                        WHERE sl.DatasetCode = @Dataset
                          AND sl.Status = x.Status
                  );

    UPDATE sl
        SET sl.IsCurrent = 0,
            sl.ModifiedAtUtc = @Now
        FROM arm.StatusLabel AS sl
        WHERE sl.DatasetCode = @Dataset
          AND sl.IsCurrent = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM @StatusLabels AS x
                    WHERE x.Status = sl.Status
              );

    -- 6. The loaded release and its audit row ------------------------------------------------
    UPDATE arm.Dataset
        SET TitleEn = ISNULL(@TitleEn, TitleEn),
            DimensionOrder = @DimensionOrder,
            DsdVersion = ISNULL(@DsdVersion, DsdVersion),
            UpdateData = @UpdateDataCt,
            UpdateStructure = @UpdateStructCt,
            ObsCount = @StagedValues,
            StatusOnlyCount = @Staged - @StagedValues,
            PeriodOldest = @PeriodOldest,
            PeriodLatest = @PeriodLatest,
            LoadedAtUtc = @Now,
            ModifiedAtUtc = @Now
        WHERE DatasetCode = @Dataset;

    IF (@@ROWCOUNT = 0)
        BEGIN
            INSERT INTO arm.Dataset (DatasetCode, TitleEn, DimensionOrder, DsdVersion, UpdateData, UpdateStructure, ObsCount,
                                     StatusOnlyCount, PeriodOldest, PeriodLatest, LoadedAtUtc, ModifiedAtUtc)
                VALUES (@Dataset, @TitleEn, @DimensionOrder, @DsdVersion, @UpdateDataCt, @UpdateStructCt, @StagedValues,
                        @Staged - @StagedValues, @PeriodOldest, @PeriodLatest, @Now, @Now);
        END

    INSERT INTO arm.DatasetRelease (DatasetCode, LoadedAtUtc, UpdateData, UpdateStructure, LoadKind, DsdVersion, ObsCount,
                                    StatusOnlyCount, LiveRowsBefore, Inserted, Updated, Revived, TombstonedCell,
                                    TombstonedPeriod, TombstonedCode, Relabelled, LabelTouchedRows, RunId, LoadToken)
        VALUES (@Dataset, @Now, @UpdateDataCt, @UpdateStructCt, @LoadKind, @DsdVersion, @StagedValues,
                @Staged - @StagedValues, @Live, @Inserted, @Updated, @Revived, @WCell,
                @WPeriod, @WCode, @Relabelled, @Touched, @RunId, @LoadToken);

    -- 7. Finish ------------------------------------------------------------------------------------
    DELETE FROM arm.nrg_te_gasm_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned, @Revived AS Revived,
           @Relabelled AS Relabelled, @WCell AS TombstonedCell, @WPeriod AS TombstonedPeriod, @WCode AS TombstonedCode,
           @Touched AS LabelTouchedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_nrg_te_gasmStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.nrg_te_gasm_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- nrg_cb_pem   dimensions freq, siec, unit, geo (+ time). Same contract as
-- arm.usp_Apply_nrg_cb_gasm.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_nrg_cb_pem
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.nrg_cb_pem_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_nrg_cb_pem: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.nrg_cb_pem_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.nrg_cb_pem_Stage (LoadToken, Freq, Siec, Unit, Geo, Period, ObsValue, ObsFlag, ConfStatus)
        SELECT @LoadToken, r.Freq, r.Siec, r.Unit, r.Geo, r.Period, r.ObsValue, r.ObsFlag, r.ConfStatus
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_nrg_cb_pem
    @LoadToken                     UNIQUEIDENTIFIER,
    @ExpectedRows                  INT,
    @ExpectedValues                INT,
    @UpdateData                    DATETIMEOFFSET(0),
    @UpdateStructure               DATETIMEOFFSET(0)      = NULL,
    @PeriodOldest                  DATE,
    @PeriodLatest                  DATE,
    @DsdVersion                    VARCHAR(20)            = NULL,
    @TitleEn                       NVARCHAR(400)          = NULL,
    @Codes                         arm.DimensionCode_Type READONLY,
    @StatusLabels                  arm.StatusLabel_Type   READONLY,
    @LoadKind                      VARCHAR(10)            = 'Release',
    @RunId                         UNIQUEIDENTIFIER       = NULL,
    @MaxDeleteFraction             DECIMAL(9,6)           = 0.01,
    @MaxCellWithdrawFraction       DECIMAL(9,6)           = NULL,
    @MaxStructuralWithdrawFraction DECIMAL(9,6)           = 0.10,
    @ShrinkExempt                  BIT                    = 0,
    @AllowOlderRelease             BIT                    = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Dataset        VARCHAR(20)       = 'nrg_cb_pem',
            @DimensionOrder VARCHAR(200)      = 'freq,siec,unit,geo,time',
            @Now            DATETIME2(3)      = SYSUTCDATETIME(),
            @UpdateDataCt   DATETIMEOFFSET(0),
            @UpdateStructCt DATETIMEOFFSET(0),
            @CellCap        DECIMAL(9,6),
            @StoredData     DATETIMEOFFSET(0),
            @StoredStruct   DATETIMEOFFSET(0),
            @Staged         INT,
            @StagedValues   INT,
            @Live           INT,
            @LiveAfter      INT,
            @WCell          INT               = 0,
            @WPeriod        INT               = 0,
            @WCode          INT               = 0,
            @Inserted       INT               = 0,
            @Updated        INT               = 0,
            @Revived        INT               = 0,
            @Tombstoned     INT               = 0,
            @Relabelled     INT               = 0,
            @Touched        INT               = 0,
            @Lock           INT,
            @Msg            NVARCHAR(2048);

    DECLARE @Dims TABLE (DimensionId VARCHAR(20) NOT NULL PRIMARY KEY);

    DECLARE @Relabel TABLE
    (
        DimensionId VARCHAR(20) NOT NULL,
        Code        VARCHAR(20) NOT NULL,
        PRIMARY KEY (DimensionId, Code)
    );

    INSERT INTO @Dims (DimensionId)
        VALUES ('freq'), ('siec'), ('unit'), ('geo');

    SET @CellCap = ISNULL(@MaxCellWithdrawFraction, @MaxDeleteFraction);
    SET @AllowOlderRelease = ISNULL(@AllowOlderRelease, 0);

    IF (@LoadToken IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @ExpectedValues IS NULL
        OR @ExpectedValues < 0
        OR @ExpectedValues > @ExpectedRows
        OR @UpdateData IS NULL
        OR @PeriodOldest IS NULL
        OR @PeriodLatest IS NULL
        OR @PeriodOldest > @PeriodLatest
        OR DATEPART(DAY, @PeriodOldest) <> 1
        OR DATEPART(DAY, @PeriodLatest) <> 1
        OR @LoadKind IS NULL
        OR @LoadKind NOT IN ('Release', 'Audit', 'Reload')
        OR @CellCap IS NULL
        OR @CellCap < 0
        OR @CellCap > 1
        OR @MaxStructuralWithdrawFraction IS NULL
        OR @MaxStructuralWithdrawFraction < 0
        OR @MaxStructuralWithdrawFraction > 1
        OR ISNULL(@ShrinkExempt, 0) <> 0)
        BEGIN
            THROW 51600, N'arm.usp_Apply_nrg_cb_pem: invalid parameters (token, 0 <= ExpectedValues <= ExpectedRows, UpdateData, and PeriodOldest <= PeriodLatest as first-of-month dates are required; LoadKind Release|Audit|Reload; 0 <= each cap <= 1; ShrinkExempt must be 0). Nothing changed.', 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM @Codes AS c
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Dims AS d
                            WHERE d.DimensionId = c.DimensionId
                    )
        )
        OR EXISTS (
            SELECT 1
                FROM @Dims AS d
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Codes AS c
                            WHERE c.DimensionId = d.DimensionId
                    )
        ))
        BEGIN
            THROW 51600, N'arm.usp_Apply_nrg_cb_pem: @Codes must hold at least one code for each of freq, siec, unit, geo and no other dimension (time is not passed). Nothing changed.', 1;
        END

    SET @UpdateDataCt = @UpdateData AT TIME ZONE 'Central Standard Time';
    SET @UpdateStructCt = @UpdateStructure AT TIME ZONE 'Central Standard Time';

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'Eurostat.arm.nrg_cb_pem.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_nrg_cb_pem: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Assertions ------------------------------------------------------------------------
    SELECT @Staged = COUNT(*),
           @StagedValues = COUNT(s.ObsValue)
        FROM arm.nrg_cb_pem_Stage AS s
        WHERE s.LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows OR @StagedValues <> @ExpectedValues)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_cb_pem: token ', @LoadToken, N' has ', @Staged, N' row(s) / ', @StagedValues,
                              N' value(s) staged but ', @ExpectedRows, N' / ', @ExpectedValues, N' were expected. Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.nrg_cb_pem_Stage AS s
                    LEFT JOIN @Codes AS c1
                        ON  c1.DimensionId = 'freq'
                        AND c1.Code = s.Freq
                    LEFT JOIN @Codes AS c2
                        ON  c2.DimensionId = 'siec'
                        AND c2.Code = s.Siec
                    LEFT JOIN @Codes AS c3
                        ON  c3.DimensionId = 'unit'
                        AND c3.Code = s.Unit
                    LEFT JOIN @Codes AS c4
                        ON  c4.DimensionId = 'geo'
                        AND c4.Code = s.Geo
                WHERE s.LoadToken = @LoadToken
                  AND (   s.Period < @PeriodOldest
                       OR s.Period > @PeriodLatest
                       OR c1.Code IS NULL
                       OR c2.Code IS NULL
                       OR c3.Code IS NULL
                       OR c4.Code IS NULL)
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_cb_pem: a row staged under token ', @LoadToken, N' has a code missing from @Codes or a period outside ',
                              CONVERT(CHAR(7), @PeriodOldest, 23), N'..', CONVERT(CHAR(7), @PeriodLatest, 23), N'. Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Release order -----------------------------------------------------------------------
    SELECT @StoredData = d.UpdateData,
           @StoredStruct = d.UpdateStructure
        FROM arm.Dataset AS d
        WHERE d.DatasetCode = @Dataset;

    IF (@AllowOlderRelease = 0
        AND (   @UpdateData < @StoredData
             OR (@UpdateStructure IS NOT NULL AND @StoredStruct IS NOT NULL AND @UpdateStructure < @StoredStruct)))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_cb_pem: release data=', CONVERT(NVARCHAR(40), @UpdateDataCt, 126),
                              N' struct=', ISNULL(CONVERT(NVARCHAR(40), @UpdateStructCt, 126), N'none'),
                              N' is OLDER than the loaded release (data=', CONVERT(NVARCHAR(40), @StoredData, 126),
                              N' struct=', ISNULL(CONVERT(NVARCHAR(40), @StoredStruct, 126), N'none'), N'). Nothing changed.');
            THROW 51605, @Msg, 1;
        END

    -- 3. Withdrawal guard (§7.5) -------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.nrg_cb_pem AS t
        WHERE t.IsDeleted = 0;

    SELECT @WPeriod = ISNULL(SUM(CASE WHEN w.Reason = 'Period' THEN 1 ELSE 0 END), 0),
           @WCode = ISNULL(SUM(CASE WHEN w.Reason = 'Code' THEN 1 ELSE 0 END), 0),
           @WCell = ISNULL(SUM(CASE WHEN w.Reason = 'Cell' THEN 1 ELSE 0 END), 0)
        FROM (
            SELECT CASE
                       WHEN t.Period < @PeriodOldest OR t.Period > @PeriodLatest THEN 'Period'
                       WHEN c1.Code IS NULL OR c2.Code IS NULL OR c3.Code IS NULL OR c4.Code IS NULL THEN 'Code'
                       ELSE 'Cell'
                   END AS Reason
                FROM arm.nrg_cb_pem AS t
                    LEFT JOIN @Codes AS c1
                        ON  c1.DimensionId = 'freq'
                        AND c1.Code = t.Freq
                    LEFT JOIN @Codes AS c2
                        ON  c2.DimensionId = 'siec'
                        AND c2.Code = t.Siec
                    LEFT JOIN @Codes AS c3
                        ON  c3.DimensionId = 'unit'
                        AND c3.Code = t.Unit
                    LEFT JOIN @Codes AS c4
                        ON  c4.DimensionId = 'geo'
                        AND c4.Code = t.Geo
                WHERE t.IsDeleted = 0
                  AND NOT EXISTS (
                        SELECT 1
                            FROM arm.nrg_cb_pem_Stage AS s
                            WHERE s.LoadToken = @LoadToken
                              AND s.Freq = t.Freq
                              AND s.Siec = t.Siec
                              AND s.Unit = t.Unit
                              AND s.Geo = t.Geo
                              AND s.Period = t.Period
                      )
        ) AS w;

    IF (@Live > 0
        AND (   @Staged = 0
             OR CAST(@WCell AS DECIMAL(19,6)) > @CellCap * @Live
             OR CAST(@WPeriod + @WCode AS DECIMAL(19,6)) > @MaxStructuralWithdrawFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, DatasetCode, TableName, UpdateData, UpdateStructure, LiveRows, StagedRows,
                                               WithdrawCell, WithdrawPeriod, WithdrawCode, MaxCellWithdrawFraction, MaxStructuralWithdrawFraction)
                        VALUES (@LoadToken, @Dataset, N'arm.nrg_cb_pem', @UpdateDataCt, @UpdateStructCt, @Live, @Staged,
                                @WCell, @WPeriod, @WCode, @CellCap, @MaxStructuralWithdrawFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_cb_pem: WITHDRAWAL GUARD: S=', @Live, N' live row(s), ', @Staged, N' staged; the release would tombstone Cell=',
                              @WCell, N' (max ', @CellCap, N' x S), Period=', @WPeriod, N' + Code=', @WCode, N' (max ',
                              @MaxStructuralWithdrawFraction, N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    IF (@Staged = 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51600, N'arm.usp_Apply_nrg_cb_pem: nothing is staged and the table is empty; a Eurostat release always has cells (§4.2). Nothing changed.', 1;
        END

    -- 4a. Tombstone live keys the release no longer has, by class (values are kept) --------
    UPDATE t
        SET t.IsDeleted = 1,
            t.WithdrawnReason = CASE
                                    WHEN t.Period < @PeriodOldest OR t.Period > @PeriodLatest THEN 'Period'
                                    WHEN c1.Code IS NULL OR c2.Code IS NULL OR c3.Code IS NULL OR c4.Code IS NULL THEN 'Code'
                                    ELSE 'Cell'
                                END,
            t.ReleaseUpdatedAt = @UpdateDataCt,
            t.ModifiedAtUtc = @Now
        FROM arm.nrg_cb_pem AS t
            LEFT JOIN @Codes AS c1
                ON  c1.DimensionId = 'freq'
                AND c1.Code = t.Freq
            LEFT JOIN @Codes AS c2
                ON  c2.DimensionId = 'siec'
                AND c2.Code = t.Siec
            LEFT JOIN @Codes AS c3
                ON  c3.DimensionId = 'unit'
                AND c3.Code = t.Unit
            LEFT JOIN @Codes AS c4
                ON  c4.DimensionId = 'geo'
                AND c4.Code = t.Geo
        WHERE t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.nrg_cb_pem_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.Freq = t.Freq
                      AND s.Siec = t.Siec
                      AND s.Unit = t.Unit
                      AND s.Geo = t.Geo
                      AND s.Period = t.Period
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 4b. Update changed rows; revive tombstoned keys the release has again ------------------
    SELECT @Revived = COUNT(*)
        FROM arm.nrg_cb_pem AS t
            JOIN arm.nrg_cb_pem_Stage AS s
                ON  s.Freq = t.Freq
                AND s.Siec = t.Siec
                AND s.Unit = t.Unit
                AND s.Geo = t.Geo
                AND s.Period = t.Period
        WHERE s.LoadToken = @LoadToken
          AND t.IsDeleted = 1;

    UPDATE t
        SET t.ObsValue = s.ObsValue,
            t.ObsFlag = s.ObsFlag,
            t.ConfStatus = s.ConfStatus,
            t.ReleaseUpdatedAt = @UpdateDataCt,
            t.IsDeleted = 0,
            t.WithdrawnReason = NULL,
            t.ModifiedAtUtc = @Now
        FROM arm.nrg_cb_pem AS t
            JOIN arm.nrg_cb_pem_Stage AS s
                ON  s.Freq = t.Freq
                AND s.Siec = t.Siec
                AND s.Unit = t.Unit
                AND s.Geo = t.Geo
                AND s.Period = t.Period
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.ObsValue, s.ObsFlag COLLATE Latin1_General_BIN2, s.ConfStatus COLLATE Latin1_General_BIN2
                    EXCEPT
                    SELECT t.ObsValue, t.ObsFlag, t.ConfStatus
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 4c. Insert new keys ----------------------------------------------------------------------
    INSERT INTO arm.nrg_cb_pem
    (
        Freq, Siec, Unit, Geo, Period, ObsValue, ObsFlag, ConfStatus,
        ReleaseUpdatedAt, WithdrawnReason, IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.Freq, s.Siec, s.Unit, s.Geo, s.Period, s.ObsValue, s.ObsFlag, s.ConfStatus,
               @UpdateDataCt, NULL, 0, @Now, @Now
            FROM arm.nrg_cb_pem_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.nrg_cb_pem AS t
                        WHERE t.Freq = s.Freq
                          AND t.Siec = s.Siec
                          AND t.Unit = s.Unit
                          AND t.Geo = s.Geo
                          AND t.Period = s.Period
                  );

    SET @Inserted = @@ROWCOUNT;

    SELECT @LiveAfter = COUNT(*)
        FROM arm.nrg_cb_pem AS t
        WHERE t.IsDeleted = 0;

    IF (@LiveAfter <> @Staged)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_cb_pem: after the merge ', @LiveAfter, N' row(s) are live but ', @Staged,
                              N' were staged (token ', @LoadToken, N'). Rolled back; nothing changed.');
            THROW 51601, @Msg, 1;
        END

    -- 5. Labels ----------------------------------------------------------------------------------
    UPDATE d
        SET d.PreviousLabelEn = d.LabelEn,
            d.LabelEn = c.LabelEn,
            d.LabelChangedAtUtc = @Now,
            d.Position = c.Position,
            d.IsCurrent = 1,
            d.LastSeenAtUtc = @Now,
            d.ModifiedAtUtc = @Now
        OUTPUT inserted.DimensionId, inserted.Code
            INTO @Relabel (DimensionId, Code)
        FROM arm.DimensionCode AS d
            JOIN @Codes AS c
                ON  c.DimensionId = d.DimensionId
                AND c.Code = d.Code
        WHERE d.DatasetCode = @Dataset
          AND d.LabelEn COLLATE Latin1_General_BIN2 <> c.LabelEn COLLATE Latin1_General_BIN2;

    SET @Relabelled = @@ROWCOUNT;

    UPDATE d
        SET d.ModifiedAtUtc = CASE
                                  WHEN d.IsCurrent = 0 OR d.Position IS NULL OR d.Position <> c.Position THEN @Now
                                  ELSE d.ModifiedAtUtc
                              END,
            d.IsCurrent = 1,
            d.Position = c.Position,
            d.LastSeenAtUtc = @Now
        FROM arm.DimensionCode AS d
            JOIN @Codes AS c
                ON  c.DimensionId = d.DimensionId
                AND c.Code = d.Code
        WHERE d.DatasetCode = @Dataset
          AND d.LabelEn COLLATE Latin1_General_BIN2 = c.LabelEn COLLATE Latin1_General_BIN2;

    INSERT INTO arm.DimensionCode (DatasetCode, DimensionId, Code, LabelEn, Position, IsCurrent, PreviousLabelEn,
                                   LabelChangedAtUtc, FirstSeenAtUtc, LastSeenAtUtc, ModifiedAtUtc)
        SELECT @Dataset, c.DimensionId, c.Code, c.LabelEn, c.Position, 1, NULL, NULL, @Now, @Now, @Now
            FROM @Codes AS c
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.DimensionCode AS d
                        WHERE d.DatasetCode = @Dataset
                          AND d.DimensionId = c.DimensionId
                          AND d.Code = c.Code
                  );

    UPDATE d
        SET d.IsCurrent = 0,
            d.ModifiedAtUtc = @Now
        FROM arm.DimensionCode AS d
        WHERE d.DatasetCode = @Dataset
          AND d.IsCurrent = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM @Codes AS c
                    WHERE c.DimensionId = d.DimensionId
                      AND c.Code = d.Code
              );

    IF (@Relabelled > 0)
        BEGIN
            UPDATE t
                SET t.ModifiedAtUtc = @Now
                FROM arm.nrg_cb_pem AS t
                    LEFT JOIN @Relabel AS r1
                        ON  r1.DimensionId = 'freq'
                        AND r1.Code = t.Freq
                    LEFT JOIN @Relabel AS r2
                        ON  r2.DimensionId = 'siec'
                        AND r2.Code = t.Siec
                    LEFT JOIN @Relabel AS r3
                        ON  r3.DimensionId = 'unit'
                        AND r3.Code = t.Unit
                    LEFT JOIN @Relabel AS r4
                        ON  r4.DimensionId = 'geo'
                        AND r4.Code = t.Geo
                WHERE t.IsDeleted = 0
                  AND (   r1.Code IS NOT NULL
                       OR r2.Code IS NOT NULL
                       OR r3.Code IS NOT NULL
                       OR r4.Code IS NOT NULL);

            SET @Touched = @@ROWCOUNT;
        END

    UPDATE sl
        SET sl.PreviousLabelEn = sl.LabelEn,
            sl.LabelEn = x.LabelEn,
            sl.IsCurrent = 1,
            sl.LastSeenAtUtc = @Now,
            sl.ModifiedAtUtc = @Now
        FROM arm.StatusLabel AS sl
            JOIN @StatusLabels AS x
                ON x.Status = sl.Status
        WHERE sl.DatasetCode = @Dataset
          AND sl.LabelEn COLLATE Latin1_General_BIN2 <> x.LabelEn COLLATE Latin1_General_BIN2;

    UPDATE sl
        SET sl.ModifiedAtUtc = CASE
                                   WHEN sl.IsCurrent = 0 THEN @Now
                                   ELSE sl.ModifiedAtUtc
                               END,
            sl.IsCurrent = 1,
            sl.LastSeenAtUtc = @Now
        FROM arm.StatusLabel AS sl
            JOIN @StatusLabels AS x
                ON x.Status = sl.Status
        WHERE sl.DatasetCode = @Dataset
          AND sl.LabelEn COLLATE Latin1_General_BIN2 = x.LabelEn COLLATE Latin1_General_BIN2;

    INSERT INTO arm.StatusLabel (DatasetCode, Status, LabelEn, IsCurrent, PreviousLabelEn, FirstSeenAtUtc, LastSeenAtUtc, ModifiedAtUtc)
        SELECT @Dataset, x.Status, x.LabelEn, 1, NULL, @Now, @Now, @Now
            FROM @StatusLabels AS x
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.StatusLabel AS sl
                        WHERE sl.DatasetCode = @Dataset
                          AND sl.Status = x.Status
                  );

    UPDATE sl
        SET sl.IsCurrent = 0,
            sl.ModifiedAtUtc = @Now
        FROM arm.StatusLabel AS sl
        WHERE sl.DatasetCode = @Dataset
          AND sl.IsCurrent = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM @StatusLabels AS x
                    WHERE x.Status = sl.Status
              );

    -- 6. The loaded release and its audit row ------------------------------------------------
    UPDATE arm.Dataset
        SET TitleEn = ISNULL(@TitleEn, TitleEn),
            DimensionOrder = @DimensionOrder,
            DsdVersion = ISNULL(@DsdVersion, DsdVersion),
            UpdateData = @UpdateDataCt,
            UpdateStructure = @UpdateStructCt,
            ObsCount = @StagedValues,
            StatusOnlyCount = @Staged - @StagedValues,
            PeriodOldest = @PeriodOldest,
            PeriodLatest = @PeriodLatest,
            LoadedAtUtc = @Now,
            ModifiedAtUtc = @Now
        WHERE DatasetCode = @Dataset;

    IF (@@ROWCOUNT = 0)
        BEGIN
            INSERT INTO arm.Dataset (DatasetCode, TitleEn, DimensionOrder, DsdVersion, UpdateData, UpdateStructure, ObsCount,
                                     StatusOnlyCount, PeriodOldest, PeriodLatest, LoadedAtUtc, ModifiedAtUtc)
                VALUES (@Dataset, @TitleEn, @DimensionOrder, @DsdVersion, @UpdateDataCt, @UpdateStructCt, @StagedValues,
                        @Staged - @StagedValues, @PeriodOldest, @PeriodLatest, @Now, @Now);
        END

    INSERT INTO arm.DatasetRelease (DatasetCode, LoadedAtUtc, UpdateData, UpdateStructure, LoadKind, DsdVersion, ObsCount,
                                    StatusOnlyCount, LiveRowsBefore, Inserted, Updated, Revived, TombstonedCell,
                                    TombstonedPeriod, TombstonedCode, Relabelled, LabelTouchedRows, RunId, LoadToken)
        VALUES (@Dataset, @Now, @UpdateDataCt, @UpdateStructCt, @LoadKind, @DsdVersion, @StagedValues,
                @Staged - @StagedValues, @Live, @Inserted, @Updated, @Revived, @WCell,
                @WPeriod, @WCode, @Relabelled, @Touched, @RunId, @LoadToken);

    -- 7. Finish ------------------------------------------------------------------------------------
    DELETE FROM arm.nrg_cb_pem_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned, @Revived AS Revived,
           @Relabelled AS Relabelled, @WCell AS TombstonedCell, @WPeriod AS TombstonedPeriod, @WCode AS TombstonedCode,
           @Touched AS LabelTouchedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_nrg_cb_pemStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.nrg_cb_pem_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- nrg_chdd_m   dimensions freq, unit, indic_nrg, geo (+ time). Same contract as
-- arm.usp_Apply_nrg_cb_gasm. Its oldest year leaves the window every April (Period class,
-- ~1/46 of the table) and its whole history is recomputed then (updates are never capped).
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_nrg_chdd_m
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.nrg_chdd_m_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_nrg_chdd_m: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.nrg_chdd_m_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.nrg_chdd_m_Stage (LoadToken, Freq, Unit, IndicNrg, Geo, Period, ObsValue, ObsFlag, ConfStatus)
        SELECT @LoadToken, r.Freq, r.Unit, r.IndicNrg, r.Geo, r.Period, r.ObsValue, r.ObsFlag, r.ConfStatus
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_nrg_chdd_m
    @LoadToken                     UNIQUEIDENTIFIER,
    @ExpectedRows                  INT,
    @ExpectedValues                INT,
    @UpdateData                    DATETIMEOFFSET(0),
    @UpdateStructure               DATETIMEOFFSET(0)      = NULL,
    @PeriodOldest                  DATE,
    @PeriodLatest                  DATE,
    @DsdVersion                    VARCHAR(20)            = NULL,
    @TitleEn                       NVARCHAR(400)          = NULL,
    @Codes                         arm.DimensionCode_Type READONLY,
    @StatusLabels                  arm.StatusLabel_Type   READONLY,
    @LoadKind                      VARCHAR(10)            = 'Release',
    @RunId                         UNIQUEIDENTIFIER       = NULL,
    @MaxDeleteFraction             DECIMAL(9,6)           = 0.01,
    @MaxCellWithdrawFraction       DECIMAL(9,6)           = NULL,
    @MaxStructuralWithdrawFraction DECIMAL(9,6)           = 0.10,
    @ShrinkExempt                  BIT                    = 0,
    @AllowOlderRelease             BIT                    = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Dataset        VARCHAR(20)       = 'nrg_chdd_m',
            @DimensionOrder VARCHAR(200)      = 'freq,unit,indic_nrg,geo,time',
            @Now            DATETIME2(3)      = SYSUTCDATETIME(),
            @UpdateDataCt   DATETIMEOFFSET(0),
            @UpdateStructCt DATETIMEOFFSET(0),
            @CellCap        DECIMAL(9,6),
            @StoredData     DATETIMEOFFSET(0),
            @StoredStruct   DATETIMEOFFSET(0),
            @Staged         INT,
            @StagedValues   INT,
            @Live           INT,
            @LiveAfter      INT,
            @WCell          INT               = 0,
            @WPeriod        INT               = 0,
            @WCode          INT               = 0,
            @Inserted       INT               = 0,
            @Updated        INT               = 0,
            @Revived        INT               = 0,
            @Tombstoned     INT               = 0,
            @Relabelled     INT               = 0,
            @Touched        INT               = 0,
            @Lock           INT,
            @Msg            NVARCHAR(2048);

    DECLARE @Dims TABLE (DimensionId VARCHAR(20) NOT NULL PRIMARY KEY);

    DECLARE @Relabel TABLE
    (
        DimensionId VARCHAR(20) NOT NULL,
        Code        VARCHAR(20) NOT NULL,
        PRIMARY KEY (DimensionId, Code)
    );

    INSERT INTO @Dims (DimensionId)
        VALUES ('freq'), ('unit'), ('indic_nrg'), ('geo');

    SET @CellCap = ISNULL(@MaxCellWithdrawFraction, @MaxDeleteFraction);
    SET @AllowOlderRelease = ISNULL(@AllowOlderRelease, 0);

    IF (@LoadToken IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @ExpectedValues IS NULL
        OR @ExpectedValues < 0
        OR @ExpectedValues > @ExpectedRows
        OR @UpdateData IS NULL
        OR @PeriodOldest IS NULL
        OR @PeriodLatest IS NULL
        OR @PeriodOldest > @PeriodLatest
        OR DATEPART(DAY, @PeriodOldest) <> 1
        OR DATEPART(DAY, @PeriodLatest) <> 1
        OR @LoadKind IS NULL
        OR @LoadKind NOT IN ('Release', 'Audit', 'Reload')
        OR @CellCap IS NULL
        OR @CellCap < 0
        OR @CellCap > 1
        OR @MaxStructuralWithdrawFraction IS NULL
        OR @MaxStructuralWithdrawFraction < 0
        OR @MaxStructuralWithdrawFraction > 1
        OR ISNULL(@ShrinkExempt, 0) <> 0)
        BEGIN
            THROW 51600, N'arm.usp_Apply_nrg_chdd_m: invalid parameters (token, 0 <= ExpectedValues <= ExpectedRows, UpdateData, and PeriodOldest <= PeriodLatest as first-of-month dates are required; LoadKind Release|Audit|Reload; 0 <= each cap <= 1; ShrinkExempt must be 0). Nothing changed.', 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM @Codes AS c
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Dims AS d
                            WHERE d.DimensionId = c.DimensionId
                    )
        )
        OR EXISTS (
            SELECT 1
                FROM @Dims AS d
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Codes AS c
                            WHERE c.DimensionId = d.DimensionId
                    )
        ))
        BEGIN
            THROW 51600, N'arm.usp_Apply_nrg_chdd_m: @Codes must hold at least one code for each of freq, unit, indic_nrg, geo and no other dimension (time is not passed). Nothing changed.', 1;
        END

    SET @UpdateDataCt = @UpdateData AT TIME ZONE 'Central Standard Time';
    SET @UpdateStructCt = @UpdateStructure AT TIME ZONE 'Central Standard Time';

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'Eurostat.arm.nrg_chdd_m.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_nrg_chdd_m: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Assertions ------------------------------------------------------------------------
    SELECT @Staged = COUNT(*),
           @StagedValues = COUNT(s.ObsValue)
        FROM arm.nrg_chdd_m_Stage AS s
        WHERE s.LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows OR @StagedValues <> @ExpectedValues)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_chdd_m: token ', @LoadToken, N' has ', @Staged, N' row(s) / ', @StagedValues,
                              N' value(s) staged but ', @ExpectedRows, N' / ', @ExpectedValues, N' were expected. Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.nrg_chdd_m_Stage AS s
                    LEFT JOIN @Codes AS c1
                        ON  c1.DimensionId = 'freq'
                        AND c1.Code = s.Freq
                    LEFT JOIN @Codes AS c2
                        ON  c2.DimensionId = 'unit'
                        AND c2.Code = s.Unit
                    LEFT JOIN @Codes AS c3
                        ON  c3.DimensionId = 'indic_nrg'
                        AND c3.Code = s.IndicNrg
                    LEFT JOIN @Codes AS c4
                        ON  c4.DimensionId = 'geo'
                        AND c4.Code = s.Geo
                WHERE s.LoadToken = @LoadToken
                  AND (   s.Period < @PeriodOldest
                       OR s.Period > @PeriodLatest
                       OR c1.Code IS NULL
                       OR c2.Code IS NULL
                       OR c3.Code IS NULL
                       OR c4.Code IS NULL)
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_chdd_m: a row staged under token ', @LoadToken, N' has a code missing from @Codes or a period outside ',
                              CONVERT(CHAR(7), @PeriodOldest, 23), N'..', CONVERT(CHAR(7), @PeriodLatest, 23), N'. Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Release order -----------------------------------------------------------------------
    SELECT @StoredData = d.UpdateData,
           @StoredStruct = d.UpdateStructure
        FROM arm.Dataset AS d
        WHERE d.DatasetCode = @Dataset;

    IF (@AllowOlderRelease = 0
        AND (   @UpdateData < @StoredData
             OR (@UpdateStructure IS NOT NULL AND @StoredStruct IS NOT NULL AND @UpdateStructure < @StoredStruct)))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_chdd_m: release data=', CONVERT(NVARCHAR(40), @UpdateDataCt, 126),
                              N' struct=', ISNULL(CONVERT(NVARCHAR(40), @UpdateStructCt, 126), N'none'),
                              N' is OLDER than the loaded release (data=', CONVERT(NVARCHAR(40), @StoredData, 126),
                              N' struct=', ISNULL(CONVERT(NVARCHAR(40), @StoredStruct, 126), N'none'), N'). Nothing changed.');
            THROW 51605, @Msg, 1;
        END

    -- 3. Withdrawal guard (§7.5) -------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.nrg_chdd_m AS t
        WHERE t.IsDeleted = 0;

    SELECT @WPeriod = ISNULL(SUM(CASE WHEN w.Reason = 'Period' THEN 1 ELSE 0 END), 0),
           @WCode = ISNULL(SUM(CASE WHEN w.Reason = 'Code' THEN 1 ELSE 0 END), 0),
           @WCell = ISNULL(SUM(CASE WHEN w.Reason = 'Cell' THEN 1 ELSE 0 END), 0)
        FROM (
            SELECT CASE
                       WHEN t.Period < @PeriodOldest OR t.Period > @PeriodLatest THEN 'Period'
                       WHEN c1.Code IS NULL OR c2.Code IS NULL OR c3.Code IS NULL OR c4.Code IS NULL THEN 'Code'
                       ELSE 'Cell'
                   END AS Reason
                FROM arm.nrg_chdd_m AS t
                    LEFT JOIN @Codes AS c1
                        ON  c1.DimensionId = 'freq'
                        AND c1.Code = t.Freq
                    LEFT JOIN @Codes AS c2
                        ON  c2.DimensionId = 'unit'
                        AND c2.Code = t.Unit
                    LEFT JOIN @Codes AS c3
                        ON  c3.DimensionId = 'indic_nrg'
                        AND c3.Code = t.IndicNrg
                    LEFT JOIN @Codes AS c4
                        ON  c4.DimensionId = 'geo'
                        AND c4.Code = t.Geo
                WHERE t.IsDeleted = 0
                  AND NOT EXISTS (
                        SELECT 1
                            FROM arm.nrg_chdd_m_Stage AS s
                            WHERE s.LoadToken = @LoadToken
                              AND s.Freq = t.Freq
                              AND s.Unit = t.Unit
                              AND s.IndicNrg = t.IndicNrg
                              AND s.Geo = t.Geo
                              AND s.Period = t.Period
                      )
        ) AS w;

    IF (@Live > 0
        AND (   @Staged = 0
             OR CAST(@WCell AS DECIMAL(19,6)) > @CellCap * @Live
             OR CAST(@WPeriod + @WCode AS DECIMAL(19,6)) > @MaxStructuralWithdrawFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, DatasetCode, TableName, UpdateData, UpdateStructure, LiveRows, StagedRows,
                                               WithdrawCell, WithdrawPeriod, WithdrawCode, MaxCellWithdrawFraction, MaxStructuralWithdrawFraction)
                        VALUES (@LoadToken, @Dataset, N'arm.nrg_chdd_m', @UpdateDataCt, @UpdateStructCt, @Live, @Staged,
                                @WCell, @WPeriod, @WCode, @CellCap, @MaxStructuralWithdrawFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_chdd_m: WITHDRAWAL GUARD: S=', @Live, N' live row(s), ', @Staged, N' staged; the release would tombstone Cell=',
                              @WCell, N' (max ', @CellCap, N' x S), Period=', @WPeriod, N' + Code=', @WCode, N' (max ',
                              @MaxStructuralWithdrawFraction, N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    IF (@Staged = 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51600, N'arm.usp_Apply_nrg_chdd_m: nothing is staged and the table is empty; a Eurostat release always has cells (§4.2). Nothing changed.', 1;
        END

    -- 4a. Tombstone live keys the release no longer has, by class (values are kept) --------
    UPDATE t
        SET t.IsDeleted = 1,
            t.WithdrawnReason = CASE
                                    WHEN t.Period < @PeriodOldest OR t.Period > @PeriodLatest THEN 'Period'
                                    WHEN c1.Code IS NULL OR c2.Code IS NULL OR c3.Code IS NULL OR c4.Code IS NULL THEN 'Code'
                                    ELSE 'Cell'
                                END,
            t.ReleaseUpdatedAt = @UpdateDataCt,
            t.ModifiedAtUtc = @Now
        FROM arm.nrg_chdd_m AS t
            LEFT JOIN @Codes AS c1
                ON  c1.DimensionId = 'freq'
                AND c1.Code = t.Freq
            LEFT JOIN @Codes AS c2
                ON  c2.DimensionId = 'unit'
                AND c2.Code = t.Unit
            LEFT JOIN @Codes AS c3
                ON  c3.DimensionId = 'indic_nrg'
                AND c3.Code = t.IndicNrg
            LEFT JOIN @Codes AS c4
                ON  c4.DimensionId = 'geo'
                AND c4.Code = t.Geo
        WHERE t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.nrg_chdd_m_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.Freq = t.Freq
                      AND s.Unit = t.Unit
                      AND s.IndicNrg = t.IndicNrg
                      AND s.Geo = t.Geo
                      AND s.Period = t.Period
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 4b. Update changed rows; revive tombstoned keys the release has again ------------------
    SELECT @Revived = COUNT(*)
        FROM arm.nrg_chdd_m AS t
            JOIN arm.nrg_chdd_m_Stage AS s
                ON  s.Freq = t.Freq
                AND s.Unit = t.Unit
                AND s.IndicNrg = t.IndicNrg
                AND s.Geo = t.Geo
                AND s.Period = t.Period
        WHERE s.LoadToken = @LoadToken
          AND t.IsDeleted = 1;

    UPDATE t
        SET t.ObsValue = s.ObsValue,
            t.ObsFlag = s.ObsFlag,
            t.ConfStatus = s.ConfStatus,
            t.ReleaseUpdatedAt = @UpdateDataCt,
            t.IsDeleted = 0,
            t.WithdrawnReason = NULL,
            t.ModifiedAtUtc = @Now
        FROM arm.nrg_chdd_m AS t
            JOIN arm.nrg_chdd_m_Stage AS s
                ON  s.Freq = t.Freq
                AND s.Unit = t.Unit
                AND s.IndicNrg = t.IndicNrg
                AND s.Geo = t.Geo
                AND s.Period = t.Period
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.ObsValue, s.ObsFlag COLLATE Latin1_General_BIN2, s.ConfStatus COLLATE Latin1_General_BIN2
                    EXCEPT
                    SELECT t.ObsValue, t.ObsFlag, t.ConfStatus
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 4c. Insert new keys ----------------------------------------------------------------------
    INSERT INTO arm.nrg_chdd_m
    (
        Freq, Unit, IndicNrg, Geo, Period, ObsValue, ObsFlag, ConfStatus,
        ReleaseUpdatedAt, WithdrawnReason, IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.Freq, s.Unit, s.IndicNrg, s.Geo, s.Period, s.ObsValue, s.ObsFlag, s.ConfStatus,
               @UpdateDataCt, NULL, 0, @Now, @Now
            FROM arm.nrg_chdd_m_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.nrg_chdd_m AS t
                        WHERE t.Freq = s.Freq
                          AND t.Unit = s.Unit
                          AND t.IndicNrg = s.IndicNrg
                          AND t.Geo = s.Geo
                          AND t.Period = s.Period
                  );

    SET @Inserted = @@ROWCOUNT;

    SELECT @LiveAfter = COUNT(*)
        FROM arm.nrg_chdd_m AS t
        WHERE t.IsDeleted = 0;

    IF (@LiveAfter <> @Staged)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_nrg_chdd_m: after the merge ', @LiveAfter, N' row(s) are live but ', @Staged,
                              N' were staged (token ', @LoadToken, N'). Rolled back; nothing changed.');
            THROW 51601, @Msg, 1;
        END

    -- 5. Labels ----------------------------------------------------------------------------------
    UPDATE d
        SET d.PreviousLabelEn = d.LabelEn,
            d.LabelEn = c.LabelEn,
            d.LabelChangedAtUtc = @Now,
            d.Position = c.Position,
            d.IsCurrent = 1,
            d.LastSeenAtUtc = @Now,
            d.ModifiedAtUtc = @Now
        OUTPUT inserted.DimensionId, inserted.Code
            INTO @Relabel (DimensionId, Code)
        FROM arm.DimensionCode AS d
            JOIN @Codes AS c
                ON  c.DimensionId = d.DimensionId
                AND c.Code = d.Code
        WHERE d.DatasetCode = @Dataset
          AND d.LabelEn COLLATE Latin1_General_BIN2 <> c.LabelEn COLLATE Latin1_General_BIN2;

    SET @Relabelled = @@ROWCOUNT;

    UPDATE d
        SET d.ModifiedAtUtc = CASE
                                  WHEN d.IsCurrent = 0 OR d.Position IS NULL OR d.Position <> c.Position THEN @Now
                                  ELSE d.ModifiedAtUtc
                              END,
            d.IsCurrent = 1,
            d.Position = c.Position,
            d.LastSeenAtUtc = @Now
        FROM arm.DimensionCode AS d
            JOIN @Codes AS c
                ON  c.DimensionId = d.DimensionId
                AND c.Code = d.Code
        WHERE d.DatasetCode = @Dataset
          AND d.LabelEn COLLATE Latin1_General_BIN2 = c.LabelEn COLLATE Latin1_General_BIN2;

    INSERT INTO arm.DimensionCode (DatasetCode, DimensionId, Code, LabelEn, Position, IsCurrent, PreviousLabelEn,
                                   LabelChangedAtUtc, FirstSeenAtUtc, LastSeenAtUtc, ModifiedAtUtc)
        SELECT @Dataset, c.DimensionId, c.Code, c.LabelEn, c.Position, 1, NULL, NULL, @Now, @Now, @Now
            FROM @Codes AS c
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.DimensionCode AS d
                        WHERE d.DatasetCode = @Dataset
                          AND d.DimensionId = c.DimensionId
                          AND d.Code = c.Code
                  );

    UPDATE d
        SET d.IsCurrent = 0,
            d.ModifiedAtUtc = @Now
        FROM arm.DimensionCode AS d
        WHERE d.DatasetCode = @Dataset
          AND d.IsCurrent = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM @Codes AS c
                    WHERE c.DimensionId = d.DimensionId
                      AND c.Code = d.Code
              );

    IF (@Relabelled > 0)
        BEGIN
            UPDATE t
                SET t.ModifiedAtUtc = @Now
                FROM arm.nrg_chdd_m AS t
                    LEFT JOIN @Relabel AS r1
                        ON  r1.DimensionId = 'freq'
                        AND r1.Code = t.Freq
                    LEFT JOIN @Relabel AS r2
                        ON  r2.DimensionId = 'unit'
                        AND r2.Code = t.Unit
                    LEFT JOIN @Relabel AS r3
                        ON  r3.DimensionId = 'indic_nrg'
                        AND r3.Code = t.IndicNrg
                    LEFT JOIN @Relabel AS r4
                        ON  r4.DimensionId = 'geo'
                        AND r4.Code = t.Geo
                WHERE t.IsDeleted = 0
                  AND (   r1.Code IS NOT NULL
                       OR r2.Code IS NOT NULL
                       OR r3.Code IS NOT NULL
                       OR r4.Code IS NOT NULL);

            SET @Touched = @@ROWCOUNT;
        END

    UPDATE sl
        SET sl.PreviousLabelEn = sl.LabelEn,
            sl.LabelEn = x.LabelEn,
            sl.IsCurrent = 1,
            sl.LastSeenAtUtc = @Now,
            sl.ModifiedAtUtc = @Now
        FROM arm.StatusLabel AS sl
            JOIN @StatusLabels AS x
                ON x.Status = sl.Status
        WHERE sl.DatasetCode = @Dataset
          AND sl.LabelEn COLLATE Latin1_General_BIN2 <> x.LabelEn COLLATE Latin1_General_BIN2;

    UPDATE sl
        SET sl.ModifiedAtUtc = CASE
                                   WHEN sl.IsCurrent = 0 THEN @Now
                                   ELSE sl.ModifiedAtUtc
                               END,
            sl.IsCurrent = 1,
            sl.LastSeenAtUtc = @Now
        FROM arm.StatusLabel AS sl
            JOIN @StatusLabels AS x
                ON x.Status = sl.Status
        WHERE sl.DatasetCode = @Dataset
          AND sl.LabelEn COLLATE Latin1_General_BIN2 = x.LabelEn COLLATE Latin1_General_BIN2;

    INSERT INTO arm.StatusLabel (DatasetCode, Status, LabelEn, IsCurrent, PreviousLabelEn, FirstSeenAtUtc, LastSeenAtUtc, ModifiedAtUtc)
        SELECT @Dataset, x.Status, x.LabelEn, 1, NULL, @Now, @Now, @Now
            FROM @StatusLabels AS x
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM arm.StatusLabel AS sl
                        WHERE sl.DatasetCode = @Dataset
                          AND sl.Status = x.Status
                  );

    UPDATE sl
        SET sl.IsCurrent = 0,
            sl.ModifiedAtUtc = @Now
        FROM arm.StatusLabel AS sl
        WHERE sl.DatasetCode = @Dataset
          AND sl.IsCurrent = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM @StatusLabels AS x
                    WHERE x.Status = sl.Status
              );

    -- 6. The loaded release and its audit row ------------------------------------------------
    UPDATE arm.Dataset
        SET TitleEn = ISNULL(@TitleEn, TitleEn),
            DimensionOrder = @DimensionOrder,
            DsdVersion = ISNULL(@DsdVersion, DsdVersion),
            UpdateData = @UpdateDataCt,
            UpdateStructure = @UpdateStructCt,
            ObsCount = @StagedValues,
            StatusOnlyCount = @Staged - @StagedValues,
            PeriodOldest = @PeriodOldest,
            PeriodLatest = @PeriodLatest,
            LoadedAtUtc = @Now,
            ModifiedAtUtc = @Now
        WHERE DatasetCode = @Dataset;

    IF (@@ROWCOUNT = 0)
        BEGIN
            INSERT INTO arm.Dataset (DatasetCode, TitleEn, DimensionOrder, DsdVersion, UpdateData, UpdateStructure, ObsCount,
                                     StatusOnlyCount, PeriodOldest, PeriodLatest, LoadedAtUtc, ModifiedAtUtc)
                VALUES (@Dataset, @TitleEn, @DimensionOrder, @DsdVersion, @UpdateDataCt, @UpdateStructCt, @StagedValues,
                        @Staged - @StagedValues, @PeriodOldest, @PeriodLatest, @Now, @Now);
        END

    INSERT INTO arm.DatasetRelease (DatasetCode, LoadedAtUtc, UpdateData, UpdateStructure, LoadKind, DsdVersion, ObsCount,
                                    StatusOnlyCount, LiveRowsBefore, Inserted, Updated, Revived, TombstonedCell,
                                    TombstonedPeriod, TombstonedCode, Relabelled, LabelTouchedRows, RunId, LoadToken)
        VALUES (@Dataset, @Now, @UpdateDataCt, @UpdateStructCt, @LoadKind, @DsdVersion, @StagedValues,
                @Staged - @StagedValues, @Live, @Inserted, @Updated, @Revived, @WCell,
                @WPeriod, @WCode, @Relabelled, @Touched, @RunId, @LoadToken);

    -- 7. Finish ------------------------------------------------------------------------------------
    DELETE FROM arm.nrg_chdd_m_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned, @Revived AS Revived,
           @Relabelled AS Relabelled, @WCell AS TombstonedCell, @WPeriod AS TombstonedPeriod, @WCode AS TombstonedCode,
           @Touched AS LabelTouchedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_nrg_chdd_mStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.nrg_chdd_m_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- arm.usp_ValidateLoad - bounded post-run checks (design §8.3; the Criterion rule). It never
-- fails a run. Each check reads at most one fact table once (<= ~2.7M rows); give the caller a
-- 300 s command timeout. The token-lag check (probe token vs arm.Dataset) is C#, not here.
--   1. Per dataset: live valued rows = arm.Dataset.ObsCount and live status-only rows =
--      StatusOnlyCount (a dataset never loaded is INFO, live rows without a Dataset row WARN).
--   2. Per dataset: every live row's codes have a CURRENT label in arm.DimensionCode.
--   3. Stage: tokens older than StaleStageHours never applied or discarded (guard keeps are
--      reported separately), and withdrawal-guard trips in that window.
-- Returns (Severity, Check, Detail).
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateLoad
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DECLARE @StaleBefore DATETIME2(3) = DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME()),
            @Valued      INT,
            @StatusOnly  INT,
            @NoLabel     INT;

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    DECLARE @Live TABLE
    (
        DatasetCode VARCHAR(20) NOT NULL PRIMARY KEY,
        Valued      INT         NOT NULL,
        StatusOnly  INT         NOT NULL,
        NoLabel     INT         NOT NULL
    );

    -- ---- live counts and label coverage, one dataset at a time ------------------------------
    SELECT @Valued = ISNULL(SUM(CASE WHEN t.ObsValue IS NOT NULL THEN 1 ELSE 0 END), 0),
           @StatusOnly = ISNULL(SUM(CASE WHEN t.ObsValue IS NULL THEN 1 ELSE 0 END), 0)
        FROM arm.nrg_cb_gasm AS t
        WHERE t.IsDeleted = 0;

    SELECT @NoLabel = COUNT(*)
        FROM arm.nrg_cb_gasm AS t
            LEFT JOIN arm.DimensionCode AS d1
                ON  d1.DatasetCode = 'nrg_cb_gasm'
                AND d1.DimensionId = 'freq'
                AND d1.Code = t.Freq
                AND d1.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d2
                ON  d2.DatasetCode = 'nrg_cb_gasm'
                AND d2.DimensionId = 'nrg_bal'
                AND d2.Code = t.NrgBal
                AND d2.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d3
                ON  d3.DatasetCode = 'nrg_cb_gasm'
                AND d3.DimensionId = 'siec'
                AND d3.Code = t.Siec
                AND d3.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d4
                ON  d4.DatasetCode = 'nrg_cb_gasm'
                AND d4.DimensionId = 'unit'
                AND d4.Code = t.Unit
                AND d4.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d5
                ON  d5.DatasetCode = 'nrg_cb_gasm'
                AND d5.DimensionId = 'geo'
                AND d5.Code = t.Geo
                AND d5.IsCurrent = 1
        WHERE t.IsDeleted = 0
          AND (d1.Code IS NULL OR d2.Code IS NULL OR d3.Code IS NULL OR d4.Code IS NULL OR d5.Code IS NULL);

    INSERT INTO @Live (DatasetCode, Valued, StatusOnly, NoLabel)
        VALUES ('nrg_cb_gasm', @Valued, @StatusOnly, @NoLabel);

    SELECT @Valued = ISNULL(SUM(CASE WHEN t.ObsValue IS NOT NULL THEN 1 ELSE 0 END), 0),
           @StatusOnly = ISNULL(SUM(CASE WHEN t.ObsValue IS NULL THEN 1 ELSE 0 END), 0)
        FROM arm.nrg_ti_gasm AS t
        WHERE t.IsDeleted = 0;

    SELECT @NoLabel = COUNT(*)
        FROM arm.nrg_ti_gasm AS t
            LEFT JOIN arm.DimensionCode AS d1
                ON  d1.DatasetCode = 'nrg_ti_gasm'
                AND d1.DimensionId = 'freq'
                AND d1.Code = t.Freq
                AND d1.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d2
                ON  d2.DatasetCode = 'nrg_ti_gasm'
                AND d2.DimensionId = 'siec'
                AND d2.Code = t.Siec
                AND d2.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d3
                ON  d3.DatasetCode = 'nrg_ti_gasm'
                AND d3.DimensionId = 'partner'
                AND d3.Code = t.Partner
                AND d3.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d4
                ON  d4.DatasetCode = 'nrg_ti_gasm'
                AND d4.DimensionId = 'unit'
                AND d4.Code = t.Unit
                AND d4.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d5
                ON  d5.DatasetCode = 'nrg_ti_gasm'
                AND d5.DimensionId = 'geo'
                AND d5.Code = t.Geo
                AND d5.IsCurrent = 1
        WHERE t.IsDeleted = 0
          AND (d1.Code IS NULL OR d2.Code IS NULL OR d3.Code IS NULL OR d4.Code IS NULL OR d5.Code IS NULL);

    INSERT INTO @Live (DatasetCode, Valued, StatusOnly, NoLabel)
        VALUES ('nrg_ti_gasm', @Valued, @StatusOnly, @NoLabel);

    SELECT @Valued = ISNULL(SUM(CASE WHEN t.ObsValue IS NOT NULL THEN 1 ELSE 0 END), 0),
           @StatusOnly = ISNULL(SUM(CASE WHEN t.ObsValue IS NULL THEN 1 ELSE 0 END), 0)
        FROM arm.nrg_te_gasm AS t
        WHERE t.IsDeleted = 0;

    SELECT @NoLabel = COUNT(*)
        FROM arm.nrg_te_gasm AS t
            LEFT JOIN arm.DimensionCode AS d1
                ON  d1.DatasetCode = 'nrg_te_gasm'
                AND d1.DimensionId = 'freq'
                AND d1.Code = t.Freq
                AND d1.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d2
                ON  d2.DatasetCode = 'nrg_te_gasm'
                AND d2.DimensionId = 'siec'
                AND d2.Code = t.Siec
                AND d2.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d3
                ON  d3.DatasetCode = 'nrg_te_gasm'
                AND d3.DimensionId = 'partner'
                AND d3.Code = t.Partner
                AND d3.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d4
                ON  d4.DatasetCode = 'nrg_te_gasm'
                AND d4.DimensionId = 'unit'
                AND d4.Code = t.Unit
                AND d4.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d5
                ON  d5.DatasetCode = 'nrg_te_gasm'
                AND d5.DimensionId = 'geo'
                AND d5.Code = t.Geo
                AND d5.IsCurrent = 1
        WHERE t.IsDeleted = 0
          AND (d1.Code IS NULL OR d2.Code IS NULL OR d3.Code IS NULL OR d4.Code IS NULL OR d5.Code IS NULL);

    INSERT INTO @Live (DatasetCode, Valued, StatusOnly, NoLabel)
        VALUES ('nrg_te_gasm', @Valued, @StatusOnly, @NoLabel);

    SELECT @Valued = ISNULL(SUM(CASE WHEN t.ObsValue IS NOT NULL THEN 1 ELSE 0 END), 0),
           @StatusOnly = ISNULL(SUM(CASE WHEN t.ObsValue IS NULL THEN 1 ELSE 0 END), 0)
        FROM arm.nrg_cb_pem AS t
        WHERE t.IsDeleted = 0;

    SELECT @NoLabel = COUNT(*)
        FROM arm.nrg_cb_pem AS t
            LEFT JOIN arm.DimensionCode AS d1
                ON  d1.DatasetCode = 'nrg_cb_pem'
                AND d1.DimensionId = 'freq'
                AND d1.Code = t.Freq
                AND d1.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d2
                ON  d2.DatasetCode = 'nrg_cb_pem'
                AND d2.DimensionId = 'siec'
                AND d2.Code = t.Siec
                AND d2.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d3
                ON  d3.DatasetCode = 'nrg_cb_pem'
                AND d3.DimensionId = 'unit'
                AND d3.Code = t.Unit
                AND d3.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d4
                ON  d4.DatasetCode = 'nrg_cb_pem'
                AND d4.DimensionId = 'geo'
                AND d4.Code = t.Geo
                AND d4.IsCurrent = 1
        WHERE t.IsDeleted = 0
          AND (d1.Code IS NULL OR d2.Code IS NULL OR d3.Code IS NULL OR d4.Code IS NULL);

    INSERT INTO @Live (DatasetCode, Valued, StatusOnly, NoLabel)
        VALUES ('nrg_cb_pem', @Valued, @StatusOnly, @NoLabel);

    SELECT @Valued = ISNULL(SUM(CASE WHEN t.ObsValue IS NOT NULL THEN 1 ELSE 0 END), 0),
           @StatusOnly = ISNULL(SUM(CASE WHEN t.ObsValue IS NULL THEN 1 ELSE 0 END), 0)
        FROM arm.nrg_chdd_m AS t
        WHERE t.IsDeleted = 0;

    SELECT @NoLabel = COUNT(*)
        FROM arm.nrg_chdd_m AS t
            LEFT JOIN arm.DimensionCode AS d1
                ON  d1.DatasetCode = 'nrg_chdd_m'
                AND d1.DimensionId = 'freq'
                AND d1.Code = t.Freq
                AND d1.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d2
                ON  d2.DatasetCode = 'nrg_chdd_m'
                AND d2.DimensionId = 'unit'
                AND d2.Code = t.Unit
                AND d2.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d3
                ON  d3.DatasetCode = 'nrg_chdd_m'
                AND d3.DimensionId = 'indic_nrg'
                AND d3.Code = t.IndicNrg
                AND d3.IsCurrent = 1
            LEFT JOIN arm.DimensionCode AS d4
                ON  d4.DatasetCode = 'nrg_chdd_m'
                AND d4.DimensionId = 'geo'
                AND d4.Code = t.Geo
                AND d4.IsCurrent = 1
        WHERE t.IsDeleted = 0
          AND (d1.Code IS NULL OR d2.Code IS NULL OR d3.Code IS NULL OR d4.Code IS NULL);

    INSERT INTO @Live (DatasetCode, Valued, StatusOnly, NoLabel)
        VALUES ('nrg_chdd_m', @Valued, @StatusOnly, @NoLabel);

    -- ---- 1. counts against the loaded release ----------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'NotLoadedYet',
               CONCAT(l.DatasetCode, N': no release has been applied yet.')
            FROM @Live AS l
                LEFT JOIN arm.Dataset AS d
                    ON d.DatasetCode = l.DatasetCode
            WHERE d.DatasetCode IS NULL
              AND l.Valued + l.StatusOnly = 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'DatasetRowMissing',
               CONCAT(l.DatasetCode, N': ', l.Valued + l.StatusOnly, N' live row(s) but no arm.Dataset row.')
            FROM @Live AS l
                LEFT JOIN arm.Dataset AS d
                    ON d.DatasetCode = l.DatasetCode
            WHERE d.DatasetCode IS NULL
              AND l.Valued + l.StatusOnly > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'LiveCountMismatch',
               CONCAT(l.DatasetCode, N': ', l.Valued, N' live valued / ', l.StatusOnly, N' live status-only row(s); the loaded release (data ',
                      CONVERT(NVARCHAR(40), d.UpdateData, 126), N') has ObsCount ', d.ObsCount, N' / StatusOnlyCount ', d.StatusOnlyCount, N'.')
            FROM @Live AS l
                JOIN arm.Dataset AS d
                    ON d.DatasetCode = l.DatasetCode
            WHERE l.Valued <> d.ObsCount
               OR l.StatusOnly <> d.StatusOnlyCount;

    -- ---- 2. label coverage ---------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'LiveCodeWithoutLabel',
               CONCAT(l.DatasetCode, N': ', l.NoLabel, N' live row(s) carry a code with no current label in arm.DimensionCode; Mako.DLP.merge_eurostat refuses such rows.')
            FROM @Live AS l
            WHERE l.NoLabel > 0;

    -- ---- 3. stage tokens and withdrawal-guard trips --------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(x.TableName, N': ', x.Tokens, N' token(s) staged before ', CONVERT(CHAR(19), @StaleBefore, 120),
                      N' UTC were never applied or discarded.')
            FROM (
                SELECT N'arm.nrg_cb_gasm_Stage' AS TableName, COUNT(DISTINCT s.LoadToken) AS Tokens
                    FROM arm.nrg_cb_gasm_Stage AS s
                    WHERE s.StagedAt < @StaleBefore
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.StageHold AS h
                                WHERE h.LoadToken = s.LoadToken
                          )
                UNION ALL
                SELECT N'arm.nrg_ti_gasm_Stage', COUNT(DISTINCT s.LoadToken)
                    FROM arm.nrg_ti_gasm_Stage AS s
                    WHERE s.StagedAt < @StaleBefore
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.StageHold AS h
                                WHERE h.LoadToken = s.LoadToken
                          )
                UNION ALL
                SELECT N'arm.nrg_te_gasm_Stage', COUNT(DISTINCT s.LoadToken)
                    FROM arm.nrg_te_gasm_Stage AS s
                    WHERE s.StagedAt < @StaleBefore
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.StageHold AS h
                                WHERE h.LoadToken = s.LoadToken
                          )
                UNION ALL
                SELECT N'arm.nrg_cb_pem_Stage', COUNT(DISTINCT s.LoadToken)
                    FROM arm.nrg_cb_pem_Stage AS s
                    WHERE s.StagedAt < @StaleBefore
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.StageHold AS h
                                WHERE h.LoadToken = s.LoadToken
                          )
                UNION ALL
                SELECT N'arm.nrg_chdd_m_Stage', COUNT(DISTINCT s.LoadToken)
                    FROM arm.nrg_chdd_m_Stage AS s
                    WHERE s.StagedAt < @StaleBefore
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.StageHold AS h
                                WHERE h.LoadToken = s.LoadToken
                          )
            ) AS x
            WHERE x.Tokens > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'WithdrawalGuardTrip',
               LEFT(CONCAT(h.TableName, N' release data=', CONVERT(NVARCHAR(40), h.UpdateData, 126), N': S=', h.LiveRows,
                           N' staged=', h.StagedRows, N' Cell=', h.WithdrawCell, N' (max ', h.MaxCellWithdrawFraction,
                           N' x S) Period=', h.WithdrawPeriod, N' Code=', h.WithdrawCode, N' (max ', h.MaxStructuralWithdrawFraction,
                           N' x S); token ', CONVERT(NVARCHAR(36), h.LoadToken), N' held ', CONVERT(CHAR(19), h.HeldAtUtc, 120), N' UTC'), 400)
            FROM arm.StageHold AS h
            WHERE h.HeldAtUtc >= @StaleBefore;

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity DESC, f.Check_;
END
GO

-- =====================================================================================
-- arm.usp_ValidateIntegrity - full checks, on demand only (nothing calls it per run). Same
-- (Severity, Check, Detail) shape. Counts are exact; @MaxExamples caps only the examples.
--   * period contiguity per series: series whose live periods have gaps between their first
--     and last month (INFO: the cubes are sparse, so gaps are expected; a NEW gap pattern
--     after a release is worth a look);
--   * tombstones per dataset and class;
--   * label history: renamed codes, codes no longer current, status labels no longer current;
--   * stage tokens present, and releases applied per dataset.
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateIntegrity
    @MaxExamples INT = 20
AS
BEGIN
    SET NOCOUNT ON;

    IF (@MaxExamples IS NULL OR @MaxExamples < 1)
        BEGIN
            SET @MaxExamples = 20;
        END

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    DECLARE @Gaps TABLE
    (
        DatasetCode VARCHAR(20)   NOT NULL,
        SeriesKey   NVARCHAR(200) NOT NULL,
        Gaps        INT           NOT NULL
    );

    -- ---- period contiguity per series -----------------------------------------------------------
    INSERT INTO @Gaps (DatasetCode, SeriesKey, Gaps)
        SELECT 'nrg_cb_gasm', CONCAT(g.Freq, N'.', g.NrgBal, N'.', g.Siec, N'.', g.Unit, N'.', g.Geo),
               SUM(CASE WHEN g.Step > 1 THEN 1 ELSE 0 END)
            FROM (
                SELECT t.Freq, t.NrgBal, t.Siec, t.Unit, t.Geo,
                       DATEDIFF(MONTH, LAG(t.Period) OVER (PARTITION BY t.Freq, t.NrgBal, t.Siec, t.Unit, t.Geo ORDER BY t.Period), t.Period) AS Step
                    FROM arm.nrg_cb_gasm AS t
                    WHERE t.IsDeleted = 0
            ) AS g
            GROUP BY g.Freq, g.NrgBal, g.Siec, g.Unit, g.Geo
            HAVING SUM(CASE WHEN g.Step > 1 THEN 1 ELSE 0 END) > 0;

    INSERT INTO @Gaps (DatasetCode, SeriesKey, Gaps)
        SELECT 'nrg_ti_gasm', CONCAT(g.Freq, N'.', g.Siec, N'.', g.Partner, N'.', g.Unit, N'.', g.Geo),
               SUM(CASE WHEN g.Step > 1 THEN 1 ELSE 0 END)
            FROM (
                SELECT t.Freq, t.Siec, t.Partner, t.Unit, t.Geo,
                       DATEDIFF(MONTH, LAG(t.Period) OVER (PARTITION BY t.Freq, t.Siec, t.Partner, t.Unit, t.Geo ORDER BY t.Period), t.Period) AS Step
                    FROM arm.nrg_ti_gasm AS t
                    WHERE t.IsDeleted = 0
            ) AS g
            GROUP BY g.Freq, g.Siec, g.Partner, g.Unit, g.Geo
            HAVING SUM(CASE WHEN g.Step > 1 THEN 1 ELSE 0 END) > 0;

    INSERT INTO @Gaps (DatasetCode, SeriesKey, Gaps)
        SELECT 'nrg_te_gasm', CONCAT(g.Freq, N'.', g.Siec, N'.', g.Partner, N'.', g.Unit, N'.', g.Geo),
               SUM(CASE WHEN g.Step > 1 THEN 1 ELSE 0 END)
            FROM (
                SELECT t.Freq, t.Siec, t.Partner, t.Unit, t.Geo,
                       DATEDIFF(MONTH, LAG(t.Period) OVER (PARTITION BY t.Freq, t.Siec, t.Partner, t.Unit, t.Geo ORDER BY t.Period), t.Period) AS Step
                    FROM arm.nrg_te_gasm AS t
                    WHERE t.IsDeleted = 0
            ) AS g
            GROUP BY g.Freq, g.Siec, g.Partner, g.Unit, g.Geo
            HAVING SUM(CASE WHEN g.Step > 1 THEN 1 ELSE 0 END) > 0;

    INSERT INTO @Gaps (DatasetCode, SeriesKey, Gaps)
        SELECT 'nrg_cb_pem', CONCAT(g.Freq, N'.', g.Siec, N'.', g.Unit, N'.', g.Geo),
               SUM(CASE WHEN g.Step > 1 THEN 1 ELSE 0 END)
            FROM (
                SELECT t.Freq, t.Siec, t.Unit, t.Geo,
                       DATEDIFF(MONTH, LAG(t.Period) OVER (PARTITION BY t.Freq, t.Siec, t.Unit, t.Geo ORDER BY t.Period), t.Period) AS Step
                    FROM arm.nrg_cb_pem AS t
                    WHERE t.IsDeleted = 0
            ) AS g
            GROUP BY g.Freq, g.Siec, g.Unit, g.Geo
            HAVING SUM(CASE WHEN g.Step > 1 THEN 1 ELSE 0 END) > 0;

    INSERT INTO @Gaps (DatasetCode, SeriesKey, Gaps)
        SELECT 'nrg_chdd_m', CONCAT(g.Freq, N'.', g.Unit, N'.', g.IndicNrg, N'.', g.Geo),
               SUM(CASE WHEN g.Step > 1 THEN 1 ELSE 0 END)
            FROM (
                SELECT t.Freq, t.Unit, t.IndicNrg, t.Geo,
                       DATEDIFF(MONTH, LAG(t.Period) OVER (PARTITION BY t.Freq, t.Unit, t.IndicNrg, t.Geo ORDER BY t.Period), t.Period) AS Step
                    FROM arm.nrg_chdd_m AS t
                    WHERE t.IsDeleted = 0
            ) AS g
            GROUP BY g.Freq, g.Unit, g.IndicNrg, g.Geo
            HAVING SUM(CASE WHEN g.Step > 1 THEN 1 ELSE 0 END) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'PeriodGaps',
               LEFT(CONCAT(a.DatasetCode, N': ', a.Series, N' series have gaps between their first and last live period (', a.GapCount,
                           N' gap(s); sparse cubes have gaps). Examples (series=gaps): ', x.Examples), 400)
            FROM (
                SELECT g.DatasetCode, COUNT(*) AS Series, SUM(g.Gaps) AS GapCount
                    FROM @Gaps AS g
                    GROUP BY g.DatasetCode
            ) AS a
                CROSS APPLY (
                    SELECT STRING_AGG(CONCAT(e.SeriesKey, N'=', e.Gaps), N', ') AS Examples
                        FROM (
                            SELECT TOP (@MaxExamples) g.SeriesKey, g.Gaps
                                FROM @Gaps AS g
                                WHERE g.DatasetCode = a.DatasetCode
                                ORDER BY g.Gaps DESC, g.SeriesKey
                        ) AS e
                ) AS x;

    -- ---- tombstones by class -------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'Tombstones',
               CONCAT(x.DatasetCode, N': ', SUM(x.N), N' tombstoned row(s) - Cell ', SUM(CASE WHEN x.WithdrawnReason = 'Cell' THEN x.N ELSE 0 END),
                      N', Period ', SUM(CASE WHEN x.WithdrawnReason = 'Period' THEN x.N ELSE 0 END),
                      N', Code ', SUM(CASE WHEN x.WithdrawnReason = 'Code' THEN x.N ELSE 0 END), N'.')
            FROM (
                SELECT 'nrg_cb_gasm' AS DatasetCode, t.WithdrawnReason, COUNT(*) AS N
                    FROM arm.nrg_cb_gasm AS t
                    WHERE t.IsDeleted = 1
                    GROUP BY t.WithdrawnReason
                UNION ALL
                SELECT 'nrg_ti_gasm', t.WithdrawnReason, COUNT(*)
                    FROM arm.nrg_ti_gasm AS t
                    WHERE t.IsDeleted = 1
                    GROUP BY t.WithdrawnReason
                UNION ALL
                SELECT 'nrg_te_gasm', t.WithdrawnReason, COUNT(*)
                    FROM arm.nrg_te_gasm AS t
                    WHERE t.IsDeleted = 1
                    GROUP BY t.WithdrawnReason
                UNION ALL
                SELECT 'nrg_cb_pem', t.WithdrawnReason, COUNT(*)
                    FROM arm.nrg_cb_pem AS t
                    WHERE t.IsDeleted = 1
                    GROUP BY t.WithdrawnReason
                UNION ALL
                SELECT 'nrg_chdd_m', t.WithdrawnReason, COUNT(*)
                    FROM arm.nrg_chdd_m AS t
                    WHERE t.IsDeleted = 1
                    GROUP BY t.WithdrawnReason
            ) AS x
            GROUP BY x.DatasetCode;

    -- ---- label history -----------------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'RenamedCodes',
               LEFT(CONCAT(a.DatasetCode, N': ', a.N, N' code(s) renamed. Examples: ', x.Examples), 400)
            FROM (
                SELECT d.DatasetCode, COUNT(*) AS N
                    FROM arm.DimensionCode AS d
                    WHERE d.PreviousLabelEn IS NOT NULL
                    GROUP BY d.DatasetCode
            ) AS a
                CROSS APPLY (
                    SELECT STRING_AGG(CONCAT(e.DimensionId, N'=', e.Code, N' "', e.PreviousLabelEn, N'" -> "', e.LabelEn, N'" (',
                                             CONVERT(CHAR(10), e.LabelChangedAtUtc, 23), N')'), N'; ') AS Examples
                        FROM (
                            SELECT TOP (@MaxExamples) d.DimensionId, d.Code, d.PreviousLabelEn, d.LabelEn, d.LabelChangedAtUtc
                                FROM arm.DimensionCode AS d
                                WHERE d.DatasetCode = a.DatasetCode
                                  AND d.PreviousLabelEn IS NOT NULL
                                ORDER BY d.LabelChangedAtUtc DESC
                        ) AS e
                ) AS x;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'CodesNotCurrent',
               LEFT(CONCAT(a.DatasetCode, N': ', a.N, N' code(s) no longer in the dataset. Examples: ', x.Examples), 400)
            FROM (
                SELECT d.DatasetCode, COUNT(*) AS N
                    FROM arm.DimensionCode AS d
                    WHERE d.IsCurrent = 0
                    GROUP BY d.DatasetCode
            ) AS a
                CROSS APPLY (
                    SELECT STRING_AGG(CONCAT(e.DimensionId, N'=', e.Code, N' (last seen ', CONVERT(CHAR(10), e.LastSeenAtUtc, 23), N')'), N'; ') AS Examples
                        FROM (
                            SELECT TOP (@MaxExamples) d.DimensionId, d.Code, d.LastSeenAtUtc
                                FROM arm.DimensionCode AS d
                                WHERE d.DatasetCode = a.DatasetCode
                                  AND d.IsCurrent = 0
                                ORDER BY d.LastSeenAtUtc DESC
                        ) AS e
                ) AS x;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'StatusLabelsNotCurrent',
               LEFT(CONCAT(sl.DatasetCode, N': ', COUNT(*), N' status label(s) no longer published: ',
                           STRING_AGG(sl.Status, ', ')), 400)   -- Status is VARCHAR: an N'' separator fails (Msg 8116)
            FROM arm.StatusLabel AS sl
            WHERE sl.IsCurrent = 0
            GROUP BY sl.DatasetCode;

    -- ---- stage and releases --------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'StageTokens',
               CONCAT(N'Stage tokens present: nrg_cb_gasm ', a.N, N', nrg_ti_gasm ', b.N, N', nrg_te_gasm ', c.N,
                      N', nrg_cb_pem ', d.N, N', nrg_chdd_m ', e.N, N'.')
            FROM (
                SELECT COUNT(DISTINCT s.LoadToken) AS N
                    FROM arm.nrg_cb_gasm_Stage AS s
            ) AS a
                CROSS JOIN (
                    SELECT COUNT(DISTINCT s.LoadToken) AS N
                        FROM arm.nrg_ti_gasm_Stage AS s
                ) AS b
                CROSS JOIN (
                    SELECT COUNT(DISTINCT s.LoadToken) AS N
                        FROM arm.nrg_te_gasm_Stage AS s
                ) AS c
                CROSS JOIN (
                    SELECT COUNT(DISTINCT s.LoadToken) AS N
                        FROM arm.nrg_cb_pem_Stage AS s
                ) AS d
                CROSS JOIN (
                    SELECT COUNT(DISTINCT s.LoadToken) AS N
                        FROM arm.nrg_chdd_m_Stage AS s
                ) AS e;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'Releases',
               CONCAT(r.DatasetCode, N': ', COUNT(*), N' apply(s) recorded, the last at ', CONVERT(CHAR(19), MAX(r.LoadedAtUtc), 120),
                      N' UTC; ', SUM(CASE WHEN r.LoadKind = 'Audit' AND r.Inserted + r.Updated + r.TombstonedCell + r.TombstonedPeriod + r.TombstonedCode > 0 THEN 1 ELSE 0 END),
                      N' audit(s) found changes under an unchanged token.')
            FROM arm.DatasetRelease AS r
            GROUP BY r.DatasetCode;

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity DESC, f.Check_;
END
GO
