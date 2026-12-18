USE [ERCOT];
GO

-- =====================================================================================
-- ERCOT 003 - time-rule functions, stage/apply/discard procedures, the Mako-shaped views,
--             the consumer views and the validators
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database ERCOT.
-- WHAT IT CHANGES  CREATE OR ALTER of (all in [arm]):
--                    fn_CentralLabelEnd, fn_CentralInstant   the §3.2 rules (inline TVFs)
--                    usp_RecordArchiveDocuments            §8.5 provenance (called by applies)
--                    usp_Stage_<T>, usp_Apply_<T>, usp_Discard_<T>Stage  for the 13 data tables
--                    fn_Mako_<X> (5) + vw_Mako_<X> (13)    R4: the ONLY place arm->Mako rules live
--                    vw_<T> (13)                           consumer views with Central instants
--                    usp_ValidateLoad                      bounded post-run checks 1-8 (§8.7)
--                    usp_ValidateIntegrity                 full-range checks, on demand only
-- ORDER (§10)      Step 2, after 001 and 002.
-- RE-RUNNABLE      CREATE OR ALTER throughout; permissions are kept. Each fn_Mako_<X> is
--                  created before the vw_Mako_<X> that selects from it, so a re-run refreshes
--                  the view's metadata.
-- REVERT           Re-run the previous version of this file, or 999 to drop everything.
--
-- Apply families (§7.4). Every apply is ONE transaction, XACT_ABORT ON, under an exclusive
-- applock 'ERCOT.arm.<T>.Apply' (120 s), and stamps ModifiedAtUtc with the time the lock was
-- GRANTED, so a stamp precedes its commit by at most the apply's own duration (the merge
-- procs' 60-minute look-back covers it).
--   Day mirror     ActualSystemLoad (@OperatingDay), DamSettlementPointPrice and DamHourlyLmp
--                  (@DeliveryDate), RtmHubZonePrice / DamHubZonePrice (@Year + document),
--                  PriceCorrection / ScedPriceCorrection (correction-time window, or the
--                  delivery-date fallback of §5.8). Insert new keys, update changed values
--                  (NULL-safe EXCEPT; Source/ArchiveDocId/DocId provenance excluded from the
--                  comparison), revive tombstones, and tombstone live keys not staged ONLY
--                  within @MaxDeleteFraction x live rows. The loader passes 0, so ANY
--                  would-be tombstone raises 51603 and keeps the stage (guard 0).
--   Vintage upsert LoadForecastWeatherZone, LoadForecastStudyArea, WindPowerForecast,
--                  SolarPowerForecast (@PostedFrom/@PostedTo), ScedLmp (@ScedFrom/@ScedTo),
--                  FuelMix (@LastUpdated). Insert new keys, update changed values, revive;
--                  NEVER tombstone. @MaxDeleteFraction / @ShrinkExempt are accepted for the P1
--                  contract and ignored (the TCEnergy DOP precedent).
-- Scope bounding: EVERY statement that reads or writes a target table (shrink-guard counts,
-- tombstone, update/revive JOIN, insert NOT EXISTS) carries the scope predicate on BOTH the
-- target and the stage side, in addition to the key correlation: @OperatingDay / @DeliveryDate,
-- the @Year range, PostedWall BETWEEN @PostedFrom AND @PostedTo, ScedTimestamp BETWEEN @ScedFrom
-- AND @ScedTo, the correction-time (or delivery fallback) window, or the fuel-mix read's own
-- stamps. The key correlation alone would let a plan flip turn a one-day apply into a scan of
-- the whole table (~250M rows for DAM LMP); the explicit range keeps every statement a range
-- seek on the clustered key.
--
-- Error numbers (Core StagedScopeWriter's StagedScopeErrorNumbers defaults, + 51605):
--   51600  invalid parameter (incl. a malformed @ArchiveDocumentsJson /  -> fail, discard stage
--          @MonthlyCapacityJson, or a date outside arm.CentralCalendar)
--   51601  staged rows <> @ExpectedRows                                   -> fail, discard stage
--   51602  a staged row is outside the scope, carries a label the        -> fail, discard stage
--          product does not publish (§3.2: a DST flag outside the
--          fall-back repeated hour, the product's absent spring label, a
--          spring-gap instant), a derived instant (HourEndingAt, PostedAt,
--          PriceCorrectionAt, a fuel-mix offset) that disagrees with the
--          SQL rule, or inconsistent provenance (Source/ArchiveDocId, an
--          archive doc not recorded, the fall-back pair's docId order)
--   51603  SHRINK GUARD tripped (nothing changed)                         -> fail, KEEP the stage
--          (day mirrors only; recorded in arm.StageHold)
--   51604  the apply lock was not granted in 120 s                        -> fail, discard stage
--   51605  annual "older version": @DocId is lower than a DocId already   -> an ordinary failure;
--          applied for the same report and year                              discard stage
--
-- Every apply takes @LoadToken, its scope parameters, @ExpectedRows, @MaxDeleteFraction and
-- @ShrinkExempt (the writer always sends the last two).
--
-- Result shapes:
--   usp_Stage_<T>          one row: StagedRows INT
--   usp_Apply_<T>          one row: Inserted INT, Updated INT, Tombstoned INT. Only CHANGES are
--                          counted (a revive counts as Updated), so a healthy re-read reports
--                          0, 0, 0 and Updated > 0 on a vintage table means "vintage changed".
--                          Side-table upserts (arm.ArchiveDocument, arm.AnnualDocument,
--                          arm.FuelMixMonthlyCapacity) are NOT counted.
--   usp_Discard_<T>Stage   one row: DiscardedRows INT
--   usp_ValidateLoad / usp_ValidateIntegrity: rows of (Severity, Check, Detail)
--
-- Every apply writes one arm.ApplyLog row in its transaction (validator checks 6 and 7).
-- =====================================================================================

-- =====================================================================================
-- Time rules (design §3.2). Pure functions of arm.CentralCalendar, never a TimeZoneInfo lookup.
-- A year outside 2010-2040 returns NO row (callers OUTER APPLY and treat it as refused).
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.fn_CentralLabelEnd - the instant at which a delivery LABEL ends, from its end-of-period
-- wall-clock (HE n of D: D + n h; HE 24 = D+1 00:00; an RTM interval: D + (h-1) h + 15 i min)
-- and its DST flag: -06:00 when the flag is set or the end lies in standard time, -05:00
-- otherwise, where daylight time for an END is (SF 02:00, FB 02:00]. So, as §3.2 pins:
--   fall-back HE 02 N = 02:00-05:00 (07:00Z), HE 02 Y = 02:00-06:00 (08:00Z);
--   spring-forward HE 02 = 02:00-06:00 and HE 03 = 03:00-05:00 (both 08:00Z).
-- Which spring label a product publishes is the APPLY's check (SpringAbsentHour), not this.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER FUNCTION arm.fn_CentralLabelEnd
(
    @EndWall    DATETIME2(0),
    @RepeatFlag BIT
)
RETURNS TABLE
AS
RETURN
    SELECT TODATETIMEOFFSET(@EndWall,
                            CASE
                                WHEN @RepeatFlag = 1 THEN -360
                                WHEN @EndWall > c.DstStartWall AND @EndWall <= c.DstEndWall THEN -300
                                ELSE -360
                            END) AS EndAt
        FROM arm.CentralCalendar AS c
        WHERE c.[Year] = YEAR(@EndWall);
GO

-- -------------------------------------------------------------------------------------
-- arm.fn_CentralInstant - a wall-clock INSTANT (a SCED time, a posting time, a correction
-- time, a fuel-mix stamp) + its repeat flag -> Central DATETIMEOFFSET(0): -06:00 when the flag
-- is set or standard time applies, -05:00 otherwise (§3.2). Inside the fall-back repeated hour
-- flag 0 is the first (CDT) occurrence.
--   At            NULL for a spring-gap wall-clock (02:00-02:59:59 on SF): refused by callers
--   IsGap         1 inside the spring gap
--   IsRepeatHour  1 inside [FB 01:00, FB 02:00): the only place a repeat flag may be 1
-- -------------------------------------------------------------------------------------
CREATE OR ALTER FUNCTION arm.fn_CentralInstant
(
    @Wall       DATETIME2(0),
    @RepeatFlag BIT
)
RETURNS TABLE
AS
RETURN
    SELECT CASE
               WHEN @Wall >= c.DstStartWall AND @Wall < DATEADD(HOUR, 1, c.DstStartWall) THEN NULL
               ELSE TODATETIMEOFFSET(@Wall,
                                     CASE
                                         WHEN @RepeatFlag = 1 THEN -360
                                         WHEN @Wall >= DATEADD(HOUR, 1, c.DstStartWall) AND @Wall < c.DstEndWall THEN -300
                                         ELSE -360
                                     END)
           END AS At,
           CAST(CASE
                    WHEN @Wall >= c.DstStartWall AND @Wall < DATEADD(HOUR, 1, c.DstStartWall) THEN 1
                    ELSE 0
                END AS BIT) AS IsGap,
           CAST(CASE
                    WHEN @Wall >= c.RepeatFromWall AND @Wall < c.DstEndWall THEN 1
                    ELSE 0
                END AS BIT) AS IsRepeatHour
        FROM arm.CentralCalendar AS c
        WHERE c.[Year] = YEAR(@Wall);
GO

-- =====================================================================================
-- §8.5 Archive provenance
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.usp_RecordArchiveDocuments - upserts the archive documents an ASL or forecast unit
-- loaded rows from. Called by those applies INSIDE their transaction (so a refusal changes
-- nothing); it returns no result set (the apply's own row must be the first one the writer
-- reads). @ArchiveDocumentsJson is a JSON ARRAY, one object per document:
--   [{"emil":"NP3-566-CD","docId":1293329290,"friendlyName":"LFMODSTUDYAREA3566_xhr_csv",
--     "postDatetime":"2026-11-01T01:30:00.000","isRepeatPosting":true,"usedFor":"fallback",
--     "rows":768}]
--   emil must equal the calling apply's report; usedFor is "fallback" or "repair"; rows may be
--   null. NULL or an empty array records nothing.
-- Refusals: 51600 (not JSON, not an array, a missing/foreign field, a duplicate docId).
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_RecordArchiveDocuments
    @Emil                 VARCHAR(20),
    @ArchiveDocumentsJson NVARCHAR(MAX),
    @LoadedAtUtc          DATETIME2(3),
    @Recorded             INT = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Msg NVARCHAR(2048);

    DECLARE @Docs TABLE
    (
        Emil             VARCHAR(20)  NULL,
        DocId            BIGINT       NULL,
        FriendlyName     VARCHAR(200) NULL,
        PostDatetimeWall DATETIME2(3) NULL,
        IsRepeatPosting  BIT          NULL,
        UsedFor          VARCHAR(20)  NULL,
        FileRows         INT          NULL
    );

    SET @Recorded = 0;

    IF (@ArchiveDocumentsJson IS NULL)
        BEGIN
            RETURN;
        END

    IF (ISJSON(@ArchiveDocumentsJson) = 0 OR LEFT(LTRIM(@ArchiveDocumentsJson), 1) <> N'[')
        BEGIN
            SET @Msg = CONCAT(N'arm.usp_RecordArchiveDocuments (', @Emil, N'): @ArchiveDocumentsJson is not a JSON array. Nothing changed.');
            THROW 51600, @Msg, 1;
        END

    INSERT INTO @Docs (Emil, DocId, FriendlyName, PostDatetimeWall, IsRepeatPosting, UsedFor, FileRows)
        SELECT j.Emil, j.DocId, j.FriendlyName, j.PostDatetimeWall, j.IsRepeatPosting, j.UsedFor, j.FileRows
            FROM OPENJSON(@ArchiveDocumentsJson)
                WITH (
                    Emil             VARCHAR(20)  '$.emil',
                    DocId            BIGINT       '$.docId',
                    FriendlyName     VARCHAR(200) '$.friendlyName',
                    PostDatetimeWall DATETIME2(3) '$.postDatetime',
                    IsRepeatPosting  BIT          '$.isRepeatPosting',
                    UsedFor          VARCHAR(20)  '$.usedFor',
                    FileRows         INT          '$.rows'
                ) AS j;

    IF (EXISTS (
            SELECT 1
                FROM @Docs AS d
                WHERE d.Emil IS NULL
                   OR d.Emil <> @Emil
                   OR d.DocId IS NULL
                   OR d.FriendlyName IS NULL
                   OR d.PostDatetimeWall IS NULL
                   OR d.IsRepeatPosting IS NULL
                   OR d.UsedFor IS NULL
                   OR d.UsedFor NOT IN ('fallback', 'repair')
        )
        OR EXISTS (
            SELECT 1
                FROM @Docs AS d
                GROUP BY d.DocId
                HAVING COUNT(*) > 1
        ))
        BEGIN
            SET @Msg = CONCAT(N'arm.usp_RecordArchiveDocuments (', @Emil,
                              N'): a document lacks emil/docId/friendlyName/postDatetime/isRepeatPosting/usedFor, names another report, has usedFor other than fallback/repair, or is listed twice. Nothing changed.');
            THROW 51600, @Msg, 1;
        END

    MERGE INTO arm.ArchiveDocument AS t
    USING @Docs AS s
        ON  t.Emil = s.Emil
        AND t.DocId = s.DocId
    WHEN MATCHED THEN
        UPDATE SET
            t.FriendlyName = s.FriendlyName,
            t.PostDatetimeWall = s.PostDatetimeWall,
            t.IsRepeatPosting = s.IsRepeatPosting,
            t.UsedFor = s.UsedFor,
            t.FileRows = s.FileRows,
            t.LoadedAtUtc = @LoadedAtUtc
    WHEN NOT MATCHED BY TARGET THEN
        INSERT (Emil, DocId, FriendlyName, PostDatetimeWall, IsRepeatPosting, UsedFor, FileRows, LoadedAtUtc)
        VALUES (s.Emil, s.DocId, s.FriendlyName, s.PostDatetimeWall, s.IsRepeatPosting, s.UsedFor, s.FileRows, @LoadedAtUtc);

    SET @Recorded = @@ROWCOUNT;
END
GO

-- =====================================================================================
-- §8.1 ASL (NP6-346-CD) -> arm.ActualSystemLoad. Day mirror on @OperatingDay.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_ActualSystemLoad
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.ActualSystemLoad_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_ActualSystemLoad: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.ActualSystemLoad_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.ActualSystemLoad_Stage
    (
        LoadToken, OperatingDay, HourEnding, DSTFlag, HourEndingAt, North, South, West, Houston, Total, Source, ArchiveDocId
    )
        SELECT @LoadToken, r.OperatingDay, r.HourEnding, r.DSTFlag, r.HourEndingAt, r.North, r.South, r.West, r.Houston, r.Total,
               r.Source, r.ArchiveDocId
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_ActualSystemLoad - one operating day (§5.2, §7.4 day mirror).
--   1. Assert: staged rows = @ExpectedRows (51601).
--   2. Assert (51602): every row is @OperatingDay; HE 1..24; DSTFlag only on HE 2 of the
--      fall-back day; no HE 3 on the spring-forward day (ASL's absent label, §3.2);
--      HourEndingAt = arm.fn_CentralLabelEnd (instant AND offset); Source 'D' without an
--      archive docId or 'A' with one.
--   3. Record @ArchiveDocumentsJson (R6 repair documents); every Source 'A' row's docId must
--      then be in arm.ArchiveDocument (51602).
--   4. Shrink guard (51603, stage kept). Completeness (slots(D) rows) is the loader's rule
--      (§5.9) and validator check 1's, not this proc's: a short day that adds no tombstone is
--      applied as staged.
--   5. Tombstone / update (values + HourEndingAt) / revive / insert.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_ActualSystemLoad
    @LoadToken            UNIQUEIDENTIFIER,
    @OperatingDay         DATE,
    @ExpectedRows         INT,
    @MaxDeleteFraction    DECIMAL(9,6)  = 0,
    @ShrinkExempt         BIT           = 0,
    @ArchiveDocumentsJson NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3),
            @Staged     INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT           = 0,
            @Updated    INT           = 0,
            @Tombstoned INT           = 0,
            @Lock       INT,
            @IsSF       BIT,
            @IsFB       BIT,
            @Recorded   INT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @OperatingDay IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1)
        BEGIN
            THROW 51600, N'arm.usp_Apply_ActualSystemLoad: invalid parameters (token, OperatingDay and ExpectedRows are required; 0 <= MaxDeleteFraction <= 1).', 1;
        END

    SELECT @IsSF = CASE WHEN c.SpringForward = @OperatingDay THEN 1 ELSE 0 END,
           @IsFB = CASE WHEN c.FallBack = @OperatingDay THEN 1 ELSE 0 END
        FROM arm.CentralCalendar AS c
        WHERE c.[Year] = YEAR(@OperatingDay);

    IF (@IsSF IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Apply_ActualSystemLoad: @OperatingDay is outside arm.CentralCalendar (2010-2040).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @Scope = CONCAT(N'ASL operating day ', CONVERT(CHAR(10), @OperatingDay, 23));

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.ActualSystemLoad.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_ActualSystemLoad: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    -- 1. Count ---------------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.ActualSystemLoad_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ActualSystemLoad: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    -- 2. Scope, labels, derived instant, provenance -------------------------------------------
    IF (EXISTS (
            SELECT 1
                FROM arm.ActualSystemLoad_Stage AS s
                    OUTER APPLY arm.fn_CentralLabelEnd(DATEADD(HOUR, s.HourEnding, CONVERT(DATETIME2(0), s.OperatingDay)), s.DSTFlag) AS i
                WHERE s.LoadToken = @LoadToken
                  AND (   s.OperatingDay <> @OperatingDay
                       OR s.HourEnding NOT BETWEEN 1 AND 24
                       OR (s.DSTFlag = 1 AND NOT (@IsFB = 1 AND s.HourEnding = 2))
                       OR (@IsSF = 1 AND s.HourEnding = 3)
                       OR s.Source NOT IN ('D', 'A')
                       OR (s.Source = 'D' AND s.ArchiveDocId IS NOT NULL)
                       OR (s.Source = 'A' AND s.ArchiveDocId IS NULL)
                       OR i.EndAt IS NULL
                       OR i.EndAt <> s.HourEndingAt
                       OR DATEPART(TZOFFSET, i.EndAt) <> DATEPART(TZOFFSET, s.HourEndingAt))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ActualSystemLoad: a staged row is outside the scope, carries a label ASL does not publish (DSTFlag outside fall-back HE 2, or HE 3 on the spring-forward day), ',
                              N'an HourEndingAt that differs from arm.fn_CentralLabelEnd, or inconsistent Source/ArchiveDocId (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 3. Archive documents (R6) -------------------------------------------------------------
    EXEC arm.usp_RecordArchiveDocuments @Emil = 'NP6-346-CD', @ArchiveDocumentsJson = @ArchiveDocumentsJson,
                                        @LoadedAtUtc = @Now, @Recorded = @Recorded OUTPUT;

    IF (EXISTS (
            SELECT 1
                FROM arm.ActualSystemLoad_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND s.Source = 'A'
                  AND NOT EXISTS (
                        SELECT 1
                            FROM arm.ArchiveDocument AS d
                            WHERE d.Emil = 'NP6-346-CD'
                              AND d.DocId = s.ArchiveDocId
                      )
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ActualSystemLoad: a Source A row references an archive document that is neither in @ArchiveDocumentsJson nor in arm.ArchiveDocument (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 4. Shrink guard --------------------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.ActualSystemLoad AS t
        WHERE t.OperatingDay = @OperatingDay
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.ActualSystemLoad AS t
        WHERE t.OperatingDay = @OperatingDay
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.ActualSystemLoad_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.OperatingDay = @OperatingDay
                      AND s.OperatingDay = t.OperatingDay
                      AND s.HourEnding = t.HourEnding
                      AND s.DSTFlag = t.DSTFlag
              );

    IF (@ShrinkExempt = 0
        AND (   (@Staged = 0 AND @Live > 0)
             OR CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.ActualSystemLoad', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_ActualSystemLoad: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    -- 5a. Tombstone live keys the read no longer returned (only within the guard) -------------
    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.ActualSystemLoad AS t
        WHERE t.OperatingDay = @OperatingDay
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.ActualSystemLoad_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.OperatingDay = @OperatingDay
                      AND s.OperatingDay = t.OperatingDay
                      AND s.HourEnding = t.HourEnding
                      AND s.DSTFlag = t.DSTFlag
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 5b. Update changed rows; revive tombstoned keys that came back --------------------------
    UPDATE t
        SET t.HourEndingAt = s.HourEndingAt,
            t.North = s.North,
            t.South = s.South,
            t.West = s.West,
            t.Houston = s.Houston,
            t.Total = s.Total,
            t.Source = s.Source,
            t.ArchiveDocId = s.ArchiveDocId,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.ActualSystemLoad AS t
            JOIN arm.ActualSystemLoad_Stage AS s
                ON  s.OperatingDay = t.OperatingDay
                AND s.HourEnding = t.HourEnding
                AND s.DSTFlag = t.DSTFlag
        WHERE s.LoadToken = @LoadToken
          AND s.OperatingDay = @OperatingDay
          AND t.OperatingDay = @OperatingDay
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    -- EXCEPT treats NULL = NULL: a NULL-safe "values differ". Provenance excluded.
                    SELECT s.HourEndingAt, s.North, s.South, s.West, s.Houston, s.Total
                    EXCEPT
                    SELECT t.HourEndingAt, t.North, t.South, t.West, t.Houston, t.Total
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 5c. Insert new keys ----------------------------------------------------------------------
    INSERT INTO arm.ActualSystemLoad
    (
        OperatingDay, HourEnding, DSTFlag, HourEndingAt, North, South, West, Houston, Total, Source, ArchiveDocId,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.OperatingDay, s.HourEnding, s.DSTFlag, s.HourEndingAt, s.North, s.South, s.West, s.Houston, s.Total, s.Source, s.ArchiveDocId,
               0, @Now, @Now
            FROM arm.ActualSystemLoad_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.OperatingDay = @OperatingDay
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.ActualSystemLoad AS t
                        WHERE t.OperatingDay = @OperatingDay
                          AND t.OperatingDay = s.OperatingDay
                          AND t.HourEnding = s.HourEnding
                          AND t.DSTFlag = s.DSTFlag
                  );

    SET @Inserted = @@ROWCOUNT;

    -- 6. Finish --------------------------------------------------------------------------------
    DELETE FROM arm.ActualSystemLoad_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.ActualSystemLoad', @Now, @LoadToken, NULL, CONVERT(DATETIME2(0), @OperatingDay), CONVERT(DATETIME2(0), @OperatingDay), NULL,
                @Staged, @Inserted, @Updated, @Tombstoned, LEFT(CONCAT(@Scope, N'; archive docs recorded ', @Recorded), 400));

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_ActualSystemLoadStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.ActualSystemLoad_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- §8.2 Forecasts (NP3-565-CD, NP3-566-CD, NP4-742-CD, NP4-745-CD). Vintage upsert on a
-- posting window: never tombstones (vintages are immutable, §13a item 5).
--
-- Scope (assertion only): every staged (PostedWall, PostedRepeatFlag) lies within
-- [(@PostedFrom, @PostedFromRepeatFlag), (@PostedTo, @PostedToRepeatFlag)], both inclusive,
-- ordered by wall-clock then flag. The defaults (0, 1) make it a plain inclusive wall-clock
-- window: a recent/daily unit passes its window, the fall-back unit (§5.3.4) passes
-- F 01:00:00 .. F 01:59:59.
-- Labels (51602): HE 1..24; DSTFlag only on HE 2 of the fall-back delivery day (never for
-- LFSA, which has no 25th hour: API §4.3); the
-- product's absent spring label refused (HE 3 for LF and WPP, HE 2 for solar, §3.2);
-- PostedRepeatFlag 1 only inside the fall-back day's repeated hour and only from the archive;
-- data-endpoint rows (Source 'D') never inside that hour (§3.3: they are discarded); PostedAt
-- = arm.fn_CentralInstant(PostedWall, PostedRepeatFlag); the `_xhr` (flag 1) docId greater
-- than the plain (flag 0) docId (§3.3 guard).
-- Completeness (§5.9) is the loader's: it stages only complete postings (or KnownVendorGaps).
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_LoadForecastWeatherZone
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.LoadForecastWeatherZone_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_LoadForecastWeatherZone: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.LoadForecastWeatherZone_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.LoadForecastWeatherZone_Stage
    (
        LoadToken, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model, PostedAt,
        Coast, East, FarWest, North, NorthCentral, SouthCentral, Southern, West, SystemTotal, InUseFlag, Source, ArchiveDocId
    )
        SELECT @LoadToken, r.PostedWall, r.PostedRepeatFlag, r.DeliveryDate, r.HourEnding, r.DSTFlag, r.Model, r.PostedAt,
               r.Coast, r.East, r.FarWest, r.North, r.NorthCentral, r.SouthCentral, r.Southern, r.West, r.SystemTotal, r.InUseFlag,
               r.Source, r.ArchiveDocId
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_LoadForecastWeatherZone
    @LoadToken            UNIQUEIDENTIFIER,
    @PostedFrom           DATETIME2(0),
    @PostedTo             DATETIME2(0),
    @ExpectedRows         INT,
    @MaxDeleteFraction    DECIMAL(9,6)  = 0,   -- accepted, ignored: this apply never tombstones
    @ShrinkExempt         BIT           = 0,   -- accepted, ignored
    @PostedFromRepeatFlag BIT           = 0,
    @PostedToRepeatFlag   BIT           = 1,
    @ArchiveDocumentsJson NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now      DATETIME2(3),
            @Staged   INT,
            @Inserted INT           = 0,
            @Updated  INT           = 0,
            @Lock     INT,
            @Recorded INT,
            @Scope    NVARCHAR(400),
            @Msg      NVARCHAR(2048);

    SET @PostedFromRepeatFlag = ISNULL(@PostedFromRepeatFlag, 0);
    SET @PostedToRepeatFlag = ISNULL(@PostedToRepeatFlag, 1);

    IF (@LoadToken IS NULL
        OR @PostedFrom IS NULL
        OR @PostedTo IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @PostedTo < @PostedFrom
        OR (@PostedTo = @PostedFrom AND @PostedToRepeatFlag < @PostedFromRepeatFlag))
        BEGIN
            THROW 51600, N'arm.usp_Apply_LoadForecastWeatherZone: invalid parameters (token, PostedFrom <= PostedTo and ExpectedRows are required).', 1;
        END

    SET @Scope = CONCAT(N'LFWZ postings ', CONVERT(CHAR(19), @PostedFrom, 120), CASE WHEN @PostedFromRepeatFlag = 1 THEN N'R' ELSE N'' END,
                        N' .. ', CONVERT(CHAR(19), @PostedTo, 120), CASE WHEN @PostedToRepeatFlag = 1 THEN N'R' ELSE N'' END);

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.LoadForecastWeatherZone.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_LoadForecastWeatherZone: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    SELECT @Staged = COUNT(*)
        FROM arm.LoadForecastWeatherZone_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LoadForecastWeatherZone: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.LoadForecastWeatherZone_Stage AS s
                    LEFT JOIN arm.CentralCalendar AS dc
                        ON dc.[Year] = YEAR(s.DeliveryDate)
                    LEFT JOIN arm.CentralCalendar AS pc
                        ON pc.[Year] = YEAR(s.PostedWall)
                    OUTER APPLY arm.fn_CentralInstant(s.PostedWall, s.PostedRepeatFlag) AS pi
                WHERE s.LoadToken = @LoadToken
                  AND (   dc.[Year] IS NULL
                       OR pc.[Year] IS NULL
                       OR s.PostedWall < @PostedFrom
                       OR (s.PostedWall = @PostedFrom AND s.PostedRepeatFlag < @PostedFromRepeatFlag)
                       OR s.PostedWall > @PostedTo
                       OR (s.PostedWall = @PostedTo AND s.PostedRepeatFlag > @PostedToRepeatFlag)
                       OR s.HourEnding NOT BETWEEN 1 AND 24
                       OR (s.DSTFlag = 1 AND NOT (s.DeliveryDate = dc.FallBack AND s.HourEnding = 2))
                       OR (s.DeliveryDate = dc.SpringForward AND s.HourEnding = 3)
                       OR (s.PostedRepeatFlag = 1 AND NOT (s.PostedWall >= pc.RepeatFromWall AND s.PostedWall < pc.DstEndWall))
                       OR (s.Source = 'D' AND s.PostedWall >= pc.RepeatFromWall AND s.PostedWall < pc.DstEndWall)
                       OR s.Source NOT IN ('D', 'A')
                       OR (s.Source = 'D' AND s.ArchiveDocId IS NOT NULL)
                       OR (s.Source = 'A' AND s.ArchiveDocId IS NULL)
                       OR pi.At IS NULL
                       OR pi.At <> s.PostedAt
                       OR DATEPART(TZOFFSET, pi.At) <> DATEPART(TZOFFSET, s.PostedAt))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LoadForecastWeatherZone: a staged row is outside the posting window, carries a label LFWZ does not publish, a repeat flag outside the fall-back hour, ',
                              N'a data-endpoint row inside it, a PostedAt that differs from arm.fn_CentralInstant, or inconsistent Source/ArchiveDocId (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM (
                    SELECT MAX(CASE WHEN s.PostedRepeatFlag = 0 THEN s.ArchiveDocId END) AS FirstDocId,
                           MIN(CASE WHEN s.PostedRepeatFlag = 1 THEN s.ArchiveDocId END) AS SecondDocId
                        FROM arm.LoadForecastWeatherZone_Stage AS s
                            JOIN arm.CentralCalendar AS pc
                                ON pc.[Year] = YEAR(s.PostedWall)
                        WHERE s.LoadToken = @LoadToken
                          AND s.PostedWall >= pc.RepeatFromWall
                          AND s.PostedWall < pc.DstEndWall
                        GROUP BY pc.[Year]
                ) AS x
                WHERE x.SecondDocId <= x.FirstDocId
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LoadForecastWeatherZone: the fall-back pair''s _xhr docId (PostedRepeatFlag 1) is not greater than the plain docId (§3.3 guard; ', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    EXEC arm.usp_RecordArchiveDocuments @Emil = 'NP3-565-CD', @ArchiveDocumentsJson = @ArchiveDocumentsJson,
                                        @LoadedAtUtc = @Now, @Recorded = @Recorded OUTPUT;

    IF (EXISTS (
            SELECT 1
                FROM arm.LoadForecastWeatherZone_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND s.Source = 'A'
                  AND NOT EXISTS (
                        SELECT 1
                            FROM arm.ArchiveDocument AS d
                            WHERE d.Emil = 'NP3-565-CD'
                              AND d.DocId = s.ArchiveDocId
                      )
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LoadForecastWeatherZone: a Source A row references an archive document that is neither in @ArchiveDocumentsJson nor in arm.ArchiveDocument (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    UPDATE t
        SET t.PostedAt = s.PostedAt,
            t.Coast = s.Coast,
            t.East = s.East,
            t.FarWest = s.FarWest,
            t.North = s.North,
            t.NorthCentral = s.NorthCentral,
            t.SouthCentral = s.SouthCentral,
            t.Southern = s.Southern,
            t.West = s.West,
            t.SystemTotal = s.SystemTotal,
            t.InUseFlag = s.InUseFlag,
            t.Source = s.Source,
            t.ArchiveDocId = s.ArchiveDocId,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.LoadForecastWeatherZone AS t
            JOIN arm.LoadForecastWeatherZone_Stage AS s
                ON  s.PostedWall = t.PostedWall
                AND s.PostedRepeatFlag = t.PostedRepeatFlag
                AND s.DeliveryDate = t.DeliveryDate
                AND s.HourEnding = t.HourEnding
                AND s.DSTFlag = t.DSTFlag
                AND s.Model = t.Model
        WHERE s.LoadToken = @LoadToken
          AND s.PostedWall BETWEEN @PostedFrom AND @PostedTo
          AND t.PostedWall BETWEEN @PostedFrom AND @PostedTo
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.PostedAt, s.Coast, s.East, s.FarWest, s.North, s.NorthCentral, s.SouthCentral, s.Southern, s.West,
                           s.SystemTotal, s.InUseFlag
                    EXCEPT
                    SELECT t.PostedAt, t.Coast, t.East, t.FarWest, t.North, t.NorthCentral, t.SouthCentral, t.Southern, t.West,
                           t.SystemTotal, t.InUseFlag
                  ));

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.LoadForecastWeatherZone
    (
        PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model, PostedAt,
        Coast, East, FarWest, North, NorthCentral, SouthCentral, Southern, West, SystemTotal, InUseFlag, Source, ArchiveDocId,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.PostedWall, s.PostedRepeatFlag, s.DeliveryDate, s.HourEnding, s.DSTFlag, s.Model, s.PostedAt,
               s.Coast, s.East, s.FarWest, s.North, s.NorthCentral, s.SouthCentral, s.Southern, s.West, s.SystemTotal, s.InUseFlag,
               s.Source, s.ArchiveDocId,
               0, @Now, @Now
            FROM arm.LoadForecastWeatherZone_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.PostedWall BETWEEN @PostedFrom AND @PostedTo
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.LoadForecastWeatherZone AS t
                        WHERE t.PostedWall BETWEEN @PostedFrom AND @PostedTo
                          AND t.PostedWall = s.PostedWall
                          AND t.PostedRepeatFlag = s.PostedRepeatFlag
                          AND t.DeliveryDate = s.DeliveryDate
                          AND t.HourEnding = s.HourEnding
                          AND t.DSTFlag = s.DSTFlag
                          AND t.Model = s.Model
                  );

    SET @Inserted = @@ROWCOUNT;

    DELETE FROM arm.LoadForecastWeatherZone_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.LoadForecastWeatherZone', @Now, @LoadToken, NULL, @PostedFrom, @PostedTo, NULL,
                @Staged, @Inserted, @Updated, 0, LEFT(CONCAT(@Scope, N'; archive docs recorded ', @Recorded), 400));

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, 0 AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_LoadForecastWeatherZoneStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.LoadForecastWeatherZone_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Stage_LoadForecastStudyArea
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.LoadForecastStudyArea_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_LoadForecastStudyArea: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.LoadForecastStudyArea_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.LoadForecastStudyArea_Stage
    (
        LoadToken, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model, PostedAt, Valley, Source, ArchiveDocId
    )
        SELECT @LoadToken, r.PostedWall, r.PostedRepeatFlag, r.DeliveryDate, r.HourEnding, r.DSTFlag, r.Model, r.PostedAt, r.Valley,
               r.Source, r.ArchiveDocId
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_LoadForecastStudyArea
    @LoadToken            UNIQUEIDENTIFIER,
    @PostedFrom           DATETIME2(0),
    @PostedTo             DATETIME2(0),
    @ExpectedRows         INT,
    @MaxDeleteFraction    DECIMAL(9,6)  = 0,   -- accepted, ignored: this apply never tombstones
    @ShrinkExempt         BIT           = 0,   -- accepted, ignored
    @PostedFromRepeatFlag BIT           = 0,
    @PostedToRepeatFlag   BIT           = 1,
    @ArchiveDocumentsJson NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now      DATETIME2(3),
            @Staged   INT,
            @Inserted INT           = 0,
            @Updated  INT           = 0,
            @Lock     INT,
            @Recorded INT,
            @Scope    NVARCHAR(400),
            @Msg      NVARCHAR(2048);

    SET @PostedFromRepeatFlag = ISNULL(@PostedFromRepeatFlag, 0);
    SET @PostedToRepeatFlag = ISNULL(@PostedToRepeatFlag, 1);

    IF (@LoadToken IS NULL
        OR @PostedFrom IS NULL
        OR @PostedTo IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @PostedTo < @PostedFrom
        OR (@PostedTo = @PostedFrom AND @PostedToRepeatFlag < @PostedFromRepeatFlag))
        BEGIN
            THROW 51600, N'arm.usp_Apply_LoadForecastStudyArea: invalid parameters (token, PostedFrom <= PostedTo and ExpectedRows are required).', 1;
        END

    SET @Scope = CONCAT(N'LFSA postings ', CONVERT(CHAR(19), @PostedFrom, 120), CASE WHEN @PostedFromRepeatFlag = 1 THEN N'R' ELSE N'' END,
                        N' .. ', CONVERT(CHAR(19), @PostedTo, 120), CASE WHEN @PostedToRepeatFlag = 1 THEN N'R' ELSE N'' END);

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.LoadForecastStudyArea.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_LoadForecastStudyArea: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    SELECT @Staged = COUNT(*)
        FROM arm.LoadForecastStudyArea_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LoadForecastStudyArea: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.LoadForecastStudyArea_Stage AS s
                    LEFT JOIN arm.CentralCalendar AS dc
                        ON dc.[Year] = YEAR(s.DeliveryDate)
                    LEFT JOIN arm.CentralCalendar AS pc
                        ON pc.[Year] = YEAR(s.PostedWall)
                    OUTER APPLY arm.fn_CentralInstant(s.PostedWall, s.PostedRepeatFlag) AS pi
                WHERE s.LoadToken = @LoadToken
                  AND (   dc.[Year] IS NULL
                       OR pc.[Year] IS NULL
                       OR s.PostedWall < @PostedFrom
                       OR (s.PostedWall = @PostedFrom AND s.PostedRepeatFlag < @PostedFromRepeatFlag)
                       OR s.PostedWall > @PostedTo
                       OR (s.PostedWall = @PostedTo AND s.PostedRepeatFlag > @PostedToRepeatFlag)
                       OR s.HourEnding NOT BETWEEN 1 AND 24
                       -- NP3-566 never publishes a 25th hour: the fall-back day is 24 rows, all
                       -- DSTFlag false (API §4.3, design §5.9), so DSTFlag 1 is refused outright.
                       OR s.DSTFlag = 1
                       OR (s.DeliveryDate = dc.SpringForward AND s.HourEnding = 3)
                       OR (s.PostedRepeatFlag = 1 AND NOT (s.PostedWall >= pc.RepeatFromWall AND s.PostedWall < pc.DstEndWall))
                       OR (s.Source = 'D' AND s.PostedWall >= pc.RepeatFromWall AND s.PostedWall < pc.DstEndWall)
                       OR s.Source NOT IN ('D', 'A')
                       OR (s.Source = 'D' AND s.ArchiveDocId IS NOT NULL)
                       OR (s.Source = 'A' AND s.ArchiveDocId IS NULL)
                       OR pi.At IS NULL
                       OR pi.At <> s.PostedAt
                       OR DATEPART(TZOFFSET, pi.At) <> DATEPART(TZOFFSET, s.PostedAt))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LoadForecastStudyArea: a staged row is outside the posting window, carries a label LFSA does not publish (any DSTFlag 1: LFSA has no 25th hour; HE 3 on the spring-forward day), a repeat flag outside the fall-back hour, ',
                              N'a data-endpoint row inside it, a PostedAt that differs from arm.fn_CentralInstant, or inconsistent Source/ArchiveDocId (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM (
                    SELECT MAX(CASE WHEN s.PostedRepeatFlag = 0 THEN s.ArchiveDocId END) AS FirstDocId,
                           MIN(CASE WHEN s.PostedRepeatFlag = 1 THEN s.ArchiveDocId END) AS SecondDocId
                        FROM arm.LoadForecastStudyArea_Stage AS s
                            JOIN arm.CentralCalendar AS pc
                                ON pc.[Year] = YEAR(s.PostedWall)
                        WHERE s.LoadToken = @LoadToken
                          AND s.PostedWall >= pc.RepeatFromWall
                          AND s.PostedWall < pc.DstEndWall
                        GROUP BY pc.[Year]
                ) AS x
                WHERE x.SecondDocId <= x.FirstDocId
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LoadForecastStudyArea: the fall-back pair''s _xhr docId (PostedRepeatFlag 1) is not greater than the plain docId (§3.3 guard; ', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    EXEC arm.usp_RecordArchiveDocuments @Emil = 'NP3-566-CD', @ArchiveDocumentsJson = @ArchiveDocumentsJson,
                                        @LoadedAtUtc = @Now, @Recorded = @Recorded OUTPUT;

    IF (EXISTS (
            SELECT 1
                FROM arm.LoadForecastStudyArea_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND s.Source = 'A'
                  AND NOT EXISTS (
                        SELECT 1
                            FROM arm.ArchiveDocument AS d
                            WHERE d.Emil = 'NP3-566-CD'
                              AND d.DocId = s.ArchiveDocId
                      )
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_LoadForecastStudyArea: a Source A row references an archive document that is neither in @ArchiveDocumentsJson nor in arm.ArchiveDocument (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    UPDATE t
        SET t.PostedAt = s.PostedAt,
            t.Valley = s.Valley,
            t.Source = s.Source,
            t.ArchiveDocId = s.ArchiveDocId,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.LoadForecastStudyArea AS t
            JOIN arm.LoadForecastStudyArea_Stage AS s
                ON  s.PostedWall = t.PostedWall
                AND s.PostedRepeatFlag = t.PostedRepeatFlag
                AND s.DeliveryDate = t.DeliveryDate
                AND s.HourEnding = t.HourEnding
                AND s.DSTFlag = t.DSTFlag
                AND s.Model = t.Model
        WHERE s.LoadToken = @LoadToken
          AND s.PostedWall BETWEEN @PostedFrom AND @PostedTo
          AND t.PostedWall BETWEEN @PostedFrom AND @PostedTo
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.PostedAt, s.Valley
                    EXCEPT
                    SELECT t.PostedAt, t.Valley
                  ));

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.LoadForecastStudyArea
    (
        PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, Model, PostedAt, Valley, Source, ArchiveDocId,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.PostedWall, s.PostedRepeatFlag, s.DeliveryDate, s.HourEnding, s.DSTFlag, s.Model, s.PostedAt, s.Valley, s.Source, s.ArchiveDocId,
               0, @Now, @Now
            FROM arm.LoadForecastStudyArea_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.PostedWall BETWEEN @PostedFrom AND @PostedTo
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.LoadForecastStudyArea AS t
                        WHERE t.PostedWall BETWEEN @PostedFrom AND @PostedTo
                          AND t.PostedWall = s.PostedWall
                          AND t.PostedRepeatFlag = s.PostedRepeatFlag
                          AND t.DeliveryDate = s.DeliveryDate
                          AND t.HourEnding = s.HourEnding
                          AND t.DSTFlag = s.DSTFlag
                          AND t.Model = s.Model
                  );

    SET @Inserted = @@ROWCOUNT;

    DELETE FROM arm.LoadForecastStudyArea_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.LoadForecastStudyArea', @Now, @LoadToken, NULL, @PostedFrom, @PostedTo, NULL,
                @Staged, @Inserted, @Updated, 0, LEFT(CONCAT(@Scope, N'; archive docs recorded ', @Recorded), 400));

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, 0 AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_LoadForecastStudyAreaStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.LoadForecastStudyArea_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Stage_WindPowerForecast
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.WindPowerForecast_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_WindPowerForecast: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.WindPowerForecast_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.WindPowerForecast_Stage
    (
        LoadToken, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, PostedAt,
        GenSystemWide, COPHSLSystemWide, STWPFSystemWide, WGRPPSystemWide,
        GenPanhandle, COPHSLPanhandle, STWPFPanhandle, WGRPPPanhandle,
        GenCoastal, COPHSLCoastal, STWPFCoastal, WGRPPCoastal,
        GenSouth, COPHSLSouth, STWPFSouth, WGRPPSouth,
        GenWest, COPHSLWest, STWPFWest, WGRPPWest,
        GenNorth, COPHSLNorth, STWPFNorth, WGRPPNorth,
        HSLSystemWide, Source, ArchiveDocId
    )
        SELECT @LoadToken, r.PostedWall, r.PostedRepeatFlag, r.DeliveryDate, r.HourEnding, r.DSTFlag, r.PostedAt,
               r.GenSystemWide, r.COPHSLSystemWide, r.STWPFSystemWide, r.WGRPPSystemWide,
               r.GenPanhandle, r.COPHSLPanhandle, r.STWPFPanhandle, r.WGRPPPanhandle,
               r.GenCoastal, r.COPHSLCoastal, r.STWPFCoastal, r.WGRPPCoastal,
               r.GenSouth, r.COPHSLSouth, r.STWPFSouth, r.WGRPPSouth,
               r.GenWest, r.COPHSLWest, r.STWPFWest, r.WGRPPWest,
               r.GenNorth, r.COPHSLNorth, r.STWPFNorth, r.WGRPPNorth,
               r.HSLSystemWide, r.Source, r.ArchiveDocId
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_WindPowerForecast
    @LoadToken            UNIQUEIDENTIFIER,
    @PostedFrom           DATETIME2(0),
    @PostedTo             DATETIME2(0),
    @ExpectedRows         INT,
    @MaxDeleteFraction    DECIMAL(9,6)  = 0,   -- accepted, ignored: this apply never tombstones
    @ShrinkExempt         BIT           = 0,   -- accepted, ignored
    @PostedFromRepeatFlag BIT           = 0,
    @PostedToRepeatFlag   BIT           = 1,
    @ArchiveDocumentsJson NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now      DATETIME2(3),
            @Staged   INT,
            @Inserted INT           = 0,
            @Updated  INT           = 0,
            @Lock     INT,
            @Recorded INT,
            @Scope    NVARCHAR(400),
            @Msg      NVARCHAR(2048);

    SET @PostedFromRepeatFlag = ISNULL(@PostedFromRepeatFlag, 0);
    SET @PostedToRepeatFlag = ISNULL(@PostedToRepeatFlag, 1);

    IF (@LoadToken IS NULL
        OR @PostedFrom IS NULL
        OR @PostedTo IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @PostedTo < @PostedFrom
        OR (@PostedTo = @PostedFrom AND @PostedToRepeatFlag < @PostedFromRepeatFlag))
        BEGIN
            THROW 51600, N'arm.usp_Apply_WindPowerForecast: invalid parameters (token, PostedFrom <= PostedTo and ExpectedRows are required).', 1;
        END

    SET @Scope = CONCAT(N'WPP postings ', CONVERT(CHAR(19), @PostedFrom, 120), CASE WHEN @PostedFromRepeatFlag = 1 THEN N'R' ELSE N'' END,
                        N' .. ', CONVERT(CHAR(19), @PostedTo, 120), CASE WHEN @PostedToRepeatFlag = 1 THEN N'R' ELSE N'' END);

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.WindPowerForecast.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_WindPowerForecast: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    SELECT @Staged = COUNT(*)
        FROM arm.WindPowerForecast_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_WindPowerForecast: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    -- WPP labels the spring-forward day 1, 2, 4..24 (like ASL and LF): HE 3 is the absent label.
    IF (EXISTS (
            SELECT 1
                FROM arm.WindPowerForecast_Stage AS s
                    LEFT JOIN arm.CentralCalendar AS dc
                        ON dc.[Year] = YEAR(s.DeliveryDate)
                    LEFT JOIN arm.CentralCalendar AS pc
                        ON pc.[Year] = YEAR(s.PostedWall)
                    OUTER APPLY arm.fn_CentralInstant(s.PostedWall, s.PostedRepeatFlag) AS pi
                WHERE s.LoadToken = @LoadToken
                  AND (   dc.[Year] IS NULL
                       OR pc.[Year] IS NULL
                       OR s.PostedWall < @PostedFrom
                       OR (s.PostedWall = @PostedFrom AND s.PostedRepeatFlag < @PostedFromRepeatFlag)
                       OR s.PostedWall > @PostedTo
                       OR (s.PostedWall = @PostedTo AND s.PostedRepeatFlag > @PostedToRepeatFlag)
                       OR s.HourEnding NOT BETWEEN 1 AND 24
                       OR (s.DSTFlag = 1 AND NOT (s.DeliveryDate = dc.FallBack AND s.HourEnding = 2))
                       OR (s.DeliveryDate = dc.SpringForward AND s.HourEnding = 3)
                       OR (s.PostedRepeatFlag = 1 AND NOT (s.PostedWall >= pc.RepeatFromWall AND s.PostedWall < pc.DstEndWall))
                       OR (s.Source = 'D' AND s.PostedWall >= pc.RepeatFromWall AND s.PostedWall < pc.DstEndWall)
                       OR s.Source NOT IN ('D', 'A')
                       OR (s.Source = 'D' AND s.ArchiveDocId IS NOT NULL)
                       OR (s.Source = 'A' AND s.ArchiveDocId IS NULL)
                       OR pi.At IS NULL
                       OR pi.At <> s.PostedAt
                       OR DATEPART(TZOFFSET, pi.At) <> DATEPART(TZOFFSET, s.PostedAt))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_WindPowerForecast: a staged row is outside the posting window, carries a label WPP does not publish (HE 3 on the spring-forward day), a repeat flag outside the fall-back hour, ',
                              N'a data-endpoint row inside it, a PostedAt that differs from arm.fn_CentralInstant, or inconsistent Source/ArchiveDocId (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM (
                    SELECT MAX(CASE WHEN s.PostedRepeatFlag = 0 THEN s.ArchiveDocId END) AS FirstDocId,
                           MIN(CASE WHEN s.PostedRepeatFlag = 1 THEN s.ArchiveDocId END) AS SecondDocId
                        FROM arm.WindPowerForecast_Stage AS s
                            JOIN arm.CentralCalendar AS pc
                                ON pc.[Year] = YEAR(s.PostedWall)
                        WHERE s.LoadToken = @LoadToken
                          AND s.PostedWall >= pc.RepeatFromWall
                          AND s.PostedWall < pc.DstEndWall
                        GROUP BY pc.[Year]
                ) AS x
                WHERE x.SecondDocId <= x.FirstDocId
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_WindPowerForecast: the fall-back pair''s _xhr docId (PostedRepeatFlag 1) is not greater than the plain docId (§3.3 guard; ', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    EXEC arm.usp_RecordArchiveDocuments @Emil = 'NP4-742-CD', @ArchiveDocumentsJson = @ArchiveDocumentsJson,
                                        @LoadedAtUtc = @Now, @Recorded = @Recorded OUTPUT;

    IF (EXISTS (
            SELECT 1
                FROM arm.WindPowerForecast_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND s.Source = 'A'
                  AND NOT EXISTS (
                        SELECT 1
                            FROM arm.ArchiveDocument AS d
                            WHERE d.Emil = 'NP4-742-CD'
                              AND d.DocId = s.ArchiveDocId
                      )
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_WindPowerForecast: a Source A row references an archive document that is neither in @ArchiveDocumentsJson nor in arm.ArchiveDocument (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    UPDATE t
        SET t.PostedAt = s.PostedAt,
            t.GenSystemWide = s.GenSystemWide,
            t.COPHSLSystemWide = s.COPHSLSystemWide,
            t.STWPFSystemWide = s.STWPFSystemWide,
            t.WGRPPSystemWide = s.WGRPPSystemWide,
            t.GenPanhandle = s.GenPanhandle,
            t.COPHSLPanhandle = s.COPHSLPanhandle,
            t.STWPFPanhandle = s.STWPFPanhandle,
            t.WGRPPPanhandle = s.WGRPPPanhandle,
            t.GenCoastal = s.GenCoastal,
            t.COPHSLCoastal = s.COPHSLCoastal,
            t.STWPFCoastal = s.STWPFCoastal,
            t.WGRPPCoastal = s.WGRPPCoastal,
            t.GenSouth = s.GenSouth,
            t.COPHSLSouth = s.COPHSLSouth,
            t.STWPFSouth = s.STWPFSouth,
            t.WGRPPSouth = s.WGRPPSouth,
            t.GenWest = s.GenWest,
            t.COPHSLWest = s.COPHSLWest,
            t.STWPFWest = s.STWPFWest,
            t.WGRPPWest = s.WGRPPWest,
            t.GenNorth = s.GenNorth,
            t.COPHSLNorth = s.COPHSLNorth,
            t.STWPFNorth = s.STWPFNorth,
            t.WGRPPNorth = s.WGRPPNorth,
            t.HSLSystemWide = s.HSLSystemWide,
            t.Source = s.Source,
            t.ArchiveDocId = s.ArchiveDocId,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.WindPowerForecast AS t
            JOIN arm.WindPowerForecast_Stage AS s
                ON  s.PostedWall = t.PostedWall
                AND s.PostedRepeatFlag = t.PostedRepeatFlag
                AND s.DeliveryDate = t.DeliveryDate
                AND s.HourEnding = t.HourEnding
                AND s.DSTFlag = t.DSTFlag
        WHERE s.LoadToken = @LoadToken
          AND s.PostedWall BETWEEN @PostedFrom AND @PostedTo
          AND t.PostedWall BETWEEN @PostedFrom AND @PostedTo
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.PostedAt,
                           s.GenSystemWide, s.COPHSLSystemWide, s.STWPFSystemWide, s.WGRPPSystemWide,
                           s.GenPanhandle, s.COPHSLPanhandle, s.STWPFPanhandle, s.WGRPPPanhandle,
                           s.GenCoastal, s.COPHSLCoastal, s.STWPFCoastal, s.WGRPPCoastal,
                           s.GenSouth, s.COPHSLSouth, s.STWPFSouth, s.WGRPPSouth,
                           s.GenWest, s.COPHSLWest, s.STWPFWest, s.WGRPPWest,
                           s.GenNorth, s.COPHSLNorth, s.STWPFNorth, s.WGRPPNorth,
                           s.HSLSystemWide
                    EXCEPT
                    SELECT t.PostedAt,
                           t.GenSystemWide, t.COPHSLSystemWide, t.STWPFSystemWide, t.WGRPPSystemWide,
                           t.GenPanhandle, t.COPHSLPanhandle, t.STWPFPanhandle, t.WGRPPPanhandle,
                           t.GenCoastal, t.COPHSLCoastal, t.STWPFCoastal, t.WGRPPCoastal,
                           t.GenSouth, t.COPHSLSouth, t.STWPFSouth, t.WGRPPSouth,
                           t.GenWest, t.COPHSLWest, t.STWPFWest, t.WGRPPWest,
                           t.GenNorth, t.COPHSLNorth, t.STWPFNorth, t.WGRPPNorth,
                           t.HSLSystemWide
                  ));

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.WindPowerForecast
    (
        PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, PostedAt,
        GenSystemWide, COPHSLSystemWide, STWPFSystemWide, WGRPPSystemWide,
        GenPanhandle, COPHSLPanhandle, STWPFPanhandle, WGRPPPanhandle,
        GenCoastal, COPHSLCoastal, STWPFCoastal, WGRPPCoastal,
        GenSouth, COPHSLSouth, STWPFSouth, WGRPPSouth,
        GenWest, COPHSLWest, STWPFWest, WGRPPWest,
        GenNorth, COPHSLNorth, STWPFNorth, WGRPPNorth,
        HSLSystemWide, Source, ArchiveDocId,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.PostedWall, s.PostedRepeatFlag, s.DeliveryDate, s.HourEnding, s.DSTFlag, s.PostedAt,
               s.GenSystemWide, s.COPHSLSystemWide, s.STWPFSystemWide, s.WGRPPSystemWide,
               s.GenPanhandle, s.COPHSLPanhandle, s.STWPFPanhandle, s.WGRPPPanhandle,
               s.GenCoastal, s.COPHSLCoastal, s.STWPFCoastal, s.WGRPPCoastal,
               s.GenSouth, s.COPHSLSouth, s.STWPFSouth, s.WGRPPSouth,
               s.GenWest, s.COPHSLWest, s.STWPFWest, s.WGRPPWest,
               s.GenNorth, s.COPHSLNorth, s.STWPFNorth, s.WGRPPNorth,
               s.HSLSystemWide, s.Source, s.ArchiveDocId,
               0, @Now, @Now
            FROM arm.WindPowerForecast_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.PostedWall BETWEEN @PostedFrom AND @PostedTo
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.WindPowerForecast AS t
                        WHERE t.PostedWall BETWEEN @PostedFrom AND @PostedTo
                          AND t.PostedWall = s.PostedWall
                          AND t.PostedRepeatFlag = s.PostedRepeatFlag
                          AND t.DeliveryDate = s.DeliveryDate
                          AND t.HourEnding = s.HourEnding
                          AND t.DSTFlag = s.DSTFlag
                  );

    SET @Inserted = @@ROWCOUNT;

    DELETE FROM arm.WindPowerForecast_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.WindPowerForecast', @Now, @LoadToken, NULL, @PostedFrom, @PostedTo, NULL,
                @Staged, @Inserted, @Updated, 0, LEFT(CONCAT(@Scope, N'; archive docs recorded ', @Recorded), 400));

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, 0 AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_WindPowerForecastStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.WindPowerForecast_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Stage_SolarPowerForecast
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.SolarPowerForecast_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_SolarPowerForecast: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.SolarPowerForecast_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.SolarPowerForecast_Stage
    (
        LoadToken, PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, PostedAt,
        GenSystemWide, COPHSLSystemWide, STPPFSystemWide, PVGRPPSystemWide,
        GenCenterWest, COPHSLCenterWest, STPPFCenterWest, PVGRPPCenterWest,
        GenNorthWest, COPHSLNorthWest, STPPFNorthWest, PVGRPPNorthWest,
        GenFarWest, COPHSLFarWest, STPPFFarWest, PVGRPPFarWest,
        GenFarEast, COPHSLFarEast, STPPFFarEast, PVGRPPFarEast,
        GenSouthEast, COPHSLSouthEast, STPPFSouthEast, PVGRPPSouthEast,
        GenCenterEast, COPHSLCenterEast, STPPFCenterEast, PVGRPPCenterEast,
        HSLSystemWide, Source, ArchiveDocId
    )
        SELECT @LoadToken, r.PostedWall, r.PostedRepeatFlag, r.DeliveryDate, r.HourEnding, r.DSTFlag, r.PostedAt,
               r.GenSystemWide, r.COPHSLSystemWide, r.STPPFSystemWide, r.PVGRPPSystemWide,
               r.GenCenterWest, r.COPHSLCenterWest, r.STPPFCenterWest, r.PVGRPPCenterWest,
               r.GenNorthWest, r.COPHSLNorthWest, r.STPPFNorthWest, r.PVGRPPNorthWest,
               r.GenFarWest, r.COPHSLFarWest, r.STPPFFarWest, r.PVGRPPFarWest,
               r.GenFarEast, r.COPHSLFarEast, r.STPPFFarEast, r.PVGRPPFarEast,
               r.GenSouthEast, r.COPHSLSouthEast, r.STPPFSouthEast, r.PVGRPPSouthEast,
               r.GenCenterEast, r.COPHSLCenterEast, r.STPPFCenterEast, r.PVGRPPCenterEast,
               r.HSLSystemWide, r.Source, r.ArchiveDocId
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_SolarPowerForecast
    @LoadToken            UNIQUEIDENTIFIER,
    @PostedFrom           DATETIME2(0),
    @PostedTo             DATETIME2(0),
    @ExpectedRows         INT,
    @MaxDeleteFraction    DECIMAL(9,6)  = 0,   -- accepted, ignored: this apply never tombstones
    @ShrinkExempt         BIT           = 0,   -- accepted, ignored
    @PostedFromRepeatFlag BIT           = 0,
    @PostedToRepeatFlag   BIT           = 1,
    @ArchiveDocumentsJson NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now      DATETIME2(3),
            @Staged   INT,
            @Inserted INT           = 0,
            @Updated  INT           = 0,
            @Lock     INT,
            @Recorded INT,
            @Scope    NVARCHAR(400),
            @Msg      NVARCHAR(2048);

    SET @PostedFromRepeatFlag = ISNULL(@PostedFromRepeatFlag, 0);
    SET @PostedToRepeatFlag = ISNULL(@PostedToRepeatFlag, 1);

    IF (@LoadToken IS NULL
        OR @PostedFrom IS NULL
        OR @PostedTo IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @PostedTo < @PostedFrom
        OR (@PostedTo = @PostedFrom AND @PostedToRepeatFlag < @PostedFromRepeatFlag))
        BEGIN
            THROW 51600, N'arm.usp_Apply_SolarPowerForecast: invalid parameters (token, PostedFrom <= PostedTo and ExpectedRows are required).', 1;
        END

    SET @Scope = CONCAT(N'Solar postings ', CONVERT(CHAR(19), @PostedFrom, 120), CASE WHEN @PostedFromRepeatFlag = 1 THEN N'R' ELSE N'' END,
                        N' .. ', CONVERT(CHAR(19), @PostedTo, 120), CASE WHEN @PostedToRepeatFlag = 1 THEN N'R' ELSE N'' END);

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.SolarPowerForecast.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_SolarPowerForecast: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    SELECT @Staged = COUNT(*)
        FROM arm.SolarPowerForecast_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_SolarPowerForecast: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    -- Solar labels the spring-forward day 1, 3..24 (§13a item 6): HE 2 is ITS absent label.
    IF (EXISTS (
            SELECT 1
                FROM arm.SolarPowerForecast_Stage AS s
                    LEFT JOIN arm.CentralCalendar AS dc
                        ON dc.[Year] = YEAR(s.DeliveryDate)
                    LEFT JOIN arm.CentralCalendar AS pc
                        ON pc.[Year] = YEAR(s.PostedWall)
                    OUTER APPLY arm.fn_CentralInstant(s.PostedWall, s.PostedRepeatFlag) AS pi
                WHERE s.LoadToken = @LoadToken
                  AND (   dc.[Year] IS NULL
                       OR pc.[Year] IS NULL
                       OR s.PostedWall < @PostedFrom
                       OR (s.PostedWall = @PostedFrom AND s.PostedRepeatFlag < @PostedFromRepeatFlag)
                       OR s.PostedWall > @PostedTo
                       OR (s.PostedWall = @PostedTo AND s.PostedRepeatFlag > @PostedToRepeatFlag)
                       OR s.HourEnding NOT BETWEEN 1 AND 24
                       OR (s.DSTFlag = 1 AND NOT (s.DeliveryDate = dc.FallBack AND s.HourEnding = 2))
                       OR (s.DeliveryDate = dc.SpringForward AND s.HourEnding = 2)
                       OR (s.PostedRepeatFlag = 1 AND NOT (s.PostedWall >= pc.RepeatFromWall AND s.PostedWall < pc.DstEndWall))
                       OR (s.Source = 'D' AND s.PostedWall >= pc.RepeatFromWall AND s.PostedWall < pc.DstEndWall)
                       OR s.Source NOT IN ('D', 'A')
                       OR (s.Source = 'D' AND s.ArchiveDocId IS NOT NULL)
                       OR (s.Source = 'A' AND s.ArchiveDocId IS NULL)
                       OR pi.At IS NULL
                       OR pi.At <> s.PostedAt
                       OR DATEPART(TZOFFSET, pi.At) <> DATEPART(TZOFFSET, s.PostedAt))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_SolarPowerForecast: a staged row is outside the posting window, carries a label solar does not publish (HE 2 on the spring-forward day), a repeat flag outside the fall-back hour, ',
                              N'a data-endpoint row inside it, a PostedAt that differs from arm.fn_CentralInstant, or inconsistent Source/ArchiveDocId (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM (
                    SELECT MAX(CASE WHEN s.PostedRepeatFlag = 0 THEN s.ArchiveDocId END) AS FirstDocId,
                           MIN(CASE WHEN s.PostedRepeatFlag = 1 THEN s.ArchiveDocId END) AS SecondDocId
                        FROM arm.SolarPowerForecast_Stage AS s
                            JOIN arm.CentralCalendar AS pc
                                ON pc.[Year] = YEAR(s.PostedWall)
                        WHERE s.LoadToken = @LoadToken
                          AND s.PostedWall >= pc.RepeatFromWall
                          AND s.PostedWall < pc.DstEndWall
                        GROUP BY pc.[Year]
                ) AS x
                WHERE x.SecondDocId <= x.FirstDocId
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_SolarPowerForecast: the fall-back pair''s _xhr docId (PostedRepeatFlag 1) is not greater than the plain docId (§3.3 guard; ', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    EXEC arm.usp_RecordArchiveDocuments @Emil = 'NP4-745-CD', @ArchiveDocumentsJson = @ArchiveDocumentsJson,
                                        @LoadedAtUtc = @Now, @Recorded = @Recorded OUTPUT;

    IF (EXISTS (
            SELECT 1
                FROM arm.SolarPowerForecast_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND s.Source = 'A'
                  AND NOT EXISTS (
                        SELECT 1
                            FROM arm.ArchiveDocument AS d
                            WHERE d.Emil = 'NP4-745-CD'
                              AND d.DocId = s.ArchiveDocId
                      )
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_SolarPowerForecast: a Source A row references an archive document that is neither in @ArchiveDocumentsJson nor in arm.ArchiveDocument (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    UPDATE t
        SET t.PostedAt = s.PostedAt,
            t.GenSystemWide = s.GenSystemWide,
            t.COPHSLSystemWide = s.COPHSLSystemWide,
            t.STPPFSystemWide = s.STPPFSystemWide,
            t.PVGRPPSystemWide = s.PVGRPPSystemWide,
            t.GenCenterWest = s.GenCenterWest,
            t.COPHSLCenterWest = s.COPHSLCenterWest,
            t.STPPFCenterWest = s.STPPFCenterWest,
            t.PVGRPPCenterWest = s.PVGRPPCenterWest,
            t.GenNorthWest = s.GenNorthWest,
            t.COPHSLNorthWest = s.COPHSLNorthWest,
            t.STPPFNorthWest = s.STPPFNorthWest,
            t.PVGRPPNorthWest = s.PVGRPPNorthWest,
            t.GenFarWest = s.GenFarWest,
            t.COPHSLFarWest = s.COPHSLFarWest,
            t.STPPFFarWest = s.STPPFFarWest,
            t.PVGRPPFarWest = s.PVGRPPFarWest,
            t.GenFarEast = s.GenFarEast,
            t.COPHSLFarEast = s.COPHSLFarEast,
            t.STPPFFarEast = s.STPPFFarEast,
            t.PVGRPPFarEast = s.PVGRPPFarEast,
            t.GenSouthEast = s.GenSouthEast,
            t.COPHSLSouthEast = s.COPHSLSouthEast,
            t.STPPFSouthEast = s.STPPFSouthEast,
            t.PVGRPPSouthEast = s.PVGRPPSouthEast,
            t.GenCenterEast = s.GenCenterEast,
            t.COPHSLCenterEast = s.COPHSLCenterEast,
            t.STPPFCenterEast = s.STPPFCenterEast,
            t.PVGRPPCenterEast = s.PVGRPPCenterEast,
            t.HSLSystemWide = s.HSLSystemWide,
            t.Source = s.Source,
            t.ArchiveDocId = s.ArchiveDocId,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.SolarPowerForecast AS t
            JOIN arm.SolarPowerForecast_Stage AS s
                ON  s.PostedWall = t.PostedWall
                AND s.PostedRepeatFlag = t.PostedRepeatFlag
                AND s.DeliveryDate = t.DeliveryDate
                AND s.HourEnding = t.HourEnding
                AND s.DSTFlag = t.DSTFlag
        WHERE s.LoadToken = @LoadToken
          AND s.PostedWall BETWEEN @PostedFrom AND @PostedTo
          AND t.PostedWall BETWEEN @PostedFrom AND @PostedTo
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.PostedAt,
                           s.GenSystemWide, s.COPHSLSystemWide, s.STPPFSystemWide, s.PVGRPPSystemWide,
                           s.GenCenterWest, s.COPHSLCenterWest, s.STPPFCenterWest, s.PVGRPPCenterWest,
                           s.GenNorthWest, s.COPHSLNorthWest, s.STPPFNorthWest, s.PVGRPPNorthWest,
                           s.GenFarWest, s.COPHSLFarWest, s.STPPFFarWest, s.PVGRPPFarWest,
                           s.GenFarEast, s.COPHSLFarEast, s.STPPFFarEast, s.PVGRPPFarEast,
                           s.GenSouthEast, s.COPHSLSouthEast, s.STPPFSouthEast, s.PVGRPPSouthEast,
                           s.GenCenterEast, s.COPHSLCenterEast, s.STPPFCenterEast, s.PVGRPPCenterEast,
                           s.HSLSystemWide
                    EXCEPT
                    SELECT t.PostedAt,
                           t.GenSystemWide, t.COPHSLSystemWide, t.STPPFSystemWide, t.PVGRPPSystemWide,
                           t.GenCenterWest, t.COPHSLCenterWest, t.STPPFCenterWest, t.PVGRPPCenterWest,
                           t.GenNorthWest, t.COPHSLNorthWest, t.STPPFNorthWest, t.PVGRPPNorthWest,
                           t.GenFarWest, t.COPHSLFarWest, t.STPPFFarWest, t.PVGRPPFarWest,
                           t.GenFarEast, t.COPHSLFarEast, t.STPPFFarEast, t.PVGRPPFarEast,
                           t.GenSouthEast, t.COPHSLSouthEast, t.STPPFSouthEast, t.PVGRPPSouthEast,
                           t.GenCenterEast, t.COPHSLCenterEast, t.STPPFCenterEast, t.PVGRPPCenterEast,
                           t.HSLSystemWide
                  ));

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.SolarPowerForecast
    (
        PostedWall, PostedRepeatFlag, DeliveryDate, HourEnding, DSTFlag, PostedAt,
        GenSystemWide, COPHSLSystemWide, STPPFSystemWide, PVGRPPSystemWide,
        GenCenterWest, COPHSLCenterWest, STPPFCenterWest, PVGRPPCenterWest,
        GenNorthWest, COPHSLNorthWest, STPPFNorthWest, PVGRPPNorthWest,
        GenFarWest, COPHSLFarWest, STPPFFarWest, PVGRPPFarWest,
        GenFarEast, COPHSLFarEast, STPPFFarEast, PVGRPPFarEast,
        GenSouthEast, COPHSLSouthEast, STPPFSouthEast, PVGRPPSouthEast,
        GenCenterEast, COPHSLCenterEast, STPPFCenterEast, PVGRPPCenterEast,
        HSLSystemWide, Source, ArchiveDocId,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.PostedWall, s.PostedRepeatFlag, s.DeliveryDate, s.HourEnding, s.DSTFlag, s.PostedAt,
               s.GenSystemWide, s.COPHSLSystemWide, s.STPPFSystemWide, s.PVGRPPSystemWide,
               s.GenCenterWest, s.COPHSLCenterWest, s.STPPFCenterWest, s.PVGRPPCenterWest,
               s.GenNorthWest, s.COPHSLNorthWest, s.STPPFNorthWest, s.PVGRPPNorthWest,
               s.GenFarWest, s.COPHSLFarWest, s.STPPFFarWest, s.PVGRPPFarWest,
               s.GenFarEast, s.COPHSLFarEast, s.STPPFFarEast, s.PVGRPPFarEast,
               s.GenSouthEast, s.COPHSLSouthEast, s.STPPFSouthEast, s.PVGRPPSouthEast,
               s.GenCenterEast, s.COPHSLCenterEast, s.STPPFCenterEast, s.PVGRPPCenterEast,
               s.HSLSystemWide, s.Source, s.ArchiveDocId,
               0, @Now, @Now
            FROM arm.SolarPowerForecast_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.PostedWall BETWEEN @PostedFrom AND @PostedTo
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.SolarPowerForecast AS t
                        WHERE t.PostedWall BETWEEN @PostedFrom AND @PostedTo
                          AND t.PostedWall = s.PostedWall
                          AND t.PostedRepeatFlag = s.PostedRepeatFlag
                          AND t.DeliveryDate = s.DeliveryDate
                          AND t.HourEnding = s.HourEnding
                          AND t.DSTFlag = s.DSTFlag
                  );

    SET @Inserted = @@ROWCOUNT;

    DELETE FROM arm.SolarPowerForecast_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.SolarPowerForecast', @Now, @LoadToken, NULL, @PostedFrom, @PostedTo, NULL,
                @Staged, @Inserted, @Updated, 0, LEFT(CONCAT(@Scope, N'; archive docs recorded ', @Recorded), 400));

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, 0 AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_SolarPowerForecastStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.SolarPowerForecast_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- §8.3 DAM SPP (NP4-190-CD) and DAM LMP (NP4-183-CD). Day mirror on @DeliveryDate; a day's
-- apply is a clustered range operation (DeliveryDate leads both PKs, stage and target in the
-- same key order). Labels: HE 1..24; DSTFlag only on HE 2 of the fall-back day; no HE 3 on
-- the spring-forward day (§3.2). Completeness (probe totalRecords, rectangular day, point
-- count vs median) is the loader's rule (§5.9) and validator check 3.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_DamSettlementPointPrice
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.DamSettlementPointPrice_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_DamSettlementPointPrice: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.DamSettlementPointPrice_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.DamSettlementPointPrice_Stage (LoadToken, DeliveryDate, HourEnding, DSTFlag, SettlementPoint, Price)
        SELECT @LoadToken, r.DeliveryDate, r.HourEnding, r.DSTFlag, r.SettlementPoint, r.Price
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_DamSettlementPointPrice
    @LoadToken         UNIQUEIDENTIFIER,
    @DeliveryDate      DATE,
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0,
    @ShrinkExempt      BIT          = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3),
            @Staged     INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT           = 0,
            @Updated    INT           = 0,
            @Tombstoned INT           = 0,
            @Lock       INT,
            @IsSF       BIT,
            @IsFB       BIT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @DeliveryDate IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1)
        BEGIN
            THROW 51600, N'arm.usp_Apply_DamSettlementPointPrice: invalid parameters (token, DeliveryDate and ExpectedRows are required; 0 <= MaxDeleteFraction <= 1).', 1;
        END

    SELECT @IsSF = CASE WHEN c.SpringForward = @DeliveryDate THEN 1 ELSE 0 END,
           @IsFB = CASE WHEN c.FallBack = @DeliveryDate THEN 1 ELSE 0 END
        FROM arm.CentralCalendar AS c
        WHERE c.[Year] = YEAR(@DeliveryDate);

    IF (@IsSF IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Apply_DamSettlementPointPrice: @DeliveryDate is outside arm.CentralCalendar (2010-2040).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @Scope = CONCAT(N'DAM SPP delivery day ', CONVERT(CHAR(10), @DeliveryDate, 23));

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.DamSettlementPointPrice.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_DamSettlementPointPrice: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    SELECT @Staged = COUNT(*)
        FROM arm.DamSettlementPointPrice_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DamSettlementPointPrice: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.DamSettlementPointPrice_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND (   s.DeliveryDate <> @DeliveryDate
                       OR s.HourEnding NOT BETWEEN 1 AND 24
                       OR (s.DSTFlag = 1 AND NOT (@IsFB = 1 AND s.HourEnding = 2))
                       OR (@IsSF = 1 AND s.HourEnding = 3))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DamSettlementPointPrice: a staged row is outside the delivery day or carries a label DAM does not publish (DSTFlag outside fall-back HE 2, or HE 3 on the spring-forward day) (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    SELECT @Live = COUNT(*)
        FROM arm.DamSettlementPointPrice AS t
        WHERE t.DeliveryDate = @DeliveryDate
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.DamSettlementPointPrice AS t
        WHERE t.DeliveryDate = @DeliveryDate
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.DamSettlementPointPrice_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.DeliveryDate = @DeliveryDate
                      AND s.DeliveryDate = t.DeliveryDate
                      AND s.HourEnding = t.HourEnding
                      AND s.DSTFlag = t.DSTFlag
                      AND s.SettlementPoint = t.SettlementPoint
              );

    IF (@ShrinkExempt = 0
        AND (   (@Staged = 0 AND @Live > 0)
             OR CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.DamSettlementPointPrice', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_DamSettlementPointPrice: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.DamSettlementPointPrice AS t
        WHERE t.DeliveryDate = @DeliveryDate
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.DamSettlementPointPrice_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.DeliveryDate = @DeliveryDate
                      AND s.DeliveryDate = t.DeliveryDate
                      AND s.HourEnding = t.HourEnding
                      AND s.DSTFlag = t.DSTFlag
                      AND s.SettlementPoint = t.SettlementPoint
              );

    SET @Tombstoned = @@ROWCOUNT;

    UPDATE t
        SET t.Price = s.Price,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.DamSettlementPointPrice AS t
            JOIN arm.DamSettlementPointPrice_Stage AS s
                ON  s.DeliveryDate = t.DeliveryDate
                AND s.HourEnding = t.HourEnding
                AND s.DSTFlag = t.DSTFlag
                AND s.SettlementPoint = t.SettlementPoint
        WHERE s.LoadToken = @LoadToken
          AND s.DeliveryDate = @DeliveryDate
          AND t.DeliveryDate = @DeliveryDate
          AND (t.IsDeleted = 1 OR t.Price <> s.Price);

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.DamSettlementPointPrice (DeliveryDate, HourEnding, DSTFlag, SettlementPoint, Price, IsDeleted, ModifiedAtUtc, CreatedAtUtc)
        SELECT s.DeliveryDate, s.HourEnding, s.DSTFlag, s.SettlementPoint, s.Price, 0, @Now, @Now
            FROM arm.DamSettlementPointPrice_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.DeliveryDate = @DeliveryDate
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.DamSettlementPointPrice AS t
                        WHERE t.DeliveryDate = @DeliveryDate
                          AND t.DeliveryDate = s.DeliveryDate
                          AND t.HourEnding = s.HourEnding
                          AND t.DSTFlag = s.DSTFlag
                          AND t.SettlementPoint = s.SettlementPoint
                  );

    SET @Inserted = @@ROWCOUNT;

    DELETE FROM arm.DamSettlementPointPrice_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.DamSettlementPointPrice', @Now, @LoadToken, NULL, CONVERT(DATETIME2(0), @DeliveryDate), CONVERT(DATETIME2(0), @DeliveryDate), NULL,
                @Staged, @Inserted, @Updated, @Tombstoned, @Scope);

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_DamSettlementPointPriceStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.DamSettlementPointPrice_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Stage_DamHourlyLmp
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.DamHourlyLmp_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_DamHourlyLmp: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.DamHourlyLmp_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.DamHourlyLmp_Stage (LoadToken, DeliveryDate, HourEnding, DSTFlag, BusName, Lmp)
        SELECT @LoadToken, r.DeliveryDate, r.HourEnding, r.DSTFlag, r.BusName, r.Lmp
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- One DAM LMP day is ~474.7k rows (~495k on a fall-back day); every statement below touches
-- one DeliveryDate range of the clustered PK. Runs under ApplyCommandTimeoutSeconds (900).
CREATE OR ALTER PROCEDURE arm.usp_Apply_DamHourlyLmp
    @LoadToken         UNIQUEIDENTIFIER,
    @DeliveryDate      DATE,
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0,
    @ShrinkExempt      BIT          = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3),
            @Staged     INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT           = 0,
            @Updated    INT           = 0,
            @Tombstoned INT           = 0,
            @Lock       INT,
            @IsSF       BIT,
            @IsFB       BIT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @DeliveryDate IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1)
        BEGIN
            THROW 51600, N'arm.usp_Apply_DamHourlyLmp: invalid parameters (token, DeliveryDate and ExpectedRows are required; 0 <= MaxDeleteFraction <= 1).', 1;
        END

    SELECT @IsSF = CASE WHEN c.SpringForward = @DeliveryDate THEN 1 ELSE 0 END,
           @IsFB = CASE WHEN c.FallBack = @DeliveryDate THEN 1 ELSE 0 END
        FROM arm.CentralCalendar AS c
        WHERE c.[Year] = YEAR(@DeliveryDate);

    IF (@IsSF IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Apply_DamHourlyLmp: @DeliveryDate is outside arm.CentralCalendar (2010-2040).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @Scope = CONCAT(N'DAM LMP delivery day ', CONVERT(CHAR(10), @DeliveryDate, 23));

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.DamHourlyLmp.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_DamHourlyLmp: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    SELECT @Staged = COUNT(*)
        FROM arm.DamHourlyLmp_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DamHourlyLmp: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.DamHourlyLmp_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND (   s.DeliveryDate <> @DeliveryDate
                       OR s.HourEnding NOT BETWEEN 1 AND 24
                       OR (s.DSTFlag = 1 AND NOT (@IsFB = 1 AND s.HourEnding = 2))
                       OR (@IsSF = 1 AND s.HourEnding = 3))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DamHourlyLmp: a staged row is outside the delivery day or carries a label DAM does not publish (DSTFlag outside fall-back HE 2, or HE 3 on the spring-forward day) (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    SELECT @Live = COUNT(*)
        FROM arm.DamHourlyLmp AS t
        WHERE t.DeliveryDate = @DeliveryDate
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.DamHourlyLmp AS t
        WHERE t.DeliveryDate = @DeliveryDate
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.DamHourlyLmp_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.DeliveryDate = @DeliveryDate
                      AND s.DeliveryDate = t.DeliveryDate
                      AND s.HourEnding = t.HourEnding
                      AND s.DSTFlag = t.DSTFlag
                      AND s.BusName = t.BusName
              );

    IF (@ShrinkExempt = 0
        AND (   (@Staged = 0 AND @Live > 0)
             OR CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.DamHourlyLmp', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_DamHourlyLmp: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.DamHourlyLmp AS t
        WHERE t.DeliveryDate = @DeliveryDate
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.DamHourlyLmp_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.DeliveryDate = @DeliveryDate
                      AND s.DeliveryDate = t.DeliveryDate
                      AND s.HourEnding = t.HourEnding
                      AND s.DSTFlag = t.DSTFlag
                      AND s.BusName = t.BusName
              );

    SET @Tombstoned = @@ROWCOUNT;

    UPDATE t
        SET t.Lmp = s.Lmp,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.DamHourlyLmp AS t
            JOIN arm.DamHourlyLmp_Stage AS s
                ON  s.DeliveryDate = t.DeliveryDate
                AND s.HourEnding = t.HourEnding
                AND s.DSTFlag = t.DSTFlag
                AND s.BusName = t.BusName
        WHERE s.LoadToken = @LoadToken
          AND s.DeliveryDate = @DeliveryDate
          AND t.DeliveryDate = @DeliveryDate
          AND (t.IsDeleted = 1 OR t.Lmp <> s.Lmp);

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.DamHourlyLmp (DeliveryDate, HourEnding, DSTFlag, BusName, Lmp, IsDeleted, ModifiedAtUtc, CreatedAtUtc)
        SELECT s.DeliveryDate, s.HourEnding, s.DSTFlag, s.BusName, s.Lmp, 0, @Now, @Now
            FROM arm.DamHourlyLmp_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.DeliveryDate = @DeliveryDate
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.DamHourlyLmp AS t
                        WHERE t.DeliveryDate = @DeliveryDate
                          AND t.DeliveryDate = s.DeliveryDate
                          AND t.HourEnding = s.HourEnding
                          AND t.DSTFlag = s.DSTFlag
                          AND t.BusName = s.BusName
                  );

    SET @Inserted = @@ROWCOUNT;

    DELETE FROM arm.DamHourlyLmp_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.DamHourlyLmp', @Now, @LoadToken, NULL, CONVERT(DATETIME2(0), @DeliveryDate), CONVERT(DATETIME2(0), @DeliveryDate), NULL,
                @Staged, @Inserted, @Updated, @Tombstoned, @Scope);

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_DamHourlyLmpStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.DamHourlyLmp_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- §8.3 SCED LMP (NP6-788-CD) -> arm.ScedLmp. Vintage upsert on [@ScedFrom, @ScedTo] (both
-- inclusive wall-clock): SCED intervals are never withdrawn nor restated on this product.
-- Labels (51602): no spring-gap wall-clock; RepeatHourFlag only inside the fall-back
-- repeated hour. Completeness of a day (§5.9) is the loader's rule and validator check 4.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_ScedLmp
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.ScedLmp_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_ScedLmp: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.ScedLmp_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.ScedLmp_Stage (LoadToken, ScedTimestamp, RepeatHourFlag, SettlementPoint, Lmp)
        SELECT @LoadToken, r.ScedTimestamp, r.RepeatHourFlag, r.SettlementPoint, r.Lmp
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_ScedLmp
    @LoadToken         UNIQUEIDENTIFIER,
    @ScedFrom          DATETIME2(0),
    @ScedTo            DATETIME2(0),
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0,   -- accepted, ignored: this apply never tombstones
    @ShrinkExempt      BIT          = 0    -- accepted, ignored
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now      DATETIME2(3),
            @Staged   INT,
            @Inserted INT           = 0,
            @Updated  INT           = 0,
            @Lock     INT,
            @Scope    NVARCHAR(400),
            @Msg      NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @ScedFrom IS NULL
        OR @ScedTo IS NULL
        OR @ScedTo < @ScedFrom
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0)
        BEGIN
            THROW 51600, N'arm.usp_Apply_ScedLmp: invalid parameters (token, ScedFrom <= ScedTo and ExpectedRows are required).', 1;
        END

    SET @Scope = CONCAT(N'SCED ', CONVERT(CHAR(19), @ScedFrom, 120), N' .. ', CONVERT(CHAR(19), @ScedTo, 120));

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.ScedLmp.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_ScedLmp: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    SELECT @Staged = COUNT(*)
        FROM arm.ScedLmp_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ScedLmp: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.ScedLmp_Stage AS s
                    LEFT JOIN arm.CentralCalendar AS c
                        ON c.[Year] = YEAR(s.ScedTimestamp)
                WHERE s.LoadToken = @LoadToken
                  AND (   c.[Year] IS NULL
                       OR s.ScedTimestamp < @ScedFrom
                       OR s.ScedTimestamp > @ScedTo
                       OR (s.ScedTimestamp >= c.DstStartWall AND s.ScedTimestamp < DATEADD(HOUR, 1, c.DstStartWall))
                       OR (s.RepeatHourFlag = 1 AND NOT (s.ScedTimestamp >= c.RepeatFromWall AND s.ScedTimestamp < c.DstEndWall)))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ScedLmp: a staged row is outside the SCED window, inside the spring-forward gap, or carries RepeatHourFlag outside the fall-back repeated hour (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    UPDATE t
        SET t.Lmp = s.Lmp,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.ScedLmp AS t
            JOIN arm.ScedLmp_Stage AS s
                ON  s.ScedTimestamp = t.ScedTimestamp
                AND s.RepeatHourFlag = t.RepeatHourFlag
                AND s.SettlementPoint = t.SettlementPoint
        WHERE s.LoadToken = @LoadToken
          AND s.ScedTimestamp BETWEEN @ScedFrom AND @ScedTo
          AND t.ScedTimestamp BETWEEN @ScedFrom AND @ScedTo
          AND (t.IsDeleted = 1 OR t.Lmp <> s.Lmp);

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.ScedLmp (ScedTimestamp, RepeatHourFlag, SettlementPoint, Lmp, IsDeleted, ModifiedAtUtc, CreatedAtUtc)
        SELECT s.ScedTimestamp, s.RepeatHourFlag, s.SettlementPoint, s.Lmp, 0, @Now, @Now
            FROM arm.ScedLmp_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.ScedTimestamp BETWEEN @ScedFrom AND @ScedTo
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.ScedLmp AS t
                        WHERE t.ScedTimestamp BETWEEN @ScedFrom AND @ScedTo
                          AND t.ScedTimestamp = s.ScedTimestamp
                          AND t.RepeatHourFlag = s.RepeatHourFlag
                          AND t.SettlementPoint = s.SettlementPoint
                  );

    SET @Inserted = @@ROWCOUNT;

    DELETE FROM arm.ScedLmp_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.ScedLmp', @Now, @LoadToken, NULL, @ScedFrom, @ScedTo, NULL,
                @Staged, @Inserted, @Updated, 0, @Scope);

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, 0 AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_ScedLmpStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.ScedLmp_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- §8.3 Annual hub/zone (MIS NP6-785-ER #12 -> arm.RtmHubZonePrice, NP4-180-ER #13 ->
-- arm.DamHubZonePrice). Day mirror over the whole year @Year (§5.6), guard 0: a weekly
-- republication updates in place and never tombstones (each version is a superset of the
-- previous one). R1 version token = (@DocId, @ConstructedName time).
--   0. 51605 if @DocId < the highest DocId already applied for (report, @Year).
--   1. Count (51601); every row's DeliveryDate in @Year; labels (51602): hour 1..24,
--      interval 1..4 (RTM), RepeatedHourFlag only on hour 2 of the fall-back day, no hour 3
--      on the spring-forward day.
--   2. Shrink guard (51603). 3. Tombstone / update / revive / insert; DocId = @DocId on every
--      inserted or changed row. 4. Upsert arm.AnnualDocument (same transaction).
-- @PublishDateText is stored verbatim, never parsed (§3.4). PublishedAt is derived here from
-- @PublishedWall (truncated to the second) by arm.fn_CentralInstant; NULL in the repeated hour.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_RtmHubZonePrice
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.RtmHubZonePrice_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_RtmHubZonePrice: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.RtmHubZonePrice_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.RtmHubZonePrice_Stage
    (
        LoadToken, DeliveryDate, DeliveryHour, DeliveryInterval, RepeatedHourFlag, SettlementPointName, SettlementPointType, Price
    )
        SELECT @LoadToken, r.DeliveryDate, r.DeliveryHour, r.DeliveryInterval, r.RepeatedHourFlag, r.SettlementPointName,
               r.SettlementPointType, r.Price
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_RtmHubZonePrice
    @LoadToken         UNIQUEIDENTIFIER,
    @Year              SMALLINT,
    @DocId             BIGINT,
    @FriendlyName      VARCHAR(200),
    @ConstructedName   VARCHAR(300),
    @PublishedWall     DATETIME2(3),
    @PublishDateText   VARCHAR(40),
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0,
    @ShrinkExempt      BIT          = 0,
    @ContentSize       BIGINT       = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now         DATETIME2(3),
            @Staged      INT,
            @Live        INT,
            @Del         INT,
            @Inserted    INT               = 0,
            @Updated     INT               = 0,
            @Tombstoned  INT               = 0,
            @Lock        INT,
            @YearFrom    DATE,
            @YearTo      DATE,
            @StoredDocId BIGINT,
            @PublishedAt DATETIMEOFFSET(0),
            @Scope       NVARCHAR(400),
            @Msg         NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @Year IS NULL
        OR @DocId IS NULL
        OR @FriendlyName IS NULL
        OR @ConstructedName IS NULL
        OR @PublishedWall IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1
        OR NOT EXISTS (
                SELECT 1
                    FROM arm.CentralCalendar AS c
                    WHERE c.[Year] = @Year
           ))
        BEGIN
            THROW 51600, N'arm.usp_Apply_RtmHubZonePrice: invalid parameters (token, Year in 2010-2040, DocId, FriendlyName, ConstructedName, PublishedWall and ExpectedRows are required; 0 <= MaxDeleteFraction <= 1).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @YearFrom = DATEFROMPARTS(@Year, 1, 1);
    SET @YearTo = DATEFROMPARTS(@Year, 12, 31);
    SET @Scope = CONCAT(N'RTM hub/zone year ', @Year, N', DocID ', @DocId, N' (', @FriendlyName, N')');

    SELECT @PublishedAt = CASE WHEN i.IsRepeatHour = 1 THEN NULL ELSE i.At END
        FROM arm.fn_CentralInstant(CONVERT(DATETIME2(0), DATEADD(MILLISECOND, -DATEPART(MILLISECOND, @PublishedWall), @PublishedWall)), 0) AS i;

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.RtmHubZonePrice.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_RtmHubZonePrice: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    -- 0. Version order (R1) ------------------------------------------------------------------
    SELECT @StoredDocId = MAX(d.DocId)
        FROM arm.AnnualDocument AS d
        WHERE d.ReportTypeId = 13061
          AND d.[Year] = @Year;

    IF (@DocId < @StoredDocId)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_RtmHubZonePrice: OLDER VERSION - DocID ', @DocId, N' is lower than DocID ', @StoredDocId,
                              N' already applied for ', @Year, N' (', @Scope, N'). Nothing changed.');
            THROW 51605, @Msg, 1;
        END

    -- 1. Count, scope, labels ------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.RtmHubZonePrice_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_RtmHubZonePrice: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.RtmHubZonePrice_Stage AS s
                    JOIN arm.CentralCalendar AS c
                        ON c.[Year] = @Year
                WHERE s.LoadToken = @LoadToken
                  AND (   s.DeliveryDate < @YearFrom
                       OR s.DeliveryDate > @YearTo
                       OR s.DeliveryHour NOT BETWEEN 1 AND 24
                       OR s.DeliveryInterval NOT BETWEEN 1 AND 4
                       OR (s.RepeatedHourFlag = 1 AND NOT (s.DeliveryDate = c.FallBack AND s.DeliveryHour = 2))
                       OR (s.DeliveryDate = c.SpringForward AND s.DeliveryHour = 3))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_RtmHubZonePrice: a staged row is outside the year or carries a label the annual file does not publish (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Shrink guard ------------------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.RtmHubZonePrice AS t
        WHERE t.DeliveryDate BETWEEN @YearFrom AND @YearTo
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.RtmHubZonePrice AS t
        WHERE t.DeliveryDate BETWEEN @YearFrom AND @YearTo
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.RtmHubZonePrice_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.DeliveryDate BETWEEN @YearFrom AND @YearTo
                      AND s.DeliveryDate = t.DeliveryDate
                      AND s.DeliveryHour = t.DeliveryHour
                      AND s.DeliveryInterval = t.DeliveryInterval
                      AND s.RepeatedHourFlag = t.RepeatedHourFlag
                      AND s.SettlementPointName = t.SettlementPointName
                      AND s.SettlementPointType = t.SettlementPointType
              );

    IF (@ShrinkExempt = 0
        AND (   (@Staged = 0 AND @Live > 0)
             OR CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.RtmHubZonePrice', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_RtmHubZonePrice: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    -- 3. Mirror the year -----------------------------------------------------------------------
    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.RtmHubZonePrice AS t
        WHERE t.DeliveryDate BETWEEN @YearFrom AND @YearTo
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.RtmHubZonePrice_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.DeliveryDate BETWEEN @YearFrom AND @YearTo
                      AND s.DeliveryDate = t.DeliveryDate
                      AND s.DeliveryHour = t.DeliveryHour
                      AND s.DeliveryInterval = t.DeliveryInterval
                      AND s.RepeatedHourFlag = t.RepeatedHourFlag
                      AND s.SettlementPointName = t.SettlementPointName
                      AND s.SettlementPointType = t.SettlementPointType
              );

    SET @Tombstoned = @@ROWCOUNT;

    UPDATE t
        SET t.Price = s.Price,
            t.DocId = @DocId,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.RtmHubZonePrice AS t
            JOIN arm.RtmHubZonePrice_Stage AS s
                ON  s.DeliveryDate = t.DeliveryDate
                AND s.DeliveryHour = t.DeliveryHour
                AND s.DeliveryInterval = t.DeliveryInterval
                AND s.RepeatedHourFlag = t.RepeatedHourFlag
                AND s.SettlementPointName = t.SettlementPointName
                AND s.SettlementPointType = t.SettlementPointType
        WHERE s.LoadToken = @LoadToken
          AND s.DeliveryDate BETWEEN @YearFrom AND @YearTo
          AND t.DeliveryDate BETWEEN @YearFrom AND @YearTo
          AND (t.IsDeleted = 1 OR t.Price <> s.Price);

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.RtmHubZonePrice
    (
        DeliveryDate, DeliveryHour, DeliveryInterval, RepeatedHourFlag, SettlementPointName, SettlementPointType, Price, DocId,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.DeliveryDate, s.DeliveryHour, s.DeliveryInterval, s.RepeatedHourFlag, s.SettlementPointName, s.SettlementPointType, s.Price, @DocId,
               0, @Now, @Now
            FROM arm.RtmHubZonePrice_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.DeliveryDate BETWEEN @YearFrom AND @YearTo
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.RtmHubZonePrice AS t
                        WHERE t.DeliveryDate BETWEEN @YearFrom AND @YearTo
                          AND t.DeliveryDate = s.DeliveryDate
                          AND t.DeliveryHour = s.DeliveryHour
                          AND t.DeliveryInterval = s.DeliveryInterval
                          AND t.RepeatedHourFlag = s.RepeatedHourFlag
                          AND t.SettlementPointName = s.SettlementPointName
                          AND t.SettlementPointType = s.SettlementPointType
                  );

    SET @Inserted = @@ROWCOUNT;

    -- 4. Document record -----------------------------------------------------------------------
    MERGE INTO arm.AnnualDocument AS d
    USING (SELECT CAST(13061 AS INT) AS ReportTypeId, @DocId AS DocId) AS k
        ON  d.ReportTypeId = k.ReportTypeId
        AND d.DocId = k.DocId
    WHEN MATCHED THEN
        UPDATE SET
            d.[Year] = @Year,
            d.FriendlyName = @FriendlyName,
            d.ConstructedName = @ConstructedName,
            d.PublishedWall = @PublishedWall,
            d.PublishedAt = @PublishedAt,
            d.PublishDateText = @PublishDateText,
            d.ContentSize = @ContentSize,
            d.FileRows = @Staged,
            d.Inserted = @Inserted,
            d.Updated = @Updated,
            d.Tombstoned = @Tombstoned,
            d.LoadedAtUtc = @Now
    WHEN NOT MATCHED BY TARGET THEN
        INSERT (ReportTypeId, DocId, [Year], FriendlyName, ConstructedName, PublishedWall, PublishedAt, PublishDateText, ContentSize,
                FileRows, Inserted, Updated, Tombstoned, LoadedAtUtc)
        VALUES (k.ReportTypeId, k.DocId, @Year, @FriendlyName, @ConstructedName, @PublishedWall, @PublishedAt, @PublishDateText, @ContentSize,
                @Staged, @Inserted, @Updated, @Tombstoned, @Now);

    DELETE FROM arm.RtmHubZonePrice_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.RtmHubZonePrice', @Now, @LoadToken, CONVERT(VARCHAR(40), @DocId), CONVERT(DATETIME2(0), @YearFrom), CONVERT(DATETIME2(0), @YearTo),
                @PublishedAt, @Staged, @Inserted, @Updated, @Tombstoned, @Scope);

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_RtmHubZonePriceStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.RtmHubZonePrice_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Stage_DamHubZonePrice
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.DamHubZonePrice_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_DamHubZonePrice: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.DamHubZonePrice_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.DamHubZonePrice_Stage (LoadToken, DeliveryDate, HourEnding, RepeatedHourFlag, SettlementPoint, Price)
        SELECT @LoadToken, r.DeliveryDate, r.HourEnding, r.RepeatedHourFlag, r.SettlementPoint, r.Price
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_DamHubZonePrice
    @LoadToken         UNIQUEIDENTIFIER,
    @Year              SMALLINT,
    @DocId             BIGINT,
    @FriendlyName      VARCHAR(200),
    @ConstructedName   VARCHAR(300),
    @PublishedWall     DATETIME2(3),
    @PublishDateText   VARCHAR(40),
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0,
    @ShrinkExempt      BIT          = 0,
    @ContentSize       BIGINT       = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now         DATETIME2(3),
            @Staged      INT,
            @Live        INT,
            @Del         INT,
            @Inserted    INT               = 0,
            @Updated     INT               = 0,
            @Tombstoned  INT               = 0,
            @Lock        INT,
            @YearFrom    DATE,
            @YearTo      DATE,
            @StoredDocId BIGINT,
            @PublishedAt DATETIMEOFFSET(0),
            @Scope       NVARCHAR(400),
            @Msg         NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @Year IS NULL
        OR @DocId IS NULL
        OR @FriendlyName IS NULL
        OR @ConstructedName IS NULL
        OR @PublishedWall IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1
        OR NOT EXISTS (
                SELECT 1
                    FROM arm.CentralCalendar AS c
                    WHERE c.[Year] = @Year
           ))
        BEGIN
            THROW 51600, N'arm.usp_Apply_DamHubZonePrice: invalid parameters (token, Year in 2010-2040, DocId, FriendlyName, ConstructedName, PublishedWall and ExpectedRows are required; 0 <= MaxDeleteFraction <= 1).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @YearFrom = DATEFROMPARTS(@Year, 1, 1);
    SET @YearTo = DATEFROMPARTS(@Year, 12, 31);
    SET @Scope = CONCAT(N'DAM hub/zone year ', @Year, N', DocID ', @DocId, N' (', @FriendlyName, N')');

    SELECT @PublishedAt = CASE WHEN i.IsRepeatHour = 1 THEN NULL ELSE i.At END
        FROM arm.fn_CentralInstant(CONVERT(DATETIME2(0), DATEADD(MILLISECOND, -DATEPART(MILLISECOND, @PublishedWall), @PublishedWall)), 0) AS i;

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.DamHubZonePrice.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_DamHubZonePrice: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    SELECT @StoredDocId = MAX(d.DocId)
        FROM arm.AnnualDocument AS d
        WHERE d.ReportTypeId = 13060
          AND d.[Year] = @Year;

    IF (@DocId < @StoredDocId)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DamHubZonePrice: OLDER VERSION - DocID ', @DocId, N' is lower than DocID ', @StoredDocId,
                              N' already applied for ', @Year, N' (', @Scope, N'). Nothing changed.');
            THROW 51605, @Msg, 1;
        END

    SELECT @Staged = COUNT(*)
        FROM arm.DamHubZonePrice_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DamHubZonePrice: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.DamHubZonePrice_Stage AS s
                    JOIN arm.CentralCalendar AS c
                        ON c.[Year] = @Year
                WHERE s.LoadToken = @LoadToken
                  AND (   s.DeliveryDate < @YearFrom
                       OR s.DeliveryDate > @YearTo
                       OR s.HourEnding NOT BETWEEN 1 AND 24
                       OR (s.RepeatedHourFlag = 1 AND NOT (s.DeliveryDate = c.FallBack AND s.HourEnding = 2))
                       OR (s.DeliveryDate = c.SpringForward AND s.HourEnding = 3))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DamHubZonePrice: a staged row is outside the year or carries a label the annual file does not publish (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    SELECT @Live = COUNT(*)
        FROM arm.DamHubZonePrice AS t
        WHERE t.DeliveryDate BETWEEN @YearFrom AND @YearTo
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.DamHubZonePrice AS t
        WHERE t.DeliveryDate BETWEEN @YearFrom AND @YearTo
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.DamHubZonePrice_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.DeliveryDate BETWEEN @YearFrom AND @YearTo
                      AND s.DeliveryDate = t.DeliveryDate
                      AND s.HourEnding = t.HourEnding
                      AND s.RepeatedHourFlag = t.RepeatedHourFlag
                      AND s.SettlementPoint = t.SettlementPoint
              );

    IF (@ShrinkExempt = 0
        AND (   (@Staged = 0 AND @Live > 0)
             OR CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.DamHubZonePrice', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_DamHubZonePrice: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.DamHubZonePrice AS t
        WHERE t.DeliveryDate BETWEEN @YearFrom AND @YearTo
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.DamHubZonePrice_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.DeliveryDate BETWEEN @YearFrom AND @YearTo
                      AND s.DeliveryDate = t.DeliveryDate
                      AND s.HourEnding = t.HourEnding
                      AND s.RepeatedHourFlag = t.RepeatedHourFlag
                      AND s.SettlementPoint = t.SettlementPoint
              );

    SET @Tombstoned = @@ROWCOUNT;

    UPDATE t
        SET t.Price = s.Price,
            t.DocId = @DocId,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.DamHubZonePrice AS t
            JOIN arm.DamHubZonePrice_Stage AS s
                ON  s.DeliveryDate = t.DeliveryDate
                AND s.HourEnding = t.HourEnding
                AND s.RepeatedHourFlag = t.RepeatedHourFlag
                AND s.SettlementPoint = t.SettlementPoint
        WHERE s.LoadToken = @LoadToken
          AND s.DeliveryDate BETWEEN @YearFrom AND @YearTo
          AND t.DeliveryDate BETWEEN @YearFrom AND @YearTo
          AND (t.IsDeleted = 1 OR t.Price <> s.Price);

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.DamHubZonePrice (DeliveryDate, HourEnding, RepeatedHourFlag, SettlementPoint, Price, DocId, IsDeleted, ModifiedAtUtc, CreatedAtUtc)
        SELECT s.DeliveryDate, s.HourEnding, s.RepeatedHourFlag, s.SettlementPoint, s.Price, @DocId, 0, @Now, @Now
            FROM arm.DamHubZonePrice_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.DeliveryDate BETWEEN @YearFrom AND @YearTo
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.DamHubZonePrice AS t
                        WHERE t.DeliveryDate BETWEEN @YearFrom AND @YearTo
                          AND t.DeliveryDate = s.DeliveryDate
                          AND t.HourEnding = s.HourEnding
                          AND t.RepeatedHourFlag = s.RepeatedHourFlag
                          AND t.SettlementPoint = s.SettlementPoint
                  );

    SET @Inserted = @@ROWCOUNT;

    MERGE INTO arm.AnnualDocument AS d
    USING (SELECT CAST(13060 AS INT) AS ReportTypeId, @DocId AS DocId) AS k
        ON  d.ReportTypeId = k.ReportTypeId
        AND d.DocId = k.DocId
    WHEN MATCHED THEN
        UPDATE SET
            d.[Year] = @Year,
            d.FriendlyName = @FriendlyName,
            d.ConstructedName = @ConstructedName,
            d.PublishedWall = @PublishedWall,
            d.PublishedAt = @PublishedAt,
            d.PublishDateText = @PublishDateText,
            d.ContentSize = @ContentSize,
            d.FileRows = @Staged,
            d.Inserted = @Inserted,
            d.Updated = @Updated,
            d.Tombstoned = @Tombstoned,
            d.LoadedAtUtc = @Now
    WHEN NOT MATCHED BY TARGET THEN
        INSERT (ReportTypeId, DocId, [Year], FriendlyName, ConstructedName, PublishedWall, PublishedAt, PublishDateText, ContentSize,
                FileRows, Inserted, Updated, Tombstoned, LoadedAtUtc)
        VALUES (k.ReportTypeId, k.DocId, @Year, @FriendlyName, @ConstructedName, @PublishedWall, @PublishedAt, @PublishDateText, @ContentSize,
                @Staged, @Inserted, @Updated, @Tombstoned, @Now);

    DELETE FROM arm.DamHubZonePrice_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.DamHubZonePrice', @Now, @LoadToken, CONVERT(VARCHAR(40), @DocId), CONVERT(DATETIME2(0), @YearFrom), CONVERT(DATETIME2(0), @YearTo),
                @PublishedAt, @Staged, @Inserted, @Updated, @Tombstoned, @Scope);

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_DamHubZonePriceStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.DamHubZonePrice_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- §8.4 Fuel mix (dashboard #32) -> arm.FuelMix (+ arm.FuelMixMonthlyCapacity). Vintage
-- upsert: the scope is the intervals present in the body; never tombstones (§5.7).
--   @LastUpdated          the body's lastUpdated (Central, as published): stamped on every
--                         inserted or changed row; its Central month keys monthlyCapacity
--   @MonthlyCapacityJson  the body's monthlyCapacity object VERBATIM, e.g.
--                         {"Power Storage":21136,"Solar":40812,...}; NULL = do not touch
-- Checks (51602): every GenDateTime's offset is the Central offset its wall-clock must carry
-- (either -05:00 or -06:00 inside the fall-back repeated hour, where the offset is the
-- discriminator); no spring-gap wall-clock; within [@LastUpdated - 96 h, @LastUpdated + 26 h]
-- (the dashboard serves yesterday and today: a stamp far outside is a mis-parse).
-- Result counts are arm.FuelMix rows only; capacity changes go to arm.ApplyLog.Detail (a
-- capacity change must not read as "vintage changed").
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_FuelMix
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.FuelMix_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_FuelMix: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.FuelMix_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.FuelMix_Stage (LoadToken, GenDateTime, Fuel, Gen)
        SELECT @LoadToken, r.GenDateTime, r.Fuel, r.Gen
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_FuelMix
    @LoadToken           UNIQUEIDENTIFIER,
    @LastUpdated         DATETIMEOFFSET(0),
    @ExpectedRows        INT,
    @MaxDeleteFraction   DECIMAL(9,6)  = 0,   -- accepted, ignored: this apply never tombstones
    @ShrinkExempt        BIT           = 0,   -- accepted, ignored
    @MonthlyCapacityJson NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3),
            @Staged     INT,
            @Inserted   INT           = 0,
            @Updated    INT           = 0,
            @CapChanged INT           = 0,
            @Lock       INT,
            @Month      DATE,
            @FirstWall  DATETIME2(0),
            @LastWall   DATETIME2(0),
            @FirstAt    DATETIMEOFFSET(0),
            @LastAt     DATETIMEOFFSET(0),
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    DECLARE @Cap TABLE
    (
        Fuel       NVARCHAR(4000) NOT NULL,
        CapacityMw DECIMAL(19,3)  NULL,
        JsonType   INT            NOT NULL
    );

    IF (@LoadToken IS NULL
        OR @LastUpdated IS NULL
        OR DATEPART(TZOFFSET, @LastUpdated) NOT IN (-300, -360)
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0)
        BEGIN
            THROW 51600, N'arm.usp_Apply_FuelMix: invalid parameters (token, LastUpdated with a Central offset, and ExpectedRows are required).', 1;
        END

    IF (@MonthlyCapacityJson IS NOT NULL)
        BEGIN
            IF (ISJSON(@MonthlyCapacityJson) = 0 OR LEFT(LTRIM(@MonthlyCapacityJson), 1) <> N'{')
                BEGIN
                    THROW 51600, N'arm.usp_Apply_FuelMix: @MonthlyCapacityJson is not a JSON object.', 1;
                END

            INSERT INTO @Cap (Fuel, CapacityMw, JsonType)
                SELECT j.[key],
                       COALESCE(TRY_CONVERT(DECIMAL(19,3), j.[value]), TRY_CONVERT(DECIMAL(19,3), TRY_CONVERT(FLOAT, j.[value]))),
                       j.[type]
                    FROM OPENJSON(@MonthlyCapacityJson) AS j;

            IF (EXISTS (
                    SELECT 1
                        FROM @Cap AS c
                        WHERE c.JsonType <> 2
                           OR c.CapacityMw IS NULL
                           OR LEN(c.Fuel) = 0
                           OR LEN(c.Fuel) > 40
                )
                OR EXISTS (
                    SELECT 1
                        FROM @Cap AS c
                        GROUP BY c.Fuel
                        HAVING COUNT(*) > 1
                ))
                BEGIN
                    THROW 51600, N'arm.usp_Apply_FuelMix: @MonthlyCapacityJson holds a non-numeric capacity, an empty or over-long (> 40) fuel name, or a fuel twice.', 1;
                END
        END

    -- The Central month of lastUpdated: the stamp carries its Central offset, so its date part
    -- is the Central date.
    SET @Month = DATEFROMPARTS(YEAR(CONVERT(DATE, @LastUpdated)), MONTH(CONVERT(DATE, @LastUpdated)), 1);
    SET @Scope = CONCAT(N'fuel mix read, lastUpdated ', CONVERT(NVARCHAR(30), @LastUpdated, 126));

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.FuelMix.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_FuelMix: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    -- @FirstAt/@LastAt bound the read as INSTANTS (DATETIMEOFFSET compares in UTC), so the
    -- fall-back repeated hour orders correctly; the wall-clock pair is ApplyLog's display only.
    SELECT @Staged = COUNT(*),
           @FirstWall = MIN(CONVERT(DATETIME2(0), GenDateTime)),
           @LastWall = MAX(CONVERT(DATETIME2(0), GenDateTime)),
           @FirstAt = MIN(GenDateTime),
           @LastAt = MAX(GenDateTime)
        FROM arm.FuelMix_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_FuelMix: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.FuelMix_Stage AS s
                    CROSS APPLY (SELECT CONVERT(DATETIME2(0), s.GenDateTime) AS Wall, DATEPART(TZOFFSET, s.GenDateTime) AS OffsetMinutes) AS w
                    OUTER APPLY arm.fn_CentralInstant(w.Wall, 0) AS i
                WHERE s.LoadToken = @LoadToken
                  AND (   LEN(s.Fuel) = 0
                       OR i.IsGap IS NULL
                       OR i.IsGap = 1
                       OR (i.IsRepeatHour = 1 AND w.OffsetMinutes NOT IN (-300, -360))
                       OR (i.IsRepeatHour = 0 AND w.OffsetMinutes <> DATEPART(TZOFFSET, i.At))
                       OR s.GenDateTime < DATEADD(HOUR, -96, @LastUpdated)
                       OR s.GenDateTime > DATEADD(HOUR, 26, @LastUpdated))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_FuelMix: a staged interval has an empty fuel, a spring-gap wall-clock, an offset its Central wall-clock cannot carry, ',
                              N'or a stamp outside lastUpdated -96 h .. +26 h (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    UPDATE t
        SET t.Gen = s.Gen,
            t.LastUpdated = @LastUpdated,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.FuelMix AS t
            JOIN arm.FuelMix_Stage AS s
                ON  s.GenDateTime = t.GenDateTime
                AND s.Fuel = t.Fuel
        WHERE s.LoadToken = @LoadToken
          AND s.GenDateTime BETWEEN @FirstAt AND @LastAt
          AND t.GenDateTime BETWEEN @FirstAt AND @LastAt
          AND (t.IsDeleted = 1 OR t.Gen <> s.Gen);

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.FuelMix (GenDateTime, Fuel, Gen, LastUpdated, IsDeleted, ModifiedAtUtc, CreatedAtUtc)
        SELECT s.GenDateTime, s.Fuel, s.Gen, @LastUpdated, 0, @Now, @Now
            FROM arm.FuelMix_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.GenDateTime BETWEEN @FirstAt AND @LastAt
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.FuelMix AS t
                        WHERE t.GenDateTime BETWEEN @FirstAt AND @LastAt
                          AND t.GenDateTime = s.GenDateTime
                          AND t.Fuel = s.Fuel
                  );

    SET @Inserted = @@ROWCOUNT;

    IF (@MonthlyCapacityJson IS NOT NULL)
        BEGIN
            UPDATE c
                SET c.CapacityMw = x.CapacityMw,
                    c.LastUpdated = @LastUpdated,
                    c.ModifiedAtUtc = @Now
                FROM arm.FuelMixMonthlyCapacity AS c
                    JOIN @Cap AS x
                        ON x.Fuel = c.Fuel
                WHERE c.[Month] = @Month
                  AND c.CapacityMw <> x.CapacityMw;

            SET @CapChanged = @@ROWCOUNT;

            INSERT INTO arm.FuelMixMonthlyCapacity ([Month], Fuel, CapacityMw, LastUpdated, ModifiedAtUtc, CreatedAtUtc)
                SELECT @Month, CONVERT(VARCHAR(40), x.Fuel), x.CapacityMw, @LastUpdated, @Now, @Now
                    FROM @Cap AS x
                    WHERE NOT EXISTS (
                            SELECT 1
                                FROM arm.FuelMixMonthlyCapacity AS c
                                WHERE c.[Month] = @Month
                                  AND c.Fuel = x.Fuel
                          );

            SET @CapChanged += @@ROWCOUNT;
        END

    DELETE FROM arm.FuelMix_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.FuelMix', @Now, @LoadToken, NULL, @FirstWall, @LastWall, @LastUpdated,
                @Staged, @Inserted, @Updated, 0,
                LEFT(CONCAT(@Scope, N'; intervals ', CONVERT(CHAR(19), @FirstWall, 120), N' .. ', CONVERT(CHAR(19), @LastWall, 120),
                            N' (wall); monthlyCapacity ', CASE WHEN @MonthlyCapacityJson IS NULL THEN N'not sent' ELSE CONCAT(@CapChanged, N' row(s) changed for ', CONVERT(CHAR(7), @Month, 120)) END), 400));

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, 0 AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_FuelMixStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.FuelMix_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- §8.6 Price corrections (E1). Day-mirror family, guard 0, on the CORRECTION-TIME axis
-- (§5.8): the scope is (@Endpoint, PriceCorrectionWall BETWEEN @CorrectedFrom AND
-- @CorrectedTo), both bounds inclusive wall-clock, so a correction is never tombstoned by a
-- read of a different window. For an endpoint whose API lacks a priceCorrectionTime range
-- filter (§5.8's fallback), the loader passes @DeliveryFrom/@DeliveryTo INSTEAD and the scope
-- is the delivery-date window. Exactly one of the two pairs must be given. 0 rows in a window
-- is a legitimate empty read. Never applied to the node-price tables.
-- PriceCorrectionAt check (51602): NULL inside the fall-back repeated hour (ambiguous, no
-- flag), otherwise = arm.fn_CentralInstant(PriceCorrectionWall, 0); a spring-gap wall refused.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_PriceCorrection
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.PriceCorrection_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_PriceCorrection: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.PriceCorrection_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.PriceCorrection_Stage
    (
        LoadToken, Endpoint, DeliveryDate, DeliveryHour, DeliveryInterval, DSTFlag, PointName, PointType, PriceCorrectionWall,
        PriceOriginal, PriceCorrected, PriceCorrectionAt
    )
        SELECT @LoadToken, r.Endpoint, r.DeliveryDate, r.DeliveryHour, r.DeliveryInterval, r.DSTFlag, r.PointName, r.PointType,
               r.PriceCorrectionWall, r.PriceOriginal, r.PriceCorrected, r.PriceCorrectionAt
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Apply_PriceCorrection
    @LoadToken         UNIQUEIDENTIFIER,
    @Endpoint          VARCHAR(40),
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0,
    @ShrinkExempt      BIT          = 0,
    @CorrectedFrom     DATETIME2(0) = NULL,
    @CorrectedTo       DATETIME2(0) = NULL,
    @DeliveryFrom      DATE         = NULL,
    @DeliveryTo        DATE         = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3),
            @Staged     INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT           = 0,
            @Updated    INT           = 0,
            @Tombstoned INT           = 0,
            @Lock       INT,
            @ByTime     BIT,
            @IsDam      BIT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    -- The label rule is per endpoint (§5.8, §8.6), so an endpoint without one is refused here
    -- rather than applied unchecked: add its rule below before loading it.
    IF (@LoadToken IS NULL
        OR @Endpoint IS NULL
        OR @Endpoint NOT IN ('dam_price_corrections_spp', 'dam_price_corrections_eblmp', 'rtm_price_corrections_spp')
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1
        OR NOT (   (@CorrectedFrom IS NOT NULL AND @CorrectedTo IS NOT NULL AND @CorrectedFrom <= @CorrectedTo
                    AND @DeliveryFrom IS NULL AND @DeliveryTo IS NULL)
                OR (@DeliveryFrom IS NOT NULL AND @DeliveryTo IS NOT NULL AND @DeliveryFrom <= @DeliveryTo
                    AND @CorrectedFrom IS NULL AND @CorrectedTo IS NULL)))
        BEGIN
            THROW 51600, N'arm.usp_Apply_PriceCorrection: invalid parameters (token and ExpectedRows are required; Endpoint is one of dam_price_corrections_spp, dam_price_corrections_eblmp, rtm_price_corrections_spp; exactly one of CorrectedFrom<=CorrectedTo or DeliveryFrom<=DeliveryTo; 0 <= MaxDeleteFraction <= 1).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @ByTime = CASE WHEN @CorrectedFrom IS NOT NULL THEN 1 ELSE 0 END;
    SET @IsDam = CASE WHEN @Endpoint LIKE 'dam[_]price[_]corrections[_]%' THEN 1 ELSE 0 END;
    SET @Scope = CASE
                     WHEN @ByTime = 1 THEN CONCAT(@Endpoint, N' corrected ', CONVERT(CHAR(19), @CorrectedFrom, 120), N' .. ', CONVERT(CHAR(19), @CorrectedTo, 120))
                     ELSE CONCAT(@Endpoint, N' delivery ', CONVERT(CHAR(10), @DeliveryFrom, 23), N' .. ', CONVERT(CHAR(10), @DeliveryTo, 23), N' (fallback window)')
                 END;

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.PriceCorrection.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_PriceCorrection: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    SELECT @Staged = COUNT(*)
        FROM arm.PriceCorrection_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_PriceCorrection: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.PriceCorrection_Stage AS s
                    LEFT JOIN arm.CentralCalendar AS dc
                        ON dc.[Year] = YEAR(s.DeliveryDate)
                    OUTER APPLY arm.fn_CentralInstant(s.PriceCorrectionWall, 0) AS w
                WHERE s.LoadToken = @LoadToken
                  AND (   s.Endpoint <> @Endpoint
                       OR (@ByTime = 1 AND (s.PriceCorrectionWall < @CorrectedFrom OR s.PriceCorrectionWall > @CorrectedTo))
                       OR (@ByTime = 0 AND (s.DeliveryDate < @DeliveryFrom OR s.DeliveryDate > @DeliveryTo))
                       OR dc.[Year] IS NULL
                       OR s.DeliveryHour NOT BETWEEN 1 AND 24
                       -- DAM spp/eblmp: hourly, no interval (stored 0) and no point type (stored '').
                       -- RTM spp: 15-minute intervals 1..4 and a settlement point type (§8.6).
                       OR (@IsDam = 1 AND (s.DeliveryInterval <> 0 OR s.PointType <> ''))
                       OR (@IsDam = 0 AND (s.DeliveryInterval NOT BETWEEN 1 AND 4 OR s.PointType = ''))
                       OR (s.DSTFlag = 1 AND NOT (s.DeliveryDate = dc.FallBack AND s.DeliveryHour = 2))
                       OR (s.DeliveryDate = dc.SpringForward AND s.DeliveryHour = 3)
                       OR w.IsGap IS NULL
                       OR w.IsGap = 1
                       OR (w.IsRepeatHour = 1 AND s.PriceCorrectionAt IS NOT NULL)
                       OR (w.IsRepeatHour = 0
                           AND (   s.PriceCorrectionAt IS NULL
                                OR s.PriceCorrectionAt <> w.At
                                OR DATEPART(TZOFFSET, s.PriceCorrectionAt) <> DATEPART(TZOFFSET, w.At))))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_PriceCorrection: a staged row belongs to another endpoint, lies outside the window, carries a label the market does not publish ',
                              N'(DAM: interval 0 and point type ''''; RTM spp: interval 1..4 and a point type), ',
                              N'or a PriceCorrectionAt that differs from arm.fn_CentralInstant (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    SELECT @Live = COUNT(*)
        FROM arm.PriceCorrection AS t
        WHERE t.Endpoint = @Endpoint
          AND t.IsDeleted = 0
          AND (   (@ByTime = 1 AND t.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
               OR (@ByTime = 0 AND t.DeliveryDate BETWEEN @DeliveryFrom AND @DeliveryTo))
        OPTION (RECOMPILE);

    SELECT @Del = COUNT(*)
        FROM arm.PriceCorrection AS t
        WHERE t.Endpoint = @Endpoint
          AND t.IsDeleted = 0
          AND (   (@ByTime = 1 AND t.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
               OR (@ByTime = 0 AND t.DeliveryDate BETWEEN @DeliveryFrom AND @DeliveryTo))
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.PriceCorrection_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.Endpoint = @Endpoint
                      AND (   (@ByTime = 1 AND s.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
                           OR (@ByTime = 0 AND s.DeliveryDate BETWEEN @DeliveryFrom AND @DeliveryTo))
                      AND s.Endpoint = t.Endpoint
                      AND s.DeliveryDate = t.DeliveryDate
                      AND s.DeliveryHour = t.DeliveryHour
                      AND s.DeliveryInterval = t.DeliveryInterval
                      AND s.DSTFlag = t.DSTFlag
                      AND s.PointName = t.PointName
                      AND s.PointType = t.PointType
                      AND s.PriceCorrectionWall = t.PriceCorrectionWall
              )
        OPTION (RECOMPILE);

    IF (@ShrinkExempt = 0
        AND (   (@Staged = 0 AND @Live > 0)
             OR CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.PriceCorrection', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_PriceCorrection: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.PriceCorrection AS t
        WHERE t.Endpoint = @Endpoint
          AND t.IsDeleted = 0
          AND (   (@ByTime = 1 AND t.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
               OR (@ByTime = 0 AND t.DeliveryDate BETWEEN @DeliveryFrom AND @DeliveryTo))
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.PriceCorrection_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.Endpoint = @Endpoint
                      AND (   (@ByTime = 1 AND s.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
                           OR (@ByTime = 0 AND s.DeliveryDate BETWEEN @DeliveryFrom AND @DeliveryTo))
                      AND s.Endpoint = t.Endpoint
                      AND s.DeliveryDate = t.DeliveryDate
                      AND s.DeliveryHour = t.DeliveryHour
                      AND s.DeliveryInterval = t.DeliveryInterval
                      AND s.DSTFlag = t.DSTFlag
                      AND s.PointName = t.PointName
                      AND s.PointType = t.PointType
                      AND s.PriceCorrectionWall = t.PriceCorrectionWall
              )
        OPTION (RECOMPILE);

    SET @Tombstoned = @@ROWCOUNT;

    UPDATE t
        SET t.PriceOriginal = s.PriceOriginal,
            t.PriceCorrected = s.PriceCorrected,
            t.PriceCorrectionAt = s.PriceCorrectionAt,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.PriceCorrection AS t
            JOIN arm.PriceCorrection_Stage AS s
                ON  s.Endpoint = t.Endpoint
                AND s.DeliveryDate = t.DeliveryDate
                AND s.DeliveryHour = t.DeliveryHour
                AND s.DeliveryInterval = t.DeliveryInterval
                AND s.DSTFlag = t.DSTFlag
                AND s.PointName = t.PointName
                AND s.PointType = t.PointType
                AND s.PriceCorrectionWall = t.PriceCorrectionWall
        WHERE s.LoadToken = @LoadToken
          AND s.Endpoint = @Endpoint
          AND t.Endpoint = @Endpoint
          AND (   (@ByTime = 1 AND s.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
               OR (@ByTime = 0 AND s.DeliveryDate BETWEEN @DeliveryFrom AND @DeliveryTo))
          AND (   (@ByTime = 1 AND t.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
               OR (@ByTime = 0 AND t.DeliveryDate BETWEEN @DeliveryFrom AND @DeliveryTo))
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.PriceOriginal, s.PriceCorrected, s.PriceCorrectionAt
                    EXCEPT
                    SELECT t.PriceOriginal, t.PriceCorrected, t.PriceCorrectionAt
                  ))
        OPTION (RECOMPILE);

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.PriceCorrection
    (
        Endpoint, DeliveryDate, DeliveryHour, DeliveryInterval, DSTFlag, PointName, PointType, PriceCorrectionWall,
        PriceOriginal, PriceCorrected, PriceCorrectionAt, IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.Endpoint, s.DeliveryDate, s.DeliveryHour, s.DeliveryInterval, s.DSTFlag, s.PointName, s.PointType, s.PriceCorrectionWall,
               s.PriceOriginal, s.PriceCorrected, s.PriceCorrectionAt, 0, @Now, @Now
            FROM arm.PriceCorrection_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND s.Endpoint = @Endpoint
              AND (   (@ByTime = 1 AND s.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
                   OR (@ByTime = 0 AND s.DeliveryDate BETWEEN @DeliveryFrom AND @DeliveryTo))
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.PriceCorrection AS t
                        WHERE t.Endpoint = @Endpoint
                          AND (   (@ByTime = 1 AND t.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
                               OR (@ByTime = 0 AND t.DeliveryDate BETWEEN @DeliveryFrom AND @DeliveryTo))
                          AND t.Endpoint = s.Endpoint
                          AND t.DeliveryDate = s.DeliveryDate
                          AND t.DeliveryHour = s.DeliveryHour
                          AND t.DeliveryInterval = s.DeliveryInterval
                          AND t.DSTFlag = s.DSTFlag
                          AND t.PointName = s.PointName
                          AND t.PointType = s.PointType
                          AND t.PriceCorrectionWall = s.PriceCorrectionWall
                  )
            OPTION (RECOMPILE);

    SET @Inserted = @@ROWCOUNT;

    DELETE FROM arm.PriceCorrection_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.PriceCorrection', @Now, @LoadToken, @Endpoint,
                CASE WHEN @ByTime = 1 THEN @CorrectedFrom ELSE CONVERT(DATETIME2(0), @DeliveryFrom) END,
                CASE WHEN @ByTime = 1 THEN @CorrectedTo ELSE CONVERT(DATETIME2(0), @DeliveryTo) END,
                NULL, @Staged, @Inserted, @Updated, @Tombstoned, @Scope);

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_PriceCorrectionStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.PriceCorrection_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Stage_ScedPriceCorrection
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.ScedPriceCorrection_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_ScedPriceCorrection: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.ScedPriceCorrection_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.ScedPriceCorrection_Stage
    (
        LoadToken, ScedTimestamp, RepeatHourFlag, SettlementPoint, PriceCorrectionWall, LmpOriginal, LmpCorrected, PriceCorrectionAt
    )
        SELECT @LoadToken, r.ScedTimestamp, r.RepeatHourFlag, r.SettlementPoint, r.PriceCorrectionWall, r.LmpOriginal, r.LmpCorrected,
               r.PriceCorrectionAt
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- RTM splmp only. @Endpoint is optional (messages and arm.ApplyLog.ScopeKey); it defaults to
-- 'rtm_price_corrections_splmp', the name validator check 7 looks for.
CREATE OR ALTER PROCEDURE arm.usp_Apply_ScedPriceCorrection
    @LoadToken         UNIQUEIDENTIFIER,
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0,
    @ShrinkExempt      BIT          = 0,
    @CorrectedFrom     DATETIME2(0) = NULL,
    @CorrectedTo       DATETIME2(0) = NULL,
    @DeliveryFrom      DATE         = NULL,
    @DeliveryTo        DATE         = NULL,
    @Endpoint          VARCHAR(40)  = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3),
            @Staged     INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT           = 0,
            @Updated    INT           = 0,
            @Tombstoned INT           = 0,
            @Lock       INT,
            @ByTime     BIT,
            @WallFrom   DATETIME2(0),
            @WallTo     DATETIME2(0),
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1
        OR NOT (   (@CorrectedFrom IS NOT NULL AND @CorrectedTo IS NOT NULL AND @CorrectedFrom <= @CorrectedTo
                    AND @DeliveryFrom IS NULL AND @DeliveryTo IS NULL)
                OR (@DeliveryFrom IS NOT NULL AND @DeliveryTo IS NOT NULL AND @DeliveryFrom <= @DeliveryTo
                    AND @CorrectedFrom IS NULL AND @CorrectedTo IS NULL)))
        BEGIN
            THROW 51600, N'arm.usp_Apply_ScedPriceCorrection: invalid parameters (token and ExpectedRows are required; exactly one of CorrectedFrom<=CorrectedTo or DeliveryFrom<=DeliveryTo; 0 <= MaxDeleteFraction <= 1).', 1;
        END

    SET @Endpoint = ISNULL(NULLIF(@Endpoint, ''), 'rtm_price_corrections_splmp');
    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @ByTime = CASE WHEN @CorrectedFrom IS NOT NULL THEN 1 ELSE 0 END;
    -- The delivery fallback is a SCED-timestamp window [DeliveryFrom 00:00, DeliveryTo + 1 day).
    SET @WallFrom = CONVERT(DATETIME2(0), @DeliveryFrom);
    SET @WallTo = DATEADD(DAY, 1, CONVERT(DATETIME2(0), @DeliveryTo));
    SET @Scope = CASE
                     WHEN @ByTime = 1 THEN CONCAT(@Endpoint, N' corrected ', CONVERT(CHAR(19), @CorrectedFrom, 120), N' .. ', CONVERT(CHAR(19), @CorrectedTo, 120))
                     ELSE CONCAT(@Endpoint, N' SCED days ', CONVERT(CHAR(10), @DeliveryFrom, 23), N' .. ', CONVERT(CHAR(10), @DeliveryTo, 23), N' (fallback window)')
                 END;

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'ERCOT.arm.ScedPriceCorrection.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_ScedPriceCorrection: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    SET @Now = SYSUTCDATETIME();

    SELECT @Staged = COUNT(*)
        FROM arm.ScedPriceCorrection_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ScedPriceCorrection: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.ScedPriceCorrection_Stage AS s
                    LEFT JOIN arm.CentralCalendar AS c
                        ON c.[Year] = YEAR(s.ScedTimestamp)
                    OUTER APPLY arm.fn_CentralInstant(s.PriceCorrectionWall, 0) AS w
                WHERE s.LoadToken = @LoadToken
                  AND (   (@ByTime = 1 AND (s.PriceCorrectionWall < @CorrectedFrom OR s.PriceCorrectionWall > @CorrectedTo))
                       OR (@ByTime = 0 AND (s.ScedTimestamp < @WallFrom OR s.ScedTimestamp >= @WallTo))
                       OR c.[Year] IS NULL
                       OR (s.ScedTimestamp >= c.DstStartWall AND s.ScedTimestamp < DATEADD(HOUR, 1, c.DstStartWall))
                       OR (s.RepeatHourFlag = 1 AND NOT (s.ScedTimestamp >= c.RepeatFromWall AND s.ScedTimestamp < c.DstEndWall))
                       OR w.IsGap IS NULL
                       OR w.IsGap = 1
                       OR (w.IsRepeatHour = 1 AND s.PriceCorrectionAt IS NOT NULL)
                       OR (w.IsRepeatHour = 0
                           AND (   s.PriceCorrectionAt IS NULL
                                OR s.PriceCorrectionAt <> w.At
                                OR DATEPART(TZOFFSET, s.PriceCorrectionAt) <> DATEPART(TZOFFSET, w.At))))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ScedPriceCorrection: a staged row lies outside the window, inside the spring-forward gap, carries RepeatHourFlag outside the fall-back hour, ',
                              N'or a PriceCorrectionAt that differs from arm.fn_CentralInstant (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    SELECT @Live = COUNT(*)
        FROM arm.ScedPriceCorrection AS t
        WHERE t.IsDeleted = 0
          AND (   (@ByTime = 1 AND t.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
               OR (@ByTime = 0 AND t.ScedTimestamp >= @WallFrom AND t.ScedTimestamp < @WallTo))
        OPTION (RECOMPILE);

    SELECT @Del = COUNT(*)
        FROM arm.ScedPriceCorrection AS t
        WHERE t.IsDeleted = 0
          AND (   (@ByTime = 1 AND t.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
               OR (@ByTime = 0 AND t.ScedTimestamp >= @WallFrom AND t.ScedTimestamp < @WallTo))
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.ScedPriceCorrection_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND (   (@ByTime = 1 AND s.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
                           OR (@ByTime = 0 AND s.ScedTimestamp >= @WallFrom AND s.ScedTimestamp < @WallTo))
                      AND s.ScedTimestamp = t.ScedTimestamp
                      AND s.RepeatHourFlag = t.RepeatHourFlag
                      AND s.SettlementPoint = t.SettlementPoint
                      AND s.PriceCorrectionWall = t.PriceCorrectionWall
              )
        OPTION (RECOMPILE);

    IF (@ShrinkExempt = 0
        AND (   (@Staged = 0 AND @Live > 0)
             OR CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.ScedPriceCorrection', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_ScedPriceCorrection: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.ScedPriceCorrection AS t
        WHERE t.IsDeleted = 0
          AND (   (@ByTime = 1 AND t.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
               OR (@ByTime = 0 AND t.ScedTimestamp >= @WallFrom AND t.ScedTimestamp < @WallTo))
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.ScedPriceCorrection_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND (   (@ByTime = 1 AND s.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
                           OR (@ByTime = 0 AND s.ScedTimestamp >= @WallFrom AND s.ScedTimestamp < @WallTo))
                      AND s.ScedTimestamp = t.ScedTimestamp
                      AND s.RepeatHourFlag = t.RepeatHourFlag
                      AND s.SettlementPoint = t.SettlementPoint
                      AND s.PriceCorrectionWall = t.PriceCorrectionWall
              )
        OPTION (RECOMPILE);

    SET @Tombstoned = @@ROWCOUNT;

    UPDATE t
        SET t.LmpOriginal = s.LmpOriginal,
            t.LmpCorrected = s.LmpCorrected,
            t.PriceCorrectionAt = s.PriceCorrectionAt,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.ScedPriceCorrection AS t
            JOIN arm.ScedPriceCorrection_Stage AS s
                ON  s.ScedTimestamp = t.ScedTimestamp
                AND s.RepeatHourFlag = t.RepeatHourFlag
                AND s.SettlementPoint = t.SettlementPoint
                AND s.PriceCorrectionWall = t.PriceCorrectionWall
        WHERE s.LoadToken = @LoadToken
          AND (   (@ByTime = 1 AND s.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
               OR (@ByTime = 0 AND s.ScedTimestamp >= @WallFrom AND s.ScedTimestamp < @WallTo))
          AND (   (@ByTime = 1 AND t.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
               OR (@ByTime = 0 AND t.ScedTimestamp >= @WallFrom AND t.ScedTimestamp < @WallTo))
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.LmpOriginal, s.LmpCorrected, s.PriceCorrectionAt
                    EXCEPT
                    SELECT t.LmpOriginal, t.LmpCorrected, t.PriceCorrectionAt
                  ))
        OPTION (RECOMPILE);

    SET @Updated = @@ROWCOUNT;

    INSERT INTO arm.ScedPriceCorrection
    (
        ScedTimestamp, RepeatHourFlag, SettlementPoint, PriceCorrectionWall, LmpOriginal, LmpCorrected, PriceCorrectionAt,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.ScedTimestamp, s.RepeatHourFlag, s.SettlementPoint, s.PriceCorrectionWall, s.LmpOriginal, s.LmpCorrected, s.PriceCorrectionAt,
               0, @Now, @Now
            FROM arm.ScedPriceCorrection_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND (   (@ByTime = 1 AND s.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
                   OR (@ByTime = 0 AND s.ScedTimestamp >= @WallFrom AND s.ScedTimestamp < @WallTo))
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.ScedPriceCorrection AS t
                        WHERE (   (@ByTime = 1 AND t.PriceCorrectionWall BETWEEN @CorrectedFrom AND @CorrectedTo)
                               OR (@ByTime = 0 AND t.ScedTimestamp >= @WallFrom AND t.ScedTimestamp < @WallTo))
                          AND t.ScedTimestamp = s.ScedTimestamp
                          AND t.RepeatHourFlag = s.RepeatHourFlag
                          AND t.SettlementPoint = s.SettlementPoint
                          AND t.PriceCorrectionWall = s.PriceCorrectionWall
                  )
            OPTION (RECOMPILE);

    SET @Inserted = @@ROWCOUNT;

    DELETE FROM arm.ScedPriceCorrection_Stage
        WHERE LoadToken = @LoadToken;

    INSERT INTO arm.ApplyLog (TableName, AppliedAtUtc, LoadToken, ScopeKey, ScopeFrom, ScopeTo, SourceStampAt,
                              StagedRows, Inserted, Updated, Tombstoned, Detail)
        VALUES (N'arm.ScedPriceCorrection', @Now, @LoadToken, @Endpoint,
                CASE WHEN @ByTime = 1 THEN @CorrectedFrom ELSE @WallFrom END,
                CASE WHEN @ByTime = 1 THEN @CorrectedTo ELSE CONVERT(DATETIME2(0), @DeliveryTo) END,
                NULL, @Staged, @Inserted, @Updated, @Tombstoned, @Scope);

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_ScedPriceCorrectionStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.ScedPriceCorrection_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- R4: Mako-shaped views (design §8.7, §9.3). Every arm -> Mako rule lives ONCE, here:
-- 'N'/'Y' flags, Mako types (REAL/FLOAT/SMALLDATETIME/DATETIME, VARCHAR widths), the
-- fuel-mix pivot, PostedRepeatFlag, the SCED ReportDate. The Mako merge procs
-- (Mako.DLP.merge_ercot, _sced, _dam_lmp) read them cross-database as ERCOT.arm.vw_Mako_<X>,
-- and arm.usp_CompareArmToMako (004) reads the same views, so the shadow compares exactly
-- what the merges write.
--
-- Each view exposes exactly the Mako target's data columns, by Mako name and in Mako type and
-- order (§13a item 1), WITHOUT Id, API_Log_Id, ReportId, RecordDate, dlp_last_update,
-- update_timestamp, IsDLP (the merge sets those); then the columns the ERCOT hotfixes append;
-- then ModifiedAtUtc (the R2 cursor) and IsDeleted (the delete branch). Tombstoned arm rows
-- ARE exposed (IsDeleted = 1). The full contract is listed at the end of this file.
--
-- Five views select from an inline function, arm.fn_Mako_<X>(@From, @To), called with open
-- bounds. The function holds the mapping; the view is the contract surface. Inline functions
-- expand like views, so a merge's predicate on ModifiedAtUtc still seeks
-- IX_<T>_ModifiedAtUtc. They exist because those views' window column is a CAST of the base
-- column (PostedDateTime, SCEDTimestamp), which no predicate on the view can seek: 004 calls
-- the function with a base-column window instead, so a one-day compare of arm.ScedLmp is a
-- clustered range read, not a scan of every SCED day. A merge proc may use them the same way.
-- =====================================================================================

-- ercot.Actual_System_Load_by_Forecast_Zone. DSTFlag is BIT in Mako.
CREATE OR ALTER VIEW arm.vw_Mako_ActualSystemLoad
AS
SELECT t.OperatingDay,
       t.HourEnding,
       CAST(t.North AS FLOAT) AS North,
       CAST(t.South AS FLOAT) AS South,
       CAST(t.West AS FLOAT) AS West,
       CAST(t.Houston AS FLOAT) AS Houston,
       CAST(t.Total AS FLOAT) AS Total,
       t.DSTFlag,
       t.ModifiedAtUtc,
       t.IsDeleted
    FROM arm.ActualSystemLoad AS t;
GO

-- ercot.LF_By_Model_Study_Area. PostedDateTime = CAST(PostedWall AS SMALLDATETIME): exact for
-- whole-minute postings (HH:30:00; once 12:32:00, §13a). merge_ercot refuses (51721) an LF
-- PostedWall with non-zero seconds rather than let the cast round it.
CREATE OR ALTER FUNCTION arm.fn_Mako_LfStudyArea
(
    @PostedFrom DATETIME2(0),
    @PostedTo   DATETIME2(0)
)
RETURNS TABLE
AS
RETURN
    SELECT CAST(t.PostedWall AS SMALLDATETIME) AS PostedDateTime,
           t.DeliveryDate,
           t.HourEnding,
           CAST(t.Valley AS FLOAT) AS Valley,
           CAST(t.Model AS VARCHAR(50)) AS Model,
           t.DSTFlag,
           t.PostedRepeatFlag,
           t.ModifiedAtUtc,
           t.IsDeleted
        FROM arm.LoadForecastStudyArea AS t
        WHERE t.PostedWall >= @PostedFrom
          AND t.PostedWall < @PostedTo;
GO

CREATE OR ALTER VIEW arm.vw_Mako_LfStudyArea
AS
SELECT f.PostedDateTime, f.DeliveryDate, f.HourEnding, f.Valley, f.Model, f.DSTFlag, f.PostedRepeatFlag,
       f.ModifiedAtUtc, f.IsDeleted
    FROM arm.fn_Mako_LfStudyArea(CONVERT(DATETIME2(0), '19000101', 112), CONVERT(DATETIME2(0), '99991231', 112)) AS f;
GO

-- ercot.LF_By_Model_Weather_Zone.
CREATE OR ALTER FUNCTION arm.fn_Mako_LfWeatherZone
(
    @PostedFrom DATETIME2(0),
    @PostedTo   DATETIME2(0)
)
RETURNS TABLE
AS
RETURN
    SELECT CAST(t.PostedWall AS SMALLDATETIME) AS PostedDateTime,
           t.DeliveryDate,
           t.HourEnding,
           CAST(t.Coast AS FLOAT) AS Coast,
           CAST(t.East AS FLOAT) AS East,
           CAST(t.FarWest AS FLOAT) AS FarWest,
           CAST(t.North AS FLOAT) AS North,
           CAST(t.NorthCentral AS FLOAT) AS NorthCentral,
           CAST(t.SouthCentral AS FLOAT) AS SouthCentral,
           CAST(t.Southern AS FLOAT) AS Southern,
           CAST(t.West AS FLOAT) AS West,
           CAST(t.SystemTotal AS FLOAT) AS SystemTotal,
           CAST(t.Model AS VARCHAR(50)) AS Model,
           t.InUseFlag,
           t.DSTFlag,
           t.PostedRepeatFlag,
           t.ModifiedAtUtc,
           t.IsDeleted
        FROM arm.LoadForecastWeatherZone AS t
        WHERE t.PostedWall >= @PostedFrom
          AND t.PostedWall < @PostedTo;
GO

CREATE OR ALTER VIEW arm.vw_Mako_LfWeatherZone
AS
SELECT f.PostedDateTime, f.DeliveryDate, f.HourEnding,
       f.Coast, f.East, f.FarWest, f.North, f.NorthCentral, f.SouthCentral, f.Southern, f.West, f.SystemTotal,
       f.Model, f.InUseFlag, f.DSTFlag, f.PostedRepeatFlag,
       f.ModifiedAtUtc, f.IsDeleted
    FROM arm.fn_Mako_LfWeatherZone(CONVERT(DATETIME2(0), '19000101', 112), CONVERT(DATETIME2(0), '99991231', 112)) AS f;
GO

-- ercot.WPP_Hourly_Actual_Forecast_Geo. PostedDateTime = CAST(PostedWall AS DATETIME): exact
-- for whole seconds (WPP postings carry varying seconds).
CREATE OR ALTER FUNCTION arm.fn_Mako_Wpp
(
    @PostedFrom DATETIME2(0),
    @PostedTo   DATETIME2(0)
)
RETURNS TABLE
AS
RETURN
    SELECT CAST(t.PostedWall AS DATETIME) AS PostedDateTime,
           t.DeliveryDate,
           t.HourEnding,
           CAST(t.GenSystemWide AS FLOAT) AS GenSystemWide,
           CAST(t.COPHSLSystemWide AS FLOAT) AS COPHSLSystemWide,
           CAST(t.STWPFSystemWide AS FLOAT) AS STWPFSystemWide,
           CAST(t.WGRPPSystemWide AS FLOAT) AS WGRPPSystemWide,
           CAST(t.GenPanhandle AS FLOAT) AS GenPanhandle,
           CAST(t.COPHSLPanhandle AS FLOAT) AS COPHSLPanhandle,
           CAST(t.STWPFPanhandle AS FLOAT) AS STWPFPanhandle,
           CAST(t.WGRPPPanhandle AS FLOAT) AS WGRPPPanhandle,
           CAST(t.GenCoastal AS FLOAT) AS GenCoastal,
           CAST(t.COPHSLCoastal AS FLOAT) AS COPHSLCoastal,
           CAST(t.STWPFCoastal AS FLOAT) AS STWPFCoastal,
           CAST(t.WGRPPCoastal AS FLOAT) AS WGRPPCoastal,
           CAST(t.GenSouth AS FLOAT) AS GenSouth,
           CAST(t.COPHSLSouth AS FLOAT) AS COPHSLSouth,
           CAST(t.STWPFSouth AS FLOAT) AS STWPFSouth,
           CAST(t.WGRPPSouth AS FLOAT) AS WGRPPSouth,
           CAST(t.GenWest AS FLOAT) AS GenWest,
           CAST(t.COPHSLWest AS FLOAT) AS COPHSLWest,
           CAST(t.STWPFWest AS FLOAT) AS STWPFWest,
           CAST(t.WGRPPWest AS FLOAT) AS WGRPPWest,
           CAST(t.GenNorth AS FLOAT) AS GenNorth,
           CAST(t.COPHSLNorth AS FLOAT) AS COPHSLNorth,
           CAST(t.STWPFNorth AS FLOAT) AS STWPFNorth,
           CAST(t.WGRPPNorth AS FLOAT) AS WGRPPNorth,
           CAST(t.HSLSystemWide AS FLOAT) AS HSLSystemWide,
           t.DSTFlag,
           t.PostedRepeatFlag,
           t.ModifiedAtUtc,
           t.IsDeleted
        FROM arm.WindPowerForecast AS t
        WHERE t.PostedWall >= @PostedFrom
          AND t.PostedWall < @PostedTo;
GO

CREATE OR ALTER VIEW arm.vw_Mako_Wpp
AS
SELECT f.PostedDateTime, f.DeliveryDate, f.HourEnding,
       f.GenSystemWide, f.COPHSLSystemWide, f.STWPFSystemWide, f.WGRPPSystemWide,
       f.GenPanhandle, f.COPHSLPanhandle, f.STWPFPanhandle, f.WGRPPPanhandle,
       f.GenCoastal, f.COPHSLCoastal, f.STWPFCoastal, f.WGRPPCoastal,
       f.GenSouth, f.COPHSLSouth, f.STWPFSouth, f.WGRPPSouth,
       f.GenWest, f.COPHSLWest, f.STWPFWest, f.WGRPPWest,
       f.GenNorth, f.COPHSLNorth, f.STWPFNorth, f.WGRPPNorth,
       f.HSLSystemWide, f.DSTFlag, f.PostedRepeatFlag,
       f.ModifiedAtUtc, f.IsDeleted
    FROM arm.fn_Mako_Wpp(CONVERT(DATETIME2(0), '19000101', 112), CONVERT(DATETIME2(0), '99991231', 112)) AS f;
GO

-- ercot.SPP_Hourly_Actual_Forecast_Geo (solar; "SPP" here is Solar Power Production).
CREATE OR ALTER FUNCTION arm.fn_Mako_SppGeo
(
    @PostedFrom DATETIME2(0),
    @PostedTo   DATETIME2(0)
)
RETURNS TABLE
AS
RETURN
    SELECT CAST(t.PostedWall AS DATETIME) AS PostedDateTime,
           t.DeliveryDate,
           t.HourEnding,
           CAST(t.GenSystemWide AS FLOAT) AS GenSystemWide,
           CAST(t.COPHSLSystemWide AS FLOAT) AS COPHSLSystemWide,
           CAST(t.STPPFSystemWide AS FLOAT) AS STPPFSystemWide,
           CAST(t.PVGRPPSystemWide AS FLOAT) AS PVGRPPSystemWide,
           CAST(t.GenCenterWest AS FLOAT) AS GenCenterWest,
           CAST(t.COPHSLCenterWest AS FLOAT) AS COPHSLCenterWest,
           CAST(t.STPPFCenterWest AS FLOAT) AS STPPFCenterWest,
           CAST(t.PVGRPPCenterWest AS FLOAT) AS PVGRPPCenterWest,
           CAST(t.GenNorthWest AS FLOAT) AS GenNorthWest,
           CAST(t.COPHSLNorthWest AS FLOAT) AS COPHSLNorthWest,
           CAST(t.STPPFNorthWest AS FLOAT) AS STPPFNorthWest,
           CAST(t.PVGRPPNorthWest AS FLOAT) AS PVGRPPNorthWest,
           CAST(t.GenFarWest AS FLOAT) AS GenFarWest,
           CAST(t.COPHSLFarWest AS FLOAT) AS COPHSLFarWest,
           CAST(t.STPPFFarWest AS FLOAT) AS STPPFFarWest,
           CAST(t.PVGRPPFarWest AS FLOAT) AS PVGRPPFarWest,
           CAST(t.GenFarEast AS FLOAT) AS GenFarEast,
           CAST(t.COPHSLFarEast AS FLOAT) AS COPHSLFarEast,
           CAST(t.STPPFFarEast AS FLOAT) AS STPPFFarEast,
           CAST(t.PVGRPPFarEast AS FLOAT) AS PVGRPPFarEast,
           CAST(t.GenSouthEast AS FLOAT) AS GenSouthEast,
           CAST(t.COPHSLSouthEast AS FLOAT) AS COPHSLSouthEast,
           CAST(t.STPPFSouthEast AS FLOAT) AS STPPFSouthEast,
           CAST(t.PVGRPPSouthEast AS FLOAT) AS PVGRPPSouthEast,
           CAST(t.GenCenterEast AS FLOAT) AS GenCenterEast,
           CAST(t.COPHSLCenterEast AS FLOAT) AS COPHSLCenterEast,
           CAST(t.STPPFCenterEast AS FLOAT) AS STPPFCenterEast,
           CAST(t.PVGRPPCenterEast AS FLOAT) AS PVGRPPCenterEast,
           CAST(t.HSLSystemWide AS FLOAT) AS HSLSystemWide,
           t.DSTFlag,
           t.PostedRepeatFlag,
           t.ModifiedAtUtc,
           t.IsDeleted
        FROM arm.SolarPowerForecast AS t
        WHERE t.PostedWall >= @PostedFrom
          AND t.PostedWall < @PostedTo;
GO

CREATE OR ALTER VIEW arm.vw_Mako_SppGeo
AS
SELECT f.PostedDateTime, f.DeliveryDate, f.HourEnding,
       f.GenSystemWide, f.COPHSLSystemWide, f.STPPFSystemWide, f.PVGRPPSystemWide,
       f.GenCenterWest, f.COPHSLCenterWest, f.STPPFCenterWest, f.PVGRPPCenterWest,
       f.GenNorthWest, f.COPHSLNorthWest, f.STPPFNorthWest, f.PVGRPPNorthWest,
       f.GenFarWest, f.COPHSLFarWest, f.STPPFFarWest, f.PVGRPPFarWest,
       f.GenFarEast, f.COPHSLFarEast, f.STPPFFarEast, f.PVGRPPFarEast,
       f.GenSouthEast, f.COPHSLSouthEast, f.STPPFSouthEast, f.PVGRPPSouthEast,
       f.GenCenterEast, f.COPHSLCenterEast, f.STPPFCenterEast, f.PVGRPPCenterEast,
       f.HSLSystemWide, f.DSTFlag, f.PostedRepeatFlag,
       f.ModifiedAtUtc, f.IsDeleted
    FROM arm.fn_Mako_SppGeo(CONVERT(DATETIME2(0), '19000101', 112), CONVERT(DATETIME2(0), '99991231', 112)) AS f;
GO

-- ercot.Fuel_Mix: the long arm.FuelMix pivoted by arm.FuelMixFuel.MakoColumn (§9.3).
--   GenDateTime  the arm stamp's wall-clock as SMALLDATETIME (5-minute stamps: exact)
--   DSTFlag      1 for the fall-back day's SECOND 01:xx occurrence (offset -06:00 inside the
--                repeated hour), else 0 - with GenDateTime it is the Mako key after EH1
--   a fuel absent from an interval (no live arm row) is NULL (decision C), never 0
--   ModifiedAtUtc = the newest of the interval's fuel rows; IsDeleted = 1 only when no fuel
--   row of the interval is live
-- A fuel whose MakoColumn is NULL (an unseeded new fuel) is ignored here.
-- ⚠ This view aggregates, so a predicate on its ModifiedAtUtc cannot seek: a merge should find
-- touched intervals on arm.FuelMix's IX_FuelMix_ModifiedAtUtc first (~2,880 rows a day).
CREATE OR ALTER VIEW arm.vw_Mako_FuelMix
AS
SELECT CAST(g.Wall AS SMALLDATETIME) AS GenDateTime,
       MAX(CASE WHEN f.MakoColumn = 'CoalAndLignite' AND m.IsDeleted = 0 THEN CAST(m.Gen AS FLOAT) END) AS CoalAndLignite,
       MAX(CASE WHEN f.MakoColumn = 'Hydro' AND m.IsDeleted = 0 THEN CAST(m.Gen AS FLOAT) END) AS Hydro,
       MAX(CASE WHEN f.MakoColumn = 'NaturalGas' AND m.IsDeleted = 0 THEN CAST(m.Gen AS FLOAT) END) AS NaturalGas,
       MAX(CASE WHEN f.MakoColumn = 'Nuclear' AND m.IsDeleted = 0 THEN CAST(m.Gen AS FLOAT) END) AS Nuclear,
       MAX(CASE WHEN f.MakoColumn = 'Other' AND m.IsDeleted = 0 THEN CAST(m.Gen AS FLOAT) END) AS Other,
       MAX(CASE WHEN f.MakoColumn = 'PowerStorage' AND m.IsDeleted = 0 THEN CAST(m.Gen AS FLOAT) END) AS PowerStorage,
       MAX(CASE WHEN f.MakoColumn = 'Solar' AND m.IsDeleted = 0 THEN CAST(m.Gen AS FLOAT) END) AS Solar,
       MAX(CASE WHEN f.MakoColumn = 'Wind' AND m.IsDeleted = 0 THEN CAST(m.Gen AS FLOAT) END) AS Wind,
       g.DSTFlag,
       MAX(CASE WHEN f.MakoColumn = 'PowerStorageCharging' AND m.IsDeleted = 0 THEN CAST(m.Gen AS FLOAT) END) AS PowerStorageCharging,
       MAX(CASE WHEN f.MakoColumn = 'PowerStorageDischarging' AND m.IsDeleted = 0 THEN CAST(m.Gen AS FLOAT) END) AS PowerStorageDischarging,
       MAX(m.ModifiedAtUtc) AS ModifiedAtUtc,
       CAST(CASE WHEN MAX(CASE WHEN m.IsDeleted = 0 THEN 1 ELSE 0 END) = 1 THEN 0 ELSE 1 END AS BIT) AS IsDeleted
    FROM arm.FuelMix AS m
        LEFT JOIN arm.FuelMixFuel AS f
            ON f.Fuel = m.Fuel
        CROSS APPLY (
            SELECT CONVERT(DATETIME2(0), m.GenDateTime) AS Wall,
                   CAST(CASE
                            WHEN DATEPART(TZOFFSET, m.GenDateTime) = -360
                             AND EXISTS (
                                    SELECT 1
                                        FROM arm.CentralCalendar AS c
                                        WHERE c.[Year] = DATEPART(YEAR, m.GenDateTime)
                                          AND CONVERT(DATETIME2(0), m.GenDateTime) >= c.RepeatFromWall
                                          AND CONVERT(DATETIME2(0), m.GenDateTime) < c.DstEndWall
                                 ) THEN 1
                            ELSE 0
                        END AS BIT) AS DSTFlag
        ) AS g
    GROUP BY g.Wall, g.DSTFlag;
GO

-- vendor.ERCOT_DAM_Settlement_Point_Prices. Price as REAL (ER3: exact image of a 2-dp value;
-- the Mako view rounds); DSTFlag 'N'/'Y' as varchar(5).
CREATE OR ALTER VIEW arm.vw_Mako_DamSpp
AS
SELECT t.DeliveryDate,
       t.HourEnding,
       t.SettlementPoint,
       CAST(t.Price AS REAL) AS SettlementPointPrice,
       CAST(CASE WHEN t.DSTFlag = 1 THEN 'Y' ELSE 'N' END AS VARCHAR(5)) AS DSTFlag,
       t.ModifiedAtUtc,
       t.IsDeleted
    FROM arm.DamSettlementPointPrice AS t;
GO

-- vendor.ERCOT_DAM_Load_Zone_Hub_Prices (annual NP4-180-ER).
CREATE OR ALTER VIEW arm.vw_Mako_DamHubZone
AS
SELECT t.DeliveryDate,
       t.HourEnding,
       CAST(CASE WHEN t.RepeatedHourFlag = 1 THEN 'Y' ELSE 'N' END AS VARCHAR(5)) AS RepeatedHourFlag,
       t.SettlementPoint,
       CAST(t.Price AS REAL) AS SettlementPointPrice,
       t.ModifiedAtUtc,
       t.IsDeleted
    FROM arm.DamHubZonePrice AS t;
GO

-- vendor.ERCOT_RTM_Load_Zone_Hub_Prices (annual NP6-785-ER).
CREATE OR ALTER VIEW arm.vw_Mako_RtmHubZone
AS
SELECT t.DeliveryDate,
       t.DeliveryHour,
       t.DeliveryInterval,
       CAST(CASE WHEN t.RepeatedHourFlag = 1 THEN 'Y' ELSE 'N' END AS VARCHAR(5)) AS RepeatedHourFlag,
       t.SettlementPointName,
       t.SettlementPointType,
       CAST(t.Price AS REAL) AS SettlementPointPrice,
       t.ModifiedAtUtc,
       t.IsDeleted
    FROM arm.RtmHubZonePrice AS t;
GO

-- NEW vendor.ERCOT_Price_Corrections (EH1, ER5): arm.PriceCorrection's columns under arm's
-- names; prices FLOAT; other types as arm.
CREATE OR ALTER VIEW arm.vw_Mako_PriceCorrection
AS
SELECT t.Endpoint,
       t.DeliveryDate,
       t.DeliveryHour,
       t.DeliveryInterval,
       t.DSTFlag,
       t.PointName,
       t.PointType,
       t.PriceCorrectionWall,
       CAST(t.PriceOriginal AS FLOAT) AS PriceOriginal,
       CAST(t.PriceCorrected AS FLOAT) AS PriceCorrected,
       t.PriceCorrectionAt,
       t.ModifiedAtUtc,
       t.IsDeleted
    FROM arm.PriceCorrection AS t;
GO

-- NEW vendor.ERCOT_SCED_Price_Corrections (EH1, ER5 as revised in §13a).
CREATE OR ALTER VIEW arm.vw_Mako_ScedPriceCorrection
AS
SELECT t.ScedTimestamp,
       t.RepeatHourFlag,
       t.SettlementPoint,
       t.PriceCorrectionWall,
       CAST(t.LmpOriginal AS FLOAT) AS LmpOriginal,
       CAST(t.LmpCorrected AS FLOAT) AS LmpCorrected,
       t.PriceCorrectionAt,
       t.ModifiedAtUtc,
       t.IsDeleted
    FROM arm.ScedPriceCorrection AS t;
GO

-- vendor.ERCOT_LMPSROSNODENP (rebuilt by EH5): SCEDTimestamp DATETIME (exact for whole
-- seconds), RepeatedHourFlag 'N'/'Y' varchar(10) (the stored form, §13a item 2),
-- SettlementPoint varchar(150), LMP FLOAT, and the appended ReportDate varchar(50) =
-- CONVERT(varchar(19), SCEDTimestamp, 120) (equal to the logged value in 30/30 files).
CREATE OR ALTER FUNCTION arm.fn_Mako_Sced
(
    @ScedFrom DATETIME2(0),
    @ScedTo   DATETIME2(0)
)
RETURNS TABLE
AS
RETURN
    SELECT CAST(t.ScedTimestamp AS DATETIME) AS SCEDTimestamp,
           CAST(CASE WHEN t.RepeatHourFlag = 1 THEN 'Y' ELSE 'N' END AS VARCHAR(10)) AS RepeatedHourFlag,
           CAST(t.SettlementPoint AS VARCHAR(150)) AS SettlementPoint,
           CAST(t.Lmp AS FLOAT) AS LMP,
           CAST(CONVERT(VARCHAR(19), t.ScedTimestamp, 120) AS VARCHAR(50)) AS ReportDate,
           t.ModifiedAtUtc,
           t.IsDeleted
        FROM arm.ScedLmp AS t
        WHERE t.ScedTimestamp >= @ScedFrom
          AND t.ScedTimestamp < @ScedTo;
GO

CREATE OR ALTER VIEW arm.vw_Mako_Sced
AS
SELECT f.SCEDTimestamp, f.RepeatedHourFlag, f.SettlementPoint, f.LMP, f.ReportDate, f.ModifiedAtUtc, f.IsDeleted
    FROM arm.fn_Mako_Sced(CONVERT(DATETIME2(0), '19000101', 112), CONVERT(DATETIME2(0), '99991231', 112)) AS f;
GO

-- vendor.ERCOT_DAM_Hourly_LMPs (in place, EH4): LMP REAL, DSTFlag 'N'/'Y' varchar(10) (the
-- stored form over the full history, §13a item 2). DeliveryDate passes through, so the merge's
-- one-day batch is a clustered range read.
CREATE OR ALTER VIEW arm.vw_Mako_DamLmp
AS
SELECT t.DeliveryDate,
       t.HourEnding,
       t.BusName,
       CAST(t.Lmp AS REAL) AS LMP,
       CAST(CASE WHEN t.DSTFlag = 1 THEN 'Y' ELSE 'N' END AS VARCHAR(10)) AS DSTFlag,
       t.ModifiedAtUtc,
       t.IsDeleted
    FROM arm.DamHourlyLmp AS t;
GO

-- =====================================================================================
-- Consumer views (§8.7): live rows only, labels as published, plus the Central instants of
-- §3.2 (HourStartAt/HourEndingAt, IntervalEndingAt, ScedAt, ...). The node-price tables store
-- labels only; their instants come from arm.CentralCalendar here.
-- =====================================================================================

CREATE OR ALTER VIEW arm.vw_ActualSystemLoad
AS
SELECT t.OperatingDay,
       t.HourEnding,
       t.DSTFlag,
       DATEADD(HOUR, -1, t.HourEndingAt) AS HourStartAt,
       t.HourEndingAt,
       t.North,
       t.South,
       t.West,
       t.Houston,
       t.Total,
       t.Source,
       t.ArchiveDocId,
       t.ModifiedAtUtc
    FROM arm.ActualSystemLoad AS t
    WHERE t.IsDeleted = 0;
GO

CREATE OR ALTER VIEW arm.vw_LoadForecastWeatherZone
AS
SELECT t.PostedWall,
       t.PostedRepeatFlag,
       t.PostedAt,
       t.DeliveryDate,
       t.HourEnding,
       t.DSTFlag,
       i.EndAt AS HourEndingAt,
       t.Model,
       t.Coast, t.East, t.FarWest, t.North, t.NorthCentral, t.SouthCentral, t.Southern, t.West, t.SystemTotal,
       t.InUseFlag,
       t.Source,
       t.ArchiveDocId,
       t.ModifiedAtUtc
    FROM arm.LoadForecastWeatherZone AS t
        OUTER APPLY arm.fn_CentralLabelEnd(DATEADD(HOUR, t.HourEnding, CONVERT(DATETIME2(0), t.DeliveryDate)), t.DSTFlag) AS i
    WHERE t.IsDeleted = 0;
GO

CREATE OR ALTER VIEW arm.vw_LoadForecastStudyArea
AS
SELECT t.PostedWall,
       t.PostedRepeatFlag,
       t.PostedAt,
       t.DeliveryDate,
       t.HourEnding,
       t.DSTFlag,
       i.EndAt AS HourEndingAt,
       t.Model,
       t.Valley,
       t.Source,
       t.ArchiveDocId,
       t.ModifiedAtUtc
    FROM arm.LoadForecastStudyArea AS t
        OUTER APPLY arm.fn_CentralLabelEnd(DATEADD(HOUR, t.HourEnding, CONVERT(DATETIME2(0), t.DeliveryDate)), t.DSTFlag) AS i
    WHERE t.IsDeleted = 0;
GO

-- WPP labels the spring-forward day 1, 2, 4..24, solar 1, 3..24; both HE 2 and HE 3 of that
-- day end at 08:00Z (§3.2), so one rule serves both.
CREATE OR ALTER VIEW arm.vw_WindPowerForecast
AS
SELECT t.PostedWall,
       t.PostedRepeatFlag,
       t.PostedAt,
       t.DeliveryDate,
       t.HourEnding,
       t.DSTFlag,
       i.EndAt AS HourEndingAt,
       t.GenSystemWide, t.COPHSLSystemWide, t.STWPFSystemWide, t.WGRPPSystemWide,
       t.GenPanhandle, t.COPHSLPanhandle, t.STWPFPanhandle, t.WGRPPPanhandle,
       t.GenCoastal, t.COPHSLCoastal, t.STWPFCoastal, t.WGRPPCoastal,
       t.GenSouth, t.COPHSLSouth, t.STWPFSouth, t.WGRPPSouth,
       t.GenWest, t.COPHSLWest, t.STWPFWest, t.WGRPPWest,
       t.GenNorth, t.COPHSLNorth, t.STWPFNorth, t.WGRPPNorth,
       t.HSLSystemWide,
       t.Source,
       t.ArchiveDocId,
       t.ModifiedAtUtc
    FROM arm.WindPowerForecast AS t
        OUTER APPLY arm.fn_CentralLabelEnd(DATEADD(HOUR, t.HourEnding, CONVERT(DATETIME2(0), t.DeliveryDate)), t.DSTFlag) AS i
    WHERE t.IsDeleted = 0;
GO

CREATE OR ALTER VIEW arm.vw_SolarPowerForecast
AS
SELECT t.PostedWall,
       t.PostedRepeatFlag,
       t.PostedAt,
       t.DeliveryDate,
       t.HourEnding,
       t.DSTFlag,
       i.EndAt AS HourEndingAt,
       t.GenSystemWide, t.COPHSLSystemWide, t.STPPFSystemWide, t.PVGRPPSystemWide,
       t.GenCenterWest, t.COPHSLCenterWest, t.STPPFCenterWest, t.PVGRPPCenterWest,
       t.GenNorthWest, t.COPHSLNorthWest, t.STPPFNorthWest, t.PVGRPPNorthWest,
       t.GenFarWest, t.COPHSLFarWest, t.STPPFFarWest, t.PVGRPPFarWest,
       t.GenFarEast, t.COPHSLFarEast, t.STPPFFarEast, t.PVGRPPFarEast,
       t.GenSouthEast, t.COPHSLSouthEast, t.STPPFSouthEast, t.PVGRPPSouthEast,
       t.GenCenterEast, t.COPHSLCenterEast, t.STPPFCenterEast, t.PVGRPPCenterEast,
       t.HSLSystemWide,
       t.Source,
       t.ArchiveDocId,
       t.ModifiedAtUtc
    FROM arm.SolarPowerForecast AS t
        OUTER APPLY arm.fn_CentralLabelEnd(DATEADD(HOUR, t.HourEnding, CONVERT(DATETIME2(0), t.DeliveryDate)), t.DSTFlag) AS i
    WHERE t.IsDeleted = 0;
GO

CREATE OR ALTER VIEW arm.vw_DamSettlementPointPrice
AS
SELECT t.DeliveryDate,
       t.HourEnding,
       t.DSTFlag,
       DATEADD(HOUR, -1, i.EndAt) AS HourStartAt,
       i.EndAt AS HourEndingAt,
       t.SettlementPoint,
       t.Price,
       t.ModifiedAtUtc
    FROM arm.DamSettlementPointPrice AS t
        OUTER APPLY arm.fn_CentralLabelEnd(DATEADD(HOUR, t.HourEnding, CONVERT(DATETIME2(0), t.DeliveryDate)), t.DSTFlag) AS i
    WHERE t.IsDeleted = 0;
GO

CREATE OR ALTER VIEW arm.vw_DamHourlyLmp
AS
SELECT t.DeliveryDate,
       t.HourEnding,
       t.DSTFlag,
       DATEADD(HOUR, -1, i.EndAt) AS HourStartAt,
       i.EndAt AS HourEndingAt,
       t.BusName,
       t.Lmp,
       t.ModifiedAtUtc
    FROM arm.DamHourlyLmp AS t
        OUTER APPLY arm.fn_CentralLabelEnd(DATEADD(HOUR, t.HourEnding, CONVERT(DATETIME2(0), t.DeliveryDate)), t.DSTFlag) AS i
    WHERE t.IsDeleted = 0;
GO

CREATE OR ALTER VIEW arm.vw_ScedLmp
AS
SELECT t.ScedTimestamp,
       t.RepeatHourFlag,
       i.At AS ScedAt,
       t.SettlementPoint,
       t.Lmp,
       t.ModifiedAtUtc
    FROM arm.ScedLmp AS t
        OUTER APPLY arm.fn_CentralInstant(t.ScedTimestamp, t.RepeatHourFlag) AS i
    WHERE t.IsDeleted = 0;
GO

-- An RTM interval (hour h, interval i) ends at D + (h - 1) h + 15 i min.
CREATE OR ALTER VIEW arm.vw_RtmHubZonePrice
AS
SELECT t.DeliveryDate,
       t.DeliveryHour,
       t.DeliveryInterval,
       t.RepeatedHourFlag,
       DATEADD(MINUTE, -15, i.EndAt) AS IntervalStartAt,
       i.EndAt AS IntervalEndingAt,
       t.SettlementPointName,
       t.SettlementPointType,
       t.Price,
       t.DocId,
       t.ModifiedAtUtc
    FROM arm.RtmHubZonePrice AS t
        OUTER APPLY arm.fn_CentralLabelEnd(DATEADD(MINUTE, 60 * (t.DeliveryHour - 1) + 15 * t.DeliveryInterval, CONVERT(DATETIME2(0), t.DeliveryDate)),
                                           t.RepeatedHourFlag) AS i
    WHERE t.IsDeleted = 0;
GO

CREATE OR ALTER VIEW arm.vw_DamHubZonePrice
AS
SELECT t.DeliveryDate,
       t.HourEnding,
       t.RepeatedHourFlag,
       DATEADD(HOUR, -1, i.EndAt) AS HourStartAt,
       i.EndAt AS HourEndingAt,
       t.SettlementPoint,
       t.Price,
       t.DocId,
       t.ModifiedAtUtc
    FROM arm.DamHubZonePrice AS t
        OUTER APPLY arm.fn_CentralLabelEnd(DATEADD(HOUR, t.HourEnding, CONVERT(DATETIME2(0), t.DeliveryDate)), t.RepeatedHourFlag) AS i
    WHERE t.IsDeleted = 0;
GO

-- GenDateTime is the dashboard's stamp as published (not called a start or an end, §5.7).
CREATE OR ALTER VIEW arm.vw_FuelMix
AS
SELECT m.GenDateTime,
       m.Fuel,
       f.MakoColumn,
       m.Gen,
       m.LastUpdated,
       m.ModifiedAtUtc
    FROM arm.FuelMix AS m
        LEFT JOIN arm.FuelMixFuel AS f
            ON f.Fuel = m.Fuel
    WHERE m.IsDeleted = 0;
GO

-- DeliveryEndingAt: the end of the corrected hour (DeliveryInterval 0) or 15-minute interval.
CREATE OR ALTER VIEW arm.vw_PriceCorrection
AS
SELECT t.Endpoint,
       t.DeliveryDate,
       t.DeliveryHour,
       t.DeliveryInterval,
       t.DSTFlag,
       i.EndAt AS DeliveryEndingAt,
       t.PointName,
       t.PointType,
       t.PriceOriginal,
       t.PriceCorrected,
       t.PriceCorrectionWall,
       t.PriceCorrectionAt,
       t.ModifiedAtUtc
    FROM arm.PriceCorrection AS t
        OUTER APPLY arm.fn_CentralLabelEnd(DATEADD(MINUTE,
                                                   CASE
                                                       WHEN t.DeliveryInterval = 0 THEN 60 * t.DeliveryHour
                                                       ELSE 60 * (t.DeliveryHour - 1) + 15 * t.DeliveryInterval
                                                   END,
                                                   CONVERT(DATETIME2(0), t.DeliveryDate)),
                                           t.DSTFlag) AS i
    WHERE t.IsDeleted = 0;
GO

CREATE OR ALTER VIEW arm.vw_ScedPriceCorrection
AS
SELECT t.ScedTimestamp,
       t.RepeatHourFlag,
       i.At AS ScedAt,
       t.SettlementPoint,
       t.LmpOriginal,
       t.LmpCorrected,
       t.PriceCorrectionWall,
       t.PriceCorrectionAt,
       t.ModifiedAtUtc
    FROM arm.ScedPriceCorrection AS t
        OUTER APPLY arm.fn_CentralInstant(t.ScedTimestamp, t.RepeatHourFlag) AS i
    WHERE t.IsDeleted = 0;
GO

-- =====================================================================================
-- arm.usp_ValidateLoad - bounded post-run checks 1-8 (design §8.7). OBSERVATIONAL: it never
-- fails a run and never writes. Every check reads a bounded window (the Criterion rule: one
-- unbounded check times out and takes every other finding with it); the loader calls it with
-- ValidationCommandTimeoutSeconds = 120 and passes the windows from the work-unit provider's
-- helper, so provider and validator agree (§12 check 5). NULL windows default from the Central
-- date of @NowUtc:
--   1. ASL         [today-10, today-2]: every operating day has slots(D) live rows
--                  (23 spring-forward, 25 fall-back, 24 otherwise).
--   2. Forecasts   posting days [today-10, today-1], per report: every expected posting hour
--                  is present (24 a day; 23 on the spring-forward day, no hour 02; plus the
--                  fall-back day's second hour-01 posting, PostedRepeatFlag 1), and every
--                  posting is complete (§5.9):
--                    LFWZ  @LfwzModels models, each with every slot of delivery days D..D+7
--                          (a 25-hour fall-back day), exactly one inUseFlag model in every slot (per delivery day; a posting may use several);
--                    LFSA  @LfsaModels models, each with every slot of D..D+7, 24 on the
--                          fall-back day (no 25th hour);
--                    WPP / solar  rows = 215 when the posting's label range
--                          [(D-2, HE h+1) .. +215 labels] holds the product's ABSENT spring
--                          label (WPP HE 03, solar HE 02; §3.2), 217 for postings F 01:55 CST
--                          (PostedRepeatFlag 1) .. F+2 00:55 (their backward part holds both
--                          HE 02 of F), 216 otherwise (§13a item 6).
--                  ⚠ A posting listed in the loader's KnownVendorGaps (config, not SQL) is
--                  STILL reported here: a hole listed nowhere in SQL is a finding, not a pass.
--   3. DAM         delivery days [today-10, today], plus today+1 once the run is at or after
--                  @DamDeadlineHourCentral (17): every slot present, the same point count in
--                  every slot, and that count within @DamPointTolerancePct (5%) of the median
--                  of the trailing @DamMedianDays (7) complete days. SPP and LMP separately.
--                  Per-slot counts are a stream aggregate along the clustered key (a DAM LMP
--                  day is ~475k rows); the history read before the window is @DamMedianDays + 3
--                  days (the 3 a margin for incomplete days), never more.
--   4. SCED        days [today-3, today-1]: every SCED run's point count within
--                  @ScedPointTolerancePct (1%) of the day's modal count; no gap between
--                  consecutive INSTANTS over @ScedMaxGapMinutes (15; the fall-back repeated
--                  hour ordered by instant, not wall-clock); first run within 15 min of 00:00,
--                  last within 15 min of 24:00. No run-count rule (278-321 runs a day seen).
--   5. Annual      from 9 January, a current-year document published within @AnnualMaxAgeDays
--                  (8) is applied; from 3 January, the previous year's 1-January final.
--   6. Fuel mix    no missing 5-minute stamp in [now-36 h, now-1 h]; the newest applied read's
--                  lastUpdated within @FuelMixMaxAgeHours (2).
--   7. Corrections each endpoint of @CorrectionsEndpoints had a successful hot pass (an apply
--                  whose scope reaches today) within @CorrectionsMaxAgeHours (26).
--   8. Stage       tokens staged before now-@StaleStageHours, per stage table (held = kept by
--                  the shrink guard); guard trips (arm.StageHold) in that window.
-- arm.usp_ValidateIntegrity calls this proc with full-range windows. Returns (Severity, Check,
-- Detail) and nothing else.
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateLoad
    @Today                  DATE          = NULL,   -- Central date of the run start; NULL = from @NowUtc
    @NowUtc                 DATETIME2(0)  = NULL,   -- NULL = SYSUTCDATETIME()
    @AslFrom                DATE          = NULL,   -- NULL = today - 10
    @AslTo                  DATE          = NULL,   -- NULL = today - 2
    @ForecastFrom           DATE          = NULL,   -- posting days; NULL = today - 10
    @ForecastTo             DATE          = NULL,   -- NULL = today - 1
    @LfwzModels             INT           = 8,
    @LfsaModels             INT           = 4,
    @DamSppFrom             DATE          = NULL,   -- NULL = today - 10
    @DamLmpFrom             DATE          = NULL,   -- NULL = today - 10
    @DamTo                  DATE          = NULL,   -- NULL = today, or today + 1 once the DAM deadline passed
    @DamDeadlineHourCentral INT           = 17,
    @DamDeadlinePassed      BIT           = NULL,   -- NULL = derived from the Central clock
    @DamMedianDays          INT           = 7,
    @DamPointTolerancePct   DECIMAL(5,2)  = 5,
    @ScedFrom               DATE          = NULL,   -- NULL = today - 3
    @ScedTo                 DATE          = NULL,   -- NULL = today - 1
    @ScedMaxGapMinutes      INT           = 15,
    @ScedPointTolerancePct  DECIMAL(5,2)  = 1,
    @AnnualMaxAgeDays       INT           = 8,
    @FuelMixFromUtc         DATETIME2(0)  = NULL,   -- NULL = now - 36 h
    @FuelMixToUtc           DATETIME2(0)  = NULL,   -- NULL = now - 1 h
    @FuelMixMaxAgeHours     INT           = 2,
    @CorrectionsMaxAgeHours INT           = 26,
    @CorrectionsEndpoints   NVARCHAR(400) = N'dam_price_corrections_spp,dam_price_corrections_eblmp,rtm_price_corrections_spp,rtm_price_corrections_splmp',
    @StaleStageHours        INT           = 24,
    @MaxExamples            INT           = 10
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @NowCentral      DATETIMEOFFSET(0),
            @DamSppStatsFrom DATE,
            @DamLmpStatsFrom DATE,
            @DaysFrom        DATE,
            @DaysTo          DATE,
            @FromWall        DATETIME2(0),
            @ToWall          DATETIME2(0),
            @FmStart         DATETIME2(0),
            @FmEnd           DATETIME2(0),
            @FmLast          DATETIMEOFFSET(0),
            @Year            INT,
            @Count           INT,
            @Examples        NVARCHAR(4000),
            @StaleBefore     DATETIME2(3);

    IF (@NowUtc IS NULL)
        BEGIN
            SET @NowUtc = CONVERT(DATETIME2(0), SYSUTCDATETIME());
        END

    -- An instant -> Central local conversion is unambiguous, so AT TIME ZONE is safe here.
    SET @NowCentral = TODATETIMEOFFSET(@NowUtc, 0) AT TIME ZONE 'Central Standard Time';

    IF (@Today IS NULL)
        BEGIN
            SET @Today = CONVERT(DATE, @NowCentral);
        END

    IF (@DamDeadlineHourCentral IS NULL OR @DamDeadlineHourCentral NOT BETWEEN 0 AND 23)
        BEGIN
            SET @DamDeadlineHourCentral = 17;
        END

    IF (@DamDeadlinePassed IS NULL)
        BEGIN
            SET @DamDeadlinePassed = CASE
                                         WHEN @Today < CONVERT(DATE, @NowCentral) THEN 1
                                         WHEN DATEPART(HOUR, @NowCentral) >= @DamDeadlineHourCentral THEN 1
                                         ELSE 0
                                     END;
        END

    SET @AslFrom = ISNULL(@AslFrom, DATEADD(DAY, -10, @Today));
    SET @AslTo = ISNULL(@AslTo, DATEADD(DAY, -2, @Today));
    SET @ForecastFrom = ISNULL(@ForecastFrom, DATEADD(DAY, -10, @Today));
    SET @ForecastTo = ISNULL(@ForecastTo, DATEADD(DAY, -1, @Today));
    SET @DamSppFrom = ISNULL(@DamSppFrom, DATEADD(DAY, -10, @Today));
    SET @DamLmpFrom = ISNULL(@DamLmpFrom, DATEADD(DAY, -10, @Today));
    SET @DamTo = ISNULL(@DamTo, DATEADD(DAY, CASE WHEN @DamDeadlinePassed = 1 THEN 1 ELSE 0 END, @Today));
    SET @ScedFrom = ISNULL(@ScedFrom, DATEADD(DAY, -3, @Today));
    SET @ScedTo = ISNULL(@ScedTo, DATEADD(DAY, -1, @Today));
    SET @FuelMixFromUtc = ISNULL(@FuelMixFromUtc, DATEADD(HOUR, -36, @NowUtc));
    SET @FuelMixToUtc = ISNULL(@FuelMixToUtc, DATEADD(HOUR, -1, @NowUtc));

    IF (@LfwzModels IS NULL OR @LfwzModels < 1)
        BEGIN
            SET @LfwzModels = 8;
        END

    IF (@LfsaModels IS NULL OR @LfsaModels < 1)
        BEGIN
            SET @LfsaModels = 4;
        END

    IF (@DamMedianDays IS NULL OR @DamMedianDays NOT BETWEEN 1 AND 60)
        BEGIN
            SET @DamMedianDays = 7;
        END

    IF (@DamPointTolerancePct IS NULL OR @DamPointTolerancePct < 0)
        BEGIN
            SET @DamPointTolerancePct = 5;
        END

    IF (@ScedMaxGapMinutes IS NULL OR @ScedMaxGapMinutes < 1)
        BEGIN
            SET @ScedMaxGapMinutes = 15;
        END

    IF (@ScedPointTolerancePct IS NULL OR @ScedPointTolerancePct < 0)
        BEGIN
            SET @ScedPointTolerancePct = 1;
        END

    IF (@AnnualMaxAgeDays IS NULL OR @AnnualMaxAgeDays < 1)
        BEGIN
            SET @AnnualMaxAgeDays = 8;
        END

    IF (@FuelMixMaxAgeHours IS NULL OR @FuelMixMaxAgeHours < 1)
        BEGIN
            SET @FuelMixMaxAgeHours = 2;
        END

    IF (@CorrectionsMaxAgeHours IS NULL OR @CorrectionsMaxAgeHours < 1)
        BEGIN
            SET @CorrectionsMaxAgeHours = 26;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    -- Capped: the example lists are STRING_AGGs of NVARCHAR(4000), limited to 8,000 bytes.
    IF (@MaxExamples IS NULL OR @MaxExamples NOT BETWEEN 1 AND 25)
        BEGIN
            SET @MaxExamples = CASE WHEN @MaxExamples > 25 THEN 25 ELSE 10 END;
        END

    -- The median of check 3 needs, for the EARLIEST checked day, its @DamMedianDays trailing
    -- complete days, so the extra history read is @DamMedianDays plus a 3-day margin for
    -- incomplete days the median skips (7 + 3 = 10 days before the window, ~4.7M DAM LMP rows,
    -- instead of 2 x @DamMedianDays). Later checked days find their trailing days inside the
    -- window itself. If more than 3 of those days are incomplete, the median is taken over fewer
    -- days (or skipped when none is complete) rather than reading further back.
    SET @DamSppStatsFrom = DATEADD(DAY, -(@DamMedianDays + 3), @DamSppFrom);
    SET @DamLmpStatsFrom = DATEADD(DAY, -(@DamMedianDays + 3), @DamLmpFrom);
    SET @StaleBefore = DATEADD(HOUR, -@StaleStageHours, @NowUtc);

    -- One calendar for every check: [the earliest window start, the latest end + 8 days (an LF
    -- posting covers D..D+7)].
    SELECT @DaysFrom = MIN(v.D),
           @DaysTo = MAX(v.D)
        FROM (
            VALUES (@AslFrom), (@AslTo), (@ForecastFrom), (DATEADD(DAY, 8, @ForecastTo)),
                   (@DamSppStatsFrom), (@DamLmpStatsFrom), (@DamTo), (@ScedFrom), (@ScedTo)
        ) AS v (D);

    IF (DATEDIFF(DAY, @DaysFrom, @DaysTo) > 9999)
        BEGIN
            THROW 51600, N'arm.usp_ValidateLoad: the windows span more than 9,999 days.', 1;
        END

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    DECLARE @Tally TABLE (n INT NOT NULL PRIMARY KEY);

    INSERT INTO @Tally (n)
        SELECT a.n + 10 * b.n + 100 * c.n + 1000 * d.n
            FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS a (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS b (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS c (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS d (n);

    -- slots(D) of §5.9 for every day the checks touch.
    DECLARE @Days TABLE
    (
        D     DATE    NOT NULL PRIMARY KEY,
        Slots TINYINT NOT NULL,
        IsSF  BIT     NOT NULL,
        IsFB  BIT     NOT NULL
    );

    INSERT INTO @Days (D, Slots, IsSF, IsFB)
        SELECT x.D,
               CASE WHEN x.D = c.SpringForward THEN 23 WHEN x.D = c.FallBack THEN 25 ELSE 24 END,
               CASE WHEN x.D = c.SpringForward THEN 1 ELSE 0 END,
               CASE WHEN x.D = c.FallBack THEN 1 ELSE 0 END
            FROM (
                SELECT DATEADD(DAY, t.n, @DaysFrom) AS D
                    FROM @Tally AS t
                    WHERE DATEADD(DAY, t.n, @DaysFrom) <= @DaysTo
            ) AS x
                JOIN arm.CentralCalendar AS c
                    ON c.[Year] = YEAR(x.D);

    -- ---- 1. ASL -----------------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'AslDayIncomplete',
               LEFT(CONCAT(COUNT(*), N' operating day(s) in ', CONVERT(CHAR(10), @AslFrom, 23), N'..', CONVERT(CHAR(10), @AslTo, 23),
                           N' lack slots(D) live rows (day=rows/expected): ',
                           STRING_AGG(CASE WHEN x.rn <= @MaxExamples THEN CONCAT(CONVERT(CHAR(10), x.D, 23), N'=', x.N, N'/', x.Slots) END, N', ')
                               WITHIN GROUP (ORDER BY x.rn)), 400)
            FROM (
                SELECT d.D, d.Slots, ISNULL(a.N, 0) AS N, ROW_NUMBER() OVER (ORDER BY d.D DESC) AS rn
                    FROM @Days AS d
                        LEFT JOIN (
                            SELECT t.OperatingDay, COUNT(*) AS N
                                FROM arm.ActualSystemLoad AS t
                                WHERE t.OperatingDay BETWEEN @AslFrom AND @AslTo
                                  AND t.IsDeleted = 0
                                GROUP BY t.OperatingDay
                        ) AS a
                            ON a.OperatingDay = d.D
                    WHERE d.D BETWEEN @AslFrom AND @AslTo
                      AND ISNULL(a.N, 0) <> d.Slots
            ) AS x
            HAVING COUNT(*) > 0;

    -- ---- 2. Forecasts -------------------------------------------------------------------------
    SET @FromWall = CONVERT(DATETIME2(0), @ForecastFrom);
    SET @ToWall = DATEADD(DAY, 1, CONVERT(DATETIME2(0), @ForecastTo));

    -- Expected posting hours: (posting day, hour of the posted wall-clock, PostedRepeatFlag).
    DECLARE @Expect TABLE
    (
        D DATE    NOT NULL,
        H TINYINT NOT NULL,
        F BIT     NOT NULL,
        PRIMARY KEY (D, H, F)
    );

    INSERT INTO @Expect (D, H, F)
        SELECT d.D, h.H, 0
            FROM @Days AS d
                CROSS JOIN (
                    VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11),
                           (12), (13), (14), (15), (16), (17), (18), (19), (20), (21), (22), (23)
                ) AS h (H)
            WHERE d.D BETWEEN @ForecastFrom AND @ForecastTo
              AND NOT (d.IsSF = 1 AND h.H = 2)
        UNION ALL
        SELECT d.D, 1, 1
            FROM @Days AS d
            WHERE d.D BETWEEN @ForecastFrom AND @ForecastTo
              AND d.IsFB = 1;

    -- One row per posting actually held: rows N, expected rows E, Ok = complete.
    DECLARE @Post TABLE
    (
        Report     VARCHAR(8)   NOT NULL,
        PostedWall DATETIME2(0) NOT NULL,
        F          BIT          NOT NULL,
        D          DATE         NOT NULL,
        H          TINYINT      NOT NULL,
        N          INT          NOT NULL,
        E          INT          NOT NULL,
        Ok         BIT          NOT NULL,
        PRIMARY KEY (Report, PostedWall, F)
    );

    INSERT INTO @Post (Report, PostedWall, F, D, H, N, E, Ok)
        SELECT 'LFWZ', p.PostedWall, p.PostedRepeatFlag, CONVERT(DATE, p.PostedWall), DATEPART(HOUR, p.PostedWall), p.N,
               @LfwzModels * e.PerModel,
               CASE
                   WHEN p.Models = @LfwzModels AND p.MinN = e.PerModel AND p.MaxN = e.PerModel AND p.Outside = 0 AND ISNULL(b.BadSlots, 0) = 0 THEN 1
                   ELSE 0
               END
            FROM (
                SELECT m.PostedWall, m.PostedRepeatFlag, SUM(m.N) AS N, COUNT(*) AS Models, MIN(m.N) AS MinN, MAX(m.N) AS MaxN,
                       SUM(m.Outside) AS Outside
                    FROM (
                        SELECT t.PostedWall, t.PostedRepeatFlag, t.Model, COUNT(*) AS N,
                               SUM(CASE
                                       WHEN t.DeliveryDate < CONVERT(DATE, t.PostedWall) OR t.DeliveryDate > DATEADD(DAY, 7, CONVERT(DATE, t.PostedWall)) THEN 1
                                       ELSE 0
                                   END) AS Outside
                            FROM arm.LoadForecastWeatherZone AS t
                            WHERE t.PostedWall >= @FromWall
                              AND t.PostedWall < @ToWall
                              AND t.IsDeleted = 0
                            GROUP BY t.PostedWall, t.PostedRepeatFlag, t.Model
                    ) AS m
                    GROUP BY m.PostedWall, m.PostedRepeatFlag
            ) AS p
                -- Exactly one in-use model per SLOT, not per posting: ERCOT picks the model per delivery day,
                -- so one posting can use X on some days and M on others (all 216,408 slots of 1,127 Mako
                -- postings, 2026-11-01..12-17, had exactly one; 260 of those postings used two or more models).
                LEFT JOIN (
                    SELECT s.PostedWall, s.PostedRepeatFlag, COUNT(*) AS BadSlots
                        FROM (
                            SELECT t.PostedWall, t.PostedRepeatFlag, t.DeliveryDate, t.HourEnding, t.DSTFlag,
                                   SUM(CAST(t.InUseFlag AS INT)) AS InUseInSlot
                                FROM arm.LoadForecastWeatherZone AS t
                                WHERE t.PostedWall >= @FromWall
                                  AND t.PostedWall < @ToWall
                                  AND t.IsDeleted = 0
                                GROUP BY t.PostedWall, t.PostedRepeatFlag, t.DeliveryDate, t.HourEnding, t.DSTFlag
                        ) AS s
                        WHERE s.InUseInSlot <> 1
                        GROUP BY s.PostedWall, s.PostedRepeatFlag
                ) AS b
                    ON b.PostedWall = p.PostedWall
                   AND b.PostedRepeatFlag = p.PostedRepeatFlag
                CROSS APPLY (
                    SELECT SUM(CASE WHEN d.IsSF = 1 THEN 23 WHEN d.IsFB = 1 THEN 25 ELSE 24 END) AS PerModel
                        FROM @Days AS d
                        WHERE d.D BETWEEN CONVERT(DATE, p.PostedWall) AND DATEADD(DAY, 7, CONVERT(DATE, p.PostedWall))
                ) AS e;

    INSERT INTO @Post (Report, PostedWall, F, D, H, N, E, Ok)
        SELECT 'LFSA', p.PostedWall, p.PostedRepeatFlag, CONVERT(DATE, p.PostedWall), DATEPART(HOUR, p.PostedWall), p.N,
               @LfsaModels * e.PerModel,
               CASE
                   WHEN p.Models = @LfsaModels AND p.MinN = e.PerModel AND p.MaxN = e.PerModel AND p.Outside = 0 THEN 1
                   ELSE 0
               END
            FROM (
                SELECT m.PostedWall, m.PostedRepeatFlag, SUM(m.N) AS N, COUNT(*) AS Models, MIN(m.N) AS MinN, MAX(m.N) AS MaxN,
                       SUM(m.Outside) AS Outside
                    FROM (
                        SELECT t.PostedWall, t.PostedRepeatFlag, t.Model, COUNT(*) AS N,
                               SUM(CASE
                                       WHEN t.DeliveryDate < CONVERT(DATE, t.PostedWall) OR t.DeliveryDate > DATEADD(DAY, 7, CONVERT(DATE, t.PostedWall)) THEN 1
                                       ELSE 0
                                   END) AS Outside
                            FROM arm.LoadForecastStudyArea AS t
                            WHERE t.PostedWall >= @FromWall
                              AND t.PostedWall < @ToWall
                              AND t.IsDeleted = 0
                            GROUP BY t.PostedWall, t.PostedRepeatFlag, t.Model
                    ) AS m
                    GROUP BY m.PostedWall, m.PostedRepeatFlag
            ) AS p
                CROSS APPLY (
                    -- LFSA has NO 25th hour on the fall-back day (API §4.3).
                    SELECT SUM(CASE WHEN d.IsSF = 1 THEN 23 ELSE 24 END) AS PerModel
                        FROM @Days AS d
                        WHERE d.D BETWEEN CONVERT(DATE, p.PostedWall) AND DATEADD(DAY, 7, CONVERT(DATE, p.PostedWall))
                ) AS e;

    -- WPP: absent spring label HE 03, so its 0-based offset from the posting's first label
    -- (D-2, HE h+1) is DATEDIFF(day, D-2, SF) * 24 + (3 - 1) - h.
    INSERT INTO @Post (Report, PostedWall, F, D, H, N, E, Ok)
        SELECT 'WPP', p.PostedWall, p.PostedRepeatFlag, CONVERT(DATE, p.PostedWall), DATEPART(HOUR, p.PostedWall), p.N, e.E,
               CASE WHEN p.N = e.E THEN 1 ELSE 0 END
            FROM (
                SELECT t.PostedWall, t.PostedRepeatFlag, COUNT(*) AS N
                    FROM arm.WindPowerForecast AS t
                    WHERE t.PostedWall >= @FromWall
                      AND t.PostedWall < @ToWall
                      AND t.IsDeleted = 0
                    GROUP BY t.PostedWall, t.PostedRepeatFlag
            ) AS p
                JOIN arm.CentralCalendar AS c
                    ON c.[Year] = YEAR(p.PostedWall)
                CROSS APPLY (
                    SELECT CASE
                               WHEN DATEDIFF(DAY, DATEADD(DAY, -2, CONVERT(DATE, p.PostedWall)), c.SpringForward) * 24 + 2 - DATEPART(HOUR, p.PostedWall)
                                    BETWEEN 0 AND 215 THEN 215
                               WHEN (p.PostedRepeatFlag = 1 AND p.PostedWall >= c.RepeatFromWall AND p.PostedWall < c.DstEndWall)
                                 OR (p.PostedWall >= c.DstEndWall AND p.PostedWall < DATEADD(HOUR, 1, DATEADD(DAY, 2, CONVERT(DATETIME2(0), c.FallBack)))) THEN 217
                               ELSE 216
                           END AS E
                ) AS e;

    -- Solar: absent spring label HE 02, offset DATEDIFF(day, D-2, SF) * 24 + (2 - 1) - h.
    INSERT INTO @Post (Report, PostedWall, F, D, H, N, E, Ok)
        SELECT 'Solar', p.PostedWall, p.PostedRepeatFlag, CONVERT(DATE, p.PostedWall), DATEPART(HOUR, p.PostedWall), p.N, e.E,
               CASE WHEN p.N = e.E THEN 1 ELSE 0 END
            FROM (
                SELECT t.PostedWall, t.PostedRepeatFlag, COUNT(*) AS N
                    FROM arm.SolarPowerForecast AS t
                    WHERE t.PostedWall >= @FromWall
                      AND t.PostedWall < @ToWall
                      AND t.IsDeleted = 0
                    GROUP BY t.PostedWall, t.PostedRepeatFlag
            ) AS p
                JOIN arm.CentralCalendar AS c
                    ON c.[Year] = YEAR(p.PostedWall)
                CROSS APPLY (
                    SELECT CASE
                               WHEN DATEDIFF(DAY, DATEADD(DAY, -2, CONVERT(DATE, p.PostedWall)), c.SpringForward) * 24 + 1 - DATEPART(HOUR, p.PostedWall)
                                    BETWEEN 0 AND 215 THEN 215
                               WHEN (p.PostedRepeatFlag = 1 AND p.PostedWall >= c.RepeatFromWall AND p.PostedWall < c.DstEndWall)
                                 OR (p.PostedWall >= c.DstEndWall AND p.PostedWall < DATEADD(HOUR, 1, DATEADD(DAY, 2, CONVERT(DATETIME2(0), c.FallBack)))) THEN 217
                               ELSE 216
                           END AS E
                ) AS e;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'ForecastPostingMissing',
               LEFT(CONCAT(x.Report, N': ', COUNT(*), N' expected posting hour(s) of posting days ', CONVERT(CHAR(10), @ForecastFrom, 23), N'..',
                           CONVERT(CHAR(10), @ForecastTo, 23), N' have no posting (day HH, R = the second fall-back posting): ',
                           STRING_AGG(CASE
                                          WHEN x.rn <= @MaxExamples THEN CONCAT(CONVERT(CHAR(10), x.D, 23), N' ', RIGHT(CONCAT(N'0', x.H), 2),
                                                                                CASE WHEN x.F = 1 THEN N'R' ELSE N'' END)
                                      END, N', ') WITHIN GROUP (ORDER BY x.rn)), 400)
            FROM (
                SELECT r.Report, e.D, e.H, e.F,
                       ROW_NUMBER() OVER (PARTITION BY r.Report ORDER BY e.D DESC, e.H DESC, e.F DESC) AS rn
                    FROM (
                        VALUES ('LFWZ'), ('LFSA'), ('WPP'), ('Solar')
                    ) AS r (Report)
                        CROSS JOIN @Expect AS e
                    WHERE NOT EXISTS (
                            SELECT 1
                                FROM @Post AS p
                                WHERE p.Report = r.Report
                                  AND p.D = e.D
                                  AND p.H = e.H
                                  AND p.F = e.F
                          )
            ) AS x
            GROUP BY x.Report;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'ForecastPostingIncomplete',
               LEFT(CONCAT(x.Report, N': ', COUNT(*), N' posting(s) are incomplete (posted[R]=rows/expected; KnownVendorGaps live in config, not here): ',
                           STRING_AGG(CASE
                                          WHEN x.rn <= @MaxExamples THEN CONCAT(CONVERT(CHAR(16), x.PostedWall, 120), CASE WHEN x.F = 1 THEN N'R' ELSE N'' END,
                                                                                N'=', x.N, N'/', x.E)
                                      END, N', ') WITHIN GROUP (ORDER BY x.rn)), 400)
            FROM (
                SELECT p.Report, p.PostedWall, p.F, p.N, p.E,
                       ROW_NUMBER() OVER (PARTITION BY p.Report ORDER BY p.PostedWall DESC, p.F DESC) AS rn
                    FROM @Post AS p
                    WHERE p.Ok = 0
            ) AS x
            GROUP BY x.Report;

    -- ---- 3. DAM SPP / DAM LMP -------------------------------------------------------------------
    DECLARE @DamDay TABLE
    (
        Report       VARCHAR(8) NOT NULL,
        D            DATE       NOT NULL,
        SlotsPresent INT        NOT NULL,
        MinPerSlot   INT        NOT NULL,
        MaxPerSlot   INT        NOT NULL,
        N            INT        NOT NULL,
        PRIMARY KEY (Report, D)
    );

    INSERT INTO @DamDay (Report, D, SlotsPresent, MinPerSlot, MaxPerSlot, N)
        SELECT 'DAM SPP', s.DeliveryDate, COUNT(*), MIN(s.N), MAX(s.N), SUM(s.N)
            FROM (
                SELECT t.DeliveryDate, t.HourEnding, t.DSTFlag, COUNT(*) AS N
                    FROM arm.DamSettlementPointPrice AS t
                    WHERE t.DeliveryDate BETWEEN @DamSppStatsFrom AND @DamTo
                      AND t.IsDeleted = 0
                    GROUP BY t.DeliveryDate, t.HourEnding, t.DSTFlag
            ) AS s
            GROUP BY s.DeliveryDate;

    INSERT INTO @DamDay (Report, D, SlotsPresent, MinPerSlot, MaxPerSlot, N)
        SELECT 'DAM LMP', s.DeliveryDate, COUNT(*), MIN(s.N), MAX(s.N), SUM(s.N)
            FROM (
                SELECT t.DeliveryDate, t.HourEnding, t.DSTFlag, COUNT(*) AS N
                    FROM arm.DamHourlyLmp AS t
                    WHERE t.DeliveryDate BETWEEN @DamLmpStatsFrom AND @DamTo
                      AND t.IsDeleted = 0
                    GROUP BY t.DeliveryDate, t.HourEnding, t.DSTFlag
            ) AS s
            GROUP BY s.DeliveryDate;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'DamDayIncomplete',
               LEFT(CONCAT(x.Report, N': ', COUNT(*), N' delivery day(s) in ', CONVERT(CHAR(10), MIN(x.FromD), 23), N'..', CONVERT(CHAR(10), @DamTo, 23),
                           N' are not complete (day: rows, slots present/expected, points per slot, trailing median): ',
                           STRING_AGG(CASE WHEN x.rn <= @MaxExamples THEN x.Example END, N'; ') WITHIN GROUP (ORDER BY x.rn)), 400)
            FROM (
                SELECT r.Report, r.FromD, d.D,
                       CONCAT(CONVERT(CHAR(10), d.D, 23), N': ', ISNULL(k.N, 0), N' rows, ', ISNULL(k.SlotsPresent, 0), N'/', d.Slots, N' slots, ',
                              ISNULL(k.MinPerSlot, 0), N'..', ISNULL(k.MaxPerSlot, 0), N' points, median ',
                              ISNULL(CONVERT(NVARCHAR(20), CAST(m.Med AS INT)), N'-')) AS Example,
                       ROW_NUMBER() OVER (PARTITION BY r.Report ORDER BY d.D DESC) AS rn
                    FROM (
                        VALUES ('DAM SPP', @DamSppFrom),
                               ('DAM LMP', @DamLmpFrom)
                    ) AS r (Report, FromD)
                        JOIN @Days AS d
                            ON d.D BETWEEN r.FromD AND @DamTo
                        LEFT JOIN @DamDay AS k
                            ON  k.Report = r.Report
                            AND k.D = d.D
                        OUTER APPLY (
                            SELECT TOP (1) PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY y.MaxPerSlot) OVER () AS Med
                                FROM (
                                    SELECT TOP (@DamMedianDays) p.MaxPerSlot
                                        FROM @DamDay AS p
                                            JOIN @Days AS pd
                                                ON pd.D = p.D
                                        WHERE p.Report = r.Report
                                          AND p.D < d.D
                                          AND p.SlotsPresent = pd.Slots
                                          AND p.MinPerSlot = p.MaxPerSlot
                                        ORDER BY p.D DESC
                                ) AS y
                        ) AS m
                    WHERE k.D IS NULL
                       OR k.SlotsPresent <> d.Slots
                       OR k.MinPerSlot <> k.MaxPerSlot
                       OR (m.Med IS NOT NULL AND ABS(k.MaxPerSlot - m.Med) > m.Med * @DamPointTolerancePct / 100.0)
            ) AS x
            GROUP BY x.Report;

    -- ---- 4. SCED --------------------------------------------------------------------------------
    DECLARE @ScedTs TABLE
    (
        D     DATE         NOT NULL,
        Wall  DATETIME2(0) NOT NULL,
        F     BIT          NOT NULL,
        AtUtc DATETIME2(0) NULL,
        N     INT          NOT NULL,
        PRIMARY KEY (D, Wall, F)
    );

    -- One row per SCED run: a stream aggregate along the clustered PK (ScedTimestamp leads).
    INSERT INTO @ScedTs (D, Wall, F, AtUtc, N)
        SELECT CONVERT(DATE, g.ScedTimestamp), g.ScedTimestamp, g.RepeatHourFlag,
               CONVERT(DATETIME2(0), SWITCHOFFSET(i.At, '+00:00')), g.N
            FROM (
                SELECT t.ScedTimestamp, t.RepeatHourFlag, COUNT(*) AS N
                    FROM arm.ScedLmp AS t
                    WHERE t.ScedTimestamp >= CONVERT(DATETIME2(0), @ScedFrom)
                      AND t.ScedTimestamp < DATEADD(DAY, 1, CONVERT(DATETIME2(0), @ScedTo))
                      AND t.IsDeleted = 0
                    GROUP BY t.ScedTimestamp, t.RepeatHourFlag
            ) AS g
                OUTER APPLY arm.fn_CentralInstant(g.ScedTimestamp, g.RepeatHourFlag) AS i;

    WITH ScedGap AS (
        SELECT s.D, s.Wall, s.N,
               DATEDIFF(SECOND, LAG(s.AtUtc) OVER (PARTITION BY s.D ORDER BY s.AtUtc), s.AtUtc) AS GapSec
            FROM @ScedTs AS s
    ),
    ScedMode AS (
        SELECT x.D, x.N AS ModeN
            FROM (
                SELECT s.D, s.N, ROW_NUMBER() OVER (PARTITION BY s.D ORDER BY COUNT(*) DESC, s.N DESC) AS rn
                    FROM @ScedTs AS s
                    GROUP BY s.D, s.N
            ) AS x
            WHERE x.rn = 1
    ),
    ScedDay AS (
        SELECT g.D, COUNT(*) AS Runs, MIN(g.Wall) AS FirstWall, MAX(g.Wall) AS LastWall, MAX(g.GapSec) AS MaxGapSec, MIN(m.ModeN) AS ModeN,
               SUM(CASE WHEN ABS(g.N - m.ModeN) > m.ModeN * @ScedPointTolerancePct / 100.0 THEN 1 ELSE 0 END) AS OffMode
            FROM ScedGap AS g
                JOIN ScedMode AS m
                    ON m.D = g.D
            GROUP BY g.D
    )
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'ScedDayIncomplete',
               LEFT(CONCAT(COUNT(*), N' SCED day(s) in ', CONVERT(CHAR(10), @ScedFrom, 23), N'..', CONVERT(CHAR(10), @ScedTo, 23),
                           N' are not complete (day: runs, runs off the modal point count by > ', @ScedPointTolerancePct, N'%, largest gap min, first..last; ',
                           N'KnownVendorGaps live in config, not here): ',
                           STRING_AGG(CASE WHEN b.rn <= @MaxExamples THEN b.Example END, N'; ') WITHIN GROUP (ORDER BY b.rn)), 400)
            FROM (
                SELECT d.D,
                       CASE
                           WHEN x.D IS NULL THEN CONCAT(CONVERT(CHAR(10), d.D, 23), N': no rows')
                           ELSE CONCAT(CONVERT(CHAR(10), d.D, 23), N': ', x.Runs, N' runs, ', x.OffMode, N' off-mode (', x.ModeN, N'), gap ',
                                       ISNULL(x.MaxGapSec, 0) / 60, N', ', CONVERT(CHAR(5), CONVERT(TIME(0), x.FirstWall), 108), N'..',
                                       CONVERT(CHAR(5), CONVERT(TIME(0), x.LastWall), 108))
                       END AS Example,
                       ROW_NUMBER() OVER (ORDER BY d.D DESC) AS rn
                    FROM @Days AS d
                        LEFT JOIN ScedDay AS x
                            ON x.D = d.D
                    WHERE d.D BETWEEN @ScedFrom AND @ScedTo
                      AND (   x.D IS NULL
                           OR x.OffMode > 0
                           OR x.MaxGapSec > @ScedMaxGapMinutes * 60
                           OR DATEDIFF(SECOND, CONVERT(DATETIME2(0), d.D), x.FirstWall) > @ScedMaxGapMinutes * 60
                           OR DATEDIFF(SECOND, x.LastWall, DATEADD(DAY, 1, CONVERT(DATETIME2(0), d.D))) > @ScedMaxGapMinutes * 60)
            ) AS b
            HAVING COUNT(*) > 0;

    -- ---- 5. Annual hub/zone -----------------------------------------------------------------------
    SET @Year = YEAR(@Today);

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'AnnualCurrentStale',
               CONCAT(r.Label, N': no ', @Year, N' document published on or after ', CONVERT(CHAR(10), DATEADD(DAY, -@AnnualMaxAgeDays, @Today), 23),
                      N' has been applied (newest applied: ',
                      CASE
                          WHEN a.DocId IS NULL THEN N'none'
                          ELSE CONCAT(N'DocID ', a.DocId, N' published ', CONVERT(CHAR(16), a.PublishedWall, 120), N', applied ',
                                      CONVERT(CHAR(16), a.LoadedAtUtc, 120), N' UTC')
                      END,
                      N'). The current year is republished every Sunday; MIS may be down.')
            FROM (
                VALUES (13061, N'RTM hub/zone (NP6-785-ER)'),
                       (13060, N'DAM hub/zone (NP4-180-ER)')
            ) AS r (ReportTypeId, Label)
                OUTER APPLY (
                    SELECT TOP (1) d.DocId, d.PublishedWall, d.LoadedAtUtc
                        FROM arm.AnnualDocument AS d
                        WHERE d.ReportTypeId = r.ReportTypeId
                          AND d.[Year] = @Year
                        ORDER BY d.DocId DESC
                ) AS a
            WHERE @Today >= DATEFROMPARTS(@Year, 1, 9)
              AND (a.DocId IS NULL OR a.PublishedWall < CONVERT(DATETIME2(3), DATEADD(DAY, -@AnnualMaxAgeDays, @Today)));

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'AnnualFinalMissing',
               CONCAT(r.Label, N': the ', @Year - 1, N' final (published on or after ', @Year, N'-01-01) has not been applied.')
            FROM (
                VALUES (13061, N'RTM hub/zone (NP6-785-ER)'),
                       (13060, N'DAM hub/zone (NP4-180-ER)')
            ) AS r (ReportTypeId, Label)
            WHERE @Today >= DATEFROMPARTS(@Year, 1, 3)
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.AnnualDocument AS d
                        WHERE d.ReportTypeId = r.ReportTypeId
                          AND d.[Year] = @Year - 1
                          AND d.PublishedWall >= CONVERT(DATETIME2(3), DATEFROMPARTS(@Year, 1, 1))
                  );

    -- ---- 6. Fuel mix --------------------------------------------------------------------------
    -- The 5-minute grid inside the window, in UTC (Central offsets are whole hours, so a
    -- Central 5-minute stamp is a UTC 5-minute stamp). Missing = gaps between consecutive held
    -- stamps, with sentinels one step outside each end.
    SET @FmStart = DATEADD(MINUTE, ((DATEDIFF(MINUTE, CONVERT(DATETIME2(0), '20000101', 112), @FuelMixFromUtc) + 4) / 5) * 5,
                           CONVERT(DATETIME2(0), '20000101', 112));
    SET @FmEnd = DATEADD(MINUTE, (DATEDIFF(MINUTE, CONVERT(DATETIME2(0), '20000101', 112), @FuelMixToUtc) / 5) * 5,
                         CONVERT(DATETIME2(0), '20000101', 112));
    SET @Count = 0;
    SET @Examples = NULL;

    IF (@FmEnd >= @FmStart)
        BEGIN
            WITH Held AS (
                SELECT CONVERT(DATETIME2(0), SWITCHOFFSET(m.GenDateTime, '+00:00')) AS T
                    FROM arm.FuelMix AS m
                    WHERE m.GenDateTime >= TODATETIMEOFFSET(@FmStart, 0)
                      AND m.GenDateTime <= TODATETIMEOFFSET(@FmEnd, 0)
                      AND m.IsDeleted = 0
                UNION
                SELECT DATEADD(MINUTE, -5, @FmStart)
                UNION
                SELECT DATEADD(MINUTE, 5, @FmEnd)
            ),
            Seq AS (
                SELECT h.T, LAG(h.T) OVER (ORDER BY h.T) AS PrevT
                    FROM Held AS h
            ),
            Gaps AS (
                SELECT q.PrevT, q.T, ROW_NUMBER() OVER (ORDER BY q.T DESC) AS rn
                    FROM Seq AS q
                    WHERE DATEDIFF(MINUTE, q.PrevT, q.T) > 5
            )
            SELECT @Count = ISNULL(SUM(DATEDIFF(MINUTE, g.PrevT, g.T) / 5 - 1), 0),
                   @Examples = STRING_AGG(CASE
                                              WHEN g.rn <= @MaxExamples THEN CONCAT(CONVERT(CHAR(16), DATEADD(MINUTE, 5, g.PrevT), 120), N'..',
                                                                                    CONVERT(CHAR(16), DATEADD(MINUTE, -5, g.T), 120))
                                          END, N', ') WITHIN GROUP (ORDER BY g.rn)
                FROM Gaps AS g;
        END

    IF (@Count > 0)
        BEGIN
            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'FuelMixIntervalMissing',
                        LEFT(CONCAT(@Count, N' 5-minute fuel-mix stamp(s) missing in ', CONVERT(CHAR(16), @FmStart, 120), N'..', CONVERT(CHAR(16), @FmEnd, 120),
                                    N' UTC (unrecoverable after ~2 days: the dashboard serves yesterday and today). Gaps (UTC): ', @Examples), 400));
        END

    SELECT TOP (1) @FmLast = l.SourceStampAt
        FROM arm.ApplyLog AS l
        WHERE l.TableName = N'arm.FuelMix'
        ORDER BY l.AppliedAtUtc DESC;

    IF (@FmLast IS NULL OR @FmLast < TODATETIMEOFFSET(DATEADD(HOUR, -@FuelMixMaxAgeHours, @NowUtc), 0))
        BEGIN
            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'FuelMixStale',
                        CONCAT(N'The newest applied fuel-mix read has lastUpdated ', ISNULL(CONVERT(NVARCHAR(30), @FmLast, 126), N'(never)'),
                               N', older than ', @FuelMixMaxAgeHours, N' h. The dashboard may have stopped updating (E4).'));
        END

    -- ---- 7. Corrections -----------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'CorrectionsPassStale',
               CONCAT(e.Endpoint, N': no successful correction pass reaching ', CONVERT(CHAR(10), @Today, 23), N' in the last ', @CorrectionsMaxAgeHours,
                      N' h (newest: ', ISNULL(CONVERT(NVARCHAR(19), a.AppliedAtUtc, 120) + N' UTC', N'never'), N').')
            FROM (
                SELECT DISTINCT LTRIM(RTRIM(s.value)) AS Endpoint
                    FROM STRING_SPLIT(@CorrectionsEndpoints, N',') AS s
                    WHERE LTRIM(RTRIM(s.value)) <> N''
            ) AS e
                OUTER APPLY (
                    SELECT TOP (1) l.AppliedAtUtc
                        FROM arm.ApplyLog AS l
                        WHERE l.TableName IN (N'arm.PriceCorrection', N'arm.ScedPriceCorrection')
                          AND l.ScopeKey = e.Endpoint
                          AND l.ScopeTo >= CONVERT(DATETIME2(0), @Today)
                        ORDER BY l.AppliedAtUtc DESC
                ) AS a
            WHERE a.AppliedAtUtc IS NULL
               OR a.AppliedAtUtc < DATEADD(HOUR, -@CorrectionsMaxAgeHours, @NowUtc);

    -- ---- 8. Stage tokens and guard trips ------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(x.Tokens, N' token(s) in ', x.TableName, N' staged before ', CONVERT(CHAR(19), @StaleBefore, 120),
                      N' UTC were never applied or discarded (', x.Held, N' kept by the shrink guard: see GuardTrip).')
            FROM (
                SELECT z.TableName, COUNT(*) AS Tokens, SUM(z.IsHeld) AS Held
                    FROM (
                        SELECT y.TableName, y.LoadToken,
                               CASE
                                   WHEN EXISTS (
                                            SELECT 1
                                                FROM arm.StageHold AS h
                                                WHERE h.LoadToken = y.LoadToken
                                        ) THEN 1
                                   ELSE 0
                               END AS IsHeld
                            FROM (
                                SELECT DISTINCT N'arm.ActualSystemLoad_Stage' AS TableName, s.LoadToken
                                    FROM arm.ActualSystemLoad_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.LoadForecastWeatherZone_Stage', s.LoadToken
                                    FROM arm.LoadForecastWeatherZone_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.LoadForecastStudyArea_Stage', s.LoadToken
                                    FROM arm.LoadForecastStudyArea_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.WindPowerForecast_Stage', s.LoadToken
                                    FROM arm.WindPowerForecast_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.SolarPowerForecast_Stage', s.LoadToken
                                    FROM arm.SolarPowerForecast_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.DamSettlementPointPrice_Stage', s.LoadToken
                                    FROM arm.DamSettlementPointPrice_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.DamHourlyLmp_Stage', s.LoadToken
                                    FROM arm.DamHourlyLmp_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.ScedLmp_Stage', s.LoadToken
                                    FROM arm.ScedLmp_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.RtmHubZonePrice_Stage', s.LoadToken
                                    FROM arm.RtmHubZonePrice_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.DamHubZonePrice_Stage', s.LoadToken
                                    FROM arm.DamHubZonePrice_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.FuelMix_Stage', s.LoadToken
                                    FROM arm.FuelMix_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.PriceCorrection_Stage', s.LoadToken
                                    FROM arm.PriceCorrection_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                                UNION ALL
                                SELECT DISTINCT N'arm.ScedPriceCorrection_Stage', s.LoadToken
                                    FROM arm.ScedPriceCorrection_Stage AS s
                                    WHERE s.StagedAt < @StaleBefore
                            ) AS y
                    ) AS z
                    GROUP BY z.TableName
            ) AS x;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'GuardTrip',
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
-- arm.usp_ValidateIntegrity - FULL-RANGE checks, on demand only (nothing calls it per run; it
-- reads every table end to end, the DAM LMP and SCED ones included, so expect minutes).
-- Same (Severity, Check, Detail) shape as arm.usp_ValidateLoad.
--   * arm.usp_ValidateLoad checks 1-4 and 6 over each table's OWN range (first full day ..
--     the normal "to" bound), plus checks 5, 7 and 8 as they stand;
--   * Annual hub/zone: per year, days between the first and last date with no row; days not
--     rectangular over their own point set (RTM slots(D) x 4 intervals, DAM slots(D) per
--     point); a final (year < current) that does not end 12-31; a current-year file that ends
--     more than 8 days before its publish date. The known vendor hole (RTM 2013-11-03 HE 2
--     interval 1 N) is reported like any other: SQL holds no gap list;
--   * Source 'A' rows whose archive document is not in arm.ArchiveDocument;
--   * arm.CentralCalendar sanity (Sundays, 2nd of March / 1st of November);
--   * tombstones and stage tokens present (INFO).
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateIntegrity
    @Today       DATE = NULL,   -- NULL = Central today
    @MaxExamples INT  = 20
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @NowCentral DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
            @AslFrom    DATE,
            @FcFrom     DATE,
            @SppFrom    DATE,
            @LmpFrom    DATE,
            @ScedFrom   DATE,
            @FmFrom     DATETIME2(0),
            @FmTo       DATETIME2(0),
            @Year       INT,
            @Count      INT,
            @Examples   NVARCHAR(4000);

    IF (@Today IS NULL)
        BEGIN
            SET @Today = CONVERT(DATE, @NowCentral);
        END

    IF (@MaxExamples IS NULL OR @MaxExamples NOT BETWEEN 1 AND 25)
        BEGIN
            SET @MaxExamples = CASE WHEN @MaxExamples > 25 THEN 25 ELSE 20 END;
        END

    SET @Year = YEAR(@Today);

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    -- ---- Each table's own range (MIN on the leading key column is a single seek) -----------
    SELECT @AslFrom = MIN(t.OperatingDay)
        FROM arm.ActualSystemLoad AS t;

    -- The first posting day of a report starts mid-day (2023-12-11 14:30), so start the
    -- forecast window the day after the earliest posting of any report.
    SELECT @FcFrom = DATEADD(DAY, 1, MIN(x.D))
        FROM (
            SELECT CONVERT(DATE, MIN(t.PostedWall)) AS D
                FROM arm.LoadForecastWeatherZone AS t
            UNION ALL
            SELECT CONVERT(DATE, MIN(t.PostedWall))
                FROM arm.LoadForecastStudyArea AS t
            UNION ALL
            SELECT CONVERT(DATE, MIN(t.PostedWall))
                FROM arm.WindPowerForecast AS t
            UNION ALL
            SELECT CONVERT(DATE, MIN(t.PostedWall))
                FROM arm.SolarPowerForecast AS t
        ) AS x;

    SELECT @SppFrom = MIN(t.DeliveryDate)
        FROM arm.DamSettlementPointPrice AS t;

    SELECT @LmpFrom = MIN(t.DeliveryDate)
        FROM arm.DamHourlyLmp AS t;

    SELECT @ScedFrom = CONVERT(DATE, MIN(t.ScedTimestamp))
        FROM arm.ScedLmp AS t;

    SELECT @FmFrom = CONVERT(DATETIME2(0), SWITCHOFFSET(MIN(t.GenDateTime), '+00:00')),
           @FmTo = CONVERT(DATETIME2(0), SWITCHOFFSET(MAX(t.GenDateTime), '+00:00'))
        FROM arm.FuelMix AS t;

    -- ---- Checks 1-8 over the full ranges --------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        EXEC arm.usp_ValidateLoad @Today = @Today,
                                  @AslFrom = @AslFrom,
                                  @ForecastFrom = @FcFrom,
                                  @DamSppFrom = @SppFrom,
                                  @DamLmpFrom = @LmpFrom,
                                  @ScedFrom = @ScedFrom,
                                  @FuelMixFromUtc = @FmFrom,
                                  @FuelMixToUtc = @FmTo,
                                  @MaxExamples = @MaxExamples;

    -- ---- Annual hub/zone: per-day rectangularity over the day's own point set ---------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'AnnualRtmDayNotRectangular',
               LEFT(CONCAT(COUNT(*), N' RTM hub/zone day(s) where some point/type lacks slots(D) x 4 intervals (day=bad point/types): ',
                           STRING_AGG(CASE WHEN x.rn <= @MaxExamples THEN CONCAT(CONVERT(CHAR(10), x.D, 23), N'=', x.Bad) END, N', ')
                               WITHIN GROUP (ORDER BY x.rn)), 400)
            FROM (
                SELECT p.DeliveryDate AS D, COUNT(*) AS Bad, ROW_NUMBER() OVER (ORDER BY p.DeliveryDate) AS rn
                    FROM (
                        SELECT t.DeliveryDate, t.SettlementPointName, t.SettlementPointType, COUNT(*) AS N
                            FROM arm.RtmHubZonePrice AS t
                            WHERE t.IsDeleted = 0
                            GROUP BY t.DeliveryDate, t.SettlementPointName, t.SettlementPointType
                    ) AS p
                        JOIN arm.CentralCalendar AS c
                            ON c.[Year] = YEAR(p.DeliveryDate)
                    WHERE p.N <> 4 * CASE WHEN p.DeliveryDate = c.SpringForward THEN 23 WHEN p.DeliveryDate = c.FallBack THEN 25 ELSE 24 END
                    GROUP BY p.DeliveryDate
            ) AS x
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'AnnualDamDayNotRectangular',
               LEFT(CONCAT(COUNT(*), N' DAM hub/zone day(s) where some point lacks slots(D) hours (day=bad points): ',
                           STRING_AGG(CASE WHEN x.rn <= @MaxExamples THEN CONCAT(CONVERT(CHAR(10), x.D, 23), N'=', x.Bad) END, N', ')
                               WITHIN GROUP (ORDER BY x.rn)), 400)
            FROM (
                SELECT p.DeliveryDate AS D, COUNT(*) AS Bad, ROW_NUMBER() OVER (ORDER BY p.DeliveryDate) AS rn
                    FROM (
                        SELECT t.DeliveryDate, t.SettlementPoint, COUNT(*) AS N
                            FROM arm.DamHubZonePrice AS t
                            WHERE t.IsDeleted = 0
                            GROUP BY t.DeliveryDate, t.SettlementPoint
                    ) AS p
                        JOIN arm.CentralCalendar AS c
                            ON c.[Year] = YEAR(p.DeliveryDate)
                    WHERE p.N <> CASE WHEN p.DeliveryDate = c.SpringForward THEN 23 WHEN p.DeliveryDate = c.FallBack THEN 25 ELSE 24 END
                    GROUP BY p.DeliveryDate
            ) AS x
            HAVING COUNT(*) > 0;

    -- ---- Annual hub/zone: day gaps and year ends ----------------------------------------------------
    DECLARE @YearSpan TABLE
    (
        Report    VARCHAR(8) NOT NULL,
        [Year]    INT        NOT NULL,
        FirstDay  DATE       NOT NULL,
        LastDay   DATE       NOT NULL,
        DaysHeld  INT        NOT NULL,
        PRIMARY KEY (Report, [Year])
    );

    INSERT INTO @YearSpan (Report, [Year], FirstDay, LastDay, DaysHeld)
        SELECT 'RTM', YEAR(d.DeliveryDate), MIN(d.DeliveryDate), MAX(d.DeliveryDate), COUNT(*)
            FROM (
                SELECT DISTINCT t.DeliveryDate
                    FROM arm.RtmHubZonePrice AS t
                    WHERE t.IsDeleted = 0
            ) AS d
            GROUP BY YEAR(d.DeliveryDate);

    INSERT INTO @YearSpan (Report, [Year], FirstDay, LastDay, DaysHeld)
        SELECT 'DAM', YEAR(d.DeliveryDate), MIN(d.DeliveryDate), MAX(d.DeliveryDate), COUNT(*)
            FROM (
                SELECT DISTINCT t.DeliveryDate
                    FROM arm.DamHubZonePrice AS t
                    WHERE t.IsDeleted = 0
            ) AS d
            GROUP BY YEAR(d.DeliveryDate);

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'AnnualDayGap',
               LEFT(CONCAT(COUNT(*), N' report-year(s) hold fewer days than their first..last span (report year: held/span): ',
                           STRING_AGG(CASE
                                          WHEN x.rn <= @MaxExamples THEN CONCAT(x.Report, N' ', x.[Year], N': ', x.DaysHeld, N'/',
                                                                                DATEDIFF(DAY, x.FirstDay, x.LastDay) + 1)
                                      END, N', ') WITHIN GROUP (ORDER BY x.rn)), 400)
            FROM (
                SELECT y.Report, y.[Year], y.FirstDay, y.LastDay, y.DaysHeld, ROW_NUMBER() OVER (ORDER BY y.[Year], y.Report) AS rn
                    FROM @YearSpan AS y
                    WHERE y.DaysHeld <> DATEDIFF(DAY, y.FirstDay, y.LastDay) + 1
            ) AS x
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'AnnualYearEnd',
               LEFT(CONCAT(COUNT(*), N' report-year(s) end too early (a final must end 12-31; a current-year file within 8 days of its publish date): ',
                           STRING_AGG(CASE WHEN x.rn <= @MaxExamples THEN CONCAT(x.Report, N' ', x.[Year], N' ends ', CONVERT(CHAR(10), x.LastDay, 23)) END, N', ')
                               WITHIN GROUP (ORDER BY x.rn)), 400)
            FROM (
                SELECT y.Report, y.[Year], y.LastDay, ROW_NUMBER() OVER (ORDER BY y.[Year], y.Report) AS rn
                    FROM @YearSpan AS y
                        OUTER APPLY (
                            SELECT MAX(d.PublishedWall) AS PublishedWall
                                FROM arm.AnnualDocument AS d
                                WHERE d.ReportTypeId = CASE WHEN y.Report = 'RTM' THEN 13061 ELSE 13060 END
                                  AND d.[Year] = y.[Year]
                        ) AS p
                    WHERE (y.[Year] < @Year AND y.LastDay < DATEFROMPARTS(y.[Year], 12, 31))
                       OR (y.[Year] = @Year AND p.PublishedWall IS NOT NULL AND y.LastDay < DATEADD(DAY, -8, CONVERT(DATE, p.PublishedWall)))
            ) AS x
            HAVING COUNT(*) > 0;

    -- ---- Archive provenance -------------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'ArchiveDocMissing',
               CONCAT(x.TableName, N': ', x.Docs, N' archive docId(s) referenced by Source A rows are not in arm.ArchiveDocument.')
            FROM (
                SELECT N'arm.ActualSystemLoad' AS TableName, COUNT(DISTINCT t.ArchiveDocId) AS Docs
                    FROM arm.ActualSystemLoad AS t
                    WHERE t.Source = 'A'
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.ArchiveDocument AS d
                                WHERE d.Emil = 'NP6-346-CD'
                                  AND d.DocId = t.ArchiveDocId
                          )
                UNION ALL
                SELECT N'arm.LoadForecastWeatherZone', COUNT(DISTINCT t.ArchiveDocId)
                    FROM arm.LoadForecastWeatherZone AS t
                    WHERE t.Source = 'A'
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.ArchiveDocument AS d
                                WHERE d.Emil = 'NP3-565-CD'
                                  AND d.DocId = t.ArchiveDocId
                          )
                UNION ALL
                SELECT N'arm.LoadForecastStudyArea', COUNT(DISTINCT t.ArchiveDocId)
                    FROM arm.LoadForecastStudyArea AS t
                    WHERE t.Source = 'A'
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.ArchiveDocument AS d
                                WHERE d.Emil = 'NP3-566-CD'
                                  AND d.DocId = t.ArchiveDocId
                          )
                UNION ALL
                SELECT N'arm.WindPowerForecast', COUNT(DISTINCT t.ArchiveDocId)
                    FROM arm.WindPowerForecast AS t
                    WHERE t.Source = 'A'
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.ArchiveDocument AS d
                                WHERE d.Emil = 'NP4-742-CD'
                                  AND d.DocId = t.ArchiveDocId
                          )
                UNION ALL
                SELECT N'arm.SolarPowerForecast', COUNT(DISTINCT t.ArchiveDocId)
                    FROM arm.SolarPowerForecast AS t
                    WHERE t.Source = 'A'
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.ArchiveDocument AS d
                                WHERE d.Emil = 'NP4-745-CD'
                                  AND d.DocId = t.ArchiveDocId
                          )
            ) AS x
            WHERE x.Docs > 0;

    -- ---- Calendar sanity (the 2007 rule) --------------------------------------------------------------
    SELECT @Count = COUNT(*)
        FROM arm.CentralCalendar AS c
        WHERE DATEDIFF(DAY, CONVERT(DATE, '19000107', 112), c.SpringForward) % 7 <> 0
           OR DAY(c.SpringForward) NOT BETWEEN 8 AND 14
           OR DATEDIFF(DAY, CONVERT(DATE, '19000107', 112), c.FallBack) % 7 <> 0
           OR DAY(c.FallBack) NOT BETWEEN 1 AND 7;

    IF (@Count > 0)
        BEGIN
            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'CalendarRule',
                        CONCAT(@Count, N' arm.CentralCalendar year(s) break the 2007 rule (spring = 2nd Sunday of March, fall = 1st Sunday of November). Re-run 001''s seed.'));
        END

    -- ---- Tombstones and stage (INFO) -------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'Tombstones', CONCAT(x.TableName, N': ', x.N, N' tombstoned row(s)')
            FROM (
                SELECT N'arm.ActualSystemLoad' AS TableName, COUNT(*) AS N
                    FROM arm.ActualSystemLoad
                    WHERE IsDeleted = 1
                UNION ALL
                SELECT N'arm.DamSettlementPointPrice', COUNT(*)
                    FROM arm.DamSettlementPointPrice
                    WHERE IsDeleted = 1
                UNION ALL
                SELECT N'arm.DamHourlyLmp', COUNT(*)
                    FROM arm.DamHourlyLmp
                    WHERE IsDeleted = 1
                UNION ALL
                SELECT N'arm.RtmHubZonePrice', COUNT(*)
                    FROM arm.RtmHubZonePrice
                    WHERE IsDeleted = 1
                UNION ALL
                SELECT N'arm.DamHubZonePrice', COUNT(*)
                    FROM arm.DamHubZonePrice
                    WHERE IsDeleted = 1
                UNION ALL
                SELECT N'arm.PriceCorrection', COUNT(*)
                    FROM arm.PriceCorrection
                    WHERE IsDeleted = 1
                UNION ALL
                SELECT N'arm.ScedPriceCorrection', COUNT(*)
                    FROM arm.ScedPriceCorrection
                    WHERE IsDeleted = 1
            ) AS x
            WHERE x.N > 0;

    SELECT @Examples = STRING_AGG(CONCAT(x.TableName, N' ', x.Tokens), N', ')
        FROM (
            SELECT N'ActualSystemLoad' AS TableName, COUNT(DISTINCT s.LoadToken) AS Tokens
                FROM arm.ActualSystemLoad_Stage AS s
            UNION ALL
            SELECT N'LoadForecastWeatherZone', COUNT(DISTINCT s.LoadToken)
                FROM arm.LoadForecastWeatherZone_Stage AS s
            UNION ALL
            SELECT N'LoadForecastStudyArea', COUNT(DISTINCT s.LoadToken)
                FROM arm.LoadForecastStudyArea_Stage AS s
            UNION ALL
            SELECT N'WindPowerForecast', COUNT(DISTINCT s.LoadToken)
                FROM arm.WindPowerForecast_Stage AS s
            UNION ALL
            SELECT N'SolarPowerForecast', COUNT(DISTINCT s.LoadToken)
                FROM arm.SolarPowerForecast_Stage AS s
            UNION ALL
            SELECT N'DamSettlementPointPrice', COUNT(DISTINCT s.LoadToken)
                FROM arm.DamSettlementPointPrice_Stage AS s
            UNION ALL
            SELECT N'DamHourlyLmp', COUNT(DISTINCT s.LoadToken)
                FROM arm.DamHourlyLmp_Stage AS s
            UNION ALL
            SELECT N'ScedLmp', COUNT(DISTINCT s.LoadToken)
                FROM arm.ScedLmp_Stage AS s
            UNION ALL
            SELECT N'RtmHubZonePrice', COUNT(DISTINCT s.LoadToken)
                FROM arm.RtmHubZonePrice_Stage AS s
            UNION ALL
            SELECT N'DamHubZonePrice', COUNT(DISTINCT s.LoadToken)
                FROM arm.DamHubZonePrice_Stage AS s
            UNION ALL
            SELECT N'FuelMix', COUNT(DISTINCT s.LoadToken)
                FROM arm.FuelMix_Stage AS s
            UNION ALL
            SELECT N'PriceCorrection', COUNT(DISTINCT s.LoadToken)
                FROM arm.PriceCorrection_Stage AS s
            UNION ALL
            SELECT N'ScedPriceCorrection', COUNT(DISTINCT s.LoadToken)
                FROM arm.ScedPriceCorrection_Stage AS s
        ) AS x
        WHERE x.Tokens > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        VALUES ('INFO', 'StageTokens', LEFT(CONCAT(N'Stage tokens present: ', ISNULL(@Examples, N'none')), 400));

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity, f.Check_;
END
GO

-- =====================================================================================
-- THE arm.vw_Mako_* CONTRACT (the Mako merge procs read these as ERCOT.arm.vw_Mako_<X>).
-- Columns in order -> type. Every view ends with ModifiedAtUtc DATETIME2(3), IsDeleted BIT.
-- "+" marks a column the ERCOT hotfixes append to the Mako table. Excluded everywhere (the
-- merge sets them): Id, API_Log_Id, ReportId, RecordDate, dlp_last_update,
-- update_timestamp, IsDLP. Flags: 'N'/'Y' where Mako stores text, BIT where Mako stores bit.
--
-- vw_Mako_ActualSystemLoad    -> ercot.Actual_System_Load_by_Forecast_Zone
--   OperatingDay DATE, HourEnding TINYINT, North FLOAT, South FLOAT, West FLOAT,
--   Houston FLOAT, Total FLOAT, DSTFlag BIT
-- vw_Mako_LfStudyArea         -> ercot.LF_By_Model_Study_Area
--   PostedDateTime SMALLDATETIME, DeliveryDate DATE, HourEnding TINYINT, Valley FLOAT,
--   Model VARCHAR(50), DSTFlag BIT, +PostedRepeatFlag BIT
-- vw_Mako_LfWeatherZone       -> ercot.LF_By_Model_Weather_Zone
--   PostedDateTime SMALLDATETIME, DeliveryDate DATE, HourEnding TINYINT, Coast FLOAT,
--   East FLOAT, FarWest FLOAT, North FLOAT, NorthCentral FLOAT, SouthCentral FLOAT,
--   Southern FLOAT, West FLOAT, SystemTotal FLOAT, Model VARCHAR(50), InUseFlag BIT,
--   DSTFlag BIT, +PostedRepeatFlag BIT
-- vw_Mako_Wpp                 -> ercot.WPP_Hourly_Actual_Forecast_Geo
--   PostedDateTime DATETIME, DeliveryDate DATE, HourEnding TINYINT, then FLOAT:
--   GenSystemWide, COPHSLSystemWide, STWPFSystemWide, WGRPPSystemWide, GenPanhandle,
--   COPHSLPanhandle, STWPFPanhandle, WGRPPPanhandle, GenCoastal, COPHSLCoastal, STWPFCoastal,
--   WGRPPCoastal, GenSouth, COPHSLSouth, STWPFSouth, WGRPPSouth, GenWest, COPHSLWest,
--   STWPFWest, WGRPPWest, GenNorth, COPHSLNorth, STWPFNorth, WGRPPNorth, HSLSystemWide;
--   DSTFlag BIT, +PostedRepeatFlag BIT
-- vw_Mako_SppGeo              -> ercot.SPP_Hourly_Actual_Forecast_Geo (solar)
--   PostedDateTime DATETIME, DeliveryDate DATE, HourEnding TINYINT, then FLOAT:
--   GenSystemWide, COPHSLSystemWide, STPPFSystemWide, PVGRPPSystemWide, GenCenterWest,
--   COPHSLCenterWest, STPPFCenterWest, PVGRPPCenterWest, GenNorthWest, COPHSLNorthWest,
--   STPPFNorthWest, PVGRPPNorthWest, GenFarWest, COPHSLFarWest, STPPFFarWest, PVGRPPFarWest,
--   GenFarEast, COPHSLFarEast, STPPFFarEast, PVGRPPFarEast, GenSouthEast, COPHSLSouthEast,
--   STPPFSouthEast, PVGRPPSouthEast, GenCenterEast, COPHSLCenterEast, STPPFCenterEast,
--   PVGRPPCenterEast, HSLSystemWide; DSTFlag BIT, +PostedRepeatFlag BIT
-- vw_Mako_FuelMix             -> ercot.Fuel_Mix
--   GenDateTime SMALLDATETIME, CoalAndLignite FLOAT, Hydro FLOAT, NaturalGas FLOAT,
--   Nuclear FLOAT, Other FLOAT, PowerStorage FLOAT, Solar FLOAT, Wind FLOAT,
--   +DSTFlag BIT, +PowerStorageCharging FLOAT, +PowerStorageDischarging FLOAT
--   (a missing fuel is NULL; Mako key after EH1 = (GenDateTime, DSTFlag); ModifiedAtUtc is the
--   MAX over the interval's fuel rows - the view aggregates)
-- vw_Mako_DamSpp              -> vendor.ERCOT_DAM_Settlement_Point_Prices
--   DeliveryDate DATE, HourEnding TINYINT, SettlementPoint VARCHAR(50),
--   SettlementPointPrice REAL, DSTFlag VARCHAR(5) 'N'/'Y'
-- vw_Mako_DamHubZone          -> vendor.ERCOT_DAM_Load_Zone_Hub_Prices
--   DeliveryDate DATE, HourEnding TINYINT, RepeatedHourFlag VARCHAR(5) 'N'/'Y',
--   SettlementPoint VARCHAR(50), SettlementPointPrice REAL
-- vw_Mako_RtmHubZone          -> vendor.ERCOT_RTM_Load_Zone_Hub_Prices
--   DeliveryDate DATE, DeliveryHour TINYINT, DeliveryInterval TINYINT,
--   RepeatedHourFlag VARCHAR(5) 'N'/'Y', SettlementPointName VARCHAR(50),
--   SettlementPointType VARCHAR(10), SettlementPointPrice REAL
-- vw_Mako_PriceCorrection     -> NEW vendor.ERCOT_Price_Corrections
--   Endpoint VARCHAR(40), DeliveryDate DATE, DeliveryHour TINYINT, DeliveryInterval TINYINT
--   (0 = none), DSTFlag BIT, PointName VARCHAR(150), PointType VARCHAR(10) ('' = none),
--   PriceCorrectionWall DATETIME2(0), PriceOriginal FLOAT, PriceCorrected FLOAT,
--   PriceCorrectionAt DATETIMEOFFSET(0) NULL
--   (natural key = the first eight columns)
-- vw_Mako_ScedPriceCorrection -> NEW vendor.ERCOT_SCED_Price_Corrections
--   ScedTimestamp DATETIME2(0), RepeatHourFlag BIT, SettlementPoint VARCHAR(50),
--   PriceCorrectionWall DATETIME2(0), LmpOriginal FLOAT, LmpCorrected FLOAT,
--   PriceCorrectionAt DATETIMEOFFSET(0) NULL
--   (natural key = the first four columns)
-- vw_Mako_Sced                -> vendor.ERCOT_LMPSROSNODENP (rebuilt, EH5)
--   SCEDTimestamp DATETIME, RepeatedHourFlag VARCHAR(10) 'N'/'Y', SettlementPoint VARCHAR(150),
--   LMP FLOAT, +ReportDate VARCHAR(50) (= CONVERT(varchar(19), SCEDTimestamp, 120))
-- vw_Mako_DamLmp              -> vendor.ERCOT_DAM_Hourly_LMPs (in place, EH4)
--   DeliveryDate DATE, HourEnding TINYINT, BusName VARCHAR(150), LMP REAL,
--   DSTFlag VARCHAR(10) 'N'/'Y'
--
-- Windowed twins (same columns, a base-column window [@From, @To) that seeks the clustered
-- PK): arm.fn_Mako_LfStudyArea, fn_Mako_LfWeatherZone, fn_Mako_Wpp, fn_Mako_SppGeo
-- (@PostedFrom, @PostedTo on PostedWall), arm.fn_Mako_Sced (@ScedFrom, @ScedTo on
-- ScedTimestamp).
-- =====================================================================================
