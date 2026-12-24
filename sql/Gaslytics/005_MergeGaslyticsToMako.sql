USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H3 - Mako: DLP.merge_gaslytics (design §8.2, §8.3, §8.4, P6 and P6c skipping rows already merged, P6d seek plans)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- NUMBERING        Numbered after 004 to sit with this loader's scripts, but NOT run with 001-004:
--                  it runs at the cutover, after the Mako hotfixes it depends on (ORDER below).
-- ORDER (§9)       Step 8.4, AFTER H2b: CREATE PROCEDURE fails on a missing column of an
--                  existing table, and V1 has dlp_last_update / IsDLP only after the swap.
--                  H1 must have run too. The core.AdditionalProcesses row (registered
--                  Enabled = 0 by sql/Core/hotfixes/2026-12-16_AddGaslytics.sql) is enabled
--                  only after this exists (8.6).
-- WHAT IT CHANGES  CREATE OR ALTER PROCEDURE DLP.merge_gaslytics. Nothing else.
--
-- HOW IT RUNS  Called with no arguments by core.usp_RunAdditionalProcesses after every
--   Gaslytics run (ProcessText = the bare name 'Mako.DLP.merge_gaslytics'); the chain runs
--   after the loader's writes have committed and never twice at once for one loader.
--   A session applock makes a second caller (a manual catch-up vs the scheduled step) PRINT
--   and skip. Parts, in order: forecast -> pipeline flows (V1) -> market balances (Daily).
--   Per part:
--     @lo   = MAX(dlp_last_update) - @LookbackMinutes   (index seek; NULL -> 1900-01-01)
--     @upTo = MAX(arm.ModifiedAtUtc), fixed at the start, so the loop never chases new rows
--     while @lo < @upTo and fewer than @MaxSeconds have passed since the proc started:
--       @hi = the top of the next @BatchRows ModifiedAtUtc values above @lo among rows still
--             to apply (P6c, below) - every such row tied at @hi is included (one apply stamps
--             a whole scope with one instant);
--       one transaction: MERGE those rows (@first <= ModifiedAtUtc <= @hi, P6c), then
--       conduit.usp_Log_Loader_Results; COMMIT; @lo = @hi.
--   MERGE (§8.2):
--     MATCHED, arm tombstone (IsDeleted = 1)                         -> DELETE   (§8.4)
--     MATCHED, live, dlp_last_update NULL or < arm ModifiedAtUtc -> UPDATE every mapped
--          column; dlp_last_update = ModifiedAtUtc, update_timestamp = now, IsDLP = 1
--     NOT MATCHED, live                                              -> INSERT
--   arm stamps a row only on a content change, so "the arm stamp is newer than what Mako
--   last took" means "it changed". dlp_last_update is DATETIME2(3) like ModifiedAtUtc
--   (§12a), so the comparison is exact and an unchanged row is never re-updated. A row
--   copied into V1 by H2a (conduit NULL) is stamped once by the catch-up, even if identical.
--   P6c (2026-12-21): @first / @hi and the MERGE source take only rows the MERGE acts on. Each
--   arm row's Mako twin is read with one seek (OUTER APPLY ... WITH (FORCESEEK (1 (...))):
--   index id 1 is the target's clustered index, which is its merge key, so it can never become
--   a scan of V1); a live row is taken when Mako lacks it or holds it with no or an older
--   stamp, a tombstone when Mako still holds the row - exactly the WHEN clauses, so the result
--   is unchanged by construction (no reliance on stamp order). @first..@hi bound the next
--   @BatchRows such rows and the source starts at @first, so the re-read window behind the
--   watermark is scanned once per call and never merged. Without it, each 900 s call
--   re-merged up to an hour of arm writes - measured at 4.5M PipelineFlows rows in one hour
--   on 2026-12-21 - before reaching new rows, which is how the Eurostat catch-up stalled the
--   same day.
--   P6d (2026-12-22): each batch's reads of arm (the TOP query and the MERGE source) seek its
--   IX_<table>_ModifiedAtUtc index (FORCESEEK), and each MERGE runs with OPTION (RECOMPILE,
--   LOOP JOIN), so each row is looked up in the target by its key. @first / @hi are local
--   variables, so without this the cached MERGE plan sized every batch at a fixed guess
--   (12-15M of arm's ~95M PipelineFlows rows, not ~100k), scanned arm's clustered index and
--   joined V1 with a merge join over its clustered index: every batch read V1 from its first
--   row, up to all 221M rows (42 GB against a 49 GB buffer pool). The 2026-12-22 catch-up ran
--   at ~5.5M rows an hour, with page life expectancy down to 18 s on the whole server. DEV did
--   not show it, because its V1 held 600k rows. RECOMPILE sizes each MERGE from its real
--   bounds (one compile per batch, milliseconds); the TOP queries keep their cached plan, whose
--   shape FORCESEEK fixes. LOOP JOIN and FORCESEEK keep the seek plan even when the estimate is
--   wrong. A batch merges at most @BatchRows rows plus one tie, but its source also re-reads any
--   already-merged rows between @first and @hi (up to an hour of arm writes after a late
--   commit); seeking those is still far cheaper than one scan of V1.
--   Locking: the stamp-index seek plus key lookup is a locking read (Gaslytics has no
--   READ_COMMITTED_SNAPSHOT), so a catch-up running beside a loader apply that re-stamps the
--   same rows can, rarely, lose a deadlock (1205). Nothing is lost: re-run, it resumes.
--
-- COLUMN MAPPING (§8.3): Mako's camelCase name per vendor field, CAST to the live type:
--   lastModifiedDate   = CONVERT(DATETIME, SWITCHOFFSET(LastModifiedAt, '+00:00'))  (UTC)
--   DECIMAL measures   -> FLOAT;  componentCreateDate -> DATETIME
--   pipelineOperatorId -> NVARCHAR(150) (V1 stores it as a string)
--   pointIsActive      -> N'True' / N'False', as the legacy stored it (H3 refuses below if
--                         V1 holds any other spelling)
--   14-day flowDate    -> DATETIME; 14-day modelId (INT in arm) -> NVARCHAR(150)
--   ReportDate (14-day only) = ForecastDate. RecordDate = the time written. API_Log_Id NULL.
--   Market balances: Daily only (O5). Pipeline flows: every frequency and every live row,
--   future flow days included; the views filter them (O3).
--
-- BUDGET  @MaxSeconds 900 is half of the 1800 s chain budget (Gaslytics' only step), leaving
--   room for the batch in flight. The first catch-up (~204M flow rows) is a MANUAL off-hours
--   run by the owner (§9 step 8.6), repeated until it prints "caught up":
--       EXEC Mako.DLP.merge_gaslytics @MaxSeconds = 28800;
--   While it holds the applock the scheduled step skips. One conduit.Loader_Log row per
--   batch. A 100k-row batch may escalate to a table lock on V1; the views read it NOLOCK.
-- @CaughtUp  Optional, LAST parameter, BIT = NULL OUTPUT (added 2026-12-18 for the switch
--   script hotfixes/2026-12-18_MakoGaslyticsSwitchDlpOn.sql, which loops on it):
--     1    = the proc caught up (exactly where it PRINTs "caught up");
--     0    = it stopped with work left (the @MaxSeconds budget ran out);
--     NULL = it did nothing, because another session holds the applock (it is reset to
--            NULL on entry, so a value passed in never survives a skip).
--   An error is still THROWn, so OUTPUT is not returned then. Callers passing no parameters
--   (core.AdditionalProcesses runs the bare name) behave exactly as before.
-- REVERT  Disable the step first (core.AdditionalProcesses.Enabled = 0), then
--         DROP PROCEDURE DLP.merge_gaslytics; (a new object: no earlier definition exists).
--         To undo only P6d, remove its FORCESEEK hints on arm and the OPTION clauses. To undo P6c and P6d, re-run this file as of the commit before 2026-12-21 (git history);
--         possible only until DropOldTables, after which the preconditions above refuse.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions.
-- -------------------------------------------------------------------------------------
DECLARE @Problems NVARCHAR(4000) = N'',
        @Today    DATE           = CAST(GETDATE() AS DATE),
        @Bad      NVARCHAR(MAX),
        @BadCount INT;

IF (NOT EXISTS (
            SELECT 1
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows')
                  AND c.name = N'dlp_last_update'
                  AND TYPE_NAME(c.user_type_id) = N'datetime2'
                  AND c.scale = 3
        )
    OR OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old', N'U') IS NULL)
    BEGIN
        SET @Problems += N' V1 is not the rebuilt table yet (run H2b first).';
    END

IF (NOT EXISTS (
            SELECT 1
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.Gaslytics_14_Day_Ahead')
                  AND c.name = N'dlp_last_update'
                  AND TYPE_NAME(c.user_type_id) = N'datetime2'
                  AND c.scale = 3
        )
    OR NOT EXISTS (
            SELECT 1
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.Gaslytics_Market_Balances')
                  AND c.name = N'dlp_last_update'
                  AND TYPE_NAME(c.user_type_id) = N'datetime2'
                  AND c.scale = 3
        ))
    BEGIN
        SET @Problems += N' dlp_last_update is missing or not DATETIME2 on the 14-day / balances table (run H1 first).';
    END

IF (COL_LENGTH(N'vendor.Gaslytics_14_Day_Ahead', N'ReportDate') IS NULL)
    BEGIN
        SET @Problems += N' vendor.Gaslytics_14_Day_Ahead has no ReportDate column (run H1 first).';
    END

IF (DB_ID(N'Gaslytics') IS NULL
    OR OBJECT_ID(N'Gaslytics.arm.PipelineFlows', N'U') IS NULL
    OR OBJECT_ID(N'Gaslytics.arm.MarketBalances', N'U') IS NULL
    OR OBJECT_ID(N'Gaslytics.arm.DemandForecast', N'U') IS NULL)
    BEGIN
        SET @Problems += N' Database Gaslytics or its arm tables are missing (run sql/Gaslytics/001-003).';
    END

IF (SCHEMA_ID(N'DLP') IS NULL
    OR OBJECT_ID(N'conduit.usp_Log_Loader_Results', N'P') IS NULL
    OR TYPE_ID(N'conduit.Merge_Results') IS NULL)
    BEGIN
        SET @Problems += N' Schema DLP, conduit.usp_Log_Loader_Results or conduit.Merge_Results is missing.';
    END

-- The three DLP columns the merge writes, on EVERY Mako table it writes, typed as the hotfix that adds
-- them creates them (none exists in production until that hotfix has run). Lists each missing or
-- mistyped table.column with the hotfix that adds it.
SELECT @Bad = STRING_AGG(CAST(CONCAT(t.TableName, N'.', n.ColumnName, CASE WHEN c.column_id IS NOT NULL THEN CONCAT(N' is ', a.TypeName) END,
                                     N' (', t.AddedBy, N')') AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY t.AddedBy, t.TableName, n.ColumnName),
       @BadCount = COUNT(*)
    FROM (
        VALUES (N'vendor.Gaslytics_14_Day_Ahead',    N'H1: hotfixes/2026-12-16_MakoGaslyticsSmallTables.sql'),
               (N'vendor.Gaslytics_Market_Balances', N'H1: hotfixes/2026-12-16_MakoGaslyticsSmallTables.sql'),
               (N'vendor.Gaslytics_Pipeline_Flows',  N'H2a/H2b: hotfixes/2026-12-16_MakoGaslyticsPipelineFlowsBuild.sql + hotfixes/2026-12-16_MakoGaslyticsPipelineFlowsSwap.sql')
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

-- The merge writes pointIsActive as N'True' / N'False'. Refuse if V1 spells it otherwise
-- (bounded: the last 14 flow days).
IF (@Problems = N''
    AND EXISTS (
            SELECT 1
                FROM vendor.Gaslytics_Pipeline_Flows AS v
                WHERE v.flowDate BETWEEN DATEADD(DAY, -14, @Today) AND @Today
                  AND v.pointIsActive IS NOT NULL
                  AND v.pointIsActive COLLATE Latin1_General_BIN2 NOT IN (N'True', N'False')
        ))
    BEGIN
        SET @Problems += N' V1 stores pointIsActive as something other than True/False; adjust the mapping in this proc first.';
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H3 refused, nothing changed. This script runs at the switch, after its Mako hotfixes, not with 001-004. Any ''Invalid column name'' errors that follow are SQL Server compiling the skipped procedure; it is NOT created. Problems:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER PROCEDURE DLP.merge_gaslytics
    @BatchRows       INT = 100000,   -- arm rows per transaction (ties at the batch's top stamp ride along)
    @MaxSeconds      INT = 900,      -- stop starting new batches after this (half the 1800 s chain budget)
    @LookbackMinutes INT = 60,       -- re-read window behind each Mako watermark
    @CaughtUp        BIT = NULL OUTPUT  -- 1 caught up, 0 stopped with work left, NULL skipped (applock held)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- NULL unless this call decides below; a skip on the applock leaves it NULL.
    SET @CaughtUp = NULL;

    DECLARE @MergeResults conduit.Merge_Results;

    DECLARE @now        DATETIME     = CURRENT_TIMESTAMP,
            @started    DATETIME2(3) = SYSUTCDATETIME(),
            @LoaderName VARCHAR(150) = 'Gaslytics',
            @TableName  VARCHAR(150),
            @lo         DATETIME2(3),
            @hi         DATETIME2(3),
            @first      DATETIME2(3),
            @upTo       DATETIME2(3),
            @lock       INT,
            @Batches    INT          = 0,
            @Pending    BIT          = 0,
            @Msg        NVARCHAR(400);

    IF (@BatchRows IS NULL OR @BatchRows < 1)
        BEGIN
            SET @BatchRows = 100000;
        END

    IF (@MaxSeconds IS NULL OR @MaxSeconds < 1)
        BEGIN
            SET @MaxSeconds = 900;
        END

    IF (@LookbackMinutes IS NULL OR @LookbackMinutes < 0)
        BEGIN
            SET @LookbackMinutes = 60;
        END

    -- One run at a time; a second caller skips (the run holding the lock does the same work).
    -- Session-owned, so it spans the per-batch transactions below.
    EXEC @lock = sp_getapplock @Resource = N'DLP.merge_gaslytics', @LockMode = 'Exclusive',
                               @LockOwner = 'Session', @LockTimeout = 0;

    IF (@lock < 0)
        BEGIN
            PRINT 'DLP.merge_gaslytics is already running in another session; skipped.';
            RETURN;
        END

    BEGIN TRY

    -- =================================================================================
    -- Part 1: forecast -> vendor.Gaslytics_14_Day_Ahead (full vintages; the view shows 14)
    -- =================================================================================
    SET @TableName = 'vendor.Gaslytics_14_Day_Ahead';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(g.dlp_last_update))
        FROM vendor.Gaslytics_14_Day_Ahead AS g;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(a.ModifiedAtUtc)
        FROM Gaslytics.arm.DemandForecast AS a;

    WHILE (@lo < @upTo AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            SET @hi = NULL;
            SET @first = NULL;

            -- P6c: the first and last stamp of the next @BatchRows rows the MERGE acts on (ties at @hi
            -- ride along below), so the re-read window behind the watermark is skipped, not merged.
            SELECT @first = MIN(b.ModifiedAtUtc),
                   @hi = MAX(b.ModifiedAtUtc)
                FROM (
                    SELECT TOP (@BatchRows) a.ModifiedAtUtc
                        FROM Gaslytics.arm.DemandForecast AS a WITH (FORCESEEK (IX_DemandForecast_ModifiedAtUtc (ModifiedAtUtc)))
                            -- P6d: arm is read through its stamp index only (see the header).
                            -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                            OUTER APPLY (
                                SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                       t.dlp_last_update AS Stamp
                                    FROM vendor.Gaslytics_14_Day_Ahead AS t WITH (FORCESEEK (1 (forecastDate, flowDate, modelId)))
                                    WHERE t.forecastDate = a.ForecastDate
                                      AND t.flowDate = CAST(a.FlowDate AS DATETIME)
                                      AND t.modelId = CAST(a.ModelId AS NVARCHAR(150))
                            ) AS tw
                        WHERE a.ModifiedAtUtc > @lo
                          AND a.ModifiedAtUtc <= @upTo
                          -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                          -- no or an older stamp, a tombstone whose row Mako still holds.
                          AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                               OR (a.IsDeleted = 1 AND tw.Found = 1))
                        ORDER BY a.ModifiedAtUtc
                ) AS b;

            IF (@hi IS NULL)
                BEGIN
                    SET @lo = @upTo;
                    BREAK;
                END

            DELETE FROM @MergeResults;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            WITH src AS (
                SELECT a.ForecastDate,
                       CAST(a.FlowDate AS DATETIME) AS flowDate,
                       CAST(a.ModelId AS NVARCHAR(150)) AS modelId,
                       CONVERT(DATETIME, SWITCHOFFSET(a.LastModifiedAt, '+00:00')) AS lastModifiedDate,
                       a.DateFrequency,
                       a.DateFrequencyDesc,
                       a.ModelType,
                       a.ModelTypeId,
                       a.MarketType,
                       a.MarketTypeId,
                       a.FunctionType,
                       a.FunctionTypeId,
                       a.PointOfView,
                       a.Domain,
                       a.DomainId,
                       a.Region,
                       a.RegionId,
                       a.Subregion,
                       a.SubregionId,
                       a.Uom,
                       CAST(a.Volume AS FLOAT) AS volume,
                       a.IsDeleted,
                       a.ModifiedAtUtc
                    FROM Gaslytics.arm.DemandForecast AS a WITH (FORCESEEK (IX_DemandForecast_ModifiedAtUtc (ModifiedAtUtc)))
                        -- P6d: arm is read through its stamp index only (see the header).
                        -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                        OUTER APPLY (
                            SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                   t.dlp_last_update AS Stamp
                                FROM vendor.Gaslytics_14_Day_Ahead AS t WITH (FORCESEEK (1 (forecastDate, flowDate, modelId)))
                                WHERE t.forecastDate = a.ForecastDate
                                  AND t.flowDate = CAST(a.FlowDate AS DATETIME)
                                  AND t.modelId = CAST(a.ModelId AS NVARCHAR(150))
                        ) AS tw
                    WHERE a.ModifiedAtUtc >= @first
                      AND a.ModifiedAtUtc <= @hi
                      -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                      -- no or an older stamp, a tombstone whose row Mako still holds.
                      AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                           OR (a.IsDeleted = 1 AND tw.Found = 1))
            )
            MERGE INTO vendor.Gaslytics_14_Day_Ahead AS dst
            USING src
                ON  dst.forecastDate = src.ForecastDate
                AND dst.flowDate = src.flowDate
                AND dst.modelId = src.modelId
            WHEN MATCHED AND src.IsDeleted = 1 THEN
                DELETE
            WHEN MATCHED AND src.IsDeleted = 0
                         AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ModifiedAtUtc) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.lastModifiedDate = src.lastModifiedDate,
                    dst.dateFrequency = src.DateFrequency,
                    dst.dateFrequencyDesc = src.DateFrequencyDesc,
                    dst.modelType = src.ModelType,
                    dst.modelTypeId = src.ModelTypeId,
                    dst.marketType = src.MarketType,
                    dst.marketTypeId = src.MarketTypeId,
                    dst.functionType = src.FunctionType,
                    dst.functionTypeId = src.FunctionTypeId,
                    dst.pointOfView = src.PointOfView,
                    dst.domain = src.Domain,
                    dst.domainId = src.DomainId,
                    dst.region = src.Region,
                    dst.regionId = src.RegionId,
                    dst.subregion = src.Subregion,
                    dst.subregionId = src.SubregionId,
                    dst.uom = src.Uom,
                    dst.volume = src.volume,
                    dst.ReportDate = src.ForecastDate,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0 THEN
                INSERT (RecordDate, API_Log_Id, flowDate, lastModifiedDate, forecastDate, dateFrequency, dateFrequencyDesc,
                        modelId, modelType, modelTypeId, marketType, marketTypeId, functionType, functionTypeId, pointOfView,
                        domain, domainId, region, regionId, subregion, subregionId, uom, volume,
                        ReportDate, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.flowDate, src.lastModifiedDate, src.ForecastDate, src.DateFrequency, src.DateFrequencyDesc,
                        src.modelId, src.ModelType, src.ModelTypeId, src.MarketType, src.MarketTypeId, src.FunctionType, src.FunctionTypeId, src.PointOfView,
                        src.Domain, src.DomainId, src.Region, src.RegionId, src.Subregion, src.SubregionId, src.Uom, src.volume,
                        src.ForecastDate, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            -- P6d: look each row up in the target by its key; never scan it (see the header).
            OPTION (RECOMPILE, LOOP JOIN);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @lo = @hi;
            SET @Batches += 1;
        END

    IF (@lo < @upTo)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 2: pipeline flows -> vendor.Gaslytics_Pipeline_Flows (V1, rebuilt, G2 key)
    -- =================================================================================
    SET @TableName = 'vendor.Gaslytics_Pipeline_Flows';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(v.dlp_last_update))
        FROM vendor.Gaslytics_Pipeline_Flows AS v;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(a.ModifiedAtUtc)
        FROM Gaslytics.arm.PipelineFlows AS a;

    WHILE (@lo < @upTo AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            SET @hi = NULL;
            SET @first = NULL;

            -- P6c: the first and last stamp of the next @BatchRows rows the MERGE acts on (ties at @hi
            -- ride along below), so the re-read window behind the watermark is skipped, not merged.
            SELECT @first = MIN(b.ModifiedAtUtc),
                   @hi = MAX(b.ModifiedAtUtc)
                FROM (
                    SELECT TOP (@BatchRows) a.ModifiedAtUtc
                        FROM Gaslytics.arm.PipelineFlows AS a WITH (FORCESEEK (IX_PipelineFlows_ModifiedAtUtc (ModifiedAtUtc)))
                            -- P6d: arm is read through its stamp index only (see the header).
                            -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                            OUTER APPLY (
                                SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                       t.dlp_last_update AS Stamp
                                    FROM vendor.Gaslytics_Pipeline_Flows AS t WITH (FORCESEEK (1 (flowDate, dateFrequency, nominationCycle, pipelineId, componentPointId, locationTypeCode)))
                                    WHERE t.flowDate = a.FlowDate
                                      AND t.dateFrequency = a.DateFrequency
                                      AND t.nominationCycle = a.NominationCycle
                                      AND t.pipelineId = a.PipelineId
                                      AND t.componentPointId = a.ComponentPointId
                                      AND t.locationTypeCode = a.LocationTypeCode
                            ) AS tw
                        WHERE a.ModifiedAtUtc > @lo
                          AND a.ModifiedAtUtc <= @upTo
                          -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                          -- no or an older stamp, a tombstone whose row Mako still holds.
                          AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                               OR (a.IsDeleted = 1 AND tw.Found = 1))
                        ORDER BY a.ModifiedAtUtc
                ) AS b;

            IF (@hi IS NULL)
                BEGIN
                    SET @lo = @upTo;
                    BREAK;
                END

            DELETE FROM @MergeResults;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            WITH src AS (
                SELECT a.FlowDate,
                       a.DateFrequency,
                       a.NominationCycle,
                       a.PipelineId,
                       a.ComponentPointId,
                       a.LocationTypeCode,
                       CONVERT(DATETIME, SWITCHOFFSET(a.LastModifiedAt, '+00:00')) AS lastModifiedDate,
                       a.DateFrequencyDesc,
                       a.LegacyPointLogicPointId,
                       a.LegacyPointLogicLciId,
                       a.LegacyBentekPointId,
                       CAST(a.ComponentCreateDate AS DATETIME) AS componentCreateDate,
                       CAST(a.PipelineOperatorId AS NVARCHAR(150)) AS pipelineOperatorId,
                       a.PipelineOperatorName,
                       a.PipelineName,
                       a.PointName,
                       a.MeterTypePrimary,
                       a.MeterTypeIdPrimary,
                       a.MeterTypeIdSecondary,
                       a.MeterTypeSecondary,
                       a.LocationDescription,
                       a.LocationTypeId,
                       a.FlowDirection,
                       a.FlowDirectionCode,
                       a.FlowDirectionId,
                       a.Zone,
                       a.CompanyId,
                       a.ConnectingParty,
                       a.LocProp,
                       CASE a.PointIsActive WHEN 1 THEN N'True' WHEN 0 THEN N'False' END AS pointIsActive,
                       a.Domain,
                       a.DomainId,
                       a.RegionId,
                       a.Region,
                       a.SubregionId,
                       a.Subregion,
                       a.StateId,
                       a.State,
                       a.CountyId,
                       a.County,
                       a.ProducingArea,
                       a.ProducingAreaId,
                       CAST(a.Latitude AS FLOAT) AS latitude,
                       CAST(a.Longitude AS FLOAT) AS longitude,
                       CAST(a.DesignCapacity AS FLOAT) AS designCapacity,
                       a.Uom,
                       CAST(a.OperationalCapacity AS FLOAT) AS operationalCapacity,
                       CAST(a.ScheduledVolume AS FLOAT) AS scheduledVolume,
                       CAST(a.Utilization AS FLOAT) AS utilization,
                       a.BestAvailable,
                       a.IsDeleted,
                       a.ModifiedAtUtc
                    FROM Gaslytics.arm.PipelineFlows AS a WITH (FORCESEEK (IX_PipelineFlows_ModifiedAtUtc (ModifiedAtUtc)))
                        -- P6d: arm is read through its stamp index only (see the header).
                        -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                        OUTER APPLY (
                            SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                   t.dlp_last_update AS Stamp
                                FROM vendor.Gaslytics_Pipeline_Flows AS t WITH (FORCESEEK (1 (flowDate, dateFrequency, nominationCycle, pipelineId, componentPointId, locationTypeCode)))
                                WHERE t.flowDate = a.FlowDate
                                  AND t.dateFrequency = a.DateFrequency
                                  AND t.nominationCycle = a.NominationCycle
                                  AND t.pipelineId = a.PipelineId
                                  AND t.componentPointId = a.ComponentPointId
                                  AND t.locationTypeCode = a.LocationTypeCode
                        ) AS tw
                    WHERE a.ModifiedAtUtc >= @first
                      AND a.ModifiedAtUtc <= @hi
                      -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                      -- no or an older stamp, a tombstone whose row Mako still holds.
                      AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                           OR (a.IsDeleted = 1 AND tw.Found = 1))
            )
            MERGE INTO vendor.Gaslytics_Pipeline_Flows AS dst
            USING src
                ON  dst.flowDate = src.FlowDate
                AND dst.dateFrequency = src.DateFrequency
                AND dst.nominationCycle = src.NominationCycle
                AND dst.pipelineId = src.PipelineId
                AND dst.componentPointId = src.ComponentPointId
                AND dst.locationTypeCode = src.LocationTypeCode
            WHEN MATCHED AND src.IsDeleted = 1 THEN
                DELETE
            WHEN MATCHED AND src.IsDeleted = 0
                         AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ModifiedAtUtc) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.lastModifiedDate = src.lastModifiedDate,
                    dst.dateFrequencyDesc = src.DateFrequencyDesc,
                    dst.legacyPointLogicPointId = src.LegacyPointLogicPointId,
                    dst.legacyPointLogicLciId = src.LegacyPointLogicLciId,
                    dst.legacyBentekPointId = src.LegacyBentekPointId,
                    dst.componentCreateDate = src.componentCreateDate,
                    dst.pipelineOperatorId = src.pipelineOperatorId,
                    dst.pipelineOperatorName = src.PipelineOperatorName,
                    dst.pipelineName = src.PipelineName,
                    dst.pointName = src.PointName,
                    dst.meterTypePrimary = src.MeterTypePrimary,
                    dst.meterTypeIdPrimary = src.MeterTypeIdPrimary,
                    dst.meterTypeIdSecondary = src.MeterTypeIdSecondary,
                    dst.meterTypeSecondary = src.MeterTypeSecondary,
                    dst.locationDescription = src.LocationDescription,
                    dst.locationTypeId = src.LocationTypeId,
                    dst.flowDirection = src.FlowDirection,
                    dst.flowDirectionCode = src.FlowDirectionCode,
                    dst.flowDirectionId = src.FlowDirectionId,
                    dst.zone = src.Zone,
                    dst.companyId = src.CompanyId,
                    dst.connectingParty = src.ConnectingParty,
                    dst.locProp = src.LocProp,
                    dst.pointIsActive = src.pointIsActive,
                    dst.domain = src.Domain,
                    dst.domainId = src.DomainId,
                    dst.regionId = src.RegionId,
                    dst.region = src.Region,
                    dst.subregionId = src.SubregionId,
                    dst.subregion = src.Subregion,
                    dst.stateId = src.StateId,
                    dst.state = src.State,
                    dst.countyId = src.CountyId,
                    dst.county = src.County,
                    dst.producingArea = src.ProducingArea,
                    dst.producingAreaId = src.ProducingAreaId,
                    dst.latitude = src.latitude,
                    dst.longitude = src.longitude,
                    dst.designCapacity = src.designCapacity,
                    dst.uom = src.Uom,
                    dst.operationalCapacity = src.operationalCapacity,
                    dst.scheduledVolume = src.scheduledVolume,
                    dst.utilization = src.utilization,
                    dst.bestAvailable = src.BestAvailable,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0 THEN
                INSERT (RecordDate, API_Log_Id, flowDate, lastModifiedDate, dateFrequency, dateFrequencyDesc, nominationCycle,
                        legacyPointLogicPointId, legacyPointLogicLciId, legacyBentekPointId, componentPointId, componentCreateDate,
                        pipelineOperatorId, pipelineOperatorName, pipelineId, pipelineName, pointName, meterTypePrimary,
                        meterTypeIdPrimary, meterTypeIdSecondary, meterTypeSecondary, locationTypeCode, locationDescription,
                        locationTypeId, flowDirection, flowDirectionCode, flowDirectionId, zone, companyId, connectingParty,
                        locProp, pointIsActive, domain, domainId, regionId, region, subregionId, subregion, stateId, state,
                        countyId, county, producingArea, producingAreaId, latitude, longitude, designCapacity, uom,
                        operationalCapacity, scheduledVolume, utilization, bestAvailable,
                        dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.FlowDate, src.lastModifiedDate, src.DateFrequency, src.DateFrequencyDesc, src.NominationCycle,
                        src.LegacyPointLogicPointId, src.LegacyPointLogicLciId, src.LegacyBentekPointId, src.ComponentPointId, src.componentCreateDate,
                        src.pipelineOperatorId, src.PipelineOperatorName, src.PipelineId, src.PipelineName, src.PointName, src.MeterTypePrimary,
                        src.MeterTypeIdPrimary, src.MeterTypeIdSecondary, src.MeterTypeSecondary, src.LocationTypeCode, src.LocationDescription,
                        src.LocationTypeId, src.FlowDirection, src.FlowDirectionCode, src.FlowDirectionId, src.Zone, src.CompanyId, src.ConnectingParty,
                        src.LocProp, src.pointIsActive, src.Domain, src.DomainId, src.RegionId, src.Region, src.SubregionId, src.Subregion, src.StateId, src.State,
                        src.CountyId, src.County, src.ProducingArea, src.ProducingAreaId, src.latitude, src.longitude, src.designCapacity, src.Uom,
                        src.operationalCapacity, src.scheduledVolume, src.utilization, src.BestAvailable,
                        src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            -- P6d: look each row up in the target by its key; never scan it (see the header).
            OPTION (RECOMPILE, LOOP JOIN);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @lo = @hi;
            SET @Batches += 1;

            SET @Msg = CONCAT(N'DLP.merge_gaslytics: pipeline flows merged through ', CONVERT(CHAR(23), @hi, 121), N' UTC (batch ', @Batches, N').');
            RAISERROR(@Msg, 0, 1) WITH NOWAIT;
        END

    IF (@lo < @upTo)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 3: market balances (Daily only, O5) -> vendor.Gaslytics_Market_Balances.
    -- Last: the weekly refresh may restate millions of rows; it resumes across runs.
    -- =================================================================================
    SET @TableName = 'vendor.Gaslytics_Market_Balances';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(m.dlp_last_update))
        FROM vendor.Gaslytics_Market_Balances AS m;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(a.ModifiedAtUtc)
        FROM Gaslytics.arm.MarketBalances AS a
        WHERE a.DateFrequency = N'Daily';

    WHILE (@lo < @upTo AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            SET @hi = NULL;
            SET @first = NULL;

            -- P6c: the first and last stamp of the next @BatchRows rows the MERGE acts on (ties at @hi
            -- ride along below), so the re-read window behind the watermark is skipped, not merged.
            SELECT @first = MIN(b.ModifiedAtUtc),
                   @hi = MAX(b.ModifiedAtUtc)
                FROM (
                    SELECT TOP (@BatchRows) a.ModifiedAtUtc
                        FROM Gaslytics.arm.MarketBalances AS a WITH (FORCESEEK (IX_MarketBalances_ModifiedAtUtc (ModifiedAtUtc)))
                            -- P6d: arm is read through its stamp index only (see the header).
                            -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                            OUTER APPLY (
                                SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                       t.dlp_last_update AS Stamp
                                    FROM vendor.Gaslytics_Market_Balances AS t WITH (FORCESEEK (1 (flowDate, dateFrequency, geographyPovId, concept, category, rowOrderRanking)))
                                    WHERE t.flowDate = a.FlowDate
                                      AND t.dateFrequency = a.DateFrequency
                                      AND t.geographyPovId = a.GeographyPovId
                                      AND t.concept = a.Concept
                                      AND t.category = a.Category
                                      AND t.rowOrderRanking = a.RowOrderRanking
                            ) AS tw
                        WHERE a.ModifiedAtUtc > @lo
                          AND a.ModifiedAtUtc <= @upTo
                          AND a.DateFrequency = N'Daily'
                          -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                          -- no or an older stamp, a tombstone whose row Mako still holds.
                          AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                               OR (a.IsDeleted = 1 AND tw.Found = 1))
                        ORDER BY a.ModifiedAtUtc
                ) AS b;

            IF (@hi IS NULL)
                BEGIN
                    SET @lo = @upTo;
                    BREAK;
                END

            DELETE FROM @MergeResults;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            WITH src AS (
                SELECT a.FlowDate,
                       a.DateFrequency,
                       a.GeographyPovId,
                       a.Concept,
                       a.Category,
                       a.RowOrderRanking,
                       CONVERT(DATETIME, SWITCHOFFSET(a.LastModifiedAt, '+00:00')) AS lastModifiedDate,
                       a.DateFrequencyDesc,
                       a.Domain,
                       a.DomainId,
                       a.Region,
                       a.RegionId,
                       a.Subregion,
                       a.SubregionId,
                       a.GeographyType,
                       a.GeographyPov,
                       a.ModelId,
                       a.Uom,
                       CAST(a.Value AS FLOAT) AS value,
                       a.IsDeleted,
                       a.ModifiedAtUtc
                    FROM Gaslytics.arm.MarketBalances AS a WITH (FORCESEEK (IX_MarketBalances_ModifiedAtUtc (ModifiedAtUtc)))
                        -- P6d: arm is read through its stamp index only (see the header).
                        -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                        OUTER APPLY (
                            SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                   t.dlp_last_update AS Stamp
                                FROM vendor.Gaslytics_Market_Balances AS t WITH (FORCESEEK (1 (flowDate, dateFrequency, geographyPovId, concept, category, rowOrderRanking)))
                                WHERE t.flowDate = a.FlowDate
                                  AND t.dateFrequency = a.DateFrequency
                                  AND t.geographyPovId = a.GeographyPovId
                                  AND t.concept = a.Concept
                                  AND t.category = a.Category
                                  AND t.rowOrderRanking = a.RowOrderRanking
                        ) AS tw
                    WHERE a.ModifiedAtUtc >= @first
                      AND a.ModifiedAtUtc <= @hi
                      AND a.DateFrequency = N'Daily'
                      -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                      -- no or an older stamp, a tombstone whose row Mako still holds.
                      AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                           OR (a.IsDeleted = 1 AND tw.Found = 1))
            )
            MERGE INTO vendor.Gaslytics_Market_Balances AS dst
            USING src
                ON  dst.flowDate = src.FlowDate
                AND dst.dateFrequency = src.DateFrequency
                AND dst.geographyPovId = src.GeographyPovId
                AND dst.concept = src.Concept
                AND dst.category = src.Category
                AND dst.rowOrderRanking = src.RowOrderRanking
            WHEN MATCHED AND src.IsDeleted = 1 THEN
                DELETE
            WHEN MATCHED AND src.IsDeleted = 0
                         AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ModifiedAtUtc) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.lastModifiedDate = src.lastModifiedDate,
                    dst.dateFrequencyDesc = src.DateFrequencyDesc,
                    dst.domain = src.Domain,
                    dst.domainId = src.DomainId,
                    dst.region = src.Region,
                    dst.regionId = src.RegionId,
                    dst.subregion = src.Subregion,
                    dst.subregionId = src.SubregionId,
                    dst.geographyType = src.GeographyType,
                    dst.geographyPov = src.GeographyPov,
                    dst.modelId = src.ModelId,
                    dst.uom = src.Uom,
                    dst.value = src.value,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0 THEN
                INSERT (RecordDate, API_Log_Id, flowDate, lastModifiedDate, dateFrequency, dateFrequencyDesc,
                        domain, domainId, region, regionId, subregion, subregionId, geographyType, geographyPov, geographyPovId,
                        modelId, concept, category, rowOrderRanking, uom, value,
                        dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.FlowDate, src.lastModifiedDate, src.DateFrequency, src.DateFrequencyDesc,
                        src.Domain, src.DomainId, src.Region, src.RegionId, src.Subregion, src.SubregionId, src.GeographyType, src.GeographyPov, src.GeographyPovId,
                        src.ModelId, src.Concept, src.Category, src.RowOrderRanking, src.Uom, src.value,
                        src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action)
            -- P6d: look each row up in the target by its key; never scan it (see the header).
            OPTION (RECOMPILE, LOOP JOIN);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SET @lo = @hi;
            SET @Batches += 1;
        END

    IF (@lo < @upTo)
        BEGIN
            SET @Pending = 1;
        END

    EXEC sp_releaseapplock @Resource = N'DLP.merge_gaslytics', @LockOwner = 'Session';

    IF (@Pending = 0)
        BEGIN
            SET @CaughtUp = 1;
            PRINT CONCAT('DLP.merge_gaslytics: caught up (', @Batches, ' batch(es)).');
        END
    ELSE
        BEGIN
            SET @CaughtUp = 0;
            PRINT CONCAT('DLP.merge_gaslytics: NOT caught up - the ', @MaxSeconds, ' s budget ran out after ', @Batches,
                         ' batch(es). The next run resumes from the watermark.');
        END

    END TRY
    BEGIN CATCH
        -- Roll back first (with XACT_ABORT ON the transaction is doomed), release the lock,
        -- then re-raise to the caller: the chain logs it as this step's failure.
        IF (XACT_STATE() <> 0)
            BEGIN
                ROLLBACK TRANSACTION;
            END

        IF (APPLOCK_MODE('public', N'DLP.merge_gaslytics', 'Session') <> 'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_gaslytics', @LockOwner = 'Session';
            END;

        THROW;
    END CATCH
END;
GO

SET NOEXEC OFF;
GO
