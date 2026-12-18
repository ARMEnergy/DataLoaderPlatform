USE [Mako];
GO

-- =====================================================================================
-- PG-H2 - Mako: DLP.merge_pge (PGE design §9.1-§9.4, PG1, PG5, PG6; shared contract SoCalGas
-- §9.3, §9.4, §9.6; P6, R2, R4)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads PGE.arm read-only). 🔒 PROD write: owner only.
-- NUMBERING        Numbered after 004 to sit with this loader's scripts, but NOT run with 001-004:
--                  it runs at the cutover, after the Mako hotfixes it depends on (ORDER below).
-- ORDER (§10)      Step 7, AFTER the shared SH1-SH3 (refuses without marker DLP_OF_SH3) and after
--                  PG-H1. The core.AdditionalProcesses row (registered Enabled = 0, ProcessOrder 1,
--                  by sql/Core/hotfixes/2026-12-16_AddPGE.sql) is enabled at the switch (step 8),
--                  after API_Info 8-11 are inactive, PG-H3 has archived sources 7 and 9, and the
--                  manual catch-up printed "caught up".
-- WHAT IT CHANGES  CREATE OR ALTER PROCEDURE DLP.merge_pge. Nothing else.
--
-- ISOLATION (SoCalGas §9.3) - the proc can never touch SoCalGas's rows (sources 1, 4, 5) or the
-- dead PG&E sources 2/3:
--   1. it resolves its FOUR source names to ids and THROWs 51710 unless all four resolve;
--   2. every target is a CTE filtered to the part's two owned SourceIds AND the batch's
--      (SourceId, ReportDate) scopes, so NOT MATCHED BY SOURCE cannot reach another source/day;
--   3. every source row's resolved SourceId must equal its batch scope's (THROW 51711);
--   4. each batch transaction holds sp_getapplock 'Mako.vendor.Operations_Forecast' (Exclusive,
--      Transaction, 60 s; THROW 51712), shared with DLP.merge_socalgas; a Session applock
--      'DLP.merge_pge' (timeout 0) makes a second caller PRINT and skip;
--   5. each part's watermark is MAX(dlp_last_update) over ITS OWN SourceIds only.
-- LOOKUPS: names come from the views and resolve by join; never inserted (51710 lists any miss).
--
-- PART A, actuals (sources 7, 9: ADOPTED, one vintage per gas day). Base: PGE.arm.ActualValue.
--   @lo = MAX(dlp_last_update) over 7 and 9 - @LookbackMinutes; @upTo = MAX(ModifiedAtUtc).
--   ELIGIBILITY (PG6): only gas days <= @Cutoff = Pacific today - @MinAgeDays (2) are written
--   (Pacific today from AT TIME ZONE 'Pacific Standard Time', US rule verified on Mako, PGE §13a
--   item 11). Touched = (a) eligible (endpoint, gas day) stamped in (@lo, @upTo], PLUS (b) a
--   bounded sweep of gas days in [@Cutoff - 12, @Cutoff] whose Mako scope is missing or older than
--   the arm day stamp (a day stamped while still ineligible falls behind the watermark; the sweep
--   picks it up the day it becomes eligible). Walked by (day stamp, source, gas day) (R2),
--   @MaxScopes per batch. Per batch, ONE transaction: delete exact duplicates (lowest Id kept;
--   defensive, PGE §13a item 8), refuse a non-identical duplicate key (51713), then MERGE target
--   (SourceId IN (S7, S9) AND (SourceId, ReportDate) in batch) USING vw_Mako_Actual ON
--   (SourceId, ReportDate, GroupId, CategoryId, OperationId, CategoryDate):
--     MATCHED AND (conduit NULL OR conduit < ScopeStamp) -> UPDATE (legacy rows adopted, IsDLP
--       0 -> 1, API_Log_Id kept as provenance); NOT MATCHED BY TARGET -> INSERT;
--     NOT MATCHED BY SOURCE -> DELETE (e.g. the legacy Balancing Gas / PG&E Total Gas in Storage
--       row of the pre-2026-09-14 template, PG4, and legacy placeholder zeros).
-- PART B, forecasts (sources 6, 8: LIVE-ONLY, one vintage per issue day). Base:
--   PGE.arm.ForecastVersion. Issue days stamped in (@lo, @upTo], ONLY above each source's legacy
--   floor (ReportDate > MAX(ReportDate WHERE IsDLP = 0), X2); mirror (SourceId, issue day) from
--   vw_Mako_Forecast with the same three clauses. Placeholders are not in the view, so the
--   forecast inventory zeros are never written (PG5).
-- THE STAMP RULE: arm stamps only on a change; both sides DATETIME2(3): exact.
-- One conduit.Loader_Log row per batch ('PGE', 'vendor.Operations_Forecast').
--
-- BUDGET  @MaxSeconds 300 per call. The switch catch-up (~4,370 gas days x <= 47 rows) is a MANUAL
--   run by the owner (§10 step 8), repeated until it prints "caught up":
--       EXEC Mako.DLP.merge_pge @MaxSeconds = 1800;
-- ERRORS  51710 unresolved name / owned sources, 51711 foreign SourceId, 51712 table applock,
--   51713 non-identical duplicate key, 51714 rows without a vintage (IsDLP NULL: SH2 incomplete;
--   API_Log_Id set with VintageAt NULL: an unpatched legacy writer), 51715 PG-H3 has not archived the
--   legacy rows of sources 7 and 9 yet (no marker DLP_OF_PG_H3; archive before adopt, X4). Re-thrown:
--   ADDPROC_FAILED and the failure email; the loader's own success is never changed.
-- @CaughtUp  Optional, LAST parameter, BIT = NULL OUTPUT (added 2026-12-18 for the switch
--   script hotfixes/2026-12-18_MakoPgeSwitchDlpOn.sql, which loops on it):
--     1    = the proc caught up (exactly where it PRINTs "caught up");
--     0    = it stopped with work left (the @MaxSeconds budget ran out);
--     NULL = it did nothing, because another session holds the applock 'DLP.merge_pge' (it is
--            reset to NULL on entry, so a value passed in never survives a skip).
--   An error is still THROWn, so OUTPUT is not returned then. Callers passing no parameters
--   (core.AdditionalProcesses runs the bare name) behave exactly as before.
-- REVERT  Disable the step first, then DROP PROCEDURE DLP.merge_pge; (a new object). Rollback of the
--         feeds is PGE §9.7.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions (read-only). A refusal sets NOEXEC ON: the CREATE below compiles but does not run.
-- -------------------------------------------------------------------------------------
DROP TABLE IF EXISTS #DLP_GrantsBefore;

CREATE TABLE #DLP_GrantsBefore
(
    Class          TINYINT       NOT NULL,
    MajorId        INT           NOT NULL,
    MinorId        INT           NOT NULL,
    GranteeId      INT           NOT NULL,
    PermissionName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    State          CHAR(1)       COLLATE DATABASE_DEFAULT NOT NULL
);

INSERT INTO #DLP_GrantsBefore (Class, MajorId, MinorId, GranteeId, PermissionName, State)
    SELECT p.class, p.major_id, p.minor_id, p.grantee_principal_id, p.permission_name, p.state
        FROM sys.database_permissions AS p
        WHERE p.class = 3
          AND p.major_id IN (SCHEMA_ID(N'vendor'), SCHEMA_ID(N'DLP'));

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX),
        @BadCount INT;

IF (NOT EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_SH3'
    ))
    BEGIN
        SET @Problems += N' The shared SH1-SH3 have not completed (no marker DLP_OF_SH3; run them from sql/SoCalGas/hotfixes/).';
    END

IF (NOT EXISTS (
        SELECT 1
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND c.name = N'dlp_last_update'
              AND TYPE_NAME(c.user_type_id) = N'datetime2'
              AND c.scale = 3
    )
    OR (
            SELECT COUNT(*)
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'vendor.Operations_Forecast')
                  AND name IN (N'IX_Operations_Forecast_SourceConduit', N'IX_Operations_Forecast_Scope', N'UX_Operations_Forecast_DLP')
        ) <> 3)
    BEGIN
        SET @Problems += N' The SH1 columns (dlp_last_update DATETIME2(3)) or the three SH3 indexes are missing.';
    END

IF (DB_ID(N'PGE') IS NULL
    OR OBJECT_ID(N'PGE.arm.vw_Mako_Actual', N'V') IS NULL
    OR OBJECT_ID(N'PGE.arm.vw_Mako_Forecast', N'V') IS NULL
    OR OBJECT_ID(N'PGE.arm.ActualValue', N'U') IS NULL
    OR OBJECT_ID(N'PGE.arm.ForecastVersion', N'U') IS NULL)
    BEGIN
        SET @Problems += N' Database PGE or its arm tables / views are missing (run sql/PGE/001-003).';
    END

IF (SCHEMA_ID(N'DLP') IS NULL
    OR OBJECT_ID(N'conduit.usp_Log_Loader_Results', N'P') IS NULL
    OR TYPE_ID(N'conduit.Merge_Results') IS NULL)
    BEGIN
        SET @Problems += N' Schema DLP, conduit.usp_Log_Loader_Results or conduit.Merge_Results is missing.';
    END

IF ((
        SELECT COUNT(*)
            FROM vendor.Operations_Forecast_Source
            WHERE Name IN ('PG&E Storage Activity Forecast', 'PG&E Storage Activity Actual',
                           'PG&E Supply & Demand Forecast', 'PG&E Supply & Demand Actual')
    ) <> 4)
    BEGIN
        SET @Problems += N' The four PG&E source names do not all resolve in vendor.Operations_Forecast_Source.';
    END

-- The three DLP columns the merge writes, on EVERY Mako table it writes, typed as the hotfix that adds
-- them creates them (none exists in production until that hotfix has run). Lists each missing or
-- mistyped table.column with the hotfix that adds it.
SELECT @Bad = STRING_AGG(CAST(CONCAT(t.TableName, N'.', n.ColumnName, CASE WHEN c.column_id IS NOT NULL THEN CONCAT(N' is ', a.TypeName) END,
                                     N' (', t.AddedBy, N')') AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY t.AddedBy, t.TableName, n.ColumnName),
       @BadCount = COUNT(*)
    FROM (
        VALUES (N'vendor.Operations_Forecast', N'SH1: sql/SoCalGas/hotfixes/2026-12-16_MakoOperationsForecastShared1_Schema.sql')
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
        RAISERROR(N'PG-H2 refused, nothing changed. This script runs at the switch, after its Mako hotfixes, not with 001-004. Any ''Invalid column name'' errors that follow are SQL Server compiling the skipped procedure; it is NOT created. Problems:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

-- Writers of a table with a filtered index need QUOTED_IDENTIFIER and ANSI_NULLS ON (captured here).
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER PROCEDURE DLP.merge_pge
    @MaxScopes       INT = 500,   -- touched (source, day) scopes per transaction
    @MaxSeconds      INT = 300,   -- stop starting new batches after this
    @LookbackMinutes INT = 60,    -- re-read window behind each Mako watermark
    @MinAgeDays      INT = 2,     -- PG6: actuals reach Mako from gas day D-2 (Pacific)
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
            @LoaderName VARCHAR(150) = 'PGE',
            @TableName  VARCHAR(150) = 'vendor.Operations_Forecast',
            @S6         SMALLINT,
            @S7         SMALLINT,
            @S8         SMALLINT,
            @S9         SMALLINT,
            @Owned      INT,
            @Floor6     DATE,
            @Floor8     DATE,
            @Cutoff     DATE,
            @lo         DATETIME2(3),
            @lo2        DATETIME2(3),
            @upTo       DATETIME2(3),
            @cStamp     DATETIME2(3),
            @cSource    SMALLINT,
            @cDay       DATE,
            @PartDone   BIT,
            @lock       INT,
            @tlock      INT,
            @Batches    INT          = 0,
            @Pending    BIT          = 0,
            @Bad        NVARCHAR(2000),
            @Msg        NVARCHAR(2048);

    -- Touched (source, day) scopes of the current part, and the current batch.
    DECLARE @Days TABLE
    (
        SourceId SMALLINT     NOT NULL,
        Endpoint VARCHAR(12)  NOT NULL,
        Day      DATE         NOT NULL,
        DayStamp DATETIME2(3) NOT NULL,
        PRIMARY KEY (SourceId, Day),
        UNIQUE (DayStamp, SourceId, Day)
    );

    DECLARE @Batch TABLE
    (
        SourceId SMALLINT     NOT NULL,
        Endpoint VARCHAR(12)  NOT NULL,
        Day      DATE         NOT NULL,
        DayStamp DATETIME2(3) NOT NULL,
        PRIMARY KEY (SourceId, Day)
    );

    DECLARE @Src TABLE
    (
        ScopeSourceId  SMALLINT          NOT NULL,   -- the batch scope's own source
        SourceName     VARCHAR(150)      NOT NULL,
        GroupName      VARCHAR(150)      NOT NULL,
        CategoryName   VARCHAR(150)      NOT NULL,
        OperationName  VARCHAR(150)      NOT NULL,
        SourceId       SMALLINT          NULL,
        GroupId        SMALLINT          NULL,
        CategoryId     SMALLINT          NULL,
        OperationId    SMALLINT          NULL,
        ReportDate     DATE              NOT NULL,
        VintageAt      DATETIMEOFFSET(0) NOT NULL,
        CategoryDate   DATE              NOT NULL,
        OperationValue FLOAT             NULL,
        ScopeStamp     DATETIME2(3)      NOT NULL
    );

    IF (@MaxScopes IS NULL OR @MaxScopes < 1)
        BEGIN
            SET @MaxScopes = 500;
        END

    IF (@MaxSeconds IS NULL OR @MaxSeconds < 1)
        BEGIN
            SET @MaxSeconds = 300;
        END

    IF (@LookbackMinutes IS NULL OR @LookbackMinutes < 0)
        BEGIN
            SET @LookbackMinutes = 60;
        END

    IF (@MinAgeDays IS NULL OR @MinAgeDays < 0)
        BEGIN
            SET @MinAgeDays = 2;
        END

    EXEC @lock = sp_getapplock @Resource = N'DLP.merge_pge', @LockMode = 'Exclusive',
                               @LockOwner = 'Session', @LockTimeout = 0;

    IF (@lock < 0)
        BEGIN
            PRINT 'DLP.merge_pge is already running in another session; skipped.';
            RETURN;
        END

    BEGIN TRY

    -- ---- archive before adopt (X4) -------------------------------------------------------------
    -- Sources 7 and 9 are ADOPTED: the merge overwrites and deletes legacy rows. Until PG-H3 has copied
    -- them to vendor.Operations_Forecast_Archive (marker DLP_OF_PG_H3), an early-enabled step or a
    -- manual catch-up would destroy the originals and make PG-H3 refuse forever. Refuse before any read.
    IF (NOT EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
                  AND ep.minor_id = 0
                  AND ep.name = N'DLP_OF_PG_H3'
        ))
        BEGIN
            THROW 51715, N'DLP.merge_pge: PG-H3 (archive of the legacy rows of sources 7 and 9) has not run (no marker DLP_OF_PG_H3). Nothing changed. Run PG-H3 at the switch, then enable the step.', 1;
        END

    -- ---- the owned set, by name -------------------------------------------------------------
    SELECT @S6 = MAX(CASE WHEN s.Name = 'PG&E Storage Activity Forecast' THEN s.Id END),
           @S7 = MAX(CASE WHEN s.Name = 'PG&E Storage Activity Actual' THEN s.Id END),
           @S8 = MAX(CASE WHEN s.Name = 'PG&E Supply & Demand Forecast' THEN s.Id END),
           @S9 = MAX(CASE WHEN s.Name = 'PG&E Supply & Demand Actual' THEN s.Id END),
           @Owned = COUNT(DISTINCT s.Id)
        FROM vendor.Operations_Forecast_Source AS s
        WHERE s.Name IN ('PG&E Storage Activity Forecast', 'PG&E Storage Activity Actual',
                         'PG&E Supply & Demand Forecast', 'PG&E Supply & Demand Actual');

    IF (@Owned <> 4 OR @S6 IS NULL OR @S7 IS NULL OR @S8 IS NULL OR @S9 IS NULL)
        BEGIN
            THROW 51710, N'DLP.merge_pge: the four PG&E source names do not resolve to four ids in vendor.Operations_Forecast_Source.', 1;
        END

    -- Every legacy row of the owned sources must carry its vintage; otherwise the floors are wrong.
    -- IsDLP has DEFAULT (0) since SH1, so a legacy writer WITHOUT the SH1 patch inserts IsDLP = 0 with
    -- no vintage columns at all: that is the second probe (ReportDate IS NULL too, which an unpatched
    -- writer also leaves NULL, keeps it to seeks on IX_Operations_Forecast_Scope instead of a scan).
    IF (EXISTS (
            SELECT 1
                FROM vendor.Operations_Forecast AS t
                WHERE t.SourceId IN (@S6, @S7, @S8, @S9)
                  AND t.IsDLP IS NULL
        )
        OR EXISTS (
            SELECT 1
                FROM vendor.Operations_Forecast AS t
                WHERE t.SourceId IN (@S6, @S7, @S8, @S9)
                  AND t.IsDLP = 0
                  AND t.ReportDate IS NULL
                  AND t.VintageAt IS NULL
                  AND t.API_Log_Id IS NOT NULL
        ))
        BEGIN
            THROW 51714, N'DLP.merge_pge: rows of sources 6-9 without a vintage exist (IsDLP NULL: SH2 incomplete; or API_Log_Id set with VintageAt NULL: a legacy proc without the SH1 patch wrote them). Nothing changed.', 1;
        END

    -- Legacy-overlap floors of the live-only forecast sources (X2): one seek each.
    SELECT @Floor6 = MAX(t.ReportDate)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S6
          AND t.IsDLP = 0;

    SELECT @Floor8 = MAX(t.ReportDate)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S8
          AND t.IsDLP = 0;

    SET @Floor6 = ISNULL(@Floor6, '0001-01-01');
    SET @Floor8 = ISNULL(@Floor8, '0001-01-01');

    SET @Cutoff = DATEADD(DAY, -@MinAgeDays, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pacific Standard Time' AS DATE));

    -- =================================================================================
    -- Part A: actuals -> sources 7 (storage) and 9 (supply & demand), adopted.
    -- =================================================================================
    SELECT @lo = MAX(t.dlp_last_update)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S7;

    SELECT @lo2 = MAX(t.dlp_last_update)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S9;

    IF (@lo2 > @lo OR @lo IS NULL)
        BEGIN
            SET @lo = @lo2;
        END

    SET @lo = ISNULL(DATEADD(MINUTE, -@LookbackMinutes, @lo), '1900-01-01');

    SELECT @upTo = MAX(a.ModifiedAtUtc)
        FROM PGE.arm.ActualValue AS a;

    DELETE FROM @Days;

    -- (a) eligible days stamped in (@lo, @upTo]
    INSERT INTO @Days (SourceId, Endpoint, Day, DayStamp)
        SELECT CASE a.Endpoint WHEN 'storage' THEN @S7 ELSE @S9 END, a.Endpoint, a.GasDay, MAX(a.ModifiedAtUtc)
            FROM PGE.arm.ActualValue AS a
            WHERE a.ModifiedAtUtc > @lo
              AND a.ModifiedAtUtc <= @upTo
              AND a.GasDay <= @Cutoff
            GROUP BY a.Endpoint, a.GasDay;

    -- (b) the bounded eligibility sweep: [@Cutoff - 12, @Cutoff], Mako scope missing or older.
    INSERT INTO @Days (SourceId, Endpoint, Day, DayStamp)
        SELECT x.SourceId, x.Endpoint, x.GasDay, x.DayStamp
            FROM (
                SELECT CASE a.Endpoint WHEN 'storage' THEN @S7 ELSE @S9 END AS SourceId, a.Endpoint, a.GasDay,
                       MAX(a.ModifiedAtUtc) AS DayStamp,
                       MAX(CASE WHEN a.IsDeleted = 0 AND a.IsPlaceholder = 0 AND a.Value IS NOT NULL THEN 1 ELSE 0 END) AS HasRows
                    FROM PGE.arm.ActualValue AS a
                    WHERE a.GasDay BETWEEN DATEADD(DAY, -12, @Cutoff) AND @Cutoff
                    GROUP BY a.Endpoint, a.GasDay
            ) AS x
            WHERE x.DayStamp <= @upTo
              AND NOT EXISTS (
                    SELECT 1
                        FROM @Days AS d
                        WHERE d.SourceId = x.SourceId
                          AND d.Day = x.GasDay
                  )
              AND NOT EXISTS (
                    SELECT 1
                        FROM vendor.Operations_Forecast AS t
                        WHERE t.SourceId = x.SourceId
                          AND t.ReportDate = x.GasDay
                          AND t.dlp_last_update >= x.DayStamp
                  )
              AND (   x.HasRows = 1
                   OR EXISTS (
                        SELECT 1
                            FROM vendor.Operations_Forecast AS t
                            WHERE t.SourceId = x.SourceId
                              AND t.ReportDate = x.GasDay
                      ));

    SET @cStamp = '0001-01-01';
    SET @cSource = 0;
    SET @cDay = '0001-01-01';
    SET @PartDone = 0;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            DELETE FROM @Batch;

            INSERT INTO @Batch (SourceId, Endpoint, Day, DayStamp)
                SELECT TOP (@MaxScopes) d.SourceId, d.Endpoint, d.Day, d.DayStamp
                    FROM @Days AS d
                    WHERE d.DayStamp > @cStamp
                       OR (d.DayStamp = @cStamp AND d.SourceId > @cSource)
                       OR (d.DayStamp = @cStamp AND d.SourceId = @cSource AND d.Day > @cDay)
                    ORDER BY d.DayStamp, d.SourceId, d.Day;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @PartDone = 1;
                    BREAK;
                END

            DELETE FROM @MergeResults;
            DELETE FROM @Src;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            EXEC @tlock = sp_getapplock @Resource = N'Mako.vendor.Operations_Forecast', @LockMode = 'Exclusive',
                                        @LockOwner = 'Transaction', @LockTimeout = 60000;

            IF (@tlock < 0)
                BEGIN
                    THROW 51712, N'DLP.merge_pge: the shared Mako.vendor.Operations_Forecast applock was not granted within 60 s (DLP.merge_socalgas holds it?). Nothing in this batch changed.', 1;
                END

            INSERT INTO @Src (ScopeSourceId, SourceName, GroupName, CategoryName, OperationName, ReportDate, VintageAt,
                              CategoryDate, OperationValue, ScopeStamp)
                SELECT b.SourceId, v.SourceName, v.GroupName, v.CategoryName, v.OperationName, v.ReportDate, v.VintageAt,
                       v.CategoryDate, v.OperationValue, v.ScopeStamp
                    FROM PGE.arm.vw_Mako_Actual AS v
                        JOIN @Batch AS b
                            ON  b.Endpoint = v.Endpoint
                            AND b.Day = v.ReportDate;

            UPDATE s
                SET s.SourceId = so.Id,
                    s.GroupId = g.Id,
                    s.CategoryId = c.Id,
                    s.OperationId = o.Id
                FROM @Src AS s
                    LEFT JOIN vendor.Operations_Forecast_Source AS so
                        ON so.Name = s.SourceName
                    LEFT JOIN vendor.Operations_Forecast_Group AS g
                        ON g.Name = s.GroupName
                    LEFT JOIN vendor.Operations_Forecast_Category AS c
                        ON c.Name = s.CategoryName
                    LEFT JOIN vendor.Operations_Forecast_Operation AS o
                        ON o.Name = s.OperationName;

            SELECT @Bad = STRING_AGG(CAST(u.Name AS NVARCHAR(MAX)), N'; ')
                FROM (
                    SELECT DISTINCT CASE
                                        WHEN s.SourceId IS NULL THEN CONCAT(N'Source: ', s.SourceName)
                                        WHEN s.GroupId IS NULL THEN CONCAT(N'Group: ', s.GroupName)
                                        WHEN s.CategoryId IS NULL THEN CONCAT(N'Category: ', s.CategoryName)
                                        ELSE CONCAT(N'Operation: ', s.OperationName)
                                    END AS Name
                        FROM @Src AS s
                        WHERE s.SourceId IS NULL
                           OR s.GroupId IS NULL
                           OR s.CategoryId IS NULL
                           OR s.OperationId IS NULL
                ) AS u;

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'DLP.merge_pge: unresolved Mako name(s) - add them with an owner seed hotfix: ', LEFT(@Bad, 1500));
                    THROW 51710, @Msg, 1;
                END

            IF (EXISTS (
                    SELECT 1
                        FROM @Src AS s
                        WHERE s.SourceId <> s.ScopeSourceId
                           OR s.SourceId NOT IN (@S7, @S9)
                ))
                BEGIN
                    THROW 51711, N'DLP.merge_pge: an actual source row resolved to a SourceId other than its scope''s (7 / 9). Nothing in this batch changed.', 1;
                END

            ;WITH dup AS (
                SELECT t.Id,
                       ROW_NUMBER() OVER (PARTITION BY t.SourceId, t.ReportDate, t.GroupId, t.SubgroupId, t.CategoryId, t.OperationId, t.CategoryDate, t.OperationValue
                                          ORDER BY t.Id) AS rn
                    FROM vendor.Operations_Forecast AS t
                    WHERE t.SourceId IN (@S7, @S9)
                      AND EXISTS (
                            SELECT 1
                                FROM @Batch AS b
                                WHERE b.SourceId = t.SourceId
                                  AND b.Day = t.ReportDate
                          )
            )
            DELETE FROM dup
                WHERE rn > 1;

            IF (EXISTS (
                    SELECT 1
                        FROM vendor.Operations_Forecast AS t
                        WHERE t.SourceId IN (@S7, @S9)
                          AND EXISTS (
                                SELECT 1
                                    FROM @Batch AS b
                                    WHERE b.SourceId = t.SourceId
                                      AND b.Day = t.ReportDate
                              )
                        GROUP BY t.SourceId, t.ReportDate, t.GroupId, t.CategoryId, t.OperationId, t.CategoryDate
                        HAVING COUNT(*) > 1
                ))
                BEGIN
                    THROW 51713, N'DLP.merge_pge: an actual gas day holds two different values for one key (never seen, PGE §13a item 8); inspect it. Nothing in this batch changed.', 1;
                END

            ;WITH dst AS (
                SELECT t.*
                    FROM vendor.Operations_Forecast AS t
                    WHERE t.SourceId IN (@S7, @S9)
                      AND EXISTS (
                            SELECT 1
                                FROM @Batch AS b
                                WHERE b.SourceId = t.SourceId
                                  AND b.Day = t.ReportDate
                          )
            ),
            src AS (
                SELECT s.SourceId, s.GroupId, s.CategoryId, s.OperationId, s.ReportDate, s.VintageAt, s.CategoryDate,
                       s.OperationValue, s.ScopeStamp
                    FROM @Src AS s
            )
            MERGE INTO dst
            USING src
                ON  dst.SourceId = src.SourceId
                AND dst.ReportDate = src.ReportDate
                AND dst.GroupId = src.GroupId
                AND dst.CategoryId = src.CategoryId
                AND dst.OperationId = src.OperationId
                AND dst.CategoryDate = src.CategoryDate
            WHEN MATCHED AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ScopeStamp) THEN
                UPDATE SET
                    dst.OperationValue = src.OperationValue,
                    dst.VintageAt = src.VintageAt,
                    dst.ReportHour = NULL,
                    dst.dlp_last_update = src.ScopeStamp,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET THEN
                INSERT (API_Log_Id, SourceId, GroupId, SubgroupId, CategoryId, CategoryDate, OperationId, OperationValue,
                        ReportDate, ReportHour, VintageAt, dlp_last_update, update_timestamp, IsDLP)
                VALUES (NULL, src.SourceId, src.GroupId, NULL, src.CategoryId, src.CategoryDate, src.OperationId, src.OperationValue,
                        src.ReportDate, NULL, src.VintageAt, src.ScopeStamp, @now, 1)
            WHEN NOT MATCHED BY SOURCE THEN
                DELETE
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cStamp = b.DayStamp,
                           @cSource = b.SourceId,
                           @cDay = b.Day
                FROM @Batch AS b
                ORDER BY b.DayStamp DESC, b.SourceId DESC, b.Day DESC;

            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part B: forecasts -> sources 6 (storage) and 8 (supply & demand), live-only.
    -- =================================================================================
    SET @lo = NULL;
    SET @lo2 = NULL;
    SET @upTo = NULL;

    SELECT @lo = MAX(t.dlp_last_update)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S6;

    SELECT @lo2 = MAX(t.dlp_last_update)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S8;

    IF (@lo2 > @lo OR @lo IS NULL)
        BEGIN
            SET @lo = @lo2;
        END

    SET @lo = ISNULL(DATEADD(MINUTE, -@LookbackMinutes, @lo), '1900-01-01');

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM PGE.arm.ForecastVersion AS v;

    DELETE FROM @Days;

    INSERT INTO @Days (SourceId, Endpoint, Day, DayStamp)
        SELECT CASE v.Endpoint WHEN 'storage' THEN @S6 ELSE @S8 END, v.Endpoint, v.IssueDate, MAX(v.ModifiedAtUtc)
            FROM PGE.arm.ForecastVersion AS v
            WHERE v.ModifiedAtUtc > @lo
              AND v.ModifiedAtUtc <= @upTo
              AND v.IssueDate > CASE v.Endpoint WHEN 'storage' THEN @Floor6 ELSE @Floor8 END
            GROUP BY v.Endpoint, v.IssueDate;

    SET @cStamp = '0001-01-01';
    SET @cSource = 0;
    SET @cDay = '0001-01-01';
    SET @PartDone = 0;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            DELETE FROM @Batch;

            INSERT INTO @Batch (SourceId, Endpoint, Day, DayStamp)
                SELECT TOP (@MaxScopes) d.SourceId, d.Endpoint, d.Day, d.DayStamp
                    FROM @Days AS d
                    WHERE d.DayStamp > @cStamp
                       OR (d.DayStamp = @cStamp AND d.SourceId > @cSource)
                       OR (d.DayStamp = @cStamp AND d.SourceId = @cSource AND d.Day > @cDay)
                    ORDER BY d.DayStamp, d.SourceId, d.Day;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @PartDone = 1;
                    BREAK;
                END

            DELETE FROM @MergeResults;
            DELETE FROM @Src;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            EXEC @tlock = sp_getapplock @Resource = N'Mako.vendor.Operations_Forecast', @LockMode = 'Exclusive',
                                        @LockOwner = 'Transaction', @LockTimeout = 60000;

            IF (@tlock < 0)
                BEGIN
                    THROW 51712, N'DLP.merge_pge: the shared Mako.vendor.Operations_Forecast applock was not granted within 60 s (DLP.merge_socalgas holds it?). Nothing in this batch changed.', 1;
                END

            INSERT INTO @Src (ScopeSourceId, SourceName, GroupName, CategoryName, OperationName, ReportDate, VintageAt,
                              CategoryDate, OperationValue, ScopeStamp)
                SELECT b.SourceId, v.SourceName, v.GroupName, v.CategoryName, v.OperationName, v.ReportDate, v.VintageAt,
                       v.CategoryDate, v.OperationValue, v.ScopeStamp
                    FROM PGE.arm.vw_Mako_Forecast AS v
                        JOIN @Batch AS b
                            ON  b.Endpoint = v.Endpoint
                            AND b.Day = v.ReportDate;

            UPDATE s
                SET s.SourceId = so.Id,
                    s.GroupId = g.Id,
                    s.CategoryId = c.Id,
                    s.OperationId = o.Id
                FROM @Src AS s
                    LEFT JOIN vendor.Operations_Forecast_Source AS so
                        ON so.Name = s.SourceName
                    LEFT JOIN vendor.Operations_Forecast_Group AS g
                        ON g.Name = s.GroupName
                    LEFT JOIN vendor.Operations_Forecast_Category AS c
                        ON c.Name = s.CategoryName
                    LEFT JOIN vendor.Operations_Forecast_Operation AS o
                        ON o.Name = s.OperationName;

            SELECT @Bad = STRING_AGG(CAST(u.Name AS NVARCHAR(MAX)), N'; ')
                FROM (
                    SELECT DISTINCT CASE
                                        WHEN s.SourceId IS NULL THEN CONCAT(N'Source: ', s.SourceName)
                                        WHEN s.GroupId IS NULL THEN CONCAT(N'Group: ', s.GroupName)
                                        WHEN s.CategoryId IS NULL THEN CONCAT(N'Category: ', s.CategoryName)
                                        ELSE CONCAT(N'Operation: ', s.OperationName)
                                    END AS Name
                        FROM @Src AS s
                        WHERE s.SourceId IS NULL
                           OR s.GroupId IS NULL
                           OR s.CategoryId IS NULL
                           OR s.OperationId IS NULL
                ) AS u;

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'DLP.merge_pge: unresolved Mako name(s) - add them with an owner seed hotfix: ', LEFT(@Bad, 1500));
                    THROW 51710, @Msg, 1;
                END

            IF (EXISTS (
                    SELECT 1
                        FROM @Src AS s
                        WHERE s.SourceId <> s.ScopeSourceId
                           OR s.SourceId NOT IN (@S6, @S8)
                ))
                BEGIN
                    THROW 51711, N'DLP.merge_pge: a forecast source row resolved to a SourceId other than its scope''s (6 / 8). Nothing in this batch changed.', 1;
                END

            -- Issue days above the legacy floor hold DLP rows only; the de-dup is defensive.
            ;WITH dup AS (
                SELECT t.Id,
                       ROW_NUMBER() OVER (PARTITION BY t.SourceId, t.ReportDate, t.GroupId, t.SubgroupId, t.CategoryId, t.OperationId, t.CategoryDate, t.OperationValue
                                          ORDER BY t.Id) AS rn
                    FROM vendor.Operations_Forecast AS t
                    WHERE t.SourceId IN (@S6, @S8)
                      AND EXISTS (
                            SELECT 1
                                FROM @Batch AS b
                                WHERE b.SourceId = t.SourceId
                                  AND b.Day = t.ReportDate
                          )
            )
            DELETE FROM dup
                WHERE rn > 1;

            IF (EXISTS (
                    SELECT 1
                        FROM vendor.Operations_Forecast AS t
                        WHERE t.SourceId IN (@S6, @S8)
                          AND EXISTS (
                                SELECT 1
                                    FROM @Batch AS b
                                    WHERE b.SourceId = t.SourceId
                                      AND b.Day = t.ReportDate
                              )
                        GROUP BY t.SourceId, t.ReportDate, t.GroupId, t.CategoryId, t.OperationId, t.CategoryDate
                        HAVING COUNT(*) > 1
                ))
                BEGIN
                    THROW 51713, N'DLP.merge_pge: a forecast issue day holds two different values for one key; inspect it. Nothing in this batch changed.', 1;
                END

            ;WITH dst AS (
                SELECT t.*
                    FROM vendor.Operations_Forecast AS t
                    WHERE t.SourceId IN (@S6, @S8)
                      AND EXISTS (
                            SELECT 1
                                FROM @Batch AS b
                                WHERE b.SourceId = t.SourceId
                                  AND b.Day = t.ReportDate
                          )
            ),
            src AS (
                SELECT s.SourceId, s.GroupId, s.CategoryId, s.OperationId, s.ReportDate, s.VintageAt, s.CategoryDate,
                       s.OperationValue, s.ScopeStamp
                    FROM @Src AS s
            )
            MERGE INTO dst
            USING src
                ON  dst.SourceId = src.SourceId
                AND dst.ReportDate = src.ReportDate
                AND dst.GroupId = src.GroupId
                AND dst.CategoryId = src.CategoryId
                AND dst.OperationId = src.OperationId
                AND dst.CategoryDate = src.CategoryDate
            WHEN MATCHED AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ScopeStamp) THEN
                UPDATE SET
                    dst.OperationValue = src.OperationValue,
                    dst.VintageAt = src.VintageAt,
                    dst.ReportHour = NULL,
                    dst.dlp_last_update = src.ScopeStamp,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET THEN
                INSERT (API_Log_Id, SourceId, GroupId, SubgroupId, CategoryId, CategoryDate, OperationId, OperationValue,
                        ReportDate, ReportHour, VintageAt, dlp_last_update, update_timestamp, IsDLP)
                VALUES (NULL, src.SourceId, src.GroupId, NULL, src.CategoryId, src.CategoryDate, src.OperationId, src.OperationValue,
                        src.ReportDate, NULL, src.VintageAt, src.ScopeStamp, @now, 1)
            WHEN NOT MATCHED BY SOURCE THEN
                DELETE
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cStamp = b.DayStamp,
                           @cSource = b.SourceId,
                           @cDay = b.Day
                FROM @Batch AS b
                ORDER BY b.DayStamp DESC, b.SourceId DESC, b.Day DESC;

            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    EXEC sp_releaseapplock @Resource = N'DLP.merge_pge', @LockOwner = 'Session';

    IF (@Pending = 0)
        BEGIN
            SET @CaughtUp = 1;
            PRINT CONCAT('DLP.merge_pge: caught up (', @Batches, ' batch(es)).');
        END
    ELSE
        BEGIN
            SET @CaughtUp = 0;
            PRINT CONCAT('DLP.merge_pge: NOT caught up - the ', @MaxSeconds, ' s budget ran out after ', @Batches,
                         ' batch(es). The next run resumes from the watermark.');
        END

    END TRY
    BEGIN CATCH
        IF (XACT_STATE() <> 0)
            BEGIN
                ROLLBACK TRANSACTION;
            END

        IF (APPLOCK_MODE('public', N'DLP.merge_pge', 'Session') <> 'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_pge', @LockOwner = 'Session';
            END;

        THROW;
    END CATCH
END;
GO

-- -------------------------------------------------------------------------------------
-- Post-check: the vendor / DLP schema grants still exist; the proc carries the set options its
-- filtered-index writes need.
-- -------------------------------------------------------------------------------------
DECLARE @MissingGrants NVARCHAR(2000),
        @Msg           NVARCHAR(2048);

SELECT @MissingGrants = STRING_AGG(CONCAT(g.PermissionName, N' on schema ', SCHEMA_NAME(g.MajorId), N' to ', USER_NAME(g.GranteeId)), N'; ')
    FROM #DLP_GrantsBefore AS g
    WHERE NOT EXISTS (
            SELECT 1
                FROM sys.database_permissions AS p
                WHERE p.class = g.Class
                  AND p.major_id = g.MajorId
                  AND p.minor_id = g.MinorId
                  AND p.grantee_principal_id = g.GranteeId
                  AND p.permission_name COLLATE DATABASE_DEFAULT = g.PermissionName
                  AND p.state COLLATE DATABASE_DEFAULT = g.State
          );

IF (@MissingGrants IS NOT NULL)
    BEGIN
        SET @Msg = CONCAT(N'PG-H2 GRANT POST-CHECK FAILED: ', LEFT(@MissingGrants, 1500), N'. Restore the grants.');
        THROW 51749, @Msg, 1;
    END

IF (NOT EXISTS (
        SELECT 1
            FROM sys.sql_modules AS m
            WHERE m.object_id = OBJECT_ID(N'DLP.merge_pge')
              AND m.uses_quoted_identifier = 1
              AND m.uses_ansi_nulls = 1
    ))
    BEGIN
        THROW 51749, N'PG-H2: DLP.merge_pge is missing or was created without QUOTED_IDENTIFIER / ANSI_NULLS ON; re-run this script.', 1;
    END

PRINT N'PG-H2: DLP.merge_pge in place; grants intact.';
GO

SET NOEXEC OFF;
GO
