USE [TCEnergy];
GO

-- =====================================================================================
-- TCEnergy 003 - stored procedures and the Mako-shaped views
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database TCEnergy.
-- WHAT IT CHANGES  CREATE OR ALTER of (all in [arm]):
--                    usp_Stage_<T>          stage one batch under a LoadToken (P1)
--                    usp_Apply_<T>          make the scope's rows equal the staged rows (§7.4)
--                    usp_Discard_<T>Stage   drop a token's stage rows
--                  for <T> in GdsrValue, DopValue, ChartDay; and
--                    usp_GetDopLatestEtag   the ETag for the DOP conditional GET (§5.3)
--                    vw_Mako_GasDaySummary, vw_Mako_NgtlGpMmcf, vw_Mako_NgtlE6M3,
--                    vw_Mako_NgtlOutages    R4: the ONLY place arm->Mako rules live (§8.4)
--                    usp_ValidateLoad       bounded post-run checks (§8.5)
--                    usp_ValidateIntegrity  full-history checks, on demand only
-- ORDER (§10)      Step 2, after 001 and 002.
-- RE-RUNNABLE      CREATE OR ALTER throughout; permissions are kept.
-- REVERT           Re-run the previous version of this file, or 999 to drop everything.
--
-- Error numbers (Core StagedScopeWriter's StagedScopeErrorNumbers defaults, + 51605):
--   51600  invalid parameter                           -> fail the unit, discard the stage
--   51601  staged rows <> @ExpectedRows                -> fail the unit, discard the stage
--   51602  a staged row is outside the scope, or the   -> fail the unit, discard the stage
--          scope is incomplete (missing required GDSR
--          field, DOP group not 24 rows, chart window
--          not one row per day, ...)
--   51603  GUARD tripped (nothing changed)             -> fail the unit, KEEP the stage
--          (GDSR shrink guard, chart horizon guard;      (recorded in arm.StageHold)
--          the DOP apply never tombstones)
--   51604  the apply lock was not granted in 120 s     -> fail the unit, discard the stage
--   51605  GDSR "older version": @AsOf is older than   -> not a classified kind: the writer
--          the stored arm.GdsrDay.AsOf                    surfaces it as an ordinary failure;
--                                                         the unit fails, the stage is discarded
--
-- Every apply takes @LoadToken, its scope parameters, @ExpectedRows, @MaxDeleteFraction and
-- @ShrinkExempt (the writer always sends the last two; usp_Apply_DopValue ignores them).
--
-- Result shapes:
--   usp_Stage_<T>          one row: StagedRows INT
--   usp_Apply_<T>          one row: Inserted INT, Updated INT, Tombstoned INT. Only CHANGES are
--                          counted, so a healthy re-read reports 0, 0, 0.
--                            GdsrValue  rows; a revive counts as Updated; the day header
--                                       inserted or changed adds 1 to Updated
--                            DopValue   Inserted = arm.DopValue rows of NEW versions (24 each);
--                                       Updated = existing arm.DopVersion headers changed;
--                                       Tombstoned = 0 always
--                            ChartDay   rows; a revive counts as Updated
--   usp_Discard_<T>Stage   one row: DiscardedRows INT
--   usp_GetDopLatestEtag   one row (LastETag, ScheduledDate, LastPublishedAt), or NO row when
--                          arm holds no JSON-seen version (=> unconditional GET)
--   usp_ValidateLoad / usp_ValidateIntegrity: rows of (Severity, Check, Detail)
-- =====================================================================================

-- =====================================================================================
-- GDSR (gdsr?date=D) -> arm.GdsrDay + arm.GdsrValue
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.usp_Stage_GdsrValue - insert one batch under @LoadToken (a GDSR unit stages its 24
-- rows in one call). Sweeps stage rows older than @StaleStageHours first.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Stage_GdsrValue
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.GdsrValue_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_GdsrValue: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.GdsrValue_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.GdsrValue_Stage
    (
        LoadToken, GasDay, Field, Volume, Prorated, Eight, VolumeDifference, ProratedDifference, EightDifference
    )
        SELECT @LoadToken, r.GasDay, r.Field, r.Volume, r.Prorated, r.Eight, r.VolumeDifference, r.ProratedDifference, r.EightDifference
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_GdsrValue - one gas day, one transaction, XACT_ABORT ON (design §7.4).
--   1. Assert: staged rows = @ExpectedRows (51601); every staged GasDay = @GasDay, and every
--      required arm.GdsrField is staged with a Volume (51602).
--   2. Version order: 51605 if @AsOf is OLDER than the stored arm.GdsrDay.AsOf (an equal AsOf
--      is the normal re-read). No CloudFront caching was observed (§13a item 13): a cheap
--      defence, not an expected path.
--   3. Shrink guard: a live key not staged can only be an unknown field that vanished (known
--      fields fail step 1). Del > @MaxDeleteFraction x S (default 0.1) rolls back, records
--      arm.StageHold and raises 51603.
--   4. Upsert arm.GdsrDay; stamp only on a change.
--   5. Mirror arm.GdsrValue for the day: insert new keys; update live rows whose six values
--      differ (NULL-safe EXCEPT) and revive tombstoned keys staged again; tombstone live keys
--      not staged; identical rows are not touched, so ModifiedAtUtc means "changed" - the
--      Mako merge's day stamp (§8.4).
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_GdsrValue
    @LoadToken                UNIQUEIDENTIFIER,
    @GasDay                   DATE,
    @AsOf                     DATETIMEOFFSET(0),
    @AsOfText                 VARCHAR(32),
    @ToleranceLastChanged     DATETIMEOFFSET(0),
    @ToleranceLastChangedText VARCHAR(32),
    @ExpectedRows             INT,
    @MaxDeleteFraction        DECIMAL(9,6) = 0.1,
    @ShrinkExempt             BIT          = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3)      = SYSUTCDATETIME(),
            @Staged     INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT               = 0,
            @Updated    INT               = 0,
            @Tombstoned INT               = 0,
            @Lock       INT,
            @StoredAsOf DATETIMEOFFSET(0),
            @HasDay     BIT               = 0,
            @Missing    NVARCHAR(1000),
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @GasDay IS NULL
        OR @AsOf IS NULL
        OR @AsOfText IS NULL
        OR @ToleranceLastChanged IS NULL
        OR @ToleranceLastChangedText IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1)
        BEGIN
            THROW 51600, N'arm.usp_Apply_GdsrValue: invalid parameters (token, GasDay, AsOf, AsOfText, ToleranceLastChanged, ToleranceLastChangedText and ExpectedRows are required; 0 <= MaxDeleteFraction <= 1).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @Scope = CONCAT(N'GasDay ', CONVERT(CHAR(10), @GasDay, 23), N', asofDay ', @AsOfText);

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'TCEnergy.arm.GdsrValue.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_GdsrValue: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Preconditions ------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.GdsrValue_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_GdsrValue: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.GdsrValue_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND s.GasDay <> @GasDay
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_GdsrValue: a staged row carries a gas day other than the scope (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    SELECT @Missing = STRING_AGG(CAST(f.Field AS NVARCHAR(40)), N', ') WITHIN GROUP (ORDER BY f.SortOrder)
        FROM arm.GdsrField AS f
        WHERE f.IsRequired = 1
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.GdsrValue_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.Field = f.Field
                      AND s.Volume IS NOT NULL
              );

    IF (@Missing IS NOT NULL)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_GdsrValue: required field(s) not staged, or staged with no volume value: ', @Missing,
                              N' (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Version order ---------------------------------------------------------------------
    SELECT @StoredAsOf = d.AsOf,
           @HasDay = 1
        FROM arm.GdsrDay AS d
        WHERE d.GasDay = @GasDay;

    IF (@HasDay = 1 AND @AsOf < @StoredAsOf)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_GdsrValue: OLDER VERSION - asofDay ', CONVERT(NVARCHAR(30), @AsOf, 126),
                              N' is older than the stored ', CONVERT(NVARCHAR(30), @StoredAsOf, 126),
                              N' (', @Scope, N'). Nothing changed; the next read retries.');
            THROW 51605, @Msg, 1;
        END

    -- 3. Shrink guard ---------------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.GdsrValue AS t
        WHERE t.GasDay = @GasDay
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.GdsrValue AS t
        WHERE t.GasDay = @GasDay
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.GdsrValue_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.GasDay = t.GasDay
                      AND s.Field = t.Field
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
                        VALUES (@LoadToken, N'arm.GdsrValue', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_GdsrValue: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    -- 4. Day header -------------------------------------------------------------------------
    IF (@HasDay = 0)
        BEGIN
            INSERT INTO arm.GdsrDay (GasDay, AsOf, AsOfText, ToleranceLastChanged, ToleranceLastChangedText, IsDeleted, ModifiedAtUtc, CreatedAtUtc)
                VALUES (@GasDay, @AsOf, @AsOfText, @ToleranceLastChanged, @ToleranceLastChangedText, 0, @Now, @Now);

            SET @Updated += 1;
        END
    ELSE
        BEGIN
            UPDATE d
                SET d.AsOf = @AsOf,
                    d.AsOfText = @AsOfText,
                    d.ToleranceLastChanged = @ToleranceLastChanged,
                    d.ToleranceLastChangedText = @ToleranceLastChangedText,
                    d.ModifiedAtUtc = @Now
                FROM arm.GdsrDay AS d
                WHERE d.GasDay = @GasDay
                  AND EXISTS (
                        SELECT @AsOf, @AsOfText COLLATE Latin1_General_BIN2,
                               @ToleranceLastChanged, @ToleranceLastChangedText COLLATE Latin1_General_BIN2
                        EXCEPT
                        SELECT d.AsOf, d.AsOfText,
                               d.ToleranceLastChanged, d.ToleranceLastChangedText
                      );

            SET @Updated += @@ROWCOUNT;
        END

    -- 5a. Tombstone live keys the read no longer returned ---------------------------------
    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.GdsrValue AS t
        WHERE t.GasDay = @GasDay
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.GdsrValue_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.GasDay = t.GasDay
                      AND s.Field = t.Field
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 5b. Update changed rows; revive tombstoned keys that came back -----------------------
    UPDATE t
        SET t.Volume = s.Volume,
            t.Prorated = s.Prorated,
            t.Eight = s.Eight,
            t.VolumeDifference = s.VolumeDifference,
            t.ProratedDifference = s.ProratedDifference,
            t.EightDifference = s.EightDifference,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.GdsrValue AS t
            JOIN arm.GdsrValue_Stage AS s
                ON  s.GasDay = t.GasDay
                AND s.Field = t.Field
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    -- EXCEPT treats NULL = NULL, so this is a NULL-safe "values differ".
                    SELECT s.Volume, s.Prorated, s.Eight, s.VolumeDifference, s.ProratedDifference, s.EightDifference
                    EXCEPT
                    SELECT t.Volume, t.Prorated, t.Eight, t.VolumeDifference, t.ProratedDifference, t.EightDifference
                  ));

    SET @Updated += @@ROWCOUNT;

    -- 5c. Insert new keys --------------------------------------------------------------------
    INSERT INTO arm.GdsrValue
    (
        GasDay, Field, Volume, Prorated, Eight, VolumeDifference, ProratedDifference, EightDifference,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.GasDay, s.Field, s.Volume, s.Prorated, s.Eight, s.VolumeDifference, s.ProratedDifference, s.EightDifference,
               0, @Now, @Now
            FROM arm.GdsrValue_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.GdsrValue AS t
                        WHERE t.GasDay = s.GasDay
                          AND t.Field = s.Field
                  );

    SET @Inserted = @@ROWCOUNT;

    -- 6. Finish ------------------------------------------------------------------------------
    DELETE FROM arm.GdsrValue_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_GdsrValueStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.GdsrValue_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- DOP (ngtl-dop-dashboard.json, J; ngtldash.csv history file, H) -> arm.DopVersion + DopValue
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.usp_Stage_DopValue - one batch under @LoadToken (J: 24 rows, 1 call; H: ~65k rows in
-- ~7 calls of 10,000). The TVP's NULL HistoryOrdinal (a JSON version) is stored as 0.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Stage_DopValue
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.DopValue_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_DopValue: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.DopValue_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.DopValue_Stage
    (
        LoadToken, ScheduledDate, ContentHash, HistoryOrdinal, Area, Metric, RawText, CanonicalText, Value, IsUnrestricted
    )
        SELECT @LoadToken, r.ScheduledDate, r.ContentHash, ISNULL(r.HistoryOrdinal, 0), r.Area, r.Metric,
               r.RawText, r.CanonicalText, r.Value, r.IsUnrestricted
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_DopValue - one proc for both DOP sources, one transaction (design §7.4).
-- @Source 'J' (the JSON): @ScheduledDate required; @PublishedAt (HTTP Last-Modified, Central),
--   @ETag, @DashGasDay, @DashMessage as fetched (any may be NULL).
-- @Source 'H' (the history file): @WindowFrom / @WindowTo = the file's first and last date.
-- @MaxDeleteFraction / @ShrinkExempt are accepted for the P1 contract and IGNORED: this apply
-- never tombstones - a version arm holds is never removed because the file changed.
--   1. Assert (51602):
--        J: exactly 24 rows, one (ScheduledDate, ContentHash), its date = @ScheduledDate;
--        H: every date in the window; every (ScheduledDate, HistoryOrdinal) file row has 24
--           rows and one ContentHash;
--        both: areas in arm.DopArea, metrics in the four; one canonical text per (date, hash,
--           area, metric) within the token AND equal to the stored one for a known hash
--           (a mismatch is a hash collision or a builder bug, never data).
--   2. Per (ScheduledDate, ContentHash):
--        new         -> insert the arm.DopVersion header and its 24 arm.DopValue rows (from
--                       the content's last occurrence in the file for H);
--        existing, J -> LastPublishedAt = max(stored, @PublishedAt), FirstPublishedAt =
--                       min(...), LastETag, SeenInJson = 1, the dash* fields;
--        existing, H -> SeenInHistory = 1, HistoryOrdinal = the content's LAST ordinal.
--      A header is stamped only if something changed. arm.DopValue rows of an existing hash
--      never change: the content is the same by definition. So A -> B -> A leaves A latest.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_DopValue
    @LoadToken         UNIQUEIDENTIFIER,
    @Source            CHAR(1),
    @ScheduledDate     DATE              = NULL,
    @PublishedAt       DATETIMEOFFSET(0) = NULL,
    @ETag              VARCHAR(100)      = NULL,
    @DashGasDay        NVARCHAR(50)      = NULL,
    @DashMessage       NVARCHAR(1000)    = NULL,
    @WindowFrom        DATE              = NULL,
    @WindowTo          DATE              = NULL,
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6)      = 0,   -- accepted, ignored
    @ShrinkExempt      BIT               = 0    -- accepted, ignored
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now      DATETIME2(3)  = SYSUTCDATETIME(),
            @Staged   INT,
            @Inserted INT           = 0,
            @Updated  INT           = 0,
            @Lock     INT,
            @Scope    NVARCHAR(400),
            @Msg      NVARCHAR(2048);

    DECLARE @Ver TABLE
    (
        ScheduledDate DATE       NOT NULL,
        ContentHash   BINARY(32) NOT NULL,
        LastOrdinal   SMALLINT   NOT NULL,
        IsNew         BIT        NOT NULL,
        PRIMARY KEY (ScheduledDate, ContentHash)
    );

    IF (@LoadToken IS NULL
        OR @Source IS NULL
        OR @Source NOT IN ('J', 'H')
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR (@Source = 'J' AND @ScheduledDate IS NULL)
        OR (@Source = 'H' AND (@WindowFrom IS NULL OR @WindowTo IS NULL OR @WindowTo < @WindowFrom)))
        BEGIN
            THROW 51600, N'arm.usp_Apply_DopValue: invalid parameters (token, Source J or H and ExpectedRows are required; J needs ScheduledDate; H needs WindowFrom <= WindowTo).', 1;
        END

    SET @Scope = CASE
                     WHEN @Source = 'J' THEN CONCAT(N'DOP JSON, scheduledDate ', CONVERT(CHAR(10), @ScheduledDate, 23),
                                                    N', Last-Modified ', ISNULL(CONVERT(NVARCHAR(30), @PublishedAt, 126), N'(none)'))
                     ELSE CONCAT(N'DOP history file, ', CONVERT(CHAR(10), @WindowFrom, 23), N'..', CONVERT(CHAR(10), @WindowTo, 23))
                 END;

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'TCEnergy.arm.DopValue.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_DopValue: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Preconditions ------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.DopValue_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DopValue: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (@Staged = 0)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DopValue: nothing staged (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    IF (@Source = 'J'
        AND (   @Staged <> 24
             OR EXISTS (
                    SELECT 1
                        FROM arm.DopValue_Stage AS s
                        WHERE s.LoadToken = @LoadToken
                          AND (s.ScheduledDate <> @ScheduledDate OR s.HistoryOrdinal <> 0)
                )
             OR (
                    SELECT COUNT(DISTINCT s.ContentHash)
                        FROM arm.DopValue_Stage AS s
                        WHERE s.LoadToken = @LoadToken
                ) <> 1))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DopValue: a JSON version must be exactly 24 rows of one content hash, dated @ScheduledDate, with no history ordinal (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    IF (@Source = 'H'
        AND (   EXISTS (
                    SELECT 1
                        FROM arm.DopValue_Stage AS s
                        WHERE s.LoadToken = @LoadToken
                          AND (s.ScheduledDate < @WindowFrom OR s.ScheduledDate > @WindowTo OR s.HistoryOrdinal < 1)
                )
             OR EXISTS (
                    SELECT 1
                        FROM arm.DopValue_Stage AS s
                        WHERE s.LoadToken = @LoadToken
                        GROUP BY s.ScheduledDate, s.HistoryOrdinal
                        HAVING COUNT(*) <> 24
                            OR COUNT(DISTINCT s.ContentHash) <> 1
                )))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DopValue: a history row lies outside the window, has no ordinal, or is not 24 values of one content hash (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.DopValue_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND (   s.Metric NOT IN ('CGD', 'CGDFT', 'CGDIT', 'NGD')
                       OR NOT EXISTS (
                            SELECT 1
                                FROM arm.DopArea AS a
                                WHERE a.Area = s.Area
                          ))
        )
        OR EXISTS (
            SELECT 1
                FROM arm.DopValue_Stage AS s
                WHERE s.LoadToken = @LoadToken
                GROUP BY s.ScheduledDate, s.ContentHash, s.Area, s.Metric
                HAVING COUNT(DISTINCT s.CanonicalText COLLATE Latin1_General_BIN2) > 1
        )
        OR EXISTS (
            SELECT 1
                FROM arm.DopValue_Stage AS s
                    JOIN arm.DopValue AS v
                        ON  v.ScheduledDate = s.ScheduledDate
                        AND v.ContentHash = s.ContentHash
                        AND v.Area = s.Area
                        AND v.Metric = s.Metric
                WHERE s.LoadToken = @LoadToken
                  AND s.CanonicalText COLLATE Latin1_General_BIN2 <> v.CanonicalText
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DopValue: an unknown area or metric, or one content hash with two different canonical texts (',
                              @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Versions in the token ------------------------------------------------------------
    INSERT INTO @Ver (ScheduledDate, ContentHash, LastOrdinal, IsNew)
        SELECT s.ScheduledDate, s.ContentHash, MAX(s.HistoryOrdinal),
               CASE
                   WHEN EXISTS (
                            SELECT 1
                                FROM arm.DopVersion AS v
                                WHERE v.ScheduledDate = s.ScheduledDate
                                  AND v.ContentHash = s.ContentHash
                        ) THEN 0
                   ELSE 1
               END
            FROM arm.DopValue_Stage AS s
            WHERE s.LoadToken = @LoadToken
            GROUP BY s.ScheduledDate, s.ContentHash;

    -- 2a. New versions: header, then its 24 values (the content's last occurrence) -----------
    INSERT INTO arm.DopVersion
    (
        ScheduledDate, ContentHash, FirstPublishedAt, LastPublishedAt, LastETag, SeenInJson, SeenInHistory,
        HistoryOrdinal, DashGasDay, DashMessage, IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT v.ScheduledDate, v.ContentHash,
               CASE WHEN @Source = 'J' THEN @PublishedAt END,
               CASE WHEN @Source = 'J' THEN @PublishedAt END,
               CASE WHEN @Source = 'J' THEN @ETag END,
               CASE WHEN @Source = 'J' THEN 1 ELSE 0 END,
               CASE WHEN @Source = 'H' THEN 1 ELSE 0 END,
               CASE WHEN @Source = 'H' THEN v.LastOrdinal END,
               CASE WHEN @Source = 'J' THEN @DashGasDay END,
               CASE WHEN @Source = 'J' THEN @DashMessage END,
               0, @Now, @Now
            FROM @Ver AS v
            WHERE v.IsNew = 1;

    INSERT INTO arm.DopValue
    (
        ScheduledDate, ContentHash, Area, Metric, RawText, CanonicalText, Value, IsUnrestricted,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.ScheduledDate, s.ContentHash, s.Area, s.Metric, s.RawText, s.CanonicalText, s.Value, s.IsUnrestricted,
               0, @Now, @Now
            FROM arm.DopValue_Stage AS s
                JOIN @Ver AS v
                    ON  v.ScheduledDate = s.ScheduledDate
                    AND v.ContentHash = s.ContentHash
                    AND v.LastOrdinal = s.HistoryOrdinal
            WHERE s.LoadToken = @LoadToken
              AND v.IsNew = 1;

    SET @Inserted = @@ROWCOUNT;

    -- 2b. Existing versions seen in the JSON again ------------------------------------------
    IF (@Source = 'J')
        BEGIN
            UPDATE d
                SET d.FirstPublishedAt = n.FirstPublishedAt,
                    d.LastPublishedAt = n.LastPublishedAt,
                    d.LastETag = n.LastETag,
                    d.SeenInJson = 1,
                    d.DashGasDay = @DashGasDay,
                    d.DashMessage = @DashMessage,
                    d.ModifiedAtUtc = @Now
                FROM arm.DopVersion AS d
                    JOIN @Ver AS v
                        ON  v.ScheduledDate = d.ScheduledDate
                        AND v.ContentHash = d.ContentHash
                    CROSS APPLY (
                        SELECT CASE
                                   WHEN @PublishedAt IS NULL THEN d.FirstPublishedAt
                                   WHEN d.FirstPublishedAt IS NULL OR @PublishedAt < d.FirstPublishedAt THEN @PublishedAt
                                   ELSE d.FirstPublishedAt
                               END AS FirstPublishedAt,
                               CASE
                                   WHEN @PublishedAt IS NULL THEN d.LastPublishedAt
                                   WHEN d.LastPublishedAt IS NULL OR @PublishedAt > d.LastPublishedAt THEN @PublishedAt
                                   ELSE d.LastPublishedAt
                               END AS LastPublishedAt,
                               ISNULL(@ETag, d.LastETag) AS LastETag
                    ) AS n
                WHERE v.IsNew = 0
                  AND EXISTS (
                        SELECT n.FirstPublishedAt, n.LastPublishedAt, n.LastETag COLLATE Latin1_General_BIN2, CAST(1 AS BIT),
                               @DashGasDay COLLATE Latin1_General_BIN2, @DashMessage COLLATE Latin1_General_BIN2
                        EXCEPT
                        SELECT d.FirstPublishedAt, d.LastPublishedAt, d.LastETag, d.SeenInJson,
                               d.DashGasDay, d.DashMessage
                      );

            SET @Updated = @@ROWCOUNT;
        END

    -- 2c. Existing versions found in the history file ---------------------------------------
    IF (@Source = 'H')
        BEGIN
            UPDATE d
                SET d.SeenInHistory = 1,
                    d.HistoryOrdinal = v.LastOrdinal,
                    d.ModifiedAtUtc = @Now
                FROM arm.DopVersion AS d
                    JOIN @Ver AS v
                        ON  v.ScheduledDate = d.ScheduledDate
                        AND v.ContentHash = d.ContentHash
                WHERE v.IsNew = 0
                  AND (   d.SeenInHistory = 0
                       OR d.HistoryOrdinal IS NULL
                       OR d.HistoryOrdinal <> v.LastOrdinal);

            SET @Updated = @@ROWCOUNT;
        END

    -- 3. Finish ------------------------------------------------------------------------------
    DELETE FROM arm.DopValue_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, 0 AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_DopValueStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.DopValue_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_GetDopLatestEtag - the If-None-Match value for the DOP conditional GET (§5.3): the
-- LastETag of the newest JSON-seen version IN ARM, so a version fetched but never applied is
-- fetched again. One row, or no row when arm holds no JSON-seen version (=> unconditional GET).
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_GetDopLatestEtag
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TOP (1) v.LastETag, v.ScheduledDate, v.LastPublishedAt
        FROM arm.DopVersion AS v
        WHERE v.SeenInJson = 1
          AND v.IsDeleted = 0
        ORDER BY v.LastPublishedAt DESC, v.ModifiedAtUtc DESC, v.ScheduledDate DESC;
END
GO

-- =====================================================================================
-- Chart (production/chart/csv) -> arm.ChartDay
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_ChartDay
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.ChartDay_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_ChartDay: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.ChartDay_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.ChartDay_Stage
    (
        LoadToken, GasDay,
        UsjrActualFlow, UsjrBaseCapability, UsjrOutageCapability, UsjrImpact, UsjrOutageDescription, UsjrAssumedHeatValue,
        AbBcFtD, AbBcActualFlow, AbBcBaseCapability, AbBcOutageCapability, AbBcImpact, AbBcOutageDescription, AbBcAssumedHeatValue,
        EgatFtD, EgatActualFlow, EgatBaseCapability, EgatOutageCapability, EgatImpact, EgatOutageDescription, EgatAssumedHeatValue,
        OsdaActualFlow, OsdaBaseCapability, OsdaOutageCapability, OsdaImpact, OsdaOutageDescription, OsdaAssumedHeatValue
    )
        SELECT @LoadToken, r.GasDay,
               r.UsjrActualFlow, r.UsjrBaseCapability, r.UsjrOutageCapability, r.UsjrImpact, r.UsjrOutageDescription, r.UsjrAssumedHeatValue,
               r.AbBcFtD, r.AbBcActualFlow, r.AbBcBaseCapability, r.AbBcOutageCapability, r.AbBcImpact, r.AbBcOutageDescription, r.AbBcAssumedHeatValue,
               r.EgatFtD, r.EgatActualFlow, r.EgatBaseCapability, r.EgatOutageCapability, r.EgatImpact, r.EgatOutageDescription, r.EgatAssumedHeatValue,
               r.OsdaActualFlow, r.OsdaBaseCapability, r.OsdaOutageCapability, r.OsdaImpact, r.OsdaOutageDescription, r.OsdaAssumedHeatValue
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_ChartDay - the file's whole window, one transaction (design §7.4).
-- Scope: GasDay >= @WindowFrom (open-ended). Rows before @WindowFrom are NEVER touched: they
-- aged out of the vendor's window and arm (like Mako) is their only store (L25-3).
--   1. Assert: staged rows = @ExpectedRows (51601); exactly one staged row per day of
--      [@WindowFrom, @WindowTo] (51602). So every day of the window is staged, and no past
--      day can ever be tombstoned.
--   2. Horizon guard: live rows AFTER @WindowTo would be tombstoned. Del > @MaxDeleteFraction
--      x S (S = live rows from @WindowFrom) rolls back, records arm.StageHold and raises 51603.
--      The loader passes 0 (any shrink trips it) unless ChartAllowHorizonShrink, then 1 (TC10).
--   3. Insert; update on a NULL-safe EXCEPT over the 26 columns (descriptions compared
--      BIN2: stored as published); revive; tombstone after @WindowTo.
--   4. One arm.ChartFileLoad row.
-- @RunId is optional (the loader's run id, for the log row); bound by name like any scope
-- parameter.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_ChartDay
    @LoadToken         UNIQUEIDENTIFIER,
    @WindowFrom        DATE,
    @WindowTo          DATE,
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6)     = 0,
    @ShrinkExempt      BIT              = 0,
    @RunId             UNIQUEIDENTIFIER = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3)  = SYSUTCDATETIME(),
            @Staged     INT,
            @Days       INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT           = 0,
            @Updated    INT           = 0,
            @Tombstoned INT           = 0,
            @Lock       INT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @WindowFrom IS NULL
        OR @WindowTo IS NULL
        OR @WindowTo < @WindowFrom
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1)
        BEGIN
            THROW 51600, N'arm.usp_Apply_ChartDay: invalid parameters (token, WindowFrom <= WindowTo and ExpectedRows are required; 0 <= MaxDeleteFraction <= 1).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @Days = DATEDIFF(DAY, @WindowFrom, @WindowTo) + 1;
    SET @Scope = CONCAT(N'chart window ', CONVERT(CHAR(10), @WindowFrom, 23), N'..', CONVERT(CHAR(10), @WindowTo, 23));

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'TCEnergy.arm.ChartDay.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_ChartDay: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Preconditions ------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.ChartDay_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ChartDay: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    -- The stage PK makes GasDay unique per token, so "count = days AND all inside" means
    -- exactly one row per day of the window.
    IF (@Staged <> @Days
        OR EXISTS (
            SELECT 1
                FROM arm.ChartDay_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND (s.GasDay < @WindowFrom OR s.GasDay > @WindowTo)
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_ChartDay: the staged rows are not exactly one per day of the window (', @Staged, N' staged, ',
                              @Days, N' day(s); ', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Horizon guard -----------------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.ChartDay AS t
        WHERE t.GasDay >= @WindowFrom
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.ChartDay AS t
        WHERE t.GasDay > @WindowTo
          AND t.IsDeleted = 0;

    IF (@ShrinkExempt = 0
        AND CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live)
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.ChartDay', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_ChartDay: HORIZON GUARD (', @Scope, N'): ', @Del,
                              N' live gas day(s) after the window end would be tombstoned (S=', @Live, N', max ', @MaxDeleteFraction,
                              N' x S). The vendor shortened its forward window. Nothing changed; stage token ', @LoadToken,
                              N' kept for diagnosis. Allow it with ChartAllowHorizonShrink for one release (TC10).');
            THROW 51603, @Msg, 1;
        END

    -- 3a. Tombstone gas days after the window end -----------------------------------------------
    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.ChartDay AS t
        WHERE t.GasDay > @WindowTo
          AND t.IsDeleted = 0;

    SET @Tombstoned = @@ROWCOUNT;

    -- 3b. Update changed rows; revive tombstoned days that came back ----------------------------
    UPDATE t
        SET t.UsjrActualFlow = s.UsjrActualFlow,
            t.UsjrBaseCapability = s.UsjrBaseCapability,
            t.UsjrOutageCapability = s.UsjrOutageCapability,
            t.UsjrImpact = s.UsjrImpact,
            t.UsjrOutageDescription = s.UsjrOutageDescription,
            t.UsjrAssumedHeatValue = s.UsjrAssumedHeatValue,
            t.AbBcFtD = s.AbBcFtD,
            t.AbBcActualFlow = s.AbBcActualFlow,
            t.AbBcBaseCapability = s.AbBcBaseCapability,
            t.AbBcOutageCapability = s.AbBcOutageCapability,
            t.AbBcImpact = s.AbBcImpact,
            t.AbBcOutageDescription = s.AbBcOutageDescription,
            t.AbBcAssumedHeatValue = s.AbBcAssumedHeatValue,
            t.EgatFtD = s.EgatFtD,
            t.EgatActualFlow = s.EgatActualFlow,
            t.EgatBaseCapability = s.EgatBaseCapability,
            t.EgatOutageCapability = s.EgatOutageCapability,
            t.EgatImpact = s.EgatImpact,
            t.EgatOutageDescription = s.EgatOutageDescription,
            t.EgatAssumedHeatValue = s.EgatAssumedHeatValue,
            t.OsdaActualFlow = s.OsdaActualFlow,
            t.OsdaBaseCapability = s.OsdaBaseCapability,
            t.OsdaOutageCapability = s.OsdaOutageCapability,
            t.OsdaImpact = s.OsdaImpact,
            t.OsdaOutageDescription = s.OsdaOutageDescription,
            t.OsdaAssumedHeatValue = s.OsdaAssumedHeatValue,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.ChartDay AS t
            JOIN arm.ChartDay_Stage AS s
                ON s.GasDay = t.GasDay
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.UsjrActualFlow, s.UsjrBaseCapability, s.UsjrOutageCapability, s.UsjrImpact,
                           s.UsjrOutageDescription COLLATE Latin1_General_BIN2, s.UsjrAssumedHeatValue,
                           s.AbBcFtD, s.AbBcActualFlow, s.AbBcBaseCapability, s.AbBcOutageCapability, s.AbBcImpact,
                           s.AbBcOutageDescription COLLATE Latin1_General_BIN2, s.AbBcAssumedHeatValue,
                           s.EgatFtD, s.EgatActualFlow, s.EgatBaseCapability, s.EgatOutageCapability, s.EgatImpact,
                           s.EgatOutageDescription COLLATE Latin1_General_BIN2, s.EgatAssumedHeatValue,
                           s.OsdaActualFlow, s.OsdaBaseCapability, s.OsdaOutageCapability, s.OsdaImpact,
                           s.OsdaOutageDescription COLLATE Latin1_General_BIN2, s.OsdaAssumedHeatValue
                    EXCEPT
                    SELECT t.UsjrActualFlow, t.UsjrBaseCapability, t.UsjrOutageCapability, t.UsjrImpact,
                           t.UsjrOutageDescription, t.UsjrAssumedHeatValue,
                           t.AbBcFtD, t.AbBcActualFlow, t.AbBcBaseCapability, t.AbBcOutageCapability, t.AbBcImpact,
                           t.AbBcOutageDescription, t.AbBcAssumedHeatValue,
                           t.EgatFtD, t.EgatActualFlow, t.EgatBaseCapability, t.EgatOutageCapability, t.EgatImpact,
                           t.EgatOutageDescription, t.EgatAssumedHeatValue,
                           t.OsdaActualFlow, t.OsdaBaseCapability, t.OsdaOutageCapability, t.OsdaImpact,
                           t.OsdaOutageDescription, t.OsdaAssumedHeatValue
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 3c. Insert new days ------------------------------------------------------------------------
    INSERT INTO arm.ChartDay
    (
        GasDay,
        UsjrActualFlow, UsjrBaseCapability, UsjrOutageCapability, UsjrImpact, UsjrOutageDescription, UsjrAssumedHeatValue,
        AbBcFtD, AbBcActualFlow, AbBcBaseCapability, AbBcOutageCapability, AbBcImpact, AbBcOutageDescription, AbBcAssumedHeatValue,
        EgatFtD, EgatActualFlow, EgatBaseCapability, EgatOutageCapability, EgatImpact, EgatOutageDescription, EgatAssumedHeatValue,
        OsdaActualFlow, OsdaBaseCapability, OsdaOutageCapability, OsdaImpact, OsdaOutageDescription, OsdaAssumedHeatValue,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.GasDay,
               s.UsjrActualFlow, s.UsjrBaseCapability, s.UsjrOutageCapability, s.UsjrImpact, s.UsjrOutageDescription, s.UsjrAssumedHeatValue,
               s.AbBcFtD, s.AbBcActualFlow, s.AbBcBaseCapability, s.AbBcOutageCapability, s.AbBcImpact, s.AbBcOutageDescription, s.AbBcAssumedHeatValue,
               s.EgatFtD, s.EgatActualFlow, s.EgatBaseCapability, s.EgatOutageCapability, s.EgatImpact, s.EgatOutageDescription, s.EgatAssumedHeatValue,
               s.OsdaActualFlow, s.OsdaBaseCapability, s.OsdaOutageCapability, s.OsdaImpact, s.OsdaOutageDescription, s.OsdaAssumedHeatValue,
               0, @Now, @Now
            FROM arm.ChartDay_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.ChartDay AS t
                        WHERE t.GasDay = s.GasDay
                  );

    SET @Inserted = @@ROWCOUNT;

    -- 4. Finish ------------------------------------------------------------------------------
    DELETE FROM arm.ChartDay_Stage
        WHERE LoadToken = @LoadToken;

    -- Stamped after the lock: applies are serialised, so LoadedAtUtc is unique.
    INSERT INTO arm.ChartFileLoad (LoadedAtUtc, WindowFrom, WindowTo, FileRows, Inserted, Updated, Tombstoned, RunId, LoadToken)
        VALUES (SYSUTCDATETIME(), @WindowFrom, @WindowTo, @Staged, @Inserted, @Updated, @Tombstoned, @RunId, @LoadToken);

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_ChartDayStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.ChartDay_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- R4: Mako-shaped views. Every arm->Mako rule (unit factors, label maps, the #23 derivation,
-- "latest DOP version") lives once, here. Mako.DLP.merge_tcenergy[_gpmmcf] and
-- arm.usp_CompareArmToMako (004) both read them, so the shadow tests exactly what the merge
-- writes. The merges find touched days on the base tables' IX_*_ModifiedAtUtc first, then
-- read a view for those days only (a key seek), never a scan.
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- #16 vendor.TC_Energy_Gas_Day_Summary (design §9.3). One row per (gas day, block, field)
-- whose block value exists: 53 a day, not 69 - a NULL block value produces no row (L16-2).
-- Value: volumes CAST(x AS FLOAT) * 35.3147 (Mcf, the legacy factor, TC2); TJ and % unscaled.
-- Not mapped: linepackChange, unknown fields, the difference blocks (TC7). Published signs.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER VIEW arm.vw_Mako_GasDaySummary
AS
SELECT v.GasDay AS ReportDate,
       b.GroupName AS [Group],
       f.MakoCategory AS Category,
       CASE
           WHEN f.IsVolume = 1 THEN CAST(b.X AS FLOAT) * CAST(35.3147 AS FLOAT)
           ELSE CAST(b.X AS FLOAT)
       END AS Value,
       d.IsLegacySignConvention
    FROM arm.GdsrValue AS v
        JOIN arm.GdsrDay AS d
            ON d.GasDay = v.GasDay
        JOIN arm.GdsrField AS f
            ON f.Field = v.Field
        CROSS APPLY (
            VALUES (CAST('Volume' AS VARCHAR(150)), v.Volume),
                   (CAST('Eight' AS VARCHAR(150)), v.Eight),
                   (CAST('Prorated' AS VARCHAR(150)), v.Prorated)
        ) AS b (GroupName, X)
    WHERE v.IsDeleted = 0
      AND f.MakoCategory IS NOT NULL
      AND b.X IS NOT NULL;
GO

-- -------------------------------------------------------------------------------------
-- #23 canada.NGTL_GP_MMCF, DERIVED FROM THE JSON (T1, design §9.4, §13a item 3).
--   ReportDate      = gas day + 1: the as-of date, the legacy meaning (L23-1)
--   VolumeSummary   = arm.GdsrField.GpMmcfLabel (the 21 legacy labels only, TC7), from
--                     GpMmcfFromGasDay (Willow Valley: gas day 2024-07-01)
--   ExtrapolatedVOL = f(Volume), ProratedNOM = f(Prorated), [800NOM] = f(Eight); NULL when the
--                     block value is NULL (the 7 single-value labels, L23-3)
--   f(x), ENTIRELY IN DECIMAL, cast to FLOAT only at the end (no FLOAT step can move a .5):
--     sign  gas days < 2021-11-15 only: x * (Json factor * Html factor) when both are known,
--           else x (§3.3) - today that negates storageReceipts only
--     MMcf  ROUND(x * 35.30096 / 1000, 0)  - 35.30096 is the factor the HTML uses; 35.301 in
--           its footnote is that value rounded and misses 535 cells
--     TJ    ROUND(x, 1)                    - SD / OBA (0 misses on 3,676 cells, 47 halves)
--     SQL ROUND on DECIMAL is half away from zero. DECIMAL(19,6) x DECIMAL(9,5) = (29,11);
--     / DECIMAL(4,0) = (34,16): exact, the true quotient has at most 14 decimals.
--   IsLegacySignConvention = arm.GdsrDay's flag. GasDay is exposed for the merge's key seek.
--
-- ⚠ TC13 (decided by the owner 2026-12-17) - the ONLY place a per-date override acts:
--   the NOT EXISTS on arm.GpMmcfLegacyKeepAsOf below. That table ships EMPTY, which is TC13 as
--   decided (the JSON final replaces the legacy HTML values on the version-difference days).
--   Inserting an as-of date there freezes Mako's legacy row for it (see 001).
-- -------------------------------------------------------------------------------------
CREATE OR ALTER VIEW arm.vw_Mako_NgtlGpMmcf
AS
SELECT DATEADD(DAY, 1, v.GasDay) AS ReportDate,
       f.GpMmcfLabel AS VolumeSummary,
       CAST(CASE
                WHEN f.GpMmcfScale = 1 THEN ROUND(x.Prorated, 1)
                ELSE ROUND(x.Prorated * CAST(35.30096 AS DECIMAL(9,5)) / CAST(1000 AS DECIMAL(4,0)), 0)
            END AS FLOAT) AS ProratedNOM,
       CAST(CASE
                WHEN f.GpMmcfScale = 1 THEN ROUND(x.Volume, 1)
                ELSE ROUND(x.Volume * CAST(35.30096 AS DECIMAL(9,5)) / CAST(1000 AS DECIMAL(4,0)), 0)
            END AS FLOAT) AS ExtrapolatedVOL,
       CAST(CASE
                WHEN f.GpMmcfScale = 1 THEN ROUND(x.Eight, 1)
                ELSE ROUND(x.Eight * CAST(35.30096 AS DECIMAL(9,5)) / CAST(1000 AS DECIMAL(4,0)), 0)
            END AS FLOAT) AS [800NOM],
       d.IsLegacySignConvention,
       v.GasDay
    FROM arm.GdsrValue AS v
        JOIN arm.GdsrDay AS d
            ON d.GasDay = v.GasDay
        JOIN arm.GdsrField AS f
            ON f.Field = v.Field
        LEFT JOIN arm.GdsrFieldSign AS sj
            ON  sj.Source = 'Json'
            AND sj.Field = v.Field
        LEFT JOIN arm.GdsrFieldSign AS sh
            ON  sh.Source = 'Html'
            AND sh.Field = v.Field
        CROSS APPLY (
            -- Json -> Html sign conversion for the old era (§3.3); 1 when a factor is unknown.
            SELECT CASE
                       WHEN d.IsLegacySignConvention = 1
                        AND sj.LegacySignFactor IS NOT NULL
                        AND sh.LegacySignFactor IS NOT NULL
                        AND sj.LegacySignFactor * sh.LegacySignFactor = -1 THEN 1
                       ELSE 0
                   END AS Negate
        ) AS sg
        CROSS APPLY (
            SELECT CASE WHEN sg.Negate = 1 THEN -v.Volume ELSE v.Volume END AS Volume,
                   CASE WHEN sg.Negate = 1 THEN -v.Prorated ELSE v.Prorated END AS Prorated,
                   CASE WHEN sg.Negate = 1 THEN -v.Eight ELSE v.Eight END AS Eight
        ) AS x
    WHERE v.IsDeleted = 0
      AND f.GpMmcfLabel IS NOT NULL
      AND (f.GpMmcfFromGasDay IS NULL OR v.GasDay >= f.GpMmcfFromGasDay)
      -- TC13 switch: see the comment above. EMPTY table = the proposed default.
      AND NOT EXISTS (
            SELECT 1
                FROM arm.GpMmcfLegacyKeepAsOf AS k
                WHERE k.ReportDate = DATEADD(DAY, 1, v.GasDay)
          );
GO

-- -------------------------------------------------------------------------------------
-- #24 canada.TC_Energy_NGTL_E6M3 (design §9.5): the LATEST version of each scheduled date -
-- the JSON-seen version with the greatest LastPublishedAt if the date has any, else the
-- history-only version with the greatest HistoryOrdinal.
--   24 numeric columns  CAST(Value AS FLOAT); NULL when unrestricted or not numeric (L24-1/2)
--   12 text columns     CanonicalText of the CGD / NGD cells ('' = blank = unrestricted, TC3)
--   PublishedAt         LastPublishedAt (NULL for a history-only version)
-- Mako's Neda* columns hold the vendor key `neda`, displayed by the vendor as OSDA (L24-4).
-- -------------------------------------------------------------------------------------
CREATE OR ALTER VIEW arm.vw_Mako_NgtlE6M3
AS
WITH Latest AS (
    SELECT r.ScheduledDate, r.ContentHash, r.LastPublishedAt
        FROM (
            SELECT v.ScheduledDate, v.ContentHash, v.LastPublishedAt,
                   ROW_NUMBER() OVER (PARTITION BY v.ScheduledDate
                                      ORDER BY v.SeenInJson DESC, v.LastPublishedAt DESC, v.HistoryOrdinal DESC, v.ContentHash) AS rn
                FROM arm.DopVersion AS v
                WHERE v.IsDeleted = 0
        ) AS r
        WHERE r.rn = 1
)
SELECT l.ScheduledDate,
       MAX(CASE WHEN c.Area = 'egat' AND c.Metric = 'CGD' THEN n.Num END) AS EgatCGD,
       MAX(CASE WHEN c.Area = 'egat' AND c.Metric = 'CGDFT' THEN n.Num END) AS EgatCGDFT,
       MAX(CASE WHEN c.Area = 'egat' AND c.Metric = 'CGDIT' THEN n.Num END) AS EgatCGDIT,
       MAX(CASE WHEN c.Area = 'egat' AND c.Metric = 'NGD' THEN n.Num END) AS EgatNGD,
       MAX(CASE WHEN c.Area = 'foothillsSk' AND c.Metric = 'CGD' THEN n.Num END) AS FoothillsSkCGD,
       MAX(CASE WHEN c.Area = 'foothillsSk' AND c.Metric = 'CGDFT' THEN n.Num END) AS FoothillsSkCGDFT,
       MAX(CASE WHEN c.Area = 'foothillsSk' AND c.Metric = 'CGDIT' THEN n.Num END) AS FoothillsSkCGDIT,
       MAX(CASE WHEN c.Area = 'foothillsSk' AND c.Metric = 'NGD' THEN n.Num END) AS FoothillsSkNGD,
       MAX(CASE WHEN c.Area = 'wgat' AND c.Metric = 'CGD' THEN n.Num END) AS WgatCGD,
       MAX(CASE WHEN c.Area = 'wgat' AND c.Metric = 'CGDFT' THEN n.Num END) AS WgatCGDFT,
       MAX(CASE WHEN c.Area = 'wgat' AND c.Metric = 'CGDIT' THEN n.Num END) AS WgatCGDIT,
       MAX(CASE WHEN c.Area = 'wgat' AND c.Metric = 'NGD' THEN n.Num END) AS WgatNGD,
       MAX(CASE WHEN c.Area = 'foothillsBc' AND c.Metric = 'CGD' THEN n.Num END) AS FoothillsBcCGD,
       MAX(CASE WHEN c.Area = 'foothillsBc' AND c.Metric = 'CGDFT' THEN n.Num END) AS FoothillsBcCGDFT,
       MAX(CASE WHEN c.Area = 'foothillsBc' AND c.Metric = 'CGDIT' THEN n.Num END) AS FoothillsBcCGDIT,
       MAX(CASE WHEN c.Area = 'foothillsBc' AND c.Metric = 'NGD' THEN n.Num END) AS FoothillsBcNGD,
       MAX(CASE WHEN c.Area = 'neda' AND c.Metric = 'CGD' THEN n.Num END) AS NedaCGD,
       MAX(CASE WHEN c.Area = 'neda' AND c.Metric = 'CGDFT' THEN n.Num END) AS NedaCGDFT,
       MAX(CASE WHEN c.Area = 'neda' AND c.Metric = 'CGDIT' THEN n.Num END) AS NedaCGDIT,
       MAX(CASE WHEN c.Area = 'neda' AND c.Metric = 'NGD' THEN n.Num END) AS NedaNGD,
       MAX(CASE WHEN c.Area = 'usjr' AND c.Metric = 'CGD' THEN n.Num END) AS UsjrCGD,
       MAX(CASE WHEN c.Area = 'usjr' AND c.Metric = 'CGDFT' THEN n.Num END) AS UsjrCGDFT,
       MAX(CASE WHEN c.Area = 'usjr' AND c.Metric = 'CGDIT' THEN n.Num END) AS UsjrCGDIT,
       MAX(CASE WHEN c.Area = 'usjr' AND c.Metric = 'NGD' THEN n.Num END) AS UsjrNGD,
       MAX(CASE WHEN c.Area = 'egat' AND c.Metric = 'CGD' THEN c.CanonicalText END) AS EgatCGDText,
       MAX(CASE WHEN c.Area = 'egat' AND c.Metric = 'NGD' THEN c.CanonicalText END) AS EgatNGDText,
       MAX(CASE WHEN c.Area = 'foothillsSk' AND c.Metric = 'CGD' THEN c.CanonicalText END) AS FoothillsSkCGDText,
       MAX(CASE WHEN c.Area = 'foothillsSk' AND c.Metric = 'NGD' THEN c.CanonicalText END) AS FoothillsSkNGDText,
       MAX(CASE WHEN c.Area = 'wgat' AND c.Metric = 'CGD' THEN c.CanonicalText END) AS WgatCGDText,
       MAX(CASE WHEN c.Area = 'wgat' AND c.Metric = 'NGD' THEN c.CanonicalText END) AS WgatNGDText,
       MAX(CASE WHEN c.Area = 'foothillsBc' AND c.Metric = 'CGD' THEN c.CanonicalText END) AS FoothillsBcCGDText,
       MAX(CASE WHEN c.Area = 'foothillsBc' AND c.Metric = 'NGD' THEN c.CanonicalText END) AS FoothillsBcNGDText,
       MAX(CASE WHEN c.Area = 'neda' AND c.Metric = 'CGD' THEN c.CanonicalText END) AS NedaCGDText,
       MAX(CASE WHEN c.Area = 'neda' AND c.Metric = 'NGD' THEN c.CanonicalText END) AS NedaNGDText,
       MAX(CASE WHEN c.Area = 'usjr' AND c.Metric = 'CGD' THEN c.CanonicalText END) AS UsjrCGDText,
       MAX(CASE WHEN c.Area = 'usjr' AND c.Metric = 'NGD' THEN c.CanonicalText END) AS UsjrNGDText,
       l.LastPublishedAt AS PublishedAt
    FROM Latest AS l
        JOIN arm.DopValue AS c
            ON  c.ScheduledDate = l.ScheduledDate
            AND c.ContentHash = l.ContentHash
        CROSS APPLY (
            SELECT CASE
                       WHEN c.IsUnrestricted = 1 THEN NULL
                       ELSE CAST(c.Value AS FLOAT)
                   END AS Num
        ) AS n
    WHERE c.IsDeleted = 0
    GROUP BY l.ScheduledDate, l.LastPublishedAt;
GO

-- -------------------------------------------------------------------------------------
-- #25 canada.TC_Energy_NGTL_Outages (design §9.5). Mako column names as verified (§13a item 1).
--   16 volume columns  CAST(x AS FLOAT) / 28.316846592: MMcf/d, the legacy factor (TC2)
--   ABBCFTD, EGATFTD   CAST(x AS FLOAT): TJ/d, UNCONVERTED (L25-1; H3 corrects history)
--   4 heat values      CAST(x AS FLOAT): GJ/10^3m^3, UNCONVERTED (L25-1)
--   4 descriptions     as published
--   IsDeleted          an arm tombstone (horizon shrink only) -> the merge DELETEs the row
-- -------------------------------------------------------------------------------------
CREATE OR ALTER VIEW arm.vw_Mako_NgtlOutages
AS
SELECT c.GasDay,
       CAST(c.UsjrActualFlow AS FLOAT) / CAST(28.316846592 AS FLOAT) AS USJRActualFlow,
       CAST(c.UsjrBaseCapability AS FLOAT) / CAST(28.316846592 AS FLOAT) AS USJRBaseCapability,
       CAST(c.UsjrOutageCapability AS FLOAT) / CAST(28.316846592 AS FLOAT) AS USJROutageCapability,
       CAST(c.UsjrImpact AS FLOAT) / CAST(28.316846592 AS FLOAT) AS USJRImpact,
       c.UsjrOutageDescription AS USJROutageDescription,
       CAST(c.UsjrAssumedHeatValue AS FLOAT) AS USJRAssumedHeatValue,
       CAST(c.AbBcFtD AS FLOAT) AS ABBCFTD,
       CAST(c.AbBcActualFlow AS FLOAT) / CAST(28.316846592 AS FLOAT) AS ABBCActualFlow,
       CAST(c.AbBcBaseCapability AS FLOAT) / CAST(28.316846592 AS FLOAT) AS ABBCBaseCapability,
       CAST(c.AbBcOutageCapability AS FLOAT) / CAST(28.316846592 AS FLOAT) AS ABBCOutageCapability,
       CAST(c.AbBcImpact AS FLOAT) / CAST(28.316846592 AS FLOAT) AS ABBCImpact,
       c.AbBcOutageDescription AS ABBCOutageDescription,
       CAST(c.AbBcAssumedHeatValue AS FLOAT) AS ABBCAssumedHeatValue,
       CAST(c.EgatFtD AS FLOAT) AS EGATFTD,
       CAST(c.EgatActualFlow AS FLOAT) / CAST(28.316846592 AS FLOAT) AS EGATActualFlow,
       CAST(c.EgatBaseCapability AS FLOAT) / CAST(28.316846592 AS FLOAT) AS EGATBaseCapability,
       CAST(c.EgatOutageCapability AS FLOAT) / CAST(28.316846592 AS FLOAT) AS EGATOutageCapability,
       CAST(c.EgatImpact AS FLOAT) / CAST(28.316846592 AS FLOAT) AS EGATImpact,
       c.EgatOutageDescription AS EGATOutageDescription,
       CAST(c.EgatAssumedHeatValue AS FLOAT) AS EGATAssumedHeatValue,
       CAST(c.OsdaActualFlow AS FLOAT) / CAST(28.316846592 AS FLOAT) AS OSDAActualFlow,
       CAST(c.OsdaBaseCapability AS FLOAT) / CAST(28.316846592 AS FLOAT) AS OSDABaseCapability,
       CAST(c.OsdaOutageCapability AS FLOAT) / CAST(28.316846592 AS FLOAT) AS OSDAOutageCapability,
       CAST(c.OsdaImpact AS FLOAT) / CAST(28.316846592 AS FLOAT) AS OSDAImpact,
       c.OsdaOutageDescription AS OSDAOutageDescription,
       CAST(c.OsdaAssumedHeatValue AS FLOAT) AS OSDAAssumedHeatValue,
       c.IsDeleted
    FROM arm.ChartDay AS c;
GO

-- =====================================================================================
-- arm.usp_ValidateLoad - bounded post-run checks (design §8.5). OBSERVATIONAL: it never fails
-- a run. Every check reads a bounded window (the Criterion rule: one unbounded check times
-- out and takes every other finding with it). Windows default from Central "today"; the
-- loader passes them from the work-unit provider's helper so both agree. Command timeout
-- 120 s.
--   1. GDSR: every gas day in [today-9, today-2] has its arm.GdsrDay row and every required
--      field live.
--   2. DOP: newest ScheduledDate >= today-1 after 12:00 Central (WARN: the vendor skips days);
--      for the last 7 dates the history file covers, the JSON-latest version is the file's
--      last ordinal (WARN on a mismatch); JSON-seen versions / dates missing from the file in
--      the last 30 days are INFO only (the file is known to skip dates, §13a item 10).
--   3. Chart: the last arm.ChartFileLoad is <= 26 h old; its window is live and contiguous;
--      actual flow is present (all four areas) for every day in [today-45, today-3].
--   4. Stage tokens older than StaleStageHours; guard trips (arm.StageHold) in that window.
--   5. DOP percent fields with unparsed text in the last 30 days (WARN).
-- Returns (Severity, Check, Detail).
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateLoad
    @Today                  DATE = NULL,   -- Central date of the run start; NULL = now
    @GdsrFrom               DATE = NULL,   -- NULL = today - 9
    @GdsrTo                 DATE = NULL,   -- NULL = today - 2
    @DopDeadlineHourCentral INT  = 12,
    @DopDeadlinePassed      BIT  = NULL,   -- NULL = derived from the Central clock
    @DopHistoryCheckDates   INT  = 7,
    @DopInfoDays            INT  = 30,
    @ChartMaxAgeHours       INT  = 26,
    @ChartActualFromDays    INT  = 45,
    @ChartActualToDays      INT  = 3,
    @PercentTextDays        INT  = 30,
    @StaleStageHours        INT  = 24,
    @MaxExamples            INT  = 10
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @NowCentral DATETIMEOFFSET(3) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time';

    IF (@Today IS NULL)
        BEGIN
            SET @Today = CAST(@NowCentral AS DATE);
        END

    IF (@GdsrFrom IS NULL)
        BEGIN
            SET @GdsrFrom = DATEADD(DAY, -9, @Today);
        END

    IF (@GdsrTo IS NULL)
        BEGIN
            SET @GdsrTo = DATEADD(DAY, -2, @Today);
        END

    IF (@DopDeadlineHourCentral IS NULL OR @DopDeadlineHourCentral NOT BETWEEN 0 AND 23)
        BEGIN
            SET @DopDeadlineHourCentral = 12;
        END

    IF (@DopDeadlinePassed IS NULL)
        BEGIN
            SET @DopDeadlinePassed = CASE
                                         WHEN @Today < CAST(@NowCentral AS DATE) THEN 1
                                         WHEN DATEPART(HOUR, @NowCentral) >= @DopDeadlineHourCentral THEN 1
                                         ELSE 0
                                     END;
        END

    IF (@DopHistoryCheckDates IS NULL OR @DopHistoryCheckDates NOT BETWEEN 1 AND 60)
        BEGIN
            SET @DopHistoryCheckDates = 7;
        END

    IF (@DopInfoDays IS NULL OR @DopInfoDays NOT BETWEEN 1 AND 400)
        BEGIN
            SET @DopInfoDays = 30;
        END

    IF (@ChartMaxAgeHours IS NULL OR @ChartMaxAgeHours < 1)
        BEGIN
            SET @ChartMaxAgeHours = 26;
        END

    IF (@ChartActualFromDays IS NULL OR @ChartActualFromDays NOT BETWEEN 1 AND 400)
        BEGIN
            SET @ChartActualFromDays = 45;
        END

    IF (@ChartActualToDays IS NULL OR @ChartActualToDays NOT BETWEEN 0 AND @ChartActualFromDays)
        BEGIN
            SET @ChartActualToDays = 3;
        END

    IF (@PercentTextDays IS NULL OR @PercentTextDays NOT BETWEEN 1 AND 400)
        BEGIN
            SET @PercentTextDays = 30;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    IF (@MaxExamples IS NULL OR @MaxExamples < 1)
        BEGIN
            SET @MaxExamples = 10;
        END

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    DECLARE @Tally TABLE (n INT NOT NULL PRIMARY KEY);

    INSERT INTO @Tally (n)
        SELECT a.n + 10 * b.n + 100 * c.n
            FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS a (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS b (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS c (n);

    DECLARE @Bad TABLE (D DATE NOT NULL PRIMARY KEY, N INT NOT NULL);

    DECLARE @Count       INT,
            @Required    INT,
            @Examples    NVARCHAR(400),
            @NewestDop   DATE,
            @LoadedAt    DATETIME2(3),
            @WinFrom     DATE,
            @WinTo       DATE,
            @WinLive     INT,
            @StaleBefore DATETIME2(3) = DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME());

    -- ---- 1. GDSR ------------------------------------------------------------------------------
    SELECT @Required = COUNT(*)
        FROM arm.GdsrField
        WHERE IsRequired = 1;

    INSERT INTO @Bad (D, N)
        SELECT DATEADD(DAY, t.n, @GdsrFrom), ISNULL(c.Fields, 0)
            FROM @Tally AS t
                LEFT JOIN (
                    SELECT v.GasDay, COUNT(*) AS Fields
                        FROM arm.GdsrValue AS v
                            JOIN arm.GdsrField AS f
                                ON  f.Field = v.Field
                                AND f.IsRequired = 1
                        WHERE v.GasDay BETWEEN @GdsrFrom AND @GdsrTo
                          AND v.IsDeleted = 0
                        GROUP BY v.GasDay
                ) AS c
                    ON c.GasDay = DATEADD(DAY, t.n, @GdsrFrom)
            WHERE DATEADD(DAY, t.n, @GdsrFrom) <= @GdsrTo
              AND (   ISNULL(c.Fields, 0) < @Required
                   OR NOT EXISTS (
                        SELECT 1
                            FROM arm.GdsrDay AS d
                            WHERE d.GasDay = DATEADD(DAY, t.n, @GdsrFrom)
                      ));

    SELECT @Count = COUNT(*)
        FROM @Bad;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONCAT(CONVERT(NVARCHAR(10), x.D, 23), N'=', x.N), N', ') WITHIN GROUP (ORDER BY x.D)
                FROM (
                    SELECT TOP (@MaxExamples) b.D, b.N
                        FROM @Bad AS b
                        ORDER BY b.D DESC
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'GdsrDayIncomplete',
                        LEFT(CONCAT(@Count, N' gas day(s) in ', CONVERT(CHAR(10), @GdsrFrom, 23), N'..', CONVERT(CHAR(10), @GdsrTo, 23),
                                    N' lack the day header or some of the ', @Required, N' required fields (day=live required fields): ', @Examples), 400));
        END

    DELETE FROM @Bad;

    -- ---- 2. DOP -------------------------------------------------------------------------------
    SELECT @NewestDop = MAX(v.ScheduledDate)
        FROM arm.DopVersion AS v
        WHERE v.ScheduledDate >= DATEADD(DAY, -@DopInfoDays, @Today)
          AND v.IsDeleted = 0;

    IF (@DopDeadlinePassed = 1
        AND (@NewestDop IS NULL OR @NewestDop < DATEADD(DAY, -1, @Today)))
        BEGIN
            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'DopStale',
                        CONCAT(N'The newest DOP scheduledDate is ', ISNULL(CONVERT(NVARCHAR(10), @NewestDop, 23), N'(none in the window)'),
                               N', older than ', CONVERT(CHAR(10), DATEADD(DAY, -1, @Today), 23), N' after ', @DopDeadlineHourCentral,
                               N':00 CT. The vendor sometimes skips a day.'));
        END

    -- The last N dates the history file covers: is the JSON-latest version the file's last row?
    DECLARE @HistDates TABLE (ScheduledDate DATE NOT NULL PRIMARY KEY);

    INSERT INTO @HistDates (ScheduledDate)
        SELECT TOP (@DopHistoryCheckDates) v.ScheduledDate
            FROM arm.DopVersion AS v
            WHERE v.SeenInHistory = 1
              AND v.IsDeleted = 0
              AND v.ScheduledDate >= DATEADD(DAY, -@DopInfoDays, @Today)
            GROUP BY v.ScheduledDate
            ORDER BY v.ScheduledDate DESC;

    SET @Examples = NULL;

    SELECT @Count = COUNT(*),
           @Examples = STRING_AGG(CONVERT(NVARCHAR(10), h.ScheduledDate, 23), N', ') WITHIN GROUP (ORDER BY h.ScheduledDate)
        FROM @HistDates AS h
            CROSS APPLY (
                SELECT TOP (1) v.ContentHash
                    FROM arm.DopVersion AS v
                    WHERE v.ScheduledDate = h.ScheduledDate
                      AND v.SeenInJson = 1
                      AND v.IsDeleted = 0
                    ORDER BY v.LastPublishedAt DESC
            ) AS j
            CROSS APPLY (
                SELECT TOP (1) v.ContentHash
                    FROM arm.DopVersion AS v
                    WHERE v.ScheduledDate = h.ScheduledDate
                      AND v.SeenInHistory = 1
                      AND v.IsDeleted = 0
                    ORDER BY v.HistoryOrdinal DESC
            ) AS f
        WHERE j.ContentHash <> f.ContentHash;

    IF (@Count > 0)
        BEGIN
            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'DopLatestMismatch',
                        LEFT(CONCAT(@Count, N' of the last ', @DopHistoryCheckDates, N' history-file date(s) have a JSON-latest version that is not the file''s last row: ',
                                    @Examples), 400));
        END

    -- INFO only (§13 item 10c): what the polling saw that the file does not record.
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'DopNotInHistoryFile',
               CONCAT(SUM(CASE WHEN x.SeenInHistory = 0 THEN 1 ELSE 0 END), N' JSON-seen version(s) on ',
                      COUNT(DISTINCT CASE WHEN x.SeenInHistory = 0 THEN x.ScheduledDate END), N' date(s) up to ',
                      CONVERT(CHAR(10), MAX(x.FileMax), 23), N' are not in the vendor history file; ',
                      COUNT(DISTINCT CASE WHEN x.DateInFile = 0 THEN x.ScheduledDate END), N' of those dates are absent from the file entirely (last ',
                      @DopInfoDays, N' days).')
            FROM (
                SELECT v.ScheduledDate, v.SeenInHistory, m.FileMax,
                       CASE
                           WHEN EXISTS (
                                    SELECT 1
                                        FROM arm.DopVersion AS h
                                        WHERE h.ScheduledDate = v.ScheduledDate
                                          AND h.SeenInHistory = 1
                                ) THEN 1
                           ELSE 0
                       END AS DateInFile
                    FROM arm.DopVersion AS v
                        CROSS JOIN (
                            SELECT MAX(h.ScheduledDate) AS FileMax
                                FROM arm.DopVersion AS h
                                WHERE h.SeenInHistory = 1
                                  AND h.ScheduledDate >= DATEADD(DAY, -@DopInfoDays, @Today)
                        ) AS m
                    WHERE v.SeenInJson = 1
                      AND v.IsDeleted = 0
                      AND v.ScheduledDate >= DATEADD(DAY, -@DopInfoDays, @Today)
                      AND v.ScheduledDate <= m.FileMax
            ) AS x
            HAVING SUM(CASE WHEN x.SeenInHistory = 0 THEN 1 ELSE 0 END) > 0;

    -- ---- 3. Chart -----------------------------------------------------------------------------
    SELECT TOP (1) @LoadedAt = l.LoadedAtUtc,
                   @WinFrom = l.WindowFrom,
                   @WinTo = l.WindowTo
        FROM arm.ChartFileLoad AS l
        ORDER BY l.LoadedAtUtc DESC;

    IF (@LoadedAt IS NULL OR @LoadedAt < DATEADD(HOUR, -@ChartMaxAgeHours, SYSUTCDATETIME()))
        BEGIN
            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'ChartStale',
                        CONCAT(N'The last chart apply was ', ISNULL(CONVERT(NVARCHAR(19), @LoadedAt, 120) + N' UTC', N'never'),
                               N' (limit ', @ChartMaxAgeHours, N' h).'));
        END

    IF (@LoadedAt IS NOT NULL)
        BEGIN
            SELECT @WinLive = COUNT(*)
                FROM arm.ChartDay AS c
                WHERE c.GasDay BETWEEN @WinFrom AND @WinTo
                  AND c.IsDeleted = 0;

            IF (@WinLive <> DATEDIFF(DAY, @WinFrom, @WinTo) + 1)
                BEGIN
                    INSERT INTO @Findings (Severity, Check_, Detail)
                        VALUES ('WARN', 'ChartWindowGap',
                                CONCAT(N'The last chart window ', CONVERT(CHAR(10), @WinFrom, 23), N'..', CONVERT(CHAR(10), @WinTo, 23),
                                       N' holds ', @WinLive, N' live day(s) of ', DATEDIFF(DAY, @WinFrom, @WinTo) + 1, N'.'));
                END
        END

    INSERT INTO @Bad (D, N)
        SELECT DATEADD(DAY, -@ChartActualFromDays + t.n, @Today), 0
            FROM @Tally AS t
            WHERE DATEADD(DAY, -@ChartActualFromDays + t.n, @Today) <= DATEADD(DAY, -@ChartActualToDays, @Today)
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.ChartDay AS c
                        WHERE c.GasDay = DATEADD(DAY, -@ChartActualFromDays + t.n, @Today)
                          AND c.IsDeleted = 0
                          AND c.UsjrActualFlow IS NOT NULL
                          AND c.AbBcActualFlow IS NOT NULL
                          AND c.EgatActualFlow IS NOT NULL
                          AND c.OsdaActualFlow IS NOT NULL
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
                VALUES ('WARN', 'ChartActualFlowMissing',
                        LEFT(CONCAT(@Count, N' gas day(s) in ', CONVERT(CHAR(10), DATEADD(DAY, -@ChartActualFromDays, @Today), 23), N'..',
                                    CONVERT(CHAR(10), DATEADD(DAY, -@ChartActualToDays, @Today), 23),
                                    N' lack a live row or an actual flow in some area: ', @Examples), 400));
        END

    DELETE FROM @Bad;

    -- ---- 4. Stage tokens and guard trips --------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(COUNT(DISTINCT s.LoadToken), N' token(s) in arm.GdsrValue_Stage staged before ',
                      CONVERT(CHAR(19), @StaleBefore, 120), N' UTC were never applied or discarded')
            FROM arm.GdsrValue_Stage AS s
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
               CONCAT(COUNT(DISTINCT s.LoadToken), N' token(s) in arm.DopValue_Stage staged before ',
                      CONVERT(CHAR(19), @StaleBefore, 120), N' UTC were never applied or discarded')
            FROM arm.DopValue_Stage AS s
            WHERE s.StagedAt < @StaleBefore
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(COUNT(DISTINCT s.LoadToken), N' token(s) in arm.ChartDay_Stage staged before ',
                      CONVERT(CHAR(19), @StaleBefore, 120), N' UTC were never applied or discarded')
            FROM arm.ChartDay_Stage AS s
            WHERE s.StagedAt < @StaleBefore
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold AS h
                        WHERE h.LoadToken = s.LoadToken
                          AND h.HeldAtUtc >= @StaleBefore
                  )
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'GuardTrip',
               LEFT(CONCAT(h.TableName, N' ', h.Scope, N': S=', h.LiveRows, N' N=', h.StagedRows, N' Del=', h.DeleteRows,
                           N' (max ', h.MaxDeleteFraction, N' x S); token ', CONVERT(NVARCHAR(36), h.LoadToken),
                           N' held ', CONVERT(CHAR(19), h.HeldAtUtc, 120), N' UTC'), 400)
            FROM arm.StageHold AS h
            WHERE h.HeldAtUtc >= @StaleBefore;

    -- ---- 5. DOP percent fields with unparsed text ------------------------------------------------
    SET @Examples = NULL;

    SELECT @Count = COUNT(*)
        FROM arm.DopValue AS v
        WHERE v.ScheduledDate >= DATEADD(DAY, -@PercentTextDays, @Today)
          AND v.Metric IN ('CGDFT', 'CGDIT')
          AND v.Value IS NULL
          AND v.IsUnrestricted = 0
          AND v.IsDeleted = 0;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONCAT(CONVERT(NVARCHAR(10), x.ScheduledDate, 23), N' ', x.Area, N'.', x.Metric, N' "',
                                                 LEFT(x.CanonicalText, 40), N'"'), N'; ')
                FROM (
                    SELECT TOP (@MaxExamples) v.ScheduledDate, v.Area, v.Metric, v.CanonicalText
                        FROM arm.DopValue AS v
                        WHERE v.ScheduledDate >= DATEADD(DAY, -@PercentTextDays, @Today)
                          AND v.Metric IN ('CGDFT', 'CGDIT')
                          AND v.Value IS NULL
                          AND v.IsUnrestricted = 0
                          AND v.IsDeleted = 0
                        ORDER BY v.ScheduledDate DESC
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'DopPercentText',
                        LEFT(CONCAT(@Count, N' DOP percent cell(s) in the last ', @PercentTextDays,
                                    N' days hold text that is not a number (extend the grammar?): ', @Examples), 400));
        END

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity, f.Check_;
END
GO

-- =====================================================================================
-- arm.usp_ValidateIntegrity - FULL-HISTORY checks, on demand only (nothing calls it per run).
-- Same (Severity, Check, Detail) shape as arm.usp_ValidateLoad. Counts are exact;
-- @MaxExamples caps only the listed examples.
--   GDSR   gas days with no header or missing required fields, from @GdsrHistoryStart
--          (2021-09-10, API §3.6) to today-2
--   DOP    versions whose value rows are not exactly 24; dates with several versions (INFO);
--          calendar dates with no version between the first and the newest (INFO: the vendor
--          skips days)
--   Chart  gaps between the first and last live gas day; tombstones (INFO)
--   Stage  tokens present (INFO)
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateIntegrity
    @Today            DATE = NULL,           -- NULL = Central today
    @GdsrHistoryStart DATE = '2021-09-10',
    @MaxExamples      INT  = 20
AS
BEGIN
    SET NOCOUNT ON;

    IF (@Today IS NULL)
        BEGIN
            SET @Today = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time' AS DATE);
        END

    IF (@GdsrHistoryStart IS NULL)
        BEGIN
            SET @GdsrHistoryStart = '2021-09-10';
        END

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

    -- 0..9999 days.
    DECLARE @Tally TABLE (n INT NOT NULL PRIMARY KEY);

    INSERT INTO @Tally (n)
        SELECT a.n + 10 * b.n + 100 * c.n + 1000 * d.n
            FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS a (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS b (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS c (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS d (n);

    DECLARE @Bad TABLE (D DATE NOT NULL PRIMARY KEY, N INT NOT NULL);

    DECLARE @From     DATE,
            @To       DATE,
            @Count    INT,
            @Required INT,
            @Examples NVARCHAR(400);

    -- ---- GDSR: every gas day from the history start to today-2 -----------------------------------
    SET @To = DATEADD(DAY, -2, @Today);

    SELECT @Required = COUNT(*)
        FROM arm.GdsrField
        WHERE IsRequired = 1;

    INSERT INTO @Bad (D, N)
        SELECT DATEADD(DAY, t.n, @GdsrHistoryStart), ISNULL(c.Fields, 0)
            FROM @Tally AS t
                LEFT JOIN (
                    SELECT v.GasDay, COUNT(*) AS Fields
                        FROM arm.GdsrValue AS v
                            JOIN arm.GdsrField AS f
                                ON  f.Field = v.Field
                                AND f.IsRequired = 1
                        WHERE v.IsDeleted = 0
                        GROUP BY v.GasDay
                ) AS c
                    ON c.GasDay = DATEADD(DAY, t.n, @GdsrHistoryStart)
            WHERE DATEADD(DAY, t.n, @GdsrHistoryStart) <= @To
              AND (   ISNULL(c.Fields, 0) < @Required
                   OR NOT EXISTS (
                        SELECT 1
                            FROM arm.GdsrDay AS d
                            WHERE d.GasDay = DATEADD(DAY, t.n, @GdsrHistoryStart)
                      ));

    SELECT @Count = COUNT(*)
        FROM @Bad;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONCAT(CONVERT(NVARCHAR(10), x.D, 23), N'=', x.N), N', ') WITHIN GROUP (ORDER BY x.D)
                FROM (
                    SELECT TOP (@MaxExamples) b.D, b.N
                        FROM @Bad AS b
                        ORDER BY b.D
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'GdsrGap',
                        LEFT(CONCAT(@Count, N' gas day(s) between ', CONVERT(CHAR(10), @GdsrHistoryStart, 23), N' and ', CONVERT(CHAR(10), @To, 23),
                                    N' lack the header or required fields (day=live required fields; list known vendor holes in GdsrKnownMissingDays): ',
                                    @Examples), 400));
        END

    DELETE FROM @Bad;

    -- ---- DOP: value rows per version, versions per date, dates without a version ------------------
    SET @Examples = NULL;

    INSERT INTO @Bad (D, N)
        SELECT x.ScheduledDate, MIN(x.N)
            FROM (
                SELECT v.ScheduledDate, COUNT(c.Area) AS N
                    FROM arm.DopVersion AS v
                        LEFT JOIN arm.DopValue AS c
                            ON  c.ScheduledDate = v.ScheduledDate
                            AND c.ContentHash = v.ContentHash
                            AND c.IsDeleted = 0
                    WHERE v.IsDeleted = 0
                    GROUP BY v.ScheduledDate, v.ContentHash
                    HAVING COUNT(c.Area) <> 24
            ) AS x
            GROUP BY x.ScheduledDate;

    SELECT @Count = COUNT(*)
        FROM @Bad;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONCAT(CONVERT(NVARCHAR(10), x.D, 23), N'=', x.N), N', ') WITHIN GROUP (ORDER BY x.D)
                FROM (
                    SELECT TOP (@MaxExamples) b.D, b.N
                        FROM @Bad AS b
                        ORDER BY b.D DESC
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'DopVersionValues',
                        LEFT(CONCAT(@Count, N' scheduled date(s) hold a DOP version without exactly 24 value rows (date=rows): ', @Examples), 400));
        END

    DELETE FROM @Bad;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'DopVersionsPerDate',
               CONCAT(COUNT(*), N' scheduled date(s) ', CONVERT(CHAR(10), MIN(x.ScheduledDate), 23), N'..',
                      CONVERT(CHAR(10), MAX(x.ScheduledDate), 23), N'; ', SUM(CASE WHEN x.N > 1 THEN 1 ELSE 0 END),
                      N' with more than one version (max ', MAX(x.N), N'); ', SUM(x.J), N' JSON-seen and ', SUM(x.H),
                      N' history-file version(s) in total')
            FROM (
                SELECT v.ScheduledDate, COUNT(*) AS N,
                       SUM(CAST(v.SeenInJson AS INT)) AS J,
                       SUM(CAST(v.SeenInHistory AS INT)) AS H
                    FROM arm.DopVersion AS v
                    WHERE v.IsDeleted = 0
                    GROUP BY v.ScheduledDate
            ) AS x
            HAVING COUNT(*) > 0;

    SET @From = NULL;
    SET @To = NULL;

    SELECT @From = MIN(v.ScheduledDate),
           @To = MAX(v.ScheduledDate)
        FROM arm.DopVersion AS v
        WHERE v.IsDeleted = 0;

    IF (@From IS NOT NULL)
        BEGIN
            INSERT INTO @Bad (D, N)
                SELECT DATEADD(DAY, t.n, @From), 0
                    FROM @Tally AS t
                    WHERE DATEADD(DAY, t.n, @From) <= @To
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.DopVersion AS v
                                WHERE v.ScheduledDate = DATEADD(DAY, t.n, @From)
                                  AND v.IsDeleted = 0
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
                        VALUES ('INFO', 'DopDateNoVersion',
                                LEFT(CONCAT(@Count, N' calendar date(s) between ', CONVERT(CHAR(10), @From, 23), N' and ', CONVERT(CHAR(10), @To, 23),
                                            N' have no DOP version (neither polled nor in the history file; Mako keeps its legacy row, §13 item 18): ',
                                            @Examples), 400));
                END

            DELETE FROM @Bad;
        END

    -- ---- Chart: contiguity over all live rows -------------------------------------------------------
    SET @From = NULL;
    SET @To = NULL;

    SELECT @From = MIN(c.GasDay),
           @To = MAX(c.GasDay)
        FROM arm.ChartDay AS c
        WHERE c.IsDeleted = 0;

    IF (@From IS NOT NULL)
        BEGIN
            INSERT INTO @Bad (D, N)
                SELECT DATEADD(DAY, t.n, @From), 0
                    FROM @Tally AS t
                    WHERE DATEADD(DAY, t.n, @From) <= @To
                      AND NOT EXISTS (
                            SELECT 1
                                FROM arm.ChartDay AS c
                                WHERE c.GasDay = DATEADD(DAY, t.n, @From)
                                  AND c.IsDeleted = 0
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
                        VALUES ('WARN', 'ChartGap',
                                LEFT(CONCAT(@Count, N' gas day(s) between ', CONVERT(CHAR(10), @From, 23), N' and ', CONVERT(CHAR(10), @To, 23),
                                            N' have no live chart row: ', @Examples), 400));
                END

            DELETE FROM @Bad;
        END

    -- ---- Tombstones and stage -----------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'Tombstones',
               CONCAT(N'arm.GdsrValue: ', COUNT(*), N' tombstoned row(s)')
            FROM arm.GdsrValue AS v
            WHERE v.IsDeleted = 1;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'Tombstones',
               CONCAT(N'arm.ChartDay: ', COUNT(*), N' tombstoned row(s)')
            FROM arm.ChartDay AS c
            WHERE c.IsDeleted = 1;

    DECLARE @GdsrTokens  INT,
            @DopTokens   INT,
            @ChartTokens INT;

    SELECT @GdsrTokens = COUNT(DISTINCT s.LoadToken)
        FROM arm.GdsrValue_Stage AS s;

    SELECT @DopTokens = COUNT(DISTINCT s.LoadToken)
        FROM arm.DopValue_Stage AS s;

    SELECT @ChartTokens = COUNT(DISTINCT s.LoadToken)
        FROM arm.ChartDay_Stage AS s;

    INSERT INTO @Findings (Severity, Check_, Detail)
        VALUES ('INFO', 'StageTokens',
                CONCAT(N'Stage tokens present: GdsrValue ', @GdsrTokens, N', DopValue ', @DopTokens, N', ChartDay ', @ChartTokens));

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity, f.Check_;
END
GO
