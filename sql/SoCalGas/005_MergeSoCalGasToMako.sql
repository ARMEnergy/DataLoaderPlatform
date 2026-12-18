USE [Mako];
GO

-- =====================================================================================
-- SC-H2 - Mako: DLP.merge_socalgas (SoCalGas design §9.3, §9.4, §9.6, §9.7, §9.8, P6, R2, R4)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads SoCalGas.arm read-only). 🔒 PROD write: owner only.
-- NUMBERING        Numbered after 004 to sit with this loader's scripts, but NOT run with 001-004:
--                  it runs at the cutover, after the Mako hotfixes it depends on (ORDER below).
-- ORDER (§10)      Step 7, AFTER the shared SH1-SH3 (it names their columns and indexes; refuses
--                  without marker DLP_OF_SH3) and after SC-H1. The core.AdditionalProcesses row
--                  (registered Enabled = 0, ProcessOrder 1, by sql/Core/hotfixes/2026-12-16_AddSoCalGas.sql)
--                  is enabled at the switch (step 8), after API_Info 3/6/7 are inactive, SC-H3 has
--                  archived source 1, and the manual catch-up printed "caught up".
-- WHAT IT CHANGES  CREATE OR ALTER PROCEDURE DLP.merge_socalgas. Nothing else.
--
-- ISOLATION (§9.3) - the proc can never touch PG&E's rows (sources 2, 3, 6-9):
--   1. it resolves its THREE source names to ids at start and THROWs 51710 unless all three resolve;
--   2. every target is a CTE filtered to ONE owned SourceId and the batch's ReportDates, so
--      NOT MATCHED BY SOURCE cannot reach another source or another day;
--   3. every source row's resolved SourceId is asserted to be the part's own id (THROW 51711);
--   4. each batch transaction holds sp_getapplock 'Mako.vendor.Operations_Forecast' (Exclusive,
--      Transaction, 60 s; THROW 51712 on timeout), shared with DLP.merge_pge; a Session applock
--      'DLP.merge_socalgas' (timeout 0) makes a second caller PRINT and skip;
--   5. each part's watermark is MAX(dlp_last_update) over ITS OWN SourceIds only
--      (IX_Operations_Forecast_SourceConduit).
-- LOOKUPS (§9.4): names come from the arm.vw_Mako_* views and resolve by join; the proc never
--   inserts a lookup row. An unresolved name THROWs 51710 listing it, before any write.
--
-- PART A, Daily Operations (sources 1 and 4). Base: SoCalGas.arm.DailyOpsVersion.
--   @lo = MAX(dlp_last_update) over sources 1 and 4 - @LookbackMinutes (NULL -> 1900-01-01);
--   @upTo = MAX(DailyOpsVersion.ModifiedAtUtc), fixed at the start. Touched pages = pages with a
--   version stamped in (@lo, @upTo], walked by the composite cursor (page stamp, page) (R2),
--   @MaxScopes per batch while fewer than @MaxSeconds have passed. Per batch, ONE transaction:
--     source 1 (ADOPTED): delete exact duplicate rows in the batch's pages (lowest Id kept;
--       defensive, §13a item 8 found none) and refuse (51713) if a non-identical duplicate key
--       remains; MERGE target (SourceId = S1, ReportDate in batch) USING vw_Mako_DailyOpsLatest ON
--       (ReportDate, GroupId, CategoryId, OperationId, CategoryDate):
--         MATCHED AND (conduit NULL OR conduit < ScopeStamp) -> UPDATE value, VintageAt,
--           ReportHour NULL, conduit, update_timestamp, IsDLP = 1 (API_Log_Id kept as provenance);
--         NOT MATCHED BY TARGET -> INSERT; NOT MATCHED BY SOURCE -> DELETE.
--     source 4 (LIVE-ONLY, insert-only): INSERT every version of the batch's pages that
--       vw_Mako_DailyOpsVersions emits (live and correction versions only: a fill/settled 'F'
--       version of a years-old page is no intra-day vintage) with VintageAt > @Floor4 (the newest
--       legacy vintage, X2) that Mako does not hold yet (NOT EXISTS on (SourceId, ReportDate,
--       VintageAt)). Never updates or deletes.
-- PART B, Maintenance (source 5, LIVE-ONLY). Base: SoCalGas.arm.LedgerRead (stamped reads).
--   Same loop over report days R stamped in (@lo, @upTo], ONLY R > @Floor5 (the newest legacy
--   ReportDate); mirror (S5, R) from vw_Mako_MaintenanceVintage with the same three clauses.
-- THE STAMP RULE: arm stamps only on a change, so "the scope stamp is newer than what Mako took"
--   means "the scope changed". Both sides are DATETIME2(3): the comparison is exact.
-- One conduit.Loader_Log row per batch ('SoCalGas', 'vendor.Operations_Forecast'). No touched
-- scope -> no batch and no log row.
--
-- BUDGET  @MaxSeconds 300 per call (AdditionalProcessesTimeoutSeconds 1800 covers the chain). The
--   switch catch-up (~1,140 pages x 126 rows into source 1) is a MANUAL run by the owner (§10
--   step 8), repeated until it prints "caught up":
--       EXEC Mako.DLP.merge_socalgas @MaxSeconds = 1800;
-- ERRORS  51710 unresolved name / owned sources, 51711 foreign SourceId, 51712 table applock,
--   51713 non-identical duplicate legacy key, 51714 legacy rows without a vintage (IsDLP NULL: SH2
--   incomplete; API_Log_Id set with VintageAt NULL: an unpatched legacy writer), 51715 SC-H3 has not
--   archived the legacy source-1 rows yet (no marker DLP_OF_SC_H3; archive before adopt, X4).
--   Re-thrown as raised: ADDPROC_FAILED and the run's failure email; the loader's own success is
--   never changed.
-- @CaughtUp  Optional, LAST parameter, BIT = NULL OUTPUT (added 2026-12-18 for the switch
--   script hotfixes/2026-12-18_MakoSoCalGasSwitchDlpOn.sql, which loops on it):
--     1    = the proc caught up (exactly where it PRINTs "caught up");
--     0    = it stopped with work left (the @MaxSeconds budget ran out);
--     NULL = it did nothing, because another session holds the applock 'DLP.merge_socalgas'
--            (it is reset to NULL on entry, so a value passed in never survives a skip).
--   An error is still THROWn, so OUTPUT is not returned then. Callers passing no parameters
--   (core.AdditionalProcesses runs the bare name) behave exactly as before.
-- REVERT  Disable the step first (core.AdditionalProcesses.Enabled = 0 for this ProcessText),
--         then DROP PROCEDURE DLP.merge_socalgas; (a new object: no earlier definition exists).
--         Rollback of the feeds themselves is §9.11.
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
        SET @Problems += N' The shared SH1-SH3 have not completed (no marker DLP_OF_SH3).';
    END

IF (COL_LENGTH(N'vendor.Operations_Forecast', N'dlp_last_update') IS NULL
    OR NOT EXISTS (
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

IF (DB_ID(N'SoCalGas') IS NULL
    OR OBJECT_ID(N'SoCalGas.arm.vw_Mako_DailyOpsLatest', N'V') IS NULL
    OR OBJECT_ID(N'SoCalGas.arm.vw_Mako_DailyOpsVersions', N'V') IS NULL
    OR OBJECT_ID(N'SoCalGas.arm.vw_Mako_MaintenanceVintage', N'V') IS NULL
    OR OBJECT_ID(N'SoCalGas.arm.DailyOpsVersion', N'U') IS NULL
    OR OBJECT_ID(N'SoCalGas.arm.LedgerRead', N'U') IS NULL)
    BEGIN
        SET @Problems += N' Database SoCalGas or its arm tables / views are missing (run sql/SoCalGas/001-003).';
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
            WHERE Name IN ('SoCalGas Daily Operations', 'SoCalGas Daily Operations (Hourly)', 'SoCalGas Maintenance Impact')
    ) <> 3)
    BEGIN
        SET @Problems += N' The three SoCalGas source names do not all resolve in vendor.Operations_Forecast_Source.';
    END

-- The three DLP columns the merge writes, on EVERY Mako table it writes, typed as the hotfix that adds
-- them creates them (none exists in production until that hotfix has run). Lists each missing or
-- mistyped table.column with the hotfix that adds it.
SELECT @Bad = STRING_AGG(CAST(CONCAT(t.TableName, N'.', n.ColumnName, CASE WHEN c.column_id IS NOT NULL THEN CONCAT(N' is ', a.TypeName) END,
                                     N' (', t.AddedBy, N')') AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY t.AddedBy, t.TableName, n.ColumnName),
       @BadCount = COUNT(*)
    FROM (
        VALUES (N'vendor.Operations_Forecast', N'SH1: hotfixes/2026-12-16_MakoOperationsForecastShared1_Schema.sql')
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
        RAISERROR(N'SC-H2 refused, nothing changed. This script runs at the switch, after its Mako hotfixes, not with 001-004. Any ''Invalid column name'' errors that follow are SQL Server compiling the skipped procedure; it is NOT created. Problems:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

-- Writers of a table with a filtered index need QUOTED_IDENTIFIER and ANSI_NULLS ON (captured here).
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER PROCEDURE DLP.merge_socalgas
    @MaxScopes       INT = 200,   -- touched pages / report days per transaction
    @MaxSeconds      INT = 300,   -- stop starting new batches after this
    @LookbackMinutes INT = 60,    -- re-read window behind each Mako watermark
    @CaughtUp        BIT = NULL OUTPUT  -- 1 caught up, 0 stopped with work left, NULL skipped (applock held)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- NULL unless this call decides below; a skip on the applock leaves it NULL.
    SET @CaughtUp = NULL;

    DECLARE @MergeResults conduit.Merge_Results;

    DECLARE @now        DATETIME          = CURRENT_TIMESTAMP,
            @started    DATETIME2(3)      = SYSUTCDATETIME(),
            @LoaderName VARCHAR(150)      = 'SoCalGas',
            @TableName  VARCHAR(150)      = 'vendor.Operations_Forecast',
            @S1         SMALLINT,
            @S4         SMALLINT,
            @S5         SMALLINT,
            @Owned      INT,
            @Floor4     DATETIMEOFFSET(0),
            @Floor5     DATE,
            @lo         DATETIME2(3),
            @lo4        DATETIME2(3),
            @upTo       DATETIME2(3),
            @cStamp     DATETIME2(3),
            @cDay       DATE,
            @PartDone   BIT,
            @lock       INT,
            @tlock      INT,
            @Batches    INT               = 0,
            @Pending    BIT               = 0,
            @Bad        NVARCHAR(2000),
            @Msg        NVARCHAR(2048);

    -- Touched scopes of the current part, and the current batch, each with its scope stamp.
    DECLARE @Days TABLE
    (
        Day      DATE         NOT NULL PRIMARY KEY,
        DayStamp DATETIME2(3) NOT NULL,
        UNIQUE (DayStamp, Day)
    );

    DECLARE @Batch TABLE
    (
        Day      DATE         NOT NULL PRIMARY KEY,
        DayStamp DATETIME2(3) NOT NULL
    );

    -- The batch's source rows: names from the arm views, ids resolved by join.
    DECLARE @Src TABLE
    (
        Part           TINYINT           NOT NULL,   -- 1, 4 or 5 (the Mako source it is for)
        SourceName     VARCHAR(150)      NOT NULL,
        GroupName      VARCHAR(150)      NOT NULL,
        CategoryName   VARCHAR(150)      NOT NULL,
        OperationName  VARCHAR(150)      NOT NULL,
        SourceId       SMALLINT          NULL,
        GroupId        SMALLINT          NULL,
        CategoryId     SMALLINT          NULL,
        OperationId    SMALLINT          NULL,
        ReportDate     DATE              NOT NULL,
        ReportHour     TINYINT           NULL,
        VintageAt      DATETIMEOFFSET(0) NOT NULL,
        CategoryDate   DATE              NOT NULL,
        OperationValue FLOAT             NULL,
        ScopeStamp     DATETIME2(3)      NOT NULL
    );

    IF (@MaxScopes IS NULL OR @MaxScopes < 1)
        BEGIN
            SET @MaxScopes = 200;
        END

    IF (@MaxSeconds IS NULL OR @MaxSeconds < 1)
        BEGIN
            SET @MaxSeconds = 300;
        END

    IF (@LookbackMinutes IS NULL OR @LookbackMinutes < 0)
        BEGIN
            SET @LookbackMinutes = 60;
        END

    -- One run at a time; a second caller skips. Session-owned: spans the batch transactions.
    EXEC @lock = sp_getapplock @Resource = N'DLP.merge_socalgas', @LockMode = 'Exclusive',
                               @LockOwner = 'Session', @LockTimeout = 0;

    IF (@lock < 0)
        BEGIN
            PRINT 'DLP.merge_socalgas is already running in another session; skipped.';
            RETURN;
        END

    BEGIN TRY

    -- ---- archive before adopt (§9.6, X4) -------------------------------------------------------
    -- Source 1 is ADOPTED: the merge overwrites and deletes legacy rows. Until SC-H3 has copied them to
    -- vendor.Operations_Forecast_Archive (marker DLP_OF_SC_H3), an early-enabled step or a manual
    -- catch-up would destroy the originals and make SC-H3 refuse forever. Refuse before any read.
    IF (NOT EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
                  AND ep.minor_id = 0
                  AND ep.name = N'DLP_OF_SC_H3'
        ))
        BEGIN
            THROW 51715, N'DLP.merge_socalgas: SC-H3 (archive of the legacy source-1 rows) has not run (no marker DLP_OF_SC_H3). Nothing changed. Run SC-H3 at the switch, then enable the step.', 1;
        END

    -- ---- the owned set, by name (§9.3 item 1) ------------------------------------------------
    SELECT @S1 = MAX(CASE WHEN s.Name = 'SoCalGas Daily Operations' THEN s.Id END),
           @S4 = MAX(CASE WHEN s.Name = 'SoCalGas Daily Operations (Hourly)' THEN s.Id END),
           @S5 = MAX(CASE WHEN s.Name = 'SoCalGas Maintenance Impact' THEN s.Id END),
           @Owned = COUNT(DISTINCT s.Id)
        FROM vendor.Operations_Forecast_Source AS s
        WHERE s.Name IN ('SoCalGas Daily Operations', 'SoCalGas Daily Operations (Hourly)', 'SoCalGas Maintenance Impact');

    IF (@Owned <> 3 OR @S1 IS NULL OR @S4 IS NULL OR @S5 IS NULL)
        BEGIN
            THROW 51710, N'DLP.merge_socalgas: the three SoCalGas source names do not resolve to three ids in vendor.Operations_Forecast_Source.', 1;
        END

    -- Every legacy row of the owned sources must carry its vintage; otherwise the floors are wrong.
    -- IsDLP has DEFAULT (0) since SH1, so a legacy writer WITHOUT the SH1 patch inserts IsDLP = 0 with
    -- no vintage columns at all: that is the second probe. It also requires ReportDate IS NULL (an
    -- unpatched writer fills none of ReportDate/ReportHour/VintageAt), which makes it three seeks on
    -- IX_Operations_Forecast_Scope instead of a scan of every legacy row each run.
    IF (EXISTS (
            SELECT 1
                FROM vendor.Operations_Forecast AS t
                WHERE t.SourceId IN (@S1, @S4, @S5)
                  AND t.IsDLP IS NULL
        )
        OR EXISTS (
            SELECT 1
                FROM vendor.Operations_Forecast AS t
                WHERE t.SourceId IN (@S1, @S4, @S5)
                  AND t.IsDLP = 0
                  AND t.ReportDate IS NULL
                  AND t.VintageAt IS NULL
                  AND t.API_Log_Id IS NOT NULL
        ))
        BEGIN
            THROW 51714, N'DLP.merge_socalgas: rows of sources 1/4/5 without a vintage exist (IsDLP NULL: SH2 incomplete; or API_Log_Id set with VintageAt NULL: a legacy proc without the SH1 patch wrote them). Nothing changed.', 1;
        END

    -- ---- the legacy-overlap floors of the live-only sources (§9.6, X2) -------------------------
    -- Source 4: the newest legacy vintage, MAX(VintageAt) WHERE IsDLP = 0 (§9.6), over every
    -- ReportDate (a range scan of source 4's legacy rows on IX_Operations_Forecast_Scope).
    SELECT @Floor4 = MAX(t.VintageAt)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S4
          AND t.IsDLP = 0;

    SELECT @Floor5 = MAX(t.ReportDate)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S5
          AND t.IsDLP = 0;

    SET @Floor4 = ISNULL(@Floor4, '0001-01-01T00:00:00+00:00');
    SET @Floor5 = ISNULL(@Floor5, '0001-01-01');

    -- =================================================================================
    -- Part A: Daily Operations -> sources 1 (adopted) and 4 (live-only, insert-only).
    -- =================================================================================
    SELECT @lo = MAX(t.dlp_last_update)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S1;

    SELECT @lo4 = MAX(t.dlp_last_update)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S4;

    IF (@lo4 > @lo OR @lo IS NULL)
        BEGIN
            SET @lo = @lo4;
        END

    SET @lo = ISNULL(DATEADD(MINUTE, -@LookbackMinutes, @lo), '1900-01-01');

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM SoCalGas.arm.DailyOpsVersion AS v;

    DELETE FROM @Days;

    INSERT INTO @Days (Day, DayStamp)
        SELECT v.EstimateDate, MAX(v.ModifiedAtUtc)
            FROM SoCalGas.arm.DailyOpsVersion AS v
            WHERE v.ModifiedAtUtc > @lo
              AND v.ModifiedAtUtc <= @upTo
            GROUP BY v.EstimateDate;

    SET @cStamp = '0001-01-01';
    SET @cDay = '0001-01-01';
    SET @PartDone = 0;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            DELETE FROM @Batch;

            INSERT INTO @Batch (Day, DayStamp)
                SELECT TOP (@MaxScopes) d.Day, d.DayStamp
                    FROM @Days AS d
                    WHERE d.DayStamp > @cStamp
                       OR (d.DayStamp = @cStamp AND d.Day > @cDay)
                    ORDER BY d.DayStamp, d.Day;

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
                    THROW 51712, N'DLP.merge_socalgas: the shared Mako.vendor.Operations_Forecast applock was not granted within 60 s (DLP.merge_pge holds it?). Nothing in this batch changed.', 1;
                END

            -- Source rows for the batch's pages, from both views (R4).
            INSERT INTO @Src (Part, SourceName, GroupName, CategoryName, OperationName, ReportDate, ReportHour, VintageAt,
                              CategoryDate, OperationValue, ScopeStamp)
                SELECT 1, v.SourceName, v.GroupName, v.CategoryName, v.OperationName, v.ReportDate, v.ReportHour, v.VintageAt,
                       v.CategoryDate, v.OperationValue, v.ScopeStamp
                    FROM SoCalGas.arm.vw_Mako_DailyOpsLatest AS v
                        JOIN @Batch AS b
                            ON b.Day = v.ReportDate;

            INSERT INTO @Src (Part, SourceName, GroupName, CategoryName, OperationName, ReportDate, ReportHour, VintageAt,
                              CategoryDate, OperationValue, ScopeStamp)
                SELECT 4, v.SourceName, v.GroupName, v.CategoryName, v.OperationName, v.ReportDate, v.ReportHour, v.VintageAt,
                       v.CategoryDate, v.OperationValue, v.ScopeStamp
                    FROM SoCalGas.arm.vw_Mako_DailyOpsVersions AS v
                        JOIN @Batch AS b
                            ON b.Day = v.ReportDate
                    WHERE v.VintageAt > @Floor4;

            -- Resolve names to ids by join (§9.4); never insert a lookup.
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
                    SET @Msg = CONCAT(N'DLP.merge_socalgas: unresolved Mako name(s) - add them with an owner seed hotfix: ', LEFT(@Bad, 1500));
                    THROW 51710, @Msg, 1;
                END

            -- Every source row is owned, by its own part (§9.3 item 3).
            IF (EXISTS (
                    SELECT 1
                        FROM @Src AS s
                        WHERE (s.Part = 1 AND s.SourceId <> @S1)
                           OR (s.Part = 4 AND s.SourceId <> @S4)
                ))
                BEGIN
                    THROW 51711, N'DLP.merge_socalgas: a Daily Operations source row resolved to a SourceId other than its own (1 / 4). Nothing in this batch changed.', 1;
                END

            -- Source 1: exact duplicate rows in the batch's pages (lowest Id kept), then no key twice.
            ;WITH dup AS (
                SELECT t.Id,
                       ROW_NUMBER() OVER (PARTITION BY t.ReportDate, t.GroupId, t.SubgroupId, t.CategoryId, t.OperationId, t.CategoryDate, t.OperationValue
                                          ORDER BY t.Id) AS rn
                    FROM vendor.Operations_Forecast AS t
                    WHERE t.SourceId = @S1
                      AND t.ReportDate IN (
                            SELECT b.Day
                                FROM @Batch AS b
                          )
            )
            DELETE FROM dup
                WHERE rn > 1;

            IF (EXISTS (
                    SELECT 1
                        FROM vendor.Operations_Forecast AS t
                        WHERE t.SourceId = @S1
                          AND t.ReportDate IN (
                                SELECT b.Day
                                    FROM @Batch AS b
                              )
                        GROUP BY t.ReportDate, t.GroupId, t.CategoryId, t.OperationId, t.CategoryDate
                        HAVING COUNT(*) > 1
                ))
                BEGIN
                    THROW 51713, N'DLP.merge_socalgas: a source-1 page holds two different values for one key (never seen, §13a item 8); inspect it. Nothing in this batch changed.', 1;
                END

            -- Source 1 (adopted): mirror each page of the batch.
            ;WITH dst AS (
                SELECT t.*
                    FROM vendor.Operations_Forecast AS t
                    WHERE t.SourceId = @S1
                      AND t.ReportDate IN (
                            SELECT b.Day
                                FROM @Batch AS b
                          )
            ),
            src AS (
                SELECT s.SourceId, s.GroupId, s.CategoryId, s.OperationId, s.ReportDate, s.VintageAt, s.CategoryDate,
                       s.OperationValue, s.ScopeStamp
                    FROM @Src AS s
                    WHERE s.Part = 1
            )
            MERGE INTO dst
            USING src
                ON  dst.ReportDate = src.ReportDate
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

            -- Source 4 (live-only): insert-only, versions above the floor that Mako lacks.
            INSERT INTO vendor.Operations_Forecast
            (
                API_Log_Id, SourceId, GroupId, SubgroupId, CategoryId, CategoryDate, OperationId, OperationValue,
                ReportDate, ReportHour, VintageAt, dlp_last_update, update_timestamp, IsDLP
            )
                OUTPUT N'INSERT' INTO @MergeResults (Action)
                SELECT NULL, s.SourceId, s.GroupId, NULL, s.CategoryId, s.CategoryDate, s.OperationId, s.OperationValue,
                       s.ReportDate, s.ReportHour, s.VintageAt, s.ScopeStamp, @now, 1
                    FROM @Src AS s
                    WHERE s.Part = 4
                      AND NOT EXISTS (
                            SELECT 1
                                FROM vendor.Operations_Forecast AS t
                                WHERE t.SourceId = @S4
                                  AND t.IsDLP = 1
                                  AND t.ReportDate = s.ReportDate
                                  AND t.VintageAt = s.VintageAt
                          );

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cStamp = b.DayStamp,
                           @cDay = b.Day
                FROM @Batch AS b
                ORDER BY b.DayStamp DESC, b.Day DESC;

            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part B: Maintenance -> source 5 (live-only, one vintage per report day above the floor).
    -- =================================================================================
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(t.dlp_last_update))
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId = @S5;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(r.ModifiedAtUtc)
        FROM SoCalGas.arm.LedgerRead AS r;

    DELETE FROM @Days;

    INSERT INTO @Days (Day, DayStamp)
        SELECT r.ReportDay, MAX(r.ModifiedAtUtc)
            FROM SoCalGas.arm.LedgerRead AS r
            WHERE r.ModifiedAtUtc > @lo
              AND r.ModifiedAtUtc <= @upTo
              AND r.ReportDay > @Floor5
            GROUP BY r.ReportDay;

    SET @cStamp = '0001-01-01';
    SET @cDay = '0001-01-01';
    SET @PartDone = 0;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            DELETE FROM @Batch;

            INSERT INTO @Batch (Day, DayStamp)
                SELECT TOP (@MaxScopes) d.Day, d.DayStamp
                    FROM @Days AS d
                    WHERE d.DayStamp > @cStamp
                       OR (d.DayStamp = @cStamp AND d.Day > @cDay)
                    ORDER BY d.DayStamp, d.Day;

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
                    THROW 51712, N'DLP.merge_socalgas: the shared Mako.vendor.Operations_Forecast applock was not granted within 60 s (DLP.merge_pge holds it?). Nothing in this batch changed.', 1;
                END

            INSERT INTO @Src (Part, SourceName, GroupName, CategoryName, OperationName, ReportDate, ReportHour, VintageAt,
                              CategoryDate, OperationValue, ScopeStamp)
                SELECT 5, v.SourceName, v.GroupName, v.CategoryName, v.OperationName, v.ReportDate, v.ReportHour, v.VintageAt,
                       v.CategoryDate, v.OperationValue, v.ScopeStamp
                    FROM SoCalGas.arm.vw_Mako_MaintenanceVintage AS v
                        JOIN @Batch AS b
                            ON b.Day = v.ReportDate;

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
                    SET @Msg = CONCAT(N'DLP.merge_socalgas: unresolved Mako name(s) - add them with an owner seed hotfix: ', LEFT(@Bad, 1500));
                    THROW 51710, @Msg, 1;
                END

            IF (EXISTS (
                    SELECT 1
                        FROM @Src AS s
                        WHERE s.SourceId <> @S5
                ))
                BEGIN
                    THROW 51711, N'DLP.merge_socalgas: a maintenance source row resolved to a SourceId other than 5. Nothing in this batch changed.', 1;
                END

            -- Defensive: report days above the legacy floor hold DLP rows only.
            ;WITH dup AS (
                SELECT t.Id,
                       ROW_NUMBER() OVER (PARTITION BY t.ReportDate, t.GroupId, t.SubgroupId, t.CategoryId, t.OperationId, t.CategoryDate, t.OperationValue
                                          ORDER BY t.Id) AS rn
                    FROM vendor.Operations_Forecast AS t
                    WHERE t.SourceId = @S5
                      AND t.ReportDate IN (
                            SELECT b.Day
                                FROM @Batch AS b
                          )
            )
            DELETE FROM dup
                WHERE rn > 1;

            IF (EXISTS (
                    SELECT 1
                        FROM vendor.Operations_Forecast AS t
                        WHERE t.SourceId = @S5
                          AND t.ReportDate IN (
                                SELECT b.Day
                                    FROM @Batch AS b
                              )
                        GROUP BY t.ReportDate, t.GroupId, t.CategoryId, t.OperationId, t.CategoryDate
                        HAVING COUNT(*) > 1
                ))
                BEGIN
                    THROW 51713, N'DLP.merge_socalgas: a source-5 report day holds two different values for one key; inspect it. Nothing in this batch changed.', 1;
                END

            ;WITH dst AS (
                SELECT t.*
                    FROM vendor.Operations_Forecast AS t
                    WHERE t.SourceId = @S5
                      AND t.ReportDate IN (
                            SELECT b.Day
                                FROM @Batch AS b
                          )
            ),
            src AS (
                SELECT s.SourceId, s.GroupId, s.CategoryId, s.OperationId, s.ReportDate, s.VintageAt, s.CategoryDate,
                       s.OperationValue, s.ScopeStamp
                    FROM @Src AS s
                    WHERE s.Part = 5
            )
            MERGE INTO dst
            USING src
                ON  dst.ReportDate = src.ReportDate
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
                           @cDay = b.Day
                FROM @Batch AS b
                ORDER BY b.DayStamp DESC, b.Day DESC;

            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    EXEC sp_releaseapplock @Resource = N'DLP.merge_socalgas', @LockOwner = 'Session';

    IF (@Pending = 0)
        BEGIN
            SET @CaughtUp = 1;
            PRINT CONCAT('DLP.merge_socalgas: caught up (', @Batches, ' batch(es)).');
        END
    ELSE
        BEGIN
            SET @CaughtUp = 0;
            PRINT CONCAT('DLP.merge_socalgas: NOT caught up - the ', @MaxSeconds, ' s budget ran out after ', @Batches,
                         ' batch(es). The next run resumes from the watermark.');
        END

    END TRY
    BEGIN CATCH
        -- Roll back first (with XACT_ABORT ON the transaction is doomed), release the lock, then
        -- re-raise to the caller: the chain logs it as this step's failure.
        IF (XACT_STATE() <> 0)
            BEGIN
                ROLLBACK TRANSACTION;
            END

        IF (APPLOCK_MODE('public', N'DLP.merge_socalgas', 'Session') <> 'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_socalgas', @LockOwner = 'Session';
            END;

        THROW;
    END CATCH
END;
GO

-- -------------------------------------------------------------------------------------
-- Post-check: the vendor / DLP schema grants captured above still exist; the proc carries the
-- set options its filtered-index writes need.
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
        SET @Msg = CONCAT(N'SC-H2 GRANT POST-CHECK FAILED: ', LEFT(@MissingGrants, 1500), N'. Restore the grants.');
        THROW 51749, @Msg, 1;
    END

IF (NOT EXISTS (
        SELECT 1
            FROM sys.sql_modules AS m
            WHERE m.object_id = OBJECT_ID(N'DLP.merge_socalgas')
              AND m.uses_quoted_identifier = 1
              AND m.uses_ansi_nulls = 1
    ))
    BEGIN
        THROW 51749, N'SC-H2: DLP.merge_socalgas is missing or was created without QUOTED_IDENTIFIER / ANSI_NULLS ON; re-run this script.', 1;
    END

PRINT N'SC-H2: DLP.merge_socalgas in place; grants intact.';
GO

SET NOEXEC OFF;
GO
