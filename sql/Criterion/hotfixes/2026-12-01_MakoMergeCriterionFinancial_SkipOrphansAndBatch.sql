-- =============================================================================
-- 2026-12-01_MakoMergeCriterionFinancial_SkipOrphansAndBatch.sql
-- Target: ARMH-OPSDB01 / Mako.  Replaces DLP.merge_criterion_financial, which
-- is core.AdditionalProcesses step Id 12 for the Criterion loader.
--
-- WHY. Step 12 was enabled 2026-11-27 12:00 Central and has failed on every run
-- since (66 of 66), in 35-58 s. Two independent problems:
--
-- 1. FK violation. Mako has FK series_data.financial_json_id -> series. The
--    Criterion source holds Financial_SeriesData rows whose FinancialJsonId has
--    NO arm.Financial_Series row (2,793 distinct ids in the 48 h to 2026-12-01;
--    the loader's validator reports them as [OrphanSeriesData]). Those ids are
--    not in Mako's series table either, so the old series_data MERGE hit
--    error 547. Inside XACT_ABORT ON, that doomed the transaction, and the
--    caller then failed with 3930. Fix: merge only rows whose parent series is
--    already in Mako. That is option #1 of the proc's own TODO, which until
--    now was applied to series but not to series_data.
--
-- 2. One transaction cannot catch up. Mako stopped at conduit_last_update
--    2026-10-01, and 542,221,255 source rows have ModifiedAtUtc after that
--    (155M touched on 2026-12-01 alone). Steady state is ~7M a day. The old
--    proc merged everything since "watermark - 1 day" in ONE transaction,
--    inside a post-run chain bounded at 1800 s. With only fix 1, it would
--    time out and roll back every run, and step 13 (merge_criterion_pipelines)
--    would never run. Fix: series_data is merged in ascending-ModifiedAtUtc
--    batches, each its own transaction, under a time budget. Every committed
--    batch advances the watermark (MAX(conduit_last_update)), so the next run
--    resumes where this one stopped.
--    The lookback for series_data shrinks from 1 day to @SeriesDataLookbackMinutes.
--    At 1 day, a run that stops mid-way through a 155M-row day would re-merge
--    that same day forever and never advance. A short lookback is safe because
--    this proc runs only after a Criterion run has finished, and the per-loader
--    overlap guard means no Criterion writer is active while it runs.
--
-- UNCHANGED, deliberately:
--   * metadata / period / unit / series merges: verbatim from production
--     (sys.sql_modules, modify_date 2026-10-01 15:45). They still share one
--     transaction, which now commits BEFORE series_data starts.
--   * The MATCHED test "src.ModifiedAtUtc > dst.update_timestamp" compares UTC
--     with @now (CURRENT_TIMESTAMP, server-local Central). That causes some
--     redundant re-updates of recently merged rows, never a missed one. It is
--     pre-existing and left alone.
--   * A call with no parameters, which is how core.AdditionalProcesses runs it.
--
-- ⚠ COST OF FIX 1. A skipped orphan row is NOT retried once the batch cursor
--   passes its ModifiedAtUtc. If its series row arrives later, that data stays
--   out of Mako until Criterion touches the row again. This matches what the
--   proc already did to series rows with dangling metadata.
--
-- ⚠ CATCH-UP. With the defaults, each hourly Criterion run spends up to 20 min
--   here. 542M rows will take many runs. Running it once by hand, off-hours,
--   with a bigger budget is faster:
--       EXEC Mako.DLP.merge_criterion_financial @MaxSeconds = 14400;
--   That is a PRODUCTION WRITE: the owner runs it, not Claude.
--
-- ⚠⚠ BLOCKER, measured 2026-12-01: CRITERION RE-STAMPS UNCHANGED ROWS. Production's
--   Criterion.arm.usp_BulkMergeFinancialSeriesData does "WHEN MATCHED THEN UPDATE SET
--   [Value] = s.[Value], ModifiedAtUtc = SYSUTCDATETIME()" with no changed-value test.
--   Every daily re-read of the 30-day window re-stamps every row it touches: 155M rows on
--   2026-12-01, 36.6M in its first 15 minutes. ModifiedAtUtc therefore does not mean
--   "changed", and this proc would have to re-merge ~155M rows a day. It cannot do that
--   at 20 minutes an hour. Fix Criterion first: "WHEN MATCHED AND (tgt.[Value] <> s.[Value]
--   OR (tgt.[Value] IS NULL) <> (s.[Value] IS NULL)) THEN UPDATE". That also changes what
--   the loader's RecordsProcessed counts, so it is a decision for the owner. Until then,
--   do not deploy this file expecting Mako to catch up.
--
-- Batch sizing, verified: Criterion stamps ModifiedAtUtc once per MERGE of MergeBatchSize
--   (50,000) rows. The largest tie group in a 15-minute slice of 2026-12-01 was exactly
--   50,000, so a batch can exceed @BatchRows by at most about 4 x 50,000 (4 concurrent work
--   units sharing a millisecond).
-- Side effects: conduit.Loader_Log gets one row per BATCH, not one per table per run. A
--   200,000-row MERGE escalates to a table lock on vendor.criterion_financial_series_data
--   for its duration, so Mako readers of that table wait unless RCSI is on.
-- Concurrency: an exclusive applock (DLP.merge_criterion_financial) makes a second
--   concurrent call SKIP (PRINT, success), so the manual catch-up and step 12 cannot collide.
--
-- Run order: this file, then sql/Core/009 (step 13 then still runs when step 12
-- fails). Idempotent / re-runnable.
-- =============================================================================

USE Mako;
GO

SET ANSI_NULLS ON;
GO
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER PROCEDURE DLP.merge_criterion_financial
    @BatchRows                 INT = 200000,  -- series_data rows per transaction (ties at the batch's top timestamp ride along)
    @MaxSeconds                INT = 1200,    -- stop starting new batches after this; leaves room in the 1800 s chain for step 13
    @SeriesDataLookbackMinutes INT = 60       -- re-read window behind Mako's series_data watermark
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @MergeResults conduit.Merge_Results

    DECLARE @now DATETIME = CURRENT_TIMESTAMP,
            @started DATETIME2(3) = SYSUTCDATETIME(),
            @last_mako_update DATETIME,
            @LoaderName VARCHAR(150) = 'Criterion',
            @TableName VARCHAR(150),
            @MinDate DATE,
            @lo DATETIME2(3),
            @hi DATETIME2(3),
            @upTo DATETIME2(3),
            @lock INT;

    -- One run at a time. A manual catch-up (see header) and the scheduled step 12 would
    -- otherwise MERGE the same batches concurrently (PK violations or deadlocks), and the
    -- short series_data lookback assumes no other writer. A second caller skips rather than
    -- waits: the run holding the lock is doing the same work. Session-owned, so it spans the
    -- several transactions below; released explicitly, and by the connection reset if all
    -- else fails.
    EXEC @lock = sp_getapplock @Resource = N'DLP.merge_criterion_financial', @LockMode = 'Exclusive',
                               @LockOwner = 'Session', @LockTimeout = 0;
    IF (@lock < 0)
    BEGIN
        PRINT 'DLP.merge_criterion_financial is already running in another session; skipped.';
        RETURN;
    END

    BEGIN TRY

    -- ------------------------------------------------------------------------
    -- Part 1: dimensions + series. Verbatim from production, one transaction.
    -- ------------------------------------------------------------------------
    BEGIN TRAN;

    DELETE FROM @MergeResults;
    SET @TableName = 'vendor.criterion_financial_metadata';

    SELECT @last_mako_update = MAX(conduit_last_update)
        FROM Mako.vendor.criterion_financial_metadata

    SET @last_mako_update = DATEADD(DAY, -1, @last_mako_update)

    IF (@last_mako_update IS NULL)
        SET @last_mako_update = '1900-01-01'

    ;WITH Src AS (
        SELECT MetadataId,
               EntityName,
               MetadataDesc,
               CmdtyClass,
               SubCmdtyDesc,
               AssetName,
               RegionName,
               CountryName,
               StateName,
               ProvinceName,
               MongoId,
               Status,
               SeriesDesc,
               SeriesId,
               TableName,
               EntityId,
               SeriesType,
               SubRegion,
               Ticker,
               Enabled,
               ModifiedAtUtc
            FROM Criterion.arm.Financial_Metadata
            WHERE ModifiedAtUtc > @last_mako_update
    )
    MERGE INTO vendor.criterion_financial_metadata dst
    USING Src ON dst.metadata_id = src.MetadataId
    WHEN MATCHED AND
        src.ModifiedAtUtc IS NOT NULL AND
        src.ModifiedAtUtc > dst.update_timestamp
    THEN UPDATE SET
        dst.entity_name = src.EntityName,
        dst.metadata_desc = src.MetadataDesc,
        dst.cmdty_class = src.CmdtyClass,
        dst.subcmdty_class = src.SubCmdtyDesc,
        dst.asset_name = src.AssetName,
        dst.region_name = src.RegionName,
        dst.country_name = src.CountryName,
        dst.state_name = src.StateName,
        dst.province_name = src.ProvinceName,
        dst.status = src.Status,
        dst.series_desc = src.SeriesDesc,
        dst.series_id = src.SeriesId,
        dst.table_name = src.TableName,
        dst.entity_id = src.EntityId,
        dst.series_type = src.SeriesType,
        dst.subregion = src.SubRegion,
        dst.ticker = src.Ticker,
        dst.enabled = src.Enabled,
        dst.conduit_last_update = src.ModifiedAtUtc,
        dst.update_timestamp = @now,
        dst.IsDLP = 1
    WHEN NOT MATCHED THEN INSERT (
        metadata_id,
        entity_name,
        metadata_desc,
        cmdty_class,
        subcmdty_class,
        asset_name,
        region_name,
        country_name,
        state_name,
        province_name,
        status,
        series_desc,
        series_id,
        table_name,
        entity_id,
        series_type,
        subregion,
        ticker,
        enabled,
        conduit_last_update,
        update_timestamp,
        IsDLP
    ) VALUES (
        src.MetadataId,
        src.EntityName,
        src.MetadataDesc,
        src.CmdtyClass,
        src.SubCmdtyDesc,
        src.AssetName,
        src.RegionName,
        src.CountryName,
        src.StateName,
        src.ProvinceName,
        src.Status,
        src.SeriesDesc,
        src.SeriesId,
        src.TableName,
        src.EntityId,
        src.SeriesType,
        src.SubRegion,
        src.Ticker,
        src.Enabled,
        src.ModifiedAtUtc,
        @now,
        1
    )
    OUTPUT $action INTO @MergeResults(Action);
    EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

    DELETE FROM @MergeResults;
    SET @TableName = 'vendor.criterion_financial_period';

    SELECT @last_mako_update = MAX(conduit_last_update)
        FROM Mako.vendor.criterion_financial_period

    IF (@last_mako_update IS NULL)
        SET @last_mako_update = '1900-01-01'

    SET @last_mako_update = DATEADD(DAY, -1, @last_mako_update)

    ;WITH Src AS (
        SELECT *
            FROM Criterion.misc.Period
            WHERE ConduitLastUpdate > @last_mako_update
    )
    MERGE INTO vendor.criterion_financial_period dst
    USING Src ON dst.period_id = src.PeriodId
    WHEN MATCHED AND
        src.ConduitLastUpdate IS NOT NULL AND
        src.ConduitLastUpdate > dst.update_timestamp
    THEN UPDATE SET
        dst.period_desc = src.PeriodDesc,
        dst.period_short = src.PeriodShort,
        dst.conduit_last_update = src.ConduitLastUpdate,
        dst.update_timestamp = @now
    WHEN NOT MATCHED THEN INSERT (
        period_id,
        period_desc,
        period_short,
        conduit_last_update,
        update_timestamp
    ) VALUES (
        src.PeriodId,
        src.PeriodDesc,
        src.PeriodShort,
        src.ConduitLastUpdate,
        @now
    )
    OUTPUT $action INTO @MergeResults(Action);
    EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

    DELETE FROM @MergeResults;
    SET @TableName = 'vendor.criterion_financial_unit';

    SELECT @last_mako_update = MAX(conduit_last_update)
        FROM Mako.vendor.criterion_financial_unit

    IF (@last_mako_update IS NULL)
        SET @last_mako_update = '1900-01-01'

    ;WITH Src AS (
        SELECT *
            FROM Criterion.misc.Unit
            WHERE ConduitLastUpdate > @last_mako_update
    )
    MERGE INTO vendor.criterion_financial_unit dst
    USING Src ON dst.unit_id = src.UnitId
    WHEN MATCHED AND
        src.ConduitLastUpdate IS NOT NULL AND
        src.ConduitLastUpdate > dst.update_timestamp
    THEN UPDATE SET
        dst.unit_desc = src.UnitDesc,
        dst.conduit_last_update = src.ConduitLastUpdate,
        dst.update_timestamp = @now
    WHEN NOT MATCHED THEN INSERT (
        unit_id,
        unit_desc,
        conduit_last_update,
        update_timestamp
    ) VALUES (
        src.UnitId,
        src.UnitDesc,
        src.ConduitLastUpdate,
        @now
    )
    OUTPUT $action INTO @MergeResults(Action);
    EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

    /* because the Conduit tables are weird, we need to join on the Conduit side
    *   to get the Conduit IDs for Period and Unit;
    * more importantly, some of these have dangling metadata pointers!
    * for now, we're just going to throw them away, until we know what gives
    * TODO: choose one of three possible resolutions for this.
    *   #1) keep this as-is: discard series with invalid metadata IDs
    *   #2) fix upstream, remove the left join to metadata and the where clause
    *   #3) make [criterion_financial_series].[metadata_id] nullable,
    *     keep the left join, but take m.[MetadataId] as [RealMetadataId];
    *     this would result in invalid metadata IDs being rewritten to NULL
    * NOTE: #1 seems like a good resolution, because none of the Series records
    *   with dangling metadata IDs appear to have associated SeriesData records
    *   as of 2022-10-26.
    * 2026-12-01: series_data now applies #1 too (Part 2), because SeriesData
    *   rows DO arrive for series that never reach Mako.
    */

    DELETE FROM @MergeResults;
    SET @TableName = 'vendor.criterion_financial_series';

    SELECT @last_mako_update = MAX(conduit_last_update)
        FROM Mako.vendor.criterion_financial_series

    IF (@last_mako_update IS NULL)
        SET @last_mako_update = '1900-01-01';

    SET @last_mako_update = DATEADD(DAY, -1, @last_mako_update)

    ;WITH src AS (
        SELECT s.*,
               p.PeriodId AS RealPeriodId,
               u.UnitId AS RealUnitId
            FROM    Criterion.arm.Financial_Series s
                    LEFT JOIN Criterion.misc.Period p ON s.PeriodId = p.MongoId
                    LEFT JOIN Criterion.misc.Unit u ON s.UnitId = u.MongoId
                    LEFT JOIN Criterion.arm.Financial_Metadata m ON s.MetadataId = m.MetadataId
            WHERE m.MetadataId IS NOT NULL  AND s.ModifiedAtUtc >= @last_mako_update
    )
    MERGE INTO vendor.criterion_financial_series dst
    USING src ON dst.financial_json_id = src.FinancialJsonId
    WHEN MATCHED AND
        src.ModifiedAtUtc IS NOT NULL AND
        src.ModifiedAtUtc > dst.update_timestamp
    THEN UPDATE SET
        dst.metadata_id = src.MetadataId,
        dst.post_date = src.PostDate,
        dst.forecast_date = src.ForecastDate,
        dst.load_date = src.LoadDate,
        dst.filename = src.Filename,
        dst.version = src.Version,
        dst.period_id = src.RealPeriodId,
        dst.unit_id = src.RealUnitId,
        dst.forecast_date_time = src.ForecastDateTime,
        dst.conduit_last_update = src.ModifiedAtUtc,
        dst.update_timestamp = @now,
        dst.IsDLP = 1
    WHEN NOT MATCHED THEN INSERT (
        financial_json_id,
        metadata_id,
        post_date,
        forecast_date,
        load_date,
        filename,
        version,
        period_id,
        unit_id,
        forecast_date_time,
        conduit_last_update,
        update_timestamp,
        IsDLP
    ) VALUES (
        src.FinancialJsonId,
        src.MetadataId,
        src.PostDate,
        src.ForecastDate,
        src.LoadDate,
        src.Filename,
        src.Version,
        src.RealPeriodId,
        src.RealUnitId,
        src.ForecastDateTime,
        src.ModifiedAtUtc,
        @now,
        1
    )
    OUTPUT $action INTO @MergeResults(Action);
    EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

    COMMIT TRAN;

    -- ------------------------------------------------------------------------
    -- Part 2: series_data in resumable batches (2026-12-01; see header).
    -- ------------------------------------------------------------------------
    SET @TableName = 'vendor.criterion_financial_series_data';

    SELECT @MinDate = TRY_CAST(ParamMin AS DATE)
        FROM db_maint.CleanUp_Info
        WHERE TableName = @TableName

    IF (@MinDate IS NULL)
        SET @MinDate = '1900-01-01'

    SELECT @lo = DATEADD(MINUTE, -@SeriesDataLookbackMinutes, MAX(conduit_last_update))
        FROM Mako.vendor.criterion_financial_series_data

    IF (@lo IS NULL)
        SET @lo = '1900-01-01'

    -- Fixed upper bound, so the loop cannot chase rows written while it runs.
    SELECT @upTo = MAX(ModifiedAtUtc)
        FROM Criterion.arm.Financial_SeriesData

    WHILE (@lo < @upTo AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
    BEGIN
        -- Upper bound of the next ~@BatchRows rows, read off
        -- IX_ARM_Financial_SeriesData_ModifiedAtUtc. Every row tied at @hi is
        -- included, so a batch never splits one timestamp.
        SET @hi = NULL;
        SELECT @hi = MAX(b.ModifiedAtUtc)
            FROM (SELECT TOP (@BatchRows) sd.ModifiedAtUtc
                    FROM Criterion.arm.Financial_SeriesData sd
                    WHERE sd.ModifiedAtUtc > @lo AND sd.ModifiedAtUtc <= @upTo
                    ORDER BY sd.ModifiedAtUtc) b;

        IF (@hi IS NULL)
            BREAK;

        DELETE FROM @MergeResults;

        BEGIN TRAN;

        ;WITH Src AS (
            SELECT sd.FinancialJsonId,
                   sd.Date,
                   sd.Value,
                   sd.ModifiedAtUtc
                FROM Criterion.arm.Financial_SeriesData sd
                WHERE sd.ModifiedAtUtc > @lo
                  AND sd.ModifiedAtUtc <= @hi
                  AND sd.Date >= @MinDate
                  -- Fix 1: only rows whose parent series is in Mako (FK target).
                  AND EXISTS (SELECT 1
                                FROM vendor.criterion_financial_series s
                                WHERE s.financial_json_id = sd.FinancialJsonId)
        )
        MERGE INTO vendor.criterion_financial_series_data dst
        USING Src ON dst.financial_json_id = src.FinancialJsonId AND dst.date = src.Date
        WHEN MATCHED AND
            src.ModifiedAtUtc IS NOT NULL AND
            src.ModifiedAtUtc > dst.update_timestamp
        THEN UPDATE SET
            dst.value = src.Value,
            dst.conduit_last_update = src.ModifiedAtUtc,
            dst.update_timestamp = @now,
            dst.IsDLP = 1
        WHEN NOT MATCHED THEN INSERT (
            financial_json_id,
            date,
            value,
            conduit_last_update,
            update_timestamp,
            IsDLP
        ) VALUES (
            src.FinancialJsonId,
            src.Date,
            src.Value,
            src.ModifiedAtUtc,
            @now,
            1
        )
        OUTPUT $action INTO @MergeResults(Action);
        EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

        COMMIT TRAN;

        SET @lo = @hi;
    END

    EXEC sp_releaseapplock @Resource = N'DLP.merge_criterion_financial', @LockOwner = 'Session';
    END TRY
    BEGIN CATCH
        -- Roll back first: with XACT_ABORT ON the transaction is doomed, and nothing else can
        -- run until it is gone. Then release the lock and re-raise to the caller (the chain
        -- logs it as this step's failure).
        IF XACT_STATE() <> 0 ROLLBACK TRAN;
        IF APPLOCK_MODE('public', N'DLP.merge_criterion_financial', 'Session') <> 'NoLock'
            EXEC sp_releaseapplock @Resource = N'DLP.merge_criterion_financial', @LockOwner = 'Session';
        THROW;
    END CATCH
END;
GO
